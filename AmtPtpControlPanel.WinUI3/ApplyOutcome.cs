using System;
using System.Collections.Generic;
using AmtPtpControlPanel.Shared;

namespace AmtPtpControlPanel.WinUI3
{
    public enum ApplyStatusSeverity
    {
        Success,
        Informational,
        Warning,
        Error
    }

    public enum ApplyRetryAction
    {
        None,
        RetryApply,
        RetryReload
    }

    public sealed record ApplyFeedback(
        ApplyStatusSeverity Severity,
        string Message,
        string? Detail,
        ApplyRetryAction RetryAction);

    public static class ApplyOutcomeEvaluator
    {
        public static ApplyFeedback EvaluateRegistrySaveError(
            string errorMessage,
            Func<string, string, string> localize)
        {
            string message = localize(
                "Status.RegistrySaveFailed",
                "Settings could not be saved to the registry.");

            return new ApplyFeedback(
                ApplyStatusSeverity.Error,
                message,
                string.IsNullOrWhiteSpace(errorMessage) ? null : errorMessage,
                ApplyRetryAction.RetryApply);
        }

        public static ApplyFeedback EvaluateElevationCancelled(
            Func<string, string, string> localize,
            ApplyRetryAction retryAction = ApplyRetryAction.None)
        {
            string message = localize(
                "Elevation.ApplyCancelled",
                "Administrator approval was canceled. Your changes were not applied.");

            return new ApplyFeedback(
                ApplyStatusSeverity.Informational,
                message,
                null,
                retryAction);
        }

        public static ApplyFeedback EvaluateElevationFailed(
            string? errorMessage,
            Func<string, string, string> localize,
            ApplyRetryAction retryAction = ApplyRetryAction.RetryApply)
        {
            string message = localize(
                "Elevation.ApplyFailed",
                "Failed to apply driver settings with administrator privileges.");

            return new ApplyFeedback(
                ApplyStatusSeverity.Error,
                message,
                string.IsNullOrWhiteSpace(errorMessage) ? null : errorMessage,
                retryAction);
        }

