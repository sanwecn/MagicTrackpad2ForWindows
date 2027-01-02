// input_concurrency_test.c: Multi-threaded ThreadSanitizer regression tests for
// AmtPtpHidFilter/Input.c decoder state serialization, settings snapshot coherence,
// atomic OutstandingTransportReads replenishment, and USB-style decoder state locking.
//
// Compiles AmtPtpHidFilter/Input.c directly against tests/wdf_shims/ and drives:
//   - Concurrent DISPATCH_LEVEL HID read completions (PtpFilterInputRequestCompletionCallback)
//     with real MT2 0x31 TRACKPAD_REPORT_TYPE5 frames
//   - Concurrent PASSIVE_LEVEL settings publications (PtpFilterPublishSettingsSnapshot)
//   - Concurrent DISPATCH_LEVEL settings snapshot reads (PtpFilterReadSettingsSnapshot)
//   - Concurrent DISPATCH_LEVEL transport replenishment (PtpFilterInputReplenishTransportRequests)
//   - IRQL guardrail asserting WdfWaitLockAcquire is never called at DISPATCH_LEVEL

#define _POSIX_C_SOURCE 200809L
#include <Driver.h>
#include <Mt2Decoder.h>
#include <pthread.h>
#include <sched.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

static int gFailures = 0;
static LONG gChecks = 0;

#define CHECK(cond) do { \
    __atomic_add_fetch(&gChecks, 1, __ATOMIC_RELAXED); \
    if (!(cond)) { \
        fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
        __atomic_add_fetch(&gFailures, 1, __ATOMIC_SEQ_CST); \
    } \
} while (0)

/* Thread-local IRQL simulation: TRUE when running DISPATCH_LEVEL callbacks. */
static _Thread_local BOOLEAN gAtDispatchLevel = FALSE;

typedef enum _MOCK_OBJ_TYPE {
    OBJ_DRIVER = 1,
    OBJ_DEVICE,
    OBJ_QUEUE,
    OBJ_TARGET,
    OBJ_LOOKASIDE,
    OBJ_REQUEST,
    OBJ_MEMORY,
    OBJ_TIMER,
    OBJ_WORKITEM,
    OBJ_SPINLOCK,
    OBJ_WAITLOCK
} MOCK_OBJ_TYPE;

typedef struct _MOCK_OBJECT {
    MOCK_OBJ_TYPE Type;
    WDFOBJECT Parent;
    PVOID Context;
    SIZE_T ContextSize;
    pthread_mutex_t Lock;

    /* Memory fields */
    UCHAR Buffer[REPORT_BUFFER_SIZE];
    SIZE_T BufferSize;

    /* Request fields */
    NTSTATUS Status;
    SIZE_T Information;
    WDFMEMORY OutputMemory;
    PFN_WDF_REQUEST_COMPLETION_ROUTINE CompletionRoutine;
    WDFCONTEXT CompletionContext;
} MOCK_OBJECT;

#define UPSTREAM_QUEUE_CAP 256
#define TRANSPORT_RING_CAP 256

typedef struct _MOCK_STATE {
    WDFDRIVER ActiveDriver;
    WDFDEVICE ActiveDevice;

    pthread_mutex_t QueueLock;
    WDFREQUEST UpstreamQueue[UPSTREAM_QUEUE_CAP];
    ULONG UpstreamHead;
    ULONG UpstreamTail;
    ULONG UpstreamCount;

    pthread_mutex_t TransportLock;
    WDFREQUEST TransportRing[TRANSPORT_RING_CAP];
    ULONG TransportHead;
    ULONG TransportTail;
    ULONG TransportCount;

    volatile LONG CompletedUpstreamReports;
    volatile LONG DeviceFailedCalls;
    volatile LONG TimerStarts;
    volatile LONG TimerStops;
    volatile LONG WorkItemEnqueues;
    volatile LONG StopFlag;
} MOCK_STATE;

static MOCK_STATE gMock;

static MOCK_OBJECT* AllocObj(MOCK_OBJ_TYPE type, WDFOBJECT parent, SIZE_T ctxSize)
{
    MOCK_OBJECT *obj = (MOCK_OBJECT *)calloc(1, sizeof(MOCK_OBJECT));
    CHECK(obj != NULL);
    obj->Type = type;
    obj->Parent = parent;
    obj->ContextSize = ctxSize;
    if (ctxSize > 0) {
        obj->Context = calloc(1, ctxSize);
        CHECK(obj->Context != NULL);
    }
    if (type == OBJ_SPINLOCK || type == OBJ_WAITLOCK) {
        CHECK(pthread_mutex_init(&obj->Lock, NULL) == 0);
    }
    return obj;
}

static VOID FreeObj(MOCK_OBJECT *obj)
{
    if (obj == NULL) {
        return;
    }
    if (obj->Type == OBJ_SPINLOCK || obj->Type == OBJ_WAITLOCK) {
        pthread_mutex_destroy(&obj->Lock);
    }
    free(obj->Context);
    free(obj);
}

/* ---- WDF shims required by AmtPtpHidFilter/Input.c ---- */

PVOID MockGetContext(WDFOBJECT obj)
{
    CHECK(obj != NULL && obj->Context != NULL);
    return obj->Context;
}

