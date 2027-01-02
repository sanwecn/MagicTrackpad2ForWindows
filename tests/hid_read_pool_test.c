// hid_read_pool_test.c: Host-side KMDF unit and concurrency tests for the
// preallocated HID read WDFREQUEST/WDFMEMORY pool and haptic/battery power
// lifecycle in AmtPtpHidFilter.
//
// Compiles AmtPtpHidFilter/Device.c, Input.c, ControlDevice.c, and Battery.c
// directly against tests/wdf_shims/ and exercises:
//   1. Delayed completion (steady-state depth 2, 1,250 reports = 10s @ 125 Hz)
//   2. Cross-thread delayed completion racing with WdfRequestSend unwind
//   3. Inline (synchronous) completion, HIDCLASS re-entrancy, and immediate reuse
//   4. Send failure, format failure, and WdfRequestReuse failure (pooled & fallback)
//   5. Cancellation during device removal (pooled + overflow fallback + unwind race)
//   6. Partial (2/4, 3/4) and zero (0/4) pool allocation fallback
//   7. Multi-threaded concurrent issue + completion stress
//   8. Haptic feedback failure-after-click retry and suspend-during-write epoch races
//   9. Haptic target restart failure with fresh battery sample, rejected actuation,
//      and subsequent successful resume + actuation
//  10. Deferred haptic work item paused before HapticFeedbackLock across a newer
//      successful (and partially failed) reload in the same power epoch
//
// Every test case explicitly verifies OwnerMask across all pool slots and
// OutstandingTransportReads after each transition and completion.

#include <Driver.h>
#include <pthread.h>

static volatile LONG gChecksPassed = 0;

#define CHECK(expr) do { \
    if (!(expr)) { \
        fprintf(stderr, "FAIL: %s:%d: %s\n", __FILE__, __LINE__, #expr); \
        abort(); \
    } \
    __atomic_add_fetch(&gChecksPassed, 1, __ATOMIC_RELAXED); \
} while (0)

typedef enum _MOCK_OBJ_TYPE {
    OBJ_DEVICE = 1,
    OBJ_DRIVER,
    OBJ_REQUEST,
    OBJ_MEMORY,
    OBJ_QUEUE,
    OBJ_TARGET,
    OBJ_TIMER,
    OBJ_WORKITEM,
    OBJ_LOOKASIDE,
    OBJ_SPINLOCK,
    OBJ_WAITLOCK
} MOCK_OBJ_TYPE;

typedef struct _MOCK_OBJECT {
    MOCK_OBJ_TYPE Type;
    struct _MOCK_OBJECT *Parent;
    struct _MOCK_OBJECT *ChildMemory;
    PVOID Context;
    PUCHAR Buffer;
    SIZE_T BufferSize;
    BOOLEAN OwnsBuffer;
    volatile LONG RefCount;
    BOOLEAN Deleted;
    BOOLEAN Formatted;
    BOOLEAN Reused;
    BOOLEAN TargetStarted;
    ULONG Ioctl;
    volatile LONG InWdfRequestSend; /* Mock invariant: 1 while WdfRequestSend is on stack */
    volatile LONG InFlight;         /* Mock invariant: 1 while owned by lower target */
    NTSTATUS Status;
    SIZE_T Information;
    BOOLEAN Completed;
    PVOID InputBuffer;
    SIZE_T InputBufferLen;
    PVOID OutputBuffer;
    SIZE_T OutputBufferLen;
    WDFMEMORY OutMemory;
    PFN_WDF_REQUEST_COMPLETION_ROUTINE CompletionCb;
    WDFCONTEXT CompletionCtx;
    EVT_WDF_TIMER *TimerCb;
    IRP Irp;
    pthread_mutex_t SpinLock;
    volatile LONG SpinLockOwnerTid;
} MOCK_OBJECT;

static volatile LONG gNextMockTid = 0;
static _Thread_local LONG gMockTid = 0;

static LONG GetMockThreadId(VOID)
{
    if (gMockTid == 0) {
        gMockTid = InterlockedIncrement(&gNextMockTid);
    }
    return gMockTid;
}

static BOOLEAN IsSpinLockHeldByCurrentThread(WDFSPINLOCK lock)
{
    return lock != NULL &&
        __atomic_load_n(&lock->SpinLockOwnerTid, __ATOMIC_ACQUIRE) == GetMockThreadId();
}

struct _IO_WORKITEM {
    PDEVICE_OBJECT DeviceObject;
    PIO_WORKITEM_ROUTINE Routine;
    PVOID Context;
};

const UNICODE_STRING SDDL_DEVOBJ_SYS_ALL_ADM_ALL = {
    0,
    0,
    NULL
};

extern EVT_WDF_IO_QUEUE_IO_DEVICE_CONTROL PtpFilterEvtIoDeviceControl;
extern EVT_WDF_IO_QUEUE_IO_DEVICE_CONTROL PtpFilterEvtIoBatteryDeviceControl;

#define MAX_INFLIGHT 65536

typedef struct _HANDOFF_RACE_STATE {
    BOOLEAN Enabled;
    BOOLEAN CancelInsteadOfSuccess;
    pthread_mutex_t Lock;
    pthread_cond_t Cond;
    WDFREQUEST PendingReq;
    BOOLEAN CompletionDone;
    BOOLEAN AllowSendReturn;
} HANDOFF_RACE_STATE;

typedef struct _LOCK_PAUSE_STATE {
    WDFWAITLOCK TargetLock;
    BOOLEAN Armed;
    LONG SkipCount;
    BOOLEAN Paused;
    BOOLEAN AllowProceed;
    pthread_mutex_t Lock;
    pthread_cond_t Cond;
} LOCK_PAUSE_STATE;

static struct {
    LONG RequestCreateCalls;
    LONG MemoryCreateCalls;
    LONG LookasideAllocCalls;
    LONG ObjectDeleteCalls;
    LONG RequestReuseCalls;
    LONG FormatIoctlCalls;
    LONG RequestSendCalls;
    LONG TimerStartCalls;
    LONG TimerStopCalls;
    LONG RecoveryTimerStartCalls;
    LONGLONG LastRecoveryTimerDueTime;
    LONG TfdTimerStartCalls;
    LONG TfdTimerStopCalls;
    LONG TfdTimerBlockingStopCalls;
    volatile LONG TfdTimerArmed;
    LONG WorkItemEnqueueCalls;
    WDFTIMER LastTimerStarted;
    WDFWORKITEM LastWorkItemEnqueued;
    LONG DeviceSetFailedCalls;
    LONG TargetPurgeCalls;
    LONG HapticSendCalls;
    LONG PropertyWriteCalls;
    LONG LiveRequests;
    LONG LiveMemories;

    LONG FailRequestCreateAfter; /* -1 = never */
    LONG FailMemoryCreateAfter;  /* -1 = never */
    BOOLEAN FailRequestReuse;
    BOOLEAN FailFormatIoctl;
    BOOLEAN FailRequestSend;
    BOOLEAN SyncCompleteInSend;
    BOOLEAN ReenterOnUpstreamComplete;
    volatile LONG QueuedUpstreamReads;

    WDFIOTARGET FailTargetStartTarget;
    ULONGLONG InterruptTime;
    WDFREQUEST PendingBatteryReq;
    PIO_WORKITEM PendingWorkItems[16];
    LONG PendingWorkItemCount;
    DEVICE_OBJECT DummyDeviceObject;
    DEVICE_OBJECT DummyPdo;

    WDFDEVICE ActiveDevice;
    WDFDRIVER ActiveDriver;

    pthread_mutex_t InFlightLock;
    pthread_mutex_t RundownLock;
    pthread_cond_t RundownCond;
    WDFREQUEST InFlight[MAX_INFLIGHT];
    LONG InFlightHead;
    LONG InFlightTail;
    LONG InFlightCount;

    BOOLEAN SawSlotReusedWhileParsing;
    BOOLEAN SawOwnerMaskNonZeroAfterInlineCompletion;
    WDFREQUEST LastReusedRequest;
    HANDOFF_RACE_STATE Race;

    LONG ClickFeatureReportCalls;
    LONG ReleaseFeatureReportCalls;
    ULONG LastClickSent;
    ULONG LastReleaseSent;
    WDFIOTARGET LastFeatureReportTarget;
    ULONG RegistryFeedbackClick;
    ULONG RegistryFeedbackRelease;
    BOOLEAN RegistryThreeFingerDrag;
    NTSTATUS (*OnSyncFeatureReport)(WDFDEVICE dev, UCHAR reportId, UCHAR subCmd);
    LOCK_PAUSE_STATE LockPause;
    BOOLEAN CapturePtpReports;
    PTP_REPORT CapturedPtpReports[32];
    LONG CapturedPtpReportDeviceConfigured[32];
    LONG CapturedPtpReportCount;
    LOCK_PAUSE_STATE SpinReleasePause;
} gMock;

static VOID InitMockOnce(VOID)
{
    static BOOLEAN initialized = FALSE;
    if (!initialized) {
        pthread_mutex_init(&gMock.InFlightLock, NULL);
        pthread_mutex_init(&gMock.RundownLock, NULL);
        pthread_cond_init(&gMock.RundownCond, NULL);
        pthread_mutex_init(&gMock.Race.Lock, NULL);
        pthread_cond_init(&gMock.Race.Cond, NULL);
        pthread_mutex_init(&gMock.LockPause.Lock, NULL);
        pthread_cond_init(&gMock.LockPause.Cond, NULL);
        pthread_mutex_init(&gMock.SpinReleasePause.Lock, NULL);
        pthread_cond_init(&gMock.SpinReleasePause.Cond, NULL);
        initialized = TRUE;
    }
}

static VOID ResetMockCounters(VOID)
{
    InitMockOnce();
    gMock.RequestCreateCalls = 0;
    gMock.MemoryCreateCalls = 0;
    gMock.LookasideAllocCalls = 0;
    gMock.ObjectDeleteCalls = 0;
    gMock.RequestReuseCalls = 0;
    gMock.FormatIoctlCalls = 0;
    gMock.RequestSendCalls = 0;
    gMock.TimerStartCalls = 0;
    gMock.TimerStopCalls = 0;
    gMock.RecoveryTimerStartCalls = 0;
    gMock.LastRecoveryTimerDueTime = -1;
    gMock.TfdTimerStartCalls = 0;
    gMock.TfdTimerStopCalls = 0;
    gMock.TfdTimerBlockingStopCalls = 0;
    __atomic_store_n(&gMock.TfdTimerArmed, 0, __ATOMIC_SEQ_CST);
    gMock.WorkItemEnqueueCalls = 0;
    gMock.LastTimerStarted = NULL;
    gMock.LastWorkItemEnqueued = NULL;
    gMock.DeviceSetFailedCalls = 0;
    gMock.TargetPurgeCalls = 0;
    gMock.HapticSendCalls = 0;
    gMock.PropertyWriteCalls = 0;
    gMock.FailRequestCreateAfter = -1;
    gMock.FailMemoryCreateAfter = -1;
    gMock.FailRequestReuse = FALSE;
    gMock.FailFormatIoctl = FALSE;
    gMock.FailRequestSend = FALSE;
    gMock.SyncCompleteInSend = FALSE;
    gMock.ReenterOnUpstreamComplete = FALSE;
    gMock.FailTargetStartTarget = NULL;
    gMock.InterruptTime = 100ULL * 10000ULL;
    gMock.PendingBatteryReq = NULL;
    gMock.PendingWorkItemCount = 0;
    gMock.SawSlotReusedWhileParsing = FALSE;
    gMock.SawOwnerMaskNonZeroAfterInlineCompletion = FALSE;
    gMock.LastReusedRequest = NULL;
    gMock.Race.Enabled = FALSE;
    gMock.Race.CancelInsteadOfSuccess = FALSE;
    gMock.Race.PendingReq = NULL;
    gMock.Race.CompletionDone = FALSE;
    gMock.Race.AllowSendReturn = FALSE;
    gMock.ClickFeatureReportCalls = 0;
    gMock.ReleaseFeatureReportCalls = 0;
    __atomic_store_n(&gMock.LastFeatureReportTarget, NULL, __ATOMIC_SEQ_CST);
    gMock.OnSyncFeatureReport = NULL;
    pthread_mutex_lock(&gMock.LockPause.Lock);
    gMock.LockPause.TargetLock = NULL;
    gMock.LockPause.Armed = FALSE;
    gMock.LockPause.Paused = FALSE;
    gMock.LockPause.AllowProceed = FALSE;
    pthread_mutex_unlock(&gMock.LockPause.Lock);
    gMock.CapturePtpReports = FALSE;
    gMock.CapturedPtpReportCount = 0;
    gMock.RegistryThreeFingerDrag = FALSE;
    pthread_mutex_lock(&gMock.SpinReleasePause.Lock);
    gMock.SpinReleasePause.TargetLock = NULL;
    gMock.SpinReleasePause.Armed = FALSE;
    gMock.SpinReleasePause.SkipCount = 0;
    gMock.SpinReleasePause.Paused = FALSE;
    gMock.SpinReleasePause.AllowProceed = FALSE;
    pthread_mutex_unlock(&gMock.SpinReleasePause.Lock);
}

static VOID CheckPoolIdle(PDEVICE_CONTEXT ctx)
{
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 0);
    CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 0);
    for (ULONG i = 0; i < HID_READ_REQUEST_POOL_SIZE; i++) {
        CHECK(__atomic_load_n(&ctx->HidReadRequestPool[i].OwnerMask, __ATOMIC_SEQ_CST) == HID_READ_SLOT_FREE);
    }
}

static VOID EnqueueInFlight(WDFREQUEST req)
{
    pthread_mutex_lock(&gMock.InFlightLock);
    CHECK(gMock.InFlightCount < MAX_INFLIGHT);
    gMock.InFlight[gMock.InFlightTail % MAX_INFLIGHT] = req;
    gMock.InFlightTail++;
    gMock.InFlightCount++;
    pthread_mutex_unlock(&gMock.InFlightLock);
}

static WDFREQUEST DequeueInFlight(VOID)
{
    pthread_mutex_lock(&gMock.InFlightLock);
    if (gMock.InFlightCount == 0) {
        pthread_mutex_unlock(&gMock.InFlightLock);
        return NULL;
    }
    WDFREQUEST req = gMock.InFlight[gMock.InFlightHead % MAX_INFLIGHT];
    gMock.InFlightHead++;
    gMock.InFlightCount--;
    pthread_mutex_unlock(&gMock.InFlightLock);
    return req;
}

PVOID MockGetContext(WDFOBJECT obj)
{
    return obj ? obj->Context : NULL;
}

static MOCK_OBJECT *AllocObj(MOCK_OBJ_TYPE type, WDFOBJECT parent, SIZE_T ctxSize)
{
    MOCK_OBJECT *o = (MOCK_OBJECT *)calloc(1, sizeof(MOCK_OBJECT));
    CHECK(o != NULL);
    o->Type = type;
    o->Parent = parent;
    o->RefCount = 1;
    if (ctxSize > 0) {
        o->Context = calloc(1, ctxSize);
        CHECK(o->Context != NULL);
    }
    return o;
}

static VOID MockAddRef(MOCK_OBJECT *o)
{
    CHECK(InterlockedIncrement(&o->RefCount) > 1);
}

static VOID MockRelease(MOCK_OBJECT *o)
{
    if (InterlockedDecrement(&o->RefCount) == 0) {
        if (o->Type == OBJ_MEMORY && o->OwnsBuffer) {
            free(o->Buffer);
            o->Buffer = NULL;
        }
        free(o->Context);
        o->Context = NULL;
        free(o);
    }
}

