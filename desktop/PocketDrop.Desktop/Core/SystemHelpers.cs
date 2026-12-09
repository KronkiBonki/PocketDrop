using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;

namespace PocketDrop.Core
{
    public static class SystemHelpers
    {
        private static readonly string[] VirtualAdapterHints =
            { "virtual", "vmware", "vbox", "hyper-v", "vethernet", "wsl", "docker", "loopback", "tap-", "tailscale", "zerotier", "bluetooth" };

        /// <summary>IPv4 addresses a phone on the LAN can reach, best first.</summary>
        public static List<string> LocalAddresses()
        {
            var result = new List<(string ip, int score)>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                    var label = (nic.Name + " " + nic.Description).ToLowerInvariant();
                    var isVirtual = VirtualAdapterHints.Any(label.Contains);
                    var props = nic.GetIPProperties();
                    var hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork &&
                                                                     !g.Address.Equals(System.Net.IPAddress.Any));

                    foreach (var addr in props.UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        var ip = addr.Address.ToString();
                        if (ip.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                        var score = (hasGateway ? 10 : 0) + (isVirtual ? -20 : 0) +
                                    (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 2 : 0);
                        result.Add((ip, score));
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error("Listing network addresses failed", ex);
            }
            return result.OrderByDescending(r => r.score).Select(r => r.ip).Distinct().ToList();
        }

        public static void OpenFolder(string path)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
                else
                    StartXdgOpen(path);
            }
            catch (Exception ex)
            {
                Log.Error($"Could not open {path}", ex);
            }
        }

        public static void OpenUri(string uri)
        {
            try
            {
                if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
                else StartXdgOpen(uri);
            }
            catch (Exception ex) { Log.Error($"Could not open {uri}", ex); }
        }

        /// <summary>Linux: opens a folder, file or link with the user's default app (Dolphin, Firefox…).</summary>
        private static void StartXdgOpen(string target)
        {
            var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
            psi.ArgumentList.Add(target);
            Process.Start(psi);
        }

        /// <summary>Shows a desktop notification on Linux (notify-send). Windows uses the tray balloon instead.</summary>
        public static void Notify(string title, string message)
        {
            if (OperatingSystem.IsWindows()) return;
            try
            {
                var psi = new ProcessStartInfo("notify-send") { UseShellExecute = false };
                psi.ArgumentList.Add("--app-name=" + AppInfo.AppName);
                psi.ArgumentList.Add(title);
                psi.ArgumentList.Add(message);
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                Log.Info($"notify-send failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Opens the system's Bluetooth settings, where the phone is paired with the PC: Windows Settings, or on Linux
        /// the KDE, GNOME or Blueman Bluetooth page (whichever is installed).
        /// </summary>
        public static void OpenBluetoothSettings()
        {
            if (OperatingSystem.IsWindows())
            {
                OpenUri("ms-settings:bluetooth");
                return;
            }
            foreach (var (exe, arg) in new[]
            {
                ("systemsettings", "kcm_bluetooth"), ("systemsettings5", "kcm_bluetooth"),
                ("gnome-control-center", "bluetooth"), ("blueman-manager", ""),
            })
            {
                try
                {
                    var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
                    if (arg.Length > 0) psi.ArgumentList.Add(arg);
                    using var _ = Process.Start(psi);
                    return;
                }
                catch (System.ComponentModel.Win32Exception) { /* not installed: try the next one */ }
                catch (Exception ex)
                {
                    Log.Error($"Could not start {exe}", ex);
                    return;
                }
            }
            Log.Info("No Bluetooth settings app found");
        }

        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        /// <summary>Linux: ~/.config/autostart/pocketdrop.desktop (works in KDE, GNOME, XFCE…).</summary>
        private static string LinuxAutostartFile => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "autostart", "pocketdrop.desktop");

        public static void SetAutostart(bool enabled)
        {
            try
            {
                var exe = Environment.ProcessPath;
                if (OperatingSystem.IsWindows())
                {
                    using var key = Registry.CurrentUser.CreateSubKey(RunKey);
                    if (enabled && exe != null) key.SetValue(AppInfo.AppName, $"\"{exe}\" --tray");
                    else key.DeleteValue(AppInfo.AppName, throwOnMissingValue: false);
                    return;
                }

                // "dotnet run" starts the app through dotnet itself; autostart only makes sense for a real build.
                var isRealApp = exe != null && !Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
                if (enabled && isRealApp)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(LinuxAutostartFile)!);
                    File.WriteAllText(LinuxAutostartFile,
                        "[Desktop Entry]\n" +
                        "Type=Application\n" +
                        $"Name={AppInfo.AppName}\n" +
                        "Comment=Receive files from your phone\n" +
                        $"Exec=\"{exe}\" --tray\n" +
                        "X-GNOME-Autostart-enabled=true\n");
                }
                else if (!enabled && File.Exists(LinuxAutostartFile))
                {
                    File.Delete(LinuxAutostartFile);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Updating autostart failed", ex);
            }
        }
    }
}
