# PocketDrop protocol (v2)

A phone reaches the PC in one of three ways. All three end up in the same receiver on the PC
(confirmation → progress → folder) and the same outbox (files the PC sends to the phone).

| Transport | Used by | PC side |
|-----------|---------|---------|
| TLS over TCP, port **45455** | Android app over Wi‑Fi | `TcpTransport` |
| Bluetooth RFCOMM, service UUID **`7a1c3e52-5d0b-4b8e-9f43-2c6a0d1e8b71`** | Android app over Bluetooth | `BluetoothTransport` (Windows API, or BlueZ on Linux) |
| HTTPS, port **45456** (encrypted API inside) | Any browser (iPhone, Android, tablets) | `WebServer` |
| HTTP on **127.0.0.1:45457**, reached through a Cloudflare quick tunnel | Any browser, from anywhere | `WebServer` + `CloudflareTunnel` |

Discovery over Wi‑Fi uses UDP port **45454**.

Version 2 adds pairing, encryption everywhere and sending from the PC to the phone. A v2 phone refuses a v1 PC
("update PocketDrop on the PC"); a v1 phone gets `not_paired` from a v2 PC.

## Security in one paragraph

Only **paired** phones can send to the PC or fetch files from it. Pairing uses a 6‑digit code shown on the PC and
SPAKE2, so the code itself never travels over the network and an attacker gets one guess per attempt (3 attempts per
code, code valid for 2 minutes). Pairing gives both sides a 32‑byte secret. After that, every connection starts with
a login that proves both sides know the secret. The secret is tied (the **binding**) to how the phone is connected:

| Where | Binding | Who checks the PC is the right PC |
|-------|---------|-----------------------------|
| App over Wi‑Fi | `tls:<SHA-256 of the PC certificate (DER), lowercase hex>` | The app pins the certificate fingerprint it saw when pairing |
| App over Bluetooth | `bluetooth` | The system's Bluetooth pairing (the link is encrypted) |
| Browser | `web` | AES‑GCM with keys only the paired page and the PC know (the HTTPS certificate is self-signed, so the browser can't check it) |

The PC certificate is a self-signed ECDSA P‑256 certificate valid for 20 years, kept in `identity.pfx` in the config folder.

## Discovery (UDP 45454)

The phone sends the ASCII datagram `POCKETDROP_DISCOVER_V1` to the broadcast address
(`255.255.255.255` and the subnet broadcast). Every PC that runs PocketDrop answers the sender with one JSON datagram:

```json
{ "app": "PocketDrop", "v": 2, "id": "b1f…", "name": "DESKTOP-ABC", "tcpPort": 45455, "httpPort": 45456, "tls": true }
```

## Pairing math (SPAKE2)

The same code is in `Core/Spake2.cs` (PC), `net/Spake2.kt` (Android) and `Web/index.html` (browser).

* Group: RFC 3526 group 14 (2048‑bit MODP prime `p`), generator `g = 2`, order `q = (p − 1) / 2`.
  Elements are written as 256‑byte big‑endian numbers, in lowercase hex on the wire.
* `M`, `N`: for `name` = `M` or `N`, concatenate `SHA256("PocketDrop-SPAKE2-v1-<name>-<i>")` for `i = 0…8`
  (ASCII), read it as a big‑endian number, take it mod `p` and square it mod `p`.
* `w = SHA256("PocketDrop-code-v1:" + code)` as a big‑endian number, mod `q`.
* Phone: random `x` in [1, q); `X = g^x · M^w mod p`. PC: random `y`; `Y = g^y · N^w mod p`.
* Each side checks the other's element: `1 < E < p − 1` and `E^q mod p = 1`.
* Shared value: phone `K = (Y · N^(−w))^x`, PC `K = (X · M^(−w))^y` (all mod `p`).
* Transcript `TT = SHA256` of, each item preceded by its length as a 4‑byte big‑endian number:
  `"PocketDrop-SPAKE2-v1"`, phone id, PC id, `X`, `Y`, `K`, `w` (the last four as 256‑byte elements).
* `serverConfirm = HMAC(HMAC(TT, "server-confirm"), binding)`,
  `clientConfirm = HMAC(HMAC(TT, "client-confirm"), binding)`,
  `secret = HMAC(TT, "pairing-secret")`. All HMACs are HMAC‑SHA256; `HMAC(key, message)`.

The PC sends `serverConfirm` first; the phone checks it (wrong code → stop), then sends `clientConfirm`.
Only when that matches does the PC save the phone. Reference values for tests are in
`TransferTests.Spake2_matches_the_reference_values` and `Spake2Test.kt` (code `483920`, ids `phone-1` / `pc-1`, binding `web`).

**Login proofs** (after pairing), with `challenge` from the PC's hello (32 hex characters):

```
proof       = HMAC(secret, "PocketDrop-auth-v1|" + challenge + "|" + binding)
serverProof = HMAC(secret, "PocketDrop-auth-server-v1|" + challenge + "|" + binding + "|" + proof as lowercase hex)
```

## Stream protocol (TLS over TCP, and Bluetooth)

Over Wi‑Fi the phone opens a TLS connection to port 45455. It does not trust the certificate through a CA: it records
the certificate's SHA‑256 fingerprint and, once paired, refuses any other certificate from that PC ("PC identity changed",
the phone offers to pair again).

