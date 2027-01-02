using System;
using System.Collections.Generic;
using System.Linq;
using AmtPtpControlPanel.Shared;

namespace AmtPtpControlPanel.WinUI3
{
    public enum DriverRestartPrecheckStatus
    {
        Ready,
        RequiresAdmin,
        AlreadyInProgress
    }

    public sealed record DriverRestartPrecheckResult(
        DriverRestartPrecheckStatus Status,
        bool DisableRestartButton,
        bool OpenAdminInfoBar,
        string? StatusMessage);

    public enum DriverRestartBannerSeverity
    {
        None,
        Warning,
        Error
    }

    public sealed record DriverRestartBanner(
        DriverRestartBannerSeverity Severity,
        string Title,
        string Message)
    {
        public static DriverRestartBanner Closed { get; } =
            new DriverRestartBanner(DriverRestartBannerSeverity.None, "", "");

        public bool IsOpen => Severity != DriverRestartBannerSeverity.None;
    }

    public sealed record DriverRestartEvaluation(
        string StatusMessage,
        bool OpenAdminInfoBar,
        bool ShouldRefreshDiagnostics,
        DriverRestartBanner RecoveryBanner,
        IReadOnlyList<string> LogEntries);

    /// <summary>
    /// Evaluates PnP driver restart prechecks, classifies multi-device restart outcomes,
    /// selects recovery banner severity/messages, and formats structured recovery log entries.
    /// </summary>
    public static class DriverRestartEvaluator
    {
        public static DriverRestartPrecheckResult EvaluatePrecheck(
            bool isAdmin,
            bool isRestartingInUi,
            bool isServiceRestartInProgress,
            Func<string, string, string> localize)
        {
            if (localize == null)
                throw new ArgumentNullException(nameof(localize));

            if (!isAdmin)
            {
                return new DriverRestartPrecheckResult(
                    DriverRestartPrecheckStatus.RequiresAdmin,
                    DisableRestartButton: true,
                    OpenAdminInfoBar: true,
                    StatusMessage: localize(
                        "Diagnostics.RestartRequiresAdmin",
                        "Restarting the trackpad driver requires running the Control Panel as administrator. Read-only diagnostics and log export remain available without elevation."));
            }

            if (isRestartingInUi || isServiceRestartInProgress)
            {
                return new DriverRestartPrecheckResult(
                    DriverRestartPrecheckStatus.AlreadyInProgress,
                    DisableRestartButton: false,
                    OpenAdminInfoBar: false,
                    StatusMessage: localize(
                        "Diagnostics.RestartAlreadyInProgress",
                        "A previous driver restart is still finishing in the background. Please wait before trying again."));
            }

            return new DriverRestartPrecheckResult(
                DriverRestartPrecheckStatus.Ready,
                DisableRestartButton: false,
                OpenAdminInfoBar: false,
                StatusMessage: null);
        }

        public static string ClassifyOutcomePrefix(PnpDeviceRestartOutcome outcome)
        {
            if (outcome == null)
                throw new ArgumentNullException(nameof(outcome));

            if (outcome.RequiresReboot)
                return "REBOOT";
            if (outcome.Succeeded)
                return "OK";
            if (outcome.RemainsDisabled)
                return "DISABLED";
            if (outcome.DisabledStateUnknown)
                return "UNKNOWN";
            if (outcome.TimedOut)
                return "TIMEOUT";
            return "FAILED";
        }

        public static IReadOnlyList<string> FormatStartLogEntries(
            IReadOnlyList<PnpDeviceInfo> targets,
            Func<string> getTimestamp)
        {
            if (targets == null)
                throw new ArgumentNullException(nameof(targets));
            if (getTimestamp == null)
                throw new ArgumentNullException(nameof(getTimestamp));

            List<string> entries = new List<string>(targets.Count + 1)
            {
                $"[{getTimestamp()}] Starting PnP driver restart for {targets.Count} target(s)..."
            };

            foreach (PnpDeviceInfo target in targets)
            {
                entries.Add($"[{getTimestamp()}] Target: [{target.Transport}] {target.InstanceId}");
            }

            return entries;
        }

