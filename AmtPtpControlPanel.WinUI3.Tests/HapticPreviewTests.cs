using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.WinUI3;

static class HapticPreviewTests
{
    public static int RunAll()
    {
        int passed = 0;

        VerifyDelayedFakeCoalescing().GetAwaiter().GetResult();
        Pass("HapticPreview.DelayedFakeCoalescing", ref passed);

        VerifyCancellationAndDrainOnClose().GetAwaiter().GetResult();
        Pass("HapticPreview.CancellationAndDrainOnClose", ref passed);

        VerifyRecoveryFromStalledFirstPreviewWithPending().GetAwaiter().GetResult();
        Pass("HapticPreview.RecoveryFromStalledFirstPreviewWithPending", ref passed);

        VerifyRecoveryFromUnresponsiveStalledPreview().GetAwaiter().GetResult();
        Pass("HapticPreview.RecoveryFromUnresponsiveStalledPreview", ref passed);

        VerifyCancelPendingSuppressesStaleStatus().GetAwaiter().GetResult();
        Pass("HapticPreview.CancelPendingSuppressesStaleStatus", ref passed);

        VerifyBtIoctlTimeoutLateCompletionOwnershipTransfer().GetAwaiter().GetResult();
        Pass("HapticPreview.BtIoctlTimeoutLateCompletionOwnershipTransfer", ref passed);

        VerifyCancellationCompletingAfterCallerDeadlineAndNoPreviewAfterDisposal().GetAwaiter().GetResult();
        Pass("HapticPreview.CancellationCompletingAfterCallerDeadlineAndNoPreviewAfterDisposal", ref passed);

        VerifyStalledBtIoctlRecoversWorkerForNextPreview().GetAwaiter().GetResult();
        Pass("HapticPreview.StalledBtIoctlRecoversWorkerForNextPreview", ref passed);

        VerifyBtIoctlRejectsShortOutputOnSyncPath();
        Pass("HapticPreview.BtIoctlRejectsShortOutputOnSyncPath", ref passed);

        VerifyBtIoctlRejectsShortOutputOnOverlappedPath();
        Pass("HapticPreview.BtIoctlRejectsShortOutputOnOverlappedPath", ref passed);

        VerifyBtIoctlRejectsShortOutputOnCancellationDrainPath();
        Pass("HapticPreview.BtIoctlRejectsShortOutputOnCancellationDrainPath", ref passed);

        VerifyProtocolPayloadsAndErrorClassification();
        Pass("HapticPreview.ProtocolPayloadsAndErrorClassification", ref passed);

        return passed;
    }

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

    private static void Pass(string name, ref int passed)
    {
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }

    /// <summary>
    /// Delayed fake demonstrating serialization (maxInFlight == 1) and latest-value coalescing
    /// when rapid slider updates arrive while an actuation is in flight.
    /// </summary>
    private static async Task VerifyDelayedFakeCoalescing()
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
    private static async Task VerifyCancellationAndDrainOnClose()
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
    private static async Task VerifyRecoveryFromStalledFirstPreviewWithPending()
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
    private static async Task VerifyRecoveryFromUnresponsiveStalledPreview()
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

    private static async Task VerifyCancelPendingSuppressesStaleStatus()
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

