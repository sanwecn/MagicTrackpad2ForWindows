using System;
using System.Collections.Generic;
using AmtPtpControlPanel.WinUI3;

static class SettingsUiLogicTests
{
    private static readonly Func<string, string, string> Fallback = (_, fallback) => fallback;

    public static int RunAll()
    {
        int passed = 0;

        VerifyThresholdClamping();
        Pass("SettingsUiLogic.ThresholdClamping", ref passed);

        VerifyThresholdValidation();
        Pass("SettingsUiLogic.ThresholdValidation", ref passed);

        VerifyThreeFingerDragDelayValidation();
        Pass("SettingsUiLogic.ThreeFingerDragDelayValidation", ref passed);

        VerifyReconnectNotice();
        Pass("SettingsUiLogic.ReconnectNotice", ref passed);

        VerifyClickStrengthFormatting();
        Pass("SettingsUiLogic.ClickStrengthFormatting", ref passed);

        VerifyClickFeedbackSummaries();
        Pass("SettingsUiLogic.ClickFeedbackSummaries", ref passed);

        VerifyLiftFingerSummaries();
        Pass("SettingsUiLogic.LiftFingerSummaries", ref passed);

        VerifyAdvancedOptionsSummaries();
        Pass("SettingsUiLogic.AdvancedOptionsSummaries", ref passed);

        VerifyLocalizationDelegateUsage();
        Pass("SettingsUiLogic.LocalizationDelegateUsage", ref passed);

        return passed;
    }

    private static void AssertEqual<T>(T actual, T expected, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new Exception($"Assertion failed ({message}): expected '{expected}', got '{actual}'");
    }

    private static void Pass(string name, ref int passed)
    {
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }

    private static void VerifyThresholdClamping()
    {
        AssertEqual(SettingsUiLogic.MinThreshold, 0, "MinThreshold constant");
        AssertEqual(SettingsUiLogic.MaxThreshold, 255, "MaxThreshold constant");
        AssertEqual(SettingsUiLogic.ClampThreshold(-10), 0, "Clamp negative threshold to 0");
        AssertEqual(SettingsUiLogic.ClampThreshold(0), 0, "Clamp lower bound 0");
        AssertEqual(SettingsUiLogic.ClampThreshold(7), 7, "Clamp mid-range value 7");
        AssertEqual(SettingsUiLogic.ClampThreshold(255), 255, "Clamp upper bound 255");
        AssertEqual(SettingsUiLogic.ClampThreshold(300), 255, "Clamp overflow threshold to 255");
    }

    private static void VerifyThresholdValidation()
    {
        AssertEqual(SettingsUiLogic.IsValidThreshold(-1), false, "-1 is invalid");
        AssertEqual(SettingsUiLogic.IsValidThreshold(0), true, "0 is valid");
        AssertEqual(SettingsUiLogic.IsValidThreshold(7), true, "7 is valid");
        AssertEqual(SettingsUiLogic.IsValidThreshold(255), true, "255 is valid");
        AssertEqual(SettingsUiLogic.IsValidThreshold(256), false, "256 is invalid");
    }

