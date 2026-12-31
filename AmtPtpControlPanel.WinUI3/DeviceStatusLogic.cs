using System;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.Shared;

namespace AmtPtpControlPanel.WinUI3
{
    public enum DeviceConnectionState
    {
        Checking = 0,
        Connected = 1,
        WarmingUp = 2,
        Disconnected = 3
    }

    public readonly record struct DeviceStatusSnapshot(
        DeviceConnectionState State,
        DeviceBatterySource Transport,
        uint? BatteryLevel,
        DateTime? LastChecked)
    {
        public static DeviceStatusSnapshot Checking =>
            new DeviceStatusSnapshot(DeviceConnectionState.Checking, DeviceBatterySource.None, null, null);

        public static DeviceStatusSnapshot Disconnected =>
            new DeviceStatusSnapshot(DeviceConnectionState.Disconnected, DeviceBatterySource.None, null, null);
    }

    public enum ApplyOutcomeKind
    {
        AppliedBluetooth = 0,
        AppliedUsb = 1,
        AppliedBoth = 2,
        SavedRegistryOnly = 3,
        SavedReloadFailed = 4
    }

    /// <summary>
    /// Pure resolution rules for device status, polling cadence, and Apply feedback
    /// built on top of <see cref="AmtPtpControlPanel.Shared"/> IPC results.
    /// </summary>
    public static class DeviceStatusResolver
    {
        public static readonly TimeSpan WarmUpPollInterval = TimeSpan.FromSeconds(1);
        public static readonly TimeSpan NormalPollInterval = TimeSpan.FromSeconds(10);

        public static bool IsBluetoothWarmingUp(IoctlResult btResult)
        {
            return !btResult.Success &&
                   !btResult.OpenFailed &&
                   btResult.Win32Error == IoctlResult.ErrorNotReady;
        }

        public static DeviceStatusSnapshot Resolve(
            IoctlResult btResult,
            UsbPipeResult usbResult,
            DateTime now)
        {
            if (btResult.Success && btResult.Value <= 100)
            {
                return new DeviceStatusSnapshot(
                    DeviceConnectionState.Connected,
                    DeviceBatterySource.Bluetooth,
                    btResult.Value,
                    now);
            }

            if (usbResult.Success && usbResult.Payload <= 100)
            {
                return new DeviceStatusSnapshot(
                    DeviceConnectionState.Connected,
                    DeviceBatterySource.Usb,
                    usbResult.Payload,
                    now);
            }

            if (IsBluetoothWarmingUp(btResult))
            {
                return new DeviceStatusSnapshot(
                    DeviceConnectionState.WarmingUp,
                    DeviceBatterySource.Bluetooth,
                    null,
                    null);
            }

            return DeviceStatusSnapshot.Disconnected;
        }

        public static DeviceStatusSnapshot Resolve(
            BatteryQueryResult result,
            DateTime now)
        {
            if (result.Success &&
                result.Source != DeviceBatterySource.None &&
                result.Level <= 100)
            {
                return new DeviceStatusSnapshot(
                    DeviceConnectionState.Connected,
                    result.Source,
                    result.Level,
                    now);
            }

            return DeviceStatusSnapshot.Disconnected;
        }

        public static TimeSpan GetPollInterval(DeviceConnectionState state)
        {
            return state == DeviceConnectionState.WarmingUp
                ? WarmUpPollInterval
                : NormalPollInterval;
        }

        public static ApplyOutcomeKind ResolveApplyOutcome(DeviceReloadResult reloadResult)
        {
            if (reloadResult.UsbSucceeded && reloadResult.BluetoothSucceeded)
                return ApplyOutcomeKind.AppliedBoth;

            if (reloadResult.BluetoothSucceeded)
                return ApplyOutcomeKind.AppliedBluetooth;

            if (reloadResult.UsbSucceeded)
                return ApplyOutcomeKind.AppliedUsb;

            bool hadUnexpectedFailure =
                IsUnexpectedReloadFailure(reloadResult.UsbFailureKind) ||
                IsUnexpectedReloadFailure(reloadResult.BluetoothFailureKind);

            return hadUnexpectedFailure
                ? ApplyOutcomeKind.SavedReloadFailed
                : ApplyOutcomeKind.SavedRegistryOnly;
        }

