using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PocketDrop.Core;
using PocketDrop.Transport;
using Xunit;

namespace PocketDrop.Tests
{
    internal sealed class FakeUi : IReceiverUi
    {
        public bool Accept { get; set; } = true;
        public int Asked;
        public TaskCompletionSource<ReceiveSession> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> ConfirmAsync(TransferOffer offer, string folderName, CancellationToken ct)
        {
            Interlocked.Increment(ref Asked);
            return Task.FromResult(Accept);
        }

        public void TransferStarted(ReceiveSession session) { }
        public void TransferFinished(ReceiveSession session) => Finished.TrySetResult(session);
    }

    public sealed class TransferTests : IDisposable
    {
        private const string Code = "246810";
        private readonly string _base = Path.Combine(Path.GetTempPath(), "pocketdrop-tests-" + Guid.NewGuid().ToString("N"));
        private readonly string _state;
        private readonly Settings _settings;
        private readonly PairingService _pairing;
        private readonly Outbox _outbox;

        public TransferTests()
        {
            _settings = new Settings { BaseFolder = _base, DeviceName = "TEST-PC", DeviceId = "pc-test" };
            _state = Path.Combine(Path.GetTempPath(), "pocketdrop-state-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_state);
            Identity.UseForTests(Path.Combine(_state, "identity.pfx"));
            _pairing = new PairingService(Path.Combine(_state, "devices.json"));
            _outbox = new Outbox(Path.Combine(_state, "outbox.json"));
        }

        public void Dispose()
        {
            try { Directory.Delete(_base, true); } catch { }
            try { Directory.Delete(_state, true); } catch { }
        }

        private static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        private TcpTransport StartTcp(TransferManager manager, out int port)
        {
            port = FreePort();
            var tcp = new TcpTransport(new StreamProtocolHandler(manager, () => _settings, _pairing, _outbox), port);
            tcp.Start();
            return tcp;
        }

        // ---- PC → phone (outbox) --------------------------------------------------------------------

        private static async Task<byte[]> ReadBytesAsync(Stream s, long count)
        {
            var buffer = new byte[count];
            var offset = 0;
            while (offset < count)
            {
                var read = await s.ReadAsync(buffer.AsMemory(offset));
                Assert.True(read > 0, "The PC closed the connection.");
                offset += read;
            }
            return buffer;
        }

        [Fact]
        public async Task Outbox_files_are_listed_downloaded_resumed_and_removed()
        {
            var ui = new FakeUi();
            var manager = new TransferManager(() => _settings, ui);
            using var tcp = StartTcp(manager, out var port);
            _pairing.StartWithCode(Code);

            var src = Path.Combine(_state, "to-phone");
            Directory.CreateDirectory(src);
            var photo = Path.Combine(src, "Снимка 1.jpg");
            var video = Path.Combine(src, "video.mp4");
            var photoBytes = Encoding.UTF8.GetBytes("pretend this is a photo");
            var videoBytes = new byte[2_000_000];
            new Random(3).NextBytes(videoBytes);
            File.WriteAllBytes(photo, photoBytes);
            File.WriteAllBytes(video, videoBytes);

            // Folders and missing files are skipped; the other phone's file stays hidden from phone-1.
            Assert.Equal(2, _outbox.Add("phone-1", new[] { photo, video, src, Path.Combine(src, "nope.txt") }).Count);
            var forOther = _outbox.Add("phone-2", new[] { photo }).Single();

            await using (var stranger = new StreamTestClient("phone-1"))
            {
                await stranger.ConnectAsync(port);
                await stranger.SendAsync(new { type = "outbox" }); // not logged in
                Assert.Equal("not_paired", (string?)(await stranger.ReceiveAsync())["message"]);
            }

            byte[] secret;
            await using (var p = new StreamTestClient("phone-1"))
            {
                await p.ConnectAsync(port);
                secret = (await p.PairAsync(Code))!;
                Assert.NotNull(secret);
            }

            await using (var p = new StreamTestClient("phone-1"))
            {
                await p.ConnectAsync(port);
                Assert.True(await p.AuthAsync(secret));

                await p.SendAsync(new { type = "outbox" });
                var list = await p.ReceiveAsync();
                Assert.Equal("outbox", (string?)list["type"]);
                var files = list["files"]!.AsArray();
                Assert.Equal(2, files.Count);
                Assert.Equal("Снимка 1.jpg", (string?)files[0]!["name"]);
                Assert.Equal(photoBytes.Length, (long)files[0]!["size"]!);
                Assert.Equal(videoBytes.Length, (long)files[1]!["size"]!);
                var photoId = (string)files[0]!["id"]!;
                var videoId = (string)files[1]!["id"]!;

                // Whole file.
                await p.SendAsync(new { type = "get", id = photoId, offset = 0 });
                var head = await p.ReceiveAsync();
                Assert.Equal("file", (string?)head["type"]);
                Assert.Equal("Снимка 1.jpg", (string?)head["name"]);
                Assert.Equal(photoBytes.Length, (long)head["size"]!);
                Assert.Equal(photoBytes, await ReadBytesAsync(p.S, photoBytes.Length));

                // Continue an interrupted download from byte 1 000 000.
                await p.SendAsync(new { type = "get", id = videoId, offset = 1_000_000 });
                head = await p.ReceiveAsync();
                Assert.Equal(1_000_000, (long)head["offset"]!);
                Assert.Equal(videoBytes[1_000_000..], await ReadBytesAsync(p.S, videoBytes.Length - 1_000_000));

                // Unknown ids, the other phone's file and a bad offset get nothing.
                await p.SendAsync(new { type = "get", id = "nope" });
                Assert.Equal("not_found", (string?)(await p.ReceiveAsync())["reason"]);
                await p.SendAsync(new { type = "get", id = forOther.Id });
                Assert.Equal("not_found", (string?)(await p.ReceiveAsync())["reason"]);
                await p.SendAsync(new { type = "get", id = videoId, offset = videoBytes.Length + 1 });
                Assert.Equal("invalid", (string?)(await p.ReceiveAsync())["reason"]);

                // Saved on the phone: gone from the list. A deleted file disappears too.
                await p.SendAsync(new { type = "got", id = photoId });
                Assert.Equal("got_ok", (string?)(await p.ReceiveAsync())["type"]);
                File.Delete(video);
                await p.SendAsync(new { type = "outbox" });
                Assert.Empty((await p.ReceiveAsync())["files"]!.AsArray());
            }

            // The list is saved: only the other phone's file is left, also after a restart.
            Assert.Equal(new[] { forOther.Id }, new Outbox(Path.Combine(_state, "outbox.json")).Items.Select(i => i.Id));
            _outbox.RemoveForDevice("phone-2");
            Assert.Empty(new Outbox(Path.Combine(_state, "outbox.json")).Items);
        }

        [Fact]
        public async Task Web_outbox_downloads_in_encrypted_pieces()
        {
            var manager = new TransferManager(() => _settings, new FakeUi());
            var port = FreePort();
            await using var web = await StartWeb(manager, port);
            using var c = new WebTestClient($"http://127.0.0.1:{port}");
            _pairing.StartWithCode(Code);
            var (secret, _) = await c.PairAsync(Code);
            Assert.Equal(HttpStatusCode.OK, await c.StartSessionAsync(secret!));

            var src = Path.Combine(_state, "to-browser");
            Directory.CreateDirectory(src);
            var path = Path.Combine(src, "big.bin");
            var bytes = new byte[WebServer.DownloadChunk + 1_000_000]; // two pieces
            new Random(5).NextBytes(bytes);
            File.WriteAllBytes(path, bytes);
            var item = _outbox.Add(c.Id, new[] { path }).Single();
            var other = _outbox.Add("someone-else", new[] { path }).Single();

            var (status, list) = await c.CallAsync("outbox");
            Assert.Equal(HttpStatusCode.OK, status);
            var files = list!["files"]!.AsArray();
            Assert.Single(files);
            Assert.Equal("big.bin", (string?)files[0]!["name"]);
            Assert.Equal(bytes.Length, (long)files[0]!["size"]!);

            var (s1, p1) = await c.CallRawAsync($"outbox/get/{item.Id}?offset=0");
            Assert.Equal(HttpStatusCode.OK, s1);
            Assert.Equal(WebServer.DownloadChunk, p1!.Length);
            var (s2, p2) = await c.CallRawAsync($"outbox/get/{item.Id}?offset={p1.Length}");
            Assert.Equal(HttpStatusCode.OK, s2);
            Assert.Equal(bytes, p1.Concat(p2!).ToArray());

            // Another device's file can't be fetched.
            Assert.Equal(HttpStatusCode.NotFound, (await c.CallAsync($"outbox/get/{other.Id}?offset=0")).Status);

            Assert.Equal(HttpStatusCode.OK, (await c.CallAsync($"outbox/got/{item.Id}")).Status);
            Assert.Empty((await c.CallAsync("outbox")).Json!["files"]!.AsArray());
            Assert.Equal(new[] { other.Id }, _outbox.Items.Select(i => i.Id));
        }

        // ---- Pairing math -------------------------------------------------------------------------

        [Fact]
        public void Spake2_matches_the_reference_values()
        {
            // Same values as the Python reference, the Android test and the web page test (docs/PROTOCOL.md).
            var x = BigInteger.Parse("0e1efec2c532788712ac6dfa033a6630a5c2b2c710534840d1397054ad7a2d710ab3", System.Globalization.NumberStyles.HexNumber);
            var y = BigInteger.Parse("01873379ba25551041ca49d5dea2d5e780fa6cd45248efc229d6a06b15d8f3e551019e", System.Globalization.NumberStyles.HexNumber);
            var w = Spake2.PasswordScalar("483920");
            Assert.StartsWith("745e9a066783a4d1744da96f578d75cd", Spake2.ToHex(Spake2.M));
            Assert.StartsWith("e952cca7a5b141d0998cc6d28fea17e2", Spake2.ToHex(Spake2.N));

            var xMsg = Spake2.ClientMessage(x, w);
            var yMsg = Spake2.ServerMessage(y, w);
            Assert.StartsWith("8379f642c328b81511735487f88d59b7", Spake2.ToHex(xMsg));
            var kClient = Spake2.ClientSharedKey(x, w, yMsg);
            var kServer = Spake2.ServerSharedKey(y, w, xMsg);
            Assert.Equal(kClient, kServer);

            var keys = Spake2.DeriveKeys("phone-1", "pc-1", xMsg, yMsg, kClient, w, "web");
            Assert.Equal("207ced66d6ed12dc983f68dfa25085e4e2efb9ca9afa26f57da0b1d8a110cf7e", Spake2.Hex(keys.Transcript));
            Assert.Equal("1c1a9e2935afaa1696dab56bb55e85be5363e69b0d72b5013fbc43116dba26cf", Spake2.Hex(keys.ServerConfirm));
            Assert.Equal("7c7c94a1f9666b4132612db9acd69a7e4f87767900166bfe3ec60146eb1f4f4d", Spake2.Hex(keys.ClientConfirm));
            Assert.Equal("67bcac175fd6c0c8696ee50da700de3e9313f2b1b655496d28b6ab12c03aefa4", Spake2.Hex(keys.Secret));

            const string challenge = "00112233445566778899aabbccddeeff";
            var proof = Spake2.Hex(Spake2.AuthProof(keys.Secret, challenge, "web"));
            Assert.Equal("8d8437afe092f0f35a3d8973ec2ee7b5739a8604fac04e2a42f5e73217d9f009", proof);
            Assert.Equal("89d48d96da698d28740ac57c1cf811d6682e584d3ac10a188d5147d4ddb82c47",
                Spake2.Hex(Spake2.AuthServerProof(keys.Secret, challenge, "web", proof)));
            var nc = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
            var ns = Enumerable.Range(16, 16).Select(i => (byte)i).ToArray();
            Assert.Equal("aeffa888b59d89571ecd1ead548e928322a73939af99955f9c927e20a0960248",
                Spake2.Hex(Spake2.SessionKey(keys.Secret, nc, ns, "phone-1")));
        }

        [Fact]
        public void Spake2_with_a_wrong_code_gives_different_keys()
        {
            var x = Spake2.RandomScalar();
            var y = Spake2.RandomScalar();
            var xMsg = Spake2.ClientMessage(x, Spake2.PasswordScalar("111111"));
            var yMsg = Spake2.ServerMessage(y, Spake2.PasswordScalar("222222"));
            Assert.NotEqual(Spake2.ClientSharedKey(x, Spake2.PasswordScalar("111111"), yMsg),
                Spake2.ServerSharedKey(y, Spake2.PasswordScalar("222222"), xMsg));
            Assert.Throws<InvalidDataException>(() => Spake2.ParseElement(Spake2.ToHex(BigInteger.One)));
            Assert.Throws<InvalidDataException>(() => Spake2.ParseElement("00"));
        }

        // ---- Wi-Fi (TLS stream) ---------------------------------------------------------------------

        [Fact]
        public async Task Tcp_unpaired_phone_is_refused_before_the_pc_asks()
        {
            var ui = new FakeUi();
            var manager = new TransferManager(() => _settings, ui);
            using var tcp = StartTcp(manager, out var port);
            await using var c = new StreamTestClient();
            await c.ConnectAsync(port);
            Assert.Equal(Identity.Fingerprint, c.Fingerprint);

            await c.SendAsync(new { type = "offer", folder = new { mode = "new", name = "X" }, files = new[] { new { name = "a", size = 1 } } });
            var reply = await c.ReceiveAsync();
            Assert.Equal("reject", (string?)reply["type"]);
            Assert.Equal("not_paired", (string?)reply["reason"]);
            Assert.Equal(0, ui.Asked);

            // Logging in with a made-up secret doesn't work either.
            await using var d = new StreamTestClient();
            await d.ConnectAsync(port);
            Assert.False(await d.AuthAsync(new byte[32]));
            Assert.Equal("not_paired", (string?)d.LastReply!["reason"]);
        }

        [Fact]
        public async Task Tcp_pairing_needs_the_code_and_stops_after_too_many_tries()
        {
            var manager = new TransferManager(() => _settings, new FakeUi());
            using var tcp = StartTcp(manager, out var port);

            // Pairing is not open.
            await using (var c = new StreamTestClient())
            {
                await c.ConnectAsync(port);
                Assert.Null(await c.PairAsync(Code));
                Assert.Equal("not_pairing", (string?)c.LastReply!["reason"]);
            }

            _pairing.StartWithCode(Code);
            for (var i = 0; i < PairingService.MaxAttempts; i++)
            {
                await using var c = new StreamTestClient();
                await c.ConnectAsync(port);
                Assert.Null(await c.PairAsync("000000"));
                Assert.Equal("wrong_code_detected_by_phone", (string?)c.LastReply!["type"]);
            }
            await using (var c = new StreamTestClient())
            {
                await c.ConnectAsync(port);
                Assert.Null(await c.PairAsync(Code)); // even the right code: too late
                Assert.Equal("too_many", (string?)c.LastReply!["reason"]);
            }
            Assert.Null(_pairing.ActiveCode);
            Assert.Empty(_pairing.Devices);
        }

        [Fact]
        public async Task Tcp_full_transfer_saves_files_with_safe_names()
        {
            var ui = new FakeUi();
            var manager = new TransferManager(() => _settings, ui);
            using var tcp = StartTcp(manager, out var port);
            _pairing.StartWithCode(Code);

            byte[] secret;
            await using (var p = new StreamTestClient())
            {
                await p.ConnectAsync(port);
                secret = (await p.PairAsync(Code))!;
                Assert.NotNull(secret);
            }
            Assert.Single(_pairing.Devices);
            Assert.Null(_pairing.ActiveCode); // one code, one phone

            var a = Encoding.UTF8.GetBytes("hello world");
            var b = new byte[3_000_000];
            new Random(1).NextBytes(b);

            await using var c = new StreamTestClient();
            await c.ConnectAsync(port);
            Assert.Equal("TEST-PC", (string?)c.Hello!["name"]);
            Assert.True(await c.AuthAsync(secret));

            await c.SendAsync(new
            {
                type = "offer",
                folder = new { mode = "new", name = "../Trip" },
                files = new object[]
                {
                    new { name = "../../evil.txt", size = a.Length },
                    new { name = "big.bin", size = b.Length, modified = 1_700_000_000_000L },
                    new { name = "empty.txt", size = 0 },
                },
            });
            var accept = await c.ReceiveAsync();
            Assert.Equal("accept", (string?)accept["type"]);
            Assert.Equal("Trip", (string?)accept["folder"]);

            await c.S.WriteAsync(a);
            await c.S.WriteAsync(b);
            await c.S.FlushAsync();
            var done = await c.ReceiveAsync();
            Assert.Equal("done", (string?)done["type"]);
            Assert.Equal(3, (int?)done["saved"]);

            var folder = Path.Combine(_base, "Trip");
            Assert.Equal(a, await File.ReadAllBytesAsync(Path.Combine(folder, "evil.txt")));
            Assert.Equal(b, await File.ReadAllBytesAsync(Path.Combine(folder, "big.bin")));
            Assert.Equal(0, new FileInfo(Path.Combine(folder, "empty.txt")).Length);
            Assert.Equal(2023, File.GetLastWriteTimeUtc(Path.Combine(folder, "big.bin")).Year);
            Assert.False(File.Exists(Path.Combine(_base, "..", "evil.txt")));

            var session = await ui.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(SessionState.Completed, session.State);
            Assert.Equal("Test Phone", session.Offer.Device);

            await c.SendAsync(new { type = "list_folders" });
            var folders = await c.ReceiveAsync();
            Assert.Contains("Trip", folders["folders"]!.AsArray().Select(f => (string?)f!["name"]));

            await c.SendAsync(new
            {
                type = "offer",
                folder = new { mode = "existing", name = "Trip" },
                files = new object[] { new { name = "evil.txt", size = a.Length } },
            });
            Assert.Equal("accept", (string?)(await c.ReceiveAsync())["type"]);
            await c.S.WriteAsync(a);
            await c.S.FlushAsync();
            Assert.Equal("done", (string?)(await c.ReceiveAsync())["type"]);
            Assert.True(File.Exists(Path.Combine(folder, "evil (1).txt")));
        }

        [Fact]
        public async Task Tcp_proof_for_another_certificate_is_refused()
        {
            // Someone in the middle with their own certificate can't reuse the phone's login.
            var manager = new TransferManager(() => _settings, new FakeUi());
            using var tcp = StartTcp(manager, out var port);
            _pairing.StartWithCode(Code);
            byte[] secret;
            await using (var p = new StreamTestClient())
            {
                await p.ConnectAsync(port);
                secret = (await p.PairAsync(Code))!;
            }

            await using var c = new StreamTestClient();
            await c.ConnectAsync(port);
            var proof = Spake2.Hex(Spake2.AuthProof(secret, (string)c.Hello!["challenge"]!, Identity.TlsBinding(new string('a', 64))));
            await c.SendAsync(new { type = "auth", id = c.Id, proof });
            Assert.Equal("auth_error", (string?)(await c.ReceiveAsync())["type"]);
        }

        [Fact]
        public async Task Tcp_declined_offer_is_rejected()
        {
            var ui = new FakeUi { Accept = false };
            var manager = new TransferManager(() => _settings, ui);
            using var tcp = StartTcp(manager, out var port);
            _pairing.StartWithCode(Code);

            await using var c = new StreamTestClient();
            await c.ConnectAsync(port);
            Assert.NotNull(await c.PairAsync(Code)); // pairing also logs this connection in
            await c.SendAsync(new { type = "offer", folder = new { mode = "new", name = "X" }, files = new[] { new { name = "a", size = 1 } } });
            var reply = await c.ReceiveAsync();
            Assert.Equal("reject", (string?)reply["type"]);
            Assert.Equal("declined", (string?)reply["reason"]);
            Assert.False(Directory.Exists(Path.Combine(_base, "X")));
        }

        [Fact]
        public async Task Tcp_disconnect_mid_file_deletes_partial_file_and_keeps_finished_ones()
        {
            var ui = new FakeUi();
            var manager = new TransferManager(() => _settings, ui);
            using var tcp = StartTcp(manager, out var port);
            _pairing.StartWithCode(Code);

            await using (var c = new StreamTestClient())
            {
                await c.ConnectAsync(port);
                Assert.NotNull(await c.PairAsync(Code));
                await c.SendAsync(new
                {
                    type = "offer",
                    folder = new { mode = "new", name = "Cut" },
                    files = new[] { new { name = "one.txt", size = 3 }, new { name = "two.txt", size = 1000 } },
                });
                Assert.Equal("accept", (string?)(await c.ReceiveAsync())["type"]);
                await c.S.WriteAsync(Encoding.ASCII.GetBytes("abc"));
                await c.S.WriteAsync(new byte[10]);
                await c.S.FlushAsync();
                await Task.Delay(200);
            }

            var session = await ui.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(SessionState.Failed, session.State);
            Assert.True(File.Exists(Path.Combine(_base, "Cut", "one.txt")));
            Assert.False(File.Exists(Path.Combine(_base, "Cut", "two.txt")));

            var again = await manager.OfferAsync(new TransferOffer { Files = { new OfferedFile { Name = "x", Size = 1 } } }, CancellationToken.None);
            Assert.True(again.Accepted);
        }

        [Fact]
        public async Task Tcp_old_unencrypted_phone_gets_nothing()
        {
            var ui = new FakeUi();
            var manager = new TransferManager(() => _settings, ui);
            using var tcp = StartTcp(manager, out var port);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            var s = client.GetStream();
            await s.WriteAsync(new byte[] { 0, 0, 0, 2, (byte)'{', (byte)'}' });
            var buffer = new byte[16];
            int read;
            try { read = await s.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(20)); }
            catch (IOException) { read = 0; }
            Assert.Equal(0, read); // the PC hangs up
            Assert.Equal(0, ui.Asked);
        }

