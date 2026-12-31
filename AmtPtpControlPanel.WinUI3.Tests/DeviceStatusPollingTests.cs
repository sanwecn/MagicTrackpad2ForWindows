using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.Shared;
using AmtPtpControlPanel.WinUI3;

static class DeviceStatusPollingTests
{
    public static int RunAll()
    {
        int passed = 0;

        VerifyDeviceStatusResolutionAndIntervals();
        Pass("DeviceStatus.ResolutionAndIntervals", ref passed);

        VerifyApplyOutcomeResolution();
        Pass("DeviceStatus.ApplyOutcomeResolution", ref passed);

        VerifyPollerWithSharedTransportsSurvivesTimeoutsAndRecovers().GetAwaiter().GetResult();
        Pass("DeviceStatusPoller.SharedTransportsSurviveTimeoutsAndRecover", ref passed);

        VerifyPollerWithSharedClientSurvivesTimeoutsCoalescesAndRecovers().GetAwaiter().GetResult();
        Pass("DeviceStatusPoller.SharedClientSurvivesTimeoutsCoalescesAndRecovers", ref passed);

        VerifyPollerWindowCloseCancelsInFlightSharedTransportsPromptly().GetAwaiter().GetResult();
        Pass("DeviceStatusPoller.WindowCloseCancelsSharedTransportsPromptly", ref passed);

        VerifyPollerWindowCloseCancelsInFlightSharedClientPromptly().GetAwaiter().GetResult();
        Pass("DeviceStatusPoller.WindowCloseCancelsSharedClientPromptly", ref passed);

        VerifyPollerWithRealNamedPipeTimeoutAndRecovery().GetAwaiter().GetResult();
        Pass("DeviceStatusPoller.RealNamedPipeTimeoutAndRecovery", ref passed);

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

    private static void VerifyDeviceStatusResolutionAndIntervals()
    {
        DateTime now = new DateTime(2026, 12, 30, 12, 0, 0);

        DeviceStatusSnapshot btOk = DeviceStatusResolver.Resolve(
            new IoctlResult(true, 82u, 0, false),
            new UsbPipeResult(false, 0u, "Not connected", DeviceIpcFailureKind.Disconnected),
            now);
        AssertEqual(btOk.State, DeviceConnectionState.Connected, "BT connected state");
        AssertEqual(btOk.Transport, DeviceBatterySource.Bluetooth, "BT transport");
        AssertEqual(btOk.BatteryLevel, (uint?)82, "BT battery level");
        AssertEqual(btOk.LastChecked, (DateTime?)now, "BT last checked");

        DeviceStatusSnapshot usbOk = DeviceStatusResolver.Resolve(
            IoctlResult.CreateTimeout(),
            new UsbPipeResult(true, 64u, string.Empty, DeviceIpcFailureKind.None),
            now);
        AssertEqual(usbOk.State, DeviceConnectionState.Connected, "USB connected when BT timed out");
        AssertEqual(usbOk.Transport, DeviceBatterySource.Usb, "USB transport");
        AssertEqual(usbOk.BatteryLevel, (uint?)64, "USB battery level");

        DeviceStatusSnapshot warming = DeviceStatusResolver.Resolve(
            new IoctlResult(false, 0u, IoctlResult.ErrorNotReady, openFailed: false),
            new UsbPipeResult(false, 0u, "Not connected", DeviceIpcFailureKind.Disconnected),
            now);
        AssertEqual(warming.State, DeviceConnectionState.WarmingUp, "BT ERROR_NOT_READY -> WarmingUp");
        AssertEqual(warming.Transport, DeviceBatterySource.Bluetooth, "WarmingUp transport is Bluetooth");
        AssertEqual(warming.BatteryLevel, (uint?)null, "WarmingUp clears battery level");

        DeviceStatusSnapshot openFailedNotReady = DeviceStatusResolver.Resolve(
            new IoctlResult(false, 0u, IoctlResult.ErrorNotReady, openFailed: true),
            new UsbPipeResult(false, 0u, "Not connected", DeviceIpcFailureKind.Disconnected),
            now);
        AssertEqual(openFailedNotReady.State, DeviceConnectionState.Disconnected, "OpenFailed ERROR_NOT_READY is Disconnected");

        DeviceStatusSnapshot outOfRange = DeviceStatusResolver.Resolve(
            new IoctlResult(true, 255u, 0, false),
            new UsbPipeResult(false, 0u, "Not connected", DeviceIpcFailureKind.Disconnected),
            now);
        AssertEqual(outOfRange.State, DeviceConnectionState.Disconnected, "Out-of-range battery treated as Disconnected");
        AssertEqual(outOfRange.BatteryLevel, (uint?)null, "Disconnected clears battery level");

        DeviceStatusSnapshot fromClientOk = DeviceStatusResolver.Resolve(
            new BatteryQueryResult(true, DeviceBatterySource.Usb, 71u),
            now);
        AssertEqual(fromClientOk.State, DeviceConnectionState.Connected, "BatteryQueryResult connected");
        AssertEqual(fromClientOk.Transport, DeviceBatterySource.Usb, "BatteryQueryResult USB transport");
        AssertEqual(fromClientOk.BatteryLevel, (uint?)71, "BatteryQueryResult battery level");

        DeviceStatusSnapshot fromClientTimeout = DeviceStatusResolver.Resolve(
            new BatteryQueryResult(
                false,
                DeviceBatterySource.None,
                0u,
                DeviceIpcFailureKind.TimedOut,
                DeviceIpcFailureKind.TimedOut,
                DeviceIpcFailureKind.Disconnected),
            now);
        AssertEqual(fromClientTimeout.State, DeviceConnectionState.Disconnected, "BatteryQueryResult timeout -> Disconnected");
        AssertEqual(fromClientTimeout.BatteryLevel, (uint?)null, "BatteryQueryResult timeout clears battery");

        AssertEqual(DeviceStatusResolver.GetPollInterval(DeviceConnectionState.WarmingUp), TimeSpan.FromSeconds(1), "Warm-up poll interval");
        AssertEqual(DeviceStatusResolver.GetPollInterval(DeviceConnectionState.Connected), TimeSpan.FromSeconds(10), "Normal poll interval");
        AssertEqual(DeviceStatusResolver.GetPollInterval(DeviceConnectionState.Disconnected), TimeSpan.FromSeconds(10), "Disconnected poll interval");
    }

    private static void VerifyApplyOutcomeResolution()
    {
        static string Fallback(string _, string fallback) => fallback;

        ApplyFeedback bothOk = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(
                usbSucceeded: true,
                bluetoothSucceeded: true,
                usbFailureKind: DeviceIpcFailureKind.None,
                bluetoothFailureKind: DeviceIpcFailureKind.None),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(bothOk.Severity, ApplyStatusSeverity.Success, "Both transports applied severity");
        AssertEqual(bothOk.RetryAction, ApplyRetryAction.None, "Both transports applied retry action");
        AssertEqual(bothOk.Detail, (string?)null, "Both transports applied has no error detail");

        ApplyFeedback btOnlyDisconnectedUsb = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(
                usbSucceeded: false,
                bluetoothSucceeded: true,
                usbFailureKind: DeviceIpcFailureKind.Disconnected,
                bluetoothFailureKind: DeviceIpcFailureKind.None),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(btOnlyDisconnectedUsb.Severity, ApplyStatusSeverity.Success, "BT succeeded + USB disconnected -> Success");
        AssertEqual(btOnlyDisconnectedUsb.RetryAction, ApplyRetryAction.None, "BT succeeded + USB disconnected retry action");
        AssertEqual(btOnlyDisconnectedUsb.Detail, (string?)null, "BT succeeded + USB disconnected omits detail");
        Assert(btOnlyDisconnectedUsb.Message.Contains("Bluetooth"), "BT-only message mentions Bluetooth");

        ApplyFeedback usbOnlyDisconnectedBt = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(
                usbSucceeded: true,
                bluetoothSucceeded: false,
                usbFailureKind: DeviceIpcFailureKind.None,
                bluetoothFailureKind: DeviceIpcFailureKind.Disconnected),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(usbOnlyDisconnectedBt.Severity, ApplyStatusSeverity.Success, "USB succeeded + BT disconnected -> Success");
        AssertEqual(usbOnlyDisconnectedBt.RetryAction, ApplyRetryAction.None, "USB succeeded + BT disconnected retry action");
        AssertEqual(usbOnlyDisconnectedBt.Detail, (string?)null, "USB succeeded + BT disconnected omits detail");
        Assert(usbOnlyDisconnectedBt.Message.Contains("USB"), "USB-only message mentions USB");

        // Partial direction 1: USB timed out while Bluetooth succeeded must NOT report pure success.
        ApplyFeedback btOkUsbTimeout = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(
                usbSucceeded: false,
                bluetoothSucceeded: true,
                usbFailureKind: DeviceIpcFailureKind.TimedOut,
                bluetoothFailureKind: DeviceIpcFailureKind.None),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(btOkUsbTimeout.Severity, ApplyStatusSeverity.Error, "BT succeeded + USB TimedOut -> Error");
        AssertEqual(btOkUsbTimeout.RetryAction, ApplyRetryAction.RetryReload, "BT succeeded + USB TimedOut retry action");
        Assert(
            btOkUsbTimeout.Message.Contains("Bluetooth") && btOkUsbTimeout.Message.Contains("USB"),
            "BT succeeded + USB TimedOut summary mentions both transports");
        Assert(
            btOkUsbTimeout.Detail != null && btOkUsbTimeout.Detail.Contains("USB: Timed out"),
            "BT succeeded + USB TimedOut detail reports USB timeout");

        // Partial direction 2: Bluetooth timed out while USB succeeded must NOT report pure success.
        ApplyFeedback usbOkBtTimeout = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(
                usbSucceeded: true,
                bluetoothSucceeded: false,
                usbFailureKind: DeviceIpcFailureKind.None,
                bluetoothFailureKind: DeviceIpcFailureKind.TimedOut),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(usbOkBtTimeout.Severity, ApplyStatusSeverity.Error, "USB succeeded + BT TimedOut -> Error");
        AssertEqual(usbOkBtTimeout.RetryAction, ApplyRetryAction.RetryReload, "USB succeeded + BT TimedOut retry action");
        Assert(
            usbOkBtTimeout.Message.Contains("USB") && usbOkBtTimeout.Message.Contains("Bluetooth"),
            "USB succeeded + BT TimedOut summary mentions both transports");
        Assert(
            usbOkBtTimeout.Detail != null && usbOkBtTimeout.Detail.Contains("Bluetooth: Timed out"),
            "USB succeeded + BT TimedOut detail reports Bluetooth timeout");

        // Partial direction with DeviceError on either transport.
        ApplyFeedback btOkUsbError = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(
                usbSucceeded: false,
                bluetoothSucceeded: true,
                usbFailureKind: DeviceIpcFailureKind.DeviceError,
                bluetoothFailureKind: DeviceIpcFailureKind.None),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(btOkUsbError.Severity, ApplyStatusSeverity.Error, "BT succeeded + USB DeviceError -> Error");
        Assert(
            btOkUsbError.Detail != null && btOkUsbError.Detail.Contains("USB: Driver error"),
            "BT succeeded + USB DeviceError detail reports USB driver error");

        ApplyFeedback usbOkBtError = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(
                usbSucceeded: true,
                bluetoothSucceeded: false,
                usbFailureKind: DeviceIpcFailureKind.None,
                bluetoothFailureKind: DeviceIpcFailureKind.DeviceError),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(usbOkBtError.Severity, ApplyStatusSeverity.Error, "USB succeeded + BT DeviceError -> Error");
        Assert(
            usbOkBtError.Detail != null && usbOkBtError.Detail.Contains("Bluetooth: Driver error"),
            "USB succeeded + BT DeviceError detail reports Bluetooth driver error");

        ApplyFeedback bothDisconnected = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(
                usbSucceeded: false,
                bluetoothSucceeded: false,
                usbFailureKind: DeviceIpcFailureKind.Disconnected,
                bluetoothFailureKind: DeviceIpcFailureKind.Disconnected),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(bothDisconnected.Severity, ApplyStatusSeverity.Informational, "Both disconnected -> Informational");
        AssertEqual(bothDisconnected.Detail, (string?)null, "Both disconnected has no error detail");

        ApplyFeedback btTimeoutUsbDisconnected = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(
                usbSucceeded: false,
                bluetoothSucceeded: false,
                usbFailureKind: DeviceIpcFailureKind.Disconnected,
                bluetoothFailureKind: DeviceIpcFailureKind.TimedOut),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(btTimeoutUsbDisconnected.Severity, ApplyStatusSeverity.Error, "USB disconnected + BT timeout -> Error");
        Assert(
            btTimeoutUsbDisconnected.Detail != null
            && btTimeoutUsbDisconnected.Detail.Contains("Bluetooth: Timed out")
            && !btTimeoutUsbDisconnected.Detail.Contains("USB:"),
            "Disconnected USB is omitted from error detail");

        ApplyFeedback usbErrorBtDisconnected = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(
                usbSucceeded: false,
                bluetoothSucceeded: false,
                usbFailureKind: DeviceIpcFailureKind.DeviceError,
                bluetoothFailureKind: DeviceIpcFailureKind.Disconnected),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(usbErrorBtDisconnected.Severity, ApplyStatusSeverity.Error, "USB device error + BT disconnected -> Error");
        Assert(
            usbErrorBtDisconnected.Detail != null
            && usbErrorBtDisconnected.Detail.Contains("USB: Driver error")
            && !usbErrorBtDisconnected.Detail.Contains("Bluetooth:"),
            "Disconnected Bluetooth is omitted from error detail");

        ApplyFeedback bothFailed = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(
                usbSucceeded: false,
                bluetoothSucceeded: false,
                usbFailureKind: DeviceIpcFailureKind.TimedOut,
                bluetoothFailureKind: DeviceIpcFailureKind.DeviceError),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(bothFailed.Severity, ApplyStatusSeverity.Error, "Both failed -> Error");
        Assert(
            bothFailed.Detail != null
            && bothFailed.Detail.Contains("USB: Timed out")
            && bothFailed.Detail.Contains("Bluetooth: Driver error"),
            "Both failed detail includes both transports");
    }

    private static async Task VerifyPollerWithSharedTransportsSurvivesTimeoutsAndRecovers()
    {
        int btMode = 0; // 0 = stall/timeout, 1 = warming up, 2 = connected 88%
        bool usbConnected = true;

        FakeBluetoothExecutor btExecutor = new FakeBluetoothExecutor(async (_, _, _, ct) =>
        {
            int mode = Volatile.Read(ref btMode);
            if (mode == 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                return new IoctlResult(true, 99u, 0, false);
            }

            if (mode == 1)
                return new IoctlResult(false, 0u, IoctlResult.ErrorNotReady, openFailed: false);

            return new IoctlResult(true, 88u, 0, false);
        });

        FakeUsbPipeConnector usbConnector = new FakeUsbPipeConnector((_, _, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            if (!Volatile.Read(ref usbConnected))
                throw new FileNotFoundException("USB pipe absent.");

            return Task.FromResult<Stream>(new FakePipeStream(TimeSpan.Zero, new byte[] { UsbPipeClient.StatusOk, 55 }));
        });

        DeviceIpcOptions options = new DeviceIpcOptions
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(50),
            ReadTimeout = TimeSpan.FromMilliseconds(80),
            BluetoothTimeout = TimeSpan.FromMilliseconds(80)
        };

        BluetoothDeviceClient btClient = new BluetoothDeviceClient(options, btExecutor);
        UsbPipeClient usbClient = new UsbPipeClient(options, usbConnector);
        List<DeviceStatusSnapshot> updates = new List<DeviceStatusSnapshot>();

        using DeviceStatusPoller poller = new DeviceStatusPoller(
            btClient,
            usbClient,
            snapshot => updates.Add(snapshot),
            queryDeadline: TimeSpan.FromMilliseconds(200));

        // Repeated polls while BT stalls: USB keeps succeeding and poller never sticks.
        await poller.RefreshAsync();
        await poller.RefreshAsync();
        Assert(!poller.IsRefreshing, "Poller cleared refreshing state after BT timeouts");
        AssertEqual(updates.Count, 2, "Both polls emitted updates");
        AssertEqual(updates[1].State, DeviceConnectionState.Connected, "USB remains connected despite BT timeout");
        AssertEqual(updates[1].Transport, DeviceBatterySource.Usb, "USB transport reported");
        AssertEqual(updates[1].BatteryLevel, (uint?)55, "USB battery level");

        // Disconnect USB while BT is still stalled -> transitions to Disconnected and clears cached level.
        Volatile.Write(ref usbConnected, false);
        await poller.RefreshAsync();
        AssertEqual(updates[2].State, DeviceConnectionState.Disconnected, "Disconnected when both fail");
        AssertEqual(updates[2].BatteryLevel, (uint?)null, "Stale battery level cleared");

        // BT transitions to ERROR_NOT_READY warm-up -> WarmingUp (1s cadence).
        Volatile.Write(ref btMode, 1);
        await poller.RefreshAsync();
        AssertEqual(updates[3].State, DeviceConnectionState.WarmingUp, "BT warm-up detected via shared IoctlResult");
        AssertEqual(updates[3].Transport, DeviceBatterySource.Bluetooth, "WarmingUp transport");
        AssertEqual(DeviceStatusResolver.GetPollInterval(updates[3].State), TimeSpan.FromSeconds(1), "Warm-up uses 1s interval");

        // BT recovers with 88% battery -> Connected (10s cadence).
        Volatile.Write(ref btMode, 2);
        await poller.RefreshAsync();
        AssertEqual(updates[4].State, DeviceConnectionState.Connected, "BT recovered to Connected");
        AssertEqual(updates[4].Transport, DeviceBatterySource.Bluetooth, "BT transport after recovery");
        AssertEqual(updates[4].BatteryLevel, (uint?)88, "BT battery after recovery");
        AssertEqual(DeviceStatusResolver.GetPollInterval(updates[4].State), TimeSpan.FromSeconds(10), "Connected uses 10s interval");
    }

