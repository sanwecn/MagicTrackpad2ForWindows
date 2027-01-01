using System;
using AmtPtpControlPanel.Shared;
using AmtPtpControlPanel.WinUI3;
using Xunit;

namespace AmtPtpControlPanel.WinUI3.Tests
{
    public sealed class PreviewAvailabilityEvaluatorTests
    {
        private static readonly DeviceStatusSnapshot ConnectedUsb = new(
            DeviceConnectionState.Connected,
            DeviceBatterySource.Usb,
            85,
            DateTime.UtcNow);

        private static readonly DeviceStatusSnapshot ConnectedBluetooth = new(
            DeviceConnectionState.Connected,
            DeviceBatterySource.Bluetooth,
            72,
            DateTime.UtcNow);

        private static readonly DeviceStatusSnapshot WarmingUpBluetooth = new(
            DeviceConnectionState.WarmingUp,
            DeviceBatterySource.Bluetooth,
            null,
            null);

        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public void Evaluate_DisabledMode_HidesHintAndDisablesPreview(bool isAdmin, bool savedAllowNonAdmin)
        {
            PreviewAvailabilityResult result = PreviewAvailabilityEvaluator.Evaluate(
                ClickMode.Disabled,
                ConnectedUsb,
                isAdmin,
                savedAllowNonAdmin);

            Assert.Equal(PreviewAvailability.DisabledByMode, result.Availability);
            Assert.False(result.CanTestClick);
            Assert.False(result.ShouldAutoPreview);
            Assert.False(result.ShowHint);
            Assert.Equal(string.Empty, result.HintResourceKey);
        }

        [Fact]
        public void Evaluate_StandardMacOS_ConnectedAdmin_IsAvailableWithAutoPreview()
        {
            PreviewAvailabilityResult result = PreviewAvailabilityEvaluator.Evaluate(
                ClickMode.StandardMacOS,
                ConnectedUsb,
                isAdmin: true,
                savedAllowNonAdminAccess: false);

            Assert.Equal(PreviewAvailability.Available, result.Availability);
            Assert.True(result.CanTestClick);
            Assert.True(result.ShouldAutoPreview);
            Assert.True(result.ShowHint);
            Assert.Equal(PreviewAvailabilityEvaluator.LiveHintKey, result.HintResourceKey);
        }

        [Fact]
        public void Evaluate_MaximumFeedback_ConnectedAdmin_IsAvailableWithoutAutoPreview()
        {
            PreviewAvailabilityResult result = PreviewAvailabilityEvaluator.Evaluate(
                ClickMode.MaximumFeedback,
                ConnectedBluetooth,
                isAdmin: true,
                savedAllowNonAdminAccess: false);

            Assert.Equal(PreviewAvailability.Available, result.Availability);
            Assert.True(result.CanTestClick);
            Assert.False(result.ShouldAutoPreview);
            Assert.True(result.ShowHint);
            Assert.Equal(PreviewAvailabilityEvaluator.LiveHintKey, result.HintResourceKey);
        }

        [Theory]
        [InlineData(ClickMode.StandardMacOS, true)]
        [InlineData(ClickMode.MaximumFeedback, false)]
        public void Evaluate_ConnectedNonAdminWithSavedAllowNonAdmin_IsAvailable(
            ClickMode mode,
            bool expectedAutoPreview)
        {
            PreviewAvailabilityResult result = PreviewAvailabilityEvaluator.Evaluate(
                mode,
                ConnectedBluetooth,
                isAdmin: false,
                savedAllowNonAdminAccess: true);

            Assert.Equal(PreviewAvailability.Available, result.Availability);
            Assert.True(result.CanTestClick);
            Assert.Equal(expectedAutoPreview, result.ShouldAutoPreview);
            Assert.True(result.ShowHint);
            Assert.Equal(PreviewAvailabilityEvaluator.LiveHintKey, result.HintResourceKey);
        }

