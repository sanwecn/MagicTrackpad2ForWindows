using System;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.Shared;

namespace AmtPtpControlPanel.WinUI3
{
    public interface ISettingsStore
    {
        Task SaveAsync(TrackpadSettings settings, CancellationToken cancellationToken = default);
    }

    public interface IDeviceReloader
    {
        Task<DeviceReloadResult> ReloadSettingsAsync(CancellationToken cancellationToken = default);
    }

    public interface IElevationService
    {
        Task<ApplyResult> ApplySettingsElevatedAsync(TrackpadSettings settings);
        Task<ApplyResult> ReloadSettingsElevatedAsync();
    }

    internal sealed class DefaultSettingsStore : ISettingsStore
    {
        public Task SaveAsync(TrackpadSettings settings, CancellationToken cancellationToken = default) =>
            SettingsService.SaveAsync(settings, cancellationToken);
    }

    internal sealed class DefaultDeviceReloader : IDeviceReloader
    {
        public Task<DeviceReloadResult> ReloadSettingsAsync(CancellationToken cancellationToken = default) =>
            DeviceIpcClient.Default.ReloadSettingsAsync(cancellationToken);
    }

    internal sealed class DefaultElevationService : IElevationService
    {
        public Task<ApplyResult> ApplySettingsElevatedAsync(TrackpadSettings settings) =>
            ElevationHelper.ApplySettingsElevatedAsync(settings);

        public Task<ApplyResult> ReloadSettingsElevatedAsync() =>
            ElevationHelper.ReloadSettingsElevatedAsync();
    }

    public sealed record SettingsApplyContext(
        DeviceReloadResult? ReloadResult,
        bool AllowNonAdminChanged,
        string? RegistryError,
        bool ElevationCancelled = false,
        string? ElevationError = null,
        ApplyRetryAction ElevationRetryAction = ApplyRetryAction.None);

    public sealed record SettingsApplyOutcome(
        bool Cancelled,
        bool SettingsSaved,
        TrackpadSettings? SavedSettings,
        SettingsApplyContext? FeedbackContext);

    public sealed record ReloadWarningBanner(
        bool IsOpen,
        string Title,
        string Message);

    public enum SettingsValidationError
    {
        None,
        PressureInvalid,
        SizeInvalid,
        ThreeFingerDragDelayInvalid
    }

    public readonly record struct SettingsFormInput(
        ClickMode ClickMode,
        double FeedbackSliderValue,
        bool SilentClicking,
        LiftFingerMode LiftFingerMode,
        double StopPressureRawValue,
        double StopSizeRawValue,
        bool IgnoreButtonFinger,
        bool IgnoreNearFingers,
        bool PalmRejection,
        bool InvertMovement,
        bool ThreeFingerDrag,
        double ThreeFingerDragDelayRawValue,
        bool AllowNonAdminAccess);

    public sealed record ApplyFeedbackPresentation(
        ApplyFeedback Feedback,
        string? RetryButtonText,
        ReloadWarningBanner WarningBanner);

    /// <summary>
    /// Orchestrates saving and reloading trackpad settings in both administrator
    /// (in-process) and standard-user (UAC-elevated) modes without UI dependencies.
    /// </summary>
    public sealed class SettingsApplyCoordinator
    {
        private readonly ISettingsStore _settingsStore;
        private readonly IDeviceReloader _deviceReloader;
        private readonly IElevationService _elevationService;
        private readonly bool _isAdmin;
        private readonly Action<string>? _logDiagnostic;

        public SettingsApplyCoordinator(
            bool isAdmin,
            Action<string>? logDiagnostic = null)
            : this(
                new DefaultSettingsStore(),
                new DefaultDeviceReloader(),
                new DefaultElevationService(),
                isAdmin,
                logDiagnostic)
        {
        }

        public SettingsApplyCoordinator(
            ISettingsStore settingsStore,
            IDeviceReloader deviceReloader,
            IElevationService elevationService,
            bool isAdmin,
            Action<string>? logDiagnostic = null)
        {
            _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
            _deviceReloader = deviceReloader ?? throw new ArgumentNullException(nameof(deviceReloader));
            _elevationService = elevationService ?? throw new ArgumentNullException(nameof(elevationService));
            _isAdmin = isAdmin;
            _logDiagnostic = logDiagnostic;
        }

