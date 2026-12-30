using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;

namespace AmtPtpControlPanel.WinUI3
{
    public enum ElevatedOperationStatus
    {
        Success,
        Cancelled,
        Failed,
    }

    public readonly struct ElevatedOperationResult
    {
        public ElevatedOperationStatus Status { get; init; }
        public string? ErrorMessage { get; init; }

        public static ElevatedOperationResult Ok() => new ElevatedOperationResult
        {
            Status = ElevatedOperationStatus.Success,
        };

        public static ElevatedOperationResult Cancelled() => new ElevatedOperationResult
        {
            Status = ElevatedOperationStatus.Cancelled,
        };

        public static ElevatedOperationResult Failed(string message) => new ElevatedOperationResult
        {
            Status = ElevatedOperationStatus.Failed,
            ErrorMessage = message,
        };
    }

    /// <summary>
    /// Detects process elevation and delegates privileged HKLM writes and driver reloads
    /// to a short-lived elevated worker process via ShellExecute ("runas").
    /// </summary>
    public static class ElevationHelper
    {
        private const uint TOKEN_QUERY = 0x0008;
        private const int TokenElevationClass = 20;
        private const int ERROR_CANCELLED = 1223;

        private static readonly JsonSerializerOptions SerializerOptions = new JsonSerializerOptions
        {
            IncludeFields = true,
        };

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_ELEVATION
        {
            public uint TokenIsElevated;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(
            IntPtr TokenHandle,
            int TokenInformationClass,
            out TOKEN_ELEVATION TokenInformation,
            uint TokenInformationLength,
            out uint ReturnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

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

        public static async Task<ElevatedOperationResult> ApplySettingsElevatedAsync(TrackpadSettings settings)
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                return ElevatedOperationResult.Failed("Unable to determine executable path.");

            string tempPath = Path.Combine(Path.GetTempPath(), $"AmtPtpSettings_{Guid.NewGuid():N}.json");
            string errorPath = tempPath + ".err";

            try
            {
                string json = JsonSerializer.Serialize(settings, SerializerOptions);
                await File.WriteAllTextAsync(tempPath, json);

                return await RunElevatedWorkerAsync(exePath, $"--elevated-apply \"{tempPath}\"", errorPath);
            }
            catch (Exception ex)
            {
                return ElevatedOperationResult.Failed(ex.Message);
            }
            finally
            {
                TryDeleteFile(tempPath);
                TryDeleteFile(errorPath);
            }
        }

        public static async Task<ElevatedOperationResult> SyncMissingValuesElevatedAsync()
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                return ElevatedOperationResult.Failed("Unable to determine executable path.");

            return await RunElevatedWorkerAsync(exePath, "--elevated-sync", null);
        }

        private static async Task<ElevatedOperationResult> RunElevatedWorkerAsync(
            string exePath,
            string arguments,
            string? errorPath)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = arguments,
                    UseShellExecute = true,
                    Verb = "runas",
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                };

                using Process? process = Process.Start(psi);
                if (process == null)
                    return ElevatedOperationResult.Failed("Failed to start elevated helper process.");

                await process.WaitForExitAsync();

                if (process.ExitCode == 0)
                    return ElevatedOperationResult.Ok();

                string errorMessage = $"Elevated helper exited with code {process.ExitCode}.";
                if (!string.IsNullOrEmpty(errorPath) && File.Exists(errorPath))
                {
                    try
                    {
                        string details = (await File.ReadAllTextAsync(errorPath)).Trim();
                        if (!string.IsNullOrEmpty(details))
                            errorMessage = details;
                    }
                    catch
                    {
                    }
                }

                return ElevatedOperationResult.Failed(errorMessage);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ERROR_CANCELLED)
            {
                return ElevatedOperationResult.Cancelled();
            }
            catch (Exception ex)
            {
                return ElevatedOperationResult.Failed(ex.Message);
            }
        }

        /// <summary>
        /// Entry point for the short-lived elevated worker invoked with --elevated-apply.
        /// Writes both HKLM driver keys, syncs any missing values, and reloads both drivers.
        /// </summary>
        public static int RunElevatedApplyWorker(string? payloadPath)
        {
            if (string.IsNullOrWhiteSpace(payloadPath) || !File.Exists(payloadPath))
                return 2;

            string errorPath = payloadPath + ".err";
            try
            {
                string json = File.ReadAllText(payloadPath);
                TrackpadSettings? settings = JsonSerializer.Deserialize<TrackpadSettings>(json, SerializerOptions);
                if (settings == null)
                {
                    File.WriteAllText(errorPath, "Invalid settings payload.");
                    return 3;
                }

                SettingsService.Save(settings);
                SettingsService.SyncMissingValues();
                UsbDevice.ReloadSettings();
                BtDevice.SendIoctl(BtDevice.IOCTL_RELOAD_SETTINGS);
                return 0;
            }
            catch (Exception ex)
            {
                try
                {
                    File.WriteAllText(errorPath, ex.Message);
                }
                catch
                {
                }
                return 1;
            }
            finally
            {
                TryDeleteFile(payloadPath);
            }
        }

        /// <summary>
        /// Entry point for the short-lived elevated worker invoked with --elevated-sync.
        /// </summary>
        public static int RunElevatedSyncWorker()
        {
            try
            {
                if (SettingsService.SyncMissingValues())
                {
                    UsbDevice.ReloadSettings();
                    BtDevice.SendIoctl(BtDevice.IOCTL_RELOAD_SETTINGS);
                }
                return 0;
            }
            catch
            {
                return 1;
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
            }
        }
    }
}
