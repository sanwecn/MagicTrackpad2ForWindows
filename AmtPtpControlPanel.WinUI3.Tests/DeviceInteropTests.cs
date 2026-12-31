using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.WinUI3;
using Microsoft.Win32.SafeHandles;

static class DeviceInteropTests
{
    private static readonly Func<string, string, string> Fallback = (_, fallback) => fallback;

    public static int RunAll()
    {
        int passed = 0;

        VerifyIoctlCodesAndActuatePayload();
        Pass("DeviceInterop.IoctlCodesAndActuatePayload", ref passed);

        VerifyErrorClassifier();
        Pass("DeviceInterop.ErrorClassifier", ref passed);

        VerifyUsbSilentPeerTimesOut();
        Pass("DeviceInterop.UsbSilentPeerTimesOut", ref passed);

        VerifyUsbSilentPeerRespectsExternalCancellation();
        Pass("DeviceInterop.UsbSilentPeerRespectsExternalCancellation", ref passed);

        VerifyUsbProtocolResponses();
        Pass("DeviceInterop.UsbProtocolResponses", ref passed);

        VerifyBtOverlappedSuccessAndSyncSuccess();
        Pass("DeviceInterop.BtOverlappedSuccessAndSyncSuccess", ref passed);

        VerifyBtShortBatteryRepliesRejected();
        Pass("DeviceInterop.BtShortBatteryRepliesRejected", ref passed);

        VerifyBtStalledIoctlCancelsAndTimesOut();
        Pass("DeviceInterop.BtStalledIoctlCancelsAndTimesOut", ref passed);

        VerifyBtStalledIoctlRespectsExternalCancellation();
        Pass("DeviceInterop.BtStalledIoctlRespectsExternalCancellation", ref passed);

        VerifyBtErrorMapping();
        Pass("DeviceInterop.BtErrorMapping", ref passed);

        VerifyCoordinatorPerTransportIsolation();
        Pass("DeviceInterop.CoordinatorPerTransportIsolation", ref passed);

        VerifyCoordinatorActuateFallbackAndFailures();
        Pass("DeviceInterop.CoordinatorActuateFallbackAndFailures", ref passed);

        VerifyApplyFeedbackAllNineCases();
        Pass("DeviceInterop.ApplyFeedbackAllNineCases", ref passed);

        VerifyTestClickFailureFeedback();
        Pass("DeviceInterop.TestClickFailureFeedback", ref passed);

        return passed;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception($"Assertion failed: {message}");
    }

    private static void AssertEqual<T>(T actual, T expected, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new Exception($"Assertion failed ({message}): expected '{expected}', got '{actual}'");
    }

    private static void Pass(string name, ref int passed)
    {
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }

    private static void VerifyIoctlCodesAndActuatePayload()
    {
        AssertEqual(BtDevice.IOCTL_RELOAD_SETTINGS, 0x00222000u, "IOCTL_RELOAD_SETTINGS");
        AssertEqual(BtDevice.IOCTL_GET_BATTERY, 0x00222004u, "IOCTL_GET_BATTERY");
        AssertEqual(BtDevice.IOCTL_ACTUATE, 0x0022A008u, "IOCTL_ACTUATE");

        byte[] payload = UsbDevice.BuildActuateRequest(0x08081Eu);
        AssertEqual(payload.Length, 4, "USB actuate payload length");
        AssertEqual(payload[0], UsbDevice.CmdActuate, "USB actuate command byte");
        AssertEqual(payload[1], (byte)0x1E, "USB actuate byte 0");
        AssertEqual(payload[2], (byte)0x08, "USB actuate byte 1");
        AssertEqual(payload[3], (byte)0x08, "USB actuate byte 2");
    }

