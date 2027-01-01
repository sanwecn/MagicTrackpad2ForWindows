// timer_teardown_test.c: Host-side KMDF regression tests verifying synchronous
// teardown, purgeable I/O target cancellation, and epoch guards for
// Battery.Timer, ThreeFingerDragTimer, and HidTransportRecoveryTimer in
// AmtPtpHidFilter.
//
// Compiles AmtPtpHidFilter/Device.c, Input.c, ControlDevice.c, and Battery.c
// directly against tests/wdf_shims/ and verifies:
//   1. BatteryTick racing with PtpFilterSelfManagedIoSuspend and
//      PtpFilterSelfManagedIoCleanup:
//      - WdfTimerStop(battery->Timer, TRUE) is called on cleanup (both direct
//        cleanup and cleanup after suspend while BatteryTick is in flight)
//      - Battery.Timer cannot be re-armed (e.g. -600000000) after suspend/cleanup
//      - WdfTimerStop(..., TRUE) never runs while holding any spinlock
//   2. ThreeFingerDragTimer racing with PtpFilterSelfManagedIoSuspend and
//      PtpFilterSelfManagedIoCleanup:
//      - WdfTimerStop(ThreeFingerDragTimer, TRUE) is called on suspend & cleanup
//        outside ThreeFingerDragLock and RecoveryLock
//      - PtpFilterThreeFingerDragTimerCallback checks PowerEpoch and neither
//        re-arms the timer nor accesses HidReadQueue after suspend/cleanup
//      - Active-state 3FD timeout still delivers pending button-up release
//   3. PtpFilterDeviceD0Exit still flushes a pending three-finger drag button-up
//      release before cancelling queued reads on HidReadQueue
//   4. Multi-threaded stress racing BatteryTick and
//      PtpFilterThreeFingerDragTimerCallback against suspend/restart/cleanup
//   5. HidTransportRecoveryTimer + RecoveryIoTarget racing with suspend,
//      cleanup, and restart:
//      - PtpFilterConfigureMultiTouch sends 0xF1 on dedicated RecoveryIoTarget
//      - PtpFilterSelfManagedIoCleanup and PtpFilterSelfManagedIoSuspend purge
//        RecoveryIoTarget outside RecoveryLock before WdfTimerStop(..., TRUE),
//        unblocking in-flight synchronous WdfRequestSend with STATUS_CANCELLED
//        without touching shared HidIoTarget
//      - PtpFilterSelfManagedIoRestart restarts (or lazily initializes)
//        RecoveryIoTarget so the new PowerEpoch completes 0xF1 configuration

#define _POSIX_C_SOURCE 200809L
#include <Driver.h>
#include <pthread.h>
#include <time.h>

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
    BOOLEAN TargetStarted;
    BOOLEAN TargetPurged;
    LONG TargetPurgeCalls;
    LONG TargetStartCalls;
    pthread_mutex_t TargetLock;
    pthread_cond_t TargetCond;
    ULONG Ioctl;
    NTSTATUS Status;
    SIZE_T Information;
    WDFMEMORY OutMemory;
    PFN_WDF_REQUEST_COMPLETION_ROUTINE CompletionCb;
    WDFCONTEXT CompletionCtx;
    EVT_WDF_TIMER *TimerCb;
    IRP Irp;
    pthread_mutex_t SpinLock;

    /* Timer tracking */
    pthread_mutex_t TimerLock;
    pthread_cond_t TimerCond;
    BOOLEAN Armed;
    LONGLONG LastDueTime;
    LONG StartCalls;
    LONG StopCalls;
    LONG StopWaitTrueCalls;
    LONG StopWaitFalseCalls;
    LONG ActiveCallbacks;
    LONG WaitersBlocked;
    LONG ActiveStops;
    LONG OverlappingStopCalls;
    LONG StartDuringStopCalls;
} MOCK_OBJECT;

struct _IO_WORKITEM {
    PDEVICE_OBJECT DeviceObject;
    PIO_WORKITEM_ROUTINE Routine;
    PVOID Context;
};

const UNICODE_STRING SDDL_DEVOBJ_SYS_ALL_ADM_ALL = { 0, 0, NULL };

static __thread LONG tHeldSpinLocks = 0;

typedef struct _PAUSE_GATE {
    pthread_mutex_t Lock;
    pthread_cond_t Cond;
    BOOLEAN Armed;
    BOOLEAN Paused;
    BOOLEAN Release;
} PAUSE_GATE;

static VOID PauseGateInit(PAUSE_GATE *g)
{
    pthread_mutex_init(&g->Lock, NULL);
    pthread_cond_init(&g->Cond, NULL);
    g->Armed = FALSE;
    g->Paused = FALSE;
    g->Release = FALSE;
}

static VOID PauseGateReset(PAUSE_GATE *g)
{
    pthread_mutex_lock(&g->Lock);
    g->Armed = FALSE;
    g->Paused = FALSE;
    g->Release = FALSE;
    pthread_mutex_unlock(&g->Lock);
}

static VOID PauseGateArm(PAUSE_GATE *g)
{
    pthread_mutex_lock(&g->Lock);
    g->Armed = TRUE;
    g->Paused = FALSE;
    g->Release = FALSE;
    pthread_mutex_unlock(&g->Lock);
}

static VOID PauseGateHit(PAUSE_GATE *g)
{
    pthread_mutex_lock(&g->Lock);
    if (g->Armed) {
        g->Armed = FALSE;
        g->Paused = TRUE;
        pthread_cond_broadcast(&g->Cond);
        while (!g->Release) {
            pthread_cond_wait(&g->Cond, &g->Lock);
        }
        g->Paused = FALSE;
    }
    pthread_mutex_unlock(&g->Lock);
}

static VOID PauseGateWaitUntilPaused(PAUSE_GATE *g)
{
    pthread_mutex_lock(&g->Lock);
    while (!g->Paused) {
        pthread_cond_wait(&g->Cond, &g->Lock);
    }
    pthread_mutex_unlock(&g->Lock);
}

static VOID PauseGateRelease(PAUSE_GATE *g)
{
    pthread_mutex_lock(&g->Lock);
    g->Release = TRUE;
    pthread_cond_broadcast(&g->Cond);
    pthread_mutex_unlock(&g->Lock);
}

static struct {
    WDFDEVICE ActiveDevice;
    WDFDRIVER ActiveDriver;
    DEVICE_OBJECT DummyDeviceObject;
    DEVICE_OBJECT DummyPdo;

    pthread_mutex_t RundownLock;
    pthread_cond_t RundownCond;

    volatile LONG QueuedUpstreamReads;
    volatile LONG QueueRetrieveCalls;
    volatile LONG RequeuedReadCalls;
    volatile LONG CompletedButtonUpCalls;
    volatile LONG CancelledReadCalls;
    volatile ULONGLONG InterruptTime;

    WDFSPINLOCK PauseBeforeAcquireLock;
    PAUSE_GATE SpinLockPause;
    PAUSE_GATE BatteryReqCreatePause;
    PAUSE_GATE TfdTimePause;
    WDFTIMER PauseSyncStopTimer;
    PAUSE_GATE SyncStopPause;
    PAUSE_GATE InputCompletionPause;
    PAUSE_GATE SyncSendReturnPause;

    WDFIOTARGET BlockSyncSetFeatureOnTarget;
    BOOLEAN SyncSetFeatureBlocked;
    BOOLEAN ReleaseBlockedSyncSend;
    BOOLEAN FailTargetOpen;
    WDFIOTARGET LastSyncFeatureTarget;
    UCHAR LastSyncFeatureReportId;
    volatile LONG SyncFeatureSuccessCalls;
    volatile LONG SyncFeatureCancelledCalls;
} gMock;

static VOID InitMockOnce(VOID)
{
    static BOOLEAN initialized = FALSE;
    if (!initialized) {
        pthread_mutex_init(&gMock.RundownLock, NULL);
        pthread_cond_init(&gMock.RundownCond, NULL);
        PauseGateInit(&gMock.SpinLockPause);
        PauseGateInit(&gMock.BatteryReqCreatePause);
        PauseGateInit(&gMock.TfdTimePause);
        PauseGateInit(&gMock.SyncStopPause);
        PauseGateInit(&gMock.InputCompletionPause);
        PauseGateInit(&gMock.SyncSendReturnPause);
        initialized = TRUE;
    }
}

static VOID ResetMockState(VOID)
{
    InitMockOnce();
    __atomic_store_n(&gMock.QueuedUpstreamReads, 0, __ATOMIC_SEQ_CST);
    __atomic_store_n(&gMock.QueueRetrieveCalls, 0, __ATOMIC_SEQ_CST);
    __atomic_store_n(&gMock.RequeuedReadCalls, 0, __ATOMIC_SEQ_CST);
    __atomic_store_n(&gMock.CompletedButtonUpCalls, 0, __ATOMIC_SEQ_CST);
    __atomic_store_n(&gMock.CancelledReadCalls, 0, __ATOMIC_SEQ_CST);
    __atomic_store_n(&gMock.InterruptTime, 1000000ULL, __ATOMIC_SEQ_CST);
    gMock.PauseBeforeAcquireLock = NULL;
    __atomic_store_n(&gMock.PauseSyncStopTimer, NULL, __ATOMIC_RELEASE);
    PauseGateReset(&gMock.SpinLockPause);
    PauseGateReset(&gMock.BatteryReqCreatePause);
    PauseGateReset(&gMock.TfdTimePause);
    PauseGateReset(&gMock.SyncStopPause);
    PauseGateReset(&gMock.InputCompletionPause);
    PauseGateReset(&gMock.SyncSendReturnPause);
    __atomic_store_n(&gMock.BlockSyncSetFeatureOnTarget, NULL, __ATOMIC_RELEASE);
    __atomic_store_n(&gMock.SyncSetFeatureBlocked, FALSE, __ATOMIC_RELEASE);
    __atomic_store_n(&gMock.ReleaseBlockedSyncSend, FALSE, __ATOMIC_RELEASE);
    __atomic_store_n(&gMock.FailTargetOpen, FALSE, __ATOMIC_RELEASE);
    __atomic_store_n(&gMock.LastSyncFeatureTarget, NULL, __ATOMIC_RELEASE);
    __atomic_store_n(&gMock.LastSyncFeatureReportId, 0, __ATOMIC_RELEASE);
    __atomic_store_n(&gMock.SyncFeatureSuccessCalls, 0, __ATOMIC_SEQ_CST);
    __atomic_store_n(&gMock.SyncFeatureCancelledCalls, 0, __ATOMIC_SEQ_CST);
}

static MOCK_OBJECT *AllocObj(MOCK_OBJ_TYPE type, MOCK_OBJECT *parent, SIZE_T ctxSize)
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
    if (type == OBJ_TIMER) {
        CHECK(pthread_mutex_init(&o->TimerLock, NULL) == 0);
        CHECK(pthread_cond_init(&o->TimerCond, NULL) == 0);
    }
    if (type == OBJ_TARGET) {
        CHECK(pthread_mutex_init(&o->TargetLock, NULL) == 0);
        CHECK(pthread_cond_init(&o->TargetCond, NULL) == 0);
    }
    return o;
}

static VOID FreeTimerObj(WDFTIMER timer)
{
    if (timer != NULL) {
        pthread_cond_destroy(&timer->TimerCond);
        pthread_mutex_destroy(&timer->TimerLock);
        free(timer);
    }
}

static VOID FreeTargetObj(WDFIOTARGET target)
{
    if (target != NULL) {
        pthread_cond_destroy(&target->TargetCond);
        pthread_mutex_destroy(&target->TargetLock);
        free(target);
    }
}

