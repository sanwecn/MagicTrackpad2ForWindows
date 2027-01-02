// Recovery.c: Transport recovery timer/work-item state machine, power-epoch
// transitions, and synchronized read-depth / failure-generation tracking.
// All synchronization conforms to the centralized lock-ordering contract in Device.h.

#include <Driver.h>
#include "Recovery.tmh"

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS
PtpFilterRecoveryInitialize(
    _In_ WDFDEVICE Device
)
{
    NTSTATUS status;
    PDEVICE_CONTEXT deviceContext = PtpFilterGetContext(Device);
    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_TIMER_CONFIG timerConfig;
    WDF_WORKITEM_CONFIG workitemConfig;

    PAGED_CODE();

    // Initialize recovery state spin lock
    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ParentObject = Device;
    status = WdfSpinLockCreate(&attributes, &deviceContext->Recovery.RecoveryLock);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfSpinLockCreate failed: %!STATUS!", status);
        return status;
    }

    // Initialize HID recovery timer
    WDF_TIMER_CONFIG_INIT(&timerConfig, PtpFilterRecoveryTimerCallback);
    timerConfig.AutomaticSerialization = TRUE;
    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ParentObject = Device;
    attributes.ExecutionLevel = WdfExecutionLevelPassive;
    status = WdfTimerCreate(&timerConfig, &attributes, &deviceContext->Recovery.HidTransportRecoveryTimer);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfTimerCreate failed: %!STATUS!", status);
        return status;
    }

    // Initialize HID recovery workitem
    WDF_WORKITEM_CONFIG_INIT(&workitemConfig, PtpFilterWorkItemCallback);
    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ParentObject = Device;
    status = WdfWorkItemCreate(&workitemConfig, &attributes, &deviceContext->Recovery.HidTransportRecoveryWorkItem);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfWorkItemCreate failed: %!STATUS!", status);
        return status;
    }

    InterlockedExchange(&deviceContext->Recovery.PowerEpoch, 0);
    InterlockedExchange(&deviceContext->Recovery.DeviceConfigured, FALSE);
    InterlockedExchange(&deviceContext->Recovery.ConsecutiveEmptyReads, 0);
    deviceContext->Recovery.ActiveEpochTransportReads = 0;

    return STATUS_SUCCESS;
}

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID
PtpFilterRecoveryResetForPrepareHardware(
    _In_ PDEVICE_CONTEXT DeviceContext
)
{
    PAGED_CODE();

    WdfSpinLockAcquire(DeviceContext->Recovery.RecoveryLock);
    if ((DeviceContext->Recovery.PowerEpoch & 1) != 0) {
        InterlockedIncrement(&DeviceContext->Recovery.PowerEpoch);
        DeviceContext->Recovery.ActiveEpochTransportReads = 0;
    }
    InterlockedExchange(&DeviceContext->Recovery.DeviceConfigured, FALSE);
    InterlockedExchange(&DeviceContext->Recovery.ConsecutiveEmptyReads, 0);
    DeviceContext->Recovery.RecoveryDragResetGeneration = DeviceContext->Recovery.TransportFailureGeneration;
    PtpFilterAdvanceHapticGeneration(DeviceContext);
    WdfSpinLockRelease(DeviceContext->Recovery.RecoveryLock);
}

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID
PtpFilterStartTransportRecovery(
    _In_ PDEVICE_CONTEXT DeviceContext
)
{
    PAGED_CODE();

    // Reopen three-finger drag timer operations before activating PowerEpoch.
    // Must run outside RecoveryLock per the centralized lock-ordering contract in Device.h.
    PtpFilterReopenThreeFingerDragTimer(DeviceContext);

    WdfSpinLockAcquire(DeviceContext->Recovery.RecoveryLock);
    if ((InterlockedCompareExchange(&DeviceContext->Recovery.PowerEpoch, 0, 0) & 1) == 0) {
        InterlockedIncrement(&DeviceContext->Recovery.PowerEpoch);
        DeviceContext->Recovery.ActiveEpochTransportReads = 0;
    }
    PtpFilterAdvanceHapticGeneration(DeviceContext);
    InterlockedExchange(&DeviceContext->Recovery.ConsecutiveEmptyReads, 0);
    DeviceContext->Recovery.RecoveryDragResetGeneration = DeviceContext->Recovery.TransportFailureGeneration;
    InterlockedExchange(&DeviceContext->Recovery.DeviceConfigured, TRUE);
    if (DeviceContext->Recovery.HidTransportRecoveryTimer != NULL) {
        WdfTimerStart(DeviceContext->Recovery.HidTransportRecoveryTimer, WDF_REL_TIMEOUT_IN_SEC(1));
    }
    WdfSpinLockRelease(DeviceContext->Recovery.RecoveryLock);
}

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID
PtpFilterStopTransportRecovery(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ BOOLEAN WaitForCallbacks
)
{
    PAGED_CODE();

    // Atomically advance PowerEpoch from odd (active) to even (inactive), clear
    // DeviceConfigured, and cancel any pending recovery timer while holding RecoveryLock.
    // Any stale completion, timer, or work-item submitter acquiring RecoveryLock
    // afterwards sees the updated epoch and will neither touch DeviceConfigured nor
    // arm/stop the timer or enqueue the work item.
    WdfSpinLockAcquire(DeviceContext->Recovery.RecoveryLock);
    if ((InterlockedCompareExchange(&DeviceContext->Recovery.PowerEpoch, 0, 0) & 1) != 0) {
        InterlockedIncrement(&DeviceContext->Recovery.PowerEpoch);
        DeviceContext->Recovery.ActiveEpochTransportReads = 0;
    }
    InterlockedExchange(&DeviceContext->Recovery.DeviceConfigured, FALSE);
    InterlockedExchange(&DeviceContext->Recovery.ConsecutiveEmptyReads, 0);
    DeviceContext->Recovery.RecoveryDragResetGeneration = DeviceContext->Recovery.TransportFailureGeneration;
    PtpFilterAdvanceHapticGeneration(DeviceContext);
    if (DeviceContext->Recovery.HidTransportRecoveryTimer != NULL) {
        WdfTimerStop(DeviceContext->Recovery.HidTransportRecoveryTimer, FALSE);
    }
    WdfSpinLockRelease(DeviceContext->Recovery.RecoveryLock);

    // Blocking waits must run at PASSIVE_LEVEL outside RecoveryLock (see Device.h).
    if (WaitForCallbacks && DeviceContext->Recovery.HidTransportRecoveryTimer != NULL) {
        WdfTimerStop(DeviceContext->Recovery.HidTransportRecoveryTimer, TRUE);
    }

    if (DeviceContext->Recovery.HidTransportRecoveryWorkItem != NULL) {
        WdfWorkItemFlush(DeviceContext->Recovery.HidTransportRecoveryWorkItem);
    }
}

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
PtpFilterArmRecoveryTimerForEpoch(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG ExpectedEpoch,
    _In_ LONGLONG Timeout
)
{
    if ((ExpectedEpoch & 1) == 0) {
        return;
    }

    WdfSpinLockAcquire(DeviceContext->Recovery.RecoveryLock);
    if (InterlockedCompareExchange(&DeviceContext->Recovery.PowerEpoch, 0, 0) == ExpectedEpoch) {
        WdfTimerStart(DeviceContext->Recovery.HidTransportRecoveryTimer, Timeout);
    }
    WdfSpinLockRelease(DeviceContext->Recovery.RecoveryLock);
}

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
PtpFilterScheduleTransportRecovery(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG ExpectedEpoch,
    _In_ LONG ExpectedGeneration
)
{
    BOOLEAN shouldResetDrag = FALSE;

    if ((ExpectedEpoch & 1) == 0) {
        return;
    }

    WdfSpinLockAcquire(DeviceContext->Recovery.RecoveryLock);
    if (InterlockedCompareExchange(&DeviceContext->Recovery.PowerEpoch, 0, 0) == ExpectedEpoch &&
        InterlockedCompareExchange(&DeviceContext->Recovery.TransportFailureGeneration, 0, 0) == ExpectedGeneration &&
        InterlockedCompareExchange(&DeviceContext->Recovery.DeviceConfigured, 0, 0) != FALSE) {
        InterlockedExchange(&DeviceContext->Recovery.DeviceConfigured, FALSE);
        InterlockedIncrement(&DeviceContext->Recovery.TransportFailureGeneration);
        DeviceContext->Recovery.ActiveEpochTransportReads = 0;
        PtpFilterAdvanceHapticGeneration(DeviceContext);
        WdfTimerStart(DeviceContext->Recovery.HidTransportRecoveryTimer, WDF_REL_TIMEOUT_IN_SEC(3));
        shouldResetDrag = TRUE;
    }
    WdfSpinLockRelease(DeviceContext->Recovery.RecoveryLock);

    if (shouldResetDrag) {
        // Release any active three-finger drag immediately so the left button
        // never sticks down during a Bluetooth transport outage.
        PtpFilterResetThreeFingerDrag(DeviceContext->Device);
    }
}

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
PtpFilterHandleSpuriousTransportRead(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG ExpectedEpoch,
    _In_ LONG ExpectedGeneration
)
{
    LONG consecutive = 0;
    BOOLEAN backedOff = FALSE;

    if ((ExpectedEpoch & 1) == 0) {
        return;
    }

    WdfSpinLockAcquire(DeviceContext->Recovery.RecoveryLock);
    if (InterlockedCompareExchange(&DeviceContext->Recovery.PowerEpoch, 0, 0) == ExpectedEpoch &&
        InterlockedCompareExchange(&DeviceContext->Recovery.TransportFailureGeneration, 0, 0) == ExpectedGeneration &&
        InterlockedCompareExchange(&DeviceContext->Recovery.DeviceConfigured, 0, 0) != FALSE) {
        consecutive = InterlockedIncrement(&DeviceContext->Recovery.ConsecutiveEmptyReads);
        if (consecutive < PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD) {
            WdfWorkItemEnqueue(DeviceContext->Recovery.HidTransportRecoveryWorkItem);
        }
        else {
            InterlockedExchange(&DeviceContext->Recovery.DeviceConfigured, FALSE);
            InterlockedIncrement(&DeviceContext->Recovery.TransportFailureGeneration);
            DeviceContext->Recovery.ActiveEpochTransportReads = 0;
            PtpFilterAdvanceHapticGeneration(DeviceContext);
            WdfTimerStart(DeviceContext->Recovery.HidTransportRecoveryTimer, WDF_REL_TIMEOUT_IN_SEC(3));
            backedOff = TRUE;
        }
    }
    WdfSpinLockRelease(DeviceContext->Recovery.RecoveryLock);

    if (backedOff) {
        TraceEvents(TRACE_LEVEL_WARNING, TRACE_INPUT,
            "%!FUNC! %ld consecutive empty or unhandled transport reads; backing off to recovery timer",
            consecutive);
        // Release any active three-finger drag outside RecoveryLock when entering backoff
        // so the synthetic left button never sticks down while transport reads are paused.
        PtpFilterResetThreeFingerDrag(DeviceContext->Device);
    }
}

