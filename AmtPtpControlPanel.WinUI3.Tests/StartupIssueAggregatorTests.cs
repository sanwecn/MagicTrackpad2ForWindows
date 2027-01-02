using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.Shared;
using AmtPtpControlPanel.WinUI3;
using Xunit;

namespace AmtPtpControlPanel.WinUI3.Tests
{
    public sealed class StartupIssueAggregatorTests
    {
        private static readonly Func<string, string, string> Fallback = (_, fallback) => fallback;

        [Fact]
        public void CollectReloadFailures_MapsExplicitErrorsTimeoutsAndGenericFailures()
        {
            DeviceReloadResult explicitErrors = new DeviceReloadResult(
                usbSucceeded: false,
                bluetoothSucceeded: false,
                usbFailureKind: DeviceIpcFailureKind.DeviceError,
                bluetoothFailureKind: DeviceIpcFailureKind.DeviceError,
                bluetoothErrorCode: 5,
                bluetoothDeviceNotPresent: false,
                usbErrorMessage: "Pipe broken",
                bluetoothErrorMessage: "Access denied");

            IReadOnlyList<string> explicitList = StartupIssueAggregator.CollectReloadFailures(explicitErrors, Fallback);
            Assert.Equal(new[] { "USB: Pipe broken", "Bluetooth: Access denied" }, explicitList);

            DeviceReloadResult timeoutAndGeneric = new DeviceReloadResult(
                usbSucceeded: false,
                bluetoothSucceeded: false,
                usbFailureKind: DeviceIpcFailureKind.TimedOut,
                bluetoothFailureKind: DeviceIpcFailureKind.DeviceError);

            IReadOnlyList<string> mixedList = StartupIssueAggregator.CollectReloadFailures(timeoutAndGeneric, Fallback);
            Assert.Equal(2, mixedList.Count);
            Assert.Contains("Timed out waiting for a response", mixedList[0]);
            Assert.Equal("Bluetooth: Driver reported failure.", mixedList[1]);
        }

        [Fact]
        public void Aggregate_NoIssues_ReturnsSeverityNone()
        {
            StartupIssueSummary summary = StartupIssueAggregator.Aggregate(
                new SettingsSyncResult(false, Array.Empty<string>(), Array.Empty<string>()),
                new SettingsLoadResult(new TrackpadSettings(), Array.Empty<string>(), Array.Empty<string>()),
                Array.Empty<string>(),
                Fallback);

            Assert.False(summary.HasIssues);
            Assert.Equal(StartupIssueSeverity.None, summary.Severity);
            Assert.Equal("", summary.Title);
            Assert.Equal("", summary.Message);
        }

        [Fact]
        public void Aggregate_ConflictsOnly_DeduplicatesCaseInsensitivelyAndReturnsWarning()
        {
            StartupIssueSummary summary = StartupIssueAggregator.Aggregate(
                new SettingsSyncResult(false, new[] { "PalmRejection", "FeedbackClick" }, Array.Empty<string>()),
                new SettingsLoadResult(new TrackpadSettings(), new[] { "palmrejection", "InvertMovement" }, Array.Empty<string>()),
                Array.Empty<string>(),
                Fallback);

            Assert.True(summary.HasIssues);
            Assert.Equal(StartupIssueSeverity.Warning, summary.Severity);
            Assert.Equal("Warning", summary.Title);
            Assert.Equal(new[] { "PalmRejection", "FeedbackClick", "InvertMovement" }, summary.ConflictingKeys);
            Assert.Contains("PalmRejection, FeedbackClick, InvertMovement", summary.Message);
        }

        [Fact]
        public void Aggregate_LoadErrorsTakePrecedenceOverSyncErrors_AndCombineWithConflictsAndReloadFailures()
        {
            StartupIssueSummary summary = StartupIssueAggregator.Aggregate(
                new SettingsSyncResult(true, new[] { "PalmRejection" }, new[] { "Sync error" }),
                new SettingsLoadResult(new TrackpadSettings(), Array.Empty<string>(), new[] { "Read error" }),
                new[] { "Bluetooth: Timed out" },
                Fallback);

            Assert.True(summary.HasIssues);
            Assert.Equal(StartupIssueSeverity.Error, summary.Severity);
            Assert.Equal("Error", summary.Title);
            Assert.Contains("Read error", summary.Message);
            Assert.DoesNotContain("Sync error", summary.Message);
            Assert.Contains("PalmRejection", summary.Message);
            Assert.Contains("Bluetooth: Timed out", summary.Message);
        }