static VOID MockAddRef(MOCK_OBJECT *o)
{
    if (o != NULL) {
        InterlockedIncrement(&o->RefCount);
    }
}

static VOID MockRelease(MOCK_OBJECT *o)
{
    if (o == NULL) {
        return;
    }
    LONG r = InterlockedDecrement(&o->RefCount);
    CHECK(r >= 0);
    if (r == 0) {
        if (o->OwnsBuffer && o->Buffer) {
            free(o->Buffer);
        }
        if (o->Context) {
            free(o->Context);
        }
        if (o->Type == OBJ_TIMER) {
            pthread_cond_destroy(&o->TimerCond);
            pthread_mutex_destroy(&o->TimerLock);
        }
        if (o->Type == OBJ_TARGET) {
            pthread_cond_destroy(&o->TargetCond);
            pthread_mutex_destroy(&o->TargetLock);
        }
        free(o);
    }
}

/* Context accessor */
PVOID MockGetContext(WDFOBJECT obj)
{
    CHECK(obj != NULL);
    return obj->Context;
}

/* WDF / Kernel stubs */
VOID WdfObjectReference(WDFOBJECT obj) { MockAddRef(obj); }
VOID WdfObjectDereference(WDFOBJECT obj) { MockRelease(obj); }

VOID WdfObjectDelete(WDFOBJECT obj)
{
    CHECK(obj != NULL && !obj->Deleted);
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
    MockRelease(obj);
}

NTSTATUS WdfRequestCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFIOTARGET target, WDFREQUEST *req)
{
    UNREFERENCED_PARAMETER(target);
    if (attrs == WDF_NO_OBJECT_ATTRIBUTES) {
        PauseGateHit(&gMock.BatteryReqCreatePause);
    }
    SIZE_T ctxSize = attrs ? attrs->ContextSizeOverride : 0;
    WDFOBJECT parent = attrs ? attrs->ParentObject : NULL;
    *req = AllocObj(OBJ_REQUEST, parent, ctxSize);
    return STATUS_SUCCESS;
}

NTSTATUS WdfRequestReuse(WDFREQUEST req, PWDF_REQUEST_REUSE_PARAMS params)
{
    CHECK(req != NULL && !req->Deleted);
    req->Status = params->Status;
    req->Information = 0;
    return STATUS_SUCCESS;
}

NTSTATUS WdfMemoryCreate(
    PWDF_OBJECT_ATTRIBUTES attrs,
    ULONG poolType,
    ULONG poolTag,
    SIZE_T bufferSize,
    WDFMEMORY *mem,
    PVOID *buffer)
{
    UNREFERENCED_PARAMETER(poolType);
    UNREFERENCED_PARAMETER(poolTag);
    WDFOBJECT parent = attrs ? attrs->ParentObject : NULL;
    MOCK_OBJECT *m = AllocObj(OBJ_MEMORY, parent, 0);
    m->Buffer = (PUCHAR)calloc(1, bufferSize);
    CHECK(m->Buffer != NULL);
    m->BufferSize = bufferSize;
    m->OwnsBuffer = TRUE;
    if (parent && parent->Type == OBJ_REQUEST) {
        parent->ChildMemory = m;
    }
    if (buffer) {
        *buffer = m->Buffer;
    }
    *mem = m;
    return STATUS_SUCCESS;
}

NTSTATUS WdfMemoryCreateFromLookaside(WDFLOOKASIDE lookaside, WDFMEMORY *mem)
{
    UNREFERENCED_PARAMETER(lookaside);
    return WdfMemoryCreate(NULL, NonPagedPoolNx, 0, REPORT_BUFFER_SIZE, mem, NULL);
}

NTSTATUS WdfMemoryCreatePreallocated(
    PWDF_OBJECT_ATTRIBUTES attrs,
    PVOID buffer,
    SIZE_T bufferSize,
    WDFMEMORY *mem)
{
    WDFOBJECT parent = attrs ? attrs->ParentObject : NULL;
    MOCK_OBJECT *m = AllocObj(OBJ_MEMORY, parent, 0);
    m->Buffer = (PUCHAR)buffer;
    m->BufferSize = bufferSize;
    m->OwnsBuffer = FALSE;
    if (parent && parent->Type == OBJ_REQUEST) {
        parent->ChildMemory = m;
    }
    *mem = m;
    return STATUS_SUCCESS;
}

NTSTATUS WdfIoTargetFormatRequestForInternalIoctl(
    WDFIOTARGET target,
    WDFREQUEST req,
    ULONG ioctl,
    WDFMEMORY inMem,
    PVOID inOff,
    WDFMEMORY outMem,
    PVOID outOff)
{
    UNREFERENCED_PARAMETER(target);
    UNREFERENCED_PARAMETER(inMem);
    UNREFERENCED_PARAMETER(inOff);
    UNREFERENCED_PARAMETER(outOff);
    req->Ioctl = ioctl;
    req->OutMemory = outMem;
    return STATUS_SUCCESS;
}

VOID WdfRequestSetCompletionRoutine(
    WDFREQUEST req,
    PFN_WDF_REQUEST_COMPLETION_ROUTINE cb,
    WDFCONTEXT ctx)
{
    req->CompletionCb = cb;
    req->CompletionCtx = ctx;
}

BOOLEAN WdfRequestSend(WDFREQUEST req, WDFIOTARGET target, PWDF_REQUEST_SEND_OPTIONS opts)
{
    if (opts && (opts->Flags & WDF_REQUEST_SEND_OPTION_SYNCHRONOUS)) {
        CHECK(target != NULL && target->Type == OBJ_TARGET);
        PHID_XFER_PACKET pkt = (PHID_XFER_PACKET)req->Irp.UserBuffer;
        UCHAR reportId = pkt ? pkt->reportId : 0;

        pthread_mutex_lock(&target->TargetLock);
        if (!target->TargetStarted || target->TargetPurged) {
            pthread_mutex_unlock(&target->TargetLock);
            req->Status = STATUS_CANCELLED;
            InterlockedIncrement(&gMock.SyncFeatureCancelledCalls);
            return FALSE;
        }
        if (req->Ioctl == IOCTL_HID_SET_FEATURE &&
            __atomic_load_n(&gMock.BlockSyncSetFeatureOnTarget, __ATOMIC_ACQUIRE) == target) {
            __atomic_store_n(&gMock.SyncSetFeatureBlocked, TRUE, __ATOMIC_RELEASE);
            pthread_cond_broadcast(&target->TargetCond);
            while (target->TargetStarted && !target->TargetPurged &&
                   !__atomic_load_n(&gMock.ReleaseBlockedSyncSend, __ATOMIC_ACQUIRE)) {
                pthread_cond_wait(&target->TargetCond, &target->TargetLock);
            }
            __atomic_store_n(&gMock.SyncSetFeatureBlocked, FALSE, __ATOMIC_RELEASE);
            if (!target->TargetStarted || target->TargetPurged) {
                pthread_mutex_unlock(&target->TargetLock);
                req->Status = STATUS_CANCELLED;
                InterlockedIncrement(&gMock.SyncFeatureCancelledCalls);
                PauseGateHit(&gMock.SyncSendReturnPause);
                return FALSE;
            }
        }
        pthread_mutex_unlock(&target->TargetLock);

        if (req->Ioctl == IOCTL_HID_SET_FEATURE) {
            __atomic_store_n(&gMock.LastSyncFeatureTarget, target, __ATOMIC_RELEASE);
            __atomic_store_n(&gMock.LastSyncFeatureReportId, reportId, __ATOMIC_RELEASE);
            InterlockedIncrement(&gMock.SyncFeatureSuccessCalls);
        }
        req->Status = STATUS_SUCCESS;
        return TRUE;
    }
    if (target == NULL) {
        req->Status = STATUS_CANCELLED;
        return FALSE;
    }
    pthread_mutex_lock(&target->TargetLock);
    BOOLEAN started = target->TargetStarted && !target->TargetPurged;
    pthread_mutex_unlock(&target->TargetLock);
    if (!started) {
        req->Status = STATUS_CANCELLED;
        return FALSE;
    }
    if (req->Ioctl == IOCTL_HID_GET_INPUT_REPORT) {
        /* Complete immediately as cancelled in this timer-focused test so BatteryDone runs */
        req->Status = STATUS_CANCELLED;
        return FALSE;
    }
    return FALSE;
}

NTSTATUS WdfRequestGetStatus(WDFREQUEST req) { return req->Status; }
SIZE_T WdfRequestGetInformation(WDFREQUEST req)
{
    PauseGateHit(&gMock.InputCompletionPause);
    return req->Information;
}
VOID WdfRequestSetInformation(WDFREQUEST req, SIZE_T info) { if (req) req->Information = info; }
PIRP WdfRequestWdmGetIrp(WDFREQUEST req) { return &req->Irp; }

VOID WdfRequestComplete(WDFREQUEST req, NTSTATUS status)
{
    if (status == STATUS_CANCELLED) {
        InterlockedIncrement(&gMock.CancelledReadCalls);
    } else if (NT_SUCCESS(status) && req && req->OutMemory && req->OutMemory->Buffer &&
               req->Information == sizeof(PTP_REPORT)) {
        PTP_REPORT *rep = (PTP_REPORT *)req->OutMemory->Buffer;
        if (rep->ReportID == REPORTID_MULTITOUCH && rep->ContactCount == 0 && rep->IsButtonClicked == 0) {
            InterlockedIncrement(&gMock.CompletedButtonUpCalls);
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
    InterlockedIncrement(&gMock.RequeuedReadCalls);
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
    CHECK(mem != NULL && mem->Buffer != NULL && offset + numBytes <= mem->BufferSize);
    memcpy(mem->Buffer + offset, buf, numBytes);
    return STATUS_SUCCESS;
}

PVOID WdfMemoryGetBuffer(WDFMEMORY mem, SIZE_T *size)
{
    if (size) {
        *size = mem->BufferSize;
    }
    return mem->Buffer;
}

VOID WdfDeviceSetFailed(WDFDEVICE dev, WDF_DEVICE_FAILED_ACTION action)
{
    UNREFERENCED_PARAMETER(dev);
    UNREFERENCED_PARAMETER(action);
}

NTSTATUS WdfTimerCreate(WDF_TIMER_CONFIG *config, PWDF_OBJECT_ATTRIBUTES attrs, WDFTIMER *timer)
{
    WDFOBJECT parent = attrs ? attrs->ParentObject : NULL;
    MOCK_OBJECT *t = AllocObj(OBJ_TIMER, parent, 0);
    t->TimerCb = config ? config->EvtTimerFunc : NULL;
    *timer = t;
    return STATUS_SUCCESS;
}

BOOLEAN WdfTimerStart(WDFTIMER timer, LONGLONG dueTime)
{
    CHECK(timer != NULL && timer->Type == OBJ_TIMER);
    pthread_mutex_lock(&timer->TimerLock);
    if (timer->ActiveStops > 0) {
        timer->StartDuringStopCalls++;
    }
    CHECK(timer->ActiveStops == 0);
    BOOLEAN wasArmed = timer->Armed;
    timer->Armed = TRUE;
    timer->LastDueTime = dueTime;
    timer->StartCalls++;
    pthread_mutex_unlock(&timer->TimerLock);
    return wasArmed;
}

BOOLEAN WdfTimerStop(WDFTIMER timer, BOOLEAN wait)
{
    CHECK(timer != NULL && timer->Type == OBJ_TIMER);
    if (wait) {
        /* Never call WdfTimerStop(..., TRUE) while holding any spinlock. */
        CHECK(tHeldSpinLocks == 0);
    }
    pthread_mutex_lock(&timer->TimerLock);
    if (timer->ActiveStops > 0) {
        timer->OverlappingStopCalls++;
    }
    CHECK(timer->ActiveStops == 0);
    timer->ActiveStops++;
    BOOLEAN wasArmed = timer->Armed;
    timer->Armed = FALSE;
    timer->StopCalls++;
    if (wait) {
        timer->StopWaitTrueCalls++;
        timer->WaitersBlocked++;
        pthread_cond_broadcast(&timer->TimerCond);
        while (timer->ActiveCallbacks > 0) {
            pthread_cond_wait(&timer->TimerCond, &timer->TimerLock);
        }
        pthread_mutex_unlock(&timer->TimerLock);

        if (timer == __atomic_load_n(&gMock.PauseSyncStopTimer, __ATOMIC_ACQUIRE)) {
            PauseGateHit(&gMock.SyncStopPause);
        }

        pthread_mutex_lock(&timer->TimerLock);
        timer->WaitersBlocked--;
    } else {
        timer->StopWaitFalseCalls++;
    }
    CHECK(timer->ActiveStops > 0);
    timer->ActiveStops--;
    pthread_mutex_unlock(&timer->TimerLock);
    return wasArmed;
}

VOID WdfWorkItemEnqueue(WDFWORKITEM workItem) { UNREFERENCED_PARAMETER(workItem); }
VOID WdfWorkItemFlush(WDFWORKITEM workItem) { UNREFERENCED_PARAMETER(workItem); }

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
    if (lock == gMock.PauseBeforeAcquireLock) {
        PauseGateHit(&gMock.SpinLockPause);
    }
    CHECK(pthread_mutex_lock(&lock->SpinLock) == 0);
    tHeldSpinLocks++;
}

VOID WdfSpinLockRelease(WDFSPINLOCK lock)
{
    CHECK(lock != NULL);
    CHECK(tHeldSpinLocks > 0);
    tHeldSpinLocks--;
    CHECK(pthread_mutex_unlock(&lock->SpinLock) == 0);
}

NTSTATUS WdfWaitLockCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFWAITLOCK *lock)
{
    MOCK_OBJECT *o = AllocObj(OBJ_WAITLOCK, attrs ? attrs->ParentObject : NULL, 0);
    CHECK(pthread_mutex_init(&o->SpinLock, NULL) == 0);
    *lock = o;
    return STATUS_SUCCESS;
}