    private static void VerifyErrorClassifier()
    {
        AssertEqual(TransportErrorClassifier.ClassifyWin32Error(TransportErrorClassifier.ErrorFileNotFound), TransportResultKind.Absent, "ERROR_FILE_NOT_FOUND");
        AssertEqual(TransportErrorClassifier.ClassifyWin32Error(TransportErrorClassifier.ErrorPathNotFound), TransportResultKind.Absent, "ERROR_PATH_NOT_FOUND");
        AssertEqual(TransportErrorClassifier.ClassifyWin32Error(TransportErrorClassifier.ErrorDeviceNotConnected), TransportResultKind.Absent, "ERROR_DEVICE_NOT_CONNECTED");
        AssertEqual(TransportErrorClassifier.ClassifyWin32Error(TransportErrorClassifier.ErrorAccessDenied), TransportResultKind.Denied, "ERROR_ACCESS_DENIED");
        AssertEqual(TransportErrorClassifier.ClassifyWin32Error(TransportErrorClassifier.ErrorSemTimeout), TransportResultKind.Timeout, "ERROR_SEM_TIMEOUT");
        AssertEqual(TransportErrorClassifier.ClassifyWin32Error(TransportErrorClassifier.ErrorPipeBusy), TransportResultKind.Timeout, "ERROR_PIPE_BUSY");
        AssertEqual(TransportErrorClassifier.ClassifyWin32Error(TransportErrorClassifier.WaitTimeout), TransportResultKind.Timeout, "WAIT_TIMEOUT");
        AssertEqual(TransportErrorClassifier.ClassifyWin32Error(TransportErrorClassifier.ErrorOperationAborted), TransportResultKind.Timeout, "ERROR_OPERATION_ABORTED");
        AssertEqual(TransportErrorClassifier.ClassifyWin32Error(31), TransportResultKind.Rejected, "ERROR_GEN_FAILURE");

        AssertEqual(TransportErrorClassifier.FromException(new UnauthorizedAccessException("no")).Kind, TransportResultKind.Denied, "UnauthorizedAccessException");
        AssertEqual(TransportErrorClassifier.FromException(new TimeoutException("slow")).Kind, TransportResultKind.Timeout, "TimeoutException");
        AssertEqual(TransportErrorClassifier.FromException(new OperationCanceledException("canceled")).Kind, TransportResultKind.Timeout, "OperationCanceledException");
        AssertEqual(TransportErrorClassifier.FromException(new InvalidOperationException("bad")).Kind, TransportResultKind.Rejected, "InvalidOperationException");
    }

