using System;
using AmtPtpControlPanel.Shared;

namespace AmtPtpControlPanel.WinUI3
{
    /// <summary>
    /// Formats localized system tray tooltip and status menu strings for
    /// <see cref="DeviceStatusSnapshot"/> while respecting the Win32
    /// NOTIFYICONDATAW.szTip 128-WCHAR buffer limit (127 characters + NUL).
    /// </summary>
    public static class TrayTooltipFormatter
    {
        public const int MaxTooltipLength = 127;

        public static string FormatTooltip(
            DeviceStatusSnapshot snapshot,
            Func<string, string, string> localize)
        {
            if (localize == null)
                throw new ArgumentNullException(nameof(localize));

            string appName = localize("Tray.AppShortName", "Magic Trackpad 2");
            string statusLine = FormatStatusSummary(snapshot, localize);

            string combined = string.IsNullOrWhiteSpace(statusLine)
                ? appName
                : $"{appName} - {statusLine}";

            return TruncateForNotifyIcon(combined);
        }

        public static string FormatStatusSummary(
            DeviceStatusSnapshot snapshot,
            Func<string, string, string> localize)
        {
            if (localize == null)
                throw new ArgumentNullException(nameof(localize));

            switch (snapshot.State)
            {
                case DeviceConnectionState.Connected when snapshot.BatteryLevel is uint level && level <= 100:
                    if (snapshot.Transport == DeviceBatterySource.Usb)
                    {
                        return string.Format(
                            localize("Tray.StatusUsbCharging", "USB (Charging): {0}%"),
                            level);
                    }

                    return string.Format(
                        localize("Tray.StatusBluetooth", "Bluetooth: {0}%"),
                        level);

                case DeviceConnectionState.WarmingUp:
                    return localize("Tray.StatusWarmingUp", "Bluetooth: Reading battery...");

                case DeviceConnectionState.Disconnected:
                    return localize("Tray.StatusDisconnected", "Disconnected");

                case DeviceConnectionState.Unavailable when snapshot.BluetoothAccessDenied:
                    return localize("Tray.StatusBluetoothRestricted", "Bluetooth access restricted");

                case DeviceConnectionState.Unavailable:
                    return localize("Tray.StatusUnavailable", "Status unavailable");

                default:
                    return localize("Tray.StatusChecking", "Checking device status...");
            }
        }

        public static string TruncateForNotifyIcon(string? text, int maxLength = MaxTooltipLength)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            if (maxLength <= 0)
                return string.Empty;

            if (text.Length <= maxLength)
                return text;

            if (maxLength == 1)
                return "\u2026";

            return text.Substring(0, maxLength - 1) + "\u2026";
        }
    }
}
