using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace AmtPtpControlPanel.WinUI3
{
    public enum HapticActuationStatus
    {
        Succeeded,
        NoDevice,
        AccessDenied,
        Failed
    }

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

        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int ErrorAccessDenied = 5;

        public static bool ReloadSettings()
        {
            return SendWithStatus(new[] { CmdReloadSettings }, CancellationToken.None, out _) == HapticActuationStatus.Succeeded;
        }

        public static bool GetBattery(out uint result)
        {
            if (SendWithStatus(new[] { CmdGetBattery }, CancellationToken.None, out uint? payload) == HapticActuationStatus.Succeeded &&
                payload is uint value)
            {
                result = value;
                return true;
            }

            result = 0;
            return false;
        }

        public static bool Actuate(uint feedbackClick)
        {
            return ActuateWithStatus(feedbackClick, CancellationToken.None) == HapticActuationStatus.Succeeded;
        }

        public static HapticActuationStatus ActuateWithStatus(uint feedbackClick, CancellationToken cancellationToken = default)
        {
            return SendWithStatus(BuildActuateRequest(feedbackClick), cancellationToken, out _);
        }

        internal static byte[] BuildActuateRequest(uint feedbackClick)
        {
            return new byte[]
            {
                CmdActuate,
                (byte)(feedbackClick & 0xFF),
                (byte)((feedbackClick >> 8) & 0xFF),
                (byte)((feedbackClick >> 16) & 0xFF)
            };
        }

        internal static HapticActuationStatus ClassifyPipeException(Exception ex)
        {
            if (ex is UnauthorizedAccessException)
                return HapticActuationStatus.AccessDenied;

            if (ex is TimeoutException || ex is FileNotFoundException)
                return HapticActuationStatus.NoDevice;

            if (ex is IOException && ((ex.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000)))
            {
                int win32Error = ex.HResult & 0xFFFF;
                if (win32Error == ErrorAccessDenied)
                    return HapticActuationStatus.AccessDenied;

                if (win32Error == ErrorFileNotFound || win32Error == ErrorPathNotFound)
                    return HapticActuationStatus.NoDevice;
            }

            return HapticActuationStatus.Failed;
        }

        private static HapticActuationStatus SendWithStatus(byte[] request, CancellationToken cancellationToken, out uint? batteryPayload)
        {
            batteryPayload = null;
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                {
                    if (cancellationToken.CanBeCanceled)
                        pipe.ConnectAsync(250, cancellationToken).GetAwaiter().GetResult();
                    else
                        pipe.Connect(250);

                    // Send the request as a single message write (1 byte for legacy commands,
                    // 4 bytes for ACTUATE with explicit little-endian 3-byte strength).
                    pipe.Write(request, 0, request.Length);
                    pipe.Flush();

                    // Read 2-byte response [status][payload].
                    byte[] response = new byte[2];
                    int read = 0;
                    while (read < response.Length)
                    {
                        int n = pipe.Read(response, read, response.Length - read);
                        if (n <= 0)
                            return HapticActuationStatus.Failed;
                        read += n;
                    }

                    byte status = response[0];
                    byte payload = response[1];

                    if (status == StatusOk)
                    {
                        if (request[0] == CmdGetBattery)
                            batteryPayload = payload;
                        return HapticActuationStatus.Succeeded;
                    }

                    return HapticActuationStatus.Failed;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ClassifyPipeException(ex);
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
        private const uint FILE_WRITE_ACCESS = 0x0002;

        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int ErrorAccessDenied = 5;
        private const int ErrorNotReady = 21;
        private const int ErrorDeviceNotConnected = 1167;

        private static uint CTL_CODE(uint deviceType, uint function, uint method, uint access)
        {
            return (deviceType << 16) | (access << 14) | (function << 2) | method;
        }

        public static readonly uint IOCTL_RELOAD_SETTINGS =
            CTL_CODE(FILE_DEVICE_UNKNOWN, 0x800, METHOD_BUFFERED, FILE_ANY_ACCESS);

        public static readonly uint IOCTL_GET_BATTERY =
            CTL_CODE(FILE_DEVICE_UNKNOWN, 0x801, METHOD_BUFFERED, FILE_ANY_ACCESS);

        public static readonly uint IOCTL_PTPFILTER_ACTUATE =
            CTL_CODE(FILE_DEVICE_UNKNOWN, 0x802, METHOD_BUFFERED, FILE_WRITE_ACCESS);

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

        [LibraryImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            in uint lpInBuffer,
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
            in uint lpInBuffer,
            uint nInBufferSize,
            out uint lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        public static bool SendIoctl(uint code)
        {
            return ExecuteIoctl(code, 0, false, out _, false, out _);
        }

        public static bool SendIoctl(uint code, uint input)
        {
            return ExecuteIoctl(code, input, true, out _, false, out _);
        }

        public static bool SendIoctl(uint code, out uint result)
        {
            return ExecuteIoctl(code, 0, false, out result, true, out _);
        }

        public static bool Actuate(uint feedbackClick)
        {
            return ActuateWithStatus(feedbackClick) == HapticActuationStatus.Succeeded;
        }

        public static HapticActuationStatus ActuateWithStatus(uint feedbackClick)
        {
            if (ExecuteIoctl(IOCTL_PTPFILTER_ACTUATE, feedbackClick & 0xFFFFFFu, true, out _, false, out int win32Error))
                return HapticActuationStatus.Succeeded;

            return ClassifyWin32Error(win32Error);
        }

        internal static HapticActuationStatus ClassifyWin32Error(int win32Error)
        {
            return win32Error switch
            {
                ErrorAccessDenied => HapticActuationStatus.AccessDenied,
                ErrorFileNotFound or ErrorPathNotFound or ErrorNotReady or ErrorDeviceNotConnected => HapticActuationStatus.NoDevice,
                _ => HapticActuationStatus.Failed
            };
        }

        private static bool ExecuteIoctl(uint code, uint input, bool hasInput, out uint result, bool expectData, out int win32Error)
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

            bool success;
            if (hasInput && expectData)
            {
                success = DeviceIoControl(
                    hDevice,
                    code,
                    in input,
                    sizeof(uint),
                    out uint outValue,
                    sizeof(uint),
                    out _,
                    IntPtr.Zero);

                if (success)
                    result = outValue;
            }
            else if (hasInput)
            {
                success = DeviceIoControl(
                    hDevice,
                    code,
                    in input,
                    sizeof(uint),
                    IntPtr.Zero,
                    0,
                    out _,
                    IntPtr.Zero);
            }
            else if (expectData)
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

                if (success)
                    result = outValue;
            }
            else
            {
                success = DeviceIoControl(
                    hDevice,
                    code,
                    IntPtr.Zero,
                    0,
                    IntPtr.Zero,
                    0,
                    out _,
                    IntPtr.Zero);
            }

            if (!success)
                win32Error = Marshal.GetLastWin32Error();

            return success;
        }
    }

    /// <summary>
    /// Shared haptic preview transport that tries Bluetooth first and falls back to USB.
    /// </summary>
    public static class TrackpadHaptics
    {
        public static Task<bool> ActuateAsync(uint feedbackClick)
        {
            return Task.Run(() => Actuate(feedbackClick));
        }

        public static bool Actuate(uint feedbackClick)
        {
            return ActuateWithStatus(feedbackClick) == HapticActuationStatus.Succeeded;
        }

        public static Task<HapticActuationStatus> ActuateWithStatusAsync(
            uint feedbackClick,
            CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled<HapticActuationStatus>(cancellationToken);

            return Task.Run(() => ActuateWithStatus(feedbackClick, cancellationToken), cancellationToken);
        }

        public static HapticActuationStatus ActuateWithStatus(
            uint feedbackClick,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            HapticActuationStatus btStatus = BtDevice.ActuateWithStatus(feedbackClick);
            if (btStatus == HapticActuationStatus.Succeeded)
                return HapticActuationStatus.Succeeded;

            cancellationToken.ThrowIfCancellationRequested();

            HapticActuationStatus usbStatus = UsbDevice.ActuateWithStatus(feedbackClick, cancellationToken);
            return CombineStatuses(btStatus, usbStatus);
        }

        internal static HapticActuationStatus CombineStatuses(
            HapticActuationStatus btStatus,
            HapticActuationStatus usbStatus)
        {
            if (btStatus == HapticActuationStatus.Succeeded || usbStatus == HapticActuationStatus.Succeeded)
                return HapticActuationStatus.Succeeded;

            if (btStatus == HapticActuationStatus.AccessDenied || usbStatus == HapticActuationStatus.AccessDenied)
                return HapticActuationStatus.AccessDenied;

            if (btStatus == HapticActuationStatus.Failed || usbStatus == HapticActuationStatus.Failed)
                return HapticActuationStatus.Failed;

            return HapticActuationStatus.NoDevice;
        }
    }
}