    private static void VerifyUsbSilentPeerTimesOut()
    {
        string pipeName = "amtptp_test_silent_" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        Task acceptTask = server.WaitForConnectionAsync();
        client.Connect(2000);
        acceptTask.GetAwaiter().GetResult();

        // Server reads the request byte but intentionally never sends a response (silent peer).
        using var serverStop = new CancellationTokenSource();
        Task serverReadTask = Task.Run(async () =>
        {
            byte[] buf = new byte[16];
            try
            {
                await server.ReadAsync(buf.AsMemory(), serverStop.Token).ConfigureAwait(false);
                await Task.Delay(Timeout.Infinite, serverStop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        });

        Stopwatch sw = Stopwatch.StartNew();
        (TransportResult result, _) = UsbDevice.ExchangeStreamAsync(
            client,
            new[] { UsbDevice.CmdReloadSettings },
            TimeSpan.FromMilliseconds(100)).GetAwaiter().GetResult();
        sw.Stop();

        serverStop.Cancel();
        try { serverReadTask.GetAwaiter().GetResult(); } catch { }

        AssertEqual(result.Kind, TransportResultKind.Timeout, "Silent peer must return Timeout");
        Assert(sw.ElapsedMilliseconds < 2000, $"Silent peer timeout took too long: {sw.ElapsedMilliseconds}ms");
    }

    private static void VerifyUsbSilentPeerRespectsExternalCancellation()
    {
        string pipeName = "amtptp_test_cancel_" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        Task acceptTask = server.WaitForConnectionAsync();
        client.Connect(2000);
        acceptTask.GetAwaiter().GetResult();

        using var cts = new CancellationTokenSource(80);
        Stopwatch sw = Stopwatch.StartNew();
        (TransportResult result, _) = UsbDevice.ExchangeStreamAsync(
            client,
            new[] { UsbDevice.CmdReloadSettings },
            TimeSpan.FromSeconds(10),
            cts.Token).GetAwaiter().GetResult();
        sw.Stop();

        AssertEqual(result.Kind, TransportResultKind.Timeout, "External cancellation must return Timeout");
        Assert(sw.ElapsedMilliseconds < 2000, $"External cancellation took too long: {sw.ElapsedMilliseconds}ms");
    }

    private static void VerifyUsbProtocolResponses()
    {
        // 1. CmdGetBattery -> StatusOk + payload 0x57
        (TransportResult okResult, byte payload) = RunUsbPipeExchange(
            new[] { UsbDevice.CmdGetBattery },
            new byte[] { UsbDevice.StatusOk, 0x57 });
        AssertEqual(okResult.Kind, TransportResultKind.Succeeded, "Battery StatusOk");
        AssertEqual(payload, (byte)0x57, "Battery payload");

        // 2. StatusFail -> Rejected
        (TransportResult failResult, _) = RunUsbPipeExchange(
            new[] { UsbDevice.CmdReloadSettings },
            new byte[] { UsbDevice.StatusFail, 0x00 });
        AssertEqual(failResult.Kind, TransportResultKind.Rejected, "StatusFail -> Rejected");

        // 3. StatusUnknown -> Rejected
        (TransportResult unknownResult, _) = RunUsbPipeExchange(
            new[] { UsbDevice.CmdReloadSettings },
            new byte[] { UsbDevice.StatusUnknown, 0x00 });
        AssertEqual(unknownResult.Kind, TransportResultKind.Rejected, "StatusUnknown -> Rejected");

        // 4. Premature close (0 bytes) -> Rejected
        (TransportResult eofResult, _) = RunUsbPipeExchange(
            new[] { UsbDevice.CmdReloadSettings },
            Array.Empty<byte>());
        AssertEqual(eofResult.Kind, TransportResultKind.Rejected, "Premature EOF -> Rejected");
    }

    private static (TransportResult Result, byte Payload) RunUsbPipeExchange(byte[] request, byte[] serverReply)
    {
        string pipeName = "amtptp_test_proto_" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        Task acceptTask = server.WaitForConnectionAsync();
        client.Connect(2000);
        acceptTask.GetAwaiter().GetResult();

        Task serverTask = Task.Run(async () =>
        {
            byte[] reqBuf = new byte[16];
            _ = await server.ReadAsync(reqBuf.AsMemory()).ConfigureAwait(false);
            if (serverReply.Length > 0)
            {
                await server.WriteAsync(serverReply.AsMemory()).ConfigureAwait(false);
                await server.FlushAsync().ConfigureAwait(false);
            }
            server.Dispose();
        });

        (TransportResult result, byte payload) = UsbDevice.ExchangeStreamAsync(
            client,
            request,
            TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();

        serverTask.GetAwaiter().GetResult();
        return (result, payload);
    }

    private static unsafe void VerifyBtOverlappedSuccessAndSyncSuccess()
    {
        // Synchronous completion with output value (GetBattery)
        var syncApi = new FakeBtControlDeviceApi
        {
            CompleteSynchronously = true,
            OutputValue = 82u
        };

        TransportResult syncResult = BtDevice.ExecuteIoctl(
            syncApi,
            BtDevice.IOCTL_GET_BATTERY,
            null,
            out uint battery,
            expectData: true,
            TimeSpan.FromMilliseconds(500),
            CancellationToken.None);

        AssertEqual(syncResult.Kind, TransportResultKind.Succeeded, "Sync BT IOCTL should succeed");
        AssertEqual(battery, 82u, "Sync BT IOCTL output value");
        Assert((syncApi.LastFlagsAndAttributes & BtDevice.FILE_FLAG_OVERLAPPED) != 0, "CreateFile must pass FILE_FLAG_OVERLAPPED");

        // Overlapped completion (ERROR_IO_PENDING -> event signals -> GetOverlappedResult succeeds)
        var asyncApi = new FakeBtControlDeviceApi
        {
            CompleteSynchronously = false,
            PendingCompletionDelayMs = 30,
            OutputValue = 64u
        };

        TransportResult asyncResult = BtDevice.ExecuteIoctl(
            asyncApi,
            BtDevice.IOCTL_ACTUATE,
            0x060617u,
            out _,
            expectData: false,
            TimeSpan.FromMilliseconds(500),
            CancellationToken.None);

        AssertEqual(asyncResult.Kind, TransportResultKind.Succeeded, "Overlapped BT IOCTL should succeed");
        AssertEqual(asyncApi.LastInputValue, 0x060617u, "Overlapped BT IOCTL input value");
        AssertEqual(asyncApi.CancelCalls, 0, "Completed IOCTL should not invoke CancelIoEx");

        // Overlapped completion with 4-byte output value (GetBattery)
        var asyncBatteryApi = new FakeBtControlDeviceApi
        {
            CompleteSynchronously = false,
            PendingCompletionDelayMs = 20,
            OutputValue = 64u
        };

        TransportResult asyncBatteryResult = BtDevice.ExecuteIoctl(
            asyncBatteryApi,
            BtDevice.IOCTL_GET_BATTERY,
            null,
            out uint asyncBattery,
            expectData: true,
            TimeSpan.FromMilliseconds(500),
            CancellationToken.None);

        AssertEqual(asyncBatteryResult.Kind, TransportResultKind.Succeeded, "Overlapped BT GetBattery should succeed with 4 bytes");
        AssertEqual(asyncBattery, 64u, "Overlapped BT GetBattery output value");
        AssertEqual(asyncBatteryApi.CancelCalls, 0, "Completed GetBattery IOCTL should not invoke CancelIoEx");
    }

    private static void VerifyBtShortBatteryRepliesRejected()
    {
        uint[] shortLengths = { 0u, 1u, 2u, 3u };

        foreach (uint shortLen in shortLengths)
        {
            // Immediate (synchronous) completion with fewer than 4 bytes supplied
            var syncShortApi = new FakeBtControlDeviceApi
            {
                CompleteSynchronously = true,
                OutputValue = 0x12345678u,
                BytesReturnedOverride = shortLen
            };

            TransportResult syncResult = BtDevice.ExecuteIoctl(
                syncShortApi,
                BtDevice.IOCTL_GET_BATTERY,
                null,
                out uint syncBattery,
                expectData: true,
                TimeSpan.FromMilliseconds(500),
                CancellationToken.None);

            AssertEqual(syncResult.Kind, TransportResultKind.Rejected, $"Sync BT short reply ({shortLen} bytes) must be Rejected");
            AssertEqual(syncBattery, 0u, $"Sync BT short reply ({shortLen} bytes) must leave battery output at 0");

            // Delayed (overlapped) completion with fewer than 4 bytes supplied
            var asyncShortApi = new FakeBtControlDeviceApi
            {
                CompleteSynchronously = false,
                PendingCompletionDelayMs = 10,
                OutputValue = 0x12345678u,
                BytesReturnedOverride = shortLen
            };

            TransportResult asyncResult = BtDevice.ExecuteIoctl(
                asyncShortApi,
                BtDevice.IOCTL_GET_BATTERY,
                null,
                out uint asyncBattery,
                expectData: true,
                TimeSpan.FromMilliseconds(500),
                CancellationToken.None);

            AssertEqual(asyncResult.Kind, TransportResultKind.Rejected, $"Delayed BT short reply ({shortLen} bytes) must be Rejected");
            AssertEqual(asyncBattery, 0u, $"Delayed BT short reply ({shortLen} bytes) must leave battery output at 0");
        }

        // Commands that do not expect output data (e.g. reload/actuate) still succeed with 0 bytes returned
        var syncNoDataApi = new FakeBtControlDeviceApi
        {
            CompleteSynchronously = true,
            BytesReturnedOverride = 0u
        };
        TransportResult syncNoData = BtDevice.ExecuteIoctl(
            syncNoDataApi,
            BtDevice.IOCTL_RELOAD_SETTINGS,
            null,
            out _,
            expectData: false,
            TimeSpan.FromMilliseconds(500),
            CancellationToken.None);
        AssertEqual(syncNoData.Kind, TransportResultKind.Succeeded, "Sync BT no-data IOCTL should succeed with 0 bytes");

        var asyncNoDataApi = new FakeBtControlDeviceApi
        {
            CompleteSynchronously = false,
            PendingCompletionDelayMs = 10,
            BytesReturnedOverride = 0u
        };
        TransportResult asyncNoData = BtDevice.ExecuteIoctl(
            asyncNoDataApi,
            BtDevice.IOCTL_RELOAD_SETTINGS,
            null,
            out _,
            expectData: false,
            TimeSpan.FromMilliseconds(500),
            CancellationToken.None);
        AssertEqual(asyncNoData.Kind, TransportResultKind.Succeeded, "Delayed BT no-data IOCTL should succeed with 0 bytes");
    }

    private static void VerifyBtStalledIoctlCancelsAndTimesOut()
    {
        // Stalled device: DeviceIoControl returns ERROR_IO_PENDING and never signals unless canceled.
        var stalledApi = new FakeBtControlDeviceApi
        {
            CompleteSynchronously = false,
            NeverComplete = true,
            SignalOnCancel = true
        };

        Stopwatch sw = Stopwatch.StartNew();
        TransportResult result = BtDevice.ExecuteIoctl(
            stalledApi,
            BtDevice.IOCTL_RELOAD_SETTINGS,
            null,
            out _,
            expectData: false,
            TimeSpan.FromMilliseconds(100),
            CancellationToken.None);
        sw.Stop();

        AssertEqual(result.Kind, TransportResultKind.Timeout, "Stalled BT IOCTL must return Timeout");
        AssertEqual(stalledApi.CancelCalls, 1, "Stalled BT IOCTL must call CancelIoEx");
        Assert(sw.ElapsedMilliseconds < 2000, $"Stalled BT IOCTL timeout took too long: {sw.ElapsedMilliseconds}ms");
    }

    private static void VerifyBtStalledIoctlRespectsExternalCancellation()
    {
        var stalledApi = new FakeBtControlDeviceApi
        {
            CompleteSynchronously = false,
            NeverComplete = true,
            SignalOnCancel = true
        };

        using var cts = new CancellationTokenSource(80);
        Stopwatch sw = Stopwatch.StartNew();
        TransportResult result = BtDevice.ExecuteIoctl(
            stalledApi,
            BtDevice.IOCTL_RELOAD_SETTINGS,
            null,
            out _,
            expectData: false,
            TimeSpan.FromSeconds(10),
            cts.Token);
        sw.Stop();

        AssertEqual(result.Kind, TransportResultKind.Timeout, "Canceled BT IOCTL must return Timeout");
        AssertEqual(stalledApi.CancelCalls, 1, "Canceled BT IOCTL must call CancelIoEx");
        Assert(sw.ElapsedMilliseconds < 2000, $"Canceled BT IOCTL took too long: {sw.ElapsedMilliseconds}ms");
    }

    private static void VerifyBtErrorMapping()
    {
        var absentApi = new FakeBtControlDeviceApi { OpenError = TransportErrorClassifier.ErrorFileNotFound };
        TransportResult absent = BtDevice.ExecuteIoctl(absentApi, BtDevice.IOCTL_RELOAD_SETTINGS, null, out _, false, TimeSpan.FromMilliseconds(200), CancellationToken.None);
        AssertEqual(absent.Kind, TransportResultKind.Absent, "BT CreateFile ERROR_FILE_NOT_FOUND -> Absent");

        var deniedApi = new FakeBtControlDeviceApi { OpenError = TransportErrorClassifier.ErrorAccessDenied };
        TransportResult denied = BtDevice.ExecuteIoctl(deniedApi, BtDevice.IOCTL_RELOAD_SETTINGS, null, out _, false, TimeSpan.FromMilliseconds(200), CancellationToken.None);
        AssertEqual(denied.Kind, TransportResultKind.Denied, "BT CreateFile ERROR_ACCESS_DENIED -> Denied");

        var overlappedFailApi = new FakeBtControlDeviceApi
        {
            CompleteSynchronously = false,
            PendingCompletionDelayMs = 10,
            OverlappedResultError = TransportErrorClassifier.ErrorAccessDenied
        };
        TransportResult ovDenied = BtDevice.ExecuteIoctl(overlappedFailApi, BtDevice.IOCTL_RELOAD_SETTINGS, null, out _, false, TimeSpan.FromMilliseconds(500), CancellationToken.None);
        AssertEqual(ovDenied.Kind, TransportResultKind.Denied, "BT GetOverlappedResult ERROR_ACCESS_DENIED -> Denied");
    }

    private static void VerifyCoordinatorPerTransportIsolation()
    {
        // 1. Stalled USB peer does NOT prevent Bluetooth success from reaching the caller.
        Stopwatch sw1 = Stopwatch.StartNew();
        (TransportResult usb1, TransportResult bt1) = DeviceTransportCoordinator.ReloadAllAsync(
            async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return new TransportResult(TransportResultKind.Succeeded);
            },
            _ => Task.FromResult(new TransportResult(TransportResultKind.Succeeded)),
            TimeSpan.FromMilliseconds(100)).GetAwaiter().GetResult();
        sw1.Stop();

        AssertEqual(usb1.Kind, TransportResultKind.Timeout, "Stalled USB returns Timeout");
        AssertEqual(bt1.Kind, TransportResultKind.Succeeded, "Healthy BT still succeeds when USB stalls");
        Assert(sw1.ElapsedMilliseconds < 2000, $"USB stall isolation took too long: {sw1.ElapsedMilliseconds}ms");

        // 2. Stalled Bluetooth peer does NOT prevent USB success from reaching the caller.
        Stopwatch sw2 = Stopwatch.StartNew();
        (TransportResult usb2, TransportResult bt2) = DeviceTransportCoordinator.ReloadAllAsync(
            _ => Task.FromResult(new TransportResult(TransportResultKind.Succeeded)),
            async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return new TransportResult(TransportResultKind.Succeeded);
            },
            TimeSpan.FromMilliseconds(100)).GetAwaiter().GetResult();
        sw2.Stop();

        AssertEqual(usb2.Kind, TransportResultKind.Succeeded, "Healthy USB still succeeds when BT stalls");
        AssertEqual(bt2.Kind, TransportResultKind.Timeout, "Stalled BT returns Timeout");
        Assert(sw2.ElapsedMilliseconds < 2000, $"BT stall isolation took too long: {sw2.ElapsedMilliseconds}ms");

        // 3. USB-only failure (BT absent)
        (TransportResult usb3, TransportResult bt3) = DeviceTransportCoordinator.ReloadAllAsync(
            _ => Task.FromResult(new TransportResult(TransportResultKind.Denied, "Access denied")),
            _ => Task.FromResult(new TransportResult(TransportResultKind.Absent)),
            TimeSpan.FromMilliseconds(200)).GetAwaiter().GetResult();

        AssertEqual(usb3.Kind, TransportResultKind.Denied, "USB-only failure kind");
        AssertEqual(bt3.Kind, TransportResultKind.Absent, "BT absent in USB-only failure");

        // 4. BT-only failure (USB absent)
        (TransportResult usb4, TransportResult bt4) = DeviceTransportCoordinator.ReloadAllAsync(
            _ => Task.FromResult(new TransportResult(TransportResultKind.Absent)),
            _ => Task.FromResult(new TransportResult(TransportResultKind.Rejected, "Driver error")),
            TimeSpan.FromMilliseconds(200)).GetAwaiter().GetResult();

        AssertEqual(usb4.Kind, TransportResultKind.Absent, "USB absent in BT-only failure");
        AssertEqual(bt4.Kind, TransportResultKind.Rejected, "BT-only failure kind");
    }

    private static void VerifyCoordinatorActuateFallbackAndFailures()
    {
        // 1. Stalled BT times out via its own per-transport token, then USB succeeds.
        bool usbCalled = false;
        (TransportResult bt1, TransportResult usb1) = DeviceTransportCoordinator.ActuateAnyAsync(
            async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return new TransportResult(TransportResultKind.Succeeded);
            },
            _ =>
            {
                usbCalled = true;
                return Task.FromResult(new TransportResult(TransportResultKind.Succeeded));
            },
            TimeSpan.FromMilliseconds(100)).GetAwaiter().GetResult();

        Assert(usbCalled, "USB fallback must run after BT stalls");
        AssertEqual(bt1.Kind, TransportResultKind.Timeout, "Stalled BT actuate returns Timeout");
        AssertEqual(usb1.Kind, TransportResultKind.Succeeded, "USB fallback actuate succeeds");

        // 2. BT succeeds -> USB is not invoked.
        bool usbCalledWhenBtSucceeded = false;
        (TransportResult bt2, TransportResult usb2) = DeviceTransportCoordinator.ActuateAnyAsync(
            _ => Task.FromResult(new TransportResult(TransportResultKind.Succeeded)),
            _ =>
            {
                usbCalledWhenBtSucceeded = true;
                return Task.FromResult(new TransportResult(TransportResultKind.Succeeded));
            },
            TimeSpan.FromMilliseconds(200)).GetAwaiter().GetResult();

        Assert(!usbCalledWhenBtSucceeded, "USB should not be called when BT actuate succeeds");
        AssertEqual(bt2.Kind, TransportResultKind.Succeeded, "BT actuate succeeded");
        AssertEqual(usb2.Kind, TransportResultKind.Absent, "USB marked absent when BT succeeded");
    }

