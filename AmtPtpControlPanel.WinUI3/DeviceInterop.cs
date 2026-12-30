using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AmtPtpControlPanel.WinUI3
{
    /// <summary>
    /// Talks to the USB UMDF driver through a named pipe.
    /// </summary>
    public static class UsbDevice
    {
        private const string PipeName = "AmtPtpControlPanelUsbUmInterface";

        private const byte CmdReloadSettings = 0x00;
        private const byte CmdGetBattery = 0x01;
        private const byte CmdActuate = 0x02;

        private const byte StatusOk = 0x00;
        private const byte StatusFail = 0xFF;
        private const byte StatusUnknown = 0xFE;

        public static bool ReloadSettings()
        {
            return ReloadSettings(out _, out _);
        }

        public static bool ReloadSettings(out string? error)
        {
            return ReloadSettings(out error, out _);
        }

        public static bool ReloadSettings(out string? error, out bool driverFailed)
        {
            object? r = Send(new[] { CmdReloadSettings }, out driverFailed);
            error = r as string;
            return r == null;
        }

        public static bool Actuate(uint strength)
        {
            return Actuate(strength, out _, out _);
        }

        public static bool Actuate(uint strength, out string? error)
        {
            return Actuate(strength, out error, out _);
        }

        public static bool Actuate(uint strength, out string? error, out bool driverFailed)
        {
            byte[] request =
            {
                CmdActuate,
                (byte)(strength & 0xFF),
                (byte)((strength >> 8) & 0xFF),
                (byte)((strength >> 16) & 0xFF)
            };

            object? r = Send(request, out driverFailed);
            error = r as string;
            return r == null;
        }

        public static bool GetBattery(out uint result)
        {
            object? r = Send(new[] { CmdGetBattery }, out _);
            if (r is uint value)
            {
                result = value;
                return true;
            }

            result = 0;
            return false;
        }

        private static object? Send(byte[] request, out bool driverFailed)
        {
            driverFailed = false;
            try
            {
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                {
                    pipe.Connect(250);

                    // Send full request message in a single write (pipe is message-mode).
                    pipe.Write(request, 0, request.Length);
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
                            return request[0] == CmdGetBattery ? (object)(uint)payload : null;
                        case StatusFail:
                            driverFailed = true;
                            return "Driver reported failure.";
                        case StatusUnknown:
                            driverFailed = true;
                            return "Driver reported unknown command.";
                        default:
                            driverFailed = true;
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
    }

    /// <summary>
    /// Talks to the Bluetooth driver control device through DeviceIoControl.
    /// </summary>
    public static class BtDevice
    {
        private const uint FILE_DEVICE_UNKNOWN = 0x00000022;
        private const uint METHOD_BUFFERED = 0;
        private const uint FILE_ANY_ACCESS = 0;
        private const uint FILE_WRITE_ACCESS = 0x0002;

        private static uint CTL_CODE(uint deviceType, uint function, uint method, uint access)
        {
            return (deviceType << 16) | (access << 14) | (function << 2) | method;
        }

        public static readonly uint IOCTL_RELOAD_SETTINGS =
            CTL_CODE(FILE_DEVICE_UNKNOWN, 0x800, METHOD_BUFFERED, FILE_ANY_ACCESS);

        public static readonly uint IOCTL_GET_BATTERY =
            CTL_CODE(FILE_DEVICE_UNKNOWN, 0x801, METHOD_BUFFERED, FILE_ANY_ACCESS);

        public static readonly uint IOCTL_ACTUATE =
            CTL_CODE(FILE_DEVICE_UNKNOWN, 0x802, METHOD_BUFFERED, FILE_WRITE_ACCESS);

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
            return ExecuteIoctl(code, null, out _, false);
        }

        public static bool SendIoctl(uint code, out uint result)
        {
            return ExecuteIoctl(code, null, out result, true);
        }

        public static bool Actuate(uint strength)
        {
            return ExecuteIoctl(IOCTL_ACTUATE, strength, out _, false);
        }

        private static bool ExecuteIoctl(uint code, uint? input, out uint result, bool expectData)
        {
            result = 0;
            SafeFileHandle? hDevice = null;
            IntPtr pInBuffer = IntPtr.Zero;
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
                    return false;

                uint inBufferSize = 0;
                if (input.HasValue)
                {
                    inBufferSize = sizeof(uint);
                    pInBuffer = Marshal.AllocHGlobal((int)inBufferSize);
                    Marshal.WriteInt32(pInBuffer, unchecked((int)input.Value));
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
                    pInBuffer,
                    inBufferSize,
                    pOutBuffer,
                    outBufferSize,
                    out _,
                    IntPtr.Zero);

                if (success && expectData)
                    result = (uint)Marshal.ReadInt32(pOutBuffer);

                return success;
            }
            finally
            {
                if (pInBuffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(pInBuffer);

                if (pOutBuffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(pOutBuffer);

                hDevice?.Dispose();
            }
        }
    }
}
