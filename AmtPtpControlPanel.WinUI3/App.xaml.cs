using System.Threading;
using Microsoft.UI.Xaml;

namespace AmtPtpControlPanel.WinUI3
{
    public partial class App : Application
    {
        private readonly bool _startMinimized;
        private readonly EventWaitHandle? _activateEvent;
        private MainWindow? _window;

        public App()
            : this(false, null)
        {
        }

        public App(bool startMinimized, EventWaitHandle? activateEvent)
        {
            _startMinimized = startMinimized;
            _activateEvent = activateEvent;

            InitializeComponent();
            LocalizationManager.Initialize();
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            MainWindow window = new MainWindow(_startMinimized, _activateEvent);

            // Set the size before activation so the window does not visibly
            // resize shortly after it appears.
            window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1121, 774));

            _window = window;
            window.InitializeCompanion();

            if (_startMinimized)
            {
                window.HideToTray();
            }
            else
            {
                window.ShowAndActivate();
            }
        }
    }
}
