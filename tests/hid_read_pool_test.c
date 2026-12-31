// hid_read_pool_test.c: Host-side KMDF unit and concurrency tests for the
// preallocated HID read WDFREQUEST/WDFMEMORY pool in AmtPtpHidFilter.
//
// Compiles AmtPtpHidFilter/Device.c and AmtPtpHidFilter/Input.c directly
// against tests/wdf_shims/ and exercises:
//   1. Delayed completion (steady-state depth 2, 1,250 reports = 10s @ 125 Hz)
//   2. Cross-thread delayed completion racing with WdfRequestSend unwind
//   3. Inline (synchronous) completion, HIDCLASS re-entrancy, and immediate reuse
//   4. Send failure, format failure, and WdfRequestReuse failure (pooled & fallback)
//   5. Cancellation during device removal (pooled + overflow fallback + unwind race)
//   6. Partial (2/4, 3/4) and zero (0/4) pool allocation fallback
//   7. Multi-threaded concurrent issue + completion stress
//   8. Haptic feedback failure-after-click retry and suspend-during-write epoch races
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
    volatile LONG RefCount;
    BOOLEAN Deleted;
    BOOLEAN Formatted;
    BOOLEAN Reused;
    volatile LONG InWdfRequestSend; /* Mock invariant: 1 while WdfRequestSend is on stack */
    volatile LONG InFlight;         /* Mock invariant: 1 while owned by lower target */
    NTSTATUS Status;
    SIZE_T Information;
    WDFMEMORY OutMemory;
    PFN_WDF_REQUEST_COMPLETION_ROUTINE CompletionCb;
    WDFCONTEXT CompletionCtx;
    IRP Irp;
    pthread_mutex_t SpinLock;
} MOCK_OBJECT;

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

static struct {
    LONG RequestCreateCalls;
    LONG MemoryCreateCalls;
    LONG LookasideAllocCalls;
    LONG ObjectDeleteCalls;
    LONG RequestReuseCalls;
    LONG FormatIoctlCalls;
    LONG RequestSendCalls;
    LONG TimerStartCalls;
    LONG WorkItemEnqueueCalls;
    LONG DeviceSetFailedCalls;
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

    WDFDEVICE ActiveDevice;
    WDFDRIVER ActiveDriver;

    pthread_mutex_t InFlightLock;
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
    NTSTATUS (*OnSyncFeatureReport)(WDFDEVICE dev, UCHAR reportId, UCHAR subCmd);
} gMock;