NTSTATUS WdfRequestCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFIOTARGET target, WDFREQUEST *req)
{
    UNREFERENCED_PARAMETER(target);
    LONG callNum = InterlockedIncrement(&gMock.RequestCreateCalls) - 1;
    if (gMock.FailRequestCreateAfter >= 0 && callNum >= gMock.FailRequestCreateAfter) {
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    SIZE_T ctxSize = (attrs && attrs->ContextSizeOverride)
        ? attrs->ContextSizeOverride
        : sizeof(WORKER_REQUEST_CONTEXT);
    MOCK_OBJECT *o = AllocObj(OBJ_REQUEST, attrs ? attrs->ParentObject : NULL, ctxSize);
    InterlockedIncrement(&gMock.LiveRequests);
    *req = o;
    return STATUS_SUCCESS;
}

NTSTATUS WdfRequestReuse(WDFREQUEST req, PWDF_REQUEST_REUSE_PARAMS params)
{
    CHECK(req != NULL && !req->Deleted);
    CHECK(__atomic_load_n(&req->InWdfRequestSend, __ATOMIC_SEQ_CST) == 0);
    CHECK(__atomic_load_n(&req->InFlight, __ATOMIC_SEQ_CST) == 0);
    CHECK(params != NULL);
    CHECK(params->Flags == WDF_REQUEST_REUSE_NO_FLAGS);
    CHECK(params->Status == STATUS_SUCCESS);
    InterlockedIncrement(&gMock.RequestReuseCalls);
    __atomic_store_n(&gMock.LastReusedRequest, req, __ATOMIC_SEQ_CST);
    if (gMock.FailRequestReuse) {
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    req->Reused = TRUE;
    req->Formatted = FALSE;
    req->CompletionCb = NULL;
    req->CompletionCtx = NULL;
    req->Status = params->Status;
    return STATUS_SUCCESS;
}

NTSTATUS WdfMemoryCreate(
    PWDF_OBJECT_ATTRIBUTES attrs,
    ULONG poolType,
    ULONG poolTag,
    SIZE_T size,
    WDFMEMORY *mem,
    PVOID *buf)
{
    CHECK(poolType == NonPagedPoolNx);
    UNREFERENCED_PARAMETER(poolTag);
    LONG callNum = InterlockedIncrement(&gMock.MemoryCreateCalls) - 1;
    if (gMock.FailMemoryCreateAfter >= 0 && callNum >= gMock.FailMemoryCreateAfter) {
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    MOCK_OBJECT *o = AllocObj(OBJ_MEMORY, attrs ? attrs->ParentObject : NULL, 0);
    if (o->Parent && o->Parent->Type == OBJ_REQUEST) {
        o->Parent->ChildMemory = o;
    }
    o->Buffer = (PUCHAR)calloc(1, size);
    CHECK(o->Buffer != NULL);
    o->BufferSize = size;
    o->OwnsBuffer = TRUE;
    if (o->Parent && o->Parent->Type == OBJ_REQUEST) {
        o->Parent->ChildMemory = o;
    }
    InterlockedIncrement(&gMock.LiveMemories);
    *mem = o;
    if (buf) {
        *buf = o->Buffer;
    }
    return STATUS_SUCCESS;
}

NTSTATUS WdfMemoryCreatePreallocated(
    PWDF_OBJECT_ATTRIBUTES attrs,
    PVOID buf,
    SIZE_T size,
    WDFMEMORY *mem)
{
    MOCK_OBJECT *o = AllocObj(OBJ_MEMORY, attrs ? attrs->ParentObject : NULL, 0);
    o->Buffer = (PUCHAR)buf;
    o->BufferSize = size;
    o->OwnsBuffer = FALSE;
    if (o->Parent && o->Parent->Type == OBJ_REQUEST) {
        o->Parent->ChildMemory = o;
    }
    *mem = o;
    return STATUS_SUCCESS;
}

NTSTATUS WdfMemoryCreateFromLookaside(WDFLOOKASIDE lookaside, WDFMEMORY *mem)
{
    UNREFERENCED_PARAMETER(lookaside);
    InterlockedIncrement(&gMock.LookasideAllocCalls);
    MOCK_OBJECT *o = AllocObj(OBJ_MEMORY, NULL, 0);
    o->Buffer = (PUCHAR)calloc(1, REPORT_BUFFER_SIZE);
    CHECK(o->Buffer != NULL);
    o->BufferSize = REPORT_BUFFER_SIZE;
    o->OwnsBuffer = TRUE;
    InterlockedIncrement(&gMock.LiveMemories);
    *mem = o;
    return STATUS_SUCCESS;
}

NTSTATUS WdfIoTargetFormatRequestForInternalIoctl(
    WDFIOTARGET target,
    WDFREQUEST req,
    ULONG ioctl,
    WDFMEMORY inBuf,
    PVOID inOff,
    WDFMEMORY outBuf,
    PVOID outOff)
{
    UNREFERENCED_PARAMETER(target);
    UNREFERENCED_PARAMETER(ioctl);
    UNREFERENCED_PARAMETER(inBuf);
    UNREFERENCED_PARAMETER(inOff);
    UNREFERENCED_PARAMETER(outOff);
    CHECK(req != NULL && !req->Deleted);
    CHECK(__atomic_load_n(&req->InWdfRequestSend, __ATOMIC_SEQ_CST) == 0);
    CHECK(__atomic_load_n(&req->InFlight, __ATOMIC_SEQ_CST) == 0);
    InterlockedIncrement(&gMock.FormatIoctlCalls);
    if (gMock.FailFormatIoctl) {
        return STATUS_UNSUCCESSFUL;
    }
    req->Formatted = TRUE;
    req->Ioctl = ioctl;
    req->OutMemory = outBuf;
    return STATUS_SUCCESS;
}

VOID WdfRequestSetCompletionRoutine(
    WDFREQUEST req,
    PFN_WDF_REQUEST_COMPLETION_ROUTINE cb,
    WDFCONTEXT ctx)
{
    CHECK(req != NULL && !req->Deleted);
    req->CompletionCb = cb;
    req->CompletionCtx = ctx;
}

static VOID CompleteTransportRequest(
    WDFREQUEST req,
    NTSTATUS status,
    const UCHAR *data,
    SIZE_T len)
{
    CHECK(req != NULL && !req->Deleted);
    LONG wasInFlight = InterlockedExchange(&req->InFlight, 0);
    CHECK(wasInFlight == 1);

    WDF_REQUEST_COMPLETION_PARAMS params;
    memset(&params, 0, sizeof(params));
    params.IoStatus.Status = status;
    params.IoStatus.Information = len;
    params.Parameters.Ioctl.Output.Buffer = req->OutMemory;
    if (data && len > 0 && req->OutMemory && req->OutMemory->Buffer) {
        memcpy(req->OutMemory->Buffer, data, len);
    }
    req->Status = status;
    req->Information = len;
    CHECK(req->CompletionCb != NULL);
    req->CompletionCb(req, NULL, &params, req->CompletionCtx);
}

BOOLEAN WdfRequestSend(WDFREQUEST req, WDFIOTARGET target, PWDF_REQUEST_SEND_OPTIONS opts)
{
    CHECK(req != NULL && !req->Deleted && req->Formatted);
    CHECK(InterlockedCompareExchange(&req->InWdfRequestSend, 1, 0) == 0);
    InterlockedIncrement(&gMock.RequestSendCalls);

    if (opts != NULL && (opts->Flags & WDF_REQUEST_SEND_OPTION_SYNCHRONOUS)) {
        if (target == NULL || !target->TargetStarted || gMock.FailRequestSend) {
            req->Status = STATUS_CANCELLED;
            InterlockedExchange(&req->InWdfRequestSend, 0);
            return FALSE;
        }
        if (req->Ioctl == IOCTL_HID_WRITE_REPORT) {
            InterlockedIncrement(&gMock.HapticSendCalls);
        }
        NTSTATUS syncStatus = STATUS_SUCCESS;
        if (req->Ioctl == IOCTL_HID_SET_FEATURE) {
            PHID_XFER_PACKET pkt = (PHID_XFER_PACKET)req->Irp.UserBuffer;
            UCHAR reportId = pkt ? pkt->reportId : 0;
            UCHAR subCmd = (pkt && pkt->reportBuffer && pkt->reportBufferLen > 1)
                ? pkt->reportBuffer[1]
                : 0;

            if (reportId == 0xF2 && subCmd == 0x22) {
                __atomic_store_n(&gMock.LastFeatureReportTarget, target, __ATOMIC_SEQ_CST);
                InterlockedIncrement(&gMock.ClickFeatureReportCalls);
                if (pkt->reportBufferLen >= 12) {
                    ULONG val = (ULONG)pkt->reportBuffer[3] |
                                ((ULONG)pkt->reportBuffer[6] << 8) |
                                ((ULONG)pkt->reportBuffer[11] << 16);
                    __atomic_store_n(&gMock.LastClickSent, val, __ATOMIC_SEQ_CST);
                }
            } else if (reportId == 0xF2 && subCmd == 0x23) {
                __atomic_store_n(&gMock.LastFeatureReportTarget, target, __ATOMIC_SEQ_CST);
                InterlockedIncrement(&gMock.ReleaseFeatureReportCalls);
                if (pkt->reportBufferLen >= 12) {
                    ULONG val = (ULONG)pkt->reportBuffer[3] |
                                ((ULONG)pkt->reportBuffer[6] << 8) |
                                ((ULONG)pkt->reportBuffer[11] << 16);
                    __atomic_store_n(&gMock.LastReleaseSent, val, __ATOMIC_SEQ_CST);
                }
            }

            if (gMock.OnSyncFeatureReport != NULL) {
                syncStatus = gMock.OnSyncFeatureReport(gMock.ActiveDevice, reportId, subCmd);
            }
        }
        req->Status = syncStatus;
        InterlockedExchange(&req->InWdfRequestSend, 0);
        return TRUE;
    }

    if (req->Ioctl == IOCTL_HID_GET_INPUT_REPORT) {
        if (target == NULL || !target->TargetStarted || gMock.FailRequestSend) {
            req->Status = STATUS_CANCELLED;
            InterlockedExchange(&req->InWdfRequestSend, 0);
            return FALSE;
        }
        CHECK(InterlockedCompareExchange(&req->InFlight, 1, 0) == 0);
        CHECK(gMock.PendingBatteryReq == NULL);
        gMock.PendingBatteryReq = req;
        InterlockedExchange(&req->InWdfRequestSend, 0);
        return TRUE;
    }

    if (gMock.FailRequestSend) {
        req->Status = STATUS_DEVICE_NOT_CONNECTED;
        InterlockedExchange(&req->InWdfRequestSend, 0);
        return FALSE;
    }

    CHECK(InterlockedCompareExchange(&req->InFlight, 1, 0) == 0);
    MockAddRef(req);

    if (gMock.Race.Enabled) {
        pthread_mutex_lock(&gMock.Race.Lock);
        gMock.Race.PendingReq = req;
        pthread_cond_broadcast(&gMock.Race.Cond);
        while (!gMock.Race.AllowSendReturn) {
            pthread_cond_wait(&gMock.Race.Cond, &gMock.Race.Lock);
        }
        pthread_mutex_unlock(&gMock.Race.Lock);
        InterlockedExchange(&req->InWdfRequestSend, 0);
        MockRelease(req);
        return TRUE;
    }

    if (gMock.SyncCompleteInSend) {
        UCHAR report[4] = { 0x31, 0x00, 0x00, 0x00 };
        PWORKER_REQUEST_CONTEXT rctx = WorkerRequestGetContext(req);
        PHID_READ_REQUEST_SLOT slot = rctx->PoolSlot;
        CompleteTransportRequest(req, STATUS_SUCCESS, report, sizeof(report));
        if (slot != NULL) {
            LONG mask = __atomic_load_n(&slot->OwnerMask, __ATOMIC_SEQ_CST);
            if (mask == HID_READ_SLOT_SENDER_OWNED) {
                gMock.SawOwnerMaskNonZeroAfterInlineCompletion = TRUE;
            }
        }
        InterlockedExchange(&req->InWdfRequestSend, 0);
        MockRelease(req);
        return TRUE;
    }

    EnqueueInFlight(req);
    InterlockedExchange(&req->InWdfRequestSend, 0);
    MockRelease(req);
    return TRUE;
}

NTSTATUS WdfRequestGetStatus(WDFREQUEST req)
{
    CHECK(req != NULL && !req->Deleted);
    PWORKER_REQUEST_CONTEXT rctx = WorkerRequestGetContext(req);
    if (rctx && rctx->PoolSlot) {
        CHECK(__atomic_load_n(&rctx->PoolSlot->OwnerMask, __ATOMIC_SEQ_CST) != HID_READ_SLOT_FREE);
    }
    return req->Status;
}

SIZE_T WdfRequestGetInformation(WDFREQUEST req)
{
    CHECK(req != NULL && !req->Deleted);
    return req->Information;
}

VOID WdfRequestSetInformation(WDFREQUEST req, SIZE_T info)
{
    if (req) {
        req->Information = info;
    }
}

VOID WdfRequestComplete(WDFREQUEST req, NTSTATUS status)
{
    if (gMock.CapturePtpReports &&
        NT_SUCCESS(status) &&
        req != NULL &&
        req->OutMemory != NULL &&
        req->OutMemory->Buffer != NULL &&
        req->Information == sizeof(PTP_REPORT) &&
        gMock.CapturedPtpReportCount < (LONG)(sizeof(gMock.CapturedPtpReports) / sizeof(gMock.CapturedPtpReports[0]))) {
        if (gMock.ActiveDevice != NULL) {
            PDEVICE_CONTEXT devCtx = PtpFilterGetContext(gMock.ActiveDevice);
            if (devCtx != NULL && devCtx->RecoveryLock != NULL) {
                CHECK(pthread_mutex_trylock(&devCtx->RecoveryLock->SpinLock) == 0);
                CHECK(pthread_mutex_unlock(&devCtx->RecoveryLock->SpinLock) == 0);
            }
        }
        memcpy(&gMock.CapturedPtpReports[gMock.CapturedPtpReportCount],
               req->OutMemory->Buffer,
               sizeof(PTP_REPORT));
        gMock.CapturedPtpReportDeviceConfigured[gMock.CapturedPtpReportCount] =
            (gMock.ActiveDevice != NULL)
                ? __atomic_load_n(&PtpFilterGetContext(gMock.ActiveDevice)->DeviceConfigured, __ATOMIC_SEQ_CST)
                : FALSE;
        gMock.CapturedPtpReportCount++;
    }
    if (gMock.ReenterOnUpstreamComplete) {
        gMock.ReenterOnUpstreamComplete = FALSE;
        gMock.SyncCompleteInSend = FALSE;
        InterlockedIncrement(&gMock.QueuedUpstreamReads);
        PDEVICE_CONTEXT devCtx = PtpFilterGetContext(gMock.ActiveDevice);
        CHECK(__atomic_load_n(&devCtx->HidReadRequestPool[0].OwnerMask, __ATOMIC_SEQ_CST) ==
              (HID_READ_SLOT_SENDER_OWNED | HID_READ_SLOT_COMPLETION_OWNED));
        BOOLEAN ok = PtpFilterInputIssueTransportRequest(gMock.ActiveDevice);
        CHECK(ok);
        if (__atomic_load_n(&devCtx->HidReadRequestPool[0].OwnerMask, __ATOMIC_SEQ_CST) !=
                (HID_READ_SLOT_SENDER_OWNED | HID_READ_SLOT_COMPLETION_OWNED) ||
            __atomic_load_n(&devCtx->HidReadRequestPool[1].OwnerMask, __ATOMIC_SEQ_CST) !=
                HID_READ_SLOT_COMPLETION_OWNED) {
            gMock.SawSlotReusedWhileParsing = TRUE;
        }
    }
}

NTSTATUS WdfRequestForwardToIoQueue(WDFREQUEST req, WDFQUEUE queue)
{
    UNREFERENCED_PARAMETER(req);
    UNREFERENCED_PARAMETER(queue);
    InterlockedIncrement(&gMock.QueuedUpstreamReads);
    return STATUS_SUCCESS;
}

NTSTATUS WdfRequestRequeue(WDFREQUEST req)
{
    UNREFERENCED_PARAMETER(req);
    InterlockedIncrement(&gMock.QueuedUpstreamReads);
    return STATUS_SUCCESS;
}

NTSTATUS WdfRequestRetrieveOutputMemory(WDFREQUEST req, WDFMEMORY *mem)
{
    *mem = req->OutMemory;
    return STATUS_SUCCESS;
}

NTSTATUS WdfMemoryCopyFromBuffer(WDFMEMORY mem, SIZE_T offset, PVOID buf, SIZE_T numBytes)
{
    if (mem == NULL || mem->Buffer == NULL || buf == NULL) {
        return STATUS_INVALID_PARAMETER;
    }
    if (offset > mem->BufferSize || numBytes > mem->BufferSize - offset) {
        return STATUS_INVALID_PARAMETER;
    }
    memcpy(mem->Buffer + offset, buf, numBytes);
    return STATUS_SUCCESS;
}

PVOID WdfMemoryGetBuffer(WDFMEMORY mem, SIZE_T *size)
{
    CHECK(mem != NULL && !mem->Deleted);
    if (size) {
        *size = mem->BufferSize;
    }
    return mem->Buffer;
}

VOID WdfObjectDelete(WDFOBJECT obj)
{
    CHECK(obj != NULL);
    CHECK(!obj->Deleted);
    CHECK(__atomic_load_n(&obj->InFlight, __ATOMIC_SEQ_CST) == 0);
    if (obj->Type == OBJ_REQUEST && obj->ChildMemory != NULL) {
        WDFMEMORY child = obj->ChildMemory;
        obj->ChildMemory = NULL;
        if (!child->Deleted) {
            WdfObjectDelete(child);
        }
    }
    if (obj->Type == OBJ_MEMORY && obj->Parent != NULL && obj->Parent->ChildMemory == obj) {
        obj->Parent->ChildMemory = NULL;
    }
    obj->Deleted = TRUE;
    InterlockedIncrement(&gMock.ObjectDeleteCalls);
    if (obj->Type == OBJ_REQUEST) {
        InterlockedDecrement(&gMock.LiveRequests);
    } else if (obj->Type == OBJ_MEMORY && obj->OwnsBuffer) {
        InterlockedDecrement(&gMock.LiveMemories);
    }
    MockRelease(obj);
}

VOID WdfDeviceSetFailed(WDFDEVICE dev, WDF_DEVICE_FAILED_ACTION action)
{
    UNREFERENCED_PARAMETER(dev);
    UNREFERENCED_PARAMETER(action);
    InterlockedIncrement(&gMock.DeviceSetFailedCalls);
}

BOOLEAN WdfTimerStart(WDFTIMER timer, LONGLONG dueTime)
{
    __atomic_store_n(&gMock.LastTimerStarted, timer, __ATOMIC_SEQ_CST);
    InterlockedIncrement(&gMock.TimerStartCalls);
    if (timer != NULL && timer->Parent != NULL && timer->Parent->Type == OBJ_DEVICE) {
        PDEVICE_CONTEXT devCtx = PtpFilterGetContext(timer->Parent);
        if (devCtx != NULL && timer == devCtx->HidTransportRecoveryTimer) {
            CHECK(IsSpinLockHeldByCurrentThread(devCtx->RecoveryLock));
            InterlockedIncrement(&gMock.RecoveryTimerStartCalls);
            __atomic_store_n(&gMock.LastRecoveryTimerDueTime, dueTime, __ATOMIC_SEQ_CST);
        }
        if (devCtx != NULL && timer == devCtx->ThreeFingerDragTimer) {
            CHECK(IsSpinLockHeldByCurrentThread(devCtx->ThreeFingerDragLock));
            CHECK(!devCtx->ThreeFingerDragTimerStopping);
            InterlockedIncrement(&gMock.TfdTimerStartCalls);
            __atomic_store_n(&gMock.TfdTimerArmed, 1, __ATOMIC_SEQ_CST);
        }
    }
    return TRUE;
}

BOOLEAN WdfTimerStop(WDFTIMER timer, BOOLEAN wait)
{
    InterlockedIncrement(&gMock.TimerStopCalls);
    if (timer != NULL && timer->Parent != NULL && timer->Parent->Type == OBJ_DEVICE) {
        PDEVICE_CONTEXT devCtx = PtpFilterGetContext(timer->Parent);
        if (devCtx != NULL && timer == devCtx->HidTransportRecoveryTimer) {
            if (wait) {
                CHECK(!IsSpinLockHeldByCurrentThread(devCtx->RecoveryLock));
                CHECK(devCtx->ThreeFingerDragLock == NULL ||
                      !IsSpinLockHeldByCurrentThread(devCtx->ThreeFingerDragLock));
            } else {
                CHECK(IsSpinLockHeldByCurrentThread(devCtx->RecoveryLock));
            }
        }
        if (devCtx != NULL && timer == devCtx->ThreeFingerDragTimer) {
            if (wait) {
                BOOLEAN stopping;
                CHECK(!IsSpinLockHeldByCurrentThread(devCtx->ThreeFingerDragLock));
                CHECK(devCtx->RecoveryLock == NULL ||
                      !IsSpinLockHeldByCurrentThread(devCtx->RecoveryLock));
                if (devCtx->ThreeFingerDragLock != NULL) {
                    CHECK(pthread_mutex_lock(&devCtx->ThreeFingerDragLock->SpinLock) == 0);
                    stopping = devCtx->ThreeFingerDragTimerStopping;
                    CHECK(pthread_mutex_unlock(&devCtx->ThreeFingerDragLock->SpinLock) == 0);
                } else {
                    stopping = devCtx->ThreeFingerDragTimerStopping;
                }
                CHECK(stopping == TRUE);
                InterlockedIncrement(&gMock.TfdTimerBlockingStopCalls);
            } else {
                CHECK(IsSpinLockHeldByCurrentThread(devCtx->ThreeFingerDragLock));
                InterlockedIncrement(&gMock.TfdTimerStopCalls);
            }
            __atomic_store_n(&gMock.TfdTimerArmed, 0, __ATOMIC_SEQ_CST);
        }
    }
    return TRUE;
}

VOID WdfWorkItemEnqueue(WDFWORKITEM workItem)
{
    __atomic_store_n(&gMock.LastWorkItemEnqueued, workItem, __ATOMIC_SEQ_CST);
    InterlockedIncrement(&gMock.WorkItemEnqueueCalls);
}

VOID WdfWorkItemFlush(WDFWORKITEM workItem)
{
    UNREFERENCED_PARAMETER(workItem);
}

NTSTATUS WdfSpinLockCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFSPINLOCK *lock)
{
    MOCK_OBJECT *o = AllocObj(OBJ_SPINLOCK, attrs ? attrs->ParentObject : NULL, 0);
    CHECK(pthread_mutex_init(&o->SpinLock, NULL) == 0);
    *lock = o;
    return STATUS_SUCCESS;
}

VOID WdfSpinLockAcquire(WDFSPINLOCK lock)
{
    CHECK(lock != NULL);
    CHECK(pthread_mutex_lock(&lock->SpinLock) == 0);
    __atomic_store_n(&lock->SpinLockOwnerTid, GetMockThreadId(), __ATOMIC_RELEASE);
}

VOID WdfSpinLockRelease(WDFSPINLOCK lock)
{
    CHECK(lock != NULL);
    CHECK(__atomic_load_n(&lock->SpinLockOwnerTid, __ATOMIC_RELAXED) == GetMockThreadId());
    __atomic_store_n(&lock->SpinLockOwnerTid, 0, __ATOMIC_RELEASE);
    CHECK(pthread_mutex_unlock(&lock->SpinLock) == 0);

    pthread_mutex_lock(&gMock.SpinReleasePause.Lock);
    if (gMock.SpinReleasePause.Armed && gMock.SpinReleasePause.TargetLock == lock) {
        if (gMock.SpinReleasePause.SkipCount > 0) {
            gMock.SpinReleasePause.SkipCount--;
        } else {
            gMock.SpinReleasePause.Armed = FALSE;
            gMock.SpinReleasePause.Paused = TRUE;
            pthread_cond_broadcast(&gMock.SpinReleasePause.Cond);
            while (!gMock.SpinReleasePause.AllowProceed) {
                pthread_cond_wait(&gMock.SpinReleasePause.Cond, &gMock.SpinReleasePause.Lock);
            }
        }
    }
    pthread_mutex_unlock(&gMock.SpinReleasePause.Lock);
}

WDFDEVICE WdfWorkItemGetParentObject(WDFWORKITEM workItem)
{
    return workItem ? workItem->Parent : gMock.ActiveDevice;
}

WDFDEVICE WdfTimerGetParentObject(WDFTIMER timer)
{
    return timer ? timer->Parent : gMock.ActiveDevice;
}

WDFDRIVER WdfGetDriver(VOID)
{
    return gMock.ActiveDriver;
}

WDFDRIVER WdfDeviceGetDriver(WDFDEVICE dev)
{
    UNREFERENCED_PARAMETER(dev);
    return gMock.ActiveDriver;
}

VOID WdfIoQueueGetState(WDFQUEUE queue, ULONG *queueRequests, ULONG *driverRequests)
{
    UNREFERENCED_PARAMETER(queue);
    LONG q = __atomic_load_n(&gMock.QueuedUpstreamReads, __ATOMIC_SEQ_CST);
    if (queueRequests) {
        *queueRequests = (ULONG)(q > 0 ? q : 0);
    }
    if (driverRequests) {
        *driverRequests = 0;
    }
}

static __thread MOCK_OBJECT tUpstreamReq;
static __thread MOCK_OBJECT tUpstreamMem;
static __thread UCHAR tUpstreamBuf[256];

NTSTATUS WdfIoQueueRetrieveNextRequest(WDFQUEUE queue, WDFREQUEST *req)
{
    UNREFERENCED_PARAMETER(queue);
    for (;;) {
        LONG cur = __atomic_load_n(&gMock.QueuedUpstreamReads, __ATOMIC_SEQ_CST);
        if (cur <= 0) {
            return STATUS_NO_MORE_ENTRIES;
        }
        if (InterlockedCompareExchange(&gMock.QueuedUpstreamReads, cur - 1, cur) == cur) {
            break;
        }
    }
    tUpstreamMem.Type = OBJ_MEMORY;
    tUpstreamMem.Buffer = tUpstreamBuf;
    tUpstreamMem.BufferSize = sizeof(tUpstreamBuf);
    tUpstreamReq.Type = OBJ_REQUEST;
    tUpstreamReq.OutMemory = &tUpstreamMem;
    tUpstreamReq.Information = 0;
    *req = &tUpstreamReq;
    return STATUS_SUCCESS;
}

NTSTATUS WdfIoTargetSendInternalIoctlSynchronously(
    WDFIOTARGET target,
    WDFREQUEST req,
    ULONG ioctl,
    PWDF_MEMORY_DESCRIPTOR inDesc,
    PWDF_MEMORY_DESCRIPTOR outDesc,
    PWDF_REQUEST_SEND_OPTIONS opts,
    PULONG_PTR bytes)
{
    UNREFERENCED_PARAMETER(target);
    UNREFERENCED_PARAMETER(req);
    UNREFERENCED_PARAMETER(inDesc);
    UNREFERENCED_PARAMETER(opts);
    UNREFERENCED_PARAMETER(bytes);
    if (ioctl == IOCTL_HID_GET_DEVICE_ATTRIBUTES && outDesc && outDesc->Buffer) {
        PHID_DEVICE_ATTRIBUTES attr = (PHID_DEVICE_ATTRIBUTES)outDesc->Buffer;
        attr->VendorID = HID_VID_APPLE_BT;
        attr->ProductID = HID_PID_MAGIC_TRACKPAD_2;
        attr->VersionNumber = 1;
    }
    return STATUS_SUCCESS;
}

PIRP WdfRequestWdmGetIrp(WDFREQUEST req)
{
    return &req->Irp;
}

LARGE_INTEGER KeQueryPerformanceCounter(LARGE_INTEGER *freq)
{
    UNREFERENCED_PARAMETER(freq);
    LARGE_INTEGER li = { .QuadPart = 1000 };
    return li;
}

VOID WdfDeviceInitSetPnpPowerEventCallbacks(PWDFDEVICE_INIT init, WDF_PNPPOWER_EVENT_CALLBACKS *cb)
{
    UNREFERENCED_PARAMETER(init);
    UNREFERENCED_PARAMETER(cb);
}

NTSTATUS WdfDeviceCreate(PWDFDEVICE_INIT *init, PWDF_OBJECT_ATTRIBUTES attrs, WDFDEVICE *dev)
{
    UNREFERENCED_PARAMETER(init);
    UNREFERENCED_PARAMETER(attrs);
    UNREFERENCED_PARAMETER(dev);
    return STATUS_SUCCESS;
}

PDEVICE_OBJECT WdfDeviceWdmGetDeviceObject(WDFDEVICE dev)
{
    UNREFERENCED_PARAMETER(dev);
    return NULL;
}

NTSTATUS WdfDeviceCreateDeviceInterface(WDFDEVICE dev, const int *guid, PVOID ref)
{
    UNREFERENCED_PARAMETER(dev);
    UNREFERENCED_PARAMETER(guid);
    UNREFERENCED_PARAMETER(ref);
    return STATUS_SUCCESS;
}

NTSTATUS WdfLookasideListCreate(
    PWDF_OBJECT_ATTRIBUTES attrs,
    SIZE_T bufSize,
    ULONG poolType,
    PWDF_OBJECT_ATTRIBUTES memAttrs,
    ULONG poolTag,
    WDFLOOKASIDE *list)
{
    UNREFERENCED_PARAMETER(attrs);
    UNREFERENCED_PARAMETER(bufSize);
    UNREFERENCED_PARAMETER(poolType);
    UNREFERENCED_PARAMETER(memAttrs);
    UNREFERENCED_PARAMETER(poolTag);
    UNREFERENCED_PARAMETER(list);
    return STATUS_SUCCESS;
}

NTSTATUS WdfTimerCreate(WDF_TIMER_CONFIG *cfg, PWDF_OBJECT_ATTRIBUTES attrs, WDFTIMER *timer)
{
    MOCK_OBJECT *o = AllocObj(OBJ_TIMER, attrs ? attrs->ParentObject : NULL, 0);
    if (cfg != NULL) {
        o->TimerCb = cfg->EvtTimerFunc;
    }
    if (timer != NULL) {
        *timer = o;
    }
    return STATUS_SUCCESS;
}

NTSTATUS WdfWorkItemCreate(WDF_WORKITEM_CONFIG *cfg, PWDF_OBJECT_ATTRIBUTES attrs, WDFWORKITEM *wi)
{
    UNREFERENCED_PARAMETER(cfg);
    UNREFERENCED_PARAMETER(attrs);
    UNREFERENCED_PARAMETER(wi);
    return STATUS_SUCCESS;
}

VOID ExInitializeRundownProtection(PEX_RUNDOWN_REF RunRef)
{
    CHECK(RunRef != NULL);
    pthread_mutex_lock(&gMock.RundownLock);
    RunRef->ActiveCount = 0;
    RunRef->RundownActive = 0;
    pthread_mutex_unlock(&gMock.RundownLock);
}

VOID ExReInitializeRundownProtection(PEX_RUNDOWN_REF RunRef)
{
    ExInitializeRundownProtection(RunRef);
}

BOOLEAN ExAcquireRundownProtection(PEX_RUNDOWN_REF RunRef)
{
    BOOLEAN acquired = FALSE;
    CHECK(RunRef != NULL);
    pthread_mutex_lock(&gMock.RundownLock);
    if (!RunRef->RundownActive) {
        RunRef->ActiveCount++;
        acquired = TRUE;
    }
    pthread_mutex_unlock(&gMock.RundownLock);
    return acquired;
}

VOID ExReleaseRundownProtection(PEX_RUNDOWN_REF RunRef)
{
    CHECK(RunRef != NULL);
    pthread_mutex_lock(&gMock.RundownLock);
    CHECK(RunRef->ActiveCount > 0);
    RunRef->ActiveCount--;
    if (RunRef->ActiveCount == 0 && RunRef->RundownActive) {
        pthread_cond_broadcast(&gMock.RundownCond);
    }
    pthread_mutex_unlock(&gMock.RundownLock);
}

VOID ExWaitForRundownProtectionRelease(PEX_RUNDOWN_REF RunRef)
{
    CHECK(RunRef != NULL);
    pthread_mutex_lock(&gMock.RundownLock);
    RunRef->RundownActive = 1;
    while (RunRef->ActiveCount > 0) {
        pthread_cond_wait(&gMock.RundownCond, &gMock.RundownLock);
    }
    pthread_mutex_unlock(&gMock.RundownLock);
}

NTSTATUS WdfIoTargetCreate(
    WDFDEVICE Device,
    PWDF_OBJECT_ATTRIBUTES IoTargetAttributes,
    WDFIOTARGET *IoTarget)
{
    UNREFERENCED_PARAMETER(IoTargetAttributes);
    MOCK_OBJECT *o = AllocObj(OBJ_TARGET, Device, 0);
    o->TargetStarted = FALSE;
    *IoTarget = o;
    return STATUS_SUCCESS;
}

NTSTATUS WdfIoTargetOpen(WDFIOTARGET IoTarget, PWDF_IO_TARGET_OPEN_PARAMS OpenParams)
{
    CHECK(IoTarget != NULL && OpenParams != NULL);
    IoTarget->TargetStarted = TRUE;
    return STATUS_SUCCESS;
}

NTSTATUS WdfIoTargetStart(WDFIOTARGET IoTarget)
{
    CHECK(IoTarget != NULL);
    if (gMock.FailTargetStartTarget != NULL && gMock.FailTargetStartTarget == IoTarget) {
        IoTarget->TargetStarted = FALSE;
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    IoTarget->TargetStarted = TRUE;
    return STATUS_SUCCESS;
}

VOID WdfIoTargetPurge(WDFIOTARGET IoTarget, WDF_IO_TARGET_PURGE_IO_ACTION Action)
{
    UNREFERENCED_PARAMETER(Action);
    CHECK(IoTarget != NULL);
    IoTarget->TargetStarted = FALSE;
    InterlockedIncrement(&gMock.TargetPurgeCalls);
}

PDEVICE_OBJECT WdfIoTargetWdmGetTargetDeviceObject(WDFIOTARGET IoTarget)
{
    UNREFERENCED_PARAMETER(IoTarget);
    return &gMock.DummyDeviceObject;
}

NTSTATUS WdfWaitLockCreate(PWDF_OBJECT_ATTRIBUTES LockAttributes, WDFWAITLOCK *Lock)
{
    MOCK_OBJECT *o = AllocObj(OBJ_WAITLOCK, LockAttributes ? LockAttributes->ParentObject : NULL, 0);
    CHECK(pthread_mutex_init(&o->SpinLock, NULL) == 0);
    *Lock = o;
    return STATUS_SUCCESS;
}

NTSTATUS WdfWaitLockAcquire(WDFWAITLOCK Lock, LARGE_INTEGER *Timeout)
{
    UNREFERENCED_PARAMETER(Timeout);
    CHECK(Lock != NULL);
    pthread_mutex_lock(&gMock.LockPause.Lock);
    if (gMock.LockPause.Armed && gMock.LockPause.TargetLock == Lock) {
        gMock.LockPause.Armed = FALSE;
        gMock.LockPause.Paused = TRUE;
        pthread_cond_broadcast(&gMock.LockPause.Cond);
        while (!gMock.LockPause.AllowProceed) {
            pthread_cond_wait(&gMock.LockPause.Cond, &gMock.LockPause.Lock);
        }
    }
    pthread_mutex_unlock(&gMock.LockPause.Lock);
    CHECK(pthread_mutex_lock(&Lock->SpinLock) == 0);
    return STATUS_SUCCESS;
}

VOID WdfWaitLockRelease(WDFWAITLOCK Lock)
{
    CHECK(Lock != NULL);
    CHECK(pthread_mutex_unlock(&Lock->SpinLock) == 0);
}

VOID WdfObjectReference(WDFOBJECT Handle)
{
    CHECK(Handle != NULL);
    MockAddRef(Handle);
}

VOID WdfObjectDereference(WDFOBJECT Handle)
{
    CHECK(Handle != NULL);
    MockRelease(Handle);
}

ULONGLONG KeQueryInterruptTime(VOID)
{
    return gMock.InterruptTime;
}

NTSTATUS WdfRequestRetrieveInputBuffer(
    WDFREQUEST Request,
    SIZE_T MinimumRequiredLength,
    PVOID *Buffer,
    SIZE_T *Length)
{
    CHECK(Request != NULL && Buffer != NULL);
    if (Request->InputBuffer == NULL || Request->InputBufferLen < MinimumRequiredLength) {
        return STATUS_INVALID_PARAMETER;
    }
    *Buffer = Request->InputBuffer;
    if (Length != NULL) {
        *Length = Request->InputBufferLen;
    }
    return STATUS_SUCCESS;
}

NTSTATUS WdfRequestRetrieveOutputBuffer(
    WDFREQUEST Request,
    SIZE_T MinimumRequiredSize,
    PVOID *Buffer,
    SIZE_T *Length)
{
    CHECK(Request != NULL && Buffer != NULL);
    if (Request->OutputBuffer == NULL || Request->OutputBufferLen < MinimumRequiredSize) {
        return STATUS_INVALID_PARAMETER;
    }
    *Buffer = Request->OutputBuffer;
    if (Length != NULL) {
        *Length = Request->OutputBufferLen;
    }
    return STATUS_SUCCESS;
}

VOID WdfRequestCompleteWithInformation(WDFREQUEST Request, NTSTATUS Status, SIZE_T Information)
{
    CHECK(Request != NULL);
    Request->Status = Status;
    Request->Information = Information;
    Request->Completed = TRUE;
}

WDFDEVICE WdfIoQueueGetDevice(WDFQUEUE Queue)
{
    CHECK(Queue != NULL);
    return Queue->Parent;
}

NTSTATUS WdfIoQueueCreate(
    WDFDEVICE Device,
    PWDF_IO_QUEUE_CONFIG Config,
    PWDF_OBJECT_ATTRIBUTES QueueAttributes,
    WDFQUEUE *Queue)
{
    UNREFERENCED_PARAMETER(Config);
    UNREFERENCED_PARAMETER(QueueAttributes);
    MOCK_OBJECT *o = AllocObj(OBJ_QUEUE, Device, 0);
    if (Queue != NULL) {
        *Queue = o;
    }
    return STATUS_SUCCESS;
}

PWDFDEVICE_INIT WdfControlDeviceInitAllocate(WDFDRIVER Driver, PCUNICODE_STRING SDDLString)
{
    UNREFERENCED_PARAMETER(Driver);
    UNREFERENCED_PARAMETER(SDDLString);
    return AllocObj(OBJ_DEVICE, NULL, 0);
}

NTSTATUS WdfDeviceInitAssignName(PWDFDEVICE_INIT DeviceInit, PCUNICODE_STRING DeviceName)
{
    UNREFERENCED_PARAMETER(DeviceInit);
    UNREFERENCED_PARAMETER(DeviceName);
    return STATUS_SUCCESS;
}

VOID WdfDeviceInitFree(PWDFDEVICE_INIT DeviceInit)
{
    if (DeviceInit != NULL) {
        MockRelease(DeviceInit);
    }
}

VOID WdfDeviceInitSetFileObjectConfig(
    PWDFDEVICE_INIT DeviceInit,
    PWDF_FILEOBJECT_CONFIG FileObjectConfig,
    PWDF_OBJECT_ATTRIBUTES FileObjectAttributes)
{
    UNREFERENCED_PARAMETER(DeviceInit);
    UNREFERENCED_PARAMETER(FileObjectConfig);
    UNREFERENCED_PARAMETER(FileObjectAttributes);
}

NTSTATUS WdfDeviceCreateSymbolicLink(WDFDEVICE Device, PCUNICODE_STRING SymbolicLinkName)
{
    UNREFERENCED_PARAMETER(Device);
    UNREFERENCED_PARAMETER(SymbolicLinkName);
    return STATUS_SUCCESS;
}

VOID WdfControlFinishInitializing(WDFDEVICE Device)
{
    UNREFERENCED_PARAMETER(Device);
}

WDFDEVICE WdfFileObjectGetDevice(WDFFILEOBJECT FileObject)
{
    CHECK(FileObject != NULL);
    return FileObject->Parent;
}

PIO_WORKITEM IoAllocateWorkItem(PDEVICE_OBJECT DeviceObject)
{
    PIO_WORKITEM wi = (PIO_WORKITEM)calloc(1, sizeof(struct _IO_WORKITEM));
    CHECK(wi != NULL);
    wi->DeviceObject = DeviceObject;
    return wi;
}

VOID IoQueueWorkItem(
    PIO_WORKITEM IoWorkItem,
    PIO_WORKITEM_ROUTINE WorkerRoutine,
    WORK_QUEUE_TYPE QueueType,
    PVOID Context)
{
    UNREFERENCED_PARAMETER(QueueType);
    CHECK(IoWorkItem != NULL && WorkerRoutine != NULL);
    CHECK(gMock.PendingWorkItemCount < (LONG)(sizeof(gMock.PendingWorkItems) / sizeof(gMock.PendingWorkItems[0])));
    IoWorkItem->Routine = WorkerRoutine;
    IoWorkItem->Context = Context;
    gMock.PendingWorkItems[gMock.PendingWorkItemCount++] = IoWorkItem;
}

VOID IoFreeWorkItem(PIO_WORKITEM IoWorkItem)
{
    free(IoWorkItem);
}

static VOID DrainIoWorkItems(VOID)
{
    while (gMock.PendingWorkItemCount > 0) {
        PIO_WORKITEM wi = gMock.PendingWorkItems[0];
        memmove(&gMock.PendingWorkItems[0], &gMock.PendingWorkItems[1],
            (size_t)(gMock.PendingWorkItemCount - 1) * sizeof(PIO_WORKITEM));
        gMock.PendingWorkItemCount--;
        wi->Routine(wi->DeviceObject, wi->Context);
    }
}

PDEVICE_OBJECT WdfDeviceWdmGetPhysicalDevice(WDFDEVICE Device)
{
    UNREFERENCED_PARAMETER(Device);
    return &gMock.DummyPdo;
}

VOID ObReferenceObject(PVOID Object)
{
    UNREFERENCED_PARAMETER(Object);
}

VOID ObDereferenceObject(PVOID Object)
{
    UNREFERENCED_PARAMETER(Object);
}

NTSTATUS IoSetDevicePropertyData(
    PDEVICE_OBJECT Pdo,
    const VOID *PropertyKey,
    ULONG Lcid,
    ULONG Flags,
    ULONG Type,
    ULONG Size,
    PVOID Data)
{
    UNREFERENCED_PARAMETER(Pdo);
    UNREFERENCED_PARAMETER(PropertyKey);
    UNREFERENCED_PARAMETER(Lcid);
    UNREFERENCED_PARAMETER(Flags);
    UNREFERENCED_PARAMETER(Type);
    UNREFERENCED_PARAMETER(Size);
    UNREFERENCED_PARAMETER(Data);
    InterlockedIncrement(&gMock.PropertyWriteCalls);
    return STATUS_SUCCESS;
}

/* Stubs for other AmtPtpHidFilter translation units referenced by Device.c / ControlDevice.c */
NTSTATUS PtpFilterDetourWindowsHIDStack(WDFDEVICE Device)
{
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(Device);
    ctx->IsHidIoDetourCompleted = TRUE;
    ctx->HidIoTarget = AllocObj(OBJ_TARGET, Device, 0);
    ctx->HidIoTarget->TargetStarted = TRUE;
    return STATUS_SUCCESS;
}

NTSTATUS PtpFilterIoQueueInitialize(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); return STATUS_SUCCESS; }
VOID PtpFilterReadSettings(PDRIVER_CONTEXT c)
{
    LONG readSequence = PtpFilterBeginSettingsRead(c);
    PTP_SETTINGS_SNAPSHOT snapshot;
    memset(&snapshot, 0, sizeof(snapshot));
    snapshot.StopPressure = 0xffffffff;
    snapshot.StopSize = 0xffffffff;
    snapshot.IgnoreNearFingers = TRUE;
    snapshot.FeedbackClick = __atomic_load_n(&gMock.RegistryFeedbackClick, __ATOMIC_SEQ_CST);
    snapshot.FeedbackRelease = __atomic_load_n(&gMock.RegistryFeedbackRelease, __ATOMIC_SEQ_CST);
    snapshot.ThreeFingerDrag = __atomic_load_n(&gMock.RegistryThreeFingerDrag, __ATOMIC_SEQ_CST);
    snapshot.ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
    (void)PtpFilterPublishSettingsSnapshot(c, readSequence, &snapshot);
}
ULONG PtpFilterReadSettingValue(PWCHAR SettingName, ULONG DefaultValue)
{
    UNREFERENCED_PARAMETER(SettingName);
    return DefaultValue;
}

static WDFDEVICE CreateTestDevice(VOID)
{
    InitMockOnce();
    WDFDRIVER drv = AllocObj(OBJ_DRIVER, NULL, sizeof(DRIVER_CONTEXT));
    PDRIVER_CONTEXT drvCtx = PtpFilterDriverGetContext(drv);
    CHECK(NT_SUCCESS(WdfWaitLockCreate(NULL, &drvCtx->HapticLock)));
    CHECK(NT_SUCCESS(WdfWaitLockCreate(NULL, &drvCtx->ReloadLock)));
    CHECK(NT_SUCCESS(WdfSpinLockCreate(NULL, &drvCtx->SettingsLock)));
    __atomic_store_n(&gMock.RegistryFeedbackClick, 0x060617UL, __ATOMIC_SEQ_CST);
    __atomic_store_n(&gMock.RegistryFeedbackRelease, PTP_DEFAULT_FEEDBACK_RELEASE, __ATOMIC_SEQ_CST);
    PtpFilterPublishHapticSettings(drvCtx, 0x060617UL, PTP_DEFAULT_FEEDBACK_RELEASE);

    WDFDEVICE dev = AllocObj(OBJ_DEVICE, drv, sizeof(DEVICE_CONTEXT));
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    ctx->Device = dev;
    ctx->WdmDeviceObject = &gMock.DummyDeviceObject;
    ExInitializeRundownProtection(&ctx->HapticRundown);
    ctx->HidReadQueue = AllocObj(OBJ_QUEUE, dev, 0);
    ctx->HidReadBufferLookaside = AllocObj(OBJ_LOOKASIDE, dev, 0);
    ctx->HidTransportRecoveryTimer = AllocObj(OBJ_TIMER, dev, 0);
    ctx->HidTransportRecoveryWorkItem = AllocObj(OBJ_WORKITEM, dev, 0);
    ctx->HapticFeedbackWorkItem = AllocObj(OBJ_WORKITEM, dev, 0);
    ctx->HapticGeneration = 1;
    CHECK(NT_SUCCESS(WdfSpinLockCreate(NULL, &ctx->RecoveryLock)));
    CHECK(NT_SUCCESS(WdfWaitLockCreate(NULL, &ctx->HapticFeedbackLock)));
    ctx->PrevPtpReportAux1.Id = (UINT32)-1;
    ctx->PrevPtpReportAux2.Id = (UINT32)-1;
    CHECK(NT_SUCCESS(WdfSpinLockCreate(NULL, &ctx->InputStateLock)));
    TfdInit(&ctx->ThreeFingerDragState);
    CHECK(NT_SUCCESS(WdfSpinLockCreate(NULL, &ctx->ThreeFingerDragLock)));
    ctx->ThreeFingerDragTimer = AllocObj(OBJ_TIMER, dev, 0);
    ctx->IsSurfaceReportOn = TRUE;
    ctx->IsButtonReportOn = TRUE;
    gMock.ActiveDriver = drv;
    gMock.ActiveDevice = dev;
    gMock.InFlightHead = 0;
    gMock.InFlightTail = 0;
    gMock.InFlightCount = 0;
    gMock.QueuedUpstreamReads = 0;
    return dev;
}

/* Simulates KMDF parent-child teardown when WDFDEVICE is destroyed */
static VOID DestroyTestDevice(WDFDEVICE dev)
{
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    PDRIVER_CONTEXT drvCtx = PtpFilterDriverGetContext(gMock.ActiveDriver);
    CheckPoolIdle(ctx);
    for (ULONG i = 0; i < HID_READ_REQUEST_POOL_SIZE; i++) {
        if (ctx->HidReadRequestPool[i].Memory) {
            CHECK(ctx->HidReadRequestPool[i].Memory->Parent == ctx->HidReadRequestPool[i].Request);
            WdfObjectDelete(ctx->HidReadRequestPool[i].Memory);
        }
        if (ctx->HidReadRequestPool[i].Request) {
            CHECK(ctx->HidReadRequestPool[i].Request->Parent == dev);
            WdfObjectDelete(ctx->HidReadRequestPool[i].Request);
        }
    }
    free(ctx->HidIoTarget);
    free(ctx->HapticIoTarget);
    free(ctx->Battery.Target);
    free(ctx->Battery.Timer);
    if (ctx->Battery.Lock) {
        pthread_mutex_destroy(&ctx->Battery.Lock->SpinLock);
        free(ctx->Battery.Lock);
    }
    free(ctx->HidReadQueue);
    free(ctx->HidReadBufferLookaside);
    free(ctx->HidTransportRecoveryTimer);
    free(ctx->HidTransportRecoveryWorkItem);
    free(ctx->HapticFeedbackWorkItem);
    if (ctx->RecoveryLock) {
        pthread_mutex_destroy(&ctx->RecoveryLock->SpinLock);
        free(ctx->RecoveryLock);
    }
    if (ctx->HapticFeedbackLock) {
        pthread_mutex_destroy(&ctx->HapticFeedbackLock->SpinLock);
        free(ctx->HapticFeedbackLock);
    }
    if (ctx->InputStateLock) {
        pthread_mutex_destroy(&ctx->InputStateLock->SpinLock);
        free(ctx->InputStateLock);
    }
    if (ctx->ThreeFingerDragLock) {
        pthread_mutex_destroy(&ctx->ThreeFingerDragLock->SpinLock);
        free(ctx->ThreeFingerDragLock);
    }
    free(ctx->ThreeFingerDragTimer);
    if (drvCtx->SettingsLock) {
        pthread_mutex_destroy(&drvCtx->SettingsLock->SpinLock);
        free(drvCtx->SettingsLock);
    }
    if (drvCtx->HapticLock) {
        pthread_mutex_destroy(&drvCtx->HapticLock->SpinLock);
        free(drvCtx->HapticLock);
    }
    if (drvCtx->ReloadLock) {
        pthread_mutex_destroy(&drvCtx->ReloadLock->SpinLock);
        free(drvCtx->ReloadLock);
    }
    CHECK(dev->RefCount == 1);
    free(dev->Context);
    free(dev);
    free(gMock.ActiveDriver->Context);
    free(gMock.ActiveDriver);
}

/* Test 1: Delayed completion at steady-state depth 2 (1,250 reports = 10s @ 125 Hz) */
static VOID TestDelayedCompletionSteadyState(VOID)
{
    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(gMock.RequestCreateCalls == 4);
    CHECK(gMock.MemoryCreateCalls == 4);
    for (ULONG i = 0; i < HID_READ_REQUEST_POOL_SIZE; i++) {
        CHECK(ctx->HidReadRequestPool[i].Request != NULL);
        CHECK(ctx->HidReadRequestPool[i].Memory != NULL);
        CHECK(ctx->HidReadRequestPool[i].Request->Parent == dev);
        CHECK(ctx->HidReadRequestPool[i].Memory->Parent == ctx->HidReadRequestPool[i].Request);
    }
    CheckPoolIdle(ctx);

    ResetMockCounters();
    gMock.QueuedUpstreamReads = 2;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(ctx->OutstandingTransportReads == 2);
    CHECK(gMock.InFlightCount == 2);
    CHECK(ctx->HidReadRequestPool[0].OwnerMask == HID_READ_SLOT_COMPLETION_OWNED);
    CHECK(ctx->HidReadRequestPool[1].OwnerMask == HID_READ_SLOT_COMPLETION_OWNED);
    CHECK(ctx->HidReadRequestPool[2].OwnerMask == HID_READ_SLOT_FREE);
    CHECK(ctx->HidReadRequestPool[3].OwnerMask == HID_READ_SLOT_FREE);

    const int totalReports = 1250;
    UCHAR report[4] = { 0x31, 0x00, 0x00, 0x00 };
    for (int iter = 0; iter < totalReports - 2; iter++) {
        WDFREQUEST req = DequeueInFlight();
        CHECK(req != NULL);
        CompleteTransportRequest(req, STATUS_SUCCESS, report, sizeof(report));
        InterlockedIncrement(&gMock.QueuedUpstreamReads);
        PtpFilterInputReplenishTransportRequests(dev);
        CHECK(ctx->OutstandingTransportReads == 2);
        CHECK(gMock.InFlightCount == 2);
    }

    for (int i = 0; i < 2; i++) {
        WDFREQUEST req = DequeueInFlight();
        CHECK(req != NULL);
        CompleteTransportRequest(req, STATUS_SUCCESS, report, sizeof(report));
    }
    CHECK(gMock.InFlightCount == 0);
    CheckPoolIdle(ctx);

    CHECK(gMock.RequestCreateCalls == 0);
    CHECK(gMock.LookasideAllocCalls == 0);
    CHECK(gMock.ObjectDeleteCalls == 0);
    CHECK(gMock.RequestReuseCalls == totalReports);

    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestDelayedCompletionSteadyState\n");
}

/* Test 2: Cross-thread delayed completion racing with WdfRequestSend unwind */
static void *ThreadASender(void *arg)
{
    WDFDEVICE dev = (WDFDEVICE)arg;
    CHECK(PtpFilterInputIssueTransportRequest(dev));
    return NULL;
}

static void *ThreadBCompleter(void *arg)
{
    UNREFERENCED_PARAMETER(arg);
    pthread_mutex_lock(&gMock.Race.Lock);
    while (gMock.Race.PendingReq == NULL) {
        pthread_cond_wait(&gMock.Race.Cond, &gMock.Race.Lock);
    }
    WDFREQUEST req = gMock.Race.PendingReq;
    BOOLEAN cancel = gMock.Race.CancelInsteadOfSuccess;
    pthread_mutex_unlock(&gMock.Race.Lock);

    if (cancel) {
        CompleteTransportRequest(req, STATUS_CANCELLED, NULL, 0);
    } else {
        UCHAR report[4] = { 0x31, 0x00, 0x00, 0x00 };
        CompleteTransportRequest(req, STATUS_SUCCESS, report, sizeof(report));
    }

    pthread_mutex_lock(&gMock.Race.Lock);
    gMock.Race.CompletionDone = TRUE;
    pthread_cond_broadcast(&gMock.Race.Cond);
    pthread_mutex_unlock(&gMock.Race.Lock);
    return NULL;
}

static VOID TestCrossThreadHandoffWhileUnwinding(VOID)
{
    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));

    ResetMockCounters();
    gMock.QueuedUpstreamReads = 2;
    gMock.Race.Enabled = TRUE;

    pthread_t tA, tB;
    CHECK(pthread_create(&tA, NULL, ThreadASender, dev) == 0);
    CHECK(pthread_create(&tB, NULL, ThreadBCompleter, NULL) == 0);

    pthread_mutex_lock(&gMock.Race.Lock);
    while (!gMock.Race.CompletionDone) {
        pthread_cond_wait(&gMock.Race.Cond, &gMock.Race.Lock);
    }
    pthread_mutex_unlock(&gMock.Race.Lock);

    CHECK(__atomic_load_n(&ctx->HidReadRequestPool[0].OwnerMask, __ATOMIC_SEQ_CST) == HID_READ_SLOT_SENDER_OWNED);
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 0);

    gMock.Race.Enabled = FALSE;
    CHECK(PtpFilterInputIssueTransportRequest(dev));
    CHECK(gMock.LastReusedRequest == ctx->HidReadRequestPool[1].Request);
    CHECK(__atomic_load_n(&ctx->HidReadRequestPool[0].OwnerMask, __ATOMIC_SEQ_CST) == HID_READ_SLOT_SENDER_OWNED);
    CHECK(__atomic_load_n(&ctx->HidReadRequestPool[1].OwnerMask, __ATOMIC_SEQ_CST) == HID_READ_SLOT_COMPLETION_OWNED);
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 1);

    pthread_mutex_lock(&gMock.Race.Lock);
    gMock.Race.AllowSendReturn = TRUE;
    pthread_cond_broadcast(&gMock.Race.Cond);
    pthread_mutex_unlock(&gMock.Race.Lock);

    CHECK(pthread_join(tA, NULL) == 0);
    CHECK(pthread_join(tB, NULL) == 0);

    CHECK(__atomic_load_n(&ctx->HidReadRequestPool[0].OwnerMask, __ATOMIC_SEQ_CST) == HID_READ_SLOT_FREE);
    CHECK(__atomic_load_n(&ctx->HidReadRequestPool[1].OwnerMask, __ATOMIC_SEQ_CST) == HID_READ_SLOT_COMPLETION_OWNED);
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 1);

    WDFREQUEST req = DequeueInFlight();
    CHECK(req == ctx->HidReadRequestPool[1].Request);
    UCHAR report[4] = { 0x31, 0x00, 0x00, 0x00 };
    CompleteTransportRequest(req, STATUS_SUCCESS, report, sizeof(report));
    CheckPoolIdle(ctx);
    CHECK(gMock.RequestCreateCalls == 0 && gMock.LookasideAllocCalls == 0 && gMock.ObjectDeleteCalls == 0);

    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestCrossThreadHandoffWhileUnwinding\n");
}

