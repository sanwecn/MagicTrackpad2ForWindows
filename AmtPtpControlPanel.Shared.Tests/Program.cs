using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.Shared;
using Microsoft.Win32.SafeHandles;

namespace AmtPtpControlPanel.Shared.Tests
{
    internal static class Program
    {
        private static async Task<int> Main()
        {
#if TEST_LEGACY
            const string targetLabel = "Legacy (netstandard2.0 / C# 7.3)";
#else
            const string targetLabel = "Modern (net8.0 / C# 12 Nullable)";
#endif
            Console.WriteLine($"=== DeviceIpcClient Tests [{targetLabel}] ===");

            var tests = new List<(string Name, Func<Task> Run)>
            {
                ("Bluetooth: cooperative delayed transport times out at deadline", TestBluetoothCooperativeTimeoutAsync),
                ("Bluetooth: uncooperative stalled transport still honors deadline", TestBluetoothUncooperativeTimeoutAsync),
                ("Bluetooth: caller cancellation aborts promptly before deadline", TestBluetoothCallerCancellationAsync),
                ("Bluetooth: distinguishes disconnect, timeout, device error, and success", TestBluetoothFailureClassificationAsync),
                ("Bluetooth: immediate-success path validates bytesReturned (0/1/3/4 bytes)", TestBluetoothImmediateSuccessBytesReturnedAsync),
                ("Bluetooth: GetOverlappedResult path validates bytesReturned (0/1/3/4 bytes)", TestBluetoothOverlappedResultBytesReturnedAsync),
                ("Bluetooth: disposed CTS / ObjectDisposedException after ERROR_IO_PENDING preserves ownership and cleans up once", TestBluetoothOverlappedDisposedCtsBeforePendingConstructionAsync),
                ("Bluetooth: immediate waitEvent signal on ERROR_IO_PENDING disposes cancel registration without leak", TestBluetoothOverlappedImmediateSignalDisposesCancelRegistrationAsync),
                ("Bluetooth: SendIoctlAsync timeout defers deadlineCts disposal and cleans up late IRP once", TestBluetoothSendIoctlTimeoutDefersDeadlineCtsDisposalAndCleansUpOnceAsync),
                ("Bluetooth: prefers read-only battery device with GENERIC_READ and falls back to control device", TestBluetoothReadOnlyBatteryEndpointPreferenceAndFallbackAsync),
                ("Bluetooth: prefers actuation-only haptic device (allowed, denied, and fallback) while keeping reload privileged and battery read-only", TestBluetoothHapticEndpointAllowedDeniedAndFallbackAsync),
                ("USB: fake delayed stream times out on response and disposes stream", TestUsbDelayedStreamTimeoutAsync),
                ("USB: uncooperative delayed stream still honors read deadline", TestUsbUncooperativeStreamTimeoutAsync),
                ("USB: caller cancellation aborts delayed stream before read deadline", TestUsbCallerCancellationAsync),
                ("USB: distinguishes disconnect, timeout, device error, and chunked success", TestUsbFailureClassificationAsync),
                ("USB: prefers read-only battery pipe and falls back to control pipe", TestUsbReadOnlyBatteryPipePreferenceAndFallbackAsync),
                ("USB: trusted real NamedPipeServerStream wire protocol, stall timeout, and absent pipe disconnect", TestUsbRealNamedPipeAsync),
                ("USB: rejects untrusted pipe server owner before sending commands", TestUsbUntrustedPipeOwnerRejectedAsync),
                ("Combined ReloadSettings: stalled Bluetooth times out while USB succeeds", TestCombinedReloadWithStalledBluetoothAsync),
                ("Combined GetBattery: stalled Bluetooth falls back to USB within deadline", TestCombinedBatteryFallbackOnBluetoothTimeoutAsync),
                ("Combined GetBattery: distinguishes Bluetooth timeout from disconnect", TestCombinedBatteryTimeoutVsDisconnectAsync),
                ("Combined GetBattery: distinguishes USB timeout from disconnect", TestCombinedBatteryUsbTimeoutVsDisconnectAsync),
                ("Combined GetBattery: prefers Bluetooth without waiting on USB", TestCombinedBatteryBluetoothPriorityAsync),
                ("Actuate: sends BT IOCTL_PTPFILTER_ACTUATE with 4-byte strength and USB 4-byte CmdActuate frame", TestActuateWirePayloadsAsync),
                ("Actuate: busy #11 Bluetooth target returns bounded Busy without USB fallback", TestActuateBluetoothBusyBoundedAsync),
                ("Actuate: missing #11 Bluetooth target falls back to USB and returns bounded NoDevice when absent", TestActuateBluetoothMissingFallbackAsync)
            };

            int passed = 0;
            int failed = 0;

            foreach (var (name, run) in tests)
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    await run();
                    sw.Stop();
                    passed++;
                    Console.WriteLine($"  [PASS] {name} ({sw.ElapsedMilliseconds} ms)");
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    failed++;
                    Console.WriteLine($"  [FAIL] {name} ({sw.ElapsedMilliseconds} ms): {ex.Message}");
                    Console.Error.WriteLine($"::error::[{targetLabel}] [FAIL] {name} ({sw.ElapsedMilliseconds} ms): {ex.Message}");
                }
            }