_IRQL_requires_max_(DISPATCH_LEVEL)
LONG
PtpFilterRecoveryGetPowerEpoch(
    _In_ PDEVICE_CONTEXT DeviceContext
)
{
    return InterlockedCompareExchange(&DeviceContext->Recovery.PowerEpoch, 0, 0);
}

_IRQL_requires_max_(DISPATCH_LEVEL)
BOOLEAN
PtpFilterRecoveryIsEpochActive(
    _In_ PDEVICE_CONTEXT DeviceContext
)
{
    return (InterlockedCompareExchange(&DeviceContext->Recovery.PowerEpoch, 0, 0) & 1) != 0;
}

_IRQL_requires_max_(DISPATCH_LEVEL)
BOOLEAN
PtpFilterRecoveryIsFrameCurrent(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG ExpectedEpoch,
    _In_ LONG ExpectedGeneration
)
{
    return (InterlockedCompareExchange(&DeviceContext->Recovery.PowerEpoch, 0, 0) == ExpectedEpoch &&
            InterlockedCompareExchange(&DeviceContext->Recovery.TransportFailureGeneration, 0, 0) == ExpectedGeneration);
}

_IRQL_requires_max_(DISPATCH_LEVEL)
BOOLEAN
PtpFilterRecoveryIsActiveAndConfigured(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _Out_opt_ PLONG PowerEpoch,
    _Out_opt_ PLONG TransportFailureGeneration
)
{
    LONG epoch = InterlockedCompareExchange(&DeviceContext->Recovery.PowerEpoch, 0, 0);
    LONG generation = InterlockedCompareExchange(&DeviceContext->Recovery.TransportFailureGeneration, 0, 0);

    if (PowerEpoch != NULL) {
        *PowerEpoch = epoch;
    }
    if (TransportFailureGeneration != NULL) {
        *TransportFailureGeneration = generation;
    }

    return ((epoch & 1) != 0 &&
            InterlockedCompareExchange(&DeviceContext->Recovery.DeviceConfigured, 0, 0) != FALSE);
}

