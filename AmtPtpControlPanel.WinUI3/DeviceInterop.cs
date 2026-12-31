using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AmtPtpControlPanel.WinUI3
{
    public enum TransportResultKind
    {
        Succeeded,
        Absent,
        Denied,
        Timeout,
        Rejected
    }

    public readonly record struct TransportResult(TransportResultKind Kind, string? Error = null)
    {
        public bool Succeeded => Kind == TransportResultKind.Succeeded;
        public bool IsAbsent => Kind == TransportResultKind.Absent;
        public bool IsFailure => Kind != TransportResultKind.Succeeded && Kind != TransportResultKind.Absent;
    }

    internal static class TransportErrorClassifier
    {
        internal const int ErrorFileNotFound = 2;
        internal const int ErrorPathNotFound = 3;
        internal const int ErrorAccessDenied = 5;
        internal const int ErrorBadNetpath = 53;
        internal const int ErrorDevNotExist = 55;
        internal const int ErrorSemTimeout = 121;
        internal const int ErrorPipeBusy = 231;
        internal const int WaitTimeout = 258;
        internal const int ErrorDeviceNotConnected = 1167;

        public static TransportResultKind ClassifyWin32Error(int errorCode)
        {
            return errorCode switch
            {
                ErrorFileNotFound or ErrorPathNotFound or ErrorBadNetpath or ErrorDevNotExist or ErrorDeviceNotConnected
                    => TransportResultKind.Absent,
                ErrorAccessDenied
                    => TransportResultKind.Denied,
                ErrorSemTimeout or ErrorPipeBusy or WaitTimeout
                    => TransportResultKind.Timeout,
                _
                    => TransportResultKind.Rejected
            };
        }

        public static TransportResult FromWin32Error(int errorCode)
        {
            TransportResultKind kind = ClassifyWin32Error(errorCode);
            if (kind == TransportResultKind.Absent)
                return new TransportResult(TransportResultKind.Absent);

            string message = new Win32Exception(errorCode).Message;
            return new TransportResult(kind, message);
        }

        public static TransportResult FromException(Exception ex)
        {
            if (ex is UnauthorizedAccessException)
                return new TransportResult(TransportResultKind.Denied, ex.Message);

            if (ex is TimeoutException)
                return new TransportResult(TransportResultKind.Timeout, ex.Message);

            if (ex is IOException && ((uint)ex.HResult & 0xFFFF0000u) == 0x80070000u)
                return FromWin32Error(ex.HResult & 0xFFFF);

            return new TransportResult(TransportResultKind.Rejected, ex.Message);
        }
    }

    /// <summary>
    /// Talks to the USB UMDF driver through a named pipe.
    /// </summary>
    public static partial class UsbDevice
    {
        private const string PipePath = @"\\.\pipe\AmtPtpControlPanelUsbUmInterface";
        private const int ConnectTimeoutMs = 250;

        private const byte CmdReloadSettings = 0x00;
        private const byte CmdGetBattery = 0x01;
        private const byte CmdActuate = 0x02;

        private const byte StatusOk = 0x00;
        private const byte StatusFail = 0xFF;
        private const byte StatusUnknown = 0xFE;

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint OPEN_EXISTING = 3;

        [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial SafePipeHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [LibraryImport("kernel32.dll", EntryPoint = "WaitNamedPipeW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool WaitNamedPipeW(
            string lpNamedPipeName,
            uint nTimeOut);

        public static bool ReloadSettings()
        {
            return ReloadSettingsWithResult().Succeeded;
        }

        public static TransportResult ReloadSettingsWithResult()
        {
            return Send(new[] { CmdReloadSettings }, out _);
        }

        public static bool Actuate(uint strength)
        {
            return ActuateWithResult(strength).Succeeded;
        }

        public static TransportResult ActuateWithResult(uint strength)
        {
            byte[] request =
            {
                CmdActuate,
                (byte)(strength & 0xFF),
                (byte)((strength >> 8) & 0xFF),
                (byte)((strength >> 16) & 0xFF)
            };

            return Send(request, out _);
        }

        public static bool GetBattery(out uint result)
        {
            TransportResult status = Send(new[] { CmdGetBattery }, out uint payload);
            if (status.Succeeded)
            {
                result = payload;
                return true;
            }

            result = 0;
            return false;
        }

        private static TransportResult OpenPipe(out SafePipeHandle? handle)
        {
            handle = null;
            Stopwatch sw = Stopwatch.StartNew();

            while (true)
            {
                SafePipeHandle hPipe = CreateFileW(
                    PipePath,
                    GENERIC_READ | GENERIC_WRITE,
                    0,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    0,
                    IntPtr.Zero);

                if (!hPipe.IsInvalid)
                {
                    handle = hPipe;
                    return new TransportResult(TransportResultKind.Succeeded);
                }

                int err = Marshal.GetLastWin32Error();
                hPipe.Dispose();

                if (err != TransportErrorClassifier.ErrorPipeBusy)
                    return TransportErrorClassifier.FromWin32Error(err);

                int remaining = ConnectTimeoutMs - (int)sw.ElapsedMilliseconds;
                if (remaining <= 0)
                    return new TransportResult(TransportResultKind.Timeout, "Timed out waiting for driver pipe.");

                if (!WaitNamedPipeW(PipePath, (uint)remaining))
                {
                    int waitErr = Marshal.GetLastWin32Error();
                    return TransportErrorClassifier.FromWin32Error(waitErr);
                }
            }
        }

        private static TransportResult Send(byte[] request, out uint payloadValue)
        {
            payloadValue = 0;
            SafePipeHandle? hPipe = null;
            try
            {
                TransportResult openResult = OpenPipe(out hPipe);
                if (!openResult.Succeeded || hPipe == null)
                    return openResult;

                using (NamedPipeClientStream pipe = new NamedPipeClientStream(PipeDirection.InOut, isAsync: false, isConnected: true, hPipe))
                {
                    // NamedPipeClientStream now owns hPipe.
                    hPipe = null;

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
                            return new TransportResult(TransportResultKind.Rejected, "Pipe closed before full response.");
                        read += n;
                    }

                    byte status = response[0];
                    byte payload = response[1];

                    switch (status)
                    {
                        case StatusOk:
                            if (request[0] == CmdGetBattery)
                                payloadValue = payload;
                            return new TransportResult(TransportResultKind.Succeeded);
                        case StatusFail:
                            return new TransportResult(TransportResultKind.Rejected, "Driver reported failure.");
                        case StatusUnknown:
                            return new TransportResult(TransportResultKind.Rejected, "Driver reported unknown command.");
                        default:
                            return new TransportResult(TransportResultKind.Rejected, $"Unexpected status 0x{status:X2}.");
                    }
                }
            }
            catch (Exception ex)
            {
                return TransportErrorClassifier.FromException(ex);
            }
            finally
            {
                hPipe?.Dispose();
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
            return ExecuteIoctl(code, null, out _, false).Succeeded;
        }

        public static bool SendIoctl(uint code, out uint result)
        {
            return ExecuteIoctl(code, null, out result, true).Succeeded;
        }

        public static TransportResult ReloadSettingsWithResult()
        {
            return ExecuteIoctl(IOCTL_RELOAD_SETTINGS, null, out _, false);
        }

        public static bool Actuate(uint strength)
        {
            return ActuateWithResult(strength).Succeeded;
        }

        public static TransportResult ActuateWithResult(uint strength)
        {
            return ExecuteIoctl(IOCTL_ACTUATE, strength, out _, false);
        }

        private static TransportResult ExecuteIoctl(uint code, uint? input, out uint result, bool expectData)
        {
            result = 0;

            try
            {
                using SafeFileHandle hDevice = CreateFile(
                    @"\\.\AmtPtpControlDeviceUm",
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    0,
                    IntPtr.Zero);

                if (hDevice.IsInvalid)
                    return TransportErrorClassifier.FromWin32Error(Marshal.GetLastWin32Error());

                bool success;
                uint outValue = 0;

                if (input.HasValue && expectData)
                {
                    uint inValue = input.Value;
                    success = DeviceIoControl(
                        hDevice,
                        code,
                        in inValue,
                        sizeof(uint),
                        out outValue,
                        sizeof(uint),
                        out _,
                        IntPtr.Zero);
                }
                else if (input.HasValue)
                {
                    uint inValue = input.Value;
                    success = DeviceIoControl(
                        hDevice,
                        code,
                        in inValue,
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
                        out outValue,
                        sizeof(uint),
                        out _,
                        IntPtr.Zero);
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
                    return TransportErrorClassifier.FromWin32Error(Marshal.GetLastWin32Error());

                if (expectData)
                    result = outValue;

                return new TransportResult(TransportResultKind.Succeeded);
            }
            catch (Exception ex)
            {
                return TransportErrorClassifier.FromException(ex);
            }
        }
    }
}
