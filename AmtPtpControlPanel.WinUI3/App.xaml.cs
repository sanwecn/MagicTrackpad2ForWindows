using System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace AmtPtpControlPanel.WinUI3
{
    public partial class App : Application
    {
        private Window? _window;

        public App()
        {
            InitializeComponent();
            LocalizationManager.Initialize();
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            if (ElevationHelper.TryRunElevatedApplyFromArgs(Environment.GetCommandLineArgs(), out int exitCode))
            {
                Environment.Exit(exitCode);
                return;
            }

            var window = new MainWindow();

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

            _window = window;
            window.Activate();
        }
    }
}
