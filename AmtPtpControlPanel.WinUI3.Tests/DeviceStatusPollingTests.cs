using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.Shared;
using AmtPtpControlPanel.WinUI3;
using Xunit;

public sealed class DeviceStatusPollingTests
{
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

    [Fact]
    public void VerifyDeviceStatusResolutionAndIntervals()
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

        DeviceStatusSnapshot btOkUsbTimeout = DeviceStatusResolver.Resolve(
            new IoctlResult(true, 82u, 0, false),
            new UsbPipeResult(false, 0u, "Timed out", DeviceIpcFailureKind.TimedOut),
            now);
        AssertEqual(btOkUsbTimeout.State, DeviceConnectionState.Connected, "BT connected when USB timed out");
        AssertEqual(btOkUsbTimeout.Transport, DeviceBatterySource.Bluetooth, "BT transport when USB timed out");
        AssertEqual(btOkUsbTimeout.BatteryLevel, (uint?)82, "BT battery level when USB timed out");

        DeviceStatusSnapshot usbOk = DeviceStatusResolver.Resolve(
            IoctlResult.CreateTimeout(),
            new UsbPipeResult(true, 64u, string.Empty, DeviceIpcFailureKind.None),
            now);
        AssertEqual(usbOk.State, DeviceConnectionState.Connected, "USB connected when BT timed out");
        AssertEqual(usbOk.Transport, DeviceBatterySource.Usb, "USB transport");
        AssertEqual(usbOk.BatteryLevel, (uint?)64, "USB battery level");

        DeviceStatusSnapshot usbOkBtError = DeviceStatusResolver.Resolve(
            new IoctlResult(false, 0u, IoctlResult.ErrorAccessDenied, openFailed: true),
            new UsbPipeResult(true, 64u, string.Empty, DeviceIpcFailureKind.None),
            now);
        AssertEqual(usbOkBtError.State, DeviceConnectionState.Connected, "USB connected when BT has driver error");
        AssertEqual(usbOkBtError.Transport, DeviceBatterySource.Usb, "USB transport when BT has driver error");
        AssertEqual(usbOkBtError.BatteryLevel, (uint?)64, "USB battery level when BT has driver error");

        DeviceStatusSnapshot warming = DeviceStatusResolver.Resolve(
            new IoctlResult(false, 0u, IoctlResult.ErrorNotReady, openFailed: false),
            new UsbPipeResult(false, 0u, "Not connected", DeviceIpcFailureKind.Disconnected),
            now);
        AssertEqual(warming.State, DeviceConnectionState.WarmingUp, "BT ERROR_NOT_READY -> WarmingUp");
        AssertEqual(warming.Transport, DeviceBatterySource.Bluetooth, "WarmingUp transport is Bluetooth");
        AssertEqual(warming.BatteryLevel, (uint?)null, "WarmingUp clears battery level");

        DeviceStatusSnapshot warmingWithUsbTimeout = DeviceStatusResolver.Resolve(
            new IoctlResult(false, 0u, IoctlResult.ErrorNotReady, openFailed: false),
            new UsbPipeResult(false, 0u, "Timed out", DeviceIpcFailureKind.TimedOut),
            now);
        AssertEqual(warmingWithUsbTimeout.State, DeviceConnectionState.WarmingUp, "BT warm-up preserved even if USB timed out");
        AssertEqual(warmingWithUsbTimeout.BatteryLevel, (uint?)null, "WarmingUp clears battery level");

        DeviceStatusSnapshot trueDisconnect = DeviceStatusResolver.Resolve(
            IoctlResult.CreateDisconnected(),
            new UsbPipeResult(false, 0u, "Not connected", DeviceIpcFailureKind.Disconnected),
            now);
        AssertEqual(trueDisconnect.State, DeviceConnectionState.Disconnected, "Both Disconnected -> Disconnected");
        AssertEqual(trueDisconnect.BatteryLevel, (uint?)null, "Disconnected clears battery level");

        DeviceStatusSnapshot openFailedNotReady = DeviceStatusResolver.Resolve(
            new IoctlResult(false, 0u, IoctlResult.ErrorNotReady, openFailed: true),
            new UsbPipeResult(false, 0u, "Not connected", DeviceIpcFailureKind.Disconnected),
            now);
        AssertEqual(openFailedNotReady.State, DeviceConnectionState.Disconnected, "OpenFailed ERROR_NOT_READY is Disconnected");