ULONGLONG KeQueryInterruptTime(VOID)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (ULONGLONG)ts.tv_sec * 10000000ULL + (ULONGLONG)(ts.tv_nsec / 100);
}

WDFDRIVER WdfGetDriver(VOID)
{
    return gMock.ActiveDriver;
}

NTSTATUS WdfSpinLockCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFSPINLOCK *lock)
{
    WDFOBJECT parent = attrs ? attrs->ParentObject : NULL;
    *lock = AllocObj(OBJ_SPINLOCK, parent, 0);
    return STATUS_SUCCESS;
}

VOID WdfSpinLockAcquire(WDFSPINLOCK lock)
{
    CHECK(lock != NULL && lock->Type == OBJ_SPINLOCK);
    pthread_mutex_lock(&lock->Lock);
}

VOID WdfSpinLockRelease(WDFSPINLOCK lock)
{
    CHECK(lock != NULL && lock->Type == OBJ_SPINLOCK);
    pthread_mutex_unlock(&lock->Lock);
}

NTSTATUS WdfWaitLockCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFWAITLOCK *lock)
{
    WDFOBJECT parent = attrs ? attrs->ParentObject : NULL;
    *lock = AllocObj(OBJ_WAITLOCK, parent, 0);
    return STATUS_SUCCESS;
}

NTSTATUS WdfWaitLockAcquire(WDFWAITLOCK lock, LARGE_INTEGER *timeout)
{
    UNREFERENCED_PARAMETER(timeout);
    /* WDFWAITLOCK must never be acquired at DISPATCH_LEVEL. */
    CHECK(!gAtDispatchLevel);
    CHECK(lock != NULL && lock->Type == OBJ_WAITLOCK);
    pthread_mutex_lock(&lock->Lock);
    return STATUS_SUCCESS;
}

VOID WdfWaitLockRelease(WDFWAITLOCK lock)
{
    CHECK(lock != NULL && lock->Type == OBJ_WAITLOCK);
    pthread_mutex_unlock(&lock->Lock);
}

NTSTATUS WdfRequestCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFIOTARGET target, WDFREQUEST *req)
{
    SIZE_T ctxSize = attrs ? attrs->ContextSizeOverride : sizeof(WORKER_REQUEST_CONTEXT);
    WDFOBJECT parent = attrs ? attrs->ParentObject : NULL;
    UNREFERENCED_PARAMETER(target);
    if (ctxSize == 0) {
        ctxSize = sizeof(WORKER_REQUEST_CONTEXT);
    }
    *req = AllocObj(OBJ_REQUEST, parent, ctxSize);
    return STATUS_SUCCESS;
}

NTSTATUS WdfRequestReuse(WDFREQUEST req, PWDF_REQUEST_REUSE_PARAMS params)
{
    CHECK(req != NULL && req->Type == OBJ_REQUEST);
    req->Status = params ? params->Status : STATUS_SUCCESS;
    req->Information = 0;
    req->CompletionRoutine = NULL;
    req->CompletionContext = NULL;
    return STATUS_SUCCESS;
}

NTSTATUS WdfMemoryCreateFromLookaside(WDFLOOKASIDE lookaside, WDFMEMORY *mem)
{
    MOCK_OBJECT *m = AllocObj(OBJ_MEMORY, lookaside, 0);
    m->BufferSize = REPORT_BUFFER_SIZE;
    *mem = m;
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
    CHECK(req != NULL && req->Type == OBJ_REQUEST);
    req->OutputMemory = outBuf;
    return STATUS_SUCCESS;
}

VOID WdfRequestSetCompletionRoutine(WDFREQUEST req, PFN_WDF_REQUEST_COMPLETION_ROUTINE cb, WDFCONTEXT ctx)
{
    CHECK(req != NULL && req->Type == OBJ_REQUEST);
    req->CompletionRoutine = cb;
    req->CompletionContext = ctx;
}

BOOLEAN WdfRequestSend(WDFREQUEST req, WDFIOTARGET target, PWDF_REQUEST_SEND_OPTIONS opts)
{
    BOOLEAN enqueued = FALSE;
    UNREFERENCED_PARAMETER(target);
    UNREFERENCED_PARAMETER(opts);
    CHECK(req != NULL && req->Type == OBJ_REQUEST);

    pthread_mutex_lock(&gMock.TransportLock);
    if (gMock.TransportCount < TRANSPORT_RING_CAP) {
        gMock.TransportRing[gMock.TransportTail] = req;
        gMock.TransportTail = (gMock.TransportTail + 1) % TRANSPORT_RING_CAP;
        gMock.TransportCount++;
        enqueued = TRUE;
    }
    pthread_mutex_unlock(&gMock.TransportLock);

    if (!enqueued) {
        req->Status = STATUS_INSUFFICIENT_RESOURCES;
        return FALSE;
    }
    return TRUE;
}

NTSTATUS WdfRequestGetStatus(WDFREQUEST req)
{
    CHECK(req != NULL && req->Type == OBJ_REQUEST);
    return req->Status;
}

SIZE_T WdfRequestGetInformation(WDFREQUEST req)
{
    CHECK(req != NULL && req->Type == OBJ_REQUEST);
    return req->Information;
}

VOID WdfRequestSetInformation(WDFREQUEST req, SIZE_T info)
{
    CHECK(req != NULL && req->Type == OBJ_REQUEST);
    req->Information = info;
}