        public async Task<SettingsApplyOutcome> ApplyAsync(
            TrackpadSettings settings,
            bool allowNonAdminChanged,
            Action<TrackpadSettings>? onSettingsSaved = null,
            CancellationToken cancellationToken = default)
        {
            if (settings == null)
                throw new ArgumentNullException(nameof(settings));

            if (cancellationToken.IsCancellationRequested)
                return new SettingsApplyOutcome(Cancelled: true, SettingsSaved: false, SavedSettings: null, FeedbackContext: null);

            if (_isAdmin)
                return await ApplyAsAdminAsync(settings, allowNonAdminChanged, onSettingsSaved, cancellationToken);

            return await ApplyElevatedAsync(settings, allowNonAdminChanged, onSettingsSaved, cancellationToken);
        }

        public async Task<SettingsApplyOutcome> ReloadAsync(
            bool allowNonAdminChanged,
            CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
                return new SettingsApplyOutcome(Cancelled: true, SettingsSaved: false, SavedSettings: null, FeedbackContext: null);

            if (_isAdmin)
            {
                try
                {
                    DeviceReloadResult reloadResult = await _deviceReloader.ReloadSettingsAsync(cancellationToken);
                    if (cancellationToken.IsCancellationRequested)
                        return new SettingsApplyOutcome(Cancelled: true, SettingsSaved: false, SavedSettings: null, FeedbackContext: null);

                    return new SettingsApplyOutcome(
                        Cancelled: false,
                        SettingsSaved: false,
                        SavedSettings: null,
                        FeedbackContext: new SettingsApplyContext(reloadResult, allowNonAdminChanged, RegistryError: null));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return new SettingsApplyOutcome(Cancelled: true, SettingsSaved: false, SavedSettings: null, FeedbackContext: null);
                }
            }

            ApplyResult result = await _elevationService.ReloadSettingsElevatedAsync();
            if (cancellationToken.IsCancellationRequested)
                return new SettingsApplyOutcome(Cancelled: true, SettingsSaved: false, SavedSettings: null, FeedbackContext: null);

            if (result.ReloadResult is DeviceReloadResult elevatedReloadResult)
            {
                return new SettingsApplyOutcome(
                    Cancelled: false,
                    SettingsSaved: false,
                    SavedSettings: null,
                    FeedbackContext: new SettingsApplyContext(elevatedReloadResult, allowNonAdminChanged, RegistryError: null));
            }

            if (result.Outcome == ApplyOutcome.Cancelled)
            {
                return new SettingsApplyOutcome(
                    Cancelled: false,
                    SettingsSaved: false,
                    SavedSettings: null,
                    FeedbackContext: new SettingsApplyContext(
                        ReloadResult: null,
                        AllowNonAdminChanged: allowNonAdminChanged,
                        RegistryError: null,
                        ElevationCancelled: true,
                        ElevationRetryAction: ApplyRetryAction.RetryReload));
            }

            _logDiagnostic?.Invoke($"Elevated driver reload failed: {result.ErrorMessage}");
            return new SettingsApplyOutcome(
                Cancelled: false,
                SettingsSaved: false,
                SavedSettings: null,
                FeedbackContext: new SettingsApplyContext(
                    ReloadResult: null,
                    AllowNonAdminChanged: allowNonAdminChanged,
                    RegistryError: null,
                    ElevationError: result.ErrorMessage ?? "",
                    ElevationRetryAction: ApplyRetryAction.RetryReload));
        }

        public static bool DidAllowNonAdminAccessChange(TrackpadSettings? savedSettings, TrackpadSettings current) =>
            savedSettings != null &&
            SettingsUiLogic.ShouldShowReconnectNotice(savedSettings.AllowNonAdminAccess, current.AllowNonAdminAccess);

