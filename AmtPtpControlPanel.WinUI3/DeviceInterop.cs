using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace AmtPtpControlPanel.WinUI3
{
    public enum DeviceOperationStatus
    {
        Succeeded,
        NotConnected,
        Failed
    }

    public sealed record DeviceOperationResult(
        string Transport,
        DeviceOperationStatus Status,
        uint? Value = null,
        string? ErrorMessage = null,
        int? Win32ErrorCode = null)
    {
        public bool Succeeded => Status == DeviceOperationStatus.Succeeded;
        public bool IsNotConnected => Status == DeviceOperationStatus.NotConnected;
        public bool Failed => Status == DeviceOperationStatus.Failed;
    }

    /// <summary>
    /// Talks to the USB UMDF driver through a named pipe.
    /// </summary>
    public static class UsbDevice
    {
        private const string TransportName = "USB";
        private const string PipeName = "AmtPtpControlPanelUsbUmInterface";
        private const int ConnectTimeoutMs = 250;

        private const byte CmdReloadSettings = 0x00;
        private const byte CmdGetBattery = 0x01;

        private const byte StatusOk = 0x00;
        private const byte StatusFail = 0xFF;
        private const byte StatusUnknown = 0xFE;

        public static Task<DeviceOperationResult> ReloadSettingsAsync(CancellationToken cancellationToken = default)
        {
            return SendAsync(CmdReloadSettings, cancellationToken);
        }

        public static Task<DeviceOperationResult> GetBatteryAsync(CancellationToken cancellationToken = default)
        {
            return SendAsync(CmdGetBattery, cancellationToken);
        }

        private static Task<DeviceOperationResult> SendAsync(byte cmd, CancellationToken cancellationToken)
        {
            return Task.Run(() => SendCore(cmd, cancellationToken), cancellationToken);
        }

        private static DeviceOperationResult SendCore(byte cmd, CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                {
                    pipe.Connect(ConnectTimeoutMs);
                    cancellationToken.ThrowIfCancellationRequested();

                    // Send command byte.
                    pipe.WriteByte(cmd);
                    pipe.Flush();

                    // Read 2-byte response [status][payload].
                    byte[] response = new byte[2];
                    int read = 0;
                    while (read < response.Length)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int n = pipe.Read(response, read, response.Length - read);
                        if (n <= 0)
                            throw new IOException("Pipe closed before full response.");
                        read += n;
                    }

                    return InterpretResponse(cmd, response[0], response[1]);
                }
            }
            catch (TimeoutException)
            {
                return new DeviceOperationResult(
                    TransportName,
                    DeviceOperationStatus.NotConnected,
                    ErrorMessage: "Timed out waiting for driver pipe.");
            }
            catch (FileNotFoundException ex)
            {
                return new DeviceOperationResult(
                    TransportName,
                    DeviceOperationStatus.NotConnected,
                    ErrorMessage: ex.Message);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new DeviceOperationResult(
                    TransportName,
                    DeviceOperationStatus.Failed,
                    ErrorMessage: $"Error: {ex.Message}");
            }
        }

        internal static DeviceOperationResult InterpretResponse(byte cmd, byte status, byte payload)
        {
            switch (status)
            {
                case StatusOk:
                    return new DeviceOperationResult(
                        TransportName,
                        DeviceOperationStatus.Succeeded,
                        Value: cmd == CmdGetBattery ? (uint)payload : null);
                case StatusFail:
                    return new DeviceOperationResult(
                        TransportName,
                        DeviceOperationStatus.Failed,
                        ErrorMessage: "Driver reported failure.");
                case StatusUnknown:
                    return new DeviceOperationResult(
                        TransportName,
                        DeviceOperationStatus.Failed,
                        ErrorMessage: "Driver reported unknown command.");
                default:
                    return new DeviceOperationResult(
                        TransportName,
                        DeviceOperationStatus.Failed,
                        ErrorMessage: $"Unexpected status 0x{status:X2}.");
            }
        }
    }

    /// <summary>
    /// Talks to the Bluetooth driver control device through DeviceIoControl.
    /// </summary>
    public static class BtDevice
    {
        private const string TransportName = "Bluetooth";
        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;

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

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern SafeFileHandle CreateFile(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            IntPtr lpInBuffer,
            uint nInBufferSize,
            IntPtr lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        public static Task<DeviceOperationResult> ReloadSettingsAsync(CancellationToken cancellationToken = default)
        {
            return SendIoctlAsync(IOCTL_RELOAD_SETTINGS, expectData: false, cancellationToken);
        }

        public static Task<DeviceOperationResult> GetBatteryAsync(CancellationToken cancellationToken = default)
        {
            return SendIoctlAsync(IOCTL_GET_BATTERY, expectData: true, cancellationToken);
        }

        public static Task<DeviceOperationResult> SendIoctlAsync(
            uint code,
            bool expectData = false,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(() => ExecuteIoctl(code, expectData, cancellationToken), cancellationToken);
        }

        private static DeviceOperationResult ExecuteIoctl(uint code, bool expectData, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            SafeFileHandle? hDevice = null;
            IntPtr pOutBuffer = IntPtr.Zero;

            try
            {
                hDevice = CreateFile(
                    @"\\.\AmtPtpControlDeviceUm",
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    0,
                    IntPtr.Zero);

                if (hDevice.IsInvalid)
                {
                    int openError = Marshal.GetLastWin32Error();
                    return CreateOpenDeviceFailureResult(openError);
                }

                uint outBufferSize = 0;
                if (expectData)
                {
                    outBufferSize = sizeof(uint);
                    pOutBuffer = Marshal.AllocHGlobal((int)outBufferSize);
                }

                bool success = DeviceIoControl(
                    hDevice,
                    code,
                    IntPtr.Zero,
                    0,
                    pOutBuffer,
                    outBufferSize,
                    out _,
                    IntPtr.Zero);

                if (!success)
                {
                    int ioctlError = Marshal.GetLastWin32Error();
                    return CreateIoctlFailureResult(ioctlError);
                }

                uint? value = expectData ? (uint)Marshal.ReadInt32(pOutBuffer) : null;
                return new DeviceOperationResult(
                    TransportName,
                    DeviceOperationStatus.Succeeded,
                    Value: value);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new DeviceOperationResult(
                    TransportName,
                    DeviceOperationStatus.Failed,
                    ErrorMessage: $"Error: {ex.Message}");
            }
            finally
            {
                if (pOutBuffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(pOutBuffer);

                hDevice?.Dispose();
            }
        }

        internal static DeviceOperationResult CreateOpenDeviceFailureResult(int win32ErrorCode)
        {
            bool notConnected = win32ErrorCode == ErrorFileNotFound || win32ErrorCode == ErrorPathNotFound;
            return new DeviceOperationResult(
                TransportName,
                notConnected ? DeviceOperationStatus.NotConnected : DeviceOperationStatus.Failed,
                ErrorMessage: $"Failed to open device. Error: {win32ErrorCode}",
                Win32ErrorCode: win32ErrorCode);
        }

        internal static DeviceOperationResult CreateIoctlFailureResult(int win32ErrorCode)
        {
            return new DeviceOperationResult(
                TransportName,
                DeviceOperationStatus.Failed,
                ErrorMessage: $"DeviceIoControl failed. Error: {win32ErrorCode}",
                Win32ErrorCode: win32ErrorCode);
        }
    }
}
