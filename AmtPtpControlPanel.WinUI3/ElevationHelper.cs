using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.Shared;

namespace AmtPtpControlPanel.WinUI3
{
    public enum ApplyOutcome
    {
        Succeeded,
        PartialSuccess,
        Cancelled,
        Failed
    }

    public sealed class ApplyResult
    {
        public ApplyOutcome Outcome { get; }
        public bool SettingsSaved { get; }
        public TransportReloadResult Usb { get; }
        public TransportReloadResult Bluetooth { get; }
        public DeviceReloadResult? ReloadResult { get; }
        public string? ErrorMessage { get; }

        public ApplyResult(
            ApplyOutcome outcome,
            bool settingsSaved,
            TransportReloadResult usb,
            TransportReloadResult bluetooth,
            string? errorMessage = null,
            DeviceReloadResult? reloadResult = null)
        {
            Outcome = outcome;
            SettingsSaved = settingsSaved;
            Usb = usb;
            Bluetooth = bluetooth;
            ErrorMessage = errorMessage;
            ReloadResult = reloadResult;
        }

        public string GetFailedTransportsDisplay()
        {
            bool usbFailed = Usb.Status == TransportReloadStatus.Failed;
            bool btFailed = Bluetooth.Status == TransportReloadStatus.Failed;

            if (usbFailed && btFailed)
                return "USB, Bluetooth";
            if (usbFailed)
                return "USB";
            if (btFailed)
                return "Bluetooth";
            return "";
        }

        public static ApplyResult FromReloadResult(DeviceReloadResult reloadResult, bool settingsSaved = true)
        {
            TransportReloadResult usb = TransportReloadResult.FromIpc(
                reloadResult.UsbSucceeded,
                reloadResult.UsbFailureKind);
            TransportReloadResult bluetooth = TransportReloadResult.FromIpc(
                reloadResult.BluetoothSucceeded,
                reloadResult.BluetoothFailureKind);
            bool anyFailed = usb.Status == TransportReloadStatus.Failed
                || bluetooth.Status == TransportReloadStatus.Failed;

            return new ApplyResult(
                anyFailed ? ApplyOutcome.PartialSuccess : ApplyOutcome.Succeeded,
                settingsSaved,
                usb,
                bluetooth,
                null,
                reloadResult);
        }

        public static ApplyResult FromReloadResults(TransportReloadResult usb, TransportReloadResult bluetooth)
        {
            DeviceReloadResult reloadResult = new DeviceReloadResult(
                usb.Status == TransportReloadStatus.Succeeded,
                bluetooth.Status == TransportReloadStatus.Succeeded,
                ToIpcFailureKind(usb),
                ToIpcFailureKind(bluetooth));

            bool anyFailed = usb.Status == TransportReloadStatus.Failed
                || bluetooth.Status == TransportReloadStatus.Failed;

            return new ApplyResult(
                anyFailed ? ApplyOutcome.PartialSuccess : ApplyOutcome.Succeeded,
                settingsSaved: true,
                usb,
                bluetooth,
                null,
                reloadResult);
        }

        private static DeviceIpcFailureKind ToIpcFailureKind(TransportReloadResult result)
        {
            switch (result.Status)
            {
                case TransportReloadStatus.Succeeded:
                    return DeviceIpcFailureKind.None;
                case TransportReloadStatus.NotPresent:
                    return DeviceIpcFailureKind.Disconnected;
                case TransportReloadStatus.Failed:
                    return result.ErrorCode == 1460
                        ? DeviceIpcFailureKind.TimedOut
                        : DeviceIpcFailureKind.DeviceError;
                default:
                    return DeviceIpcFailureKind.Disconnected;
            }
        }

        public static ApplyResult Cancelled() =>
            new ApplyResult(
                ApplyOutcome.Cancelled,
                settingsSaved: false,
                TransportReloadResult.NotAttempted(),
                TransportReloadResult.NotAttempted());

        public static ApplyResult Failed(string? errorMessage = null) =>
            new ApplyResult(
                ApplyOutcome.Failed,
                settingsSaved: false,
                TransportReloadResult.NotAttempted(),
                TransportReloadResult.NotAttempted(),
                errorMessage);
    }