NTSTATUS WdfWaitLockAcquire(WDFWAITLOCK lock, LARGE_INTEGER *timeout)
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

WDFDEVICE WdfWorkItemGetParentObject(WDFWORKITEM w) { return w ? w->Parent : gMock.ActiveDevice; }
WDFDEVICE WdfTimerGetParentObject(WDFTIMER t) { return t ? t->Parent : gMock.ActiveDevice; }
WDFDRIVER WdfGetDriver(VOID) { return gMock.ActiveDriver; }
WDFDRIVER WdfDeviceGetDriver(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); return gMock.ActiveDriver; }

VOID WdfIoQueueGetState(WDFQUEUE q, ULONG *qReqs, ULONG *dReqs)
{
    UNREFERENCED_PARAMETER(q);
    LONG n = __atomic_load_n(&gMock.QueuedUpstreamReads, __ATOMIC_SEQ_CST);
    if (qReqs) *qReqs = (ULONG)(n > 0 ? n : 0);
    if (dReqs) *dReqs = 0;
}

static __thread MOCK_OBJECT tUpstreamReq;
static __thread MOCK_OBJECT tUpstreamMem;
static __thread UCHAR tUpstreamBuf[256];

NTSTATUS WdfIoQueueRetrieveNextRequest(WDFQUEUE q, WDFREQUEST *req)
{
    UNREFERENCED_PARAMETER(q);
    InterlockedIncrement(&gMock.QueueRetrieveCalls);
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
    WDFIOTARGET t, WDFREQUEST r, ULONG ioctl, PWDF_MEMORY_DESCRIPTOR inD,
    PWDF_MEMORY_DESCRIPTOR outD, PWDF_REQUEST_SEND_OPTIONS o, PULONG_PTR b)
{
    UNREFERENCED_PARAMETER(t);
    UNREFERENCED_PARAMETER(r);
    UNREFERENCED_PARAMETER(inD);
    UNREFERENCED_PARAMETER(o);
    UNREFERENCED_PARAMETER(b);
    if (ioctl == IOCTL_HID_GET_DEVICE_ATTRIBUTES && outD && outD->Buffer) {
        PHID_DEVICE_ATTRIBUTES attr = (PHID_DEVICE_ATTRIBUTES)outD->Buffer;
        attr->VendorID = HID_VID_APPLE_BT;
        attr->ProductID = HID_PID_MAGIC_TRACKPAD_2;
        attr->VersionNumber = 1;
    }
    return STATUS_SUCCESS;
}

LARGE_INTEGER KeQueryPerformanceCounter(LARGE_INTEGER *f)
{
    UNREFERENCED_PARAMETER(f);
    LARGE_INTEGER li = { .QuadPart = 1000 };
    return li;
}

ULONGLONG KeQueryInterruptTime(VOID)
{
    PauseGateHit(&gMock.TfdTimePause);
    return __atomic_load_n(&gMock.InterruptTime, __ATOMIC_SEQ_CST);
}

VOID WdfDeviceInitSetPnpPowerEventCallbacks(PWDFDEVICE_INIT i, WDF_PNPPOWER_EVENT_CALLBACKS *c)
{
    UNREFERENCED_PARAMETER(i);
    UNREFERENCED_PARAMETER(c);
}

NTSTATUS WdfDeviceCreate(PWDFDEVICE_INIT *i, PWDF_OBJECT_ATTRIBUTES a, WDFDEVICE *d)
{
    UNREFERENCED_PARAMETER(i);
    UNREFERENCED_PARAMETER(a);
    UNREFERENCED_PARAMETER(d);
    return STATUS_SUCCESS;
}

PDEVICE_OBJECT WdfDeviceWdmGetDeviceObject(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); return &gMock.DummyDeviceObject; }
PDEVICE_OBJECT WdfDeviceWdmGetPhysicalDevice(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); return &gMock.DummyPdo; }
PDEVICE_OBJECT WdfIoTargetWdmGetTargetDeviceObject(WDFIOTARGET t) { UNREFERENCED_PARAMETER(t); return &gMock.DummyDeviceObject; }
NTSTATUS WdfDeviceCreateDeviceInterface(WDFDEVICE d, const int *g, PVOID r)
{
    UNREFERENCED_PARAMETER(d); UNREFERENCED_PARAMETER(g); UNREFERENCED_PARAMETER(r);
    return STATUS_SUCCESS;
}
NTSTATUS WdfLookasideListCreate(PWDF_OBJECT_ATTRIBUTES a, SIZE_T s, ULONG p, PWDF_OBJECT_ATTRIBUTES m, ULONG t, WDFLOOKASIDE *l)
{
    UNREFERENCED_PARAMETER(a); UNREFERENCED_PARAMETER(s); UNREFERENCED_PARAMETER(p);
    UNREFERENCED_PARAMETER(m); UNREFERENCED_PARAMETER(t); UNREFERENCED_PARAMETER(l);
    return STATUS_SUCCESS;
}
NTSTATUS WdfWorkItemCreate(WDF_WORKITEM_CONFIG *c, PWDF_OBJECT_ATTRIBUTES a, WDFWORKITEM *w)
{
    UNREFERENCED_PARAMETER(c); UNREFERENCED_PARAMETER(a); UNREFERENCED_PARAMETER(w);
    return STATUS_SUCCESS;
}
NTSTATUS WdfIoTargetCreate(WDFDEVICE d, PWDF_OBJECT_ATTRIBUTES a, WDFIOTARGET *t)
{
    UNREFERENCED_PARAMETER(a);
    *t = AllocObj(OBJ_TARGET, d, 0);
    return STATUS_SUCCESS;
}
NTSTATUS WdfIoTargetOpen(WDFIOTARGET t, PWDF_IO_TARGET_OPEN_PARAMS p)
{
    UNREFERENCED_PARAMETER(p);
    CHECK(t != NULL && t->Type == OBJ_TARGET);
    if (__atomic_load_n(&gMock.FailTargetOpen, __ATOMIC_ACQUIRE)) {
        return STATUS_UNSUCCESSFUL;
    }
    pthread_mutex_lock(&t->TargetLock);
    t->TargetStarted = TRUE;
    t->TargetPurged = FALSE;
    pthread_mutex_unlock(&t->TargetLock);
    return STATUS_SUCCESS;
}
NTSTATUS WdfIoTargetStart(WDFIOTARGET t)
{
    CHECK(t != NULL && t->Type == OBJ_TARGET);
    pthread_mutex_lock(&t->TargetLock);
    t->TargetStarted = TRUE;
    t->TargetPurged = FALSE;
    t->TargetStartCalls++;
    pthread_cond_broadcast(&t->TargetCond);
    pthread_mutex_unlock(&t->TargetLock);
    return STATUS_SUCCESS;
}
VOID WdfIoTargetPurge(WDFIOTARGET t, WDF_IO_TARGET_PURGE_IO_ACTION a)
{
    UNREFERENCED_PARAMETER(a);
    /* Never call WdfIoTargetPurge while holding any spinlock. */
    CHECK(tHeldSpinLocks == 0);
    if (t) {
        CHECK(t->Type == OBJ_TARGET);
        pthread_mutex_lock(&t->TargetLock);
        t->TargetStarted = FALSE;
        t->TargetPurged = TRUE;
        t->TargetPurgeCalls++;
        pthread_cond_broadcast(&t->TargetCond);
        pthread_mutex_unlock(&t->TargetLock);
    }
}

