using System;
using System.Threading;
using System.Threading.Tasks;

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
        DeviceTransport Transport,
        uint? BatteryLevel,
        DateTime? LastChecked)
    {
        public static DeviceStatusSnapshot Checking =>
            new DeviceStatusSnapshot(DeviceConnectionState.Checking, DeviceTransport.None, null, null);

        public static DeviceStatusSnapshot Disconnected =>
            new DeviceStatusSnapshot(DeviceConnectionState.Disconnected, DeviceTransport.None, null, null);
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
    /// Pure resolution rules for device status, polling cadence, and Apply feedback.
    /// </summary>
    public static class DeviceStatusResolver
    {
        public static readonly TimeSpan WarmUpPollInterval = TimeSpan.FromSeconds(1);
        public static readonly TimeSpan NormalPollInterval = TimeSpan.FromSeconds(10);

        public static DeviceStatusSnapshot Resolve(
            DeviceQueryResult btResult,
            DeviceQueryResult usbResult,
            DateTime now)
        {
            if (btResult.IsSuccess && btResult.Value <= 100)
            {
                return new DeviceStatusSnapshot(
                    DeviceConnectionState.Connected,
                    DeviceTransport.Bluetooth,
                    btResult.Value,
                    now);
            }

            if (usbResult.IsSuccess && usbResult.Value <= 100)
            {
                return new DeviceStatusSnapshot(
                    DeviceConnectionState.Connected,
                    DeviceTransport.Usb,
                    usbResult.Value,
                    now);
            }

            if (btResult.Status == DeviceQueryStatus.WarmingUp)
            {
                return new DeviceStatusSnapshot(
                    DeviceConnectionState.WarmingUp,
                    DeviceTransport.Bluetooth,
                    null,
                    null);
            }

            return DeviceStatusSnapshot.Disconnected;
        }

        public static TimeSpan GetPollInterval(DeviceConnectionState state)
        {
            return state == DeviceConnectionState.WarmingUp
                ? WarmUpPollInterval
                : NormalPollInterval;
        }

        public static ApplyOutcomeKind ResolveApplyOutcome(
            DeviceQueryResult usbResult,
            DeviceQueryResult btResult)
        {
            bool usbOk = usbResult.IsSuccess;
            bool btOk = btResult.IsSuccess;

            if (usbOk && btOk)
                return ApplyOutcomeKind.AppliedBoth;

            if (btOk)
                return ApplyOutcomeKind.AppliedBluetooth;

            if (usbOk)
                return ApplyOutcomeKind.AppliedUsb;

            bool hadUnexpectedFailure =
                usbResult.Status == DeviceQueryStatus.AccessDenied ||
                usbResult.Status == DeviceQueryStatus.Error ||
                usbResult.Status == DeviceQueryStatus.TimedOut ||
                btResult.Status == DeviceQueryStatus.AccessDenied ||
                btResult.Status == DeviceQueryStatus.Error ||
                btResult.Status == DeviceQueryStatus.TimedOut;

            return hadUnexpectedFailure
                ? ApplyOutcomeKind.SavedReloadFailed
                : ApplyOutcomeKind.SavedRegistryOnly;
        }
    }

    /// <summary>
    /// Coordinates coalesced, independent per-transport device status refreshes with
    /// a bounded response deadline and cancellation support on window close.
    /// </summary>
    public sealed class DeviceStatusPoller : IDisposable
    {
        public static readonly TimeSpan DefaultQueryDeadline = TimeSpan.FromMilliseconds(1000);

        private readonly Func<CancellationToken, Task<DeviceQueryResult>> _queryBluetoothAsync;
        private readonly Func<CancellationToken, Task<DeviceQueryResult>> _queryUsbAsync;
        private readonly Action<DeviceStatusSnapshot> _onStatusUpdated;
        private readonly TimeSpan _queryDeadline;
        private readonly Func<DateTime> _clock;
        private readonly object _sync = new object();
        private readonly CancellationTokenSource _shutdownCts = new CancellationTokenSource();

        private bool _isRefreshing;
        private bool _refreshQueued;
        private bool _disposed;
        private bool _ctsDisposed;

        public DeviceStatusPoller(
            Func<CancellationToken, Task<DeviceQueryResult>> queryBluetoothAsync,
            Func<CancellationToken, Task<DeviceQueryResult>> queryUsbAsync,
            Action<DeviceStatusSnapshot> onStatusUpdated,
            TimeSpan? queryDeadline = null,
            Func<DateTime>? clock = null)
        {
            _queryBluetoothAsync = queryBluetoothAsync ?? throw new ArgumentNullException(nameof(queryBluetoothAsync));
            _queryUsbAsync = queryUsbAsync ?? throw new ArgumentNullException(nameof(queryUsbAsync));
            _onStatusUpdated = onStatusUpdated ?? throw new ArgumentNullException(nameof(onStatusUpdated));
            _queryDeadline = queryDeadline ?? DefaultQueryDeadline;
            _clock = clock ?? (() => DateTime.Now);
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
                    (DeviceQueryResult btResult, DeviceQueryResult usbResult) =
                        await QueryPairAsync(
                            _queryBluetoothAsync,
                            _queryUsbAsync,
                            _queryDeadline,
                            shutdownToken);

                    if (IsShutdownRequested(shutdownToken))
                        return;

                    DeviceStatusSnapshot snapshot = DeviceStatusResolver.Resolve(
                        btResult,
                        usbResult,
                        _clock());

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

        public static async Task<(DeviceQueryResult First, DeviceQueryResult Second)> QueryPairAsync(
            Func<CancellationToken, Task<DeviceQueryResult>> queryFirstAsync,
            Func<CancellationToken, Task<DeviceQueryResult>> querySecondAsync,
            TimeSpan deadline,
            CancellationToken shutdownToken)
        {
            shutdownToken.ThrowIfCancellationRequested();

            Task<DeviceQueryResult> firstTask = QueryTransportAsync(queryFirstAsync, deadline, shutdownToken);
            Task<DeviceQueryResult> secondTask = QueryTransportAsync(querySecondAsync, deadline, shutdownToken);

            await Task.WhenAll(firstTask, secondTask).ConfigureAwait(false);
            return (await firstTask.ConfigureAwait(false), await secondTask.ConfigureAwait(false));
        }

        public static async Task<DeviceQueryResult> QueryTransportAsync(
            Func<CancellationToken, Task<DeviceQueryResult>> queryAsync,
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

                Task<DeviceQueryResult> queryTask;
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
                    return new DeviceQueryResult(
                        DeviceQueryStatus.TimedOut,
                        ErrorMessage: "Device query timed out.");
                }
                catch (Exception ex)
                {
                    return new DeviceQueryResult(
                        DeviceQueryStatus.Error,
                        ErrorMessage: ex.Message);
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
                    return new DeviceQueryResult(
                        DeviceQueryStatus.TimedOut,
                        ErrorMessage: "Device query timed out.");
                }
                catch (Exception ex)
                {
                    return new DeviceQueryResult(
                        DeviceQueryStatus.Error,
                        ErrorMessage: ex.Message);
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
