using System;
using System.Collections.Generic;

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

        public static ApplyFeedback EvaluateReloadOutcome(
            DeviceOperationResult usb,
            DeviceOperationResult bt,
            bool allowNonAdminChanged,
            Func<string, string, string> localize)
        {
            string reconnectReminder = localize(
                "Status.ReconnectNonAdminReminder",
                "Reconnect your trackpad for non-admin driver access to take effect.");

            if (usb.Failed || bt.Failed)
            {
                string summary;
                if (usb.Succeeded && bt.Failed)
                {
                    summary = localize(
                        "Status.AppliedUsbBtFailed",
                        "Settings applied to USB, but reloading the Bluetooth driver failed.");
                }
                else if (bt.Succeeded && usb.Failed)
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
                if (usb.Failed)
                    details.Add(FormatErrorDetail(usb));
                if (bt.Failed)
                    details.Add(FormatErrorDetail(bt));

                return new ApplyFeedback(
                    ApplyStatusSeverity.Error,
                    summary,
                    details.Count > 0 ? string.Join(" | ", details) : null,
                    ApplyRetryAction.RetryReload);
            }

            if (usb.Succeeded && bt.Succeeded)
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

            if (bt.Succeeded)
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

            if (usb.Succeeded)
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

        private static string FormatErrorDetail(DeviceOperationResult result)
        {
            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
                return $"{result.Transport}: {result.ErrorMessage}";

            if (result.Win32ErrorCode is int code)
                return $"{result.Transport}: Win32 error {code}";

            return $"{result.Transport}: Unknown error";
        }
    }
}
