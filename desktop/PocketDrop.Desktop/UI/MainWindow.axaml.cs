using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PocketDrop.Core;
using QRCoder;

namespace PocketDrop.UI
{
    /// <summary>One row of "Recent drops".</summary>
    public sealed record RecentItem(string Name, string Detail);

    /// <summary>One row of "Paired phones". <see cref="Waiting"/>: files the PC is sending it that it has not fetched yet.</summary>
    public sealed record DeviceItem(string Id, string Name, string Detail, string Waiting)
    {
        public bool HasWaiting => Waiting.Length > 0;
    }

    public partial class MainWindow : Window
    {
        private readonly ReceiverHost _host = null!;
        private bool _loading = true;

        /// <summary>Only for the Avalonia designer.</summary>
        public MainWindow() => InitializeComponent();

        public MainWindow(ReceiverHost host)
        {
            InitializeComponent();
            _host = host;

            var s = host.Settings;
            NameBox.Text = s.DeviceName;
            WifiBox.IsChecked = s.WifiEnabled;
            BtBox.IsChecked = s.BluetoothEnabled;
            RemoteBox.IsChecked = s.RemoteEnabled;
            ExplorerBox.IsChecked = s.OpenExplorerWhenDone;
            AutostartBox.IsChecked = s.StartWithWindows;

            // Linux: no Bluetooth receiver yet, and no Windows settings page to open.
            if (!Transport.BluetoothTransport.IsSupported)
            {
                BtBox.IsChecked = false;
                BtBox.IsEnabled = false;
                BtHint.IsVisible = false;
                BtSettingsButton.IsVisible = false;
            }

            LanguageBox.Items.Add(new ComboBoxItem { Content = Loc.T("opt.lang.auto"), Tag = "auto" });
            LanguageBox.Items.Add(new ComboBoxItem { Content = "English", Tag = "en" });
            LanguageBox.Items.Add(new ComboBoxItem { Content = "Български", Tag = "bg" });
            LanguageBox.SelectedItem = LanguageBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == s.Language)
                                       ?? LanguageBox.Items[0];

            var version = UpdateService.CurrentVersion.ToString(3);
            VersionText.Text = $"{AppInfo.AppName} {version}";
            CurrentVersionText.Text = Loc.F("update.version", version);

            host.StatusChanged += OnHostStatusChanged;
            Closed += (_, _) => host.StatusChanged -= OnHostStatusChanged;
            host.Pairing.Changed += OnPairingChanged;
            Closed += (_, _) => host.Pairing.Changed -= OnPairingChanged;
            host.Outbox.Changed += OnPairingChanged;
            Closed += (_, _) => host.Outbox.Changed -= OnPairingChanged;
            _codeTimer.Tick += (_, _) => RefreshPairing();
            Closed += (_, _) => _codeTimer.Stop();
            if (Application.Current is App app)
            {
                app.UpdateStateChanged += OnUpdateStateChanged;
                Closed += (_, _) => app.UpdateStateChanged -= OnUpdateStateChanged;
            }
            RefreshUpdate();
            Activated += (_, _) => { RefreshNetwork(); RefreshRecent(); };

            RefreshFolder();
            RefreshPairing();
            RefreshStatus();
            RefreshNetwork();
            RefreshRecent();
            _loading = false;
        }

