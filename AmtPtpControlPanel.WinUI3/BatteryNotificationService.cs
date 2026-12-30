using System;
using System.Security;
using Microsoft.Windows.AppNotifications;

namespace AmtPtpControlPanel.WinUI3
{
    /// <summary>
    /// Sends Windows App SDK toast notifications (Microsoft.Windows.AppNotifications)
    /// for battery threshold alerts. Uses standard toast XML without urgent/alarm
    /// scenarios so Windows Focus Assist and Do Not Disturb are respected automatically.
    /// </summary>
    public sealed class BatteryNotificationService : IDisposable
    {
        private bool _registered;
        private bool _disposed;

        public event Action? NotificationActivated;

        public void Initialize()
        {
            if (_registered || _disposed)
                return;

            try
            {
                AppNotificationManager manager = AppNotificationManager.Default;
                manager.NotificationInvoked += OnNotificationInvoked;
                manager.Register();
                _registered = true;
            }
            catch
            {
                // Best-effort: toast registration may be unavailable in restricted environments.
            }
        }

        private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
        {
            NotificationActivated?.Invoke();
        }

        public void ShowBatteryAlert(BatteryAlertKind alertKind, uint level)
        {
            if (!_registered || _disposed || alertKind == BatteryAlertKind.None)
                return;

            string title;
            string body;

            switch (alertKind)
            {
                case BatteryAlertKind.Critical:
                    title = LocalizationManager.GetString(
                        "Notification.CriticalTitle",
                        "Magic Trackpad 2 battery critical");
                    body = string.Format(
                        LocalizationManager.GetString(
                            "Notification.CriticalBody",
                            "Battery is critically low ({0}%). Connect your trackpad to charge now."),
                        level);
                    break;

                case BatteryAlertKind.Low:
                    title = LocalizationManager.GetString(
                        "Notification.LowTitle",
                        "Magic Trackpad 2 battery low");
                    body = string.Format(
                        LocalizationManager.GetString(
                            "Notification.LowBody",
                            "Battery is low ({0}%). Connect your trackpad to charge soon."),
                        level);
                    break;

                case BatteryAlertKind.Recharged:
                    title = LocalizationManager.GetString(
                        "Notification.RechargedTitle",
                        "Magic Trackpad 2 recharged");
                    body = string.Format(
                        LocalizationManager.GetString(
                            "Notification.RechargedBody",
                            "Battery is charged to {0}%. You can unplug your trackpad."),
                        level);
                    break;

                default:
                    return;
            }

            try
            {
                string escapedTitle = SecurityElement.Escape(title) ?? string.Empty;
                string escapedBody = SecurityElement.Escape(body) ?? string.Empty;
                string xml =
                    $"<toast><visual><binding template=\"ToastGeneric\">" +
                    $"<text>{escapedTitle}</text>" +
                    $"<text>{escapedBody}</text>" +
                    $"</binding></visual></toast>";

                AppNotification notification = new AppNotification(xml);
                AppNotificationManager.Default.Show(notification);
            }
            catch
            {
                // Ignore toast delivery failures when Windows notifications are disabled.
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            if (_registered)
            {
                try
                {
                    AppNotificationManager manager = AppNotificationManager.Default;
                    manager.NotificationInvoked -= OnNotificationInvoked;
                    manager.Unregister();
                }
                catch
                {
                }
                _registered = false;
            }
        }
    }
}
