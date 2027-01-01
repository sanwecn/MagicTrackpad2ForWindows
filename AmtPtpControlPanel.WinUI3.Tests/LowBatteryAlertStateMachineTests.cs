using System;
using AmtPtpControlPanel.Shared;
using AmtPtpControlPanel.WinUI3;
using Xunit;

namespace AmtPtpControlPanel.WinUI3.Tests
{
    public sealed class LowBatteryAlertStateMachineTests
    {
        private static DeviceStatusSnapshot Bt(uint level) =>
            new DeviceStatusSnapshot(DeviceConnectionState.Connected, DeviceBatterySource.Bluetooth, level, DateTime.UtcNow);

        private static DeviceStatusSnapshot Usb(uint level) =>
            new DeviceStatusSnapshot(DeviceConnectionState.Connected, DeviceBatterySource.Usb, level, DateTime.UtcNow);

        [Fact]
        public void BluetoothDropBelowThresholdTriggersOnceAndSuppressesJitterWithinHysteresisBand()
        {
            LowBatteryAlertStateMachine sm = new LowBatteryAlertStateMachine();
            LowBatteryAlertOptions options = LowBatteryAlertOptions.Default; // 20% low, 10% critical, 5% hysteresis

            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(35), options));
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(21), options));

            // First crossing at or below 20% triggers Low alert
            Assert.Equal(LowBatteryAlertLevel.Low, sm.Evaluate(Bt(20), options));
            Assert.True(sm.IsLowAlertActive);
            Assert.False(sm.IsCriticalAlertActive);

            // Repeated jitter between 19% and 24% must not re-trigger
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(19), options));
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(20), options));
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(24), options));
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(19), options));
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(23), options));

            // Crossing at or below 10% triggers Critical alert once
            Assert.Equal(LowBatteryAlertLevel.Critical, sm.Evaluate(Bt(10), options));
            Assert.True(sm.IsCriticalAlertActive);
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(9), options));
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(14), options));
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(10), options));

            // Recharging to 25% (>= 20 + 5) resets both Low and Critical flags
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(25), options));
            Assert.False(sm.IsLowAlertActive);
            Assert.False(sm.IsCriticalAlertActive);

            // Subsequent drop to 20% triggers Low again
            Assert.Equal(LowBatteryAlertLevel.Low, sm.Evaluate(Bt(20), options));
        }

        [Fact]
        public void DirectDropToCriticalSuppressesRedundantLowAlertOnSlightRecovery()
        {
            LowBatteryAlertStateMachine sm = new LowBatteryAlertStateMachine();
            LowBatteryAlertOptions options = LowBatteryAlertOptions.Default;

            Assert.Equal(LowBatteryAlertLevel.Critical, sm.Evaluate(Bt(8), options));
            Assert.True(sm.IsCriticalAlertActive);
            Assert.True(sm.IsLowAlertActive);

            // Slight bounce to 12% must not fire a redundant Low alert
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(12), options));

            // Reaching 15% (>= 10 + 5) resets Critical only; Low stays active until 25%
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(15), options));
            Assert.False(sm.IsCriticalAlertActive);
            Assert.True(sm.IsLowAlertActive);

            // Dropping back to 10% re-triggers Critical
            Assert.Equal(LowBatteryAlertLevel.Critical, sm.Evaluate(Bt(10), options));
        }

        [Fact]
        public void UsbConnectionAndDisconnectionSuppressAndResetAlerts()
        {
            LowBatteryAlertStateMachine sm = new LowBatteryAlertStateMachine();
            LowBatteryAlertOptions options = LowBatteryAlertOptions.Default;

            Assert.Equal(LowBatteryAlertLevel.Low, sm.Evaluate(Bt(18), options));
            Assert.Equal(LowBatteryAlertLevel.Critical, sm.Evaluate(Bt(9), options));

            // Plugging in USB charging suppresses and resets
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Usb(9), options));
            Assert.False(sm.IsLowAlertActive);
            Assert.False(sm.IsCriticalAlertActive);

            // Returning to Bluetooth at 18% triggers again because USB reset state
            Assert.Equal(LowBatteryAlertLevel.Low, sm.Evaluate(Bt(18), options));

            // Disconnecting suppresses and resets
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(DeviceStatusSnapshot.Disconnected, options));
            Assert.False(sm.IsLowAlertActive);
            Assert.False(sm.IsCriticalAlertActive);

            // Reconnecting on Bluetooth at 18% triggers again
            Assert.Equal(LowBatteryAlertLevel.Low, sm.Evaluate(Bt(18), options));
        }

        [Fact]
        public void TransientNonConnectedStatesDoNotResetActiveSuppression()
        {
            LowBatteryAlertStateMachine sm = new LowBatteryAlertStateMachine();
            LowBatteryAlertOptions options = LowBatteryAlertOptions.Default;

            Assert.Equal(LowBatteryAlertLevel.Low, sm.Evaluate(Bt(18), options));

            // Transient warming up / unavailable / checking should not cause duplicate spam
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(DeviceStatusSnapshot.Checking, options));
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(DeviceStatusSnapshot.Unavailable, options));
            Assert.Equal(
                LowBatteryAlertLevel.None,
                sm.Evaluate(new DeviceStatusSnapshot(DeviceConnectionState.WarmingUp, DeviceBatterySource.Bluetooth, null, null), options));

            Assert.True(sm.IsLowAlertActive);
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(18), options));
        }

        [Fact]
        public void DisabledAlertsNeverEmitAndResetState()
        {
            LowBatteryAlertStateMachine sm = new LowBatteryAlertStateMachine();
            LowBatteryAlertOptions disabled = new LowBatteryAlertOptions(Enabled: false, LowThresholdPercent: 20);

            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(20), disabled));
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(5), disabled));
            Assert.False(sm.IsLowAlertActive);
            Assert.False(sm.IsCriticalAlertActive);
        }

        [Fact]
        public void ConfigurableLowThresholdsAndNormalizationWorkCorrectly()
        {
            Assert.Equal(15, LowBatteryAlertStateMachine.NormalizeLowThreshold(15));
            Assert.Equal(20, LowBatteryAlertStateMachine.NormalizeLowThreshold(20));
            Assert.Equal(25, LowBatteryAlertStateMachine.NormalizeLowThreshold(25));
            Assert.Equal(20, LowBatteryAlertStateMachine.NormalizeLowThreshold(99));
            Assert.Equal(20, LowBatteryAlertStateMachine.NormalizeLowThreshold(-5));

            LowBatteryAlertStateMachine sm = new LowBatteryAlertStateMachine();
            LowBatteryAlertOptions options25 = new LowBatteryAlertOptions(Enabled: true, LowThresholdPercent: 25);

            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(26), options25));
            Assert.Equal(LowBatteryAlertLevel.Low, sm.Evaluate(Bt(25), options25));
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(29), options25));
            Assert.Equal(LowBatteryAlertLevel.None, sm.Evaluate(Bt(30), options25));
            Assert.False(sm.IsLowAlertActive);
        }
    }
}