    private static void VerifyApplyFeedbackAllNineCases()
    {
        var ok = new TransportResult(TransportResultKind.Succeeded);
        var absent = new TransportResult(TransportResultKind.Absent);
        var denied = new TransportResult(TransportResultKind.Denied, "Access denied");
        var timeout = new TransportResult(TransportResultKind.Timeout, "Timed out");
        var rejected = new TransportResult(TransportResultKind.Rejected, "Driver reported failure.");

        // 1. Both succeeded
        var r1 = SettingsUiLogic.ResolveApplyFeedback(ok, ok, Fallback);
        Assert(r1.IsSuccess && r1.Message.Contains("USB and Bluetooth"), "Both succeeded");

        // 2. USB succeeded, BT absent
        var r2 = SettingsUiLogic.ResolveApplyFeedback(ok, absent, Fallback);
        Assert(r2.IsSuccess && r2.Message.Contains("USB trackpad"), "USB succeeded, BT absent");

        // 3. BT succeeded, USB absent
        var r3 = SettingsUiLogic.ResolveApplyFeedback(absent, ok, Fallback);
        Assert(r3.IsSuccess && r3.Message.Contains("Bluetooth trackpad"), "BT succeeded, USB absent");

        // 4. USB succeeded, BT failed (partial success)
        var r4 = SettingsUiLogic.ResolveApplyFeedback(ok, timeout, Fallback);
        Assert(!r4.IsSuccess && r4.Title == "Settings partially applied" && r4.Message.Contains("Bluetooth") && r4.Message.Contains("timed out"), "USB ok + BT timeout");

        // 5. BT succeeded, USB failed (partial success)
        var r5 = SettingsUiLogic.ResolveApplyFeedback(denied, ok, Fallback);
        Assert(!r5.IsSuccess && r5.Title == "Settings partially applied" && r5.Message.Contains("USB") && r5.Message.Contains("access denied"), "BT ok + USB denied");

        // 6. Both failed
        var r6 = SettingsUiLogic.ResolveApplyFeedback(timeout, rejected, Fallback);
        Assert(!r6.IsSuccess && r6.Message.Contains("USB: timed out") && r6.Message.Contains("Bluetooth: Driver reported failure."), "Both failed");

        // 7. USB-only failure (BT absent)
        var r7 = SettingsUiLogic.ResolveApplyFeedback(denied, absent, Fallback);
        Assert(!r7.IsSuccess && r7.Message.Contains("USB driver failed") && r7.Message.Contains("access denied"), "USB-only failure");

        // 8. BT-only failure (USB absent)
        var r8 = SettingsUiLogic.ResolveApplyFeedback(absent, timeout, Fallback);
        Assert(!r8.IsSuccess && r8.Message.Contains("Bluetooth driver failed") && r8.Message.Contains("timed out"), "BT-only failure");

        // 9. Both absent
        var r9 = SettingsUiLogic.ResolveApplyFeedback(absent, absent, Fallback);
        Assert(!r9.IsSuccess && r9.Title == "Settings saved", "Both absent");
    }

