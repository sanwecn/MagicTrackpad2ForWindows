using System;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.Shared;

namespace AmtPtpControlPanel.WinUI3
{
    internal readonly struct HapticPreviewRequest
    {
        public HapticPreviewRequest(uint feedbackClick, bool forMaximumOption, int version)
        {
            FeedbackClick = feedbackClick;
            ForMaximumOption = forMaximumOption;
            Version = version;
        }

        public uint FeedbackClick { get; }
        public bool ForMaximumOption { get; }
        public int Version { get; }
    }

    /// <summary>
    /// Serializes haptic preview actuations so at most one device operation is in flight
    /// at a time, coalesces rapid updates to the latest requested strength, and drops
    /// pending work when cancelled or disposed (for example, when the window closes).
    /// </summary>
    internal sealed class HapticPreviewController : IDisposable
    {
        internal static readonly TimeSpan DefaultOperationTimeout = TimeSpan.FromMilliseconds(1500);
        internal static readonly TimeSpan DefaultDisposeDrainTimeout = TimeSpan.FromMilliseconds(500);

        private readonly object _gate = new();
        private readonly Func<uint, CancellationToken, Task<HapticActuationStatus>> _actuateAsync;
        private readonly Action<bool, HapticActuationStatus, int> _onCompleted;
        private readonly TimeSpan _operationTimeout;
        private readonly TimeSpan _disposeDrainTimeout;
        private readonly CancellationTokenSource _disposeCts = new();

        private bool _inFlight;
        private bool _disposed;
        private int _version;
        private HapticPreviewRequest? _pending;
        private Task _workerTask = Task.CompletedTask;

        public HapticPreviewController(
            Func<uint, CancellationToken, Task<HapticActuationStatus>> actuateAsync,
            Action<bool, HapticActuationStatus, int> onCompleted,
            TimeSpan? operationTimeout = null,
            TimeSpan? disposeDrainTimeout = null)
        {
            _actuateAsync = actuateAsync ?? throw new ArgumentNullException(nameof(actuateAsync));
            _onCompleted = onCompleted ?? throw new ArgumentNullException(nameof(onCompleted));
            _operationTimeout = operationTimeout ?? DefaultOperationTimeout;
            _disposeDrainTimeout = disposeDrainTimeout ?? DefaultDisposeDrainTimeout;
        }

        public HapticPreviewController(
            Func<uint, CancellationToken, Task<HapticActuationStatus>> actuateAsync,
            Action<bool, HapticActuationStatus> onCompleted,
            TimeSpan? operationTimeout = null,
            TimeSpan? disposeDrainTimeout = null)
            : this(
                actuateAsync,
                onCompleted is null
                    ? throw new ArgumentNullException(nameof(onCompleted))
                    : (forMaximumOption, status, _) => onCompleted(forMaximumOption, status),
                operationTimeout,
                disposeDrainTimeout)
        {
        }

        public void Enqueue(uint feedbackClick, bool forMaximumOption)
        {
            if (feedbackClick == 0)
                return;

            lock (_gate)
            {
                if (_disposed)
                    return;

                int version = ++_version;
                HapticPreviewRequest request = new(feedbackClick, forMaximumOption, version);

                if (_inFlight)
                {
                    // Coalesce: keep only the latest requested value while the current
                    // device call completes.
                    _pending = request;
                    return;
                }

                _inFlight = true;
                _pending = null;
                CancellationToken token = _disposeCts.Token;
                _workerTask = Task.Run(() => RunLoopAsync(request, token));
            }
        }

        /// <summary>
        /// Discards any coalesced pending preview and invalidates UI reporting for any
        /// currently in-flight actuation (used when switching click modes or disabling feedback).
        /// </summary>
        public void CancelPending()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;

                _pending = null;
                _version++;
            }
        }

        /// <summary>
        /// Returns whether <paramref name="version"/> is still the latest active preview request
        /// and the controller has not been disposed.
        /// </summary>
        public bool IsCurrentVersion(int version)
        {
            lock (_gate)
            {
                return !_disposed && _version == version;
            }
        }

        /// <summary>
        /// Returns a task that completes when the currently running worker loop becomes idle.
        /// Intended for deterministic test synchronization.
        /// </summary>
        internal Task WaitForIdleAsync()
        {
            lock (_gate)
            {
                return _workerTask;
            }
        }

        public void Dispose()
        {
            Task workerToDrain;
            lock (_gate)
            {
                if (_disposed)
                    return;

                _disposed = true;
                _pending = null;
                _version++;
                workerToDrain = _workerTask;
            }

            try
            {
                _disposeCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            // Drain the active worker call up to the bounded dispose timeout so
            // cancelled device I/O finishes unwinding before Dispose returns.
            bool drained = false;
            try
            {
                drained = workerToDrain.Wait(_disposeDrainTimeout);
            }
            catch (AggregateException)
            {
                drained = true;
            }

            if (drained)
            {
                _disposeCts.Dispose();
            }
            else
            {
                _ = workerToDrain.ContinueWith(
                    static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                    _disposeCts,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        private async Task RunLoopAsync(HapticPreviewRequest current, CancellationToken disposeToken)
        {
            while (true)
            {
                HapticActuationStatus status;
                bool disposedCancel = false;

                try
                {
                    if (disposeToken.IsCancellationRequested)
                    {
                        disposedCancel = true;
                        status = HapticActuationStatus.Failed;
                    }
                    else
                    {
                        using CancellationTokenSource opCts = CancellationTokenSource.CreateLinkedTokenSource(disposeToken);
                        opCts.CancelAfter(_operationTimeout);

                        Task<HapticActuationStatus> actuateTask = _actuateAsync(current.FeedbackClick, opCts.Token);
                        try
                        {
                            status = await actuateTask.WaitAsync(opCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            if (disposeToken.IsCancellationRequested)
                            {
                                disposedCancel = true;

                                // Wait for the in-flight operation to finish unwinding (bounded by
                                // _disposeDrainTimeout) so Dispose() actually drains the active call.
                                if (!actuateTask.IsCompleted)
                                {
                                    try
                                    {
                                        await actuateTask.WaitAsync(_disposeDrainTimeout).ConfigureAwait(false);
                                    }
                                    catch
                                    {
                                        // Ignore cancellation, fault, or timeout during dispose drain.
                                    }
                                }
                            }

                            if (!actuateTask.IsCompleted)
                            {
                                _ = actuateTask.ContinueWith(
                                    static t => _ = t.Exception,
                                    CancellationToken.None,
                                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                                    TaskScheduler.Default);
                            }

                            status = HapticActuationStatus.Failed;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    disposedCancel = disposeToken.IsCancellationRequested;
                    status = HapticActuationStatus.Failed;
                }
                catch
                {
                    status = HapticActuationStatus.Failed;
                }

                bool shouldReport = false;
                HapticPreviewRequest? next = null;

                lock (_gate)
                {
                    if (_disposed || disposedCancel)
                    {
                        _inFlight = false;
                        _pending = null;
                        return;
                    }

                    if (_pending is HapticPreviewRequest pendingRequest)
                    {
                        _pending = null;
                        next = pendingRequest;
                    }
                    else
                    {
                        _inFlight = false;
                        shouldReport = current.Version == _version;
                    }
                }

                if (next is HapticPreviewRequest nextRequest)
                {
                    current = nextRequest;
                    continue;
                }

                if (shouldReport)
                {
                    _onCompleted(current.ForMaximumOption, status, current.Version);
                }

                return;
            }
        }
    }
}