    private static async Task VerifyPollerWithSharedClientSurvivesTimeoutsCoalescesAndRecovers()
    {
        int pollAttempt = 0;
        TaskCompletionSource<bool> firstPollStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseFirstPoll = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        FakeBluetoothExecutor btExecutor = new FakeBluetoothExecutor(async (_, _, _, ct) =>
        {
            int attempt = Interlocked.Increment(ref pollAttempt);
            if (attempt == 1)
            {
                firstPollStarted.TrySetResult(true);
                await releaseFirstPoll.Task.WaitAsync(ct).ConfigureAwait(false);
                // Simulate timeout on first poll; DeviceIpcClient will fall back to USB.
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }

            if (attempt == 2)
                return new IoctlResult(true, 92u, 0, false);

            return new IoctlResult(false, 0u, IoctlResult.ErrorDeviceNotConnected, openFailed: false);
        });

        FakeUsbPipeConnector usbConnector = new FakeUsbPipeConnector((_, _, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<Stream>(new FakePipeStream(TimeSpan.Zero, new byte[] { UsbPipeClient.StatusOk, 61 }));
        });

        DeviceIpcOptions options = new DeviceIpcOptions
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(50),
            ReadTimeout = TimeSpan.FromMilliseconds(80),
            BluetoothTimeout = TimeSpan.FromMilliseconds(80)
        };

