using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.Shared;

namespace AmtPtpControlPanel.WinUI3
{
    public enum StartupIssueSeverity
    {
        None,
        Warning,
        Error
    }

    public sealed record StartupIssueSummary(
        StartupIssueSeverity Severity,
        string Title,
        string Message,
        IReadOnlyList<string> ConflictingKeys,
        IReadOnlyList<string> ReloadFailures)
    {
        public bool HasIssues => Severity != StartupIssueSeverity.None;
    }

    public sealed record StartupLoadOutcome(
        TrackpadSettings Settings,
        bool HasConflicts,
        bool SettingsLoadFailed,
        StartupIssueSummary Issues,
        SettingsApplyContext? StartupReloadFeedbackContext);

    /// <summary>
    /// Aggregates startup registry sync errors, load errors, USB/Bluetooth setting conflicts,
    /// and driver reload failures into a deterministic presentation model.
    /// </summary>
    public static class StartupIssueAggregator
    {
        public static IReadOnlyList<string> CollectReloadFailures(
            DeviceReloadResult reloadResult,
            Func<string, string, string> localize)
        {
            if (localize == null)
                throw new ArgumentNullException(nameof(localize));

            List<string> failures = new List<string>();

            if (reloadResult.UsbFailed)
            {
                string detail = !string.IsNullOrWhiteSpace(reloadResult.UsbErrorMessage)
                    ? reloadResult.UsbErrorMessage
                    : reloadResult.UsbFailureKind == DeviceIpcFailureKind.TimedOut
                        ? localize("Message.DeviceTimeout", "Timed out waiting for a response from the Magic Trackpad 2 driver.")
                        : "Driver reported failure.";
                failures.Add($"USB: {detail}");
            }

            if (reloadResult.BluetoothFailed)
            {
                string detail = !string.IsNullOrWhiteSpace(reloadResult.BluetoothErrorMessage)
                    ? reloadResult.BluetoothErrorMessage
                    : reloadResult.BluetoothFailureKind == DeviceIpcFailureKind.TimedOut
                        ? localize("Message.DeviceTimeout", "Timed out waiting for a response from the Magic Trackpad 2 driver.")
                        : "Driver reported failure.";
                failures.Add($"Bluetooth: {detail}");
            }

            return failures;
        }

        public static StartupIssueSummary Aggregate(
            SettingsSyncResult syncResult,
            SettingsLoadResult loadResult,
            IReadOnlyList<string> reloadFailures,
            Func<string, string, string> localize)
        {
            if (syncResult == null)
                throw new ArgumentNullException(nameof(syncResult));
            if (loadResult == null)
                throw new ArgumentNullException(nameof(loadResult));
            if (reloadFailures == null)
                throw new ArgumentNullException(nameof(reloadFailures));
            if (localize == null)
                throw new ArgumentNullException(nameof(localize));

            List<string> messages = new List<string>();

            if (loadResult.HasErrors)
            {
                messages.Add(string.Format(
                    localize("Message.RegistryReadError", "Error reading settings from the registry. Default values may be shown:\n{0}"),
                    string.Join("\n", loadResult.Errors)));
            }
            else if (syncResult.HasErrors)
            {
                messages.Add(string.Format(
                    localize("Message.RegistrySyncError", "Error synchronizing USB and Bluetooth settings:\n{0}"),
                    string.Join("\n", syncResult.Errors)));
            }

            List<string> conflictingKeys = new List<string>();
            HashSet<string> seenConflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in syncResult.ConflictingKeys)
            {
                if (seenConflicts.Add(key))
                    conflictingKeys.Add(key);
            }

            foreach (string key in loadResult.ConflictingKeys)
            {
                if (seenConflicts.Add(key))
                    conflictingKeys.Add(key);
            }

            if (conflictingKeys.Count > 0)
            {
                messages.Add(string.Format(
                    localize(
                        "Message.SettingsConflict",
                        "USB and Bluetooth settings differ for: {0}. USB values are currently shown; click Apply to write the same settings to both drivers."),
                    string.Join(", ", conflictingKeys)));
            }

            if (reloadFailures.Count > 0)
            {
                messages.Add(string.Format(
                    localize("Message.ReloadError", "Failed to reload settings on the connected trackpad:\n{0}"),
                    string.Join("\n", reloadFailures)));
            }

            if (messages.Count == 0)
            {
                return new StartupIssueSummary(
                    StartupIssueSeverity.None,
                    Title: "",
                    Message: "",
                    conflictingKeys,
                    reloadFailures);
            }

            bool isError = loadResult.HasErrors || syncResult.HasErrors || reloadFailures.Count > 0;
            StartupIssueSeverity severity = isError
                ? StartupIssueSeverity.Error
                : StartupIssueSeverity.Warning;
            string title = isError
                ? localize("Message.Error", "Error")
                : localize("Message.Warning", "Warning");

            return new StartupIssueSummary(
                severity,
                title,
                string.Join("\n\n", messages),
                conflictingKeys,
                reloadFailures);
        }

        public static bool ShouldRenderStartupBluetoothReloadFeedback(
            bool syncedMissingValues,
            DeviceReloadResult reloadResult) =>
            syncedMissingValues && reloadResult.BluetoothFailed;

        public static async Task<StartupLoadOutcome> RunStartupLoadAsync(
            bool isAdmin,
            Func<CancellationToken, Task<SettingsSyncResult>> syncMissingValuesAsync,
            Func<CancellationToken, Task<DeviceReloadResult>> reloadSettingsAsync,
            Func<CancellationToken, Task<SettingsLoadResult>> loadSettingsAsync,
            Func<string, string, string> localize,
            CancellationToken cancellationToken = default)
        {
            if (syncMissingValuesAsync == null)
                throw new ArgumentNullException(nameof(syncMissingValuesAsync));
            if (reloadSettingsAsync == null)
                throw new ArgumentNullException(nameof(reloadSettingsAsync));
            if (loadSettingsAsync == null)
                throw new ArgumentNullException(nameof(loadSettingsAsync));
            if (localize == null)
                throw new ArgumentNullException(nameof(localize));

            SettingsSyncResult syncResult = isAdmin
                ? await syncMissingValuesAsync(cancellationToken)
                : new SettingsSyncResult(false, Array.Empty<string>(), Array.Empty<string>());

            DeviceReloadResult reloadResult = default;
            IReadOnlyList<string> reloadFailures = Array.Empty<string>();
            if (syncResult.Changed)
            {
                reloadResult = await reloadSettingsAsync(cancellationToken);
                reloadFailures = CollectReloadFailures(reloadResult, localize);
            }

            SettingsLoadResult loadResult = await loadSettingsAsync(cancellationToken);
            StartupIssueSummary issues = Aggregate(syncResult, loadResult, reloadFailures, localize);
            SettingsApplyContext? reloadFeedback = ShouldRenderStartupBluetoothReloadFeedback(syncResult.Changed, reloadResult)
                ? new SettingsApplyContext(reloadResult, AllowNonAdminChanged: false, RegistryError: null)
                : null;

            return new StartupLoadOutcome(
                loadResult.Settings,
                HasConflicts: loadResult.HasConflicts || syncResult.HasConflicts,
                SettingsLoadFailed: loadResult.HasErrors,
                Issues: issues,
                StartupReloadFeedbackContext: reloadFeedback);
        }
    }
}
