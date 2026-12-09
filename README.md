# PocketDrop

**Send photos and files between your phone and your PC (Windows or Linux), over Wi‑Fi or Bluetooth, in a couple of taps.**

Pick files on the phone, tap **Drop**, accept on the PC, and watch the progress in the top‑right corner of the screen.
When it's done, the PC opens the folder with everything you sent. It works the other way too: on the PC, choose
**Send files…** next to your phone, and the phone picks them up the next time PocketDrop is open on it.

[Български](README.bg.md)

| Accept on the PC | Progress (top‑right) | Phone (browser sender) |
|---|---|---|
| ![Confirm](docs/images/confirm.png) | ![Progress](docs/images/progress.png) | <img src="docs/images/web-sender.jpg" width="220"> |

## Features

- **Phone → PC and PC → phone.** Photos and videos from the PC land in the phone's gallery (`Pictures/PocketDrop`),
  other files in `Download/PocketDrop`.
- **Paired and encrypted.** Each phone is paired once with a 6‑digit code shown on the PC. Only paired phones can send
  or fetch files, and everything is encrypted, also on Wi‑Fi you don't trust.
- **Windows and Linux.** The PC app runs in the system tray and can start with the computer.
- **Wi‑Fi and Bluetooth.** Wi‑Fi is fast and finds your PC automatically. Bluetooth works without any shared network
  (Windows and Linux PCs).
- **Confirm on the PC.** Nothing is saved until you press *Accept*.
- **Progress bar in the top‑right corner** with speed and time left; cancel from either side.
- **One folder per drop.** The phone names the folder (or leaves it empty for a date/time name), or adds to an
  existing folder picked from a list the PC sends.
- **You choose where the folders go:** any drive, any path.
- **Android app** with *Share → PocketDrop* from the gallery or any app.
- **iPhone (and any phone) without an app:** scan the QR code shown on the PC and send from the browser.
- **From anywhere, even on mobile data:** turn on *From anywhere* and scan the second QR code. Works through a free
  Cloudflare tunnel, no account, no router setup.
- English and Bulgarian. Files keep their original dates.
- Safe file handling: names from the phone are sanitised, nothing can be written outside the receive folder.

## Download

Get the latest files from **[Releases](../../releases)**:

| File | For |
|---|---|
| `PocketDrop-Setup-x.y.z.exe` | Windows 10 (1809+) / 11, 64‑bit: installer |
| `PocketDrop-x.y.z-portable.zip` | Windows without installing |
| `PocketDrop-x.y.z-linux-x64.tar.gz` | Linux, 64‑bit (one file, no .NET needed) |
| `PocketDrop-x.y.z.apk` | Android 7.0+ |

## How to use

**On the PC**

1. **Windows:** run the installer. It asks two things: *does this PC have Bluetooth?* and *where should received files go?*
   **Linux:** unpack the `.tar.gz` and run `PocketDrop/PocketDrop` (or start it from source with
   `dotnet run --project desktop/PocketDrop.Desktop`). Received files go to `~/Downloads/PocketDrop`. It can add
   itself to autostart. The tray icon needs a desktop with tray support (KDE, XFCE…; on GNOME the AppIndicator extension).
2. PocketDrop sits in the system tray. Click the tray icon to open the window (PC name, paired phones, QR code for
   iPhone, Bluetooth, receive folder, options).

**Pair each phone once**

1. On the PC, press **Pair a phone**. A 6‑digit code appears for 2 minutes.
2. On the phone, start sending (the app, or the web page). It asks for the code: type it in.
3. The phone now appears under **Paired phones**. **Remove** there forgets it; it would have to pair again.

A wrong code three times closes pairing; press **Pair a phone** again for a new code.

**On Android**

1. Install the APK (allow "install unknown apps" for your browser/file manager).
2. Choose **Photos** or **Files**, or share files to *PocketDrop* from any app.
3. Pick your PC under **Send to** (Wi‑Fi: found automatically; Bluetooth: paired devices).
4. Under **Folder on the PC**, type a name for a new folder or pick an existing one.
5. Tap **Drop to <your PC>** and accept on the PC.

