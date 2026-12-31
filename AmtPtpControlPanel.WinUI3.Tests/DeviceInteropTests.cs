using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.WinUI3;
using Microsoft.Win32.SafeHandles;

static class DeviceInteropTests
{
    private static readonly Func<string, string, string> Fallback = (_, fallback) => fallback;

    public static int RunAll()
    {
        int passed = 0;

        VerifyLateCompletionAfterBothDeadlinesFreesBuffersAndReleasesEventRef();
        Pass("DeviceInterop.LateCompletionAfterBothDeadlines", ref passed);

        VerifyLateCompletionAfterCancellationAndBothDeadlinesFreesResources();
        Pass("DeviceInterop.LateCompletionAfterCancellation", ref passed);

        VerifySynchronousCancelDrainDoesNotHandOffToOwner();
        Pass("DeviceInterop.SynchronousCancelDrain", ref passed);

        VerifyForceCloseDrainDoesNotHandOffToOwner();
        Pass("DeviceInterop.ForceCloseDrain", ref passed);

        VerifyAlreadySignaledEventAtHandOffStillCleansUp();
        Pass("DeviceInterop.AlreadySignaledAtHandOff", ref passed);

        VerifyBtImmediateShortResponseFailsAndCleansUpResources();
        Pass("DeviceInterop.BtImmediateShortResponse", ref passed);

        VerifyBtOverlappedShortResponseFailsAndCleansUpResources();
        Pass("DeviceInterop.BtOverlappedShortResponse", ref passed);

        VerifyBtValidImmediateAndOverlappedResponsesSucceedAndCleanUpResources();
        Pass("DeviceInterop.BtValidResponsesAndCleanup", ref passed);

        VerifyUsbStalledReadTimesOutAndDisposesStream().GetAwaiter().GetResult();
        Pass("DeviceInterop.UsbStalledReadTimesOut", ref passed);

        VerifyPartialApplyRetryFlow().GetAwaiter().GetResult();
        Pass("DeviceInterop.PartialApplyRetryFlow", ref passed);

        VerifyApplyOutcomeEvaluatorScenarios();
        Pass("ApplyOutcome.EvaluatorScenarios", ref passed);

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

    private static void VerifyLateCompletionAfterBothDeadlinesFreesBuffersAndReleasesEventRef()
    {
        IntPtr pOverlapped = Marshal.AllocHGlobal(64);
        IntPtr pOutBuffer = Marshal.AllocHGlobal(sizeof(uint));
        ManualResetEvent ioEvent = new ManualResetEvent(false);
        bool eventRefAdded = false;
        ioEvent.SafeWaitHandle.DangerousAddRef(ref eventRefAdded);
        Assert(eventRefAdded, "DangerousAddRef must succeed.");

        int cleanupCount = 0;
        using ManualResetEventSlim cleanedUpSignal = new ManualResetEventSlim(false);

        BtDevice.PendingOverlappedOwner owner = new BtDevice.PendingOverlappedOwner(
            ioEvent,
            () =>
            {
                Interlocked.Increment(ref cleanupCount);
                BtDevice.FreeOverlappedResources(pOverlapped, pOutBuffer, ioEvent, eventRefAdded);
                cleanedUpSignal.Set();
            });

        int cancelCalls = 0;
        int drainCompleteCalls = 0;
        int forceCloseCalls = 0;
        int completedCalls = 0;

        DeviceOperationResult result = BtDevice.WaitPendingOverlapped(
            ioEvent,
            ioTimeout: TimeSpan.FromMilliseconds(30),
            CancellationToken.None,
            onCancel: () => cancelCalls++,
            onDrainComplete: () => drainCompleteCalls++,
            onForceClose: () => forceCloseCalls++,
            onCompleted: () =>
            {
                completedCalls++;
                return new DeviceOperationResult(BtDevice.TransportName, DeviceOperationStatus.Succeeded);
            },
            onHandOffToCompletionOwner: () => owner.HandOffForLateCompletion(),
            cancelDrainTimeoutMs: 30,
            forceCloseDrainTimeoutMs: 25);

        AssertEqual(result.Status, DeviceOperationStatus.Failed, "Should return Failed timeout when unsignaled after both deadlines");
        AssertEqual(cancelCalls, 1, "onCancel must be called once");
        AssertEqual(forceCloseCalls, 1, "onForceClose must be called once");
        AssertEqual(drainCompleteCalls, 0, "onDrainComplete must not be called when both deadlines expire");
        AssertEqual(completedCalls, 0, "onCompleted must not be called on timeout");
        Assert(owner.IsHandedOff, "Owner must be handed off for late completion");
        Assert(!owner.IsCleanedUp, "Buffers must NOT be freed before the late completion arrives");
        AssertEqual(Volatile.Read(ref cleanupCount), 0, "Cleanup must not have run yet");
        Assert(!ioEvent.SafeWaitHandle.IsClosed, "Event handle must remain open while IRP is still pending");
        Assert(BtDevice.PendingOverlappedOwner.ActiveOwnerCount >= 1, "Active owner must be tracked while pending");

        // Simulate late driver completion arriving after both the 500 ms drain and 100 ms force-close deadlines.
        ioEvent.Set();

        Assert(
            cleanedUpSignal.Wait(TimeSpan.FromSeconds(2)),
            "Completion owner must free native buffers and release the event reference when late completion arrives");

        AssertEqual(Volatile.Read(ref cleanupCount), 1, "Cleanup must run exactly once");
        Assert(owner.IsCleanedUp, "Owner must report cleaned up");
        Assert(ioEvent.SafeWaitHandle.IsClosed, "Retained event reference must be released and event disposed");
        AssertEqual(BtDevice.PendingOverlappedOwner.ActiveOwnerCount, 0, "No active owners should remain after late completion");
    }

    private static void VerifyLateCompletionAfterCancellationAndBothDeadlinesFreesResources()
    {
        IntPtr pOverlapped = Marshal.AllocHGlobal(64);
        ManualResetEvent ioEvent = new ManualResetEvent(false);
        bool eventRefAdded = false;
        ioEvent.SafeWaitHandle.DangerousAddRef(ref eventRefAdded);

        int cleanupCount = 0;
        using ManualResetEventSlim cleanedUpSignal = new ManualResetEventSlim(false);

        BtDevice.PendingOverlappedOwner owner = new BtDevice.PendingOverlappedOwner(
            ioEvent,
            () =>
            {
                Interlocked.Increment(ref cleanupCount);
                BtDevice.FreeOverlappedResources(pOverlapped, IntPtr.Zero, ioEvent, eventRefAdded);
                cleanedUpSignal.Set();
            });

        using CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        bool threwCanceled = false;
        int cancelCalls = 0;
        int forceCloseCalls = 0;

        try
        {
            BtDevice.WaitPendingOverlapped(
                ioEvent,
                ioTimeout: TimeSpan.FromSeconds(5),
                cts.Token,
                onCancel: () => cancelCalls++,
                onDrainComplete: () => throw new Exception("Should not drain synchronously"),
                onForceClose: () => forceCloseCalls++,
                onCompleted: () => throw new Exception("Should not complete synchronously"),
                onHandOffToCompletionOwner: () => owner.HandOffForLateCompletion(),
                cancelDrainTimeoutMs: 25,
                forceCloseDrainTimeoutMs: 20);
        }
        catch (OperationCanceledException)
        {
            threwCanceled = true;
        }

        Assert(threwCanceled, "Cancellation must throw OperationCanceledException");
        AssertEqual(cancelCalls, 1, "CancelIoEx path must be invoked on cancellation");
        AssertEqual(forceCloseCalls, 1, "Force-close path must be invoked after cancel drain expires");
        Assert(owner.IsHandedOff, "Owner must take over pending cleanup on cancellation after both deadlines");
        Assert(!owner.IsCleanedUp, "Buffers must remain alive until late signal");

        ioEvent.Set();

        Assert(
            cleanedUpSignal.Wait(TimeSpan.FromSeconds(2)),
            "Late completion after cancellation must trigger cleanup");
        AssertEqual(Volatile.Read(ref cleanupCount), 1, "Cleanup must execute exactly once");
        Assert(ioEvent.SafeWaitHandle.IsClosed, "Event handle must be released and closed after late completion");
        AssertEqual(BtDevice.PendingOverlappedOwner.ActiveOwnerCount, 0, "Active owner count must return to 0");
    }

    private static void VerifySynchronousCancelDrainDoesNotHandOffToOwner()
    {
        IntPtr pOverlapped = Marshal.AllocHGlobal(64);
        ManualResetEvent ioEvent = new ManualResetEvent(false);
        bool eventRefAdded = false;
        ioEvent.SafeWaitHandle.DangerousAddRef(ref eventRefAdded);

        int cleanupCount = 0;
        BtDevice.PendingOverlappedOwner owner = new BtDevice.PendingOverlappedOwner(
            ioEvent,
            () =>
            {
                Interlocked.Increment(ref cleanupCount);
                BtDevice.FreeOverlappedResources(pOverlapped, IntPtr.Zero, ioEvent, eventRefAdded);
            });

        int drainCalls = 0;
        int forceCloseCalls = 0;
        int handOffCalls = 0;

        DeviceOperationResult result = BtDevice.WaitPendingOverlapped(
            ioEvent,
            ioTimeout: TimeSpan.FromMilliseconds(20),
            CancellationToken.None,
            onCancel: () => ioEvent.Set(),
            onDrainComplete: () => drainCalls++,
            onForceClose: () => forceCloseCalls++,
            onCompleted: () => throw new Exception("Should not complete before timeout"),
            onHandOffToCompletionOwner: () =>
            {
                handOffCalls++;
                owner.HandOffForLateCompletion();
            },
            cancelDrainTimeoutMs: 200,
            forceCloseDrainTimeoutMs: 50);

        AssertEqual(result.Status, DeviceOperationStatus.Failed, "Timeout result expected after cancel drain");
        AssertEqual(drainCalls, 1, "onDrainComplete must run when cancel signals event");
        AssertEqual(forceCloseCalls, 0, "onForceClose must not run when cancel drain succeeds");
        AssertEqual(handOffCalls, 0, "Should not hand off to late-completion owner when drained synchronously");
        Assert(!owner.IsHandedOff, "Owner must not be marked handed off");

        owner.Dispose();
        AssertEqual(Volatile.Read(ref cleanupCount), 1, "Synchronous Dispose must free resources once");
        Assert(ioEvent.SafeWaitHandle.IsClosed, "Event handle must be closed after Dispose");
        AssertEqual(BtDevice.PendingOverlappedOwner.ActiveOwnerCount, 0, "No active owners should remain");
    }

    private static void VerifyForceCloseDrainDoesNotHandOffToOwner()
    {
        IntPtr pOverlapped = Marshal.AllocHGlobal(64);
        ManualResetEvent ioEvent = new ManualResetEvent(false);
        bool eventRefAdded = false;
        ioEvent.SafeWaitHandle.DangerousAddRef(ref eventRefAdded);

        int cleanupCount = 0;
        BtDevice.PendingOverlappedOwner owner = new BtDevice.PendingOverlappedOwner(
            ioEvent,
            () =>
            {
                Interlocked.Increment(ref cleanupCount);
                BtDevice.FreeOverlappedResources(pOverlapped, IntPtr.Zero, ioEvent, eventRefAdded);
            });

        int drainCalls = 0;
        int forceCloseCalls = 0;
        int handOffCalls = 0;

        DeviceOperationResult result = BtDevice.WaitPendingOverlapped(
            ioEvent,
            ioTimeout: TimeSpan.FromMilliseconds(20),
            CancellationToken.None,
            onCancel: () => { },
            onDrainComplete: () => drainCalls++,
            onForceClose: () =>
            {
                forceCloseCalls++;
                ioEvent.Set();
            },
            onCompleted: () => throw new Exception("Should not complete before timeout"),
            onHandOffToCompletionOwner: () =>
            {
                handOffCalls++;
                owner.HandOffForLateCompletion();
            },
            cancelDrainTimeoutMs: 25,
            forceCloseDrainTimeoutMs: 200);

        AssertEqual(result.Status, DeviceOperationStatus.Failed, "Timeout result expected after force-close drain");
        AssertEqual(forceCloseCalls, 1, "onForceClose must run after cancel drain expires");
        AssertEqual(drainCalls, 1, "onDrainComplete must run when force-close signals event");
        AssertEqual(handOffCalls, 0, "Should not hand off when force-close drain succeeds");

        owner.Dispose();
        AssertEqual(Volatile.Read(ref cleanupCount), 1, "Synchronous Dispose must free resources once");
        AssertEqual(BtDevice.PendingOverlappedOwner.ActiveOwnerCount, 0, "No active owners should remain");
    }

    private static void VerifyAlreadySignaledEventAtHandOffStillCleansUp()
    {
        IntPtr pOverlapped = Marshal.AllocHGlobal(64);
        ManualResetEvent ioEvent = new ManualResetEvent(true);
        bool eventRefAdded = false;
        ioEvent.SafeWaitHandle.DangerousAddRef(ref eventRefAdded);

        int cleanupCount = 0;
        using ManualResetEventSlim cleanedUpSignal = new ManualResetEventSlim(false);

        BtDevice.PendingOverlappedOwner owner = new BtDevice.PendingOverlappedOwner(
            ioEvent,
            () =>
            {
                Interlocked.Increment(ref cleanupCount);
                BtDevice.FreeOverlappedResources(pOverlapped, IntPtr.Zero, ioEvent, eventRefAdded);
                cleanedUpSignal.Set();
            });

        owner.HandOffForLateCompletion();

        Assert(
            cleanedUpSignal.Wait(TimeSpan.FromSeconds(2)),
            "Hand-off of an already-signaled event must still fire cleanup promptly");
        AssertEqual(Volatile.Read(ref cleanupCount), 1, "Cleanup must run exactly once");
        AssertEqual(BtDevice.PendingOverlappedOwner.ActiveOwnerCount, 0, "Active owner count must return to 0");
    }

    private static void VerifyBtImmediateShortResponseFailsAndCleansUpResources()
    {
        uint[] shortLengths = { 0, 1, 2, 3 };
        foreach (uint shortLength in shortLengths)
        {
            SafeFileHandle? openedHandle = null;
            ManualResetEvent? createdEvent = null;
            int freeCount = 0;
            IntPtr freedOverlapped = IntPtr.Zero;
            IntPtr freedOutBuffer = IntPtr.Zero;
            bool freedEventRefAdded = false;
            int cancelCalls = 0;
            int getOverlappedCalls = 0;

            DeviceOperationResult result = BtDevice.ExecuteIoctlCore(
                BtDevice.IOCTL_GET_BATTERY,
                expectData: true,
                ioTimeout: TimeSpan.FromSeconds(1),
                CancellationToken.None,
                openDevice: (out int openError) =>
                {
                    openError = 0;
                    openedHandle = new SafeFileHandle(new IntPtr(1), ownsHandle: false);
                    return openedHandle;
                },
                deviceIoControl: (
                    SafeFileHandle _,
                    uint _,
                    IntPtr pOutBuffer,
                    uint outBufferSize,
                    out uint bytesReturned,
                    IntPtr _,
                    out int lastError) =>
                {
                    AssertEqual(outBufferSize, (uint)sizeof(uint), "Battery IOCTL must allocate sizeof(uint) output buffer");
                    // Write sentinel bytes to confirm short responses never surface garbage battery values.
                    Marshal.WriteInt32(pOutBuffer, unchecked((int)0x55AA0042));
                    bytesReturned = shortLength;
                    lastError = 0;
                    return true;
                },
                cancelIoEx: (_, _) =>
                {
                    cancelCalls++;
                    return true;
                },
                getOverlappedResult: (SafeFileHandle _, IntPtr _, out uint bytesTransferred, bool _, out int lastError) =>
                {
                    getOverlappedCalls++;
                    bytesTransferred = 0;
                    lastError = 0;
                    return true;
                },
                createEvent: () =>
                {
                    createdEvent = new ManualResetEvent(false);
                    return createdEvent;
                },
                freeResources: (pOverlapped, pOutBuffer, ioEvent, eventRefAdded) =>
                {
                    freeCount++;
                    freedOverlapped = pOverlapped;
                    freedOutBuffer = pOutBuffer;
                    freedEventRefAdded = eventRefAdded;
                    BtDevice.FreeOverlappedResources(pOverlapped, pOutBuffer, ioEvent, eventRefAdded);
                });

            AssertEqual(result.Status, DeviceOperationStatus.Failed, $"Immediate {shortLength}-byte response must fail");
            Assert(!result.Value.HasValue, $"Immediate {shortLength}-byte response must not return a battery value");
            Assert(
                result.ErrorMessage != null && result.ErrorMessage.Contains($"{shortLength} bytes"),
                $"Immediate {shortLength}-byte response should report actual byte count");
            AssertEqual(cancelCalls, 0, "Immediate short response must not call CancelIoEx");
            AssertEqual(getOverlappedCalls, 0, "Immediate short response must not call GetOverlappedResult");
            AssertEqual(freeCount, 1, $"Immediate {shortLength}-byte response must free overlapped resources once");
            Assert(freedOverlapped != IntPtr.Zero, "OVERLAPPED buffer must be freed");
            Assert(freedOutBuffer != IntPtr.Zero, "Output buffer must be freed");
            Assert(freedEventRefAdded, "Retained event reference must be released");
            Assert(createdEvent != null && createdEvent.SafeWaitHandle.IsClosed, "Event handle must be closed");
            Assert(openedHandle != null && openedHandle.IsClosed, "Device handle must be disposed");
            AssertEqual(BtDevice.PendingOverlappedOwner.ActiveOwnerCount, 0, "No pending owners should remain");
        }
    }

    private static void VerifyBtOverlappedShortResponseFailsAndCleansUpResources()
    {
        const int errorIoPending = 997;
        uint[] shortLengths = { 0, 1, 2, 3 };

        foreach (uint shortLength in shortLengths)
        {
            SafeFileHandle? openedHandle = null;
            ManualResetEvent? createdEvent = null;
            int freeCount = 0;
            IntPtr freedOverlapped = IntPtr.Zero;
            IntPtr freedOutBuffer = IntPtr.Zero;
            bool freedEventRefAdded = false;
            int cancelCalls = 0;
            int getOverlappedCalls = 0;

            DeviceOperationResult result = BtDevice.ExecuteIoctlCore(
                BtDevice.IOCTL_GET_BATTERY,
                expectData: true,
                ioTimeout: TimeSpan.FromSeconds(1),
                CancellationToken.None,
                openDevice: (out int openError) =>
                {
                    openError = 0;
                    openedHandle = new SafeFileHandle(new IntPtr(1), ownsHandle: false);
                    return openedHandle;
                },
                deviceIoControl: (
                    SafeFileHandle _,
                    uint _,
                    IntPtr pOutBuffer,
                    uint outBufferSize,
                    out uint bytesReturned,
                    IntPtr _,
                    out int lastError) =>
                {
                    AssertEqual(outBufferSize, (uint)sizeof(uint), "Battery IOCTL must allocate sizeof(uint) output buffer");
                    Marshal.WriteInt32(pOutBuffer, unchecked((int)0x55AA0042));
                    bytesReturned = 0;
                    lastError = errorIoPending;
                    createdEvent!.Set();
                    return false;
                },
                cancelIoEx: (_, _) =>
                {
                    cancelCalls++;
                    return true;
                },
                getOverlappedResult: (SafeFileHandle _, IntPtr _, out uint bytesTransferred, bool bWait, out int lastError) =>
                {
                    getOverlappedCalls++;
                    Assert(bWait, "Completed overlapped path must call GetOverlappedResult with bWait=true");
                    bytesTransferred = shortLength;
                    lastError = 0;
                    return true;
                },
                createEvent: () =>
                {
                    createdEvent = new ManualResetEvent(false);
                    return createdEvent;
                },
                freeResources: (pOverlapped, pOutBuffer, ioEvent, eventRefAdded) =>
                {
                    freeCount++;
                    freedOverlapped = pOverlapped;
                    freedOutBuffer = pOutBuffer;
                    freedEventRefAdded = eventRefAdded;
                    BtDevice.FreeOverlappedResources(pOverlapped, pOutBuffer, ioEvent, eventRefAdded);
                });

            AssertEqual(result.Status, DeviceOperationStatus.Failed, $"Overlapped {shortLength}-byte response must fail");
            Assert(!result.Value.HasValue, $"Overlapped {shortLength}-byte response must not return a battery value");
            Assert(
                result.ErrorMessage != null && result.ErrorMessage.Contains($"{shortLength} bytes"),
                $"Overlapped {shortLength}-byte response should report actual byte count");
            AssertEqual(cancelCalls, 0, "Overlapped short response must not call CancelIoEx");
            AssertEqual(getOverlappedCalls, 1, "Overlapped short response must call GetOverlappedResult once");
            AssertEqual(freeCount, 1, $"Overlapped {shortLength}-byte response must free overlapped resources once");
            Assert(freedOverlapped != IntPtr.Zero, "OVERLAPPED buffer must be freed");
            Assert(freedOutBuffer != IntPtr.Zero, "Output buffer must be freed");
            Assert(freedEventRefAdded, "Retained event reference must be released");
            Assert(createdEvent != null && createdEvent.SafeWaitHandle.IsClosed, "Event handle must be closed");
            Assert(openedHandle != null && openedHandle.IsClosed, "Device handle must be disposed");
            AssertEqual(BtDevice.PendingOverlappedOwner.ActiveOwnerCount, 0, "No pending owners should remain");
        }
    }

    private static void VerifyBtValidImmediateAndOverlappedResponsesSucceedAndCleanUpResources()
    {
        const int errorIoPending = 997;

        // 1. Immediate completion with valid 4-byte battery payload.
        {
            SafeFileHandle? openedHandle = null;
            ManualResetEvent? createdEvent = null;
            int freeCount = 0;

            DeviceOperationResult result = BtDevice.ExecuteIoctlCore(
                BtDevice.IOCTL_GET_BATTERY,
                expectData: true,
                ioTimeout: TimeSpan.FromSeconds(1),
                CancellationToken.None,
                openDevice: (out int openError) =>
                {
                    openError = 0;
                    openedHandle = new SafeFileHandle(new IntPtr(1), ownsHandle: false);
                    return openedHandle;
                },
                deviceIoControl: (SafeFileHandle _, uint _, IntPtr pOutBuffer, uint _, out uint bytesReturned, IntPtr _, out int lastError) =>
                {
                    Marshal.WriteInt32(pOutBuffer, 87);
                    bytesReturned = sizeof(uint);
                    lastError = 0;
                    return true;
                },
                cancelIoEx: (_, _) => true,
                getOverlappedResult: (SafeFileHandle _, IntPtr _, out uint bytesTransferred, bool _, out int lastError) =>
                {
                    bytesTransferred = 0;
                    lastError = 0;
                    return true;
                },
                createEvent: () =>
                {
                    createdEvent = new ManualResetEvent(false);
                    return createdEvent;
                },
                freeResources: (pOverlapped, pOutBuffer, ioEvent, eventRefAdded) =>
                {
                    freeCount++;
                    BtDevice.FreeOverlappedResources(pOverlapped, pOutBuffer, ioEvent, eventRefAdded);
                });

            AssertEqual(result.Status, DeviceOperationStatus.Succeeded, "Immediate 4-byte battery response must succeed");
            AssertEqual(result.Value, (uint?)87, "Immediate 4-byte battery value must match payload");
            AssertEqual(freeCount, 1, "Immediate valid response must free resources once");
            Assert(createdEvent != null && createdEvent.SafeWaitHandle.IsClosed, "Event handle must be closed");
            Assert(openedHandle != null && openedHandle.IsClosed, "Device handle must be disposed");
        }

        // 2. Overlapped completion with valid 4-byte battery payload.
        {
            SafeFileHandle? openedHandle = null;
            ManualResetEvent? createdEvent = null;
            int freeCount = 0;

            DeviceOperationResult result = BtDevice.ExecuteIoctlCore(
                BtDevice.IOCTL_GET_BATTERY,
                expectData: true,
                ioTimeout: TimeSpan.FromSeconds(1),
                CancellationToken.None,
                openDevice: (out int openError) =>
                {
                    openError = 0;
                    openedHandle = new SafeFileHandle(new IntPtr(1), ownsHandle: false);
                    return openedHandle;
                },
                deviceIoControl: (SafeFileHandle _, uint _, IntPtr pOutBuffer, uint _, out uint bytesReturned, IntPtr _, out int lastError) =>
                {
                    Marshal.WriteInt32(pOutBuffer, 64);
                    bytesReturned = 0;
                    lastError = errorIoPending;
                    createdEvent!.Set();
                    return false;
                },
                cancelIoEx: (_, _) => true,
                getOverlappedResult: (SafeFileHandle _, IntPtr _, out uint bytesTransferred, bool _, out int lastError) =>
                {
                    bytesTransferred = sizeof(uint);
                    lastError = 0;
                    return true;
                },
                createEvent: () =>
                {
                    createdEvent = new ManualResetEvent(false);
                    return createdEvent;
                },
                freeResources: (pOverlapped, pOutBuffer, ioEvent, eventRefAdded) =>
                {
                    freeCount++;
                    BtDevice.FreeOverlappedResources(pOverlapped, pOutBuffer, ioEvent, eventRefAdded);
                });

            AssertEqual(result.Status, DeviceOperationStatus.Succeeded, "Overlapped 4-byte battery response must succeed");
            AssertEqual(result.Value, (uint?)64, "Overlapped 4-byte battery value must match payload");
            AssertEqual(freeCount, 1, "Overlapped valid response must free resources once");
            Assert(createdEvent != null && createdEvent.SafeWaitHandle.IsClosed, "Event handle must be closed");
            Assert(openedHandle != null && openedHandle.IsClosed, "Device handle must be disposed");
        }

        // 3. No-data IOCTL (expectData: false) with 0 bytes returned must succeed on both paths.
        {
            DeviceOperationResult reloadImmediate = BtDevice.CreateCompletedIoctlResult(
                expectData: false,
                pOutBuffer: IntPtr.Zero,
                bytesReturned: 0);
            AssertEqual(reloadImmediate.Status, DeviceOperationStatus.Succeeded, "No-data IOCTL with 0 bytes must succeed");
            Assert(!reloadImmediate.Value.HasValue, "No-data IOCTL must not return a Value");
        }

        AssertEqual(BtDevice.PendingOverlappedOwner.ActiveOwnerCount, 0, "No pending owners should remain");
    }

    private sealed class StallingReadStream : Stream
    {
        private readonly TaskCompletionSource<int> _stalledRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool WasDisposed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using CancellationTokenRegistration reg = cancellationToken.Register(() => _stalledRead.TrySetCanceled(cancellationToken));
            return await _stalledRead.Task.ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            _stalledRead.TrySetException(new ObjectDisposedException(nameof(StallingReadStream)));
            base.Dispose(disposing);
        }
    }