        public static string FormatPostRestartProbeLog(DeviceStatusSnapshot status, string timestamp)
        {
            string batterySuffix = status.BatteryLevel is uint level
                ? $" ({status.Transport}, {level}%)"
                : "";
            return $"[{timestamp}] Post-restart probe: {status.State}{batterySuffix}";
        }

        public static string FormatRestartConfirmMessage(
            IReadOnlyList<PnpDeviceInfo> targets,
            Func<string, string, string> localize)
        {
            if (targets == null)
                throw new ArgumentNullException(nameof(targets));
            if (localize == null)
                throw new ArgumentNullException(nameof(localize));

            string targetsPreview = PnpHardwareIdMatcher.FormatRestartTargetsPreview(targets);
            return string.Format(
                localize(
                    "Diagnostics.RestartConfirmMessage",
                    "The following matched Magic Trackpad 2 driver instance(s) will be restarted:\n\n{0}\n\nContinue?"),
                targetsPreview);
        }

        public static BatteryProbeResult? ToBatteryProbeResult(DeviceStatusSnapshot snapshot)
        {
            return snapshot.State switch
            {
                DeviceConnectionState.Connected when snapshot.BatteryLevel is uint level => new BatteryProbeResult
                {
                    State = ConnectionState.Connected,
                    Transport = snapshot.Transport switch
                    {
                        DeviceBatterySource.Bluetooth => snapshot.UsesWindowsBattery ? "Bluetooth (Windows)" : "Bluetooth",
                        DeviceBatterySource.Usb => "USB",
                        _ => null
                    },
                    BatteryLevel = level,
                    FailureKind = DeviceIpcFailureKind.None,
                    Timestamp = snapshot.LastChecked ?? DateTime.Now
                },
                DeviceConnectionState.Unavailable => new BatteryProbeResult
                {
                    State = ConnectionState.Error,
                    ErrorDetail = snapshot.BluetoothAccessDenied
                        ? "Bluetooth status requires administrator privileges or AllowNonAdminAccess."
                        : "Device status unavailable.",
                    FailureKind = DeviceIpcFailureKind.DeviceError,
                    Timestamp = snapshot.LastChecked ?? DateTime.Now
                },
                DeviceConnectionState.Disconnected => new BatteryProbeResult
                {
                    State = ConnectionState.Disconnected,
                    FailureKind = DeviceIpcFailureKind.Disconnected,
                    Timestamp = snapshot.LastChecked ?? DateTime.Now
                },
                _ => null
            };
        }

        public static string FormatDiagnosticsConnectionSummary(
            DeviceStatusSnapshot status,
            Func<string, string, string> localize)
        {
            if (localize == null)
                throw new ArgumentNullException(nameof(localize));

            string transportName = status.Transport switch
            {
                DeviceBatterySource.Bluetooth => localize("Transport.Bluetooth", "Bluetooth"),
                DeviceBatterySource.Usb => localize("Transport.USB", "USB"),
                _ => ""
            };

            return status.State switch
            {
                DeviceConnectionState.Checking => localize("Device.Checking", "Checking device status\u2026"),
                DeviceConnectionState.Connected when status.UsesWindowsBattery =>
                    $"Windows · {transportName} · {status.BatteryLevel}%",
                DeviceConnectionState.Connected when status.BatteryLevel is uint level =>
                    string.Format(
                        localize("Diagnostics.ConnectionConnected", "Live driver probe: Connected via {0} ({1}% battery)."),
                        transportName,
                        level),
                DeviceConnectionState.WarmingUp =>
                    string.Format(
                        localize("Device.WarmingUp", "Connected via {0} \u00B7 Reading battery\u2026"),
                        transportName),
                DeviceConnectionState.Unavailable =>
                    string.Format(
                        localize("Diagnostics.ConnectionError", "Live driver probe: Error ({0})."),
                        status.BluetoothAccessDenied
                            ? localize("Battery.BluetoothAdminNotice", "Bluetooth battery status is available in Windows Settings or when running as administrator")
                            : localize("Device.Unavailable", "Device status unavailable")),
                _ => localize("Diagnostics.ConnectionDisconnected", "Live driver probe: Disconnected (no USB or Bluetooth driver responded).")
            };
        }