PWDFDEVICE_INIT WdfControlDeviceInitAllocate(WDFDRIVER d, PCUNICODE_STRING s)
{
    UNREFERENCED_PARAMETER(d); UNREFERENCED_PARAMETER(s);
    return (PWDFDEVICE_INIT)0x1;
}
VOID WdfDeviceInitFree(PWDFDEVICE_INIT i) { UNREFERENCED_PARAMETER(i); }
VOID WdfDeviceInitSetExclusive(PWDFDEVICE_INIT i, BOOLEAN e) { UNREFERENCED_PARAMETER(i); UNREFERENCED_PARAMETER(e); }
VOID WdfDeviceInitSetIoType(PWDFDEVICE_INIT i, ULONG t) { UNREFERENCED_PARAMETER(i); UNREFERENCED_PARAMETER(t); }
NTSTATUS WdfDeviceInitAssignName(PWDFDEVICE_INIT i, PCUNICODE_STRING n) { UNREFERENCED_PARAMETER(i); UNREFERENCED_PARAMETER(n); return STATUS_SUCCESS; }
VOID WdfDeviceInitSetFileObjectConfig(PWDFDEVICE_INIT i, PWDF_FILEOBJECT_CONFIG c, PWDF_OBJECT_ATTRIBUTES a)
{
    UNREFERENCED_PARAMETER(i); UNREFERENCED_PARAMETER(c); UNREFERENCED_PARAMETER(a);
}
NTSTATUS WdfDeviceCreateSymbolicLink(WDFDEVICE d, PCUNICODE_STRING s) { UNREFERENCED_PARAMETER(d); UNREFERENCED_PARAMETER(s); return STATUS_SUCCESS; }
VOID WdfControlFinishInitializing(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); }
NTSTATUS WdfIoQueueCreate(WDFDEVICE d, PWDF_IO_QUEUE_CONFIG c, PWDF_OBJECT_ATTRIBUTES a, WDFQUEUE *q)
{
    UNREFERENCED_PARAMETER(d); UNREFERENCED_PARAMETER(c); UNREFERENCED_PARAMETER(a); UNREFERENCED_PARAMETER(q);
    return STATUS_SUCCESS;
}
WDFDEVICE WdfIoQueueGetDevice(WDFQUEUE q) { return q ? q->Parent : NULL; }
NTSTATUS WdfRequestRetrieveInputBuffer(WDFREQUEST r, SIZE_T m, PVOID *b, SIZE_T *l)
{
    UNREFERENCED_PARAMETER(r); UNREFERENCED_PARAMETER(m); UNREFERENCED_PARAMETER(b); UNREFERENCED_PARAMETER(l);
    return STATUS_INVALID_PARAMETER;
}
NTSTATUS WdfRequestRetrieveOutputBuffer(WDFREQUEST r, SIZE_T m, PVOID *b, SIZE_T *l)
{
    UNREFERENCED_PARAMETER(r); UNREFERENCED_PARAMETER(m); UNREFERENCED_PARAMETER(b); UNREFERENCED_PARAMETER(l);
    return STATUS_INVALID_PARAMETER;
}
VOID WdfRequestCompleteWithInformation(WDFREQUEST r, NTSTATUS s, SIZE_T i)
{
    UNREFERENCED_PARAMETER(r); UNREFERENCED_PARAMETER(s); UNREFERENCED_PARAMETER(i);
}
WDFDEVICE WdfFileObjectGetDevice(WDFFILEOBJECT f) { UNREFERENCED_PARAMETER(f); return gMock.ActiveDevice; }
PIO_WORKITEM IoAllocateWorkItem(PDEVICE_OBJECT d) { UNREFERENCED_PARAMETER(d); return NULL; }
VOID IoQueueWorkItem(PIO_WORKITEM w, PIO_WORKITEM_ROUTINE r, WORK_QUEUE_TYPE t, PVOID c)
{
    UNREFERENCED_PARAMETER(w); UNREFERENCED_PARAMETER(r); UNREFERENCED_PARAMETER(t); UNREFERENCED_PARAMETER(c);
}
VOID IoFreeWorkItem(PIO_WORKITEM w) { UNREFERENCED_PARAMETER(w); }
VOID ObReferenceObject(PVOID o) { UNREFERENCED_PARAMETER(o); }
VOID ObDereferenceObject(PVOID o) { UNREFERENCED_PARAMETER(o); }
NTSTATUS IoSetDevicePropertyData(PDEVICE_OBJECT p, const VOID *k, ULONG l, ULONG f, ULONG t, ULONG s, PVOID d)
{
    UNREFERENCED_PARAMETER(p); UNREFERENCED_PARAMETER(k); UNREFERENCED_PARAMETER(l);
    UNREFERENCED_PARAMETER(f); UNREFERENCED_PARAMETER(t); UNREFERENCED_PARAMETER(s); UNREFERENCED_PARAMETER(d);
    return STATUS_SUCCESS;
}

VOID ExInitializeRundownProtection(PEX_RUNDOWN_REF r)
{
    pthread_mutex_lock(&gMock.RundownLock);
    r->ActiveCount = 0;
    r->RundownActive = 0;
    pthread_mutex_unlock(&gMock.RundownLock);
}
VOID ExReInitializeRundownProtection(PEX_RUNDOWN_REF r) { ExInitializeRundownProtection(r); }
BOOLEAN ExAcquireRundownProtection(PEX_RUNDOWN_REF r)
{
    BOOLEAN ok = FALSE;
    pthread_mutex_lock(&gMock.RundownLock);
    if (r->RundownActive == 0) {
        r->ActiveCount++;
        ok = TRUE;
    }
    pthread_mutex_unlock(&gMock.RundownLock);
    return ok;
}
VOID ExReleaseRundownProtection(PEX_RUNDOWN_REF r)
{
    pthread_mutex_lock(&gMock.RundownLock);
    CHECK(r->ActiveCount > 0);
    r->ActiveCount--;
    if (r->ActiveCount == 0 && r->RundownActive != 0) {
        pthread_cond_broadcast(&gMock.RundownCond);
    }
    pthread_mutex_unlock(&gMock.RundownLock);
}
VOID ExWaitForRundownProtectionRelease(PEX_RUNDOWN_REF r)
{
    pthread_mutex_lock(&gMock.RundownLock);
    r->RundownActive = 1;
    while (r->ActiveCount > 0) {
        pthread_cond_wait(&gMock.RundownCond, &gMock.RundownLock);
    }
    pthread_mutex_unlock(&gMock.RundownLock);
}

NTSTATUS PtpFilterDetourWindowsHIDStack(WDFDEVICE dev)
{
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    ctx->IsHidIoDetourCompleted = TRUE;
    ctx->HidIoTarget = AllocObj(OBJ_TARGET, dev, 0);
    ctx->HidIoTarget->TargetStarted = TRUE;
    return STATUS_SUCCESS;
}
NTSTATUS PtpFilterIoQueueInitialize(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); return STATUS_SUCCESS; }
VOID PtpFilterReadSettings(PDRIVER_CONTEXT d)
{
    d->ThreeFingerDrag = TRUE;
    d->ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
}
ULONG PtpFilterReadSettingValue(PWCHAR n, ULONG def) { UNREFERENCED_PARAMETER(n); return def; }

/* Test device setup/teardown */
static WDFDEVICE CreateTestDevice(VOID)
{
    WDFDRIVER drv = AllocObj(OBJ_DRIVER, NULL, sizeof(DRIVER_CONTEXT));
    PDRIVER_CONTEXT drvCtx = PtpFilterDriverGetContext(drv);
    CHECK(NT_SUCCESS(WdfWaitLockCreate(NULL, &drvCtx->HapticLock)));
    CHECK(NT_SUCCESS(WdfWaitLockCreate(NULL, &drvCtx->ReloadLock)));
    CHECK(NT_SUCCESS(WdfSpinLockCreate(NULL, &drvCtx->SettingsLock)));
    drvCtx->ThreeFingerDrag = TRUE;
    drvCtx->ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;

    WDFDEVICE dev = AllocObj(OBJ_DEVICE, drv, sizeof(DEVICE_CONTEXT));
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    ctx->Device = dev;
    ctx->WdmDeviceObject = &gMock.DummyDeviceObject;
    ExInitializeRundownProtection(&ctx->HapticRundown);
    ctx->HidReadQueue = AllocObj(OBJ_QUEUE, dev, 0);
    ctx->HidReadBufferLookaside = AllocObj(OBJ_LOOKASIDE, dev, 0);
    {
        WDF_TIMER_CONFIG tc;
        WDF_OBJECT_ATTRIBUTES ta;
        WDF_TIMER_CONFIG_INIT(&tc, PtpFilterRecoveryTimerCallback);
        WDF_OBJECT_ATTRIBUTES_INIT(&ta);
        ta.ParentObject = dev;
        CHECK(NT_SUCCESS(WdfTimerCreate(&tc, &ta, &ctx->HidTransportRecoveryTimer)));
    }
    ctx->HidTransportRecoveryWorkItem = AllocObj(OBJ_WORKITEM, dev, 0);
    ctx->HapticFeedbackWorkItem = AllocObj(OBJ_WORKITEM, dev, 0);
    ctx->HapticGeneration = 1;
    CHECK(NT_SUCCESS(WdfSpinLockCreate(NULL, &ctx->RecoveryLock)));
    CHECK(NT_SUCCESS(WdfWaitLockCreate(NULL, &ctx->HapticFeedbackLock)));
    ctx->PrevPtpReportAux1.Id = (UINT32)-1;
    ctx->PrevPtpReportAux2.Id = (UINT32)-1;
    ctx->IsSurfaceReportOn = TRUE;
    ctx->IsButtonReportOn = TRUE;
    CHECK(NT_SUCCESS(WdfSpinLockCreate(NULL, &ctx->InputStateLock)));
    TfdInit(&ctx->ThreeFingerDragState);
    CHECK(NT_SUCCESS(WdfSpinLockCreate(NULL, &ctx->ThreeFingerDragLock)));
    {
        WDF_TIMER_CONFIG tc;
        WDF_OBJECT_ATTRIBUTES ta;
        WDF_TIMER_CONFIG_INIT(&tc, PtpFilterThreeFingerDragTimerCallback);
        WDF_OBJECT_ATTRIBUTES_INIT(&ta);
        ta.ParentObject = dev;
        CHECK(NT_SUCCESS(WdfTimerCreate(&tc, &ta, &ctx->ThreeFingerDragTimer)));
    }
    gMock.ActiveDriver = drv;
    gMock.ActiveDevice = dev;
    return dev;
}

static VOID DestroyTestDevice(WDFDEVICE dev)
{
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    PDRIVER_CONTEXT drvCtx = PtpFilterDriverGetContext(gMock.ActiveDriver);
    for (ULONG i = 0; i < HID_READ_REQUEST_POOL_SIZE; i++) {
        if (ctx->HidReadRequestPool[i].Memory) {
            WdfObjectDelete(ctx->HidReadRequestPool[i].Memory);
        }
        if (ctx->HidReadRequestPool[i].Request) {
            WdfObjectDelete(ctx->HidReadRequestPool[i].Request);
        }
    }
    FreeTargetObj(ctx->HidIoTarget);
    FreeTargetObj(ctx->HapticIoTarget);
    FreeTargetObj(ctx->RecoveryIoTarget);
    FreeTargetObj(ctx->Battery.Target);
    FreeTimerObj(ctx->Battery.Timer);
    if (ctx->Battery.Lock) {
        pthread_mutex_destroy(&ctx->Battery.Lock->SpinLock);
        free(ctx->Battery.Lock);
    }
    free(ctx->HidReadQueue);
    free(ctx->HidReadBufferLookaside);
    FreeTimerObj(ctx->HidTransportRecoveryTimer);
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
    FreeTimerObj(ctx->ThreeFingerDragTimer);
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

/* Simulate KMDF firing a timer callback on a worker thread (tracking ActiveCallbacks
 * so WdfTimerStop(timer, TRUE) faithfully waits until the callback exits). */
static void *RunTimerCallbackThread(void *arg)
{
    WDFTIMER timer = (WDFTIMER)arg;
    pthread_mutex_lock(&timer->TimerLock);
    timer->Armed = FALSE;
    timer->ActiveCallbacks++;
    pthread_mutex_unlock(&timer->TimerLock);

    timer->TimerCb(timer);

    pthread_mutex_lock(&timer->TimerLock);
    CHECK(timer->ActiveCallbacks > 0);
    timer->ActiveCallbacks--;
    if (timer->ActiveCallbacks == 0) {
        pthread_cond_broadcast(&timer->TimerCond);
    }
    pthread_mutex_unlock(&timer->TimerLock);
    return NULL;
}

static void WaitUntilTimerWaiterBlocked(WDFTIMER timer)
{
    pthread_mutex_lock(&timer->TimerLock);
    while (timer->WaitersBlocked == 0) {
        pthread_cond_wait(&timer->TimerCond, &timer->TimerLock);
    }
    pthread_mutex_unlock(&timer->TimerLock);
}

static void *CleanupThread(void *arg)
{
    PtpFilterSelfManagedIoCleanup((WDFDEVICE)arg);
    return NULL;
}

static void *SuspendThread(void *arg)
{
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend((WDFDEVICE)arg)));
    return NULL;
}