**On iPhone / iPad / any phone without the app**

Scan the QR code in the PocketDrop window on the PC (or open the address shown there, e.g. `https://192.168.1.20:45456`).
The first time, the browser warns that the connection isn't private: that's expected, because the PC has its own
certificate rather than one from a company. Tap **Advanced → Continue**; your files are still encrypted. Pair with the
code, choose files, pick the folder and tap **Drop**. Tip: *Share → Add to Home Screen* makes it feel like an app.

### From the PC to the phone

1. On the PC, under **Paired phones**, press **Send files…** next to the phone and pick the files.
2. They wait on the PC (you can **Cancel**) until PocketDrop is open on the phone:
   - **Android app:** it checks when you open it and every 20 seconds while it's on screen, then saves photos and videos
     to the gallery and other files to `Download/PocketDrop`.
   - **Browser:** the page shows a **From the PC** card; tap **Save** or **Save all** (they go to the browser's downloads).

The PC only remembers where the files are, so don't move or delete them before the phone has them.

### From anywhere (mobile data, another network)

1. In PocketDrop on the PC, tick **Allow sending from anywhere over the internet**. The first time, it downloads
   Cloudflare's official `cloudflared` (about 60 MB, checksum verified).
2. Scan the QR code that appears (or copy the link and send it to yourself), then send as usual. You still accept
   every drop on the PC.

The link is secret: it contains a random key, and without it nothing can be sent. The key is after `#` in the link,
which browsers never send to a server, and everything is encrypted with it, so Cloudflare can't read the files. The
link changes every time PocketDrop starts (and when you press **New link**), so scan it again after restarting the PC.
Speed depends on the phone's upload speed. This way works in the browser only (on Android, open the link in Chrome),
and only for sending to the PC.

### Bluetooth

1. Pair the phone with the PC once in the PC's Bluetooth settings (the **Bluetooth settings** button in PocketDrop
   opens them): Windows *Settings → Bluetooth & devices → Add device*; on Linux the KDE/GNOME Bluetooth settings
   (needs BlueZ, the usual Linux Bluetooth service).
2. Turn on *Receive over Bluetooth* in PocketDrop on the PC.
3. In the Android app choose **Bluetooth** and your PC (it asks for the PocketDrop code the first time).

Bluetooth is much slower than Wi‑Fi (typically 100–250 KB/s), so it's best for photos and documents.
iPhones can't use it: iOS doesn't let apps use classic Bluetooth to talk to a PC.

### Troubleshooting

- **The phone doesn't find the PC over Wi‑Fi:** both must be on the same network (guest networks often isolate
  devices). Use *Enter PC address* in the app with the address shown on the PC. On Windows, if your Wi‑Fi is set to
  "Public", re‑run the installer with the *public networks* firewall option, or set the network to "Private".
  On Linux, allow TCP 45455–45456 and UDP 45454 if you use a firewall.
- **The app says the PC's identity changed:** PocketDrop on the PC was reinstalled or its settings were deleted (or
  something else is pretending to be your PC). Pair again if you know why.
- **Port in use:** another copy is running. Quit it from the tray.
- Logs and settings: `%APPDATA%\PocketDrop` on Windows, `~/.config/PocketDrop` on Linux
  (`pocketdrop.log`, `settings.json`, `devices.json`, `outbox.json`).

## Building from source

Requirements: .NET 8 SDK (on Linux also the ASP.NET Core 8 runtime). For the installer: Inno Setup 6 (Windows).
For the Android app: JDK 17 and the Android SDK (platform 34), or just let GitHub Actions build it.

```bash
dotnet test desktop/PocketDrop.Tests
dotnet run --project desktop/PocketDrop.Desktop
cd android && ./gradlew assembleDebug
```

On Windows, `tools\build-release.ps1 -Version 1.0.0` builds everything into `.\dist` (tests, installer, portable zip, APK).

