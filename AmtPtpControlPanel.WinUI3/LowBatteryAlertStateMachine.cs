using System;
using AmtPtpControlPanel.Shared;

namespace AmtPtpControlPanel.WinUI3
{
    public enum LowBatteryAlertLevel
    {
        None = 0,
        Low = 1,
        Critical = 2
    }

    public readonly record struct LowBatteryAlertOptions(
        bool Enabled,
        int LowThresholdPercent = LowBatteryAlertStateMachine.DefaultLowThresholdPercent,
        int CriticalThresholdPercent = LowBatteryAlertStateMachine.FixedCriticalThresholdPercent,
        int HysteresisPercent = LowBatteryAlertStateMachine.DefaultHysteresisPercent)
    {
        public static LowBatteryAlertOptions Default => new LowBatteryAlertOptions(
            Enabled: true,
            LowThresholdPercent: LowBatteryAlertStateMachine.DefaultLowThresholdPercent,
            CriticalThresholdPercent: LowBatteryAlertStateMachine.FixedCriticalThresholdPercent,
            HysteresisPercent: LowBatteryAlertStateMachine.DefaultHysteresisPercent);
    }

    /// <summary>
    /// Pure hysteresis state machine for Bluetooth low-battery notifications.
    /// Evaluates only valid Bluetooth connected battery readings, suppresses
    /// jitter around thresholds via a 5% recovery band, and resets on USB
    /// charging or device disconnection.
    /// </summary>
    public sealed class LowBatteryAlertStateMachine
    {
        public const int DefaultLowThresholdPercent = 20;
        public const int FixedCriticalThresholdPercent = 10;
        public const int DefaultHysteresisPercent = 5;

        public static readonly int[] SupportedLowThresholds = { 15, 20, 25 };

        private bool _lowAlerted;
        private bool _criticalAlerted;

        public bool IsLowAlertActive => _lowAlerted;
        public bool IsCriticalAlertActive => _criticalAlerted;

        public static int NormalizeLowThreshold(int thresholdPercent)
        {
            foreach (int supported in SupportedLowThresholds)
            {
                if (supported == thresholdPercent)
                    return supported;
            }

            return DefaultLowThresholdPercent;
        }

        public void Reset()
        {
            _lowAlerted = false;
            _criticalAlerted = false;
        }

        public LowBatteryAlertLevel Evaluate(DeviceStatusSnapshot snapshot, LowBatteryAlertOptions options)
        {
            if (!options.Enabled)
            {
                Reset();
                return LowBatteryAlertLevel.None;
            }

            if (snapshot.State == DeviceConnectionState.Disconnected)
            {
                Reset();
                return LowBatteryAlertLevel.None;
            }

            if (snapshot.State == DeviceConnectionState.Connected &&
                snapshot.Transport == DeviceBatterySource.Usb)
            {
                Reset();
                return LowBatteryAlertLevel.None;
            }

            if (snapshot.State != DeviceConnectionState.Connected ||
                snapshot.Transport != DeviceBatterySource.Bluetooth ||
                snapshot.BatteryLevel is not uint rawLevel ||
                rawLevel > 100)
            {
                return LowBatteryAlertLevel.None;
            }

            int level = (int)rawLevel;
            int lowThreshold = Math.Clamp(options.LowThresholdPercent, 1, 95);
            int criticalThreshold = Math.Clamp(options.CriticalThresholdPercent, 1, lowThreshold);
            int hysteresis = Math.Max(0, options.HysteresisPercent);

            if (_lowAlerted && level >= lowThreshold + hysteresis)
                _lowAlerted = false;

            if (_criticalAlerted && level >= criticalThreshold + hysteresis)
                _criticalAlerted = false;

            if (level <= criticalThreshold)
            {
                _lowAlerted = true;
                if (!_criticalAlerted)
                {
                    _criticalAlerted = true;
                    return LowBatteryAlertLevel.Critical;
                }

                return LowBatteryAlertLevel.None;
            }

            if (level <= lowThreshold)
            {
                if (!_lowAlerted)
                {
                    _lowAlerted = true;
                    return LowBatteryAlertLevel.Low;
                }

                return LowBatteryAlertLevel.None;
            }

            return LowBatteryAlertLevel.None;
        }
    }
}
