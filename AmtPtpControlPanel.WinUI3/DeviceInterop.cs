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
    public enum TransportReloadStatus
    {
        NotAttempted = 0,
        Succeeded = 1,
        NotPresent = 2,
        Failed = 3
    }

    public readonly struct TransportReloadResult
    {
        public TransportReloadStatus Status { get; }
        public int? ErrorCode { get; }
        public string? Detail { get; }

        public TransportReloadResult(TransportReloadStatus status, int? errorCode = null, string? detail = null)
        {
            Status = status;
            ErrorCode = errorCode;
            Detail = detail;
        }

        public static TransportReloadResult NotAttempted() =>
            new TransportReloadResult(TransportReloadStatus.NotAttempted);

        public static TransportReloadResult Succeeded() =>
            new TransportReloadResult(TransportReloadStatus.Succeeded);

        public static TransportReloadResult NotPresent(string? detail = null, int? errorCode = null) =>
            new TransportReloadResult(TransportReloadStatus.NotPresent, errorCode, detail);

        public static TransportReloadResult Failed(string? detail = null, int? errorCode = null) =>
            new TransportReloadResult(TransportReloadStatus.Failed, errorCode, detail);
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

        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int ErrorAccessDenied = 5;
        private const int ErrorTimeout = 1460;
        private const int ConnectTimeoutMs = 250;

        internal static readonly TimeSpan DefaultReloadTimeout = TimeSpan.FromSeconds(3);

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
            return ReloadSettingsWithResult().Status == TransportReloadStatus.Succeeded;
        }

        public static TransportReloadResult ReloadSettingsWithResult()
        {
            return ReloadSettingsWithResult(DefaultReloadTimeout);
        }

        internal static TransportReloadResult ReloadSettingsWithResult(TimeSpan timeout)
        {
            try
            {
                // Identification allows the UMDF server to verify Admin/SYSTEM group membership
                // via ImpersonateNamedPipeClient + CheckTokenMembership while preventing any
                // server from using the client token to access securable objects.
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(
                    ".",
                    PipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous,
                    TokenImpersonationLevel.Identification))
                {
                    try
                    {
                        pipe.Connect(ConnectTimeoutMs);
                    }
                    catch (Exception ex)
                    {
                        return ClassifyConnectException(ex);
                    }

                    if (!IsTrustedPipeServer(pipe.SafePipeHandle))
                        return TransportReloadResult.Failed("Untrusted pipe server.");

                    return ReloadSettingsFromStream(pipe, timeout);
                }
            }
            catch (Exception ex)
            {
                return TransportReloadResult.Failed($"Error: {ex.Message}");
            }
        }

        internal static TransportReloadResult ReloadSettingsFromStream(Stream stream, TimeSpan timeout)
        {
            if (timeout <= TimeSpan.Zero)
                return TransportReloadResult.Failed("Timed out waiting for USB driver reload response.", ErrorTimeout);

            try
            {
                byte[] response = ExchangeCommandWithTimeout(stream, CmdReloadSettings, timeout);
                return ClassifyReloadResponse(response[0]);
            }
            catch (TimeoutException)
            {
                return TransportReloadResult.Failed("Timed out waiting for USB driver reload response.", ErrorTimeout);
            }
            catch (Exception ex)
            {
                return TransportReloadResult.Failed($"Error: {ex.Message}");
            }
        }

        internal static TransportReloadResult ClassifyConnectException(Exception ex)
        {
            if (ex is TimeoutException)
                return TransportReloadResult.NotPresent("USB driver pipe not present.");

            if (ex is FileNotFoundException)
                return TransportReloadResult.NotPresent("USB driver pipe not present.", ErrorFileNotFound);

            if (ex is UnauthorizedAccessException)
                return TransportReloadResult.Failed("Access denied to USB driver pipe.", ErrorAccessDenied);

            if (ex is IOException ioEx)
            {
                int win32Code = ioEx.HResult & 0xFFFF;
                if (win32Code == ErrorFileNotFound || win32Code == ErrorPathNotFound)
                    return TransportReloadResult.NotPresent("USB driver pipe not present.", win32Code);

                return TransportReloadResult.Failed($"Error connecting to USB driver pipe: {ioEx.Message}", win32Code);
            }

            return TransportReloadResult.Failed($"Error connecting to USB driver pipe: {ex.Message}");
        }

        internal static TransportReloadResult ClassifyReloadResponse(byte status)
        {
            switch (status)
            {
                case StatusOk:
                    return TransportReloadResult.Succeeded();
                case StatusFail:
                    return TransportReloadResult.Failed("Driver reported failure.");
                case StatusUnknown:
                    return TransportReloadResult.Failed("Driver reported unknown command.");
                default:
                    return TransportReloadResult.Failed($"Unexpected status 0x{status:X2}.");
            }
        }

        public static bool GetBattery(out uint result)
        {
            object? r = Send(CmdGetBattery);
            if (r is uint value)
            {
                result = value;
                return true;
            }

            result = 0;
            return false;
        }

        private static object? Send(byte cmd)
        {
            try
            {
                // Identification allows the UMDF server to verify Admin/SYSTEM group membership
                // via ImpersonateNamedPipeClient + CheckTokenMembership while preventing any
                // server from using the client token to access securable objects.
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(
                    ".",
                    PipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous,
                    TokenImpersonationLevel.Identification))
                {
                    pipe.Connect(ConnectTimeoutMs);

                    if (!IsTrustedPipeServer(pipe.SafePipeHandle))
                        return "Untrusted pipe server.";

                    byte[] response = ExchangeCommandWithTimeout(pipe, cmd, DefaultReloadTimeout);
                    byte status = response[0];
                    byte payload = response[1];

                    switch (status)
                    {
                        case StatusOk:
                            return cmd == CmdGetBattery ? (object)(uint)payload : null;
                        case StatusFail:
                            return "Driver reported failure.";
                        case StatusUnknown:
                            return "Driver reported unknown command.";
                        default:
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

        private static byte[] ExchangeCommandWithTimeout(Stream stream, byte cmd, TimeSpan timeout)
        {
            using CancellationTokenSource cts = new CancellationTokenSource(timeout);
            using CancellationTokenRegistration cancelRegistration = cts.Token.Register(() =>
            {
                try
                {
                    stream.Dispose();
                }
                catch
                {
                    // Best-effort abort of pending pipe I/O.
                }
            });

            Task<byte[]> ioTask = ExchangeCommandAsync(stream, cmd, cts.Token);
            try
            {
                return ioTask.WaitAsync(cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                TryDisposeStream(stream);
                ObserveFaultedTask(ioTask);
                throw new TimeoutException("Timed out waiting for driver pipe.");
            }
            catch (ObjectDisposedException) when (cts.IsCancellationRequested)
            {
                TryDisposeStream(stream);
                ObserveFaultedTask(ioTask);
                throw new TimeoutException("Timed out waiting for driver pipe.");
            }
            catch (IOException) when (cts.IsCancellationRequested)
            {
                TryDisposeStream(stream);
                ObserveFaultedTask(ioTask);
                throw new TimeoutException("Timed out waiting for driver pipe.");
            }
        }

        private static void TryDisposeStream(Stream stream)
        {
            try
            {
                stream.Dispose();
            }
            catch
            {
                // Best-effort abort of pending pipe I/O.
            }
        }

        private static async Task<byte[]> ExchangeCommandAsync(Stream stream, byte cmd, CancellationToken cancellationToken)
        {
            byte[] command = new[] { cmd };
            await stream.WriteAsync(command, 0, 1, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

            byte[] response = new byte[2];
            int read = 0;
            while (read < response.Length)
            {
                int n = await stream.ReadAsync(response, read, response.Length - read, cancellationToken).ConfigureAwait(false);
                if (n <= 0)
                    throw new IOException("Pipe closed before full response.");
                read += n;
            }

            return response;
        }

        private static void ObserveFaultedTask(Task task)
        {
            _ = task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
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
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;

        internal static readonly TimeSpan DefaultReloadTimeout = TimeSpan.FromSeconds(3);
        private const int CancelWaitTimeoutMs = 250;

        private static int _activeOverlappedAllocations;
        private static int _activeEventHandleReferences;

        internal static int ActiveOverlappedAllocations => Volatile.Read(ref _activeOverlappedAllocations);
        internal static int ActiveEventHandleReferences => Volatile.Read(ref _activeEventHandleReferences);

        private sealed class OverlappedOperationState
        {
            private readonly ManualResetEvent _waitEvent;
            private readonly bool _eventRefAdded;
            private readonly object _registrationLock = new object();
            private IntPtr _overlapped;
            private RegisteredWaitHandle? _registeredWait;
            private bool _callbackInvoked;
            private int _cleanedUp;

            public ManualResetEvent WaitEvent => _waitEvent;
            public IntPtr OverlappedPtr => _overlapped;

            public OverlappedOperationState()
            {
                ManualResetEvent? waitEvent = null;
                bool eventRefAdded = false;
                IntPtr overlappedPtr = IntPtr.Zero;

                try
                {
                    waitEvent = new ManualResetEvent(false);
                    waitEvent.SafeWaitHandle.DangerousAddRef(ref eventRefAdded);
                    if (eventRefAdded)
                        Interlocked.Increment(ref _activeEventHandleReferences);

                    int overlappedSize = Marshal.SizeOf<NativeOverlapped>();
                    overlappedPtr = Marshal.AllocHGlobal(overlappedSize);
                    Interlocked.Increment(ref _activeOverlappedAllocations);

                    NativeOverlapped overlapped = new NativeOverlapped
                    {
                        EventHandle = waitEvent.SafeWaitHandle.DangerousGetHandle()
                    };
                    Marshal.StructureToPtr(overlapped, overlappedPtr, false);

                    _waitEvent = waitEvent;
                    _eventRefAdded = eventRefAdded;
                    _overlapped = overlappedPtr;
                }
                catch
                {
                    if (overlappedPtr != IntPtr.Zero)
                    {
                        Marshal.FreeHGlobal(overlappedPtr);
                        Interlocked.Decrement(ref _activeOverlappedAllocations);
                    }

                    if (waitEvent != null)
                    {
                        if (eventRefAdded)
                        {
                            waitEvent.SafeWaitHandle.DangerousRelease();
                            Interlocked.Decrement(ref _activeEventHandleReferences);
                        }

                        waitEvent.Dispose();
                    }

                    throw;
                }
            }

            public void CleanupOnce()
            {
                if (Interlocked.Exchange(ref _cleanedUp, 1) != 0)
                    return;

                IntPtr ptr = Interlocked.Exchange(ref _overlapped, IntPtr.Zero);
                if (ptr != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(ptr);
                    Interlocked.Decrement(ref _activeOverlappedAllocations);
                }

                if (_eventRefAdded)
                {
                    _waitEvent.SafeWaitHandle.DangerousRelease();
                    Interlocked.Decrement(ref _activeEventHandleReferences);
                }

                _waitEvent.Dispose();
            }

            public void TransferToLateCompletion()
            {
                RegisteredWaitHandle? waitToUnregister = null;
                bool shouldCleanupNow = false;

                lock (_registrationLock)
                {
                    _registeredWait = ThreadPool.RegisterWaitForSingleObject(
                        _waitEvent,
                        OnLateCompletion,
                        null,
                        Timeout.Infinite,
                        executeOnlyOnce: true);

                    if (_callbackInvoked)
                    {
                        waitToUnregister = _registeredWait;
                        _registeredWait = null;
                        shouldCleanupNow = true;
                    }
                }

                waitToUnregister?.Unregister(null);

                if (shouldCleanupNow)
                    CleanupOnce();
            }

            private void OnLateCompletion(object? state, bool timedOut)
            {
                RegisteredWaitHandle? waitToUnregister;

                lock (_registrationLock)
                {
                    _callbackInvoked = true;
                    waitToUnregister = _registeredWait;
                    _registeredWait = null;
                }

                if (waitToUnregister != null)
                {
                    waitToUnregister.Unregister(null);
                    CleanupOnce();
                }
            }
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

        private const int ERROR_FILE_NOT_FOUND = 2;
        private const int ERROR_PATH_NOT_FOUND = 3;
        private const int ERROR_ACCESS_DENIED = 5;
        internal const int ERROR_IO_PENDING = 997;
        internal const int ERROR_TIMEOUT = 1460;

        internal interface IBtOverlappedIoctlTransport
        {
            bool TryOpen(out IDisposable? handle, out int openError);
            bool TryStartIoctl(IDisposable handle, uint code, IntPtr overlapped, out int ioctlError);
            bool WaitForCompletion(WaitHandle waitHandle, TimeSpan timeout);
            bool TryGetOverlappedResult(IDisposable handle, IntPtr overlapped, out int resultError);
            void CancelIo(IDisposable handle, IntPtr overlapped);
        }

        private sealed class Win32BtOverlappedIoctlTransport : IBtOverlappedIoctlTransport
        {
            public static readonly Win32BtOverlappedIoctlTransport Instance = new Win32BtOverlappedIoctlTransport();

            public bool TryOpen(out IDisposable? handle, out int openError)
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
                    openError = Marshal.GetLastWin32Error();
                    hDevice.Dispose();
                    handle = null;
                    return false;
                }

                openError = 0;
                handle = hDevice;
                return true;
            }

            public bool TryStartIoctl(IDisposable handle, uint code, IntPtr overlapped, out int ioctlError)
            {
                bool success = DeviceIoControl(
                    (SafeFileHandle)handle,
                    code,
                    IntPtr.Zero,
                    0,
                    IntPtr.Zero,
                    0,
                    out _,
                    overlapped);

                ioctlError = success ? 0 : Marshal.GetLastWin32Error();
                return success;
            }

            public bool WaitForCompletion(WaitHandle waitHandle, TimeSpan timeout)
            {
                return waitHandle.WaitOne(timeout);
            }

            public bool TryGetOverlappedResult(IDisposable handle, IntPtr overlapped, out int resultError)
            {
                bool success = GetOverlappedResult(
                    (SafeFileHandle)handle,
                    overlapped,
                    out _,
                    false);

                resultError = success ? 0 : Marshal.GetLastWin32Error();
                return success;
            }

            public void CancelIo(IDisposable handle, IntPtr overlapped)
            {
                CancelIoEx((SafeFileHandle)handle, overlapped);
            }
        }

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

        public static bool SendIoctl(uint code)
        {
            return ExecuteIoctl(code, out _, false, out _);
        }

        public static bool SendIoctl(uint code, out uint result)
        {
            return ExecuteIoctl(code, out result, true, out _);
        }

        public static bool SendIoctl(uint code, out uint result, out bool accessDenied)
        {
            return ExecuteIoctl(code, out result, true, out accessDenied);
        }

        public static TransportReloadResult ReloadSettingsWithResult()
        {
            return SendIoctlWithResult(IOCTL_RELOAD_SETTINGS, DefaultReloadTimeout);
        }

        public static TransportReloadResult SendIoctlWithResult(uint code)
        {
            return SendIoctlWithResult(code, DefaultReloadTimeout);
        }

        internal static TransportReloadResult SendIoctlWithResult(uint code, TimeSpan timeout)
        {
            return SendIoctlWithResult(code, timeout, Win32BtOverlappedIoctlTransport.Instance);
        }

        internal static TransportReloadResult SendIoctlWithResult(
            uint code,
            TimeSpan timeout,
            IBtOverlappedIoctlTransport transport)
        {
            return SendIoctlWithResult(code, timeout, TimeSpan.FromMilliseconds(CancelWaitTimeoutMs), transport);
        }

        internal static TransportReloadResult SendIoctlWithResult(
            uint code,
            TimeSpan timeout,
            TimeSpan cancelGraceTimeout,
            IBtOverlappedIoctlTransport transport)
        {
            if (timeout <= TimeSpan.Zero)
                return TransportReloadResult.Failed("Timed out waiting for Bluetooth driver reload.", ERROR_TIMEOUT);

            IDisposable? handle = null;
            OverlappedOperationState? operationState = null;
            bool ioPending = false;
            bool ownershipTransferred = false;

            try
            {
                if (!transport.TryOpen(out handle, out int openError) || handle == null)
                    return ClassifyOpenError(openError);

                operationState = new OverlappedOperationState();

                if (transport.TryStartIoctl(handle, code, operationState.OverlappedPtr, out int ioctlError))
                    return TransportReloadResult.Succeeded();

                if (ioctlError != ERROR_IO_PENDING)
                    return ClassifyIoctlError(ioctlError);

                ioPending = true;

                if (transport.WaitForCompletion(operationState.WaitEvent, timeout))
                {
                    ioPending = false;
                    if (transport.TryGetOverlappedResult(handle, operationState.OverlappedPtr, out int resultError))
                        return TransportReloadResult.Succeeded();

                    return ClassifyIoctlError(resultError);
                }

                transport.CancelIo(handle, operationState.OverlappedPtr);
                if (transport.WaitForCompletion(operationState.WaitEvent, cancelGraceTimeout))
                {
                    ioPending = false;
                }
                else
                {
                    // Driver has not yet completed the cancelled IRP within the grace period.
                    // Hand off ownership so the OVERLAPPED buffer and event handle are cleaned
                    // up exactly once when the kernel signals late completion.
                    ownershipTransferred = true;
                    operationState.TransferToLateCompletion();
                }

                return TransportReloadResult.Failed("Timed out waiting for Bluetooth driver reload.", ERROR_TIMEOUT);
            }
            catch (Exception ex)
            {
                return TransportReloadResult.Failed($"Bluetooth IOCTL failed: {ex.Message}");
            }
            finally
            {
                handle?.Dispose();

                if (operationState != null && !ownershipTransferred)
                {
                    if (!ioPending)
                    {
                        operationState.CleanupOnce();
                    }
                    else
                    {
                        try
                        {
                            operationState.TransferToLateCompletion();
                        }
                        catch
                        {
                            // Keep OVERLAPPED and event handle pinned rather than risking kernel UAF.
                        }
                    }
                }
            }
        }

        internal static TransportReloadResult ClassifyOpenError(int win32Error)
        {
            if (win32Error == ERROR_FILE_NOT_FOUND || win32Error == ERROR_PATH_NOT_FOUND)
                return TransportReloadResult.NotPresent("Bluetooth control device not present.", win32Error);

            if (win32Error == ERROR_ACCESS_DENIED)
                return TransportReloadResult.Failed("Access denied to Bluetooth control device.", win32Error);

            return TransportReloadResult.Failed($"Failed to open Bluetooth control device (Win32 error {win32Error}).", win32Error);
        }

        internal static TransportReloadResult ClassifyIoctlError(int win32Error)
        {
            return TransportReloadResult.Failed($"Bluetooth driver rejected command (Win32 error {win32Error}).", win32Error);
        }

        private static bool ExecuteIoctl(uint code, out uint result, bool expectData, out bool accessDenied)
        {
            result = 0;
            accessDenied = false;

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
                accessDenied = Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED;
                return false;
            }

            if (expectData)
            {
                bool success = DeviceIoControl(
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

                return success;
            }

            return DeviceIoControl(
                hDevice,
                code,
                IntPtr.Zero,
                0,
                IntPtr.Zero,
                0,
                out _,
                IntPtr.Zero);
        }
    }
}
