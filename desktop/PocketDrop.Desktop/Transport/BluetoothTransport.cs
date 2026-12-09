#if !WINDOWS
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using PocketDrop.Core;
using Tmds.DBus.Protocol;

namespace PocketDrop.Transport
{
    /// <summary>
    /// Bluetooth on Linux through BlueZ (the Linux Bluetooth service): registers an RFCOMM server profile with
    /// <see cref="AppInfo.BluetoothServiceId"/> over D-Bus. BlueZ advertises it (SDP) and hands every phone that connects
    /// to us as a socket, which serves the stream protocol. The phone has to be paired with the PC first (KDE/GNOME
    /// Bluetooth settings). The Windows version is in BluetoothTransport.Windows.cs; other systems report no support.
    /// </summary>
    public sealed class BluetoothTransport : IDisposable
    {
        private const string ProfilePath = "/app/pocketdrop/bluetooth";
        /// <summary>RFCOMM channels to try (1-30; BlueZ's own services use low ones such as 3, 9, 10, 12, 13, 16, 17, 19).</summary>
        private static readonly ushort[] Channels = { 22, 23, 24, 25, 26, 27, 28, 29, 30 };

        private readonly StreamProtocolHandler _handler;
        private readonly CancellationTokenSource _cts = new();
        private Connection? _bus;
        private bool _registered;

        public BluetoothTransport(StreamProtocolHandler handler) => _handler = handler;

        public bool IsRunning { get; private set; }

        /// <summary>True when this build can receive over Bluetooth at all.</summary>
        public static bool IsSupported => OperatingSystem.IsLinux();

        /// <summary>True when the PC has a Bluetooth adapter (the kernel lists one in /sys/class/bluetooth).</summary>
        public static Task<bool> IsAdapterPresentAsync()
        {
            try
            {
                return Task.FromResult(IsSupported && Directory.Exists("/sys/class/bluetooth") &&
                    Directory.EnumerateFileSystemEntries("/sys/class/bluetooth", "hci*").Any());
            }
            catch (Exception ex)
            {
                Log.Info($"Bluetooth adapter query failed: {ex.Message}");
                return Task.FromResult(false);
            }
        }

        /// <returns>null on success, otherwise a short reason.</returns>
        public async Task<string?> StartAsync()
        {
            if (!IsSupported) return "Bluetooth receiving is not available on this system.";
            if (!await IsAdapterPresentAsync()) return "No Bluetooth adapter found.";
            try
            {
                _bus = new Connection(Address.System!);
                await _bus.ConnectAsync();
                _bus.AddMethodHandler(new ProfileHandler(this));

                // BlueZ only knows the RFCOMM channel of services it knows itself; for ours we have to name one,
                // or the service record has no channel and phones can't connect. Try a few BlueZ doesn't use.
                DBusException? last = null;
                foreach (var channel in Channels)
                {
                    try
                    {
                        await _bus.CallMethodAsync(RegisterProfileMessage(_bus, channel));
                    }
                    catch (DBusException ex) when (ex.ErrorName is "org.bluez.Error.Failed" or "org.bluez.Error.InvalidArguments")
                    {
                        Log.Info($"Bluetooth: RFCOMM channel {channel} not available ({ex.ErrorMessage})");
                        last = ex;
                        continue;
                    }
                    _registered = true;
                    IsRunning = true;
                    Log.Info($"Bluetooth RFCOMM profile registered with BlueZ on channel {channel}");
                    return null;
                }
                throw last!;
            }
            catch (DBusException ex)
            {
                Log.Info($"Bluetooth start failed: {ex.ErrorName}: {ex.ErrorMessage}");
                Dispose();
                return ex.ErrorName switch
                {
                    "org.freedesktop.DBus.Error.ServiceUnknown" => "The Bluetooth service (bluetoothd) is not running.",
                    "org.bluez.Error.AlreadyExists" => "Another program (or another copy of PocketDrop) already uses this Bluetooth service.",
                    _ => ex.ErrorMessage,
                };
            }
            catch (Exception ex)
            {
                Log.Error("Bluetooth start failed", ex);
                Dispose();
                return ex.Message;
            }
        }