        DeviceIpcClient ipcClient = new DeviceIpcClient(
            new UsbPipeClient(options, usbConnector),
            new BluetoothDeviceClient(options, btExecutor));

        List<DeviceStatusSnapshot> updates = new List<DeviceStatusSnapshot>();
        using DeviceStatusPoller poller = new DeviceStatusPoller(
            ipcClient,
            snapshot => updates.Add(snapshot),
            queryDeadline: TimeSpan.FromMilliseconds(350));

        // Start poll #1 and queue overlapping refreshes while it is in flight.
        Task firstRefresh = poller.RefreshAsync();
        await firstPollStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));

        // Overlapping calls coalesce into a single queued follow-up refresh.
        await poller.RefreshAsync();
        await poller.RefreshAsync();
        Assert(poller.IsRefreshQueued, "Overlapping refresh should be coalesced");

        releaseFirstPoll.TrySetResult(true);
        await firstRefresh;

        Assert(!poller.IsRefreshing, "Poller not stuck after coalesced refresh");
        Assert(!poller.IsRefreshQueued, "Queued flag cleared");
        AssertEqual(updates.Count, 2, "Initial poll + single coalesced follow-up emitted");
        AssertEqual(updates[0].Transport, DeviceBatterySource.Usb, "First poll fell back to USB after BT timeout");
        AssertEqual(updates[0].BatteryLevel, (uint?)61, "First poll USB battery");
        AssertEqual(updates[1].Transport, DeviceBatterySource.Bluetooth, "Coalesced follow-up recovered on BT");
        AssertEqual(updates[1].BatteryLevel, (uint?)92, "Coalesced follow-up BT battery");
    }

    private static async Task VerifyPollerWindowCloseCancelsInFlightSharedTransportsPromptly()
    {
        TaskCompletionSource<bool> btStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> usbStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        FakeBluetoothExecutor btExecutor = new FakeBluetoothExecutor(async (_, _, _, ct) =>
        {
            btStarted.TrySetResult(true);
            await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            return new IoctlResult(true, 99u, 0, false);
        });

        FakePipeStream? stalledPipe = null;
        FakeUsbPipeConnector usbConnector = new FakeUsbPipeConnector((_, _, ct) =>
        {
            usbStarted.TrySetResult(true);
            stalledPipe = new FakePipeStream(TimeSpan.FromSeconds(10), new byte[] { UsbPipeClient.StatusOk, 50 });
            return Task.FromResult<Stream>(stalledPipe);
        });

        DeviceIpcOptions options = new DeviceIpcOptions
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ReadTimeout = TimeSpan.FromSeconds(10),
            BluetoothTimeout = TimeSpan.FromSeconds(10)
        };

        List<DeviceStatusSnapshot> updates = new List<DeviceStatusSnapshot>();
        using DeviceStatusPoller poller = new DeviceStatusPoller(
            new BluetoothDeviceClient(options, btExecutor),
            new UsbPipeClient(options, usbConnector),
            snapshot => updates.Add(snapshot),
            queryDeadline: TimeSpan.FromSeconds(10));

        Task inFlight = poller.RefreshAsync();
        await Task.WhenAll(
            btStarted.Task.WaitAsync(TimeSpan.FromSeconds(1)),
            usbStarted.Task.WaitAsync(TimeSpan.FromSeconds(1)));

        Stopwatch sw = Stopwatch.StartNew();
        poller.Dispose();
        await inFlight;
        sw.Stop();

        Assert(sw.Elapsed < TimeSpan.FromMilliseconds(350), $"Window close must cancel shared transports promptly (took {sw.ElapsedMilliseconds} ms)");
        AssertEqual(updates.Count, 0, "No UI callback after Dispose");
        Assert(!poller.IsRefreshing, "IsRefreshing reset on Dispose");
        await btExecutor.WaitForCancellationAsync(TimeSpan.FromMilliseconds(500));
        Assert(btExecutor.LastTokenWasCancelled, "Bluetooth transport received cancellation");
        Assert(stalledPipe != null && stalledPipe.WasDisposed, "USB pipe stream disposed on window close");
    }

    private static async Task VerifyPollerWindowCloseCancelsInFlightSharedClientPromptly()
    {
        TaskCompletionSource<bool> btStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        FakeBluetoothExecutor btExecutor = new FakeBluetoothExecutor(async (_, _, _, ct) =>
        {
            btStarted.TrySetResult(true);
            await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            return new IoctlResult(true, 99u, 0, false);
        });

        FakeUsbPipeConnector usbConnector = new FakeUsbPipeConnector((_, _, _) =>
            throw new FileNotFoundException("USB pipe absent."));

        DeviceIpcOptions options = new DeviceIpcOptions
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ReadTimeout = TimeSpan.FromSeconds(10),
            BluetoothTimeout = TimeSpan.FromSeconds(10)
        };

        DeviceIpcClient ipcClient = new DeviceIpcClient(
            new UsbPipeClient(options, usbConnector),
            new BluetoothDeviceClient(options, btExecutor));

        List<DeviceStatusSnapshot> updates = new List<DeviceStatusSnapshot>();
        using DeviceStatusPoller poller = new DeviceStatusPoller(
            ipcClient,
            snapshot => updates.Add(snapshot),
            queryDeadline: TimeSpan.FromSeconds(10));

        Task inFlight = poller.RefreshAsync();
        await btStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Stopwatch sw = Stopwatch.StartNew();
        poller.Dispose();
        await inFlight;
        sw.Stop();

        Assert(sw.Elapsed < TimeSpan.FromMilliseconds(350), $"Window close must cancel shared DeviceIpcClient promptly (took {sw.ElapsedMilliseconds} ms)");
        AssertEqual(updates.Count, 0, "No UI callback after Dispose");
        Assert(!poller.IsRefreshing, "IsRefreshing reset on Dispose");
        await btExecutor.WaitForCancellationAsync(TimeSpan.FromMilliseconds(500));
        Assert(btExecutor.LastTokenWasCancelled, "Shared client propagated cancellation to Bluetooth transport");
    }

    private static async Task VerifyPollerWithRealNamedPipeTimeoutAndRecovery()
    {
        string pipeName = $"AmtPtpPollerPipe_{Guid.NewGuid():N}";
        using CancellationTokenSource serverCts = new CancellationTokenSource();

        // First server accepts command byte then stalls without replying.
        Task stalledServer = Task.Run(async () =>
        {
            using NamedPipeServerStream server = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);

            await server.WaitForConnectionAsync(serverCts.Token).ConfigureAwait(false);
            byte[] buf = new byte[1];
            _ = await server.ReadAsync(buf, serverCts.Token).ConfigureAwait(false);

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), serverCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        });

        FakeBluetoothExecutor disconnectedBt = new FakeBluetoothExecutor((_, _, _, _) =>
            Task.FromResult(IoctlResult.CreateDisconnected(IoctlResult.ErrorFileNotFound, openFailed: true)));

        DeviceIpcOptions options = new DeviceIpcOptions
        {
            PipeName = pipeName,
            ConnectTimeout = TimeSpan.FromMilliseconds(200),
            ReadTimeout = TimeSpan.FromMilliseconds(120),
            BluetoothTimeout = TimeSpan.FromMilliseconds(120)
        };

        UsbPipeClient usbClient = new UsbPipeClient(
            options,
            new UsbPipeClient.NamedPipeConnector(_ => true, enforceTrustPolicy: false));
        BluetoothDeviceClient btClient = new BluetoothDeviceClient(options, disconnectedBt);

        List<DeviceStatusSnapshot> updates = new List<DeviceStatusSnapshot>();
        using DeviceStatusPoller poller = new DeviceStatusPoller(
            btClient,
            usbClient,
            snapshot => updates.Add(snapshot),
            queryDeadline: TimeSpan.FromMilliseconds(400));

        await poller.RefreshAsync();
        AssertEqual(updates.Count, 1, "Stalled real pipe poll completed");
        AssertEqual(updates[0].State, DeviceConnectionState.Disconnected, "Stalled USB pipe resolves to Disconnected");
        Assert(!poller.IsRefreshing, "Poller not stuck after real pipe timeout");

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

            await server.WaitForConnectionAsync().ConfigureAwait(false);
            byte[] buf = new byte[1];
            int n = await server.ReadAsync(buf).ConfigureAwait(false);
            if (n == 1)
            {
                await server.WriteAsync(new byte[] { UsbPipeClient.StatusOk, 76 }).ConfigureAwait(false);
                await server.FlushAsync().ConfigureAwait(false);
            }
        });

        await poller.RefreshAsync();
        await healthyServer;

        AssertEqual(updates.Count, 2, "Recovery poll emitted update");
        AssertEqual(updates[1].State, DeviceConnectionState.Connected, "Real pipe recovered to Connected");
        AssertEqual(updates[1].Transport, DeviceBatterySource.Usb, "Recovered USB transport");
        AssertEqual(updates[1].BatteryLevel, (uint?)76, "Recovered USB battery level");
    }

    private sealed class FakeBluetoothExecutor : IBluetoothIoctlExecutor
    {
        private readonly Func<string, uint, bool, CancellationToken, Task<IoctlResult>> _handler;
        private readonly TaskCompletionSource<bool> _cancelledTcs =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool LastTokenWasCancelled { get; private set; }

        public FakeBluetoothExecutor(Func<string, uint, bool, CancellationToken, Task<IoctlResult>> handler)
        {
            _handler = handler;
        }

        public Task WaitForCancellationAsync(TimeSpan timeout) => _cancelledTcs.Task.WaitAsync(timeout);

        public Task<IoctlResult> ExecuteAsync(
            string devicePath,
            uint controlCode,
            uint inputValue,
            bool hasInput,
            bool expectData,
            CancellationToken cancellationToken) =>
            ExecuteAsync(devicePath, controlCode, expectData, cancellationToken);

        public async Task<IoctlResult> ExecuteAsync(
            string devicePath,
            uint controlCode,
            bool expectData,
            CancellationToken cancellationToken)
        {
            using (cancellationToken.Register(() =>
            {
                LastTokenWasCancelled = true;
                _cancelledTcs.TrySetResult(true);
            }))
            {
                try
                {
                    return await _handler(devicePath, controlCode, expectData, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        LastTokenWasCancelled = true;
                        _cancelledTcs.TrySetResult(true);
                    }
                }
            }
        }
    }

    private sealed class FakeUsbPipeConnector : IUsbPipeConnector
    {
        private readonly Func<string, TimeSpan, CancellationToken, Task<Stream>> _handler;

        public FakeUsbPipeConnector(Func<string, TimeSpan, CancellationToken, Task<Stream>> handler)
        {
            _handler = handler;
        }

        public Task<Stream> ConnectAsync(string pipeName, TimeSpan connectTimeout, CancellationToken cancellationToken)
        {
            return _handler(pipeName, connectTimeout, cancellationToken);
        }
    }

    private sealed class FakePipeStream : Stream
    {
        private readonly TimeSpan _readDelay;
        private readonly byte[] _responseBytes;
        private int _offset;

        public bool WasDisposed { get; private set; }

        public FakePipeStream(TimeSpan readDelay, byte[] responseBytes)
        {
            _readDelay = readDelay;
            _responseBytes = responseBytes;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_readDelay > TimeSpan.Zero)
                await Task.Delay(_readDelay, cancellationToken).ConfigureAwait(false);

            if (_offset >= _responseBytes.Length)
                return 0;

            int toCopy = Math.Min(count, _responseBytes.Length - _offset);
            Array.Copy(_responseBytes, _offset, buffer, offset, toCopy);
            _offset += toCopy;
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
}