        private static bool IsUnexpectedReloadFailure(DeviceIpcFailureKind failureKind)
        {
            return failureKind == DeviceIpcFailureKind.TimedOut ||
                   failureKind == DeviceIpcFailureKind.DeviceError;
        }
    }

    /// <summary>
    /// Coordinates coalesced, bounded device status refreshes over the shared
    /// <see cref="AmtPtpControlPanel.Shared"/> async transports with cancellation on window close.
    /// </summary>
    public sealed class DeviceStatusPoller : IDisposable
    {
        public static readonly TimeSpan DefaultQueryDeadline = TimeSpan.FromMilliseconds(1500);

        private readonly Func<CancellationToken, Task<DeviceStatusSnapshot>> _pollOnceAsync;
        private readonly Action<DeviceStatusSnapshot> _onStatusUpdated;
        private readonly object _sync = new object();
        private readonly CancellationTokenSource _shutdownCts = new CancellationTokenSource();

        private bool _isRefreshing;
        private bool _refreshQueued;
        private bool _disposed;
        private bool _ctsDisposed;

        public DeviceStatusPoller(
            IBluetoothDeviceTransport bluetooth,
            IUsbDeviceTransport usb,
            Action<DeviceStatusSnapshot> onStatusUpdated,
            TimeSpan? queryDeadline = null,
            Func<DateTime>? clock = null)
        {
            if (bluetooth == null)
                throw new ArgumentNullException(nameof(bluetooth));
            if (usb == null)
                throw new ArgumentNullException(nameof(usb));

            _onStatusUpdated = onStatusUpdated ?? throw new ArgumentNullException(nameof(onStatusUpdated));
            TimeSpan deadline = queryDeadline ?? DefaultQueryDeadline;
            Func<DateTime> resolvedClock = clock ?? (() => DateTime.Now);

            _pollOnceAsync = async shutdownToken =>
            {
                Task<IoctlResult> btTask = QueryTransportAsync(
                    ct => bluetooth.GetBatteryAsync(ct),
                    IoctlResult.CreateTimeout,
                    ex => new IoctlResult(false, 0u, 0, false, DeviceIpcFailureKind.DeviceError),
                    deadline,
                    shutdownToken);

                Task<UsbPipeResult> usbTask = QueryTransportAsync(
                    ct => usb.GetBatteryAsync(ct),
                    () => new UsbPipeResult(false, 0u, "Device query timed out.", DeviceIpcFailureKind.TimedOut),
                    ex => new UsbPipeResult(false, 0u, ex.Message, DeviceIpcFailureKind.DeviceError),
                    deadline,
                    shutdownToken);

                await Task.WhenAll(btTask, usbTask).ConfigureAwait(false);

                return DeviceStatusResolver.Resolve(
                    await btTask.ConfigureAwait(false),
                    await usbTask.ConfigureAwait(false),
                    resolvedClock());
            };
        }

        public DeviceStatusPoller(
            DeviceIpcClient ipcClient,
            Action<DeviceStatusSnapshot> onStatusUpdated,
            TimeSpan? queryDeadline = null,
            Func<DateTime>? clock = null)
        {
            if (ipcClient == null)
                throw new ArgumentNullException(nameof(ipcClient));

            _onStatusUpdated = onStatusUpdated ?? throw new ArgumentNullException(nameof(onStatusUpdated));
            TimeSpan deadline = queryDeadline ?? DefaultQueryDeadline;
            Func<DateTime> resolvedClock = clock ?? (() => DateTime.Now);

            _pollOnceAsync = async shutdownToken =>
            {
                BatteryQueryResult result = await QueryTransportAsync(
                    ct => ipcClient.GetBatteryAsync(ct),
                    () => new BatteryQueryResult(
                        false,
                        DeviceBatterySource.None,
                        0u,
                        DeviceIpcFailureKind.TimedOut,
                        DeviceIpcFailureKind.TimedOut,
                        DeviceIpcFailureKind.TimedOut),
                    _ => new BatteryQueryResult(
                        false,
                        DeviceBatterySource.None,
                        0u,
                        DeviceIpcFailureKind.DeviceError,
                        DeviceIpcFailureKind.DeviceError,
                        DeviceIpcFailureKind.DeviceError),
                    deadline,
                    shutdownToken).ConfigureAwait(false);

                return DeviceStatusResolver.Resolve(result, resolvedClock());
            };
        }

