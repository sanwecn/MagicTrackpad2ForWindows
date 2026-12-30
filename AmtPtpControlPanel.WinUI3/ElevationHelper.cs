using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Threading.Tasks;

namespace AmtPtpControlPanel.WinUI3
{
    public enum ElevatedApplyStatus
    {
        Succeeded,
        Cancelled,
        Failed
    }

    public static class ElevationHelper
    {
        public const string ApplySettingsFlag = "--apply-settings";
        private const int ErrorCancelled = 1223;
        private const string TempFilePrefix = "AmtPtpControlPanel-";
        private const string TempFileExtension = ".settings";
        private const long MaxPayloadBytes = 4096;

        public static bool IsRunningAsAdministrator()
        {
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
        /// the settings, writes both HKLM keys, reloads both drivers, and sets exitCode.
        /// </summary>
        public static bool TryRunElevatedApplyFromArgs(string[] args, out int exitCode)
        {
            exitCode = 0;

            if (!TryExtractApplyPayloadPath(args, out string? payloadPath))
                return false;

            if (string.IsNullOrWhiteSpace(payloadPath))
            {
                exitCode = 1;
                return true;
            }

            exitCode = RunElevatedApply(
                payloadPath,
                IsRunningAsAdministrator,
                settings =>
                {
                    SettingsService.Save(settings);
                    UsbDevice.ReloadSettings();
                    BtDevice.SendIoctl(BtDevice.IOCTL_RELOAD_SETTINGS);
                });

            return true;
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
            Action<TrackpadSettings> applyAction)
        {
            if (!IsAllowedTempPayloadPath(payloadPath, out string? normalizedPath) || normalizedPath == null)
                return 1;

            string? content = ReadAndDeletePayload(normalizedPath);
            if (content == null)
                return 1;

            if (!SettingsService.TryDeserialize(content, out TrackpadSettings? settings, out _) || settings == null)
                return 1;

            if (!isAdministrator())
                return 2;

            try
            {
                applyAction(settings);
                return 0;
            }
            catch
            {
                return 3;
            }
        }

        public static async Task<ElevatedApplyStatus> ApplySettingsElevatedAsync(TrackpadSettings settings)
        {
            if (!SettingsService.TryValidate(settings, out _))
                return ElevatedApplyStatus.Failed;

            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                exePath = Process.GetCurrentProcess().MainModule?.FileName;

            if (string.IsNullOrWhiteSpace(exePath))
                return ElevatedApplyStatus.Failed;

            string tempFilePath = CreateTempPayloadPath();
            try
            {
                File.WriteAllText(tempFilePath, SettingsService.Serialize(settings));

                ProcessStartInfo startInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"{ApplySettingsFlag} \"{tempFilePath}\"",
                    UseShellExecute = true,
                    Verb = "runas"
                };

                using Process? process = Process.Start(startInfo);
                if (process == null)
                    return ElevatedApplyStatus.Failed;

                await process.WaitForExitAsync();
                return process.ExitCode == 0
                    ? ElevatedApplyStatus.Succeeded
                    : ElevatedApplyStatus.Failed;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                return ElevatedApplyStatus.Cancelled;
            }
            catch
            {
                return ElevatedApplyStatus.Failed;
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
