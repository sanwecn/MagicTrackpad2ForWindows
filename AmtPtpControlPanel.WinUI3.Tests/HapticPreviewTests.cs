using System;
using System.Collections.Generic;
using System.IO;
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