    private static void VerifyThreeFingerDragDelayValidation()
    {
        AssertEqual(SettingsUiLogic.MinThreeFingerDragDelayMs, 0, "MinThreeFingerDragDelayMs constant");
        AssertEqual(SettingsUiLogic.MaxThreeFingerDragDelayMs, 5000, "MaxThreeFingerDragDelayMs constant");
        AssertEqual(SettingsUiLogic.ClampThreeFingerDragDelay(-50), 0, "Clamp negative delay to 0");
        AssertEqual(SettingsUiLogic.ClampThreeFingerDragDelay(300), 300, "Clamp default delay 300");
        AssertEqual(SettingsUiLogic.ClampThreeFingerDragDelay(9999), 5000, "Clamp overflow delay to 5000");
        AssertEqual(SettingsUiLogic.IsValidThreeFingerDragDelay(-1), false, "-1 ms is invalid");
        AssertEqual(SettingsUiLogic.IsValidThreeFingerDragDelay(0), true, "0 ms is valid");
        AssertEqual(SettingsUiLogic.IsValidThreeFingerDragDelay(300), true, "300 ms is valid");
        AssertEqual(SettingsUiLogic.IsValidThreeFingerDragDelay(5000), true, "5000 ms is valid");
        AssertEqual(SettingsUiLogic.IsValidThreeFingerDragDelay(5001), false, "5001 ms is invalid");

        // Enabled state: valid values succeed with rounded value
        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(true, 0, 300, out int resolved), true, "Enabled 0 ms is valid");
        AssertEqual(resolved, 0, "Enabled 0 ms resolves to 0");

        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(true, 299.6, 150, out resolved), true, "Enabled fractional 299.6 ms is valid");
        AssertEqual(resolved, 300, "Enabled fractional 299.6 ms rounds to 300");

        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(true, -0.4, 300, out resolved), true, "Enabled -0.4 ms rounds to 0");
        AssertEqual(resolved, 0, "Enabled -0.4 ms resolves to 0");

        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(true, 5000.4, 300, out resolved), true, "Enabled 5000.4 ms rounds to 5000");
        AssertEqual(resolved, 5000, "Enabled 5000.4 ms resolves to 5000");

        // Enabled state: NaN, infinity, and out-of-range values fail validation
        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(true, double.NaN, 300, out _), false, "Enabled NaN fails validation");
        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(true, double.PositiveInfinity, 300, out _), false, "Enabled +Infinity fails validation");
        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(true, double.NegativeInfinity, 300, out _), false, "Enabled -Infinity fails validation");
        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(true, -1, 300, out _), false, "Enabled -1 ms fails validation");
        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(true, -0.6, 300, out _), false, "Enabled -0.6 ms fails validation");
        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(true, 5001, 300, out _), false, "Enabled 5001 ms fails validation");
        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(true, 5000.6, 300, out _), false, "Enabled 5000.6 ms fails validation");
        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(true, 1e20, 300, out _), false, "Enabled 1e20 fails validation");

        // Disabled state: valid values are preserved
        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(false, 450.2, 300, out resolved), true, "Disabled valid value succeeds");
        AssertEqual(resolved, 450, "Disabled valid value preserves rounded input");

        // Disabled state: NaN, infinity, and out-of-range values fall back to clamped fallback delay
        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(false, double.NaN, 420, out resolved), true, "Disabled NaN succeeds with fallback");
        AssertEqual(resolved, 420, "Disabled NaN resolves to fallback delay");

        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(false, double.PositiveInfinity, 420, out resolved), true, "Disabled +Infinity succeeds with fallback");
        AssertEqual(resolved, 420, "Disabled +Infinity resolves to fallback delay");

        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(false, -10, 420, out resolved), true, "Disabled negative value succeeds with fallback");
        AssertEqual(resolved, 420, "Disabled negative value resolves to fallback delay");

        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(false, 9999, 420, out resolved), true, "Disabled overflow value succeeds with fallback");
        AssertEqual(resolved, 420, "Disabled overflow value resolves to fallback delay");

        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(false, double.NaN, -50, out resolved), true, "Disabled NaN with negative fallback succeeds");
        AssertEqual(resolved, 0, "Disabled NaN clamps negative fallback to 0");

        AssertEqual(SettingsUiLogic.TryResolveThreeFingerDragDelay(false, double.NaN, 9999, out resolved), true, "Disabled NaN with overflow fallback succeeds");
        AssertEqual(resolved, 5000, "Disabled NaN clamps overflow fallback to 5000");
    }

    private static void VerifyReconnectNotice()
    {
        AssertEqual(SettingsUiLogic.ShouldShowReconnectNotice(0, 0), false, "Unchanged disabled");
        AssertEqual(SettingsUiLogic.ShouldShowReconnectNotice(1, 1), false, "Unchanged enabled");
        AssertEqual(SettingsUiLogic.ShouldShowReconnectNotice(0, 1), true, "Changed disabled -> enabled");
        AssertEqual(SettingsUiLogic.ShouldShowReconnectNotice(1, 0), true, "Changed enabled -> disabled");
    }

    private static void VerifyClickStrengthFormatting()
    {
        AssertEqual(SettingsUiLogic.FormatClickStrengthName(-1, Fallback), "Light", "Strength below 0 clamps to Light");
        AssertEqual(SettingsUiLogic.FormatClickStrengthName(0, Fallback), "Light", "Strength 0 is Light");
        AssertEqual(SettingsUiLogic.FormatClickStrengthName(1, Fallback), "Medium", "Strength 1 is Medium");
        AssertEqual(SettingsUiLogic.FormatClickStrengthName(2, Fallback), "Firm", "Strength 2 is Firm");
        AssertEqual(SettingsUiLogic.FormatClickStrengthName(5, Fallback), "Firm", "Strength above 2 clamps to Firm");
    }

    private static void VerifyClickFeedbackSummaries()
    {
        AssertEqual(
            SettingsUiLogic.FormatClickFeedbackSummary(ClickMode.StandardMacOS, 0, false, Fallback),
            "Standard macOS click - Light",
            "Standard Light summary");

        AssertEqual(
            SettingsUiLogic.FormatClickFeedbackSummary(ClickMode.StandardMacOS, 1, false, Fallback),
            "Standard macOS click - Medium",
            "Standard Medium summary");

        AssertEqual(
            SettingsUiLogic.FormatClickFeedbackSummary(ClickMode.StandardMacOS, 2, true, Fallback),
            "Standard macOS click - Firm, Silent clicking",
            "Standard Firm silent summary");

        AssertEqual(
            SettingsUiLogic.FormatClickFeedbackSummary(ClickMode.MaximumFeedback, 0, true, Fallback),
            "Maximum haptic feedback",
            "Maximum feedback summary");

        AssertEqual(
            SettingsUiLogic.FormatClickFeedbackSummary(ClickMode.Disabled, 2, false, Fallback),
            "Haptic feedback disabled",
            "Disabled feedback summary");
    }

    private static void VerifyLiftFingerSummaries()
    {
        AssertEqual(
            SettingsUiLogic.FormatLiftFingerSummary(LiftFingerMode.DoNothing, 0, 7, Fallback),
            "Do nothing",
            "Lift DoNothing summary");

        AssertEqual(
            SettingsUiLogic.FormatLiftFingerSummary(LiftFingerMode.StopPressure, 0, 7, Fallback),
            "Stop pointer when pressure <= 0",
            "Lift StopPressure summary");

        AssertEqual(
            SettingsUiLogic.FormatLiftFingerSummary(LiftFingerMode.StopPressure, 999, 7, Fallback),
            "Stop pointer when pressure <= 255",
            "Lift StopPressure clamps overflow");

        AssertEqual(
            SettingsUiLogic.FormatLiftFingerSummary(LiftFingerMode.StopSize, 0, 7, Fallback),
            "Stop pointer when touch area <= 7",
            "Lift StopSize summary");

        AssertEqual(
            SettingsUiLogic.FormatLiftFingerSummary(LiftFingerMode.StopSize, 0, -5, Fallback),
            "Stop pointer when touch area <= 0",
            "Lift StopSize clamps negative");
    }

    private static void VerifyAdvancedOptionsSummaries()
    {
        AssertEqual(
            SettingsUiLogic.FormatAdvancedOptionsSummary(true, false, false, false, false, Fallback),
            "Ignore hovering fingers - Palm rejection off",
            "Default advanced options summary");

        AssertEqual(
            SettingsUiLogic.FormatAdvancedOptionsSummary(false, false, false, false, false, Fallback),
            "Palm rejection off",
            "All advanced options off summary");

        AssertEqual(
            SettingsUiLogic.FormatAdvancedOptionsSummary(true, true, true, true, true, Fallback),
            "Ignore hovering fingers - Palm rejection on - Ignore click finger - Inverted - Non-admin access on",
            "All advanced options on summary");

        AssertEqual(
            SettingsUiLogic.FormatAdvancedOptionsSummary(false, true, false, true, false, Fallback),
            "Palm rejection on - Inverted",
            "Subset advanced options summary");

        AssertEqual(
            SettingsUiLogic.FormatAdvancedOptionsSummary(true, false, false, false, true, false, Fallback),
            "Ignore hovering fingers - Palm rejection off - Three-finger drag on",
            "Three-finger drag enabled in advanced options summary");

        AssertEqual(
            SettingsUiLogic.FormatAdvancedOptionsSummary(true, true, true, true, true, true, Fallback),
            "Ignore hovering fingers - Palm rejection on - Ignore click finger - Inverted - Three-finger drag on - Non-admin access on",
            "All advanced options including three-finger drag on summary");
    }

    private static void VerifyLocalizationDelegateUsage()
    {
        Dictionary<string, string> localized = new Dictionary<string, string>
        {
            ["ctlMacOSClickOptions"] = "Clic standard",
            ["ctlMediumLabel"] = "Moyen",
            ["ctlSilentClicking"] = "Silencieux",
            ["Summary.ClickStandardSilent"] = "{0} : {1} ({2})",
            ["Summary.LiftPressure"] = "Pression <= {0}",
            ["Summary.PalmRejectionOn"] = "Paume active"
        };

        Func<string, string, string> t = (key, fallback) =>
            localized.TryGetValue(key, out string? value) ? value : fallback;

        AssertEqual(
            SettingsUiLogic.FormatClickFeedbackSummary(ClickMode.StandardMacOS, 1, true, t),
            "Clic standard : Moyen (Silencieux)",
            "Localized click summary");

        AssertEqual(
            SettingsUiLogic.FormatLiftFingerSummary(LiftFingerMode.StopPressure, 12, 7, t),
            "Pression <= 12",
            "Localized lift pressure summary");

        AssertEqual(
            SettingsUiLogic.FormatAdvancedOptionsSummary(false, true, false, false, false, t),
            "Paume active",
            "Localized advanced summary");
    }
}
