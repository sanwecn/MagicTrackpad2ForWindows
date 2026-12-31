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

    public sealed record TransportReloadResults(
        DeviceOperationResult Usb,
        DeviceOperationResult Bluetooth);

    /// <summary>
    /// Reusable bounded IPC coordinator that executes USB and Bluetooth operations with
    /// per-transport timeouts, structured per-transport results, and cooperative cancellation.
    /// </summary>
    public sealed class DeviceIpcCoordinator
    {
        private readonly Func<CancellationToken, Task<DeviceOperationResult>> _usbReloadAsync;
        private readonly Func<CancellationToken, Task<DeviceOperationResult>> _btReloadAsync;
        private readonly Func<CancellationToken, Task<DeviceOperationResult>> _usbBatteryAsync;
        private readonly Func<CancellationToken, Task<DeviceOperationResult>> _btBatteryAsync;
        private readonly TimeSpan _transportTimeout;

        public static DeviceIpcCoordinator Default { get; } = new DeviceIpcCoordinator(
            ct => UsbDevice.ReloadSettingsAsync(ct),
            ct => BtDevice.ReloadSettingsAsync(ct),
            ct => UsbDevice.GetBatteryAsync(ct),
            ct => BtDevice.GetBatteryAsync(ct));

        public DeviceIpcCoordinator(
            Func<CancellationToken, Task<DeviceOperationResult>> usbReloadAsync,
            Func<CancellationToken, Task<DeviceOperationResult>> btReloadAsync,
            Func<CancellationToken, Task<DeviceOperationResult>> usbBatteryAsync,
            Func<CancellationToken, Task<DeviceOperationResult>> btBatteryAsync,
            TimeSpan? transportTimeout = null)
        {
            _usbReloadAsync = usbReloadAsync ?? throw new ArgumentNullException(nameof(usbReloadAsync));
            _btReloadAsync = btReloadAsync ?? throw new ArgumentNullException(nameof(btReloadAsync));
            _usbBatteryAsync = usbBatteryAsync ?? throw new ArgumentNullException(nameof(usbBatteryAsync));
            _btBatteryAsync = btBatteryAsync ?? throw new ArgumentNullException(nameof(btBatteryAsync));
            _transportTimeout = transportTimeout ?? TimeSpan.FromSeconds(3);
        }

        public async Task<TransportReloadResults> ReloadAllAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Task<DeviceOperationResult> usbTask = ExecuteTransportBoundedAsync(
                UsbDevice.TransportName,
                _usbReloadAsync,
                cancellationToken);

            Task<DeviceOperationResult> btTask = ExecuteTransportBoundedAsync(
                BtDevice.TransportName,
                _btReloadAsync,
                cancellationToken);

            await Task.WhenAll(usbTask, btTask).ConfigureAwait(false);
            return new TransportReloadResults(usbTask.Result, btTask.Result);
        }

        public async Task<DeviceOperationResult?> GetBatteryAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            DeviceOperationResult btResult = await ExecuteTransportBoundedAsync(
                BtDevice.TransportName,
                _btBatteryAsync,
                cancellationToken).ConfigureAwait(false);

            if (btResult.Succeeded && btResult.Value.HasValue)
                return btResult;

            cancellationToken.ThrowIfCancellationRequested();

            DeviceOperationResult usbResult = await ExecuteTransportBoundedAsync(
                UsbDevice.TransportName,
                _usbBatteryAsync,
                cancellationToken).ConfigureAwait(false);

            if (usbResult.Succeeded && usbResult.Value.HasValue)
                return usbResult;

            return null;
        }

        private async Task<DeviceOperationResult> ExecuteTransportBoundedAsync(
            string transport,
            Func<CancellationToken, Task<DeviceOperationResult>> operation,
            CancellationToken cancellationToken)
        {
            using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts.CancelAfter(_transportTimeout);

            try
            {
                return await operation(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return new DeviceOperationResult(
                    transport,
                    DeviceOperationStatus.Failed,
                    ErrorMessage: $"Timed out waiting for {transport} driver response.");
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                return new DeviceOperationResult(
                    transport,
                    DeviceOperationStatus.Failed,
                    ErrorMessage: $"Error: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Talks to the USB UMDF driver through an overlapped, bounded named pipe.
    /// </summary>
    public static class UsbDevice
    {
        internal const string TransportName = "USB";
        private const string PipeName = "AmtPtpControlPanelUsbUmInterface";
        internal static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromMilliseconds(250);
        internal static readonly TimeSpan DefaultIoTimeout = TimeSpan.FromSeconds(2);

        internal const byte CmdReloadSettings = 0x00;
        internal const byte CmdGetBattery = 0x01;

        private const byte StatusOk = 0x00;
        private const byte StatusFail = 0xFF;
        private const byte StatusUnknown = 0xFE;

        public static Task<DeviceOperationResult> ReloadSettingsAsync(CancellationToken cancellationToken = default)
        {
            return SendAsync(CmdReloadSettings, DefaultConnectTimeout, DefaultIoTimeout, cancellationToken);
        }

        public static Task<DeviceOperationResult> GetBatteryAsync(CancellationToken cancellationToken = default)
        {
            return SendAsync(CmdGetBattery, DefaultConnectTimeout, DefaultIoTimeout, cancellationToken);
        }

        internal static async Task<DeviceOperationResult> SendAsync(
            byte cmd,
            TimeSpan connectTimeout,
            TimeSpan ioTimeout,
            CancellationToken cancellationToken,
            string pipeName = PipeName)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using NamedPipeClientStream pipe = new NamedPipeClientStream(
                    ".",
                    pipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous);

                int connectTimeoutMs = Math.Max(1, (int)Math.Ceiling(connectTimeout.TotalMilliseconds));
                await pipe.ConnectAsync(connectTimeoutMs, cancellationToken).ConfigureAwait(false);

                return await SendOverStreamAsync(pipe, cmd, ioTimeout, cancellationToken).ConfigureAwait(false);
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
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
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

        internal static async Task<DeviceOperationResult> SendOverStreamAsync(
            Stream stream,
            byte cmd,
            TimeSpan ioTimeout,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using CancellationTokenSource ioCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            ioCts.CancelAfter(ioTimeout);

            // Disposing the stream on timeout or cancellation aborts any pending read/write
            // promptly even if the underlying stream does not immediately honor the token.
            using CancellationTokenRegistration abortRegistration = ioCts.Token.Register(
                static state =>
                {
                    try
                    {
                        ((Stream)state!).Dispose();
                    }
                    catch
                    {
                    }
                },
                stream);

            try
            {
                byte[] request = { cmd };
                await stream.WriteAsync(request.AsMemory(), ioCts.Token).ConfigureAwait(false);
                await stream.FlushAsync(ioCts.Token).ConfigureAwait(false);

                // Read 2-byte response [status][payload].
                byte[] response = new byte[2];
                int read = 0;
                while (read < response.Length)
                {
                    int n = await stream.ReadAsync(
                        response.AsMemory(read, response.Length - read),
                        ioCts.Token).ConfigureAwait(false);

                    if (n <= 0)
                        throw new IOException("Pipe closed before full response.");

                    read += n;
                }

                return InterpretResponse(cmd, response[0], response[1]);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (OperationCanceledException) when (ioCts.IsCancellationRequested)
            {
                return CreateResponseTimeoutResult();
            }
            catch (Exception) when (ioCts.IsCancellationRequested)
            {
                return CreateResponseTimeoutResult();
            }
            catch (Exception ex)
            {
                return new DeviceOperationResult(
                    TransportName,
                    DeviceOperationStatus.Failed,
                    ErrorMessage: $"Error: {ex.Message}");
            }
        }

        internal static DeviceOperationResult CreateResponseTimeoutResult()
        {
            return new DeviceOperationResult(
                TransportName,
                DeviceOperationStatus.Failed,
                ErrorMessage: "Timed out waiting for USB driver response.");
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
    /// Talks to the Bluetooth driver control device through overlapped, cancellable DeviceIoControl.
    /// </summary>
    public static partial class BtDevice
    {
        internal const string TransportName = "Bluetooth";
        internal static readonly TimeSpan DefaultIoTimeout = TimeSpan.FromSeconds(2);
        private const int CancelDrainTimeoutMs = 500;

        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int ErrorIoPending = 997;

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
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeOverlappedStruct
        {
            public IntPtr InternalLow;
            public IntPtr InternalHigh;
            public int OffsetLow;
            public int OffsetHigh;
            public IntPtr EventHandle;
        }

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

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CancelIoEx(
            SafeFileHandle hFile,
            IntPtr lpOverlapped);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetOverlappedResult(
            SafeFileHandle hFile,
            IntPtr lpOverlapped,
            out uint lpNumberOfBytesTransferred,
            [MarshalAs(UnmanagedType.Bool)] bool bWait);

        public static Task<DeviceOperationResult> ReloadSettingsAsync(CancellationToken cancellationToken = default)
        {
            return SendIoctlAsync(IOCTL_RELOAD_SETTINGS, expectData: false, DefaultIoTimeout, cancellationToken);
        }

        public static Task<DeviceOperationResult> GetBatteryAsync(CancellationToken cancellationToken = default)
        {
            return SendIoctlAsync(IOCTL_GET_BATTERY, expectData: true, DefaultIoTimeout, cancellationToken);
        }

        public static Task<DeviceOperationResult> SendIoctlAsync(
            uint code,
            bool expectData = false,
            CancellationToken cancellationToken = default)
        {
            return SendIoctlAsync(code, expectData, DefaultIoTimeout, cancellationToken);
        }

        internal static Task<DeviceOperationResult> SendIoctlAsync(
            uint code,
            bool expectData,
            TimeSpan ioTimeout,
            CancellationToken cancellationToken)
        {
            return Task.Run(() => ExecuteIoctl(code, expectData, ioTimeout, cancellationToken), cancellationToken);
        }

        private static DeviceOperationResult ExecuteIoctl(
            uint code,
            bool expectData,
            TimeSpan ioTimeout,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            SafeFileHandle? hDevice = null;
            ManualResetEvent? ioEvent = null;
            bool eventRefAdded = false;
            IntPtr pOutBuffer = IntPtr.Zero;
            IntPtr pOverlapped = IntPtr.Zero;
            bool safeToFreeBuffers = true;

            try
            {
                hDevice = CreateFile(
                    @"\\.\AmtPtpControlDeviceUm",
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_OVERLAPPED,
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

                ioEvent = new ManualResetEvent(false);
                ioEvent.SafeWaitHandle.DangerousAddRef(ref eventRefAdded);

                pOverlapped = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlappedStruct>());
                NativeOverlappedStruct overlapped = new NativeOverlappedStruct
                {
                    EventHandle = ioEvent.SafeWaitHandle.DangerousGetHandle()
                };
                Marshal.StructureToPtr(overlapped, pOverlapped, fDeleteOld: false);

                bool success = DeviceIoControl(
                    hDevice,
                    code,
                    IntPtr.Zero,
                    0,
                    pOutBuffer,
                    outBufferSize,
                    out _,
                    pOverlapped);

                if (success)
                {
                    uint? value = expectData ? (uint)Marshal.ReadInt32(pOutBuffer) : null;
                    return new DeviceOperationResult(
                        TransportName,
                        DeviceOperationStatus.Succeeded,
                        Value: value);
                }

                int ioctlError = Marshal.GetLastWin32Error();
                if (ioctlError != ErrorIoPending)
                    return CreateIoctlFailureResult(ioctlError);

                // The IRP is pending in the driver; do not free buffers until it completes or drains.
                safeToFreeBuffers = false;

                return WaitPendingOverlapped(
                    ioEvent,
                    ioTimeout,
                    cancellationToken,
                    onCancel: () => CancelIoEx(hDevice, pOverlapped),
                    onDrainComplete: () =>
                    {
                        if (hDevice != null && !hDevice.IsClosed)
                            GetOverlappedResult(hDevice, pOverlapped, out _, bWait: false);
                        safeToFreeBuffers = true;
                    },
                    onForceClose: () =>
                    {
                        hDevice.Dispose();
                        hDevice = null;
                    },
                    onCompleted: () =>
                    {
                        bool ovSuccess = GetOverlappedResult(hDevice, pOverlapped, out _, bWait: true);
                        safeToFreeBuffers = true;

                        if (!ovSuccess)
                            return CreateIoctlFailureResult(Marshal.GetLastWin32Error());

                        uint? value = expectData ? (uint)Marshal.ReadInt32(pOutBuffer) : null;
                        return new DeviceOperationResult(
                            TransportName,
                            DeviceOperationStatus.Succeeded,
                            Value: value);
                    });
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
                if (safeToFreeBuffers)
                {
                    if (pOverlapped != IntPtr.Zero)
                        Marshal.FreeHGlobal(pOverlapped);

                    if (pOutBuffer != IntPtr.Zero)
                        Marshal.FreeHGlobal(pOutBuffer);

                    if (eventRefAdded && ioEvent != null)
                        ioEvent.SafeWaitHandle.DangerousRelease();

                    ioEvent?.Dispose();
                }

                hDevice?.Dispose();
            }
        }

        internal static DeviceOperationResult WaitPendingOverlapped(
            WaitHandle ioEvent,
            TimeSpan ioTimeout,
            CancellationToken cancellationToken,
            Action onCancel,
            Action onDrainComplete,
            Action onForceClose,
            Func<DeviceOperationResult> onCompleted,
            int cancelDrainTimeoutMs = CancelDrainTimeoutMs)
        {
            using CancellationTokenSource ioCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            ioCts.CancelAfter(ioTimeout);

            int signaled = WaitHandle.WaitAny(new[] { ioEvent, ioCts.Token.WaitHandle });
            if (signaled == 0)
                return onCompleted();

            // Either caller cancelled or ioTimeout elapsed: cancel the pending IRP and drain.
            onCancel();

            if (ioEvent.WaitOne(cancelDrainTimeoutMs))
            {
                onDrainComplete();
            }
            else
            {
                onForceClose();
                if (ioEvent.WaitOne(100))
                    onDrainComplete();
            }

            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(cancellationToken);

            return CreateResponseTimeoutResult();
        }

        internal static DeviceOperationResult CreateResponseTimeoutResult()
        {
            return new DeviceOperationResult(
                TransportName,
                DeviceOperationStatus.Failed,
                ErrorMessage: "Timed out waiting for Bluetooth driver response.");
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