/* Helper to drive ThreeFingerDragState into LIFT_DELAY (release timer armed). */
static VOID EnterThreeFingerDragLiftDelay(PDEVICE_CONTEXT ctx, TFD_U64 baseMs)
{
    TFD_CONFIG cfg;
    TFD_INPUT_FRAME frame;
    TFD_ACTION action;

    cfg.Enabled = TFD_TRUE;
    cfg.ReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
    cfg.MaxX = (TFD_U16)(ctx->X.max - ctx->X.min);
    cfg.MaxY = (TFD_U16)(ctx->Y.max - ctx->Y.min);

    /* Frame 1: 3 fingers down */
    memset(&frame, 0, sizeof(frame));
    frame.NowMs = baseMs;
    frame.ScanTime = 100;
    frame.ContactCount = 3;
    for (UCHAR i = 0; i < 3; i++) {
        frame.Contacts[i].ContactId = i + 1;
        frame.Contacts[i].X = (TFD_U16)(1000 + i * 200);
        frame.Contacts[i].Y = 2000;
        frame.Contacts[i].Width = 240;
        frame.Contacts[i].Height = 220;
        frame.Contacts[i].Pressure = 40;
        frame.Contacts[i].TipSwitch = 1;
        frame.Contacts[i].Confidence = 1;
    }
    WdfSpinLockAcquire(ctx->ThreeFingerDragLock);
    TfdInit(&ctx->ThreeFingerDragState);
    TfdProcessFrame(&ctx->ThreeFingerDragState, &cfg, &frame, &action);
    WdfSpinLockRelease(ctx->ThreeFingerDragLock);

    /* Frame 2: 3 fingers move beyond deadzone (+80 X, +40 Y) -> enters DRAGGING */
    frame.NowMs = baseMs + 10;
    frame.ScanTime = 200;
    for (UCHAR i = 0; i < 3; i++) {
        frame.Contacts[i].X = (TFD_U16)(1080 + i * 200);
        frame.Contacts[i].Y = 2040;
    }
    WdfSpinLockAcquire(ctx->ThreeFingerDragLock);
    TfdProcessFrame(&ctx->ThreeFingerDragState, &cfg, &frame, &action);
    WdfSpinLockRelease(ctx->ThreeFingerDragLock);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);

    /* Frame 3: all fingers lifted -> enters LIFT_DELAY and requests timer start */
    memset(&frame, 0, sizeof(frame));
    frame.NowMs = baseMs + 20;
    frame.ScanTime = 300;
    frame.ContactCount = 0;
    WdfSpinLockAcquire(ctx->ThreeFingerDragLock);
    TfdProcessFrame(&ctx->ThreeFingerDragState, &cfg, &frame, &action);
    if (action.TimerAction == TFD_TIMER_START) {
        WdfTimerStart(ctx->ThreeFingerDragTimer, WDF_REL_TIMEOUT_IN_MS(action.TimerDelayMs));
    }
    WdfSpinLockRelease(ctx->ThreeFingerDragLock);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_LIFT_DELAY);
    CHECK(action.TimerAction == TFD_TIMER_START);
}

/* Test 1a: Active BatteryTick paused mid-callback while SelfManagedIoCleanup runs.
 * Verifies cleanup blocks in WdfTimerStop(battery->Timer, TRUE) until BatteryTick
 * exits, cancels the 60s re-arm, and leaves Battery.Timer disarmed. */
static VOID TestBatteryCleanupDrainsMidTick(VOID)
{
    ResetMockState();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(ctx->Battery.Timer != NULL && ctx->Battery.Timer->TimerCb != NULL);
    CHECK(ctx->Battery.Timer->Armed == TRUE);

    /* Pause BatteryTick right after it re-armed the 60s timer (at WdfRequestCreate). */
    PauseGateArm(&gMock.BatteryReqCreatePause);
    pthread_t tickThread;
    CHECK(pthread_create(&tickThread, NULL, RunTimerCallbackThread, ctx->Battery.Timer) == 0);
    PauseGateWaitUntilPaused(&gMock.BatteryReqCreatePause);

    /* BatteryTick re-armed the 60s timer while active. */
    CHECK(ctx->Battery.Timer->Armed == TRUE);
    CHECK(ctx->Battery.Timer->LastDueTime == WDF_REL_TIMEOUT_IN_SEC(60));

    /* Start cleanup: it must close Epoch, stop the 60s timer, and block in
     * WdfTimerStop(battery->Timer, TRUE) until tickThread exits. */
    pthread_t cleanupThread;
    CHECK(pthread_create(&cleanupThread, NULL, CleanupThread, dev) == 0);
    WaitUntilTimerWaiterBlocked(ctx->Battery.Timer);

    CHECK((ctx->Battery.Epoch & 1) == 0);
    CHECK(ctx->Battery.Timer->Armed == FALSE);
    CHECK(ctx->Battery.Timer->StopWaitTrueCalls == 1);

    /* Release BatteryTick and ensure both threads finish cleanly. */
    PauseGateRelease(&gMock.BatteryReqCreatePause);
    CHECK(pthread_join(tickThread, NULL) == 0);
    CHECK(pthread_join(cleanupThread, NULL) == 0);

    CHECK(ctx->Battery.Timer->Armed == FALSE);
    CHECK(ctx->Battery.Timer->ActiveCallbacks == 0);
    CHECK(ctx->Battery.Busy == 0);

    /* Invoking BatteryTick again after cleanup must be a no-op (no re-arm). */
    LONG startsBefore = ctx->Battery.Timer->StartCalls;
    ctx->Battery.Timer->TimerCb(ctx->Battery.Timer);
    CHECK(ctx->Battery.Timer->Armed == FALSE);
    CHECK(ctx->Battery.Timer->StartCalls == startsBefore);

    DestroyTestDevice(dev);
    printf("PASS: TestBatteryCleanupDrainsMidTick\n");
}

/* Test 1b: BatteryTick paused before acquiring battery->Lock when SelfManagedIoSuspend
 * runs, followed by SelfManagedIoCleanup while BatteryTick is still active.
 * Verifies BatteryTick cannot re-arm after suspend AND cleanup still drains with
 * WdfTimerStop(battery->Timer, TRUE) even though Epoch is already even. */
static VOID TestBatterySuspendThenCleanupDrainsAndPreventsRearm(VOID)
{
    ResetMockState();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(ctx->Battery.Timer->Armed == TRUE);

    /* Pause BatteryTick right before it acquires battery->Lock. */
    gMock.PauseBeforeAcquireLock = ctx->Battery.Lock;
    PauseGateArm(&gMock.SpinLockPause);

    pthread_t tickThread;
    CHECK(pthread_create(&tickThread, NULL, RunTimerCallbackThread, ctx->Battery.Timer) == 0);
    PauseGateWaitUntilPaused(&gMock.SpinLockPause);

    /* Stop pausing future acquisitions so suspend/cleanup proceed. */
    gMock.PauseBeforeAcquireLock = NULL;

    /* Run SelfManagedIoSuspend: advances Epoch to even and cancels timer (Wait=FALSE). */
    LONG startsBeforeSuspend = ctx->Battery.Timer->StartCalls;
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    CHECK((ctx->Battery.Epoch & 1) == 0);
    CHECK(ctx->Battery.Timer->Armed == FALSE);
    CHECK(ctx->Battery.Timer->StopWaitFalseCalls >= 1);

    /* Now run SelfManagedIoCleanup while tickThread is STILL paused in flight.
     * Even though Battery.Epoch is already even, cleanup MUST still call
     * WdfTimerStop(battery->Timer, TRUE) and wait for tickThread to exit. */
    pthread_t cleanupThread;
    CHECK(pthread_create(&cleanupThread, NULL, CleanupThread, dev) == 0);
    WaitUntilTimerWaiterBlocked(ctx->Battery.Timer);
    CHECK(ctx->Battery.Timer->StopWaitTrueCalls == 1);

    /* Release BatteryTick: it acquires battery->Lock, sees even Epoch, and returns
     * without calling WdfTimerStart. */
    PauseGateRelease(&gMock.SpinLockPause);
    CHECK(pthread_join(tickThread, NULL) == 0);
    CHECK(pthread_join(cleanupThread, NULL) == 0);

    CHECK(ctx->Battery.Timer->Armed == FALSE);
    CHECK(ctx->Battery.Timer->StartCalls == startsBeforeSuspend);
    CHECK(ctx->Battery.Timer->ActiveCallbacks == 0);

    DestroyTestDevice(dev);
    printf("PASS: TestBatterySuspendThenCleanupDrainsAndPreventsRearm\n");
}

/* Test 2: ThreeFingerDragTimer active timeout, suspend/cleanup drain, and
 * PowerEpoch guard preventing re-arming or HidReadQueue access after teardown. */
