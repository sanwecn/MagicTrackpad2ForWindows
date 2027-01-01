using System;
using AmtPtpControlPanel.WinUI3;
using Xunit;

namespace AmtPtpControlPanel.WinUI3.Tests
{
    public sealed class PollingCadencePolicyTests
    {
        [Fact]
        public void ForegroundVisibleUsesWarmUpAndNormalIntervals()
        {
            PollingCadenceDecision warming = PollingCadencePolicy.Evaluate(
                DeviceConnectionState.WarmingUp,
                isWindowForegroundVisible: true,
                backgroundMonitoringEnabled: false);
            Assert.True(warming.ShouldPoll);
            Assert.Equal(TimeSpan.FromSeconds(1), warming.Interval);
            Assert.True(warming.AllowDeviceChangeRefresh);

            PollingCadenceDecision connected = PollingCadencePolicy.Evaluate(
                DeviceConnectionState.Connected,
                isWindowForegroundVisible: true,
                backgroundMonitoringEnabled: false);
            Assert.True(connected.ShouldPoll);
            Assert.Equal(TimeSpan.FromSeconds(10), connected.Interval);
            Assert.True(connected.AllowDeviceChangeRefresh);

            PollingCadenceDecision disconnected = PollingCadencePolicy.Evaluate(
                DeviceConnectionState.Disconnected,
                isWindowForegroundVisible: true,
                backgroundMonitoringEnabled: true);
            Assert.True(disconnected.ShouldPoll);
            Assert.Equal(TimeSpan.FromSeconds(10), disconnected.Interval);
            Assert.True(disconnected.AllowDeviceChangeRefresh);
        }

        [Fact]
        public void HiddenOrMinimizedWithBackgroundMonitoringUses60SecondCadenceAndAllowsDeviceChangeRefresh()
        {
            PollingCadenceDecision connectedBg = PollingCadencePolicy.Evaluate(
                DeviceConnectionState.Connected,
                isWindowForegroundVisible: false,
                backgroundMonitoringEnabled: true);
            Assert.True(connectedBg.ShouldPoll);
            Assert.Equal(TimeSpan.FromSeconds(60), connectedBg.Interval);
            Assert.True(connectedBg.AllowDeviceChangeRefresh);

            PollingCadenceDecision warmingBg = PollingCadencePolicy.Evaluate(
                DeviceConnectionState.WarmingUp,
                isWindowForegroundVisible: false,
                backgroundMonitoringEnabled: true);
            Assert.True(warmingBg.ShouldPoll);
            Assert.Equal(TimeSpan.FromSeconds(60), warmingBg.Interval);
            Assert.True(warmingBg.AllowDeviceChangeRefresh);
        }

        [Fact]
        public void HiddenOrMinimizedWithoutBackgroundMonitoringStopsPollingAndDeviceChangeRefresh()
        {
            PollingCadenceDecision stopped = PollingCadencePolicy.Evaluate(
                DeviceConnectionState.Connected,
                isWindowForegroundVisible: false,
                backgroundMonitoringEnabled: false);
            Assert.False(stopped.ShouldPoll);
            Assert.Equal(TimeSpan.Zero, stopped.Interval);
            Assert.False(stopped.AllowDeviceChangeRefresh);
        }
    }
}