/* Test 3: Inline synchronous completion with re-entrancy and immediate reuse */
static VOID TestInlineCompletionAndImmediateReuse(VOID)
{
    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));

    ResetMockCounters();
    gMock.QueuedUpstreamReads = 1;
    gMock.SyncCompleteInSend = TRUE;
    gMock.ReenterOnUpstreamComplete = TRUE;

    CHECK(PtpFilterInputIssueTransportRequest(dev));
    CHECK(!gMock.SawSlotReusedWhileParsing);
    CHECK(gMock.SawOwnerMaskNonZeroAfterInlineCompletion);
    CHECK(ctx->HidReadRequestPool[0].OwnerMask == HID_READ_SLOT_FREE);
    CHECK(ctx->HidReadRequestPool[1].OwnerMask == HID_READ_SLOT_COMPLETION_OWNED);
    CHECK(ctx->HidReadRequestPool[2].OwnerMask == HID_READ_SLOT_FREE);
    CHECK(ctx->HidReadRequestPool[3].OwnerMask == HID_READ_SLOT_FREE);
    CHECK(ctx->OutstandingTransportReads == 1);
    CHECK(gMock.InFlightCount == 1);

    gMock.SyncCompleteInSend = FALSE;
    CHECK(PtpFilterInputIssueTransportRequest(dev));
    CHECK(gMock.LastReusedRequest == ctx->HidReadRequestPool[0].Request);
    CHECK(ctx->HidReadRequestPool[0].OwnerMask == HID_READ_SLOT_COMPLETION_OWNED);
    CHECK(ctx->HidReadRequestPool[1].OwnerMask == HID_READ_SLOT_COMPLETION_OWNED);
    CHECK(ctx->OutstandingTransportReads == 2);

    UCHAR report[4] = { 0x31, 0x00, 0x00, 0x00 };
    for (int i = 0; i < 2; i++) {
        CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, report, sizeof(report));
    }
    CheckPoolIdle(ctx);

    ResetMockCounters();
    gMock.SyncCompleteInSend = TRUE;
    for (int i = 0; i < 200; i++) {
        gMock.QueuedUpstreamReads = 1;
        gMock.SawOwnerMaskNonZeroAfterInlineCompletion = FALSE;
        CHECK(PtpFilterInputIssueTransportRequest(dev));
        CHECK(gMock.SawOwnerMaskNonZeroAfterInlineCompletion);
        CHECK(gMock.LastReusedRequest == ctx->HidReadRequestPool[0].Request);
        CheckPoolIdle(ctx);
    }
    CHECK(gMock.RequestReuseCalls == 200);
    CHECK(gMock.RequestCreateCalls == 0);
    CHECK(gMock.LookasideAllocCalls == 0);
    CHECK(gMock.ObjectDeleteCalls == 0);

    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestInlineCompletionAndImmediateReuse\n");
}

/* Test 4: Send failure, format failure, and WdfRequestReuse failure (pooled & fallback) */
static VOID TestSendFormatAndReuseFailures(VOID)
{
    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));

    /* Send failure on pooled slot */
    ResetMockCounters();
    gMock.FailRequestSend = TRUE;
    CHECK(!PtpFilterInputIssueTransportRequest(dev));
    CHECK(ctx->DeviceConfigured == FALSE);
    CHECK(gMock.TimerStartCalls == 1);
    CHECK(gMock.ObjectDeleteCalls == 0);
    CheckPoolIdle(ctx);

    /* Recovery after failed send immediately reuses slot 0 */
    ResetMockCounters();
    ctx->DeviceConfigured = TRUE;
    gMock.QueuedUpstreamReads = 1;
    CHECK(PtpFilterInputIssueTransportRequest(dev));
    CHECK(gMock.LastReusedRequest == ctx->HidReadRequestPool[0].Request);
    CHECK(ctx->HidReadRequestPool[0].OwnerMask == HID_READ_SLOT_COMPLETION_OWNED);
    CHECK(ctx->OutstandingTransportReads == 1);
    UCHAR report[4] = { 0x31, 0x00, 0x00, 0x00 };
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, report, sizeof(report));
    CheckPoolIdle(ctx);

    /* Format failure on pooled slot */
    ResetMockCounters();
    gMock.FailFormatIoctl = TRUE;
    CHECK(!PtpFilterInputIssueTransportRequest(dev));
    CHECK(gMock.DeviceSetFailedCalls == 1);
    CHECK(gMock.ObjectDeleteCalls == 0);
    CheckPoolIdle(ctx);

    /* WdfRequestReuse failure falls back cleanly to lookaside */
    ResetMockCounters();
    gMock.FailRequestReuse = TRUE;
    gMock.QueuedUpstreamReads = 1;
    CHECK(PtpFilterInputIssueTransportRequest(dev));
    CHECK(gMock.RequestReuseCalls == 4);
    CHECK(gMock.RequestCreateCalls == 1);
    CHECK(gMock.LookasideAllocCalls == 1);
    CHECK(ctx->OutstandingTransportReads == 1);
    for (ULONG i = 0; i < HID_READ_REQUEST_POOL_SIZE; i++) {
        CHECK(ctx->HidReadRequestPool[i].OwnerMask == HID_READ_SLOT_FREE);
    }
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, report, sizeof(report));
    CHECK(gMock.ObjectDeleteCalls == 2);
    CheckPoolIdle(ctx);

    /* Send failure on fallback path deletes both request and memory */
    ResetMockCounters();
    gMock.FailRequestReuse = TRUE;
    gMock.FailRequestSend = TRUE;
    CHECK(!PtpFilterInputIssueTransportRequest(dev));
    CHECK(gMock.ObjectDeleteCalls == 2);
    CheckPoolIdle(ctx);

    /* Format failure on fallback path deletes both request and memory */
    ResetMockCounters();
    ctx->DeviceConfigured = TRUE;
    gMock.FailRequestReuse = TRUE;
    gMock.FailFormatIoctl = TRUE;
    CHECK(!PtpFilterInputIssueTransportRequest(dev));
    CHECK(gMock.ObjectDeleteCalls == 2);
    CheckPoolIdle(ctx);

    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestSendFormatAndReuseFailures\n");
}

/* Test 5: Cancellation during device removal (pooled + fallback + unwind race) */
static VOID TestCancellationDuringRemoval(VOID)
{
    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));

    ResetMockCounters();
    gMock.QueuedUpstreamReads = 6;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(ctx->OutstandingTransportReads == 6);
    CHECK(gMock.InFlightCount == 6);
    CHECK(gMock.RequestReuseCalls == 4);
    CHECK(gMock.RequestCreateCalls == 2);
    CHECK(gMock.LookasideAllocCalls == 2);
    for (ULONG i = 0; i < HID_READ_REQUEST_POOL_SIZE; i++) {
        CHECK(ctx->HidReadRequestPool[i].OwnerMask == HID_READ_SLOT_COMPLETION_OWNED);
    }

    CHECK(NT_SUCCESS(PtpFilterDeviceD0Exit(dev, WdfPowerDeviceD3Final)));
    CHECK(ctx->DeviceConfigured == FALSE);
    CHECK(gMock.QueuedUpstreamReads == 0);

    for (int i = 0; i < 6; i++) {
        WDFREQUEST req = DequeueInFlight();
        CHECK(req != NULL);
        CompleteTransportRequest(req, STATUS_CANCELLED, NULL, 0);
    }
    CHECK(gMock.ObjectDeleteCalls == 4);
    CHECK(gMock.WorkItemEnqueueCalls == 0);
    CheckPoolIdle(ctx);

    LONG sendsBefore = gMock.RequestSendCalls;
    PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);
    CHECK(gMock.RequestSendCalls == sendsBefore);
    CheckPoolIdle(ctx);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);

    /* Cancellation racing with WdfRequestSend unwinding on another thread */
    ResetMockCounters();
    dev = CreateTestDevice();
    ctx = PtpFilterGetContext(dev);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));

    ResetMockCounters();
    gMock.QueuedUpstreamReads = 1;
    gMock.Race.Enabled = TRUE;
    gMock.Race.CancelInsteadOfSuccess = TRUE;

    pthread_t tA, tB;
    CHECK(pthread_create(&tA, NULL, ThreadASender, dev) == 0);
    CHECK(pthread_create(&tB, NULL, ThreadBCompleter, NULL) == 0);

    pthread_mutex_lock(&gMock.Race.Lock);
    while (!gMock.Race.CompletionDone) {
        pthread_cond_wait(&gMock.Race.Cond, &gMock.Race.Lock);
    }
    pthread_mutex_unlock(&gMock.Race.Lock);

    CHECK(__atomic_load_n(&ctx->HidReadRequestPool[0].OwnerMask, __ATOMIC_SEQ_CST) == HID_READ_SLOT_SENDER_OWNED);
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 0);

    pthread_mutex_lock(&gMock.Race.Lock);
    gMock.Race.AllowSendReturn = TRUE;
    pthread_cond_broadcast(&gMock.Race.Cond);
    pthread_mutex_unlock(&gMock.Race.Lock);

    CHECK(pthread_join(tA, NULL) == 0);
    CHECK(pthread_join(tB, NULL) == 0);

    CheckPoolIdle(ctx);
    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestCancellationDuringRemoval\n");
}

