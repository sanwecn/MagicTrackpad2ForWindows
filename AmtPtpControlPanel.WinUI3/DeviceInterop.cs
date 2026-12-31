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
    public static partial class UsbDevice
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

        internal const int ConnectTimeoutMs = 250;
        internal static readonly TimeSpan DefaultIoTimeout = TimeSpan.FromMilliseconds(1000);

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
            return SendWithStatusAsync(new[] { CmdReloadSettings }, CancellationToken.None).GetAwaiter().GetResult().Status == HapticActuationStatus.Succeeded;
        }

        public static bool GetBattery(out uint result)
        {
            (HapticActuationStatus status, uint? payload) =
                SendWithStatusAsync(new[] { CmdGetBattery }, CancellationToken.None).GetAwaiter().GetResult();
            if (status == HapticActuationStatus.Succeeded && payload is uint value)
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
            return ActuateWithStatusAsync(feedbackClick, cancellationToken).GetAwaiter().GetResult();
        }

        public static async Task<HapticActuationStatus> ActuateWithStatusAsync(
            uint feedbackClick,
            CancellationToken cancellationToken = default)
        {
            (HapticActuationStatus status, _) =
                await SendWithStatusAsync(BuildActuateRequest(feedbackClick), cancellationToken).ConfigureAwait(false);
            return status;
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

        private static async Task<(HapticActuationStatus Status, uint? BatteryPayload)> SendWithStatusAsync(
            byte[] request,
            CancellationToken cancellationToken,
            TimeSpan? ioTimeout = null)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                // Identification allows the UMDF server to verify Admin/SYSTEM group membership
                // via ImpersonateNamedPipeClient + CheckTokenMembership while preventing any
                // server from using the client token to access securable objects.
                using NamedPipeClientStream pipe = new NamedPipeClientStream(
                    ".",
                    PipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous,
                    TokenImpersonationLevel.Identification);

                await pipe.ConnectAsync(ConnectTimeoutMs, cancellationToken).ConfigureAwait(false);

                if (!IsTrustedPipeServer(pipe.SafePipeHandle))
                    return (HapticActuationStatus.Failed, null);

                using CancellationTokenSource ioCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                ioCts.CancelAfter(ioTimeout ?? DefaultIoTimeout);
                CancellationToken ioToken = ioCts.Token;

                // Send the request as a single message write (1 byte for legacy commands,
                // 4 bytes for ACTUATE with explicit little-endian 3-byte strength).
                await pipe.WriteAsync(request.AsMemory(), ioToken).ConfigureAwait(false);
                await pipe.FlushAsync(ioToken).ConfigureAwait(false);

                // Read 2-byte response [status][payload].
                byte[] response = new byte[2];
                int read = 0;
                while (read < response.Length)
                {
                    int n = await pipe.ReadAsync(response.AsMemory(read, response.Length - read), ioToken).ConfigureAwait(false);
                    if (n <= 0)
                        return (HapticActuationStatus.Failed, null);
                    read += n;
                }

                byte status = response[0];
                byte payload = response[1];

                if (status == StatusOk)
                {
                    uint? batteryPayload = request[0] == CmdGetBattery ? payload : null;
                    return (HapticActuationStatus.Succeeded, batteryPayload);
                }

                return (HapticActuationStatus.Failed, null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // Internal I/O timeout expired during write/flush/read.
                return (HapticActuationStatus.Failed, null);
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);

                return (ClassifyPipeException(ex), null);
            }
        }
    }

    internal interface IBtIoctlApi
    {
        IDisposable? OpenControlDevice(out int win32Error);

        bool DeviceIoControl(
            IDisposable deviceHandle,
            uint ioControlCode,
            IntPtr inBuffer,
            uint inBufferSize,
            IntPtr outBuffer,
            uint outBufferSize,
            out uint bytesReturned,
            IntPtr overlappedPtr,
            ManualResetEvent waitEvent,
            out int win32Error);

        bool CancelIoEx(IDisposable deviceHandle, IntPtr overlappedPtr, out int win32Error);

        bool GetOverlappedResult(
            IDisposable deviceHandle,
            IntPtr overlappedPtr,
            out uint bytesTransferred,
            bool bWait,
            out int win32Error);
    }

    internal sealed class OverlappedIoctlResources : IDisposable
    {
        private readonly IDisposable _deviceHandle;
        private readonly ManualResetEvent _waitEvent;
        private readonly bool _eventRefAdded;
        private IntPtr _overlappedPtr;
        private IntPtr _inBuffer;
        private IntPtr _outBuffer;
        private int _disposed;

        public OverlappedIoctlResources(
            IDisposable deviceHandle,
            ManualResetEvent waitEvent,
            bool eventRefAdded,
            IntPtr overlappedPtr,
            IntPtr inBuffer,
            IntPtr outBuffer)
        {
            _deviceHandle = deviceHandle;
            _waitEvent = waitEvent;
            _eventRefAdded = eventRefAdded;
            _overlappedPtr = overlappedPtr;
            _inBuffer = inBuffer;
            _outBuffer = outBuffer;
        }

        public IDisposable DeviceHandle => _deviceHandle;
        public ManualResetEvent WaitEvent => _waitEvent;
        public IntPtr OverlappedPtr => Volatile.Read(ref _overlappedPtr);
        public IntPtr InBuffer => Volatile.Read(ref _inBuffer);
        public IntPtr OutBuffer => Volatile.Read(ref _outBuffer);
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            IntPtr outBuf = Interlocked.Exchange(ref _outBuffer, IntPtr.Zero);
            if (outBuf != IntPtr.Zero)
                Marshal.FreeHGlobal(outBuf);

            IntPtr inBuf = Interlocked.Exchange(ref _inBuffer, IntPtr.Zero);
            if (inBuf != IntPtr.Zero)
                Marshal.FreeHGlobal(inBuf);

            IntPtr overlapped = Interlocked.Exchange(ref _overlappedPtr, IntPtr.Zero);
            if (overlapped != IntPtr.Zero)
                Marshal.FreeHGlobal(overlapped);

            if (_eventRefAdded)
                _waitEvent.SafeWaitHandle.DangerousRelease();

            _waitEvent.Dispose();
            _deviceHandle.Dispose();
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
        private const int ErrorInvalidData = 13;
        private const int ErrorNotReady = 21;
        private const int ErrorOperationAborted = 995;
        private const int ErrorIoIncomplete = 996;
        private const int ErrorIoPending = 997;
        private const int ErrorDeviceNotConnected = 1167;
        private const int ErrorTimeout = 1460;

        internal static readonly TimeSpan DefaultIoTimeout = TimeSpan.FromMilliseconds(1000);
        internal static readonly TimeSpan DefaultCancelDrainTimeout = TimeSpan.FromMilliseconds(50);

        private static readonly IBtIoctlApi DefaultApi = new Win32BtIoctlApi();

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
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;

        [StructLayout(LayoutKind.Sequential)]
        private struct Overlapped
        {
            public IntPtr InternalLow;
            public IntPtr InternalHigh;
            public uint OffsetLow;
            public uint OffsetHigh;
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

        private sealed class Win32BtIoctlApi : IBtIoctlApi
        {
            public IDisposable? OpenControlDevice(out int win32Error)
            {
                SafeFileHandle hDevice = CreateFile(
                    @"\\.\AmtPtpControlDeviceUm",
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_OVERLAPPED,
                    IntPtr.Zero);

                if (hDevice.IsInvalid)
                {
                    win32Error = Marshal.GetLastWin32Error();
                    hDevice.Dispose();
                    return null;
                }

                win32Error = 0;
                return hDevice;
            }

            public bool DeviceIoControl(
                IDisposable deviceHandle,
                uint ioControlCode,
                IntPtr inBuffer,
                uint inBufferSize,
                IntPtr outBuffer,
                uint outBufferSize,
                out uint bytesReturned,
                IntPtr overlappedPtr,
                ManualResetEvent waitEvent,
                out int win32Error)
            {
                bool success = BtDevice.DeviceIoControl(
                    (SafeFileHandle)deviceHandle,
                    ioControlCode,
                    inBuffer,
                    inBufferSize,
                    outBuffer,
                    outBufferSize,
                    out bytesReturned,
                    overlappedPtr);
                win32Error = success ? 0 : Marshal.GetLastWin32Error();
                return success;
            }

            public bool CancelIoEx(IDisposable deviceHandle, IntPtr overlappedPtr, out int win32Error)
            {
                bool success = BtDevice.CancelIoEx((SafeFileHandle)deviceHandle, overlappedPtr);
                win32Error = success ? 0 : Marshal.GetLastWin32Error();
                return success;
            }

            public bool GetOverlappedResult(
                IDisposable deviceHandle,
                IntPtr overlappedPtr,
                out uint bytesTransferred,
                bool bWait,
                out int win32Error)
            {
                bool success = BtDevice.GetOverlappedResult(
                    (SafeFileHandle)deviceHandle,
                    overlappedPtr,
                    out bytesTransferred,
                    bWait);
                win32Error = success ? 0 : Marshal.GetLastWin32Error();
                return success;
            }
        }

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

        public static HapticActuationStatus ActuateWithStatus(uint feedbackClick, CancellationToken cancellationToken = default)
        {
            return ActuateWithStatus(
                feedbackClick,
                DefaultApi,
                cancellationToken);
        }

        internal static HapticActuationStatus ActuateWithStatus(
            uint feedbackClick,
            IBtIoctlApi api,
            CancellationToken cancellationToken = default,
            TimeSpan? ioTimeout = null,
            TimeSpan? cancelDrainTimeout = null,
            Action<OverlappedIoctlResources>? onTransferredToLateCompletion = null,
            Action<OverlappedIoctlResources>? onLateCompletionFinished = null)
        {
            if (ExecuteIoctl(
                IOCTL_PTPFILTER_ACTUATE,
                feedbackClick & 0xFFFFFFu,
                hasInput: true,
                out _,
                expectData: false,
                out int win32Error,
                cancellationToken,
                ioTimeout,
                cancelDrainTimeout,
                api,
                onTransferredToLateCompletion,
                onLateCompletionFinished))
            {
                return HapticActuationStatus.Succeeded;
            }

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

        internal static bool ExecuteIoctl(
            uint code,
            uint input,
            bool hasInput,
            out uint result,
            bool expectData,
            out int win32Error,
            CancellationToken cancellationToken = default,
            TimeSpan? ioTimeout = null,
            TimeSpan? cancelDrainTimeout = null,
            IBtIoctlApi? api = null,
            Action<OverlappedIoctlResources>? onTransferredToLateCompletion = null,
            Action<OverlappedIoctlResources>? onLateCompletionFinished = null)
        {
            result = 0;
            win32Error = 0;
            cancellationToken.ThrowIfCancellationRequested();

            IBtIoctlApi ioctlApi = api ?? DefaultApi;
            IDisposable? deviceHandle = ioctlApi.OpenControlDevice(out int openError);
            if (deviceHandle == null)
            {
                win32Error = openError;
                return false;
            }

            ManualResetEvent? waitEvent = null;
            bool eventRefAdded = false;
            IntPtr overlappedPtr = IntPtr.Zero;
            IntPtr inBuffer = IntPtr.Zero;
            IntPtr outBuffer = IntPtr.Zero;
            OverlappedIoctlResources? resources = null;

            try
            {
                waitEvent = new ManualResetEvent(false);
                waitEvent.SafeWaitHandle.DangerousAddRef(ref eventRefAdded);

                overlappedPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Overlapped>());
                Overlapped overlapped = new Overlapped
                {
                    EventHandle = waitEvent.SafeWaitHandle.DangerousGetHandle()
                };
                Marshal.StructureToPtr(overlapped, overlappedPtr, fDeleteOld: false);

                if (hasInput)
                {
                    inBuffer = Marshal.AllocHGlobal(sizeof(uint));
                    Marshal.WriteInt32(inBuffer, unchecked((int)input));
                }

                if (expectData)
                {
                    outBuffer = Marshal.AllocHGlobal(sizeof(uint));
                    Marshal.WriteInt32(outBuffer, 0);
                }

                resources = new OverlappedIoctlResources(
                    deviceHandle,
                    waitEvent,
                    eventRefAdded,
                    overlappedPtr,
                    inBuffer,
                    outBuffer);

                // Ownership now belongs exclusively to resources.
                deviceHandle = null;
                waitEvent = null;
                eventRefAdded = false;
                overlappedPtr = IntPtr.Zero;
                inBuffer = IntPtr.Zero;
                outBuffer = IntPtr.Zero;

                bool success = ioctlApi.DeviceIoControl(
                    resources.DeviceHandle,
                    code,
                    resources.InBuffer,
                    hasInput ? (uint)sizeof(uint) : 0u,
                    resources.OutBuffer,
                    expectData ? (uint)sizeof(uint) : 0u,
                    out uint bytesReturned,
                    resources.OverlappedPtr,
                    resources.WaitEvent,
                    out int ioError);

                if (success)
                {
                    return TryReadOutputResult(
                        expectData,
                        bytesReturned,
                        resources.OutBuffer,
                        out result,
                        out win32Error);
                }

                if (ioError != ErrorIoPending)
                {
                    win32Error = ioError;
                    return false;
                }

                int timeoutMs = Math.Max(1, (int)Math.Ceiling((ioTimeout ?? DefaultIoTimeout).TotalMilliseconds));
                int signaled = cancellationToken.CanBeCanceled
                    ? WaitHandle.WaitAny(new[] { resources.WaitEvent, cancellationToken.WaitHandle }, timeoutMs)
                    : (resources.WaitEvent.WaitOne(timeoutMs) ? 0 : WaitHandle.WaitTimeout);

                if (signaled == 0)
                {
                    if (ioctlApi.GetOverlappedResult(
                        resources.DeviceHandle,
                        resources.OverlappedPtr,
                        out uint bytesTransferred,
                        bWait: false,
                        out int overlappedError))
                    {
                        return TryReadOutputResult(
                            expectData,
                            bytesTransferred,
                            resources.OutBuffer,
                            out result,
                            out win32Error);
                    }

                    if (overlappedError != ErrorIoIncomplete)
                    {
                        win32Error = overlappedError;
                        return false;
                    }
                }

                // Timed out, cancelled, or still incomplete: request IRP cancellation and wait
                // at most cancelDrainTimeout. Never call GetOverlappedResult(..., bWait: true).
                _ = ioctlApi.CancelIoEx(resources.DeviceHandle, resources.OverlappedPtr, out _);

                int cancelDrainMs = Math.Max(0, (int)Math.Ceiling((cancelDrainTimeout ?? DefaultCancelDrainTimeout).TotalMilliseconds));
                bool eventSignaledAfterCancel = cancelDrainMs > 0
                    ? resources.WaitEvent.WaitOne(cancelDrainMs)
                    : resources.WaitEvent.WaitOne(0);

                bool completedAfterCancel = false;
                uint cancelBytesTransferred = 0;
                int finalError = ErrorIoIncomplete;
                if (eventSignaledAfterCancel)
                {
                    completedAfterCancel = ioctlApi.GetOverlappedResult(
                        resources.DeviceHandle,
                        resources.OverlappedPtr,
                        out cancelBytesTransferred,
                        bWait: false,
                        out finalError);
                }

                if (completedAfterCancel || (eventSignaledAfterCancel && finalError != ErrorIoIncomplete))
                {
                    if (cancellationToken.IsCancellationRequested)
                        throw new OperationCanceledException(cancellationToken);

                    if (completedAfterCancel)
                    {
                        return TryReadOutputResult(
                            expectData,
                            cancelBytesTransferred,
                            resources.OutBuffer,
                            out result,
                            out win32Error);
                    }

                    win32Error = finalError == ErrorOperationAborted ? ErrorTimeout : finalError;
                    return false;
                }

                // The IRP did not complete before the caller deadline. Transfer ownership of
                // the event, native buffers, and device handle to the late-completion path so
                // the caller returns without blocking or freeing kernel-referenced memory.
                OverlappedIoctlResources transferred = resources;
                resources = null;
                TransferToLateCompletion(
                    ioctlApi,
                    transferred,
                    onTransferredToLateCompletion,
                    onLateCompletionFinished);

                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);

                win32Error = ErrorTimeout;
                return false;
            }
            finally
            {
                if (resources != null)
                {
                    resources.Dispose();
                }
                else
                {
                    if (outBuffer != IntPtr.Zero)
                        Marshal.FreeHGlobal(outBuffer);
                    if (inBuffer != IntPtr.Zero)
                        Marshal.FreeHGlobal(inBuffer);
                    if (overlappedPtr != IntPtr.Zero)
                        Marshal.FreeHGlobal(overlappedPtr);
                    if (eventRefAdded && waitEvent != null)
                        waitEvent.SafeWaitHandle.DangerousRelease();
                    waitEvent?.Dispose();
                    deviceHandle?.Dispose();
                }
            }
        }

        private static bool TryReadOutputResult(
            bool expectData,
            uint bytesReturned,
            IntPtr outBuffer,
            out uint result,
            out int win32Error)
        {
            if (expectData)
            {
                if (bytesReturned < sizeof(uint))
                {
                    result = 0;
                    win32Error = ErrorInvalidData;
                    return false;
                }

                result = unchecked((uint)Marshal.ReadInt32(outBuffer));
            }
            else
            {
                result = 0;
            }

            win32Error = 0;
            return true;
        }

        private static void TransferToLateCompletion(
            IBtIoctlApi api,
            OverlappedIoctlResources resources,
            Action<OverlappedIoctlResources>? onTransferred,
            Action<OverlappedIoctlResources>? onCompleted)
        {
            onTransferred?.Invoke(resources);

            RegisteredWaitHandle? registeredWait = null;
            object registrationLock = new object();
            bool completed = false;

            void CompleteCleanup()
            {
                RegisteredWaitHandle? handleToUnregister = null;
                lock (registrationLock)
                {
                    if (completed)
                        return;
                    completed = true;
                    handleToUnregister = registeredWait;
                    registeredWait = null;
                }

                handleToUnregister?.Unregister(null);
                try
                {
                    _ = api.GetOverlappedResult(
                        resources.DeviceHandle,
                        resources.OverlappedPtr,
                        out _,
                        bWait: false,
                        out _);
                }
                finally
                {
                    resources.Dispose();
                    onCompleted?.Invoke(resources);
                }
            }

            RegisteredWaitHandle handle = ThreadPool.RegisterWaitForSingleObject(
                resources.WaitEvent,
                (_, _) => CompleteCleanup(),
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: true);

            lock (registrationLock)
            {
                if (completed)
                {
                    handle.Unregister(null);
                }
                else
                {
                    registeredWait = handle;
                }
            }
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

        public static async Task<HapticActuationStatus> ActuateWithStatusAsync(
            uint feedbackClick,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            HapticActuationStatus btStatus = await Task.Run(
                () => BtDevice.ActuateWithStatus(feedbackClick, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            if (btStatus == HapticActuationStatus.Succeeded)
                return HapticActuationStatus.Succeeded;

            cancellationToken.ThrowIfCancellationRequested();

            HapticActuationStatus usbStatus = await UsbDevice.ActuateWithStatusAsync(
                feedbackClick,
                cancellationToken).ConfigureAwait(false);
            return CombineStatuses(btStatus, usbStatus);
        }

        public static HapticActuationStatus ActuateWithStatus(
            uint feedbackClick,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            HapticActuationStatus btStatus = BtDevice.ActuateWithStatus(feedbackClick, cancellationToken);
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