        public static string FormatDeviceDriverInfo(PnpDeviceInfo device, string unknownText)
        {
            if (device == null)
                throw new ArgumentNullException(nameof(device));

            string driverInfo = string.IsNullOrWhiteSpace(device.DriverVersion)
                ? unknownText
                : string.IsNullOrWhiteSpace(device.DriverProvider)
                    ? device.DriverVersion
                    : $"{device.DriverVersion} ({device.DriverProvider})";

            return string.IsNullOrWhiteSpace(device.Service)
                ? driverInfo
                : $"{driverInfo} — {device.Service}";
        }

        public static DriverRestartEvaluation EvaluateResult(
            PnpRestartResult result,
            Func<string, string, string> localize,
            Func<string> getTimestamp)
        {
            if (result == null)
                throw new ArgumentNullException(nameof(result));
            if (localize == null)
                throw new ArgumentNullException(nameof(localize));
            if (getTimestamp == null)
                throw new ArgumentNullException(nameof(getTimestamp));

            List<string> logEntries = new List<string>();

            if (result.RequiresElevation)
            {
                string msg = localize(
                    "Diagnostics.RestartRequiresAdmin",
                    "Restarting the trackpad driver requires running the Control Panel as administrator. Read-only diagnostics and log export remain available without elevation.");
                logEntries.Add($"[{getTimestamp()}] {msg}");
                return new DriverRestartEvaluation(
                    msg,
                    OpenAdminInfoBar: true,
                    ShouldRefreshDiagnostics: false,
                    DriverRestartBanner.Closed,
                    logEntries);
            }

            if (result.AlreadyInProgress)
            {
                string msg = localize(
                    "Diagnostics.RestartAlreadyInProgress",
                    "A previous driver restart is still finishing in the background. Please wait before trying again.");
                logEntries.Add($"[{getTimestamp()}] {msg}");
                return new DriverRestartEvaluation(
                    msg,
                    OpenAdminInfoBar: false,
                    ShouldRefreshDiagnostics: false,
                    DriverRestartBanner.Closed,
                    logEntries);
            }

            if (result.MatchedCount == 0)
            {
                string msg = localize(
                    "Diagnostics.RestartNoTargets",
                    "No present Apple Magic Trackpad 2 PnP devices found to restart.");
                logEntries.Add($"[{getTimestamp()}] {msg}");
                return new DriverRestartEvaluation(
                    msg,
                    OpenAdminInfoBar: false,
                    ShouldRefreshDiagnostics: false,
                    DriverRestartBanner.Closed,
                    logEntries);
            }

            List<PnpDeviceRestartOutcome> disabledOutcomes = new List<PnpDeviceRestartOutcome>();
            List<PnpDeviceRestartOutcome> unknownOutcomes = new List<PnpDeviceRestartOutcome>();
            List<PnpDeviceRestartOutcome> rebootRequiredOutcomes = new List<PnpDeviceRestartOutcome>();

            foreach (PnpDeviceRestartOutcome outcome in result.Outcomes)
            {
                string prefix = ClassifyOutcomePrefix(outcome);
                logEntries.Add($"[{getTimestamp()}] [{prefix}] [{outcome.Transport}] {outcome.InstanceId}: {outcome.Message}");

                if (outcome.RemainsDisabled)
                {
                    disabledOutcomes.Add(outcome);
                    if (!string.IsNullOrWhiteSpace(outcome.RecoveryGuidance))
                        logEntries.Add($"[{getTimestamp()}] [RECOVERY] {outcome.RecoveryGuidance}");
                }
                else if (outcome.DisabledStateUnknown)
                {
                    unknownOutcomes.Add(outcome);
                    if (!string.IsNullOrWhiteSpace(outcome.RecoveryGuidance))
                        logEntries.Add($"[{getTimestamp()}] [RECOVERY] {outcome.RecoveryGuidance}");
                }
                else if (outcome.RequiresReboot)
                {
                    rebootRequiredOutcomes.Add(outcome);
                    if (!string.IsNullOrWhiteSpace(outcome.RecoveryGuidance))
                        logEntries.Add($"[{getTimestamp()}] [REBOOT] {outcome.RecoveryGuidance}");
                }
            }

            (string statusMessage, DriverRestartBanner banner) = BuildStatusAndBanner(
                result,
                disabledOutcomes,
                unknownOutcomes,
                rebootRequiredOutcomes,
                localize);

            return new DriverRestartEvaluation(
                statusMessage,
                OpenAdminInfoBar: false,
                ShouldRefreshDiagnostics: true,
                banner,
                logEntries);
        }

