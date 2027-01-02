using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.Shared;
using AmtPtpControlPanel.WinUI3;
using Xunit;

namespace AmtPtpControlPanel.WinUI3.Tests
{
    public sealed class SettingsApplyCoordinatorTests
    {
        private static readonly Func<string, string, string> Fallback = (_, fallback) => fallback;

        private sealed class FakeSettingsStore : ISettingsStore
        {
            public Func<TrackpadSettings, CancellationToken, Task>? OnSave { get; set; }
            public int SaveCount { get; private set; }

            public Task SaveAsync(TrackpadSettings settings, CancellationToken cancellationToken = default)
            {
                SaveCount++;
                return OnSave != null ? OnSave(settings, cancellationToken) : Task.CompletedTask;
            }
        }

        private sealed class FakeDeviceReloader : IDeviceReloader
        {
            public Func<CancellationToken, Task<DeviceReloadResult>>? OnReload { get; set; }
            public int ReloadCount { get; private set; }

            public Task<DeviceReloadResult> ReloadSettingsAsync(CancellationToken cancellationToken = default)
            {
                ReloadCount++;
                return OnReload != null
                    ? OnReload(cancellationToken)
                    : Task.FromResult(new DeviceReloadResult(usbSucceeded: true, bluetoothSucceeded: true));
            }
        }

        private sealed class FakeElevationService : IElevationService
        {
            public Func<TrackpadSettings, Task<ApplyResult>>? OnApplyElevated { get; set; }
            public Func<Task<ApplyResult>>? OnReloadElevated { get; set; }

            public Task<ApplyResult> ApplySettingsElevatedAsync(TrackpadSettings settings) =>
                OnApplyElevated != null
                    ? OnApplyElevated(settings)
                    : Task.FromResult(ApplyResult.FromReloadResult(new DeviceReloadResult(true, true), settingsSaved: true));

            public Task<ApplyResult> ReloadSettingsElevatedAsync() =>
                OnReloadElevated != null
                    ? OnReloadElevated()
                    : Task.FromResult(ApplyResult.FromReloadResult(new DeviceReloadResult(true, true), settingsSaved: false));
        }

        [Fact]
        public async Task ApplyAsync_AdminSuccess_SavesClonesAndReloads()
        {
            FakeSettingsStore store = new FakeSettingsStore();
            FakeDeviceReloader reloader = new FakeDeviceReloader();
            FakeElevationService elevation = new FakeElevationService();
            SettingsApplyCoordinator coordinator = new SettingsApplyCoordinator(store, reloader, elevation, isAdmin: true);

            TrackpadSettings input = new TrackpadSettings { PalmRejection = 1 };
            TrackpadSettings? callbackSaved = null;

            SettingsApplyOutcome outcome = await coordinator.ApplyAsync(
                input,
                allowNonAdminChanged: true,
                onSettingsSaved: s => callbackSaved = s);

            Assert.False(outcome.Cancelled);
            Assert.True(outcome.SettingsSaved);
            Assert.NotNull(outcome.SavedSettings);
            Assert.NotSame(input, outcome.SavedSettings);
            Assert.Same(outcome.SavedSettings, callbackSaved);
            Assert.Equal(1, store.SaveCount);
            Assert.Equal(1, reloader.ReloadCount);
            Assert.NotNull(outcome.FeedbackContext);
            Assert.True(outcome.FeedbackContext!.AllowNonAdminChanged);
            Assert.Null(outcome.FeedbackContext.RegistryError);
            Assert.True(outcome.FeedbackContext.ReloadResult!.Value.UsbSucceeded);
            Assert.True(outcome.FeedbackContext.ReloadResult!.Value.BluetoothSucceeded);
        }

        [Fact]
        public async Task ApplyAsync_AdminSaveException_LogsAndReturnsRegistryErrorWithoutReload()
        {
            FakeSettingsStore store = new FakeSettingsStore
            {
                OnSave = (_, _) => Task.FromException(new IOException("Registry write failed"))
            };
            FakeDeviceReloader reloader = new FakeDeviceReloader();
            FakeElevationService elevation = new FakeElevationService();
            List<string> logs = new List<string>();
            SettingsApplyCoordinator coordinator = new SettingsApplyCoordinator(store, reloader, elevation, isAdmin: true, logs.Add);

            SettingsApplyOutcome outcome = await coordinator.ApplyAsync(new TrackpadSettings(), allowNonAdminChanged: false);

            Assert.False(outcome.Cancelled);
            Assert.False(outcome.SettingsSaved);
            Assert.Equal(0, reloader.ReloadCount);
            Assert.NotNull(outcome.FeedbackContext);
            Assert.Equal("Registry write failed", outcome.FeedbackContext!.RegistryError);
            Assert.Single(logs);
            Assert.Contains("Registry write failed", logs[0]);
        }

