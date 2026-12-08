using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PocketDrop.Core;
using PocketDrop.Transport;
using Xunit;

namespace PocketDrop.Tests
{
    /// <summary>The phone side of the stream protocol (what the Android app does), for tests.</summary>
    internal sealed class StreamTestClient : IAsyncDisposable
    {
        private readonly TcpClient _tcp = new();

        public Stream S { get; private set; } = Stream.Null;
        public string? Fingerprint { get; private set; }
        public string Id { get; }
        public JsonObject? Hello { get; private set; }

        public StreamTestClient(string id = "phone-1") => Id = id;

        public string Binding => Identity.TlsBinding(Fingerprint!);

        public async Task ConnectAsync(int port)
        {
            await _tcp.ConnectAsync(IPAddress.Loopback, port);
            var tls = new SslStream(_tcp.GetStream(), false, (_, cert, _, _) =>
            {
                Fingerprint = Identity.FingerprintOf(cert!);
                return true; // the phone checks the fingerprint itself (pinning)
            });
            await tls.AuthenticateAsClientAsync("PocketDrop");
            S = tls;
            await SendAsync(new { type = "hello", v = 2, device = "Test Phone", id = Id });
            Hello = await ReceiveAsync();
            Assert.Equal("hello", (string?)Hello["type"]);
        }

        public async Task SendAsync(object msg)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(msg);
            var header = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(header, body.Length);
            await S.WriteAsync(header);
            await S.WriteAsync(body);
            await S.FlushAsync();
        }

        public async Task<JsonObject> ReceiveAsync()
        {
            var msg = await Frames.ReadAsync(S, CancellationToken.None);
            Assert.NotNull(msg);
            return msg!;
        }

        /// <returns>The pairing secret, or null if the PC said no (reason in <paramref name="error"/>).</returns>
        public async Task<byte[]?> PairAsync(string code, string? pcSays = null)
        {
            var w = Spake2.PasswordScalar(code);
            var x = Spake2.RandomScalar();
            var xMsg = Spake2.ClientMessage(x, w);
            await SendAsync(new { type = "pair_start", x = Spake2.ToHex(xMsg) });
            var reply = await ReceiveAsync();
            LastReply = reply;
            if ((string?)reply["type"] != "pair_reply") return null;

            var y = Spake2.ParseElement((string?)reply["y"]);
            var k = Spake2.ClientSharedKey(x, w, y);
            var keys = Spake2.DeriveKeys(Id, (string)Hello!["id"]!, xMsg, y, k, w, Binding);
            if (!Spake2.HexEquals(keys.ServerConfirm, (string?)reply["confirm"]))
            {
                // Wrong code (or someone in the middle): the phone says nothing more and hangs up.
                LastReply = new JsonObject { ["type"] = "wrong_code_detected_by_phone" };
                return null;
            }
            await SendAsync(new { type = "pair_confirm", confirm = Spake2.Hex(keys.ClientConfirm) });
            LastReply = await ReceiveAsync();
            return (string?)LastReply["type"] == "paired" ? keys.Secret : null;
        }

        public JsonObject? LastReply { get; private set; }