        /// <summary>Raised when the window is minimized to the tray.</summary>
        public event Action? Hiding;

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            // Minimize = hide from the taskbar and keep receiving in the background.
            // The window comes back from the tray icon or by starting PocketDrop again.
            if (change.Property == WindowStateProperty && WindowState == WindowState.Minimized)
            {
                Hide();
                Hiding?.Invoke();
            }
        }

        private static IBrush Brush(string key) =>
            Application.Current!.TryFindResource(key, out var value) && value is IBrush b ? b : Brushes.Gray;

        // ---- Pairing -----------------------------------------------------------------------

        private readonly DispatcherTimer _codeTimer = new() { Interval = TimeSpan.FromSeconds(1) };

        private void OnPairingChanged() => Dispatcher.UIThread.Post(RefreshPairing);

        private void RefreshPairing()
        {
            var pairing = _host.Pairing;
            var code = pairing.ActiveCode;
            CodePanel.IsVisible = code != null;
            PairButton.IsVisible = code == null;
            if (code != null)
            {
                CodeText.Text = code[..3] + " " + code[3..];
                var left = pairing.ExpiresUtc - DateTime.UtcNow;
                if (left < TimeSpan.Zero) left = TimeSpan.Zero;
                CodeHint.Text = Loc.F("pair.codeHint", left.ToString(@"m\:ss"));
                if (!_codeTimer.IsEnabled) _codeTimer.Start();
            }
            else
            {
                _codeTimer.Stop();
            }

            var outbox = _host.Outbox.Items;
            var devices = pairing.Devices
                .OrderByDescending(d => d.LastSeenUtc ?? d.PairedUtc)
                .Select(d => new DeviceItem(d.Id, d.Name,
                    Loc.T(d.Kind == "browser" ? "pair.browser" : "pair.app") + " · " + Loc.F("pair.since", d.PairedUtc.ToLocalTime().ToString("d")),
                    WaitingText(outbox.Where(i => i.DeviceId == d.Id).Select(i => i.Name).ToList())))
                .ToList();
            DeviceList.ItemsSource = devices;
            DevicesEmpty.IsVisible = devices.Count == 0;
        }

        private void OnStartPairing(object? sender, RoutedEventArgs e)
        {
            _host.Pairing.Start();
            RefreshPairing();
        }

        private void OnStopPairing(object? sender, RoutedEventArgs e)
        {
            _host.Pairing.Stop();
            RefreshPairing();
        }

        private void OnRemoveDevice(object? sender, RoutedEventArgs e)
        {
            if (sender is Control { Tag: string id }) _host.Pairing.Remove(id);
        }

        // ---- Sending to a phone (outbox) ---------------------------------------------------

        /// <summary>"Waiting for the phone: a.jpg, b.jpg and 3 more", or "" when nothing is waiting.</summary>
        private static string WaitingText(System.Collections.Generic.IReadOnlyList<string> names)
        {
            if (names.Count == 0) return "";
            var shown = string.Join(", ", names.Take(3));
            if (names.Count > 3) shown += " " + Loc.F("outbox.more", names.Count - 3);
            return Loc.F("outbox.waiting", shown);
        }

        private async void OnSendToDevice(object? sender, RoutedEventArgs e)
        {
            if (sender is not Control { Tag: string id }) return;
            var device = _host.Pairing.Find(id);
            if (device == null) return;
            try
            {
                var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = Loc.F("outbox.pickTitle", device.Name),
                    AllowMultiple = true,
                });
                var paths = picked.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
                if (paths.Count > 0) _host.Outbox.Add(device.Id, paths);
            }
            catch (Exception ex)
            {
                Log.Error("Could not pick files to send", ex);
            }
        }

        private void OnCancelOutbox(object? sender, RoutedEventArgs e)
        {
            if (sender is Control { Tag: string id }) _host.Outbox.RemoveForDevice(id);
        }

        // ---- Updates -----------------------------------------------------------------------

        private bool _updating;

        private void OnUpdateStateChanged() => Dispatcher.UIThread.Post(RefreshUpdate);

        private void RefreshUpdate()
        {
            var update = (Application.Current as App)?.AvailableUpdate;
            UpdateBanner.IsVisible = update != null;
            if (update == null || _updating) return;
            var canInstall = OperatingSystem.IsWindows() && UpdateService.IsInstalled;
            UpdateTitle.Text = Loc.F("update.available", update.Version.ToString(3));
            UpdateHint.Text = canInstall
                ? Loc.F("update.hint", UpdateService.CurrentVersion.ToString(3))
                : Loc.T("update.portable");
            UpdateButton.Content = Loc.T(canInstall ? "update.button" : "update.download");
        }

        private async void OnUpdate(object? sender, RoutedEventArgs e)
        {
            if (Application.Current is not App app || _updating) return;
            _updating = true;
            UpdateButton.IsEnabled = false;
            UpdateError.IsVisible = false;
            if (OperatingSystem.IsWindows() && UpdateService.IsInstalled)
            {
                UpdateProgress.Value = 0;
                UpdateProgress.IsVisible = true;
                UpdateHint.Text = Loc.F("update.downloading", 0);
            }

            var progress = new Progress<double>(p =>
            {
                UpdateProgress.Value = p * 100;
                UpdateHint.Text = p >= 1 ? Loc.T("update.installing") : Loc.F("update.downloading", (int)(p * 100));
            });
            var message = await app.InstallUpdateAsync(progress);

            // Only reached if the app is not quitting for the installer.
            _updating = false;
            UpdateButton.IsEnabled = true;
            UpdateProgress.IsVisible = false;
            RefreshUpdate();
            if (message != null)
            {
                UpdateError.Text = message;
                UpdateError.IsVisible = true;
            }
        }

        private async void OnCheckUpdates(object? sender, RoutedEventArgs e)
        {
            if (Application.Current is not App app) return;
            UpdateStatus.IsVisible = true;
            if (app.Updater == null)
            {
                UpdateStatus.Text = Loc.T("update.notConfigured");
                return;
            }
            CheckUpdatesButton.IsEnabled = false;
            UpdateStatus.Text = Loc.T("update.checking");
            var result = await app.CheckForUpdatesAsync(manual: true);
            CheckUpdatesButton.IsEnabled = true;
            UpdateStatus.Text = result switch
            {
                true => Loc.F("update.available", app.AvailableUpdate!.Version.ToString(3)),
                false => Loc.T("update.latest"),
                null => Loc.T("update.checkFailed"),
            };
        }

        private void OnHostStatusChanged() => Dispatcher.UIThread.Post(() => { RefreshStatus(); RefreshNetwork(); });

        private void RefreshStatus()
        {
            var s = _host.Settings;
            var receiving = (s.WifiEnabled && _host.WifiRunning) || _host.BluetoothRunning || _host.RemoteReady;
            StatusText.Text = Loc.T(receiving ? "status.ready" : "status.off");
            StatusDot.Fill = Brush(receiving ? "Success" : "Danger");

            WifiError.Text = _host.WifiError ?? "";
            WifiError.IsVisible = _host.WifiError != null;
            BrowserCard.IsVisible = s.WifiEnabled;

            if (!Transport.BluetoothTransport.IsSupported) BtStatus.Text = Loc.T("bt.notSupported");
            else if (_host.BluetoothRunning) BtStatus.Text = Loc.T("bt.running");
            else if (!_host.BluetoothAdapterPresent) BtStatus.Text = Loc.T("bt.noAdapter");
            else if (_host.BluetoothError != null) BtStatus.Text = Loc.F("bt.failed", _host.BluetoothError);
            else BtStatus.Text = Loc.T("bt.disabled");
            BtStatus.Foreground = Brush(_host.BluetoothRunning ? "Success" : "TextSecondary");
            RefreshRemote();
        }

        // ---- From anywhere -------------------------------------------------------------------

        private string? _lastRemoteLink;

        private void RefreshRemote()
        {
            var enabled = _host.Settings.RemoteEnabled;
            RemotePanel.IsVisible = enabled;
            if (!enabled) return;

            var t = _host.Tunnel;
            string? link = null;
            var downloading = false;
            if (_host.RemoteError != null)
                RemoteStatus.Text = _host.RemoteError;
            else
            {
                switch (t?.State)
                {
                    case Transport.RemoteState.Downloading:
                        downloading = true;
                        RemoteProgress.Value = t.DownloadProgress * 100;
                        RemoteStatus.Text = Loc.F("remote.downloading", (int)(t.DownloadProgress * 100));
                        break;
                    case Transport.RemoteState.Ready:
                        link = t.Link;
                        RemoteStatus.Text = Loc.T("remote.ready");
                        break;
                    case Transport.RemoteState.Reconnecting:
                        RemoteStatus.Text = Loc.F("remote.reconnecting", t.Error ?? "");
                        break;
                    default:
                        RemoteStatus.Text = Loc.T("remote.connecting");
                        break;
                }
            }

            RemoteProgress.IsVisible = downloading;
            var show = link != null;
            RemoteLink.IsVisible = RemoteButtons.IsVisible = RemoteQrBorder.IsVisible = show;
            RemoteLink.Text = link ?? "";
            if (link == _lastRemoteLink) return;
            _lastRemoteLink = link;
            RemoteQr.Source = link == null ? null : MakeQr(link);
        }

        private async void OnRemoteToggled(object? sender, RoutedEventArgs e)
        {
            _host.Settings.RemoteEnabled = RemoteBox.IsChecked == true;
            Save();
            RemoteBox.IsEnabled = false;
            await _host.ApplyRemoteAsync();
            RemoteBox.IsEnabled = true;
            RefreshStatus();
        }

        private async Task<bool> CopyAsync(string text)
        {
            try
            {
                if (Clipboard == null) return false;
                await Clipboard.SetTextAsync(text);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("Clipboard failed", ex);
                return false;
            }
        }

        private async void OnCopyRemote(object? sender, RoutedEventArgs e)
        {
            if (_lastRemoteLink == null || !await CopyAsync(_lastRemoteLink)) return;
            CopyRemoteButton.Content = Loc.T("remote.copied");
            await Task.Delay(2000);
            CopyRemoteButton.Content = Loc.T("remote.copy");
        }

        private void OnRemoteLinkClick(object? sender, PointerReleasedEventArgs e) => OnCopyRemote(sender, e);

        private async void OnNewRemoteLink(object? sender, RoutedEventArgs e)
        {
            if (sender is Button b) b.IsEnabled = false;
            await _host.RenewRemoteLinkAsync();
            if (sender is Button b2) b2.IsEnabled = true;
        }

        private string? _lastUrl;

        private void RefreshNetwork()
        {
            var addresses = SystemHelpers.LocalAddresses();
            AddressText.Text = addresses.Count == 0 ? Loc.T("pc.noNetwork") : string.Join("   ", addresses);

            var url = addresses.Count == 0 ? null : $"https://{addresses[0]}:{AppInfo.HttpPort}";
            UrlText.Text = url ?? Loc.T("pc.noNetwork");
            if (url == _lastUrl) return;
            _lastUrl = url;
            QrImage.Source = url == null ? null : MakeQr(url);
        }

        internal static Bitmap MakeQr(string text)
        {
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data).GetGraphic(8);
            using var stream = new MemoryStream(png);
            return new Bitmap(stream);
        }

        private void RefreshFolder() => FolderText.Text = _host.Settings.BaseFolder;

        public void RefreshRecent()
        {
            var items = ReceiveFolders.List(_host.Settings.BaseFolder).Take(6)
                .Select(f => new RecentItem(f.Name, $"{Loc.F("recent.files", f.Files)} · {f.Modified.ToLocalTime():g}"))
                .ToList();
            RecentList.ItemsSource = items;
            RecentEmpty.IsVisible = items.Count == 0;
        }

        private void Save()
        {
            try { _host.Settings.Save(); }
            catch (Exception ex) { Log.Error("Saving settings failed", ex); }
        }

        // ---- Handlers -----------------------------------------------------------------------

        private void OnNameChanged(object? sender, RoutedEventArgs e)
        {
            var name = (NameBox.Text ?? "").Trim();
            if (name.Length == 0) name = Environment.MachineName;
            NameBox.Text = name;
            if (name == _host.Settings.DeviceName) return;
            _host.Settings.DeviceName = name;
            Save();
        }

        private void OnOpenFolder(object? sender, RoutedEventArgs e)
        {
            Directory.CreateDirectory(_host.Settings.BaseFolder);
            SystemHelpers.OpenFolder(_host.Settings.BaseFolder);
        }

        private async void OnChangeFolder(object? sender, RoutedEventArgs e)
        {
            var picked = await SetupWindow.PickFolderAsync(this, _host.Settings.BaseFolder);
            if (picked == null) return;
            _host.Settings.BaseFolder = picked;
            Save();
            RefreshFolder();
            RefreshRecent();
        }

        private async void OnWifiToggled(object? sender, RoutedEventArgs e)
        {
            _host.Settings.WifiEnabled = WifiBox.IsChecked == true;
            Save();
            WifiBox.IsEnabled = false;
            await _host.ApplyWifiAsync();
            WifiBox.IsEnabled = true;
        }

        private async void OnBluetoothToggled(object? sender, RoutedEventArgs e)
        {
            _host.Settings.BluetoothEnabled = BtBox.IsChecked == true;
            Save();
            BtBox.IsEnabled = false;
            await _host.ApplyBluetoothAsync();
            BtBox.IsEnabled = true;
        }

        private void OnBluetoothSettings(object? sender, RoutedEventArgs e) => SystemHelpers.OpenUri("ms-settings:bluetooth");

        private async void OnUrlClick(object? sender, PointerReleasedEventArgs e)
        {
            if (_lastUrl != null) await CopyAsync(_lastUrl);
        }

        private void OnRecentClick(object? sender, RoutedEventArgs e)
        {
            if (sender is Control { Tag: string name })
                SystemHelpers.OpenFolder(Path.Combine(_host.Settings.BaseFolder, name));
        }

        private void OnOptionsChanged(object? sender, RoutedEventArgs e)
        {
            if (_loading) return;
            _host.Settings.OpenExplorerWhenDone = ExplorerBox.IsChecked == true;
            _host.Settings.StartWithWindows = AutostartBox.IsChecked == true;
            SystemHelpers.SetAutostart(_host.Settings.StartWithWindows);
            Save();
        }

        private void OnLanguageChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (_loading || LanguageBox.SelectedItem is not ComboBoxItem { Tag: string lang }) return;
            _host.Settings.Language = lang;
            Save();
        }
    }
}