_IRQL_requires_max_(DISPATCH_LEVEL)
BOOLEAN
PtpFilterRecoveryIsEpochActiveAndConfigured(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG ExpectedEpoch
)
{
    return (InterlockedCompareExchange(&DeviceContext->Recovery.PowerEpoch, 0, 0) == ExpectedEpoch &&
            InterlockedCompareExchange(&DeviceContext->Recovery.DeviceConfigured, 0, 0) != FALSE);
}

_IRQL_requires_max_(DISPATCH_LEVEL)
BOOLEAN
PtpFilterRecoveryQueryReadDepth(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG ExpectedEpoch,
    _Out_ PLONG ActiveEpochReads,
    _Out_ PLONG OutstandingReads
)
{
    WdfSpinLockAcquire(DeviceContext->Recovery.RecoveryLock);
    if (InterlockedCompareExchange(&DeviceContext->Recovery.PowerEpoch, 0, 0) != ExpectedEpoch ||
        InterlockedCompareExchange(&DeviceContext->Recovery.DeviceConfigured, 0, 0) == FALSE) {
        WdfSpinLockRelease(DeviceContext->Recovery.RecoveryLock);
        *ActiveEpochReads = 0;
        *OutstandingReads = 0;
        return FALSE;
    }
    *ActiveEpochReads = DeviceContext->Recovery.ActiveEpochTransportReads;
    WdfSpinLockRelease(DeviceContext->Recovery.RecoveryLock);

    *OutstandingReads = InterlockedCompareExchange(&DeviceContext->Recovery.OutstandingTransportReads, 0, 0);
    return TRUE;
}