        [Fact]
        public async Task ApplyAsync_AdminCancelledDuringSave_ReturnsCancelledWithoutSaving()
        {
            using CancellationTokenSource cts = new CancellationTokenSource();
            FakeSettingsStore store = new FakeSettingsStore
            {
                OnSave = (_, ct) =>
                {
                    cts.Cancel();
                    return Task.FromCanceled(ct);
                }
            };
            FakeDeviceReloader reloader = new FakeDeviceReloader();
            FakeElevationService elevation = new FakeElevationService();
            SettingsApplyCoordinator coordinator = new SettingsApplyCoordinator(store, reloader, elevation, isAdmin: true);

            SettingsApplyOutcome outcome = await coordinator.ApplyAsync(new TrackpadSettings(), false, cancellationToken: cts.Token);

            Assert.True(outcome.Cancelled);
            Assert.False(outcome.SettingsSaved);
            Assert.Null(outcome.FeedbackContext);
            Assert.Equal(0, reloader.ReloadCount);
        }

        [Fact]
        public async Task ApplyAsync_AdminCancelledDuringReload_PreservesSavedState()
        {
            using CancellationTokenSource cts = new CancellationTokenSource();
            FakeSettingsStore store = new FakeSettingsStore();
            FakeDeviceReloader reloader = new FakeDeviceReloader
            {
                OnReload = ct =>
                {
                    cts.Cancel();
                    return Task.FromCanceled<DeviceReloadResult>(ct);
                }
            };
            FakeElevationService elevation = new FakeElevationService();
            SettingsApplyCoordinator coordinator = new SettingsApplyCoordinator(store, reloader, elevation, isAdmin: true);

            bool savedCallbackInvoked = false;
            SettingsApplyOutcome outcome = await coordinator.ApplyAsync(
                new TrackpadSettings { InvertMovement = 1 },
                false,
                onSettingsSaved: _ => savedCallbackInvoked = true,
                cancellationToken: cts.Token);

            Assert.True(outcome.Cancelled);
            Assert.True(outcome.SettingsSaved);
            Assert.True(savedCallbackInvoked);
            Assert.NotNull(outcome.SavedSettings);
            Assert.Null(outcome.FeedbackContext);
        }

        [Fact]
        public async Task ApplyAsync_NonAdminSavedWithNullReloadResult_UsesOfflineReloadResult()
        {
            FakeSettingsStore store = new FakeSettingsStore();
            FakeDeviceReloader reloader = new FakeDeviceReloader();
            FakeElevationService elevation = new FakeElevationService
            {
                OnApplyElevated = _ => Task.FromResult(new ApplyResult(
                    ApplyOutcome.Succeeded,
                    settingsSaved: true,
                    TransportReloadResult.NotAttempted(),
                    TransportReloadResult.NotAttempted(),
                    errorMessage: null,
                    reloadResult: null))
            };
            SettingsApplyCoordinator coordinator = new SettingsApplyCoordinator(store, reloader, elevation, isAdmin: false);

            SettingsApplyOutcome outcome = await coordinator.ApplyAsync(new TrackpadSettings(), allowNonAdminChanged: false);

            Assert.False(outcome.Cancelled);
            Assert.True(outcome.SettingsSaved);
            Assert.Equal(0, store.SaveCount);
            Assert.NotNull(outcome.FeedbackContext);
            Assert.NotNull(outcome.FeedbackContext!.ReloadResult);
            Assert.False(outcome.FeedbackContext.ReloadResult!.Value.UsbSucceeded);
            Assert.False(outcome.FeedbackContext.ReloadResult!.Value.BluetoothSucceeded);
        }

        [Fact]
        public async Task ApplyAsync_NonAdminUacCancelled_ReturnsElevationCancelledWithNoRetry()
        {
            FakeElevationService elevation = new FakeElevationService
            {
                OnApplyElevated = _ => Task.FromResult(ApplyResult.Cancelled())
            };
            SettingsApplyCoordinator coordinator = new SettingsApplyCoordinator(
                new FakeSettingsStore(),
                new FakeDeviceReloader(),
                elevation,
                isAdmin: false);

            SettingsApplyOutcome outcome = await coordinator.ApplyAsync(new TrackpadSettings(), allowNonAdminChanged: false);

            Assert.False(outcome.Cancelled);
            Assert.False(outcome.SettingsSaved);
            Assert.NotNull(outcome.FeedbackContext);
            Assert.True(outcome.FeedbackContext!.ElevationCancelled);
            Assert.Equal(ApplyRetryAction.None, outcome.FeedbackContext.ElevationRetryAction);
        }