        // Timeouts and driver errors with no valid reading must resolve to Unavailable (never Disconnected) and clear stale battery.
        DeviceStatusSnapshot bothTimedOut = DeviceStatusResolver.Resolve(
            IoctlResult.CreateTimeout(),
            new UsbPipeResult(false, 0u, "Timed out", DeviceIpcFailureKind.TimedOut),
            now);
        AssertEqual(bothTimedOut.State, DeviceConnectionState.Unavailable, "Both timed out -> Unavailable");
        AssertEqual(bothTimedOut.Transport, DeviceBatterySource.None, "Unavailable clears transport");
        AssertEqual(bothTimedOut.BatteryLevel, (uint?)null, "Unavailable clears battery level");
        AssertEqual(bothTimedOut.LastChecked, (DateTime?)null, "Unavailable clears last checked");

        DeviceStatusSnapshot btTimedOutUsbDisconnected = DeviceStatusResolver.Resolve(
            IoctlResult.CreateTimeout(),
            new UsbPipeResult(false, 0u, "Not connected", DeviceIpcFailureKind.Disconnected),
            now);
        AssertEqual(btTimedOutUsbDisconnected.State, DeviceConnectionState.Unavailable, "BT timed out + USB disconnected -> Unavailable");
        AssertEqual(btTimedOutUsbDisconnected.BatteryLevel, (uint?)null, "BT timed out clears battery level");

        DeviceStatusSnapshot btDisconnectedUsbTimedOut = DeviceStatusResolver.Resolve(
            IoctlResult.CreateDisconnected(),
            new UsbPipeResult(false, 0u, "Timed out", DeviceIpcFailureKind.TimedOut),
            now);
        AssertEqual(btDisconnectedUsbTimedOut.State, DeviceConnectionState.Unavailable, "BT disconnected + USB timed out -> Unavailable");
        AssertEqual(btDisconnectedUsbTimedOut.BatteryLevel, (uint?)null, "USB timed out clears battery level");

        DeviceStatusSnapshot btDriverError = DeviceStatusResolver.Resolve(
            new IoctlResult(false, 0u, IoctlResult.ErrorAccessDenied, openFailed: true),
            new UsbPipeResult(false, 0u, "Not connected", DeviceIpcFailureKind.Disconnected),
            now);
        AssertEqual(btDriverError.State, DeviceConnectionState.Unavailable, "BT driver error + USB disconnected -> Unavailable");
        AssertEqual(btDriverError.BluetoothAccessDenied, true, "BT access denial retains the permissions hint");
        AssertEqual(bothTimedOut.BluetoothAccessDenied, false, "Timeout does not imply access denial");
        AssertEqual(btDriverError.BatteryLevel, (uint?)null, "BT driver error clears battery level");

        DeviceStatusSnapshot usbDriverError = DeviceStatusResolver.Resolve(
            IoctlResult.CreateDisconnected(),
            new UsbPipeResult(false, 0u, "Pipe error", DeviceIpcFailureKind.DeviceError),
            now);
        AssertEqual(usbDriverError.State, DeviceConnectionState.Unavailable, "BT disconnected + USB driver error -> Unavailable");
        AssertEqual(usbDriverError.BatteryLevel, (uint?)null, "USB driver error clears battery level");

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

        DeviceStatusSnapshot fromClientDisconnected = DeviceStatusResolver.Resolve(
            new BatteryQueryResult(
                false,
                DeviceBatterySource.None,
                0u,
                DeviceIpcFailureKind.Disconnected,
                DeviceIpcFailureKind.Disconnected,
                DeviceIpcFailureKind.Disconnected),
            now);
        AssertEqual(fromClientDisconnected.State, DeviceConnectionState.Disconnected, "BatteryQueryResult disconnected -> Disconnected");
        AssertEqual(fromClientDisconnected.BatteryLevel, (uint?)null, "BatteryQueryResult disconnected clears battery");