    private static void VerifyTestClickFailureFeedback()
    {
        var absent = new TransportResult(TransportResultKind.Absent);
        var denied = new TransportResult(TransportResultKind.Denied, "Access denied");
        var timeout = new TransportResult(TransportResultKind.Timeout, "Timed out");

        // USB-only failure
        var usbOnly = SettingsUiLogic.ResolveTestClickFailureFeedback(denied, absent, Fallback);
        Assert(usbOnly.Message.Contains("USB trackpad") && usbOnly.Message.Contains("access denied"), "Test click USB-only failure");

        // BT-only failure
        var btOnly = SettingsUiLogic.ResolveTestClickFailureFeedback(absent, timeout, Fallback);
        Assert(btOnly.Message.Contains("Bluetooth trackpad") && btOnly.Message.Contains("timed out"), "Test click BT-only failure");

        // Both failed
        var both = SettingsUiLogic.ResolveTestClickFailureFeedback(denied, timeout, Fallback);
        Assert(both.Message.Contains("USB: access denied") && both.Message.Contains("Bluetooth: timed out"), "Test click both failed");

        // Both absent
        var none = SettingsUiLogic.ResolveTestClickFailureFeedback(absent, absent, Fallback);
        Assert(none.Message.Contains("USB or Bluetooth"), "Test click both absent");
    }