NTSTATUS WdfRequestForwardToIoQueue(WDFREQUEST req, WDFQUEUE queue)
{
    NTSTATUS status = STATUS_INSUFFICIENT_RESOURCES;
    UNREFERENCED_PARAMETER(queue);
    CHECK(req != NULL && req->Type == OBJ_REQUEST);

    pthread_mutex_lock(&gMock.QueueLock);
    if (gMock.UpstreamCount < UPSTREAM_QUEUE_CAP) {
        gMock.UpstreamQueue[gMock.UpstreamTail] = req;
        gMock.UpstreamTail = (gMock.UpstreamTail + 1) % UPSTREAM_QUEUE_CAP;
        gMock.UpstreamCount++;
        status = STATUS_SUCCESS;
    }
    pthread_mutex_unlock(&gMock.QueueLock);

    return status;
}

NTSTATUS WdfRequestRequeue(WDFREQUEST req)
{
    return WdfRequestForwardToIoQueue(req, NULL);
}

VOID WdfIoQueueGetState(WDFQUEUE queue, ULONG *queueRequests, ULONG *driverRequests)
{
    UNREFERENCED_PARAMETER(queue);
    pthread_mutex_lock(&gMock.QueueLock);
    if (queueRequests) {
        *queueRequests = gMock.UpstreamCount;
    }
    if (driverRequests) {
        *driverRequests = 0;
    }
    pthread_mutex_unlock(&gMock.QueueLock);
}

NTSTATUS WdfIoQueueRetrieveNextRequest(WDFQUEUE queue, WDFREQUEST *req)
{
    NTSTATUS status = STATUS_NO_MORE_ENTRIES;
    UNREFERENCED_PARAMETER(queue);

    pthread_mutex_lock(&gMock.QueueLock);
    if (gMock.UpstreamCount > 0) {
        *req = gMock.UpstreamQueue[gMock.UpstreamHead];
        gMock.UpstreamHead = (gMock.UpstreamHead + 1) % UPSTREAM_QUEUE_CAP;
        gMock.UpstreamCount--;
        status = STATUS_SUCCESS;
    }
    pthread_mutex_unlock(&gMock.QueueLock);

    return status;
}

NTSTATUS WdfRequestRetrieveOutputMemory(WDFREQUEST req, WDFMEMORY *mem)
{
    CHECK(req != NULL && req->Type == OBJ_REQUEST && req->OutputMemory != NULL);
    *mem = req->OutputMemory;
    return STATUS_SUCCESS;
}

NTSTATUS WdfMemoryCopyFromBuffer(WDFMEMORY mem, SIZE_T offset, PVOID buf, SIZE_T numBytes)
{
    CHECK(mem != NULL && mem->Type == OBJ_MEMORY);
    CHECK(offset + numBytes <= mem->BufferSize);
    memcpy(mem->Buffer + offset, buf, numBytes);
    return STATUS_SUCCESS;
}

PVOID WdfMemoryGetBuffer(WDFMEMORY mem, SIZE_T *size)
{
    CHECK(mem != NULL && mem->Type == OBJ_MEMORY);
    if (size) {
        *size = mem->BufferSize;
    }
    return mem->Buffer;
}

VOID WdfRequestComplete(WDFREQUEST req, NTSTATUS status)
{
    CHECK(req != NULL && req->Type == OBJ_REQUEST);
    req->Status = status;
    if (NT_SUCCESS(status) && req->Information == sizeof(PTP_REPORT)) {
        const PTP_REPORT *rep = (const PTP_REPORT *)req->OutputMemory->Buffer;
        CHECK(rep->ReportID == REPORTID_MULTITOUCH);
        CHECK(rep->ContactCount <= PTP_MAX_CONTACT_POINTS);
        InterlockedIncrement(&gMock.CompletedUpstreamReports);
    }
    FreeObj(req->OutputMemory);
    FreeObj(req);
}

VOID WdfObjectDelete(WDFOBJECT obj)
{
    FreeObj(obj);
}

VOID WdfDeviceSetFailed(WDFDEVICE dev, WDF_DEVICE_FAILED_ACTION action)
{
    UNREFERENCED_PARAMETER(dev);
    UNREFERENCED_PARAMETER(action);
    InterlockedIncrement(&gMock.DeviceFailedCalls);
}

BOOLEAN WdfTimerStart(WDFTIMER timer, LONGLONG dueTime)
{
    UNREFERENCED_PARAMETER(timer);
    UNREFERENCED_PARAMETER(dueTime);
    InterlockedIncrement(&gMock.TimerStarts);
    return TRUE;
}

BOOLEAN WdfTimerStop(WDFTIMER timer, BOOLEAN wait)
{
    UNREFERENCED_PARAMETER(timer);
    UNREFERENCED_PARAMETER(wait);
    InterlockedIncrement(&gMock.TimerStops);
    return TRUE;
}

VOID WdfWorkItemEnqueue(WDFWORKITEM workItem)
{
    UNREFERENCED_PARAMETER(workItem);
    InterlockedIncrement(&gMock.WorkItemEnqueues);
}

WDFDEVICE WdfWorkItemGetParentObject(WDFWORKITEM workItem)
{
    CHECK(workItem != NULL);
    return workItem->Parent;
}