        public async Task<bool> AuthAsync(byte[] secret)
        {
            var challenge = (string)Hello!["challenge"]!;
            var proof = Spake2.Hex(Spake2.AuthProof(secret, challenge, Binding));
            await SendAsync(new { type = "auth", id = Id, proof });
            var reply = await ReceiveAsync();
            LastReply = reply;
            if ((string?)reply["type"] != "auth_ok") return false;
            // The PC proves it knows the secret too.
            Assert.True(Spake2.HexEquals(Spake2.AuthServerProof(secret, challenge, Binding, proof), (string?)reply["proof"]));
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            await S.DisposeAsync();
            _tcp.Dispose();
        }
    }

    /// <summary>The browser page's side of the web API, for tests.</summary>
    internal sealed class WebTestClient : IDisposable
    {
        public HttpClient Http { get; }
        public string Id { get; }
        private string? _sid;
        private byte[]? _key;
        private ulong _seq;

        public WebTestClient(string baseUrl, string id = "browser-1")
        {
            Http = new HttpClient { BaseAddress = new Uri(baseUrl) };
            Id = id;
        }

        public async Task<(byte[]? Secret, string? Error)> PairAsync(string code)
        {
            var hello = await Http.GetFromJsonAsync<JsonObject>("/api/hello");
            var w = Spake2.PasswordScalar(code);
            var x = Spake2.RandomScalar();
            var xMsg = Spake2.ClientMessage(x, w);
            var start = await Http.PostAsJsonAsync("/api/pair/start", new { id = Id, device = "Test Browser", x = Spake2.ToHex(xMsg) });
            var s = await start.Content.ReadFromJsonAsync<JsonObject>();
            if (!start.IsSuccessStatusCode) return (null, (string?)s!["error"]);
            var y = Spake2.ParseElement((string?)s!["y"]);
            var keys = Spake2.DeriveKeys(Id, (string)hello!["id"]!, xMsg, y, Spake2.ClientSharedKey(x, w, y), w, "web");
            if (!Spake2.HexEquals(keys.ServerConfirm, (string?)s["confirm"])) return (null, "wrong_code");
            var fin = await (await Http.PostAsJsonAsync("/api/pair/finish", new { pid = (string)s["pid"]!, confirm = Spake2.Hex(keys.ClientConfirm) }))
                .Content.ReadFromJsonAsync<JsonObject>();
            return (bool?)fin!["ok"] == true ? (keys.Secret, null) : (null, (string?)fin["error"]);
        }

        public async Task<HttpStatusCode> StartSessionAsync(byte[] secret, string? id = null)
        {
            var nonce = RandomNumberGenerator.GetBytes(16);
            var r = await Http.PostAsJsonAsync("/api/session", new { id = id ?? Id, nonce = Spake2.Hex(nonce) });
            if (!r.IsSuccessStatusCode) return r.StatusCode;
            var j = await r.Content.ReadFromJsonAsync<JsonObject>();
            _sid = (string)j!["sid"]!;
            _key = Spake2.SessionKey(secret, nonce, Convert.FromHexString((string)j["nonce"]!), id ?? Id);
            return r.StatusCode;
        }

        /// <summary>One encrypted call. Returns the status and the decrypted JSON (null if it wasn't encrypted).</summary>
        public async Task<(HttpStatusCode Status, JsonObject? Json)> CallAsync(string route, object? body = null, byte[]? raw = null,
            ulong? seqOverride = null, Func<byte[], byte[]>? tamper = null)
        {
            var seq = seqOverride ?? ++_seq;
            var plain = raw ?? JsonSerializer.SerializeToUtf8Bytes(body ?? new { });
            var data = WebServer.Encrypt(_key!, 0, seq, "req " + route, plain);
            if (tamper != null) data = tamper(data);
            using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/s/{_sid}/{route}") { Content = new ByteArrayContent(data) };
            req.Headers.Add(WebServer.SeqHeader, seq.ToString());
            var res = await Http.SendAsync(req);
            var bytes = await res.Content.ReadAsByteArrayAsync();
            var dec = WebServer.Decrypt(_key!, 1, seq, "res " + route, bytes);
            return (res.StatusCode, dec == null ? null : JsonNode.Parse(dec) as JsonObject);
        }

        /// <summary>An encrypted call that answers with raw bytes (file downloads). Bytes are null if not decryptable.</summary>
        public async Task<(HttpStatusCode Status, byte[]? Bytes)> CallRawAsync(string route)
        {
            var seq = ++_seq;
            var data = WebServer.Encrypt(_key!, 0, seq, "req " + route, "{}"u8);
            using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/s/{_sid}/{route}") { Content = new ByteArrayContent(data) };
            req.Headers.Add(WebServer.SeqHeader, seq.ToString());
            var res = await Http.SendAsync(req);
            var bytes = await res.Content.ReadAsByteArrayAsync();
            return (res.StatusCode, WebServer.Decrypt(_key!, 1, seq, "res " + route, bytes));
        }

        public void Dispose() => Http.Dispose();
    }
}