_IRQL_requires_max_(DISPATCH_LEVEL)
BOOLEAN
PtpFilterRecoveryTryBeginTransportRead(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG ExpectedEpoch,
    _Out_ PLONG OutTransportGeneration,
    _In_opt_ PHID_READ_REQUEST_SLOT PoolSlot
)
{
    LONG transportGeneration;

    // Re-check epoch and configured state atomically under RecoveryLock before
    // committing to send, so ActiveEpochTransportReads is only incremented for
    // requests belonging to the current active epoch.
    WdfSpinLockAcquire(DeviceContext->Recovery.RecoveryLock);
    if (InterlockedCompareExchange(&DeviceContext->Recovery.PowerEpoch, 0, 0) != ExpectedEpoch ||
        InterlockedCompareExchange(&DeviceContext->Recovery.DeviceConfigured, 0, 0) == FALSE) {
        WdfSpinLockRelease(DeviceContext->Recovery.RecoveryLock);
        *OutTransportGeneration = 0;
        return FALSE;
    }

    // Grant completion-callback ownership before WdfRequestSend while retaining
    // sender ownership until WdfRequestSend has fully unwound.
    transportGeneration = InterlockedCompareExchange(&DeviceContext->Recovery.TransportFailureGeneration, 0, 0);
    *OutTransportGeneration = transportGeneration;
    if (PoolSlot != NULL) {
        InterlockedExchange(&PoolSlot->OwnerMask, HID_READ_SLOT_SENDER_OWNED | HID_READ_SLOT_COMPLETION_OWNED);
    }

    // Count before sending: the completion routine, which decrements, can run before
    // WdfRequestSend returns.
    InterlockedIncrement(&DeviceContext->Recovery.OutstandingTransportReads);
    DeviceContext->Recovery.ActiveEpochTransportReads++;
    WdfSpinLockRelease(DeviceContext->Recovery.RecoveryLock);

    return TRUE;
}

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
PtpFilterRecoveryAbortTransportRead(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG PowerEpoch,
    _In_ LONG TransportFailureGeneration
)
{
    // Not sent, so the completion routine will not run for this request.
    InterlockedDecrement(&DeviceContext->Recovery.OutstandingTransportReads);
    WdfSpinLockAcquire(DeviceContext->Recovery.RecoveryLock);
    if (InterlockedCompareExchange(&DeviceContext->Recovery.PowerEpoch, 0, 0) == PowerEpoch &&
        InterlockedCompareExchange(&DeviceContext->Recovery.TransportFailureGeneration, 0, 0) == TransportFailureGeneration &&
        DeviceContext->Recovery.ActiveEpochTransportReads > 0) {
        DeviceContext->Recovery.ActiveEpochTransportReads--;
    }
    WdfSpinLockRelease(DeviceContext->Recovery.RecoveryLock);
}

