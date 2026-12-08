using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using PocketDrop.Core;
using PocketDrop.UI;

namespace PocketDrop
{
    public partial class App : Application, IReceiverUi
    {
        private const string InstanceName = "PocketDrop.SingleInstance.v1";
        /// <summary>A second copy of PocketDrop connects here to ask the running one to show its window.</summary>
        private const string ShowPipeName = "PocketDrop.ShowMainWindow.v1";

        private Mutex? _instanceMutex;
        private CancellationTokenSource? _showPipeCts;
        private TrayIcon? _tray;
        private NativeMenuItem? _updateMenuItem;
        private MainWindow? _main;
        private ProgressOverlay? _overlay;
        private bool _trayTipShown;

        public ReceiverHost Host { get; private set; } = null!;
        public static new App Current => (App)Application.Current!;

        private IClassicDesktopStyleApplicationLifetime Desktop =>
            (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;

        public override void Initialize() => AvaloniaXamlLoader.Load(this);

        public override void OnFrameworkInitializationCompleted()
        {
            base.OnFrameworkInitializationCompleted();
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var args = desktop.Args ?? Array.Empty<string>();
                Dispatcher.UIThread.Post(async () => await StartAsync(args));
            }
        }

        private async Task StartAsync(string[] args)
        {
            _instanceMutex = new Mutex(true, InstanceName, out var isFirst);
            if (!isFirst)
            {
                // Already running: bring the existing window up and exit.
                await AskRunningCopyToShowAsync();
                Desktop.Shutdown();
                return;
            }

            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                Log.Error("Unhandled UI exception", e.Exception);
                e.Handled = true;
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                Log.Error("Unobserved task exception", e.Exception);
                e.SetObserved();
            };

            var settings = Settings.Load();
            ApplyInstallerDefaults(settings, args);
            Loc.Init(settings.Language);

            if (!settings.SetupDone)
            {
                var setup = new SetupWindow(settings);
                if (!await setup.RunAsync())
                {
                    Desktop.Shutdown();
                    return;
                }
                settings.SetupDone = true;
                settings.Save();
            }

            SystemHelpers.SetAutostart(settings.StartWithWindows);

            Host = new ReceiverHost(settings, this);
            Host.Pairing.Paired += d => Dispatcher.UIThread.Post(() =>
            {
                Notify(Loc.F("pair.done", d.Name));
                ShowMain();
            });
            CreateTray();
            await Host.StartAsync();
            Log.Info($"{AppInfo.AppName} started on {Environment.OSVersion}. Wi-Fi={Host.WifiRunning} Bluetooth={Host.BluetoothRunning}");

            StartShowListener();
            if (!args.Contains("--tray", StringComparer.OrdinalIgnoreCase)) ShowMain();

            if (args.Contains("--updated", StringComparer.OrdinalIgnoreCase))
                Notify(Loc.F("update.done", UpdateService.CurrentVersion.ToString(3)));
            StartUpdateChecks();
        }

        // ---- Updates -----------------------------------------------------------------------

        private static readonly TimeSpan UpdateInterval = TimeSpan.FromHours(6);
        private DispatcherTimer? _updateTimer;
        private Version? _updateTipShownFor;

        public UpdateService? Updater { get; private set; }
        public UpdateInfo? AvailableUpdate { get; private set; }
        public event Action? UpdateStateChanged;

        private void StartUpdateChecks()
        {
            Updater = UpdateService.ForThisBuild();
            if (Updater == null)
            {
                Log.Info("Update checks disabled: this build has no UpdateRepo.");
                return;
            }
            _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            _updateTimer.Tick += async (_, _) =>
            {
                _updateTimer.Interval = UpdateInterval;
                await CheckForUpdatesAsync(manual: false);
            };
            _updateTimer.Start();
        }