            Console.WriteLine($"Result [{targetLabel}]: {passed}/{tests.Count} passed, {failed} failed.");
            return failed == 0 ? 0 : 1;
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException(message);
        }

        private sealed class FakeBluetoothExecutor : IBluetoothIoctlExecutor
        {
            private readonly Func<string, uint, uint, bool, bool, CancellationToken, Task<IoctlResult>> _handler;
            public int CallCount { get; private set; }
            public bool LastTokenWasCancelled { get; private set; }
            public string LastDevicePath { get; private set; } = string.Empty;
            public uint LastControlCode { get; private set; }
            public uint LastInput { get; private set; }
            public bool LastHasInput { get; private set; }

            public FakeBluetoothExecutor(Func<string, uint, bool, CancellationToken, Task<IoctlResult>> handler)
                : this((path, code, input, hasInput, expectData, ct) => handler(path, code, expectData, ct))
            {
            }

            public FakeBluetoothExecutor(Func<string, uint, uint, bool, bool, CancellationToken, Task<IoctlResult>> handler)
            {
                _handler = handler;
            }

            public Task<IoctlResult> ExecuteAsync(string devicePath, uint controlCode, bool expectData, CancellationToken cancellationToken)
            {
                return ExecuteAsync(devicePath, controlCode, 0u, false, expectData, cancellationToken);
            }

            public async Task<IoctlResult> ExecuteAsync(string devicePath, uint controlCode, uint input, bool hasInput, bool expectData, CancellationToken cancellationToken)
            {
                CallCount++;
                LastDevicePath = devicePath;
                LastControlCode = controlCode;
                LastInput = input;
                LastHasInput = hasInput;
                try
                {
                    return await _handler(devicePath, controlCode, input, hasInput, expectData, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    LastTokenWasCancelled = cancellationToken.IsCancellationRequested;
                }
            }
        }

        private sealed class FakeUsbPipeConnector : IUsbPipeConnector
        {
            private readonly Func<string, TimeSpan, CancellationToken, Task<Stream>> _handler;
            public int CallCount { get; private set; }

            public FakeUsbPipeConnector(Func<string, TimeSpan, CancellationToken, Task<Stream>> handler)
            {
                _handler = handler;
            }

            public Task<Stream> ConnectAsync(string pipeName, TimeSpan connectTimeout, CancellationToken cancellationToken)
            {
                CallCount++;
                return _handler(pipeName, connectTimeout, cancellationToken);
            }
        }

        private sealed class FakeDelayedPipeStream : Stream
        {
            private readonly TimeSpan _readDelay;
            private readonly byte[]? _responseBytes;
            private readonly bool _honorCancellation;
            private readonly bool _oneByteAtATime;
            private int _readOffset;

            public bool WasDisposed { get; private set; }
            public byte? LastCommand { get; private set; }
            public byte[]? LastWrittenBytes { get; private set; }

            public FakeDelayedPipeStream(
                TimeSpan readDelay,
                byte[]? responseBytes,
                bool honorCancellation = true,
                bool oneByteAtATime = false)
            {
                _readDelay = readDelay;
                _responseBytes = responseBytes;
                _honorCancellation = honorCancellation;
                _oneByteAtATime = oneByteAtATime;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override void Flush() { }
            public override Task FlushAsync(CancellationToken cancellationToken)
            {
                if (_honorCancellation)
                    cancellationToken.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (_honorCancellation)
                    cancellationToken.ThrowIfCancellationRequested();
                if (count > 0)
                {
                    LastCommand = buffer[offset];
                    LastWrittenBytes = new byte[count];
                    Array.Copy(buffer, offset, LastWrittenBytes, 0, count);
                }
                return Task.CompletedTask;
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (_readDelay > TimeSpan.Zero)
                {
                    if (_honorCancellation)
                        await Task.Delay(_readDelay, cancellationToken).ConfigureAwait(false);
                    else
                        await Task.Delay(_readDelay).ConfigureAwait(false);
                }

                if (_responseBytes == null || _readOffset >= _responseBytes.Length)
                    return 0;

                int toCopy = _oneByteAtATime ? 1 : Math.Min(count, _responseBytes.Length - _readOffset);
                Array.Copy(_responseBytes, _readOffset, buffer, offset, toCopy);
                _readOffset += toCopy;
                return toCopy;
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                WasDisposed = true;
                base.Dispose(disposing);
            }
        }

        private static async Task TestBluetoothCooperativeTimeoutAsync()
        {
            var executor = new FakeBluetoothExecutor(async (path, code, expectData, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                return new IoctlResult(true, 99u, 0, false);
            });

            var options = new DeviceIpcOptions { BluetoothTimeout = TimeSpan.FromMilliseconds(150) };
            var client = new BluetoothDeviceClient(options, executor);

            var sw = Stopwatch.StartNew();
            IoctlResult result = await client.GetBatteryAsync();
            sw.Stop();

            Assert(sw.ElapsedMilliseconds < 600, $"Expected timeout < 600ms, took {sw.ElapsedMilliseconds}ms");
            Assert(executor.LastTokenWasCancelled, "Expected deadline cancellation token to cancel in-flight IOCTL");
            Assert(!result.Success, "Expected timeout failure");
            Assert(result.TimedOut, "Expected TimedOut == true");
            Assert(!result.IsDisconnected, "Expected IsDisconnected == false");
            Assert(result.FailureKind == DeviceIpcFailureKind.TimedOut, $"Expected TimedOut, got {result.FailureKind}");
        }

        private static async Task TestBluetoothUncooperativeTimeoutAsync()
        {
            var executor = new FakeBluetoothExecutor(async (path, code, expectData, ct) =>
            {
                // Deliberately ignore ct to simulate a non-cooperative kernel stall.
                await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                return new IoctlResult(true, 55u, 0, false);
            });

            var options = new DeviceIpcOptions { BluetoothTimeout = TimeSpan.FromMilliseconds(150) };
            var client = new BluetoothDeviceClient(options, executor);

            var sw = Stopwatch.StartNew();
            IoctlResult result = await client.ReloadSettingsAsync();
            sw.Stop();

            Assert(sw.ElapsedMilliseconds < 600, $"Expected bounded timeout < 600ms, took {sw.ElapsedMilliseconds}ms");
            Assert(!result.Success, "Expected failure on uncooperative stall");
            Assert(result.TimedOut, "Expected TimedOut == true");
            Assert(!result.IsDisconnected, "Expected IsDisconnected == false");
            Assert(result.FailureKind == DeviceIpcFailureKind.TimedOut, $"Expected TimedOut, got {result.FailureKind}");
        }

        private static async Task TestBluetoothCallerCancellationAsync()
        {
            var executor = new FakeBluetoothExecutor(async (path, code, expectData, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                return new IoctlResult(true, 50u, 0, false);
            });

            var options = new DeviceIpcOptions { BluetoothTimeout = TimeSpan.FromSeconds(2) };
            var client = new BluetoothDeviceClient(options, executor);

            using var callerCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
            var sw = Stopwatch.StartNew();
            bool caughtCancellation = false;

            try
            {
                await client.GetBatteryAsync(callerCts.Token);
            }
            catch (OperationCanceledException)
            {
                caughtCancellation = true;
            }

            sw.Stop();
            Assert(caughtCancellation, "Expected OperationCanceledException on caller cancel");
            Assert(sw.ElapsedMilliseconds < 500, $"Expected prompt cancellation < 500ms, took {sw.ElapsedMilliseconds}ms");
        }

        private static async Task TestBluetoothFailureClassificationAsync()
        {
            var options = new DeviceIpcOptions { BluetoothTimeout = TimeSpan.FromMilliseconds(150) };

            var openFailClient = new BluetoothDeviceClient(options, new FakeBluetoothExecutor((p, c, e, ct) =>
                Task.FromResult(new IoctlResult(false, 0u, IoctlResult.ErrorFileNotFound, true))));
            IoctlResult openFail = await openFailClient.GetBatteryAsync();
            Assert(openFail.IsDisconnected && !openFail.TimedOut && openFail.FailureKind == DeviceIpcFailureKind.Disconnected,
                $"Expected Disconnected for open failure, got {openFail.FailureKind}");

            var disconnectedClient = new BluetoothDeviceClient(options, new FakeBluetoothExecutor((p, c, e, ct) =>
                Task.FromResult(new IoctlResult(false, 0u, IoctlResult.ErrorDeviceNotConnected, false))));
            IoctlResult disconnected = await disconnectedClient.GetBatteryAsync();
            Assert(disconnected.IsDisconnected && !disconnected.TimedOut && disconnected.FailureKind == DeviceIpcFailureKind.Disconnected,
                $"Expected Disconnected for ERROR_DEVICE_NOT_CONNECTED, got {disconnected.FailureKind}");

            var accessDeniedClient = new BluetoothDeviceClient(options, new FakeBluetoothExecutor((p, c, e, ct) =>
                Task.FromResult(new IoctlResult(false, 0u, IoctlResult.ErrorAccessDenied, true))));
            IoctlResult accessDenied = await accessDeniedClient.GetBatteryAsync();
            Assert(!accessDenied.IsDisconnected && !accessDenied.TimedOut && accessDenied.FailureKind == DeviceIpcFailureKind.DeviceError,
                $"Expected DeviceError for ERROR_ACCESS_DENIED, got {accessDenied.FailureKind}");

            var okClient = new BluetoothDeviceClient(options, new FakeBluetoothExecutor((p, c, e, ct) =>
                Task.FromResult(new IoctlResult(true, 83u, 0, false))));
            IoctlResult ok = await okClient.GetBatteryAsync();
            Assert(ok.Success && ok.Value == 83u && ok.FailureKind == DeviceIpcFailureKind.None,
                $"Expected Success=83, got Success={ok.Success}, Value={ok.Value}, Kind={ok.FailureKind}");
        }

        private sealed class FakeNativeOverlappedIoctlApi : BluetoothDeviceClient.INativeOverlappedIoctlApi
        {
            private const int ErrorIoPending = 997;

            private readonly bool _completePending;
            private readonly uint _bytesReturned;
            private readonly uint _payloadValue;
            private readonly Func<string, uint, int>? _openErrorResolver;
            private ManualResetEvent? _waitEvent;
            private string _lastOpenedFileName = string.Empty;

            public List<(string FileName, uint DesiredAccess)> OpenCalls { get; } = new List<(string FileName, uint DesiredAccess)>();
            public List<(string FileName, uint ControlCode)> IoctlCalls { get; } = new List<(string FileName, uint ControlCode)>();

            public FakeNativeOverlappedIoctlApi(
                bool completePending,
                uint bytesReturned,
                uint payloadValue,
                Func<string, uint, int>? openErrorResolver = null)
            {
                _completePending = completePending;
                _bytesReturned = bytesReturned;
                _payloadValue = payloadValue;
                _openErrorResolver = openErrorResolver;
            }

            public SafeFileHandle CreateFile(
                string lpFileName,
                uint dwDesiredAccess,
                uint dwShareMode,
                IntPtr lpSecurityAttributes,
                uint dwCreationDisposition,
                uint dwFlagsAndAttributes,
                IntPtr hTemplateFile,
                out int win32Error)
            {
                OpenCalls.Add((lpFileName, dwDesiredAccess));
                if (_openErrorResolver != null)
                {
                    int err = _openErrorResolver(lpFileName, dwDesiredAccess);
                    if (err != 0)
                    {
                        win32Error = err;
                        return new SafeFileHandle(new IntPtr(-1), ownsHandle: false);
                    }
                }
                win32Error = 0;
                _lastOpenedFileName = lpFileName;
                return new SafeFileHandle(new IntPtr(1), ownsHandle: false);
            }

            public ManualResetEvent CreateWaitEvent()
            {
                _waitEvent = new ManualResetEvent(false);
                return _waitEvent;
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
                out int win32Error)
            {
                IoctlCalls.Add((_lastOpenedFileName, dwIoControlCode));
                if (_completePending)
                {
                    lpBytesReturned = 0;
                    win32Error = ErrorIoPending;
                    ManualResetEvent? ev = _waitEvent;
                    Task.Run(() =>
                    {
                        Thread.Sleep(15);
                        if (lpOutBuffer != IntPtr.Zero && nOutBufferSize >= sizeof(uint))
                            Marshal.WriteInt32(lpOutBuffer, unchecked((int)_payloadValue));
                        ev?.Set();
                    });
                    return false;
                }

                if (lpOutBuffer != IntPtr.Zero && nOutBufferSize >= sizeof(uint))
                    Marshal.WriteInt32(lpOutBuffer, unchecked((int)_payloadValue));

                lpBytesReturned = _bytesReturned;
                win32Error = 0;
                return true;
            }

            public bool GetOverlappedResult(
                SafeFileHandle hFile,
                IntPtr lpOverlapped,
                out uint lpNumberOfBytesTransferred,
                bool bWait,
                out int win32Error)
            {
                lpNumberOfBytesTransferred = _bytesReturned;
                win32Error = 0;
                return true;
            }

            public bool CancelIoEx(SafeFileHandle hFile, IntPtr lpOverlapped)
            {
                return true;
            }
        }

        private static async Task TestBluetoothImmediateSuccessBytesReturnedAsync()
        {
            // Verify short responses are rejected before dereferencing the buffer (IntPtr.Zero would fault if read).
            foreach (uint shortLen in new uint[] { 0u, 1u, 3u })
            {
                IoctlResult directShort = BluetoothDeviceClient.CreateSuccessResult(true, IntPtr.Zero, shortLen);
                Assert(!directShort.Success && directShort.Value == 0u &&
                       directShort.Win32Error == IoctlResult.ErrorInvalidData &&
                       directShort.FailureKind == DeviceIpcFailureKind.DeviceError,
                    $"Expected direct short response ({shortLen} bytes) to be rejected with DeviceError, got Success={directShort.Success}, Value={directShort.Value}, Kind={directShort.FailureKind}");
            }

            IoctlResult directNoData = BluetoothDeviceClient.CreateSuccessResult(false, IntPtr.Zero, 0u);
            Assert(directNoData.Success && directNoData.Value == 0u && directNoData.FailureKind == DeviceIpcFailureKind.None,
                "Expected expectData=false with 0 bytes to succeed");

            var options = new DeviceIpcOptions { BluetoothTimeout = TimeSpan.FromMilliseconds(500) };

            foreach (uint shortLen in new uint[] { 0u, 1u, 3u })
            {
                var fakeApi = new FakeNativeOverlappedIoctlApi(completePending: false, bytesReturned: shortLen, payloadValue: 0x12345678u);
                var client = new BluetoothDeviceClient(options, BluetoothDeviceClient.CreateOverlappedExecutor(fakeApi));
                IoctlResult res = await client.GetBatteryAsync();

                Assert(!res.Success && res.Value == 0u && !res.TimedOut && !res.IsDisconnected &&
                       res.Win32Error == IoctlResult.ErrorInvalidData &&
                       res.FailureKind == DeviceIpcFailureKind.DeviceError,
                    $"Immediate-success {shortLen}-byte response should fail with DeviceError, got Success={res.Success}, Value={res.Value}, Win32={res.Win32Error}, Kind={res.FailureKind}");
            }

            var okApi = new FakeNativeOverlappedIoctlApi(completePending: false, bytesReturned: 4u, payloadValue: 82u);
            var okClient = new BluetoothDeviceClient(options, BluetoothDeviceClient.CreateOverlappedExecutor(okApi));
            IoctlResult okRes = await okClient.GetBatteryAsync();
            Assert(okRes.Success && okRes.Value == 82u && okRes.FailureKind == DeviceIpcFailureKind.None,
                $"Immediate-success 4-byte response should succeed with Value=82, got Success={okRes.Success}, Value={okRes.Value}, Kind={okRes.FailureKind}");

            var reloadApi = new FakeNativeOverlappedIoctlApi(completePending: false, bytesReturned: 0u, payloadValue: 0u);
            var reloadClient = new BluetoothDeviceClient(options, BluetoothDeviceClient.CreateOverlappedExecutor(reloadApi));
            IoctlResult reloadRes = await reloadClient.ReloadSettingsAsync();
            Assert(reloadRes.Success && reloadRes.Value == 0u && reloadRes.FailureKind == DeviceIpcFailureKind.None,
                $"Immediate-success reload (expectData=false, 0 bytes) should succeed, got Success={reloadRes.Success}, Kind={reloadRes.FailureKind}");
        }

        private static async Task TestBluetoothOverlappedResultBytesReturnedAsync()
        {
            var options = new DeviceIpcOptions { BluetoothTimeout = TimeSpan.FromMilliseconds(500) };

            foreach (uint shortLen in new uint[] { 0u, 1u, 3u })
            {
                var fakeApi = new FakeNativeOverlappedIoctlApi(completePending: true, bytesReturned: shortLen, payloadValue: 0x12345678u);
                var client = new BluetoothDeviceClient(options, BluetoothDeviceClient.CreateOverlappedExecutor(fakeApi));
                IoctlResult res = await client.GetBatteryAsync();

                Assert(!res.Success && res.Value == 0u && !res.TimedOut && !res.IsDisconnected &&
                       res.Win32Error == IoctlResult.ErrorInvalidData &&
                       res.FailureKind == DeviceIpcFailureKind.DeviceError,
                    $"GetOverlappedResult {shortLen}-byte response should fail with DeviceError, got Success={res.Success}, Value={res.Value}, Win32={res.Win32Error}, Kind={res.FailureKind}");
            }

            var okApi = new FakeNativeOverlappedIoctlApi(completePending: true, bytesReturned: 4u, payloadValue: 94u);
            var okClient = new BluetoothDeviceClient(options, BluetoothDeviceClient.CreateOverlappedExecutor(okApi));
            IoctlResult okRes = await okClient.GetBatteryAsync();
            Assert(okRes.Success && okRes.Value == 94u && okRes.FailureKind == DeviceIpcFailureKind.None,
                $"GetOverlappedResult 4-byte response should succeed with Value=94, got Success={okRes.Success}, Value={okRes.Value}, Kind={okRes.FailureKind}");

            var reloadApi = new FakeNativeOverlappedIoctlApi(completePending: true, bytesReturned: 0u, payloadValue: 0u);
            var reloadClient = new BluetoothDeviceClient(options, BluetoothDeviceClient.CreateOverlappedExecutor(reloadApi));
            IoctlResult reloadRes = await reloadClient.ReloadSettingsAsync();
            Assert(reloadRes.Success && reloadRes.Value == 0u && reloadRes.FailureKind == DeviceIpcFailureKind.None,
                $"GetOverlappedResult reload (expectData=false, 0 bytes) should succeed, got Success={reloadRes.Success}, Kind={reloadRes.FailureKind}");
        }

        private static async Task TestBluetoothReadOnlyBatteryEndpointPreferenceAndFallbackAsync()
        {
            const uint GenericRead = 0x80000000u;
            const uint GenericReadWrite = 0x80000000u | 0x40000000u;

            var options = new DeviceIpcOptions { BluetoothTimeout = TimeSpan.FromMilliseconds(500) };

            // 1) Primary read-only battery device succeeds and is opened with GENERIC_READ only.
            var primaryApi = new FakeNativeOverlappedIoctlApi(completePending: false, bytesReturned: 4u, payloadValue: 73u);
            var primaryClient = new BluetoothDeviceClient(options, BluetoothDeviceClient.CreateOverlappedExecutor(primaryApi));
            IoctlResult primaryRes = await primaryClient.GetBatteryAsync();
            Assert(primaryRes.Success && primaryRes.Value == 73u, $"Expected battery 73, got Success={primaryRes.Success}, Value={primaryRes.Value}");
            Assert(primaryApi.OpenCalls.Count == 1, $"Expected 1 CreateFile call, got {primaryApi.OpenCalls.Count}");
            Assert(string.Equals(primaryApi.OpenCalls[0].FileName, DeviceIpcOptions.DefaultBluetoothBatteryDevicePath, StringComparison.OrdinalIgnoreCase),
                $"Expected read-only battery device path, got '{primaryApi.OpenCalls[0].FileName}'");
            Assert(primaryApi.OpenCalls[0].DesiredAccess == GenericRead,
                $"Expected GENERIC_READ (0x{GenericRead:X8}) for battery device, got 0x{primaryApi.OpenCalls[0].DesiredAccess:X8}");

            // 2) Missing read-only battery device falls back to admin control device with GENERIC_READ | GENERIC_WRITE.
            var fallbackApi = new FakeNativeOverlappedIoctlApi(
                completePending: false,
                bytesReturned: 4u,
                payloadValue: 58u,
                openErrorResolver: (path, _) =>
                    string.Equals(path, DeviceIpcOptions.DefaultBluetoothBatteryDevicePath, StringComparison.OrdinalIgnoreCase)
                        ? IoctlResult.ErrorFileNotFound
                        : 0);
            var fallbackClient = new BluetoothDeviceClient(options, BluetoothDeviceClient.CreateOverlappedExecutor(fallbackApi));
            IoctlResult fallbackRes = await fallbackClient.GetBatteryAsync();
            Assert(fallbackRes.Success && fallbackRes.Value == 58u, $"Expected fallback battery 58, got Success={fallbackRes.Success}, Value={fallbackRes.Value}");
            Assert(fallbackApi.OpenCalls.Count == 2, $"Expected 2 CreateFile calls (primary + fallback), got {fallbackApi.OpenCalls.Count}");
            Assert(string.Equals(fallbackApi.OpenCalls[0].FileName, DeviceIpcOptions.DefaultBluetoothBatteryDevicePath, StringComparison.OrdinalIgnoreCase),
                $"Expected first attempt to target battery device, got '{fallbackApi.OpenCalls[0].FileName}'");
            Assert(string.Equals(fallbackApi.OpenCalls[1].FileName, DeviceIpcOptions.DefaultBluetoothDevicePath, StringComparison.OrdinalIgnoreCase),
                $"Expected fallback attempt to target control device, got '{fallbackApi.OpenCalls[1].FileName}'");
            Assert(fallbackApi.OpenCalls[1].DesiredAccess == GenericReadWrite,
                $"Expected GENERIC_READ|GENERIC_WRITE (0x{GenericReadWrite:X8}) for control device, got 0x{fallbackApi.OpenCalls[1].DesiredAccess:X8}");

            // 3) ReloadSettingsAsync targets the admin control device directly and never reaches the read-only battery device.
            var reloadApi = new FakeNativeOverlappedIoctlApi(completePending: false, bytesReturned: 0u, payloadValue: 0u);
            var reloadClient = new BluetoothDeviceClient(options, BluetoothDeviceClient.CreateOverlappedExecutor(reloadApi));
            IoctlResult reloadRes = await reloadClient.ReloadSettingsAsync();
            Assert(reloadRes.Success, "Expected ReloadSettingsAsync to succeed");
            Assert(reloadApi.OpenCalls.Count == 1, $"Expected 1 CreateFile call for reload, got {reloadApi.OpenCalls.Count}");
            Assert(string.Equals(reloadApi.OpenCalls[0].FileName, DeviceIpcOptions.DefaultBluetoothDevicePath, StringComparison.OrdinalIgnoreCase),
                $"Expected reload to target control device, got '{reloadApi.OpenCalls[0].FileName}'");
            Assert(reloadApi.OpenCalls[0].DesiredAccess == GenericReadWrite,
                $"Expected GENERIC_READ|GENERIC_WRITE for reload, got 0x{reloadApi.OpenCalls[0].DesiredAccess:X8}");
            Assert(reloadApi.IoctlCalls.Count == 1 &&
                   string.Equals(reloadApi.IoctlCalls[0].FileName, DeviceIpcOptions.DefaultBluetoothDevicePath, StringComparison.OrdinalIgnoreCase) &&
                   reloadApi.IoctlCalls[0].ControlCode == BluetoothDeviceClient.IOCTL_RELOAD_SETTINGS,
                "Expected IOCTL_RELOAD_SETTINGS to be dispatched only to the admin control device");

            // 4) Even when the admin control device is absent, ReloadSettingsAsync never falls back to the read-only battery device.
            var absentControlReloadApi = new FakeNativeOverlappedIoctlApi(
                completePending: false,
                bytesReturned: 0u,
                payloadValue: 0u,
                openErrorResolver: (path, _) =>
                    string.Equals(path, DeviceIpcOptions.DefaultBluetoothDevicePath, StringComparison.OrdinalIgnoreCase)
                        ? IoctlResult.ErrorFileNotFound
                        : 0);
            var absentControlReloadClient = new BluetoothDeviceClient(options, BluetoothDeviceClient.CreateOverlappedExecutor(absentControlReloadApi));
            IoctlResult absentControlReloadRes = await absentControlReloadClient.ReloadSettingsAsync();
            Assert(!absentControlReloadRes.Success && absentControlReloadRes.IsDisconnected,
                $"Expected Disconnected when control device is absent for reload, got Success={absentControlReloadRes.Success}, Kind={absentControlReloadRes.FailureKind}");
            Assert(absentControlReloadApi.OpenCalls.Count == 1 &&
                   string.Equals(absentControlReloadApi.OpenCalls[0].FileName, DeviceIpcOptions.DefaultBluetoothDevicePath, StringComparison.OrdinalIgnoreCase),
                $"Expected reload never to open the read-only battery device, got {absentControlReloadApi.OpenCalls.Count} calls");
            Assert(absentControlReloadApi.IoctlCalls.Count == 0,
                $"Expected no IOCTL dispatched when control device is absent, got {absentControlReloadApi.IoctlCalls.Count}");

            // 5) ActuateAsync targets the actuation-only haptic device with GENERIC_READ | GENERIC_WRITE and never reaches the read-only battery device.
            var actuateApi = new FakeNativeOverlappedIoctlApi(completePending: false, bytesReturned: 0u, payloadValue: 0u);
            var actuateClient = new BluetoothDeviceClient(options, BluetoothDeviceClient.CreateOverlappedExecutor(actuateApi));
            IoctlResult actuateRes = await actuateClient.ActuateAsync(0x060617u);
            Assert(actuateRes.Success, "Expected ActuateAsync to succeed");
            Assert(actuateApi.OpenCalls.Count == 1, $"Expected 1 CreateFile call for actuate, got {actuateApi.OpenCalls.Count}");
            Assert(string.Equals(actuateApi.OpenCalls[0].FileName, DeviceIpcOptions.DefaultBluetoothHapticDevicePath, StringComparison.OrdinalIgnoreCase),
                $"Expected actuate to target haptic device, got '{actuateApi.OpenCalls[0].FileName}'");
            Assert(actuateApi.OpenCalls[0].DesiredAccess == GenericReadWrite,
                $"Expected GENERIC_READ|GENERIC_WRITE for actuate, got 0x{actuateApi.OpenCalls[0].DesiredAccess:X8}");
            Assert(actuateApi.IoctlCalls.Count == 1 &&
                   string.Equals(actuateApi.IoctlCalls[0].FileName, DeviceIpcOptions.DefaultBluetoothHapticDevicePath, StringComparison.OrdinalIgnoreCase) &&
                   actuateApi.IoctlCalls[0].ControlCode == BluetoothDeviceClient.IOCTL_PTPFILTER_ACTUATE,
                "Expected IOCTL_PTPFILTER_ACTUATE to be dispatched to the haptic device");

            // 6) Even when both haptic and control devices are absent, ActuateAsync never falls back to the read-only battery device.
            var absentActuateApi = new FakeNativeOverlappedIoctlApi(
                completePending: false,
                bytesReturned: 0u,
                payloadValue: 0u,
                openErrorResolver: (path, _) =>
                    string.Equals(path, DeviceIpcOptions.DefaultBluetoothHapticDevicePath, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(path, DeviceIpcOptions.DefaultBluetoothDevicePath, StringComparison.OrdinalIgnoreCase)
                        ? IoctlResult.ErrorFileNotFound
                        : 0);
            var absentActuateClient = new BluetoothDeviceClient(options, BluetoothDeviceClient.CreateOverlappedExecutor(absentActuateApi));
            IoctlResult absentActuateRes = await absentActuateClient.ActuateAsync(0x060617u);
            Assert(!absentActuateRes.Success && absentActuateRes.IsDisconnected,
                $"Expected Disconnected when haptic and control devices are absent for actuate, got Success={absentActuateRes.Success}, Kind={absentActuateRes.FailureKind}");
            Assert(absentActuateApi.OpenCalls.Count == 2 &&
                   string.Equals(absentActuateApi.OpenCalls[0].FileName, DeviceIpcOptions.DefaultBluetoothHapticDevicePath, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(absentActuateApi.OpenCalls[1].FileName, DeviceIpcOptions.DefaultBluetoothDevicePath, StringComparison.OrdinalIgnoreCase),
                $"Expected actuate never to open the read-only battery device, got {absentActuateApi.OpenCalls.Count} calls");
            Assert(absentActuateApi.IoctlCalls.Count == 0,
                $"Expected no IOCTL dispatched when haptic and control devices are absent for actuate, got {absentActuateApi.IoctlCalls.Count}");
        }

        private static async Task TestBluetoothHapticEndpointAllowedDeniedAndFallbackAsync()
        {
            const uint GenericRead = 0x80000000u;
            const uint GenericReadWrite = 0x80000000u | 0x40000000u;

            var options = new DeviceIpcOptions
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(150),
                ReadTimeout = TimeSpan.FromMilliseconds(150),
                BluetoothTimeout = TimeSpan.FromMilliseconds(500)
            };

            var absentUsb = new UsbPipeClient(options, new FakeUsbPipeConnector((n, t, ct) =>
                Task.FromException<Stream>(new FileNotFoundException("No USB pipe"))));

            // 1) Allowed unelevated preview (AllowNonAdminAccess == 1):
            //    AmtPtpHapticDeviceUm succeeds while AmtPtpControlDeviceUm would deny access.
            var allowedApi = new FakeNativeOverlappedIoctlApi(
                completePending: false,
                bytesReturned: 0u,
                payloadValue: 0u,
                openErrorResolver: (path, _) =>
                    string.Equals(path, DeviceIpcOptions.DefaultBluetoothDevicePath, StringComparison.OrdinalIgnoreCase)
                        ? IoctlResult.ErrorAccessDenied
                        : 0);
            var allowedBt = new BluetoothDeviceClient(options, BluetoothDeviceClient.CreateOverlappedExecutor(allowedApi));
            HapticActuationStatus allowedStatus = await new DeviceIpcClient(absentUsb, allowedBt).ActuateAsync(0x060617u);
            Assert(allowedStatus == HapticActuationStatus.Succeeded,
                $"Expected Succeeded via AmtPtpHapticDeviceUm when allowed, got {allowedStatus}");
            Assert(allowedApi.OpenCalls.Count == 1 &&
                   string.Equals(allowedApi.OpenCalls[0].FileName, DeviceIpcOptions.DefaultBluetoothHapticDevicePath, StringComparison.OrdinalIgnoreCase) &&
                   allowedApi.OpenCalls[0].DesiredAccess == GenericReadWrite,
                $"Expected single GENERIC_READ|GENERIC_WRITE open on haptic device, got {allowedApi.OpenCalls.Count} calls");
            Assert(allowedApi.IoctlCalls.Count == 1 &&
                   allowedApi.IoctlCalls[0].ControlCode == BluetoothDeviceClient.IOCTL_PTPFILTER_ACTUATE,
                "Expected IOCTL_PTPFILTER_ACTUATE on haptic device");

            // 2) Denied unelevated preview (AllowNonAdminAccess == 0):
            //    AmtPtpHapticDeviceUm denies access -> returns AccessDenied directly without opening control or battery devices.
            var deniedApi = new FakeNativeOverlappedIoctlApi(
                completePending: false,
                bytesReturned: 0u,
                payloadValue: 0u,
                openErrorResolver: (path, _) =>
                    string.Equals(path, DeviceIpcOptions.DefaultBluetoothHapticDevicePath, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(path, DeviceIpcOptions.DefaultBluetoothDevicePath, StringComparison.OrdinalIgnoreCase)
                        ? IoctlResult.ErrorAccessDenied
                        : 0);
            var deniedBt = new BluetoothDeviceClient(options, BluetoothDeviceClient.CreateOverlappedExecutor(deniedApi));
            HapticActuationStatus deniedStatus = await new DeviceIpcClient(absentUsb, deniedBt).ActuateAsync(0x060617u);
            Assert(deniedStatus == HapticActuationStatus.AccessDenied,
                $"Expected AccessDenied when AmtPtpHapticDeviceUm denies access, got {deniedStatus}");
            Assert(deniedApi.OpenCalls.Count == 1 &&
                   string.Equals(deniedApi.OpenCalls[0].FileName, DeviceIpcOptions.DefaultBluetoothHapticDevicePath, StringComparison.OrdinalIgnoreCase),
                $"Expected denied haptic open not to fall back to control or battery device, got {deniedApi.OpenCalls.Count} calls");
            Assert(deniedApi.IoctlCalls.Count == 0, "Expected no IOCTL dispatched when haptic device open is denied");

            // 3) Absent haptic device (e.g. older driver) + elevated admin: falls back to AmtPtpControlDeviceUm and succeeds.
            var fallbackAdminApi = new FakeNativeOverlappedIoctlApi(
                completePending: false,
                bytesReturned: 0u,
                payloadValue: 0u,
                openErrorResolver: (path, _) =>
                    string.Equals(path, DeviceIpcOptions.DefaultBluetoothHapticDevicePath, StringComparison.OrdinalIgnoreCase)
                        ? IoctlResult.ErrorFileNotFound
                        : 0);
            var fallbackAdminBt = new BluetoothDeviceClient(options, BluetoothDeviceClient.CreateOverlappedExecutor(fallbackAdminApi));
            HapticActuationStatus fallbackAdminStatus = await new DeviceIpcClient(absentUsb, fallbackAdminBt).ActuateAsync(0x060617u);
            Assert(fallbackAdminStatus == HapticActuationStatus.Succeeded,
                $"Expected fallback to control device to succeed for admin, got {fallbackAdminStatus}");
            Assert(fallbackAdminApi.OpenCalls.Count == 2 &&
                   string.Equals(fallbackAdminApi.OpenCalls[0].FileName, DeviceIpcOptions.DefaultBluetoothHapticDevicePath, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(fallbackAdminApi.OpenCalls[1].FileName, DeviceIpcOptions.DefaultBluetoothDevicePath, StringComparison.OrdinalIgnoreCase),
                $"Expected [haptic, control] fallback sequence, got {fallbackAdminApi.OpenCalls.Count} calls");

            // 4) Absent haptic device (no BT trackpad connected) + unelevated user where control device denies access:
            //    Preserve primary not-found (NoDevice) rather than reporting a misleading AccessDenied.
            var noBtTrackpadApi = new FakeNativeOverlappedIoctlApi(
                completePending: false,
                bytesReturned: 0u,
                payloadValue: 0u,
                openErrorResolver: (path, _) =>
                    string.Equals(path, DeviceIpcOptions.DefaultBluetoothHapticDevicePath, StringComparison.OrdinalIgnoreCase)
                        ? IoctlResult.ErrorFileNotFound
                        : string.Equals(path, DeviceIpcOptions.DefaultBluetoothDevicePath, StringComparison.OrdinalIgnoreCase)
                            ? IoctlResult.ErrorAccessDenied
                            : 0);
            var noBtTrackpadBt = new BluetoothDeviceClient(options, BluetoothDeviceClient.CreateOverlappedExecutor(noBtTrackpadApi));
            HapticActuationStatus noBtTrackpadStatus = await new DeviceIpcClient(absentUsb, noBtTrackpadBt).ActuateAsync(0x060617u);
            Assert(noBtTrackpadStatus == HapticActuationStatus.NoDevice,
                $"Expected NoDevice when haptic device is absent and control device denies unelevated open, got {noBtTrackpadStatus}");

            // 5) Reload remains privileged on AmtPtpControlDeviceUm and battery remains read-only on AmtPtpBatteryDeviceUm.
            var privilegeBoundaryApi = new FakeNativeOverlappedIoctlApi(
                completePending: false,
                bytesReturned: 4u,
                payloadValue: 67u,
                openErrorResolver: (path, _) =>
                    string.Equals(path, DeviceIpcOptions.DefaultBluetoothDevicePath, StringComparison.OrdinalIgnoreCase)
                        ? IoctlResult.ErrorAccessDenied
                        : 0);
            var boundaryBt = new BluetoothDeviceClient(options, BluetoothDeviceClient.CreateOverlappedExecutor(privilegeBoundaryApi));

            IoctlResult boundaryReload = await boundaryBt.ReloadSettingsAsync();
            Assert(!boundaryReload.Success && boundaryReload.IsAccessDenied,
                $"Expected ReloadSettingsAsync to remain privileged and fail with AccessDenied, got Success={boundaryReload.Success}, Win32={boundaryReload.Win32Error}");

            IoctlResult boundaryBattery = await boundaryBt.GetBatteryAsync();
            Assert(boundaryBattery.Success && boundaryBattery.Value == 67u,
                $"Expected GetBatteryAsync to succeed read-only on battery device, got Success={boundaryBattery.Success}, Value={boundaryBattery.Value}");
            Assert(privilegeBoundaryApi.OpenCalls.Count == 2 &&
                   string.Equals(privilegeBoundaryApi.OpenCalls[0].FileName, DeviceIpcOptions.DefaultBluetoothDevicePath, StringComparison.OrdinalIgnoreCase) &&
                   privilegeBoundaryApi.OpenCalls[0].DesiredAccess == GenericReadWrite &&
                   string.Equals(privilegeBoundaryApi.OpenCalls[1].FileName, DeviceIpcOptions.DefaultBluetoothBatteryDevicePath, StringComparison.OrdinalIgnoreCase) &&
                   privilegeBoundaryApi.OpenCalls[1].DesiredAccess == GenericRead,
                "Expected ReloadSettingsAsync to target privileged control device and GetBatteryAsync to target read-only battery device");
        }

        private static async Task TestUsbReadOnlyBatteryPipePreferenceAndFallbackAsync()
        {
            var options = new DeviceIpcOptions
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(200),
                ReadTimeout = TimeSpan.FromMilliseconds(200)
            };

            // 1) GetBatteryAsync prefers the read-only battery pipe when available.
            var primaryPipes = new List<string>();
            FakeDelayedPipeStream? primaryStream = null;
            var primaryUsb = new UsbPipeClient(options, new FakeUsbPipeConnector((pipeName, _, _) =>
            {
                primaryPipes.Add(pipeName);
                primaryStream = new FakeDelayedPipeStream(TimeSpan.FromMilliseconds(5), new byte[] { UsbPipeClient.StatusOk, 84 });
                return Task.FromResult<Stream>(primaryStream);
            }));
            UsbPipeResult primaryRes = await primaryUsb.GetBatteryAsync();
            Assert(primaryRes.Success && primaryRes.Payload == 84u, $"Expected USB battery 84, got Success={primaryRes.Success}, Payload={primaryRes.Payload}");
            Assert(primaryPipes.Count == 1 && string.Equals(primaryPipes[0], DeviceIpcOptions.DefaultBatteryPipeName, StringComparison.OrdinalIgnoreCase),
                $"Expected primary USB battery call to target '{DeviceIpcOptions.DefaultBatteryPipeName}', got [{string.Join(", ", primaryPipes)}]");
            Assert(primaryStream != null && primaryStream.LastCommand == UsbPipeClient.CmdGetBattery,
                $"Expected CmdGetBattery on read-only battery pipe, got {primaryStream?.LastCommand}");

            // 2) GetBatteryAsync falls back to the control pipe when the battery pipe is absent.
            var fallbackPipes = new List<string>();
            FakeDelayedPipeStream? fallbackStream = null;
            var fallbackUsb = new UsbPipeClient(options, new FakeUsbPipeConnector((pipeName, _, _) =>
            {
                fallbackPipes.Add(pipeName);
                if (string.Equals(pipeName, DeviceIpcOptions.DefaultBatteryPipeName, StringComparison.OrdinalIgnoreCase))
                    return Task.FromException<Stream>(new FileNotFoundException("Battery pipe absent"));
                fallbackStream = new FakeDelayedPipeStream(TimeSpan.FromMilliseconds(5), new byte[] { UsbPipeClient.StatusOk, 61 });
                return Task.FromResult<Stream>(fallbackStream);
            }));
            UsbPipeResult fallbackRes = await fallbackUsb.GetBatteryAsync();
            Assert(fallbackRes.Success && fallbackRes.Payload == 61u, $"Expected fallback USB battery 61, got Success={fallbackRes.Success}, Payload={fallbackRes.Payload}");
            Assert(fallbackPipes.Count == 2 &&
                   string.Equals(fallbackPipes[0], DeviceIpcOptions.DefaultBatteryPipeName, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(fallbackPipes[1], DeviceIpcOptions.DefaultPipeName, StringComparison.OrdinalIgnoreCase),
                $"Expected fallback sequence [battery, control], got [{string.Join(", ", fallbackPipes)}]");
            Assert(fallbackStream != null && fallbackStream.LastCommand == UsbPipeClient.CmdGetBattery,
                $"Expected CmdGetBattery on fallback control pipe, got {fallbackStream?.LastCommand}");

            // 2b) Battery pipe StatusFail does not fall back to the control pipe and preserves IsAccessDenied == false.
            var statusFailPipes = new List<string>();
            var statusFailUsb = new UsbPipeClient(options, new FakeUsbPipeConnector((pipeName, _, _) =>
            {
                statusFailPipes.Add(pipeName);
                if (string.Equals(pipeName, DeviceIpcOptions.DefaultBatteryPipeName, StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<Stream>(new FakeDelayedPipeStream(TimeSpan.FromMilliseconds(5), new byte[] { UsbPipeClient.StatusFail, 0 }));
                return Task.FromException<Stream>(new UnauthorizedAccessException("Control pipe access denied"));
            }));
            UsbPipeResult statusFailRes = await statusFailUsb.GetBatteryAsync();
            Assert(!statusFailRes.Success && statusFailRes.FailureKind == DeviceIpcFailureKind.DeviceError && !statusFailRes.IsAccessDenied,
                $"Expected DeviceError with IsAccessDenied=false on battery pipe StatusFail, got Success={statusFailRes.Success}, Kind={statusFailRes.FailureKind}, IsAccessDenied={statusFailRes.IsAccessDenied}");
            Assert(statusFailPipes.Count == 1 &&
                   string.Equals(statusFailPipes[0], DeviceIpcOptions.DefaultBatteryPipeName, StringComparison.OrdinalIgnoreCase),
                $"Expected battery pipe StatusFail not to fall back to control pipe, got [{string.Join(", ", statusFailPipes)}]");

            // 2c) Battery pipe read timeout does not fall back to the control pipe and finishes within one ReadTimeout budget.
            var timeoutOptions = new DeviceIpcOptions
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(200),
                ReadTimeout = TimeSpan.FromMilliseconds(250)
            };
            var timeoutPipes = new List<string>();
            var timeoutUsb = new UsbPipeClient(timeoutOptions, new FakeUsbPipeConnector((pipeName, _, _) =>
            {
                timeoutPipes.Add(pipeName);
                return Task.FromResult<Stream>(new FakeDelayedPipeStream(TimeSpan.FromSeconds(5), new byte[] { UsbPipeClient.StatusOk, 55 }, honorCancellation: true));
            }));
            var timeoutSw = Stopwatch.StartNew();
            UsbPipeResult timeoutRes = await timeoutUsb.GetBatteryAsync();
            timeoutSw.Stop();
            Assert(!timeoutRes.Success && timeoutRes.TimedOut && timeoutRes.FailureKind == DeviceIpcFailureKind.TimedOut,
                $"Expected TimedOut on stalled battery pipe, got Success={timeoutRes.Success}, Kind={timeoutRes.FailureKind}");
            Assert(timeoutPipes.Count == 1 &&
                   string.Equals(timeoutPipes[0], DeviceIpcOptions.DefaultBatteryPipeName, StringComparison.OrdinalIgnoreCase),
                $"Expected stalled battery pipe not to fall back to control pipe, got [{string.Join(", ", timeoutPipes)}]");
            Assert(timeoutSw.ElapsedMilliseconds < 450,
                $"Expected stalled battery pipe to finish within one ReadTimeout budget (< 450ms), took {timeoutSw.ElapsedMilliseconds}ms");

            // 2d) Battery pipe UnauthorizedAccessException does not fall back to the control pipe and preserves IsAccessDenied == true.
            var accessDeniedPipes = new List<string>();
            var accessDeniedUsb = new UsbPipeClient(options, new FakeUsbPipeConnector((pipeName, _, _) =>
            {
                accessDeniedPipes.Add(pipeName);
                if (string.Equals(pipeName, DeviceIpcOptions.DefaultBatteryPipeName, StringComparison.OrdinalIgnoreCase))
                    return Task.FromException<Stream>(new UnauthorizedAccessException("Battery pipe access denied"));
                return Task.FromResult<Stream>(new FakeDelayedPipeStream(TimeSpan.FromMilliseconds(5), new byte[] { UsbPipeClient.StatusOk, 77 }));
            }));
            UsbPipeResult accessDeniedRes = await accessDeniedUsb.GetBatteryAsync();
            Assert(!accessDeniedRes.Success && accessDeniedRes.FailureKind == DeviceIpcFailureKind.DeviceError && accessDeniedRes.IsAccessDenied,
                $"Expected DeviceError with IsAccessDenied=true on battery pipe UnauthorizedAccessException, got Success={accessDeniedRes.Success}, Kind={accessDeniedRes.FailureKind}, IsAccessDenied={accessDeniedRes.IsAccessDenied}");
            Assert(accessDeniedPipes.Count == 1 &&
                   string.Equals(accessDeniedPipes[0], DeviceIpcOptions.DefaultBatteryPipeName, StringComparison.OrdinalIgnoreCase),
                $"Expected battery pipe UnauthorizedAccessException not to fall back to control pipe, got [{string.Join(", ", accessDeniedPipes)}]");

            // 3) ReloadSettingsAsync targets the control pipe directly and never reaches the read-only battery pipe.
            var reloadPipes = new List<string>();
            FakeDelayedPipeStream? reloadStream = null;
            var reloadUsb = new UsbPipeClient(options, new FakeUsbPipeConnector((pipeName, _, _) =>
            {
                reloadPipes.Add(pipeName);
                reloadStream = new FakeDelayedPipeStream(TimeSpan.FromMilliseconds(5), new byte[] { UsbPipeClient.StatusOk, 0 });
                return Task.FromResult<Stream>(reloadStream);
            }));
            UsbPipeResult reloadRes = await reloadUsb.ReloadSettingsAsync();
            Assert(reloadRes.Success, "Expected USB ReloadSettingsAsync to succeed");
            Assert(reloadPipes.Count == 1 && string.Equals(reloadPipes[0], DeviceIpcOptions.DefaultPipeName, StringComparison.OrdinalIgnoreCase),
                $"Expected USB reload to target '{DeviceIpcOptions.DefaultPipeName}', got [{string.Join(", ", reloadPipes)}]");
            Assert(reloadStream != null && reloadStream.LastCommand == UsbPipeClient.CmdReloadSettings,
                $"Expected CmdReloadSettings on control pipe, got {reloadStream?.LastCommand}");

            // 4) Even when the control pipe is absent, ReloadSettingsAsync never falls back to the read-only battery pipe.
            var absentControlReloadPipes = new List<string>();
            var absentControlReloadUsb = new UsbPipeClient(options, new FakeUsbPipeConnector((pipeName, _, _) =>
            {
                absentControlReloadPipes.Add(pipeName);
                if (string.Equals(pipeName, DeviceIpcOptions.DefaultPipeName, StringComparison.OrdinalIgnoreCase))
                    return Task.FromException<Stream>(new FileNotFoundException("Control pipe absent"));
                return Task.FromResult<Stream>(new FakeDelayedPipeStream(TimeSpan.FromMilliseconds(5), new byte[] { UsbPipeClient.StatusOk, 0 }));
            }));
            UsbPipeResult absentControlReloadRes = await absentControlReloadUsb.ReloadSettingsAsync();
            Assert(!absentControlReloadRes.Success && absentControlReloadRes.IsDisconnected,
                $"Expected Disconnected when control pipe is absent for reload, got Success={absentControlReloadRes.Success}, Kind={absentControlReloadRes.FailureKind}");
            Assert(absentControlReloadPipes.Count == 1 &&
                   string.Equals(absentControlReloadPipes[0], DeviceIpcOptions.DefaultPipeName, StringComparison.OrdinalIgnoreCase),
                $"Expected USB reload never to connect to read-only battery pipe, got [{string.Join(", ", absentControlReloadPipes)}]");

            // 5) ActuateAsync targets the control pipe directly and never reaches the read-only battery pipe.
            var actuatePipes = new List<string>();
            FakeDelayedPipeStream? actuateStream = null;
            var actuateUsb = new UsbPipeClient(options, new FakeUsbPipeConnector((pipeName, _, _) =>
            {
                actuatePipes.Add(pipeName);
                actuateStream = new FakeDelayedPipeStream(TimeSpan.FromMilliseconds(5), new byte[] { UsbPipeClient.StatusOk, 0 });
                return Task.FromResult<Stream>(actuateStream);
            }));
            UsbPipeResult actuateRes = await actuateUsb.ActuateAsync(0x060617u);
            Assert(actuateRes.Success, "Expected USB ActuateAsync to succeed");
            Assert(actuatePipes.Count == 1 && string.Equals(actuatePipes[0], DeviceIpcOptions.DefaultPipeName, StringComparison.OrdinalIgnoreCase),
                $"Expected USB actuate to target '{DeviceIpcOptions.DefaultPipeName}', got [{string.Join(", ", actuatePipes)}]");
            Assert(actuateStream != null && actuateStream.LastCommand == UsbPipeClient.CmdActuate,
                $"Expected CmdActuate on control pipe, got {actuateStream?.LastCommand}");

            // 6) Even when the control pipe is absent, ActuateAsync never falls back to the read-only battery pipe.
            var absentControlActuatePipes = new List<string>();
            var absentControlActuateUsb = new UsbPipeClient(options, new FakeUsbPipeConnector((pipeName, _, _) =>
            {
                absentControlActuatePipes.Add(pipeName);
                if (string.Equals(pipeName, DeviceIpcOptions.DefaultPipeName, StringComparison.OrdinalIgnoreCase))
                    return Task.FromException<Stream>(new FileNotFoundException("Control pipe absent"));
                return Task.FromResult<Stream>(new FakeDelayedPipeStream(TimeSpan.FromMilliseconds(5), new byte[] { UsbPipeClient.StatusOk, 0 }));
            }));
            UsbPipeResult absentControlActuateRes = await absentControlActuateUsb.ActuateAsync(0x060617u);
            Assert(!absentControlActuateRes.Success && absentControlActuateRes.IsDisconnected,
                $"Expected Disconnected when control pipe is absent for actuate, got Success={absentControlActuateRes.Success}, Kind={absentControlActuateRes.FailureKind}");
            Assert(absentControlActuatePipes.Count == 1 &&
                   string.Equals(absentControlActuatePipes[0], DeviceIpcOptions.DefaultPipeName, StringComparison.OrdinalIgnoreCase),
                $"Expected USB actuate never to connect to read-only battery pipe, got [{string.Join(", ", absentControlActuatePipes)}]");
        }

        private static async Task TestUsbDelayedStreamTimeoutAsync()
        {
            FakeDelayedPipeStream? createdStream = null;
            var connector = new FakeUsbPipeConnector((name, timeout, ct) =>
            {
                createdStream = new FakeDelayedPipeStream(TimeSpan.FromSeconds(5), new byte[] { UsbPipeClient.StatusOk, 88 }, honorCancellation: true);
                return Task.FromResult<Stream>(createdStream);
            });

            var options = new DeviceIpcOptions
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(150),
                ReadTimeout = TimeSpan.FromMilliseconds(150)
            };
            var client = new UsbPipeClient(options, connector);

            var sw = Stopwatch.StartNew();
            UsbPipeResult result = await client.GetBatteryAsync();
            sw.Stop();

            Assert(sw.ElapsedMilliseconds < 600, $"Expected USB read timeout < 600ms, took {sw.ElapsedMilliseconds}ms");
            Assert(createdStream != null && createdStream.WasDisposed, "Expected delayed stream to be disposed on timeout");
            Assert(!result.Success && result.TimedOut && !result.IsDisconnected && result.FailureKind == DeviceIpcFailureKind.TimedOut,
                $"Expected USB TimedOut, got Success={result.Success}, Kind={result.FailureKind}, Msg={result.ErrorMessage}");
        }

        private static async Task TestUsbUncooperativeStreamTimeoutAsync()
        {
            var connector = new FakeUsbPipeConnector((name, timeout, ct) =>
                Task.FromResult<Stream>(new FakeDelayedPipeStream(TimeSpan.FromSeconds(5), new byte[] { UsbPipeClient.StatusOk, 77 }, honorCancellation: false)));

            var options = new DeviceIpcOptions
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(150),
                ReadTimeout = TimeSpan.FromMilliseconds(150)
            };
            var client = new UsbPipeClient(options, connector);

            var sw = Stopwatch.StartNew();
            UsbPipeResult result = await client.ReloadSettingsAsync();
            sw.Stop();

            Assert(sw.ElapsedMilliseconds < 600, $"Expected bounded USB timeout < 600ms, took {sw.ElapsedMilliseconds}ms");
            Assert(!result.Success && result.TimedOut && !result.IsDisconnected,
                $"Expected USB TimedOut, got Kind={result.FailureKind}, Msg={result.ErrorMessage}");
        }

        private static async Task TestUsbCallerCancellationAsync()
        {
            var connector = new FakeUsbPipeConnector((name, timeout, ct) =>
                Task.FromResult<Stream>(new FakeDelayedPipeStream(TimeSpan.FromSeconds(5), new byte[] { UsbPipeClient.StatusOk, 70 }, honorCancellation: true)));

            var options = new DeviceIpcOptions
            {
                ConnectTimeout = TimeSpan.FromSeconds(2),
                ReadTimeout = TimeSpan.FromSeconds(2)
            };
            var client = new UsbPipeClient(options, connector);

            using var callerCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
            var sw = Stopwatch.StartNew();
            bool caughtCancellation = false;

            try
            {
                await client.GetBatteryAsync(callerCts.Token);
            }
            catch (OperationCanceledException)
            {
                caughtCancellation = true;
            }

            sw.Stop();
            Assert(caughtCancellation, "Expected OperationCanceledException on caller cancel");
            Assert(sw.ElapsedMilliseconds < 500, $"Expected prompt cancellation < 500ms, took {sw.ElapsedMilliseconds}ms");
        }

        private static async Task TestUsbFailureClassificationAsync()
        {
            var options = new DeviceIpcOptions
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(150),
                ReadTimeout = TimeSpan.FromMilliseconds(150)
            };

            var missingClient = new UsbPipeClient(options, new FakeUsbPipeConnector((n, t, ct) =>
                Task.FromException<Stream>(new FileNotFoundException("No pipe"))));
            UsbPipeResult missing = await missingClient.GetBatteryAsync();
            Assert(missing.IsDisconnected && !missing.TimedOut && missing.FailureKind == DeviceIpcFailureKind.Disconnected,
                $"Expected Disconnected for missing pipe, got {missing.FailureKind}");

            var truncatedClient = new UsbPipeClient(options, new FakeUsbPipeConnector((n, t, ct) =>
                Task.FromResult<Stream>(new FakeDelayedPipeStream(TimeSpan.Zero, new byte[] { UsbPipeClient.StatusOk }))));
            UsbPipeResult truncated = await truncatedClient.GetBatteryAsync();
            Assert(truncated.IsDisconnected && !truncated.TimedOut && truncated.FailureKind == DeviceIpcFailureKind.Disconnected,
                $"Expected Disconnected for prematurely closed pipe, got {truncated.FailureKind}");

            var failClient = new UsbPipeClient(options, new FakeUsbPipeConnector((n, t, ct) =>
                Task.FromResult<Stream>(new FakeDelayedPipeStream(TimeSpan.Zero, new byte[] { UsbPipeClient.StatusFail, 0 }))));
            UsbPipeResult fail = await failClient.GetBatteryAsync();
            Assert(!fail.IsDisconnected && !fail.TimedOut && fail.FailureKind == DeviceIpcFailureKind.DeviceError,
                $"Expected DeviceError for StatusFail, got {fail.FailureKind}");

            var chunkedClient = new UsbPipeClient(options, new FakeUsbPipeConnector((n, t, ct) =>
                Task.FromResult<Stream>(new FakeDelayedPipeStream(TimeSpan.FromMilliseconds(10), new byte[] { UsbPipeClient.StatusOk, 76 }, oneByteAtATime: true))));
            UsbPipeResult chunked = await chunkedClient.GetBatteryAsync();
            Assert(chunked.Success && chunked.Payload == 76u && chunked.FailureKind == DeviceIpcFailureKind.None,
                $"Expected chunked success Payload=76, got Success={chunked.Success}, Payload={chunked.Payload}");
        }

        private static async Task TestUsbRealNamedPipeAsync()
        {
            // Use a real NamedPipeClientStream with a trusted-owner test fixture so the
            // real wire protocol and read-stall timeout paths execute under ordinary
            // Windows credentials while production code retains the #9 trust policy.
            var trustedConnector = new UsbPipeClient.NamedPipeConnector(_ => true, enforceTrustPolicy: true);

            string okPipe = "AmtPtpTestOk_" + Guid.NewGuid().ToString("N");
            using (var server = new NamedPipeServerStream(okPipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                Task connected = server.WaitForConnectionAsync();
                Task serverTask = Task.Run(async () =>
                {
                    await connected;
                    byte[] cmd = new byte[1];
                    int n = await server.ReadAsync(cmd, 0, 1);
                    if (n == 1 && cmd[0] == UsbPipeClient.CmdGetBattery)
                    {
                        await server.WriteAsync(new byte[] { UsbPipeClient.StatusOk, 66 }, 0, 2);
                        await server.FlushAsync();
                    }
                });

                var client = new UsbPipeClient(new DeviceIpcOptions
                {
                    PipeName = okPipe,
                    ConnectTimeout = TimeSpan.FromMilliseconds(500),
                    ReadTimeout = TimeSpan.FromMilliseconds(500)
                }, trustedConnector);

                UsbPipeResult res = await client.GetBatteryAsync();
                await serverTask;
                Assert(res.Success && res.Payload == 66u, $"Expected real pipe battery 66, got Success={res.Success}, Payload={res.Payload}, Kind={res.FailureKind}, Msg={res.ErrorMessage}");
            }

            string stallPipe = "AmtPtpTestStall_" + Guid.NewGuid().ToString("N");
            using (var server = new NamedPipeServerStream(stallPipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            using (var stopServer = new CancellationTokenSource())
            {
                Task connected = server.WaitForConnectionAsync(stopServer.Token);
                Task serverTask = Task.Run(async () =>
                {
                    try
                    {
                        await connected;
                        await Task.Delay(TimeSpan.FromSeconds(5), stopServer.Token);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                });

                var client = new UsbPipeClient(new DeviceIpcOptions
                {
                    PipeName = stallPipe,
                    ConnectTimeout = TimeSpan.FromMilliseconds(500),
                    ReadTimeout = TimeSpan.FromMilliseconds(150)
                }, trustedConnector);

                var sw = Stopwatch.StartNew();
                UsbPipeResult res = await client.GetBatteryAsync();
                sw.Stop();
                stopServer.Cancel();
                await serverTask;

                Assert(sw.ElapsedMilliseconds < 700, $"Expected real stalled pipe timeout < 700ms, took {sw.ElapsedMilliseconds}ms");
                Assert(!res.Success && res.TimedOut && !res.IsDisconnected,
                    $"Expected real stalled pipe TimedOut, got Kind={res.FailureKind}, Msg={res.ErrorMessage}");
            }

            string absentPipe = "AmtPtpTestAbsent_" + Guid.NewGuid().ToString("N");
            var absentClient = new UsbPipeClient(new DeviceIpcOptions
            {
                PipeName = absentPipe,
                ConnectTimeout = TimeSpan.FromMilliseconds(120),
                ReadTimeout = TimeSpan.FromMilliseconds(150)
            });
            UsbPipeResult absent = await absentClient.GetBatteryAsync();
            Assert(!absent.Success && absent.IsDisconnected && !absent.TimedOut,
                $"Expected absent pipe Disconnected, got Kind={absent.FailureKind}, Msg={absent.ErrorMessage}");
        }

        private static async Task TestUsbUntrustedPipeOwnerRejectedAsync()
        {
            // 1. Deterministic untrusted-owner check (runs on all OSes and privilege levels):
            //    verify NamedPipeConnector rejects an untrusted pipe handle and closes it
            //    before any command byte is sent to the server.
            string untrustedPipe = "AmtPtpTestUntrusted_" + Guid.NewGuid().ToString("N");
            using (var server = new NamedPipeServerStream(untrustedPipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                bool serverReceivedCommand = false;
                Task connected = server.WaitForConnectionAsync();
                Task serverTask = Task.Run(async () =>
                {
                    await connected;
                    try
                    {
                        byte[] cmd = new byte[1];
                        int n = await server.ReadAsync(cmd, 0, 1);
                        if (n > 0)
                        {
                            serverReceivedCommand = true;
                            await server.WriteAsync(new byte[] { UsbPipeClient.StatusOk, 66 }, 0, 2);
                            await server.FlushAsync();
                        }
                    }
                    catch (IOException)
                    {
                        // Expected on Windows when client disconnects immediately after rejecting owner.
                    }
                });

                var untrustedConnector = new UsbPipeClient.NamedPipeConnector(_ => false, enforceTrustPolicy: true);
                var client = new UsbPipeClient(new DeviceIpcOptions
                {
                    PipeName = untrustedPipe,
                    ConnectTimeout = TimeSpan.FromMilliseconds(500),
                    ReadTimeout = TimeSpan.FromMilliseconds(500)
                }, untrustedConnector);

                UsbPipeResult res = await client.GetBatteryAsync();
                await serverTask;

                Assert(!res.Success && !res.TimedOut && !res.IsDisconnected && res.FailureKind == DeviceIpcFailureKind.DeviceError,
                    $"Expected DeviceError for untrusted pipe owner, got Success={res.Success}, Kind={res.FailureKind}, Msg={res.ErrorMessage}");
                Assert(res.ErrorMessage.IndexOf("Untrusted", StringComparison.OrdinalIgnoreCase) >= 0,
                    $"Expected untrusted-pipe error message, got '{res.ErrorMessage}'");
                Assert(!serverReceivedCommand, "Client must reject untrusted pipe owner before sending any command bytes");
            }

            // 1b. Verify the same trust check also rejects an untrusted read-only battery pipe owner
            //     when distinct BatteryPipeName and PipeName are configured.
            string untrustedBatteryPipe = "AmtPtpTestUntrustedBat_" + Guid.NewGuid().ToString("N");
            string absentControlPipe = "AmtPtpTestAbsentCtrl_" + Guid.NewGuid().ToString("N");
            using (var server = new NamedPipeServerStream(untrustedBatteryPipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                bool batteryServerReceivedCommand = false;
                Task connected = server.WaitForConnectionAsync();
                Task serverTask = Task.Run(async () =>
                {
                    await connected;
                    try
                    {
                        byte[] cmd = new byte[1];
                        int n = await server.ReadAsync(cmd, 0, 1);
                        if (n > 0)
                        {
                            batteryServerReceivedCommand = true;
                            await server.WriteAsync(new byte[] { UsbPipeClient.StatusOk, 66 }, 0, 2);
                            await server.FlushAsync();
                        }
                    }
                    catch (IOException)
                    {
                    }
                });

                var untrustedConnector = new UsbPipeClient.NamedPipeConnector(_ => false, enforceTrustPolicy: true);
                var client = new UsbPipeClient(new DeviceIpcOptions
                {
                    PipeName = absentControlPipe,
                    BatteryPipeName = untrustedBatteryPipe,
                    ConnectTimeout = TimeSpan.FromMilliseconds(150),
                    ReadTimeout = TimeSpan.FromMilliseconds(500)
                }, untrustedConnector);

                UsbPipeResult res = await client.GetBatteryAsync();
                await serverTask;

                Assert(!res.Success && !res.TimedOut && !res.IsDisconnected && res.FailureKind == DeviceIpcFailureKind.DeviceError,
                    $"Expected DeviceError for untrusted battery pipe owner, got Success={res.Success}, Kind={res.FailureKind}, Msg={res.ErrorMessage}");
                Assert(res.ErrorMessage.IndexOf("Untrusted", StringComparison.OrdinalIgnoreCase) >= 0,
                    $"Expected untrusted-pipe error message for battery pipe, got '{res.ErrorMessage}'");
                Assert(!batteryServerReceivedCommand, "Client must reject untrusted battery pipe owner before sending any command bytes");
            }

            // 2. On Windows, also verify the real default #9 trust policy (GetSecurityInfo /
            //    IsWellKnownSid) against a real pipe owned by the current process user.
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                string defaultPolicyPipe = "AmtPtpTestWinPolicy_" + Guid.NewGuid().ToString("N");
                using (var server = new NamedPipeServerStream(defaultPolicyPipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
                {
                    bool serverOwnerIsTrusted = UsbPipeClient.NamedPipeConnector.IsTrustedPipeServer(server.SafePipeHandle);
                    bool serverReceivedCommand = false;

                    Task connected = server.WaitForConnectionAsync();
                    Task serverTask = Task.Run(async () =>
                    {
                        await connected;
                        try
                        {
                            byte[] cmd = new byte[1];
                            int n = await server.ReadAsync(cmd, 0, 1);
                            if (n == 1 && cmd[0] == UsbPipeClient.CmdGetBattery)
                            {
                                serverReceivedCommand = true;
                                await server.WriteAsync(new byte[] { UsbPipeClient.StatusOk, 66 }, 0, 2);
                                await server.FlushAsync();
                            }
                        }
                        catch (IOException)
                        {
                            // Expected on Windows when client disconnects immediately after rejecting owner.
                        }
                    });

                    var defaultClient = new UsbPipeClient(new DeviceIpcOptions
                    {
                        PipeName = defaultPolicyPipe,
                        ConnectTimeout = TimeSpan.FromMilliseconds(500),
                        ReadTimeout = TimeSpan.FromMilliseconds(500)
                    });

                    UsbPipeResult res = await defaultClient.GetBatteryAsync();
                    await serverTask;

                    if (serverOwnerIsTrusted)
                    {
                        Assert(res.Success && res.Payload == 66u && serverReceivedCommand,
                            $"Expected trusted Windows pipe owner to succeed with 66, got Success={res.Success}, Payload={res.Payload}, Kind={res.FailureKind}, Msg={res.ErrorMessage}");
                    }
                    else
                    {
                        Assert(!res.Success && !res.TimedOut && !res.IsDisconnected && res.FailureKind == DeviceIpcFailureKind.DeviceError,
                            $"Expected default #9 policy to reject ordinary user-owned pipe with DeviceError, got Success={res.Success}, Kind={res.FailureKind}, Msg={res.ErrorMessage}");
                        Assert(res.ErrorMessage.IndexOf("Untrusted", StringComparison.OrdinalIgnoreCase) >= 0,
                            $"Expected untrusted-pipe error message, got '{res.ErrorMessage}'");
                        Assert(!serverReceivedCommand, "Default #9 policy must reject ordinary user-owned pipe before sending any command bytes");
                    }
                }
            }
        }

        private static async Task TestCombinedReloadWithStalledBluetoothAsync()
        {
            var options = new DeviceIpcOptions
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(150),
                ReadTimeout = TimeSpan.FromMilliseconds(150),
                BluetoothTimeout = TimeSpan.FromMilliseconds(150)
            };

            var usb = new UsbPipeClient(options, new FakeUsbPipeConnector((n, t, ct) =>
                Task.FromResult<Stream>(new FakeDelayedPipeStream(TimeSpan.FromMilliseconds(30), new byte[] { UsbPipeClient.StatusOk, 0 }))));

            var bt = new BluetoothDeviceClient(options, new FakeBluetoothExecutor(async (p, c, e, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                return new IoctlResult(true, 0u, 0, false);
            }));

            var combined = new DeviceIpcClient(usb, bt);

            var sw = Stopwatch.StartNew();
            DeviceReloadResult result = await combined.ReloadSettingsAsync();
            sw.Stop();

            Assert(sw.ElapsedMilliseconds < 600, $"Combined reload hung for {sw.ElapsedMilliseconds}ms");
            Assert(result.UsbSucceeded, "Expected USB reload to succeed");
            Assert(!result.BluetoothSucceeded, "Expected stalled Bluetooth reload to fail");
            Assert(result.AnySucceeded, "Expected AnySucceeded == true");
            Assert(result.UsbFailureKind == DeviceIpcFailureKind.None, $"Expected UsbFailureKind=None, got {result.UsbFailureKind}");
            Assert(result.BluetoothFailureKind == DeviceIpcFailureKind.TimedOut, $"Expected BluetoothFailureKind=TimedOut, got {result.BluetoothFailureKind}");
            Assert(result.AnyTimedOut, "Expected AnyTimedOut == true");
        }

        private static async Task TestCombinedBatteryFallbackOnBluetoothTimeoutAsync()
        {
            var options = new DeviceIpcOptions
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(150),
                ReadTimeout = TimeSpan.FromMilliseconds(150),
                BluetoothTimeout = TimeSpan.FromMilliseconds(150)
            };

            var bt = new BluetoothDeviceClient(options, new FakeBluetoothExecutor(async (p, c, e, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                return new IoctlResult(true, 99u, 0, false);
            }));

            var usb = new UsbPipeClient(options, new FakeUsbPipeConnector((n, t, ct) =>
                Task.FromResult<Stream>(new FakeDelayedPipeStream(TimeSpan.FromMilliseconds(20), new byte[] { UsbPipeClient.StatusOk, 64 }))));

            var combined = new DeviceIpcClient(usb, bt);

            var sw = Stopwatch.StartNew();
            BatteryQueryResult result = await combined.GetBatteryAsync();
            sw.Stop();

            Assert(sw.ElapsedMilliseconds < 600, $"Combined battery refresh hung for {sw.ElapsedMilliseconds}ms");
            Assert(result.Success, "Expected USB fallback to succeed after BT timeout");
            Assert(result.Source == DeviceBatterySource.Usb, $"Expected Usb source, got {result.Source}");
            Assert(result.Level == 64u, $"Expected level 64, got {result.Level}");
            Assert(result.BluetoothFailureKind == DeviceIpcFailureKind.TimedOut, $"Expected BluetoothFailureKind=TimedOut, got {result.BluetoothFailureKind}");
            Assert(result.UsbFailureKind == DeviceIpcFailureKind.None, $"Expected UsbFailureKind=None, got {result.UsbFailureKind}");
        }

        private static async Task TestCombinedBatteryTimeoutVsDisconnectAsync()
        {
            var options = new DeviceIpcOptions
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(150),
                ReadTimeout = TimeSpan.FromMilliseconds(150),
                BluetoothTimeout = TimeSpan.FromMilliseconds(150)
            };

            var disconnectedUsb = new UsbPipeClient(options, new FakeUsbPipeConnector((n, t, ct) =>
                Task.FromException<Stream>(new FileNotFoundException("No USB pipe"))));

            var timedOutBt = new BluetoothDeviceClient(options, new FakeBluetoothExecutor(async (p, c, e, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                return new IoctlResult(true, 80u, 0, false);
            }));

            BatteryQueryResult timedOutResult = await new DeviceIpcClient(disconnectedUsb, timedOutBt).GetBatteryAsync();
            Assert(!timedOutResult.Success && timedOutResult.TimedOut && !timedOutResult.IsDisconnected,
                $"Expected combined TimedOut, got Kind={timedOutResult.FailureKind}");
            Assert(timedOutResult.BluetoothFailureKind == DeviceIpcFailureKind.TimedOut,
                $"Expected BT TimedOut, got {timedOutResult.BluetoothFailureKind}");
            Assert(timedOutResult.UsbFailureKind == DeviceIpcFailureKind.Disconnected,
                $"Expected USB Disconnected, got {timedOutResult.UsbFailureKind}");

            var disconnectedBt = new BluetoothDeviceClient(options, new FakeBluetoothExecutor((p, c, e, ct) =>
                Task.FromResult(new IoctlResult(false, 0u, IoctlResult.ErrorFileNotFound, true))));

            BatteryQueryResult disconnectedResult = await new DeviceIpcClient(disconnectedUsb, disconnectedBt).GetBatteryAsync();
            Assert(!disconnectedResult.Success && disconnectedResult.IsDisconnected && !disconnectedResult.TimedOut,
                $"Expected combined Disconnected, got Kind={disconnectedResult.FailureKind}");
        }

        private static async Task TestCombinedBatteryUsbTimeoutVsDisconnectAsync()
        {
            var options = new DeviceIpcOptions
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(150),
                ReadTimeout = TimeSpan.FromMilliseconds(150),
                BluetoothTimeout = TimeSpan.FromMilliseconds(150)
            };

            var disconnectedBt = new BluetoothDeviceClient(options, new FakeBluetoothExecutor((p, c, e, ct) =>
                Task.FromResult(new IoctlResult(false, 0u, IoctlResult.ErrorDeviceNotConnected, false))));

            var timedOutUsb = new UsbPipeClient(options, new FakeUsbPipeConnector((n, t, ct) =>
                Task.FromResult<Stream>(new FakeDelayedPipeStream(TimeSpan.FromSeconds(5), new byte[] { UsbPipeClient.StatusOk, 50 }))));

            BatteryQueryResult result = await new DeviceIpcClient(timedOutUsb, disconnectedBt).GetBatteryAsync();
            Assert(!result.Success && result.TimedOut && !result.IsDisconnected,
                $"Expected combined TimedOut when USB stalls, got Kind={result.FailureKind}");
            Assert(result.BluetoothFailureKind == DeviceIpcFailureKind.Disconnected,
                $"Expected BT Disconnected, got {result.BluetoothFailureKind}");
            Assert(result.UsbFailureKind == DeviceIpcFailureKind.TimedOut,
                $"Expected USB TimedOut, got {result.UsbFailureKind}");
        }

        private static async Task TestCombinedBatteryBluetoothPriorityAsync()
        {
            var options = new DeviceIpcOptions
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(150),
                ReadTimeout = TimeSpan.FromMilliseconds(150),
                BluetoothTimeout = TimeSpan.FromMilliseconds(150)
            };

            var usbConnector = new FakeUsbPipeConnector((n, t, ct) =>
                Task.FromResult<Stream>(new FakeDelayedPipeStream(TimeSpan.FromSeconds(5), new byte[] { UsbPipeClient.StatusOk, 10 })));
            var usb = new UsbPipeClient(options, usbConnector);

            var bt = new BluetoothDeviceClient(options, new FakeBluetoothExecutor((p, c, e, ct) =>
                Task.FromResult(new IoctlResult(true, 91u, 0, false))));

            var combined = new DeviceIpcClient(usb, bt);
            BatteryQueryResult result = await combined.GetBatteryAsync();

            Assert(result.Success && result.Source == DeviceBatterySource.Bluetooth && result.Level == 91u,
                $"Expected BT 91%, got Success={result.Success}, Source={result.Source}, Level={result.Level}");
            Assert(usbConnector.CallCount == 0, "Expected USB transport not to be called when Bluetooth succeeds");
        }

        private static async Task TestActuateWirePayloadsAsync()
        {
            Assert(BluetoothDeviceClient.IOCTL_PTPFILTER_ACTUATE == 0x0022A008u,
                $"Expected IOCTL_PTPFILTER_ACTUATE=0x0022A008, got 0x{BluetoothDeviceClient.IOCTL_PTPFILTER_ACTUATE:X8}");

            var options = new DeviceIpcOptions
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(150),
                ReadTimeout = TimeSpan.FromMilliseconds(150),
                BluetoothTimeout = TimeSpan.FromMilliseconds(150)
            };

            var btExecutor = new FakeBluetoothExecutor((path, code, input, hasInput, expectData, ct) =>
                Task.FromResult(new IoctlResult(true, 0u, 0, false)));
            var btClient = new BluetoothDeviceClient(options, btExecutor);

            IoctlResult btRes = await btClient.ActuateAsync(0xFF060617u);
            Assert(btRes.Success, "Expected BT ActuateAsync to succeed");
            Assert(string.Equals(btExecutor.LastDevicePath, DeviceIpcOptions.DefaultBluetoothHapticDevicePath, StringComparison.OrdinalIgnoreCase),
                $"Expected BT ActuateAsync to target haptic device, got '{btExecutor.LastDevicePath}'");
            Assert(btExecutor.LastControlCode == BluetoothDeviceClient.IOCTL_PTPFILTER_ACTUATE, "Expected IOCTL_PTPFILTER_ACTUATE");
            Assert(btExecutor.LastHasInput, "Expected BT ActuateAsync to send input buffer");
            Assert(btExecutor.LastInput == 0x060617u, $"Expected 24-bit masked strength 0x060617, got 0x{btExecutor.LastInput:X8}");

            string usbActuatePipe = string.Empty;
            var usbStream = new FakeDelayedPipeStream(TimeSpan.Zero, new byte[] { UsbPipeClient.StatusOk, 0 });
            var usbClient = new UsbPipeClient(options, new FakeUsbPipeConnector((n, t, ct) =>
            {
                usbActuatePipe = n;
                return Task.FromResult<Stream>(usbStream);
            }));
            UsbPipeResult usbRes = await usbClient.ActuateAsync(0x040415u);
            Assert(usbRes.Success, "Expected USB ActuateAsync to succeed");
            Assert(string.Equals(usbActuatePipe, DeviceIpcOptions.DefaultPipeName, StringComparison.OrdinalIgnoreCase),
                $"Expected USB ActuateAsync to target control pipe, got '{usbActuatePipe}'");
            Assert(usbStream.LastWrittenBytes != null && usbStream.LastWrittenBytes.Length == 4,
                "Expected USB ActuateAsync to send a single 4-byte message");
            Assert(usbStream.LastWrittenBytes![0] == UsbPipeClient.CmdActuate &&
                   usbStream.LastWrittenBytes[1] == 0x15 &&
                   usbStream.LastWrittenBytes[2] == 0x04 &&
                   usbStream.LastWrittenBytes[3] == 0x04,
                "Expected little-endian 4-byte USB ACTUATE frame [0x02, 0x15, 0x04, 0x04]");
        }

        private static async Task TestActuateBluetoothBusyBoundedAsync()
        {
            var options = new DeviceIpcOptions
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(250),
                ReadTimeout = TimeSpan.FromMilliseconds(250),
                BluetoothTimeout = TimeSpan.FromMilliseconds(250)
            };

            var usbConnector = new FakeUsbPipeConnector((n, t, ct) =>
                Task.FromResult<Stream>(new FakeDelayedPipeStream(TimeSpan.FromSeconds(5), new byte[] { UsbPipeClient.StatusOk, 0 })));
            var usb = new UsbPipeClient(options, usbConnector);

            var bt = new BluetoothDeviceClient(options, new FakeBluetoothExecutor((p, c, i, h, e, ct) =>
                Task.FromResult(new IoctlResult(false, 0u, IoctlResult.ErrorBusy, false))));

            var combined = new DeviceIpcClient(usb, bt);
            var sw = Stopwatch.StartNew();
            HapticActuationStatus status = await combined.ActuateAsync(0x060617u);
            sw.Stop();

            Assert(status == HapticActuationStatus.Busy, $"Expected Busy for ERROR_BUSY, got {status}");
            Assert(usbConnector.CallCount == 0, "Expected busy BT target to return immediately without USB fallback");
            Assert(sw.ElapsedMilliseconds < 200, $"Expected fast bounded Busy outcome, took {sw.ElapsedMilliseconds}ms");
        }

        private static async Task TestActuateBluetoothMissingFallbackAsync()
        {
            var options = new DeviceIpcOptions
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(150),
                ReadTimeout = TimeSpan.FromMilliseconds(150),
                BluetoothTimeout = TimeSpan.FromMilliseconds(150)
            };

            var missingBt = new BluetoothDeviceClient(options, new FakeBluetoothExecutor((p, c, i, h, e, ct) =>
                Task.FromResult(new IoctlResult(false, 0u, IoctlResult.ErrorDeviceNotConnected, false))));

            var workingUsb = new UsbPipeClient(options, new FakeUsbPipeConnector((n, t, ct) =>
                Task.FromResult<Stream>(new FakeDelayedPipeStream(TimeSpan.Zero, new byte[] { UsbPipeClient.StatusOk, 0 }))));

            HapticActuationStatus usbFallback = await new DeviceIpcClient(workingUsb, missingBt).ActuateAsync(0x08081Eu);
            Assert(usbFallback == HapticActuationStatus.Succeeded, $"Expected USB fallback to succeed, got {usbFallback}");

            var missingUsb = new UsbPipeClient(options, new FakeUsbPipeConnector((n, t, ct) =>
                Task.FromException<Stream>(new FileNotFoundException("No USB pipe"))));

            var sw = Stopwatch.StartNew();
            HapticActuationStatus bothMissing = await new DeviceIpcClient(missingUsb, missingBt).ActuateAsync(0x08081Eu);
            sw.Stop();

            Assert(bothMissing == HapticActuationStatus.NoDevice, $"Expected NoDevice when both targets missing, got {bothMissing}");
            Assert(sw.ElapsedMilliseconds < 300, $"Expected bounded NoDevice outcome, took {sw.ElapsedMilliseconds}ms");
        }

        private sealed class FakeLifecycleOverlappedApi : BluetoothDeviceClient.INativeOverlappedIoctlApi
        {
            private const int ErrorIoPending = 997;
            private const int ErrorIoIncomplete = 996;

            private readonly object _gate = new object();
            private readonly Action<ManualResetEvent, IntPtr, uint>? _onDeviceIoControl;
            private bool _completed;
            private bool _succeeded;
            private uint _bytesReturned;
            private int _win32Error = ErrorIoIncomplete;
            private int _cancelCalls;
            private int _nonBlockingGetOverlappedCalls;
            private int _blockingGetOverlappedCalls;

            public SafeFileHandle? Handle { get; private set; }
            public ManualResetEvent? WaitEvent { get; private set; }
            public IntPtr OutBuffer { get; private set; }

            public int CancelCalls => Volatile.Read(ref _cancelCalls);
            public int NonBlockingGetOverlappedCalls => Volatile.Read(ref _nonBlockingGetOverlappedCalls);
            public int BlockingGetOverlappedCalls => Volatile.Read(ref _blockingGetOverlappedCalls);

            public FakeLifecycleOverlappedApi(Action<ManualResetEvent, IntPtr, uint>? onDeviceIoControl = null)
            {
                _onDeviceIoControl = onDeviceIoControl;
            }

            public SafeFileHandle CreateFile(
                string lpFileName,
                uint dwDesiredAccess,
                uint dwShareMode,
                IntPtr lpSecurityAttributes,
                uint dwCreationDisposition,
                uint dwFlagsAndAttributes,
                IntPtr hTemplateFile,
                out int win32Error)
            {
                win32Error = 0;
                SafeFileHandle handle = new SafeFileHandle(new IntPtr(1), ownsHandle: false);
                Handle = handle;
                return handle;
            }

            public ManualResetEvent CreateWaitEvent()
            {
                ManualResetEvent ev = new ManualResetEvent(false);
                WaitEvent = ev;
                return ev;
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
                out int win32Error)
            {
                OutBuffer = lpOutBuffer;
                _onDeviceIoControl?.Invoke(WaitEvent!, lpOutBuffer, nOutBufferSize);
                lpBytesReturned = 0;
                win32Error = ErrorIoPending;
                return false;
            }

            public bool GetOverlappedResult(
                SafeFileHandle hFile,
                IntPtr lpOverlapped,
                out uint lpNumberOfBytesTransferred,
                bool bWait,
                out int win32Error)
            {
                if (bWait)
                    Interlocked.Increment(ref _blockingGetOverlappedCalls);
                else
                    Interlocked.Increment(ref _nonBlockingGetOverlappedCalls);

                lock (_gate)
                {
                    if (_completed)
                    {
                        lpNumberOfBytesTransferred = _bytesReturned;
                        win32Error = _win32Error;
                        return _succeeded;
                    }
                }

                lpNumberOfBytesTransferred = 0;
                win32Error = ErrorIoIncomplete;
                return false;
            }

            public bool CancelIoEx(SafeFileHandle hFile, IntPtr lpOverlapped)
            {
                Interlocked.Increment(ref _cancelCalls);
                return true;
            }

            public void MarkCompleted(bool success, uint bytesReturned, int win32Error, uint? payloadValue = null)
            {
                lock (_gate)
                {
                    if (payloadValue.HasValue && OutBuffer != IntPtr.Zero)
                        Marshal.WriteInt32(OutBuffer, unchecked((int)payloadValue.Value));
                    _completed = true;
                    _succeeded = success;
                    _bytesReturned = bytesReturned;
                    _win32Error = win32Error;
                }
            }

            public void CompletePending(bool success, uint bytesReturned, int win32Error, uint? payloadValue = null)
            {
                MarkCompleted(success, bytesReturned, win32Error, payloadValue);
                WaitEvent!.Set();
            }
        }

        private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout, string failureMessage)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (!predicate())
            {
                if (sw.Elapsed >= timeout)
                    throw new InvalidOperationException(failureMessage);
                await Task.Delay(5).ConfigureAwait(false);
            }
        }

        private static async Task TestBluetoothOverlappedDisposedCtsBeforePendingConstructionAsync()
        {
            // 1) Simulated .NET Framework 4.7.2 ObjectDisposedException on CancellationToken.Register
            //    after DeviceIoControl returns ERROR_IO_PENDING.
            var cts = new CancellationTokenSource();
            var api = new FakeLifecycleOverlappedApi((ev, outBuf, outSize) => cts.Dispose());
            IBluetoothIoctlExecutor executor = BluetoothDeviceClient.CreateOverlappedExecutor(
                api,
                (ct, cb) => throw new ObjectDisposedException(nameof(CancellationTokenSource)));

            bool caughtCancel = false;
            try
            {
                await executor.ExecuteAsync(
                    DeviceIpcOptions.DefaultBluetoothBatteryDevicePath,
                    BluetoothDeviceClient.IOCTL_GET_BATTERY,
                    true,
                    cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                caughtCancel = true;
            }

            Assert(caughtCancel, "Expected OperationCanceledException when cancellation registration throws ObjectDisposedException");
            Assert(api.CancelCalls == 1, $"Expected exactly 1 CancelIoEx call, got {api.CancelCalls}");
            Assert(api.Handle != null && !api.Handle.IsClosed, "Device handle must remain open until kernel IRP completes");
            Assert(api.WaitEvent != null && !api.WaitEvent.SafeWaitHandle.IsClosed, "Wait event must remain open until kernel IRP completes");

            api.CompletePending(success: false, bytesReturned: 0u, win32Error: IoctlResult.ErrorOperationAborted);
            await WaitUntilAsync(
                () => api.Handle!.IsClosed && api.WaitEvent!.SafeWaitHandle.IsClosed,
                TimeSpan.FromSeconds(2),
                "Timed out waiting for late IRP cleanup after ObjectDisposedException").ConfigureAwait(false);

            Assert(api.NonBlockingGetOverlappedCalls == 1, $"Expected 1 non-blocking GetOverlappedResult call, got {api.NonBlockingGetOverlappedCalls}");
            Assert(api.BlockingGetOverlappedCalls == 0, $"Expected 0 blocking GetOverlappedResult calls, got {api.BlockingGetOverlappedCalls}");

            // 2) Real cancelled-and-disposed CTS right before returning ERROR_IO_PENDING with default registration.
            var realCts = new CancellationTokenSource();
            var realApi = new FakeLifecycleOverlappedApi((ev, outBuf, outSize) =>
            {
                realCts.Cancel();
                realCts.Dispose();
            });
            IBluetoothIoctlExecutor realExecutor = BluetoothDeviceClient.CreateOverlappedExecutor(realApi);

            bool caughtRealCancel = false;
            try
            {
                await realExecutor.ExecuteAsync(
                    DeviceIpcOptions.DefaultBluetoothBatteryDevicePath,
                    BluetoothDeviceClient.IOCTL_GET_BATTERY,
                    true,
                    realCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                caughtRealCancel = true;
            }

            Assert(caughtRealCancel, "Expected OperationCanceledException when CTS is cancelled and disposed before PendingOverlappedIoctl");
            Assert(realApi.CancelCalls == 1, $"Expected exactly 1 CancelIoEx call, got {realApi.CancelCalls}");
            Assert(realApi.Handle != null && !realApi.Handle.IsClosed, "Device handle must remain open before late IRP completion");
            Assert(realApi.WaitEvent != null && !realApi.WaitEvent.SafeWaitHandle.IsClosed, "Wait event must remain open before late IRP completion");

            realApi.CompletePending(success: false, bytesReturned: 0u, win32Error: IoctlResult.ErrorOperationAborted);
            await WaitUntilAsync(
                () => realApi.Handle!.IsClosed && realApi.WaitEvent!.SafeWaitHandle.IsClosed,
                TimeSpan.FromSeconds(2),
                "Timed out waiting for late IRP cleanup after real CTS disposal").ConfigureAwait(false);

            Assert(realApi.NonBlockingGetOverlappedCalls == 1, $"Expected 1 non-blocking GetOverlappedResult call, got {realApi.NonBlockingGetOverlappedCalls}");
            Assert(realApi.BlockingGetOverlappedCalls == 0, $"Expected 0 blocking GetOverlappedResult calls, got {realApi.BlockingGetOverlappedCalls}");
        }

        private static async Task TestBluetoothOverlappedImmediateSignalDisposesCancelRegistrationAsync()
        {
            for (int iteration = 0; iteration < 20; iteration++)
            {
                using var cts = new CancellationTokenSource();
                int callbackInvocations = 0;
                FakeLifecycleOverlappedApi? api = null;
                api = new FakeLifecycleOverlappedApi((ev, outBuf, outSize) =>
                {
                    api!.MarkCompleted(success: true, bytesReturned: sizeof(uint), win32Error: 0, payloadValue: 88u);
                    ev.Set();
                });

                IBluetoothIoctlExecutor executor = BluetoothDeviceClient.CreateOverlappedExecutor(
                    api,
                    (ct, cb) => ct.Register(() =>
                    {
                        Interlocked.Increment(ref callbackInvocations);
                        cb();
                    }));

                IoctlResult result = await executor.ExecuteAsync(
                    DeviceIpcOptions.DefaultBluetoothBatteryDevicePath,
                    BluetoothDeviceClient.IOCTL_GET_BATTERY,
                    true,
                    cts.Token).ConfigureAwait(false);

                Assert(result.Success && result.Value == 88u, $"Iteration {iteration}: expected Success=88, got Success={result.Success}, Value={result.Value}");

                await WaitUntilAsync(
                    () => api.Handle != null && api.Handle.IsClosed && api.WaitEvent != null && api.WaitEvent.SafeWaitHandle.IsClosed,
                    TimeSpan.FromSeconds(2),
                    $"Iteration {iteration}: timed out waiting for immediate-signal handle cleanup").ConfigureAwait(false);

                Assert(api.NonBlockingGetOverlappedCalls == 1, $"Iteration {iteration}: expected 1 GetOverlappedResult call, got {api.NonBlockingGetOverlappedCalls}");
                Assert(api.BlockingGetOverlappedCalls == 0, $"Iteration {iteration}: expected 0 blocking GetOverlappedResult calls, got {api.BlockingGetOverlappedCalls}");
                Assert(api.CancelCalls == 0, $"Iteration {iteration}: expected 0 CancelIoEx calls, got {api.CancelCalls}");

                // Cancel after completion: if _cancelRegistration leaked, callbackInvocations would increment.
                cts.Cancel();
                Assert(Volatile.Read(ref callbackInvocations) == 0, $"Iteration {iteration}: _cancelRegistration leaked and fired after completion");
            }
        }

        private static async Task TestBluetoothSendIoctlTimeoutDefersDeadlineCtsDisposalAndCleansUpOnceAsync()
        {
            var deviceIoControlEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registrationObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var allowDeviceIoControlReturn = new ManualResetEventSlim(false);
            bool tokenWasCancelledAtRegister = false;

            var api = new FakeLifecycleOverlappedApi((ev, outBuf, outSize) =>
            {
                deviceIoControlEntered.TrySetResult(true);
                allowDeviceIoControlReturn.Wait(TimeSpan.FromSeconds(5));
            });

            IBluetoothIoctlExecutor executor = BluetoothDeviceClient.CreateOverlappedExecutor(
                api,
                (ct, cb) =>
                {
                    tokenWasCancelledAtRegister = ct.IsCancellationRequested;
                    CancellationTokenRegistration reg = ct.Register(cb);
                    registrationObserved.TrySetResult(true);
                    return reg;
                });

            var options = new DeviceIpcOptions { BluetoothTimeout = TimeSpan.FromMilliseconds(60) };
            var client = new BluetoothDeviceClient(options, executor);

            Task<IoctlResult> sendTask = client.GetBatteryAsync();
            await deviceIoControlEntered.Task.ConfigureAwait(false);

            IoctlResult result = await sendTask.ConfigureAwait(false);
            Assert(!result.Success && result.TimedOut, $"Expected TimedOut result, got Success={result.Success}, TimedOut={result.TimedOut}");

            // Allow DeviceIoControl to return ERROR_IO_PENDING AFTER SendIoctlAsync has already returned.
            allowDeviceIoControlReturn.Set();
            await registrationObserved.Task.ConfigureAwait(false);

            await WaitUntilAsync(
                () => api.CancelCalls == 1,
                TimeSpan.FromSeconds(2),
                "Timed out waiting for CancelIoEx after delayed ERROR_IO_PENDING").ConfigureAwait(false);

            Assert(tokenWasCancelledAtRegister, "Expected deadlineCts token to be cancelled (not disposed) when PendingOverlappedIoctl registered");
            Assert(api.Handle != null && !api.Handle.IsClosed, "Device handle must remain alive until late IRP completes");
            Assert(api.WaitEvent != null && !api.WaitEvent.SafeWaitHandle.IsClosed, "Wait event must remain alive until late IRP completes");

            api.CompletePending(success: false, bytesReturned: 0u, win32Error: IoctlResult.ErrorOperationAborted);
            await WaitUntilAsync(
                () => api.Handle!.IsClosed && api.WaitEvent!.SafeWaitHandle.IsClosed,
                TimeSpan.FromSeconds(2),
                "Timed out waiting for late IRP resource cleanup").ConfigureAwait(false);

            Assert(api.CancelCalls == 1, $"Expected exactly 1 CancelIoEx call, got {api.CancelCalls}");
            Assert(api.NonBlockingGetOverlappedCalls == 1, $"Expected 1 non-blocking GetOverlappedResult call, got {api.NonBlockingGetOverlappedCalls}");
            Assert(api.BlockingGetOverlappedCalls == 0, $"Expected 0 blocking GetOverlappedResult calls, got {api.BlockingGetOverlappedCalls}");
        }
    }
}