/* Test 6: Partial (2/4, 3/4) and zero (0/4) pool allocation fallback */
static VOID TestPartialPoolAllocation(VOID)
{
    UCHAR report[4] = { 0x31, 0x00, 0x00, 0x00 };

    /* 2/4 slots: WdfMemoryCreate fails on slot 2 -> slot 2's request deleted */
    ResetMockCounters();
    gMock.FailMemoryCreateAfter = 2;
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(ctx->HidReadRequestPool[0].Request != NULL && ctx->HidReadRequestPool[0].Memory != NULL);
    CHECK(ctx->HidReadRequestPool[1].Request != NULL && ctx->HidReadRequestPool[1].Memory != NULL);
    CHECK(ctx->HidReadRequestPool[2].Request == NULL && ctx->HidReadRequestPool[2].Memory == NULL);
    CHECK(ctx->HidReadRequestPool[3].Request == NULL && ctx->HidReadRequestPool[3].Memory == NULL);
    CHECK(gMock.ObjectDeleteCalls == 1);
    CheckPoolIdle(ctx);

    ResetMockCounters();
    gMock.QueuedUpstreamReads = 3;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(ctx->OutstandingTransportReads == 3);
    CHECK(gMock.RequestReuseCalls == 2);
    CHECK(gMock.RequestCreateCalls == 1);
    CHECK(gMock.LookasideAllocCalls == 1);
    CHECK(ctx->HidReadRequestPool[0].OwnerMask == HID_READ_SLOT_COMPLETION_OWNED);
    CHECK(ctx->HidReadRequestPool[1].OwnerMask == HID_READ_SLOT_COMPLETION_OWNED);
    CHECK(ctx->HidReadRequestPool[2].OwnerMask == HID_READ_SLOT_FREE);
    CHECK(ctx->HidReadRequestPool[3].OwnerMask == HID_READ_SLOT_FREE);
    for (int i = 0; i < 3; i++) {
        CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, report, sizeof(report));
    }
    CHECK(gMock.ObjectDeleteCalls == 2);
    CheckPoolIdle(ctx);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);

    /* 3/4 slots: WdfRequestCreate fails on slot 3 */
    ResetMockCounters();
    gMock.FailRequestCreateAfter = 3;
    dev = CreateTestDevice();
    ctx = PtpFilterGetContext(dev);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(ctx->HidReadRequestPool[2].Request != NULL && ctx->HidReadRequestPool[3].Request == NULL);
    CheckPoolIdle(ctx);

    ResetMockCounters();
    gMock.QueuedUpstreamReads = 4;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(ctx->OutstandingTransportReads == 4);
    CHECK(gMock.RequestReuseCalls == 3);
    CHECK(gMock.RequestCreateCalls == 1);
    CHECK(gMock.LookasideAllocCalls == 1);
    CHECK(ctx->HidReadRequestPool[0].OwnerMask == HID_READ_SLOT_COMPLETION_OWNED);
    CHECK(ctx->HidReadRequestPool[1].OwnerMask == HID_READ_SLOT_COMPLETION_OWNED);
    CHECK(ctx->HidReadRequestPool[2].OwnerMask == HID_READ_SLOT_COMPLETION_OWNED);
    CHECK(ctx->HidReadRequestPool[3].OwnerMask == HID_READ_SLOT_FREE);
    for (int i = 0; i < 4; i++) {
        CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, report, sizeof(report));
    }
    CHECK(gMock.ObjectDeleteCalls == 2);
    CheckPoolIdle(ctx);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);

    /* 0/4 slots: WdfRequestCreate fails on slot 0 */
    ResetMockCounters();
    gMock.FailRequestCreateAfter = 0;
    dev = CreateTestDevice();
    ctx = PtpFilterGetContext(dev);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    for (ULONG i = 0; i < HID_READ_REQUEST_POOL_SIZE; i++) {
        CHECK(ctx->HidReadRequestPool[i].Request == NULL);
    }
    CheckPoolIdle(ctx);

    ResetMockCounters();
    gMock.QueuedUpstreamReads = 2;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(ctx->OutstandingTransportReads == 2);
    CHECK(gMock.RequestReuseCalls == 0);
    CHECK(gMock.RequestCreateCalls == 2 && gMock.LookasideAllocCalls == 2);
    for (ULONG i = 0; i < HID_READ_REQUEST_POOL_SIZE; i++) {
        CHECK(ctx->HidReadRequestPool[i].OwnerMask == HID_READ_SLOT_FREE);
    }
    for (int i = 0; i < 2; i++) {
        CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, report, sizeof(report));
    }
    CHECK(gMock.ObjectDeleteCalls == 4);
    CheckPoolIdle(ctx);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestPartialPoolAllocation\n");
}

/* Test 7: Multi-threaded concurrent issue + completion stress test */
static volatile LONG gStressStop = 0;
static WDFDEVICE gStressDev = NULL;

static void *StressProducer(void *arg)
{
    UNREFERENCED_PARAMETER(arg);
    for (int i = 0; i < 4000; i++) {
        CHECK(PtpFilterInputIssueTransportRequest(gStressDev));
    }
    return NULL;
}

static LONG GetInFlightCount(VOID)
{
    pthread_mutex_lock(&gMock.InFlightLock);
    LONG c = gMock.InFlightCount;
    pthread_mutex_unlock(&gMock.InFlightLock);
    return c;
}

static void *StressConsumer(void *arg)
{
    UNREFERENCED_PARAMETER(arg);
    while (!__atomic_load_n(&gStressStop, __ATOMIC_SEQ_CST) || GetInFlightCount() > 0) {
        WDFREQUEST req = DequeueInFlight();
        if (req != NULL) {
            CompleteTransportRequest(req, STATUS_CANCELLED, NULL, 0);
        }
    }
    return NULL;
}

static VOID TestMultithreadedIssueAndCompletionStress(VOID)
{
    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));

    ResetMockCounters();
    gStressDev = dev;
    __atomic_store_n(&gStressStop, 0, __ATOMIC_SEQ_CST);

    pthread_t producers[4], consumers[4];
    for (int i = 0; i < 4; i++) {
        CHECK(pthread_create(&consumers[i], NULL, StressConsumer, NULL) == 0);
    }
    for (int i = 0; i < 4; i++) {
        CHECK(pthread_create(&producers[i], NULL, StressProducer, NULL) == 0);
    }
    for (int i = 0; i < 4; i++) {
        CHECK(pthread_join(producers[i], NULL) == 0);
    }
    __atomic_store_n(&gStressStop, 1, __ATOMIC_SEQ_CST);
    for (int i = 0; i < 4; i++) {
        CHECK(pthread_join(consumers[i], NULL) == 0);
    }

    UCHAR report[4] = { 0x31, 0x00, 0x00, 0x00 };
    WDFREQUEST req;
    while ((req = DequeueInFlight()) != NULL) {
        CompleteTransportRequest(req, STATUS_SUCCESS, report, sizeof(report));
    }

    CheckPoolIdle(ctx);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestMultithreadedIssueAndCompletionStress\n");
}

/* Test 8: Haptic feedback failure-after-click retry and suspend-during-write epoch races */
static NTSTATUS FailReleaseReportHook(WDFDEVICE dev, UCHAR reportId, UCHAR subCmd)
{
    UNREFERENCED_PARAMETER(dev);
    if (reportId == 0xF2 && subCmd == 0x23) {
        return STATUS_IO_TIMEOUT;
    }
    return STATUS_SUCCESS;
}

static NTSTATUS SuspendDuringReleaseWriteHook(WDFDEVICE dev, UCHAR reportId, UCHAR subCmd)
{
    if (reportId == 0xF2 && subCmd == 0x23) {
        CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    }
    return STATUS_SUCCESS;
}

static NTSTATUS SuspendDuringClickWriteHook(WDFDEVICE dev, UCHAR reportId, UCHAR subCmd)
{
    if (reportId == 0xF2 && subCmd == 0x22) {
        CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    }
    return STATUS_SUCCESS;
}

static VOID TestHapticFeedbackFailureAfterClickAndSuspendRaces(VOID)
{
    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK((ctx->PowerEpoch & 1) == 1);
    CHECK(ctx->HapticFeedbackEnabled == TRUE);

    /* Case A: Failure after click in the same epoch -> retry skips click and sends only release */
    ResetMockCounters();
    gMock.OnSyncFeatureReport = FailReleaseReportHook;
    LONG genBefore = ctx->HapticGeneration;
    NTSTATUS status = PtpFilterSetHapticFeedback(dev, 0x060617, 0x010105);
    CHECK(status == STATUS_IO_TIMEOUT);
    CHECK(gMock.ClickFeatureReportCalls == 1);
    CHECK(gMock.ReleaseFeatureReportCalls == 1);
    CHECK(ctx->AppliedFeedbackClick == 0x060617);
    CHECK(ctx->AppliedFeedbackClickGeneration == genBefore);
    CHECK(ctx->AppliedFeedbackReleaseGeneration != genBefore);

    ResetMockCounters();
    status = PtpFilterSetHapticFeedback(dev, 0x060617, 0x010105);
    CHECK(status == STATUS_SUCCESS);
    CHECK(gMock.ClickFeatureReportCalls == 0);
    CHECK(gMock.ReleaseFeatureReportCalls == 1);
    CHECK(ctx->AppliedFeedbackRelease == 0x010105);
    CHECK(ctx->AppliedFeedbackReleaseGeneration == genBefore);

    ResetMockCounters();
    status = PtpFilterSetHapticFeedback(dev, 0x060617, 0x010105);
    CHECK(status == STATUS_SUCCESS);
    CHECK(gMock.ClickFeatureReportCalls == 0);
    CHECK(gMock.ReleaseFeatureReportCalls == 0);

    /* Case B: Suspend during release write (transport returns STATUS_SUCCESS) must NOT return STATUS_SUCCESS */
    ResetMockCounters();
    gMock.OnSyncFeatureReport = SuspendDuringReleaseWriteHook;
    LONG prevEpoch = ctx->PowerEpoch;
    status = PtpFilterSetHapticFeedback(dev, 0x080820, 0x020208);
    CHECK(status == STATUS_DEVICE_NOT_READY);
    CHECK(gMock.ClickFeatureReportCalls == 1);
    CHECK(gMock.ReleaseFeatureReportCalls == 1);
    CHECK(ctx->PowerEpoch != prevEpoch);
    CHECK((ctx->PowerEpoch & 1) == 0);

    /* After resume into a new epoch, both click and release must be re-applied */
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    CHECK((ctx->PowerEpoch & 1) == 1);
    ResetMockCounters();
    status = PtpFilterSetHapticFeedback(dev, 0x080820, 0x020208);
    CHECK(status == STATUS_SUCCESS);
    CHECK(gMock.ClickFeatureReportCalls == 1);
    CHECK(gMock.ReleaseFeatureReportCalls == 1);

    /* Case C: Suspend during click write (transport returns STATUS_SUCCESS) must abort before release */
    ResetMockCounters();
    gMock.OnSyncFeatureReport = SuspendDuringClickWriteHook;
    status = PtpFilterSetHapticFeedback(dev, 0x090925, 0x030309);
    CHECK(status == STATUS_DEVICE_NOT_READY);
    CHECK(gMock.ClickFeatureReportCalls == 1);
    CHECK(gMock.ReleaseFeatureReportCalls == 0);
    CHECK((ctx->PowerEpoch & 1) == 0);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    ResetMockCounters();
    status = PtpFilterSetHapticFeedback(dev, 0x090925, 0x030309);
    CHECK(status == STATUS_SUCCESS);
    CHECK(gMock.ClickFeatureReportCalls == 1);
    CHECK(gMock.ReleaseFeatureReportCalls == 1);

    /* Case D: Failure after click followed by suspend/resume re-applies both click and release */
    ResetMockCounters();
    gMock.OnSyncFeatureReport = FailReleaseReportHook;
    status = PtpFilterSetHapticFeedback(dev, 0x0A0A30, 0x04040A);
    CHECK(status == STATUS_IO_TIMEOUT);
    CHECK(gMock.ClickFeatureReportCalls == 1);
    CHECK(gMock.ReleaseFeatureReportCalls == 1);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    ResetMockCounters();
    status = PtpFilterSetHapticFeedback(dev, 0x0A0A30, 0x04040A);
    CHECK(status == STATUS_SUCCESS);
    CHECK(gMock.ClickFeatureReportCalls == 1);
    CHECK(gMock.ReleaseFeatureReportCalls == 1);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestHapticFeedbackFailureAfterClickAndSuspendRaces\n");
}

/* Test 9: Haptic target restart failure serves fresh battery sample, rejects
 * actuation, and then resumes successfully on subsequent restart. */
static NTSTATUS SendControlIoctl(
    WDFQUEUE controlQueue,
    ULONG ioctl,
    PVOID inBuf,
    SIZE_T inLen,
    PVOID outBuf,
    SIZE_T outLen,
    SIZE_T *bytesReturned)
{
    MOCK_OBJECT req;
    memset(&req, 0, sizeof(req));
    req.Type = OBJ_REQUEST;
    req.RefCount = 1;
    req.InputBuffer = inBuf;
    req.InputBufferLen = inLen;
    req.OutputBuffer = outBuf;
    req.OutputBufferLen = outLen;

    PtpFilterEvtIoDeviceControl(controlQueue, &req, outLen, inLen, ioctl);
    CHECK(req.Completed);
    if (bytesReturned != NULL) {
        *bytesReturned = req.Information;
    }
    return req.Status;
}

static NTSTATUS SendBatteryDeviceIoctl(
    WDFQUEUE batteryQueue,
    ULONG ioctl,
    PVOID inBuf,
    SIZE_T inLen,
    PVOID outBuf,
    SIZE_T outLen,
    SIZE_T *bytesReturned)
{
    MOCK_OBJECT req;
    memset(&req, 0, sizeof(req));
    req.Type = OBJ_REQUEST;
    req.RefCount = 1;
    req.InputBuffer = inBuf;
    req.InputBufferLen = inLen;
    req.OutputBuffer = outBuf;
    req.OutputBufferLen = outLen;

    PtpFilterEvtIoBatteryDeviceControl(batteryQueue, &req, outLen, inLen, ioctl);
    CHECK(req.Completed);
    if (bytesReturned != NULL) {
        *bytesReturned = req.Information;
    }
    return req.Status;
}

static VOID SampleBatteryReport(PDEVICE_CONTEXT ctx, UCHAR level)
{
    UCHAR report[3] = { 0x90, 0x00, level };
    CHECK(ctx->Battery.Timer != NULL && ctx->Battery.Timer->TimerCb != NULL);
    ctx->Battery.Timer->TimerCb(ctx->Battery.Timer);
    CHECK(gMock.PendingBatteryReq != NULL);
    WDFREQUEST req = gMock.PendingBatteryReq;
    gMock.PendingBatteryReq = NULL;
    CompleteTransportRequest(req, STATUS_SUCCESS, report, sizeof(report));
    DrainIoWorkItems();
    CHECK(ctx->Battery.Busy == 0);
}

static VOID TestHapticTargetRestartFailureBatteryAndRecovery(VOID)
{
    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    PDRIVER_CONTEXT drvCtx = PtpFilterDriverGetContext(gMock.ActiveDriver);

    WDFDEVICE controlDev = AllocObj(OBJ_DEVICE, gMock.ActiveDriver, 0);
    WDFQUEUE controlQueue = AllocObj(OBJ_QUEUE, controlDev, 0);
    WDFDEVICE batteryDev = AllocObj(OBJ_DEVICE, gMock.ActiveDriver, 0);
    WDFQUEUE batteryQueue = AllocObj(OBJ_QUEUE, batteryDev, 0);

    /* Initial start: both battery and haptic targets initialize and publish. */
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(ctx->HapticIoTarget != NULL && ctx->HapticIoTarget->TargetStarted);
    CHECK(ctx->Battery.Target != NULL && ctx->Battery.Target->TargetStarted);
    CHECK(ctx->Battery.Timer != NULL);
    CHECK(drvCtx->HapticTrackpad == dev);
    CHECK(drvCtx->BatteryTrackpad == dev);
    CHECK((ctx->Battery.Epoch & 1) == 1);

    /* Baseline actuation and battery sample in epoch 1 (both control and read-only battery devices). */
    ULONG batteryOut = 0;
    SIZE_T bytesReturned = 0;
    SampleBatteryReport(ctx, 80);
    CHECK(SendControlIoctl(controlQueue, IOCTL_PTPFILTER_GET_BATTERY, NULL, 0,
            &batteryOut, sizeof(batteryOut), &bytesReturned) == STATUS_SUCCESS);
    CHECK(bytesReturned == sizeof(ULONG) && batteryOut == 80);

    batteryOut = 0;
    bytesReturned = 0;
    CHECK(SendBatteryDeviceIoctl(batteryQueue, IOCTL_PTPFILTER_GET_BATTERY, NULL, 0,
            &batteryOut, sizeof(batteryOut), &bytesReturned) == STATUS_SUCCESS);
    CHECK(bytesReturned == sizeof(ULONG) && batteryOut == 80);
    CHECK(SendBatteryDeviceIoctl(batteryQueue, IOCTL_PTPFILTER_ACTUATE, NULL, 0,
            NULL, 0, &bytesReturned) == STATUS_INVALID_DEVICE_REQUEST);
    CHECK(bytesReturned == 0);
    CHECK(SendBatteryDeviceIoctl(batteryQueue, IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0,
            NULL, 0, &bytesReturned) == STATUS_INVALID_DEVICE_REQUEST);
    CHECK(bytesReturned == 0);

    CHECK(SendControlIoctl(controlQueue, IOCTL_PTPFILTER_ACTUATE, NULL, 0,
            NULL, 0, NULL) == STATUS_SUCCESS);
    CHECK(gMock.HapticSendCalls == 1);

    /* Suspend: both battery and haptic sources unpublish and purge targets. */
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    CHECK(drvCtx->BatteryTrackpad == NULL);
    CHECK(drvCtx->HapticTrackpad == NULL);
    CHECK((ctx->Battery.Epoch & 1) == 0);
    CHECK(ctx->HapticStopped == 1);
    CHECK(!ctx->HapticIoTarget->TargetStarted);
    CHECK(!ctx->Battery.Target->TargetStarted);
    CHECK(SendControlIoctl(controlQueue, IOCTL_PTPFILTER_GET_BATTERY, NULL, 0,
            &batteryOut, sizeof(batteryOut), &bytesReturned) == STATUS_DEVICE_NOT_CONNECTED);
    CHECK(SendBatteryDeviceIoctl(batteryQueue, IOCTL_PTPFILTER_GET_BATTERY, NULL, 0,
            &batteryOut, sizeof(batteryOut), &bytesReturned) == STATUS_DEVICE_NOT_CONNECTED);
    CHECK(SendControlIoctl(controlQueue, IOCTL_PTPFILTER_ACTUATE, NULL, 0,
            NULL, 0, NULL) == STATUS_DEVICE_NOT_CONNECTED);

    /* Restart with ONLY HapticIoTarget failing WdfIoTargetStart. */
    gMock.FailTargetStartTarget = ctx->HapticIoTarget;
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    CHECK(ctx->DeviceConfigured == TRUE);
    CHECK(drvCtx->HapticTrackpad == NULL);
    CHECK(ctx->HapticStopped == 1);
    CHECK(!ctx->HapticIoTarget->TargetStarted);
    CHECK(drvCtx->BatteryTrackpad == dev);
    CHECK(ctx->Battery.Target->TargetStarted);
    CHECK((ctx->Battery.Epoch & 1) == 1);

    /* Stale battery sample from epoch 1 must not be served in the new epoch. */
    CHECK(SendControlIoctl(controlQueue, IOCTL_PTPFILTER_GET_BATTERY, NULL, 0,
            &batteryOut, sizeof(batteryOut), &bytesReturned) == STATUS_DEVICE_NOT_READY);
    CHECK(SendBatteryDeviceIoctl(batteryQueue, IOCTL_PTPFILTER_GET_BATTERY, NULL, 0,
            &batteryOut, sizeof(batteryOut), &bytesReturned) == STATUS_DEVICE_NOT_READY);

    /* Fresh battery sample in the new epoch is served via both battery paths while actuation stays rejected. */
    SampleBatteryReport(ctx, 67);
    batteryOut = 0;
    bytesReturned = 0;
    CHECK(SendControlIoctl(controlQueue, IOCTL_PTPFILTER_GET_BATTERY, NULL, 0,
            &batteryOut, sizeof(batteryOut), &bytesReturned) == STATUS_SUCCESS);
    CHECK(bytesReturned == sizeof(ULONG) && batteryOut == 67);

    batteryOut = 0;
    bytesReturned = 0;
    CHECK(SendBatteryDeviceIoctl(batteryQueue, IOCTL_PTPFILTER_GET_BATTERY, NULL, 0,
            &batteryOut, sizeof(batteryOut), &bytesReturned) == STATUS_SUCCESS);
    CHECK(bytesReturned == sizeof(ULONG) && batteryOut == 67);

    LONG hapticSendsBefore = gMock.HapticSendCalls;
    CHECK(SendControlIoctl(controlQueue, IOCTL_PTPFILTER_ACTUATE, NULL, 0,
            NULL, 0, NULL) == STATUS_DEVICE_NOT_CONNECTED);
    CHECK(gMock.HapticSendCalls == hapticSendsBefore);

    /* Settings reload must also be rejected without touching any I/O target. */
    LONG clicksBefore = gMock.ClickFeatureReportCalls;
    CHECK(SendControlIoctl(controlQueue, IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0,
            NULL, 0, NULL) == STATUS_DEVICE_NOT_CONNECTED);
    CHECK(gMock.ClickFeatureReportCalls == clicksBefore);

    /* Clear the injected haptic target failure and resume cleanly. */
    gMock.FailTargetStartTarget = NULL;
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    CHECK(drvCtx->HapticTrackpad == dev);
    CHECK(ctx->HapticStopped == 0);
    CHECK(ctx->HapticIoTarget->TargetStarted);
    CHECK(drvCtx->BatteryTrackpad == dev);
    CHECK(ctx->Battery.Target->TargetStarted);

    /* Actuation succeeds after resume (>= 20 ms gap), and an immediate burst is rejected. */
    gMock.InterruptTime += 25ULL * 10000ULL;
    CHECK(SendControlIoctl(controlQueue, IOCTL_PTPFILTER_ACTUATE, NULL, 0,
            NULL, 0, NULL) == STATUS_SUCCESS);
    CHECK(gMock.HapticSendCalls == hapticSendsBefore + 1);
    CHECK(SendControlIoctl(controlQueue, IOCTL_PTPFILTER_ACTUATE, NULL, 0,
            NULL, 0, NULL) == STATUS_DEVICE_BUSY);
    CHECK(gMock.HapticSendCalls == hapticSendsBefore + 1);

    /* Battery sampling also continues working after full resume via both battery paths. */
    SampleBatteryReport(ctx, 66);
    batteryOut = 0;
    bytesReturned = 0;
    CHECK(SendControlIoctl(controlQueue, IOCTL_PTPFILTER_GET_BATTERY, NULL, 0,
            &batteryOut, sizeof(batteryOut), &bytesReturned) == STATUS_SUCCESS);
    CHECK(bytesReturned == sizeof(ULONG) && batteryOut == 66);

    batteryOut = 0;
    bytesReturned = 0;
    CHECK(SendBatteryDeviceIoctl(batteryQueue, IOCTL_PTPFILTER_GET_BATTERY, NULL, 0,
            &batteryOut, sizeof(batteryOut), &bytesReturned) == STATUS_SUCCESS);
    CHECK(bytesReturned == sizeof(ULONG) && batteryOut == 66);

    PtpFilterSelfManagedIoCleanup(dev);
    CHECK(drvCtx->HapticTrackpad == NULL);
    CHECK(drvCtx->BatteryTrackpad == NULL);

    free(batteryQueue);
    free(batteryDev);
    free(controlQueue);
    free(controlDev);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestHapticTargetRestartFailureBatteryAndRecovery\n");
}

/* Test 10: Deferred recovery haptic worker paused before HapticFeedbackLock
 * across a newer successful reload in the same power epoch -> newer pair wins. */
static void *DeferredHapticWorkerThread(void *arg)
{
    WDFWORKITEM workItem = (WDFWORKITEM)arg;
    PtpFilterHapticWorkItemCallback(workItem);
    return NULL;
}