        public static ApplyFeedback EvaluateReloadOutcome(
            DeviceReloadResult reloadResult,
            bool allowNonAdminChanged,
            Func<string, string, string> localize)
        {
            string reconnectReminder = localize(
                "Status.ReconnectNonAdminReminder",
                "Reconnect your trackpad for non-admin driver access to take effect.");

            bool usbFailed = IsFailure(reloadResult.UsbSucceeded, reloadResult.UsbFailureKind);
            bool btFailed = IsFailure(reloadResult.BluetoothSucceeded, reloadResult.BluetoothFailureKind);

            if (usbFailed || btFailed)
            {
                string summary;
                if (reloadResult.UsbSucceeded && btFailed)
                {
                    summary = localize(
                        "Status.AppliedUsbBtFailed",
                        "Settings applied to USB, but reloading the Bluetooth driver failed.");
                }
                else if (reloadResult.BluetoothSucceeded && usbFailed)
                {
                    summary = localize(
                        "Status.AppliedBtUsbFailed",
                        "Settings applied to Bluetooth, but reloading the USB driver failed.");
                }
                else
                {
                    summary = localize(
                        "Status.DriverReloadFailed",
                        "Settings saved to the registry, but reloading the trackpad driver failed.");
                }

                if (allowNonAdminChanged)
                    summary = $"{summary} {reconnectReminder}";

                List<string> details = new List<string>();
                if (usbFailed)
                    details.Add(FormatFailureDetail("USB", reloadResult.UsbFailureKind, reloadResult.UsbErrorMessage));
                if (btFailed)
                    details.Add(FormatFailureDetail("Bluetooth", reloadResult.BluetoothFailureKind, reloadResult.BluetoothErrorMessage));

                return new ApplyFeedback(
                    ApplyStatusSeverity.Error,
                    summary,
                    details.Count > 0 ? string.Join(" | ", details) : null,
                    ApplyRetryAction.RetryReload);
            }

            if (reloadResult.UsbSucceeded && reloadResult.BluetoothSucceeded)
            {
                if (allowNonAdminChanged)
                {
                    string message = string.Format(
                        localize("Status.AppliedWithReconnect", "{0} — {1}"),
                        localize("Status.AppliedUsbAndBt", "Settings applied to USB and Bluetooth"),
                        reconnectReminder);

                    return new ApplyFeedback(
                        ApplyStatusSeverity.Warning,
                        message,
                        null,
                        ApplyRetryAction.RetryReload);
                }

                return new ApplyFeedback(
                    ApplyStatusSeverity.Success,
                    localize("Status.SavedAndAppliedUsbAndBt", "Settings saved and applied to USB and Bluetooth."),
                    null,
                    ApplyRetryAction.None);
            }

            if (reloadResult.BluetoothSucceeded)
            {
                if (allowNonAdminChanged)
                {
                    string message = string.Format(
                        localize("Status.AppliedWithReconnect", "{0} — {1}"),
                        localize("Status.AppliedBt", "Settings applied to Bluetooth"),
                        reconnectReminder);

                    return new ApplyFeedback(
                        ApplyStatusSeverity.Warning,
                        message,
                        null,
                        ApplyRetryAction.RetryReload);
                }

                return new ApplyFeedback(
                    ApplyStatusSeverity.Success,
                    localize("Status.SavedAndAppliedBt", "Settings saved and applied to Bluetooth."),
                    null,
                    ApplyRetryAction.None);
            }

            if (reloadResult.UsbSucceeded)
            {
                if (allowNonAdminChanged)
                {
                    string message = string.Format(
                        localize("Status.AppliedWithReconnect", "{0} — {1}"),
                        localize("Status.AppliedUsb", "Settings applied to USB"),
                        reconnectReminder);

                    return new ApplyFeedback(
                        ApplyStatusSeverity.Warning,
                        message,
                        null,
                        ApplyRetryAction.RetryReload);
                }

                return new ApplyFeedback(
                    ApplyStatusSeverity.Success,
                    localize("Status.SavedAndAppliedUsb", "Settings saved and applied to USB."),
                    null,
                    ApplyRetryAction.None);
            }

            // Neither USB nor Bluetooth is connected.
            string savedOffline = localize(
                "Status.SavedOffline",
                "Settings saved to the registry and will apply when a trackpad connects.");

            if (allowNonAdminChanged)
            {
                return new ApplyFeedback(
                    ApplyStatusSeverity.Warning,
                    $"{savedOffline} {reconnectReminder}",
                    null,
                    ApplyRetryAction.RetryReload);
            }

            return new ApplyFeedback(
                ApplyStatusSeverity.Informational,
                savedOffline,
                null,
                ApplyRetryAction.RetryReload);
        }

        public static bool ShouldShowReloadWarning(DeviceReloadResult reload)
        {
            bool usbFailed = IsFailure(reload.UsbSucceeded, reload.UsbFailureKind);
            bool btFailed = reload.BluetoothFailed || IsFailure(reload.BluetoothSucceeded, reload.BluetoothFailureKind);
            return !reload.AnySucceeded || usbFailed || btFailed;
        }

        private static bool IsFailure(bool succeeded, DeviceIpcFailureKind failureKind)
        {
            return !succeeded
                && failureKind != DeviceIpcFailureKind.None
                && failureKind != DeviceIpcFailureKind.Disconnected;
        }

        private static string FormatFailureDetail(string transport, DeviceIpcFailureKind failureKind, string? errorMessage = null)
        {
            string baseDetail = failureKind switch
            {
                DeviceIpcFailureKind.TimedOut => $"{transport}: Timed out waiting for driver response",
                DeviceIpcFailureKind.DeviceError => $"{transport}: Driver error",
                _ => $"{transport}: Unknown error"
            };

            if (failureKind == DeviceIpcFailureKind.DeviceError && !string.IsNullOrWhiteSpace(errorMessage))
                return $"{baseDetail} ({errorMessage})";

            return baseDetail;
        }
    }
}
