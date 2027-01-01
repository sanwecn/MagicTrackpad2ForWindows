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
        Disconnected = 3,
        Unavailable = 4
    }

    public readonly record struct DeviceStatusSnapshot(
        DeviceConnectionState State,
        DeviceBatterySource Transport,
        uint? BatteryLevel,
        DateTime? LastChecked)
    {
        public bool BluetoothAccessDenied { get; init; }
        public bool UsesWindowsBattery { get; init; }

        public static DeviceStatusSnapshot Checking =>
            new DeviceStatusSnapshot(DeviceConnectionState.Checking, DeviceBatterySource.None, null, null);

        public static DeviceStatusSnapshot Disconnected =>
            new DeviceStatusSnapshot(DeviceConnectionState.Disconnected, DeviceBatterySource.None, null, null);

        public static DeviceStatusSnapshot Unavailable =>
            new DeviceStatusSnapshot(DeviceConnectionState.Unavailable, DeviceBatterySource.None, null, null);
    }

    public enum DriverBindingStatus
    {
        NotApplicable = 0,
        Matched = 1,
        Mismatched = 2,
        MissingDriver = 3
    }

    public readonly record struct DriverBindingAssessment(
        DriverBindingStatus Status,
        string ExpectedService,
        string ActualService,
        string Transport,
        string GuidanceLocalizationKey)
    {
        public bool HasIssue =>
            Status == DriverBindingStatus.Mismatched ||
            Status == DriverBindingStatus.MissingDriver;

        public static DriverBindingAssessment NotApplicable =>
            new DriverBindingAssessment(DriverBindingStatus.NotApplicable, "", "", "", "");
    }

    /// <summary>
    /// Pure resolution rules for device status, driver service binding health, and polling cadence
    /// built on top of <see cref="AmtPtpControlPanel.Shared"/> IPC results.
    /// </summary>
    public static class DeviceStatusResolver
    {
        public const string ExpectedBluetoothService = "AmtPtpHidFilter";
        public const string ExpectedUsbService = "WUDFRd";
        public const uint ProblemCodeDriversNotInstalled = 28;
        public const string BindingMismatchGuidanceKey = "Diagnostics.BindingMismatchGuidance";
        public const string BindingMissingGuidanceKey = "Diagnostics.BindingMissingGuidance";

        public static readonly TimeSpan WarmUpPollInterval = TimeSpan.FromSeconds(1);
        public static readonly TimeSpan NormalPollInterval = TimeSpan.FromSeconds(10);

        public static DriverBindingAssessment EvaluateDriverBinding(PnpDeviceInfo? device)
        {
            if (device == null || !device.IsPresent)
                return DriverBindingAssessment.NotApplicable;

            string expectedService;
            string transport;
            if (PnpHardwareIdMatcher.IsVerifiedBluetoothTrackpad(device.InstanceId, device.HardwareIds))
            {
                expectedService = ExpectedBluetoothService;
                transport = "Bluetooth";
            }
            else if (PnpHardwareIdMatcher.IsVerifiedUsbTrackpad(device.InstanceId, device.HardwareIds))
            {
                expectedService = ExpectedUsbService;
                transport = "USB";
            }
            else
            {
                return DriverBindingAssessment.NotApplicable;
            }

            string actualService = device.Service?.Trim() ?? "";
            if (device.ProblemCode == ProblemCodeDriversNotInstalled || string.IsNullOrEmpty(actualService))
            {
                return new DriverBindingAssessment(
                    DriverBindingStatus.MissingDriver,
                    expectedService,
                    actualService,
                    transport,
                    BindingMissingGuidanceKey);
            }

            if (string.Equals(actualService, expectedService, StringComparison.OrdinalIgnoreCase))
            {
                return new DriverBindingAssessment(
                    DriverBindingStatus.Matched,
                    expectedService,
                    actualService,
                    transport,
                    "");
            }

            return new DriverBindingAssessment(
                DriverBindingStatus.Mismatched,
                expectedService,
                actualService,
                transport,
                BindingMismatchGuidanceKey);
        }

        public static string FormatDriverBindingDiagnosticSummary(DriverBindingAssessment assessment)
        {
            string actualDisplay = string.IsNullOrWhiteSpace(assessment.ActualService)
                ? "(none)"
                : assessment.ActualService;

            return assessment.Status switch
            {
                DriverBindingStatus.Matched =>
                    $"OK (expected {assessment.ExpectedService}, actual {actualDisplay})",
                DriverBindingStatus.Mismatched =>
                    $"MISMATCH (expected {assessment.ExpectedService}, actual {actualDisplay}) - Uninstall conflicting drivers (e.g., legacy Apple driver, imbushuo, Magic Utilities, Trackpad++) and reinstall the matching AmtPtpDevice INF.",
                DriverBindingStatus.MissingDriver =>
                    $"MISSING (expected {assessment.ExpectedService}, actual {actualDisplay}) - Install or reinstall the matching AmtPtpDevice INF for your architecture.",
                _ => ""
            };
        }

        public static bool IsBluetoothWarmingUp(IoctlResult btResult)
        {
            return !btResult.Success &&
                   !btResult.OpenFailed &&
                   btResult.Win32Error == IoctlResult.ErrorNotReady;
        }

        private static bool IsUnavailableFailure(DeviceIpcFailureKind failureKind)
        {
            return failureKind == DeviceIpcFailureKind.TimedOut ||
                   failureKind == DeviceIpcFailureKind.DeviceError;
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

            if (IsUnavailableFailure(btResult.FailureKind) ||
                IsUnavailableFailure(usbResult.FailureKind))
            {
                return DeviceStatusSnapshot.Unavailable with { BluetoothAccessDenied = btResult.IsAccessDenied };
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

            if (IsUnavailableFailure(result.FailureKind) ||
                IsUnavailableFailure(result.BluetoothFailureKind) ||
                IsUnavailableFailure(result.UsbFailureKind))
            {
                return DeviceStatusSnapshot.Unavailable with { BluetoothAccessDenied = result.BluetoothAccessDenied };
            }

            return DeviceStatusSnapshot.Disconnected;
        }

        public static TimeSpan GetPollInterval(DeviceConnectionState state)
        {
            return state == DeviceConnectionState.WarmingUp
                ? WarmUpPollInterval
                : NormalPollInterval;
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
            Func<DateTime>? clock = null,
            Func<CancellationToken, uint?>? readWindowsBattery = null)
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

                var status = DeviceStatusResolver.Resolve(
                    await btTask.ConfigureAwait(false),
                    await usbTask.ConfigureAwait(false),
                    resolvedClock());
                return await WithWindowsBatteryAsync(status, readWindowsBattery, deadline, resolvedClock, shutdownToken)
                    .ConfigureAwait(false);
            };
        }

        public DeviceStatusPoller(
            DeviceIpcClient ipcClient,
            Action<DeviceStatusSnapshot> onStatusUpdated,
            TimeSpan? queryDeadline = null,
            Func<DateTime>? clock = null,
            Func<CancellationToken, uint?>? readWindowsBattery = null)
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

                var status = DeviceStatusResolver.Resolve(result, resolvedClock());
                return await WithWindowsBatteryAsync(status, readWindowsBattery, deadline, resolvedClock, shutdownToken)
                    .ConfigureAwait(false);
            };
        }

        private static async Task<DeviceStatusSnapshot> WithWindowsBatteryAsync(
            DeviceStatusSnapshot status,
            Func<CancellationToken, uint?>? readBattery,
            TimeSpan deadline,
            Func<DateTime> clock,
            CancellationToken shutdownToken)
        {
            // Preserve live readings and the short warm-up retry interval.
            if (readBattery == null || status.State is not (DeviceConnectionState.Unavailable or DeviceConnectionState.Disconnected))
                return status;

            uint? level = await QueryTransportAsync<uint?>(
                ct => Task.Run(() => readBattery(ct), ct),
                () => null,
                _ => null,
                deadline,
                shutdownToken).ConfigureAwait(false);

            return level is <= 100
                ? new DeviceStatusSnapshot(DeviceConnectionState.Connected, DeviceBatterySource.Bluetooth, level, clock())
                {
                    UsesWindowsBattery = true
                }
                : status;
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