static VOID TestDeferredHapticWorkerPausedBeforeWriteLockAcrossNewerReload(VOID)
{
    const ULONG oldClick = 0x040415UL;
    const ULONG oldRelease = 0x010105UL;
    const ULONG newClick = 0x08081EUL;
    const ULONG newRelease = 0x020218UL;
    const ULONG newerClick = 0x090925UL;
    const ULONG newerRelease = 0x030309UL;

    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    PDRIVER_CONTEXT drvCtx = PtpFilterDriverGetContext(gMock.ActiveDriver);

    WDFDEVICE controlDev = AllocObj(OBJ_DEVICE, gMock.ActiveDriver, 0);
    WDFQUEUE controlQueue = AllocObj(OBJ_QUEUE, controlDev, 0);

    __atomic_store_n(&gMock.RegistryFeedbackClick, oldClick, __ATOMIC_SEQ_CST);
    __atomic_store_n(&gMock.RegistryFeedbackRelease, oldRelease, __ATOMIC_SEQ_CST);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(ctx->VendorID == HID_VID_APPLE_BT);
    CHECK(ctx->ProductID == HID_PID_MAGIC_TRACKPAD_2);
    CHECK(drvCtx->HapticTrackpad == dev);
    LONG epochBefore = ctx->PowerEpoch;
    CHECK((epochBefore & 1) == 1);

    /* Recovery completes with old settings and enqueues HapticFeedbackWorkItem. */
    ResetMockCounters();
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(gMock.WorkItemEnqueueCalls == 1);
    CHECK(__atomic_load_n(&ctx->HapticFeedbackInProgress, __ATOMIC_SEQ_CST) == 1);
    CHECK(ctx->PowerEpoch == epochBefore);
    LONG genAfterRecovery = ctx->HapticGeneration;

    /* Pause the deferred worker right before acquiring HapticFeedbackLock. */
    pthread_mutex_lock(&gMock.LockPause.Lock);
    gMock.LockPause.TargetLock = ctx->HapticFeedbackLock;
    gMock.LockPause.Armed = TRUE;
    gMock.LockPause.Paused = FALSE;
    gMock.LockPause.AllowProceed = FALSE;
    pthread_mutex_unlock(&gMock.LockPause.Lock);

    pthread_t workerThread;
    CHECK(pthread_create(&workerThread, NULL, DeferredHapticWorkerThread, ctx->HapticFeedbackWorkItem) == 0);

    pthread_mutex_lock(&gMock.LockPause.Lock);
    while (!gMock.LockPause.Paused) {
        pthread_cond_wait(&gMock.LockPause.Cond, &gMock.LockPause.Lock);
    }
    pthread_mutex_unlock(&gMock.LockPause.Lock);
    CHECK(__atomic_load_n(&ctx->HapticFeedbackInProgress, __ATOMIC_SEQ_CST) == 0);

    /* While the worker is paused before the write lock, a newer Apply succeeds in the same epoch. */
    __atomic_store_n(&gMock.RegistryFeedbackClick, newClick, __ATOMIC_SEQ_CST);
    __atomic_store_n(&gMock.RegistryFeedbackRelease, newRelease, __ATOMIC_SEQ_CST);
    CHECK(SendControlIoctl(controlQueue, IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0,
            NULL, 0, NULL) == STATUS_SUCCESS);
    CHECK(ctx->PowerEpoch == epochBefore);
    CHECK(ctx->HapticGeneration == genAfterRecovery);
    CHECK(gMock.ClickFeatureReportCalls == 1);
    CHECK(gMock.ReleaseFeatureReportCalls == 1);
    CHECK(__atomic_load_n(&gMock.LastClickSent, __ATOMIC_SEQ_CST) == newClick);
    CHECK(__atomic_load_n(&gMock.LastReleaseSent, __ATOMIC_SEQ_CST) == newRelease);
    CHECK(ctx->AppliedFeedbackClick == newClick);
    CHECK(ctx->AppliedFeedbackRelease == newRelease);

    /* Release the paused worker: it must read the newer coherent pair under the lock,
     * send zero overwriting reports, and leave the newer pair intact. */
    gMock.ClickFeatureReportCalls = 0;
    gMock.ReleaseFeatureReportCalls = 0;
    pthread_mutex_lock(&gMock.LockPause.Lock);
    gMock.LockPause.AllowProceed = TRUE;
    pthread_cond_broadcast(&gMock.LockPause.Cond);
    pthread_mutex_unlock(&gMock.LockPause.Lock);
    CHECK(pthread_join(workerThread, NULL) == 0);

    CHECK(ctx->PowerEpoch == epochBefore);
    CHECK(gMock.ClickFeatureReportCalls == 0);
    CHECK(gMock.ReleaseFeatureReportCalls == 0);
    CHECK(__atomic_load_n(&gMock.LastClickSent, __ATOMIC_SEQ_CST) == newClick);
    CHECK(__atomic_load_n(&gMock.LastReleaseSent, __ATOMIC_SEQ_CST) == newRelease);
    CHECK(ctx->AppliedFeedbackClick == newClick);
    CHECK(ctx->AppliedFeedbackRelease == newRelease);

    /* Sub-case: worker paused before write lock across a newer partial failure (click ok, release fails).
     * When the worker resumes, it must apply ONLY the newer release and never revert to the old pair. */
    ResetMockCounters();
    pthread_mutex_lock(&gMock.LockPause.Lock);
    gMock.LockPause.TargetLock = ctx->HapticFeedbackLock;
    gMock.LockPause.Armed = TRUE;
    gMock.LockPause.Paused = FALSE;
    gMock.LockPause.AllowProceed = FALSE;
    pthread_mutex_unlock(&gMock.LockPause.Lock);

    CHECK(pthread_create(&workerThread, NULL, DeferredHapticWorkerThread, ctx->HapticFeedbackWorkItem) == 0);

    pthread_mutex_lock(&gMock.LockPause.Lock);
    while (!gMock.LockPause.Paused) {
        pthread_cond_wait(&gMock.LockPause.Cond, &gMock.LockPause.Lock);
    }
    pthread_mutex_unlock(&gMock.LockPause.Lock);

    __atomic_store_n(&gMock.RegistryFeedbackClick, newerClick, __ATOMIC_SEQ_CST);
    __atomic_store_n(&gMock.RegistryFeedbackRelease, newerRelease, __ATOMIC_SEQ_CST);
    gMock.OnSyncFeatureReport = FailReleaseReportHook;
    CHECK(SendControlIoctl(controlQueue, IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0,
            NULL, 0, NULL) == STATUS_IO_TIMEOUT);
    CHECK(gMock.ClickFeatureReportCalls == 1);
    CHECK(gMock.ReleaseFeatureReportCalls == 1);
    CHECK(ctx->AppliedFeedbackClick == newerClick);
    CHECK(ctx->AppliedFeedbackRelease == newRelease);

    gMock.OnSyncFeatureReport = NULL;
    gMock.ClickFeatureReportCalls = 0;
    gMock.ReleaseFeatureReportCalls = 0;
    pthread_mutex_lock(&gMock.LockPause.Lock);
    gMock.LockPause.AllowProceed = TRUE;
    pthread_cond_broadcast(&gMock.LockPause.Cond);
    pthread_mutex_unlock(&gMock.LockPause.Lock);
    CHECK(pthread_join(workerThread, NULL) == 0);

    CHECK(gMock.ClickFeatureReportCalls == 0);
    CHECK(gMock.ReleaseFeatureReportCalls == 1);
    CHECK(__atomic_load_n(&gMock.LastClickSent, __ATOMIC_SEQ_CST) == newerClick);
    CHECK(__atomic_load_n(&gMock.LastReleaseSent, __ATOMIC_SEQ_CST) == newerRelease);
    CHECK(ctx->AppliedFeedbackClick == newerClick);
    CHECK(ctx->AppliedFeedbackRelease == newerRelease);

    PtpFilterSelfManagedIoCleanup(dev);
    free(controlQueue);
    free(controlDev);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestDeferredHapticWorkerPausedBeforeWriteLockAcrossNewerReload\n");
}

/* Test 11: Single guarded reload transaction (ReloadLock + HapticLock + HapticRundown
 * + HapticIoTarget): concurrent battery reads succeed during in-flight reload, and
 * suspend purges HapticIoTarget and waits for rundown without cross-epoch writes. */
typedef struct _RELOAD_THREAD_ARGS {
    WDFQUEUE ControlQueue;
    NTSTATUS Status;
} RELOAD_THREAD_ARGS;

static struct {
    pthread_mutex_t Lock;
    pthread_cond_t Cond;
    BOOLEAN InClickWrite;
    BOOLEAN ReleaseWrite;
    BOOLEAN CancelOnRelease;
} gReloadSync;

static NTSTATUS BlockingClickFeatureHook(WDFDEVICE dev, UCHAR reportId, UCHAR subCmd)
{
    UNREFERENCED_PARAMETER(dev);
    if (reportId == 0xF2 && subCmd == 0x22) {
        pthread_mutex_lock(&gReloadSync.Lock);
        gReloadSync.InClickWrite = TRUE;
        pthread_cond_broadcast(&gReloadSync.Cond);
        while (!gReloadSync.ReleaseWrite) {
            pthread_cond_wait(&gReloadSync.Cond, &gReloadSync.Lock);
        }
        BOOLEAN cancelled = gReloadSync.CancelOnRelease;
        pthread_mutex_unlock(&gReloadSync.Lock);
        return cancelled ? STATUS_CANCELLED : STATUS_SUCCESS;
    }
    return STATUS_SUCCESS;
}

static void *ReloadIoctlThread(void *arg)
{
    RELOAD_THREAD_ARGS *args = (RELOAD_THREAD_ARGS *)arg;
    args->Status = SendControlIoctl(args->ControlQueue, IOCTL_PTPFILTER_RELOAD_SETTINGS,
        NULL, 0, NULL, 0, NULL);
    return NULL;
}

static void *SuspendThread(void *arg)
{
    WDFDEVICE dev = (WDFDEVICE)arg;
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    return NULL;
}

static VOID TestGuardedReloadTransactionBatteryAndSuspendCancellation(VOID)
{
    pthread_mutex_init(&gReloadSync.Lock, NULL);
    pthread_cond_init(&gReloadSync.Cond, NULL);
    gReloadSync.InClickWrite = FALSE;
    gReloadSync.ReleaseWrite = FALSE;
    gReloadSync.CancelOnRelease = FALSE;

    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    PDRIVER_CONTEXT drvCtx = PtpFilterDriverGetContext(gMock.ActiveDriver);

    WDFDEVICE controlDev = AllocObj(OBJ_DEVICE, gMock.ActiveDriver, 0);
    WDFQUEUE controlQueue = AllocObj(OBJ_QUEUE, controlDev, 0);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(drvCtx->HapticTrackpad == dev);
    CHECK(ctx->HapticIoTarget != NULL && ctx->HapticIoTarget->TargetStarted);
    SampleBatteryReport(ctx, 73);

    /* Start a reload that blocks inside the click 0xF2 write on HapticIoTarget. */
    __atomic_store_n(&gMock.RegistryFeedbackClick, 0x07071AUL, __ATOMIC_SEQ_CST);
    __atomic_store_n(&gMock.RegistryFeedbackRelease, 0x020212UL, __ATOMIC_SEQ_CST);
    gMock.OnSyncFeatureReport = BlockingClickFeatureHook;

    RELOAD_THREAD_ARGS reloadArgs = { controlQueue, STATUS_UNSUCCESSFUL };
    pthread_t reloadThread;
    CHECK(pthread_create(&reloadThread, NULL, ReloadIoctlThread, &reloadArgs) == 0);

    pthread_mutex_lock(&gReloadSync.Lock);
    while (!gReloadSync.InClickWrite) {
        pthread_cond_wait(&gReloadSync.Cond, &gReloadSync.Lock);
    }
    pthread_mutex_unlock(&gReloadSync.Lock);

    /* Verify reload used the dedicated HapticIoTarget and did NOT hold HapticLock. */
    CHECK(__atomic_load_n(&gMock.LastFeatureReportTarget, __ATOMIC_SEQ_CST) == ctx->HapticIoTarget);
    ULONG batteryOut = 0;
    SIZE_T bytesReturned = 0;
    CHECK(SendControlIoctl(controlQueue, IOCTL_PTPFILTER_GET_BATTERY, NULL, 0,
            &batteryOut, sizeof(batteryOut), &bytesReturned) == STATUS_SUCCESS);
    CHECK(bytesReturned == sizeof(ULONG) && batteryOut == 73);

    /* Launch suspend while reload is in flight: it unpublishes HapticTrackpad, purges
     * HapticIoTarget, and waits on HapticRundown before closing PowerEpoch. */
    LONG epochBeforeSuspend = ctx->PowerEpoch;
    pthread_t suspendThread;
    CHECK(pthread_create(&suspendThread, NULL, SuspendThread, dev) == 0);

    /* Wait until suspend has purged HapticIoTarget. */
    while (__atomic_load_n(&gMock.TargetPurgeCalls, __ATOMIC_SEQ_CST) == 0) {
        struct timespec ts = { 0, 1000000L };
        nanosleep(&ts, NULL);
    }
    CHECK(!ctx->HapticIoTarget->TargetStarted);
    /* PowerEpoch is still odd while HapticRundown is held by the in-flight reload. */
    CHECK(__atomic_load_n(&ctx->PowerEpoch, __ATOMIC_SEQ_CST) == epochBeforeSuspend);

    /* Complete the purged request as STATUS_CANCELLED so reload releases rundown. */
    pthread_mutex_lock(&gReloadSync.Lock);
    gReloadSync.CancelOnRelease = TRUE;
    gReloadSync.ReleaseWrite = TRUE;
    pthread_cond_broadcast(&gReloadSync.Cond);
    pthread_mutex_unlock(&gReloadSync.Lock);

    CHECK(pthread_join(reloadThread, NULL) == 0);
    CHECK(pthread_join(suspendThread, NULL) == 0);
    CHECK(reloadArgs.Status == STATUS_CANCELLED);
    CHECK(gMock.ReleaseFeatureReportCalls == 0);
    CHECK((ctx->PowerEpoch & 1) == 0);
    CHECK(drvCtx->HapticTrackpad == NULL);

    /* After resume, reload succeeds on HapticIoTarget and applies both reports. */
    gMock.OnSyncFeatureReport = NULL;
    ResetMockCounters();
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    CHECK(SendControlIoctl(controlQueue, IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0,
            NULL, 0, NULL) == STATUS_SUCCESS);
    CHECK(__atomic_load_n(&gMock.LastFeatureReportTarget, __ATOMIC_SEQ_CST) == ctx->HapticIoTarget);
    CHECK(gMock.ClickFeatureReportCalls == 1);
    CHECK(gMock.ReleaseFeatureReportCalls == 1);

    PtpFilterSelfManagedIoCleanup(dev);
    free(controlQueue);
    free(controlDev);
    DestroyTestDevice(dev);
    pthread_cond_destroy(&gReloadSync.Cond);
    pthread_mutex_destroy(&gReloadSync.Lock);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestGuardedReloadTransactionBatteryAndSuspendCancellation\n");
}

static size_t BuildMt2BtReportWithCoords(
    UCHAR *buf,
    size_t bufCap,
    UINT32 timestamp,
    UCHAR button,
    const INT *xs,
    const INT *ys,
    size_t count)
{
    size_t totalLen = sizeof(TRACKPAD_REPORT_TYPE5) + count * sizeof(TRACKPAD_FINGER_TYPE5);
    CHECK(totalLen <= bufCap);
    memset(buf, 0, totalLen);

    TRACKPAD_REPORT_TYPE5 *hdr = (TRACKPAD_REPORT_TYPE5 *)buf;
    hdr->ReportId = 0x31;
    hdr->Button = button & 1U;
    hdr->TimestampLow = (UINT8)(timestamp & 0x1FU);
    hdr->TimestampHigh = (UINT16)(timestamp >> 5);

    for (size_t i = 0; i < count; i++) {
        TRACKPAD_FINGER_TYPE5 f;
        memset(&f, 0, sizeof(f));
        f.AbsoluteX = (UINT32)(xs[i] & 0x1FFF);
        f.AbsoluteY = (UINT32)(ys[i] & 0x1FFF);
        f.TouchMajor = 40;
        f.TouchMinor = 30;
        f.Size = 10;
        f.Pressure = 20;
        f.Id = (UCHAR)((i + 1) & 0xFU);
        f.Orientation = 4;
        f.Finger = 2;
        f.State = 4;
        memcpy(buf + sizeof(TRACKPAD_REPORT_TYPE5) + i * sizeof(TRACKPAD_FINGER_TYPE5), &f, sizeof(f));
    }

    return totalLen;
}

/* Test 12: Three-finger drag is immediately released when Bluetooth transport recovery
 * starts, and remains clear across PtpFilterRecoveryTimerCallback before reads resume. */
static VOID TestThreeFingerDragResetOnTransportRecovery(VOID)
{
    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    PDRIVER_CONTEXT drvCtx = PtpFilterDriverGetContext(gMock.ActiveDriver);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    ctx->VendorID = HID_VID_APPLE_BT;
    ctx->X.min = -3678;
    ctx->X.max = 3934;
    ctx->Y.min = -2478;
    ctx->Y.max = 2587;
    drvCtx->ThreeFingerDrag = TRUE;
    drvCtx->ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
    gMock.RegistryThreeFingerDrag = TRUE;
    gMock.CapturePtpReports = TRUE;

    UCHAR pkt[sizeof(TRACKPAD_REPORT_TYPE5) + 3 * sizeof(TRACKPAD_FINGER_TYPE5)];
    INT x3Start[3] = { 0, 100, 200 };
    INT y3Start[3] = { 0, 0, 0 };
    INT x3Moved[3] = { 200, 300, 400 };
    INT y3Moved[3] = { 0, 0, 0 };
    INT x1[1] = { 50 };
    INT y1[1] = { 50 };

    /* Sub-case A: Active drag fails transport read while an upstream HID read is queued. */
    gMock.QueuedUpstreamReads = 3;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(ctx->OutstandingTransportReads == 3);

    size_t len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 10, 0, x3Start, y3Start, 3);
    WDFREQUEST req = DequeueInFlight();
    CHECK(req != NULL);
    CompleteTransportRequest(req, STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_ARMED);
    CHECK(gMock.CapturedPtpReportCount == 1);
    CHECK(gMock.CapturedPtpReports[0].IsButtonClicked == 0);

    len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 20, 0, x3Moved, y3Moved, 3);
    req = DequeueInFlight();
    CHECK(req != NULL);
    CompleteTransportRequest(req, STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(gMock.CapturedPtpReportCount == 2);
    CHECK(gMock.CapturedPtpReports[1].ContactCount == 1);
    CHECK(gMock.CapturedPtpReports[1].IsButtonClicked == 1);

    /* Fail the remaining in-flight transport read with 1 upstream read still queued. */
    CHECK(gMock.QueuedUpstreamReads == 1);
    req = DequeueInFlight();
    CHECK(req != NULL);
    CompleteTransportRequest(req, STATUS_DEVICE_NOT_CONNECTED, NULL, 0);

    /* Recovery must have cleared DeviceConfigured and delivered synthetic button-up immediately. */
    CHECK(ctx->DeviceConfigured == FALSE);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(ctx->ThreeFingerDragState.PendingRelease == TFD_FALSE);
    CHECK(gMock.CapturedPtpReportCount == 3);
    CHECK(gMock.CapturedPtpReports[2].ReportID == REPORTID_MULTITOUCH);
    CHECK(gMock.CapturedPtpReports[2].ContactCount == 0);
    CHECK(gMock.CapturedPtpReports[2].IsButtonClicked == 0);
    CHECK(gMock.QueuedUpstreamReads == 0);
    CheckPoolIdle(ctx);

    /* Reconnect via recovery timer callback and verify subsequent 1-finger contact has button up. */
    gMock.QueuedUpstreamReads = 1;
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(ctx->DeviceConfigured != FALSE);
    CHECK(drvCtx->ThreeFingerDrag == TRUE);
    CHECK(ctx->OutstandingTransportReads == 1);

    len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 30, 0, x1, y1, 1);
    req = DequeueInFlight();
    CHECK(req != NULL);
    CompleteTransportRequest(req, STATUS_SUCCESS, pkt, len);
    CHECK(gMock.CapturedPtpReportCount == 4);
    CHECK(gMock.CapturedPtpReports[3].ContactCount == 1);
    CHECK(gMock.CapturedPtpReports[3].IsButtonClicked == 0);
    CheckPoolIdle(ctx);

    /* Sub-case B: Active drag fails transport read while HidReadQueue is empty -> PendingRelease
     * is retained and delivered immediately on the next PtpFilterInputProcessRequest. */
    gMock.CapturedPtpReportCount = 0;
    gMock.QueuedUpstreamReads = 3;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(ctx->OutstandingTransportReads == 3);

    len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 40, 0, x3Start, y3Start, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 50, 0, x3Moved, y3Moved, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(gMock.CapturedPtpReportCount == 2);
    CHECK(gMock.CapturedPtpReports[1].IsButtonClicked == 1);

    /* Drain upstream read queue so HidReadQueue is empty when transport fails. */
    gMock.QueuedUpstreamReads = 0;
    CompleteTransportRequest(DequeueInFlight(), STATUS_DEVICE_NOT_CONNECTED, NULL, 0);
    CHECK(ctx->DeviceConfigured == FALSE);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(ctx->ThreeFingerDragState.PendingRelease == TFD_TRUE);
    CHECK(gMock.CapturedPtpReportCount == 2);

    /* Next upstream read arrives and immediately receives the pending synthetic button-up. */
    MOCK_OBJECT dummyUpstreamReq;
    memset(&dummyUpstreamReq, 0, sizeof(dummyUpstreamReq));
    PtpFilterInputProcessRequest(dev, &dummyUpstreamReq);
    CHECK(ctx->ThreeFingerDragState.PendingRelease == TFD_FALSE);
    CHECK(gMock.CapturedPtpReportCount == 3);
    CHECK(gMock.CapturedPtpReports[2].ContactCount == 0);
    CHECK(gMock.CapturedPtpReports[2].IsButtonClicked == 0);

    /* Sub-case C: Simulate concurrent drag state present right before PtpFilterRecoveryTimerCallback
     * completes -> callback must reset drag BEFORE publishing DeviceConfigured=TRUE and replenishing reads. */
    WdfSpinLockAcquire(ctx->ThreeFingerDragLock);
    ctx->ThreeFingerDragState.Phase = TFD_STATE_DRAGGING;
    WdfSpinLockRelease(ctx->ThreeFingerDragLock);

    gMock.QueuedUpstreamReads = 2;
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(ctx->DeviceConfigured != FALSE);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(ctx->ThreeFingerDragState.PendingRelease == TFD_FALSE);
    CHECK(gMock.CapturedPtpReportCount == 4);
    CHECK(gMock.CapturedPtpReports[3].ContactCount == 0);
    CHECK(gMock.CapturedPtpReports[3].IsButtonClicked == 0);
    CHECK(gMock.CapturedPtpReportDeviceConfigured[3] == FALSE);
    CHECK(ctx->OutstandingTransportReads == 1);

    len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 60, 0, x1, y1, 1);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(gMock.CapturedPtpReportCount == 5);
    CHECK(gMock.CapturedPtpReports[4].ContactCount == 1);
    CHECK(gMock.CapturedPtpReports[4].IsButtonClicked == 0);
    CheckPoolIdle(ctx);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestThreeFingerDragResetOnTransportRecovery\n");
}

/* Test 12b: Healthy three-finger drag started after pairing/init or resume before the
 * initial 1-second configuration timer fires survives a successful PtpFilterRecoveryTimerCallback. */
static VOID TestThreeFingerDragSurvivesInitialConfigTimer(VOID)
{
    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    PDRIVER_CONTEXT drvCtx = PtpFilterDriverGetContext(gMock.ActiveDriver);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    ctx->VendorID = HID_VID_APPLE_BT;
    ctx->X.min = -3678;
    ctx->X.max = 3934;
    ctx->Y.min = -2478;
    ctx->Y.max = 2587;
    drvCtx->ThreeFingerDrag = TRUE;
    drvCtx->ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
    gMock.RegistryThreeFingerDrag = TRUE;
    gMock.CapturePtpReports = TRUE;

    UCHAR pkt[sizeof(TRACKPAD_REPORT_TYPE5) + 3 * sizeof(TRACKPAD_FINGER_TYPE5)];
    INT x3Start[3] = { 0, 100, 200 };
    INT y3Start[3] = { 0, 0, 0 };
    INT x3Moved1[3] = { 200, 300, 400 };
    INT y3Moved1[3] = { 0, 0, 0 };
    INT x3Moved2[3] = { 350, 450, 550 };
    INT y3Moved2[3] = { 0, 0, 0 };

    /* Part 1: Initial pairing/start path (PtpFilterStartTransportRecovery set DeviceConfigured=TRUE
     * and armed the 1-second configuration timer). Start a healthy 3-finger drag before it fires. */
    CHECK(ctx->DeviceConfigured != FALSE);
    gMock.QueuedUpstreamReads = 3;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(ctx->OutstandingTransportReads == 3);

    size_t len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 10, 0, x3Start, y3Start, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_ARMED);
    CHECK(gMock.CapturedPtpReportCount == 1);
    CHECK(gMock.CapturedPtpReports[0].IsButtonClicked == 0);

    len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 20, 0, x3Moved1, y3Moved1, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(gMock.CapturedPtpReportCount == 2);
    CHECK(gMock.CapturedPtpReports[1].ContactCount == 1);
    CHECK(gMock.CapturedPtpReports[1].IsButtonClicked == 1);

    /* Initial configuration timer fires and succeeds -> must NOT reset the healthy drag. */
    CHECK(gMock.QueuedUpstreamReads == 1);
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(ctx->DeviceConfigured != FALSE);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(ctx->ThreeFingerDragState.PendingRelease == TFD_FALSE);
    CHECK(gMock.CapturedPtpReportCount == 2);
    CHECK(gMock.QueuedUpstreamReads == 1);

    /* Subsequent healthy 3-finger frame continues dragging with button still down. */
    len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 30, 0, x3Moved2, y3Moved2, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(gMock.CapturedPtpReportCount == 3);
    CHECK(gMock.CapturedPtpReports[2].ContactCount == 1);
    CHECK(gMock.CapturedPtpReports[2].IsButtonClicked == 1);
    CheckPoolIdle(ctx);

    /* Part 2: Prior-epoch transport failure followed by suspend/resume must not leak a stale
     * failure generation into the resumed epoch's initial 1-second configuration timer. */
    gMock.QueuedUpstreamReads = 1;
    PtpFilterInputReplenishTransportRequests(dev);
    CompleteTransportRequest(DequeueInFlight(), STATUS_DEVICE_NOT_CONNECTED, NULL, 0);
    CHECK(ctx->DeviceConfigured == FALSE);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    CHECK(NT_SUCCESS(PtpFilterDeviceD0Exit(dev, WdfPowerDeviceD3Final)));
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    CHECK(ctx->DeviceConfigured != FALSE);

    gMock.CapturedPtpReportCount = 0;
    gMock.QueuedUpstreamReads = 3;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(ctx->OutstandingTransportReads == 3);

    len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 40, 0, x3Start, y3Start, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 50, 0, x3Moved1, y3Moved1, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(gMock.CapturedPtpReportCount == 2);
    CHECK(gMock.CapturedPtpReports[1].IsButtonClicked == 1);

    /* Resume configuration timer fires and succeeds -> drag must survive. */
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(ctx->DeviceConfigured != FALSE);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(ctx->ThreeFingerDragState.PendingRelease == TFD_FALSE);
    CHECK(gMock.CapturedPtpReportCount == 2);

    len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 60, 0, x3Moved2, y3Moved2, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(gMock.CapturedPtpReportCount == 3);
    CHECK(gMock.CapturedPtpReports[2].ContactCount == 1);
    CHECK(gMock.CapturedPtpReports[2].IsButtonClicked == 1);
    CheckPoolIdle(ctx);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestThreeFingerDragSurvivesInitialConfigTimer\n");
}

/* Test 12c: Delayed same-epoch completions from a pre-outage TransportFailureGeneration
 * are discarded before PtpFilterInputParseReport (cannot arm or restart a drag across
 * recovery), while keeping queued upstream HID reads replenished. */