        public static bool TryBuildSettings(
            SettingsFormInput input,
            int fallbackThreeFingerDragDelayMs,
            out TrackpadSettings settings,
            out SettingsValidationError validationError)
        {
            settings = new TrackpadSettings();
            validationError = SettingsValidationError.None;

            HapticFeedbackWireValues hapticValues = HapticFeedbackCodec.Encode(
                input.ClickMode,
                input.FeedbackSliderValue,
                input.SilentClicking);
            HapticFeedbackCodec.ApplyTo(settings, hapticValues);

            if (input.LiftFingerMode == LiftFingerMode.DoNothing)
            {
                settings.StopPressure = -1;
                settings.StopSize = -1;
            }
            else if (input.LiftFingerMode == LiftFingerMode.StopPressure)
            {
                settings.StopSize = -1;
                if (!TryRoundFiniteInt(input.StopPressureRawValue, out settings.StopPressure) ||
                    !SettingsUiLogic.IsValidThreshold(settings.StopPressure))
                {
                    validationError = SettingsValidationError.PressureInvalid;
                    return false;
                }
            }
            else
            {
                settings.StopPressure = -1;
                if (!TryRoundFiniteInt(input.StopSizeRawValue, out settings.StopSize) ||
                    !SettingsUiLogic.IsValidThreshold(settings.StopSize))
                {
                    validationError = SettingsValidationError.SizeInvalid;
                    return false;
                }
            }

            settings.IgnoreButtonFinger = input.IgnoreButtonFinger ? 1 : 0;
            settings.IgnoreNearFingers = input.IgnoreNearFingers ? 1 : 0;
            settings.PalmRejection = input.PalmRejection ? 1 : 0;
            settings.InvertMovement = input.InvertMovement ? 1 : 0;
            settings.ThreeFingerDrag = input.ThreeFingerDrag ? 1 : 0;

            if (!SettingsUiLogic.TryResolveThreeFingerDragDelay(
                input.ThreeFingerDrag,
                input.ThreeFingerDragDelayRawValue,
                fallbackThreeFingerDragDelayMs,
                out settings.ThreeFingerDragReleaseDelayMs))
            {
                validationError = SettingsValidationError.ThreeFingerDragDelayInvalid;
                return false;
            }

            settings.AllowNonAdminAccess = input.AllowNonAdminAccess ? 1 : 0;
            return true;
        }

        public static string FormatValidationError(
            SettingsValidationError validationError,
            Func<string, string, string> localize)
        {
            if (localize == null)
                throw new ArgumentNullException(nameof(localize));

            return validationError switch
            {
                SettingsValidationError.PressureInvalid =>
                    localize("Message.PressureInvalid", "Pressure must be between 0 and 255."),
                SettingsValidationError.SizeInvalid =>
                    localize("Message.SizeInvalid", "Touch area size must be between 0 and 255."),
                SettingsValidationError.ThreeFingerDragDelayInvalid =>
                    localize("Message.ThreeFingerDragDelayInvalid", "Release delay must be between 0 and 5000 ms."),
                _ => localize("Message.Error", "Error")
            };
        }

        private static bool TryRoundFiniteInt(double rawValue, out int value)
        {
            if (double.IsNaN(rawValue))
            {
                value = 0;
                return false;
            }

            value = (int)Math.Round(rawValue);
            return true;
        }

