using System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace AmtPtpControlPanel.WinUI3
{
    public partial class App : Application
    {
        private Window? _window;
        private SingleInstanceCoordinator? _singleInstance;

        public App()
        {
            InitializeComponent();
            LocalizationManager.Initialize();
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            string[] commandLineArgs = Environment.GetCommandLineArgs();
            if (ElevationHelper.TryRunElevatedApplyFromArgs(commandLineArgs, out int exitCode))
            {
                Environment.Exit(exitCode);
                return;
            }

            bool startMinimized = StartupRegistryPolicy.HasMinimizedArgument(commandLineArgs);

            _singleInstance = SingleInstanceCoordinator.TryAcquire();
            if (!_singleInstance.IsPrimaryInstance)
            {
                if (!startMinimized)
                {
                    SingleInstanceCoordinator.SignalExistingInstanceToActivate();
                }

                _singleInstance.Dispose();
                _singleInstance = null;
                Environment.Exit(0);
                return;
            }

            var window = new MainWindow(startMinimized);

            // Set the size before activation so the window does not visibly
            // resize shortly after it appears. Under PerMonitorV2 awareness,
            // AppWindow.Resize takes physical pixels, so scale from DIPs by the
            // active monitor DPI and clamp to the monitor work area.
            double scale = window.GetDpiScale();
            int workAreaWidth = 0;
            int workAreaHeight = 0;

            DisplayArea? displayArea = DisplayArea.GetFromWindowId(
                window.AppWindow.Id,
                DisplayAreaFallback.Nearest);
            if (displayArea != null)
            {
                RectInt32 workArea = displayArea.WorkArea;
                workAreaWidth = workArea.Width;
                workAreaHeight = workArea.Height;
            }

            (int width, int height) = WindowSizing.CalculateClampedPixelSize(
                WindowSizing.DefaultWindowWidthDip,
                WindowSizing.DefaultWindowHeightDip,
                scale,
                workAreaWidth,
                workAreaHeight);

            window.AppWindow.Resize(new SizeInt32(width, height));
            window.Closed += (_, _) =>
            {
                _singleInstance?.Dispose();
                _singleInstance = null;
            };

            _window = window;
            if (startMinimized)
            {
                window.StartMinimizedToTray();
            }
            else
            {
                window.EnsureBackgroundServicesStarted();
                window.Activate();
            }
        }
    }
}
