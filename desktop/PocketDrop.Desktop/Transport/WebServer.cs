using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using PocketDrop.Core;

namespace PocketDrop.Transport
{
    /// <summary>
    /// Serves the browser sender (for iPhone and any phone without the app) and its API.
    /// <para>
    /// Two listeners: the home network (<see cref="AppInfo.HttpPort"/>, HTTPS with this PC's certificate) and, for
    /// sending from anywhere, a loopback-only HTTP port that only the Cloudflare tunnel connects to.
    /// </para>
    /// <para>
    /// Security does not depend on the certificate (phones can't check a home PC's certificate): the page first pairs
    /// with the 6-digit code (SPAKE2), or, from anywhere, uses the secret in the link. Every API call after that is
    /// encrypted and authenticated with AES-GCM using a key only the page and the PC know, so neither someone on the
    /// Wi-Fi nor Cloudflare can read or change the files. See docs/PROTOCOL.md.
    /// </para>
    /// </summary>
    public sealed partial class WebServer : IAsyncDisposable
    {
        /// <summary>Device id the page uses for "send from anywhere" (secret from the link instead of pairing).</summary>
        public const string LinkDeviceId = "link";
        public const string SeqHeader = "X-PD-Seq";
        /// <summary>Largest encrypted request body: the page sends files in 8 MB pieces.</summary>
        public const int MaxBody = 16 * 1024 * 1024 + 1024;
        private const int TagSize = 16;
        /// <summary>Size of one piece when the browser downloads a file the PC is sending it.</summary>
        public const int DownloadChunk = 4 * 1024 * 1024;

        private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
        private static readonly TimeSpan PollWait = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan AbandonAfter = TimeSpan.FromSeconds(50);
        private static readonly TimeSpan SessionIdle = TimeSpan.FromHours(1);
        private static readonly TimeSpan HandshakeLife = TimeSpan.FromSeconds(60);

        private readonly TransferManager _manager;
        private readonly Func<Settings> _settings;
        private readonly Outbox? _outbox;
        private readonly PairingService _pairing;
        private readonly int _lanPort;
        private readonly int _remotePort;
        private readonly Func<string?> _remoteKey;
        private readonly bool _lanTls;
        private readonly ConcurrentDictionary<string, PendingOffer> _pending = new();
        private readonly ConcurrentDictionary<string, WebSession> _sessions = new();
        private readonly ConcurrentDictionary<string, (ServerHandshake H, DateTime Expires)> _handshakes = new();
        private Timer? _sweeper;
        private WebApplication? _app;

        private sealed class PendingOffer
        {
            public required Task<OfferResult> Task;
            public required CancellationTokenSource Cts;
            public long LastSeenTicks = DateTime.UtcNow.Ticks;
        }

        private sealed class WebSession
        {
            public required byte[] Key;
            public required string DeviceId;
            public required string DeviceName;
            public required bool Remote;
            public readonly HashSet<ulong> Seen = new();
            public long LastUsedTicks = DateTime.UtcNow.Ticks;
        }

        /// <param name="lanPort">Port for the home network, or 0 for none.</param>
        /// <param name="remotePort">Loopback port for the tunnel, or 0 for none.</param>
        /// <param name="remoteKey">The secret in the current "from anywhere" link (null = refuse everything on the remote port).</param>
        /// <param name="lanTls">Serve the home-network port over HTTPS (false only in tests).</param>
        /// <param name="outbox">Files the PC is sending to phones (null: nothing to fetch).</param>
        public WebServer(TransferManager manager, Func<Settings> settings, PairingService pairing, int lanPort = AppInfo.HttpPort,
            int remotePort = 0, Func<string?>? remoteKey = null, bool lanTls = true, Outbox? outbox = null)
        {
            _outbox = outbox;
            _manager = manager;
            _settings = settings;
            _pairing = pairing;
            _lanPort = lanPort;
            _remotePort = remotePort;
            _remoteKey = remoteKey ?? (() => null);
            _lanTls = lanTls;
        }

        public int LanPort => _lanPort;
        public int RemotePort => _remotePort;