    public enum ElevatedRestartDriverOutcome
    {
        Succeeded = 0,
        NoTargets = 1,
        RequiresReboot = 2,
        RemainsDisabled = 3,
        DisabledStateUnknown = 4,
        PartialFailure = 5,
        AlreadyInProgress = 6,
        TimedOut = 7,
        Cancelled = 8,
        NotElevated = 9,
        Failed = 10
    }

    public sealed class ElevatedRestartDriverResult
    {
        public ElevatedRestartDriverOutcome Outcome { get; }
        public int ExitCode { get; }
        public string? ErrorMessage { get; }

        public ElevatedRestartDriverResult(
            ElevatedRestartDriverOutcome outcome,
            int exitCode = 0,
            string? errorMessage = null)
        {
            Outcome = outcome;
            ExitCode = exitCode;
            ErrorMessage = errorMessage;
        }

        public static ElevatedRestartDriverResult Cancelled() =>
            new ElevatedRestartDriverResult(ElevatedRestartDriverOutcome.Cancelled);

        public static ElevatedRestartDriverResult Failed(string? errorMessage = null, int exitCode = ElevationHelper.ExitCodeRestartFailed) =>
            new ElevatedRestartDriverResult(ElevatedRestartDriverOutcome.Failed, exitCode, errorMessage);
    }

    public static class ElevationHelper
    {
        public const string ApplySettingsFlag = "--apply-settings-data";
        public const string ReloadSettingsFlag = "--reload-settings";
        public const string RestartDriverFlag = "--restart-driver";
        private const int ErrorCancelled = 1223;
        private const int MaxPayloadBytes = 4096;
        private const int MaxEncodedPayloadChars = 6144;

        internal const int ExitCodeInvalidPayload = 1;
        internal const int ExitCodeNotElevated = 2;
        internal const int ExitCodeSaveFailed = 3;
        internal const int ExitCodeTimedOut = 4;
        internal const int ExitCodeSavedMask = 0x100;

        internal const int ExitCodeRestartMask = 0x200;
        internal const int ExitCodeRestartSucceeded = ExitCodeRestartMask | 0x00;
        internal const int ExitCodeRestartNoTargets = ExitCodeRestartMask | 0x01;
        internal const int ExitCodeRestartRequiresReboot = ExitCodeRestartMask | 0x02;
        internal const int ExitCodeRestartRemainsDisabled = ExitCodeRestartMask | 0x03;
        internal const int ExitCodeRestartDisabledStateUnknown = ExitCodeRestartMask | 0x04;
        internal const int ExitCodeRestartPartialFailure = ExitCodeRestartMask | 0x05;
        internal const int ExitCodeRestartAlreadyInProgress = ExitCodeRestartMask | 0x06;
        internal const int ExitCodeRestartFailed = ExitCodeRestartMask | 0x07;

        internal static readonly TimeSpan DefaultElevatedProcessTimeout = TimeSpan.FromSeconds(15);
        internal static readonly TimeSpan DefaultRestartDriverProcessTimeout = TimeSpan.FromSeconds(30);
        internal static readonly TimeSpan DefaultElevatedRestartPnpTimeout = TimeSpan.FromSeconds(15);

