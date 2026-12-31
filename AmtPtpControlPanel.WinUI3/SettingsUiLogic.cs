using System;
using System.Collections.Generic;

namespace AmtPtpControlPanel.WinUI3
{
    public enum ClickMode
    {
        StandardMacOS,
        MaximumFeedback,
        Disabled
    }

    public enum LiftFingerMode
    {
        DoNothing,
        StopPressure,
        StopSize
    }

    /// <summary>
    /// Pure UI formatting and validation helpers for the Control Panel settings cards.
    /// </summary>
    public static class SettingsUiLogic
    {
        public const int MinThreshold = 0;
        public const int MaxThreshold = 255;

        public static int ClampThreshold(int value) =>
            Math.Clamp(value, MinThreshold, MaxThreshold);

        public static bool IsValidThreshold(int value) =>
            value >= MinThreshold && value <= MaxThreshold;

        public static bool ShouldShowReconnectNotice(int previousAllowNonAdminAccess, int currentAllowNonAdminAccess) =>
            previousAllowNonAdminAccess != currentAllowNonAdminAccess;

        public static string FormatClickStrengthName(int strengthIndex, Func<string, string, string> t)
        {
            return strengthIndex switch
            {
                <= 0 => t("ctlLightLabel", "Light"),
                1 => t("ctlMediumLabel", "Medium"),
                _ => t("ctlFirmLabel", "Firm")
            };
        }

        public static string FormatClickFeedbackSummary(
            ClickMode mode,
            int strengthIndex,
            bool silentClicking,
            Func<string, string, string> t)
        {
            switch (mode)
            {
                case ClickMode.MaximumFeedback:
                    return t("Summary.ClickMaximum", "Maximum haptic feedback");

                case ClickMode.Disabled:
                    return t("Summary.ClickDisabled", "Haptic feedback disabled");

                default:
                    string modeLabel = t("ctlMacOSClickOptions", "Standard macOS click");
                    string strengthLabel = FormatClickStrengthName(strengthIndex, t);
                    if (silentClicking)
                    {
                        string silentLabel = t("ctlSilentClicking", "Silent clicking");
                        return string.Format(
                            t("Summary.ClickStandardSilent", "{0} - {1}, {2}"),
                            modeLabel,
                            strengthLabel,
                            silentLabel);
                    }

                    return string.Format(
                        t("Summary.ClickStandard", "{0} - {1}"),
                        modeLabel,
                        strengthLabel);
            }
        }

        public static string FormatLiftFingerSummary(
            LiftFingerMode mode,
            int pressureThreshold,
            int sizeThreshold,
            Func<string, string, string> t)
        {
            return mode switch
            {
                LiftFingerMode.StopPressure => string.Format(
                    t("Summary.LiftPressure", "Stop pointer when pressure <= {0}"),
                    ClampThreshold(pressureThreshold)),
                LiftFingerMode.StopSize => string.Format(
                    t("Summary.LiftSize", "Stop pointer when touch area <= {0}"),
                    ClampThreshold(sizeThreshold)),
                _ => t("ctlStopDoNothing", "Do nothing")
            };
        }

        public static string FormatAdvancedOptionsSummary(
            bool ignoreNearFingers,
            bool palmRejection,
            bool ignoreButtonFinger,
            bool invertMovement,
            bool allowNonAdminAccess,
            Func<string, string, string> t)
        {
            List<string> parts = new List<string>(5);

            if (ignoreNearFingers)
                parts.Add(t("Summary.IgnoreHovering", "Ignore hovering fingers"));

            parts.Add(palmRejection
                ? t("Summary.PalmRejectionOn", "Palm rejection on")
                : t("Summary.PalmRejectionOff", "Palm rejection off"));

            if (ignoreButtonFinger)
                parts.Add(t("Summary.IgnoreClickFinger", "Ignore click finger"));

            if (invertMovement)
                parts.Add(t("Summary.Inverted", "Inverted"));

            if (allowNonAdminAccess)
                parts.Add(t("Summary.NonAdminOn", "Non-admin access on"));

            return string.Join(" - ", parts);
        }

        public static string FormatTransportFailure(TransportResult result, Func<string, string, string> t)
        {
            return result.Kind switch
            {
                TransportResultKind.Denied => t("Status.ReasonDenied", "access denied"),
                TransportResultKind.Timeout => t("Status.ReasonTimeout", "timed out"),
                TransportResultKind.Rejected => !string.IsNullOrWhiteSpace(result.Error)
                    ? result.Error
                    : t("Status.ReasonRejected", "rejected by driver"),
                _ => !string.IsNullOrWhiteSpace(result.Error)
                    ? result.Error
                    : t("Status.ReasonRejected", "rejected by driver")
            };
        }