Over Bluetooth the phone connects to the RFCOMM service with the UUID above (found through SDP). On Linux the PC
registers it with BlueZ over D-Bus (`org.bluez.ProfileManager1.RegisterProfile`, role server, RFCOMM channel 22, or the
next free one up to 30, `RequireAuthentication` so only Bluetooth-paired, encrypted links get through); BlueZ hands each
connection to PocketDrop as a socket (`org.bluez.Profile1.NewConnection`).

Control messages are **frames**: a 4‑byte big‑endian length followed by that many bytes of UTF‑8 JSON (max 1 MiB).
File contents are sent raw, outside frames.

### Hello, then login or pairing

```
phone                                                     PC
  ── {"type":"hello","v":2,"device":"Pixel 8","id":"<phone id>"} ──▶
  ◀── {"type":"hello","v":2,"app":"PocketDrop","name":"DESKTOP-ABC","id":"<PC id>","challenge":"<32 hex>"} ──

  already paired:
  ── {"type":"auth","id":"<phone id>","proof":"<hex>"} ──▶
  ◀── {"type":"auth_ok","proof":"<serverProof hex>"} ──          phone checks it, else hangs up
   or ◀── {"type":"auth_error","reason":"not_paired"} ──         phone forgotten on the PC: pair again
   or ◀── {"type":"auth_error","reason":"bad_proof"} ──          and the PC hangs up

  pairing now (the person at the PC pressed "Pair a phone"):
  ── {"type":"pair_start","x":"<X hex>"} ──▶
  ◀── {"type":"pair_reply","y":"<Y hex>","confirm":"<serverConfirm hex>"} ──
   or ◀── {"type":"pair_error","reason":"not_pairing|too_many|invalid"} ──
  ── {"type":"pair_confirm","confirm":"<clientConfirm hex>"} ──▶
  ◀── {"type":"paired","name":"DESKTOP-ABC"} ──    or   ◀── {"type":"pair_error","reason":"wrong_code"} ── (PC hangs up)
```

The phone id is a random id the app makes once and keeps. After `auth_ok` or `paired` the connection is logged in.
Anything below before that gets `not_paired` and the PC hangs up.

### Sending files to the PC

```
  ── {"type":"list_folders"} ──▶                       (optional, any number of times)
  ◀── {"type":"folders","folders":[{"name":"Trip","files":12,"modified":"2026-11-25T10:00:00Z"}]} ──
  ── {"type":"offer",
      "folder":{"mode":"new"|"existing","name":"Trip"},
      "files":[{"name":"IMG_1.jpg","size":3145728}, …]} ──▶
                                         the person at the PC accepts or declines
  ◀── {"type":"accept","folder":"Trip"} ──   or   ◀── {"type":"reject","reason":"declined|busy|timeout|invalid|not_paired"} ──
  ── raw bytes of file 0 (exactly size bytes) ──▶
  ── raw bytes of file 1 … ──▶
  ◀── {"type":"done","saved":12,"folder":"Trip"} ──
```

* Either side cancels by closing the connection. The PC keeps the files that finished and deletes the one that was cut off.
* `mode:"new"` creates a new sub‑folder. If the name is taken, the PC appends ` (2)`, ` (3)` …
  An empty name becomes `PocketDrop yyyy-MM-dd HH-mm-ss`.
* `mode:"existing"` writes into an existing sub‑folder (it is created if it was deleted meanwhile).
  Files whose names already exist get ` (1)`, ` (2)` … appended.
* Folder and file names are sanitised on the PC: path separators, `..`, reserved Windows names and invalid characters
  are removed. Nothing can be written outside the receive folder.
* The PC shows the name the phone had when it was paired, not the name in this connection's hello.

### Fetching files the PC sends to the phone (outbox)

On the PC, *Send files…* next to a paired phone puts files in that phone's **outbox** (`outbox.json` in the config
folder; only the paths are stored). The phone fetches them when PocketDrop is open on it.

```
  ── {"type":"outbox"} ──▶
  ◀── {"type":"outbox","files":[{"id":"…","name":"photo.jpg","size":123456,"modified":1765200000000}]} ──
  ── {"type":"get","id":"…","offset":0} ──▶
  ◀── {"type":"file","id":"…","name":"photo.jpg","size":123456,"offset":0,"modified":1765200000000} ──
  ◀── raw bytes from offset to the end (exactly size − offset bytes) ──
   or ◀── {"type":"get_error","reason":"not_found|invalid"} ──
  ── {"type":"got","id":"…"} ──▶                       the phone saved it
  ◀── {"type":"got_ok"} ──                             the PC takes it off the list
```

* `modified` is Unix time in milliseconds. `offset` lets the phone continue a download that was cut off.
* `not_found`: the file was cancelled on the PC, or it was deleted or moved. Files that no longer exist are left out of the list.
* If the file gets shorter while it is being sent, the PC hangs up rather than send fewer bytes.
* Removing a phone on the PC also clears its outbox.

