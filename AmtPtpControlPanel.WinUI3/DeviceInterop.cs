using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AmtPtpControlPanel.WinUI3
{
    public enum DeviceTransport
    {
        None = 0,
        Bluetooth = 1,
        Usb = 2
    }

    public enum DeviceQueryStatus
    {
        Ok = 0,
        WarmingUp = 1,
        NotConnected = 2,
        DriverUnavailable = 3,
        AccessDenied = 4,
        Error = 5
    }

    public readonly record struct DeviceQueryResult(
        DeviceQueryStatus Status,
        uint Value = 0,
        int Win32Error = 0,
        string? ErrorMessage = null)
    {
        public bool IsSuccess => Status == DeviceQueryStatus.Ok;
    }

    /// <summary>
    /// Talks to the USB UMDF driver through a named pipe.
    /// </summary>
    public static class UsbDevice
    {
        private const string PipeName = "AmtPtpControlPanelUsbUmInterface";

        private const byte CmdReloadSettings = 0x00;
        private const byte CmdGetBattery = 0x01;

        private const byte StatusOk = 0x00;
        private const byte StatusFail = 0xFF;
        private const byte StatusUnknown = 0xFE;

        public static bool ReloadSettings()
        {
            return ReloadSettingsWithStatus().IsSuccess;
        }

        public static bool GetBattery(out uint result)
        {
            DeviceQueryResult query = GetBatteryWithStatus();
            if (query.IsSuccess)
            {
                result = query.Value;
                return true;
            }

            result = 0;
            return false;
        }

        public static DeviceQueryResult ReloadSettingsWithStatus()
        {
            return SendWithStatus(CmdReloadSettings);
        }

        public static DeviceQueryResult GetBatteryWithStatus()
        {
            return SendWithStatus(CmdGetBattery);
        }

        private static DeviceQueryResult SendWithStatus(byte cmd)
        {
            try
            {
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                {
                    pipe.Connect(250);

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
                            return new DeviceQueryResult(
                                DeviceQueryStatus.Ok,
                                cmd == CmdGetBattery ? (uint)payload : 0);
                        case StatusFail:
                            return new DeviceQueryResult(
                                DeviceQueryStatus.Error,
                                ErrorMessage: "Driver reported failure.");
                        case StatusUnknown:
                            return new DeviceQueryResult(
                                DeviceQueryStatus.Error,
                                ErrorMessage: "Driver reported unknown command.");
                        default:
                            return new DeviceQueryResult(
                                DeviceQueryStatus.Error,
                                ErrorMessage: $"Unexpected status 0x{status:X2}.");
                    }
                }
            }
            catch (TimeoutException)
            {
                return new DeviceQueryResult(
                    DeviceQueryStatus.NotConnected,
                    ErrorMessage: "Timed out waiting for driver pipe.");
            }
            catch (FileNotFoundException ex)
            {
                return new DeviceQueryResult(
                    DeviceQueryStatus.NotConnected,
                    ErrorMessage: ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                return new DeviceQueryResult(
                    DeviceQueryStatus.AccessDenied,
                    ErrorMessage: ex.Message);
            }
            catch (IOException ex)
            {
                return new DeviceQueryResult(
                    DeviceQueryStatus.NotConnected,
                    ErrorMessage: ex.Message);
            }
            catch (Exception ex)
            {
                return new DeviceQueryResult(
                    DeviceQueryStatus.Error,
                    ErrorMessage: ex.Message);
            }
        }
    }

    /// <summary>
    /// Talks to the Bluetooth driver control device through DeviceIoControl.
    /// </summary>
    public static class BtDevice
    {
        private const uint FILE_DEVICE_UNKNOWN = 0x00000022;
        private const uint METHOD_BUFFERED = 0;
        private const uint FILE_ANY_ACCESS = 0;

        internal const int ERROR_FILE_NOT_FOUND = 2;
        internal const int ERROR_PATH_NOT_FOUND = 3;
        internal const int ERROR_ACCESS_DENIED = 5;
        internal const int ERROR_NOT_READY = 21;
        internal const int ERROR_BAD_COMMAND = 22;
        internal const int ERROR_DEVICE_NOT_CONNECTED = 1167;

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

        public static bool SendIoctl(uint code)
        {
            return SendIoctlWithStatus(code, expectData: false).IsSuccess;
        }

        public static bool SendIoctl(uint code, out uint result)
        {
            DeviceQueryResult query = SendIoctlWithStatus(code, expectData: true);
            if (query.IsSuccess)
            {
                result = query.Value;
                return true;
            }

            result = 0;
            return false;
        }

        public static DeviceQueryResult ReloadSettingsWithStatus()
        {
            return SendIoctlWithStatus(IOCTL_RELOAD_SETTINGS, expectData: false);
        }

        public static DeviceQueryResult GetBatteryWithStatus()
        {
            return SendIoctlWithStatus(IOCTL_GET_BATTERY, expectData: true);
        }

        public static DeviceQueryResult SendIoctlWithStatus(uint code, bool expectData = false)
        {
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
                    return new DeviceQueryResult(
                        MapWin32Error(openError, fromCreateFile: true),
                        Win32Error: openError);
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
                    return new DeviceQueryResult(
                        MapWin32Error(ioctlError, fromCreateFile: false),
                        Win32Error: ioctlError);
                }

                uint value = expectData ? (uint)Marshal.ReadInt32(pOutBuffer) : 0;
                return new DeviceQueryResult(DeviceQueryStatus.Ok, Value: value);
            }
            catch (Exception ex)
            {
                return new DeviceQueryResult(DeviceQueryStatus.Error, ErrorMessage: ex.Message);
            }
            finally
            {
                if (pOutBuffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(pOutBuffer);

                hDevice?.Dispose();
            }
        }

        public static DeviceQueryStatus MapWin32Error(int win32Error, bool fromCreateFile)
        {
            switch (win32Error)
            {
                case ERROR_NOT_READY:
                    return DeviceQueryStatus.WarmingUp;
                case ERROR_DEVICE_NOT_CONNECTED:
                case ERROR_BAD_COMMAND:
                    return DeviceQueryStatus.NotConnected;
                case ERROR_FILE_NOT_FOUND:
                case ERROR_PATH_NOT_FOUND:
                    return fromCreateFile
                        ? DeviceQueryStatus.DriverUnavailable
                        : DeviceQueryStatus.NotConnected;
                case ERROR_ACCESS_DENIED:
                    return DeviceQueryStatus.AccessDenied;
                default:
                    return DeviceQueryStatus.Error;
            }
        }
    }
}
