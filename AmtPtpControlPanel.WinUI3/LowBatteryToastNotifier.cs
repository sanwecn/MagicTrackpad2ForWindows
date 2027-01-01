using System;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace AmtPtpControlPanel.WinUI3
{
    /// <summary>
    /// Sends standard Windows Toast notifications for Bluetooth low-battery events
    /// via Windows App SDK's AppNotificationManager, with graceful degradation for
    /// unpackaged deployments where notification registration may fail.
    /// </summary>
    internal sealed class LowBatteryToastNotifier : IDisposable
    {
        public event Action? OpenRequested;

        private bool _registered;
        private bool _disposed;

        public void Initialize()
        {
            if (_disposed || _registered)
                return;

            try
            {
                if (!AppNotificationManager.IsSupported())
                    return;

                AppNotificationManager manager = AppNotificationManager.Default;
                manager.NotificationInvoked += OnNotificationInvoked;
                manager.Register();
                _registered = true;
            }
            catch
            {
                // Unpackaged apps (WindowsPackageType=None) may fail registration in some
                // environments; degrade silently without disrupting the main application.
                _registered = false;
            }
        }

        public void ShowLowBatteryNotification(
            LowBatteryAlertLevel level,
            uint batteryPercent,
            Func<string, string, string> localize)
        {
            if (_disposed || !_registered || level == LowBatteryAlertLevel.None)
                return;

            string title = level == LowBatteryAlertLevel.Critical
                ? localize("Notification.CriticalBatteryTitle", "Magic Trackpad 2 battery critically low")
                : localize("Notification.LowBatteryTitle", "Magic Trackpad 2 battery low");

            string body = level == LowBatteryAlertLevel.Critical
                ? string.Format(
                    localize("Notification.CriticalBatteryBody", "Bluetooth battery is at {0}%. Connect via USB soon to avoid disconnecting."),
                    batteryPercent)
                : string.Format(
                    localize("Notification.LowBatteryBody", "Bluetooth battery is at {0}%. Connect via USB to recharge."),
                    batteryPercent);

            string openActionText = localize("Tray.OpenControlPanel", "Open Control Panel");

            try
            {
                AppNotification notification = new AppNotificationBuilder()
                    .AddArgument("action", "open")
                    .AddText(title)
                    .AddText(body)
                    .AddButton(new AppNotificationButton(openActionText)
                        .AddArgument("action", "open"))
                    .BuildNotification();

                AppNotificationManager.Default.Show(notification);
            }
            catch
            {
                // Notification delivery is best-effort only.
            }
        }

        private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
        {
            if (_disposed)
                return;

            OpenRequested?.Invoke();
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            if (!_registered)
                return;

            _registered = false;
            try
            {
                AppNotificationManager manager = AppNotificationManager.Default;
                manager.NotificationInvoked -= OnNotificationInvoked;
                manager.Unregister();
            }
            catch
            {
                // Ignore cleanup failures during shutdown.
            }
        }
    }
}