static VOID TestDelayedSameEpochCompletionAcrossFailedGeneration(VOID)
{
    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    PDRIVER_CONTEXT drvCtx = PtpFilterDriverGetContext(gMock.ActiveDriver);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    ctx->VendorID = HID_VID_APPLE_BT;
    ctx->X.min = -3678;
    ctx->X.max = 3934;
    ctx->Y.min = -2478;
    ctx->Y.max = 2587;
    drvCtx->ThreeFingerDrag = TRUE;
    drvCtx->ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
    gMock.RegistryThreeFingerDrag = TRUE;
    gMock.CapturePtpReports = TRUE;

    UCHAR pkt[sizeof(TRACKPAD_REPORT_TYPE5) + 3 * sizeof(TRACKPAD_FINGER_TYPE5)];
    INT x3Start[3] = { 0, 100, 200 };
    INT y3Start[3] = { 0, 0, 0 };
    INT x3Moved[3] = { 200, 300, 400 };
    INT y3Moved[3] = { 0, 0, 0 };
    INT x1[1] = { 50 };
    INT y1[1] = { 50 };

    LONG epoch1 = ctx->PowerEpoch;
    LONG gen0 = ctx->TransportFailureGeneration;
    CHECK((epoch1 & 1) == 1);

    /* Sub-case A: Two pre-outage frames from the same PowerEpoch complete late AFTER
     * recovery. Neither may mutate ThreeFingerDragState or consume upstream HID reads,
     * and fresh post-recovery transport reads remain replenished. */
    gMock.QueuedUpstreamReads = 3;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(ctx->ActiveEpochTransportReads == 3);
    CHECK(ctx->OutstandingTransportReads == 3);

    WDFREQUEST reqFail = DequeueInFlight();
    WDFREQUEST stalePre1 = DequeueInFlight();
    WDFREQUEST stalePre2 = DequeueInFlight();
    CHECK(reqFail != NULL && stalePre1 != NULL && stalePre2 != NULL);
    CHECK(WorkerRequestGetContext(stalePre1)->PowerEpoch == epoch1);
    CHECK(WorkerRequestGetContext(stalePre1)->TransportFailureGeneration == gen0);
    CHECK(WorkerRequestGetContext(stalePre2)->PowerEpoch == epoch1);
    CHECK(WorkerRequestGetContext(stalePre2)->TransportFailureGeneration == gen0);

    /* Fail the first read -> advances TransportFailureGeneration in the SAME PowerEpoch
     * and resets ActiveEpochTransportReads so post-recovery replenishment is immediate. */
    CompleteTransportRequest(reqFail, STATUS_DEVICE_NOT_CONNECTED, NULL, 0);
    CHECK(ctx->PowerEpoch == epoch1);
    CHECK(ctx->DeviceConfigured == FALSE);
    CHECK(ctx->TransportFailureGeneration == gen0 + 1);
    CHECK(ctx->ActiveEpochTransportReads == 0);
    CHECK(ctx->OutstandingTransportReads == 2);

    /* Recovery timer reconfigures and replenishes 2 fresh gen-1 reads even while the
     * 2 stale gen-0 reads are still in flight. */
    gMock.QueuedUpstreamReads = 2;
    gMock.CapturedPtpReportCount = 0;
    gMock.WorkItemEnqueueCalls = 0;
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(ctx->PowerEpoch == epoch1);
    CHECK(ctx->DeviceConfigured != FALSE);
    CHECK(ctx->TransportFailureGeneration == gen0 + 1);
    CHECK(ctx->ActiveEpochTransportReads == 2);
    CHECK(ctx->OutstandingTransportReads == 4);

    WDFREQUEST fresh1 = DequeueInFlight();
    WDFREQUEST fresh2 = DequeueInFlight();
    CHECK(fresh1 != NULL && fresh2 != NULL);
    CHECK(WorkerRequestGetContext(fresh1)->PowerEpoch == epoch1);
    CHECK(WorkerRequestGetContext(fresh1)->TransportFailureGeneration == gen0 + 1);
    CHECK(WorkerRequestGetContext(fresh2)->PowerEpoch == epoch1);
    CHECK(WorkerRequestGetContext(fresh2)->TransportFailureGeneration == gen0 + 1);

    /* Both pre-outage 3-finger frames now complete late in the same PowerEpoch:
     * must be discarded before PtpFilterInputParseReport (cannot arm or start drag),
     * must not consume queued upstream reads, and must enqueue async replenishment. */
    gMock.WorkItemEnqueueCalls = 0;
    LONG sendsBeforeStale = gMock.RequestSendCalls;
    size_t len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 10, 0, x3Start, y3Start, 3);
    CompleteTransportRequest(stalePre1, STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(gMock.CapturedPtpReportCount == 0);
    CHECK(gMock.QueuedUpstreamReads == 2);
    CHECK(ctx->ActiveEpochTransportReads == 2);
    CHECK(ctx->OutstandingTransportReads == 3);
    CHECK(gMock.WorkItemEnqueueCalls == 1);
    CHECK(gMock.RequestSendCalls == sendsBeforeStale);

    len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 20, 0, x3Moved, y3Moved, 3);
    CompleteTransportRequest(stalePre2, STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(ctx->ThreeFingerDragState.PendingRelease == TFD_FALSE);
    CHECK(gMock.CapturedPtpReportCount == 0);
    CHECK(gMock.QueuedUpstreamReads == 2);
    CHECK(ctx->ActiveEpochTransportReads == 2);
    CHECK(ctx->OutstandingTransportReads == 2);
    CHECK(gMock.WorkItemEnqueueCalls == 2);
    CHECK(gMock.RequestSendCalls == sendsBeforeStale);

    /* Running the enqueued work item does not over-issue when already at depth 2. */
    PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);
    CHECK(gMock.RequestSendCalls == sendsBeforeStale);
    CHECK(ctx->ActiveEpochTransportReads == 2);

    /* Fresh post-recovery reads deliver cleanly with button up. */
    len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 30, 0, x1, y1, 1);
    CompleteTransportRequest(fresh1, STATUS_SUCCESS, pkt, len);
    CompleteTransportRequest(fresh2, STATUS_SUCCESS, pkt, len);
    CHECK(gMock.CapturedPtpReportCount == 2);
    CHECK(gMock.CapturedPtpReports[0].IsButtonClicked == 0);
    CHECK(gMock.CapturedPtpReports[1].IsButtonClicked == 0);
    CHECK(gMock.QueuedUpstreamReads == 0);
    CheckPoolIdle(ctx);

    /* Sub-case B: Delayed same-epoch completion arriving after recovery when upstream
     * reads are waiting triggers deferred replenishment via HidTransportRecoveryWorkItem. */
    gMock.CapturedPtpReportCount = 0;
    gMock.QueuedUpstreamReads = 2;
    PtpFilterInputReplenishTransportRequests(dev);
    WDFREQUEST reqFailB = DequeueInFlight();
    WDFREQUEST stalePreB = DequeueInFlight();
    CHECK(reqFailB != NULL && stalePreB != NULL);

    CompleteTransportRequest(reqFailB, STATUS_DEVICE_NOT_CONNECTED, NULL, 0);
    CHECK(ctx->DeviceConfigured == FALSE);
    CHECK(ctx->TransportFailureGeneration == gen0 + 2);

    /* Recover with 0 queued reads so ActiveEpochTransportReads starts at 0. */
    gMock.QueuedUpstreamReads = 0;
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(ctx->DeviceConfigured != FALSE);
    CHECK(ctx->ActiveEpochTransportReads == 0);

    /* Upstream now has 2 queued reads; stalePreB completes late and triggers work item. */
    gMock.QueuedUpstreamReads = 2;
    gMock.WorkItemEnqueueCalls = 0;
    sendsBeforeStale = gMock.RequestSendCalls;
    len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 40, 0, x3Start, y3Start, 3);
    CompleteTransportRequest(stalePreB, STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(gMock.CapturedPtpReportCount == 0);
    CHECK(gMock.QueuedUpstreamReads == 2);
    CHECK(gMock.WorkItemEnqueueCalls == 1);
    CHECK(gMock.RequestSendCalls == sendsBeforeStale);
    CHECK(ctx->OutstandingTransportReads == 0);
    CHECK(ctx->ActiveEpochTransportReads == 0);

    PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);
    CHECK(ctx->ActiveEpochTransportReads == 2);
    CHECK(ctx->OutstandingTransportReads == 2);
    for (int i = 0; i < 2; i++) {
        WDFREQUEST req = DequeueInFlight();
        CHECK(req != NULL);
        CHECK(WorkerRequestGetContext(req)->PowerEpoch == epoch1);
        CHECK(WorkerRequestGetContext(req)->TransportFailureGeneration == gen0 + 2);
        len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 50 + (UINT32)i, 0, x1, y1, 1);
        CompleteTransportRequest(req, STATUS_SUCCESS, pkt, len);
    }
    CHECK(gMock.QueuedUpstreamReads == 0);
    CheckPoolIdle(ctx);

    /* Sub-case C: Delayed same-epoch completion arriving while DeviceConfigured == FALSE
     * during the outage drops silently without mutating drag state or enqueuing work items. */
    gMock.CapturedPtpReportCount = 0;
    gMock.QueuedUpstreamReads = 2;
    PtpFilterInputReplenishTransportRequests(dev);
    WDFREQUEST reqFailC = DequeueInFlight();
    WDFREQUEST staleDuringOutage = DequeueInFlight();
    CHECK(reqFailC != NULL && staleDuringOutage != NULL);

    CompleteTransportRequest(reqFailC, STATUS_DEVICE_NOT_CONNECTED, NULL, 0);
    CHECK(ctx->DeviceConfigured == FALSE);

    gMock.WorkItemEnqueueCalls = 0;
    sendsBeforeStale = gMock.RequestSendCalls;
    len = BuildMt2BtReportWithCoords(pkt, sizeof(pkt), 60, 0, x3Start, y3Start, 3);
    CompleteTransportRequest(staleDuringOutage, STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(gMock.CapturedPtpReportCount == 0);
    CHECK(gMock.WorkItemEnqueueCalls == 0);
    CHECK(gMock.RequestSendCalls == sendsBeforeStale);
    CHECK(gMock.QueuedUpstreamReads == 2);
    CheckPoolIdle(ctx);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestDelayedSameEpochCompletionAcrossFailedGeneration\n");
}

/* Test 13: Sleep/wake with 1 and 2 stale prior-epoch reads completing after resume
 * (modeled on S4 host simulation): active-epoch reads are replenished immediately on
 * wake without waiting for prior-epoch cancellations, stale completions in active
 * configured epochs enqueue HidTransportRecoveryWorkItem without inline recursion,
 * and stale completions while suspended or unconfigured drop silently. */
static VOID TestSleepWakeStaleCompletionReplenishment(VOID)
{
    UCHAR report[4] = { 0x31, 0x00, 0x00, 0x00 };

    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    LONG epoch1 = ctx->PowerEpoch;
    CHECK((epoch1 & 1) == 1);
    CHECK(ctx->DeviceConfigured != FALSE);

    /* Subcase A: 2 stale in-flight reads survive sleep->wake (Epoch 1 -> 3). */
    ResetMockCounters();
    gMock.QueuedUpstreamReads = 2;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(ctx->OutstandingTransportReads == 2);
    CHECK(ctx->ActiveEpochTransportReads == 2);
    CHECK(gMock.InFlightCount == 2);

    WDFREQUEST staleReq1 = DequeueInFlight();
    WDFREQUEST staleReq2 = DequeueInFlight();
    CHECK(staleReq1 != NULL && staleReq2 != NULL);
    CHECK(WorkerRequestGetContext(staleReq1)->PowerEpoch == epoch1);
    CHECK(WorkerRequestGetContext(staleReq2)->PowerEpoch == epoch1);

    /* Sleep: PowerEpoch advances to even, ActiveEpochTransportReads resets to 0,
     * while the 2 stale reads remain in flight (OutstandingTransportReads == 2). */
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    CHECK(NT_SUCCESS(PtpFilterDeviceD0Exit(dev, WdfPowerDeviceD3Final)));
    CHECK((ctx->PowerEpoch & 1) == 0);
    CHECK(ctx->DeviceConfigured == FALSE);
    CHECK(ctx->ActiveEpochTransportReads == 0);
    CHECK(ctx->OutstandingTransportReads == 2);
    CHECK(gMock.QueuedUpstreamReads == 0);

    /* Wake into Epoch 3: upstream queues 2 reads and replenish must immediately
     * issue 2 active-epoch reads without waiting for the 2 stale Epoch-1 reads. */
    ResetMockCounters();
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    LONG epoch3 = ctx->PowerEpoch;
    CHECK((epoch3 & 1) == 1 && epoch3 != epoch1);
    CHECK(ctx->DeviceConfigured != FALSE);
    CHECK(ctx->ActiveEpochTransportReads == 0);
    CHECK(ctx->OutstandingTransportReads == 2);

    gMock.QueuedUpstreamReads = 2;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(ctx->ActiveEpochTransportReads == 2);
    CHECK(ctx->OutstandingTransportReads == 4);
    CHECK(gMock.InFlightCount == 2);

    WDFREQUEST activeReq1 = DequeueInFlight();
    WDFREQUEST activeReq2 = DequeueInFlight();
    CHECK(activeReq1 != NULL && activeReq2 != NULL);
    CHECK(WorkerRequestGetContext(activeReq1)->PowerEpoch == epoch3);
    CHECK(WorkerRequestGetContext(activeReq2)->PowerEpoch == epoch3);

    /* Complete both stale Epoch-1 reads while Epoch 3 is active and configured:
     * must enqueue recovery work item asynchronously (no inline send), ignore
     * stale payload, and keep ActiveEpochTransportReads == 2. */
    LONG sendsBeforeStale = gMock.RequestSendCalls;
    gMock.WorkItemEnqueueCalls = 0;
    CompleteTransportRequest(staleReq1, STATUS_CANCELLED, NULL, 0);
    CHECK(gMock.WorkItemEnqueueCalls == 1);
    CHECK(gMock.RequestSendCalls == sendsBeforeStale);
    CHECK(ctx->ActiveEpochTransportReads == 2);
    CHECK(ctx->OutstandingTransportReads == 3);

    CompleteTransportRequest(staleReq2, STATUS_SUCCESS, report, sizeof(report));
    CHECK(gMock.WorkItemEnqueueCalls == 2);
    CHECK(gMock.RequestSendCalls == sendsBeforeStale);
    CHECK(ctx->ActiveEpochTransportReads == 2);
    CHECK(ctx->OutstandingTransportReads == 2);
    CHECK(gMock.QueuedUpstreamReads == 2);

    /* Running the enqueued work item must not over-issue when already at depth 2. */
    PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);
    CHECK(gMock.RequestSendCalls == sendsBeforeStale);
    CHECK(ctx->ActiveEpochTransportReads == 2);
    CHECK(ctx->OutstandingTransportReads == 2);

    /* Complete both active Epoch-3 reads and verify normal delivery & idle pool. */
    CompleteTransportRequest(activeReq1, STATUS_SUCCESS, report, sizeof(report));
    CompleteTransportRequest(activeReq2, STATUS_SUCCESS, report, sizeof(report));
    CHECK(gMock.QueuedUpstreamReads == 0);
    CheckPoolIdle(ctx);

    /* Subcase B: 1 stale in-flight read completing after resume triggers deferred
     * replenishment via HidTransportRecoveryWorkItem when upstream reads are queued. */
    ResetMockCounters();
    gMock.QueuedUpstreamReads = 1;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(ctx->ActiveEpochTransportReads == 1);
    CHECK(ctx->OutstandingTransportReads == 1);
    WDFREQUEST staleSingle = DequeueInFlight();
    CHECK(staleSingle != NULL);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    CHECK(NT_SUCCESS(PtpFilterDeviceD0Exit(dev, WdfPowerDeviceD3Final)));
    CHECK(ctx->ActiveEpochTransportReads == 0);
    CHECK(ctx->OutstandingTransportReads == 1);

    ResetMockCounters();
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    LONG epoch5 = ctx->PowerEpoch;
    CHECK((epoch5 & 1) == 1 && epoch5 != epoch3);

    /* Upstream has 2 reads waiting, 0 active transport reads issued yet. */
    gMock.QueuedUpstreamReads = 2;
    CompleteTransportRequest(staleSingle, STATUS_CANCELLED, NULL, 0);
    CHECK(gMock.WorkItemEnqueueCalls == 1);
    CHECK(gMock.RequestSendCalls == 0);
    CHECK(ctx->OutstandingTransportReads == 0);
    CHECK(ctx->ActiveEpochTransportReads == 0);

    /* Deferred work item replenishes both active-epoch transport reads. */
    PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);
    CHECK(ctx->ActiveEpochTransportReads == 2);
    CHECK(ctx->OutstandingTransportReads == 2);
    CHECK(gMock.InFlightCount == 2);
    for (int i = 0; i < 2; i++) {
        WDFREQUEST req = DequeueInFlight();
        CHECK(req != NULL);
        CHECK(WorkerRequestGetContext(req)->PowerEpoch == epoch5);
        CompleteTransportRequest(req, STATUS_SUCCESS, report, sizeof(report));
    }
    CHECK(gMock.QueuedUpstreamReads == 0);
    CheckPoolIdle(ctx);

    /* Subcase C: Stale completions while suspended (even epoch) or while
     * DeviceConfigured == FALSE must drop silently without enqueuing work items. */
    ResetMockCounters();
    gMock.QueuedUpstreamReads = 2;
    PtpFilterInputReplenishTransportRequests(dev);
    WDFREQUEST staleWhileEven = DequeueInFlight();
    WDFREQUEST staleWhileUnconfigured = DequeueInFlight();
    CHECK(staleWhileEven != NULL && staleWhileUnconfigured != NULL);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    CHECK(NT_SUCCESS(PtpFilterDeviceD0Exit(dev, WdfPowerDeviceD3Final)));
    CHECK((ctx->PowerEpoch & 1) == 0);

    ResetMockCounters();
    CompleteTransportRequest(staleWhileEven, STATUS_CANCELLED, NULL, 0);
    CHECK(gMock.WorkItemEnqueueCalls == 0);
    CHECK(gMock.RequestSendCalls == 0);
    CHECK(ctx->ActiveEpochTransportReads == 0);
    CHECK(ctx->OutstandingTransportReads == 1);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    CHECK((ctx->PowerEpoch & 1) == 1);
    InterlockedExchange(&ctx->DeviceConfigured, FALSE);

    ResetMockCounters();
    CompleteTransportRequest(staleWhileUnconfigured, STATUS_CANCELLED, NULL, 0);
    CHECK(gMock.WorkItemEnqueueCalls == 0);
    CHECK(gMock.RequestSendCalls == 0);
    CHECK(ctx->ActiveEpochTransportReads == 0);
    CHECK(ctx->OutstandingTransportReads == 0);
    CheckPoolIdle(ctx);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestSleepWakeStaleCompletionReplenishment\n");
}

/* Test 13: Consecutive 0-byte and unhandled transport completions back off to
 * HidTransportRecoveryTimer after PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD, while
 * isolated empty/unhandled frames recover immediately and valid MT2/mouse
 * frames and power epoch transitions reset ConsecutiveEmptyReads. */
static VOID TestConsecutiveEmptyAndUnhandledFrameBackoff(VOID)
{
    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    UCHAR validMt2[sizeof(TRACKPAD_REPORT_TYPE5)];
    memset(validMt2, 0, sizeof(validMt2));
    validMt2[0] = 0x31;

    UCHAR mouseReport[sizeof(MOUSE_REPORT)];
    memset(mouseReport, 0, sizeof(mouseReport));
    mouseReport[0] = 0x02;

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) == 0);

    /* Part A (modeled on S2): 20 consecutive 0-byte completions stop spinning at
     * PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD and arm HidTransportRecoveryTimer. */
    ResetMockCounters();
    gMock.QueuedUpstreamReads = 1;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 1);

    LONG completedEmpty = 0;
    for (int i = 0; i < 20; i++) {
        WDFREQUEST req = DequeueInFlight();
        if (req == NULL) {
            break;
        }
        LONG workBefore = gMock.WorkItemEnqueueCalls;
        CompleteTransportRequest(req, STATUS_SUCCESS, NULL, 0);
        completedEmpty++;
        if (gMock.WorkItemEnqueueCalls > workBefore) {
            CHECK(__atomic_load_n(&gMock.LastWorkItemEnqueued, __ATOMIC_SEQ_CST) ==
                  ctx->HidTransportRecoveryWorkItem);
            PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);
        }
    }

    CHECK(completedEmpty == PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD);
    CHECK(gMock.WorkItemEnqueueCalls == PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD - 1);
    CHECK(gMock.TimerStartCalls == 1);
    CHECK(__atomic_load_n(&gMock.LastTimerStarted, __ATOMIC_SEQ_CST) ==
          ctx->HidTransportRecoveryTimer);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == FALSE);
    CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) ==
          PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD);
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 0);

    /* While backed off, work-item and replenish calls must not spin or issue reads. */
    PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(DequeueInFlight() == NULL);
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 0);

    /* Recovery timer reconfigures the device, resets ConsecutiveEmptyReads, and replenishes. */
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == TRUE);
    CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) == 0);
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 1);

    /* Part B: Isolated 0-byte frames recover immediately, and valid MT2 (0x31) resets counter. */
    ResetMockCounters();
    WDFREQUEST req = DequeueInFlight();
    CHECK(req != NULL);
    CompleteTransportRequest(req, STATUS_SUCCESS, NULL, 0);
    CHECK(gMock.WorkItemEnqueueCalls == 1);
    CHECK(gMock.TimerStartCalls == 0);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == TRUE);
    CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) == 1);
    PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);

    req = DequeueInFlight();
    CHECK(req != NULL);
    CompleteTransportRequest(req, STATUS_SUCCESS, validMt2, sizeof(validMt2));
    CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) == 0);
    CHECK(gMock.TimerStartCalls == 0);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == TRUE);

    /* Reaching threshold - 1 empty reads followed by a valid MT2 frame resets cleanly. */
    gMock.QueuedUpstreamReads = 1;
    PtpFilterInputReplenishTransportRequests(dev);
    for (LONG i = 0; i < PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD - 1; i++) {
        req = DequeueInFlight();
        CHECK(req != NULL);
        CompleteTransportRequest(req, STATUS_SUCCESS, NULL, 0);
        CHECK(gMock.TimerStartCalls == 0);
        CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) == i + 1);
        PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);
    }
    req = DequeueInFlight();
    CHECK(req != NULL);
    CompleteTransportRequest(req, STATUS_SUCCESS, validMt2, sizeof(validMt2));
    CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) == 0);
    CHECK(gMock.TimerStartCalls == 0);

    /* Part C: Unhandled report IDs (e.g. 0x90, 0xF7) reset on valid 0x02 mouse packet
     * and back off onto HidTransportRecoveryTimer when repeated without valid frames. */
    ResetMockCounters();
    gMock.QueuedUpstreamReads = 1;
    PtpFilterInputReplenishTransportRequests(dev);
    UCHAR unhandledIds[3] = { 0x90, 0xF7, 0xFC };
    for (LONG i = 0; i < PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD - 1; i++) {
        UCHAR pkt[4] = { unhandledIds[i % 3], 0x01, 0x02, 0x03 };
        req = DequeueInFlight();
        CHECK(req != NULL);
        CompleteTransportRequest(req, STATUS_SUCCESS, pkt, sizeof(pkt));
        CHECK(gMock.TimerStartCalls == 0);
        CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) == i + 1);
        PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);
    }
    /* Valid 0x02 mouse packet resets ConsecutiveEmptyReads (and arms Wellspring timer). */
    req = DequeueInFlight();
    CHECK(req != NULL);
    CompleteTransportRequest(req, STATUS_SUCCESS, mouseReport, sizeof(mouseReport));
    CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) == 0);
    CHECK(gMock.TimerStartCalls == 1);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == TRUE);

    /* Now send 20 consecutive unhandled 0x90 packets -> must back off at threshold. */
    ResetMockCounters();
    gMock.QueuedUpstreamReads = 1;
    PtpFilterInputReplenishTransportRequests(dev);
    LONG completedUnhandled = 0;
    for (int i = 0; i < 20; i++) {
        UCHAR pkt[4] = { 0x90, 0x00, 0x00, 0x00 };
        req = DequeueInFlight();
        if (req == NULL) {
            break;
        }
        LONG workBefore = gMock.WorkItemEnqueueCalls;
        CompleteTransportRequest(req, STATUS_SUCCESS, pkt, sizeof(pkt));
        completedUnhandled++;
        if (gMock.WorkItemEnqueueCalls > workBefore) {
            PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);
        }
    }
    CHECK(completedUnhandled == PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD);
    CHECK(gMock.WorkItemEnqueueCalls == PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD - 1);
    CHECK(gMock.TimerStartCalls == 1);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == FALSE);

    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == TRUE);
    CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) == 0);

    /* Part D: Power epoch transitions reset ConsecutiveEmptyReads, and stale completions
     * arriving after suspend never increment the counter or arm recovery. */
    ResetMockCounters();
    for (LONG i = 0; i < PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD - 1; i++) {
        req = DequeueInFlight();
        CHECK(req != NULL);
        CompleteTransportRequest(req, STATUS_SUCCESS, NULL, 0);
        PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);
    }
    CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) ==
          PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD - 1);
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 1);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    CHECK((__atomic_load_n(&ctx->PowerEpoch, __ATOMIC_SEQ_CST) & 1) == 0);
    CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) == 0);

    /* Stale 0-byte completion from the prior epoch after suspend must be ignored. */
    ResetMockCounters();
    req = DequeueInFlight();
    CHECK(req != NULL);
    CompleteTransportRequest(req, STATUS_SUCCESS, NULL, 0);
    CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) == 0);
    CHECK(gMock.WorkItemEnqueueCalls == 0);
    CHECK(gMock.TimerStartCalls == 0);

    /* Resume starts with ConsecutiveEmptyReads == 0 so an isolated 0-byte frame recovers immediately. */
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    CHECK((__atomic_load_n(&ctx->PowerEpoch, __ATOMIC_SEQ_CST) & 1) == 1);
    CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) == 0);

    ResetMockCounters();
    gMock.QueuedUpstreamReads = 1;
    PtpFilterInputReplenishTransportRequests(dev);
    req = DequeueInFlight();
    CHECK(req != NULL);
    CompleteTransportRequest(req, STATUS_SUCCESS, NULL, 0);
    CHECK(gMock.WorkItemEnqueueCalls == 1);
    CHECK(gMock.TimerStartCalls == 0);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == TRUE);
    CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) == 1);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestConsecutiveEmptyAndUnhandledFrameBackoff\n");
}

