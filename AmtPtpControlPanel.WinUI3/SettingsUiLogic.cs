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
        public const int MinThreeFingerDragDelayMs = 0;
        public const int MaxThreeFingerDragDelayMs = 5000;

        public static int ClampThreshold(int value) =>
            Math.Clamp(value, MinThreshold, MaxThreshold);

        public static bool IsValidThreshold(int value) =>
            value >= MinThreshold && value <= MaxThreshold;

        public static int ClampThreeFingerDragDelay(int value) =>
            Math.Clamp(value, MinThreeFingerDragDelayMs, MaxThreeFingerDragDelayMs);

        public static bool IsValidThreeFingerDragDelay(int value) =>
            value >= MinThreeFingerDragDelayMs && value <= MaxThreeFingerDragDelayMs;

        public static bool TryResolveThreeFingerDragDelay(
            bool isEnabled,
            double rawValue,
            int fallbackDelayMs,
            out int resolvedDelayMs)
        {
            if (double.IsFinite(rawValue))
            {
                double rounded = Math.Round(rawValue);
                if (rounded >= MinThreeFingerDragDelayMs && rounded <= MaxThreeFingerDragDelayMs)
                {
                    resolvedDelayMs = (int)rounded;
                    return true;
                }
            }

            if (isEnabled)
            {
                resolvedDelayMs = 0;
                return false;
            }

            resolvedDelayMs = ClampThreeFingerDragDelay(fallbackDelayMs);
            return true;
        }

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
            Func<string, string, string> t) =>
            FormatAdvancedOptionsSummary(
                ignoreNearFingers,
                palmRejection,
                ignoreButtonFinger,
                invertMovement,
                threeFingerDrag: false,
                allowNonAdminAccess,
                t);

        public static string FormatAdvancedOptionsSummary(
            bool ignoreNearFingers,
            bool palmRejection,
            bool ignoreButtonFinger,
            bool invertMovement,
            bool threeFingerDrag,
            bool allowNonAdminAccess,
            Func<string, string, string> t)
        {
            List<string> parts = new List<string>(6);

            if (ignoreNearFingers)
                parts.Add(t("Summary.IgnoreHovering", "Ignore hovering fingers"));

            parts.Add(palmRejection
                ? t("Summary.PalmRejectionOn", "Palm rejection on")
                : t("Summary.PalmRejectionOff", "Palm rejection off"));

            if (ignoreButtonFinger)
                parts.Add(t("Summary.IgnoreClickFinger", "Ignore click finger"));

            if (invertMovement)
                parts.Add(t("Summary.Inverted", "Inverted"));

            if (threeFingerDrag)
                parts.Add(t("Summary.ThreeFingerDragOn", "Three-finger drag on"));

            if (allowNonAdminAccess)
                parts.Add(t("Summary.NonAdminOn", "Non-admin access on"));

            return string.Join(" - ", parts);
        }
    }
}