        DeviceStatusSnapshot fromClientTimeout = DeviceStatusResolver.Resolve(
            new BatteryQueryResult(
                false,
                DeviceBatterySource.None,
                0u,
                DeviceIpcFailureKind.TimedOut,
                DeviceIpcFailureKind.TimedOut,
                DeviceIpcFailureKind.Disconnected),
            now);
        AssertEqual(fromClientTimeout.State, DeviceConnectionState.Unavailable, "BatteryQueryResult timeout -> Unavailable");
        AssertEqual(fromClientTimeout.BatteryLevel, (uint?)null, "BatteryQueryResult timeout clears battery");

        DeviceStatusSnapshot fromClientDeviceError = DeviceStatusResolver.Resolve(
            new BatteryQueryResult(
                false,
                DeviceBatterySource.None,
                0u,
                DeviceIpcFailureKind.DeviceError,
                DeviceIpcFailureKind.Disconnected,
                DeviceIpcFailureKind.DeviceError),
            now);
        AssertEqual(fromClientDeviceError.State, DeviceConnectionState.Unavailable, "BatteryQueryResult device error -> Unavailable");
        AssertEqual(fromClientDeviceError.BatteryLevel, (uint?)null, "BatteryQueryResult device error clears battery");

        AssertEqual(DeviceStatusResolver.GetPollInterval(DeviceConnectionState.WarmingUp), TimeSpan.FromSeconds(1), "Warm-up poll interval");
        AssertEqual(DeviceStatusResolver.GetPollInterval(DeviceConnectionState.Connected), TimeSpan.FromSeconds(10), "Normal poll interval");
        AssertEqual(DeviceStatusResolver.GetPollInterval(DeviceConnectionState.Unavailable), TimeSpan.FromSeconds(10), "Unavailable poll interval");
        AssertEqual(DeviceStatusResolver.GetPollInterval(DeviceConnectionState.Disconnected), TimeSpan.FromSeconds(10), "Disconnected poll interval");
    }

    [Fact]
    public void VerifyBluetoothBatteryTargets()
    {
        const string id = @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0265&Col01\TEST";
        Assert(PnpHardwareIdMatcher.IsBluetoothTrackpad(id), "Bluetooth Lightning");
        Assert(PnpHardwareIdMatcher.IsBluetoothTrackpad(id.Replace("0265", "0324&REV_0001")), "Bluetooth USB-C");
        Assert(!PnpHardwareIdMatcher.IsBluetoothTrackpad(id.Replace("Col01", "Col02")), "Skip sibling collection");
        Assert(!PnpHardwareIdMatcher.IsBluetoothTrackpad(id.Replace("004c", "DEAD")), "Skip other vendor");
        Assert(!PnpHardwareIdMatcher.IsBluetoothTrackpad(id.Replace("0265", "FFFF")), "Skip other Apple devices");
        Assert(!PnpHardwareIdMatcher.IsBluetoothTrackpad(@"USB\VID_05AC&PID_0265&MI_01\TEST"), "Skip USB");
    }

    [Fact]
    public async Task VerifyWindowsBatteryFallback()
    {
        var denied = new IoctlResult(false, 0, IoctlResult.ErrorAccessDenied, openFailed: true);
        var bluetooth = denied;
        bool usbConnected = false;
        var options = new DeviceIpcOptions();
        var bt = new BluetoothDeviceClient(options, new FakeBluetoothExecutor((_, _, _, _) => Task.FromResult(bluetooth)));
        var usb = new UsbPipeClient(options, new FakeUsbPipeConnector((_, _, _) => usbConnected
            ? Task.FromResult<Stream>(new FakePipeStream(TimeSpan.Zero, new byte[] { UsbPipeClient.StatusOk, 55 }))
            : throw new FileNotFoundException()));
        DeviceStatusSnapshot current = DeviceStatusSnapshot.Checking;
        uint? level = 93;
        int reads = 0;
        uint? Read(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            reads++;
            return level == 255 ? throw new IOException() : level;
        }

        using var poller = new DeviceStatusPoller(bt, usb, status => current = status, readWindowsBattery: Read);
        await poller.RefreshAsync();
        AssertEqual(current.State, DeviceConnectionState.Connected, "Windows property resolves denied IOCTL");
        AssertEqual(current.BatteryLevel, (uint?)93, "Windows battery");
        AssertEqual(current.Transport, DeviceBatterySource.Bluetooth, "Windows transport");
        Assert(current.UsesWindowsBattery && !current.BluetoothAccessDenied, "Show Windows source without denial warning");

        usbConnected = true;
        await poller.RefreshAsync();
        AssertEqual(current.BatteryLevel, (uint?)55, "USB reading wins over fallback");
        bluetooth = new IoctlResult(true, 88, 0, false);
        await poller.RefreshAsync();
        AssertEqual(current.BatteryLevel, (uint?)88, "Bluetooth driver reading wins");
        Assert(!current.UsesWindowsBattery, "Driver recovery clears fallback source");
        usbConnected = false;
        bluetooth = new IoctlResult(false, 0, IoctlResult.ErrorNotReady, false);
        await poller.RefreshAsync();
        AssertEqual(current.State, DeviceConnectionState.WarmingUp, "Keep fast warm-up poll");
        AssertEqual(reads, 1, "Skip Windows when a driver is ready or warming up");

        bluetooth = denied;
        foreach (uint? sample in new uint?[] { 0, 100, 101, 255, null })
        {
            level = sample;
            await poller.RefreshAsync();
            AssertEqual(current.BatteryLevel, sample is <= 100 ? sample : null, "Bounds, missing property or exception");
            if (sample is not <= 100)
                Assert(current.State == DeviceConnectionState.Unavailable && current.BluetoothAccessDenied,
                    "Fallback failure preserves the original failure without stale battery");
        }

        bluetooth = IoctlResult.CreateDisconnected();
        using var shared = new DeviceStatusPoller(new DeviceIpcClient(usb, bt), status => current = status, readWindowsBattery: Read);
        await shared.RefreshAsync();
        AssertEqual(current.State, DeviceConnectionState.Disconnected, "No property and no driver");
        level = 72;
        await shared.RefreshAsync();
        AssertEqual(current.BatteryLevel, (uint?)72, "Shared IPC path reads Windows property");
    }

    [Fact]
    public async Task VerifyWindowsBatteryCancellation()
    {
        var options = new DeviceIpcOptions();
        var bt = new BluetoothDeviceClient(options, new FakeBluetoothExecutor((_, _, _, _) =>
            Task.FromResult(IoctlResult.CreateDisconnected())));
        var usb = new UsbPipeClient(options, new FakeUsbPipeConnector((_, _, _) => throw new FileNotFoundException()));
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int updates = 0;
        using var poller = new DeviceStatusPoller(bt, usb, _ => updates++, readWindowsBattery: token =>
        {
            started.TrySetResult(true);
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(3));
            return 50;
        });
        Task refresh = poller.RefreshAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        poller.Dispose();
        await refresh.WaitAsync(TimeSpan.FromSeconds(1));
        AssertEqual(updates, 0, "No update after window close");
    }

    [Fact]
    public async Task VerifyPollerWithSharedTransportsSurvivesTimeoutsAndRecovers()
    {
        int btMode = 0; // 0 = stall/timeout, 1 = warming up, 2 = connected 88%, 3 = disconnected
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

            if (mode == 2)
                return new IoctlResult(true, 88u, 0, false);

            return IoctlResult.CreateDisconnected();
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

        // Disconnect USB while BT is still stalled -> transitions to Unavailable (not Disconnected) and clears cached level.
        Volatile.Write(ref usbConnected, false);
        await poller.RefreshAsync();
        AssertEqual(updates[2].State, DeviceConnectionState.Unavailable, "Unavailable when BT times out and USB is disconnected");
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

        // Both transports cleanly disconnected -> true Disconnected (not Unavailable).
        Volatile.Write(ref btMode, 3);
        await poller.RefreshAsync();
        AssertEqual(updates[5].State, DeviceConnectionState.Disconnected, "True disconnect when both transports report Disconnected");
        AssertEqual(updates[5].BatteryLevel, (uint?)null, "Disconnected clears battery level");
    }

    [Fact]
    public async Task VerifyPollerWithSharedClientSurvivesTimeoutsCoalescesAndRecovers()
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

    [Fact]
    public async Task VerifyPollerWindowCloseCancelsInFlightSharedTransportsPromptly()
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

    [Fact]
    public async Task VerifyPollerWindowCloseCancelsInFlightSharedClientPromptly()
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

    [Fact]
    public async Task VerifyPollerWithRealNamedPipeTimeoutAndRecovery()
    {
        string pipeName = $"AmtPtpPollerPipe_{Guid.NewGuid():N}";
        using CancellationTokenSource serverCts = new CancellationTokenSource();

        // First server accepts command byte then stalls without replying.
        // Create the pipe and begin listening before polling so ConnectAsync cannot race server startup.
        NamedPipeServerStream stalledPipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        Task stalledWait = stalledPipe.WaitForConnectionAsync(serverCts.Token);
        Task stalledServer = Task.Run(async () =>
        {
            using (stalledPipe)
            {
                try
                {
                    await stalledWait.ConfigureAwait(false);
                    byte[] buf = new byte[1];
                    _ = await stalledPipe.ReadAsync(buf, serverCts.Token).ConfigureAwait(false);
                    await Task.Delay(TimeSpan.FromSeconds(5), serverCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (IOException)
                {
                }
            }
        });

        FakeBluetoothExecutor disconnectedBt = new FakeBluetoothExecutor((_, _, _, _) =>
            Task.FromResult(IoctlResult.CreateDisconnected(IoctlResult.ErrorFileNotFound, openFailed: true)));

        DeviceIpcOptions options = new DeviceIpcOptions
        {
            PipeName = pipeName,
            ConnectTimeout = TimeSpan.FromMilliseconds(500),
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
            queryDeadline: TimeSpan.FromMilliseconds(1000));

        await poller.RefreshAsync();
        AssertEqual(updates.Count, 1, "Stalled real pipe poll completed");
        AssertEqual(updates[0].State, DeviceConnectionState.Unavailable, "Stalled USB pipe resolves to Unavailable");
        AssertEqual(updates[0].BatteryLevel, (uint?)null, "Stalled USB pipe clears battery level");
        Assert(!poller.IsRefreshing, "Poller not stuck after real pipe timeout");

        serverCts.Cancel();
        await stalledServer;

        // Second server responds normally (recovery).
        // Create the pipe and begin listening before polling so ConnectAsync cannot race server startup.
        using CancellationTokenSource healthyServerCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        NamedPipeServerStream healthyPipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        Task healthyWait = healthyPipe.WaitForConnectionAsync(healthyServerCts.Token);
        Task healthyServer = Task.Run(async () =>
        {
            using (healthyPipe)
            {
                try
                {
                    await healthyWait.ConfigureAwait(false);
                    byte[] buf = new byte[2];
                    int n = await healthyPipe.ReadAsync(buf, healthyServerCts.Token).ConfigureAwait(false);
                    if (n >= 1)
                    {
                        await healthyPipe.WriteAsync(new byte[] { UsbPipeClient.StatusOk, 76 }, healthyServerCts.Token).ConfigureAwait(false);
                        await healthyPipe.FlushAsync(healthyServerCts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (IOException)
                {
                }
            }
        });

        await poller.RefreshAsync();
        await healthyServer;

        AssertEqual(updates.Count, 2, "Recovery poll emitted update");
        AssertEqual(updates[1].State, DeviceConnectionState.Connected, "Real pipe recovered to Connected");
        AssertEqual(updates[1].Transport, DeviceBatterySource.Usb, "Recovered USB transport");
        AssertEqual(updates[1].BatteryLevel, (uint?)76, "Recovered USB battery level");
        AssertEqual(updates[1].ChargingState, BatteryChargingState.Unknown, "Legacy 2-byte pipe resolves ChargingState to Unknown");
        AssertEqual(updates[1].RawChargingFlags, (byte?)null, "Legacy 2-byte pipe leaves RawChargingFlags null");
    }

    [Fact]
    public void VerifyDeviceStatusResolverPropagatesChargingStateAndRawFlags()
    {
        DateTime now = new DateTime(2026, 4, 15, 12, 0, 0, DateTimeKind.Utc);
        UsbPipeResult usbDisconnected = new UsbPipeResult(false, 0u, "Disconnected", DeviceIpcFailureKind.Disconnected);
        IoctlResult btDisconnected = IoctlResult.CreateDisconnected();

        DeviceStatusSnapshot btDischarging = DeviceStatusResolver.Resolve(
            new IoctlResult(true, 62u, 0, false, DeviceIpcFailureKind.None, BatteryChargingState.Discharging, 0x00),
            usbDisconnected,
            now);
        AssertEqual(btDischarging.State, DeviceConnectionState.Connected, "BT discharging connected");
        AssertEqual(btDischarging.ChargingState, BatteryChargingState.Discharging, "BT discharging state");
        AssertEqual(btDischarging.RawChargingFlags, (byte?)0x00, "BT discharging raw flags");

        DeviceStatusSnapshot btWallCharging = DeviceStatusResolver.Resolve(
            new IoctlResult(true, 74u, 0, false, DeviceIpcFailureKind.None, BatteryChargingState.Charging, 0x01),
            usbDisconnected,
            now);
        AssertEqual(btWallCharging.Transport, DeviceBatterySource.Bluetooth, "BT wall-charging transport");
        AssertEqual(btWallCharging.ChargingState, BatteryChargingState.Charging, "BT wall-charging state");
        AssertEqual(btWallCharging.RawChargingFlags, (byte?)0x01, "BT wall-charging raw flags");

        DeviceStatusSnapshot usbCharged = DeviceStatusResolver.Resolve(
            btDisconnected,
            new UsbPipeResult(true, 100u, string.Empty, DeviceIpcFailureKind.None, false, BatteryChargingState.Charged, 0x02),
            now);
        AssertEqual(usbCharged.Transport, DeviceBatterySource.Usb, "USB charged transport");
        AssertEqual(usbCharged.ChargingState, BatteryChargingState.Charged, "USB charged state");
        AssertEqual(usbCharged.RawChargingFlags, (byte?)0x02, "USB charged raw flags");

        DeviceStatusSnapshot fromQuery = DeviceStatusResolver.Resolve(
            new BatteryQueryResult(
                true,
                DeviceBatterySource.Bluetooth,
                85u,
                DeviceIpcFailureKind.None,
                DeviceIpcFailureKind.None,
                DeviceIpcFailureKind.None,
                false,
                BatteryChargingState.Charging,
                0x01),
            now);
        AssertEqual(fromQuery.ChargingState, BatteryChargingState.Charging, "BatteryQueryResult ChargingState propagated");
        AssertEqual(fromQuery.RawChargingFlags, (byte?)0x01, "BatteryQueryResult RawChargingFlags propagated");
    }

    [Fact]
    public async Task VerifyWindowsBatteryFallbackSetsChargingStateUnknown()
    {
        DeviceIpcOptions options = new DeviceIpcOptions
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(100),
            ReadTimeout = TimeSpan.FromMilliseconds(100),
            BluetoothTimeout = TimeSpan.FromMilliseconds(100)
        };
        BluetoothDeviceClient btClient = new BluetoothDeviceClient(
            options,
            new FakeBluetoothExecutor((_, _, _, _) => Task.FromResult(IoctlResult.CreateDisconnected())));
        UsbPipeClient usbClient = new UsbPipeClient(
            options,
            new FakeUsbPipeConnector((_, _, _) => Task.FromException<Stream>(new FileNotFoundException("No pipe"))));

        List<DeviceStatusSnapshot> updates = new List<DeviceStatusSnapshot>();
        using DeviceStatusPoller poller = new DeviceStatusPoller(
            btClient,
            usbClient,
            snapshot => updates.Add(snapshot),
            readWindowsBattery: _ => 55u);

        await poller.RefreshAsync();
        AssertEqual(updates.Count, 1, "Windows battery fallback emitted snapshot");
        Assert(updates[0].UsesWindowsBattery, "UsesWindowsBattery is true");
        AssertEqual(updates[0].BatteryLevel, (uint?)55, "Windows battery level propagated");
        AssertEqual(updates[0].ChargingState, BatteryChargingState.Unknown, "Windows battery fallback sets ChargingState=Unknown");
        AssertEqual(updates[0].RawChargingFlags, (byte?)null, "Windows battery fallback sets RawChargingFlags=null");
    }

    [Fact]
    public void VerifyBatteryDisplayHelperGlyphsAndStatusKeys()
    {
        // BT discharging: standard non-charging glyph (0xF5F2 + 7 = 0xF5F9)
        AssertEqual(
            BatteryDisplayHelper.GetBatteryGlyph(70u, DeviceBatterySource.Bluetooth, BatteryChargingState.Discharging),
            ((char)(0xF5F2 + 7)).ToString(),
            "BT discharging uses non-charging glyph");
        AssertEqual(BatteryDisplayHelper.GetChargingStatusLocalizationKey(BatteryChargingState.Discharging), null, "Discharging has no charging status key");

        // BT wall-charging: charging glyph (0xF5FD + 7 = 0xF604) + Battery.Charging
        AssertEqual(
            BatteryDisplayHelper.GetBatteryGlyph(70u, DeviceBatterySource.Bluetooth, BatteryChargingState.Charging),
            ((char)(0xF5FD + 7)).ToString(),
            "BT wall-charging uses charging glyph");
        AssertEqual(BatteryDisplayHelper.GetChargingStatusLocalizationKey(BatteryChargingState.Charging), "Battery.Charging", "Charging localization key");

        // USB 100% charged: charging glyph (0xF5FD + 10) + Battery.Charged
        AssertEqual(
            BatteryDisplayHelper.GetBatteryGlyph(100u, DeviceBatterySource.Usb, BatteryChargingState.Charged),
            ((char)(0xF5FD + 10)).ToString(),
            "USB charged uses full plugged-in glyph");
        AssertEqual(BatteryDisplayHelper.GetChargingStatusLocalizationKey(BatteryChargingState.Charged), "Battery.Charged", "Charged localization key");

        // Legacy Unknown preserves transport-based glyph fallback
        AssertEqual(
            BatteryDisplayHelper.GetBatteryGlyph(50u, DeviceBatterySource.Usb, BatteryChargingState.Unknown),
            ((char)(0xF5FD + 5)).ToString(),
            "Legacy Unknown on USB falls back to charging glyph");
        AssertEqual(
            BatteryDisplayHelper.GetBatteryGlyph(50u, DeviceBatterySource.Bluetooth, BatteryChargingState.Unknown),
            ((char)(0xF5F2 + 5)).ToString(),
            "Legacy Unknown on Bluetooth falls back to non-charging glyph");
        AssertEqual(BatteryDisplayHelper.GetChargingStatusLocalizationKey(BatteryChargingState.Unknown), null, "Unknown has no charging status key");
    }

    [Fact]
    public async Task VerifyProbeAndDiagnosticsIncludeChargingStateAndRawFlags()
    {
        DeviceIpcOptions options = new DeviceIpcOptions
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(100),
            ReadTimeout = TimeSpan.FromMilliseconds(100),
            BluetoothTimeout = TimeSpan.FromMilliseconds(100)
        };
        BluetoothDeviceClient btClient = new BluetoothDeviceClient(
            options,
            new FakeBluetoothExecutor((_, _, _, _) =>
                Task.FromResult(new IoctlResult(true, 79u, 0, false, DeviceIpcFailureKind.None, BatteryChargingState.Charging, 0x01))));
        UsbPipeClient usbClient = new UsbPipeClient(
            options,
            new FakeUsbPipeConnector((_, _, _) => Task.FromException<Stream>(new FileNotFoundException("No pipe"))));
        DeviceIpcClient ipcClient = new DeviceIpcClient(usbClient, btClient);

        BatteryProbeResult probe = await TrackpadDeviceProbe.ProbeConnectionAsync(CancellationToken.None, ipcClient);
        AssertEqual(probe.State, ConnectionState.Connected, "Probe connected");
        AssertEqual(probe.BatteryLevel, (uint?)79, "Probe level");
        AssertEqual(probe.ChargingState, BatteryChargingState.Charging, "Probe charging state");
        AssertEqual(probe.RawChargingFlags, (byte?)0x01, "Probe raw charging flags");

        DiagnosticsBundle bundle = new DiagnosticsBundle
        {
            OsVersion = "Windows 11",
            Architecture = "X64",
            ControlPanelVersion = "1.0.0",
            ConnectionProbe = probe
        };

        string summary = DiagnosticsService.FormatPlainTextSummary(bundle);
        Assert(summary.Contains("ChargingState: Charging (rawFlags=0x01)", StringComparison.Ordinal),
            $"Expected diagnostics summary to include ChargingState and rawFlags, got:\n{summary}");

        string json = DiagnosticsService.FormatDevicesJson(bundle);
        Assert(json.Contains("\"ChargingState\": \"Charging\"", StringComparison.Ordinal),
            $"Expected devices.json to include ChargingState, got:\n{json}");
        Assert(json.Contains("\"RawChargingFlags\": \"0x01\"", StringComparison.Ordinal),
            $"Expected devices.json to include RawChargingFlags, got:\n{json}");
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
