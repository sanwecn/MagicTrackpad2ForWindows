using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.Shared;

namespace AmtPtpControlPanel.WinUI3
{
    public enum TransportReloadStatus
    {
        NotAttempted = 0,
        Succeeded = 1,
        NotPresent = 2,
        Failed = 3,
    }

    public readonly struct TransportReloadResult
    {
        public TransportReloadStatus Status { get; }
        public int? ErrorCode { get; }
        public string? Detail { get; }

        public TransportReloadResult(TransportReloadStatus status, int? errorCode = null, string? detail = null)
        {
            Status = status;
            ErrorCode = errorCode;
            Detail = detail;
        }

        public static TransportReloadResult NotAttempted() =>
            new TransportReloadResult(TransportReloadStatus.NotAttempted);

        public static TransportReloadResult Succeeded() =>
            new TransportReloadResult(TransportReloadStatus.Succeeded);

        public static TransportReloadResult NotPresent(string? detail = null, int? errorCode = null) =>
            new TransportReloadResult(TransportReloadStatus.NotPresent, errorCode, detail);

        public static TransportReloadResult Failed(string? detail = null, int? errorCode = null) =>
            new TransportReloadResult(TransportReloadStatus.Failed, errorCode, detail);

        internal static TransportReloadResult FromUsbPipeResult(UsbPipeResult result)
        {
            if (result.Success)
                return Succeeded();

            if (result.IsDisconnected)
                return NotPresent(result.ErrorMessage);

            return Failed(result.ErrorMessage);
        }

        internal static TransportReloadResult FromBluetoothIoctlResult(IoctlResult result)
        {
            if (result.Success)
                return Succeeded();

            if (result.IsDisconnected)
                return NotPresent("Bluetooth control device not present.", result.Win32Error);

            string detail = result.TimedOut
                ? "Timed out waiting for Bluetooth driver reload."
                : $"Bluetooth driver reload failed (Win32 error {result.Win32Error}).";
            return Failed(detail, result.Win32Error);
        }

        internal static TransportReloadResult FromDeviceReload(bool succeeded, DeviceIpcFailureKind failureKind, string transportName)
        {
            if (succeeded)
                return Succeeded();

            if (failureKind == DeviceIpcFailureKind.Disconnected)
                return NotPresent($"{transportName} driver not present.");

            string detail = failureKind == DeviceIpcFailureKind.TimedOut
                ? $"Timed out waiting for {transportName} driver reload."
                : $"{transportName} driver reload failed.";
            return Failed(detail);
        }
    }

    public enum ApplyOutcome
    {
        Succeeded,
        PartialSuccess,
        Cancelled,
        Failed,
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

    /// <summary>
    /// Detects process elevation and delegates privileged HKLM writes and driver reloads
    /// to a short-lived elevated worker process via ShellExecute ("runas").
    /// </summary>
    public static partial class ElevationHelper
    {
        public const string ApplySettingsFlag = AppLaunchOptions.ApplySettingsFlag;

        private const uint TOKEN_QUERY = 0x0008;
        private const int TokenElevationClass = 20;
        private const int ERROR_CANCELLED = 1223;
        private const string TempFilePrefix = "AmtPtpControlPanel-";
        private const string TempFileExtension = ".settings";
        private const long MaxPayloadBytes = 4096;

        internal const int ExitCodeInvalidPayload = 1;
        internal const int ExitCodeNotElevated = 2;
        internal const int ExitCodeSaveFailed = 3;
        internal const int ExitCodeSavedMask = 0x100;
        internal static readonly TimeSpan DefaultHelperTimeout = TimeSpan.FromSeconds(15);

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_ELEVATION
        {
            public uint TokenIsElevated;
        }

        [LibraryImport("kernel32.dll")]
        private static partial IntPtr GetCurrentProcess();

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetTokenInformation(
            IntPtr TokenHandle,
            int TokenInformationClass,
            out TOKEN_ELEVATION TokenInformation,
            uint TokenInformationLength,
            out uint ReturnLength);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CloseHandle(IntPtr hObject);

        public static bool IsProcessElevated()
        {
            IntPtr tokenHandle = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out tokenHandle))
                    return false;