        // ---- Browser (encrypted web API) ------------------------------------------------------------

        private async Task<WebServer> StartWeb(TransferManager manager, int lanPort, int remotePort = 0, Func<string?>? key = null)
        {
            // HTTPS off in most tests: the security comes from the pairing and the encrypted calls.
            var web = new WebServer(manager, () => _settings, _pairing, lanPort, remotePort, key, lanTls: false, outbox: _outbox);
            await web.StartAsync();
            return web;
        }

        [Fact]
        public async Task Web_pairing_and_full_transfer()
        {
            var ui = new FakeUi();
            var manager = new TransferManager(() => _settings, ui);
            var port = FreePort();
            await using var web = await StartWeb(manager, port);
            using var c = new WebTestClient($"http://127.0.0.1:{port}");

            Assert.Contains("PocketDrop", await c.Http.GetStringAsync("/"));
            Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("/icon.png")).StatusCode);

            // Not paired yet: no session.
            Assert.Equal(HttpStatusCode.Unauthorized, await c.StartSessionAsync(new byte[32]));
            Assert.Equal("not_pairing", (await c.PairAsync(Code)).Error);

            _pairing.StartWithCode(Code);
            Assert.Equal("wrong_code", (await c.PairAsync("999999")).Error);
            var (secret, error) = await c.PairAsync(Code);
            Assert.Null(error);
            Assert.Equal("browser", _pairing.Find(c.Id)!.Kind);