        public bool IsRefreshing
        {
            get
            {
                lock (_sync)
                    return _isRefreshing;
            }
        }

        public bool IsRefreshQueued
        {
            get
            {
                lock (_sync)
                    return _refreshQueued;
            }
        }

        public async Task RefreshAsync()
        {
            CancellationToken shutdownToken;
            lock (_sync)
            {
                if (_disposed)
                    return;

                if (_isRefreshing)
                {
                    _refreshQueued = true;
                    return;
                }

                _isRefreshing = true;
                shutdownToken = _shutdownCts.Token;
            }

            try
            {
                while (true)
                {
                    DeviceStatusSnapshot snapshot = await _pollOnceAsync(shutdownToken);

                    if (IsShutdownRequested(shutdownToken))
                        return;

                    _onStatusUpdated(snapshot);

                    lock (_sync)
                    {
                        if (!_refreshQueued || _disposed)
                            return;

                        _refreshQueued = false;
                    }
                }
            }
            catch (OperationCanceledException) when (IsShutdownRequested(shutdownToken))
            {
                // Window closed / poller disposed while a refresh was in flight.
            }
            finally
            {
                lock (_sync)
                {
                    _isRefreshing = false;
                    _refreshQueued = false;

                    if (_disposed && !_ctsDisposed)
                    {
                        _ctsDisposed = true;
                        _shutdownCts.Dispose();
                    }
                }
            }
        }

        private static async Task<TResult> QueryTransportAsync<TResult>(
            Func<CancellationToken, Task<TResult>> queryAsync,
            Func<TResult> onTimeout,
            Func<Exception, TResult> onError,
            TimeSpan deadline,
            CancellationToken shutdownToken)
        {
            shutdownToken.ThrowIfCancellationRequested();

            CancellationTokenSource deadlineCts;
            try
            {
                deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
            }
            catch (ObjectDisposedException)
            {
                throw new OperationCanceledException(shutdownToken);
            }

            using (deadlineCts)
            {
                deadlineCts.CancelAfter(deadline);

                Task<TResult> queryTask;
                try
                {
                    queryTask = queryAsync(deadlineCts.Token);
                }
                catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    return onTimeout();
                }
                catch (Exception ex)
                {
                    return onError(ex);
                }

                try
                {
                    return await queryTask.WaitAsync(deadlineCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
                {
                    ObserveFaults(queryTask);
                    throw;
                }
                catch (OperationCanceledException)
                {
                    ObserveFaults(queryTask);
                    return onTimeout();
                }
                catch (Exception ex)
                {
                    return onError(ex);
                }
            }
        }

        private bool IsShutdownRequested(CancellationToken shutdownToken)
        {
            if (shutdownToken.IsCancellationRequested)
                return true;

            lock (_sync)
                return _disposed;
        }

        private static void ObserveFaults(Task task)
        {
            _ = task.ContinueWith(
                t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        public void Dispose()
        {
            bool shouldDisposeCts = false;
            lock (_sync)
            {
                if (_disposed)
                    return;

                _disposed = true;
                _refreshQueued = false;
                shouldDisposeCts = !_isRefreshing && !_ctsDisposed;
                if (shouldDisposeCts)
                    _ctsDisposed = true;
            }

            try
            {
                _shutdownCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            if (shouldDisposeCts)
                _shutdownCts.Dispose();
        }
    }
}