static size_t BuildMt2BtReportCoords(
    UCHAR *buf,
    size_t bufCap,
    UINT32 timestamp,
    UCHAR button,
    const INT *xs,
    const INT *ys,
    size_t count)
{
    size_t totalLen = sizeof(TRACKPAD_REPORT_TYPE5) + count * sizeof(TRACKPAD_FINGER_TYPE5);
    CHECK(totalLen <= bufCap);
    memset(buf, 0, totalLen);

    TRACKPAD_REPORT_TYPE5 *hdr = (TRACKPAD_REPORT_TYPE5 *)buf;
    hdr->ReportId = 0x31;
    hdr->Button = button & 1U;
    hdr->TimestampLow = (UINT8)(timestamp & 0x1FU);
    hdr->TimestampHigh = (UINT16)(timestamp >> 5);

    for (size_t i = 0; i < count; i++) {
        TRACKPAD_FINGER_TYPE5 f;
        memset(&f, 0, sizeof(f));
        f.AbsoluteX = (UINT32)(xs[i] & 0x1FFF);
        f.AbsoluteY = (UINT32)(ys[i] & 0x1FFF);
        f.TouchMajor = 40;
        f.TouchMinor = 30;
        f.Size = 10;
        f.Pressure = 20;
        f.Id = (UCHAR)((i + 1) & 0xFU);
        f.Orientation = 4;
        f.Finger = 2;
        f.State = 4;
        memcpy(buf + sizeof(TRACKPAD_REPORT_TYPE5) + i * sizeof(TRACKPAD_FINGER_TYPE5), &f, sizeof(f));
    }

    return totalLen;
}

/* Test 14: Isolated spurious reads (0-byte or unknown report IDs) do not disrupt an
 * active three-finger drag, while hitting PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD resets
 * the drag outside RecoveryLock, delivers exactly one queued button-up (staying clear
 * across failed reconfigurations), and resumes with clean one-finger input while
 * preserving active-epoch read accounting. */
static VOID TestConsecutiveSpuriousBackoffResetsThreeFingerDrag(VOID)
{
    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    PDRIVER_CONTEXT drvCtx = PtpFilterDriverGetContext(gMock.ActiveDriver);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    ctx->VendorID = HID_VID_APPLE_BT;
    ctx->X.min = -3678;
    ctx->X.max = 3934;
    ctx->Y.min = -2478;
    ctx->Y.max = 2587;
    drvCtx->ThreeFingerDrag = TRUE;
    drvCtx->ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
    gMock.RegistryThreeFingerDrag = TRUE;
    gMock.CapturePtpReports = TRUE;

    UCHAR pkt[sizeof(TRACKPAD_REPORT_TYPE5) + 3 * sizeof(TRACKPAD_FINGER_TYPE5)];
    INT x3Start[3] = { 0, 100, 200 };
    INT y3Start[3] = { 0, 0, 0 };
    INT x3Moved[3] = { 200, 300, 400 };
    INT y3Moved[3] = { 0, 0, 0 };
    INT x3MovedMore[3] = { 260, 360, 460 };
    INT y3MovedMore[3] = { 0, 0, 0 };
    INT x1[1] = { 50 };
    INT y1[1] = { 50 };

    /* Sub-case A: Start a drag, send 3 isolated 0-byte reads (non-disruptive),
     * then hit threshold on the 4th -> exactly one queued button-up is delivered
     * outside RecoveryLock, stays clear across a failed reconfiguration, and
     * resumes with clean 1-finger input. */
    gMock.TimerStartCalls = 0;
    gMock.WorkItemEnqueueCalls = 0;
    gMock.CapturedPtpReportCount = 0;
    gMock.QueuedUpstreamReads = 3;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 3);

    size_t len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 10, 0, x3Start, y3Start, 3);
    WDFREQUEST req = DequeueInFlight();
    CHECK(req != NULL);
    CompleteTransportRequest(req, STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_ARMED);
    CHECK(gMock.CapturedPtpReportCount == 1);
    CHECK(gMock.CapturedPtpReports[0].IsButtonClicked == 0);

    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 20, 0, x3Moved, y3Moved, 3);
    req = DequeueInFlight();
    CHECK(req != NULL);
    CompleteTransportRequest(req, STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(gMock.CapturedPtpReportCount == 2);
    CHECK(gMock.CapturedPtpReports[1].ContactCount == 1);
    CHECK(gMock.CapturedPtpReports[1].IsButtonClicked == 1);
    CHECK(gMock.QueuedUpstreamReads == 1);
    CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 1);

    /* First (threshold - 1) 0-byte reads must NOT disrupt the active drag. */
    for (LONG i = 0; i < PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD - 1; i++) {
        req = DequeueInFlight();
        CHECK(req != NULL);
        CompleteTransportRequest(req, STATUS_SUCCESS, NULL, 0);
        CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == TRUE);
        CHECK(gMock.TimerStartCalls == 0);
        CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
        CHECK(ctx->ThreeFingerDragState.PendingRelease == TFD_FALSE);
        CHECK(gMock.CapturedPtpReportCount == 2);
        CHECK(gMock.QueuedUpstreamReads == 1);
        CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 0);
        CHECK(gMock.WorkItemEnqueueCalls == i + 1);
        PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);
        CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 1);
    }

    /* 4th 0-byte read enters backoff and delivers exactly one queued button-up. */
    req = DequeueInFlight();
    CHECK(req != NULL);
    CompleteTransportRequest(req, STATUS_SUCCESS, NULL, 0);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == FALSE);
    CHECK(gMock.TimerStartCalls == 1);
    CHECK(__atomic_load_n(&gMock.LastTimerStarted, __ATOMIC_SEQ_CST) ==
          ctx->HidTransportRecoveryTimer);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(ctx->ThreeFingerDragState.PendingRelease == TFD_FALSE);
    CHECK(gMock.CapturedPtpReportCount == 3);
    CHECK(gMock.CapturedPtpReports[2].ReportID == REPORTID_MULTITOUCH);
    CHECK(gMock.CapturedPtpReports[2].ContactCount == 0);
    CHECK(gMock.CapturedPtpReports[2].IsButtonClicked == 0);
    CHECK(gMock.QueuedUpstreamReads == 0);
    CheckPoolIdle(ctx);

    /* A failed reconfiguration re-arms the timer while drag stays released. */
    gMock.FailRequestSend = TRUE;
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    gMock.FailRequestSend = FALSE;
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == FALSE);
    CHECK(gMock.TimerStartCalls == 2);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(gMock.CapturedPtpReportCount == 3);
    CheckPoolIdle(ctx);

    /* Resume via recovery timer and verify clean 1-finger input with button up. */
    gMock.QueuedUpstreamReads = 1;
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == TRUE);
    CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) == 0);
    CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 1);
    CHECK(gMock.CapturedPtpReportCount == 3);

    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 30, 0, x1, y1, 1);
    req = DequeueInFlight();
    CHECK(req != NULL);
    CompleteTransportRequest(req, STATUS_SUCCESS, pkt, len);
    CHECK(gMock.CapturedPtpReportCount == 4);
    CHECK(gMock.CapturedPtpReports[3].ContactCount == 1);
    CHECK(gMock.CapturedPtpReports[3].IsButtonClicked == 0);
    CheckPoolIdle(ctx);

    /* Sub-case B: Same behavior for unknown report IDs (e.g. 0x90) during active drag. */
    gMock.TimerStartCalls = 0;
    gMock.WorkItemEnqueueCalls = 0;
    gMock.CapturedPtpReportCount = 0;
    gMock.QueuedUpstreamReads = 3;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 3);

    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 40, 0, x3Start, y3Start, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 50, 0, x3Moved, y3Moved, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(gMock.CapturedPtpReportCount == 2);
    CHECK(gMock.CapturedPtpReports[1].IsButtonClicked == 1);
    CHECK(gMock.QueuedUpstreamReads == 1);

    UCHAR unknownPkt[4] = { 0x90, 0x01, 0x02, 0x03 };
    for (LONG i = 0; i < PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD - 1; i++) {
        req = DequeueInFlight();
        CHECK(req != NULL);
        CompleteTransportRequest(req, STATUS_SUCCESS, unknownPkt, sizeof(unknownPkt));
        CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == TRUE);
        CHECK(gMock.TimerStartCalls == 0);
        CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
        CHECK(gMock.CapturedPtpReportCount == 2);
        PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);
        CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 1);
    }

    /* 4th unknown report enters backoff and delivers exactly one queued button-up. */
    req = DequeueInFlight();
    CHECK(req != NULL);
    CompleteTransportRequest(req, STATUS_SUCCESS, unknownPkt, sizeof(unknownPkt));
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == FALSE);
    CHECK(gMock.TimerStartCalls == 1);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(ctx->ThreeFingerDragState.PendingRelease == TFD_FALSE);
    CHECK(gMock.CapturedPtpReportCount == 3);
    CHECK(gMock.CapturedPtpReports[2].ReportID == REPORTID_MULTITOUCH);
    CHECK(gMock.CapturedPtpReports[2].ContactCount == 0);
    CHECK(gMock.CapturedPtpReports[2].IsButtonClicked == 0);
    CHECK(gMock.QueuedUpstreamReads == 0);
    CheckPoolIdle(ctx);

    gMock.QueuedUpstreamReads = 1;
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == TRUE);
    CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 1);

    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 60, 0, x1, y1, 1);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(gMock.CapturedPtpReportCount == 4);
    CHECK(gMock.CapturedPtpReports[3].ContactCount == 1);
    CHECK(gMock.CapturedPtpReports[3].IsButtonClicked == 0);
    CheckPoolIdle(ctx);

    /* Sub-case C: Isolated spurious reads below threshold followed by a valid drag frame
     * reset ConsecutiveEmptyReads without disrupting the drag. */
    gMock.TimerStartCalls = 0;
    gMock.WorkItemEnqueueCalls = 0;
    gMock.CapturedPtpReportCount = 0;
    gMock.QueuedUpstreamReads = 3;
    PtpFilterInputReplenishTransportRequests(dev);

    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 70, 0, x3Start, y3Start, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 80, 0, x3Moved, y3Moved, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);

    for (LONG i = 0; i < PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD - 1; i++) {
        req = DequeueInFlight();
        CHECK(req != NULL);
        if ((i & 1) == 0) {
            CompleteTransportRequest(req, STATUS_SUCCESS, NULL, 0);
        } else {
            CompleteTransportRequest(req, STATUS_SUCCESS, unknownPkt, sizeof(unknownPkt));
        }
        PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);
    }
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(gMock.TimerStartCalls == 0);

    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 90, 0, x3MovedMore, y3MovedMore, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) == 0);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(gMock.CapturedPtpReportCount == 3);
    CHECK(gMock.CapturedPtpReports[2].ContactCount == 1);
    CHECK(gMock.CapturedPtpReports[2].IsButtonClicked == 1);
    CheckPoolIdle(ctx);

    /* Sub-case D: Multi-read spurious backoff invalidation — with 3 live reads in flight
     * when the 4th empty read enters backoff, the two remaining pre-backoff reads completing
     * with 3-finger start/moved samples before recovery must be discarded and cannot undo
     * the button-up release. */
    gMock.QueuedUpstreamReads = 1;
    PtpFilterResetThreeFingerDrag(dev);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(ctx->ThreeFingerDragState.PendingRelease == TFD_FALSE);
    gMock.TimerStartCalls = 0;
    gMock.WorkItemEnqueueCalls = 0;
    gMock.CapturedPtpReportCount = 0;
    gMock.QueuedUpstreamReads = 3;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 3);

    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 10, 0, x3Start, y3Start, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 20, 0, x3Moved, y3Moved, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(gMock.CapturedPtpReportCount == 2);
    CHECK(gMock.CapturedPtpReports[1].IsButtonClicked == 1);

    for (LONG i = 0; i < PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD - 1; i++) {
        req = DequeueInFlight();
        CHECK(req != NULL);
        CompleteTransportRequest(req, STATUS_SUCCESS, NULL, 0);
        CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == TRUE);
        CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
        PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);
        CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 1);
    }

    /* Just before the 4th empty read, replenish to 3 live reads in the same generation. */
    LONG genBeforeD = __atomic_load_n(&ctx->TransportFailureGeneration, __ATOMIC_SEQ_CST);
    LONG epochD = __atomic_load_n(&ctx->PowerEpoch, __ATOMIC_SEQ_CST);
    gMock.QueuedUpstreamReads = 3;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 3);
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 3);

    WDFREQUEST reqEmptyD = DequeueInFlight();
    WDFREQUEST staleStartD = DequeueInFlight();
    WDFREQUEST staleMovedD = DequeueInFlight();
    CHECK(reqEmptyD != NULL && staleStartD != NULL && staleMovedD != NULL);
    CHECK(WorkerRequestGetContext(staleStartD)->TransportFailureGeneration == genBeforeD);
    CHECK(WorkerRequestGetContext(staleMovedD)->TransportFailureGeneration == genBeforeD);

    /* 4th empty read enters backoff, invalidates the generation and active-depth accounting,
     * and delivers the button-up release. */
    CompleteTransportRequest(reqEmptyD, STATUS_SUCCESS, NULL, 0);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == FALSE);
    CHECK(__atomic_load_n(&ctx->TransportFailureGeneration, __ATOMIC_SEQ_CST) == genBeforeD + 1);
    CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 0);
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 2);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(ctx->ThreeFingerDragState.PendingRelease == TFD_FALSE);
    CHECK(gMock.CapturedPtpReportCount == 3);
    CHECK(gMock.CapturedPtpReports[2].ContactCount == 0);
    CHECK(gMock.CapturedPtpReports[2].IsButtonClicked == 0);
    CHECK(gMock.QueuedUpstreamReads == 2);

    /* Complete the two remaining pre-backoff reads with 3-finger start/moved at ts=30,40
     * before recovery -> must be discarded without re-entering drag or emitting reports. */
    LONG workItemsBeforeStaleD = gMock.WorkItemEnqueueCalls;
    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 30, 0, x3Start, y3Start, 3);
    CompleteTransportRequest(staleStartD, STATUS_SUCCESS, pkt, len);
    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 40, 0, x3Moved, y3Moved, 3);
    CompleteTransportRequest(staleMovedD, STATUS_SUCCESS, pkt, len);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == FALSE);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(ctx->ThreeFingerDragState.PendingRelease == TFD_FALSE);
    CHECK(gMock.CapturedPtpReportCount == 3);
    CHECK(gMock.CapturedPtpReports[2].IsButtonClicked == 0);
    CHECK(gMock.QueuedUpstreamReads == 2);
    CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 0);
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 0);
    CHECK(gMock.WorkItemEnqueueCalls == workItemsBeforeStaleD);
    CheckPoolIdle(ctx);

    /* Recovery refills the pool to match the 2 queued upstream reads. */
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == TRUE);
    CHECK(__atomic_load_n(&ctx->ConsecutiveEmptyReads, __ATOMIC_SEQ_CST) == 0);
    CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 2);
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 2);
    for (int i = 0; i < 2; i++) {
        req = DequeueInFlight();
        CHECK(req != NULL);
        CHECK(WorkerRequestGetContext(req)->PowerEpoch == epochD);
        CHECK(WorkerRequestGetContext(req)->TransportFailureGeneration == genBeforeD + 1);
        len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 50 + (UINT32)i * 10, 0, x1, y1, 1);
        CompleteTransportRequest(req, STATUS_SUCCESS, pkt, len);
    }
    CHECK(gMock.CapturedPtpReportCount == 5);
    CHECK(gMock.CapturedPtpReports[3].IsButtonClicked == 0);
    CHECK(gMock.CapturedPtpReports[4].IsButtonClicked == 0);
    CheckPoolIdle(ctx);

    /* Sub-case E: Recovery refills the pool immediately even while pre-backoff reads remain
     * in flight, and those stale reads are discarded when they later complete post-recovery. */
    gMock.TimerStartCalls = 0;
    gMock.WorkItemEnqueueCalls = 0;
    gMock.CapturedPtpReportCount = 0;
    gMock.QueuedUpstreamReads = 3;
    PtpFilterInputReplenishTransportRequests(dev);

    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 100, 0, x3Start, y3Start, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 110, 0, x3Moved, y3Moved, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);

    for (LONG i = 0; i < PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD - 1; i++) {
        CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, NULL, 0);
        PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);
    }

    LONG genBeforeE = __atomic_load_n(&ctx->TransportFailureGeneration, __ATOMIC_SEQ_CST);
    gMock.QueuedUpstreamReads = 3;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 3);

    WDFREQUEST reqEmptyE = DequeueInFlight();
    WDFREQUEST staleLate1 = DequeueInFlight();
    WDFREQUEST staleLate2 = DequeueInFlight();
    CHECK(reqEmptyE != NULL && staleLate1 != NULL && staleLate2 != NULL);

    CompleteTransportRequest(reqEmptyE, STATUS_SUCCESS, NULL, 0);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == FALSE);
    CHECK(__atomic_load_n(&ctx->TransportFailureGeneration, __ATOMIC_SEQ_CST) == genBeforeE + 1);
    CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 0);
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 2);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(gMock.CapturedPtpReportCount == 3);
    CHECK(gMock.CapturedPtpReports[2].IsButtonClicked == 0);
    CHECK(gMock.QueuedUpstreamReads == 2);

    /* Recover while the two pre-backoff reads are still in flight -> pool refills to 2 fresh reads. */
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == TRUE);
    CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 2);
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 4);

    WDFREQUEST freshE1 = DequeueInFlight();
    WDFREQUEST freshE2 = DequeueInFlight();
    CHECK(freshE1 != NULL && freshE2 != NULL);
    CHECK(WorkerRequestGetContext(freshE1)->TransportFailureGeneration == genBeforeE + 1);
    CHECK(WorkerRequestGetContext(freshE2)->TransportFailureGeneration == genBeforeE + 1);

    /* Late completions of the two pre-backoff reads after recovery are discarded cleanly. */
    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 120, 0, x3Start, y3Start, 3);
    CompleteTransportRequest(staleLate1, STATUS_SUCCESS, pkt, len);
    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 130, 0, x3Moved, y3Moved, 3);
    CompleteTransportRequest(staleLate2, STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(gMock.CapturedPtpReportCount == 3);
    CHECK(gMock.QueuedUpstreamReads == 2);
    CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 2);
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 2);

    /* Fresh post-recovery reads deliver clean 1-finger input with button up. */
    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 140, 0, x1, y1, 1);
    CompleteTransportRequest(freshE1, STATUS_SUCCESS, pkt, len);
    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 150, 0, x1, y1, 1);
    CompleteTransportRequest(freshE2, STATUS_SUCCESS, pkt, len);
    CHECK(gMock.CapturedPtpReportCount == 5);
    CHECK(gMock.CapturedPtpReports[3].IsButtonClicked == 0);
    CHECK(gMock.CapturedPtpReports[4].IsButtonClicked == 0);
    CHECK(gMock.QueuedUpstreamReads == 0);
    CheckPoolIdle(ctx);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestConsecutiveSpuriousBackoffResetsThreeFingerDrag\n");
}

/* Test 15: Healthy three-finger drag started after pairing/init or resume before the
 * initial 1-second configuration timer fires survives a successful PtpFilterRecoveryTimerCallback. */
static VOID TestThreeFingerDragSurvivesStartupConfigTimer(VOID)
{
    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    PDRIVER_CONTEXT drvCtx = PtpFilterDriverGetContext(gMock.ActiveDriver);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    ctx->VendorID = HID_VID_APPLE_BT;
    ctx->X.min = -3678;
    ctx->X.max = 3934;
    ctx->Y.min = -2478;
    ctx->Y.max = 2587;
    drvCtx->ThreeFingerDrag = TRUE;
    drvCtx->ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
    gMock.RegistryThreeFingerDrag = TRUE;
    gMock.CapturePtpReports = TRUE;

    UCHAR pkt[sizeof(TRACKPAD_REPORT_TYPE5) + 3 * sizeof(TRACKPAD_FINGER_TYPE5)];
    INT x3Start[3] = { 0, 100, 200 };
    INT y3Start[3] = { 0, 0, 0 };
    INT x3Moved1[3] = { 200, 300, 400 };
    INT y3Moved1[3] = { 0, 0, 0 };
    INT x3Moved2[3] = { 350, 450, 550 };
    INT y3Moved2[3] = { 0, 0, 0 };

    /* Part 1: Initial pairing/start path (PtpFilterStartTransportRecovery set DeviceConfigured=TRUE
     * and armed the 1-second configuration timer). Start a healthy 3-finger drag before it fires. */
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) != FALSE);
    gMock.QueuedUpstreamReads = 3;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 3);

    size_t len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 10, 0, x3Start, y3Start, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_ARMED);
    CHECK(gMock.CapturedPtpReportCount == 1);
    CHECK(gMock.CapturedPtpReports[0].IsButtonClicked == 0);

    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 20, 0, x3Moved1, y3Moved1, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(gMock.CapturedPtpReportCount == 2);
    CHECK(gMock.CapturedPtpReports[1].ContactCount == 1);
    CHECK(gMock.CapturedPtpReports[1].IsButtonClicked == 1);

    /* Normal 1-second startup configuration timer fires and succeeds -> must NOT reset the drag. */
    CHECK(gMock.QueuedUpstreamReads == 1);
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) != FALSE);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(ctx->ThreeFingerDragState.PendingRelease == TFD_FALSE);
    CHECK(gMock.CapturedPtpReportCount == 2);
    CHECK(gMock.QueuedUpstreamReads == 1);

    /* Subsequent healthy 3-finger frame continues dragging with button still down. */
    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 30, 0, x3Moved2, y3Moved2, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(gMock.CapturedPtpReportCount == 3);
    CHECK(gMock.CapturedPtpReports[2].ContactCount == 1);
    CHECK(gMock.CapturedPtpReports[2].IsButtonClicked == 1);
    CheckPoolIdle(ctx);

    /* Part 2: Resume after suspend (even after a prior-epoch spurious-read backoff).
     * A healthy 3-finger drag started in the resumed epoch before its 1-second configuration
     * timer fires must remain intact when PtpFilterRecoveryTimerCallback succeeds. */
    gMock.QueuedUpstreamReads = 1;
    PtpFilterInputReplenishTransportRequests(dev);
    for (LONG i = 0; i < PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD; i++) {
        CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, NULL, 0);
        if (i + 1 < PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD) {
            PtpFilterWorkItemCallback(ctx->HidTransportRecoveryWorkItem);
        }
    }
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) == FALSE);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CheckPoolIdle(ctx);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    CHECK(NT_SUCCESS(PtpFilterDeviceD0Exit(dev, WdfPowerDeviceD3Final)));
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) != FALSE);

    gMock.CapturedPtpReportCount = 0;
    gMock.QueuedUpstreamReads = 3;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(__atomic_load_n(&ctx->ActiveEpochTransportReads, __ATOMIC_SEQ_CST) == 3);

    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 40, 0, x3Start, y3Start, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 50, 0, x3Moved1, y3Moved1, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(gMock.CapturedPtpReportCount == 2);
    CHECK(gMock.CapturedPtpReports[1].IsButtonClicked == 1);

    /* Resume 1-second configuration timer fires and succeeds -> drag must survive. */
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(__atomic_load_n(&ctx->DeviceConfigured, __ATOMIC_SEQ_CST) != FALSE);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(ctx->ThreeFingerDragState.PendingRelease == TFD_FALSE);
    CHECK(gMock.CapturedPtpReportCount == 2);

    len = BuildMt2BtReportCoords(pkt, sizeof(pkt), 60, 0, x3Moved2, y3Moved2, 3);
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, pkt, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(gMock.CapturedPtpReportCount == 3);
    CHECK(gMock.CapturedPtpReports[2].ContactCount == 1);
    CHECK(gMock.CapturedPtpReports[2].IsButtonClicked == 1);
    CheckPoolIdle(ctx);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestThreeFingerDragSurvivesStartupConfigTimer\n");
}

/* Test 16: Three-finger drag timer calls must execute while holding ThreeFingerDragLock
 * with Wait == FALSE, preventing stale TFD_TIMER_STOP from cancelling a newer lift timer
 * and preventing a concurrent frame from re-arming the timer after reset. */
static size_t BuildMt2BtReport(
    UCHAR *buf,
    size_t bufCap,
    UINT32 timestamp,
    UCHAR fingerCount,
    INT baseX,
    INT baseY)
{
    size_t needed = sizeof(TRACKPAD_REPORT_TYPE5) + (size_t)fingerCount * sizeof(TRACKPAD_FINGER_TYPE5);
    CHECK(needed <= bufCap);
    memset(buf, 0, needed);

    TRACKPAD_REPORT_TYPE5 *mt = (TRACKPAD_REPORT_TYPE5 *)buf;
    mt->ReportId = 0x31;
    mt->Button = 0;
    mt->TimestampLow = timestamp & 0x1FU;
    mt->TimestampHigh = (UINT16)((timestamp >> 5) & 0x1FFFU);

    TRACKPAD_FINGER_TYPE5 *fingers = (TRACKPAD_FINGER_TYPE5 *)(buf + sizeof(TRACKPAD_REPORT_TYPE5));
    for (UCHAR i = 0; i < fingerCount; i++) {
        INT fx = baseX + (INT)i * 600;
        INT fy = baseY;
        fingers[i].AbsoluteX = (UINT32)(fx & 0x1FFF);
        fingers[i].AbsoluteY = (UINT32)(fy & 0x1FFF);
        fingers[i].Finger = 1;
        fingers[i].State = 4; /* valid active touch */
        fingers[i].TouchMajor = 10;
        fingers[i].TouchMinor = 10;
        fingers[i].Size = 10;
        fingers[i].Pressure = 50;
        fingers[i].Id = (UCHAR)(i + 1);
        fingers[i].Orientation = 0;
    }
    return needed;
}

static VOID SubmitMt2BtFrame(WDFDEVICE dev, const UCHAR *report, size_t reportLen)
{
    InterlockedIncrement(&gMock.QueuedUpstreamReads);
    CHECK(PtpFilterInputIssueTransportRequest(dev));
    WDFREQUEST req = DequeueInFlight();
    CHECK(req != NULL);
    CompleteTransportRequest(req, STATUS_SUCCESS, report, reportLen);
}

typedef struct _TFD_FRAME_THREAD_ARGS {
    WDFREQUEST Req;
    UCHAR Report[sizeof(TRACKPAD_REPORT_TYPE5) + 3 * sizeof(TRACKPAD_FINGER_TYPE5)];
    size_t ReportLen;
} TFD_FRAME_THREAD_ARGS;

static void *CompleteMt2FrameThread(void *arg)
{
    TFD_FRAME_THREAD_ARGS *args = (TFD_FRAME_THREAD_ARGS *)arg;
    CompleteTransportRequest(args->Req, STATUS_SUCCESS, args->Report, args->ReportLen);
    return NULL;
}

static VOID ArmSpinReleasePause(WDFSPINLOCK targetLock, LONG skipCount)
{
    pthread_mutex_lock(&gMock.SpinReleasePause.Lock);
    gMock.SpinReleasePause.TargetLock = targetLock;
    gMock.SpinReleasePause.Armed = TRUE;
    gMock.SpinReleasePause.SkipCount = skipCount;
    gMock.SpinReleasePause.Paused = FALSE;
    gMock.SpinReleasePause.AllowProceed = FALSE;
    pthread_mutex_unlock(&gMock.SpinReleasePause.Lock);
}

