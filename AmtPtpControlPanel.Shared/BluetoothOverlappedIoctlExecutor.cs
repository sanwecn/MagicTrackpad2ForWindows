using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace AmtPtpControlPanel.Shared
{
    public sealed partial class BluetoothDeviceClient
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        private const int ERROR_IO_PENDING = 997;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeOverlappedData
        {
            public IntPtr Internal;
            public IntPtr InternalHigh;
            public uint Offset;
            public uint OffsetHigh;
            public IntPtr EventHandle;
        }

        private struct OverlappedBuffers
        {
            public IntPtr Overlapped;
            public IntPtr InBuffer;
            public uint InBufferSize;
            public IntPtr OutBuffer;
            public uint OutBufferSize;

            public void Free()
            {
                if (OutBuffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(OutBuffer);
                if (InBuffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(InBuffer);
                if (Overlapped != IntPtr.Zero)
                    Marshal.FreeHGlobal(Overlapped);
            }
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern SafeFileHandle CreateFile(
            string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
            uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice, uint dwIoControlCode, IntPtr lpInBuffer, uint nInBufferSize,
            IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetOverlappedResult(
            SafeFileHandle hFile, IntPtr lpOverlapped, out uint lpNumberOfBytesTransferred, bool bWait);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(SafeFileHandle hFile, IntPtr lpOverlapped);

        private sealed class Win32NativeOverlappedIoctlApi : INativeOverlappedIoctlApi
        {
            public static readonly Win32NativeOverlappedIoctlApi Instance = new Win32NativeOverlappedIoctlApi();

            public SafeFileHandle CreateFile(
                string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
                uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile, out int win32Error)
            {
                SafeFileHandle handle = BluetoothDeviceClient.CreateFile(
                    lpFileName, dwDesiredAccess, dwShareMode, lpSecurityAttributes,
                    dwCreationDisposition, dwFlagsAndAttributes, hTemplateFile);
                win32Error = handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
                return handle;
            }

            public ManualResetEvent CreateWaitEvent()
            {
                return new ManualResetEvent(false);
            }

            public bool DeviceIoControl(
                SafeFileHandle hDevice, uint dwIoControlCode, IntPtr lpInBuffer, uint nInBufferSize,
                IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped, out int win32Error)
            {
                bool success = BluetoothDeviceClient.DeviceIoControl(
                    hDevice, dwIoControlCode, lpInBuffer, nInBufferSize,
                    lpOutBuffer, nOutBufferSize, out lpBytesReturned, lpOverlapped);
                win32Error = success ? 0 : Marshal.GetLastWin32Error();
                return success;
            }

            public bool GetOverlappedResult(
                SafeFileHandle hFile, IntPtr lpOverlapped, out uint lpNumberOfBytesTransferred,
                bool bWait, out int win32Error)
            {
                bool success = BluetoothDeviceClient.GetOverlappedResult(
                    hFile, lpOverlapped, out lpNumberOfBytesTransferred, bWait);
                win32Error = success ? 0 : Marshal.GetLastWin32Error();
                return success;
            }

            public bool CancelIoEx(SafeFileHandle hFile, IntPtr lpOverlapped)
            {
                return BluetoothDeviceClient.CancelIoEx(hFile, lpOverlapped);
            }
        }

        internal static IoctlResult CreateSuccessResult(bool expectData, IntPtr pOutBuffer, uint bytesReturned)
        {
            if (!expectData)
                return new IoctlResult(true, 0u, 0, false, DeviceIpcFailureKind.None);

            if (bytesReturned < sizeof(uint) || pOutBuffer == IntPtr.Zero)
                return new IoctlResult(false, 0u, IoctlResult.ErrorInvalidData, false, DeviceIpcFailureKind.DeviceError);

            uint value = (uint)Marshal.ReadInt32(pOutBuffer);
            return new IoctlResult(true, value, 0, false, DeviceIpcFailureKind.None);
        }

        internal static IBluetoothIoctlExecutor CreateOverlappedExecutor(INativeOverlappedIoctlApi nativeApi)
        {
            if (nativeApi == null)
                throw new ArgumentNullException(nameof(nativeApi));

            return new Win32BluetoothIoctlExecutor(nativeApi);
        }

        private sealed class PendingOverlappedIoctl
        {
            private readonly object _sync = new object();
            private readonly INativeOverlappedIoctlApi _nativeApi;
            private readonly SafeFileHandle _hDevice;
            private readonly ManualResetEvent _waitEvent;
            private readonly OverlappedBuffers _buffers;
            private readonly bool _expectData;
            private readonly CancellationToken _cancellationToken;
            private readonly TaskCompletionSource<IoctlResult> _tcs;
            private readonly RegisteredWaitHandle _waitHandle;
            private readonly CancellationTokenRegistration _cancelRegistration;
            private bool _cleanedUp;

            public PendingOverlappedIoctl(
                INativeOverlappedIoctlApi nativeApi, SafeFileHandle hDevice, ManualResetEvent waitEvent,
                OverlappedBuffers buffers, bool expectData, CancellationToken cancellationToken)
            {
                _nativeApi = nativeApi;
                _hDevice = hDevice;
                _waitEvent = waitEvent;
                _buffers = buffers;
                _expectData = expectData;
                _cancellationToken = cancellationToken;
                _tcs = new TaskCompletionSource<IoctlResult>(TaskCreationOptions.RunContinuationsAsynchronously);

                lock (_sync)
                {
                    _waitHandle = ThreadPool.RegisterWaitForSingleObject(
                        _waitEvent,
                        (state, timedOut) => OnWaitCompleted(),
                        null,
                        Timeout.Infinite,
                        true);
                }

                _cancelRegistration = _cancellationToken.Register(OnCancelled);
            }

            public Task<IoctlResult> Task { get { return _tcs.Task; } }

            private void OnCancelled()
            {
                lock (_sync)
                {
                    if (!_cleanedUp && !_hDevice.IsClosed && !_hDevice.IsInvalid)
                    {
                        try
                        {
                            _nativeApi.CancelIoEx(_hDevice, _buffers.Overlapped);
                        }
                        catch
                        {
                        }
                    }
                }

                _tcs.TrySetCanceled(_cancellationToken);
            }

            private void OnWaitCompleted()
            {
                IoctlResult? result = null;
                bool shouldSetCanceled = false;

                lock (_sync)
                {
                    if (_cleanedUp)
                        return;

                    _cleanedUp = true;

                    try
                    {
                        uint bytesReturned;
                        int win32Error;
                        if (_nativeApi.GetOverlappedResult(_hDevice, _buffers.Overlapped, out bytesReturned, false, out win32Error))
                        {
                            result = CreateSuccessResult(_expectData, _buffers.OutBuffer, bytesReturned);
                        }
                        else if (win32Error == IoctlResult.ErrorOperationAborted && _cancellationToken.IsCancellationRequested)
                        {
                            shouldSetCanceled = true;
                        }
                        else
                        {
                            result = new IoctlResult(false, 0u, win32Error, false);
                        }
                    }
                    catch (Exception ex)
                    {
                        result = IoctlResult.CreateDeviceError("Error: " + ex.Message);
                    }
                    finally
                    {
                        CleanupKernelResourcesLocked();
                    }
                }

                // Dispose registration outside _sync to avoid lock-order deadlocks with OnCancelled.
                try
                {
                    _cancelRegistration.Dispose();
                }
                catch
                {
                }

                if (shouldSetCanceled)
                    _tcs.TrySetCanceled(_cancellationToken);
                else if (result.HasValue)
                    _tcs.TrySetResult(result.Value);
            }

            private void CleanupKernelResourcesLocked()
            {
                try
                {
                    _waitHandle.Unregister(null);
                }
                catch
                {
                }

                _buffers.Free();
                _waitEvent.Dispose();
                _hDevice.Dispose();
            }
        }

        private sealed class Win32BluetoothIoctlExecutor : IBluetoothIoctlExecutor
        {
            public static readonly Win32BluetoothIoctlExecutor Instance =
                new Win32BluetoothIoctlExecutor(Win32NativeOverlappedIoctlApi.Instance);

            private readonly INativeOverlappedIoctlApi _nativeApi;

            public Win32BluetoothIoctlExecutor(INativeOverlappedIoctlApi nativeApi)
            {
                _nativeApi = nativeApi;
            }

            public Task<IoctlResult> ExecuteAsync(string devicePath, uint controlCode, bool expectData, CancellationToken cancellationToken)
            {
                return ExecuteAsync(devicePath, controlCode, 0u, false, expectData, cancellationToken);
            }

            public Task<IoctlResult> ExecuteAsync(string devicePath, uint controlCode, uint input, bool hasInput, bool expectData, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.Run(() => StartOverlappedIoctlAsync(devicePath, controlCode, input, hasInput, expectData, cancellationToken), cancellationToken);
            }

            private Task<IoctlResult> StartOverlappedIoctlAsync(
                string devicePath, uint controlCode, uint input, bool hasInput, bool expectData, CancellationToken cancellationToken)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    int openError;
                    SafeFileHandle hDevice = OpenDeviceHandle(devicePath, controlCode, out openError);
                    if (hDevice.IsInvalid)
                    {
                        hDevice.Dispose();
                        return Task.FromResult(new IoctlResult(false, 0u, openError, true));
                    }

                    return ExecuteOverlappedWithHandle(hDevice, controlCode, input, hasInput, expectData, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (cancellationToken.IsCancellationRequested)
                        throw new OperationCanceledException(cancellationToken);

                    return Task.FromResult(IoctlResult.CreateDeviceError("Error: " + ex.Message));
                }
            }

            private SafeFileHandle OpenDeviceHandle(string devicePath, uint controlCode, out int openError)
            {
                uint desiredAccess =
                    controlCode == IOCTL_GET_BATTERY &&
                    string.Equals(devicePath, DeviceIpcOptions.DefaultBluetoothBatteryDevicePath, StringComparison.OrdinalIgnoreCase)
                        ? GENERIC_READ
                        : (GENERIC_READ | GENERIC_WRITE);

                return _nativeApi.CreateFile(
                    devicePath, desiredAccess, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero,
                    OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero, out openError);
            }

            private Task<IoctlResult> ExecuteOverlappedWithHandle(
                SafeFileHandle hDevice, uint controlCode, uint input, bool hasInput, bool expectData, CancellationToken cancellationToken)
            {
                ManualResetEvent waitEvent;
                try
                {
                    waitEvent = _nativeApi.CreateWaitEvent();
                }
                catch
                {
                    hDevice.Dispose();
                    throw;
                }

                OverlappedBuffers buffers = default(OverlappedBuffers);
                bool ownershipTransferred = false;

                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    buffers = AllocateOverlappedBuffers(waitEvent, input, hasInput, expectData);
                    return DispatchOverlappedIoctl(hDevice, waitEvent, controlCode, buffers, expectData, cancellationToken, out ownershipTransferred);
                }
                finally
                {
                    if (!ownershipTransferred)
                    {
                        buffers.Free();
                        waitEvent.Dispose();
                        hDevice.Dispose();
                    }
                }
            }

            private static OverlappedBuffers AllocateOverlappedBuffers(ManualResetEvent waitEvent, uint input, bool hasInput, bool expectData)
            {
                OverlappedBuffers buffers = default(OverlappedBuffers);
                try
                {
                    buffers.Overlapped = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlappedData)));
                    NativeOverlappedData overlapped = new NativeOverlappedData
                    {
                        Internal = IntPtr.Zero,
                        InternalHigh = IntPtr.Zero,
                        Offset = 0u,
                        OffsetHigh = 0u,
                        EventHandle = waitEvent.SafeWaitHandle.DangerousGetHandle()
                    };
                    Marshal.StructureToPtr(overlapped, buffers.Overlapped, false);

                    if (hasInput)
                    {
                        buffers.InBufferSize = sizeof(uint);
                        buffers.InBuffer = Marshal.AllocHGlobal((int)buffers.InBufferSize);
                        Marshal.WriteInt32(buffers.InBuffer, unchecked((int)input));
                    }

                    if (expectData)
                    {
                        buffers.OutBufferSize = sizeof(uint);
                        buffers.OutBuffer = Marshal.AllocHGlobal((int)buffers.OutBufferSize);
                        Marshal.WriteInt32(buffers.OutBuffer, 0);
                    }

                    return buffers;
                }
                catch
                {
                    buffers.Free();
                    throw;
                }
            }

            private Task<IoctlResult> DispatchOverlappedIoctl(
                SafeFileHandle hDevice, ManualResetEvent waitEvent, uint controlCode,
                OverlappedBuffers buffers, bool expectData, CancellationToken cancellationToken, out bool ownershipTransferred)
            {
                ownershipTransferred = false;

                uint bytesReturned;
                int win32Error;
                bool success = _nativeApi.DeviceIoControl(
                    hDevice, controlCode, buffers.InBuffer, buffers.InBufferSize,
                    buffers.OutBuffer, buffers.OutBufferSize, out bytesReturned, buffers.Overlapped, out win32Error);

                if (success)
                    return Task.FromResult(CreateSuccessResult(expectData, buffers.OutBuffer, bytesReturned));

                if (win32Error == ERROR_IO_PENDING)
                {
                    PendingOverlappedIoctl pending = new PendingOverlappedIoctl(
                        _nativeApi, hDevice, waitEvent, buffers, expectData, cancellationToken);
                    ownershipTransferred = true;
                    return pending.Task;
                }

                return Task.FromResult(new IoctlResult(false, 0u, win32Error, false));
            }
        }
    }
}