        /// <returns>true = update available, false = up to date, null = check failed or not configured.</returns>
        public async Task<bool?> CheckForUpdatesAsync(bool manual)
        {
            if (Updater == null) return null;
            try
            {
                AvailableUpdate = await Updater.CheckAsync(UpdateService.CurrentVersion);
            }
            catch (Exception ex)
            {
                Log.Error("Update check failed", ex);
                return null;
            }

            if (_updateMenuItem != null && _tray?.Menu is { } menu)
            {
                // The "Update to x.y.z" entry is only in the menu while there is an update.
                var shown = menu.Items.Contains(_updateMenuItem);
                if (AvailableUpdate != null)
                {
                    _updateMenuItem.Header = Loc.F("update.tray", AvailableUpdate.Version.ToString(3));
                    if (!shown) menu.Items.Insert(2, _updateMenuItem);
                }
                else if (shown)
                {
                    menu.Items.Remove(_updateMenuItem);
                }
            }
            if (AvailableUpdate != null && !manual && _updateTipShownFor != AvailableUpdate.Version)
            {
                _updateTipShownFor = AvailableUpdate.Version;
                Notify(Loc.F("update.tip", AvailableUpdate.Version.ToString(3)));
            }
            UpdateStateChanged?.Invoke();
            return AvailableUpdate != null;
        }

        /// <summary>
        /// Windows installer: downloads the new installer, runs it silently and quits; the installer starts the new version.
        /// Anything else (portable zip, Linux): opens the release page.
        /// </summary>
        /// <returns>null when the installer was started, otherwise a message for the user.</returns>
        public async Task<string?> InstallUpdateAsync(IProgress<double> progress)
        {
            var update = AvailableUpdate;
            if (Updater == null || update == null) return null;

            if (!OperatingSystem.IsWindows() || !UpdateService.IsInstalled)
            {
                SystemHelpers.OpenUri(update.PageUrl);
                return Loc.T("update.portable");
            }
            if (Host.Manager.IsBusy) return Loc.T("update.busy");

            string path;
            try
            {
                path = await Updater.DownloadAsync(update, progress);
            }
            catch (Exception ex)
            {
                Log.Error("Update download failed", ex);
                return Loc.F("update.failed", ex.Message);
            }

            try
            {
                Log.Info($"Starting installer for {update.Version}");
                UpdateService.LaunchInstaller(path);
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return Loc.T("update.cancelled"); // the user said No to the Windows permission prompt
            }
            catch (Exception ex)
            {
                Log.Error("Starting the installer failed", ex);
                return Loc.F("update.failed", ex.Message);
            }

            await QuitAsync();
            return null;
        }

        /// <summary>
        /// The Windows installer passes its answers on the command line on first launch:
        /// <c>--bluetooth=yes|no --folder="D:\Drops"</c>.
        /// </summary>
        private static void ApplyInstallerDefaults(Settings settings, string[] args)
        {
            var changed = false;
            foreach (var arg in args)
            {
                if (arg.StartsWith("--bluetooth=", StringComparison.OrdinalIgnoreCase))
                {
                    settings.BluetoothEnabled = arg.EndsWith("=yes", StringComparison.OrdinalIgnoreCase);
                    changed = true;
                }
                else if (arg.StartsWith("--autostart=", StringComparison.OrdinalIgnoreCase))
                {
                    settings.StartWithWindows = arg.EndsWith("=yes", StringComparison.OrdinalIgnoreCase);
                    changed = true;
                }
                else if (arg.StartsWith("--folder=", StringComparison.OrdinalIgnoreCase))
                {
                    var folder = arg["--folder=".Length..].Trim('"');
                    if (folder.Length > 0)
                    {
                        settings.BaseFolder = folder;
                        changed = true;
                    }
                }
            }
            if (changed)
            {
                settings.SetupDone = true;
                settings.Save();
            }
        }

        // ---- Single instance -------------------------------------------------------------------
        // Named pipes work on Windows and Linux (on Linux .NET uses a Unix socket under /tmp).

        private static async Task AskRunningCopyToShowAsync()
        {
            try
            {
                await using var client = new NamedPipeClientStream(".", ShowPipeName, PipeDirection.Out);
                await client.ConnectAsync(1500);
                await client.WriteAsync(new byte[] { 1 });
            }
            catch (Exception ex)
            {
                Log.Info($"Could not reach the running PocketDrop: {ex.Message}");
            }
        }

