namespace AmtPtpControlPanel.WinUI3
{
    public enum PreviewAvailability
    {
        Available,
        DisabledByMode,
        DeviceDisconnected,
        PermissionRequired,
        CheckingDevice
    }

    public readonly record struct PreviewAvailabilityResult(
        PreviewAvailability Availability,
        bool CanTestClick,
        bool ShouldAutoPreview,
        bool ShowHint,
        string HintResourceKey,
        string HintFallback);

    /// <summary>
    /// Evaluates whether live haptic click preview can be sent to the trackpad driver
    /// before the user drags the feedback slider or clicks Test click.
    /// </summary>
    public static class PreviewAvailabilityEvaluator
    {
        public const string LiveHintKey = "Preview.LiveHint";
        public const string LiveHintFallback = "Changes preview on your trackpad immediately. Click Apply to save.";

        public const string DeviceDisconnectedHintKey = "Preview.DeviceDisconnectedHint";
        public const string DeviceDisconnectedHintFallback = "Connect a Magic Trackpad 2 to preview click feedback. Your changes will take effect after you click Apply.";

        public const string PermissionRequiredHintKey = "Preview.PermissionRequiredHint";
        public const string PermissionRequiredHintFallback = "Live preview requires administrator privileges or enabled non-admin driver access. Your changes will take effect after you click Apply.";

        public const string CheckingDeviceHintKey = "Preview.CheckingDeviceHint";
        public const string CheckingDeviceHintFallback = "Checking trackpad connection for live preview...";

        public static PreviewAvailabilityResult Evaluate(
            ClickMode clickMode,
            DeviceStatusSnapshot deviceStatus,
            bool isAdmin,
            bool savedAllowNonAdminAccess)
        {
            if (clickMode == ClickMode.Disabled)
            {
                return new PreviewAvailabilityResult(
                    PreviewAvailability.DisabledByMode,
                    CanTestClick: false,
                    ShouldAutoPreview: false,
                    ShowHint: false,
                    HintResourceKey: string.Empty,
                    HintFallback: string.Empty);
            }

            if (deviceStatus.State == DeviceConnectionState.Checking)
            {
                return new PreviewAvailabilityResult(
                    PreviewAvailability.CheckingDevice,
                    CanTestClick: false,
                    ShouldAutoPreview: false,
                    ShowHint: true,
                    HintResourceKey: CheckingDeviceHintKey,
                    HintFallback: CheckingDeviceHintFallback);
            }

            if (deviceStatus.State == DeviceConnectionState.Disconnected)
            {
                return new PreviewAvailabilityResult(
                    PreviewAvailability.DeviceDisconnected,
                    CanTestClick: false,
                    ShouldAutoPreview: false,
                    ShowHint: true,
                    HintResourceKey: DeviceDisconnectedHintKey,
                    HintFallback: DeviceDisconnectedHintFallback);
            }

            bool hasDriverPermission = isAdmin || savedAllowNonAdminAccess;
            if (!hasDriverPermission)
            {
                return new PreviewAvailabilityResult(
                    PreviewAvailability.PermissionRequired,
                    CanTestClick: false,
                    ShouldAutoPreview: false,
                    ShowHint: true,
                    HintResourceKey: PermissionRequiredHintKey,
                    HintFallback: PermissionRequiredHintFallback);
            }

            if (deviceStatus.State == DeviceConnectionState.Unavailable)
            {
                return new PreviewAvailabilityResult(
                    PreviewAvailability.DeviceDisconnected,
                    CanTestClick: false,
                    ShouldAutoPreview: false,
                    ShowHint: true,
                    HintResourceKey: DeviceDisconnectedHintKey,
                    HintFallback: DeviceDisconnectedHintFallback);
            }

            return new PreviewAvailabilityResult(
                PreviewAvailability.Available,
                CanTestClick: true,
                ShouldAutoPreview: clickMode == ClickMode.StandardMacOS,
                ShowHint: true,
                HintResourceKey: LiveHintKey,
                HintFallback: LiveHintFallback);
        }
    }
}