    /// <summary>
    /// Verifies that when a Bluetooth IOCTL times out and CancelIoEx does not complete
    /// before the caller deadline, BtDevice returns within a bounded time without calling
    /// GetOverlappedResult(..., bWait: true) and transfers ownership of the event, native
    /// buffers, and device handle to the late-completion path until the IRP finally completes.
    /// </summary>
    private static async Task VerifyBtIoctlTimeoutLateCompletionOwnershipTransfer()
    {
        FakeBtIoctlApi fakeApi = new FakeBtIoctlApi(stallFirstIoctlOnly: false);
        OverlappedIoctlResources? transferred = null;
        TaskCompletionSource<OverlappedIoctlResources> lateCompleted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        Stopwatch sw = Stopwatch.StartNew();
        HapticActuationStatus status = BtDevice.ActuateWithStatus(
            0x040415u,
            fakeApi,
            CancellationToken.None,
            ioTimeout: TimeSpan.FromMilliseconds(40),
            cancelDrainTimeout: TimeSpan.FromMilliseconds(20),
            onTransferredToLateCompletion: r => transferred = r,
            onLateCompletionFinished: r => lateCompleted.TrySetResult(r));
        sw.Stop();

        AssertEqual(status, HapticActuationStatus.Failed, "Timed-out stalled IOCTL should report Failed");
        Assert(sw.Elapsed < TimeSpan.FromSeconds(1), $"Caller wait must be bounded, took {sw.ElapsedMilliseconds} ms");
        AssertEqual(fakeApi.CancelCalls, 1, "CancelIoEx should be requested on timeout");
        AssertEqual(fakeApi.BlockingGetOverlappedCalls, 0, "GetOverlappedResult(..., bWait: true) must never be called");
        Assert(transferred != null, "Ownership should transfer to late-completion path");

        // Before late completion signals, native buffers, event, and device handle must remain alive.
        FakeDeviceHandle handle = fakeApi.Handles[0];
        Assert(!transferred!.IsDisposed, "Resources must stay alive while IRP is still pending");
        Assert(transferred.OverlappedPtr != IntPtr.Zero, "OVERLAPPED buffer must not be freed while pending");
        Assert(transferred.InBuffer != IntPtr.Zero, "Input buffer must not be freed while pending");
        Assert(!transferred.WaitEvent.SafeWaitHandle.IsClosed, "Event handle must stay open while pending");
        Assert(!handle.IsDisposed, "Device handle must stay open while pending");

        // Now complete the cancelled IRP after the caller deadline.
        fakeApi.CompletePendingIoctl(0, success: false, win32Error: 995);
        OverlappedIoctlResources completedResources = await lateCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert(ReferenceEquals(completedResources, transferred), "Late completion should dispose transferred resources");
        AssertEqual(fakeApi.BlockingGetOverlappedCalls, 0, "Late completion must also avoid blocking GetOverlappedResult");
        Assert(fakeApi.NonBlockingGetOverlappedCalls >= 1, "Late completion should query GetOverlappedResult(..., bWait: false)");
        Assert(transferred.IsDisposed, "Resources must be disposed after late completion");
        AssertEqual(transferred.OverlappedPtr, IntPtr.Zero, "OVERLAPPED buffer must be freed after late completion");
        AssertEqual(transferred.InBuffer, IntPtr.Zero, "Input buffer must be freed after late completion");
        Assert(transferred.WaitEvent.SafeWaitHandle.IsClosed, "Event handle must be closed after late completion");
        Assert(handle.IsDisposed, "Device handle must be closed after late completion");
    }

