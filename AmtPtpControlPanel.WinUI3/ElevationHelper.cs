using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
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
        public string? ErrorMessage { get; }

        public ApplyResult(
            ApplyOutcome outcome,
            bool settingsSaved,
            TransportReloadResult usb,
            TransportReloadResult bluetooth,
            string? errorMessage = null)
        {
            Outcome = outcome;
            SettingsSaved = settingsSaved;
            Usb = usb;
            Bluetooth = bluetooth;
            ErrorMessage = errorMessage;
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

        public static ApplyResult FromReloadResults(TransportReloadResult usb, TransportReloadResult bluetooth)
        {
            bool anyFailed = usb.Status == TransportReloadStatus.Failed
                || bluetooth.Status == TransportReloadStatus.Failed;

            return new ApplyResult(
                anyFailed ? ApplyOutcome.PartialSuccess : ApplyOutcome.Succeeded,
                settingsSaved: true,
                usb,
                bluetooth);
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

    internal enum ApplyNoticeKind
    {
        None,
        Informational,
        Warning,
        Error
    }

    internal readonly struct ApplyFeedback
    {
        public ApplyNoticeKind NoticeKind { get; }
        public string? LocalizationKey { get; }
        public string? FallbackTemplate { get; }
        public string? FormatArg { get; }
        public bool ShouldUpdateLiveViewStopWarning { get; }

        public ApplyFeedback(
            ApplyNoticeKind noticeKind,
            string? localizationKey,
            string? fallbackTemplate,
            string? formatArg,
            bool shouldUpdateLiveViewStopWarning)
        {
            NoticeKind = noticeKind;
            LocalizationKey = localizationKey;
            FallbackTemplate = fallbackTemplate;
            FormatArg = formatArg;
            ShouldUpdateLiveViewStopWarning = shouldUpdateLiveViewStopWarning;
        }

        public string FormatMessage(Func<string, string, string> localize)
        {
            if (LocalizationKey == null || FallbackTemplate == null)
                return "";

            string template = localize(LocalizationKey, FallbackTemplate);
            return FormatArg != null ? string.Format(template, FormatArg) : template;
        }
    }

    public static class ElevationHelper
    {
        public const string ApplySettingsFlag = "--apply-settings";
        private const int ErrorCancelled = 1223;
        private const string TempFilePrefix = "AmtPtpControlPanel-";
        private const string TempFileExtension = ".settings";
        private const long MaxPayloadBytes = 4096;

        internal const int ExitCodeInvalidPayload = 1;
        internal const int ExitCodeNotElevated = 2;
        internal const int ExitCodeSaveFailed = 3;
        internal const int ExitCodeTimedOut = 4;
        internal const int ExitCodeSavedMask = 0x100;

        internal static readonly TimeSpan DefaultElevatedProcessTimeout = TimeSpan.FromSeconds(15);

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
        /// Checks whether the process was launched in internal elevated apply mode.
        /// If so, reads and immediately deletes the temporary settings file, validates
        /// the settings, writes both HKLM keys, reloads both drivers, and sets exitCode
        /// with structured per-transport reload results.
        /// </summary>
        public static bool TryRunElevatedApplyFromArgs(string[] args, out int exitCode)
        {
            exitCode = 0;

            if (!TryExtractApplyPayloadPath(args, out string? payloadPath))
                return false;

            if (string.IsNullOrWhiteSpace(payloadPath))
            {
                exitCode = ExitCodeInvalidPayload;
                return true;
            }

            exitCode = RunElevatedApply(
                payloadPath,
                IsRunningAsAdministrator,
                ApplySettingsInProcess);

            return true;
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
            TransportReloadResult usbResult = TransportReloadResult.FromIpc(
                reloadResult.UsbSucceeded,
                reloadResult.UsbFailureKind);
            TransportReloadResult btResult = TransportReloadResult.FromIpc(
                reloadResult.BluetoothSucceeded,
                reloadResult.BluetoothFailureKind);
            return ApplyResult.FromReloadResults(usbResult, btResult);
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

        internal static bool TryExtractApplyPayloadPath(string[] args, out string? payloadPath)
        {
            payloadPath = null;
            if (args == null || args.Length < 2)
                return false;

            // args[0] is the executable path from Environment.GetCommandLineArgs().
            for (int i = 1; i < args.Length; i++)
            {
                if (string.Equals(args[i], ApplySettingsFlag, StringComparison.OrdinalIgnoreCase))
                {
                    payloadPath = i + 1 < args.Length ? args[i + 1] : null;
                    return true;
                }
            }

            return false;
        }

        internal static int RunElevatedApply(
            string payloadPath,
            Func<bool> isAdministrator,
            Func<TrackpadSettings, ApplyResult> applyFunc)
        {
            if (!IsAllowedTempPayloadPath(payloadPath, out string? normalizedPath) || normalizedPath == null)
                return ExitCodeInvalidPayload;

            string? content = ReadAndDeletePayload(normalizedPath);
            if (content == null)
                return ExitCodeInvalidPayload;

            if (!SettingsService.TryDeserialize(content, out TrackpadSettings? settings, out _) || settings == null)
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

        internal static int EncodeExitCode(ApplyResult result)
        {
            if (result == null || !result.SettingsSaved)
                return ExitCodeSaveFailed;

            int usbBits = ((int)result.Usb.Status) & 0x03;
            int btBits = ((int)result.Bluetooth.Status) & 0x03;
            return ExitCodeSavedMask | (usbBits << 2) | btBits;
        }

        internal static ApplyResult DecodeExitCode(int exitCode)
        {
            if (exitCode == 0)
            {
                return ApplyResult.FromReloadResults(
                    TransportReloadResult.Succeeded(),
                    TransportReloadResult.Succeeded());
            }

            if ((exitCode & ~0x0F) == ExitCodeSavedMask)
            {
                TransportReloadStatus usbStatus = (TransportReloadStatus)((exitCode >> 2) & 0x03);
                TransportReloadStatus btStatus = (TransportReloadStatus)(exitCode & 0x03);

                if (usbStatus != TransportReloadStatus.NotAttempted &&
                    btStatus != TransportReloadStatus.NotAttempted)
                {
                    return ApplyResult.FromReloadResults(
                        new TransportReloadResult(usbStatus),
                        new TransportReloadResult(btStatus));
                }
            }

            if (exitCode == ExitCodeTimedOut)
                return ApplyResult.Failed("Timed out waiting for elevated apply helper.");

            return ApplyResult.Failed($"Elevated apply failed with exit code {exitCode}.");
        }

        internal static ApplyFeedback BuildApplyFeedback(ApplyResult result)
        {
            switch (result.Outcome)
            {
                case ApplyOutcome.Succeeded:
                    return new ApplyFeedback(
                        ApplyNoticeKind.None,
                        null,
                        null,
                        null,
                        shouldUpdateLiveViewStopWarning: true);

                case ApplyOutcome.PartialSuccess:
                    return new ApplyFeedback(
                        ApplyNoticeKind.Warning,
                        "Elevation.ApplyPartialReloadFailed",
                        "Settings were saved, but live reload failed for {0}. Reconnect your trackpad or restart to apply them.",
                        result.GetFailedTransportsDisplay(),
                        shouldUpdateLiveViewStopWarning: true);

                case ApplyOutcome.Cancelled:
                    return new ApplyFeedback(
                        ApplyNoticeKind.Informational,
                        "Elevation.ApplyCancelled",
                        "Administrator approval was canceled. Your changes were not applied.",
                        null,
                        shouldUpdateLiveViewStopWarning: false);

                default:
                    return new ApplyFeedback(
                        ApplyNoticeKind.Error,
                        "Elevation.ApplyFailed",
                        "Failed to apply driver settings with administrator privileges.",
                        null,
                        shouldUpdateLiveViewStopWarning: false);
            }
        }

        public static Task<ApplyResult> ApplySettingsElevatedAsync(TrackpadSettings settings)
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                exePath = Process.GetCurrentProcess().MainModule?.FileName;

            if (string.IsNullOrWhiteSpace(exePath))
                return Task.FromResult(ApplyResult.Failed("Unable to determine executable path."));

            return ApplySettingsElevatedAsync(settings, async tempFilePath =>
            {
                ProcessStartInfo startInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"{ApplySettingsFlag} \"{tempFilePath}\"",
                    UseShellExecute = true,
                    Verb = "runas"
                };

                using Process? process = Process.Start(startInfo);
                if (process == null)
                    return ExitCodeSaveFailed;

                using CancellationTokenSource cts = new CancellationTokenSource(DefaultElevatedProcessTimeout);
                try
                {
                    await process.WaitForExitAsync(cts.Token);
                    return process.ExitCode;
                }
                catch (OperationCanceledException)
                {
                    return ExitCodeTimedOut;
                }
            }, DefaultElevatedProcessTimeout);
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

            string tempFilePath = CreateTempPayloadPath();
            try
            {
                File.WriteAllText(tempFilePath, SettingsService.Serialize(settings));

                Task<int> processTask = runElevatedProcess(tempFilePath);
                int exitCode;
                try
                {
                    exitCode = await processTask.WaitAsync(processTimeout);
                }
                catch (TimeoutException)
                {
                    _ = processTask.ContinueWith(
                        static t => _ = t.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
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
            finally
            {
                TryDeleteFile(tempFilePath);
            }
        }

        internal static string CreateTempPayloadPath()
        {
            string fileName = $"{TempFilePrefix}{Guid.NewGuid():N}{TempFileExtension}";
            return Path.Combine(Path.GetTempPath(), fileName);
        }

        internal static bool IsAllowedTempPayloadPath(string path, out string? normalizedPath)
        {
            normalizedPath = null;
            if (string.IsNullOrWhiteSpace(path))
                return false;

            try
            {
                string fullPath = Path.GetFullPath(path);
                string tempDir = Path.GetFullPath(Path.GetTempPath());
                if (!tempDir.EndsWith(Path.DirectorySeparatorChar))
                    tempDir += Path.DirectorySeparatorChar;

                if (!fullPath.StartsWith(tempDir, StringComparison.OrdinalIgnoreCase))
                    return false;

                string fileName = Path.GetFileName(fullPath);
                if (!fileName.StartsWith(TempFilePrefix, StringComparison.OrdinalIgnoreCase) ||
                    !fileName.EndsWith(TempFileExtension, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                // Ensure the file is directly in the temp directory (no nested traversal).
                string? parentDir = Path.GetDirectoryName(fullPath);
                if (parentDir == null)
                    return false;

                if (!parentDir.EndsWith(Path.DirectorySeparatorChar))
                    parentDir += Path.DirectorySeparatorChar;

                if (!string.Equals(parentDir, tempDir, StringComparison.OrdinalIgnoreCase))
                    return false;

                normalizedPath = fullPath;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string? ReadAndDeletePayload(string filePath)
        {
            try
            {
                if (!File.Exists(filePath))
                    return null;

                FileInfo info = new FileInfo(filePath);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                    return null;

                if (info.Length <= 0 || info.Length > MaxPayloadBytes)
                    return null;

                return File.ReadAllText(filePath);
            }
            catch
            {
                return null;
            }
            finally
            {
                TryDeleteFile(filePath);
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}