static VOID WaitForSpinReleasePause(VOID)
{
    pthread_mutex_lock(&gMock.SpinReleasePause.Lock);
    while (!gMock.SpinReleasePause.Paused) {
        pthread_cond_wait(&gMock.SpinReleasePause.Cond, &gMock.SpinReleasePause.Lock);
    }
    pthread_mutex_unlock(&gMock.SpinReleasePause.Lock);
}

static VOID ReleaseSpinReleasePause(VOID)
{
    pthread_mutex_lock(&gMock.SpinReleasePause.Lock);
    gMock.SpinReleasePause.AllowProceed = TRUE;
    pthread_cond_broadcast(&gMock.SpinReleasePause.Cond);
    pthread_mutex_unlock(&gMock.SpinReleasePause.Lock);
}

static VOID TestThreeFingerDragTimerLockSerialization(VOID)
{
    UCHAR report[sizeof(TRACKPAD_REPORT_TYPE5) + 3 * sizeof(TRACKPAD_FINGER_TYPE5)];
    size_t len;
    UINT32 ts = 100;

    ResetMockCounters();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    PDRIVER_CONTEXT drvCtx = PtpFilterDriverGetContext(gMock.ActiveDriver);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    ctx->X.min = -3678;
    ctx->X.max = 3934;
    ctx->Y.min = -2478;
    ctx->Y.max = 2587;
    drvCtx->ThreeFingerDrag = TRUE;
    drvCtx->ThreeFingerDragReleaseDelayMs = 300;

    /* Sub-case A: Direct lock-held + Wait==FALSE checks across input, timer callback, and reset. */
    ResetMockCounters();
    gMock.InterruptTime = 1000ULL * 10000ULL;

    /* 1. 3-finger touch -> ARMED */
    len = BuildMt2BtReport(report, sizeof(report), ts++, 3, 0, 0);
    SubmitMt2BtFrame(dev, report, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_ARMED);

    /* 2. 3-finger move past deadzone -> DRAGGING (triggers WdfTimerStop under lock) */
    gMock.InterruptTime += 10ULL * 10000ULL;
    len = BuildMt2BtReport(report, sizeof(report), ts++, 3, 400, 0);
    SubmitMt2BtFrame(dev, report, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
    CHECK(gMock.TfdTimerStopCalls == 1);
    CHECK(__atomic_load_n(&gMock.TfdTimerArmed, __ATOMIC_SEQ_CST) == 0);

    /* 3. 0-finger lift -> LIFT_DELAY (triggers WdfTimerStart under lock) */
    gMock.InterruptTime += 10ULL * 10000ULL;
    len = BuildMt2BtReport(report, sizeof(report), ts++, 0, 0, 0);
    SubmitMt2BtFrame(dev, report, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_LIFT_DELAY);
    CHECK(gMock.TfdTimerStartCalls == 1);
    CHECK(__atomic_load_n(&gMock.TfdTimerArmed, __ATOMIC_SEQ_CST) == 1);

    /* 4. Early timer callback -> re-arms timer via WdfTimerStart under lock */
    gMock.InterruptTime += 50ULL * 10000ULL;
    PtpFilterThreeFingerDragTimerCallback(ctx->ThreeFingerDragTimer);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_LIFT_DELAY);
    CHECK(gMock.TfdTimerStartCalls == 2);
    CHECK(__atomic_load_n(&gMock.TfdTimerArmed, __ATOMIC_SEQ_CST) == 1);

    /* 5. Reset -> stops timer via WdfTimerStop(..., FALSE) under lock */
    InterlockedIncrement(&gMock.QueuedUpstreamReads);
    PtpFilterResetThreeFingerDrag(dev);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(gMock.TfdTimerStopCalls == 2);
    CHECK(__atomic_load_n(&gMock.TfdTimerArmed, __ATOMIC_SEQ_CST) == 0);

    /* Sub-case B: Deterministic stale TFD_TIMER_STOP frame vs newer lift (TFD_TIMER_START) race.
     * Start in LIFT_DELAY, then advance time past release delay so Thread 1's frame transitions
     * LIFT_DELAY -> IDLE with TFD_TIMER_STOP (and IsButtonClicked == 0, so no synthetic down).
     * Pause Thread 1 immediately after releasing ThreeFingerDragLock while main thread starts a
     * new 3-finger drag and lifts into LIFT_DELAY (arming the timer). When Thread 1 resumes, its
     * TFD_TIMER_STOP must already have executed under the lock and must NOT cancel the new timer. */
    gMock.InterruptTime = 5000ULL * 10000ULL;
    len = BuildMt2BtReport(report, sizeof(report), ts++, 3, 0, 0);
    SubmitMt2BtFrame(dev, report, len);
    gMock.InterruptTime += 10ULL * 10000ULL;
    len = BuildMt2BtReport(report, sizeof(report), ts++, 3, 400, 0);
    SubmitMt2BtFrame(dev, report, len);
    gMock.InterruptTime += 10ULL * 10000ULL;
    len = BuildMt2BtReport(report, sizeof(report), ts++, 0, 0, 0);
    SubmitMt2BtFrame(dev, report, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_LIFT_DELAY);
    CHECK(__atomic_load_n(&gMock.TfdTimerArmed, __ATOMIC_SEQ_CST) == 1);

    /* Issue Thread 1's transport request before launching Thread 1. */
    gMock.InterruptTime += 400ULL * 10000ULL; /* past 300 ms release delay */
    InterlockedIncrement(&gMock.QueuedUpstreamReads);
    CHECK(PtpFilterInputIssueTransportRequest(dev));
    TFD_FRAME_THREAD_ARGS stopArgs;
    memset(&stopArgs, 0, sizeof(stopArgs));
    stopArgs.Req = DequeueInFlight();
    CHECK(stopArgs.Req != NULL);
    stopArgs.ReportLen = BuildMt2BtReport(stopArgs.Report, sizeof(stopArgs.Report), ts++, 0, 0, 0);

    ArmSpinReleasePause(ctx->ThreeFingerDragLock, 1);
    pthread_t stopThread;
    CHECK(pthread_create(&stopThread, NULL, CompleteMt2FrameThread, &stopArgs) == 0);
    WaitForSpinReleasePause();

    /* Thread 1 just released ThreeFingerDragLock after transitioning LIFT_DELAY -> IDLE.
     * Now perform a new 3-finger drag + lift into LIFT_DELAY on the main thread. */
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    gMock.InterruptTime += 10ULL * 10000ULL;
    len = BuildMt2BtReport(report, sizeof(report), ts++, 3, 0, 0);
    SubmitMt2BtFrame(dev, report, len);
    gMock.InterruptTime += 10ULL * 10000ULL;
    len = BuildMt2BtReport(report, sizeof(report), ts++, 3, 400, 0);
    SubmitMt2BtFrame(dev, report, len);
    gMock.InterruptTime += 10ULL * 10000ULL;
    len = BuildMt2BtReport(report, sizeof(report), ts++, 0, 0, 0);
    SubmitMt2BtFrame(dev, report, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_LIFT_DELAY);
    CHECK(__atomic_load_n(&gMock.TfdTimerArmed, __ATOMIC_SEQ_CST) == 1);

    /* Resume Thread 1: it must NOT cancel the newer lift-delay timer. */
    ReleaseSpinReleasePause();
    CHECK(pthread_join(stopThread, NULL) == 0);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_LIFT_DELAY);
    CHECK(__atomic_load_n(&gMock.TfdTimerArmed, __ATOMIC_SEQ_CST) == 1);

    /* Cleanly reset before Sub-case C. */
    InterlockedIncrement(&gMock.QueuedUpstreamReads);
    PtpFilterResetThreeFingerDrag(dev);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(__atomic_load_n(&gMock.TfdTimerArmed, __ATOMIC_SEQ_CST) == 0);

    /* Sub-case C: Deterministic lift-frame vs reset race.
     * Enter DRAGGING, then start Thread 1 with a 0-finger lift frame (TFD_TIMER_START) and
     * pause Thread 1 right after releasing ThreeFingerDragLock. Run PtpFilterResetThreeFingerDrag
     * while Thread 1 is paused, then resume Thread 1. The timer must remain disarmed after reset. */
    gMock.InterruptTime = 10000ULL * 10000ULL;
    len = BuildMt2BtReport(report, sizeof(report), ts++, 3, 0, 0);
    SubmitMt2BtFrame(dev, report, len);
    gMock.InterruptTime += 10ULL * 10000ULL;
    len = BuildMt2BtReport(report, sizeof(report), ts++, 3, 400, 0);
    SubmitMt2BtFrame(dev, report, len);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);

    gMock.InterruptTime += 10ULL * 10000ULL;
    InterlockedIncrement(&gMock.QueuedUpstreamReads);
    CHECK(PtpFilterInputIssueTransportRequest(dev));
    TFD_FRAME_THREAD_ARGS liftArgs;
    memset(&liftArgs, 0, sizeof(liftArgs));
    liftArgs.Req = DequeueInFlight();
    CHECK(liftArgs.Req != NULL);
    liftArgs.ReportLen = BuildMt2BtReport(liftArgs.Report, sizeof(liftArgs.Report), ts++, 0, 0, 0);

    ArmSpinReleasePause(ctx->ThreeFingerDragLock, 1);
    pthread_t liftThread;
    CHECK(pthread_create(&liftThread, NULL, CompleteMt2FrameThread, &liftArgs) == 0);
    WaitForSpinReleasePause();

    /* Thread 1 transitioned DRAGGING -> LIFT_DELAY and released ThreeFingerDragLock.
     * Reset now: stops the timer and resets state to IDLE under ThreeFingerDragLock. */
    InterlockedIncrement(&gMock.QueuedUpstreamReads);
    PtpFilterResetThreeFingerDrag(dev);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(__atomic_load_n(&gMock.TfdTimerArmed, __ATOMIC_SEQ_CST) == 0);

    /* Resume Thread 1: it must NOT re-arm the timer after reset. */
    ReleaseSpinReleasePause();
    CHECK(pthread_join(liftThread, NULL) == 0);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(__atomic_load_n(&gMock.TfdTimerArmed, __ATOMIC_SEQ_CST) == 0);
    CHECK(!TfdHasPendingRelease(&ctx->ThreeFingerDragState));
    CHECK(gMock.TfdTimerBlockingStopCalls == 0);

    PtpFilterSelfManagedIoCleanup(dev);
    CHECK(gMock.TfdTimerBlockingStopCalls == 1);
    CHECK(__atomic_load_n(&gMock.TfdTimerArmed, __ATOMIC_SEQ_CST) == 0);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestThreeFingerDragTimerLockSerialization\n");
}

/* Test 20: Wake-window 90Hz 0x02 mouse packet storm must NOT starve recovery timer.
 * Verifies:
 *   - PtpFilterSelfManagedIoInit and PtpFilterSelfManagedIoRestart arm HidTransportRecoveryTimer
 *     immediately with WDF_REL_TIMEOUT_IN_MS(0) (0 ms async passive-level dispatch).
 *   - 90 consecutive 0x02 mouse reports at ~11 ms intervals do not re-call WdfTimerStart
 *     or push out the deadline.
 *   - PtpFilterRecoveryTimerCallback clears RecoveryTimerArmed and replenishes transport
 *     reads back to full upstream queue depth.
 *   - Steady-state 0x02 reports when unarmed arm the timer once with PTP_RECOVERY_INPUT_TRIGGER_MS
 *     and subsequent 0x02 reports do not re-arm it. */
static VOID TestWakeWindowMousePacketStormDoesNotStarveRecovery(VOID)
{
    ResetMockCounters();
    gMock.InterruptTime = 1000ULL * 10000ULL;
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    UCHAR mouseReport[sizeof(MOUSE_REPORT)];
    memset(mouseReport, 0, sizeof(mouseReport));
    mouseReport[0] = 0x02;

    /* Part 1: Startup window (PtpFilterSelfManagedIoInit) */
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(gMock.RecoveryTimerStartCalls == 1);
    CHECK(gMock.LastRecoveryTimerDueTime == WDF_REL_TIMEOUT_IN_MS(0));
    CHECK(ctx->RecoveryTimerArmed == TRUE);
    CHECK(ctx->RecoveryRetryCount == 0);

    gMock.QueuedUpstreamReads = 2;
    PtpFilterInputReplenishTransportRequests(dev);
    CHECK(ctx->ActiveEpochTransportReads == 2);

    /* Inject 90 frames of 0x02 mouse reports spaced ~11 ms apart. */
    for (int i = 0; i < 90; i++) {
        gMock.InterruptTime += 11ULL * 10000ULL;
        if (gMock.InFlightCount == 0) {
            PtpFilterInputReplenishTransportRequests(dev);
        }
        WDFREQUEST req = DequeueInFlight();
        CHECK(req != NULL);
        CompleteTransportRequest(req, STATUS_SUCCESS, mouseReport, sizeof(mouseReport));
        CHECK(gMock.RecoveryTimerStartCalls == 1);
        CHECK(gMock.LastRecoveryTimerDueTime == WDF_REL_TIMEOUT_IN_MS(0));
        CHECK(ctx->RecoveryTimerArmed == TRUE);
    }
    /* Drain remaining in-flight read as 0x02 so ActiveEpochTransportReads drops to 0. */
    while (gMock.InFlightCount > 0) {
        WDFREQUEST req = DequeueInFlight();
        CHECK(req != NULL);
        CompleteTransportRequest(req, STATUS_SUCCESS, mouseReport, sizeof(mouseReport));
    }
    CHECK(ctx->ActiveEpochTransportReads == 0);
    CHECK(gMock.QueuedUpstreamReads == 2);
    CHECK(gMock.RecoveryTimerStartCalls == 1);

    /* Recovery timer fires -> configures multitouch and refills read pipeline to depth 2. */
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(ctx->RecoveryTimerArmed == FALSE);
    CHECK(ctx->RecoveryRetryCount == 0);
    CHECK(ctx->DeviceConfigured == TRUE);
    CHECK(ctx->ActiveEpochTransportReads == 2);
    CHECK(gMock.InFlightCount == 2);

    /* Part 2: Suspend + Restart wake window */
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    CHECK(ctx->RecoveryTimerArmed == FALSE);
    CHECK(ctx->RecoveryRetryCount == 0);
    while (gMock.InFlightCount > 0) {
        CompleteTransportRequest(DequeueInFlight(), STATUS_CANCELLED, NULL, 0);
    }

    gMock.RecoveryTimerStartCalls = 0;
    gMock.LastRecoveryTimerDueTime = -1;
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    CHECK(gMock.RecoveryTimerStartCalls == 1);
    CHECK(gMock.LastRecoveryTimerDueTime == WDF_REL_TIMEOUT_IN_MS(0));
    CHECK(ctx->RecoveryTimerArmed == TRUE);

    gMock.QueuedUpstreamReads = 2;
    PtpFilterInputReplenishTransportRequests(dev);
    for (int i = 0; i < 90; i++) {
        gMock.InterruptTime += 11ULL * 10000ULL;
        if (gMock.InFlightCount == 0) {
            PtpFilterInputReplenishTransportRequests(dev);
        }
        WDFREQUEST req = DequeueInFlight();
        CHECK(req != NULL);
        CompleteTransportRequest(req, STATUS_SUCCESS, mouseReport, sizeof(mouseReport));
        CHECK(gMock.RecoveryTimerStartCalls == 1);
        CHECK(gMock.LastRecoveryTimerDueTime == WDF_REL_TIMEOUT_IN_MS(0));
    }
    while (gMock.InFlightCount > 0) {
        CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, mouseReport, sizeof(mouseReport));
    }
    CHECK(ctx->ActiveEpochTransportReads == 0);

    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(ctx->RecoveryTimerArmed == FALSE);
    CHECK(ctx->ActiveEpochTransportReads == 2);

    /* Part 3: Steady-state unarmed 0x02 storm arms exactly once with short timeout. */
    gMock.RecoveryTimerStartCalls = 0;
    gMock.LastRecoveryTimerDueTime = -1;
    for (int i = 0; i < 10; i++) {
        gMock.InterruptTime += 11ULL * 10000ULL;
        if (gMock.InFlightCount == 0) {
            PtpFilterInputReplenishTransportRequests(dev);
        }
        WDFREQUEST req = DequeueInFlight();
        CHECK(req != NULL);
        CompleteTransportRequest(req, STATUS_SUCCESS, mouseReport, sizeof(mouseReport));
        CHECK(gMock.RecoveryTimerStartCalls == 1);
        CHECK(gMock.LastRecoveryTimerDueTime == WDF_REL_TIMEOUT_IN_MS(PTP_RECOVERY_INPUT_TRIGGER_MS));
        CHECK(ctx->RecoveryTimerArmed == TRUE);
    }
    while (gMock.InFlightCount > 0) {
        CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, mouseReport, sizeof(mouseReport));
    }
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(ctx->RecoveryTimerArmed == FALSE);
    CHECK(ctx->ActiveEpochTransportReads == 2);

    while (gMock.InFlightCount > 0) {
        CompleteTransportRequest(DequeueInFlight(), STATUS_CANCELLED, NULL, 0);
    }
    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestWakeWindowMousePacketStormDoesNotStarveRecovery\n");
}

/* Test 21: Malformed MT2 (0x31) packet storm respects RecoveryTimerArmed and ConfigurationInProgress. */
static VOID TestMalformedMt2StormGatedRecoveryTimer(VOID)
{
    ResetMockCounters();
    gMock.InterruptTime = 2000ULL * 10000ULL;
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    UCHAR shortMt2[3] = { 0x31, 0x01, 0x02 };
    UCHAR unalignedMt2[sizeof(TRACKPAD_REPORT_TYPE5) + 3];
    memset(unalignedMt2, 0, sizeof(unalignedMt2));
    unalignedMt2[0] = 0x31;

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(gMock.RecoveryTimerStartCalls == 1);
    CHECK(ctx->RecoveryTimerArmed == TRUE);

    gMock.QueuedUpstreamReads = 2;
    PtpFilterInputReplenishTransportRequests(dev);

    /* Sub-case A: While timer is already armed, malformed MT2 storm causes 0 re-arms. */
    for (int i = 0; i < 20; i++) {
        gMock.InterruptTime += 11ULL * 10000ULL;
        if (gMock.InFlightCount == 0) {
            PtpFilterInputReplenishTransportRequests(dev);
        }
        WDFREQUEST req = DequeueInFlight();
        CHECK(req != NULL);
        if ((i & 1) == 0) {
            CompleteTransportRequest(req, STATUS_SUCCESS, shortMt2, sizeof(shortMt2));
        } else {
            CompleteTransportRequest(req, STATUS_SUCCESS, unalignedMt2, sizeof(unalignedMt2));
        }
        CHECK(gMock.RecoveryTimerStartCalls == 1);
        CHECK(gMock.LastRecoveryTimerDueTime == WDF_REL_TIMEOUT_IN_MS(0));
    }

    /* Fire recovery timer so RecoveryTimerArmed becomes FALSE. */
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(ctx->RecoveryTimerArmed == FALSE);

    /* Sub-case B: While timer is unarmed, malformed MT2 storm arms exactly once. */
    gMock.RecoveryTimerStartCalls = 0;
    gMock.LastRecoveryTimerDueTime = -1;
    for (int i = 0; i < 20; i++) {
        gMock.InterruptTime += 11ULL * 10000ULL;
        if (gMock.InFlightCount == 0) {
            PtpFilterInputReplenishTransportRequests(dev);
        }
        WDFREQUEST req = DequeueInFlight();
        CHECK(req != NULL);
        CompleteTransportRequest(req, STATUS_SUCCESS, unalignedMt2, sizeof(unalignedMt2));
        CHECK(gMock.RecoveryTimerStartCalls == 1);
        CHECK(gMock.LastRecoveryTimerDueTime == WDF_REL_TIMEOUT_IN_MS(PTP_RECOVERY_INPUT_TRIGGER_MS));
        CHECK(ctx->RecoveryTimerArmed == TRUE);
    }

    /* Sub-case C: While ConfigurationInProgress != 0 (and timer unarmed), malformed
     * MT2 and 0x02 packets do not arm the timer. */
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(ctx->RecoveryTimerArmed == FALSE);
    gMock.RecoveryTimerStartCalls = 0;
    WdfSpinLockAcquire(ctx->RecoveryLock);
    InterlockedExchange(&ctx->ConfigurationInProgress, 1);
    WdfSpinLockRelease(ctx->RecoveryLock);

    if (gMock.InFlightCount == 0) {
        PtpFilterInputReplenishTransportRequests(dev);
    }
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, shortMt2, sizeof(shortMt2));
    CHECK(gMock.RecoveryTimerStartCalls == 0);
    CHECK(ctx->RecoveryTimerArmed == FALSE);

    WdfSpinLockAcquire(ctx->RecoveryLock);
    InterlockedExchange(&ctx->ConfigurationInProgress, 0);
    WdfSpinLockRelease(ctx->RecoveryLock);

    while (gMock.InFlightCount > 0) {
        CompleteTransportRequest(DequeueInFlight(), STATUS_CANCELLED, NULL, 0);
    }
    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestMalformedMt2StormGatedRecoveryTimer\n");
}

/* Test 22: Bounded exponential backoff (250, 500, 1000, 2000, 2000 ms) and reset on
 * success or PowerEpoch transition. */
static VOID TestRecoveryBackoffAndReset(VOID)
{
    ResetMockCounters();
    gMock.InterruptTime = 3000ULL * 10000ULL;
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    UCHAR mouseReport[sizeof(MOUSE_REPORT)];
    memset(mouseReport, 0, sizeof(mouseReport));
    mouseReport[0] = 0x02;

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(gMock.RecoveryTimerStartCalls == 1);
    CHECK(gMock.LastRecoveryTimerDueTime == WDF_REL_TIMEOUT_IN_MS(0));

    gMock.QueuedUpstreamReads = 2;

    /* Simulate 5 consecutive PtpFilterConfigureMultiTouch failures. */
    static const ULONG expectedMs[5] = { 250UL, 500UL, 1000UL, 2000UL, 2000UL };
    gMock.FailRequestSend = TRUE;
    for (ULONG i = 0; i < 5; i++) {
        gMock.InterruptTime += (ULONGLONG)expectedMs[i] * 10000ULL;
        LONG startsBefore = gMock.RecoveryTimerStartCalls;
        PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
        CHECK(gMock.RecoveryTimerStartCalls == startsBefore + 1);
        CHECK(gMock.LastRecoveryTimerDueTime == WDF_REL_TIMEOUT_IN_MS(expectedMs[i]));
        CHECK(ctx->RecoveryRetryCount == i + 1);
        CHECK(ctx->RecoveryTimerArmed == TRUE);
    }

    /* 0x02 mouse packet arriving during 2000 ms backoff must not shorten or re-arm timer. */
    gMock.FailRequestSend = FALSE;
    PtpFilterInputReplenishTransportRequests(dev);
    LONG startsBeforeMouse = gMock.RecoveryTimerStartCalls;
    CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, mouseReport, sizeof(mouseReport));
    CHECK(gMock.RecoveryTimerStartCalls == startsBeforeMouse);
    CHECK(gMock.LastRecoveryTimerDueTime == WDF_REL_TIMEOUT_IN_MS(2000));
    while (gMock.InFlightCount > 0) {
        CompleteTransportRequest(DequeueInFlight(), STATUS_SUCCESS, mouseReport, sizeof(mouseReport));
    }
    CHECK(ctx->ActiveEpochTransportReads == 0);

    /* Next recovery succeeds -> RecoveryRetryCount resets to 0 and read depth refills to 2. */
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(ctx->RecoveryRetryCount == 0);
    CHECK(ctx->RecoveryTimerArmed == FALSE);
    CHECK(ctx->DeviceConfigured == TRUE);
    CHECK(ctx->ActiveEpochTransportReads == 2);
    CHECK(gMock.InFlightCount == 2);

    /* Force 3 failures again, then verify Suspend + Restart resets backoff and arms 0 ms. */
    gMock.FailRequestSend = TRUE;
    for (ULONG i = 0; i < 3; i++) {
        PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    }
    CHECK(ctx->RecoveryRetryCount == 3);
    CHECK(gMock.LastRecoveryTimerDueTime == WDF_REL_TIMEOUT_IN_MS(1000));
    gMock.FailRequestSend = FALSE;

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    CHECK(ctx->RecoveryRetryCount == 0);
    CHECK(ctx->RecoveryTimerArmed == FALSE);
    while (gMock.InFlightCount > 0) {
        CompleteTransportRequest(DequeueInFlight(), STATUS_CANCELLED, NULL, 0);
    }

    gMock.RecoveryTimerStartCalls = 0;
    gMock.LastRecoveryTimerDueTime = -1;
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    CHECK(ctx->RecoveryRetryCount == 0);
    CHECK(ctx->RecoveryTimerArmed == TRUE);
    CHECK(gMock.RecoveryTimerStartCalls == 1);
    CHECK(gMock.LastRecoveryTimerDueTime == WDF_REL_TIMEOUT_IN_MS(0));

    /* First recovery after restart succeeds and replenishes full read depth. */
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(ctx->RecoveryRetryCount == 0);
    CHECK(ctx->RecoveryTimerArmed == FALSE);
    CHECK(ctx->ActiveEpochTransportReads == 2);

    while (gMock.InFlightCount > 0) {
        CompleteTransportRequest(DequeueInFlight(), STATUS_CANCELLED, NULL, 0);
    }
    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestDevice(dev);
    CHECK(gMock.LiveRequests == 0 && gMock.LiveMemories == 0);
    printf("PASS: TestRecoveryBackoffAndReset\n");
}

int main(void)
{
    TestDelayedCompletionSteadyState();
    TestCrossThreadHandoffWhileUnwinding();
    TestInlineCompletionAndImmediateReuse();
    TestSendFormatAndReuseFailures();
    TestCancellationDuringRemoval();
    TestPartialPoolAllocation();
    TestMultithreadedIssueAndCompletionStress();
    TestHapticFeedbackFailureAfterClickAndSuspendRaces();
    TestHapticTargetRestartFailureBatteryAndRecovery();
    TestDeferredHapticWorkerPausedBeforeWriteLockAcrossNewerReload();
    TestGuardedReloadTransactionBatteryAndSuspendCancellation();
    TestThreeFingerDragResetOnTransportRecovery();
    TestThreeFingerDragSurvivesInitialConfigTimer();
    TestDelayedSameEpochCompletionAcrossFailedGeneration();
    TestSleepWakeStaleCompletionReplenishment();
    TestConsecutiveEmptyAndUnhandledFrameBackoff();
    TestConsecutiveSpuriousBackoffResetsThreeFingerDrag();
    TestThreeFingerDragSurvivesStartupConfigTimer();
    TestThreeFingerDragTimerLockSerialization();
    TestWakeWindowMousePacketStormDoesNotStarveRecovery();
    TestMalformedMt2StormGatedRecoveryTimer();
    TestRecoveryBackoffAndReset();
    printf("PASSED: %ld checks across all HID read pool, haptic, and lifecycle scenarios.\n",
           (long)__atomic_load_n(&gChecksPassed, __ATOMIC_RELAXED));
    return 0;
}