        private void StartShowListener()
        {
            _showPipeCts = new CancellationTokenSource();
            var ct = _showPipeCts.Token;
            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await using var server = new NamedPipeServerStream(ShowPipeName, PipeDirection.In, 1,
                            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                        await server.WaitForConnectionAsync(ct);
                        var buffer = new byte[1];
                        await server.ReadAsync(buffer, ct);
                        Dispatcher.UIThread.Post(ShowMain);
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex)
                    {
                        Log.Error("Show listener failed", ex);
                        try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { return; }
                    }
                }
            }, ct);
        }

        // ---- Tray icon ---------------------------------------------------------------------------

        private static WindowIcon LoadIcon() =>
            new(AssetLoader.Open(new Uri("avares://PocketDrop/Assets/app.png")));

        private void CreateTray()
        {
            var menu = new NativeMenu();

            var open = new NativeMenuItem(Loc.T("tray.open"));
            open.Click += (_, _) => ShowMain();
            menu.Items.Add(open);

            var folder = new NativeMenuItem(Loc.T("tray.folder"));
            folder.Click += (_, _) =>
            {
                Directory.CreateDirectory(Host.Settings.BaseFolder);
                SystemHelpers.OpenFolder(Host.Settings.BaseFolder);
            };
            menu.Items.Add(folder);

            _updateMenuItem = new NativeMenuItem("");
            _updateMenuItem.Click += (_, _) => ShowMain();

            menu.Items.Add(new NativeMenuItemSeparator());

            var quit = new NativeMenuItem(Loc.T("tray.quit"));
            quit.Click += async (_, _) => await QuitAsync();
            menu.Items.Add(quit);

            _tray = new TrayIcon
            {
                Icon = LoadIcon(),
                ToolTipText = $"{AppInfo.AppName} — {Loc.T("status.ready")}",
                Menu = menu,
                IsVisible = true,
            };
            _tray.Clicked += (_, _) => ShowMain();
            TrayIcon.SetIcons(this, new TrayIcons { _tray });
        }

        /// <summary>A small message next to the clock (Linux: desktop notification).</summary>
        private static void Notify(string message) => SystemHelpers.Notify(AppInfo.AppName, message);

        public void ShowMain()
        {
            if (_main == null)
            {
                _main = new MainWindow(Host);
                // X = quit completely (receivers, tray icon, process). Minimize = keep running in the tray.
                _main.Closed += async (_, _) =>
                {
                    _main = null;
                    if (!IsQuitting) await QuitAsync();
                };
                _main.Hiding += OnMainHiding;
            }
            if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
            _main.Show();
            _main.Activate();
        }

        private void OnMainHiding()
        {
            if (_trayTipShown) return;
            _trayTipShown = true;
            Notify(Loc.T("tray.hidden"));
        }

        public bool IsQuitting { get; private set; }

        public async Task QuitAsync()
        {
            if (IsQuitting && _tray == null) return;
            IsQuitting = true;
            _showPipeCts?.Cancel();
            if (_tray != null)
            {
                _tray.IsVisible = false;
                _tray.Dispose();
                _tray = null;
            }
            if (Host != null) await Host.DisposeAsync();
            Desktop.Shutdown();
        }

        // ---- IReceiverUi -------------------------------------------------------------------

        Task<bool> IReceiverUi.ConfirmAsync(TransferOffer offer, string folderName, CancellationToken ct) =>
            Dispatcher.UIThread.InvokeAsync(() => new ConfirmWindow(offer, folderName).AskAsync(ct));

        void IReceiverUi.TransferStarted(ReceiveSession session) =>
            Dispatcher.UIThread.Post(() =>
            {
                _overlay?.Close();
                _overlay = new ProgressOverlay(session);
                _overlay.Closed += (_, _) => { if (_overlay?.Session == session) _overlay = null; };
                _overlay.Show();
                if (_tray != null) _tray.ToolTipText = $"{AppInfo.AppName} — {Loc.T("status.receiving")}";
            });

        void IReceiverUi.TransferFinished(ReceiveSession session) =>
            Dispatcher.UIThread.Post(() =>
            {
                if (_tray != null) _tray.ToolTipText = $"{AppInfo.AppName} — {Loc.T("status.ready")}";
                if (_overlay?.Session == session) _overlay.ShowFinished();
                if (session.State == SessionState.Completed && Host.Settings.OpenExplorerWhenDone)
                    SystemHelpers.OpenFolder(session.FolderPath);
                _main?.RefreshRecent();
            });
    }
}