        /// <summary>ProfileManager1.RegisterProfile(path, uuid, options). (A MessageWriter can't live in an async method.)</summary>
        private static MessageBuffer RegisterProfileMessage(Connection bus, ushort channel)
        {
            using var writer = bus.GetMessageWriter();
            writer.WriteMethodCallHeader(destination: "org.bluez", path: "/org/bluez",
                @interface: "org.bluez.ProfileManager1", member: "RegisterProfile", signature: "osa{sv}");
            writer.WriteObjectPath(ProfilePath);
            writer.WriteString(AppInfo.BluetoothServiceId.ToString());
            var dict = writer.WriteDictionaryStart();
            writer.WriteDictionaryEntryStart();
            writer.WriteString("Name");
            writer.WriteVariantString(AppInfo.AppName);
            writer.WriteDictionaryEntryStart();
            writer.WriteString("Role");
            writer.WriteVariantString("server");
            writer.WriteDictionaryEntryStart();
            writer.WriteString("Channel");
            writer.WriteVariantUInt16(channel);
            // Only phones paired in the Bluetooth settings, over an encrypted link.
            writer.WriteDictionaryEntryStart();
            writer.WriteString("RequireAuthentication");
            writer.WriteVariantBool(true);
            // No extra "allow this connection?" question: PocketDrop's own pairing and Accept decide.
            writer.WriteDictionaryEntryStart();
            writer.WriteString("RequireAuthorization");
            writer.WriteVariantBool(false);
            writer.WriteDictionaryEnd(dict);
            return writer.CreateMessage();
        }

        private async Task ServeAsync(SafeFileHandle fd, string remote)
        {
            Log.Info($"Bluetooth connection from {remote}");
            FdStream? stream = null;
            try
            {
                stream = new FdStream(fd);
                // The Bluetooth link is encrypted by the pairing (RequireAuthentication); the proofs are tied to "bluetooth".
                await _handler.RunAsync(stream, stream, "Bluetooth", remote, "bluetooth", stream.Abort, _cts.Token);
            }
            catch (Exception ex)
            {
                Log.Error("Bluetooth connection failed", ex);
            }
            finally
            {
                if (stream != null) stream.Dispose();
                else fd.Dispose();
            }
        }

        /// <summary>"/org/bluez/hci0/dev_AA_BB_CC_DD_EE_FF" → "AA:BB:CC:DD:EE:FF".</summary>
        private static string AddressFromPath(string path)
        {
            var i = path.LastIndexOf("/dev_", StringComparison.Ordinal);
            return i < 0 ? "Bluetooth device" : path[(i + 5)..].Replace('_', ':');
        }

        public void Dispose()
        {
            _cts.Cancel();
            IsRunning = false;
            var bus = _bus;
            _bus = null;
            if (bus == null) return;
            if (_registered)
            {
                _registered = false;
                try
                {
                    using var writer = bus.GetMessageWriter();
                    writer.WriteMethodCallHeader(destination: "org.bluez", path: "/org/bluez",
                        @interface: "org.bluez.ProfileManager1", member: "UnregisterProfile", signature: "o");
                    writer.WriteObjectPath(ProfilePath);
                    bus.CallMethodAsync(writer.CreateMessage()).Wait(TimeSpan.FromSeconds(2));
                }
                catch (Exception ex)
                {
                    Log.Info($"Bluetooth: could not unregister the profile: {ex.Message}");
                }
            }
            bus.Dispose();
        }

        /// <summary>The org.bluez.Profile1 object BlueZ calls when a phone connects.</summary>
        private sealed class ProfileHandler : IMethodHandler
        {
            private readonly BluetoothTransport _owner;

            public ProfileHandler(BluetoothTransport owner) => _owner = owner;

            public string Path => ProfilePath;

            // Read the socket out of the message before anything else happens to it.
            public bool RunMethodHandlerSynchronously(Message message) => true;

            public ValueTask HandleMethodAsync(MethodContext context)
            {
                Log.Info($"Bluetooth: BlueZ called {context.Request.InterfaceAsString}.{context.Request.MemberAsString}");
                try
                {
                    Handle(context);
                }
                catch (Exception ex)
                {
                    Log.Error("Bluetooth: handling a call from BlueZ failed", ex);
                    if (!context.ReplySent && !context.NoReplyExpected)
                        context.ReplyError("org.bluez.Error.Rejected", ex.Message);
                }
                return default;
            }

