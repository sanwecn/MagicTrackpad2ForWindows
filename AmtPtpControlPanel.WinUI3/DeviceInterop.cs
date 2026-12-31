using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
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
    public static partial class UsbDevice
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
                // Identification allows the UMDF server to verify Admin/SYSTEM group membership
                // via ImpersonateNamedPipeClient + CheckTokenMembership while preventing any
                // server from using the client token to access securable objects.
                using NamedPipeClientStream pipe = new NamedPipeClientStream(
                    ".",
                    pipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous,
                    TokenImpersonationLevel.Identification);

                int connectTimeoutMs = Math.Max(1, (int)Math.Ceiling(connectTimeout.TotalMilliseconds));
                await pipe.ConnectAsync(connectTimeoutMs, cancellationToken).ConfigureAwait(false);

                if (!IsTrustedPipeServer(pipe.SafePipeHandle))
                {
                    return new DeviceOperationResult(
                        TransportName,
                        DeviceOperationStatus.Failed,
                        ErrorMessage: "Untrusted pipe server.");
                }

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
        internal const int CancelDrainTimeoutMs = 500;
        internal const int ForceCloseDrainTimeoutMs = 100;

        /// <summary>
        /// Owns the unmanaged OVERLAPPED/output buffers and retained event handle reference for
        /// an overlapped DeviceIoControl call. If the IRP completes or drains synchronously,
        /// Dispose frees the resources immediately; if the IRP is still pending after both drain
        /// deadlines, HandOffForLateCompletion registers a thread-pool wait on the event so the
        /// buffers and retained event reference are released when the late completion arrives.
        /// </summary>
        internal sealed class PendingOverlappedOwner : IDisposable
        {
            private static readonly ConcurrentDictionary<PendingOverlappedOwner, byte> ActiveOwners = new();

            private readonly WaitHandle _ioEvent;
            private readonly Action _cleanup;
            private readonly object _gate = new object();
            private RegisteredWaitHandle? _registeredWait;
            private int _cleanedUp;
            private bool _handedOff;

            internal static int ActiveOwnerCount => ActiveOwners.Count;

            public PendingOverlappedOwner(WaitHandle ioEvent, Action cleanup)
            {
                _ioEvent = ioEvent ?? throw new ArgumentNullException(nameof(ioEvent));
                _cleanup = cleanup ?? throw new ArgumentNullException(nameof(cleanup));
            }

            public bool IsCleanedUp => Volatile.Read(ref _cleanedUp) != 0;

            public bool IsHandedOff
            {
                get
                {
                    lock (_gate)
                        return _handedOff;
                }
            }

            public void Dispose()
            {
                ExecuteCleanupOnce();
            }

            public void HandOffForLateCompletion()
            {
                lock (_gate)
                {
                    if (_handedOff || IsCleanedUp)
                        return;

                    _handedOff = true;
                    ActiveOwners.TryAdd(this, 0);

                    try
                    {
                        _registeredWait = ThreadPool.RegisterWaitForSingleObject(
                            _ioEvent,
                            static (state, _) => ((PendingOverlappedOwner)state!).OnLateCompletion(),
                            this,
                            Timeout.Infinite,
                            executeOnlyOnce: true);
                    }
                    catch
                    {
                        ActiveOwners.TryRemove(this, out _);
                        _handedOff = false;
                        throw;
                    }
                }
            }

            private void OnLateCompletion()
            {
                RegisteredWaitHandle? waitHandle;
                lock (_gate)
                {
                    waitHandle = _registeredWait;
                    _registeredWait = null;
                }

                try
                {
                    waitHandle?.Unregister(null);
                }
                catch
                {
                }

                ExecuteCleanupOnce();
            }

            private void ExecuteCleanupOnce()
            {
                if (Interlocked.Exchange(ref _cleanedUp, 1) != 0)
                    return;

                ActiveOwners.TryRemove(this, out _);

                try
                {
                    _cleanup();
                }
                catch
                {
                    // Never allow late cleanup exceptions to crash a ThreadPool wait callback.
                }
            }
        }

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

        internal delegate SafeFileHandle OpenDeviceDelegate(out int lastError);

        internal delegate bool DeviceIoControlDelegate(
            SafeFileHandle hDevice,
            uint code,
            IntPtr pOutBuffer,
            uint outBufferSize,
            out uint bytesReturned,
            IntPtr pOverlapped,
            out int lastError);

        internal delegate bool GetOverlappedResultDelegate(
            SafeFileHandle hDevice,
            IntPtr pOverlapped,
            out uint bytesTransferred,
            bool bWait,
            out int lastError);

        private static DeviceOperationResult ExecuteIoctl(
            uint code,
            bool expectData,
            TimeSpan ioTimeout,
            CancellationToken cancellationToken)
        {
            return ExecuteIoctlCore(
                code,
                expectData,
                ioTimeout,
                cancellationToken,
                openDevice: static (out int openError) =>
                {
                    SafeFileHandle handle = CreateFile(
                        @"\\.\AmtPtpControlDeviceUm",
                        GENERIC_READ | GENERIC_WRITE,
                        FILE_SHARE_READ | FILE_SHARE_WRITE,
                        IntPtr.Zero,
                        OPEN_EXISTING,
                        FILE_FLAG_OVERLAPPED,
                        IntPtr.Zero);
                    openError = handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
                    return handle;
                },
                deviceIoControl: static (
                    SafeFileHandle hDevice,
                    uint ioctlCode,
                    IntPtr pOutBuffer,
                    uint outBufferSize,
                    out uint bytesReturned,
                    IntPtr pOverlapped,
                    out int lastError) =>
                {
                    bool ok = DeviceIoControl(
                        hDevice,
                        ioctlCode,
                        IntPtr.Zero,
                        0,
                        pOutBuffer,
                        outBufferSize,
                        out bytesReturned,
                        pOverlapped);
                    lastError = ok ? 0 : Marshal.GetLastWin32Error();
                    return ok;
                },
                cancelIoEx: static (hDevice, pOverlapped) => CancelIoEx(hDevice, pOverlapped),
                getOverlappedResult: static (
                    SafeFileHandle hDevice,
                    IntPtr pOverlapped,
                    out uint bytesTransferred,
                    bool bWait,
                    out int lastError) =>
                {
                    bool ok = GetOverlappedResult(hDevice, pOverlapped, out bytesTransferred, bWait);
                    lastError = ok ? 0 : Marshal.GetLastWin32Error();
                    return ok;
                });
        }

        internal static DeviceOperationResult ExecuteIoctlCore(
            uint code,
            bool expectData,
            TimeSpan ioTimeout,
            CancellationToken cancellationToken,
            OpenDeviceDelegate openDevice,
            DeviceIoControlDelegate deviceIoControl,
            Func<SafeFileHandle, IntPtr, bool> cancelIoEx,
            GetOverlappedResultDelegate getOverlappedResult,
            Func<ManualResetEvent>? createEvent = null,
            Action<IntPtr, IntPtr, ManualResetEvent?, bool>? freeResources = null)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Action<IntPtr, IntPtr, ManualResetEvent?, bool> cleanupAction = freeResources ?? FreeOverlappedResources;

            SafeFileHandle? hDevice = null;
            ManualResetEvent? ioEvent = null;
            bool eventRefAdded = false;
            IntPtr pOutBuffer = IntPtr.Zero;
            IntPtr pOverlapped = IntPtr.Zero;
            PendingOverlappedOwner? pendingOwner = null;
            bool irpPending = false;
            bool handedOffToOwner = false;

            try
            {
                hDevice = openDevice(out int openError);

                if (hDevice.IsInvalid)
                    return CreateOpenDeviceFailureResult(openError);

                uint outBufferSize = 0;
                if (expectData)
                {
                    outBufferSize = sizeof(uint);
                    pOutBuffer = Marshal.AllocHGlobal((int)outBufferSize);
                }

                ioEvent = createEvent != null ? createEvent() : new ManualResetEvent(false);
                ioEvent.SafeWaitHandle.DangerousAddRef(ref eventRefAdded);

                pOverlapped = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlappedStruct>());
                NativeOverlappedStruct overlapped = new NativeOverlappedStruct
                {
                    EventHandle = ioEvent.SafeWaitHandle.DangerousGetHandle()
                };
                Marshal.StructureToPtr(overlapped, pOverlapped, fDeleteOld: false);

                IntPtr ownedOverlapped = pOverlapped;
                IntPtr ownedOutBuffer = pOutBuffer;
                ManualResetEvent ownedEvent = ioEvent;
                bool ownedEventRefAdded = eventRefAdded;

                pendingOwner = new PendingOverlappedOwner(
                    ownedEvent,
                    () => cleanupAction(ownedOverlapped, ownedOutBuffer, ownedEvent, ownedEventRefAdded));

                bool success = deviceIoControl(
                    hDevice,
                    code,
                    pOutBuffer,
                    outBufferSize,
                    out uint bytesReturned,
                    pOverlapped,
                    out int ioctlError);

                if (success)
                    return CreateCompletedIoctlResult(expectData, pOutBuffer, bytesReturned);

                if (ioctlError != ErrorIoPending)
                    return CreateIoctlFailureResult(ioctlError);

                // The IRP is pending in the driver; do not free buffers until it completes or drains.
                irpPending = true;

                return WaitPendingOverlapped(
                    ioEvent,
                    ioTimeout,
                    cancellationToken,
                    onCancel: () => cancelIoEx(hDevice, pOverlapped),
                    onDrainComplete: () =>
                    {
                        if (hDevice != null && !hDevice.IsClosed)
                            getOverlappedResult(hDevice, pOverlapped, out _, bWait: false, out _);
                        irpPending = false;
                    },
                    onForceClose: () =>
                    {
                        hDevice.Dispose();
                        hDevice = null;
                    },
                    onCompleted: () =>
                    {
                        bool ovSuccess = getOverlappedResult(
                            hDevice,
                            pOverlapped,
                            out uint bytesTransferred,
                            bWait: true,
                            out int ovError);
                        irpPending = false;

                        if (!ovSuccess)
                            return CreateIoctlFailureResult(ovError);

                        return CreateCompletedIoctlResult(expectData, pOutBuffer, bytesTransferred);
                    },
                    onHandOffToCompletionOwner: () =>
                    {
                        handedOffToOwner = true;
                        pendingOwner.HandOffForLateCompletion();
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
                if (pendingOwner != null)
                {
                    if (!irpPending)
                    {
                        pendingOwner.Dispose();
                    }
                    else if (!handedOffToOwner)
                    {
                        // Defensive fallback: if an unexpected error occurred while the IRP was
                        // still pending, transfer ownership so buffers are freed on late completion.
                        pendingOwner.HandOffForLateCompletion();
                    }
                }
                else
                {
                    cleanupAction(pOverlapped, pOutBuffer, ioEvent, eventRefAdded);
                }

                hDevice?.Dispose();
            }
        }

        internal static DeviceOperationResult CreateCompletedIoctlResult(
            bool expectData,
            IntPtr pOutBuffer,
            uint bytesReturned)
        {
            if (!expectData)
            {
                return new DeviceOperationResult(
                    TransportName,
                    DeviceOperationStatus.Succeeded,
                    Value: null);
            }

            if (pOutBuffer == IntPtr.Zero || bytesReturned < sizeof(uint))
                return CreateShortResponseResult(bytesReturned, sizeof(uint));

            return new DeviceOperationResult(
                TransportName,
                DeviceOperationStatus.Succeeded,
                Value: (uint)Marshal.ReadInt32(pOutBuffer));
        }

        internal static DeviceOperationResult CreateShortResponseResult(uint bytesReturned, uint expectedBytes)
        {
            return new DeviceOperationResult(
                TransportName,
                DeviceOperationStatus.Failed,
                ErrorMessage: $"DeviceIoControl returned short response ({bytesReturned} bytes; expected at least {expectedBytes}).");
        }

        internal static void FreeOverlappedResources(
            IntPtr pOverlapped,
            IntPtr pOutBuffer,
            ManualResetEvent? ioEvent,
            bool eventRefAdded)
        {
            if (pOverlapped != IntPtr.Zero)
                Marshal.FreeHGlobal(pOverlapped);

            if (pOutBuffer != IntPtr.Zero)
                Marshal.FreeHGlobal(pOutBuffer);

            if (eventRefAdded && ioEvent != null)
                ioEvent.SafeWaitHandle.DangerousRelease();

            ioEvent?.Dispose();
        }

        internal static DeviceOperationResult WaitPendingOverlapped(
            WaitHandle ioEvent,
            TimeSpan ioTimeout,
            CancellationToken cancellationToken,
            Action onCancel,
            Action onDrainComplete,
            Action onForceClose,
            Func<DeviceOperationResult> onCompleted,
            Action? onHandOffToCompletionOwner = null,
            int cancelDrainTimeoutMs = CancelDrainTimeoutMs,
            int forceCloseDrainTimeoutMs = ForceCloseDrainTimeoutMs)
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
                if (ioEvent.WaitOne(forceCloseDrainTimeoutMs))
                {
                    onDrainComplete();
                }
                else
                {
                    onHandOffToCompletionOwner?.Invoke();
                }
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