        public static (bool IsSuccess, string Title, string Message) ResolveApplyFeedback(
            TransportResult usb,
            TransportResult bt,
            Func<string, string, string> t)
        {
            if (usb.Succeeded && bt.Succeeded)
            {
                return (
                    true,
                    t("Status.ApplySuccessTitle", "Settings applied"),
                    t("Status.ApplySuccessBoth", "Settings saved and reloaded on USB and Bluetooth trackpads."));
            }

            if (usb.Succeeded && bt.IsAbsent)
            {
                return (
                    true,
                    t("Status.ApplySuccessTitle", "Settings applied"),
                    t("Status.ApplySuccessUsb", "Settings saved and reloaded on the USB trackpad."));
            }

            if (bt.Succeeded && usb.IsAbsent)
            {
                return (
                    true,
                    t("Status.ApplySuccessTitle", "Settings applied"),
                    t("Status.ApplySuccessBt", "Settings saved and reloaded on the Bluetooth trackpad."));
            }

            if (usb.Succeeded && bt.IsFailure)
            {
                return (
                    false,
                    t("Status.ApplyPartialTitle", "Settings partially applied"),
                    string.Format(
                        t("Status.ApplyUsbOkBtFailed", "Settings saved and reloaded on USB, but the Bluetooth driver failed to reload ({0})."),
                        FormatTransportFailure(bt, t)));
            }

            if (bt.Succeeded && usb.IsFailure)
            {
                return (
                    false,
                    t("Status.ApplyPartialTitle", "Settings partially applied"),
                    string.Format(
                        t("Status.ApplyBtOkUsbFailed", "Settings saved and reloaded on Bluetooth, but the USB driver failed to reload ({0})."),
                        FormatTransportFailure(usb, t)));
            }

            if (usb.IsFailure && bt.IsFailure)
            {
                return (
                    false,
                    t("Status.ApplyWarningTitle", "Settings saved, driver reload failed"),
                    string.Format(
                        t("Status.ApplyBothReloadFailed", "Settings were saved to the registry, but both drivers failed to reload (USB: {0}; Bluetooth: {1}). Try reconnecting the trackpad."),
                        FormatTransportFailure(usb, t),
                        FormatTransportFailure(bt, t)));
            }

            if (usb.IsFailure)
            {
                return (
                    false,
                    t("Status.ApplyWarningTitle", "Settings saved, driver reload failed"),
                    string.Format(
                        t("Status.ApplyUsbReloadFailed", "Settings were saved to the registry, but the USB driver failed to reload ({0}). Try reconnecting the trackpad."),
                        FormatTransportFailure(usb, t)));
            }

            if (bt.IsFailure)
            {
                return (
                    false,
                    t("Status.ApplyWarningTitle", "Settings saved, driver reload failed"),
                    string.Format(
                        t("Status.ApplyBtReloadFailed", "Settings were saved to the registry, but the Bluetooth driver failed to reload ({0}). Try reconnecting the trackpad."),
                        FormatTransportFailure(bt, t)));
            }

            return (
                false,
                t("Status.ApplyNoDeviceTitle", "Settings saved"),
                t("Status.ApplyNoDevice", "Settings were saved to the registry, but no active USB or Bluetooth trackpad reloaded them. They will take effect the next time a trackpad connects."));
        }

        public static (string Title, string Message) ResolveTestClickFailureFeedback(
            TransportResult usb,
            TransportResult bt,
            Func<string, string, string> t)
        {
            string message;
            if (usb.IsFailure && bt.IsFailure)
            {
                message = string.Format(
                    t("Status.TestClickFailedBoth", "Could not trigger a test click (USB: {0}; Bluetooth: {1})."),
                    FormatTransportFailure(usb, t),
                    FormatTransportFailure(bt, t));
            }
            else if (usb.IsFailure)
            {
                message = string.Format(
                    t("Status.TestClickFailedUsb", "Could not trigger a test click on the USB trackpad ({0})."),
                    FormatTransportFailure(usb, t));
            }
            else if (bt.IsFailure)
            {
                message = string.Format(
                    t("Status.TestClickFailedBt", "Could not trigger a test click on the Bluetooth trackpad ({0})."),
                    FormatTransportFailure(bt, t));
            }
            else
            {
                message = t("Status.TestClickFailed", "Could not trigger a test click. Make sure a Magic Trackpad 2 is connected via USB or Bluetooth.");
            }

            return (t("Status.TestClickFailedTitle", "Test click failed"), message);
        }
    }
}