WDFDEVICE WdfTimerGetParentObject(WDFTIMER timer)
{
    CHECK(timer != NULL);
    return timer->Parent;
}

NTSTATUS WdfTimerCreate(WDF_TIMER_CONFIG *config, PWDF_OBJECT_ATTRIBUTES attrs, WDFTIMER *timer)
{
    UNREFERENCED_PARAMETER(config);
    WDFOBJECT parent = attrs ? attrs->ParentObject : NULL;
    *timer = AllocObj(OBJ_TIMER, parent, 0);
    return STATUS_SUCCESS;
}

NTSTATUS WdfWorkItemCreate(WDF_WORKITEM_CONFIG *config, PWDF_OBJECT_ATTRIBUTES attrs, WDFWORKITEM *workItem)
{
    UNREFERENCED_PARAMETER(config);
    WDFOBJECT parent = attrs ? attrs->ParentObject : NULL;
    *workItem = AllocObj(OBJ_WORKITEM, parent, 0);
    return STATUS_SUCCESS;
}

VOID WdfWorkItemFlush(WDFWORKITEM workItem)
{
    UNREFERENCED_PARAMETER(workItem);
}

NTSTATUS PtpFilterConfigureMultiTouch(WDFDEVICE dev)
{
    UNREFERENCED_PARAMETER(dev);
    return STATUS_SUCCESS;
}

/* ---- Helpers for building valid MT2 0x31 packets ---- */

static VOID BuildMt2Packet(
    UCHAR *buf,
    SIZE_T *outLen,
    ULONG seq,
    ULONG tid)
{
    TRACKPAD_REPORT_TYPE5 *hdr = (TRACKPAD_REPORT_TYPE5 *)buf;
    ULONG fingerCount = (seq + tid) % 4; /* 0..3 fingers */
    ULONG ts = (seq * 7 + tid * 3) & 0x3FFFF;

    memset(buf, 0, sizeof(TRACKPAD_REPORT_TYPE5) + fingerCount * sizeof(TRACKPAD_FINGER_TYPE5));
    hdr->ReportId = 0x31;
    hdr->Button = (UCHAR)((seq / 5) & 1);
    hdr->TimestampLow = (UCHAR)(ts & 0x1F);
    hdr->TimestampHigh = (USHORT)((ts >> 5) & 0x1FFF);

    for (ULONG i = 0; i < fingerCount; i++) {
        TRACKPAD_FINGER_TYPE5 *f = &hdr->Fingers[i];
        INT rawX = -1000 + (INT)((seq * 31 + i * 400 + tid * 17) % 4000);
        INT rawY = -1000 + (INT)((seq * 29 + i * 350 + tid * 19) % 3000);
        f->AbsoluteX = rawX;
        f->AbsoluteY = rawY;
        f->TouchMajor = (UCHAR)(12 + (i * 3));
        f->TouchMinor = (UCHAR)(10 + (i * 2));
        f->Size = (UCHAR)(5 + ((seq + i) % 25));
        f->Pressure = (UCHAR)(5 + ((seq * 3 + i * 7) % 40));
        f->Id = (UCHAR)((i + (seq & 1)) & 0xF);
        f->State = (UCHAR)(2 + ((seq + i) % 5)); /* exercises near-finger & tip switch */
        f->Orientation = (UCHAR)((seq + i) & 0x7);
        f->Finger = (UCHAR)(1 + ((seq + i) % 6)); /* includes palm = 6 */
    }

    *outLen = sizeof(TRACKPAD_REPORT_TYPE5) + fingerCount * sizeof(TRACKPAD_FINGER_TYPE5);
}

static WDFREQUEST AllocUpstreamReadRequest(VOID)
{
    WDFREQUEST req = AllocObj(OBJ_REQUEST, gMock.ActiveDevice, 0);
    WDFMEMORY mem = AllocObj(OBJ_MEMORY, req, 0);
    mem->BufferSize = sizeof(PTP_REPORT);
    req->OutputMemory = mem;
    return req;
}

/* ---- Two coherent settings profiles to detect any torn snapshot reads ---- */

static VOID MakeSettingsProfileA(PTP_SETTINGS_SNAPSHOT *s)
{
    s->ButtonDisabled = FALSE;
    s->StopPressure = 15;
    s->StopSize = 12;
    s->IgnoreButtonFinger = FALSE;
    s->IgnoreNearFingers = TRUE;
    s->PalmRejection = FALSE;
    s->InvertMovement = FALSE;
    s->FeedbackClick = 0x060617UL;
    s->FeedbackRelease = 0x020218UL;
    s->ThreeFingerDrag = FALSE;
    s->ThreeFingerDragReleaseDelayMs = 150;
}

static VOID MakeSettingsProfileB(PTP_SETTINGS_SNAPSHOT *s)
{
    s->ButtonDisabled = TRUE;
    s->StopPressure = 30;
    s->StopSize = 20;
    s->IgnoreButtonFinger = TRUE;
    s->IgnoreNearFingers = FALSE;
    s->PalmRejection = TRUE;
    s->InvertMovement = TRUE;
    s->FeedbackClick = 0x09091FUL;
    s->FeedbackRelease = 0x03031AUL;
    s->ThreeFingerDrag = TRUE;
    s->ThreeFingerDragReleaseDelayMs = 450;
}