Every push makes GitHub Actions run the tests (on Windows and Linux) and build the Windows app, the Linux app and the APK; pushing a tag like `v1.0.0` also
attaches them to a release ([.github/workflows/build.yml](.github/workflows/build.yml)).

**Android signing:** without a key, release APKs are signed with a throwaway debug key, so a new build can't be
installed over the old one. Make a key once and keep it (and its password) safe. With a JDK:

```bash
keytool -genkeypair -v -keystore pocketdrop.jks -alias pocketdrop -keyalg RSA -keysize 3072 -validity 10000
```

or with only OpenSSL:

```bash
openssl rand -hex 24 | tr -d '\n' > password.txt
openssl req -x509 -newkey rsa:3072 -nodes -keyout key.pem -out cert.pem -days 10000 -subj "/CN=PocketDrop"
openssl pkcs12 -export -inkey key.pem -in cert.pem -name pocketdrop -out release.p12 -passout file:password.txt
rm key.pem
```

Locally, put `storeFile`, `storePassword`, `keyAlias`, `keyPassword` in `android/keystore.properties`.
In GitHub, add the secrets `ANDROID_KEYSTORE_BASE64` (the key file in base64), `ANDROID_KEYSTORE_PASSWORD`,
`ANDROID_KEY_ALIAS`, `ANDROID_KEY_PASSWORD`.

**End‑to‑end test** (the Android code against the real PC receiver, which keeps pairing open with code `123456`):

```bash
dotnet run --project desktop/PocketDrop.TestReceiver -- /tmp/pd-e2e 300   # in one terminal
cd android && POCKETDROP_E2E_FOLDER=/tmp/pd-e2e ./gradlew testDebugUnitTest
```

Set `POCKETDROP_OUTBOX_FILE=<file>` for both commands to also test sending from the PC to the phone.

## Project layout

```
desktop/PocketDrop.Desktop      PC app (.NET 8, Avalonia; Windows + Linux): tray, pairing, Wi‑Fi/Bluetooth/HTTPS receivers, outbox
desktop/PocketDrop.Desktop/Web  Browser page (served by the PC)
desktop/PocketDrop.Tests        Protocol, pairing, encryption and file-safety tests
desktop/PocketDrop.TestReceiver PC receiver without a window, for the Android end-to-end test
desktop/installer               Inno Setup script (Windows)
android/                        Android app (Kotlin, Jetpack Compose)
docs/PROTOCOL.md                Protocol v2 (pairing, TLS, Bluetooth, encrypted web API, discovery, outbox)
```

## Security notes

- **Only paired phones** can send files to the PC or fetch files from it. Pairing needs the code shown on the PC,
  which is never sent over the network (SPAKE2), and allows 3 tries per code.
- **Wi‑Fi (app):** TLS, and the app remembers the PC's certificate from pairing, so nobody on the network can read
  the files or pretend to be your PC.
- **Browser:** HTTPS plus AES‑GCM encryption with a key from pairing, so even with the certificate warning nobody on
  the network can read or change the files.
- **Bluetooth:** encrypted by the system's Bluetooth pairing (Windows, or BlueZ on Linux, which only lets paired
  phones connect); the PocketDrop pairing decides which phones may send.
- **From anywhere** is off by default. When on, the tunnel reaches only a port on 127.0.0.1 that refuses everything
  without the link's key. The key never reaches Cloudflare and the files are encrypted with it end to end.
  Use **New link** if you shared the link by mistake.
- You still accept every drop on the PC. Details: [docs/PROTOCOL.md](docs/PROTOCOL.md).

## Credits

Original project by [miti0o0](https://github.com/miti0o0/PocketDrop). This version adds the Linux port, pairing and
encryption, and sending from the PC to the phone.

## Name

"AirDrop" is a trademark of Apple Inc. This project is not affiliated with Apple. The product name lives in one
constant per app (`AppInfo.AppName` on the PC, `app_name` in Android `strings.xml`) if you want to rename it.

## License

[MIT](LICENSE)
