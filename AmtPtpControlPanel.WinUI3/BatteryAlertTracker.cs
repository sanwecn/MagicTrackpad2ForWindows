using System;

namespace AmtPtpControlPanel.WinUI3
{
    public enum BatteryAlertKind
    {
        None,
        Low,
        Critical,
        Recharged,
    }

    public readonly struct BatteryAlertThresholds
    {
        public bool AlertsEnabled { get; init; }
        public int CriticalPercent { get; init; }
        public int LowPercent { get; init; }
        public int RechargedPercent { get; init; }

        public static BatteryAlertThresholds Default => new BatteryAlertThresholds
        {
            AlertsEnabled = true,
            CriticalPercent = 5,
            LowPercent = 10,
            RechargedPercent = 100,
        };
    }

    /// <summary>
    /// Tracks battery alert thresholds and ensures each threshold fires at most once
    /// until the charge level moves back past the threshold.
    /// </summary>
    public sealed class BatteryAlertTracker
    {
        private bool _criticalNotified;
        private bool _lowNotified;
        private bool _rechargedNotified;

        public void Reset()
        {
            _criticalNotified = false;
            _lowNotified = false;
            _rechargedNotified = false;
        }

        public BatteryAlertKind Evaluate(uint level, string source, BatteryAlertThresholds thresholds)
        {
            if (level > 100)
                return BatteryAlertKind.None;

            int critical = Math.Clamp(thresholds.CriticalPercent, 1, 50);
            int low = Math.Clamp(thresholds.LowPercent, 1, 50);
            int recharged = Math.Clamp(thresholds.RechargedPercent, 50, 100);
            bool isUsb = string.Equals(source, "USB", StringComparison.OrdinalIgnoreCase);

            // Reset deduplication flags whenever charge moves past each threshold.
            if (level > critical)
                _criticalNotified = false;
            if (level > low)
                _lowNotified = false;
            if (level < recharged)
                _rechargedNotified = false;

            if (!thresholds.AlertsEnabled)
                return BatteryAlertKind.None;

            if (isUsb)
            {
                if (level >= recharged && !_rechargedNotified)
                {
                    _rechargedNotified = true;
                    return BatteryAlertKind.Recharged;
                }

                return BatteryAlertKind.None;
            }

            // Discharging (Bluetooth): Critical takes precedence over Low.
            if (level <= critical)
            {
                if (!_criticalNotified)
                {
                    _criticalNotified = true;
                    _lowNotified = true;
                    return BatteryAlertKind.Critical;
                }

                return BatteryAlertKind.None;
            }

            if (level <= low && !_lowNotified)
            {
                _lowNotified = true;
                return BatteryAlertKind.Low;
            }

            return BatteryAlertKind.None;
        }
    }

    public static class TrayTooltipFormatter
    {
        // NOTIFYICONDATAW.szTip is 128 WCHARs including the null terminator.
        public const int MaxLength = 127;

        public static string Format(
            string appTitle,
            uint? level,
            string? source,
            string? formattedTime,
            string batteryTooltipFormat,
            string disconnectedText)
        {
            string text;
            if (level is uint pct && !string.IsNullOrEmpty(source) && !string.IsNullOrEmpty(formattedTime))
            {
                text = string.Format(batteryTooltipFormat, appTitle, pct, source, formattedTime);
            }
            else
            {
                text = string.Format("{0} - {1}", appTitle, disconnectedText);
            }

            if (text.Length > MaxLength)
                return text.Substring(0, MaxLength - 1) + "\u2026";

            return text;
        }
    }
}
