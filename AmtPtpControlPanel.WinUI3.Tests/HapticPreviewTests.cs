using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.Shared;
using AmtPtpControlPanel.WinUI3;
using Microsoft.Win32.SafeHandles;
using Xunit;

public sealed class HapticPreviewTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception("Assertion failed: " + message);
    }

    private static void AssertEqual<T>(T actual, T expected, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new Exception($"Assertion failed ({message}): expected '{expected}', got '{actual}'");
    }

    private static async Task WaitUntilClosedAsync(SafeFileHandle handle, ManualResetEvent? waitEvent, TimeSpan timeout)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (!handle.IsClosed || (waitEvent != null && !waitEvent.SafeWaitHandle.IsClosed))
        {
            if (sw.Elapsed >= timeout)
                throw new TimeoutException($"Timed out waiting for handle/event cleanup after {sw.ElapsedMilliseconds} ms.");
            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Delayed fake demonstrating serialization (maxInFlight == 1) and latest-value coalescing
    /// when rapid slider updates arrive while an actuation is in flight.
    /// </summary>
    [Fact]
    public async Task VerifyDelayedFakeCoalescing()
    {
        List<uint> started = new();
        List<(bool ForMax, HapticActuationStatus Status)> completed = new();
        TaskCompletionSource<bool> firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<HapticActuationStatus> firstGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int inFlight = 0;
        int maxInFlight = 0;
        object gate = new();

        using HapticPreviewController controller = new(
            async (strength, ct) =>
            {
                int current = Interlocked.Increment(ref inFlight);
                lock (gate)
                {
                    if (current > maxInFlight)
                        maxInFlight = current;
                    started.Add(strength);
                }

                try
                {
                    if (strength == 0x040415u)
                    {
                        firstEntered.TrySetResult(true);
                        return await firstGate.Task.WaitAsync(ct).ConfigureAwait(false);
                    }

                    await Task.Delay(15, ct).ConfigureAwait(false);
                    return HapticActuationStatus.Succeeded;
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            },
            (forMax, status) =>
            {
                lock (gate)
                {
                    completed.Add((forMax, status));
                }
            },
            operationTimeout: TimeSpan.FromSeconds(2),
            disposeDrainTimeout: TimeSpan.FromSeconds(1));

        controller.Enqueue(0x040415u, forMaximumOption: false);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Rapid slider updates while first preview is blocked in the delayed fake.
        controller.Enqueue(0x060617u, forMaximumOption: false);
        controller.Enqueue(0x000017u, forMaximumOption: false);
        controller.Enqueue(0x08081Eu, forMaximumOption: false);

        firstGate.TrySetResult(HapticActuationStatus.Succeeded);
        await controller.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

        AssertEqual(maxInFlight, 1, "At most one preview actuation may be in flight");
        AssertEqual(started.Count, 2, "Intermediate slider values should be coalesced");
        AssertEqual(started[0], 0x040415u, "First started preview");
        AssertEqual(started[1], 0x08081Eu, "Only latest coalesced preview should run after first");
        AssertEqual(completed.Count, 1, "Only final non-superseded completion should report");
        AssertEqual(completed[0].Status, HapticActuationStatus.Succeeded, "Final completion status");
    }

    /// <summary>
    /// Delayed fake demonstrating that Dispose() cancels the in-flight token, drains the
    /// in-flight operation before returning, drops pending requests, and emits no callback.
    /// </summary>
    [Fact]
    public async Task VerifyCancellationAndDrainOnClose()
    {
        List<uint> started = new();
        int callbacks = 0;
        TaskCompletionSource<bool> firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool observedCancellation = false;
        bool inFlightExited = false;

        HapticPreviewController controller = new(
            async (strength, ct) =>
            {
                lock (started)
                {
                    started.Add(strength);
                }

                firstEntered.TrySetResult(true);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                    return HapticActuationStatus.Succeeded;
                }
                catch (OperationCanceledException)
                {
                    observedCancellation = true;
                    // Simulate device cleanup/IRP drain after cancellation.
                    await Task.Delay(40, CancellationToken.None).ConfigureAwait(false);
                    inFlightExited = true;
                    throw;
                }
            },
            (_, _) => Interlocked.Increment(ref callbacks),
            operationTimeout: TimeSpan.FromSeconds(5),
            disposeDrainTimeout: TimeSpan.FromSeconds(2));

        controller.Enqueue(0x060617u, forMaximumOption: false);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Queue a pending click that must never run once the window closes.
        controller.Enqueue(0x08081Eu, forMaximumOption: false);

        controller.Dispose();

        // Both cancellation and unwind must have completed BEFORE Dispose() returned.
        Assert(observedCancellation, "Dispose must cancel the in-flight CancellationToken");
        Assert(inFlightExited, "Dispose must drain the in-flight operation before returning");
        AssertEqual(started.Count, 1, "Pending preview must not start after Dispose");
        AssertEqual(callbacks, 0, "No UI completion callback may fire after Dispose");

        // Post-dispose Enqueue must be a no-op.
        controller.Enqueue(0x040415u, forMaximumOption: false);
        await controller.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(1));
        AssertEqual(started.Count, 1, "Post-dispose Enqueue must be ignored");
    }

    /// <summary>
    /// Delayed fake demonstrating recovery from a stalled first preview when a newer preview
    /// is queued while the first preview is stalled.
    /// </summary>
    [Fact]
    public async Task VerifyRecoveryFromStalledFirstPreviewWithPending()
    {
        List<uint> started = new();
        List<HapticActuationStatus> completed = new();
        TaskCompletionSource<bool> firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool firstCancelledByTimeout = false;

        using HapticPreviewController controller = new(
            async (strength, ct) =>
            {
                lock (started)
                {
                    started.Add(strength);
                }

                if (strength == 0x040415u)
                {
                    firstEntered.TrySetResult(true);
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        firstCancelledByTimeout = true;
                        throw;
                    }
                }

                await Task.Delay(10, ct).ConfigureAwait(false);
                return HapticActuationStatus.Succeeded;
            },
            (_, status) =>
            {
                lock (completed)
                {
                    completed.Add(status);
                }
            },
            operationTimeout: TimeSpan.FromMilliseconds(80),
            disposeDrainTimeout: TimeSpan.FromSeconds(1));

        controller.Enqueue(0x040415u, forMaximumOption: false);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Queue a newer preview while the first preview is stalled.
        controller.Enqueue(0x08081Eu, forMaximumOption: false);

        await controller.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert(firstCancelledByTimeout, "Stalled first preview should be cancelled by per-operation timeout");
        AssertEqual(started.Count, 2, "Worker must recover from stalled first preview and execute pending preview");
        AssertEqual(started[0], 0x040415u, "First stalled preview");
        AssertEqual(started[1], 0x08081Eu, "Second preview executed after timeout recovery");
        AssertEqual(completed.Count, 1, "Superseded stalled preview should not emit stale error");
        AssertEqual(completed[0], HapticActuationStatus.Succeeded, "Recovered second preview should succeed");
    }

    /// <summary>
    /// Delayed fake demonstrating recovery even when a stalled first preview ignores its
    /// CancellationToken completely, followed by a new preview after timeout.
    /// </summary>
    [Fact]
    public async Task VerifyRecoveryFromUnresponsiveStalledPreview()
    {
        List<HapticActuationStatus> completed = new();
        TaskCompletionSource<HapticActuationStatus> neverCompletes = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using HapticPreviewController controller = new(
            (strength, ct) =>
            {
                if (strength == 0x040415u)
                {
                    // Intentionally ignores ct and never completes.
                    return neverCompletes.Task;
                }

                return Task.FromResult(HapticActuationStatus.Succeeded);
            },
            (_, status) =>
            {
                lock (completed)
                {
                    completed.Add(status);
                }
            },
            operationTimeout: TimeSpan.FromMilliseconds(80),
            disposeDrainTimeout: TimeSpan.FromSeconds(1));

        controller.Enqueue(0x040415u, forMaximumOption: false);
        await controller.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

        AssertEqual(completed.Count, 1, "Timed-out first preview should report failure");
        AssertEqual(completed[0], HapticActuationStatus.Failed, "Stalled preview status should be Failed");

        // Subsequent preview must run cleanly without being blocked by the wedged first call.
        controller.Enqueue(0x060617u, forMaximumOption: false);
        await controller.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

        AssertEqual(completed.Count, 2, "Subsequent preview should complete after recovery");
        AssertEqual(completed[1], HapticActuationStatus.Succeeded, "Subsequent preview should succeed");
    }

    [Fact]
    public async Task VerifyCancelPendingSuppressesStaleStatus()
    {
        List<uint> started = new();
        int callbacks = 0;
        TaskCompletionSource<bool> firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<HapticActuationStatus> firstGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using HapticPreviewController controller = new(
            async (strength, ct) =>
            {
                lock (started)
                {
                    started.Add(strength);
                }

                firstEntered.TrySetResult(true);
                return await firstGate.Task.WaitAsync(ct).ConfigureAwait(false);
            },
            (_, _) => Interlocked.Increment(ref callbacks),
            operationTimeout: TimeSpan.FromSeconds(2),
            disposeDrainTimeout: TimeSpan.FromSeconds(1));

        controller.Enqueue(0x040415u, forMaximumOption: false);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        controller.Enqueue(0x08081Eu, forMaximumOption: false);

        // User switches mode to Disable feedback while first preview is in flight.
        controller.CancelPending();

        firstGate.TrySetResult(HapticActuationStatus.NoDevice);
        await controller.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

        AssertEqual(started.Count, 1, "Pending preview must be dropped by CancelPending");
        AssertEqual(callbacks, 0, "Stale in-flight status must be suppressed after CancelPending");
    }

    private static void DrainUiQueue(Queue<Action> uiQueue)
    {
        while (true)
        {
            Action? next;
            lock (uiQueue)
            {
                next = uiQueue.Count > 0 ? uiQueue.Dequeue() : null;
            }
            if (next == null)
                break;
            next();
        }
    }

    [Fact]
    public async Task VerifyQueuedFailureDroppedAfterCancelPending()
    {
        Queue<Action> uiQueue = new();
        HapticActuationStatus uiStatus = HapticActuationStatus.Succeeded;
        bool isClosed = false;
        HapticPreviewController? controller = null;

        controller = new HapticPreviewController(
            (_, _) => Task.FromResult(HapticActuationStatus.NoDevice),
            (_, status, version) =>
            {
                lock (uiQueue)
                {
                    uiQueue.Enqueue(() =>
                    {
                        if (isClosed || !controller!.IsCurrentVersion(version))
                            return;

                        uiStatus = status;
                    });
                }
            },
            operationTimeout: TimeSpan.FromSeconds(2),
            disposeDrainTimeout: TimeSpan.FromSeconds(1));

        using (controller)
        {
            controller.Enqueue(0x040415u, forMaximumOption: false);
            await controller.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

            // User switches click mode or reloads settings before the queued UI delegate runs.
            controller.CancelPending();
            uiStatus = HapticActuationStatus.Succeeded;

            DrainUiQueue(uiQueue);

            AssertEqual(uiStatus, HapticActuationStatus.Succeeded, "Queued stale failure must not overwrite cleared UI status after CancelPending");
        }
    }

    [Fact]
    public async Task VerifyQueuedOlderFailureDroppedAfterNewerEnqueue()
    {
        Queue<Action> uiQueue = new();
        List<HapticActuationStatus> appliedStatuses = new();
        HapticActuationStatus uiStatus = HapticActuationStatus.Succeeded;
        bool isClosed = false;
        TaskCompletionSource<bool> secondEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<HapticActuationStatus> secondGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        HapticPreviewController? controller = null;

        controller = new HapticPreviewController(
            async (strength, ct) =>
            {
                if (strength == 0x040415u)
                    return HapticActuationStatus.NoDevice;

                secondEntered.TrySetResult(true);
                return await secondGate.Task.WaitAsync(ct).ConfigureAwait(false);
            },
            (_, status, version) =>
            {
                lock (uiQueue)
                {
                    uiQueue.Enqueue(() =>
                    {
                        if (isClosed || !controller!.IsCurrentVersion(version))
                            return;

                        uiStatus = status;
                        appliedStatuses.Add(status);
                    });
                }
            },
            operationTimeout: TimeSpan.FromSeconds(2),
            disposeDrainTimeout: TimeSpan.FromSeconds(1));

        using (controller)
        {
            controller.Enqueue(0x040415u, forMaximumOption: false);
            await controller.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

            // A newer preview starts before the older failure's UI delegate runs.
            controller.Enqueue(0x08081Eu, forMaximumOption: false);
            await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Drain the older queued UI delegate while the newer preview is in flight.
            DrainUiQueue(uiQueue);
            AssertEqual(appliedStatuses.Count, 0, "Queued older failure must be dropped after a newer Enqueue");
            AssertEqual(uiStatus, HapticActuationStatus.Succeeded, "UI status must remain unchanged when older queued failure is dropped");

            // Complete the newer preview and verify its UI delegate applies normally.
            secondGate.TrySetResult(HapticActuationStatus.Busy);
            await controller.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

            DrainUiQueue(uiQueue);
            AssertEqual(appliedStatuses.Count, 1, "Latest preview completion should apply once");
            AssertEqual(uiStatus, HapticActuationStatus.Busy, "Latest preview status should update UI status");
        }
    }

    [Fact]
    public async Task VerifyQueuedFailureDroppedAfterDispose()
    {
        Queue<Action> uiQueue = new();
        HapticActuationStatus uiStatus = HapticActuationStatus.Succeeded;
        HapticPreviewController? controller = null;

        controller = new HapticPreviewController(
            (_, _) => Task.FromResult(HapticActuationStatus.Failed),
            (_, status, version) =>
            {
                lock (uiQueue)
                {
                    uiQueue.Enqueue(() =>
                    {
                        if (!controller!.IsCurrentVersion(version))
                            return;

                        uiStatus = status;
                    });
                }
            },
            operationTimeout: TimeSpan.FromSeconds(2),
            disposeDrainTimeout: TimeSpan.FromSeconds(1));

        controller.Enqueue(0x060617u, forMaximumOption: false);
        await controller.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

        // Controller is disposed before the queued UI delegate runs.
        controller.Dispose();

        DrainUiQueue(uiQueue);
        AssertEqual(uiStatus, HapticActuationStatus.Succeeded, "Queued failure must be dropped after Dispose");
    }

    [Fact]
    public async Task VerifyQueuedLatestCompletionAppliedNormally()
    {
        Queue<Action> uiQueue = new();
        List<(bool ForMax, HapticActuationStatus Status)> applied = new();
        HapticActuationStatus uiStatus = HapticActuationStatus.Succeeded;
        bool isClosed = false;
        HapticPreviewController? controller = null;

        controller = new HapticPreviewController(
            (_, _) => Task.FromResult(HapticActuationStatus.AccessDenied),
            (forMax, status, version) =>
            {
                lock (uiQueue)
                {
                    uiQueue.Enqueue(() =>
                    {
                        if (isClosed || !controller!.IsCurrentVersion(version))
                            return;

                        uiStatus = status;
                        applied.Add((forMax, status));
                    });
                }
            },
            operationTimeout: TimeSpan.FromSeconds(2),
            disposeDrainTimeout: TimeSpan.FromSeconds(1));

        using (controller)
        {
            controller.Enqueue(0xFFFFFFu, forMaximumOption: true);
            await controller.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

            DrainUiQueue(uiQueue);

            AssertEqual(applied.Count, 1, "Valid latest completion should be applied");
            AssertEqual(applied[0].ForMax, true, "ForMaximumOption should be preserved");
            AssertEqual(uiStatus, HapticActuationStatus.AccessDenied, "Valid latest completion status should update UI status");
        }
    }

    /// <summary>
    /// Verifies that when a Bluetooth actuation IOCTL times out and CancelIoEx does not complete
    /// before the caller deadline, BluetoothDeviceClient returns within a bounded time without
    /// calling GetOverlappedResult(..., bWait: true) and keeps the event, native buffers, and
    /// device handle alive until late completion signals.
    /// </summary>
    [Fact]
    public async Task VerifyBtIoctlTimeoutLateCompletionOwnershipTransfer()
    {
        FakeNativeOverlappedApi fakeApi = new(stallFirstIoctlOnly: false);
        DeviceIpcOptions options = new() { BluetoothTimeout = TimeSpan.FromMilliseconds(50) };
        BluetoothDeviceClient client = new(options, BluetoothDeviceClient.CreateOverlappedExecutor(fakeApi));

        Stopwatch sw = Stopwatch.StartNew();
        IoctlResult result = await client.ActuateAsync(0x040415u);
        sw.Stop();

        Assert(!result.Success && result.TimedOut, "Timed-out stalled IOCTL should report TimedOut");
        AssertEqual(fakeApi.OpenedPaths.Count, 1, "ActuateAsync should open exactly one Bluetooth device");
        AssertEqual(fakeApi.OpenedPaths[0], DeviceIpcOptions.DefaultBluetoothHapticDevicePath, "ActuateAsync must target the haptic actuation device, never the battery device");
        AssertEqual(DeviceIpcClient.ClassifyBluetoothActuationResult(result), HapticActuationStatus.Failed, "Timed-out actuation maps to Failed");
        Assert(sw.Elapsed < TimeSpan.FromSeconds(1), $"Caller wait must be bounded, took {sw.ElapsedMilliseconds} ms");
        AssertEqual(fakeApi.CancelCalls, 1, "CancelIoEx should be requested on timeout");
        AssertEqual(fakeApi.BlockingGetOverlappedCalls, 0, "GetOverlappedResult(..., bWait: true) must never be called");

        // Before late completion signals, event and device handle must remain alive.
        SafeFileHandle handle = fakeApi.Handles[0];
        ManualResetEvent waitEvent = fakeApi.WaitEvents[0];
        Assert(!handle.IsClosed, "Device handle must stay open while IRP is still pending");
        Assert(!waitEvent.SafeWaitHandle.IsClosed, "Event handle must stay open while IRP is still pending");

        // Now complete the cancelled IRP after the caller deadline.
        fakeApi.CompletePendingIoctl(0, success: false, win32Error: IoctlResult.ErrorOperationAborted);
        await WaitUntilClosedAsync(handle, waitEvent, TimeSpan.FromSeconds(2));

        AssertEqual(fakeApi.BlockingGetOverlappedCalls, 0, "Late completion must also avoid blocking GetOverlappedResult");
        Assert(fakeApi.NonBlockingGetOverlappedCalls >= 1, "Late completion should query GetOverlappedResult(..., bWait: false)");
        Assert(handle.IsClosed, "Device handle must be closed after late completion");
        Assert(waitEvent.SafeWaitHandle.IsClosed, "Event handle must be closed after late completion");
    }

    /// <summary>
    /// Verifies that when HapticPreviewController.Dispose() cancels an in-flight Bluetooth IOCTL
    /// whose IRP completes only after the caller deadline and after disposal, Dispose() returns
    /// promptly, resources remain alive until late completion, and no pending or post-disposal
    /// preview is ever sent.
    /// </summary>
    [Fact]
    public async Task VerifyCancellationCompletingAfterCallerDeadlineAndNoPreviewAfterDisposal()
    {
        FakeNativeOverlappedApi fakeApi = new(stallFirstIoctlOnly: false);
        DeviceIpcOptions options = new() { BluetoothTimeout = TimeSpan.FromSeconds(5) };
        BluetoothDeviceClient btClient = new(options, BluetoothDeviceClient.CreateOverlappedExecutor(fakeApi));
        int callbacks = 0;

        HapticPreviewController controller = new(
            async (strength, ct) =>
            {
                IoctlResult r = await btClient.ActuateAsync(strength, ct).ConfigureAwait(false);
                return DeviceIpcClient.ClassifyBluetoothActuationResult(r);
            },
            (_, _) => Interlocked.Increment(ref callbacks),
            operationTimeout: TimeSpan.FromSeconds(5),
            disposeDrainTimeout: TimeSpan.FromSeconds(2));

        controller.Enqueue(0x040415u, forMaximumOption: false);
        await fakeApi.FirstIoctlEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Queue a pending preview while the first IOCTL is stalled.
        controller.Enqueue(0x08081Eu, forMaximumOption: false);

        // Dispose while the IOCTL ignores CancelIoEx past the caller deadline.
        Stopwatch sw = Stopwatch.StartNew();
        controller.Dispose();
        sw.Stop();

        Assert(sw.Elapsed < TimeSpan.FromSeconds(1), $"Dispose drain must be bounded even for a stalled IOCTL, took {sw.ElapsedMilliseconds} ms");
        AssertEqual(fakeApi.CancelCalls, 1, "CancelIoEx should be called when disposal cancels the IOCTL");
        AssertEqual(fakeApi.BlockingGetOverlappedCalls, 0, "GetOverlappedResult(..., bWait: true) must never be called");
        AssertEqual(fakeApi.IoctlStrengths.Count, 1, "Pending preview must not be sent during disposal");
        AssertEqual(callbacks, 0, "No UI callback may fire on disposal");

        // Resources must still be owned by PendingOverlappedIoctl until the IRP completes.
        SafeFileHandle handle = fakeApi.Handles[0];
        ManualResetEvent waitEvent = fakeApi.WaitEvents[0];
        Assert(!handle.IsClosed, "Device handle must remain open before late IRP completion");
        Assert(!waitEvent.SafeWaitHandle.IsClosed, "Event must remain open before late IRP completion");

        // Complete the cancelled IRP after the caller deadline and after Dispose() has returned.
        fakeApi.CompletePendingIoctl(0, success: false, win32Error: IoctlResult.ErrorOperationAborted);
        await WaitUntilClosedAsync(handle, waitEvent, TimeSpan.FromSeconds(2));

        Assert(handle.IsClosed, "Device handle closed on late completion");
        Assert(waitEvent.SafeWaitHandle.IsClosed, "Event closed on late completion");

        // Confirm no preview is sent either by the late completion or by post-disposal Enqueue calls.
        controller.Enqueue(0x060617u, forMaximumOption: false);
        await controller.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(1));
        AssertEqual(fakeApi.IoctlStrengths.Count, 1, "No preview may be sent after disposal");
        AssertEqual(callbacks, 0, "No callback may fire after disposal");
    }

    /// <summary>
    /// Verifies that a stalled first Bluetooth IOCTL does not wedge the preview worker:
    /// after the bounded timeout leaves the stalled IRP in late-completion ownership, the
    /// worker immediately executes the queued preview while the first IRP is still pending.
    /// </summary>
    [Fact]
    public async Task VerifyStalledBtIoctlRecoversWorkerForNextPreview()
    {
        FakeNativeOverlappedApi fakeApi = new(stallFirstIoctlOnly: true);
        DeviceIpcOptions options = new() { BluetoothTimeout = TimeSpan.FromMilliseconds(50) };
        BluetoothDeviceClient btClient = new(options, BluetoothDeviceClient.CreateOverlappedExecutor(fakeApi));
        List<HapticActuationStatus> completed = new();

        using HapticPreviewController controller = new(
            async (strength, ct) =>
            {
                IoctlResult r = await btClient.ActuateAsync(strength, ct).ConfigureAwait(false);
                return DeviceIpcClient.ClassifyBluetoothActuationResult(r);
            },
            (_, status) =>
            {
                lock (completed)
                {
                    completed.Add(status);
                }
            },
            operationTimeout: TimeSpan.FromSeconds(2),
            disposeDrainTimeout: TimeSpan.FromSeconds(1));

        controller.Enqueue(0x040415u, forMaximumOption: false);
        await fakeApi.FirstIoctlEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Queue a second preview while the first IOCTL is stalled.
        controller.Enqueue(0x08081Eu, forMaximumOption: false);

        // Worker must recover and complete the second preview BEFORE the first IRP completes.
        await controller.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(2));

        AssertEqual(fakeApi.IoctlStrengths.Count, 2, "Second preview should execute after first IOCTL times out");
        AssertEqual(fakeApi.IoctlStrengths[0], 0x040415u, "First stalled preview strength");
        AssertEqual(fakeApi.IoctlStrengths[1], 0x08081Eu, "Recovered second preview strength");
        AssertEqual(completed.Count, 1, "Only the non-superseded recovered preview should report");
        AssertEqual(completed[0], HapticActuationStatus.Succeeded, "Recovered preview should succeed");
        Assert(!fakeApi.Handles[0].IsClosed, "First stalled IOCTL handle must stay alive until late completion");

        // Now let the first stalled IRP finish late and verify cleanup.
        fakeApi.CompletePendingIoctl(0, success: false, win32Error: IoctlResult.ErrorOperationAborted);
        await WaitUntilClosedAsync(fakeApi.Handles[0], fakeApi.WaitEvents[0], TimeSpan.FromSeconds(2));
        Assert(fakeApi.Handles[0].IsClosed, "First device handle should be disposed on late completion");
        Assert(fakeApi.Handles[1].IsClosed, "Second synchronous device handle should already be disposed");
    }

    [Fact]
    public async Task VerifyOverlappedIoctlHandlesDisposedCtsBeforePendingConstruction()
    {
        CancellationTokenSource cts = new();
        LifecycleOverlappedApi api = new((_, _, _) => cts.Dispose());
        IBluetoothIoctlExecutor executor = BluetoothDeviceClient.CreateOverlappedExecutor(
            api,
            (_, _) => throw new ObjectDisposedException(nameof(CancellationTokenSource)));

        bool caughtCancellation = false;
        try
        {
            await executor.ExecuteAsync(
                DeviceIpcOptions.DefaultBluetoothHapticDevicePath,
                BluetoothDeviceClient.IOCTL_PTPFILTER_ACTUATE,
                0x040415u,
                hasInput: true,
                expectData: false,
                cts.Token);
        }
        catch (OperationCanceledException)
        {
            caughtCancellation = true;
        }

        Assert(caughtCancellation, "Expected OperationCanceledException when cancellation registration throws ObjectDisposedException");
        AssertEqual(api.CancelCalls, 1, "CancelIoEx must be called once when registration observes ObjectDisposedException");
        Assert(api.Handle is not null && !api.Handle.IsClosed, "Device handle must remain alive until late IRP completion");
        Assert(api.WaitEvent is not null && !api.WaitEvent.SafeWaitHandle.IsClosed, "Wait event must remain alive until late IRP completion");

        api.CompletePending(success: false, bytesReturned: 0u, win32Error: IoctlResult.ErrorOperationAborted);
        await WaitUntilClosedAsync(api.Handle!, api.WaitEvent!, TimeSpan.FromSeconds(2));

        AssertEqual(api.NonBlockingGetOverlappedCalls, 1, "Late completion must call non-blocking GetOverlappedResult once");
        AssertEqual(api.BlockingGetOverlappedCalls, 0, "Blocking GetOverlappedResult must never be called");
    }

    [Fact]
    public async Task VerifyOverlappedIoctlImmediateSignalDisposesCancelRegistration()
    {
        for (int iteration = 0; iteration < 20; iteration++)
        {
            using CancellationTokenSource cts = new();
            int callbackInvocations = 0;
            LifecycleOverlappedApi? api = null;
            api = new LifecycleOverlappedApi((ev, _, _) =>
            {
                api!.MarkCompleted(success: true, bytesReturned: sizeof(uint), win32Error: 0, payloadValue: 77u);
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
                expectData: true,
                cts.Token);

            Assert(result.Success, $"Iteration {iteration}: immediate-signal overlapped IOCTL should succeed");
            AssertEqual(result.Value, 77u, $"Iteration {iteration}: unexpected payload value");

            await WaitUntilClosedAsync(api.Handle!, api.WaitEvent!, TimeSpan.FromSeconds(2));

            AssertEqual(api.NonBlockingGetOverlappedCalls, 1, $"Iteration {iteration}: GetOverlappedResult should run once");
            AssertEqual(api.BlockingGetOverlappedCalls, 0, $"Iteration {iteration}: blocking GetOverlappedResult must never run");
            AssertEqual(api.CancelCalls, 0, $"Iteration {iteration}: CancelIoEx should not be called on normal completion");

            cts.Cancel();
            AssertEqual(Volatile.Read(ref callbackInvocations), 0, $"Iteration {iteration}: _cancelRegistration must be disposed before completion returns");
        }
    }

    [Fact]
    public async Task VerifySendIoctlTimeoutDefersDeadlineCtsDisposalAndCleansUpOnce()
    {
        TaskCompletionSource<bool> deviceIoControlEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> registrationObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim allowDeviceIoControlReturn = new(false);
        bool tokenWasCancelledAtRegister = false;

        LifecycleOverlappedApi api = new((_, _, _) =>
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

        DeviceIpcOptions options = new() { BluetoothTimeout = TimeSpan.FromMilliseconds(60) };
        BluetoothDeviceClient btClient = new(options, executor);

        Task<IoctlResult> sendTask = btClient.GetBatteryAsync();
        await deviceIoControlEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        IoctlResult result = await sendTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert(!result.Success && result.TimedOut, "SendIoctlAsync must return TimedOut when deadline expires");

        allowDeviceIoControlReturn.Set();
        await registrationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Stopwatch sw = Stopwatch.StartNew();
        while (api.CancelCalls < 1 && sw.Elapsed < TimeSpan.FromSeconds(2))
            await Task.Delay(5);

        Assert(tokenWasCancelledAtRegister, "deadlineCts token should be cancelled (and still undisposed) during delayed PendingOverlappedIoctl registration");
        AssertEqual(api.CancelCalls, 1, "CancelIoEx must be invoked once for the timed-out pending IRP");
        Assert(api.Handle is not null && !api.Handle.IsClosed, "Device handle must remain open before late IRP completion");
        Assert(api.WaitEvent is not null && !api.WaitEvent.SafeWaitHandle.IsClosed, "Wait event must remain open before late IRP completion");

        api.CompletePending(success: false, bytesReturned: 0u, win32Error: IoctlResult.ErrorOperationAborted);
        await WaitUntilClosedAsync(api.Handle!, api.WaitEvent!, TimeSpan.FromSeconds(2));

        AssertEqual(api.CancelCalls, 1, "CancelIoEx must still have been called only once");
        AssertEqual(api.NonBlockingGetOverlappedCalls, 1, "Late completion must call non-blocking GetOverlappedResult once");
        AssertEqual(api.BlockingGetOverlappedCalls, 0, "Blocking GetOverlappedResult must never be called");
    }

    private sealed class LifecycleOverlappedApi : BluetoothDeviceClient.INativeOverlappedIoctlApi
    {
        private const int ErrorIoPending = 997;
        private const int ErrorIoIncomplete = 996;

        private readonly object _gate = new();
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

        public LifecycleOverlappedApi(Action<ManualResetEvent, IntPtr, uint>? onDeviceIoControl = null)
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
            SafeFileHandle handle = new(new IntPtr(1), ownsHandle: false);
            Handle = handle;
            return handle;
        }

        public ManualResetEvent CreateWaitEvent()
        {
            ManualResetEvent ev = new(false);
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

    [Fact]
    public async Task VerifyBtIoctlRejectsShortOutputOnSyncPath()
    {
        foreach (uint shortLen in new uint[] { 0u, 1u, 2u, 3u })
        {
            OutputLengthNativeApi api = new(OutputLengthMode.SyncComplete, bytesReturned: shortLen, outputValue: 0x55AA1234u);
            BluetoothDeviceClient client = new(new DeviceIpcOptions(), BluetoothDeviceClient.CreateOverlappedExecutor(api));

            IoctlResult result = await client.GetBatteryAsync();

            Assert(!result.Success, $"Sync completion with {shortLen} bytes must fail when expectData is true");
            AssertEqual(result.Value, 0u, $"Sync short output ({shortLen} bytes) must leave Value at 0");
            AssertEqual(result.Win32Error, IoctlResult.ErrorInvalidData, $"Sync short output ({shortLen} bytes) must report ERROR_INVALID_DATA");
            Assert(api.Handle.IsClosed, "Device handle must be disposed after sync short output");
        }

        OutputLengthNativeApi fullApi = new(OutputLengthMode.SyncComplete, bytesReturned: sizeof(uint), outputValue: 0x55AA1234u);
        BluetoothDeviceClient fullClient = new(new DeviceIpcOptions(), BluetoothDeviceClient.CreateOverlappedExecutor(fullApi));
        IoctlResult fullResult = await fullClient.GetBatteryAsync();

        Assert(fullResult.Success, "Sync completion with 4 bytes must succeed");
        AssertEqual(fullResult.Value, 0x55AA1234u, "Sync full output value");
        AssertEqual(fullResult.Win32Error, 0, "Sync full output win32Error");
        Assert(fullApi.Handle.IsClosed, "Device handle must be disposed after sync success");
    }

    [Fact]
    public async Task VerifyBtIoctlRejectsShortOutputOnOverlappedPath()
    {
        foreach (uint shortLen in new uint[] { 0u, 2u, 3u })
        {
            OutputLengthNativeApi api = new(OutputLengthMode.OverlappedComplete, bytesReturned: shortLen, outputValue: 0x0000005Au);
            BluetoothDeviceClient client = new(new DeviceIpcOptions { BluetoothTimeout = TimeSpan.FromMilliseconds(300) }, BluetoothDeviceClient.CreateOverlappedExecutor(api));

            IoctlResult result = await client.GetBatteryAsync();

            Assert(!result.Success, $"Overlapped completion with {shortLen} bytes must fail when expectData is true");
            AssertEqual(result.Value, 0u, $"Overlapped short output ({shortLen} bytes) must leave Value at 0");
            AssertEqual(result.Win32Error, IoctlResult.ErrorInvalidData, $"Overlapped short output ({shortLen} bytes) must report ERROR_INVALID_DATA");
            await WaitUntilClosedAsync(api.Handle, api.WaitEvent, TimeSpan.FromSeconds(2));
            Assert(api.Handle.IsClosed, "Device handle must be disposed after overlapped short output");
        }

        OutputLengthNativeApi fullApi = new(OutputLengthMode.OverlappedComplete, bytesReturned: sizeof(uint), outputValue: 0x0000005Au);
        BluetoothDeviceClient fullClient = new(new DeviceIpcOptions { BluetoothTimeout = TimeSpan.FromMilliseconds(300) }, BluetoothDeviceClient.CreateOverlappedExecutor(fullApi));
        IoctlResult fullResult = await fullClient.GetBatteryAsync();

        Assert(fullResult.Success, "Overlapped completion with 4 bytes must succeed");
        AssertEqual(fullResult.Value, 0x0000005Au, "Overlapped full output value");
        AssertEqual(fullResult.Win32Error, 0, "Overlapped full output win32Error");
        await WaitUntilClosedAsync(fullApi.Handle, fullApi.WaitEvent, TimeSpan.FromSeconds(2));
        Assert(fullApi.Handle.IsClosed, "Device handle must be disposed after overlapped success");
    }

    [Fact]
    public async Task VerifyBtIoctlRejectsShortOutputOnCancellationDrainPath()
    {
        foreach (uint shortLen in new uint[] { 0u, 3u })
        {
            OutputLengthNativeApi api = new(OutputLengthMode.CancelDrainComplete, bytesReturned: shortLen, outputValue: 0x00000042u);
            IBluetoothIoctlExecutor executor = BluetoothDeviceClient.CreateOverlappedExecutor(api);

            using CancellationTokenSource cts = new();
            Task<IoctlResult> execTask = executor.ExecuteAsync(DeviceIpcOptions.DefaultBluetoothDevicePath, BluetoothDeviceClient.IOCTL_GET_BATTERY, true, cts.Token);
            await api.IoctlEntered.Task;
            cts.Cancel();

            bool caughtCancel = false;
            IoctlResult? returned = null;
            try
            {
                returned = await execTask;
            }
            catch (OperationCanceledException)
            {
                caughtCancel = true;
            }

            await WaitUntilClosedAsync(api.Handle, api.WaitEvent, TimeSpan.FromSeconds(2));
            AssertEqual(api.CancelCalls, 1, "CancelIoEx must be invoked on cancellation");
            Assert(api.Handle.IsClosed, "Device handle must be disposed after cancel-drain short output");
            if (!caughtCancel)
            {
                Assert(returned.HasValue && !returned.Value.Success, $"Cancellation drain with {shortLen} bytes must not succeed");
                AssertEqual(returned!.Value.Value, 0u, $"Cancellation drain short output ({shortLen} bytes) must leave Value at 0");
                AssertEqual(returned.Value.Win32Error, IoctlResult.ErrorInvalidData, $"Cancellation drain short output ({shortLen} bytes) must report ERROR_INVALID_DATA");
            }
        }

        // Also directly validate CreateSuccessResult for short vs full byte counts.
        IntPtr buf = Marshal.AllocHGlobal(sizeof(uint));
        try
        {
            Marshal.WriteInt32(buf, 0x00000042);
            foreach (uint shortLen in new uint[] { 0u, 1u, 2u, 3u })
            {
                IoctlResult shortRes = BluetoothDeviceClient.CreateSuccessResult(true, buf, shortLen);
                Assert(!shortRes.Success && shortRes.Value == 0u && shortRes.Win32Error == IoctlResult.ErrorInvalidData,
                    $"CreateSuccessResult must reject {shortLen} bytes");
            }

            IoctlResult fullRes = BluetoothDeviceClient.CreateSuccessResult(true, buf, sizeof(uint));
            Assert(fullRes.Success && fullRes.Value == 0x00000042u && fullRes.Win32Error == 0,
                "CreateSuccessResult must accept 4 bytes");
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    /// <summary>
    /// Verifies that a #11 STATUS_DEVICE_BUSY (ERROR_BUSY = 170) response from the Bluetooth
    /// haptic target produces a fast, bounded Busy preview outcome without falling back to USB
    /// or triggering any settings reload.
    /// </summary>
    [Fact]
    public async Task VerifyBusyBluetoothTargetReturnsBoundedBusyWithoutUsbFallbackOrReload()
    {
        TrackingUsbTransport usb = new(() => Task.FromResult(new UsbPipeResult(true, 0u, string.Empty, DeviceIpcFailureKind.None)));
        TrackingBluetoothTransport bt = new(() => Task.FromResult(new IoctlResult(false, 0u, IoctlResult.ErrorBusy, false)));
        DeviceIpcClient ipc = new(usb, bt);

        List<HapticActuationStatus> reported = new();
        using HapticPreviewController controller = new(
            ipc.ActuateAsync,
            (_, status) =>
            {
                lock (reported)
                    reported.Add(status);
            },
            operationTimeout: TimeSpan.FromSeconds(1),
            disposeDrainTimeout: TimeSpan.FromSeconds(1));

        Stopwatch sw = Stopwatch.StartNew();
        controller.Enqueue(0x060617u, forMaximumOption: false);
        await controller.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(1));
        sw.Stop();

        Assert(sw.Elapsed < TimeSpan.FromMilliseconds(500), $"Busy preview must be bounded, took {sw.ElapsedMilliseconds} ms");
        AssertEqual(reported.Count, 1, "Busy preview should report once");
        AssertEqual(reported[0], HapticActuationStatus.Busy, "ERROR_BUSY must map to HapticActuationStatus.Busy");
        AssertEqual(bt.ActuateCalls, 1, "Bluetooth ActuateAsync should be called once");
        AssertEqual(usb.ActuateCalls, 0, "Busy Bluetooth target should not fall back to USB");
        AssertEqual(bt.ReloadCalls, 0, "Preview must never reload Bluetooth settings");
        AssertEqual(usb.ReloadCalls, 0, "Preview must never reload USB settings");
    }

    /// <summary>
    /// Verifies that a missing #11 haptic target (ERROR_DEVICE_NOT_CONNECTED = 1167) falls back
    /// to USB, returns a bounded NoDevice outcome when USB is also absent, and never invokes reload.
    /// </summary>
    [Fact]
    public async Task VerifyMissingBluetoothTargetReturnsBoundedOutcomeAndPreservesNoSave()
    {
        TrackingUsbTransport missingUsb = new(() => Task.FromResult(new UsbPipeResult(false, 0u, "Pipe not found", DeviceIpcFailureKind.Disconnected)));
        TrackingBluetoothTransport missingBt = new(() => Task.FromResult(new IoctlResult(false, 0u, IoctlResult.ErrorDeviceNotConnected, false)));
        DeviceIpcClient ipc = new(missingUsb, missingBt);

        List<HapticActuationStatus> reported = new();
        using HapticPreviewController controller = new(
            ipc.ActuateAsync,
            (_, status) =>
            {
                lock (reported)
                    reported.Add(status);
            },
            operationTimeout: TimeSpan.FromSeconds(1),
            disposeDrainTimeout: TimeSpan.FromSeconds(1));

        Stopwatch sw = Stopwatch.StartNew();
        controller.Enqueue(0x08081Eu, forMaximumOption: false);
        await controller.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(1));
        sw.Stop();

        Assert(sw.Elapsed < TimeSpan.FromMilliseconds(500), $"Missing-target preview must be bounded, took {sw.ElapsedMilliseconds} ms");
        AssertEqual(reported.Count, 1, "Missing-target preview should report once");
        AssertEqual(reported[0], HapticActuationStatus.NoDevice, "Missing BT + missing USB must map to NoDevice");
        AssertEqual(missingBt.ActuateCalls, 1, "Bluetooth ActuateAsync should be called once");
        AssertEqual(missingUsb.ActuateCalls, 1, "USB ActuateAsync fallback should be tried once");
        AssertEqual(missingBt.ReloadCalls, 0, "Preview must never reload Bluetooth settings");
        AssertEqual(missingUsb.ReloadCalls, 0, "Preview must never reload USB settings");
    }

    /// <summary>
    /// Verifies that each IPC operation targets the expected endpoint on both Bluetooth and USB:
    /// - GetBatteryAsync prefers the read-only battery endpoint and falls back to the control endpoint on older drivers.
    /// - ReloadSettingsAsync and ActuateAsync always target the control endpoints and never touch the battery endpoints,
    ///   even when the control endpoint is absent.
    /// </summary>
    [Fact]
    public async Task VerifyEndpointTargetsForBatteryReloadAndActuate()
    {
        const uint GenericRead = 0x80000000u;
        const uint GenericReadWrite = 0x80000000u | 0x40000000u;

        DeviceIpcOptions options = new()
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(200),
            ReadTimeout = TimeSpan.FromMilliseconds(200),
            BluetoothTimeout = TimeSpan.FromMilliseconds(200)
        };

        // 1. Bluetooth GetBatteryAsync: prefers read-only battery device with GENERIC_READ.
        EndpointTrackingNativeApi btBatteryPrimaryApi = new(bytesReturned: 4u, outputValue: 78u);
        BluetoothDeviceClient btBatteryPrimary = new(options, BluetoothDeviceClient.CreateOverlappedExecutor(btBatteryPrimaryApi));
        IoctlResult btBatteryPrimaryRes = await btBatteryPrimary.GetBatteryAsync();
        Assert(btBatteryPrimaryRes.Success && btBatteryPrimaryRes.Value == 78u, "BT primary battery should succeed with 78");
        AssertEqual(btBatteryPrimaryApi.OpenCalls.Count, 1, "BT primary battery open count");
        AssertEqual(btBatteryPrimaryApi.OpenCalls[0].FileName, DeviceIpcOptions.DefaultBluetoothBatteryDevicePath, "BT primary battery path");
        AssertEqual(btBatteryPrimaryApi.OpenCalls[0].DesiredAccess, GenericRead, "BT primary battery access");

        // 2. Bluetooth GetBatteryAsync old-driver fallback: battery device absent -> control device with GENERIC_READ | GENERIC_WRITE.
        EndpointTrackingNativeApi btBatteryFallbackApi = new(
            bytesReturned: 4u,
            outputValue: 64u,
            openErrorResolver: path =>
                string.Equals(path, DeviceIpcOptions.DefaultBluetoothBatteryDevicePath, StringComparison.OrdinalIgnoreCase)
                    ? IoctlResult.ErrorFileNotFound
                    : 0);
        BluetoothDeviceClient btBatteryFallback = new(options, BluetoothDeviceClient.CreateOverlappedExecutor(btBatteryFallbackApi));
        IoctlResult btBatteryFallbackRes = await btBatteryFallback.GetBatteryAsync();
        Assert(btBatteryFallbackRes.Success && btBatteryFallbackRes.Value == 64u, "BT fallback battery should succeed with 64");
        AssertEqual(btBatteryFallbackApi.OpenCalls.Count, 2, "BT fallback battery open count");
        AssertEqual(btBatteryFallbackApi.OpenCalls[0].FileName, DeviceIpcOptions.DefaultBluetoothBatteryDevicePath, "BT fallback first attempt path");
        AssertEqual(btBatteryFallbackApi.OpenCalls[1].FileName, DeviceIpcOptions.DefaultBluetoothDevicePath, "BT fallback second attempt path");
        AssertEqual(btBatteryFallbackApi.OpenCalls[1].DesiredAccess, GenericReadWrite, "BT fallback control device access");

        // 3. Bluetooth ReloadSettingsAsync (control device) and ActuateAsync (haptic actuation device, fallback to control on older drivers).
        EndpointTrackingNativeApi btControlApi = new(bytesReturned: 0u, outputValue: 0u);
        BluetoothDeviceClient btControl = new(options, BluetoothDeviceClient.CreateOverlappedExecutor(btControlApi));
        Assert((await btControl.ReloadSettingsAsync()).Success, "BT ReloadSettingsAsync should succeed");
        Assert((await btControl.ActuateAsync(0x060617u)).Success, "BT ActuateAsync should succeed");
        AssertEqual(btControlApi.OpenCalls.Count, 2, "BT control/haptic operations open count");
        AssertEqual(btControlApi.OpenCalls[0].FileName, DeviceIpcOptions.DefaultBluetoothDevicePath, "BT reload target path");
        AssertEqual(btControlApi.OpenCalls[0].DesiredAccess, GenericReadWrite, "BT reload desired access");
        AssertEqual(btControlApi.OpenCalls[1].FileName, DeviceIpcOptions.DefaultBluetoothHapticDevicePath, "BT actuate target path");
        AssertEqual(btControlApi.OpenCalls[1].DesiredAccess, GenericReadWrite, "BT actuate desired access");
        AssertEqual(btControlApi.IoctlCodes[0], BluetoothDeviceClient.IOCTL_RELOAD_SETTINGS, "BT reload IOCTL");
        AssertEqual(btControlApi.IoctlCodes[1], BluetoothDeviceClient.IOCTL_PTPFILTER_ACTUATE, "BT actuate IOCTL");

        EndpointTrackingNativeApi btAbsentControlApi = new(
            bytesReturned: 0u,
            outputValue: 0u,
            openErrorResolver: path =>
                string.Equals(path, DeviceIpcOptions.DefaultBluetoothDevicePath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, DeviceIpcOptions.DefaultBluetoothHapticDevicePath, StringComparison.OrdinalIgnoreCase)
                    ? IoctlResult.ErrorFileNotFound
                    : 0);
        BluetoothDeviceClient btAbsentControl = new(options, BluetoothDeviceClient.CreateOverlappedExecutor(btAbsentControlApi));
        Assert((await btAbsentControl.ReloadSettingsAsync()).IsDisconnected, "BT reload with absent control device should be Disconnected");
        Assert((await btAbsentControl.ActuateAsync(0x060617u)).IsDisconnected, "BT actuate with absent haptic and control devices should be Disconnected");
        AssertEqual(btAbsentControlApi.OpenCalls.Count, 3, "Absent BT control/haptic operations must never fall back to battery device");
        AssertEqual(btAbsentControlApi.OpenCalls[0].FileName, DeviceIpcOptions.DefaultBluetoothDevicePath, "Absent BT reload path");
        AssertEqual(btAbsentControlApi.OpenCalls[1].FileName, DeviceIpcOptions.DefaultBluetoothHapticDevicePath, "Absent BT actuate primary haptic path");
        AssertEqual(btAbsentControlApi.OpenCalls[2].FileName, DeviceIpcOptions.DefaultBluetoothDevicePath, "Absent BT actuate fallback control path");

        // 4. USB GetBatteryAsync: prefers read-only battery pipe, falls back to control pipe on older drivers.
        List<string> usbPrimaryPipes = new();
        UsbPipeClient usbBatteryPrimary = new(options, new RecordingUsbPipeConnector(pipeName =>
        {
            usbPrimaryPipes.Add(pipeName);
            return Task.FromResult<Stream>(new StaticResponsePipeStream(new byte[] { UsbPipeClient.StatusOk, 81 }));
        }));
        UsbPipeResult usbPrimaryRes = await usbBatteryPrimary.GetBatteryAsync();
        Assert(usbPrimaryRes.Success && usbPrimaryRes.Payload == 81u, "USB primary battery should succeed with 81");
        AssertEqual(usbPrimaryPipes.Count, 1, "USB primary battery connect count");
        AssertEqual(usbPrimaryPipes[0], DeviceIpcOptions.DefaultBatteryPipeName, "USB primary battery pipe");

        List<string> usbFallbackPipes = new();
        UsbPipeClient usbBatteryFallback = new(options, new RecordingUsbPipeConnector(pipeName =>
        {
            usbFallbackPipes.Add(pipeName);
            if (string.Equals(pipeName, DeviceIpcOptions.DefaultBatteryPipeName, StringComparison.OrdinalIgnoreCase))
                return Task.FromException<Stream>(new FileNotFoundException("Battery pipe absent"));
            return Task.FromResult<Stream>(new StaticResponsePipeStream(new byte[] { UsbPipeClient.StatusOk, 59 }));
        }));
        UsbPipeResult usbFallbackRes = await usbBatteryFallback.GetBatteryAsync();
        Assert(usbFallbackRes.Success && usbFallbackRes.Payload == 59u, "USB fallback battery should succeed with 59");
        AssertEqual(usbFallbackPipes.Count, 2, "USB fallback battery connect count");
        AssertEqual(usbFallbackPipes[0], DeviceIpcOptions.DefaultBatteryPipeName, "USB fallback first pipe");
        AssertEqual(usbFallbackPipes[1], DeviceIpcOptions.DefaultPipeName, "USB fallback second pipe");

        // 5. USB ReloadSettingsAsync and ActuateAsync: control pipe only (present and absent).
        List<string> usbControlPipes = new();
        UsbPipeClient usbControl = new(options, new RecordingUsbPipeConnector(pipeName =>
        {
            usbControlPipes.Add(pipeName);
            return Task.FromResult<Stream>(new StaticResponsePipeStream(new byte[] { UsbPipeClient.StatusOk, 0 }));
        }));
        Assert((await usbControl.ReloadSettingsAsync()).Success, "USB ReloadSettingsAsync should succeed");
        Assert((await usbControl.ActuateAsync(0x08081Eu)).Success, "USB ActuateAsync should succeed");
        AssertEqual(usbControlPipes.Count, 2, "USB control operations connect count");
        AssertEqual(usbControlPipes[0], DeviceIpcOptions.DefaultPipeName, "USB reload pipe");
        AssertEqual(usbControlPipes[1], DeviceIpcOptions.DefaultPipeName, "USB actuate pipe");

        List<string> usbAbsentControlPipes = new();
        UsbPipeClient usbAbsentControl = new(options, new RecordingUsbPipeConnector(pipeName =>
        {
            usbAbsentControlPipes.Add(pipeName);
            if (string.Equals(pipeName, DeviceIpcOptions.DefaultPipeName, StringComparison.OrdinalIgnoreCase))
                return Task.FromException<Stream>(new FileNotFoundException("Control pipe absent"));
            return Task.FromResult<Stream>(new StaticResponsePipeStream(new byte[] { UsbPipeClient.StatusOk, 0 }));
        }));
        Assert((await usbAbsentControl.ReloadSettingsAsync()).IsDisconnected, "USB reload with absent control pipe should be Disconnected");
        Assert((await usbAbsentControl.ActuateAsync(0x08081Eu)).IsDisconnected, "USB actuate with absent control pipe should be Disconnected");
        AssertEqual(usbAbsentControlPipes.Count, 2, "Absent USB control operations must never fall back to battery pipe");
        AssertEqual(usbAbsentControlPipes[0], DeviceIpcOptions.DefaultPipeName, "Absent USB reload pipe");
        AssertEqual(usbAbsentControlPipes[1], DeviceIpcOptions.DefaultPipeName, "Absent USB actuate pipe");
    }

    private sealed class RecordingUsbPipeConnector : IUsbPipeConnector
    {
        private readonly Func<string, Task<Stream>> _connect;

        public RecordingUsbPipeConnector(Func<string, Task<Stream>> connect)
        {
            _connect = connect;
        }

        public Task<Stream> ConnectAsync(string pipeName, TimeSpan connectTimeout, CancellationToken cancellationToken)
        {
            return _connect(pipeName);
        }
    }

    private sealed class StaticResponsePipeStream : Stream
    {
        private readonly byte[] _response;
        private int _offset;

        public StaticResponsePipeStream(byte[] response)
        {
            _response = response;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_offset >= _response.Length)
                return Task.FromResult(0);
            int toCopy = Math.Min(count, _response.Length - _offset);
            Array.Copy(_response, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return Task.FromResult(toCopy);
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class EndpointTrackingNativeApi : BluetoothDeviceClient.INativeOverlappedIoctlApi
    {
        private readonly uint _bytesReturned;
        private readonly uint _outputValue;
        private readonly Func<string, int>? _openErrorResolver;

        public EndpointTrackingNativeApi(uint bytesReturned, uint outputValue, Func<string, int>? openErrorResolver = null)
        {
            _bytesReturned = bytesReturned;
            _outputValue = outputValue;
            _openErrorResolver = openErrorResolver;
        }

        public List<(string FileName, uint DesiredAccess)> OpenCalls { get; } = new();
        public List<uint> IoctlCodes { get; } = new();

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
            int err = _openErrorResolver?.Invoke(lpFileName) ?? 0;
            if (err != 0)
            {
                win32Error = err;
                return new SafeFileHandle(new IntPtr(-1), ownsHandle: false);
            }

            win32Error = 0;
            return new SafeFileHandle(new IntPtr(1), ownsHandle: false);
        }

        public ManualResetEvent CreateWaitEvent() => new(false);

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
            IoctlCodes.Add(dwIoControlCode);
            if (lpOutBuffer != IntPtr.Zero && nOutBufferSize >= sizeof(uint))
                Marshal.WriteInt32(lpOutBuffer, unchecked((int)_outputValue));
            lpBytesReturned = _bytesReturned;
            win32Error = 0;
            return true;
        }

        public bool GetOverlappedResult(SafeFileHandle hFile, IntPtr lpOverlapped, out uint lpNumberOfBytesTransferred, bool bWait, out int win32Error)
        {
            lpNumberOfBytesTransferred = _bytesReturned;
            win32Error = 0;
            return true;
        }

        public bool CancelIoEx(SafeFileHandle hFile, IntPtr lpOverlapped) => true;
    }

    private sealed class TrackingUsbTransport : IUsbDeviceTransport
    {
        private readonly Func<Task<UsbPipeResult>> _actuate;

        public TrackingUsbTransport(Func<Task<UsbPipeResult>> actuate)
        {
            _actuate = actuate;
        }

        public int ActuateCalls { get; private set; }
        public int ReloadCalls { get; private set; }

        public Task<UsbPipeResult> ReloadSettingsAsync(CancellationToken cancellationToken = default)
        {
            ReloadCalls++;
            return Task.FromResult(new UsbPipeResult(true, 0u, string.Empty, DeviceIpcFailureKind.None));
        }

        public Task<UsbPipeResult> GetBatteryAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new UsbPipeResult(false, 0u, "Not used", DeviceIpcFailureKind.Disconnected));
        }

        public Task<UsbPipeResult> ActuateAsync(uint feedbackClick, CancellationToken cancellationToken = default)
        {
            ActuateCalls++;
            return _actuate();
        }
    }

    private sealed class TrackingBluetoothTransport : IBluetoothDeviceTransport
    {
        private readonly Func<Task<IoctlResult>> _actuate;

        public TrackingBluetoothTransport(Func<Task<IoctlResult>> actuate)
        {
            _actuate = actuate;
        }

        public int ActuateCalls { get; private set; }
        public int ReloadCalls { get; private set; }

        public Task<IoctlResult> ReloadSettingsAsync(CancellationToken cancellationToken = default)
        {
            ReloadCalls++;
            return Task.FromResult(new IoctlResult(true, 0u, 0, false));
        }

        public Task<IoctlResult> GetBatteryAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(IoctlResult.CreateDisconnected());
        }

        public Task<IoctlResult> ActuateAsync(uint feedbackClick, CancellationToken cancellationToken = default)
        {
            ActuateCalls++;
            return _actuate();
        }
    }

    private enum OutputLengthMode
    {
        SyncComplete,
        OverlappedComplete,
        CancelDrainComplete
    }

    private sealed class OutputLengthNativeApi : BluetoothDeviceClient.INativeOverlappedIoctlApi
    {
        private readonly OutputLengthMode _mode;
        private readonly uint _bytesReturned;
        private readonly uint _outputValue;
        private ManualResetEvent? _waitEvent;
        private IntPtr _outBuffer;
        private bool _completed;

        public OutputLengthNativeApi(OutputLengthMode mode, uint bytesReturned, uint outputValue)
        {
            _mode = mode;
            _bytesReturned = bytesReturned;
            _outputValue = outputValue;
        }

        private SafeFileHandle _handle = new(new IntPtr(1), ownsHandle: false);

        public SafeFileHandle Handle => _handle;
        public ManualResetEvent? WaitEvent => _waitEvent;
        public int CancelCalls { get; private set; }
        public TaskCompletionSource<bool> IoctlEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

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
            _handle = new SafeFileHandle(new IntPtr(1), ownsHandle: false);
            return _handle;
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
            _outBuffer = lpOutBuffer;

            if (lpOutBuffer != IntPtr.Zero && nOutBufferSize >= sizeof(uint))
                Marshal.WriteInt32(lpOutBuffer, unchecked((int)_outputValue));

            if (_mode == OutputLengthMode.SyncComplete)
            {
                lpBytesReturned = _bytesReturned;
                win32Error = 0;
                return true;
            }

            lpBytesReturned = 0;
            win32Error = 997; // ERROR_IO_PENDING

            if (_mode == OutputLengthMode.OverlappedComplete)
            {
                _completed = true;
                _waitEvent?.Set();
            }

            IoctlEntered.TrySetResult(true);
            return false;
        }

        public bool CancelIoEx(SafeFileHandle hFile, IntPtr lpOverlapped)
        {
            CancelCalls++;

            if (_mode == OutputLengthMode.CancelDrainComplete)
            {
                if (_outBuffer != IntPtr.Zero)
                    Marshal.WriteInt32(_outBuffer, unchecked((int)_outputValue));
                _completed = true;
                _waitEvent?.Set();
            }

            return true;
        }

        public bool GetOverlappedResult(
            SafeFileHandle hFile,
            IntPtr lpOverlapped,
            out uint lpNumberOfBytesTransferred,
            bool bWait,
            out int win32Error)
        {
            if (bWait)
                throw new InvalidOperationException("GetOverlappedResult must never be called with bWait: true.");

            if (_completed)
            {
                lpNumberOfBytesTransferred = _bytesReturned;
                win32Error = 0;
                return true;
            }

            lpNumberOfBytesTransferred = 0;
            win32Error = 996; // ERROR_IO_INCOMPLETE
            return false;
        }
    }

    private sealed class FakeNativeOverlappedApi : BluetoothDeviceClient.INativeOverlappedIoctlApi
    {
        private sealed class PendingIoctl
        {
            public PendingIoctl(ManualResetEvent waitEvent)
            {
                WaitEvent = waitEvent;
            }

            public ManualResetEvent WaitEvent { get; }
            public bool Completed;
            public bool Succeeded;
            public int Win32Error = 996; // ERROR_IO_INCOMPLETE
        }

        private readonly object _gate = new();
        private readonly bool _stallFirstIoctlOnly;
        private readonly List<PendingIoctl> _pending = new();
        private readonly Dictionary<IntPtr, PendingIoctl> _pendingByOverlapped = new();
        private ManualResetEvent? _lastWaitEvent;

        public FakeNativeOverlappedApi(bool stallFirstIoctlOnly)
        {
            _stallFirstIoctlOnly = stallFirstIoctlOnly;
        }

        public List<SafeFileHandle> Handles { get; } = new();
        public List<string> OpenedPaths { get; } = new();
        public List<ManualResetEvent> WaitEvents { get; } = new();
        public List<uint> IoctlStrengths { get; } = new();
        public TaskCompletionSource<bool> FirstIoctlEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int CancelCalls { get; private set; }
        public int BlockingGetOverlappedCalls { get; private set; }
        public int NonBlockingGetOverlappedCalls { get; private set; }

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
            SafeFileHandle handle = new(new IntPtr(1), ownsHandle: false);
            lock (_gate)
            {
                Handles.Add(handle);
                OpenedPaths.Add(lpFileName);
            }

            return handle;
        }

        public ManualResetEvent CreateWaitEvent()
        {
            ManualResetEvent ev = new(false);
            lock (_gate)
            {
                _lastWaitEvent = ev;
                WaitEvents.Add(ev);
            }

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
            lpBytesReturned = 0;
            uint strength = lpInBuffer != IntPtr.Zero ? unchecked((uint)Marshal.ReadInt32(lpInBuffer)) : 0u;

            int callIndex;
            lock (_gate)
            {
                callIndex = IoctlStrengths.Count;
                IoctlStrengths.Add(strength);

                if (callIndex == 0 || !_stallFirstIoctlOnly)
                {
                    PendingIoctl pending = new(_lastWaitEvent!);
                    _pending.Add(pending);
                    _pendingByOverlapped[lpOverlapped] = pending;
                    win32Error = 997; // ERROR_IO_PENDING
                    FirstIoctlEntered.TrySetResult(true);
                    return false;
                }
            }

            win32Error = 0;
            return true;
        }

        public bool CancelIoEx(SafeFileHandle hFile, IntPtr lpOverlapped)
        {
            lock (_gate)
            {
                CancelCalls++;
            }

            // Simulate a cancel request that does NOT immediately complete the IRP.
            return true;
        }

        public bool GetOverlappedResult(
            SafeFileHandle hFile,
            IntPtr lpOverlapped,
            out uint lpNumberOfBytesTransferred,
            bool bWait,
            out int win32Error)
        {
            lpNumberOfBytesTransferred = 0;
            lock (_gate)
            {
                if (bWait)
                    BlockingGetOverlappedCalls++;
                else
                    NonBlockingGetOverlappedCalls++;

                if (_pendingByOverlapped.TryGetValue(lpOverlapped, out PendingIoctl? pending) && pending.Completed)
                {
                    win32Error = pending.Win32Error;
                    return pending.Succeeded;
                }
            }

            win32Error = 996; // ERROR_IO_INCOMPLETE
            return false;
        }

        public void CompletePendingIoctl(int index, bool success, int win32Error)
        {
            PendingIoctl pending;
            lock (_gate)
            {
                pending = _pending[index];
                pending.Completed = true;
                pending.Succeeded = success;
                pending.Win32Error = win32Error;
            }

            pending.WaitEvent.Set();
        }
    }

    [Fact]
    public void VerifyProtocolPayloadsAndErrorClassification()
    {
        // Verify Bluetooth ACTUATE IOCTL code: CTL_CODE(0x22, 0x802, METHOD_BUFFERED=0, FILE_WRITE_ACCESS=2)
        AssertEqual(BluetoothDeviceClient.IOCTL_PTPFILTER_ACTUATE, 0x0022A008u, "IOCTL_PTPFILTER_ACTUATE code");
        AssertEqual(BluetoothDeviceClient.IOCTL_RELOAD_SETTINGS, 0x00222000u, "IOCTL_RELOAD_SETTINGS code");
        AssertEqual(BluetoothDeviceClient.IOCTL_GET_BATTERY, 0x00222004u, "IOCTL_GET_BATTERY code");

        // Verify USB 4-byte little-endian ACTUATE frame [0x02, low, mid, high]
        byte[] light = UsbPipeClient.BuildActuateRequest(0x040415u);
        AssertEqual(light.Length, 4, "USB ACTUATE frame length");
        AssertEqual(light[0], (byte)0x02, "USB ACTUATE command byte");
        AssertEqual(light[1], (byte)0x15, "USB ACTUATE low byte");
        AssertEqual(light[2], (byte)0x04, "USB ACTUATE mid byte");
        AssertEqual(light[3], (byte)0x04, "USB ACTUATE high byte");

        byte[] max = UsbPipeClient.BuildActuateRequest(0xFFFFFFu);
        AssertEqual(max[0], (byte)0x02, "USB ACTUATE max command byte");
        AssertEqual(max[1], (byte)0xFF, "USB ACTUATE max low byte");
        AssertEqual(max[2], (byte)0xFF, "USB ACTUATE max mid byte");
        AssertEqual(max[3], (byte)0xFF, "USB ACTUATE max high byte");

        // Verify Bluetooth Win32 error classification including #11 ERROR_BUSY and missing target
        AssertEqual(
            DeviceIpcClient.ClassifyBluetoothActuationResult(new IoctlResult(false, 0u, IoctlResult.ErrorAccessDenied, true)),
            HapticActuationStatus.AccessDenied,
            "BT ERROR_ACCESS_DENIED");
        AssertEqual(
            DeviceIpcClient.ClassifyBluetoothActuationResult(new IoctlResult(false, 0u, IoctlResult.ErrorBusy, false)),
            HapticActuationStatus.Busy,
            "BT ERROR_BUSY (#11)");
        AssertEqual(
            DeviceIpcClient.ClassifyBluetoothActuationResult(new IoctlResult(false, 0u, IoctlResult.ErrorFileNotFound, true)),
            HapticActuationStatus.NoDevice,
            "BT ERROR_FILE_NOT_FOUND");
        AssertEqual(
            DeviceIpcClient.ClassifyBluetoothActuationResult(new IoctlResult(false, 0u, IoctlResult.ErrorDeviceNotConnected, false)),
            HapticActuationStatus.NoDevice,
            "BT ERROR_DEVICE_NOT_CONNECTED (#11)");
        AssertEqual(
            DeviceIpcClient.ClassifyBluetoothActuationResult(IoctlResult.CreateTimeout()),
            HapticActuationStatus.Failed,
            "BT TimedOut");

        // Verify USB result classification
        AssertEqual(
            DeviceIpcClient.ClassifyUsbActuationResult(new UsbPipeResult(false, 0u, "Denied", DeviceIpcFailureKind.DeviceError, isAccessDenied: true)),
            HapticActuationStatus.AccessDenied,
            "USB AccessDenied");
        AssertEqual(
            DeviceIpcClient.ClassifyUsbActuationResult(new UsbPipeResult(false, 0u, "Missing", DeviceIpcFailureKind.Disconnected)),
            HapticActuationStatus.NoDevice,
            "USB Disconnected");
        AssertEqual(
            DeviceIpcClient.ClassifyUsbActuationResult(new UsbPipeResult(false, 0u, "Timeout", DeviceIpcFailureKind.TimedOut)),
            HapticActuationStatus.Failed,
            "USB TimedOut");
        AssertEqual(
            DeviceIpcClient.ClassifyUsbActuationResult(new UsbPipeResult(false, 0u, "Driver failure", DeviceIpcFailureKind.DeviceError)),
            HapticActuationStatus.Failed,
            "USB DeviceError");

        // Verify transport status combination never masks AccessDenied/Busy/Failed with NoDevice
        AssertEqual(
            DeviceIpcClient.CombineActuationStatuses(HapticActuationStatus.AccessDenied, HapticActuationStatus.NoDevice),
            HapticActuationStatus.AccessDenied,
            "AccessDenied + NoDevice -> AccessDenied");
        AssertEqual(
            DeviceIpcClient.CombineActuationStatuses(HapticActuationStatus.Busy, HapticActuationStatus.NoDevice),
            HapticActuationStatus.Busy,
            "Busy + NoDevice -> Busy");
        AssertEqual(
            DeviceIpcClient.CombineActuationStatuses(HapticActuationStatus.NoDevice, HapticActuationStatus.Failed),
            HapticActuationStatus.Failed,
            "NoDevice + Failed -> Failed");
        AssertEqual(
            DeviceIpcClient.CombineActuationStatuses(HapticActuationStatus.NoDevice, HapticActuationStatus.Succeeded),
            HapticActuationStatus.Succeeded,
            "NoDevice + Succeeded -> Succeeded");
        AssertEqual(
            DeviceIpcClient.CombineActuationStatuses(HapticActuationStatus.NoDevice, HapticActuationStatus.NoDevice),
            HapticActuationStatus.NoDevice,
            "NoDevice + NoDevice -> NoDevice");
    }
}
