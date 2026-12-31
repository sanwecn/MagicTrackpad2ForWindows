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
    public enum ConnectionState
    {
        Probing,
        Connected,
        Disconnected,
        Error
    }

    public sealed class BatteryProbeResult
    {
        public ConnectionState State { get; init; }
        public string? Transport { get; init; }
        public uint? BatteryLevel { get; init; }
        public string? ErrorDetail { get; init; }
        public DateTime Timestamp { get; init; } = DateTime.Now;
    }

    public sealed class DriverReloadResult
    {
        public bool UsbReloaded { get; init; }
        public bool BluetoothReloaded { get; init; }
        public bool AnyReloaded => UsbReloaded || BluetoothReloaded;
    }

    public static class TrackpadDeviceProbe
    {
        public static Task<BatteryProbeResult> ProbeConnectionAsync(CancellationToken cancellationToken = default)
        {
            return Task.Run(() => ProbeConnection(), cancellationToken);
        }

        public static Task<DriverReloadResult> ReloadDriversAsync(CancellationToken cancellationToken = default)
        {
            return Task.Run(() => new DriverReloadResult
            {
                UsbReloaded = UsbDevice.ReloadSettings(),
                BluetoothReloaded = BtDevice.SendIoctl(BtDevice.IOCTL_RELOAD_SETTINGS)
            }, cancellationToken);
        }

        private static BatteryProbeResult ProbeConnection()
        {
            try
            {
                if (BtDevice.SendIoctl(BtDevice.IOCTL_GET_BATTERY, out uint btLevel, out int btWin32Error))
                {
                    if (btLevel <= 100)
                    {
                        return new BatteryProbeResult
                        {
                            State = ConnectionState.Connected,
                            Transport = "Bluetooth",
                            BatteryLevel = btLevel,
                            Timestamp = DateTime.Now
                        };
                    }

                    return new BatteryProbeResult
                    {
                        State = ConnectionState.Error,
                        Transport = "Bluetooth",
                        ErrorDetail = $"Bluetooth driver returned invalid battery level ({btLevel}%).",
                        Timestamp = DateTime.Now
                    };
                }

                if (UsbDevice.TryGetBattery(out uint usbLevel, out string? usbError, out bool usbIsTransportError))
                {
                    if (usbLevel <= 100)
                    {
                        return new BatteryProbeResult
                        {
                            State = ConnectionState.Connected,
                            Transport = "USB",
                            BatteryLevel = usbLevel,
                            Timestamp = DateTime.Now
                        };
                    }

                    return new BatteryProbeResult
                    {
                        State = ConnectionState.Error,
                        Transport = "USB",
                        ErrorDetail = $"USB driver returned invalid battery level ({usbLevel}%).",
                        Timestamp = DateTime.Now
                    };
                }

                if (usbIsTransportError && !string.IsNullOrEmpty(usbError))
                {
                    return new BatteryProbeResult
                    {
                        State = ConnectionState.Error,
                        ErrorDetail = usbError,
                        Timestamp = DateTime.Now
                    };
                }

                // Win32 ERROR_FILE_NOT_FOUND (2) or ERROR_PATH_NOT_FOUND (3) means the Bluetooth
                // control device is simply not present; other errors (e.g., ERROR_ACCESS_DENIED = 5)
                // indicate an actual error communicating with an existing driver.
                if (btWin32Error != 0 && btWin32Error != 2 && btWin32Error != 3)
                {
                    return new BatteryProbeResult
                    {
                        State = ConnectionState.Error,
                        ErrorDetail = $"Bluetooth driver IOCTL failed (Win32 error {btWin32Error}).",
                        Timestamp = DateTime.Now
                    };
                }

                return new BatteryProbeResult
                {
                    State = ConnectionState.Disconnected,
                    Timestamp = DateTime.Now
                };
            }
            catch (Exception ex)
            {
                return new BatteryProbeResult
                {
                    State = ConnectionState.Error,
                    ErrorDetail = ex.Message,
                    Timestamp = DateTime.Now
                };
            }
        }
    }

    /// <summary>
    /// Talks to the USB UMDF driver through a named pipe.
    /// </summary>
    public static partial class UsbDevice
    {
        private const string PipeName = "AmtPtpControlPanelUsbUmInterface";

        private const byte CmdReloadSettings = 0x00;
        private const byte CmdGetBattery = 0x01;

        private const byte StatusOk = 0x00;
        private const byte StatusFail = 0xFF;
        private const byte StatusUnknown = 0xFE;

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
            return Send(CmdReloadSettings, out _) == null;
        }

        public static Task<bool> ReloadSettingsAsync(CancellationToken cancellationToken = default)
        {
            return Task.Run(ReloadSettings, cancellationToken);
        }

        public static bool GetBattery(out uint result)
        {
            return TryGetBattery(out result, out _, out _);
        }

        public static Task<(bool Success, uint Level, string? Error, bool IsTransportError)> GetBatteryAsync(
            CancellationToken cancellationToken = default)
        {
            return Task.Run(() =>
            {
                bool ok = TryGetBattery(out uint level, out string? error, out bool isTransportError);
                return (ok, level, error, isTransportError);
            }, cancellationToken);
        }

        internal static bool TryGetBattery(out uint result, out string? error, out bool isTransportError)
        {
            object? r = Send(CmdGetBattery, out isTransportError);
            if (r is uint value)
            {
                result = value;
                error = null;
                return true;
            }

            result = 0;
            error = r as string;
            return false;
        }

        private static object? Send(byte cmd, out bool isTransportError)
        {
            isTransportError = false;
            try
            {
                // Identification allows the UMDF server to verify Admin/SYSTEM group membership
                // via ImpersonateNamedPipeClient + CheckTokenMembership while preventing any
                // server from using the client token to access securable objects.
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(
                    ".",
                    PipeName,
                    PipeDirection.InOut,
                    PipeOptions.None,
                    TokenImpersonationLevel.Identification))
                {
                    pipe.Connect(250);

                    if (!IsTrustedPipeServer(pipe.SafePipeHandle))
                    {
                        isTransportError = true;
                        return "Untrusted pipe server.";
                    }

                    // Send command byte.
                    pipe.WriteByte(cmd);
                    pipe.Flush();

                    // Read 2-byte response [status][payload].
                    byte[] response = new byte[2];
                    int read = 0;
                    while (read < response.Length)
                    {
                        int n = pipe.Read(response, read, response.Length - read);
                        if (n <= 0)
                            throw new IOException("Pipe closed before full response.");
                        read += n;
                    }

                    byte status = response[0];
                    byte payload = response[1];

                    switch (status)
                    {
                        case StatusOk:
                            return cmd == CmdGetBattery ? (object)(uint)payload : null;
                        case StatusFail:
                            isTransportError = true;
                            return "USB driver reported failure.";
                        case StatusUnknown:
                            isTransportError = true;
                            return "USB driver reported unknown command.";
                        default:
                            isTransportError = true;
                            return $"USB driver returned unexpected status 0x{status:X2}.";
                    }
                }
            }
            catch (TimeoutException)
            {
                return "Timed out waiting for driver pipe.";
            }
            catch (FileNotFoundException)
            {
                return "Driver pipe not found.";
            }
            catch (UnauthorizedAccessException ex)
            {
                isTransportError = true;
                return $"Access denied to USB driver pipe: {ex.Message}";
            }
            catch (IOException ex)
            {
                isTransportError = true;
                return $"USB driver pipe I/O error: {ex.Message}";
            }
            catch (Exception ex)
            {
                isTransportError = true;
                return $"USB driver error: {ex.Message}";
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

        public static bool SendIoctl(uint code)
        {
            return ExecuteIoctl(code, out _, false, out _);
        }

        public static bool SendIoctl(uint code, out uint result)
        {
            return ExecuteIoctl(code, out result, true, out _);
        }

        internal static bool SendIoctl(uint code, out uint result, out int win32Error)
        {
            return ExecuteIoctl(code, out result, true, out win32Error);
        }

        public static Task<bool> SendIoctlAsync(uint code, CancellationToken cancellationToken = default)
        {
            return Task.Run(() => SendIoctl(code), cancellationToken);
        }

        public static Task<(bool Success, uint Result, int Win32Error)> SendIoctlWithResultAsync(
            uint code,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(() =>
            {
                bool ok = ExecuteIoctl(code, out uint result, true, out int error);
                return (ok, result, error);
            }, cancellationToken);
        }

        private static bool ExecuteIoctl(uint code, out uint result, bool expectData, out int win32Error)
        {
            result = 0;
            win32Error = 0;

            using SafeFileHandle hDevice = CreateFile(
                @"\\.\AmtPtpControlDeviceUm",
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (hDevice.IsInvalid)
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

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
                else
                    win32Error = Marshal.GetLastWin32Error();

                return success;
            }

            bool ioctlOk = DeviceIoControl(
                hDevice,
                code,
                IntPtr.Zero,
                0,
                IntPtr.Zero,
                0,
                out _,
                IntPtr.Zero);

            if (!ioctlOk)
                win32Error = Marshal.GetLastWin32Error();

            return ioctlOk;
        }
    }
}
