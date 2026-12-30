using System;
using Microsoft.Win32;

namespace AmtPtpControlPanel.WinUI3
{
    /// <summary>
    /// Per-user tray companion, polling, alert, and startup preferences stored in
    /// HKCU\Software\AmtPtpControlPanel (alongside LiveViewSettings and UI language)
    /// and HKCU\Software\Microsoft\Windows\CurrentVersion\Run.
    /// </summary>
    public static class CompanionSettings
    {
        private const string RegistryPath = @"Software\AmtPtpControlPanel";
        private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "AmtPtpControlPanel";

        public const int DefaultPollIntervalMinutes = 15;
        public const int DefaultCriticalThreshold = 5;
        public const int DefaultLowThreshold = 10;
        public const int DefaultRechargedThreshold = 100;

        public static bool MinimizeToTray
        {
            get => Read("MinimizeToTray", 1) != 0;
            set => Write("MinimizeToTray", value ? 1 : 0);
        }

        public static int BatteryPollIntervalMinutes
        {
            get => Math.Clamp(Read("BatteryPollIntervalMinutes", DefaultPollIntervalMinutes), 1, 120);
            set => Write("BatteryPollIntervalMinutes", Math.Clamp(value, 1, 120));
        }

        public static bool BatteryAlertsEnabled
        {
            get => Read("BatteryAlertsEnabled", 1) != 0;
            set => Write("BatteryAlertsEnabled", value ? 1 : 0);
        }

        public static int CriticalBatteryThreshold
        {
            get => Math.Clamp(Read("CriticalBatteryThreshold", DefaultCriticalThreshold), 1, 50);
            set => Write("CriticalBatteryThreshold", Math.Clamp(value, 1, 50));
        }

        public static int LowBatteryThreshold
        {
            get => Math.Clamp(Read("LowBatteryThreshold", DefaultLowThreshold), 1, 50);
            set => Write("LowBatteryThreshold", Math.Clamp(value, 1, 50));
        }

        public static int RechargedBatteryThreshold
        {
            get => Math.Clamp(Read("RechargedBatteryThreshold", DefaultRechargedThreshold), 50, 100);
            set => Write("RechargedBatteryThreshold", Math.Clamp(value, 50, 100));
        }

        public static BatteryAlertThresholds GetAlertThresholds() => new BatteryAlertThresholds
        {
            AlertsEnabled = BatteryAlertsEnabled,
            CriticalPercent = CriticalBatteryThreshold,
            LowPercent = LowBatteryThreshold,
            RechargedPercent = RechargedBatteryThreshold,
        };

        public static bool StartWithWindows
        {
            get
            {
                try
                {
                    using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath))
                    {
                        string? value = key?.GetValue(RunValueName) as string;
                        return !string.IsNullOrWhiteSpace(value);
                    }
                }
                catch
                {
                    return false;
                }
            }
            set
            {
                try
                {
                    using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunRegistryPath, true))
                    {
                        if (value)
                        {
                            string? exePath = Environment.ProcessPath;
                            if (!string.IsNullOrWhiteSpace(exePath))
                            {
                                key.SetValue(RunValueName, $"\"{exePath}\" --minimized");
                            }
                        }
                        else
                        {
                            key.DeleteValue(RunValueName, throwOnMissingValue: false);
                        }
                    }
                }
                catch
                {
                    // Best-effort per-user startup registration.
                }
            }
        }

        private static int Read(string name, int fallback)
        {
            try
            {
                using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(RegistryPath))
                {
                    if (key?.GetValue(name) is int value)
                        return value;
                }
            }
            catch
            {
            }

            return fallback;
        }

        private static void Write(string name, int value)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryPath, true))
                {
                    key.SetValue(name, value);
                }
            }
            catch
            {
                // Per-user preference; ignore failures.
            }
        }
    }
}