    private sealed class FakeBtControlDeviceApi : IBtControlDeviceApi
    {
        public int OpenError { get; set; }
        public bool CompleteSynchronously { get; set; }
        public bool NeverComplete { get; set; }
        public bool SignalOnCancel { get; set; }
        public int PendingCompletionDelayMs { get; set; }
        public int OverlappedResultError { get; set; }
        public uint OutputValue { get; set; }
        public uint? BytesReturnedOverride { get; set; }

        public uint LastFlagsAndAttributes { get; private set; }
        public uint LastInputValue { get; private set; }
        public int CancelCalls { get; private set; }

        private ManualResetEvent? _pendingEvent;
        private uint _lastOutBufferSize;

        public SafeFileHandle CreateControlDevice(string path, uint desiredAccess, uint shareMode, uint creationDisposition, uint flagsAndAttributes, out int lastError)
        {
            LastFlagsAndAttributes = flagsAndAttributes;
            if (OpenError != 0)
            {
                lastError = OpenError;
                return new SafeFileHandle(new IntPtr(-1), ownsHandle: false);
            }

            lastError = 0;
            return new SafeFileHandle(new IntPtr(0x1234), ownsHandle: false);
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
            _lastOutBufferSize = outBufferSize;

            if (inBuffer != null && inBufferSize >= sizeof(uint))
                LastInputValue = *(uint*)inBuffer;

            if (CompleteSynchronously)
            {
                if (outBuffer != null && outBufferSize >= sizeof(uint))
                    *(uint*)outBuffer = OutputValue;
                bytesReturned = BytesReturnedOverride ?? outBufferSize;
                lastError = 0;
                return true;
            }

            bytesReturned = 0;
            lastError = TransportErrorClassifier.ErrorIoPending;
            _pendingEvent = waitEvent;

            if (!NeverComplete)
            {
                ScheduleCompletion(waitEvent, (IntPtr)outBuffer, outBufferSize, OutputValue, PendingCompletionDelayMs);
            }

            return false;
        }