static BOOLEAN SettingsMatchNonHaptic(const PTP_SETTINGS_SNAPSHOT *a, const PTP_SETTINGS_SNAPSHOT *b)
{
    return a->ButtonDisabled == b->ButtonDisabled &&
           a->StopPressure == b->StopPressure &&
           a->StopSize == b->StopSize &&
           a->IgnoreButtonFinger == b->IgnoreButtonFinger &&
           a->IgnoreNearFingers == b->IgnoreNearFingers &&
           a->PalmRejection == b->PalmRejection &&
           a->InvertMovement == b->InvertMovement &&
           a->ThreeFingerDrag == b->ThreeFingerDrag &&
           a->ThreeFingerDragReleaseDelayMs == b->ThreeFingerDragReleaseDelayMs;
}

/* ---- Worker threads for Test 1 ---- */

typedef struct _COMPLETION_WORKER_ARGS {
    ULONG WorkerId;
    ULONG Iterations;
} COMPLETION_WORKER_ARGS;

static void *CompletionWorkerThread(void *arg)
{
    COMPLETION_WORKER_ARGS *args = (COMPLETION_WORKER_ARGS *)arg;
    gAtDispatchLevel = TRUE;

    for (ULONG i = 0; i < args->Iterations; i++) {
        WDFREQUEST req = NULL;
        pthread_mutex_lock(&gMock.TransportLock);
        if (gMock.TransportCount > 0) {
            req = gMock.TransportRing[gMock.TransportHead];
            gMock.TransportHead = (gMock.TransportHead + 1) % TRANSPORT_RING_CAP;
            gMock.TransportCount--;
        }
        pthread_mutex_unlock(&gMock.TransportLock);

        if (req == NULL) {
            /* Also exercise direct completion on a standalone transport request so
             * multiple completion threads always contend heavily on InputStateLock. */
            PDEVICE_CONTEXT ctx = PtpFilterGetContext(gMock.ActiveDevice);
            WDF_OBJECT_ATTRIBUTES attrs;
            WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attrs, WORKER_REQUEST_CONTEXT);
            attrs.ParentObject = gMock.ActiveDevice;
            CHECK(NT_SUCCESS(WdfRequestCreate(&attrs, ctx->HidIoTarget, &req)));
            WDFMEMORY mem = NULL;
            CHECK(NT_SUCCESS(WdfMemoryCreateFromLookaside(ctx->HidReadBufferLookaside, &mem)));
            PWORKER_REQUEST_CONTEXT rctx = WorkerRequestGetContext(req);
            rctx->DeviceContext = ctx;
            rctx->RequestMemory = mem;
            rctx->PoolSlot = NULL;
            rctx->PowerEpoch = InterlockedCompareExchange(&ctx->Recovery.PowerEpoch, 0, 0);
            req->OutputMemory = mem;
            req->CompletionRoutine = PtpFilterInputRequestCompletionCallback;
            req->CompletionContext = rctx;
            InterlockedIncrement(&ctx->Recovery.OutstandingTransportReads);
        }

        SIZE_T pktLen = 0;
        BuildMt2Packet(req->OutputMemory->Buffer, &pktLen, i, args->WorkerId);
        req->Information = pktLen;

        WDF_REQUEST_COMPLETION_PARAMS params;
        memset(&params, 0, sizeof(params));
        params.IoStatus.Status = STATUS_SUCCESS;
        params.Parameters.Ioctl.Output.Buffer = req->OutputMemory;

        req->CompletionRoutine(req, NULL, &params, req->CompletionContext);
    }

    gAtDispatchLevel = FALSE;
    return NULL;
}

static void *SettingsReloaderThread(void *arg)
{
    PDRIVER_CONTEXT drvCtx = (PDRIVER_CONTEXT)arg;
    PTP_SETTINGS_SNAPSHOT profA, profB;
    ULONG iter = 0;

    MakeSettingsProfileA(&profA);
    MakeSettingsProfileB(&profB);
    gAtDispatchLevel = FALSE; /* PASSIVE_LEVEL */

    while (__atomic_load_n(&gMock.StopFlag, __ATOMIC_ACQUIRE) == 0) {
        LONG seq = PtpFilterBeginSettingsRead(drvCtx);
        (void)PtpFilterPublishSettingsSnapshot(drvCtx, seq, (iter & 1) ? &profB : &profA);
        iter++;
        if ((iter & 63) == 0) {
            sched_yield();
        }
    }
    return NULL;
}

static void *SnapshotVerifierThread(void *arg)
{
    PDRIVER_CONTEXT drvCtx = (PDRIVER_CONTEXT)arg;
    PTP_SETTINGS_SNAPSHOT profA, profB, snap;
    ULONG iter = 0;

    MakeSettingsProfileA(&profA);
    MakeSettingsProfileB(&profB);
    gAtDispatchLevel = TRUE;

    while (__atomic_load_n(&gMock.StopFlag, __ATOMIC_ACQUIRE) == 0) {
        memset(&snap, 0xA5, sizeof(snap));
        PtpFilterReadSettingsSnapshot(drvCtx, &snap);
        CHECK(SettingsMatchNonHaptic(&snap, &profA) || SettingsMatchNonHaptic(&snap, &profB));
        CHECK((snap.FeedbackClick == profA.FeedbackClick && snap.FeedbackRelease == profA.FeedbackRelease) ||
              (snap.FeedbackClick == profB.FeedbackClick && snap.FeedbackRelease == profB.FeedbackRelease));
        iter++;
        if ((iter & 63) == 0) {
            sched_yield();
        }
    }
    gAtDispatchLevel = FALSE;
    return NULL;
}