_IRQL_requires_max_(DISPATCH_LEVEL)
BOOLEAN
PtpFilterRecoveryCompleteTransportRead(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG RequestEpoch,
    _In_ LONG RequestGeneration,
    _Out_opt_ PLONG CurrentEpoch,
    _Out_opt_ PLONG CurrentGeneration
)
{
    LONG currentEpoch;
    LONG currentGeneration;
    BOOLEAN isStale;

    // This read is no longer in flight. Decrement first so a replenish triggered from
    // this routine (recovery work item) sees the right count.
    InterlockedDecrement(&DeviceContext->Recovery.OutstandingTransportReads);

    // Update active-epoch read depth and check whether this completion is stale.
    // If a prior-epoch or pre-outage read drains while the device is active and configured,
    // enqueue the recovery work item to replenish asynchronously without recursing inline.
    WdfSpinLockAcquire(DeviceContext->Recovery.RecoveryLock);
    currentEpoch = InterlockedCompareExchange(&DeviceContext->Recovery.PowerEpoch, 0, 0);
    currentGeneration = InterlockedCompareExchange(&DeviceContext->Recovery.TransportFailureGeneration, 0, 0);
    isStale = ((currentEpoch & 1) == 0 ||
        currentEpoch != RequestEpoch ||
        currentGeneration != RequestGeneration);
    if (!isStale) {
        if (DeviceContext->Recovery.ActiveEpochTransportReads > 0) {
            DeviceContext->Recovery.ActiveEpochTransportReads--;
        }
    }
    else if ((currentEpoch & 1) != 0 &&
        InterlockedCompareExchange(&DeviceContext->Recovery.DeviceConfigured, 0, 0) != FALSE &&
        DeviceContext->Recovery.HidTransportRecoveryWorkItem != NULL) {
        WdfWorkItemEnqueue(DeviceContext->Recovery.HidTransportRecoveryWorkItem);
    }
    WdfSpinLockRelease(DeviceContext->Recovery.RecoveryLock);

    if (CurrentEpoch != NULL) {
        *CurrentEpoch = currentEpoch;
    }
    if (CurrentGeneration != NULL) {
        *CurrentGeneration = currentGeneration;
    }

    return isStale;
}

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
PtpFilterRecoveryResetEmptyReads(
    _In_ PDEVICE_CONTEXT DeviceContext
)
{
    InterlockedExchange(&DeviceContext->Recovery.ConsecutiveEmptyReads, 0);
}

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
PtpFilterRecoveryEnqueueReplenishIfActive(
    _In_ PDEVICE_CONTEXT DeviceContext
)
{
    WdfSpinLockAcquire(DeviceContext->Recovery.RecoveryLock);
    if ((DeviceContext->Recovery.PowerEpoch & 1) != 0 &&
        DeviceContext->Recovery.DeviceConfigured != FALSE &&
        DeviceContext->Recovery.HidTransportRecoveryWorkItem != NULL) {
        WdfWorkItemEnqueue(DeviceContext->Recovery.HidTransportRecoveryWorkItem);
    }
    WdfSpinLockRelease(DeviceContext->Recovery.RecoveryLock);
}