static VOID TestThreeFingerDragTimerSuspendAndCleanup(VOID)
{
    ResetMockState();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK((ctx->PowerEpoch & 1) != 0);

    /* 2a: Active-state timeout delivers pending button-up via HidReadQueue. */
    EnterThreeFingerDragLiftDelay(ctx, 1000ULL);
    __atomic_store_n(&gMock.QueuedUpstreamReads, 2, __ATOMIC_SEQ_CST);
    __atomic_store_n(&gMock.InterruptTime, (1000ULL + 20ULL + TFD_DEFAULT_RELEASE_DELAY_MS + 10ULL) * 10000ULL, __ATOMIC_SEQ_CST);

    PtpFilterThreeFingerDragTimerCallback(ctx->ThreeFingerDragTimer);
    CHECK(__atomic_load_n(&gMock.CompletedButtonUpCalls, __ATOMIC_SEQ_CST) == 1);
    CHECK(__atomic_load_n(&gMock.QueueRetrieveCalls, __ATOMIC_SEQ_CST) == 1);

    /* 2b: Re-enter LIFT_DELAY and pause ThreeFingerDragTimerCallback right before
     * acquiring ThreeFingerDragLock while SelfManagedIoSuspend runs. */
    EnterThreeFingerDragLiftDelay(ctx, 2000ULL);
    __atomic_store_n(&gMock.InterruptTime, (2000ULL + 20ULL + TFD_DEFAULT_RELEASE_DELAY_MS + 10ULL) * 10000ULL, __ATOMIC_SEQ_CST);
    __atomic_store_n(&gMock.QueuedUpstreamReads, 3, __ATOMIC_SEQ_CST);

    PauseGateArm(&gMock.TfdTimePause);
    pthread_t tfdThread;
    CHECK(pthread_create(&tfdThread, NULL, RunTimerCallbackThread, ctx->ThreeFingerDragTimer) == 0);
    PauseGateWaitUntilPaused(&gMock.TfdTimePause);

    LONG queueCallsBeforeSuspend = __atomic_load_n(&gMock.QueueRetrieveCalls, __ATOMIC_SEQ_CST);
    LONG tfdStartsBeforeSuspend = ctx->ThreeFingerDragTimer->StartCalls;

    pthread_t suspendThread;
    CHECK(pthread_create(&suspendThread, NULL, SuspendThread, dev) == 0);
    WaitUntilTimerWaiterBlocked(ctx->ThreeFingerDragTimer);

    /* PowerEpoch is closed and ThreeFingerDragTimer is waiting for callback exit. */
    CHECK((ctx->PowerEpoch & 1) == 0);
    CHECK(ctx->ThreeFingerDragTimer->StopWaitTrueCalls >= 1);

    /* Release callback: it acquires ThreeFingerDragLock, sees even PowerEpoch, and
     * neither re-arms ThreeFingerDragTimer nor touches HidReadQueue. */
    PauseGateRelease(&gMock.TfdTimePause);
    CHECK(pthread_join(tfdThread, NULL) == 0);
    CHECK(pthread_join(suspendThread, NULL) == 0);

    CHECK(ctx->ThreeFingerDragTimer->Armed == FALSE);
    CHECK(ctx->ThreeFingerDragTimer->StartCalls == tfdStartsBeforeSuspend);
    CHECK(__atomic_load_n(&gMock.QueueRetrieveCalls, __ATOMIC_SEQ_CST) == queueCallsBeforeSuspend);

    /* Direct callback invocation while suspended must also be a no-op. */
    PtpFilterThreeFingerDragTimerCallback(ctx->ThreeFingerDragTimer);
    CHECK(ctx->ThreeFingerDragTimer->Armed == FALSE);
    CHECK(ctx->ThreeFingerDragTimer->StartCalls == tfdStartsBeforeSuspend);
    CHECK(__atomic_load_n(&gMock.QueueRetrieveCalls, __ATOMIC_SEQ_CST) == queueCallsBeforeSuspend);

    /* 2c: Restart, re-arm 3FD, then run SelfManagedIoCleanup. */
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    EnterThreeFingerDragLiftDelay(ctx, 3000ULL);
    __atomic_store_n(&gMock.InterruptTime, (3000ULL + 20ULL + TFD_DEFAULT_RELEASE_DELAY_MS + 10ULL) * 10000ULL, __ATOMIC_SEQ_CST);
    __atomic_store_n(&gMock.QueuedUpstreamReads, 3, __ATOMIC_SEQ_CST);

    LONG tfdWaitCallsBeforeCleanup = ctx->ThreeFingerDragTimer->StopWaitTrueCalls;
    LONG batWaitCallsBeforeCleanup = ctx->Battery.Timer->StopWaitTrueCalls;
    LONG queueCallsBeforeCleanup = __atomic_load_n(&gMock.QueueRetrieveCalls, __ATOMIC_SEQ_CST);
    LONG tfdStartsBeforeCleanup = ctx->ThreeFingerDragTimer->StartCalls;
    LONG batStartsBeforeCleanup = ctx->Battery.Timer->StartCalls;

    PtpFilterSelfManagedIoCleanup(dev);

    CHECK(ctx->ThreeFingerDragTimer->StopWaitTrueCalls == tfdWaitCallsBeforeCleanup + 1);
    CHECK(ctx->Battery.Timer->StopWaitTrueCalls == batWaitCallsBeforeCleanup + 1);
    CHECK(ctx->ThreeFingerDragTimer->Armed == FALSE);
    CHECK(ctx->Battery.Timer->Armed == FALSE);

    /* Post-cleanup callback invocations must neither re-arm nor access HidReadQueue. */
    PtpFilterThreeFingerDragTimerCallback(ctx->ThreeFingerDragTimer);
    ctx->Battery.Timer->TimerCb(ctx->Battery.Timer);

    CHECK(ctx->ThreeFingerDragTimer->Armed == FALSE);
    CHECK(ctx->Battery.Timer->Armed == FALSE);
    CHECK(ctx->ThreeFingerDragTimer->StartCalls == tfdStartsBeforeCleanup);
    CHECK(ctx->Battery.Timer->StartCalls == batStartsBeforeCleanup);
    CHECK(__atomic_load_n(&gMock.QueueRetrieveCalls, __ATOMIC_SEQ_CST) == queueCallsBeforeCleanup);

    DestroyTestDevice(dev);
    printf("PASS: TestThreeFingerDragTimerSuspendAndCleanup\n");
}

/* Test 3: Verify PtpFilterDeviceD0Exit still flushes a pending three-finger drag
 * synthetic button-up release before cancelling remaining queued reads. */
static VOID TestD0ExitStillFlushesPendingThreeFingerDragRelease(VOID)
{
    ResetMockState();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    EnterThreeFingerDragLiftDelay(ctx, 4000ULL);
    __atomic_store_n(&gMock.QueuedUpstreamReads, 3, __ATOMIC_SEQ_CST);

    CHECK(NT_SUCCESS(PtpFilterDeviceD0Exit(dev, WdfPowerDeviceD3Final)));
    /* One read completed with synthetic button-up, remaining two cancelled. */
    CHECK(__atomic_load_n(&gMock.CompletedButtonUpCalls, __ATOMIC_SEQ_CST) == 1);
    CHECK(__atomic_load_n(&gMock.CancelledReadCalls, __ATOMIC_SEQ_CST) == 2);
    CHECK(ctx->ThreeFingerDragTimer->Armed == FALSE);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestDevice(dev);
    printf("PASS: TestD0ExitStillFlushesPendingThreeFingerDragRelease\n");
}

typedef struct _INPUT_COMPLETION_ARGS {
    PDEVICE_CONTEXT DeviceContext;
    LONG PowerEpoch;
    UCHAR ReportBuf[64];
    SIZE_T ReportLen;
} INPUT_COMPLETION_ARGS;

static void *RunInputCompletionThread(void *arg)
{
    INPUT_COMPLETION_ARGS *a = (INPUT_COMPLETION_ARGS *)arg;
    WDFREQUEST req = NULL;
    WDFMEMORY mem = NULL;
    WDF_OBJECT_ATTRIBUTES reqAttrs;
    WDF_REQUEST_COMPLETION_PARAMS params;
    PWORKER_REQUEST_CONTEXT reqCtx;
    PVOID buf = NULL;

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&reqAttrs, WORKER_REQUEST_CONTEXT);
    CHECK(NT_SUCCESS(WdfRequestCreate(&reqAttrs, a->DeviceContext->HidIoTarget, &req)));
    CHECK(NT_SUCCESS(WdfMemoryCreate(WDF_NO_OBJECT_ATTRIBUTES, NonPagedPoolNx, 0, sizeof(a->ReportBuf), &mem, &buf)));
    memcpy(buf, a->ReportBuf, a->ReportLen);
    req->Information = a->ReportLen;

    reqCtx = WorkerRequestGetContext(req);
    reqCtx->DeviceContext = a->DeviceContext;
    reqCtx->RequestMemory = mem;
    reqCtx->PoolSlot = NULL;
    reqCtx->PowerEpoch = a->PowerEpoch;

    InterlockedIncrement(&a->DeviceContext->OutstandingTransportReads);

    memset(&params, 0, sizeof(params));
    params.IoStatus.Status = STATUS_SUCCESS;
    params.IoStatus.Information = a->ReportLen;
    params.Parameters.Ioctl.Output.Buffer = mem;

    PtpFilterInputRequestCompletionCallback(req, a->DeviceContext->HidIoTarget, &params, reqCtx);
    return NULL;
}

static VOID ReadTimerCounters(
    WDFTIMER timer,
    LONG *stopCalls,
    LONG *stopWaitFalseCalls,
    LONG *startCalls,
    LONG *activeStops,
    LONG *overlappingStops,
    LONG *startsDuringStop)
{
    pthread_mutex_lock(&timer->TimerLock);
    if (stopCalls) *stopCalls = timer->StopCalls;
    if (stopWaitFalseCalls) *stopWaitFalseCalls = timer->StopWaitFalseCalls;
    if (startCalls) *startCalls = timer->StartCalls;
    if (activeStops) *activeStops = timer->ActiveStops;
    if (overlappingStops) *overlappingStops = timer->OverlappingStopCalls;
    if (startsDuringStop) *startsDuringStop = timer->StartDuringStopCalls;
    pthread_mutex_unlock(&timer->TimerLock);
}

/* Test 3b: Pause PtpFilterStopThreeFingerDragTimer inside WdfTimerStop(..., TRUE)
 * (outside ThreeFingerDragLock), then run a late pre-suspend input completion
 * (already past its initial epoch check) and a late PtpFilterResetThreeFingerDrag.
 * Verifies:
 *   - Under ThreeFingerDragLock, PtpFilterInputParseMT2Report rechecks PowerEpoch,
 *     requeues the stale upstream request, leaves ThreeFingerDragState in LIFT_DELAY,
 *     and does not touch ThreeFingerDragTimer.
 *   - The explicit PtpFilterResetThreeFingerDrag transitions Phase to IDLE while the
 *     stopping gate excludes WdfTimerStop(FALSE).
 *   - No overlapping WdfTimerStop or WdfTimerStart occurs during the synchronous drain.
 *   - WdfTimerStop(..., TRUE) still runs outside all spinlocks.
 *   - Reopening on the next active epoch (PtpFilterSelfManagedIoRestart) restores
 *     normal ThreeFingerDragTimer start/stop operations. */