static void *ReplenishWorkerThread(void *arg)
{
    WDFDEVICE dev = (WDFDEVICE)arg;
    ULONG iter = 0;
    gAtDispatchLevel = TRUE;

    while (__atomic_load_n(&gMock.StopFlag, __ATOMIC_ACQUIRE) == 0) {
        ULONG queued = 0;
        WdfIoQueueGetState(NULL, &queued, NULL);
        if (queued < 32) {
            WDFREQUEST upstream = AllocUpstreamReadRequest();
            PtpFilterInputProcessRequest(dev, upstream);
        } else {
            PtpFilterInputReplenishTransportRequests(dev);
        }
        iter++;
        if ((iter & 31) == 0) {
            sched_yield();
        }
    }
    gAtDispatchLevel = FALSE;
    return NULL;
}

static VOID TestConcurrentMt2CompletionsSettingsAndReplenish(VOID)
{
    memset(&gMock, 0, sizeof(gMock));
    CHECK(pthread_mutex_init(&gMock.QueueLock, NULL) == 0);
    CHECK(pthread_mutex_init(&gMock.TransportLock, NULL) == 0);

    WDFDRIVER drv = AllocObj(OBJ_DRIVER, NULL, sizeof(DRIVER_CONTEXT));
    PDRIVER_CONTEXT drvCtx = PtpFilterDriverGetContext(drv);
    CHECK(NT_SUCCESS(WdfWaitLockCreate(NULL, &drvCtx->HapticLock)));
    CHECK(NT_SUCCESS(WdfWaitLockCreate(NULL, &drvCtx->ReloadLock)));
    CHECK(NT_SUCCESS(WdfSpinLockCreate(NULL, &drvCtx->SettingsLock)));

    PTP_SETTINGS_SNAPSHOT initial;
    MakeSettingsProfileA(&initial);
    LONG initSeq = PtpFilterBeginSettingsRead(drvCtx);
    CHECK(PtpFilterPublishSettingsSnapshot(drvCtx, initSeq, &initial));

    WDFDEVICE dev = AllocObj(OBJ_DEVICE, drv, sizeof(DEVICE_CONTEXT));
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    ctx->Device = dev;
    ctx->VendorID = HID_VID_APPLE_BT;
    ctx->ProductID = HID_PID_MAGIC_TRACKPAD_2;
    ctx->X.min = -3678;
    ctx->X.max = 3934;
    ctx->Y.min = -2478;
    ctx->Y.max = 2587;
    ctx->HidReadQueue = AllocObj(OBJ_QUEUE, dev, 0);
    ctx->HidIoTarget = AllocObj(OBJ_TARGET, dev, 0);
    ctx->HidReadBufferLookaside = AllocObj(OBJ_LOOKASIDE, dev, 0);
    ctx->Recovery.HidTransportRecoveryTimer = AllocObj(OBJ_TIMER, dev, 0);
    ctx->Recovery.HidTransportRecoveryWorkItem = AllocObj(OBJ_WORKITEM, dev, 0);
    CHECK(NT_SUCCESS(WdfSpinLockCreate(NULL, &ctx->Recovery.RecoveryLock)));
    ctx->IsSurfaceReportOn = TRUE;
    ctx->IsButtonReportOn = TRUE;
    ctx->PrevPtpReportAux1.Id = (UINT32)-1;
    ctx->PrevPtpReportAux2.Id = (UINT32)-1;
    CHECK(NT_SUCCESS(WdfSpinLockCreate(NULL, &ctx->InputStateLock)));
    TfdInit(&ctx->ThreeFingerDrag.ThreeFingerDragState);
    CHECK(NT_SUCCESS(WdfSpinLockCreate(NULL, &ctx->ThreeFingerDrag.ThreeFingerDragLock)));
    ctx->ThreeFingerDrag.ThreeFingerDragTimer = AllocObj(OBJ_TIMER, dev, 0);

    /* Allocate pool slots so both pooled and lookaside paths are exercised. */
    for (ULONG i = 0; i < HID_READ_REQUEST_POOL_SIZE; i++) {
        WDF_OBJECT_ATTRIBUTES attrs;
        WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attrs, WORKER_REQUEST_CONTEXT);
        attrs.ParentObject = dev;
        CHECK(NT_SUCCESS(WdfRequestCreate(&attrs, ctx->HidIoTarget, &ctx->HidReadRequestPool[i].Request)));
        CHECK(NT_SUCCESS(WdfMemoryCreateFromLookaside(ctx->HidReadBufferLookaside, &ctx->HidReadRequestPool[i].Memory)));
        InterlockedExchange(&ctx->HidReadRequestPool[i].OwnerMask, HID_READ_SLOT_FREE);
    }

    InterlockedExchange(&ctx->Recovery.PowerEpoch, 1);
    InterlockedExchange(&ctx->Recovery.DeviceConfigured, TRUE);

    gMock.ActiveDriver = drv;
    gMock.ActiveDevice = dev;

    /* Pre-fill upstream requests so completion workers immediately exercise full decoding. */
    for (ULONG i = 0; i < 64; i++) {
        CHECK(NT_SUCCESS(WdfRequestForwardToIoQueue(AllocUpstreamReadRequest(), ctx->HidReadQueue)));
    }

    pthread_t reloader, verifier, replenisher;
    pthread_t completers[4];
    COMPLETION_WORKER_ARGS workerArgs[4];

    CHECK(pthread_create(&reloader, NULL, SettingsReloaderThread, drvCtx) == 0);
    CHECK(pthread_create(&verifier, NULL, SnapshotVerifierThread, drvCtx) == 0);
    CHECK(pthread_create(&replenisher, NULL, ReplenishWorkerThread, dev) == 0);

    for (ULONG i = 0; i < 4; i++) {
        workerArgs[i].WorkerId = i;
        workerArgs[i].Iterations = 1500;
        CHECK(pthread_create(&completers[i], NULL, CompletionWorkerThread, &workerArgs[i]) == 0);
    }

    for (ULONG i = 0; i < 4; i++) {
        CHECK(pthread_join(completers[i], NULL) == 0);
    }

    __atomic_store_n(&gMock.StopFlag, 1, __ATOMIC_RELEASE);
    CHECK(pthread_join(replenisher, NULL) == 0);
    CHECK(pthread_join(verifier, NULL) == 0);
    CHECK(pthread_join(reloader, NULL) == 0);

    /* Drain any remaining in-flight transport requests cleanly. */
    gAtDispatchLevel = TRUE;
    for (;;) {
        WDFREQUEST req = NULL;
        pthread_mutex_lock(&gMock.TransportLock);
        if (gMock.TransportCount > 0) {
            req = gMock.TransportRing[gMock.TransportHead];
            gMock.TransportHead = (gMock.TransportHead + 1) % TRANSPORT_RING_CAP;
            gMock.TransportCount--;
        }
        pthread_mutex_unlock(&gMock.TransportLock);
        if (req == NULL) {
            break;
        }
        WDF_REQUEST_COMPLETION_PARAMS params;
        memset(&params, 0, sizeof(params));
        params.IoStatus.Status = STATUS_CANCELLED;
        params.Parameters.Ioctl.Output.Buffer = req->OutputMemory;
        req->CompletionRoutine(req, NULL, &params, req->CompletionContext);
    }
    gAtDispatchLevel = FALSE;

    CHECK(InterlockedCompareExchange(&ctx->Recovery.OutstandingTransportReads, 0, 0) == 0);
    CHECK(InterlockedCompareExchange(&gMock.DeviceFailedCalls, 0, 0) == 0);
    CHECK(InterlockedCompareExchange(&gMock.CompletedUpstreamReports, 0, 0) >= 64);

    /* Drain remaining upstream requests. */
    WDFREQUEST rem = NULL;
    while (NT_SUCCESS(WdfIoQueueRetrieveNextRequest(ctx->HidReadQueue, &rem))) {
        FreeObj(rem->OutputMemory);
        FreeObj(rem);
    }

    for (ULONG i = 0; i < HID_READ_REQUEST_POOL_SIZE; i++) {
        CHECK(InterlockedCompareExchange(&ctx->HidReadRequestPool[i].OwnerMask, 0, 0) == HID_READ_SLOT_FREE);
        FreeObj(ctx->HidReadRequestPool[i].Memory);
        FreeObj(ctx->HidReadRequestPool[i].Request);
    }

    FreeObj(ctx->ThreeFingerDrag.ThreeFingerDragTimer);
    FreeObj(ctx->ThreeFingerDrag.ThreeFingerDragLock);
    FreeObj(ctx->InputStateLock);
    FreeObj(ctx->Recovery.RecoveryLock);
    FreeObj(ctx->Recovery.HidTransportRecoveryWorkItem);
    FreeObj(ctx->Recovery.HidTransportRecoveryTimer);
    FreeObj(ctx->HidReadBufferLookaside);
    FreeObj(ctx->HidIoTarget);
    FreeObj(ctx->HidReadQueue);
    FreeObj(dev);

    FreeObj(drvCtx->SettingsLock);
    FreeObj(drvCtx->ReloadLock);
    FreeObj(drvCtx->HapticLock);
    FreeObj(drv);

    pthread_mutex_destroy(&gMock.TransportLock);
    pthread_mutex_destroy(&gMock.QueueLock);

    printf("PASS: TestConcurrentMt2CompletionsSettingsAndReplenish (reports=%ld)\n",
        (long)InterlockedCompareExchange(&gMock.CompletedUpstreamReports, 0, 0));
}