    private static async Task VerifyUsbStalledReadTimesOutAndDisposesStream()
    {
        StallingReadStream stream = new StallingReadStream();
        DeviceOperationResult result = await UsbDevice.SendOverStreamAsync(
            stream,
            UsbDevice.CmdReloadSettings,
            TimeSpan.FromMilliseconds(40),
            CancellationToken.None);

        AssertEqual(result.Status, DeviceOperationStatus.Failed, "Stalled USB read must fail with timeout");
        Assert(stream.WasDisposed, "Stalled USB stream must be disposed on timeout");
    }

    private static async Task VerifyPartialApplyRetryFlow()
    {
        int btAttempt = 0;
        DeviceIpcCoordinator coordinator = new DeviceIpcCoordinator(
            usbReloadAsync: _ => Task.FromResult(new DeviceOperationResult(UsbDevice.TransportName, DeviceOperationStatus.Succeeded)),
            btReloadAsync: _ =>
            {
                btAttempt++;
                return btAttempt == 1
                    ? Task.FromResult(BtDevice.CreateIoctlFailureResult(5))
                    : Task.FromResult(new DeviceOperationResult(BtDevice.TransportName, DeviceOperationStatus.Succeeded));
            },
            usbBatteryAsync: _ => Task.FromResult(new DeviceOperationResult(UsbDevice.TransportName, DeviceOperationStatus.NotConnected)),
            btBatteryAsync: _ => Task.FromResult(new DeviceOperationResult(BtDevice.TransportName, DeviceOperationStatus.NotConnected)),
            transportTimeout: TimeSpan.FromSeconds(1));

        TransportReloadResults first = await coordinator.ReloadAllAsync();
        ApplyFeedback firstFeedback = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            first.Usb,
            first.Bluetooth,
            allowNonAdminChanged: false,
            Fallback);