        public static ApplyFeedbackPresentation BuildFeedbackPresentation(
            SettingsApplyContext context,
            Func<string, string, string> localize)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));
            if (localize == null)
                throw new ArgumentNullException(nameof(localize));

            ApplyFeedback feedback;
            if (context.ElevationCancelled)
            {
                feedback = ApplyOutcomeEvaluator.EvaluateElevationCancelled(localize, context.ElevationRetryAction);
            }
            else if (context.ElevationError != null)
            {
                feedback = ApplyOutcomeEvaluator.EvaluateElevationFailed(
                    context.ElevationError,
                    localize,
                    context.ElevationRetryAction);
            }
            else if (context.RegistryError != null)
            {
                feedback = ApplyOutcomeEvaluator.EvaluateRegistrySaveError(context.RegistryError, localize);
            }
            else
            {
                feedback = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
                    context.ReloadResult!.Value,
                    context.AllowNonAdminChanged,
                    localize);
            }

            string? retryButtonText = feedback.RetryAction switch
            {
                ApplyRetryAction.RetryApply => localize("Status.Retry", "Retry"),
                ApplyRetryAction.RetryReload => localize("Status.RetryReload", "Retry reload"),
                _ => null
            };

            ReloadWarningBanner warningBanner = BuildReloadWarningBanner(context, feedback, localize);
            return new ApplyFeedbackPresentation(feedback, retryButtonText, warningBanner);
        }

        private async Task<SettingsApplyOutcome> ApplyAsAdminAsync(
            TrackpadSettings settings,
            bool allowNonAdminChanged,
            Action<TrackpadSettings>? onSettingsSaved,
            CancellationToken cancellationToken)
        {
            try
            {
                await _settingsStore.SaveAsync(settings, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new SettingsApplyOutcome(Cancelled: true, SettingsSaved: false, SavedSettings: null, FeedbackContext: null);
            }
            catch (Exception ex)
            {
                _logDiagnostic?.Invoke($"Settings registry save failed: {ex}");
                return new SettingsApplyOutcome(
                    Cancelled: false,
                    SettingsSaved: false,
                    SavedSettings: null,
                    FeedbackContext: new SettingsApplyContext(
                        ReloadResult: null,
                        AllowNonAdminChanged: allowNonAdminChanged,
                        RegistryError: ex.Message));
            }

            if (cancellationToken.IsCancellationRequested)
                return new SettingsApplyOutcome(Cancelled: true, SettingsSaved: false, SavedSettings: null, FeedbackContext: null);

            TrackpadSettings savedSnapshot = settings.Clone();
            onSettingsSaved?.Invoke(savedSnapshot);

            try
            {
                DeviceReloadResult reloadResult = await _deviceReloader.ReloadSettingsAsync(cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                    return new SettingsApplyOutcome(Cancelled: true, SettingsSaved: true, SavedSettings: savedSnapshot, FeedbackContext: null);

                return new SettingsApplyOutcome(
                    Cancelled: false,
                    SettingsSaved: true,
                    SavedSettings: savedSnapshot,
                    FeedbackContext: new SettingsApplyContext(reloadResult, allowNonAdminChanged, RegistryError: null));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new SettingsApplyOutcome(Cancelled: true, SettingsSaved: true, SavedSettings: savedSnapshot, FeedbackContext: null);
            }
        }

        private async Task<SettingsApplyOutcome> ApplyElevatedAsync(
            TrackpadSettings settings,
            bool allowNonAdminChanged,
            Action<TrackpadSettings>? onSettingsSaved,
            CancellationToken cancellationToken)
        {
            ApplyResult result = await _elevationService.ApplySettingsElevatedAsync(settings);
            if (cancellationToken.IsCancellationRequested)
                return new SettingsApplyOutcome(Cancelled: true, SettingsSaved: false, SavedSettings: null, FeedbackContext: null);

            if (result.SettingsSaved)
            {
                TrackpadSettings savedSnapshot = settings.Clone();
                onSettingsSaved?.Invoke(savedSnapshot);

                return new SettingsApplyOutcome(
                    Cancelled: false,
                    SettingsSaved: true,
                    SavedSettings: savedSnapshot,
                    FeedbackContext: new SettingsApplyContext(
                        result.ReloadResult ?? new DeviceReloadResult(false, false),
                        allowNonAdminChanged,
                        RegistryError: null));
            }

            if (result.Outcome == ApplyOutcome.Cancelled)
            {
                return new SettingsApplyOutcome(
                    Cancelled: false,
                    SettingsSaved: false,
                    SavedSettings: null,
                    FeedbackContext: new SettingsApplyContext(
                        ReloadResult: null,
                        AllowNonAdminChanged: allowNonAdminChanged,
                        RegistryError: null,
                        ElevationCancelled: true,
                        ElevationRetryAction: ApplyRetryAction.None));
            }

            _logDiagnostic?.Invoke($"Elevated settings apply failed: {result.ErrorMessage}");
            return new SettingsApplyOutcome(
                Cancelled: false,
                SettingsSaved: false,
                SavedSettings: null,
                FeedbackContext: new SettingsApplyContext(
                    ReloadResult: null,
                    AllowNonAdminChanged: allowNonAdminChanged,
                    RegistryError: null,
                    ElevationError: result.ErrorMessage ?? "",
                    ElevationRetryAction: ApplyRetryAction.RetryApply));
        }

        private static ReloadWarningBanner BuildReloadWarningBanner(
            SettingsApplyContext context,
            ApplyFeedback feedback,
            Func<string, string, string> localize)
        {
            if (context.RegistryError != null ||
                context.ElevationError != null ||
                context.ElevationCancelled ||
                context.ReloadResult is not DeviceReloadResult reloadResult)
            {
                return new ReloadWarningBanner(IsOpen: false, Title: "", Message: "");
            }

            if (!TrackpadDeviceProbe.ShouldShowReloadWarning(reloadResult))
                return new ReloadWarningBanner(IsOpen: false, Title: "", Message: "");

            bool anyReloaded = reloadResult.UsbSucceeded || reloadResult.BluetoothSucceeded;
            string title = anyReloaded
                ? feedback.Message
                : localize("Warning.ReloadFailedTitle", "Settings saved, but no active driver confirmed reload");
            string message = anyReloaded && !string.IsNullOrWhiteSpace(feedback.Detail)
                ? feedback.Detail
                : localize(
                    "Warning.ReloadFailedMessage",
                    "Your settings were written to the registry, but neither the USB nor Bluetooth trackpad driver responded. Open Diagnostics and Recovery to inspect or restart the driver.");

            return new ReloadWarningBanner(IsOpen: true, Title: title, Message: message);
        }
    }
}