/* ---- Test 2: USB-style decoder state locking with settings generation resets ---- */

typedef struct _USB_DECODER_STATE {
    WDFWAITLOCK InputStateLock;
    PTP_REPORT_AUX PrevAux1;
    PTP_REPORT_AUX PrevAux2;
    UCHAR PrevIsButtonClicked;
    ULONGLONG InputSettingsGeneration;

    pthread_mutex_t SettingsLock;
    AMT_MT2_DECODER_SETTINGS Settings;
    ULONGLONG SettingsGeneration;
    volatile LONG StopFlag;
} USB_DECODER_STATE;

static void *UsbSettingsReloader(void *arg)
{
    USB_DECODER_STATE *st = (USB_DECODER_STATE *)arg;
    ULONG iter = 0;
    while (__atomic_load_n(&st->StopFlag, __ATOMIC_ACQUIRE) == 0) {
        pthread_mutex_lock(&st->SettingsLock);
        st->Settings.StopPressure = (iter & 1) ? 30 : 15;
        st->Settings.StopSize = (iter & 1) ? 20 : 10;
        st->Settings.IgnoreButtonFinger = (iter & 1) ? TRUE : FALSE;
        st->Settings.IgnoreNearFingers = (iter & 1) ? FALSE : TRUE;
        st->Settings.PalmRejection = (iter & 1) ? TRUE : FALSE;
        st->Settings.InvertMovement = (iter & 1) ? TRUE : FALSE;
        st->SettingsGeneration++;
        pthread_mutex_unlock(&st->SettingsLock);
        iter++;
        if ((iter & 63) == 0) {
            sched_yield();
        }
    }
    return NULL;
}

