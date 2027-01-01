using System;
using AmtPtpControlPanel.Shared;
using AmtPtpControlPanel.WinUI3;
using Xunit;

namespace AmtPtpControlPanel.WinUI3.Tests
{
    public sealed class TrayTooltipFormatterTests
    {
        private static string FallbackLocalize(string key, string fallback) => fallback;

        [Fact]
        public void FormatsAllFivePrimaryStatesPlusFallbacks()
        {
            DateTime now = new DateTime(2027, 1, 1, 12, 0, 0);

            string btTip = TrayTooltipFormatter.FormatTooltip(
                new DeviceStatusSnapshot(DeviceConnectionState.Connected, DeviceBatterySource.Bluetooth, 82, now),
                FallbackLocalize);
            Assert.Equal("Magic Trackpad 2 - Bluetooth: 82%", btTip);

            string usbTip = TrayTooltipFormatter.FormatTooltip(
                new DeviceStatusSnapshot(DeviceConnectionState.Connected, DeviceBatterySource.Usb, 64, now),
                FallbackLocalize);
            Assert.Equal("Magic Trackpad 2 - USB (Charging): 64%", usbTip);

            string warmingTip = TrayTooltipFormatter.FormatTooltip(
                new DeviceStatusSnapshot(DeviceConnectionState.WarmingUp, DeviceBatterySource.Bluetooth, null, null),
                FallbackLocalize);
            Assert.Equal("Magic Trackpad 2 - Bluetooth: Reading battery...", warmingTip);

            string disconnectedTip = TrayTooltipFormatter.FormatTooltip(
                DeviceStatusSnapshot.Disconnected,
                FallbackLocalize);
            Assert.Equal("Magic Trackpad 2 - Disconnected", disconnectedTip);

            string btRestrictedTip = TrayTooltipFormatter.FormatTooltip(
                DeviceStatusSnapshot.Unavailable with { BluetoothAccessDenied = true },
                FallbackLocalize);
            Assert.Equal("Magic Trackpad 2 - Bluetooth access restricted", btRestrictedTip);

            string unavailableTip = TrayTooltipFormatter.FormatTooltip(
                DeviceStatusSnapshot.Unavailable,
                FallbackLocalize);
            Assert.Equal("Magic Trackpad 2 - Status unavailable", unavailableTip);

            string checkingTip = TrayTooltipFormatter.FormatTooltip(
                DeviceStatusSnapshot.Checking,
                FallbackLocalize);
            Assert.Equal("Magic Trackpad 2 - Checking device status...", checkingTip);
        }

        [Fact]
        public void TruncatesOverlyLongLocalizedStringsTo127CharactersMax()
        {
            string veryLongLocalized = new string('あ', 200);
            string tooltip = TrayTooltipFormatter.FormatTooltip(
                DeviceStatusSnapshot.Disconnected,
                (key, fallback) => key == "Tray.StatusDisconnected" ? veryLongLocalized : fallback);

            Assert.Equal(TrayTooltipFormatter.MaxTooltipLength, tooltip.Length);
            Assert.EndsWith("\u2026", tooltip);

            string exact127 = new string('A', TrayTooltipFormatter.MaxTooltipLength);
            Assert.Equal(exact127, TrayTooltipFormatter.TruncateForNotifyIcon(exact127));

            string over127 = new string('B', TrayTooltipFormatter.MaxTooltipLength + 1);
            string truncated = TrayTooltipFormatter.TruncateForNotifyIcon(over127);
            Assert.Equal(TrayTooltipFormatter.MaxTooltipLength, truncated.Length);
            Assert.EndsWith("\u2026", truncated);
        }
    }
}
