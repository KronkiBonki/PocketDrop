using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PocketDrop.Core;
using PocketDrop.Transport;

namespace PocketDrop.UI
{
    /// <summary>First run: "Do you have Bluetooth?" (Windows only) and "Where should files go?".</summary>
    public partial class SetupWindow : Window
    {
        private readonly Settings _settings = null!;
        private bool _finished;

        /// <summary>Only for the Avalonia designer.</summary>
        public SetupWindow() => InitializeComponent();

        public SetupWindow(Settings settings)
        {
            InitializeComponent();
            _settings = settings;
            FolderBox.Text = settings.BaseFolder;
            BtNo.IsChecked = true;

            // Linux: Bluetooth receiving isn't available, so don't ask.
            BluetoothQuestion.IsVisible = BluetoothTransport.IsSupported;

            Opened += async (_, _) =>
            {
                if (!BluetoothTransport.IsSupported) return;
                var present = await BluetoothTransport.IsAdapterPresentAsync();
                AdapterText.Text = Loc.T(present ? "setup.btDetected" : "setup.btNotDetected");
                if (present) BtYes.IsChecked = true;
            };
        }

        /// <summary>Shows the window; true when the user pressed Start, false when they closed it.</summary>
        public Task<bool> RunAsync()
        {
            var tcs = new TaskCompletionSource<bool>();
            Closed += (_, _) => tcs.TrySetResult(_finished);
            Show();
            Activate();
            return tcs.Task;
        }

        /// <returns>The chosen folder, or null if the user cancelled.</returns>
        public static async Task<string?> PickFolderAsync(Window owner, string current)
        {
            try
            {
                var storage = owner.StorageProvider;
                var start = Directory.Exists(current)
                    ? await storage.TryGetFolderFromPathAsync(current)
                    : await storage.TryGetFolderFromPathAsync(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
                var result = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = Loc.T("folder.pick"),
                    AllowMultiple = false,
                    SuggestedStartLocation = start,
                });
                return result.FirstOrDefault()?.TryGetLocalPath();
            }
            catch (Exception ex)
            {
                Log.Error("Folder picker failed", ex);
                return null;
            }
        }

        private async void OnBrowse(object? sender, RoutedEventArgs e)
        {
            var picked = await PickFolderAsync(this, FolderBox.Text ?? "");
            if (picked != null) FolderBox.Text = picked;
        }

        private void OnFinish(object? sender, RoutedEventArgs e)
        {
            var folder = (FolderBox.Text ?? "").Trim();
            if (folder.Length == 0) folder = Settings.DefaultBaseFolder;
            try
            {
                folder = Path.GetFullPath(folder);
                Directory.CreateDirectory(folder);
            }
            catch (Exception ex)
            {
                FolderError.Text = Loc.F("error.folder", ex.Message);
                FolderError.IsVisible = true;
                return;
            }

            _settings.BaseFolder = folder;
            _settings.BluetoothEnabled = BluetoothTransport.IsSupported && BtYes.IsChecked == true;
            _settings.WifiEnabled = true;
            _settings.StartWithWindows = AutostartBox.IsChecked == true;
            _finished = true;
            Close();
        }
    }
}