        AssertEqual(firstFeedback.Severity, ApplyStatusSeverity.Error, "Partial apply failure must report Error");
        AssertEqual(firstFeedback.RetryAction, ApplyRetryAction.RetryReload, "Partial apply failure must offer RetryReload");
        Assert(firstFeedback.Detail != null && firstFeedback.Detail.Contains("Error: 5"), "Partial apply failure must preserve Win32 error detail");

        TransportReloadResults retry = await coordinator.ReloadAllAsync();
        ApplyFeedback retryFeedback = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            retry.Usb,
            retry.Bluetooth,
            allowNonAdminChanged: false,
            Fallback);

        AssertEqual(retryFeedback.Severity, ApplyStatusSeverity.Success, "Retry after partial apply must report Success");
        AssertEqual(retryFeedback.RetryAction, ApplyRetryAction.None, "Retry success must clear RetryAction");
    }

    private static void VerifyApplyOutcomeEvaluatorScenarios()
    {
        DeviceOperationResult usbOk = new(UsbDevice.TransportName, DeviceOperationStatus.Succeeded);
        DeviceOperationResult btOk = new(BtDevice.TransportName, DeviceOperationStatus.Succeeded);
        DeviceOperationResult usbMissing = new(UsbDevice.TransportName, DeviceOperationStatus.NotConnected);
        DeviceOperationResult btMissing = new(BtDevice.TransportName, DeviceOperationStatus.NotConnected);

        ApplyFeedback regErr = ApplyOutcomeEvaluator.EvaluateRegistrySaveError("Access denied", Fallback);
        AssertEqual(regErr.Severity, ApplyStatusSeverity.Error, "Registry save error severity");
        AssertEqual(regErr.RetryAction, ApplyRetryAction.RetryApply, "Registry save error retry action");
        AssertEqual(regErr.Detail, "Access denied", "Registry save error detail");

        ApplyFeedback btOnly = ApplyOutcomeEvaluator.EvaluateReloadOutcome(usbMissing, btOk, false, Fallback);
        AssertEqual(btOnly.Severity, ApplyStatusSeverity.Success, "BT-only reload severity");
        AssertEqual(btOnly.RetryAction, ApplyRetryAction.None, "BT-only reload retry action");

        ApplyFeedback offline = ApplyOutcomeEvaluator.EvaluateReloadOutcome(usbMissing, btMissing, false, Fallback);
        AssertEqual(offline.Severity, ApplyStatusSeverity.Informational, "Offline reload severity");
        AssertEqual(offline.RetryAction, ApplyRetryAction.RetryReload, "Offline reload retry action");

        ApplyFeedback nonAdminWarn = ApplyOutcomeEvaluator.EvaluateReloadOutcome(usbOk, btMissing, true, Fallback);
        AssertEqual(nonAdminWarn.Severity, ApplyStatusSeverity.Warning, "AllowNonAdminAccess changed severity");
        AssertEqual(nonAdminWarn.RetryAction, ApplyRetryAction.RetryReload, "AllowNonAdminAccess warning retry action");
    }
}
