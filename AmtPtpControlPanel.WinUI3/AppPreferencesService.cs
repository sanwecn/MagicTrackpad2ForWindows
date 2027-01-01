using System;
using Microsoft.Win32;

namespace AmtPtpControlPanel.WinUI3
{
    public readonly record struct AppPreferencesSnapshot(
        bool MinimizeToTrayOnClose,
        bool LowBatteryAlertEnabled,
        int LowBatteryAlertThresholdPercent)
    {
        public static AppPreferencesSnapshot Defaults => new AppPreferencesSnapshot(
            MinimizeToTrayOnClose: true,
            LowBatteryAlertEnabled: true,
            LowBatteryAlertThresholdPercent: LowBatteryAlertStateMachine.DefaultLowThresholdPercent);

        public LowBatteryAlertOptions ToAlertOptions() => new LowBatteryAlertOptions(
            Enabled: LowBatteryAlertEnabled,
            LowThresholdPercent: LowBatteryAlertStateMachine.NormalizeLowThreshold(LowBatteryAlertThresholdPercent));
    }

    public interface IAppPreferencesStore
    {
        int? ReadInt32(string name);
        void WriteInt32(string name, int value);
    }

    public sealed class WindowsAppPreferencesStore : IAppPreferencesStore
    {
        public const string RegistryPath = @"Software\AmtPtpControlPanel";

        public int? ReadInt32(string name)
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: false);
            return key?.GetValue(name) is int value ? value : null;
        }

        public void WriteInt32(string name, int value)
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryPath, writable: true);
            key.SetValue(name, value, RegistryValueKind.DWord);
        }
    }

    /// <summary>
    /// Persists companion-app preferences (tray residency and low-battery alerts)
    /// under HKCU\Software\AmtPtpControlPanel alongside UI language and live view options.
    /// </summary>
    public sealed class AppPreferencesService
    {
        public const string MinimizeToTrayOnCloseValueName = "MinimizeToTrayOnClose";
        public const string LowBatteryAlertEnabledValueName = "LowBatteryAlertEnabled";
        public const string LowBatteryAlertThresholdValueName = "LowBatteryAlertThreshold";

        private readonly IAppPreferencesStore _store;

        public AppPreferencesService()
            : this(new WindowsAppPreferencesStore())
        {
        }

        public AppPreferencesService(IAppPreferencesStore store)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
        }

        public AppPreferencesSnapshot Load()
        {
            bool minimizeToTray = ReadBool(MinimizeToTrayOnCloseValueName, defaultValue: true);
            bool alertEnabled = ReadBool(LowBatteryAlertEnabledValueName, defaultValue: true);
            int rawThreshold = ReadInt(LowBatteryAlertThresholdValueName, LowBatteryAlertStateMachine.DefaultLowThresholdPercent);
            int threshold = LowBatteryAlertStateMachine.NormalizeLowThreshold(rawThreshold);

            return new AppPreferencesSnapshot(minimizeToTray, alertEnabled, threshold);
        }

        public void SaveMinimizeToTrayOnClose(bool enabled) =>
            WriteInt(MinimizeToTrayOnCloseValueName, enabled ? 1 : 0);

        public void SaveLowBatteryAlertEnabled(bool enabled) =>
            WriteInt(LowBatteryAlertEnabledValueName, enabled ? 1 : 0);

        public void SaveLowBatteryAlertThreshold(int thresholdPercent) =>
            WriteInt(LowBatteryAlertThresholdValueName, LowBatteryAlertStateMachine.NormalizeLowThreshold(thresholdPercent));

        private bool ReadBool(string name, bool defaultValue)
        {
            int fallback = defaultValue ? 1 : 0;
            return ReadInt(name, fallback) != 0;
        }

        private int ReadInt(string name, int fallback)
        {
            try
            {
                return _store.ReadInt32(name) ?? fallback;
            }
            catch
            {
                return fallback;
            }
        }

        private void WriteInt(string name, int value)
        {
            try
            {
                _store.WriteInt32(name, value);
            }
            catch
            {
                // Best-effort persistence for user preferences.
            }
        }
    }
}
