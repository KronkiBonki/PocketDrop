using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PocketDrop.Core;
using PocketDrop.Transport;

// Usage: PocketDrop.TestReceiver <receive-folder> [seconds-to-run]
// Pairing is open the whole time with the code in POCKETDROP_PAIR_CODE (default 123456). Paired devices and the
// certificate are kept in the receive folder, so every run starts fresh.
var folder = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "pocketdrop-e2e");
var seconds = args.Length > 1 ? int.Parse(args[1]) : 120;
Directory.CreateDirectory(folder);

var settings = new Settings { BaseFolder = folder, DeviceName = "E2E-PC" };
var ui = new AutoAcceptUi();
var manager = new TransferManager(() => settings, ui);
var state = Path.Combine(folder, ".pocketdrop-test");
Directory.CreateDirectory(state);
File.SetAttributes(state, File.GetAttributes(state) | FileAttributes.Hidden); // not listed as a drop folder
Identity.UseForTests(Path.Combine(state, "identity.pfx"));
var pairing = new PairingService(Path.Combine(state, "devices.json"));
var code = Environment.GetEnvironmentVariable("POCKETDROP_PAIR_CODE") ?? "123456";
pairing.StartWithCode(code);
pairing.Paired += d => { Console.WriteLine($"PAIRED {d.Name}"); pairing.StartWithCode(code); };
// A code lasts 2 minutes, and a slow build (no cache) can start the tests later than that: renew it every minute.
using var renewCode = new Timer(_ => pairing.StartWithCode(code), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
// POCKETDROP_OUTBOX_FILE=<path>: every phone that pairs gets this file in its outbox (for the Android end-to-end test).
var outbox = new Outbox(Path.Combine(state, "outbox.json"));
var outboxFile = Environment.GetEnvironmentVariable("POCKETDROP_OUTBOX_FILE");
if (!string.IsNullOrEmpty(outboxFile)) pairing.Paired += d => outbox.Add(d.Id, new[] { outboxFile });
outbox.Delivered += (deviceId, item) => Console.WriteLine($"DELIVERED {item.Name} to {deviceId}");
var handler = new StreamProtocolHandler(manager, () => settings, pairing, outbox);

// POCKETDROP_REMOTE_KEY=<32 hex> POCKETDROP_REMOTE_PORT=<port>: only the key-protected port a tunnel would use.
var remoteKey = Environment.GetEnvironmentVariable("POCKETDROP_REMOTE_KEY");
if (!string.IsNullOrEmpty(remoteKey))
{
    var port = int.Parse(Environment.GetEnvironmentVariable("POCKETDROP_REMOTE_PORT") ?? AppInfo.RemotePort.ToString());
    await using var remoteWeb = new WebServer(manager, () => settings, pairing, 0, port, () => remoteKey);
    await remoteWeb.StartAsync();
    Console.WriteLine($"READY remote=127.0.0.1:{port} folder={folder}");
    await Task.Delay(TimeSpan.FromSeconds(seconds));
    return;
}

using var tcp = new TcpTransport(handler);
tcp.Start();
using var discovery = new DiscoveryService(() => settings);
discovery.Start();
await using var web = new WebServer(manager, () => settings, pairing, outbox: outbox);
await web.StartAsync();

Console.WriteLine($"READY tcp={AppInfo.TcpPort} https={AppInfo.HttpPort} code={code} fingerprint={Identity.Fingerprint} folder={folder}");
await Task.Delay(TimeSpan.FromSeconds(seconds));

internal sealed class AutoAcceptUi : IReceiverUi
{
    public Task<bool> ConfirmAsync(TransferOffer offer, string folderName, CancellationToken ct)
    {
        Console.WriteLine($"OFFER from {offer.Device} via {offer.Transport}: {offer.Files.Count} files → {folderName}");
        // "Decline me" lets the test exercise the reject path.
        return Task.FromResult(folderName != "Decline me");
    }

    public void TransferStarted(ReceiveSession session) => Console.WriteLine($"START {session.FolderPath}");

    public void TransferFinished(ReceiveSession session) =>
        Console.WriteLine($"FINISHED {session.State} saved={session.SavedCount} {session.Error}");
}