                if (!GetTokenInformation(
                    tokenHandle,
                    TokenElevationClass,
                    out TOKEN_ELEVATION elevation,
                    (uint)Marshal.SizeOf<TOKEN_ELEVATION>(),
                    out _))
                {
                    return false;
                }

                return elevation.TokenIsElevated != 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (tokenHandle != IntPtr.Zero)
                    CloseHandle(tokenHandle);
            }
        }

        public static ApplyResult ApplySettingsInProcess(TrackpadSettings settings)
        {
            return ApplySettingsInProcessAsync(settings).GetAwaiter().GetResult();
        }

        public static async Task<ApplyResult> ApplySettingsInProcessAsync(
            TrackpadSettings settings,
            CancellationToken cancellationToken = default)
        {
            if (!SettingsService.TryValidate(settings, out string? validationError))
                return ApplyResult.Failed(validationError ?? "Invalid trackpad settings.");

            try
            {
                await SettingsService.SaveAsync(settings, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ApplyResult.Failed(ex.Message);
            }

            DeviceReloadResult reload = await DeviceIpcClient.Default.ReloadSettingsAsync(cancellationToken).ConfigureAwait(false);
            return ApplyResult.FromReloadResults(
                TransportReloadResult.FromDeviceReload(reload.UsbSucceeded, reload.UsbFailureKind, "USB"),
                TransportReloadResult.FromDeviceReload(reload.BluetoothSucceeded, reload.BluetoothFailureKind, "Bluetooth"));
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

        public static Task<ApplyResult> ApplySettingsElevatedAsync(
            TrackpadSettings settings,
            CancellationToken cancellationToken = default)
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                return Task.FromResult(ApplyResult.Failed("Unable to determine executable path."));

            return ApplySettingsElevatedAsync(settings, async (tempFilePath, ct) =>
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"{ApplySettingsFlag} \"{tempFilePath}\"",
                    UseShellExecute = true,
                    Verb = "runas",
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                };

                using Process? process = Process.Start(psi);
                if (process == null)
                    return ExitCodeSaveFailed;

                return await WaitForProcessExitAsync(process, ct).ConfigureAwait(false);
            }, DefaultHelperTimeout, cancellationToken);
        }

        internal static Task<ApplyResult> ApplySettingsElevatedAsync(
            TrackpadSettings settings,
            Func<string, Task<int>> runElevatedProcess)
        {
            return ApplySettingsElevatedAsync(
                settings,
                (tempFilePath, _) => runElevatedProcess(tempFilePath),
                DefaultHelperTimeout,
                CancellationToken.None);
        }

        internal static async Task<ApplyResult> ApplySettingsElevatedAsync(
            TrackpadSettings settings,
            Func<string, CancellationToken, Task<int>> runElevatedProcess,
            TimeSpan helperTimeout,
            CancellationToken cancellationToken = default)
        {
            if (!SettingsService.TryValidate(settings, out string? validationError))
                return ApplyResult.Failed(validationError ?? "Invalid trackpad settings.");

            cancellationToken.ThrowIfCancellationRequested();

            string tempFilePath = CreateTempPayloadPath();
            try
            {
                await File.WriteAllTextAsync(tempFilePath, SettingsService.Serialize(settings), Encoding.UTF8, cancellationToken).ConfigureAwait(false);

                using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(helperTimeout);
                int exitCode = await runElevatedProcess(tempFilePath, cts.Token).WaitAsync(cts.Token).ConfigureAwait(false);
                return DecodeExitCode(exitCode);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ERROR_CANCELLED)
            {
                return ApplyResult.Cancelled();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return ApplyResult.Failed("Timed out waiting for elevated apply helper.");
            }
            catch (TimeoutException ex)
            {
                return ApplyResult.Failed(ex.Message);
            }
            catch (Exception ex)
            {
                return ApplyResult.Failed(ex.Message);
            }
            finally
            {
                // Cleanup is owned exclusively by the unelevated caller so the elevated
                // worker never deletes or writes caller-selected filesystem paths.
                TryDeleteFile(tempFilePath);
            }
        }

        internal static async Task<int> WaitForProcessExitAsync(Process process, CancellationToken cancellationToken)
        {
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                return process.ExitCode;
            }
            catch (OperationCanceledException)
            {
                TryKillProcess(process);
                throw new TimeoutException("Timed out waiting for elevated apply helper.");
            }
        }

        /// <summary>
        /// Entry point for the short-lived elevated worker invoked with --apply-settings.
        /// Reads a narrowly scoped temporary payload file read-only without deleting or
        /// creating files, validates settings before saving to HKLM, reloads both drivers,
        /// and encodes individual USB and Bluetooth reload results in the exit code.
        /// </summary>
        public static int RunElevatedApplyWorker(string? payloadPath)
        {
            return RunElevatedApply(
                payloadPath,
                IsProcessElevated,
                ApplySettingsInProcess);
        }

        internal static int RunElevatedApply(
            string? payloadPath,
            Func<bool> isElevated,
            Func<TrackpadSettings, ApplyResult> applyFunc,
            Func<string, bool>? isReparsePointOrSymlink = null)
        {
            if (!IsAllowedTempPayloadPath(payloadPath, out string? normalizedPath) || normalizedPath == null)
                return ExitCodeInvalidPayload;

            if (!isElevated())
                return ExitCodeNotElevated;

            string? content = ReadPayloadReadOnly(normalizedPath, isReparsePointOrSymlink);
            if (content == null)
                return ExitCodeInvalidPayload;

            if (!SettingsService.TryDeserialize(content, out TrackpadSettings? settings, out _) || settings == null)
                return ExitCodeInvalidPayload;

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

            return ApplyResult.Failed($"Elevated apply failed with exit code {exitCode}.");
        }

        internal static string CreateTempPayloadPath()
        {
            string fileName = $"{TempFilePrefix}{Guid.NewGuid():N}{TempFileExtension}";
            return Path.Combine(Path.GetTempPath(), fileName);
        }

        internal static bool IsAllowedTempPayloadPath(string? path, out string? normalizedPath)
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

                string? parentDir = Path.GetDirectoryName(fullPath);
                if (parentDir == null)
                    return false;

                if (!parentDir.EndsWith(Path.DirectorySeparatorChar))
                    parentDir += Path.DirectorySeparatorChar;

                if (!string.Equals(parentDir, tempDir, StringComparison.OrdinalIgnoreCase))
                    return false;

                string fileName = Path.GetFileName(fullPath);
                if (!fileName.StartsWith(TempFilePrefix, StringComparison.OrdinalIgnoreCase) ||
                    !fileName.EndsWith(TempFileExtension, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                int guidLength = fileName.Length - TempFilePrefix.Length - TempFileExtension.Length;
                if (guidLength != 32)
                    return false;

                ReadOnlySpan<char> guidPart = fileName.AsSpan(TempFilePrefix.Length, guidLength);
                if (!Guid.TryParseExact(guidPart, "N", out _))
                    return false;

                normalizedPath = fullPath;
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsReparsePointOrSymlink(FileAttributes attributes, string? linkTarget)
        {
            return (attributes & FileAttributes.ReparsePoint) != 0 || linkTarget != null;
        }

        private static string? ReadPayloadReadOnly(string filePath, Func<string, bool>? isReparsePointOrSymlink = null)
        {
            try
            {
                if (!File.Exists(filePath))
                    return null;

                FileInfo info = new FileInfo(filePath);
                if (IsReparsePointOrSymlink(info.Attributes, info.LinkTarget) ||
                    (isReparsePointOrSymlink != null && isReparsePointOrSymlink(filePath)))
                {
                    return null;
                }

                if (info.Length <= 0 || info.Length > MaxPayloadBytes)
                    return null;

                using FileStream stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length <= 0 || stream.Length > MaxPayloadBytes)
                    return null;

                using StreamReader reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return reader.ReadToEnd();
            }
            catch
            {
                return null;
            }
        }

        private static void TryKillProcess(Process process)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best-effort termination for a hung helper process.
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
                // Best-effort cleanup owned by the unelevated caller.
            }
        }
    }
}
