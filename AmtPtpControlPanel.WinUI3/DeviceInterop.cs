using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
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
        internal const int ErrorOperationAborted = 995;
        internal const int ErrorIoPending = 997;
        internal const int ErrorDeviceNotConnected = 1167;

        public static TransportResultKind ClassifyWin32Error(int errorCode)
        {
            return errorCode switch
            {
                ErrorFileNotFound or ErrorPathNotFound or ErrorBadNetpath or ErrorDevNotExist or ErrorDeviceNotConnected
                    => TransportResultKind.Absent,
                ErrorAccessDenied
                    => TransportResultKind.Denied,
                ErrorSemTimeout or ErrorPipeBusy or WaitTimeout or ErrorOperationAborted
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

            if (ex is TimeoutException or OperationCanceledException)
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
        private const int WaitSliceMs = 50;
        internal static readonly TimeSpan DefaultResponseTimeout = TimeSpan.FromMilliseconds(1500);

        internal const byte CmdReloadSettings = 0x00;
        internal const byte CmdGetBattery = 0x01;
        internal const byte CmdActuate = 0x02;

        internal const byte StatusOk = 0x00;
        internal const byte StatusFail = 0xFF;
        internal const byte StatusUnknown = 0xFE;

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        private const uint SECURITY_SQOS_PRESENT = 0x00100000;
        private const uint SECURITY_IDENTIFICATION = 0x00010000;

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
            return ReloadSettingsWithResult().Succeeded;
        }

        public static TransportResult ReloadSettingsWithResult(CancellationToken cancellationToken = default)
        {
            return ReloadSettingsAsync(cancellationToken).GetAwaiter().GetResult();
        }

        public static Task<TransportResult> ReloadSettingsAsync(CancellationToken cancellationToken = default)
        {
            return ReloadSettingsAsync(DefaultResponseTimeout, cancellationToken);
        }

        internal static async Task<TransportResult> ReloadSettingsAsync(TimeSpan responseTimeout, CancellationToken cancellationToken = default)
        {
            (TransportResult result, _) = await SendAsync(new[] { CmdReloadSettings }, responseTimeout, cancellationToken).ConfigureAwait(false);
            return result;
        }

        public static bool Actuate(uint strength)
        {
            return ActuateWithResult(strength).Succeeded;
        }

        public static TransportResult ActuateWithResult(uint strength, CancellationToken cancellationToken = default)
        {
            return ActuateAsync(strength, cancellationToken).GetAwaiter().GetResult();
        }

        public static Task<TransportResult> ActuateAsync(uint strength, CancellationToken cancellationToken = default)
        {
            return ActuateAsync(strength, DefaultResponseTimeout, cancellationToken);
        }

        internal static async Task<TransportResult> ActuateAsync(uint strength, TimeSpan responseTimeout, CancellationToken cancellationToken = default)
        {
            byte[] request = BuildActuateRequest(strength);
            (TransportResult result, _) = await SendAsync(request, responseTimeout, cancellationToken).ConfigureAwait(false);
            return result;
        }

        internal static byte[] BuildActuateRequest(uint strength)
        {
            return new[]
            {
                CmdActuate,
                (byte)(strength & 0xFF),
                (byte)((strength >> 8) & 0xFF),
                (byte)((strength >> 16) & 0xFF)
            };
        }

        public static bool GetBattery(out uint result)
        {
            (TransportResult status, byte payload) = SendAsync(new[] { CmdGetBattery }, DefaultResponseTimeout, CancellationToken.None).GetAwaiter().GetResult();
            if (status.Succeeded)
            {
                result = payload;
                return true;
            }

            result = 0;
            return false;
        }

        private static TransportResult OpenPipe(out SafePipeHandle? handle, CancellationToken cancellationToken)
        {
            handle = null;
            Stopwatch sw = Stopwatch.StartNew();

            while (true)
            {
                if (cancellationToken.IsCancellationRequested)
                    return new TransportResult(TransportResultKind.Timeout, "Timed out waiting for driver pipe.");

                // Identification allows the UMDF server to verify Admin/SYSTEM group membership
                // via ImpersonateNamedPipeClient + CheckTokenMembership while preventing any
                // server from using the client token to access securable objects.
                SafePipeHandle hPipe = CreateFileW(
                    PipePath,
                    GENERIC_READ | GENERIC_WRITE,
                    0,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION,
                    IntPtr.Zero);

                if (!hPipe.IsInvalid)
                {
                    if (!IsTrustedPipeServer(hPipe))
                    {
                        hPipe.Dispose();
                        return new TransportResult(TransportResultKind.Rejected, "Untrusted pipe server.");
                    }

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

                uint slice = (uint)Math.Min(remaining, WaitSliceMs);
                if (!WaitNamedPipeW(PipePath, slice))
                {
                    int waitErr = Marshal.GetLastWin32Error();
                    if (waitErr == TransportErrorClassifier.ErrorSemTimeout || waitErr == TransportErrorClassifier.WaitTimeout)
                        continue;

                    return TransportErrorClassifier.FromWin32Error(waitErr);
                }
            }
        }

        internal static async Task<(TransportResult Result, byte Payload)> ExchangeStreamAsync(
            Stream pipe,
            byte[] request,
            TimeSpan responseTimeout,
            CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
                return (new TransportResult(TransportResultKind.Timeout, "Timed out waiting for USB driver response."), 0);

            using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (responseTimeout != Timeout.InfiniteTimeSpan)
                linkedCts.CancelAfter(responseTimeout);

            try
            {
                // Send full request message in a single write (pipe is message-mode).
                await pipe.WriteAsync(request.AsMemory(), linkedCts.Token).ConfigureAwait(false);
                await pipe.FlushAsync(linkedCts.Token).ConfigureAwait(false);

                // Read 2-byte response [status][payload].
                byte[] response = new byte[2];
                int read = 0;
                while (read < response.Length)
                {
                    int n = await pipe.ReadAsync(response.AsMemory(read, response.Length - read), linkedCts.Token).ConfigureAwait(false);
                    if (n <= 0)
                        return (new TransportResult(TransportResultKind.Rejected, "Pipe closed before full response."), 0);
                    read += n;
                }

                byte status = response[0];
                byte payload = response[1];

                switch (status)
                {
                    case StatusOk:
                        return (new TransportResult(TransportResultKind.Succeeded), request.Length > 0 && request[0] == CmdGetBattery ? payload : (byte)0);
                    case StatusFail:
                        return (new TransportResult(TransportResultKind.Rejected, "Driver reported failure."), 0);
                    case StatusUnknown:
                        return (new TransportResult(TransportResultKind.Rejected, "Driver reported unknown command."), 0);
                    default:
                        return (new TransportResult(TransportResultKind.Rejected, $"Unexpected status 0x{status:X2}."), 0);
                }
            }
            catch (OperationCanceledException)
            {
                return (new TransportResult(TransportResultKind.Timeout, "Timed out waiting for USB driver response."), 0);
            }
            catch (Exception ex) when (linkedCts.IsCancellationRequested)
            {
                return (new TransportResult(TransportResultKind.Timeout, string.IsNullOrWhiteSpace(ex.Message) ? "Timed out waiting for USB driver response." : ex.Message), 0);
            }
            catch (Exception ex)
            {
                return (TransportErrorClassifier.FromException(ex), 0);
            }
        }

        private static async Task<(TransportResult Result, byte Payload)> SendAsync(
            byte[] request,
            TimeSpan responseTimeout,
            CancellationToken cancellationToken)
        {
            SafePipeHandle? hPipe = null;
            try
            {
                TransportResult openResult = OpenPipe(out hPipe, cancellationToken);
                if (!openResult.Succeeded || hPipe == null)
                    return (openResult, 0);

                await using NamedPipeClientStream pipe = new NamedPipeClientStream(PipeDirection.InOut, isAsync: true, isConnected: true, hPipe);
                // NamedPipeClientStream now owns hPipe.
                hPipe = null;

                return await ExchangeStreamAsync(pipe, request, responseTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return (TransportErrorClassifier.FromException(ex), 0);
            }
            finally
            {
                hPipe?.Dispose();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Win32Overlapped
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr EventHandle;
    }

    internal interface IBtControlDeviceApi
    {
        SafeFileHandle CreateControlDevice(string path, uint desiredAccess, uint shareMode, uint creationDisposition, uint flagsAndAttributes, out int lastError);

        unsafe bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint ioControlCode,
            void* inBuffer,
            uint inBufferSize,
            void* outBuffer,
            uint outBufferSize,
            out uint bytesReturned,
            Win32Overlapped* overlapped,
            ManualResetEvent waitEvent,
            out int lastError);

        unsafe bool GetOverlappedResult(
            SafeFileHandle hDevice,
            Win32Overlapped* overlapped,
            out uint bytesReturned,
            bool wait,
            out int lastError);

        unsafe bool CancelIoEx(
            SafeFileHandle hDevice,
            Win32Overlapped* overlapped,
            out int lastError);
    }

    /// <summary>
    /// Talks to the Bluetooth driver control device through overlapped DeviceIoControl.
    /// </summary>
    public static partial class BtDevice
    {
        private const string ControlDevicePath = @"\\.\AmtPtpControlDeviceUm";
        internal static readonly TimeSpan DefaultResponseTimeout = TimeSpan.FromMilliseconds(1500);
        private const int CancelDrainTimeoutMs = 100;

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
        internal const uint FILE_FLAG_OVERLAPPED = 0x40000000;

        private static readonly IBtControlDeviceApi NativeApi = new Win32BtControlDeviceApi();

        [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial SafeFileHandle CreateFile(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [LibraryImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool DeviceIoControlOverlapped(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            void* lpInBuffer,
            uint nInBufferSize,
            void* lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            Win32Overlapped* lpOverlapped);

        [LibraryImport("kernel32.dll", EntryPoint = "GetOverlappedResult", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool GetOverlappedResultNative(
            SafeFileHandle hDevice,
            Win32Overlapped* lpOverlapped,
            out uint lpNumberOfBytesTransferred,
            [MarshalAs(UnmanagedType.Bool)] bool bWait);

        [LibraryImport("kernel32.dll", EntryPoint = "CancelIoEx", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool CancelIoExNative(
            SafeFileHandle hDevice,
            Win32Overlapped* lpOverlapped);

        private sealed class Win32BtControlDeviceApi : IBtControlDeviceApi
        {
            public SafeFileHandle CreateControlDevice(string path, uint desiredAccess, uint shareMode, uint creationDisposition, uint flagsAndAttributes, out int lastError)
            {
                SafeFileHandle handle = CreateFile(
                    path,
                    desiredAccess,
                    shareMode,
                    IntPtr.Zero,
                    creationDisposition,
                    flagsAndAttributes,
                    IntPtr.Zero);
                lastError = handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
                return handle;
            }

            public unsafe bool DeviceIoControl(
                SafeFileHandle hDevice,
                uint ioControlCode,
                void* inBuffer,
                uint inBufferSize,
                void* outBuffer,
                uint outBufferSize,
                out uint bytesReturned,
                Win32Overlapped* overlapped,
                ManualResetEvent waitEvent,
                out int lastError)
            {
                bool ok = DeviceIoControlOverlapped(
                    hDevice,
                    ioControlCode,
                    inBuffer,
                    inBufferSize,
                    outBuffer,
                    outBufferSize,
                    out bytesReturned,
                    overlapped);
                lastError = ok ? 0 : Marshal.GetLastWin32Error();
                return ok;
            }

            public unsafe bool GetOverlappedResult(
                SafeFileHandle hDevice,
                Win32Overlapped* overlapped,
                out uint bytesReturned,
                bool wait,
                out int lastError)
            {
                bool ok = GetOverlappedResultNative(hDevice, overlapped, out bytesReturned, wait);
                lastError = ok ? 0 : Marshal.GetLastWin32Error();
                return ok;
            }

            public unsafe bool CancelIoEx(SafeFileHandle hDevice, Win32Overlapped* overlapped, out int lastError)
            {
                bool ok = CancelIoExNative(hDevice, overlapped);
                lastError = ok ? 0 : Marshal.GetLastWin32Error();
                return ok;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct OverlappedIoctlBlock
        {
            public Win32Overlapped Overlapped;
            public uint InValue;
            public uint OutValue;
        }

        public static bool SendIoctl(uint code)
        {
            return ExecuteIoctl(NativeApi, code, null, out _, false, DefaultResponseTimeout, CancellationToken.None).Succeeded;
        }

        public static bool SendIoctl(uint code, out uint result)
        {
            return ExecuteIoctl(NativeApi, code, null, out result, true, DefaultResponseTimeout, CancellationToken.None).Succeeded;
        }

        public static TransportResult ReloadSettingsWithResult(CancellationToken cancellationToken = default)
        {
            return ExecuteIoctl(NativeApi, IOCTL_RELOAD_SETTINGS, null, out _, false, DefaultResponseTimeout, cancellationToken);
        }

        public static Task<TransportResult> ReloadSettingsAsync(CancellationToken cancellationToken = default)
        {
            return Task.Run(() => ReloadSettingsWithResult(cancellationToken), CancellationToken.None);
        }

        public static bool Actuate(uint strength)
        {
            return ActuateWithResult(strength).Succeeded;
        }

        public static TransportResult ActuateWithResult(uint strength, CancellationToken cancellationToken = default)
        {
            return ExecuteIoctl(NativeApi, IOCTL_ACTUATE, strength, out _, false, DefaultResponseTimeout, cancellationToken);
        }

        public static Task<TransportResult> ActuateAsync(uint strength, CancellationToken cancellationToken = default)
        {
            return Task.Run(() => ActuateWithResult(strength, cancellationToken), CancellationToken.None);
        }

        internal static unsafe TransportResult ExecuteIoctl(
            IBtControlDeviceApi api,
            uint code,
            uint? input,
            out uint result,
            bool expectData,
            TimeSpan responseTimeout,
            CancellationToken cancellationToken)
        {
            result = 0;

            if (cancellationToken.IsCancellationRequested)
                return new TransportResult(TransportResultKind.Timeout, "Timed out waiting for Bluetooth driver response.");

            SafeFileHandle? hDevice = null;
            ManualResetEvent? waitEvent = null;
            OverlappedIoctlBlock* block = null;
            bool handedOffForDrain = false;

            try
            {
                hDevice = api.CreateControlDevice(
                    ControlDevicePath,
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    OPEN_EXISTING,
                    FILE_FLAG_OVERLAPPED,
                    out int openError);

                if (hDevice.IsInvalid)
                    return TransportErrorClassifier.FromWin32Error(openError);

                waitEvent = new ManualResetEvent(false);
                block = (OverlappedIoctlBlock*)NativeMemory.AllocZeroed((nuint)sizeof(OverlappedIoctlBlock));
                block->Overlapped.EventHandle = waitEvent.SafeWaitHandle.DangerousGetHandle();
                if (input.HasValue)
                    block->InValue = input.Value;

                void* inPtr = input.HasValue ? &block->InValue : null;
                uint inSize = input.HasValue ? sizeof(uint) : 0u;
                void* outPtr = expectData ? &block->OutValue : null;
                uint outSize = expectData ? sizeof(uint) : 0u;

                bool completedSync = api.DeviceIoControl(
                    hDevice,
                    code,
                    inPtr,
                    inSize,
                    outPtr,
                    outSize,
                    out uint bytesReturned,
                    &block->Overlapped,
                    waitEvent,
                    out int ioctlError);

                if (completedSync)
                {
                    if (expectData)
                    {
                        if (bytesReturned < sizeof(uint))
                            return new TransportResult(TransportResultKind.Rejected, $"Bluetooth driver returned short output ({bytesReturned} bytes; expected {sizeof(uint)}).");

                        result = block->OutValue;
                    }
                    return new TransportResult(TransportResultKind.Succeeded);
                }

                if (ioctlError != TransportErrorClassifier.ErrorIoPending)
                    return TransportErrorClassifier.FromWin32Error(ioctlError);

                int timeoutMs = responseTimeout == Timeout.InfiniteTimeSpan
                    ? Timeout.Infinite
                    : Math.Max(0, (int)Math.Min(int.MaxValue, responseTimeout.TotalMilliseconds));

                int signaled;
                if (cancellationToken.CanBeCanceled)
                {
                    signaled = WaitHandle.WaitAny(new[] { waitEvent, cancellationToken.WaitHandle }, timeoutMs);
                }
                else
                {
                    signaled = waitEvent.WaitOne(timeoutMs) ? 0 : WaitHandle.WaitTimeout;
                }

                if (signaled == 0)
                {
                    bool overlappedOk = api.GetOverlappedResult(hDevice, &block->Overlapped, out uint overlappedBytesReturned, wait: false, out int overlappedErr);
                    if (!overlappedOk)
                        return TransportErrorClassifier.FromWin32Error(overlappedErr);

                    if (expectData)
                    {
                        if (overlappedBytesReturned < sizeof(uint))
                            return new TransportResult(TransportResultKind.Rejected, $"Bluetooth driver returned short output ({overlappedBytesReturned} bytes; expected {sizeof(uint)}).");

                        result = block->OutValue;
                    }
                    return new TransportResult(TransportResultKind.Succeeded);
                }

                // Timed out or canceled: cancel the pending IRP and drain before freeing unmanaged memory.
                api.CancelIoEx(hDevice, &block->Overlapped, out _);

                if (waitEvent.WaitOne(CancelDrainTimeoutMs))
                {
                    api.GetOverlappedResult(hDevice, &block->Overlapped, out _, wait: false, out _);
                }
                else
                {
                    // IRP did not drain within the short grace window. Hand ownership of the
                    // unmanaged block, wait event, and device handle to a wait callback so memory
                    // is never freed while the kernel still references the OVERLAPPED structure.
                    SafeFileHandle drainDevice = hDevice;
                    ManualResetEvent drainEvent = waitEvent;
                    IntPtr drainBlockPtr = (IntPtr)block;
                    handedOffForDrain = true;

                    RegisteredWaitHandle? reg = null;
                    reg = ThreadPool.RegisterWaitForSingleObject(
                        drainEvent,
                        (_, _) =>
                        {
                            try
                            {
                                NativeMemory.Free((void*)drainBlockPtr);
                            }
                            finally
                            {
                                drainEvent.Dispose();
                                drainDevice.Dispose();
                                reg?.Unregister(null);
                            }
                        },
                        null,
                        Timeout.Infinite,
                        executeOnlyOnce: true);
                }

                return new TransportResult(TransportResultKind.Timeout, "Timed out waiting for Bluetooth driver response.");
            }
            catch (Exception ex)
            {
                return TransportErrorClassifier.FromException(ex);
            }
            finally
            {
                if (!handedOffForDrain)
                {
                    if (block != null)
                        NativeMemory.Free(block);
                    waitEvent?.Dispose();
                    hDevice?.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Coordinates USB and Bluetooth transport operations with independent per-transport deadlines.
    /// </summary>
    internal static class DeviceTransportCoordinator
    {
        public static readonly TimeSpan DefaultPerTransportTimeout = TimeSpan.FromMilliseconds(2000);

        public static Task<(TransportResult Usb, TransportResult Bt)> ReloadAllAsync(CancellationToken cancellationToken = default)
        {
            return ReloadAllAsync(
                ct => UsbDevice.ReloadSettingsAsync(ct),
                ct => BtDevice.ReloadSettingsAsync(ct),
                DefaultPerTransportTimeout,
                cancellationToken);
        }

        public static async Task<(TransportResult Usb, TransportResult Bt)> ReloadAllAsync(
            Func<CancellationToken, Task<TransportResult>> usbReload,
            Func<CancellationToken, Task<TransportResult>> btReload,
            TimeSpan perTransportTimeout,
            CancellationToken cancellationToken = default)
        {
            Task<TransportResult> usbTask = RunWithPerTransportTimeoutAsync(usbReload, perTransportTimeout, "USB", cancellationToken);
            Task<TransportResult> btTask = RunWithPerTransportTimeoutAsync(btReload, perTransportTimeout, "Bluetooth", cancellationToken);

            await Task.WhenAll(usbTask, btTask).ConfigureAwait(false);
            return (await usbTask.ConfigureAwait(false), await btTask.ConfigureAwait(false));
        }

        public static Task<(TransportResult Bt, TransportResult Usb)> ActuateAnyAsync(uint strength, CancellationToken cancellationToken = default)
        {
            return ActuateAnyAsync(
                ct => BtDevice.ActuateAsync(strength, ct),
                ct => UsbDevice.ActuateAsync(strength, ct),
                DefaultPerTransportTimeout,
                cancellationToken);
        }

        public static async Task<(TransportResult Bt, TransportResult Usb)> ActuateAnyAsync(
            Func<CancellationToken, Task<TransportResult>> btActuate,
            Func<CancellationToken, Task<TransportResult>> usbActuate,
            TimeSpan perTransportTimeout,
            CancellationToken cancellationToken = default)
        {
            TransportResult btResult = await RunWithPerTransportTimeoutAsync(btActuate, perTransportTimeout, "Bluetooth", cancellationToken).ConfigureAwait(false);
            if (btResult.Succeeded)
                return (btResult, new TransportResult(TransportResultKind.Absent));

            TransportResult usbResult = await RunWithPerTransportTimeoutAsync(usbActuate, perTransportTimeout, "USB", cancellationToken).ConfigureAwait(false);
            return (btResult, usbResult);
        }

        private static async Task<TransportResult> RunWithPerTransportTimeoutAsync(
            Func<CancellationToken, Task<TransportResult>> operation,
            TimeSpan perTransportTimeout,
            string transportName,
            CancellationToken cancellationToken)
        {
            using CancellationTokenSource perTransportCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (perTransportTimeout != Timeout.InfiniteTimeSpan)
                perTransportCts.CancelAfter(perTransportTimeout);

            try
            {
                return await operation(perTransportCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new TransportResult(TransportResultKind.Timeout, $"Timed out waiting for {transportName} driver response.");
            }
            catch (Exception ex)
            {
                return TransportErrorClassifier.FromException(ex);
            }
        }
    }
}
