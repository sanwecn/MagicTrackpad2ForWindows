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
        Error = 5,
        TimedOut = 6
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
    public static partial class UsbDevice
    {
        private const string PipeName = "AmtPtpControlPanelUsbUmInterface";

        private const byte CmdReloadSettings = 0x00;
        private const byte CmdGetBattery = 0x01;

        private const byte StatusOk = 0x00;
        private const byte StatusFail = 0xFF;
        private const byte StatusUnknown = 0xFE;

        public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromMilliseconds(250);
        public static readonly TimeSpan DefaultResponseTimeout = TimeSpan.FromMilliseconds(1000);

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
            return ReloadSettingsWithStatusAsync().GetAwaiter().GetResult();
        }

        public static DeviceQueryResult GetBatteryWithStatus()
        {
            return GetBatteryWithStatusAsync().GetAwaiter().GetResult();
        }

        public static Task<DeviceQueryResult> ReloadSettingsWithStatusAsync(
            CancellationToken cancellationToken = default)
        {
            return SendWithStatusAsync(
                CmdReloadSettings,
                DefaultResponseTimeout,
                cancellationToken,
                PipeName);
        }

        public static Task<DeviceQueryResult> GetBatteryWithStatusAsync(
            CancellationToken cancellationToken = default)
        {
            return SendWithStatusAsync(
                CmdGetBattery,
                DefaultResponseTimeout,
                cancellationToken,
                PipeName);
        }

        internal static Task<DeviceQueryResult> ReloadSettingsWithStatusAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken,
            string pipeName = PipeName,
            bool verifyServerIdentity = true)
        {
            return SendWithStatusAsync(CmdReloadSettings, timeout, cancellationToken, pipeName, verifyServerIdentity);
        }

        internal static Task<DeviceQueryResult> GetBatteryWithStatusAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken,
            string pipeName = PipeName,
            bool verifyServerIdentity = true)
        {
            return SendWithStatusAsync(CmdGetBattery, timeout, cancellationToken, pipeName, verifyServerIdentity);
        }

        internal static async Task<DeviceQueryResult> SendWithStatusAsync(
            byte cmd,
            TimeSpan timeout,
            CancellationToken cancellationToken,
            string pipeName = PipeName,
            bool verifyServerIdentity = true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using CancellationTokenSource deadlineCts =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadlineCts.CancelAfter(timeout);
            CancellationToken deadlineToken = deadlineCts.Token;

            bool connected = false;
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

                using (CancellationTokenSource connectCts =
                    CancellationTokenSource.CreateLinkedTokenSource(deadlineToken))
                {
                    if (DefaultConnectTimeout < timeout)
                        connectCts.CancelAfter(DefaultConnectTimeout);

                    await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);
                }

                connected = true;

                if (verifyServerIdentity && !IsTrustedPipeServer(pipe.SafePipeHandle))
                {
                    return new DeviceQueryResult(
                        DeviceQueryStatus.AccessDenied,
                        ErrorMessage: "Untrusted pipe server.");
                }

                // Send command byte.
                byte[] command = new[] { cmd };
                await pipe.WriteAsync(command.AsMemory(), deadlineToken).ConfigureAwait(false);
                await pipe.FlushAsync(deadlineToken).ConfigureAwait(false);

                // Read 2-byte response [status][payload].
                byte[] response = new byte[2];
                int read = 0;
                while (read < response.Length)
                {
                    int n = await pipe.ReadAsync(
                        response.AsMemory(read, response.Length - read),
                        deadlineToken).ConfigureAwait(false);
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
            catch (OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw;

                if (!connected)
                {
                    return new DeviceQueryResult(
                        DeviceQueryStatus.NotConnected,
                        ErrorMessage: "Timed out waiting for driver pipe.");
                }

                return new DeviceQueryResult(
                    DeviceQueryStatus.TimedOut,
                    ErrorMessage: "Timed out waiting for driver pipe response.");
            }
            catch (TimeoutException)
            {
                return new DeviceQueryResult(
                    connected ? DeviceQueryStatus.TimedOut : DeviceQueryStatus.NotConnected,
                    ErrorMessage: connected
                        ? "Timed out waiting for driver pipe response."
                        : "Timed out waiting for driver pipe.");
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
    public static partial class BtDevice
    {
        private const uint FILE_DEVICE_UNKNOWN = 0x00000022;
        private const uint METHOD_BUFFERED = 0;
        private const uint FILE_ANY_ACCESS = 0;

        internal const int ERROR_FILE_NOT_FOUND = 2;
        internal const int ERROR_PATH_NOT_FOUND = 3;
        internal const int ERROR_ACCESS_DENIED = 5;
        internal const int ERROR_NOT_READY = 21;
        internal const int ERROR_BAD_COMMAND = 22;
        internal const int ERROR_OPERATION_ABORTED = 995;
        internal const int ERROR_IO_PENDING = 997;
        internal const int ERROR_DEVICE_NOT_CONNECTED = 1167;

        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(1000);
        internal static readonly TimeSpan DefaultCancelDrainTimeout = TimeSpan.FromMilliseconds(50);

        private static readonly BtIoctlCoordinator DefaultCoordinator =
            new BtIoctlCoordinator(new Win32BtNativeIoctlFactory(), DefaultCancelDrainTimeout);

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
        private static partial bool GetOverlappedResult(
            SafeFileHandle hFile,
            IntPtr lpOverlapped,
            out uint lpNumberOfBytesTransferred,
            [MarshalAs(UnmanagedType.Bool)] bool bWait);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CancelIoEx(
            SafeFileHandle hFile,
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

        public static Task<DeviceQueryResult> ReloadSettingsWithStatusAsync(
            CancellationToken cancellationToken = default)
        {
            return SendIoctlWithStatusAsync(
                IOCTL_RELOAD_SETTINGS,
                expectData: false,
                DefaultTimeout,
                cancellationToken);
        }

        public static Task<DeviceQueryResult> GetBatteryWithStatusAsync(
            CancellationToken cancellationToken = default)
        {
            return SendIoctlWithStatusAsync(
                IOCTL_GET_BATTERY,
                expectData: true,
                DefaultTimeout,
                cancellationToken);
        }

        public static Task<DeviceQueryResult> SendIoctlWithStatusAsync(
            uint code,
            bool expectData = false,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            return DefaultCoordinator.SendIoctlAsync(
                code,
                expectData,
                timeout ?? DefaultTimeout,
                cancellationToken);
        }

        public static DeviceQueryResult SendIoctlWithStatus(uint code, bool expectData = false)
        {
            return SendIoctlWithStatusAsync(code, expectData, DefaultTimeout, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
        }

        public static DeviceQueryStatus MapWin32Error(int win32Error, bool fromCreateFile)
        {
            switch (win32Error)
            {
                case ERROR_NOT_READY:
                    return DeviceQueryStatus.WarmingUp;
                case ERROR_OPERATION_ABORTED:
                    return DeviceQueryStatus.TimedOut;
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

        internal enum NativeIoctlStartStatus
        {
            Completed = 0,
            Pending = 1,
            Failed = 2
        }

        internal readonly record struct NativeIoctlStartResult(
            NativeIoctlStartStatus Status,
            uint Value = 0,
            int Win32Error = 0,
            bool FromCreateFile = false,
            string? ErrorMessage = null);

        internal interface IBtNativeIoctlOperation : IDisposable
        {
            NativeIoctlStartResult Start(uint code, bool expectData);
            void Cancel();
            Task<NativeIoctlStartResult> WaitForCompletionAsync();
        }

        internal interface IBtNativeIoctlFactory
        {
            IBtNativeIoctlOperation CreateOperation();
        }

        /// <summary>
        /// Coordinates overlapped Bluetooth IOCTL execution with a single-flight native request
        /// gate so timed-out or stalled kernel calls cannot pile up across polls, while keeping
        /// native buffers alive until the kernel actually completes the I/O.
        /// </summary>
        internal sealed class BtIoctlCoordinator
        {
            private readonly IBtNativeIoctlFactory _factory;
            private readonly TimeSpan _cancelDrainTimeout;
            private readonly object _sync = new object();
            private bool _hasOutstandingRequest;

            public BtIoctlCoordinator(IBtNativeIoctlFactory factory, TimeSpan? cancelDrainTimeout = null)
            {
                _factory = factory ?? throw new ArgumentNullException(nameof(factory));
                _cancelDrainTimeout = cancelDrainTimeout ?? DefaultCancelDrainTimeout;
            }

            public bool HasOutstandingRequest
            {
                get
                {
                    lock (_sync)
                        return _hasOutstandingRequest;
                }
            }

            public async Task<DeviceQueryResult> SendIoctlAsync(
                uint code,
                bool expectData,
                TimeSpan timeout,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();

                lock (_sync)
                {
                    if (_hasOutstandingRequest)
                    {
                        return new DeviceQueryResult(
                            DeviceQueryStatus.TimedOut,
                            ErrorMessage: "Previous Bluetooth driver request is still pending.");
                    }

                    _hasOutstandingRequest = true;
                }

                IBtNativeIoctlOperation? operation = null;
                try
                {
                    operation = _factory.CreateOperation();
                }
                catch (Exception ex)
                {
                    ReleaseSlot();
                    return new DeviceQueryResult(DeviceQueryStatus.Error, ErrorMessage: ex.Message);
                }

                Task<DeviceQueryResult> lifecycleTask = RunOperationLifecycleAsync(operation, code, expectData);

                using CancellationTokenSource deadlineCts =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadlineCts.CancelAfter(timeout);

                using CancellationTokenRegistration cancelReg = deadlineCts.Token.Register(() =>
                {
                    try
                    {
                        operation.Cancel();
                    }
                    catch
                    {
                        // Best-effort cancellation of pending IOCTL.
                    }
                });

                try
                {
                    return await lifecycleTask.WaitAsync(deadlineCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        operation.Cancel();
                    }
                    catch
                    {
                        // Best-effort cancellation on shutdown.
                    }

                    ObserveFaults(lifecycleTask);
                    throw;
                }
                catch (OperationCanceledException)
                {
                    try
                    {
                        operation.Cancel();
                    }
                    catch
                    {
                        // Best-effort cancellation on timeout.
                    }

                    // Give a cancelable driver a brief bounded window to finish aborting
                    // so the single-flight slot is released before returning when possible.
                    if (_cancelDrainTimeout > TimeSpan.Zero && !lifecycleTask.IsCompleted)
                    {
                        try
                        {
                            using CancellationTokenSource drainCts =
                                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                            drainCts.CancelAfter(_cancelDrainTimeout);
                            await lifecycleTask.WaitAsync(drainCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            ObserveFaults(lifecycleTask);
                            throw;
                        }
                        catch
                        {
                            // Still pending in the driver; keep slot occupied until it finishes.
                        }
                    }

                    ObserveFaults(lifecycleTask);
                    return new DeviceQueryResult(
                        DeviceQueryStatus.TimedOut,
                        ErrorMessage: "Timed out waiting for Bluetooth driver response.");
                }
            }

            private async Task<DeviceQueryResult> RunOperationLifecycleAsync(
                IBtNativeIoctlOperation operation,
                uint code,
                bool expectData)
            {
                try
                {
                    NativeIoctlStartResult startResult = await Task.Run(
                        () => operation.Start(code, expectData),
                        CancellationToken.None).ConfigureAwait(false);

                    NativeIoctlStartResult finalResult = startResult.Status == NativeIoctlStartStatus.Pending
                        ? await operation.WaitForCompletionAsync().ConfigureAwait(false)
                        : startResult;

                    return MapNativeResult(finalResult);
                }
                catch (Exception ex)
                {
                    return new DeviceQueryResult(DeviceQueryStatus.Error, ErrorMessage: ex.Message);
                }
                finally
                {
                    try
                    {
                        operation.Dispose();
                    }
                    catch
                    {
                        // Never leave the single-flight slot stuck if cleanup fails.
                    }

                    ReleaseSlot();
                }
            }

            private void ReleaseSlot()
            {
                lock (_sync)
                    _hasOutstandingRequest = false;
            }

            private static DeviceQueryResult MapNativeResult(NativeIoctlStartResult result)
            {
                if (result.Status == NativeIoctlStartStatus.Completed)
                    return new DeviceQueryResult(DeviceQueryStatus.Ok, Value: result.Value);

                if (result.Win32Error != 0)
                {
                    return new DeviceQueryResult(
                        MapWin32Error(result.Win32Error, result.FromCreateFile),
                        Win32Error: result.Win32Error,
                        ErrorMessage: result.ErrorMessage);
                }

                return new DeviceQueryResult(
                    DeviceQueryStatus.Error,
                    ErrorMessage: result.ErrorMessage ?? "Bluetooth driver query failed.");
            }
        }

        internal interface IBtWin32Api
        {
            SafeFileHandle CreateFile(
                string lpFileName,
                uint dwDesiredAccess,
                uint dwShareMode,
                IntPtr lpSecurityAttributes,
                uint dwCreationDisposition,
                uint dwFlagsAndAttributes,
                IntPtr hTemplateFile,
                out int lastError);

            bool DeviceIoControl(
                SafeFileHandle hDevice,
                uint dwIoControlCode,
                IntPtr lpInBuffer,
                uint nInBufferSize,
                IntPtr lpOutBuffer,
                uint nOutBufferSize,
                out uint lpBytesReturned,
                IntPtr lpOverlapped,
                ManualResetEvent waitEvent,
                out int lastError);

            bool GetOverlappedResult(
                SafeFileHandle hFile,
                IntPtr lpOverlapped,
                out uint lpNumberOfBytesTransferred,
                bool bWait,
                out int lastError);

            bool CancelIoEx(
                SafeFileHandle hFile,
                IntPtr lpOverlapped);
        }

        private sealed class Win32BtApi : IBtWin32Api
        {
            public static readonly Win32BtApi Instance = new Win32BtApi();

            public SafeFileHandle CreateFile(
                string lpFileName,
                uint dwDesiredAccess,
                uint dwShareMode,
                IntPtr lpSecurityAttributes,
                uint dwCreationDisposition,
                uint dwFlagsAndAttributes,
                IntPtr hTemplateFile,
                out int lastError)
            {
                SafeFileHandle handle = BtDevice.CreateFile(
                    lpFileName,
                    dwDesiredAccess,
                    dwShareMode,
                    lpSecurityAttributes,
                    dwCreationDisposition,
                    dwFlagsAndAttributes,
                    hTemplateFile);
                lastError = handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
                return handle;
            }

            public bool DeviceIoControl(
                SafeFileHandle hDevice,
                uint dwIoControlCode,
                IntPtr lpInBuffer,
                uint nInBufferSize,
                IntPtr lpOutBuffer,
                uint nOutBufferSize,
                out uint lpBytesReturned,
                IntPtr lpOverlapped,
                ManualResetEvent waitEvent,
                out int lastError)
            {
                bool success = BtDevice.DeviceIoControl(
                    hDevice,
                    dwIoControlCode,
                    lpInBuffer,
                    nInBufferSize,
                    lpOutBuffer,
                    nOutBufferSize,
                    out lpBytesReturned,
                    lpOverlapped);
                lastError = success ? 0 : Marshal.GetLastWin32Error();
                return success;
            }

            public bool GetOverlappedResult(
                SafeFileHandle hFile,
                IntPtr lpOverlapped,
                out uint lpNumberOfBytesTransferred,
                bool bWait,
                out int lastError)
            {
                bool success = BtDevice.GetOverlappedResult(
                    hFile,
                    lpOverlapped,
                    out lpNumberOfBytesTransferred,
                    bWait);
                lastError = success ? 0 : Marshal.GetLastWin32Error();
                return success;
            }

            public bool CancelIoEx(SafeFileHandle hFile, IntPtr lpOverlapped)
            {
                return BtDevice.CancelIoEx(hFile, lpOverlapped);
            }
        }

        internal sealed class Win32BtNativeIoctlFactory : IBtNativeIoctlFactory
        {
            private readonly IBtWin32Api _win32Api;

            public Win32BtNativeIoctlFactory()
                : this(Win32BtApi.Instance)
            {
            }

            internal Win32BtNativeIoctlFactory(IBtWin32Api win32Api)
            {
                _win32Api = win32Api ?? throw new ArgumentNullException(nameof(win32Api));
            }

            public IBtNativeIoctlOperation CreateOperation() => new Win32BtNativeIoctlOperation(_win32Api);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct OVERLAPPED
        {
            public UIntPtr Internal;
            public UIntPtr InternalHigh;
            public uint Offset;
            public uint OffsetHigh;
            public IntPtr hEvent;
        }

        private sealed class Win32BtNativeIoctlOperation : IBtNativeIoctlOperation
        {
            private readonly IBtWin32Api _win32Api;
            private readonly object _lock = new object();
            private readonly TaskCompletionSource<NativeIoctlStartResult> _completionTcs =
                new TaskCompletionSource<NativeIoctlStartResult>(TaskCreationOptions.RunContinuationsAsynchronously);

            private SafeFileHandle? _hDevice;
            private ManualResetEvent? _waitEvent;
            private RegisteredWaitHandle? _registeredWait;
            private IntPtr _pOverlapped;
            private IntPtr _pOutBuffer;
            private bool _expectData;
            private bool _ioctlIssued;
            private bool _cancelRequested;
            private bool _disposed;

            public Win32BtNativeIoctlOperation(IBtWin32Api win32Api)
            {
                _win32Api = win32Api ?? throw new ArgumentNullException(nameof(win32Api));
            }

            public NativeIoctlStartResult Start(uint code, bool expectData)
            {
                lock (_lock)
                {
                    if (_cancelRequested || _disposed)
                    {
                        return new NativeIoctlStartResult(
                            NativeIoctlStartStatus.Failed,
                            Win32Error: ERROR_OPERATION_ABORTED);
                    }
                }

                SafeFileHandle hDevice = _win32Api.CreateFile(
                    @"\\.\AmtPtpControlDeviceUm",
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_OVERLAPPED,
                    IntPtr.Zero,
                    out int openError);

                if (hDevice.IsInvalid)
                {
                    hDevice.Dispose();
                    return new NativeIoctlStartResult(
                        NativeIoctlStartStatus.Failed,
                        Win32Error: openError,
                        FromCreateFile: true);
                }

                ManualResetEvent waitEvent = new ManualResetEvent(false);
                int overlappedSize = Marshal.SizeOf<OVERLAPPED>();
                IntPtr pOverlapped = Marshal.AllocHGlobal(overlappedSize);
                IntPtr pOutBuffer = IntPtr.Zero;

                try
                {
                    OVERLAPPED overlapped = new OVERLAPPED
                    {
                        hEvent = waitEvent.SafeWaitHandle.DangerousGetHandle()
                    };
                    Marshal.StructureToPtr(overlapped, pOverlapped, fDeleteOld: false);

                    uint outBufferSize = 0;
                    if (expectData)
                    {
                        outBufferSize = sizeof(uint);
                        pOutBuffer = Marshal.AllocHGlobal((int)outBufferSize);
                        Marshal.WriteInt32(pOutBuffer, 0);
                    }

                    lock (_lock)
                    {
                        _hDevice = hDevice;
                        _waitEvent = waitEvent;
                        _pOverlapped = pOverlapped;
                        _pOutBuffer = pOutBuffer;
                        _expectData = expectData;

                        if (_cancelRequested || _disposed)
                        {
                            return new NativeIoctlStartResult(
                                NativeIoctlStartStatus.Failed,
                                Win32Error: ERROR_OPERATION_ABORTED);
                        }

                        _ioctlIssued = true;
                    }

                    bool success = _win32Api.DeviceIoControl(
                        hDevice,
                        code,
                        IntPtr.Zero,
                        0,
                        pOutBuffer,
                        outBufferSize,
                        out uint bytesReturned,
                        pOverlapped,
                        waitEvent,
                        out int ioctlError);

                    if (success)
                    {
                        return CompleteWithBuffer(expectData, pOutBuffer, bytesReturned);
                    }

                    if (ioctlError != ERROR_IO_PENDING)
                    {
                        return new NativeIoctlStartResult(
                            NativeIoctlStartStatus.Failed,
                            Win32Error: ioctlError);
                    }

                    bool cancelAfterPending;
                    lock (_lock)
                    {
                        _registeredWait = ThreadPool.RegisterWaitForSingleObject(
                            waitEvent,
                            OnOverlappedSignaled,
                            state: null,
                            millisecondsTimeOutInterval: Timeout.Infinite,
                            executeOnlyOnce: true);

                        cancelAfterPending = _cancelRequested;
                    }

                    // If cancellation raced with DeviceIoControl entering the kernel, issue
                    // CancelIoEx now that the IRP is guaranteed to be pending.
                    if (cancelAfterPending)
                        Cancel();

                    return new NativeIoctlStartResult(NativeIoctlStartStatus.Pending);
                }
                catch (Exception ex)
                {
                    // Ensure resources created before storing into fields are not leaked.
                    lock (_lock)
                    {
                        if (_hDevice == null)
                            hDevice.Dispose();
                        if (_waitEvent == null)
                            waitEvent.Dispose();
                        if (_pOverlapped == IntPtr.Zero && pOverlapped != IntPtr.Zero)
                            Marshal.FreeHGlobal(pOverlapped);
                        if (_pOutBuffer == IntPtr.Zero && pOutBuffer != IntPtr.Zero)
                            Marshal.FreeHGlobal(pOutBuffer);
                    }

                    return new NativeIoctlStartResult(
                        NativeIoctlStartStatus.Failed,
                        ErrorMessage: ex.Message);
                }
            }

            public void Cancel()
            {
                lock (_lock)
                {
                    _cancelRequested = true;
                    if (_ioctlIssued && !_disposed &&
                        _hDevice != null && !_hDevice.IsInvalid && !_hDevice.IsClosed &&
                        _pOverlapped != IntPtr.Zero)
                    {
                        try
                        {
                            _win32Api.CancelIoEx(_hDevice, _pOverlapped);
                        }
                        catch
                        {
                            // Best-effort cancellation of pending IOCTL.
                        }
                    }
                }
            }

            public Task<NativeIoctlStartResult> WaitForCompletionAsync() => _completionTcs.Task;

            private void OnOverlappedSignaled(object? state, bool timedOut)
            {
                NativeIoctlStartResult result;
                lock (_lock)
                {
                    if (_disposed || _hDevice == null || _hDevice.IsInvalid || _hDevice.IsClosed || _pOverlapped == IntPtr.Zero)
                    {
                        result = new NativeIoctlStartResult(
                            NativeIoctlStartStatus.Failed,
                            Win32Error: ERROR_OPERATION_ABORTED);
                    }
                    else if (_win32Api.GetOverlappedResult(_hDevice, _pOverlapped, out uint bytesTransferred, bWait: false, out int err))
                    {
                        result = CompleteWithBuffer(_expectData, _pOutBuffer, bytesTransferred);
                    }
                    else
                    {
                        result = new NativeIoctlStartResult(
                            NativeIoctlStartStatus.Failed,
                            Win32Error: err);
                    }
                }

                _completionTcs.TrySetResult(result);
            }

            private static NativeIoctlStartResult CompleteWithBuffer(
                bool expectData,
                IntPtr pOutBuffer,
                uint bytesReturned)
            {
                if (!expectData)
                {
                    return new NativeIoctlStartResult(NativeIoctlStartStatus.Completed, Value: 0);
                }

                if (pOutBuffer == IntPtr.Zero || bytesReturned < sizeof(uint))
                {
                    return new NativeIoctlStartResult(
                        NativeIoctlStartStatus.Failed,
                        ErrorMessage: $"Bluetooth driver returned {bytesReturned} bytes; expected at least {sizeof(uint)} bytes.");
                }

                uint value = (uint)Marshal.ReadInt32(pOutBuffer);
                return new NativeIoctlStartResult(NativeIoctlStartStatus.Completed, Value: value);
            }

            public void Dispose()
            {
                lock (_lock)
                {
                    if (_disposed)
                        return;

                    _disposed = true;
                    _registeredWait?.Unregister(null);
                    _registeredWait = null;

                    _hDevice?.Dispose();
                    _hDevice = null;

                    _waitEvent?.Dispose();
                    _waitEvent = null;

                    if (_pOutBuffer != IntPtr.Zero)
                    {
                        Marshal.FreeHGlobal(_pOutBuffer);
                        _pOutBuffer = IntPtr.Zero;
                    }

                    if (_pOverlapped != IntPtr.Zero)
                    {
                        Marshal.FreeHGlobal(_pOverlapped);
                        _pOverlapped = IntPtr.Zero;
                    }
                }
            }
        }

        private static void ObserveFaults(Task task)
        {
            _ = task.ContinueWith(
                t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
