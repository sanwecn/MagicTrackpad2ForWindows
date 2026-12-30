using System;

namespace AmtPtpControlPanel.WinUI3
{
    public enum DeviceConnectionState
    {
        Checking = 0,
        Connected = 1,
        WarmingUp = 2,
        Disconnected = 3
    }

    public readonly record struct DeviceStatusSnapshot(
        DeviceConnectionState State,
        DeviceTransport Transport,
        uint? BatteryLevel,
        DateTime? LastChecked)
    {
        public static DeviceStatusSnapshot Checking =>
            new DeviceStatusSnapshot(DeviceConnectionState.Checking, DeviceTransport.None, null, null);

        public static DeviceStatusSnapshot Disconnected =>
            new DeviceStatusSnapshot(DeviceConnectionState.Disconnected, DeviceTransport.None, null, null);
    }

    public enum ApplyOutcomeKind
    {
        AppliedBluetooth = 0,
        AppliedUsb = 1,
        AppliedBoth = 2,
        SavedRegistryOnly = 3,
        SavedReloadFailed = 4
    }

    /// <summary>
    /// Pure resolution rules for device status, polling cadence, and Apply feedback.
    /// </summary>
    public static class DeviceStatusResolver
    {
        public static readonly TimeSpan WarmUpPollInterval = TimeSpan.FromSeconds(1);
        public static readonly TimeSpan NormalPollInterval = TimeSpan.FromSeconds(10);

        public static DeviceStatusSnapshot Resolve(
            DeviceQueryResult btResult,
            DeviceQueryResult usbResult,
            DateTime now)
        {
            if (btResult.IsSuccess && btResult.Value <= 100)
            {
                return new DeviceStatusSnapshot(
                    DeviceConnectionState.Connected,
                    DeviceTransport.Bluetooth,
                    btResult.Value,
                    now);
            }

            if (usbResult.IsSuccess && usbResult.Value <= 100)
            {
                return new DeviceStatusSnapshot(
                    DeviceConnectionState.Connected,
                    DeviceTransport.Usb,
                    usbResult.Value,
                    now);
            }

            if (btResult.Status == DeviceQueryStatus.WarmingUp)
            {
                return new DeviceStatusSnapshot(
                    DeviceConnectionState.WarmingUp,
                    DeviceTransport.Bluetooth,
                    null,
                    null);
            }

            return DeviceStatusSnapshot.Disconnected;
        }

        public static TimeSpan GetPollInterval(DeviceConnectionState state)
        {
            return state == DeviceConnectionState.WarmingUp
                ? WarmUpPollInterval
                : NormalPollInterval;
        }

        public static ApplyOutcomeKind ResolveApplyOutcome(
            DeviceQueryResult usbResult,
            DeviceQueryResult btResult)
        {
            bool usbOk = usbResult.IsSuccess;
            bool btOk = btResult.IsSuccess;

            if (usbOk && btOk)
                return ApplyOutcomeKind.AppliedBoth;

            if (btOk)
                return ApplyOutcomeKind.AppliedBluetooth;

            if (usbOk)
                return ApplyOutcomeKind.AppliedUsb;

            bool hadUnexpectedFailure =
                usbResult.Status == DeviceQueryStatus.AccessDenied ||
                usbResult.Status == DeviceQueryStatus.Error ||
                btResult.Status == DeviceQueryStatus.AccessDenied ||
                btResult.Status == DeviceQueryStatus.Error;

            return hadUnexpectedFailure
                ? ApplyOutcomeKind.SavedReloadFailed
                : ApplyOutcomeKind.SavedRegistryOnly;
        }
    }
}