        private static void ScheduleCompletion(ManualResetEvent waitEvent, IntPtr outPtr, uint outSz, uint outVal, int delayMs)
        {
            _ = Task.Run(async () =>
            {
                if (delayMs > 0)
                    await Task.Delay(delayMs).ConfigureAwait(false);
                WriteOutput(outPtr, outSz, outVal);
                waitEvent.Set();
            });
        }

        private static unsafe void WriteOutput(IntPtr outPtr, uint outSz, uint outVal)
        {
            if (outPtr != IntPtr.Zero && outSz >= sizeof(uint))
                *(uint*)outPtr = outVal;
        }

        public unsafe bool GetOverlappedResult(
            SafeFileHandle hDevice,
            Win32Overlapped* overlapped,
            out uint bytesReturned,
            bool wait,
            out int lastError)
        {
            if (OverlappedResultError != 0)
            {
                bytesReturned = 0;
                lastError = OverlappedResultError;
                return false;
            }

            bytesReturned = BytesReturnedOverride ?? _lastOutBufferSize;
            lastError = 0;
            return true;
        }

        public unsafe bool CancelIoEx(SafeFileHandle hDevice, Win32Overlapped* overlapped, out int lastError)
        {
            CancelCalls++;
            if (SignalOnCancel)
                _pendingEvent?.Set();
            lastError = 0;
            return true;
        }
    }
}
