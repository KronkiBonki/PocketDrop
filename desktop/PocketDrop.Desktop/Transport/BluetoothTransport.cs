#if !WINDOWS
using System;
using System.Threading.Tasks;

namespace PocketDrop.Transport
{
    /// <summary>
    /// Bluetooth on Linux (and any non-Windows build): not supported yet, so it reports that there is no
    /// adapter it can use. The Windows version is in BluetoothTransport.Windows.cs.
    /// </summary>
    public sealed class BluetoothTransport : IDisposable
    {
        public BluetoothTransport(StreamProtocolHandler handler) { }

        public bool IsRunning => false;

        /// <summary>True when this build can receive over Bluetooth at all.</summary>
        public static bool IsSupported => false;

        public static Task<bool> IsAdapterPresentAsync() => Task.FromResult(false);

        public Task<string?> StartAsync() => Task.FromResult<string?>("Bluetooth receiving is only available on Windows for now.");

        public void Dispose() { }
    }
}
#endif
