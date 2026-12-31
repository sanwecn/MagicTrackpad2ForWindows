using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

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
    }

    /// <summary>
    /// Talks to the USB UMDF driver through a named pipe.
    /// </summary>
    public static partial class UsbDevice
    {
        private const string PipeName = "AmtPtpControlPanelUsbUmInterface";
        private const string BatteryPipeName = "AmtPtpBatteryUsbUmInterface";

        internal const int DefaultConnectTimeoutMs = 250;
        internal const int DefaultIoTimeoutMs = 1500;

        private const byte CmdReloadSettings = 0x00;
        private const byte CmdGetBattery = 0x01;

        private const byte StatusOk = 0x00;
        private const byte StatusFail = 0xFF;
        private const byte StatusUnknown = 0xFE;

        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int ErrorAccessDenied = 5;

        private const uint SE_KERNEL_OBJECT = 6;
        private const uint OWNER_SECURITY_INFORMATION = 0x00000001;
        private const uint ERROR_SUCCESS = 0;

        [LibraryImport("advapi32.dll", SetLastError = false)]
        private static partial uint GetSecurityInfo(
            SafeHandle handle,
            uint ObjectType,
            uint SecurityInfo,
            out IntPtr ppsidOwner,
            IntPtr ppsidGroup,
            IntPtr ppDacl,
            IntPtr ppSacl,
            out IntPtr ppSecurityDescriptor);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        private static partial IntPtr LocalFree(IntPtr hMem);

        private static bool IsTrustedPipeServer(SafePipeHandle pipeHandle)
        {
            if (!OperatingSystem.IsWindows() || pipeHandle == null || pipeHandle.IsInvalid || pipeHandle.IsClosed)
                return false;

            IntPtr pSecurityDescriptor = IntPtr.Zero;
            try
            {
                uint err = GetSecurityInfo(
                    pipeHandle,
                    SE_KERNEL_OBJECT,
                    OWNER_SECURITY_INFORMATION,
                    out IntPtr pSidOwner,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    out pSecurityDescriptor);

                if (err != ERROR_SUCCESS || pSidOwner == IntPtr.Zero)
                    return false;

                SecurityIdentifier ownerSid = new SecurityIdentifier(pSidOwner);
                return ownerSid.IsWellKnown(WellKnownSidType.LocalServiceSid)
                    || ownerSid.IsWellKnown(WellKnownSidType.LocalSystemSid)
                    || ownerSid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
            }
            finally
            {
                if (pSecurityDescriptor != IntPtr.Zero)
                    LocalFree(pSecurityDescriptor);
            }
        }

        public static bool ReloadSettings()
        {
            return ReloadSettingsWithResult().Status == TransportReloadStatus.Succeeded;
        }

        public static TransportReloadResult ReloadSettingsWithResult()
        {
            return ReloadSettingsWithResult(
                PipeName,
                DefaultConnectTimeoutMs,
                DefaultIoTimeoutMs,
                IsTrustedPipeServer);
        }

        internal static TransportReloadResult ReloadSettingsWithResult(
            string pipeName,
            int connectTimeoutMs,
            int ioTimeoutMs,
            Func<SafePipeHandle, bool>? validateServer = null)
        {
            try
            {
                // Identification allows the UMDF server to verify Admin/SYSTEM group membership
                // via ImpersonateNamedPipeClient + CheckTokenMembership while preventing any
                // server from using the client token to access securable objects.
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(
                    ".",
                    pipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous,
                    TokenImpersonationLevel.Identification))
                {
                    try
                    {
                        pipe.Connect(connectTimeoutMs);
                    }
                    catch (Exception ex)
                    {
                        return ClassifyConnectException(ex);
                    }

                    Func<SafePipeHandle, bool> serverValidator = validateServer ?? IsTrustedPipeServer;
                    if (!serverValidator(pipe.SafePipeHandle))
                        return TransportReloadResult.Failed("Untrusted pipe server.");

                    byte[] response = ExchangePipeCommand(pipe, CmdReloadSettings, ioTimeoutMs);
                    return ClassifyReloadResponse(response[0]);
                }
            }
            catch (Exception ex)
            {
                return TransportReloadResult.Failed($"Error: {ex.Message}");
            }
        }

        internal static TransportReloadResult ClassifyConnectException(Exception ex)
        {
            if (ex is TimeoutException)
                return TransportReloadResult.NotPresent("USB driver pipe not present.");

            if (ex is FileNotFoundException)
                return TransportReloadResult.NotPresent("USB driver pipe not present.", ErrorFileNotFound);

            if (ex is UnauthorizedAccessException)
                return TransportReloadResult.Failed("Access denied to USB driver pipe.", ErrorAccessDenied);

            if (ex is IOException ioEx)
            {
                int win32Code = ioEx.HResult & 0xFFFF;
                if (win32Code == ErrorFileNotFound || win32Code == ErrorPathNotFound)
                    return TransportReloadResult.NotPresent("USB driver pipe not present.", win32Code);

                return TransportReloadResult.Failed($"Error connecting to USB driver pipe: {ioEx.Message}", win32Code);
            }

            return TransportReloadResult.Failed($"Error connecting to USB driver pipe: {ex.Message}");
        }

        internal static TransportReloadResult ClassifyReloadResponse(byte status)
        {
            switch (status)
            {
                case StatusOk:
                    return TransportReloadResult.Succeeded();
                case StatusFail:
                    return TransportReloadResult.Failed("Driver reported failure.");
                case StatusUnknown:
                    return TransportReloadResult.Failed("Driver reported unknown command.");
                default:
                    return TransportReloadResult.Failed($"Unexpected status 0x{status:X2}.");
            }
        }

        public static bool GetBattery(out uint result)
        {
            return GetBattery(
                BatteryPipeName,
                PipeName,
                DefaultConnectTimeoutMs,
                DefaultIoTimeoutMs,
                IsTrustedPipeServer,
                out result);
        }

        internal static bool GetBattery(
            string primaryPipeName,
            string fallbackPipeName,
            int connectTimeoutMs,
            int ioTimeoutMs,
            Func<SafePipeHandle, bool>? validateServer,
            out uint result)
        {
            // Prefer the dedicated read-only interactive-user battery pipe so standard
            // users can read battery without elevation or AllowNonAdminAccess. Fall back
            // to the control pipe for compatibility with older driver versions.
            object? r = Send(primaryPipeName, CmdGetBattery, connectTimeoutMs, ioTimeoutMs, validateServer);
            if (r is uint value)
            {
                result = value;
                return true;
            }

            r = Send(fallbackPipeName, CmdGetBattery, connectTimeoutMs, ioTimeoutMs, validateServer);
            if (r is uint fallbackValue)
            {
                result = fallbackValue;
                return true;
            }

            result = 0;
            return false;
        }

        private static object? Send(
            string pipeName,
            byte cmd,
            int connectTimeoutMs,
            int ioTimeoutMs,
            Func<SafePipeHandle, bool>? validateServer)
        {
            try
            {
                // Identification allows the UMDF server to verify Admin/SYSTEM group membership
                // via ImpersonateNamedPipeClient + CheckTokenMembership while preventing any
                // server from using the client token to access securable objects.
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(
                    ".",
                    pipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous,
                    TokenImpersonationLevel.Identification))
                {
                    pipe.Connect(connectTimeoutMs);

                    Func<SafePipeHandle, bool> serverValidator = validateServer ?? IsTrustedPipeServer;
                    if (!serverValidator(pipe.SafePipeHandle))
                        return "Untrusted pipe server.";

                    byte[] response = ExchangePipeCommand(pipe, cmd, ioTimeoutMs);

                    byte status = response[0];
                    byte payload = response[1];

                    switch (status)
                    {
                        case StatusOk:
                            return cmd == CmdGetBattery ? (object)(uint)payload : null;
                        case StatusFail:
                            return "Driver reported failure.";
                        case StatusUnknown:
                            return "Driver reported unknown command.";
                        default:
                            return $"Unexpected status 0x{status:X2}.";
                    }
                }
            }
            catch (TimeoutException)
            {
                return "Timed out waiting for driver pipe.";
            }
            catch (Exception ex)
            {
                return $"Error: {ex.Message}";
            }
        }

        private static byte[] ExchangePipeCommand(NamedPipeClientStream pipe, byte cmd, int ioTimeoutMs)
        {
            return ExchangePipeCommandAsync(pipe, cmd, ioTimeoutMs).GetAwaiter().GetResult();
        }

        private static async Task<byte[]> ExchangePipeCommandAsync(NamedPipeClientStream pipe, byte cmd, int ioTimeoutMs)
        {
            using CancellationTokenSource cts = new CancellationTokenSource(ioTimeoutMs);
            try
            {
                // Send command byte.
                byte[] request = { cmd };
                await pipe.WriteAsync(request.AsMemory(0, 1), cts.Token).ConfigureAwait(false);
                await pipe.FlushAsync(cts.Token).ConfigureAwait(false);

                // Read 2-byte response [status][payload].
                byte[] response = new byte[2];
                int read = 0;
                while (read < response.Length)
                {
                    int n = await pipe.ReadAsync(response.AsMemory(read, response.Length - read), cts.Token).ConfigureAwait(false);
                    if (n <= 0)
                        throw new IOException("Pipe closed before full response.");
                    read += n;
                }

                return response;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out waiting for driver pipe response.");
            }
        }
    }

    /// <summary>
    /// Talks to the Bluetooth driver control device through DeviceIoControl.
    /// </summary>
    public static partial class BtDevice
    {
        private const uint FILE_DEVICE_UNKNOWN = 0x00000022;
        private const uint METHOD_BUFFERED = 0;
        private const uint FILE_ANY_ACCESS = 0;

        private static uint CTL_CODE(uint deviceType, uint function, uint method, uint access)
        {
            return (deviceType << 16) | (access << 14) | (function << 2) | method;
        }

        public static readonly uint IOCTL_RELOAD_SETTINGS =
            CTL_CODE(FILE_DEVICE_UNKNOWN, 0x800, METHOD_BUFFERED, FILE_ANY_ACCESS);

        public static readonly uint IOCTL_GET_BATTERY =
            CTL_CODE(FILE_DEVICE_UNKNOWN, 0x801, METHOD_BUFFERED, FILE_ANY_ACCESS);

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;

        [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial SafeFileHandle CreateFile(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            IntPtr lpInBuffer,
            uint nInBufferSize,
            IntPtr lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        [LibraryImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            IntPtr lpInBuffer,
            uint nInBufferSize,
            out uint lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        private const string ControlDevicePath = @"\\.\AmtPtpControlDeviceUm";
        private const string BatteryDevicePath = @"\\.\AmtPtpBatteryDeviceUm";
        private const int ERROR_FILE_NOT_FOUND = 2;
        private const int ERROR_PATH_NOT_FOUND = 3;
        private const int ERROR_ACCESS_DENIED = 5;

        public static bool SendIoctl(uint code)
        {
            return ExecuteIoctl(ControlDevicePath, GENERIC_READ | GENERIC_WRITE, code, out _, false);
        }

        public static bool SendIoctl(uint code, out uint result)
        {
            if (code == IOCTL_GET_BATTERY)
            {
                // Prefer the read-only interactive-user battery device so standard users can
                // query Bluetooth battery without elevation; fall back to the admin control
                // device for compatibility with older driver versions.
                if (ExecuteIoctl(BatteryDevicePath, GENERIC_READ, code, out result, true))
                    return true;
            }

            return ExecuteIoctl(ControlDevicePath, GENERIC_READ | GENERIC_WRITE, code, out result, true);
        }

        public static TransportReloadResult ReloadSettingsWithResult()
        {
            return SendIoctlWithResult(IOCTL_RELOAD_SETTINGS);
        }

        public static TransportReloadResult SendIoctlWithResult(uint code)
        {
            try
            {
                using SafeFileHandle hDevice = CreateFile(
                    ControlDevicePath,
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    0,
                    IntPtr.Zero);

                if (hDevice.IsInvalid)
                    return ClassifyOpenError(Marshal.GetLastWin32Error());

                bool success = DeviceIoControl(
                    hDevice,
                    code,
                    IntPtr.Zero,
                    0,
                    IntPtr.Zero,
                    0,
                    out _,
                    IntPtr.Zero);

                if (success)
                    return TransportReloadResult.Succeeded();

                return ClassifyIoctlError(Marshal.GetLastWin32Error());
            }
            catch (Exception ex)
            {
                return TransportReloadResult.Failed($"Bluetooth IOCTL failed: {ex.Message}");
            }
        }

        internal static TransportReloadResult ClassifyOpenError(int win32Error)
        {
            if (win32Error == ERROR_FILE_NOT_FOUND || win32Error == ERROR_PATH_NOT_FOUND)
                return TransportReloadResult.NotPresent("Bluetooth control device not present.", win32Error);

            if (win32Error == ERROR_ACCESS_DENIED)
                return TransportReloadResult.Failed("Access denied to Bluetooth control device.", win32Error);

            return TransportReloadResult.Failed($"Failed to open Bluetooth control device (Win32 error {win32Error}).", win32Error);
        }

        internal static TransportReloadResult ClassifyIoctlError(int win32Error)
        {
            return TransportReloadResult.Failed($"Bluetooth driver rejected command (Win32 error {win32Error}).", win32Error);
        }

        private static bool ExecuteIoctl(string devicePath, uint desiredAccess, uint code, out uint result, bool expectData)
        {
            result = 0;

            using SafeFileHandle hDevice = CreateFile(
                devicePath,
                desiredAccess,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (hDevice.IsInvalid)
                return false;

            if (expectData)
            {
                bool success = DeviceIoControl(
                    hDevice,
                    code,
                    IntPtr.Zero,
                    0,
                    out uint outValue,
                    sizeof(uint),
                    out _,
                    IntPtr.Zero);

                if (success)
                    result = outValue;

                return success;
            }

            return DeviceIoControl(
                hDevice,
                code,
                IntPtr.Zero,
                0,
                IntPtr.Zero,
                0,
                out _,
                IntPtr.Zero);
        }
    }
}