static VOID TestThreeFingerDragNoOverlappingStopsDuringSyncDrain(VOID)
{
    ResetMockState();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK((ctx->PowerEpoch & 1) != 0);
    CHECK(ctx->ThreeFingerDragTimerStopping == FALSE);

    /* Drive 3FD into LIFT_DELAY so ThreeFingerDragTimer is armed. */
    EnterThreeFingerDragLiftDelay(ctx, 5000ULL);
    __atomic_store_n(&gMock.InterruptTime, (5000ULL + 25ULL) * 10000ULL, __ATOMIC_SEQ_CST);
    __atomic_store_n(&gMock.QueuedUpstreamReads, 4, __ATOMIC_SEQ_CST);
    CHECK(ctx->ThreeFingerDragTimer->Armed == TRUE);

    /* Launch a valid 0x31 MT2 report completion (physical button click -> TFD_TIMER_STOP)
     * and pause it right AFTER it passes the PowerEpoch check in
     * PtpFilterInputRequestCompletionCallback. */
    INPUT_COMPLETION_ARGS compArgs;
    memset(&compArgs, 0, sizeof(compArgs));
    compArgs.DeviceContext = ctx;
    compArgs.PowerEpoch = InterlockedCompareExchange(&ctx->PowerEpoch, 0, 0);
    {
        TRACKPAD_REPORT_TYPE5 mt;
        memset(&mt, 0, sizeof(mt));
        mt.ReportId = 0x31;
        mt.Button = 1;
        memcpy(compArgs.ReportBuf, &mt, sizeof(mt));
        compArgs.ReportLen = sizeof(mt);
    }

    PauseGateArm(&gMock.InputCompletionPause);
    pthread_t compThread;
    CHECK(pthread_create(&compThread, NULL, RunInputCompletionThread, &compArgs) == 0);
    PauseGateWaitUntilPaused(&gMock.InputCompletionPause);

    /* Now start SelfManagedIoSuspend and pause it INSIDE WdfTimerStop(ThreeFingerDragTimer, TRUE). */
    __atomic_store_n(&gMock.PauseSyncStopTimer, ctx->ThreeFingerDragTimer, __ATOMIC_RELEASE);
    PauseGateArm(&gMock.SyncStopPause);
    pthread_t suspendThread;
    CHECK(pthread_create(&suspendThread, NULL, SuspendThread, dev) == 0);
    PauseGateWaitUntilPaused(&gMock.SyncStopPause);

    /* Confirm synchronous stop is actively in progress and stopping gate is published. */
    LONG stopsBefore = 0, stopFalseBefore = 0, startsBefore = 0;
    LONG activeStops = 0, overlapping = 0, startsDuringStop = 0;
    ReadTimerCounters(ctx->ThreeFingerDragTimer,
                      &stopsBefore, &stopFalseBefore, &startsBefore,
                      &activeStops, &overlapping, &startsDuringStop);
    CHECK(activeStops == 1);
    CHECK(overlapping == 0);
    CHECK(startsDuringStop == 0);

    WdfSpinLockAcquire(ctx->ThreeFingerDragLock);
    CHECK(ctx->ThreeFingerDragTimerStopping == TRUE);
    WdfSpinLockRelease(ctx->ThreeFingerDragLock);

    /* 1) Release the late pre-suspend MT2 completion (already past its initial epoch
     * check): under ThreeFingerDragLock, PtpFilterInputParseMT2Report rechecks
     * PowerEpoch, detects the stale frame, requeues the upstream request, leaves
     * Phase unchanged in LIFT_DELAY, and does not touch ThreeFingerDragTimer. */
    LONG requeuedBeforeComp = __atomic_load_n(&gMock.RequeuedReadCalls, __ATOMIC_SEQ_CST);
    LONG queuedBeforeComp = __atomic_load_n(&gMock.QueuedUpstreamReads, __ATOMIC_SEQ_CST);
    PauseGateRelease(&gMock.InputCompletionPause);
    CHECK(pthread_join(compThread, NULL) == 0);

    LONG stopsAfterComp = 0, stopFalseAfterComp = 0, startsAfterComp = 0;
    ReadTimerCounters(ctx->ThreeFingerDragTimer,
                      &stopsAfterComp, &stopFalseAfterComp, &startsAfterComp,
                      &activeStops, &overlapping, &startsDuringStop);
    CHECK(__atomic_load_n(&gMock.RequeuedReadCalls, __ATOMIC_SEQ_CST) == requeuedBeforeComp + 1);
    CHECK(__atomic_load_n(&gMock.QueuedUpstreamReads, __ATOMIC_SEQ_CST) == queuedBeforeComp);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_LIFT_DELAY);
    CHECK(activeStops == 1);
    CHECK(stopsAfterComp == stopsBefore);
    CHECK(stopFalseAfterComp == stopFalseBefore);
    CHECK(startsAfterComp == startsBefore);
    CHECK(overlapping == 0);
    CHECK(startsDuringStop == 0);

    /* 2) Run a late PtpFilterResetThreeFingerDrag while WdfTimerStop(TRUE) is still paused:
     * it MUST transition Phase to IDLE and MUST NOT call WdfTimerStop(FALSE). */
    PtpFilterResetThreeFingerDrag(dev);

    LONG stopsAfterReset = 0, stopFalseAfterReset = 0, startsAfterReset = 0;
    ReadTimerCounters(ctx->ThreeFingerDragTimer,
                      &stopsAfterReset, &stopFalseAfterReset, &startsAfterReset,
                      &activeStops, &overlapping, &startsDuringStop);
    CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
    CHECK(activeStops == 1);
    CHECK(stopsAfterReset == stopsBefore);
    CHECK(stopFalseAfterReset == stopFalseBefore);
    CHECK(startsAfterReset == startsBefore);
    CHECK(overlapping == 0);
    CHECK(startsDuringStop == 0);

    /* Release the synchronous stop and join suspend. */
    __atomic_store_n(&gMock.PauseSyncStopTimer, NULL, __ATOMIC_RELEASE);
    PauseGateRelease(&gMock.SyncStopPause);
    CHECK(pthread_join(suspendThread, NULL) == 0);

    ReadTimerCounters(ctx->ThreeFingerDragTimer,
                      NULL, NULL, NULL,
                      &activeStops, &overlapping, &startsDuringStop);
    CHECK(activeStops == 0);
    CHECK(overlapping == 0);
    CHECK(startsDuringStop == 0);
    CHECK(ctx->ThreeFingerDragTimer->Armed == FALSE);
    CHECK(ctx->ThreeFingerDragTimerStopping == TRUE);

    /* 3) Reopen on the next active epoch via SelfManagedIoRestart and confirm normal
     * TFD_TIMER_STOP and PtpFilterResetThreeFingerDrag timer stops work again. */
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    CHECK((ctx->PowerEpoch & 1) != 0);
    CHECK(ctx->ThreeFingerDragTimerStopping == FALSE);

    EnterThreeFingerDragLiftDelay(ctx, 6000ULL);
    __atomic_store_n(&gMock.InterruptTime, (6000ULL + 25ULL) * 10000ULL, __ATOMIC_SEQ_CST);
    __atomic_store_n(&gMock.QueuedUpstreamReads, 4, __ATOMIC_SEQ_CST);
    CHECK(ctx->ThreeFingerDragTimer->Armed == TRUE);

    LONG stopFalseBeforeActive = ctx->ThreeFingerDragTimer->StopWaitFalseCalls;
    compArgs.PowerEpoch = InterlockedCompareExchange(&ctx->PowerEpoch, 0, 0);
    CHECK(pthread_create(&compThread, NULL, RunInputCompletionThread, &compArgs) == 0);
    CHECK(pthread_join(compThread, NULL) == 0);
    CHECK(ctx->ThreeFingerDragTimer->Armed == FALSE);
    CHECK(ctx->ThreeFingerDragTimer->StopWaitFalseCalls == stopFalseBeforeActive + 1);

    EnterThreeFingerDragLiftDelay(ctx, 7000ULL);
    CHECK(ctx->ThreeFingerDragTimer->Armed == TRUE);
    PtpFilterResetThreeFingerDrag(dev);
    CHECK(ctx->ThreeFingerDragTimer->Armed == FALSE);
    CHECK(ctx->ThreeFingerDragTimer->StopWaitFalseCalls == stopFalseBeforeActive + 2);

    PtpFilterSelfManagedIoCleanup(dev);
    CHECK(ctx->ThreeFingerDragTimer->OverlappingStopCalls == 0);
    CHECK(ctx->ThreeFingerDragTimer->StartDuringStopCalls == 0);
    DestroyTestDevice(dev);
    printf("PASS: TestThreeFingerDragNoOverlappingStopsDuringSyncDrain\n");
}

typedef struct _STRESS_ARGS {
    WDFDEVICE Device;
    volatile LONG Stop;
} STRESS_ARGS;

static void *BatteryStressThread(void *arg)
{
    STRESS_ARGS *a = (STRESS_ARGS *)arg;
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(a->Device);
    while (!__atomic_load_n(&a->Stop, __ATOMIC_ACQUIRE)) {
        WDFTIMER t = ctx->Battery.Timer;
        pthread_mutex_lock(&t->TimerLock);
        t->ActiveCallbacks++;
        pthread_mutex_unlock(&t->TimerLock);

        t->TimerCb(t);

        pthread_mutex_lock(&t->TimerLock);
        t->ActiveCallbacks--;
        if (t->ActiveCallbacks == 0) {
            pthread_cond_broadcast(&t->TimerCond);
        }
        pthread_mutex_unlock(&t->TimerLock);
    }
    return NULL;
}

static void *TfdStressThread(void *arg)
{
    STRESS_ARGS *a = (STRESS_ARGS *)arg;
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(a->Device);
    while (!__atomic_load_n(&a->Stop, __ATOMIC_ACQUIRE)) {
        WDFTIMER t = ctx->ThreeFingerDragTimer;
        pthread_mutex_lock(&t->TimerLock);
        t->ActiveCallbacks++;
        pthread_mutex_unlock(&t->TimerLock);

        PtpFilterThreeFingerDragTimerCallback(t);

        pthread_mutex_lock(&t->TimerLock);
        t->ActiveCallbacks--;
        if (t->ActiveCallbacks == 0) {
            pthread_cond_broadcast(&t->TimerCond);
        }
        pthread_mutex_unlock(&t->TimerLock);
    }
    return NULL;
}

/* Test 4: Multi-threaded stress racing both timer callbacks against suspend/restart/cleanup. */
static VOID TestConcurrentTimerAndPowerTransitionStress(VOID)
{
    ResetMockState();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    __atomic_store_n(&gMock.QueuedUpstreamReads, 1000, __ATOMIC_SEQ_CST);

    STRESS_ARGS args = { dev, 0 };
    pthread_t batThread, tfdThread;
    CHECK(pthread_create(&batThread, NULL, BatteryStressThread, &args) == 0);
    CHECK(pthread_create(&tfdThread, NULL, TfdStressThread, &args) == 0);

    for (int i = 0; i < 200; i++) {
        __atomic_add_fetch(&gMock.InterruptTime, 500000ULL, __ATOMIC_RELAXED);
        CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
        CHECK(ctx->Battery.Timer->Armed == FALSE);
        CHECK(ctx->ThreeFingerDragTimer->Armed == FALSE);
        CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    }

    __atomic_store_n(&args.Stop, 1, __ATOMIC_RELEASE);
    CHECK(pthread_join(batThread, NULL) == 0);
    CHECK(pthread_join(tfdThread, NULL) == 0);

    LONG queueCallsBeforeCleanup = __atomic_load_n(&gMock.QueueRetrieveCalls, __ATOMIC_SEQ_CST);
    PtpFilterSelfManagedIoCleanup(dev);
    CHECK(ctx->Battery.Timer->Armed == FALSE);
    CHECK(ctx->ThreeFingerDragTimer->Armed == FALSE);
    CHECK(__atomic_load_n(&gMock.QueueRetrieveCalls, __ATOMIC_SEQ_CST) == queueCallsBeforeCleanup);

    DestroyTestDevice(dev);
    printf("PASS: TestConcurrentTimerAndPowerTransitionStress\n");
}

static VOID ReadTargetState(
    WDFIOTARGET target,
    BOOLEAN *started,
    BOOLEAN *purged,
    LONG *purgeCalls,
    LONG *startCalls)
{
    CHECK(target != NULL && target->Type == OBJ_TARGET);
    pthread_mutex_lock(&target->TargetLock);
    if (started) *started = target->TargetStarted;
    if (purged) *purged = target->TargetPurged;
    if (purgeCalls) *purgeCalls = target->TargetPurgeCalls;
    if (startCalls) *startCalls = target->TargetStartCalls;
    pthread_mutex_unlock(&target->TargetLock);
}

static VOID WaitUntilSyncSetFeatureBlocked(WDFIOTARGET target)
{
    CHECK(target != NULL && target->Type == OBJ_TARGET);
    pthread_mutex_lock(&target->TargetLock);
    while (!__atomic_load_n(&gMock.SyncSetFeatureBlocked, __ATOMIC_ACQUIRE)) {
        pthread_cond_wait(&target->TargetCond, &target->TargetLock);
    }
    pthread_mutex_unlock(&target->TargetLock);
}

/* Test 5a: PtpFilterRecoveryTimerCallback blocked in PtpFilterConfigureMultiTouch's
 * synchronous WdfRequestSend on RecoveryIoTarget while PtpFilterSelfManagedIoCleanup
 * runs concurrently. Verifies cleanup purges RecoveryIoTarget outside RecoveryLock
 * before WdfTimerStop(..., TRUE), unblocking WdfRequestSend with STATUS_CANCELLED
 * without touching the shared HidIoTarget. */
