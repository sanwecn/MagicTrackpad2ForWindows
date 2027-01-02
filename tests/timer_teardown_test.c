// timer_teardown_test.c: Host-side KMDF regression tests verifying synchronous
// teardown and epoch guards for Battery.Timer and ThreeFingerDragTimer in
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

#define _POSIX_C_SOURCE 200809L
#include <Driver.h>
#include <wdf_fake_runtime.h>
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

#define OBJ_DEVICE   WDF_OBJ_DEVICE
#define OBJ_DRIVER   WDF_OBJ_DRIVER
#define OBJ_REQUEST  WDF_OBJ_REQUEST
#define OBJ_MEMORY   WDF_OBJ_MEMORY
#define OBJ_QUEUE    WDF_OBJ_QUEUE
#define OBJ_TARGET   WDF_OBJ_IOTARGET
#define OBJ_TIMER    WDF_OBJ_TIMER
#define OBJ_WORKITEM WDF_OBJ_WORKITEM
#define OBJ_LOOKASIDE WDF_OBJ_LOOKASIDE
#define OBJ_SPINLOCK WDF_OBJ_SPINLOCK
#define OBJ_WAITLOCK WDF_OBJ_WAITLOCK
typedef WDF_FAKE_OBJ_TYPE MOCK_OBJ_TYPE;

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
        initialized = TRUE;
    }
}

static VOID InstallTimerHooks(VOID);

static VOID ResetMockState(VOID)
{
    InitMockOnce();
    InstallTimerHooks();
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
}

static MOCK_OBJECT *AllocObj(MOCK_OBJ_TYPE type, MOCK_OBJECT *parent, SIZE_T ctxSize)
{
    MOCK_OBJECT *o = WdfFakeAllocObject(type, parent);
    CHECK(o != NULL);
    if (ctxSize > 0) {
        o->Context = calloc(1, ctxSize);
        o->ContextSize = ctxSize;
        o->OwnsContext = TRUE;
        CHECK(o->Context != NULL);
    }
    return o;
}

static VOID FreeTimerObj(WDFTIMER timer)
{
    WdfFakeFreeObject(timer);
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
        WdfFakeFreeObject(o);
    }
}

/* Test-specific hooks over shared wdf_fake_runtime.c */
static PVOID HookGetContext(WDFOBJECT obj)
{
    CHECK(obj != NULL);
    return obj->Context;
}

static VOID HookObjectReference(WDFOBJECT obj) { MockAddRef(obj); }
static VOID HookObjectDereference(WDFOBJECT obj) { MockRelease(obj); }

static VOID HookObjectDelete(WDFOBJECT obj)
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

static NTSTATUS HookRequestCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFIOTARGET target, WDFREQUEST *req)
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

static NTSTATUS HookRequestReuse(WDFREQUEST req, PWDF_REQUEST_REUSE_PARAMS params)
{
    CHECK(req != NULL && !req->Deleted);
    req->Status = params->Status;
    req->Information = 0;
    return STATUS_SUCCESS;
}