        [Fact]
        public async Task ApplyAsync_NonAdminElevationFailed_LogsAndReturnsRetryApply()
        {
            List<string> logs = new List<string>();
            FakeElevationService elevation = new FakeElevationService
            {
                OnApplyElevated = _ => Task.FromResult(ApplyResult.Failed("Helper exited with code 3"))
            };
            SettingsApplyCoordinator coordinator = new SettingsApplyCoordinator(
                new FakeSettingsStore(),
                new FakeDeviceReloader(),
                elevation,
                isAdmin: false,
                logDiagnostic: logs.Add);

            SettingsApplyOutcome outcome = await coordinator.ApplyAsync(new TrackpadSettings(), allowNonAdminChanged: false);

            Assert.False(outcome.Cancelled);
            Assert.False(outcome.SettingsSaved);
            Assert.NotNull(outcome.FeedbackContext);
            Assert.Equal("Helper exited with code 3", outcome.FeedbackContext!.ElevationError);
            Assert.Equal(ApplyRetryAction.RetryApply, outcome.FeedbackContext.ElevationRetryAction);
            Assert.Single(logs);
        }

        [Fact]
        public async Task ReloadAsync_AdminSuccess_ReturnsReloadFeedbackContext()
        {
            FakeDeviceReloader reloader = new FakeDeviceReloader
            {
                OnReload = _ => Task.FromResult(new DeviceReloadResult(usbSucceeded: true, bluetoothSucceeded: false))
            };
            SettingsApplyCoordinator coordinator = new SettingsApplyCoordinator(
                new FakeSettingsStore(),
                reloader,
                new FakeElevationService(),
                isAdmin: true);

            SettingsApplyOutcome outcome = await coordinator.ReloadAsync(allowNonAdminChanged: true);

            Assert.False(outcome.Cancelled);
            Assert.NotNull(outcome.FeedbackContext);
            Assert.True(outcome.FeedbackContext!.AllowNonAdminChanged);
            Assert.True(outcome.FeedbackContext.ReloadResult!.Value.UsbSucceeded);
            Assert.False(outcome.FeedbackContext.ReloadResult!.Value.BluetoothSucceeded);
        }

        [Fact]
        public async Task ReloadAsync_NonAdminCancelledAndFailed_UseRetryReloadAction()
        {
            FakeElevationService elevation = new FakeElevationService
            {
                OnReloadElevated = () => Task.FromResult(ApplyResult.Cancelled())
            };
            SettingsApplyCoordinator coordinator = new SettingsApplyCoordinator(
                new FakeSettingsStore(),
                new FakeDeviceReloader(),
                elevation,
                isAdmin: false);

            SettingsApplyOutcome cancelledOutcome = await coordinator.ReloadAsync(allowNonAdminChanged: false);
            Assert.True(cancelledOutcome.FeedbackContext!.ElevationCancelled);
            Assert.Equal(ApplyRetryAction.RetryReload, cancelledOutcome.FeedbackContext.ElevationRetryAction);

            elevation.OnReloadElevated = () => Task.FromResult(ApplyResult.Failed("Timed out"));
            SettingsApplyOutcome failedOutcome = await coordinator.ReloadAsync(allowNonAdminChanged: false);
            Assert.Equal("Timed out", failedOutcome.FeedbackContext!.ElevationError);
            Assert.Equal(ApplyRetryAction.RetryReload, failedOutcome.FeedbackContext.ElevationRetryAction);
        }

        [Fact]
        public void BuildFeedbackPresentation_OfflineReload_OpensWarningBannerWithRetryReload()
        {
            SettingsApplyContext context = new SettingsApplyContext(
                new DeviceReloadResult(usbSucceeded: false, bluetoothSucceeded: false),
                AllowNonAdminChanged: false,
                RegistryError: null);

            ApplyFeedbackPresentation presentation = SettingsApplyCoordinator.BuildFeedbackPresentation(context, Fallback);

            Assert.Equal(ApplyStatusSeverity.Informational, presentation.Feedback.Severity);
            Assert.Equal("Retry reload", presentation.RetryButtonText);
            Assert.True(presentation.WarningBanner.IsOpen);
            Assert.Contains("no active driver confirmed reload", presentation.WarningBanner.Title);
        }

