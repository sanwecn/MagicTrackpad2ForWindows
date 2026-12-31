using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.WinUI3;
using Microsoft.Win32.SafeHandles;

static class DeviceStatusPollingTests
{
    public static int RunAll()
    {
        int passed = 0;

        VerifyWin32ErrorMapping();
        Pass("DeviceStatus.Win32ErrorMapping", ref passed);

        VerifyDeviceStatusResolutionAndIntervals();
        Pass("DeviceStatus.ResolutionAndIntervals", ref passed);

        VerifyApplyOutcomeResolution();
        Pass("DeviceStatus.ApplyOutcomeResolution", ref passed);

        VerifyBtOverlappedSyncAndAsyncSuccess().GetAwaiter().GetResult();
        Pass("BtIoctl.OverlappedSyncAndAsyncSuccess", ref passed);

        VerifyBtImmediateSuccessRejectsShortRepliesAndAcceptsFourBytes().GetAwaiter().GetResult();
        Pass("BtIoctl.ImmediateSuccessRejectsShortRepliesAndAcceptsFourBytes", ref passed);

        VerifyBtPendingSuccessRejectsShortRepliesAndAcceptsFourBytes().GetAwaiter().GetResult();
        Pass("BtIoctl.PendingSuccessRejectsShortRepliesAndAcceptsFourBytes", ref passed);

        VerifyBtCancelBeforeStartDoesNotLeaveRequestRunning().GetAwaiter().GetResult();
        Pass("BtIoctl.CancelBeforeStartDoesNotLeaveRequestRunning", ref passed);

        VerifyBtCancelableTimeoutDrainsAndRecovers().GetAwaiter().GetResult();
        Pass("BtIoctl.CancelableTimeoutDrainsAndRecovers", ref passed);

        VerifyBtRepeatedTimeoutsPreventNewNativeRequestAndRecover().GetAwaiter().GetResult();
        Pass("BtIoctl.RepeatedTimeoutsPreventNewNativeRequestAndRecover", ref passed);

        VerifyBtCloseCancellationReturnsPromptlyAndCleansUp().GetAwaiter().GetResult();
        Pass("BtIoctl.CloseCancellationReturnsPromptlyAndCleansUp", ref passed);

        VerifyPollerRepeatedTimeoutsRecoveryAndClose().GetAwaiter().GetResult();
        Pass("DeviceStatusPoller.RepeatedTimeoutsRecoveryAndClose", ref passed);

        VerifyUsbPipeStalledReadTimeoutAndRecovery().GetAwaiter().GetResult();
        Pass("UsbDevice.StalledReadTimeoutAndRecovery", ref passed);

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

    private static void VerifyWin32ErrorMapping()
    {
        AssertEqual(BtDevice.MapWin32Error(BtDevice.ERROR_NOT_READY, false), DeviceQueryStatus.WarmingUp, "ERROR_NOT_READY -> WarmingUp");
        AssertEqual(BtDevice.MapWin32Error(BtDevice.ERROR_OPERATION_ABORTED, false), DeviceQueryStatus.TimedOut, "ERROR_OPERATION_ABORTED -> TimedOut");
        AssertEqual(BtDevice.MapWin32Error(BtDevice.ERROR_DEVICE_NOT_CONNECTED, false), DeviceQueryStatus.NotConnected, "ERROR_DEVICE_NOT_CONNECTED -> NotConnected");
        AssertEqual(BtDevice.MapWin32Error(BtDevice.ERROR_BAD_COMMAND, false), DeviceQueryStatus.NotConnected, "ERROR_BAD_COMMAND -> NotConnected");
        AssertEqual(BtDevice.MapWin32Error(BtDevice.ERROR_FILE_NOT_FOUND, true), DeviceQueryStatus.DriverUnavailable, "CreateFile FILE_NOT_FOUND -> DriverUnavailable");
        AssertEqual(BtDevice.MapWin32Error(BtDevice.ERROR_FILE_NOT_FOUND, false), DeviceQueryStatus.NotConnected, "IOCTL FILE_NOT_FOUND -> NotConnected");
        AssertEqual(BtDevice.MapWin32Error(BtDevice.ERROR_ACCESS_DENIED, true), DeviceQueryStatus.AccessDenied, "ERROR_ACCESS_DENIED -> AccessDenied");
        AssertEqual(BtDevice.MapWin32Error(99999, false), DeviceQueryStatus.Error, "Unknown error -> Error");
    }

    private static void VerifyDeviceStatusResolutionAndIntervals()
    {
        DateTime now = new DateTime(2026, 12, 30, 12, 0, 0);

        DeviceStatusSnapshot btOk = DeviceStatusResolver.Resolve(
            new DeviceQueryResult(DeviceQueryStatus.Ok, Value: 82),
            new DeviceQueryResult(DeviceQueryStatus.NotConnected),
            now);
        AssertEqual(btOk.State, DeviceConnectionState.Connected, "BT connected state");
        AssertEqual(btOk.Transport, DeviceTransport.Bluetooth, "BT transport");
        AssertEqual(btOk.BatteryLevel, (uint?)82, "BT battery level");

        DeviceStatusSnapshot usbOk = DeviceStatusResolver.Resolve(
            new DeviceQueryResult(DeviceQueryStatus.TimedOut),
            new DeviceQueryResult(DeviceQueryStatus.Ok, Value: 64),
            now);
        AssertEqual(usbOk.State, DeviceConnectionState.Connected, "USB connected when BT timed out");
        AssertEqual(usbOk.Transport, DeviceTransport.Usb, "USB transport");
        AssertEqual(usbOk.BatteryLevel, (uint?)64, "USB battery level");

        DeviceStatusSnapshot warming = DeviceStatusResolver.Resolve(
            new DeviceQueryResult(DeviceQueryStatus.WarmingUp),
            new DeviceQueryResult(DeviceQueryStatus.NotConnected),
            now);
        AssertEqual(warming.State, DeviceConnectionState.WarmingUp, "WarmingUp state");
        AssertEqual(warming.BatteryLevel, (uint?)null, "WarmingUp clears battery level");

        DeviceStatusSnapshot disconnected = DeviceStatusResolver.Resolve(
            new DeviceQueryResult(DeviceQueryStatus.Ok, Value: 255),
            new DeviceQueryResult(DeviceQueryStatus.NotConnected),
            now);
        AssertEqual(disconnected.State, DeviceConnectionState.Disconnected, "Out-of-range battery treated as disconnected");
        AssertEqual(disconnected.BatteryLevel, (uint?)null, "Disconnected clears battery level");

        AssertEqual(DeviceStatusResolver.GetPollInterval(DeviceConnectionState.WarmingUp), TimeSpan.FromSeconds(1), "Warm-up poll interval");
        AssertEqual(DeviceStatusResolver.GetPollInterval(DeviceConnectionState.Connected), TimeSpan.FromSeconds(10), "Normal poll interval");
        AssertEqual(DeviceStatusResolver.GetPollInterval(DeviceConnectionState.Disconnected), TimeSpan.FromSeconds(10), "Disconnected poll interval");
    }

    private static void VerifyApplyOutcomeResolution()
    {
        DeviceQueryResult ok = new DeviceQueryResult(DeviceQueryStatus.Ok);
        DeviceQueryResult notConnected = new DeviceQueryResult(DeviceQueryStatus.NotConnected);
        DeviceQueryResult timedOut = new DeviceQueryResult(DeviceQueryStatus.TimedOut);

        AssertEqual(DeviceStatusResolver.ResolveApplyOutcome(ok, ok), ApplyOutcomeKind.AppliedBoth, "Both applied");
        AssertEqual(DeviceStatusResolver.ResolveApplyOutcome(notConnected, ok), ApplyOutcomeKind.AppliedBluetooth, "BT applied");
        AssertEqual(DeviceStatusResolver.ResolveApplyOutcome(ok, notConnected), ApplyOutcomeKind.AppliedUsb, "USB applied");
        AssertEqual(DeviceStatusResolver.ResolveApplyOutcome(notConnected, notConnected), ApplyOutcomeKind.SavedRegistryOnly, "Registry only");
        AssertEqual(DeviceStatusResolver.ResolveApplyOutcome(notConnected, timedOut), ApplyOutcomeKind.SavedReloadFailed, "Timeout -> reload failed");
    }

    private static async Task VerifyBtOverlappedSyncAndAsyncSuccess()
    {
        FakeBtNativeFactory factory = new FakeBtNativeFactory();
        BtDevice.BtIoctlCoordinator coordinator = new BtDevice.BtIoctlCoordinator(factory, TimeSpan.FromMilliseconds(20));

        // 1. Synchronous immediate completion.
        factory.Enqueue(new FakeBtNativeOperation(
            onStart: (_, _) => new BtDevice.NativeIoctlStartResult(BtDevice.NativeIoctlStartStatus.Completed, Value: 91)));

        DeviceQueryResult syncRes = await coordinator.SendIoctlAsync(
            BtDevice.IOCTL_GET_BATTERY,
            expectData: true,
            TimeSpan.FromMilliseconds(500),
            CancellationToken.None);

        AssertEqual(syncRes.Status, DeviceQueryStatus.Ok, "Sync completion status");
        AssertEqual(syncRes.Value, 91u, "Sync completion value");
        Assert(!coordinator.HasOutstandingRequest, "Slot released after sync completion");
        Assert(factory.CreatedOperations[0].Disposed, "Sync operation disposed");

        // 2. Async ERROR_IO_PENDING completion before deadline.
        FakeBtNativeOperation pendingOp = new FakeBtNativeOperation(
            onStart: (_, _) => new BtDevice.NativeIoctlStartResult(BtDevice.NativeIoctlStartStatus.Pending));
        factory.Enqueue(pendingOp);

        Task<DeviceQueryResult> pendingTask = coordinator.SendIoctlAsync(
            BtDevice.IOCTL_GET_BATTERY,
            expectData: true,
            TimeSpan.FromMilliseconds(500),
            CancellationToken.None);

        await pendingOp.WaitUntilStartedAsync(TimeSpan.FromSeconds(1));
        Assert(coordinator.HasOutstandingRequest, "Slot occupied while overlapped IOCTL is pending");
        Assert(!pendingOp.Disposed, "Pending operation must not be disposed before completion");

        pendingOp.Complete(new BtDevice.NativeIoctlStartResult(BtDevice.NativeIoctlStartStatus.Completed, Value: 77));
        DeviceQueryResult asyncRes = await pendingTask;

        AssertEqual(asyncRes.Status, DeviceQueryStatus.Ok, "Async pending completion status");
        AssertEqual(asyncRes.Value, 77u, "Async pending completion value");
        Assert(!coordinator.HasOutstandingRequest, "Slot released after async completion");
        Assert(pendingOp.Disposed, "Async operation disposed after completion");
    }

    private static async Task VerifyBtImmediateSuccessRejectsShortRepliesAndAcceptsFourBytes()
    {
        uint[] shortLengths = new uint[] { 0, 1, 3 };
        foreach (uint bytesReturned in shortLengths)
        {
            FakeBtWin32Api api = new FakeBtWin32Api(
                immediateSuccess: true,
                bytesToReturn: bytesReturned,
                payloadValue: 82);
            BtDevice.BtIoctlCoordinator coordinator = new BtDevice.BtIoctlCoordinator(
                new BtDevice.Win32BtNativeIoctlFactory(api),
                TimeSpan.FromMilliseconds(20));

            DeviceQueryResult res = await coordinator.SendIoctlAsync(
                BtDevice.IOCTL_GET_BATTERY,
                expectData: true,
                TimeSpan.FromMilliseconds(500),
                CancellationToken.None);

            AssertEqual(res.Status, DeviceQueryStatus.Error, $"Immediate {bytesReturned}-byte battery reply must fail");
            Assert(!res.IsSuccess, $"Immediate {bytesReturned}-byte battery reply must not succeed");
            AssertEqual(res.Value, 0u, $"Immediate {bytesReturned}-byte battery reply must not expose value");
            Assert(!coordinator.HasOutstandingRequest, $"Slot released after immediate {bytesReturned}-byte reply");
        }

        // Valid 4-byte immediate reply succeeds.
        FakeBtWin32Api okApi = new FakeBtWin32Api(
            immediateSuccess: true,
            bytesToReturn: 4,
            payloadValue: 82);
        BtDevice.BtIoctlCoordinator okCoordinator = new BtDevice.BtIoctlCoordinator(
            new BtDevice.Win32BtNativeIoctlFactory(okApi),
            TimeSpan.FromMilliseconds(20));

        DeviceQueryResult okRes = await okCoordinator.SendIoctlAsync(
            BtDevice.IOCTL_GET_BATTERY,
            expectData: true,
            TimeSpan.FromMilliseconds(500),
            CancellationToken.None);

        AssertEqual(okRes.Status, DeviceQueryStatus.Ok, "Immediate 4-byte battery reply succeeds");
        AssertEqual(okRes.Value, 82u, "Immediate 4-byte battery value");
        Assert(!okCoordinator.HasOutstandingRequest, "Slot released after immediate 4-byte reply");

        // Reload settings (expectData: false) still succeeds with 0 bytes returned.
        FakeBtWin32Api reloadApi = new FakeBtWin32Api(
            immediateSuccess: true,
            bytesToReturn: 0,
            payloadValue: 0);
        BtDevice.BtIoctlCoordinator reloadCoordinator = new BtDevice.BtIoctlCoordinator(
            new BtDevice.Win32BtNativeIoctlFactory(reloadApi),
            TimeSpan.FromMilliseconds(20));

        DeviceQueryResult reloadRes = await reloadCoordinator.SendIoctlAsync(
            BtDevice.IOCTL_RELOAD_SETTINGS,
            expectData: false,
            TimeSpan.FromMilliseconds(500),
            CancellationToken.None);

        AssertEqual(reloadRes.Status, DeviceQueryStatus.Ok, "Immediate 0-byte reload reply succeeds");
        AssertEqual(reloadRes.Value, 0u, "Immediate reload value");
    }

    private static async Task VerifyBtPendingSuccessRejectsShortRepliesAndAcceptsFourBytes()
    {
        uint[] shortLengths = new uint[] { 0, 1, 3 };
        foreach (uint bytesReturned in shortLengths)
        {
            FakeBtWin32Api api = new FakeBtWin32Api(
                immediateSuccess: false,
                bytesToReturn: bytesReturned,
                payloadValue: 67);
            BtDevice.BtIoctlCoordinator coordinator = new BtDevice.BtIoctlCoordinator(
                new BtDevice.Win32BtNativeIoctlFactory(api),
                TimeSpan.FromMilliseconds(20));

            DeviceQueryResult res = await coordinator.SendIoctlAsync(
                BtDevice.IOCTL_GET_BATTERY,
                expectData: true,
                TimeSpan.FromMilliseconds(500),
                CancellationToken.None);

            AssertEqual(res.Status, DeviceQueryStatus.Error, $"Pending {bytesReturned}-byte battery reply must fail");
            Assert(!res.IsSuccess, $"Pending {bytesReturned}-byte battery reply must not succeed");
            AssertEqual(res.Value, 0u, $"Pending {bytesReturned}-byte battery reply must not expose value");
            Assert(!coordinator.HasOutstandingRequest, $"Slot released after pending {bytesReturned}-byte reply");
        }

        // Valid 4-byte pending overlapped reply succeeds.
        FakeBtWin32Api okApi = new FakeBtWin32Api(
            immediateSuccess: false,
            bytesToReturn: 4,
            payloadValue: 67);
        BtDevice.BtIoctlCoordinator okCoordinator = new BtDevice.BtIoctlCoordinator(
            new BtDevice.Win32BtNativeIoctlFactory(okApi),
            TimeSpan.FromMilliseconds(20));

        DeviceQueryResult okRes = await okCoordinator.SendIoctlAsync(
            BtDevice.IOCTL_GET_BATTERY,
            expectData: true,
            TimeSpan.FromMilliseconds(500),
            CancellationToken.None);

        AssertEqual(okRes.Status, DeviceQueryStatus.Ok, "Pending 4-byte battery reply succeeds");
        AssertEqual(okRes.Value, 67u, "Pending 4-byte battery value");
        Assert(!okCoordinator.HasOutstandingRequest, "Slot released after pending 4-byte reply");

        // Reload settings (expectData: false) still succeeds with 0 bytes transferred on pending path.
        FakeBtWin32Api reloadApi = new FakeBtWin32Api(
            immediateSuccess: false,
            bytesToReturn: 0,
            payloadValue: 0);
        BtDevice.BtIoctlCoordinator reloadCoordinator = new BtDevice.BtIoctlCoordinator(
            new BtDevice.Win32BtNativeIoctlFactory(reloadApi),
            TimeSpan.FromMilliseconds(20));

        DeviceQueryResult reloadRes = await reloadCoordinator.SendIoctlAsync(
            BtDevice.IOCTL_RELOAD_SETTINGS,
            expectData: false,
            TimeSpan.FromMilliseconds(500),
            CancellationToken.None);

        AssertEqual(reloadRes.Status, DeviceQueryStatus.Ok, "Pending 0-byte reload reply succeeds");
        AssertEqual(reloadRes.Value, 0u, "Pending reload value");
    }

    private static async Task VerifyBtCancelBeforeStartDoesNotLeaveRequestRunning()
    {
        FakeBtNativeFactory factory = new FakeBtNativeFactory();
        BtDevice.BtIoctlCoordinator coordinator = new BtDevice.BtIoctlCoordinator(factory, TimeSpan.FromMilliseconds(30));

        // Simulate cancellation firing before Start issues the native IOCTL.
        ManualResetEventSlim allowStart = new ManualResetEventSlim(false);
        FakeBtNativeOperation racedOp = new FakeBtNativeOperation(
            onStart: (_, _) =>
            {
                allowStart.Wait(TimeSpan.FromSeconds(1));
                return new BtDevice.NativeIoctlStartResult(
                    BtDevice.NativeIoctlStartStatus.Failed,
                    Win32Error: BtDevice.ERROR_OPERATION_ABORTED);
            });
        factory.Enqueue(racedOp);

        Task<DeviceQueryResult> task = coordinator.SendIoctlAsync(
            BtDevice.IOCTL_GET_BATTERY,
            expectData: true,
            TimeSpan.FromMilliseconds(30),
            CancellationToken.None);

        // Wait until Cancel() has fired while Start is still blocked before issuing IOCTL.
        await racedOp.WaitUntilCancelledAsync(TimeSpan.FromSeconds(1));
        allowStart.Set();

        DeviceQueryResult result = await task;
        AssertEqual(result.Status, DeviceQueryStatus.TimedOut, "Pre-IOCTL cancellation returns TimedOut");

        await WaitForConditionAsync(() => !coordinator.HasOutstandingRequest && racedOp.Disposed, TimeSpan.FromSeconds(1));
        Assert(!coordinator.HasOutstandingRequest, "Slot must be released after pre-IOCTL cancellation");
        Assert(racedOp.Disposed, "Operation must be disposed after pre-IOCTL cancellation");
    }

    private static async Task VerifyBtCancelableTimeoutDrainsAndRecovers()
    {
        FakeBtNativeFactory factory = new FakeBtNativeFactory();
        BtDevice.BtIoctlCoordinator coordinator = new BtDevice.BtIoctlCoordinator(factory, TimeSpan.FromMilliseconds(100));

        FakeBtNativeOperation cancelableOp = new FakeBtNativeOperation(
            onStart: (_, _) => new BtDevice.NativeIoctlStartResult(BtDevice.NativeIoctlStartStatus.Pending),
            completeOnCancel: true);
        factory.Enqueue(cancelableOp);

        DeviceQueryResult timedOut = await coordinator.SendIoctlAsync(
            BtDevice.IOCTL_GET_BATTERY,
            expectData: true,
            TimeSpan.FromMilliseconds(40),
            CancellationToken.None);

        AssertEqual(timedOut.Status, DeviceQueryStatus.TimedOut, "Cancelable timeout returns TimedOut");
        Assert(cancelableOp.CancelCalls >= 1, "CancelIoEx called on timeout");
        Assert(!coordinator.HasOutstandingRequest, "Cancelable driver drains slot before returning");
        Assert(cancelableOp.Disposed, "Cancelable operation disposed after drain");

        // Immediate follow-up succeeds.
        factory.Enqueue(new FakeBtNativeOperation(
            onStart: (_, _) => new BtDevice.NativeIoctlStartResult(BtDevice.NativeIoctlStartStatus.Completed, Value: 68)));

        DeviceQueryResult next = await coordinator.SendIoctlAsync(
            BtDevice.IOCTL_GET_BATTERY,
            expectData: true,
            TimeSpan.FromMilliseconds(500),
            CancellationToken.None);

        AssertEqual(next.Status, DeviceQueryStatus.Ok, "Immediate follow-up succeeds");
        AssertEqual(next.Value, 68u, "Follow-up value");
    }

    private static async Task VerifyBtRepeatedTimeoutsPreventNewNativeRequestAndRecover()
    {
        FakeBtNativeFactory factory = new FakeBtNativeFactory();
        BtDevice.BtIoctlCoordinator coordinator = new BtDevice.BtIoctlCoordinator(factory, TimeSpan.FromMilliseconds(20));

        // Non-cancelable hung overlapped operation (driver ignores CancelIoEx until later).
        FakeBtNativeOperation hungOp = new FakeBtNativeOperation(
            onStart: (_, _) => new BtDevice.NativeIoctlStartResult(BtDevice.NativeIoctlStartStatus.Pending),
            completeOnCancel: false);
        factory.Enqueue(hungOp);

        // Poll 1: issues native request #1 and times out.
        DeviceQueryResult first = await coordinator.SendIoctlAsync(
            BtDevice.IOCTL_GET_BATTERY,
            expectData: true,
            TimeSpan.FromMilliseconds(40),
            CancellationToken.None);

        AssertEqual(first.Status, DeviceQueryStatus.TimedOut, "First timeout returns TimedOut");
        Assert(hungOp.CancelCalls >= 1, "Cancel invoked on first timeout");
        Assert(coordinator.HasOutstandingRequest, "Slot stays occupied while native request is hung");
        Assert(!hungOp.Disposed, "Native buffers must remain alive while kernel IRP is outstanding");
        AssertEqual(factory.CreatedCount, 1, "Only 1 native operation created");

        // Polls 2, 3, 4: repeated timeouts must NOT issue any new native requests.
        for (int i = 0; i < 3; i++)
        {
            DeviceQueryResult repeated = await coordinator.SendIoctlAsync(
                BtDevice.IOCTL_GET_BATTERY,
                expectData: true,
                TimeSpan.FromMilliseconds(40),
                CancellationToken.None);

            AssertEqual(repeated.Status, DeviceQueryStatus.TimedOut, $"Repeated poll {i + 2} returns TimedOut");
            AssertEqual(factory.CreatedCount, 1, $"Repeated poll {i + 2} must not create a new native operation");
            Assert(coordinator.HasOutstandingRequest, $"Slot still occupied on poll {i + 2}");
            Assert(!hungOp.Disposed, $"Native buffers still alive on poll {i + 2}");
        }

        // Recovery: hung native operation finally completes.
        hungOp.Complete(new BtDevice.NativeIoctlStartResult(
            BtDevice.NativeIoctlStartStatus.Failed,
            Win32Error: BtDevice.ERROR_OPERATION_ABORTED));

        await WaitForConditionAsync(() => !coordinator.HasOutstandingRequest && hungOp.Disposed, TimeSpan.FromSeconds(1));
        Assert(!coordinator.HasOutstandingRequest, "Slot released after hung operation completes");
        Assert(hungOp.Disposed, "Hung operation disposed after completion");

        // Next poll issues a fresh native request and succeeds.
        factory.Enqueue(new FakeBtNativeOperation(
            onStart: (_, _) => new BtDevice.NativeIoctlStartResult(BtDevice.NativeIoctlStartStatus.Completed, Value: 87)));

        DeviceQueryResult recovered = await coordinator.SendIoctlAsync(
            BtDevice.IOCTL_GET_BATTERY,
            expectData: true,
            TimeSpan.FromMilliseconds(500),
            CancellationToken.None);

        AssertEqual(recovered.Status, DeviceQueryStatus.Ok, "Recovery poll succeeds");
        AssertEqual(recovered.Value, 87u, "Recovery battery value");
        AssertEqual(factory.CreatedCount, 2, "Fresh native operation issued after recovery");
        Assert(!coordinator.HasOutstandingRequest, "Slot released after recovery");
    }

    private static async Task VerifyBtCloseCancellationReturnsPromptlyAndCleansUp()
    {
        FakeBtNativeFactory factory = new FakeBtNativeFactory();
        BtDevice.BtIoctlCoordinator coordinator = new BtDevice.BtIoctlCoordinator(factory, TimeSpan.FromMilliseconds(500));

        FakeBtNativeOperation hungOp = new FakeBtNativeOperation(
            onStart: (_, _) => new BtDevice.NativeIoctlStartResult(BtDevice.NativeIoctlStartStatus.Pending),
            completeOnCancel: false);
        factory.Enqueue(hungOp);

        using CancellationTokenSource closeCts = new CancellationTokenSource();
        Task<DeviceQueryResult> inFlight = coordinator.SendIoctlAsync(
            BtDevice.IOCTL_GET_BATTERY,
            expectData: true,
            TimeSpan.FromSeconds(10),
            closeCts.Token);

        await hungOp.WaitUntilStartedAsync(TimeSpan.FromSeconds(1));

        Stopwatch sw = Stopwatch.StartNew();
        closeCts.Cancel();

        bool threwCancelled = false;
        try
        {
            await inFlight;
        }
        catch (OperationCanceledException)
        {
            threwCancelled = true;
        }
        sw.Stop();

        Assert(threwCancelled, "Window close must cancel SendIoctlAsync with OperationCanceledException");
        Assert(sw.Elapsed < TimeSpan.FromMilliseconds(300), $"Window close cancellation must be prompt (took {sw.ElapsedMilliseconds} ms)");
        Assert(hungOp.CancelCalls >= 1, "CancelIoEx called on window close");
        Assert(!hungOp.Disposed, "Operation stays alive until native completion");

        // When native IRP eventually finishes, resources are cleaned up.
        hungOp.Complete(new BtDevice.NativeIoctlStartResult(
            BtDevice.NativeIoctlStartStatus.Failed,
            Win32Error: BtDevice.ERROR_OPERATION_ABORTED));

        await WaitForConditionAsync(() => !coordinator.HasOutstandingRequest && hungOp.Disposed, TimeSpan.FromSeconds(1));
        Assert(!coordinator.HasOutstandingRequest, "Slot released when late IRP completes after close");
        Assert(hungOp.Disposed, "Operation disposed when late IRP completes after close");
    }

    private static async Task VerifyPollerRepeatedTimeoutsRecoveryAndClose()
    {
        FakeBtNativeFactory factory = new FakeBtNativeFactory();
        BtDevice.BtIoctlCoordinator coordinator = new BtDevice.BtIoctlCoordinator(factory, TimeSpan.FromMilliseconds(15));

        FakeBtNativeOperation hungBt = new FakeBtNativeOperation(
            onStart: (_, _) => new BtDevice.NativeIoctlStartResult(BtDevice.NativeIoctlStartStatus.Pending),
            completeOnCancel: false);
        factory.Enqueue(hungBt);

        List<DeviceStatusSnapshot> updates = new List<DeviceStatusSnapshot>();
        bool usbConnected = true;

        using DeviceStatusPoller poller = new DeviceStatusPoller(
            ct => coordinator.SendIoctlAsync(BtDevice.IOCTL_GET_BATTERY, true, TimeSpan.FromMilliseconds(40), ct),
            _ => Task.FromResult(usbConnected
                ? new DeviceQueryResult(DeviceQueryStatus.Ok, Value: 55)
                : new DeviceQueryResult(DeviceQueryStatus.NotConnected)),
            snapshot => updates.Add(snapshot),
            queryDeadline: TimeSpan.FromMilliseconds(100));

        // Repeated polls while BT is hung: USB keeps succeeding and BT never issues a second native request.
        await poller.RefreshAsync();
        await poller.RefreshAsync();
        await poller.RefreshAsync();

        AssertEqual(updates.Count, 3, "All 3 polls completed despite hung BT");
        AssertEqual(factory.CreatedCount, 1, "Only 1 native BT request issued across 3 polls");
        AssertEqual(updates[2].State, DeviceConnectionState.Connected, "USB still reports connected");
        AssertEqual(updates[2].Transport, DeviceTransport.Usb, "USB transport reported while BT hung");
        AssertEqual(updates[2].BatteryLevel, (uint?)55, "USB battery reported");

        // Recover BT and disconnect USB.
        usbConnected = false;
        hungBt.Complete(new BtDevice.NativeIoctlStartResult(
            BtDevice.NativeIoctlStartStatus.Failed,
            Win32Error: BtDevice.ERROR_OPERATION_ABORTED));
        await WaitForConditionAsync(() => !coordinator.HasOutstandingRequest, TimeSpan.FromSeconds(1));

        factory.Enqueue(new FakeBtNativeOperation(
            onStart: (_, _) => new BtDevice.NativeIoctlStartResult(BtDevice.NativeIoctlStartStatus.Completed, Value: 93)));

        await poller.RefreshAsync();
        AssertEqual(updates.Count, 4, "Recovery poll produced update");
        AssertEqual(updates[3].State, DeviceConnectionState.Connected, "BT recovered to Connected");
        AssertEqual(updates[3].Transport, DeviceTransport.Bluetooth, "BT transport after recovery");
        AssertEqual(updates[3].BatteryLevel, (uint?)93, "BT battery after recovery");

        // Start a hung poll and dispose poller (window close): must cancel promptly without updating UI.
        FakeBtNativeOperation hungAtClose = new FakeBtNativeOperation(
            onStart: (_, _) => new BtDevice.NativeIoctlStartResult(BtDevice.NativeIoctlStartStatus.Pending),
            completeOnCancel: false);
        factory.Enqueue(hungAtClose);

        int updatesBeforeClose = updates.Count;
        Task closeRefreshTask = poller.RefreshAsync();
        await hungAtClose.WaitUntilStartedAsync(TimeSpan.FromSeconds(1));

        Stopwatch sw = Stopwatch.StartNew();
        poller.Dispose();
        await closeRefreshTask;
        sw.Stop();

        Assert(sw.Elapsed < TimeSpan.FromMilliseconds(300), $"Poller dispose should cancel refresh promptly (took {sw.ElapsedMilliseconds} ms)");
        AssertEqual(updates.Count, updatesBeforeClose, "No status callback after poller Dispose");

        hungAtClose.Complete(new BtDevice.NativeIoctlStartResult(
            BtDevice.NativeIoctlStartStatus.Failed,
            Win32Error: BtDevice.ERROR_OPERATION_ABORTED));
        await WaitForConditionAsync(() => !coordinator.HasOutstandingRequest && hungAtClose.Disposed, TimeSpan.FromSeconds(1));
    }

    private static async Task VerifyUsbPipeStalledReadTimeoutAndRecovery()
    {
        string pipeName = $"AmtPtpTestPipe_{Guid.NewGuid():N}";
        using CancellationTokenSource serverCts = new CancellationTokenSource();

        // First server connection accepts the command byte but stalls without replying.
        Task stalledServer = Task.Run(async () =>
        {
            using NamedPipeServerStream server = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);

            await server.WaitForConnectionAsync(serverCts.Token);
            byte[] buf = new byte[1];
            _ = await server.ReadAsync(buf, serverCts.Token);

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), serverCts.Token);
            }
            catch (OperationCanceledException)
            {
            }
        });

        DeviceQueryResult stalledResult = await UsbDevice.GetBatteryWithStatusAsync(
            TimeSpan.FromMilliseconds(120),
            CancellationToken.None,
            pipeName,
            verifyServerIdentity: false);

        AssertEqual(stalledResult.Status, DeviceQueryStatus.TimedOut, "Stalled USB pipe read must return TimedOut");

        serverCts.Cancel();
        await stalledServer;

        // Second server responds normally (recovery).
        Task healthyServer = Task.Run(async () =>
        {
            using NamedPipeServerStream server = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);

            await server.WaitForConnectionAsync();
            byte[] buf = new byte[1];
            int n = await server.ReadAsync(buf);
            if (n == 1)
            {
                await server.WriteAsync(new byte[] { 0x00, 76 });
                await server.FlushAsync();
            }
        });

        DeviceQueryResult recovered = await UsbDevice.GetBatteryWithStatusAsync(
            TimeSpan.FromMilliseconds(500),
            CancellationToken.None,
            pipeName,
            verifyServerIdentity: false);

        await healthyServer;

        AssertEqual(recovered.Status, DeviceQueryStatus.Ok, "USB pipe recovers after stalled read");
        AssertEqual(recovered.Value, 76u, "Recovered USB battery value");
    }

    private static async Task WaitForConditionAsync(Func<bool> predicate, TimeSpan timeout)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (!predicate())
        {
            if (sw.Elapsed >= timeout)
                return;

            await Task.Delay(5);
        }
    }

    private sealed class FakeBtNativeFactory : BtDevice.IBtNativeIoctlFactory
    {
        private readonly Queue<FakeBtNativeOperation> _queue = new Queue<FakeBtNativeOperation>();
        public List<FakeBtNativeOperation> CreatedOperations { get; } = new List<FakeBtNativeOperation>();
        public int CreatedCount => CreatedOperations.Count;

        public void Enqueue(FakeBtNativeOperation op) => _queue.Enqueue(op);

        public BtDevice.IBtNativeIoctlOperation CreateOperation()
        {
            FakeBtNativeOperation op = _queue.Dequeue();
            CreatedOperations.Add(op);
            return op;
        }
    }

    private sealed class FakeBtNativeOperation : BtDevice.IBtNativeIoctlOperation
    {
        private readonly Func<uint, bool, BtDevice.NativeIoctlStartResult> _onStart;
        private readonly bool _completeOnCancel;
        private readonly TaskCompletionSource<bool> _startedTcs =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _cancelledTcs =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<BtDevice.NativeIoctlStartResult> _completionTcs =
            new TaskCompletionSource<BtDevice.NativeIoctlStartResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _cancelCalls;
        private bool _disposed;

        public FakeBtNativeOperation(
            Func<uint, bool, BtDevice.NativeIoctlStartResult> onStart,
            bool completeOnCancel = false)
        {
            _onStart = onStart;
            _completeOnCancel = completeOnCancel;
        }

        public int CancelCalls => Volatile.Read(ref _cancelCalls);
        public bool Disposed => Volatile.Read(ref _disposed);

        public BtDevice.NativeIoctlStartResult Start(uint code, bool expectData)
        {
            _startedTcs.TrySetResult(true);
            return _onStart(code, expectData);
        }

        public void Cancel()
        {
            Interlocked.Increment(ref _cancelCalls);
            _cancelledTcs.TrySetResult(true);

            if (_completeOnCancel)
            {
                _completionTcs.TrySetResult(new BtDevice.NativeIoctlStartResult(
                    BtDevice.NativeIoctlStartStatus.Failed,
                    Win32Error: BtDevice.ERROR_OPERATION_ABORTED));
            }
        }

        public void Complete(BtDevice.NativeIoctlStartResult result)
        {
            _completionTcs.TrySetResult(result);
        }

        public Task<BtDevice.NativeIoctlStartResult> WaitForCompletionAsync() => _completionTcs.Task;

        public Task WaitUntilStartedAsync(TimeSpan timeout) => _startedTcs.Task.WaitAsync(timeout);

        public Task WaitUntilCancelledAsync(TimeSpan timeout) => _cancelledTcs.Task.WaitAsync(timeout);

        public void Dispose()
        {
            Volatile.Write(ref _disposed, true);
        }
    }

    private sealed class FakeBtWin32Api : BtDevice.IBtWin32Api
    {
        private readonly bool _immediateSuccess;
        private readonly uint _bytesToReturn;
        private readonly uint _payloadValue;
        private IntPtr _pendingOutBuffer;
        private uint _pendingOutBufferSize;

        public FakeBtWin32Api(bool immediateSuccess, uint bytesToReturn, uint payloadValue)
        {
            _immediateSuccess = immediateSuccess;
            _bytesToReturn = bytesToReturn;
            _payloadValue = payloadValue;
        }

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
            lastError = 0;
            return new SafeFileHandle(new IntPtr(1), ownsHandle: false);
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
            if (_immediateSuccess)
            {
                WriteReplyBytes(lpOutBuffer, nOutBufferSize, _bytesToReturn, _payloadValue);
                lpBytesReturned = _bytesToReturn;
                lastError = 0;
                return true;
            }

            _pendingOutBuffer = lpOutBuffer;
            _pendingOutBufferSize = nOutBufferSize;
            lpBytesReturned = 0;
            lastError = BtDevice.ERROR_IO_PENDING;

            _ = Task.Run(async () =>
            {
                await Task.Delay(10).ConfigureAwait(false);
                try
                {
                    waitEvent.Set();
                }
                catch (ObjectDisposedException)
                {
                }
            });

            return false;
        }

        public bool GetOverlappedResult(
            SafeFileHandle hFile,
            IntPtr lpOverlapped,
            out uint lpNumberOfBytesTransferred,
            bool bWait,
            out int lastError)
        {
            WriteReplyBytes(_pendingOutBuffer, _pendingOutBufferSize, _bytesToReturn, _payloadValue);
            lpNumberOfBytesTransferred = _bytesToReturn;
            lastError = 0;
            return true;
        }

        public bool CancelIoEx(SafeFileHandle hFile, IntPtr lpOverlapped) => true;

        private static void WriteReplyBytes(IntPtr buffer, uint bufferSize, uint bytesToWrite, uint value)
        {
            if (buffer == IntPtr.Zero || bufferSize == 0 || bytesToWrite == 0)
                return;

            byte[] raw = BitConverter.GetBytes(value);
            uint count = Math.Min(Math.Min(bytesToWrite, bufferSize), (uint)raw.Length);
            for (int i = 0; i < count; i++)
            {
                Marshal.WriteByte(buffer, i, raw[i]);
            }
        }
    }
}