static VOID InitMockOnce(VOID)
{
    static BOOLEAN initialized = FALSE;
    if (!initialized) {
        pthread_mutex_init(&gMock.InFlightLock, NULL);
        pthread_mutex_init(&gMock.Race.Lock, NULL);
        pthread_cond_init(&gMock.Race.Cond, NULL);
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
    gMock.WorkItemEnqueueCalls = 0;
    gMock.DeviceSetFailedCalls = 0;
    gMock.FailRequestCreateAfter = -1;
    gMock.FailMemoryCreateAfter = -1;
    gMock.FailRequestReuse = FALSE;
    gMock.FailFormatIoctl = FALSE;
    gMock.FailRequestSend = FALSE;
    gMock.SyncCompleteInSend = FALSE;
    gMock.ReenterOnUpstreamComplete = FALSE;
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
    gMock.OnSyncFeatureReport = NULL;
}

static VOID CheckPoolIdle(PDEVICE_CONTEXT ctx)
{
    CHECK(__atomic_load_n(&ctx->OutstandingTransportReads, __ATOMIC_SEQ_CST) == 0);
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
        if (o->Type == OBJ_MEMORY) {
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
    UNREFERENCED_PARAMETER(target);
    CHECK(req != NULL && !req->Deleted && req->Formatted);
    CHECK(InterlockedCompareExchange(&req->InWdfRequestSend, 1, 0) == 0);
    InterlockedIncrement(&gMock.RequestSendCalls);

    if (opts != NULL && (opts->Flags & WDF_REQUEST_SEND_OPTION_SYNCHRONOUS) != 0) {
        NTSTATUS syncStatus = STATUS_SUCCESS;
        PHID_XFER_PACKET pkt = (PHID_XFER_PACKET)req->Irp.UserBuffer;
        UCHAR reportId = pkt ? pkt->reportId : 0;
        UCHAR subCmd = (pkt && pkt->reportBuffer && pkt->reportBufferLen > 1)
            ? pkt->reportBuffer[1]
            : 0;

        if (reportId == 0xF2 && subCmd == 0x22) {
            InterlockedIncrement(&gMock.ClickFeatureReportCalls);
        } else if (reportId == 0xF2 && subCmd == 0x23) {
            InterlockedIncrement(&gMock.ReleaseFeatureReportCalls);
        }

        if (gMock.OnSyncFeatureReport != NULL) {
            syncStatus = gMock.OnSyncFeatureReport(gMock.ActiveDevice, reportId, subCmd);
        }

        req->Status = syncStatus;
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
    UNREFERENCED_PARAMETER(req);
    UNREFERENCED_PARAMETER(status);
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

NTSTATUS WdfRequestRetrieveOutputMemory(WDFREQUEST req, WDFMEMORY *mem)
{
    *mem = req->OutMemory;
    return STATUS_SUCCESS;
}

NTSTATUS WdfMemoryCopyFromBuffer(WDFMEMORY mem, SIZE_T offset, PVOID buf, SIZE_T numBytes)
{
    UNREFERENCED_PARAMETER(mem);
    UNREFERENCED_PARAMETER(offset);
    UNREFERENCED_PARAMETER(buf);
    UNREFERENCED_PARAMETER(numBytes);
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
    } else if (obj->Type == OBJ_MEMORY) {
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
    UNREFERENCED_PARAMETER(timer);
    UNREFERENCED_PARAMETER(dueTime);
    InterlockedIncrement(&gMock.TimerStartCalls);
    return TRUE;
}

BOOLEAN WdfTimerStop(WDFTIMER timer, BOOLEAN wait)
{
    UNREFERENCED_PARAMETER(timer);
    UNREFERENCED_PARAMETER(wait);
    return TRUE;
}

VOID WdfWorkItemEnqueue(WDFWORKITEM workItem)
{
    UNREFERENCED_PARAMETER(workItem);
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
}

VOID WdfSpinLockRelease(WDFSPINLOCK lock)
{
    CHECK(lock != NULL);
    CHECK(pthread_mutex_unlock(&lock->SpinLock) == 0);
}

NTSTATUS WdfWaitLockCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFWAITLOCK *lock)
{
    MOCK_OBJECT *o = AllocObj(OBJ_WAITLOCK, attrs ? attrs->ParentObject : NULL, 0);
    CHECK(pthread_mutex_init(&o->SpinLock, NULL) == 0);
    *lock = o;
    return STATUS_SUCCESS;
}

NTSTATUS WdfWaitLockAcquire(WDFWAITLOCK lock, LONGLONG *timeout)
{
    UNREFERENCED_PARAMETER(timeout);
    CHECK(lock != NULL);
    CHECK(pthread_mutex_lock(&lock->SpinLock) == 0);
    return STATUS_SUCCESS;
}

VOID WdfWaitLockRelease(WDFWAITLOCK lock)
{
    CHECK(lock != NULL);
    CHECK(pthread_mutex_unlock(&lock->SpinLock) == 0);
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
    UNREFERENCED_PARAMETER(cfg);
    UNREFERENCED_PARAMETER(attrs);
    UNREFERENCED_PARAMETER(timer);
    return STATUS_SUCCESS;
}

NTSTATUS WdfWorkItemCreate(WDF_WORKITEM_CONFIG *cfg, PWDF_OBJECT_ATTRIBUTES attrs, WDFWORKITEM *wi)
{
    UNREFERENCED_PARAMETER(cfg);
    UNREFERENCED_PARAMETER(attrs);
    UNREFERENCED_PARAMETER(wi);
    return STATUS_SUCCESS;
}

/* Stubs for other AmtPtpHidFilter translation units referenced by Device.c */
NTSTATUS PtpFilterDetourWindowsHIDStack(WDFDEVICE Device)
{
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(Device);
    ctx->IsHidIoDetourCompleted = TRUE;
    ctx->HidIoTarget = AllocObj(OBJ_TARGET, Device, 0);
    return STATUS_SUCCESS;
}

VOID PtpFilterHapticTrackpadAdded(WDFDRIVER d) { UNREFERENCED_PARAMETER(d); }
VOID PtpFilterHapticTrackpadRemoved(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); }
VOID PtpFilterHapticTrackpadStarted(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); }
VOID PtpFilterHapticTrackpadStopped(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); }
NTSTATUS PtpFilterCreateControlDevice(WDFDRIVER d) { UNREFERENCED_PARAMETER(d); return STATUS_SUCCESS; }
VOID PtpFilterDeleteControlDevice(WDFOBJECT o) { UNREFERENCED_PARAMETER(o); }
NTSTATUS PtpFilterIoQueueInitialize(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); return STATUS_SUCCESS; }
VOID PtpFilterReadSettings(PDRIVER_CONTEXT c) { UNREFERENCED_PARAMETER(c); }
VOID PtpBatteryInitialize(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); }
VOID PtpBatteryStart(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); }
NTSTATUS PtpBatterySuspend(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); return STATUS_SUCCESS; }

static WDFDEVICE CreateTestDevice(VOID)
{
    InitMockOnce();
    WDFDRIVER drv = AllocObj(OBJ_DRIVER, NULL, sizeof(DRIVER_CONTEXT));
    WDFDEVICE dev = AllocObj(OBJ_DEVICE, drv, sizeof(DEVICE_CONTEXT));
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    ctx->Device = dev;
    ctx->HidReadQueue = AllocObj(OBJ_QUEUE, dev, 0);
    ctx->HidReadBufferLookaside = AllocObj(OBJ_LOOKASIDE, dev, 0);
    ctx->HidTransportRecoveryTimer = AllocObj(OBJ_TIMER, dev, 0);
    ctx->HidTransportRecoveryWorkItem = AllocObj(OBJ_WORKITEM, dev, 0);
    ctx->HapticFeedbackWorkItem = AllocObj(OBJ_WORKITEM, dev, 0);
    ctx->HapticGeneration = 1;
    CHECK(NT_SUCCESS(WdfSpinLockCreate(NULL, &ctx->RecoveryLock)));
    CHECK(NT_SUCCESS(WdfWaitLockCreate(NULL, &ctx->HapticFeedbackLock)));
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
    printf("PASSED: %ld checks across all HID read pool, fallback, and haptic scenarios.\n",
           (long)__atomic_load_n(&gChecksPassed, __ATOMIC_RELAXED));
    return 0;
}