        [Fact]
        public void BuildFeedbackPresentation_PartialReloadFailure_UsesFeedbackDetailInWarningBanner()
        {
            SettingsApplyContext context = new SettingsApplyContext(
                new DeviceReloadResult(
                    usbSucceeded: true,
                    bluetoothSucceeded: false,
                    usbFailureKind: DeviceIpcFailureKind.None,
                    bluetoothFailureKind: DeviceIpcFailureKind.TimedOut),
                AllowNonAdminChanged: false,
                RegistryError: null);

            ApplyFeedbackPresentation presentation = SettingsApplyCoordinator.BuildFeedbackPresentation(context, Fallback);

            Assert.Equal(ApplyStatusSeverity.Error, presentation.Feedback.Severity);
            Assert.Equal("Retry reload", presentation.RetryButtonText);
            Assert.True(presentation.WarningBanner.IsOpen);
            Assert.Equal(presentation.Feedback.Message, presentation.WarningBanner.Title);
            Assert.Equal(presentation.Feedback.Detail, presentation.WarningBanner.Message);
        }

        [Fact]
        public void BuildFeedbackPresentation_RegistryAndElevationErrors_CloseWarningBanner()
        {
            ApplyFeedbackPresentation regError = SettingsApplyCoordinator.BuildFeedbackPresentation(
                new SettingsApplyContext(null, false, RegistryError: "Access denied"),
                Fallback);
            Assert.False(regError.WarningBanner.IsOpen);
            Assert.Equal("Retry", regError.RetryButtonText);

            ApplyFeedbackPresentation uacCancelled = SettingsApplyCoordinator.BuildFeedbackPresentation(
                new SettingsApplyContext(null, false, null, ElevationCancelled: true, ElevationRetryAction: ApplyRetryAction.None),
                Fallback);
            Assert.False(uacCancelled.WarningBanner.IsOpen);
            Assert.Null(uacCancelled.RetryButtonText);
        }

        [Fact]
        public void TryBuildSettings_ValidatesThresholdsAndThreeFingerDragDelay()
        {
            SettingsFormInput valid = new SettingsFormInput(
                ClickMode.StandardMacOS,
                FeedbackSliderValue: 1,
                SilentClicking: true,
                LiftFingerMode.StopPressure,
                StopPressureRawValue: 42.4,
                StopSizeRawValue: 7,
                IgnoreButtonFinger: true,
                IgnoreNearFingers: false,
                PalmRejection: true,
                InvertMovement: false,
                ThreeFingerDrag: true,
                ThreeFingerDragDelayRawValue: 450,
                AllowNonAdminAccess: true);

            bool ok = SettingsApplyCoordinator.TryBuildSettings(valid, 300, out TrackpadSettings built, out SettingsValidationError err);
            Assert.True(ok);
            Assert.Equal(SettingsValidationError.None, err);
            Assert.Equal(42, built.StopPressure);
            Assert.Equal(-1, built.StopSize);
            Assert.Equal(0x000017, built.FeedbackClick);
            Assert.Equal(0x000014, built.FeedbackRelease);
            Assert.Equal(450, built.ThreeFingerDragReleaseDelayMs);

            Assert.False(SettingsApplyCoordinator.TryBuildSettings(
                valid with { StopPressureRawValue = 300 },
                300,
                out _,
                out SettingsValidationError pressureErr));
            Assert.Equal(SettingsValidationError.PressureInvalid, pressureErr);

            Assert.False(SettingsApplyCoordinator.TryBuildSettings(
                valid with { LiftFingerMode = LiftFingerMode.StopSize, StopSizeRawValue = double.NaN },
                300,
                out _,
                out SettingsValidationError sizeErr));
            Assert.Equal(SettingsValidationError.SizeInvalid, sizeErr);

            Assert.False(SettingsApplyCoordinator.TryBuildSettings(
                valid with { ThreeFingerDragDelayRawValue = 9999 },
                300,
                out _,
                out SettingsValidationError delayErr));
            Assert.Equal(SettingsValidationError.ThreeFingerDragDelayInvalid, delayErr);
        }

        [Theory]
        [InlineData(SettingsValidationError.PressureInvalid, "Pressure must be between 0 and 255.")]
        [InlineData(SettingsValidationError.SizeInvalid, "Touch area size must be between 0 and 255.")]
        [InlineData(SettingsValidationError.ThreeFingerDragDelayInvalid, "Release delay must be between 0 and 5000 ms.")]
        [InlineData(SettingsValidationError.None, "Error")]
        public void FormatValidationError_ReturnsExpectedLocalizedFallback(SettingsValidationError error, string expected)
        {
            Assert.Equal(expected, SettingsApplyCoordinator.FormatValidationError(error, Fallback));
        }
    }
}
