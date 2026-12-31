using System;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AmtPtpControlPanel.WinUI3
{
    public enum DeviceReloadStatus
    {
        Succeeded,
        NotConnected,
        Failed
    }

    public readonly struct DeviceReloadResult
    {
        public DeviceReloadStatus Status { get; }
        public string? ErrorMessage { get; }

        public bool Succeeded => Status == DeviceReloadStatus.Succeeded;
        public bool IsAbsent => Status == DeviceReloadStatus.NotConnected;
        public bool IsFailure => Status == DeviceReloadStatus.Failed;

        public DeviceReloadResult(DeviceReloadStatus status, string? errorMessage = null)
        {
            Status = status;
            ErrorMessage = errorMessage;
        }

        public static DeviceReloadResult Ok() => new DeviceReloadResult(DeviceReloadStatus.Succeeded);

        public static DeviceReloadResult Absent() => new DeviceReloadResult(DeviceReloadStatus.NotConnected);

        public static DeviceReloadResult Fail(string errorMessage) =>
            new DeviceReloadResult(DeviceReloadStatus.Failed, errorMessage);
    }

    /// <summary>
    /// Talks to the USB UMDF driver through a named pipe.
    /// </summary>
    public static class UsbDevice
    {
        private const string PipeName = "AmtPtpControlPanelUsbUmInterface";

        private const byte CmdReloadSettings = 0x00;
        private const byte CmdGetBattery = 0x01;

        internal const byte StatusOk = 0x00;
        internal const byte StatusFail = 0xFF;
        internal const byte StatusUnknown = 0xFE;

        public static DeviceReloadResult ReloadSettings()
        {
            return SendCommand(CmdReloadSettings, out _);
        }

        public static bool GetBattery(out uint result)
        {
            DeviceReloadResult r = SendCommand(CmdGetBattery, out uint payload);
            if (r.Succeeded)
            {
                result = payload;
                return true;
            }

            result = 0;
            return false;
        }

        internal static DeviceReloadResult ClassifyConnectException(Exception ex)
        {
            if (ex is TimeoutException || ex is FileNotFoundException)
                return DeviceReloadResult.Absent();

            return DeviceReloadResult.Fail(ex.Message);
        }

        internal static DeviceReloadResult ClassifyResponseStatus(byte status)
        {
            switch (status)
            {
                case StatusOk:
                    return DeviceReloadResult.Ok();
                case StatusFail:
                    return DeviceReloadResult.Fail("Driver reported failure.");
                case StatusUnknown:
                    return DeviceReloadResult.Fail("Driver reported unknown command.");
                default:
                    return DeviceReloadResult.Fail($"Unexpected status 0x{status:X2}.");
            }
        }

        private static DeviceReloadResult SendCommand(byte cmd, out uint payload)
        {
            payload = 0;

            using NamedPipeClientStream pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);

            try
            {
                pipe.Connect(250);
            }
            catch (Exception ex)
            {
                return ClassifyConnectException(ex);
            }

            try
            {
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

                DeviceReloadResult result = ClassifyResponseStatus(response[0]);
                if (result.Succeeded)
                    payload = response[1];

                return result;
            }
            catch (Exception ex)
            {
                return DeviceReloadResult.Fail(ex.Message);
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

        internal const int ERROR_FILE_NOT_FOUND = 2;
        internal const int ERROR_PATH_NOT_FOUND = 3;
        internal const int ERROR_DEV_NOT_EXIST = 55;
        internal const int ERROR_DEVICE_NOT_CONNECTED = 1167;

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

        public static DeviceReloadResult ReloadSettings()
        {
            return ExecuteIoctl(IOCTL_RELOAD_SETTINGS, out _, false);
        }

        public static bool SendIoctl(uint code)
        {
            return ExecuteIoctl(code, out _, false).Succeeded;
        }

        public static bool SendIoctl(uint code, out uint result)
        {
            return ExecuteIoctl(code, out result, true).Succeeded;
        }

        internal static DeviceReloadResult ClassifyOpenError(int win32Error)
        {
            if (win32Error == ERROR_FILE_NOT_FOUND ||
                win32Error == ERROR_PATH_NOT_FOUND ||
                win32Error == ERROR_DEV_NOT_EXIST ||
                win32Error == ERROR_DEVICE_NOT_CONNECTED)
            {
                return DeviceReloadResult.Absent();
            }

            return DeviceReloadResult.Fail(new Win32Exception(win32Error).Message);
        }

        internal static DeviceReloadResult ClassifyIoctlError(int win32Error)
        {
            if (win32Error == ERROR_DEVICE_NOT_CONNECTED)
                return DeviceReloadResult.Absent();

            return DeviceReloadResult.Fail(new Win32Exception(win32Error).Message);
        }

        private static DeviceReloadResult ExecuteIoctl(uint code, out uint result, bool expectData)
        {
            result = 0;

            using SafeFileHandle hDevice = CreateFile(
                @"\\.\AmtPtpControlDeviceUm",
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (hDevice.IsInvalid)
                return ClassifyOpenError(Marshal.GetLastPInvokeError());

            bool success;
            if (expectData)
            {
                success = DeviceIoControl(
                    hDevice,
                    code,
                    IntPtr.Zero,
                    0,
                    out uint outValue,
                    sizeof(uint),
                    out _,
                    IntPtr.Zero);

                if (!success)
                    return ClassifyIoctlError(Marshal.GetLastPInvokeError());

                result = outValue;
                return DeviceReloadResult.Ok();
            }

            success = DeviceIoControl(
                hDevice,
                code,
                IntPtr.Zero,
                0,
                IntPtr.Zero,
                0,
                out _,
                IntPtr.Zero);

            if (!success)
                return ClassifyIoctlError(Marshal.GetLastPInvokeError());

            return DeviceReloadResult.Ok();
        }
    }
}