VOID
PtpFilterRecoveryTimerCallback(
    WDFTIMER Timer
)
{
    WDFDEVICE device;
    PDEVICE_CONTEXT deviceContext;
    NTSTATUS status;
    LONG epoch;
    LONG currentEpoch;
    BOOLEAN shouldReplenish = FALSE;

    device = WdfTimerGetParentObject(Timer);
    deviceContext = PtpFilterGetContext(device);

    if (!deviceContext->IsHidIoDetourCompleted) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! HID detour not completed, not configuring");
        return;
    }

    // A passive-level timer callback runs on a system work item, so a timer re-armed by input
    // while this callback waits on the pad starts a second callback. Check active epoch and
    // claim ConfigurationInProgress atomically under RecoveryLock.
    WdfSpinLockAcquire(deviceContext->Recovery.RecoveryLock);
    epoch = deviceContext->Recovery.PowerEpoch;
    if ((epoch & 1) == 0) {
        WdfSpinLockRelease(deviceContext->Recovery.RecoveryLock);
        TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Device not in active power epoch (%ld), skipping recovery", epoch);
        return;
    }
    if (deviceContext->Recovery.ConfigurationInProgress != 0) {
        WdfSpinLockRelease(deviceContext->Recovery.RecoveryLock);
        TraceEvents(TRACE_LEVEL_WARNING, TRACE_DEVICE, "%!FUNC! Configuration already in progress");
        return;
    }
    InterlockedExchange(&deviceContext->Recovery.ConfigurationInProgress, 1);
    WdfSpinLockRelease(deviceContext->Recovery.RecoveryLock);

    // Configure here, off the PnP and power paths: a pad that is slow to acknowledge, or
    // never does, then holds up only this callback.
    status = PtpFilterConfigureMultiTouch(device);

    // Only publish DeviceConfigured or schedule a retry if we are still in the same
    // active power epoch. A suspend/D0 exit or removal invalidates this callback.
    WdfSpinLockAcquire(deviceContext->Recovery.RecoveryLock);
    currentEpoch = deviceContext->Recovery.PowerEpoch;
    if (currentEpoch != epoch) {
        InterlockedExchange(&deviceContext->Recovery.ConfigurationInProgress, 0);
        // If the device already resumed into a newer active epoch while we held
        // ConfigurationInProgress, ensure the new epoch still gets configured.
        if ((currentEpoch & 1) != 0) {
            WdfTimerStart(deviceContext->Recovery.HidTransportRecoveryTimer, WDF_REL_TIMEOUT_IN_SEC(1));
        }
        WdfSpinLockRelease(deviceContext->Recovery.RecoveryLock);
        TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Power epoch changed during configuration (%ld -> %ld), discarding result",
            epoch, currentEpoch);
        return;
    }

    if (NT_SUCCESS(status)) {
        if (deviceContext->Recovery.DeviceConfigured == FALSE &&
            deviceContext->Recovery.TransportFailureGeneration != deviceContext->Recovery.RecoveryDragResetGeneration) {
            LONG failedGeneration = deviceContext->Recovery.TransportFailureGeneration;

            // Keep ConfigurationInProgress set and DeviceConfigured FALSE while
            // resetting three-finger drag outside RecoveryLock so stale drag state
            // from the failed transport generation is cleared before publishing the
            // device as ready for new post-recovery input.
            WdfSpinLockRelease(deviceContext->Recovery.RecoveryLock);
            PtpFilterResetThreeFingerDrag(device);

            WdfSpinLockAcquire(deviceContext->Recovery.RecoveryLock);
            currentEpoch = deviceContext->Recovery.PowerEpoch;
            if (currentEpoch != epoch) {
                InterlockedExchange(&deviceContext->Recovery.ConfigurationInProgress, 0);
                if ((currentEpoch & 1) != 0) {
                    WdfTimerStart(deviceContext->Recovery.HidTransportRecoveryTimer, WDF_REL_TIMEOUT_IN_SEC(1));
                }
                WdfSpinLockRelease(deviceContext->Recovery.RecoveryLock);
                TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Power epoch changed during drag reset (%ld -> %ld), discarding result",
                    epoch, currentEpoch);
                return;
            }

            if (deviceContext->Recovery.TransportFailureGeneration == failedGeneration) {
                deviceContext->Recovery.RecoveryDragResetGeneration = failedGeneration;
                InterlockedExchange(&deviceContext->Recovery.ConfigurationInProgress, 0);
                PtpFilterAdvanceHapticGeneration(deviceContext);
                InterlockedExchange(&deviceContext->Recovery.ConsecutiveEmptyReads, 0);
                InterlockedExchange(&deviceContext->Recovery.DeviceConfigured, TRUE);
                shouldReplenish = TRUE;
            }
            else {
                // Another transport failure occurred while resetting; leave
                // DeviceConfigured FALSE and let the newly armed timer retry.
                InterlockedExchange(&deviceContext->Recovery.ConfigurationInProgress, 0);
            }
        }
        else {
            InterlockedExchange(&deviceContext->Recovery.ConfigurationInProgress, 0);
            PtpFilterAdvanceHapticGeneration(deviceContext);
            InterlockedExchange(&deviceContext->Recovery.ConsecutiveEmptyReads, 0);
            InterlockedExchange(&deviceContext->Recovery.DeviceConfigured, TRUE);
            shouldReplenish = TRUE;
        }
    }
    else {
        InterlockedExchange(&deviceContext->Recovery.ConfigurationInProgress, 0);
        // Retry after 2 seconds while still in the same active power epoch.
        WdfTimerStart(deviceContext->Recovery.HidTransportRecoveryTimer, WDF_REL_TIMEOUT_IN_SEC(2));
    }
    WdfSpinLockRelease(deviceContext->Recovery.RecoveryLock);

    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! PtpFilterConfigureMultiTouch failed, Status = %!STATUS!", status);
    }

    if (shouldReplenish) {
        // Bring the transport reads back up to one per queued HID read (a no-op while not configured).
        PtpFilterInputReplenishTransportRequests(device);

        // Defer Bluetooth haptic writes until after multitouch input is flowing again,
        // gated on the same active power epoch under RecoveryLock.
        if (deviceContext->VendorID == HID_VID_APPLE_BT &&
            deviceContext->Haptic.HapticFeedbackWorkItem != NULL) {
            WdfSpinLockAcquire(deviceContext->Recovery.RecoveryLock);
            if (deviceContext->Recovery.PowerEpoch == epoch &&
                deviceContext->Recovery.DeviceConfigured != FALSE &&
                InterlockedCompareExchange(&deviceContext->Haptic.HapticFeedbackInProgress, 1, 0) == 0) {
                WdfWorkItemEnqueue(deviceContext->Haptic.HapticFeedbackWorkItem);
            }
            WdfSpinLockRelease(deviceContext->Recovery.RecoveryLock);
        }
    }
}