        [Theory]
        [InlineData(ClickMode.StandardMacOS)]
        [InlineData(ClickMode.MaximumFeedback)]
        public void Evaluate_ConnectedNonAdminWithoutSavedAllowNonAdmin_ReturnsPermissionRequired(ClickMode mode)
        {
            // Even if the user checks AllowNonAdminAccess in the UI before clicking Apply,
            // the evaluator must rely on the saved setting value (false here).
            var savedSettings = new TrackpadSettings { AllowNonAdminAccess = 0 };
            var unsavedUiSettings = new TrackpadSettings { AllowNonAdminAccess = 1 };
            Assert.NotEqual(savedSettings.AllowNonAdminAccess, unsavedUiSettings.AllowNonAdminAccess);

            PreviewAvailabilityResult result = PreviewAvailabilityEvaluator.Evaluate(
                mode,
                ConnectedBluetooth,
                isAdmin: false,
                savedAllowNonAdminAccess: savedSettings.AllowNonAdminAccess != 0);

            Assert.Equal(PreviewAvailability.PermissionRequired, result.Availability);
            Assert.False(result.CanTestClick);
            Assert.False(result.ShouldAutoPreview);
            Assert.True(result.ShowHint);
            Assert.Equal(PreviewAvailabilityEvaluator.PermissionRequiredHintKey, result.HintResourceKey);
        }

        [Fact]
        public void Evaluate_WarmingUp_RespectsPermissionCheck()
        {
            PreviewAvailabilityResult adminResult = PreviewAvailabilityEvaluator.Evaluate(
                ClickMode.StandardMacOS,
                WarmingUpBluetooth,
                isAdmin: true,
                savedAllowNonAdminAccess: false);
            Assert.Equal(PreviewAvailability.Available, adminResult.Availability);
            Assert.True(adminResult.CanTestClick);
            Assert.True(adminResult.ShouldAutoPreview);

            PreviewAvailabilityResult standardUserResult = PreviewAvailabilityEvaluator.Evaluate(
                ClickMode.StandardMacOS,
                WarmingUpBluetooth,
                isAdmin: false,
                savedAllowNonAdminAccess: false);
            Assert.Equal(PreviewAvailability.PermissionRequired, standardUserResult.Availability);
            Assert.False(standardUserResult.CanTestClick);
            Assert.False(standardUserResult.ShouldAutoPreview);
        }

        [Theory]
        [InlineData(ClickMode.StandardMacOS, true, false)]
        [InlineData(ClickMode.StandardMacOS, false, false)]
        [InlineData(ClickMode.MaximumFeedback, true, true)]
        public void Evaluate_Disconnected_ReturnsDeviceDisconnected(
            ClickMode mode,
            bool isAdmin,
            bool savedAllowNonAdmin)
        {
            PreviewAvailabilityResult result = PreviewAvailabilityEvaluator.Evaluate(
                mode,
                DeviceStatusSnapshot.Disconnected,
                isAdmin,
                savedAllowNonAdmin);

            Assert.Equal(PreviewAvailability.DeviceDisconnected, result.Availability);
            Assert.False(result.CanTestClick);
            Assert.False(result.ShouldAutoPreview);
            Assert.True(result.ShowHint);
            Assert.Equal(PreviewAvailabilityEvaluator.DeviceDisconnectedHintKey, result.HintResourceKey);
        }

        [Fact]
        public void Evaluate_Unavailable_DistinguishesPermissionFromDisconnect()
        {
            DeviceStatusSnapshot btAccessDenied = DeviceStatusSnapshot.Unavailable with
            {
                BluetoothAccessDenied = true
            };

            PreviewAvailabilityResult nonAdminResult = PreviewAvailabilityEvaluator.Evaluate(
                ClickMode.StandardMacOS,
                btAccessDenied,
                isAdmin: false,
                savedAllowNonAdminAccess: false);
            Assert.Equal(PreviewAvailability.PermissionRequired, nonAdminResult.Availability);

            PreviewAvailabilityResult adminResult = PreviewAvailabilityEvaluator.Evaluate(
                ClickMode.StandardMacOS,
                DeviceStatusSnapshot.Unavailable,
                isAdmin: true,
                savedAllowNonAdminAccess: false);
            Assert.Equal(PreviewAvailability.DeviceDisconnected, adminResult.Availability);
        }

        [Theory]
        [InlineData(ClickMode.StandardMacOS)]
        [InlineData(ClickMode.MaximumFeedback)]
        public void Evaluate_CheckingDevice_ReturnsCheckingDevice(ClickMode mode)
        {
            PreviewAvailabilityResult result = PreviewAvailabilityEvaluator.Evaluate(
                mode,
                DeviceStatusSnapshot.Checking,
                isAdmin: true,
                savedAllowNonAdminAccess: false);

            Assert.Equal(PreviewAvailability.CheckingDevice, result.Availability);
            Assert.False(result.CanTestClick);
            Assert.False(result.ShouldAutoPreview);
            Assert.True(result.ShowHint);
            Assert.Equal(PreviewAvailabilityEvaluator.CheckingDeviceHintKey, result.HintResourceKey);
        }
    }
}