        [Fact]
        public void Aggregate_SyncErrorsWithoutLoadErrors_IncludeSyncErrorMessage()
        {
            StartupIssueSummary summary = StartupIssueAggregator.Aggregate(
                new SettingsSyncResult(false, Array.Empty<string>(), new[] { "Write denied" }),
                new SettingsLoadResult(new TrackpadSettings(), Array.Empty<string>(), Array.Empty<string>()),
                Array.Empty<string>(),
                Fallback);

            Assert.Equal(StartupIssueSeverity.Error, summary.Severity);
            Assert.Contains("Error synchronizing USB and Bluetooth settings", summary.Message);
            Assert.Contains("Write denied", summary.Message);
        }

        [Fact]
        public void ShouldRenderStartupBluetoothReloadFeedback_OnlyWhenSyncedAndBluetoothFailed()
        {
            DeviceReloadResult btFailed = new DeviceReloadResult(
                usbSucceeded: true,
                bluetoothSucceeded: false,
                usbFailureKind: DeviceIpcFailureKind.None,
                bluetoothFailureKind: DeviceIpcFailureKind.DeviceError);
            DeviceReloadResult btSucceeded = new DeviceReloadResult(usbSucceeded: true, bluetoothSucceeded: true);

            Assert.True(StartupIssueAggregator.ShouldRenderStartupBluetoothReloadFeedback(true, btFailed));
            Assert.False(StartupIssueAggregator.ShouldRenderStartupBluetoothReloadFeedback(false, btFailed));
            Assert.False(StartupIssueAggregator.ShouldRenderStartupBluetoothReloadFeedback(true, btSucceeded));
        }

        [Fact]
        public async Task RunStartupLoadAsync_NonAdmin_SkipsSyncAndReload()
        {
            bool syncCalled = false;
            bool reloadCalled = false;
            TrackpadSettings expected = new TrackpadSettings { PalmRejection = 1 };

            StartupLoadOutcome outcome = await StartupIssueAggregator.RunStartupLoadAsync(
                isAdmin: false,
                syncMissingValuesAsync: _ =>
                {
                    syncCalled = true;
                    return Task.FromResult(new SettingsSyncResult(true, Array.Empty<string>(), Array.Empty<string>()));
                },
                reloadSettingsAsync: _ =>
                {
                    reloadCalled = true;
                    return Task.FromResult(new DeviceReloadResult(true, true));
                },
                loadSettingsAsync: _ => Task.FromResult(new SettingsLoadResult(expected, Array.Empty<string>(), Array.Empty<string>())),
                Fallback);

            Assert.False(syncCalled);
            Assert.False(reloadCalled);
            Assert.Same(expected, outcome.Settings);
            Assert.False(outcome.HasConflicts);
            Assert.False(outcome.SettingsLoadFailed);
            Assert.False(outcome.Issues.HasIssues);
            Assert.Null(outcome.StartupReloadFeedbackContext);
        }

        [Fact]
        public async Task RunStartupLoadAsync_AdminSyncChangedAndBluetoothFailed_PopulatesIssuesAndReloadFeedback()
        {
            bool reloadCalled = false;
            DeviceReloadResult btFailed = new DeviceReloadResult(
                usbSucceeded: true,
                bluetoothSucceeded: false,
                usbFailureKind: DeviceIpcFailureKind.None,
                bluetoothFailureKind: DeviceIpcFailureKind.TimedOut);

            StartupLoadOutcome outcome = await StartupIssueAggregator.RunStartupLoadAsync(
                isAdmin: true,
                syncMissingValuesAsync: _ => Task.FromResult(new SettingsSyncResult(true, new[] { "PalmRejection" }, Array.Empty<string>())),
                reloadSettingsAsync: _ =>
                {
                    reloadCalled = true;
                    return Task.FromResult(btFailed);
                },
                loadSettingsAsync: _ => Task.FromResult(new SettingsLoadResult(new TrackpadSettings(), Array.Empty<string>(), Array.Empty<string>())),
                Fallback);

            Assert.True(reloadCalled);
            Assert.True(outcome.HasConflicts);
            Assert.False(outcome.SettingsLoadFailed);
            Assert.True(outcome.Issues.HasIssues);
            Assert.Equal(StartupIssueSeverity.Error, outcome.Issues.Severity);
            Assert.NotNull(outcome.StartupReloadFeedbackContext);
            Assert.Equal(btFailed, outcome.StartupReloadFeedbackContext!.ReloadResult);
        }
    }
}