    /// <summary>
    /// Verifies that when HapticPreviewController.Dispose() cancels an in-flight Bluetooth IOCTL
    /// whose IRP completes only after the caller deadline and after disposal, Dispose() returns
    /// promptly, ownership transfers to late completion, resources are freed only on late completion,
    /// and no pending or post-disposal preview is ever sent.
    /// </summary>
    private static async Task VerifyCancellationCompletingAfterCallerDeadlineAndNoPreviewAfterDisposal()
    {
        FakeBtIoctlApi fakeApi = new FakeBtIoctlApi(stallFirstIoctlOnly: false);
        OverlappedIoctlResources? transferred = null;
        TaskCompletionSource<OverlappedIoctlResources> lateCompleted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        int callbacks = 0;

        HapticPreviewController controller = new(
            (strength, ct) => Task.Run(
                () => BtDevice.ActuateWithStatus(
                    strength,
                    fakeApi,
                    ct,
                    ioTimeout: TimeSpan.FromSeconds(5),
                    cancelDrainTimeout: TimeSpan.FromMilliseconds(25),
                    onTransferredToLateCompletion: r => transferred = r,
                    onLateCompletionFinished: r => lateCompleted.TrySetResult(r)),
                ct),
            (_, _) => Interlocked.Increment(ref callbacks),
            operationTimeout: TimeSpan.FromSeconds(5),
            disposeDrainTimeout: TimeSpan.FromSeconds(2));

        controller.Enqueue(0x040415u, forMaximumOption: false);
        await fakeApi.FirstIoctlEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Queue a pending preview while the first IOCTL is stalled.
        controller.Enqueue(0x08081Eu, forMaximumOption: false);

        // Dispose while the IOCTL ignores CancelIoEx past the caller cancel-drain deadline.
        Stopwatch sw = Stopwatch.StartNew();
        controller.Dispose();
        sw.Stop();

        Assert(sw.Elapsed < TimeSpan.FromSeconds(1), $"Dispose drain must be bounded even for a stalled IOCTL, took {sw.ElapsedMilliseconds} ms");
        AssertEqual(fakeApi.CancelCalls, 1, "CancelIoEx should be called when disposal cancels the IOCTL");
        AssertEqual(fakeApi.BlockingGetOverlappedCalls, 0, "GetOverlappedResult(..., bWait: true) must never be called");
        AssertEqual(fakeApi.IoctlStrengths.Count, 1, "Pending preview must not be sent during disposal");
        AssertEqual(callbacks, 0, "No UI callback may fire on disposal");

        // Resources must still be owned by the late-completion path until the IRP completes.
        Assert(transferred != null, "Cancelled stalled IOCTL must transfer ownership to late completion");
        FakeDeviceHandle handle = fakeApi.Handles[0];
        Assert(!transferred!.IsDisposed, "Resources must remain alive before late IRP completion");
        Assert(transferred.OverlappedPtr != IntPtr.Zero, "OVERLAPPED buffer must remain allocated before late completion");
        Assert(transferred.InBuffer != IntPtr.Zero, "Input buffer must remain allocated before late completion");
        Assert(!transferred.WaitEvent.SafeWaitHandle.IsClosed, "Event must remain open before late completion");
        Assert(!handle.IsDisposed, "Device handle must remain open before late completion");

        // Complete the cancelled IRP after the caller deadline and after Dispose() has returned.
        fakeApi.CompletePendingIoctl(0, success: false, win32Error: 995);
        await lateCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert(transferred.IsDisposed, "Transferred resources must be disposed upon late completion");
        AssertEqual(transferred.OverlappedPtr, IntPtr.Zero, "OVERLAPPED buffer freed on late completion");
        AssertEqual(transferred.InBuffer, IntPtr.Zero, "Input buffer freed on late completion");
        Assert(transferred.WaitEvent.SafeWaitHandle.IsClosed, "Event closed on late completion");
        Assert(handle.IsDisposed, "Device handle closed on late completion");

        // Confirm no preview is sent either by the late completion or by post-disposal Enqueue calls.
        controller.Enqueue(0x060617u, forMaximumOption: false);
        await controller.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(1));
        AssertEqual(fakeApi.IoctlStrengths.Count, 1, "No preview may be sent after disposal");
        AssertEqual(callbacks, 0, "No callback may fire after disposal");
    }

    /// <summary>
    /// Verifies that a stalled first Bluetooth IOCTL does not wedge the preview worker:
    /// after the bounded caller deadline transfers ownership to late completion, the worker
    /// immediately executes the queued preview while the first IRP is still pending.
    /// </summary>
    private static async Task VerifyStalledBtIoctlRecoversWorkerForNextPreview()
    {
        FakeBtIoctlApi fakeApi = new FakeBtIoctlApi(stallFirstIoctlOnly: true);
        OverlappedIoctlResources? transferred = null;
        TaskCompletionSource<OverlappedIoctlResources> lateCompleted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<HapticActuationStatus> completed = new();

        using HapticPreviewController controller = new(
            (strength, ct) => Task.Run(
                () => BtDevice.ActuateWithStatus(
                    strength,
                    fakeApi,
                    ct,
                    ioTimeout: TimeSpan.FromMilliseconds(40),
                    cancelDrainTimeout: TimeSpan.FromMilliseconds(20),
                    onTransferredToLateCompletion: r => transferred = r,
                    onLateCompletionFinished: r => lateCompleted.TrySetResult(r)),
                ct),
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
        Assert(transferred != null && !transferred.IsDisposed, "First stalled IOCTL resources must stay alive until late completion");

        // Now let the first stalled IRP finish late and verify cleanup.
        fakeApi.CompletePendingIoctl(0, success: false, win32Error: 995);
        await lateCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert(transferred!.IsDisposed, "Late completion should free stalled IOCTL resources");
        Assert(fakeApi.Handles[0].IsDisposed, "First device handle should be disposed on late completion");
        Assert(fakeApi.Handles[1].IsDisposed, "Second synchronous device handle should already be disposed");
    }

    private static void VerifyBtIoctlRejectsShortOutputOnSyncPath()
    {
        foreach (uint shortLen in new uint[] { 0u, 1u, 2u, 3u })
        {
            OutputLengthBtIoctlApi api = new(
                OutputLengthMode.SyncComplete,
                bytesReturned: shortLen,
                outputValue: 0x55AA1234u);

            bool ok = BtDevice.ExecuteIoctl(
                BtDevice.IOCTL_GET_BATTERY,
                input: 0u,
                hasInput: false,
                out uint result,
                expectData: true,
                out int win32Error,
                api: api);

            Assert(!ok, $"Sync completion with {shortLen} bytes must fail when expectData is true");
            AssertEqual(result, 0u, $"Sync short output ({shortLen} bytes) must leave result at 0");
            AssertEqual(win32Error, 13, $"Sync short output ({shortLen} bytes) must report ERROR_INVALID_DATA");
            Assert(api.Handle.IsDisposed, "Device handle must be disposed after sync short output");
        }

        OutputLengthBtIoctlApi fullApi = new(
            OutputLengthMode.SyncComplete,
            bytesReturned: sizeof(uint),
            outputValue: 0x55AA1234u);

        bool fullOk = BtDevice.ExecuteIoctl(
            BtDevice.IOCTL_GET_BATTERY,
            input: 0u,
            hasInput: false,
            out uint fullResult,
            expectData: true,
            out int fullError,
            api: fullApi);

        Assert(fullOk, "Sync completion with 4 bytes must succeed");
        AssertEqual(fullResult, 0x55AA1234u, "Sync full output value");
        AssertEqual(fullError, 0, "Sync full output win32Error");
        Assert(fullApi.Handle.IsDisposed, "Device handle must be disposed after sync success");
    }

    private static void VerifyBtIoctlRejectsShortOutputOnOverlappedPath()
    {
        foreach (uint shortLen in new uint[] { 0u, 2u, 3u })
        {
            OutputLengthBtIoctlApi api = new(
                OutputLengthMode.OverlappedComplete,
                bytesReturned: shortLen,
                outputValue: 0x0000005Au);

            bool ok = BtDevice.ExecuteIoctl(
                BtDevice.IOCTL_GET_BATTERY,
                input: 0u,
                hasInput: false,
                out uint result,
                expectData: true,
                out int win32Error,
                ioTimeout: TimeSpan.FromMilliseconds(200),
                api: api);

            Assert(!ok, $"Overlapped completion with {shortLen} bytes must fail when expectData is true");
            AssertEqual(result, 0u, $"Overlapped short output ({shortLen} bytes) must leave result at 0");
            AssertEqual(win32Error, 13, $"Overlapped short output ({shortLen} bytes) must report ERROR_INVALID_DATA");
            Assert(api.Handle.IsDisposed, "Device handle must be disposed after overlapped short output");
        }

        OutputLengthBtIoctlApi fullApi = new(
            OutputLengthMode.OverlappedComplete,
            bytesReturned: sizeof(uint),
            outputValue: 0x0000005Au);

        bool fullOk = BtDevice.ExecuteIoctl(
            BtDevice.IOCTL_GET_BATTERY,
            input: 0u,
            hasInput: false,
            out uint fullResult,
            expectData: true,
            out int fullError,
            ioTimeout: TimeSpan.FromMilliseconds(200),
            api: fullApi);

        Assert(fullOk, "Overlapped completion with 4 bytes must succeed");
        AssertEqual(fullResult, 0x0000005Au, "Overlapped full output value");
        AssertEqual(fullError, 0, "Overlapped full output win32Error");
        Assert(fullApi.Handle.IsDisposed, "Device handle must be disposed after overlapped success");
    }

    private static void VerifyBtIoctlRejectsShortOutputOnCancellationDrainPath()
    {
        foreach (uint shortLen in new uint[] { 0u, 3u })
        {
            OutputLengthBtIoctlApi api = new(
                OutputLengthMode.CancelDrainComplete,
                bytesReturned: shortLen,
                outputValue: 0x00000042u);

            bool ok = BtDevice.ExecuteIoctl(
                BtDevice.IOCTL_GET_BATTERY,
                input: 0u,
                hasInput: false,
                out uint result,
                expectData: true,
                out int win32Error,
                ioTimeout: TimeSpan.FromMilliseconds(10),
                cancelDrainTimeout: TimeSpan.FromMilliseconds(100),
                api: api);

            AssertEqual(api.CancelCalls, 1, "CancelIoEx must be invoked on timeout before drain");
            Assert(!ok, $"Cancellation drain with {shortLen} bytes must fail when expectData is true");
            AssertEqual(result, 0u, $"Cancellation drain short output ({shortLen} bytes) must leave result at 0");
            AssertEqual(win32Error, 13, $"Cancellation drain short output ({shortLen} bytes) must report ERROR_INVALID_DATA");
            Assert(api.Handle.IsDisposed, "Device handle must be disposed after cancel-drain short output");
        }

        OutputLengthBtIoctlApi fullApi = new(
            OutputLengthMode.CancelDrainComplete,
            bytesReturned: sizeof(uint),
            outputValue: 0x00000042u);

        bool fullOk = BtDevice.ExecuteIoctl(
            BtDevice.IOCTL_GET_BATTERY,
            input: 0u,
            hasInput: false,
            out uint fullResult,
            expectData: true,
            out int fullError,
            ioTimeout: TimeSpan.FromMilliseconds(10),
            cancelDrainTimeout: TimeSpan.FromMilliseconds(100),
            api: fullApi);

        AssertEqual(fullApi.CancelCalls, 1, "CancelIoEx must be invoked on timeout before full drain");
        Assert(fullOk, "Cancellation drain with 4 bytes must succeed");
        AssertEqual(fullResult, 0x00000042u, "Cancellation drain full output value");
        AssertEqual(fullError, 0, "Cancellation drain full output win32Error");
        Assert(fullApi.Handle.IsDisposed, "Device handle must be disposed after cancel-drain success");
    }

    private enum OutputLengthMode
    {
        SyncComplete,
        OverlappedComplete,
        CancelDrainComplete
    }

    private sealed class OutputLengthBtIoctlApi : IBtIoctlApi
    {
        private readonly OutputLengthMode _mode;
        private readonly uint _bytesReturned;
        private readonly uint _outputValue;
        private ManualResetEvent? _waitEvent;
        private IntPtr _outBuffer;
        private bool _completed;

        public OutputLengthBtIoctlApi(OutputLengthMode mode, uint bytesReturned, uint outputValue)
        {
            _mode = mode;
            _bytesReturned = bytesReturned;
            _outputValue = outputValue;
        }

        public FakeDeviceHandle Handle { get; } = new();
        public int CancelCalls { get; private set; }

        public IDisposable? OpenControlDevice(out int win32Error)
        {
            win32Error = 0;
            return Handle;
        }

        public bool DeviceIoControl(
            IDisposable deviceHandle,
            uint ioControlCode,
            IntPtr inBuffer,
            uint inBufferSize,
            IntPtr outBuffer,
            uint outBufferSize,
            out uint bytesReturned,
            IntPtr overlappedPtr,
            ManualResetEvent waitEvent,
            out int win32Error)
        {
            _waitEvent = waitEvent;
            _outBuffer = outBuffer;

            if (outBuffer != IntPtr.Zero && outBufferSize >= sizeof(uint))
                Marshal.WriteInt32(outBuffer, unchecked((int)_outputValue));

            if (_mode == OutputLengthMode.SyncComplete)
            {
                bytesReturned = _bytesReturned;
                win32Error = 0;
                return true;
            }

            bytesReturned = 0;
            win32Error = 997; // ERROR_IO_PENDING

            if (_mode == OutputLengthMode.OverlappedComplete)
            {
                _completed = true;
                waitEvent.Set();
            }

            return false;
        }

        public bool CancelIoEx(IDisposable deviceHandle, IntPtr overlappedPtr, out int win32Error)
        {
            CancelCalls++;
            win32Error = 0;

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
            IDisposable deviceHandle,
            IntPtr overlappedPtr,
            out uint bytesTransferred,
            bool bWait,
            out int win32Error)
        {
            if (bWait)
                throw new InvalidOperationException("GetOverlappedResult must never be called with bWait: true.");

            if (_completed)
            {
                bytesTransferred = _bytesReturned;
                win32Error = 0;
                return true;
            }

            bytesTransferred = 0;
            win32Error = 996; // ERROR_IO_INCOMPLETE
            return false;
        }
    }

    private sealed class FakeDeviceHandle : IDisposable
    {
        private int _disposed;
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
        }
    }

    private sealed class FakeBtIoctlApi : IBtIoctlApi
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

        public FakeBtIoctlApi(bool stallFirstIoctlOnly)
        {
            _stallFirstIoctlOnly = stallFirstIoctlOnly;
        }

        public List<FakeDeviceHandle> Handles { get; } = new();
        public List<uint> IoctlStrengths { get; } = new();
        public TaskCompletionSource<bool> FirstIoctlEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int CancelCalls { get; private set; }
        public int BlockingGetOverlappedCalls { get; private set; }
        public int NonBlockingGetOverlappedCalls { get; private set; }

        public IDisposable? OpenControlDevice(out int win32Error)
        {
            win32Error = 0;
            FakeDeviceHandle handle = new();
            lock (_gate)
            {
                Handles.Add(handle);
            }

            return handle;
        }

        public bool DeviceIoControl(
            IDisposable deviceHandle,
            uint ioControlCode,
            IntPtr inBuffer,
            uint inBufferSize,
            IntPtr outBuffer,
            uint outBufferSize,
            out uint bytesReturned,
            IntPtr overlappedPtr,
            ManualResetEvent waitEvent,
            out int win32Error)
        {
            bytesReturned = 0;
            uint strength = inBuffer != IntPtr.Zero ? unchecked((uint)Marshal.ReadInt32(inBuffer)) : 0u;

            int callIndex;
            lock (_gate)
            {
                callIndex = IoctlStrengths.Count;
                IoctlStrengths.Add(strength);

                if (callIndex == 0 || !_stallFirstIoctlOnly)
                {
                    PendingIoctl pending = new(waitEvent);
                    _pending.Add(pending);
                    _pendingByOverlapped[overlappedPtr] = pending;
                    win32Error = 997; // ERROR_IO_PENDING
                    FirstIoctlEntered.TrySetResult(true);
                    return false;
                }
            }

            win32Error = 0;
            return true;
        }

        public bool CancelIoEx(IDisposable deviceHandle, IntPtr overlappedPtr, out int win32Error)
        {
            lock (_gate)
            {
                CancelCalls++;
            }

            // Simulate a cancel request that does NOT immediately complete the IRP.
            win32Error = 0;
            return true;
        }

        public bool GetOverlappedResult(
            IDisposable deviceHandle,
            IntPtr overlappedPtr,
            out uint bytesTransferred,
            bool bWait,
            out int win32Error)
        {
            bytesTransferred = 0;
            lock (_gate)
            {
                if (bWait)
                    BlockingGetOverlappedCalls++;
                else
                    NonBlockingGetOverlappedCalls++;

                if (_pendingByOverlapped.TryGetValue(overlappedPtr, out PendingIoctl? pending) && pending.Completed)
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

    private static void VerifyProtocolPayloadsAndErrorClassification()
    {
        // Verify Bluetooth ACTUATE IOCTL code: CTL_CODE(0x22, 0x802, METHOD_BUFFERED=0, FILE_WRITE_ACCESS=2)
        AssertEqual(BtDevice.IOCTL_PTPFILTER_ACTUATE, 0x0022A008u, "IOCTL_PTPFILTER_ACTUATE code");
        AssertEqual(BtDevice.IOCTL_RELOAD_SETTINGS, 0x00222000u, "IOCTL_RELOAD_SETTINGS code");
        AssertEqual(BtDevice.IOCTL_GET_BATTERY, 0x00222004u, "IOCTL_GET_BATTERY code");

        // Verify USB 4-byte little-endian ACTUATE frame [0x02, low, mid, high]
        byte[] light = UsbDevice.BuildActuateRequest(0x040415u);
        AssertEqual(light.Length, 4, "USB ACTUATE frame length");
        AssertEqual(light[0], (byte)0x02, "USB ACTUATE command byte");
        AssertEqual(light[1], (byte)0x15, "USB ACTUATE low byte");
        AssertEqual(light[2], (byte)0x04, "USB ACTUATE mid byte");
        AssertEqual(light[3], (byte)0x04, "USB ACTUATE high byte");

        byte[] max = UsbDevice.BuildActuateRequest(0xFFFFFFu);
        AssertEqual(max[0], (byte)0x02, "USB ACTUATE max command byte");
        AssertEqual(max[1], (byte)0xFF, "USB ACTUATE max low byte");
        AssertEqual(max[2], (byte)0xFF, "USB ACTUATE max mid byte");
        AssertEqual(max[3], (byte)0xFF, "USB ACTUATE max high byte");

        // Verify Win32 and pipe error classification
        AssertEqual(BtDevice.ClassifyWin32Error(5), HapticActuationStatus.AccessDenied, "BT ERROR_ACCESS_DENIED");
        AssertEqual(BtDevice.ClassifyWin32Error(2), HapticActuationStatus.NoDevice, "BT ERROR_FILE_NOT_FOUND");
        AssertEqual(BtDevice.ClassifyWin32Error(1167), HapticActuationStatus.NoDevice, "BT ERROR_DEVICE_NOT_CONNECTED");
        AssertEqual(BtDevice.ClassifyWin32Error(1460), HapticActuationStatus.Failed, "BT ERROR_TIMEOUT");

        AssertEqual(UsbDevice.ClassifyPipeException(new UnauthorizedAccessException()), HapticActuationStatus.AccessDenied, "USB UnauthorizedAccessException");
        AssertEqual(UsbDevice.ClassifyPipeException(new TimeoutException()), HapticActuationStatus.NoDevice, "USB TimeoutException");
        AssertEqual(UsbDevice.ClassifyPipeException(new FileNotFoundException()), HapticActuationStatus.NoDevice, "USB FileNotFoundException");
        AssertEqual(UsbDevice.ClassifyPipeException(new IOException("pipe broken")), HapticActuationStatus.Failed, "USB IOException");

        // Verify transport status combination never masks AccessDenied/Failed with NoDevice
        AssertEqual(
            TrackpadHaptics.CombineStatuses(HapticActuationStatus.AccessDenied, HapticActuationStatus.NoDevice),
            HapticActuationStatus.AccessDenied,
            "AccessDenied + NoDevice -> AccessDenied");
        AssertEqual(
            TrackpadHaptics.CombineStatuses(HapticActuationStatus.NoDevice, HapticActuationStatus.Failed),
            HapticActuationStatus.Failed,
            "NoDevice + Failed -> Failed");
        AssertEqual(
            TrackpadHaptics.CombineStatuses(HapticActuationStatus.NoDevice, HapticActuationStatus.Succeeded),
            HapticActuationStatus.Succeeded,
            "NoDevice + Succeeded -> Succeeded");
        AssertEqual(
            TrackpadHaptics.CombineStatuses(HapticActuationStatus.NoDevice, HapticActuationStatus.NoDevice),
            HapticActuationStatus.NoDevice,
            "NoDevice + NoDevice -> NoDevice");
    }
}