The Android app keeps partial downloads in `cache/incoming/*.part`, then moves photos and videos to the gallery
(`Pictures/PocketDrop`) and other files to `Download/PocketDrop`. It checks the outbox when the app opens and every
20 seconds while it is on screen (Wi‑Fi), or only when it opens (Bluetooth).

## Browser API (HTTPS, port 45456)

The page is served over HTTPS with the PC certificate. The first time, the browser warns that the connection isn't
private; that's expected, because the files are protected by the encryption below, not by the certificate.

### Plain calls

| Method | Path | Body → result |
|--------|------|---------------|
| GET | `/` | the page (also `/manifest.webmanifest` and the icons) |
| GET | `/api/hello` | → `{"app","name","id","v","remote"}` |
| POST | `/api/pair/start` | `{"id","device","x"}` → `{"pid","y","confirm"}`, or 403 `{"error":"not_pairing|too_many"}` / 400 `{"error":"invalid"}` |
| POST | `/api/pair/finish` | `{"pid","confirm"}` → `{"ok":true,"name"}` or `{"ok":false,"error":"wrong_code|expired"}` (a `pid` lasts 60 s) |
| POST | `/api/session` | `{"id","nonce":"<32 hex>"}` → `{"sid","nonce":"<32 hex>"}`, or 401 `{"error":"not_paired"}` |

Pairing uses binding `web`; the page keeps the secret in `localStorage` (`pd-pair-<PC id>`). Pairing is refused on the
tunnel port (`403 not_here`).

The session key is `HMAC(secret, "PocketDrop-session-v1|" + clientNonce + serverNonce + deviceId)`, with both nonces
as raw 16 bytes. A session ends after an hour without calls. A wrong secret is noticed on the first encrypted call.

### Encrypted calls

Every other call is `POST /api/s/{sid}/{route}` with header `X-PD-Seq: <n>`, a number the page counts up from 1 and
never reuses in a session (the PC refuses a number it has seen: `400 replay`).

* Request body: AES‑256‑GCM of the request with the session key, IV = `00000000` + `n` as 8 bytes big‑endian,
  associated data `"req " + route` (the route includes the query string, e.g. `outbox/get/ab12?offset=0`), 16‑byte tag at the end.
* Response body: the same with IV = `00000001` + `n` and associated data `"res " + route`. The HTTP status is plain.
* Unknown session: `401 {"error":"session"}`; a body that doesn't decrypt: `400 {"error":"crypto"}` (both plain JSON).

| Route | Request → response (inside the encryption) |
|-------|----------------|
| `ping` | → `{"ok":true}` |
| `folders` | → `{"folders":[…]}` (same shape as the stream protocol) |
| `offer` | `{"folder":{…},"files":[…]}` → waits for the person at the PC → `{"accepted":true,"id","folder"}` or `{"accepted":false,"reason"}` |
| `offer?wait=0` | same → `{"pending":true,"ticket"}` at once |
| `offer/{ticket}` | waits up to 20 s → `{"pending":true}` or the answer as above. Not asked for 50 s = withdrawn |
| `offer/{ticket}/cancel` | withdraws the question on the PC |
| `upload/{id}/{index}?offset=N` | one piece of file `index` (up to 8 MB) → `{"ok":true,"complete":bool}`. Pieces in order; a piece may be resent (the file rewinds to `N`). `503 retry` = send it again, `409` = the drop is over |
| `finish/{id}` | → `{"ok":true,"saved","folder"}` |
| `cancel/{id}` | aborts the transfer |
| `outbox` | → `{"files":[{"id","name","size","modified"}]}` |
| `outbox/get/{id}?offset=N` | → the raw file bytes from `N`, up to 4 MiB (not JSON). `404 not_found`, `409 changed` |
| `outbox/got/{id}` | → `{"ok":true}`, the PC takes the file off the list |

A drop that gets no data for 2 minutes fails by itself (the phone went away). The page checks the outbox every 20 s
while it is visible and saves files as normal browser downloads.

### From anywhere (127.0.0.1:45457 through a Cloudflare tunnel)

When *From anywhere* is on, the PC runs Cloudflare's `cloudflared` as a free quick tunnel
(`cloudflared tunnel --url http://127.0.0.1:45457`), which gives a public `https://….trycloudflare.com` address.
The link the PC shows is `https://….trycloudflare.com/#k=<64 hex>`. The key is in the `#` part, which browsers never
send to a server, so Cloudflare doesn't see it.

The page uses device id `link` and `secret = SHA256("PocketDrop-link-v1|" + key)` (the key as the hex text), then
`/api/session` and encrypted calls as above. Cloudflare passes the traffic on but can't read or change the files.
The key and the address are new every time the tunnel starts (and with **New link**). Offers that arrive this way show
"via Internet" on the PC. Cloudflare limits one request to 100 MB and 100 seconds, which is why the page polls for the
answer and sends 8 MB pieces. The outbox is per paired phone, so a link page has nothing to fetch.
