using System;
using Microsoft.UI.Xaml;

namespace AmtPtpControlPanel.WinUI3
{
    public partial class App : Application
    {
        private const string SyncSettingsFlag = "--sync-settings";

        private Window? _window;

        public App()
        {
            InitializeComponent();
            if (!IsSyncSettingsRequested(Environment.GetCommandLineArgs()))
            {
                LocalizationManager.Initialize();
            }
        }

        internal static bool IsSyncSettingsRequested(string[]? commandLineArgs, string? launchArguments = null)
        {
            if (commandLineArgs != null)
            {
                for (int i = 1; i < commandLineArgs.Length; i++)
                {
                    if (string.Equals(commandLineArgs[i], SyncSettingsFlag, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(launchArguments))
            {
                string[] tokens = launchArguments.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                foreach (string token in tokens)
                {
                    if (string.Equals(token.Trim('"'), SyncSettingsFlag, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            return false;
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            if (IsSyncSettingsRequested(Environment.GetCommandLineArgs(), args?.Arguments))
            {
                SettingsService.SyncMissingValues();
                UsbDevice.ReloadSettings();
                BtDevice.SendIoctl(BtDevice.IOCTL_RELOAD_SETTINGS);
                Exit();
                return;
            }

            var window = new MainWindow();

            // Set the size before activation so the window does not visibly
            // resize shortly after it appears.
            window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1121, 774));

            _window = window;
            window.Activate();
        }
    }
}