        public static bool IsRunningAsAdministrator()
        {
            if (!OperatingSystem.IsWindows())
                return false;

            try
            {
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                WindowsPrincipal principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Checks whether the process was launched in internal elevated apply or reload mode.
        /// Settings are passed inline as a validated URL-safe Base64 CLI payload so elevation
        /// works across standard-user and different-administrator profiles without reading
        /// or deleting any files on disk.
        /// </summary>
        public static bool TryRunElevatedApplyFromArgs(string[] args, out int exitCode)
        {
            return TryRunElevatedApplyFromArgs(
                args,
                out exitCode,
                IsRunningAsAdministrator,
                ApplySettingsInProcess,
                () => DeviceIpcClient.Default.ReloadSettingsAsync().GetAwaiter().GetResult(),
                () => PnpDeviceService.RestartTrackpadDriversAsync(DefaultElevatedRestartPnpTimeout).GetAwaiter().GetResult());
        }

        internal static bool TryRunElevatedApplyFromArgs(
            string[] args,
            out int exitCode,
            Func<bool> isAdministrator,
            Func<TrackpadSettings, ApplyResult> applyFunc,
            Func<DeviceReloadResult> reloadFunc,
            Func<PnpRestartResult> restartFunc)
        {
            exitCode = 0;

            if (TryExtractApplyPayload(args, out string? encodedPayload))
            {
                if (string.IsNullOrWhiteSpace(encodedPayload))
                {
                    exitCode = ExitCodeInvalidPayload;
                    return true;
                }

                exitCode = RunElevatedApply(
                    encodedPayload,
                    isAdministrator,
                    applyFunc);
                return true;
            }

            if (HasReloadFlag(args))
            {
                exitCode = RunElevatedReload(
                    isAdministrator,
                    reloadFunc);
                return true;
            }

            if (HasRestartDriverFlag(args))
            {
                exitCode = RunElevatedRestartDriver(
                    isAdministrator,
                    restartFunc);
                return true;
            }

            return false;
        }

        public static ApplyResult ApplySettingsInProcess(TrackpadSettings settings)
        {
            return ApplySettingsInProcessAsync(settings).GetAwaiter().GetResult();
        }

        public static Task<ApplyResult> ApplySettingsInProcessAsync(
            TrackpadSettings settings,
            CancellationToken cancellationToken = default)
        {
            return ApplySettingsInProcessAsync(
                settings,
                SettingsService.SaveAsync,
                ct => DeviceIpcClient.Default.ReloadSettingsAsync(ct),
                cancellationToken);
        }

        internal static async Task<ApplyResult> ApplySettingsInProcessAsync(
            TrackpadSettings settings,
            Func<TrackpadSettings, CancellationToken, Task> saveActionAsync,
            Func<CancellationToken, Task<DeviceReloadResult>> reloadAsync,
            CancellationToken cancellationToken = default)
        {
            if (!SettingsService.TryValidate(settings, out string? validationError))
                return ApplyResult.Failed(validationError ?? "Invalid trackpad settings.");

            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await saveActionAsync(settings, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ApplyResult.Failed(ex.Message);
            }

            DeviceReloadResult reloadResult = await reloadAsync(cancellationToken).ConfigureAwait(false);
            return ApplyResult.FromReloadResult(reloadResult, settingsSaved: true);
        }

        internal static ApplyResult ApplySettingsInProcess(
            TrackpadSettings settings,
            Action<TrackpadSettings> saveAction,
            Func<TransportReloadResult> reloadUsb,
            Func<TransportReloadResult> reloadBluetooth)
        {
            if (!SettingsService.TryValidate(settings, out string? validationError))
                return ApplyResult.Failed(validationError ?? "Invalid trackpad settings.");

            try
            {
                saveAction(settings);
            }
            catch (Exception ex)
            {
                return ApplyResult.Failed(ex.Message);
            }

            TransportReloadResult usbResult = reloadUsb();
            TransportReloadResult btResult = reloadBluetooth();
            return ApplyResult.FromReloadResults(usbResult, btResult);
        }

        internal static bool TryExtractApplyPayload(string[] args, out string? encodedPayload)
        {
            encodedPayload = null;
            if (args == null || args.Length < 2)
                return false;

            // args[0] is the executable path from Environment.GetCommandLineArgs().
            for (int i = 1; i < args.Length; i++)
            {
                if (string.Equals(args[i], ApplySettingsFlag, StringComparison.OrdinalIgnoreCase))
                {
                    encodedPayload = i + 1 < args.Length ? args[i + 1] : null;
                    return true;
                }
            }

            return false;
        }

        internal static bool HasReloadFlag(string[] args)
        {
            if (args == null || args.Length < 2)
                return false;

            for (int i = 1; i < args.Length; i++)
            {
                if (string.Equals(args[i], ReloadSettingsFlag, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        internal static bool HasRestartDriverFlag(string[] args)
        {
            if (args == null || args.Length < 2)
                return false;

            for (int i = 1; i < args.Length; i++)
            {
                if (string.Equals(args[i], RestartDriverFlag, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        internal static string EncodePayload(TrackpadSettings settings)
        {
            string serialized = SettingsService.Serialize(settings);
            byte[] utf8 = Encoding.UTF8.GetBytes(serialized);
            if (utf8.Length == 0 || utf8.Length > MaxPayloadBytes)
                throw new ArgumentException("Serialized trackpad settings exceed maximum payload size.", nameof(settings));

            return Convert.ToBase64String(utf8)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }

        internal static bool TryDecodePayload(string? encodedPayload, out TrackpadSettings? settings, out string? error)
        {
            settings = null;
            error = null;

            if (string.IsNullOrWhiteSpace(encodedPayload))
            {
                error = "Settings payload is empty.";
                return false;
            }

            if (encodedPayload.Length > MaxEncodedPayloadChars)
            {
                error = "Settings payload exceeds maximum length.";
                return false;
            }

            for (int i = 0; i < encodedPayload.Length; i++)
            {
                char c = encodedPayload[i];
                bool valid = (c >= 'A' && c <= 'Z')
                    || (c >= 'a' && c <= 'z')
                    || (c >= '0' && c <= '9')
                    || c == '-'
                    || c == '_';
                if (!valid)
                {
                    error = "Settings payload contains invalid characters.";
                    return false;
                }
            }

            string base64 = encodedPayload.Replace('-', '+').Replace('_', '/');
            int remainder = base64.Length % 4;
            if (remainder == 1)
            {
                error = "Settings payload has invalid Base64 length.";
                return false;
            }

            if (remainder > 0)
                base64 = base64.PadRight(base64.Length + (4 - remainder), '=');

            byte[] utf8;
            try
            {
                utf8 = Convert.FromBase64String(base64);
            }
            catch (FormatException)
            {
                error = "Settings payload is not valid Base64.";
                return false;
            }

            if (utf8.Length == 0 || utf8.Length > MaxPayloadBytes)
            {
                error = "Decoded settings payload exceeds maximum size.";
                return false;
            }

            string content;
            try
            {
                content = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                    .GetString(utf8);
            }
            catch (DecoderFallbackException)
            {
                error = "Settings payload is not valid UTF-8.";
                return false;
            }

            return SettingsService.TryDeserialize(content, out settings, out error);
        }

        internal static int RunElevatedApply(
            string encodedPayload,
            Func<bool> isAdministrator,
            Func<TrackpadSettings, ApplyResult> applyFunc)
        {
            if (!TryDecodePayload(encodedPayload, out TrackpadSettings? settings, out _) || settings == null)
                return ExitCodeInvalidPayload;

            if (!isAdministrator())
                return ExitCodeNotElevated;

            try
            {
                ApplyResult result = applyFunc(settings);
                return EncodeExitCode(result);
            }
            catch
            {
                return ExitCodeSaveFailed;
            }
        }

        internal static int RunElevatedReload(
            Func<bool> isAdministrator,
            Func<DeviceReloadResult> reloadFunc)
        {
            if (!isAdministrator())
                return ExitCodeNotElevated;

            try
            {
                DeviceReloadResult reloadResult = reloadFunc();
                return EncodeReloadExitCode(reloadResult);
            }
            catch
            {
                return ExitCodeSaveFailed;
            }
        }

        internal static int RunElevatedRestartDriver(
            Func<bool> isAdministrator,
            Func<PnpRestartResult> restartFunc)
        {
            if (!isAdministrator())
                return ExitCodeNotElevated;

            try
            {
                PnpRestartResult restartResult = restartFunc();
                return EncodeRestartDriverExitCode(restartResult);
            }
            catch
            {
                return ExitCodeRestartFailed;
            }
        }

        internal static int EncodeRestartDriverExitCode(PnpRestartResult? result)
        {
            if (result == null)
                return ExitCodeRestartFailed;

            if (result.RequiresElevation)
                return ExitCodeNotElevated;

            if (result.AlreadyInProgress)
                return ExitCodeRestartAlreadyInProgress;

            if (result.MatchedCount == 0)
                return ExitCodeRestartNoTargets;

            if (result.AnyRemainsDisabled)
                return ExitCodeRestartRemainsDisabled;

            if (result.AnyDisabledStateUnknown)
                return ExitCodeRestartDisabledStateUnknown;

            if (result.AnyRequiresReboot)
                return ExitCodeRestartRequiresReboot;

            if (result.TimedOut)
                return ExitCodeTimedOut;

            if (result.AllSucceeded)
                return ExitCodeRestartSucceeded;

            return ExitCodeRestartPartialFailure;
        }

        internal static ElevatedRestartDriverResult DecodeRestartDriverExitCode(int exitCode)
        {
            return exitCode switch
            {
                ExitCodeRestartSucceeded => new ElevatedRestartDriverResult(ElevatedRestartDriverOutcome.Succeeded, exitCode),
                ExitCodeRestartNoTargets => new ElevatedRestartDriverResult(ElevatedRestartDriverOutcome.NoTargets, exitCode),
                ExitCodeRestartRequiresReboot => new ElevatedRestartDriverResult(ElevatedRestartDriverOutcome.RequiresReboot, exitCode),
                ExitCodeRestartRemainsDisabled => new ElevatedRestartDriverResult(ElevatedRestartDriverOutcome.RemainsDisabled, exitCode),
                ExitCodeRestartDisabledStateUnknown => new ElevatedRestartDriverResult(ElevatedRestartDriverOutcome.DisabledStateUnknown, exitCode),
                ExitCodeRestartPartialFailure => new ElevatedRestartDriverResult(ElevatedRestartDriverOutcome.PartialFailure, exitCode),
                ExitCodeRestartAlreadyInProgress => new ElevatedRestartDriverResult(ElevatedRestartDriverOutcome.AlreadyInProgress, exitCode),
                ExitCodeTimedOut => new ElevatedRestartDriverResult(ElevatedRestartDriverOutcome.TimedOut, exitCode, "Timed out waiting for elevated driver restart helper."),
                ExitCodeNotElevated => new ElevatedRestartDriverResult(ElevatedRestartDriverOutcome.NotElevated, exitCode, "Elevated driver restart helper did not receive administrator privileges."),
                ExitCodeRestartFailed => new ElevatedRestartDriverResult(ElevatedRestartDriverOutcome.Failed, exitCode, "Elevated driver restart helper failed."),
                _ => new ElevatedRestartDriverResult(ElevatedRestartDriverOutcome.Failed, exitCode, $"Elevated driver restart failed with exit code {exitCode}.")
            };
        }

        internal static int EncodeReloadExitCode(DeviceReloadResult reloadResult)
        {
            int usbBits = ((int)(reloadResult.UsbSucceeded ? DeviceIpcFailureKind.None : reloadResult.UsbFailureKind)) & 0x03;
            int btBits = ((int)(reloadResult.BluetoothSucceeded ? DeviceIpcFailureKind.None : reloadResult.BluetoothFailureKind)) & 0x03;
            return ExitCodeSavedMask | (usbBits << 2) | btBits;
        }

        internal static int EncodeExitCode(ApplyResult result)
        {
            if (result == null || !result.SettingsSaved)
                return ExitCodeSaveFailed;

            if (result.ReloadResult is DeviceReloadResult reloadResult)
                return EncodeReloadExitCode(reloadResult);

            int usbBits = ((int)TransportStatusToFailureKind(result.Usb)) & 0x03;
            int btBits = ((int)TransportStatusToFailureKind(result.Bluetooth)) & 0x03;
            return ExitCodeSavedMask | (usbBits << 2) | btBits;
        }

        private static DeviceIpcFailureKind TransportStatusToFailureKind(TransportReloadResult result)
        {
            switch (result.Status)
            {
                case TransportReloadStatus.Succeeded:
                    return DeviceIpcFailureKind.None;
                case TransportReloadStatus.NotPresent:
                    return DeviceIpcFailureKind.Disconnected;
                case TransportReloadStatus.Failed:
                    return result.ErrorCode == 1460
                        ? DeviceIpcFailureKind.TimedOut
                        : DeviceIpcFailureKind.DeviceError;
                default:
                    return DeviceIpcFailureKind.Disconnected;
            }
        }

        internal static ApplyResult DecodeExitCode(int exitCode)
        {
            if (exitCode == 0)
            {
                return ApplyResult.FromReloadResult(
                    new DeviceReloadResult(usbSucceeded: true, bluetoothSucceeded: true),
                    settingsSaved: true);
            }

            if ((exitCode & ~0x0F) == ExitCodeSavedMask)
            {
                DeviceIpcFailureKind usbKind = (DeviceIpcFailureKind)((exitCode >> 2) & 0x03);
                DeviceIpcFailureKind btKind = (DeviceIpcFailureKind)(exitCode & 0x03);
                DeviceReloadResult reloadResult = new DeviceReloadResult(
                    usbSucceeded: usbKind == DeviceIpcFailureKind.None,
                    bluetoothSucceeded: btKind == DeviceIpcFailureKind.None,
                    usbFailureKind: usbKind,
                    bluetoothFailureKind: btKind);
                return ApplyResult.FromReloadResult(reloadResult, settingsSaved: true);
            }

            if (exitCode == ExitCodeTimedOut)
                return ApplyResult.Failed("Timed out waiting for elevated apply helper.");

            return ApplyResult.Failed($"Elevated apply failed with exit code {exitCode}.");
        }

        internal static ApplyResult DecodeReloadExitCode(int exitCode)
        {
            ApplyResult decoded = DecodeExitCode(exitCode);
            if (!decoded.SettingsSaved || decoded.ReloadResult == null)
                return decoded;

            return ApplyResult.FromReloadResult(decoded.ReloadResult.Value, settingsSaved: false);
        }

        internal static ApplyFeedback BuildApplyFeedback(
            ApplyResult result,
            bool allowNonAdminChanged,
            Func<string, string, string> localize,
            ApplyRetryAction failureRetryAction = ApplyRetryAction.RetryApply)
        {
            if (result.SettingsSaved && result.ReloadResult is DeviceReloadResult reloadResult)
            {
                return ApplyOutcomeEvaluator.EvaluateReloadOutcome(
                    reloadResult,
                    allowNonAdminChanged,
                    localize);
            }

            if (result.Outcome == ApplyOutcome.Cancelled)
            {
                return ApplyOutcomeEvaluator.EvaluateElevationCancelled(
                    localize,
                    failureRetryAction == ApplyRetryAction.RetryReload
                        ? ApplyRetryAction.RetryReload
                        : ApplyRetryAction.None);
            }

            return ApplyOutcomeEvaluator.EvaluateElevationFailed(
                result.ErrorMessage,
                localize,
                failureRetryAction);
        }

        public static Task<ApplyResult> ApplySettingsElevatedAsync(TrackpadSettings settings)
        {
            string? exePath = ResolveExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath))
                return Task.FromResult(ApplyResult.Failed("Unable to determine executable path."));

            return ApplySettingsElevatedAsync(settings, encodedPayload =>
                RunElevatedProcessAsync(exePath, $"{ApplySettingsFlag} {encodedPayload}"),
                DefaultElevatedProcessTimeout);
        }

        public static Task<ApplyResult> ReloadSettingsElevatedAsync()
        {
            string? exePath = ResolveExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath))
                return Task.FromResult(ApplyResult.Failed("Unable to determine executable path."));

            return ReloadSettingsElevatedAsync(
                () => RunElevatedProcessAsync(exePath, ReloadSettingsFlag),
                DefaultElevatedProcessTimeout);
        }

        public static Task<ElevatedRestartDriverResult> RestartDriverElevatedAsync()
        {
            string? exePath = ResolveExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath))
                return Task.FromResult(ElevatedRestartDriverResult.Failed("Unable to determine executable path."));

            return RestartDriverElevatedAsync(
                () => RunElevatedProcessAsync(exePath, RestartDriverFlag, DefaultRestartDriverProcessTimeout),
                DefaultRestartDriverProcessTimeout);
        }

        internal static Task<ApplyResult> ApplySettingsElevatedAsync(
            TrackpadSettings settings,
            Func<string, Task<int>> runElevatedProcess)
        {
            return ApplySettingsElevatedAsync(settings, runElevatedProcess, DefaultElevatedProcessTimeout);
        }

        internal static async Task<ApplyResult> ApplySettingsElevatedAsync(
            TrackpadSettings settings,
            Func<string, Task<int>> runElevatedProcess,
            TimeSpan processTimeout)
        {
            if (!SettingsService.TryValidate(settings, out string? error))
                return ApplyResult.Failed(error ?? "Invalid trackpad settings.");

            string encodedPayload = EncodePayload(settings);
            try
            {
                Task<int> processTask = runElevatedProcess(encodedPayload);
                int exitCode;
                try
                {
                    exitCode = await processTask.WaitAsync(processTimeout);
                }
                catch (TimeoutException)
                {
                    ObserveFault(processTask);
                    return DecodeExitCode(ExitCodeTimedOut);
                }

                return DecodeExitCode(exitCode);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                return ApplyResult.Cancelled();
            }
            catch (Exception ex)
            {
                return ApplyResult.Failed(ex.Message);
            }
        }

        internal static Task<ApplyResult> ReloadSettingsElevatedAsync(
            Func<Task<int>> runElevatedProcess)
        {
            return ReloadSettingsElevatedAsync(runElevatedProcess, DefaultElevatedProcessTimeout);
        }

        internal static async Task<ApplyResult> ReloadSettingsElevatedAsync(
            Func<Task<int>> runElevatedProcess,
            TimeSpan processTimeout)
        {
            try
            {
                Task<int> processTask = runElevatedProcess();
                int exitCode;
                try
                {
                    exitCode = await processTask.WaitAsync(processTimeout);
                }
                catch (TimeoutException)
                {
                    ObserveFault(processTask);
                    return DecodeReloadExitCode(ExitCodeTimedOut);
                }

                return DecodeReloadExitCode(exitCode);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                return ApplyResult.Cancelled();
            }
            catch (Exception ex)
            {
                return ApplyResult.Failed(ex.Message);
            }
        }

        internal static Task<ElevatedRestartDriverResult> RestartDriverElevatedAsync(
            Func<Task<int>> runElevatedProcess)
        {
            return RestartDriverElevatedAsync(runElevatedProcess, DefaultRestartDriverProcessTimeout);
        }

        internal static async Task<ElevatedRestartDriverResult> RestartDriverElevatedAsync(
            Func<Task<int>> runElevatedProcess,
            TimeSpan processTimeout)
        {
            try
            {
                Task<int> processTask = runElevatedProcess();
                int exitCode;
                try
                {
                    exitCode = await processTask.WaitAsync(processTimeout);
                }
                catch (TimeoutException)
                {
                    ObserveFault(processTask);
                    return DecodeRestartDriverExitCode(ExitCodeTimedOut);
                }

                return DecodeRestartDriverExitCode(exitCode);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                return ElevatedRestartDriverResult.Cancelled();
            }
            catch (Exception ex)
            {
                return ElevatedRestartDriverResult.Failed(ex.Message);
            }
        }

        private static string? ResolveExecutablePath()
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                exePath = Process.GetCurrentProcess().MainModule?.FileName;
            return exePath;
        }

        private static async Task<int> RunElevatedProcessAsync(
            string exePath,
            string arguments,
            TimeSpan? processTimeout = null)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas"
            };

            using Process? process = Process.Start(startInfo);
            if (process == null)
                return ExitCodeSaveFailed;

            using CancellationTokenSource cts = new CancellationTokenSource(processTimeout ?? DefaultElevatedProcessTimeout);
            try
            {
                await process.WaitForExitAsync(cts.Token);
                return process.ExitCode;
            }
            catch (OperationCanceledException)
            {
                return ExitCodeTimedOut;
            }
        }

        private static void ObserveFault(Task task)
        {
            _ = task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