            private void Handle(MethodContext context)
            {
                var request = context.Request;
                if (request.InterfaceAsString != "org.bluez.Profile1")
                {
                    if (!context.NoReplyExpected)
                        context.ReplyError("org.freedesktop.DBus.Error.UnknownMethod", "Unknown method.");
                    return;
                }

                switch (request.MemberAsString)
                {
                    case "NewConnection":
                    {
                        var reader = request.GetBodyReader();
                        var device = reader.ReadObjectPathAsString().ToString();
                        var fd = reader.ReadHandle<SafeFileHandle>();
                        ReplyEmpty(context);
                        if (fd == null) break;
                        if (_owner._cts.IsCancellationRequested)
                        {
                            fd.Dispose();
                            break;
                        }
                        _ = Task.Run(() => _owner.ServeAsync(fd, AddressFromPath(device)));
                        break;
                    }
                    case "RequestDisconnection":
                        // The connection ends when the phone hangs up; nothing to keep track of here.
                        ReplyEmpty(context);
                        break;
                    case "Release":
                        // BlueZ stopped (or was restarted): the profile is gone.
                        Log.Info("Bluetooth: BlueZ released the profile");
                        _owner._registered = false;
                        _owner.IsRunning = false;
                        ReplyEmpty(context);
                        break;
                    default:
                        if (!context.NoReplyExpected)
                            context.ReplyError("org.freedesktop.DBus.Error.UnknownMethod", "Unknown method.");
                        break;
                }
                return;
            }

            private static void ReplyEmpty(MethodContext context)
            {
                if (context.NoReplyExpected) return;
                using var writer = context.CreateReplyWriter(null!);
                context.Reply(writer.CreateMessage());
            }
        }

        /// <summary>
        /// A stream over the RFCOMM socket BlueZ hands us (plain read/write on the file descriptor; .NET has no
        /// Bluetooth socket type). Reads block a thread-pool thread; <see cref="Abort"/> unblocks them.
        /// </summary>
        private sealed class FdStream : Stream
        {
            private const int ShutdownBoth = 2; // SHUT_RDWR
            private const int EINTR = 4, ECONNRESET = 104, ENOTCONN = 107;
            private readonly SafeFileHandle _fd;
            private int _aborted;

            private const int F_GETFL = 3, F_SETFL = 4, O_NONBLOCK = 0x800;

            public FdStream(SafeFileHandle fd)
            {
                _fd = fd;
                // BlueZ hands the socket over in non-blocking mode; reads here wait for data (on a thread-pool thread).
                var flags = fcntl(Fd, F_GETFL, 0);
                if (flags < 0 || fcntl(Fd, F_SETFL, flags & ~O_NONBLOCK) < 0)
                    throw new IOException($"Bluetooth: could not set up the connection (errno {Marshal.GetLastPInvokeError()}).");
            }

            private int Fd => (int)_fd.DangerousGetHandle();

            public void Abort()
            {
                if (Interlocked.Exchange(ref _aborted, 1) == 0 && !_fd.IsClosed) shutdown(Fd, ShutdownBoth);
            }

            public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public override unsafe int Read(Span<byte> buffer)
            {
                if (buffer.IsEmpty) return 0;
                while (true)
                {
                    long n;
                    fixed (byte* p = buffer) n = read(Fd, p, (nint)buffer.Length);
                    if (n >= 0) return (int)n;
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno == EINTR) continue;
                    // The phone hung up (connection reset / not connected), or we did: end of the stream.
                    if (errno is ECONNRESET or ENOTCONN || Volatile.Read(ref _aborted) == 1) return 0;
                    throw new IOException($"Bluetooth read failed (errno {errno}).");
                }
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
                ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                ct.ThrowIfCancellationRequested();
                return new ValueTask<int>(Task.Run(() => Read(buffer.Span), ct));
            }

            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

            public override unsafe void Write(ReadOnlySpan<byte> buffer)
            {
                while (!buffer.IsEmpty)
                {
                    long n;
                    fixed (byte* p = buffer) n = write(Fd, p, (nint)buffer.Length);
                    if (n < 0)
                    {
                        var errno = Marshal.GetLastPInvokeError();
                        if (errno == EINTR) continue;
                        throw new IOException($"Bluetooth write failed (errno {errno}).");
                    }
                    buffer = buffer[(int)n..];
                }
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
                WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
            {
                ct.ThrowIfCancellationRequested();
                return new ValueTask(Task.Run(() => Write(buffer.Span), ct));
            }

            public override void Flush() { }
            public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    Abort();
                    _fd.Dispose();
                }
                base.Dispose(disposing);
            }

            [DllImport("libc", SetLastError = true)]
            private static extern unsafe nint read(int fd, byte* buf, nint count);

            [DllImport("libc", SetLastError = true)]
            private static extern unsafe nint write(int fd, byte* buf, nint count);

            [DllImport("libc", SetLastError = true)]
            private static extern int shutdown(int fd, int how);

            [DllImport("libc", SetLastError = true)]
            private static extern int fcntl(int fd, int cmd, int arg);
        }
    }
}
#endif