            Assert.Equal(HttpStatusCode.OK, await c.StartSessionAsync(secret!));
            var data = Encoding.UTF8.GetBytes("photo bytes");
            var (status, o) = await c.CallAsync("offer", new
            {
                folder = new { mode = "new", name = "" },
                files = new[] { new { name = "IMG_0001.HEIC", size = data.Length } },
            });
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.True((bool?)o!["accepted"]);
            var id = (string)o["id"]!;
            var folderName = (string)o["folder"]!;
            Assert.StartsWith("PocketDrop ", folderName);

            var (upStatus, up) = await c.CallAsync($"upload/{id}/0?offset=0", raw: data);
            Assert.Equal(HttpStatusCode.OK, upStatus);
            Assert.True((bool?)up!["complete"]);

            var (_, fin) = await c.CallAsync($"finish/{id}");
            Assert.Equal(1, (int?)fin!["saved"]);
            Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(_base, folderName, "IMG_0001.HEIC")));
            Assert.Equal("Test Browser", (await ui.Finished.Task).Offer.Device);

            var (_, folders) = await c.CallAsync("folders");
            Assert.Single(folders!["folders"]!.AsArray());
        }

        [Fact]
        public async Task Web_changed_or_replayed_calls_are_refused()
        {
            var ui = new FakeUi();
            var manager = new TransferManager(() => _settings, ui);
            var port = FreePort();
            await using var web = await StartWeb(manager, port);
            using var c = new WebTestClient($"http://127.0.0.1:{port}");
            _pairing.StartWithCode(Code);
            var (secret, _) = await c.PairAsync(Code);
            Assert.Equal(HttpStatusCode.OK, await c.StartSessionAsync(secret!));

            var offer = new { files = new[] { new { name = "a", size = 1 } } };
            // One changed byte: refused, and the PC never asks.
            var (s1, j1) = await c.CallAsync("offer", offer, tamper: d => { d[3] ^= 1; return d; });
            Assert.Equal(HttpStatusCode.BadRequest, s1);
            Assert.Null(j1);
            Assert.Equal(0, ui.Asked);

            Assert.Equal(HttpStatusCode.OK, (await c.CallAsync("folders", seqOverride: 500)).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await c.CallAsync("folders", seqOverride: 500)).Status); // same number again

            // A different (wrong) secret: the session opens but nothing can be decrypted.
            using var d = new WebTestClient($"http://127.0.0.1:{port}", c.Id);
            Assert.Equal(HttpStatusCode.OK, await d.StartSessionAsync(new byte[32]));
            Assert.Equal(HttpStatusCode.BadRequest, (await d.CallAsync("folders")).Status);
        }

        private const string RemoteKey = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        [Fact]
        public async Task Remote_port_uses_the_link_secret_and_never_pairs()
        {
            var ui = new FakeUi();
            var manager = new TransferManager(() => _settings, ui);
            var port = FreePort();
            await using var web = await StartWeb(manager, 0, port, () => RemoteKey);
            using var c = new WebTestClient($"http://127.0.0.1:{port}");

            Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("/")).StatusCode);
            var hello = await c.Http.GetFromJsonAsync<JsonObject>("/api/hello");
            Assert.True((bool?)hello!["remote"]);
            _pairing.StartWithCode(Code);
            Assert.Equal("not_here", (await c.PairAsync(Code)).Error);
            Assert.Equal(HttpStatusCode.Unauthorized, await c.StartSessionAsync(new byte[32])); // only "link" here

            // The wrong link key can't do anything.
            Assert.Equal(HttpStatusCode.OK, await c.StartSessionAsync(WebServer.LinkSecret(new string('f', 64)), WebServer.LinkDeviceId));
            Assert.Equal(HttpStatusCode.BadRequest, (await c.CallAsync("folders")).Status);

            Assert.Equal(HttpStatusCode.OK, await c.StartSessionAsync(WebServer.LinkSecret(RemoteKey), WebServer.LinkDeviceId));
            Assert.Equal(HttpStatusCode.OK, (await c.CallAsync("folders")).Status);
            Assert.Equal(0, ui.Asked);
        }

        [Fact]
        public async Task Remote_port_refuses_everything_while_the_tunnel_is_off()
        {
            var manager = new TransferManager(() => _settings, new FakeUi());
            var port = FreePort();
            await using var web = await StartWeb(manager, 0, port, () => null);
            using var c = new WebTestClient($"http://127.0.0.1:{port}");
            Assert.Equal(HttpStatusCode.Unauthorized, await c.StartSessionAsync(WebServer.LinkSecret(RemoteKey), WebServer.LinkDeviceId));
        }

        [Fact]
        public async Task Remote_polled_offer_and_pieces_with_a_resent_piece()
        {
            var ui = new FakeUi();
            var manager = new TransferManager(() => _settings, ui);
            var port = FreePort();
            await using var web = await StartWeb(manager, 0, port, () => RemoteKey);
            using var c = new WebTestClient($"http://127.0.0.1:{port}");
            Assert.Equal(HttpStatusCode.OK, await c.StartSessionAsync(WebServer.LinkSecret(RemoteKey), WebServer.LinkDeviceId));

            var data = new byte[250_000];
            new Random(7).NextBytes(data);

            var (_, start) = await c.CallAsync("offer?wait=0", new
            {
                folder = new { mode = "new", name = "From the road" },
                files = new[] { new { name = "video.mov", size = data.Length }, new { name = "empty.txt", size = 0 } },
            });
            Assert.True((bool?)start!["pending"]);

            var (_, answer) = await c.CallAsync($"offer/{(string)start["ticket"]!}");
            Assert.True((bool?)answer!["accepted"]);
            var id = (string)answer["id"]!;

            Task<(HttpStatusCode Status, JsonObject? Json)> Piece(int index, int offset, int length) =>
                c.CallAsync($"upload/{id}/{index}?offset={offset}", raw: data.AsSpan(offset, length).ToArray());

            Assert.Equal(HttpStatusCode.OK, (await Piece(0, 0, 100_000)).Status);
            Assert.Equal(HttpStatusCode.OK, (await Piece(0, 100_000, 100_000)).Status);
            // The answer to the second piece got lost: the phone sends it again.
            Assert.Equal(HttpStatusCode.OK, (await Piece(0, 100_000, 100_000)).Status);
            // A gap is refused.
            Assert.NotEqual(HttpStatusCode.OK, (await Piece(0, 240_000, 10_000)).Status);
            var last = await Piece(0, 200_000, 50_000);
            Assert.True((bool?)last.Json!["complete"]);
            // ... and the last piece once more.
            Assert.Equal(HttpStatusCode.OK, (await Piece(0, 200_000, 50_000)).Status);
            Assert.Equal(HttpStatusCode.OK, (await c.CallAsync($"upload/{id}/1?offset=0", raw: Array.Empty<byte>())).Status);

            var (_, fin) = await c.CallAsync($"finish/{id}");
            Assert.Equal(2, (int?)fin!["saved"]);
            var session = await ui.Finished.Task;
            Assert.Equal("Internet", session.Offer.Transport);
            Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(_base, "From the road", "video.mov")));
            Assert.Empty(await File.ReadAllBytesAsync(Path.Combine(_base, "From the road", "empty.txt")));
        }

        [Fact]
        public async Task Cancelled_polled_offer_frees_the_receiver()
        {
            var ui = new SlowUi();
            var manager = new TransferManager(() => _settings, ui);
            var port = FreePort();
            await using var web = await StartWeb(manager, port);
            using var c = new WebTestClient($"http://127.0.0.1:{port}");
            _pairing.StartWithCode(Code);
            var (secret, _) = await c.PairAsync(Code);
            await c.StartSessionAsync(secret!);

            var (_, start) = await c.CallAsync("offer?wait=0", new { files = new[] { new { name = "a", size = 1 } } });
            var ticket = (string)start!["ticket"]!;
            await ui.Asked.Task;
            Assert.True(manager.IsBusy);

            await c.CallAsync($"offer/{ticket}/cancel");
            await ui.Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 0; i < 50 && manager.IsBusy; i++) await Task.Delay(20);
            Assert.False(manager.IsBusy);
        }

        [Fact]
        public async Task Web_over_https_with_the_pc_certificate()
        {
            var manager = new TransferManager(() => _settings, new FakeUi());
            var port = FreePort();
            await using var web = new WebServer(manager, () => _settings, _pairing, port);
            await web.StartAsync();
            string? seen = null;
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, cert, _, _) => { seen = Identity.FingerprintOf(cert!); return true; },
            };
            using var http = new HttpClient(handler) { BaseAddress = new Uri($"https://127.0.0.1:{port}") };
            var hello = await http.GetFromJsonAsync<JsonObject>("/api/hello");
            Assert.Equal("pc-test", (string?)hello!["id"]);
            Assert.Equal(Identity.Fingerprint, seen);
        }

        // ---- Receiving ------------------------------------------------------------------------------

        [Fact]
        public async Task A_drop_that_stops_getting_data_gives_up()
        {
            var old = ReceiveSession.IdleTimeout;
            ReceiveSession.IdleTimeout = TimeSpan.FromMilliseconds(600);
            try
            {
                var ui = new FakeUi();
                var manager = new TransferManager(() => _settings, ui);
                var r = await manager.OfferAsync(new TransferOffer { Files = { new OfferedFile { Name = "big.bin", Size = 10 } } }, CancellationToken.None);
                await r.Session!.ReceiveChunkAsync(0, 0, 4, new MemoryStream(new byte[4]), CancellationToken.None);

                var finished = await ui.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(SessionState.Failed, finished.State);
                Assert.False(manager.IsBusy);
                Assert.Empty(Directory.GetFiles(finished.FolderPath)); // the half file is gone
            }
            finally
            {
                ReceiveSession.IdleTimeout = old;
            }
        }

        private sealed class SlowUi : IReceiverUi
        {
            public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public async Task<bool> ConfirmAsync(TransferOffer offer, string folderName, CancellationToken ct)
            {
                Asked.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { Closed.TrySetResult(); }
                return false;
            }

            public void TransferStarted(ReceiveSession session) { }
            public void TransferFinished(ReceiveSession session) { }
        }

        [Fact]
        public async Task Busy_while_another_transfer_runs()
        {
            var ui = new FakeUi();
            var manager = new TransferManager(() => _settings, ui);
            var first = await manager.OfferAsync(new TransferOffer { Files = { new OfferedFile { Name = "a", Size = 1 } } }, CancellationToken.None);
            Assert.True(first.Accepted);
            var second = await manager.OfferAsync(new TransferOffer { Files = { new OfferedFile { Name = "b", Size = 1 } } }, CancellationToken.None);
            Assert.False(second.Accepted);
            Assert.Equal("busy", second.ReasonCode);
        }

        [Theory]
        [InlineData("../../x.txt", "x.txt")]
        [InlineData("C:\\Windows\\win.ini", "win.ini")]
        [InlineData("..", "fallback")]
        [InlineData("   ", "fallback")]
        [InlineData("CON", "_CON")]
        [InlineData("a<b>c?.jpg", "a_b_c_.jpg")]
        [InlineData("name.  ", "name")]
        public void SafeNames_clean(string input, string expected) =>
            Assert.Equal(expected, SafeNames.Clean(input, "fallback"));
    }
}