typedef struct _USB_WORKER_ARGS {
    USB_DECODER_STATE *State;
    ULONG WorkerId;
} USB_WORKER_ARGS;

static void *UsbInterruptWorker(void *arg)
{
    USB_WORKER_ARGS *args = (USB_WORKER_ARGS *)arg;
    USB_DECODER_STATE *st = args->State;
    AMT_MT2_AXIS_BOUNDS bounds = { -3678, 3934, -2478, 2587 };
    UCHAR pkt[REPORT_BUFFER_SIZE];

    for (ULONG i = 0; i < 2000; i++) {
        AMT_MT2_DECODER_SETTINGS localSettings;
        ULONGLONG localGen;
        AMT_MT2_RELEASED_SLOTS released;
        PTP_REPORT_MT2 report;
        SIZE_T pktLen = 0;

        BuildMt2Packet(pkt, &pktLen, i, args->WorkerId);
        const TRACKPAD_REPORT_TYPE5 *mt = (const TRACKPAD_REPORT_TYPE5 *)pkt;
        size_t rawN = (pktLen - sizeof(TRACKPAD_REPORT_TYPE5)) / sizeof(TRACKPAD_FINGER_TYPE5);

        memset(&report, 0, sizeof(report));
        report.ReportID = REPORTID_MULTITOUCH;
        report.IsButtonClicked = (UCHAR)mt->Button;

        WdfWaitLockAcquire(st->InputStateLock, NULL);
        pthread_mutex_lock(&st->SettingsLock);
        localSettings = st->Settings;
        localGen = st->SettingsGeneration;
        pthread_mutex_unlock(&st->SettingsLock);

        if ((LONGLONG)(localGen - st->InputSettingsGeneration) > 0) {
            st->PrevAux1.Id = (UINT32)-1;
            st->PrevAux1.TipSwitch = 0;
            st->PrevAux2.Id = (UINT32)-1;
            st->PrevAux2.TipSwitch = 0;
            st->PrevIsButtonClicked = 0;
            st->InputSettingsGeneration = localGen;
        }
        AmtPtpMt2DecodeContacts(
            mt->Fingers,
            rawN,
            &bounds,
            &localSettings,
            &st->PrevAux1,
            &st->PrevAux2,
            st->PrevIsButtonClicked,
            &report,
            &released
        );
        st->PrevIsButtonClicked = report.IsButtonClicked;
        WdfWaitLockRelease(st->InputStateLock);

        CHECK(report.ContactCount <= PTP_MAX_CONTACT_POINTS);
    }
    return NULL;
}

static VOID TestConcurrentUsbDecoderState(VOID)
{
    USB_DECODER_STATE st;
    memset(&st, 0, sizeof(st));
    st.PrevAux1.Id = (UINT32)-1;
    st.PrevAux2.Id = (UINT32)-1;
    st.SettingsGeneration = 1;
    CHECK(NT_SUCCESS(WdfWaitLockCreate(NULL, &st.InputStateLock)));
    CHECK(pthread_mutex_init(&st.SettingsLock, NULL) == 0);

    pthread_t reloader;
    pthread_t workers[4];
    USB_WORKER_ARGS args[4];

    CHECK(pthread_create(&reloader, NULL, UsbSettingsReloader, &st) == 0);
    for (ULONG i = 0; i < 4; i++) {
        args[i].State = &st;
        args[i].WorkerId = i;
        CHECK(pthread_create(&workers[i], NULL, UsbInterruptWorker, &args[i]) == 0);
    }
    for (ULONG i = 0; i < 4; i++) {
        CHECK(pthread_join(workers[i], NULL) == 0);
    }
    __atomic_store_n(&st.StopFlag, 1, __ATOMIC_RELEASE);
    CHECK(pthread_join(reloader, NULL) == 0);

    pthread_mutex_destroy(&st.SettingsLock);
    FreeObj(st.InputStateLock);

    printf("PASS: TestConcurrentUsbDecoderState\n");
}

int main(void)
{
    TestConcurrentMt2CompletionsSettingsAndReplenish();
    TestConcurrentUsbDecoderState();

    if (gFailures != 0) {
        fprintf(stderr, "FAILED: %d check(s) failed out of %ld.\n", gFailures, (long)gChecks);
        return 1;
    }

    printf("PASSED: %ld checks across all MT2 input concurrency and settings snapshot scenarios.\n", (long)gChecks);
    return 0;
}