        public async Task StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                ContentRootPath = AppContext.BaseDirectory,
            });
            builder.Logging.ClearProviders();
            var cert = _lanTls && _lanPort > 0 ? Identity.Certificate : null;
            builder.WebHost.ConfigureKestrel(o =>
            {
                if (_lanPort > 0)
                    o.ListenAnyIP(_lanPort, l => { if (cert != null) l.UseHttps(cert); });
                if (_remotePort > 0) o.Listen(IPAddress.Loopback, _remotePort);
                o.Limits.MaxRequestBodySize = MaxBody;
                o.Limits.MinRequestBodyDataRate = new MinDataRate(1, TimeSpan.FromSeconds(60));
            });

            var app = builder.Build();

            app.Use(async (ctx, next) =>
            {
                ctx.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
                ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
                ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
                ctx.Response.Headers["X-Frame-Options"] = "DENY";
                ctx.Response.Headers["Content-Security-Policy"] =
                    "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; frame-ancestors 'none'";
                await next();
            });

            app.MapGet("/", () => Page("index.html", "text/html; charset=utf-8"));
            // Icons and manifest for "Add to Home Screen" (iPhone) and installable web app (Android).
            app.MapGet("/manifest.webmanifest", () => Page("manifest.webmanifest", "application/manifest+json"));
            foreach (var icon in new[] { "icon.png", "icon-192.png", "icon-512.png", "apple-touch-icon.png" })
                app.MapGet("/" + icon, () => Page(icon, "image/png"));
            // iOS also probes these names on its own.
            app.MapGet("/apple-touch-icon-precomposed.png", () => Page("apple-touch-icon.png", "image/png"));
            app.MapGet("/apple-touch-icon-180x180.png", () => Page("apple-touch-icon.png", "image/png"));
            app.MapGet("/favicon.ico", () => Page("icon-192.png", "image/png"));

            // Public: who is this PC? (The name is also visible on the network through discovery.)
            app.MapGet("/api/hello", (HttpContext ctx) => Results.Json(new
            {
                app = AppInfo.AppName,
                name = _settings().DeviceName,
                id = _settings().DeviceId,
                v = AppInfo.ProtocolVersion,
                remote = IsRemote(ctx),
            }));

            app.MapPost("/api/pair/start", (Func<HttpContext, Task<IResult>>)PairStartAsync);
            app.MapPost("/api/pair/finish", (Func<HttpContext, Task<IResult>>)PairFinishAsync);
            app.MapPost("/api/session", (Func<HttpContext, Task<IResult>>)SessionStartAsync);
            app.MapPost("/api/s/{sid}/{**rest}", (Func<HttpContext, string, string, Task>)SecureAsync);

            await app.StartAsync();
            _app = app;
            _sweeper = new Timer(_ => Sweep(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
            Log.Info($"HTTP{(cert != null ? "S" : "")} listening on {(_lanPort > 0 ? _lanPort.ToString() : "-")} (remote {(_remotePort > 0 ? "127.0.0.1:" + _remotePort : "off")})");
        }

        private bool IsRemote(HttpContext ctx) => _remotePort > 0 && ctx.Connection.LocalPort == _remotePort;

        private static async Task<T?> ReadJsonAsync<T>(HttpContext ctx) where T : class
        {
            try { return await JsonSerializer.DeserializeAsync<T>(ctx.Request.Body, JsonOptions, ctx.RequestAborted); }
            catch (JsonException) { return null; }
        }

        // ---- Pairing (home network only) ---------------------------------------------------------

        private sealed class PairStartRequest
        {
            public string? Id { get; set; }
            public string? Device { get; set; }
            public string? X { get; set; }
        }

        private sealed class PairFinishRequest
        {
            public string? Pid { get; set; }
            public string? Confirm { get; set; }
        }

        private async Task<IResult> PairStartAsync(HttpContext ctx)
        {
            if (IsRemote(ctx)) return Results.Json(new { error = "not_here" }, statusCode: 403);
            var req = await ReadJsonAsync<PairStartRequest>(ctx);
            var id = req?.Id?.Trim();
            if (req == null || string.IsNullOrEmpty(id) || id.Length > 100 || id == LinkDeviceId)
                return Results.Json(new { error = "invalid" }, statusCode: 400);

            ServerHandshake? h;
            string? reason;
            try
            {
                var name = string.IsNullOrWhiteSpace(req.Device) ? GuessDevice(ctx) : req.Device.Trim();
                h = _pairing.Begin(id, name, "browser", req.X ?? "", _settings().DeviceId, "web", out reason);
            }
            catch (InvalidDataException)
            {
                return Results.Json(new { error = "invalid" }, statusCode: 400);
            }
            if (h == null) return Results.Json(new { error = reason }, statusCode: 403);

            var pid = Spake2.Hex(RandomNumberGenerator.GetBytes(16));
            _handshakes[pid] = (h, DateTime.UtcNow + HandshakeLife);
            return Results.Json(new { pid, y = h.ServerMessageHex, confirm = h.ServerConfirmHex });
        }

        private async Task<IResult> PairFinishAsync(HttpContext ctx)
        {
            if (IsRemote(ctx)) return Results.Json(new { error = "not_here" }, statusCode: 403);
            var req = await ReadJsonAsync<PairFinishRequest>(ctx);
            if (req?.Pid == null || !_handshakes.TryRemove(req.Pid, out var entry) || entry.Expires < DateTime.UtcNow)
                return Results.Json(new { ok = false, error = "expired" });
            var device = entry.H.Finish(req.Confirm);
            return device == null
                ? Results.Json(new { ok = false, error = "wrong_code" })
                : Results.Json(new { ok = true, name = _settings().DeviceName });
        }

        // ---- Sessions ----------------------------------------------------------------------------

        private sealed class SessionRequest
        {
            public string? Id { get; set; }
            public string? Nonce { get; set; }
        }

        /// <summary>The secret shared with "send from anywhere" pages: derived from the key in the link.</summary>
        public static byte[] LinkSecret(string key) => SHA256.HashData(Encoding.UTF8.GetBytes("PocketDrop-link-v1|" + key));

        private async Task<IResult> SessionStartAsync(HttpContext ctx)
        {
            var req = await ReadJsonAsync<SessionRequest>(ctx);
            byte[] clientNonce;
            try { clientNonce = Convert.FromHexString(req?.Nonce ?? ""); }
            catch (FormatException) { clientNonce = Array.Empty<byte>(); }
            if (req?.Id == null || clientNonce.Length != 16) return Results.Json(new { error = "invalid" }, statusCode: 400);

            byte[] secret;
            string name;
            var remote = IsRemote(ctx);
            if (remote)
            {
                var key = _remoteKey();
                if (req.Id != LinkDeviceId || string.IsNullOrEmpty(key)) return Results.Json(new { error = "key" }, statusCode: 401);
                secret = LinkSecret(key);
                name = GuessDevice(ctx);
            }
            else
            {
                var device = req.Id == LinkDeviceId ? null : _pairing.Find(req.Id);
                if (device == null) return Results.Json(new { error = "not_paired" }, statusCode: 401);
                _pairing.Touch(device);
                secret = device.SecretBytes;
                name = device.Name;
            }

            var serverNonce = RandomNumberGenerator.GetBytes(16);
            var sid = Spake2.Hex(RandomNumberGenerator.GetBytes(16));
            _sessions[sid] = new WebSession
            {
                Key = Spake2.SessionKey(secret, clientNonce, serverNonce, req.Id),
                DeviceId = req.Id,
                DeviceName = name,
                Remote = remote,
            };
            // A wrong secret is noticed on the first encrypted call (it can't be decrypted).
            return Results.Json(new { sid, nonce = Spake2.Hex(serverNonce) });
        }

        // ---- Encrypted calls ---------------------------------------------------------------------

        private static byte[] Nonce(uint direction, ulong seq)
        {
            var iv = new byte[12];
            BinaryPrimitives.WriteUInt32BigEndian(iv, direction);
            BinaryPrimitives.WriteUInt64BigEndian(iv.AsSpan(4), seq);
            return iv;
        }

        public static byte[] Encrypt(byte[] key, uint direction, ulong seq, string aad, ReadOnlySpan<byte> plain)
        {
            var output = new byte[plain.Length + TagSize];
            using var gcm = new AesGcm(key, TagSize);
            gcm.Encrypt(Nonce(direction, seq), plain, output.AsSpan(0, plain.Length), output.AsSpan(plain.Length),
                Encoding.UTF8.GetBytes(aad));
            return output;
        }

        /// <returns>null if the data was changed or made with another key.</returns>
        public static byte[]? Decrypt(byte[] key, uint direction, ulong seq, string aad, ReadOnlySpan<byte> data)
        {
            if (data.Length < TagSize) return null;
            var plain = new byte[data.Length - TagSize];
            try
            {
                using var gcm = new AesGcm(key, TagSize);
                gcm.Decrypt(Nonce(direction, seq), data[..plain.Length], data[plain.Length..], plain, Encoding.UTF8.GetBytes(aad));
                return plain;
            }
            catch (CryptographicException)
            {
                return null;
            }
        }

        /// <summary>Result of an encrypted call: HTTP status and an object sent back as encrypted JSON.</summary>
        /// <param name="Raw">Bytes to send (encrypted) instead of JSON, for file downloads.</param>
        private readonly record struct Reply(int Status, object Body, byte[]? Raw = null);

        private static Reply Ok(object body) => new(200, body);

        private async Task SecureAsync(HttpContext ctx, string sid, string rest)
        {
            if (!_sessions.TryGetValue(sid, out var session) || session.Remote != IsRemote(ctx))
            {
                ctx.Response.StatusCode = 401;
                await ctx.Response.WriteAsJsonAsync(new { error = "session" });
                return;
            }
            if (!ulong.TryParse(ctx.Request.Headers[SeqHeader], out var seq))
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(new { error = "seq" });
                return;
            }
            lock (session.Seen)
            {
                // Each call number may be used once, so a recorded call can't be played again.
                if (!session.Seen.Add(seq)) seq = 0;
                if (session.Seen.Count > 100_000) session.Seen.Clear();
            }
            if (seq == 0)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(new { error = "replay" });
                return;
            }
            Interlocked.Exchange(ref session.LastUsedTicks, DateTime.UtcNow.Ticks);

            var route = rest + ctx.Request.QueryString.Value;
            byte[] body;
            try
            {
                body = await ReadBodyAsync(ctx.Request, ctx.RequestAborted);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or Microsoft.AspNetCore.Http.BadHttpRequestException)
            {
                ctx.Abort();
                return;
            }
            var plain = Decrypt(session.Key, 0, seq, "req " + route, body);
            if (plain == null)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(new { error = "crypto" });
                return;
            }

            Reply reply;
            try
            {
                reply = await DispatchAsync(ctx, session, rest, plain);
            }
            catch (Exception ex)
            {
                Log.Error($"Web call {rest} failed", ex);
                reply = new Reply(500, new { ok = false, error = "failed" });
            }

            var payload = reply.Raw ?? JsonSerializer.SerializeToUtf8Bytes(reply.Body);
            var encrypted = Encrypt(session.Key, 1, seq, "res " + route, payload);
            ctx.Response.StatusCode = reply.Status;
            ctx.Response.ContentType = "application/octet-stream";
            ctx.Response.Headers.CacheControl = "no-store";
            await ctx.Response.Body.WriteAsync(encrypted, ctx.RequestAborted);
        }

        private static async Task<byte[]> ReadBodyAsync(HttpRequest request, CancellationToken ct)
        {
            if (request.ContentLength is long length)
            {
                if (length > MaxBody) throw new IOException("Request too large.");
                var buffer = new byte[length];
                var read = 0;
                while (read < length)
                {
                    var n = await request.Body.ReadAsync(buffer.AsMemory(read), ct);
                    if (n <= 0) throw new IOException("The phone stopped sending.");
                    read += n;
                }
                return buffer;
            }
            using var ms = new MemoryStream();
            await request.Body.CopyToAsync(ms, ct);
            if (ms.Length > MaxBody) throw new IOException("Request too large.");
            return ms.ToArray();
        }

        private Task<Reply> DispatchAsync(HttpContext ctx, WebSession session, string rest, byte[] plain)
        {
            var parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
            switch (parts)
            {
                case ["ping"]:
                    return Task.FromResult(Ok(new { ok = true }));
                case ["folders"]:
                    return Task.FromResult(Ok(new { folders = ReceiveFolders.List(_manager.BaseFolder) }));
                case ["offer"]:
                    return OfferAsync(ctx, session, plain);
                case ["offer", var ticket]:
                    return PollOfferAsync(ctx, ticket);
                case ["offer", var ticket, "cancel"]:
                    CancelPending(ticket);
                    return Task.FromResult(Ok(new { ok = true }));
                case ["upload", var id, var index] when int.TryParse(index, out var i):
                    return UploadAsync(ctx, id, i, plain);
                case ["finish", var id]:
                    return Task.FromResult(Finish(id));
                case ["cancel", var id]:
                    _manager.Find(id)?.Fail("Cancelled on the phone.");
                    return Task.FromResult(Ok(new { ok = true }));
                case ["outbox"]:
                    return Task.FromResult(Ok(new { files = _outbox?.For(session.DeviceId) ?? Array.Empty<OutboxEntry>() }));
                case ["outbox", "get", var id]:
                    return DownloadAsync(ctx, session, id);
                case ["outbox", "got", var id]:
                    _outbox?.MarkDelivered(session.DeviceId, id);
                    return Task.FromResult(Ok(new { ok = true }));
                default:
                    return Task.FromResult(new Reply(404, new { error = "not_found" }));
            }
        }

        // ---- Files the PC is sending to this phone -------------------------------------------
        //
        // The page downloads a file in pieces (?offset=…, up to DownloadChunk bytes each), each one encrypted like any
        // other answer, then says "got" so the PC takes it off the list.

        private async Task<Reply> DownloadAsync(HttpContext ctx, WebSession session, string id)
        {
            var item = _outbox?.Find(session.DeviceId, id);
            if (item == null) return new Reply(404, new { error = "not_found" });
            if (!long.TryParse(ctx.Request.Query["offset"], out var offset)) offset = 0;
            try
            {
                await using var file = new FileStream(item.Path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);
                if (offset < 0 || offset > file.Length) return new Reply(400, new { error = "invalid" });
                file.Position = offset;
                var piece = new byte[(int)Math.Min(DownloadChunk, file.Length - offset)];
                var read = 0;
                while (read < piece.Length)
                {
                    var n = await file.ReadAsync(piece.AsMemory(read), ctx.RequestAborted);
                    if (n <= 0) return new Reply(409, new { error = "changed" });
                    read += n;
                }
                return new Reply(200, new { }, piece);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Info($"Outbox: cannot read \"{item.Path}\": {ex.Message}");
                return new Reply(404, new { error = "not_found" });
            }
        }

        // ---- Offers --------------------------------------------------------------------------
        //
        // The PC waits up to two minutes for the user to accept. Cloudflare drops requests that take longer than
        // 100 seconds, so the browser sends the offer with ?wait=0 and then polls for the answer.

        private async Task<Reply> OfferAsync(HttpContext ctx, WebSession session, byte[] plain)
        {
            TransferOffer? offer;
            try { offer = JsonSerializer.Deserialize<TransferOffer>(plain, JsonOptions); }
            catch (JsonException) { offer = null; }
            if (offer == null) return new Reply(400, new { accepted = false, reason = "invalid" });

            offer.Transport = session.Remote ? "Internet" : "Browser";
            offer.Device = session.DeviceName.Length > 60 ? session.DeviceName[..60] : session.DeviceName;

            if (ctx.Request.Query["wait"] == "0")
            {
                var ticket = Guid.NewGuid().ToString("N");
                var cts = new CancellationTokenSource();
                _pending[ticket] = new PendingOffer { Task = _manager.OfferAsync(offer, cts.Token), Cts = cts };
                return Ok(new { pending = true, ticket });
            }

            return OfferJson(await _manager.OfferAsync(offer, ctx.RequestAborted));
        }

        private async Task<Reply> PollOfferAsync(HttpContext ctx, string ticket)
        {
            if (!_pending.TryGetValue(ticket, out var p)) return Ok(new { accepted = false, reason = "timeout" });
            Interlocked.Exchange(ref p.LastSeenTicks, DateTime.UtcNow.Ticks);

            try { await p.Task.WaitAsync(PollWait, ctx.RequestAborted); }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { }
            catch (Exception) when (p.Task.IsCompleted) { /* reported below */ }

            Interlocked.Exchange(ref p.LastSeenTicks, DateTime.UtcNow.Ticks);
            if (!p.Task.IsCompleted || ctx.RequestAborted.IsCancellationRequested) return Ok(new { pending = true });

            _pending.TryRemove(ticket, out _);
            p.Cts.Dispose();
            OfferResult result;
            try { result = await p.Task; }
            catch (Exception ex)
            {
                Log.Error("Offer failed", ex);
                return Ok(new { accepted = false, reason = "failed" });
            }
            return OfferJson(result);
        }

        private void CancelPending(string ticket)
        {
            if (!_pending.TryRemove(ticket, out var p)) return;
            try { p.Cts.Cancel(); } catch (ObjectDisposedException) { }
            // Accepted just before the phone gave up: nobody will send the files.
            _ = p.Task.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && t.Result.Session is { } s) s.Fail("Cancelled on the phone.");
                p.Cts.Dispose();
            }, TaskScheduler.Default);
        }

        /// <summary>
        /// The phone stopped asking (closed the page, lost the signal): withdraw the question on the PC.
        /// Also forgets old sessions and pairing attempts.
        /// </summary>
        private void Sweep()
        {
            var now = DateTime.UtcNow.Ticks;
            foreach (var (ticket, p) in _pending)
            {
                if (now - Interlocked.Read(ref p.LastSeenTicks) > AbandonAfter.Ticks)
                {
                    Log.Info("The phone stopped waiting for an answer");
                    CancelPending(ticket);
                }
            }
            foreach (var (sid, s) in _sessions)
                if (now - Interlocked.Read(ref s.LastUsedTicks) > SessionIdle.Ticks) _sessions.TryRemove(sid, out _);
            foreach (var (pid, h) in _handshakes)
                if (h.Expires < DateTime.UtcNow) _handshakes.TryRemove(pid, out _);
        }

        private static Reply OfferJson(OfferResult result)
        {
            if (!result.Accepted) return Ok(new { accepted = false, reason = result.ReasonCode });
            var s = result.Session!;
            return Ok(new { accepted = true, id = s.Id, folder = s.FolderName });
        }

        // ---- Files ---------------------------------------------------------------------------

        /// <summary>
        /// One piece of a file: /upload/{id}/{index}?offset=N, the decrypted bytes are the piece.
        /// </summary>
        private async Task<Reply> UploadAsync(HttpContext ctx, string id, int index, byte[] piece)
        {
            var session = _manager.Find(id);
            if (session == null) return new Reply(409, new { ok = false, error = "cancelled" });
            if (index < 0 || index >= session.Offer.Files.Count) return new Reply(400, new { ok = false, error = "invalid" });
            if (!long.TryParse(ctx.Request.Query["offset"], out var offset)) return new Reply(400, new { ok = false, error = "invalid" });

            try
            {
                using var source = new MemoryStream(piece, writable: false);
                var complete = await session.ReceiveChunkAsync(index, offset, piece.Length, source, ctx.RequestAborted);
                return Ok(new { ok = true, complete });
            }
            catch (Exception ex)
            {
                Log.Info($"Piece {index}@{offset} failed: {ex.Message}");
                if (session.State != SessionState.Receiving)
                    return new Reply(409, new { ok = false, error = session.State == SessionState.Cancelled ? "cancelled" : "failed" });
                // The phone may send the piece again; the session gives up by itself if it never does.
                return new Reply(503, new { ok = false, error = "retry" });
            }
        }

        private Reply Finish(string id)
        {
            var session = _manager.Find(id);
            if (session == null) return new Reply(409, new { ok = false, error = "cancelled" });
            if (!session.AllDone) return new Reply(400, new { ok = false, error = "incomplete" });
            session.Complete();
            return Ok(new { ok = true, saved = session.SavedCount, folder = session.FolderName });
        }

        private static string GuessDevice(HttpContext ctx)
        {
            var ua = ctx.Request.Headers.UserAgent.ToString();
            if (ua.Contains("iPhone", StringComparison.OrdinalIgnoreCase)) return "iPhone";
            if (ua.Contains("iPad", StringComparison.OrdinalIgnoreCase)) return "iPad";
            if (ua.Contains("Android", StringComparison.OrdinalIgnoreCase)) return "Android";
            var ip = ctx.Connection.RemoteIpAddress;
            return ip == null || IPAddress.IsLoopback(ip) ? "Browser" : ip.ToString();
        }

        private static IResult Page(string name, string contentType)
        {
            var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Web/" + name);
            return stream == null ? Results.NotFound() : Results.Stream(stream, contentType);
        }

        public async ValueTask DisposeAsync()
        {
            _sweeper?.Dispose();
            foreach (var ticket in _pending.Keys) CancelPending(ticket);
            if (_app != null)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await _app.StopAsync(cts.Token); } catch { }
                await _app.DisposeAsync();
            }
        }
    }
}