static VOID TestRecoveryTimerCleanupPurgesBlockedConfigure(VOID)
{
    ResetMockState();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(ctx->RecoveryIoTarget != NULL);
    CHECK(ctx->RecoveryIoTarget != ctx->HidIoTarget);
    CHECK(ctx->RecoveryIoTarget->Parent == dev);

    BOOLEAN started = FALSE, purged = FALSE;
    LONG purgeCalls = 0, startCalls = 0;
    ReadTargetState(ctx->RecoveryIoTarget, &started, &purged, &purgeCalls, &startCalls);
    CHECK(started == TRUE && purged == FALSE && purgeCalls == 0);

    /* Arm blocking gate on RecoveryIoTarget for synchronous IOCTL_HID_SET_FEATURE. */
    __atomic_store_n(&gMock.BlockSyncSetFeatureOnTarget, ctx->RecoveryIoTarget, __ATOMIC_RELEASE);

    pthread_t recoveryThread;
    CHECK(pthread_create(&recoveryThread, NULL, RunTimerCallbackThread, ctx->HidTransportRecoveryTimer) == 0);
    WaitUntilSyncSetFeatureBlocked(ctx->RecoveryIoTarget);
    CHECK(ctx->ConfigurationInProgress == 1);

    /* Concurrently run PtpFilterSelfManagedIoCleanup: it must purge RecoveryIoTarget
     * (waking the blocked WdfRequestSend with STATUS_CANCELLED) and drain
     * HidTransportRecoveryTimer via WdfTimerStop(..., TRUE) without hanging. */
    pthread_t cleanupThread;
    CHECK(pthread_create(&cleanupThread, NULL, CleanupThread, dev) == 0);
    CHECK(pthread_join(recoveryThread, NULL) == 0);
    CHECK(pthread_join(cleanupThread, NULL) == 0);

    ReadTargetState(ctx->RecoveryIoTarget, &started, &purged, &purgeCalls, &startCalls);
    CHECK(started == FALSE);
    CHECK(purged == TRUE);
    CHECK(purgeCalls == 1);

    /* Shared HidIoTarget must never be purged. */
    BOOLEAN hidStarted = FALSE, hidPurged = FALSE;
    LONG hidPurgeCalls = 0;
    ReadTargetState(ctx->HidIoTarget, &hidStarted, &hidPurged, &hidPurgeCalls, NULL);
    CHECK(hidStarted == TRUE);
    CHECK(hidPurged == FALSE);
    CHECK(hidPurgeCalls == 0);

    CHECK(__atomic_load_n(&gMock.SyncFeatureCancelledCalls, __ATOMIC_SEQ_CST) == 1);
    CHECK(__atomic_load_n(&gMock.SyncFeatureSuccessCalls, __ATOMIC_SEQ_CST) == 0);
    CHECK((ctx->PowerEpoch & 1) == 0);
    CHECK(ctx->DeviceConfigured == FALSE);
    CHECK(ctx->ConfigurationInProgress == 0);
    CHECK(ctx->HidTransportRecoveryTimer->Armed == FALSE);
    CHECK(ctx->HidTransportRecoveryTimer->ActiveCallbacks == 0);
    CHECK(ctx->HidTransportRecoveryTimer->StopWaitTrueCalls == 1);
    CHECK(ctx->HidTransportRecoveryTimer->OverlappingStopCalls == 0);
    CHECK(ctx->HidTransportRecoveryTimer->StartDuringStopCalls == 0);

    DestroyTestDevice(dev);
    printf("PASS: TestRecoveryTimerCleanupPurgesBlockedConfigure\n");
}

/* Test 5b: PtpFilterSelfManagedIoSuspend followed by PtpFilterSelfManagedIoCleanup
 * while PtpFilterRecoveryTimerCallback is in flight. Verifies:
 *   - Suspend purges RecoveryIoTarget (waking a blocked 0xF1 request with
 *     STATUS_CANCELLED) without touching HidIoTarget.
 *   - Subsequent Cleanup while a callback is still active purges RecoveryIoTarget
 *     again and completes WdfTimerStop(HidTransportRecoveryTimer, TRUE) cleanly
 *     without deadlock or overlapping stop calls. */
static VOID TestRecoveryTimerSuspendThenCleanupPurgesAndDrains(VOID)
{
    ResetMockState();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(ctx->RecoveryIoTarget != NULL);

    /* Part 1: Callback blocked in WdfRequestSend when SelfManagedIoSuspend runs. */
    __atomic_store_n(&gMock.BlockSyncSetFeatureOnTarget, ctx->RecoveryIoTarget, __ATOMIC_RELEASE);

    pthread_t recoveryThread;
    CHECK(pthread_create(&recoveryThread, NULL, RunTimerCallbackThread, ctx->HidTransportRecoveryTimer) == 0);
    WaitUntilSyncSetFeatureBlocked(ctx->RecoveryIoTarget);

    /* Pause the callback right after WdfRequestSend wakes with STATUS_CANCELLED so it
     * stays active across Suspend until Cleanup begins waiting in WdfTimerStop(..., TRUE). */
    PauseGateArm(&gMock.SyncSendReturnPause);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    PauseGateWaitUntilPaused(&gMock.SyncSendReturnPause);

    BOOLEAN started = FALSE, purged = FALSE;
    LONG purgeCallsAfterSuspend = 0;
    ReadTargetState(ctx->RecoveryIoTarget, &started, &purged, &purgeCallsAfterSuspend, NULL);
    CHECK(started == FALSE);
    CHECK(purged == TRUE);
    CHECK(purgeCallsAfterSuspend == 1);
    CHECK((ctx->PowerEpoch & 1) == 0);
    CHECK(__atomic_load_n(&gMock.SyncFeatureCancelledCalls, __ATOMIC_SEQ_CST) == 1);

    /* Part 2: Run SelfManagedIoCleanup while recoveryThread is still active. Even though
     * PowerEpoch is already even, Cleanup must purge RecoveryIoTarget and block in
     * WdfTimerStop(HidTransportRecoveryTimer, TRUE) until recoveryThread exits. */
    pthread_t cleanupThread;
    CHECK(pthread_create(&cleanupThread, NULL, CleanupThread, dev) == 0);
    WaitUntilTimerWaiterBlocked(ctx->HidTransportRecoveryTimer);
    CHECK(ctx->HidTransportRecoveryTimer->StopWaitTrueCalls == 1);

    LONG purgeCallsDuringCleanup = 0;
    ReadTargetState(ctx->RecoveryIoTarget, &started, &purged, &purgeCallsDuringCleanup, NULL);
    CHECK(started == FALSE && purged == TRUE);
    CHECK(purgeCallsDuringCleanup == purgeCallsAfterSuspend + 1);

    /* Release recoveryThread and confirm both threads exit cleanly. */
    PauseGateRelease(&gMock.SyncSendReturnPause);
    CHECK(pthread_join(recoveryThread, NULL) == 0);
    CHECK(pthread_join(cleanupThread, NULL) == 0);

    /* Shared HidIoTarget must remain untouched. */
    BOOLEAN hidStarted = FALSE, hidPurged = FALSE;
    LONG hidPurgeCalls = 0;
    ReadTargetState(ctx->HidIoTarget, &hidStarted, &hidPurged, &hidPurgeCalls, NULL);
    CHECK(hidStarted == TRUE && hidPurged == FALSE && hidPurgeCalls == 0);

    CHECK(ctx->HidTransportRecoveryTimer->Armed == FALSE);
    CHECK(ctx->HidTransportRecoveryTimer->ActiveCallbacks == 0);
    CHECK(ctx->ConfigurationInProgress == 0);
    CHECK(ctx->HidTransportRecoveryTimer->OverlappingStopCalls == 0);
    CHECK(ctx->HidTransportRecoveryTimer->StartDuringStopCalls == 0);

    DestroyTestDevice(dev);
    printf("PASS: TestRecoveryTimerSuspendThenCleanupPurgesAndDrains\n");
}

/* Test 5c: After suspend purges RecoveryIoTarget, PtpFilterSelfManagedIoRestart
 * restarts RecoveryIoTarget and a recovery callback in the new PowerEpoch succeeds
 * in sending 0xF1 on RecoveryIoTarget. Also verifies boundary case where initial
 * RecoveryIoTarget open fails: PtpFilterConfigureMultiTouch returns
 * STATUS_DEVICE_NOT_CONNECTED without crashing, and restart lazily initializes it. */
static VOID TestRecoveryTargetRestartResumesMultiTouchConfig(VOID)
{
    ResetMockState();
    WDFDEVICE dev = CreateTestDevice();
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(ctx->RecoveryIoTarget != NULL);

    /* Suspend purges RecoveryIoTarget. */
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    BOOLEAN started = FALSE, purged = FALSE;
    LONG purgeCalls = 0, startCalls = 0;
    ReadTargetState(ctx->RecoveryIoTarget, &started, &purged, &purgeCalls, &startCalls);
    CHECK(started == FALSE && purged == TRUE && purgeCalls == 1);

    /* Sending while suspended is rejected by the purged target. */
    CHECK(PtpFilterConfigureMultiTouch(dev) == STATUS_CANCELLED);

    /* Restart brings RecoveryIoTarget back online and activates a new odd PowerEpoch. */
    LONG epochBeforeRestart = ctx->PowerEpoch;
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    CHECK((ctx->PowerEpoch & 1) != 0);
    CHECK(ctx->PowerEpoch == epochBeforeRestart + 1);
    ReadTargetState(ctx->RecoveryIoTarget, &started, &purged, &purgeCalls, &startCalls);
    CHECK(started == TRUE && purged == FALSE && startCalls == 1);

    /* Recovery callback in the new PowerEpoch sends 0xF1 on RecoveryIoTarget and succeeds. */
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(__atomic_load_n(&gMock.SyncFeatureSuccessCalls, __ATOMIC_SEQ_CST) == 1);
    CHECK(__atomic_load_n(&gMock.LastSyncFeatureTarget, __ATOMIC_ACQUIRE) == ctx->RecoveryIoTarget);
    CHECK(__atomic_load_n(&gMock.LastSyncFeatureReportId, __ATOMIC_ACQUIRE) == 0xF1);
    CHECK(ctx->DeviceConfigured == TRUE);
    CHECK(ctx->ConfigurationInProgress == 0);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestDevice(dev);

    /* Boundary case: WdfIoTargetOpen fails during SelfManagedIoInit -> init still
     * succeeds, PtpFilterConfigureMultiTouch returns STATUS_DEVICE_NOT_CONNECTED,
     * and SelfManagedIoRestart lazily initializes RecoveryIoTarget once open succeeds. */
    ResetMockState();
    dev = CreateTestDevice();
    ctx = PtpFilterGetContext(dev);

    __atomic_store_n(&gMock.FailTargetOpen, TRUE, __ATOMIC_RELEASE);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(ctx->RecoveryIoTarget == NULL);
    CHECK(PtpFilterConfigureMultiTouch(dev) == STATUS_DEVICE_NOT_CONNECTED);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    __atomic_store_n(&gMock.FailTargetOpen, FALSE, __ATOMIC_RELEASE);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    CHECK(ctx->RecoveryIoTarget != NULL);
    CHECK(NT_SUCCESS(PtpFilterConfigureMultiTouch(dev)));
    CHECK(__atomic_load_n(&gMock.SyncFeatureSuccessCalls, __ATOMIC_SEQ_CST) == 1);
    CHECK(__atomic_load_n(&gMock.LastSyncFeatureTarget, __ATOMIC_ACQUIRE) == ctx->RecoveryIoTarget);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestDevice(dev);
    printf("PASS: TestRecoveryTargetRestartResumesMultiTouchConfig\n");
}

int main(void)
{
    TestBatteryCleanupDrainsMidTick();
    TestBatterySuspendThenCleanupDrainsAndPreventsRearm();
    TestThreeFingerDragTimerSuspendAndCleanup();
    TestD0ExitStillFlushesPendingThreeFingerDragRelease();
    TestThreeFingerDragNoOverlappingStopsDuringSyncDrain();
    TestConcurrentTimerAndPowerTransitionStress();
    TestRecoveryTimerCleanupPurgesBlockedConfigure();
    TestRecoveryTimerSuspendThenCleanupPurgesAndDrains();
    TestRecoveryTargetRestartResumesMultiTouchConfig();
    printf("PASSED: %ld checks across all timer teardown and power-transition scenarios.\n",
           (long)__atomic_load_n(&gChecksPassed, __ATOMIC_RELAXED));
    return 0;
}