        private static (string StatusMessage, DriverRestartBanner Banner) BuildStatusAndBanner(
            PnpRestartResult result,
            List<PnpDeviceRestartOutcome> disabledOutcomes,
            List<PnpDeviceRestartOutcome> unknownOutcomes,
            List<PnpDeviceRestartOutcome> rebootRequiredOutcomes,
            Func<string, string, string> localize)
        {
            if (disabledOutcomes.Count > 0)
            {
                return (
                    localize(
                        "Diagnostics.RestartRemainsDisabled",
                        "Trackpad driver could not be re-enabled and may remain disabled. Follow the recovery steps below."),
                    new DriverRestartBanner(
                        DriverRestartBannerSeverity.Error,
                        localize("Diagnostics.RestartRemainsDisabledTitle", "Trackpad driver remains disabled"),
                        FormatBannerMessages(disabledOutcomes)));
            }

            if (unknownOutcomes.Count > 0)
            {
                return (
                    localize(
                        "Diagnostics.RestartUnknownState",
                        "The driver restart timed out before confirming whether the device was disabled. Wait for the background operation to finish or check Device Manager."),
                    new DriverRestartBanner(
                        DriverRestartBannerSeverity.Warning,
                        localize("Diagnostics.RestartUnknownStateTitle", "Trackpad driver restart timed out"),
                        FormatBannerMessages(unknownOutcomes)));
            }

            if (rebootRequiredOutcomes.Count > 0)
            {
                return (
                    localize(
                        "Diagnostics.RestartRebootRequired",
                        "Windows requires a reboot to finish restarting the trackpad driver. Save your work and restart Windows."),
                    new DriverRestartBanner(
                        DriverRestartBannerSeverity.Warning,
                        localize("Diagnostics.RestartRebootRequiredTitle", "Windows restart required"),
                        FormatBannerMessages(rebootRequiredOutcomes)));
            }

            if (result.TimedOut)
            {
                return (
                    localize("Diagnostics.RestartTimeout", "Driver restart timed out. Check the recovery log below."),
                    DriverRestartBanner.Closed);
            }

            if (result.AllSucceeded)
            {
                return (
                    string.Format(
                        localize("Diagnostics.RestartSucceeded", "Restarted {0} trackpad driver instance(s) and refreshed connection status."),
                        result.SucceededCount),
                    DriverRestartBanner.Closed);
            }

            return (
                string.Format(
                    localize("Diagnostics.RestartPartial", "Restarted {0} of {1} trackpad driver instance(s). See log for details."),
                    result.SucceededCount,
                    result.MatchedCount),
                DriverRestartBanner.Closed);
        }

        private static string FormatBannerMessages(IReadOnlyList<PnpDeviceRestartOutcome> outcomes)
        {
            return string.Join(
                "\n\n",
                outcomes.Select(o =>
                    string.IsNullOrWhiteSpace(o.RecoveryGuidance)
                        ? $"{o.InstanceId}: {o.Message}"
                        : $"{o.Message}\n{o.RecoveryGuidance}"));
        }
    }
}