static BOOLEAN HookRequestSend(WDFREQUEST req, WDFIOTARGET target, PWDF_REQUEST_SEND_OPTIONS opts)
{
    if (opts && (opts->Flags & WDF_REQUEST_SEND_OPTION_SYNCHRONOUS)) {
        req->Status = STATUS_SUCCESS;
        return TRUE;
    }
    if (target == NULL || !__atomic_load_n(&target->TargetStarted, __ATOMIC_ACQUIRE)) {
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

static SIZE_T HookRequestGetInformation(WDFREQUEST req)
{
    PauseGateHit(&gMock.InputCompletionPause);
    return req->Information;
}

static VOID HookRequestComplete(WDFREQUEST req, NTSTATUS status)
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

static NTSTATUS HookRequestForwardToIoQueue(WDFREQUEST req, WDFQUEUE queue)
{
    UNREFERENCED_PARAMETER(req);
    UNREFERENCED_PARAMETER(queue);
    InterlockedIncrement(&gMock.QueuedUpstreamReads);
    return STATUS_SUCCESS;
}

static NTSTATUS HookRequestRequeue(WDFREQUEST req)
{
    UNREFERENCED_PARAMETER(req);
    InterlockedIncrement(&gMock.RequeuedReadCalls);
    InterlockedIncrement(&gMock.QueuedUpstreamReads);
    return STATUS_SUCCESS;
}

static NTSTATUS HookMemoryCopyFromBuffer(WDFMEMORY mem, SIZE_T offset, PVOID buf, SIZE_T numBytes)
{
    CHECK(mem != NULL && mem->Buffer != NULL && offset + numBytes <= mem->BufferSize);
    memcpy(mem->Buffer + offset, buf, numBytes);
    return STATUS_SUCCESS;
}

static BOOLEAN HookTimerStart(WDFTIMER timer, LONGLONG dueTime)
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

static BOOLEAN HookTimerStop(WDFTIMER timer, BOOLEAN wait)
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

static VOID HookSpinLockAcquire(WDFSPINLOCK lock)
{
    CHECK(lock != NULL);
    if (lock == gMock.PauseBeforeAcquireLock) {
        PauseGateHit(&gMock.SpinLockPause);
    }
    CHECK(pthread_mutex_lock(&lock->Lock) == 0);
    tHeldSpinLocks++;
}

static VOID HookSpinLockRelease(WDFSPINLOCK lock)
{
    CHECK(lock != NULL);
    CHECK(tHeldSpinLocks > 0);
    tHeldSpinLocks--;
    CHECK(pthread_mutex_unlock(&lock->Lock) == 0);
}

static NTSTATUS HookWaitLockAcquire(WDFWAITLOCK lock, LARGE_INTEGER *timeout)
{
    UNREFERENCED_PARAMETER(timeout);
    CHECK(lock != NULL);
    CHECK(pthread_mutex_lock(&lock->Lock) == 0);
    return STATUS_SUCCESS;
}

static VOID HookWaitLockRelease(WDFWAITLOCK lock)
{
    CHECK(lock != NULL);
    CHECK(pthread_mutex_unlock(&lock->Lock) == 0);
}

static WDFDRIVER HookGetDriver(VOID) { return gMock.ActiveDriver; }
static WDFDRIVER HookDeviceGetDriver(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); return gMock.ActiveDriver; }
static WDFDEVICE HookWorkItemGetParentObject(WDFWORKITEM w) { return w ? w->Parent : gMock.ActiveDevice; }
static WDFDEVICE HookTimerGetParentObject(WDFTIMER t) { return t ? t->Parent : gMock.ActiveDevice; }
static WDFDEVICE HookFileObjectGetDevice(WDFFILEOBJECT f) { UNREFERENCED_PARAMETER(f); return gMock.ActiveDevice; }

static VOID HookIoQueueGetState(WDFQUEUE q, ULONG *qReqs, ULONG *dReqs)
{
    UNREFERENCED_PARAMETER(q);
    LONG n = __atomic_load_n(&gMock.QueuedUpstreamReads, __ATOMIC_SEQ_CST);
    if (qReqs) *qReqs = (ULONG)(n > 0 ? n : 0);
    if (dReqs) *dReqs = 0;
}

static __thread MOCK_OBJECT tUpstreamReq;
static __thread MOCK_OBJECT tUpstreamMem;
static __thread UCHAR tUpstreamBuf[256];

static NTSTATUS HookIoQueueRetrieveNextRequest(WDFQUEUE q, WDFREQUEST *req)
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

static NTSTATUS HookIoTargetSendInternalIoctlSynchronously(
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

static ULONGLONG HookQueryInterruptTime(VOID)
{
    PauseGateHit(&gMock.TfdTimePause);
    return __atomic_load_n(&gMock.InterruptTime, __ATOMIC_SEQ_CST);
}

static NTSTATUS HookDeviceCreate(PWDFDEVICE_INIT *i, PWDF_OBJECT_ATTRIBUTES a, WDFDEVICE *d)
{
    UNREFERENCED_PARAMETER(i);
    UNREFERENCED_PARAMETER(a);
    UNREFERENCED_PARAMETER(d);
    return STATUS_SUCCESS;
}

static PWDFDEVICE_INIT HookControlDeviceInitAllocate(WDFDRIVER d, PCUNICODE_STRING s)
{
    UNREFERENCED_PARAMETER(d);
    UNREFERENCED_PARAMETER(s);
    return (PWDFDEVICE_INIT)0x1;
}

static VOID HookDeviceInitFree(PWDFDEVICE_INIT i) { UNREFERENCED_PARAMETER(i); }
static NTSTATUS HookIoQueueCreate(WDFDEVICE d, PWDF_IO_QUEUE_CONFIG c, PWDF_OBJECT_ATTRIBUTES a, WDFQUEUE *q)
{
    UNREFERENCED_PARAMETER(d); UNREFERENCED_PARAMETER(c); UNREFERENCED_PARAMETER(a); UNREFERENCED_PARAMETER(q);
    return STATUS_SUCCESS;
}
static PIO_WORKITEM HookIoAllocateWorkItem(PDEVICE_OBJECT d) { UNREFERENCED_PARAMETER(d); return NULL; }

static NTSTATUS HookDetourWindowsHIDStack(WDFDEVICE dev)
{
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    ctx->IsHidIoDetourCompleted = TRUE;
    ctx->HidIoTarget = AllocObj(OBJ_TARGET, dev, 0);
    ctx->HidIoTarget->TargetStarted = TRUE;
    return STATUS_SUCCESS;
}

static VOID HookReadSettings(PDRIVER_CONTEXT d)
{
    d->ThreeFingerDrag = TRUE;
    d->ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
}

static VOID InstallTimerHooks(VOID)
{
    WdfFakeRuntimeReset();
    g_wdf_fake.Hooks.MockGetContext = HookGetContext;
    g_wdf_fake.Hooks.WdfObjectReference = HookObjectReference;
    g_wdf_fake.Hooks.WdfObjectDereference = HookObjectDereference;
    g_wdf_fake.Hooks.WdfObjectDelete = HookObjectDelete;
    g_wdf_fake.Hooks.WdfRequestCreate = HookRequestCreate;
    g_wdf_fake.Hooks.WdfRequestReuse = HookRequestReuse;
    g_wdf_fake.Hooks.WdfRequestSend = HookRequestSend;
    g_wdf_fake.Hooks.WdfRequestGetInformation = HookRequestGetInformation;
    g_wdf_fake.Hooks.WdfRequestComplete = HookRequestComplete;
    g_wdf_fake.Hooks.WdfRequestForwardToIoQueue = HookRequestForwardToIoQueue;
    g_wdf_fake.Hooks.WdfRequestRequeue = HookRequestRequeue;
    g_wdf_fake.Hooks.WdfMemoryCopyFromBuffer = HookMemoryCopyFromBuffer;
    g_wdf_fake.Hooks.WdfTimerStart = HookTimerStart;
    g_wdf_fake.Hooks.WdfTimerStop = HookTimerStop;
    g_wdf_fake.Hooks.WdfSpinLockAcquire = HookSpinLockAcquire;
    g_wdf_fake.Hooks.WdfSpinLockRelease = HookSpinLockRelease;
    g_wdf_fake.Hooks.WdfWaitLockAcquire = HookWaitLockAcquire;
    g_wdf_fake.Hooks.WdfWaitLockRelease = HookWaitLockRelease;
    g_wdf_fake.Hooks.WdfGetDriver = HookGetDriver;
    g_wdf_fake.Hooks.WdfDeviceGetDriver = HookDeviceGetDriver;
    g_wdf_fake.Hooks.WdfWorkItemGetParentObject = HookWorkItemGetParentObject;
    g_wdf_fake.Hooks.WdfTimerGetParentObject = HookTimerGetParentObject;
    g_wdf_fake.Hooks.WdfFileObjectGetDevice = HookFileObjectGetDevice;
    g_wdf_fake.Hooks.WdfIoQueueGetState = HookIoQueueGetState;
    g_wdf_fake.Hooks.WdfIoQueueRetrieveNextRequest = HookIoQueueRetrieveNextRequest;
    g_wdf_fake.Hooks.WdfIoTargetSendInternalIoctlSynchronously = HookIoTargetSendInternalIoctlSynchronously;
    g_wdf_fake.Hooks.KeQueryInterruptTime = HookQueryInterruptTime;
    g_wdf_fake.Hooks.WdfDeviceCreate = HookDeviceCreate;
    g_wdf_fake.Hooks.WdfControlDeviceInitAllocate = HookControlDeviceInitAllocate;
    g_wdf_fake.Hooks.WdfDeviceInitFree = HookDeviceInitFree;
    g_wdf_fake.Hooks.WdfIoQueueCreate = HookIoQueueCreate;
    g_wdf_fake.Hooks.IoAllocateWorkItem = HookIoAllocateWorkItem;
    g_wdf_fake.Hooks.PtpFilterDetourWindowsHIDStack = HookDetourWindowsHIDStack;
    g_wdf_fake.Hooks.PtpFilterReadSettings = HookReadSettings;
}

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
    ctx->HidTransportRecoveryTimer = AllocObj(OBJ_TIMER, dev, 0);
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
    WdfFakeFreeObject(ctx->HidIoTarget);
    WdfFakeFreeObject(ctx->HapticIoTarget);
    WdfFakeFreeObject(ctx->Battery.Target);
    FreeTimerObj(ctx->Battery.Timer);
    WdfFakeFreeObject(ctx->Battery.Lock);
    WdfFakeFreeObject(ctx->HidReadQueue);
    WdfFakeFreeObject(ctx->HidReadBufferLookaside);
    FreeTimerObj(ctx->HidTransportRecoveryTimer);
    WdfFakeFreeObject(ctx->HidTransportRecoveryWorkItem);
    WdfFakeFreeObject(ctx->HapticFeedbackWorkItem);
    WdfFakeFreeObject(ctx->RecoveryLock);
    WdfFakeFreeObject(ctx->HapticFeedbackLock);
    WdfFakeFreeObject(ctx->InputStateLock);
    WdfFakeFreeObject(ctx->ThreeFingerDragLock);
    FreeTimerObj(ctx->ThreeFingerDragTimer);
    WdfFakeFreeObject(drvCtx->SettingsLock);
    WdfFakeFreeObject(drvCtx->HapticLock);
    WdfFakeFreeObject(drvCtx->ReloadLock);
    CHECK(dev->RefCount == 1);
    WdfFakeFreeObject(dev);
    WdfFakeFreeObject(gMock.ActiveDriver);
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

int main(void)
{
    TestBatteryCleanupDrainsMidTick();
    TestBatterySuspendThenCleanupDrainsAndPreventsRearm();
    TestThreeFingerDragTimerSuspendAndCleanup();
    TestD0ExitStillFlushesPendingThreeFingerDragRelease();
    TestThreeFingerDragNoOverlappingStopsDuringSyncDrain();
    TestConcurrentTimerAndPowerTransitionStress();
    printf("PASSED: %ld checks across all timer teardown and power-transition scenarios.\n",
           (long)__atomic_load_n(&gChecksPassed, __ATOMIC_RELAXED));
    return 0;
}
