using System;
using System.Threading;
using System.Threading.Tasks;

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
        private readonly object _gate = new();
        private readonly Func<uint, CancellationToken, Task<HapticActuationStatus>> _actuateAsync;
        private readonly Action<bool, HapticActuationStatus> _onCompleted;
        private readonly CancellationTokenSource _disposeCts = new();

        private bool _inFlight;
        private bool _disposed;
        private int _version;
        private HapticPreviewRequest? _pending;
        private Task _workerTask = Task.CompletedTask;

        public HapticPreviewController(
            Func<uint, CancellationToken, Task<HapticActuationStatus>> actuateAsync,
            Action<bool, HapticActuationStatus> onCompleted)
        {
            _actuateAsync = actuateAsync ?? throw new ArgumentNullException(nameof(actuateAsync));
            _onCompleted = onCompleted ?? throw new ArgumentNullException(nameof(onCompleted));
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
            bool shouldCancel;
            lock (_gate)
            {
                if (_disposed)
                    return;

                _disposed = true;
                _pending = null;
                _version++;
                shouldCancel = true;
            }

            if (shouldCancel)
            {
                try
                {
                    _disposeCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private async Task RunLoopAsync(HapticPreviewRequest current, CancellationToken disposeToken)
        {
            while (true)
            {
                HapticActuationStatus status;
                bool canceled = false;

                try
                {
                    if (disposeToken.IsCancellationRequested)
                    {
                        canceled = true;
                        status = HapticActuationStatus.Failed;
                    }
                    else
                    {
                        status = await _actuateAsync(current.FeedbackClick, disposeToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    canceled = true;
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
                    if (_disposed || canceled)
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
                    _onCompleted(current.ForMaximumOption, status);
                }

                return;
            }
        }
    }
}
