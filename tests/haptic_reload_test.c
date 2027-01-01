// haptic_reload_test.c: Host-side KMDF concurrency, power-transition, removal/reconnect,
// and recovery-race tests for AmtPtpHidFilter settings reload, haptic actuation,
// three-finger drag reset, and read-only battery endpoints.
//
// Compiles AmtPtpHidFilter/Device.c and AmtPtpHidFilter/ControlDevice.c directly
// against tests/wdf_shims/ and verifies:
//   1. Slow settings reload does not block IOCTL_PTPFILTER_GET_BATTERY
//   2. Concurrent settings reloads serialize via ReloadLock (no interleaved writes or torn pairs)
//   3. Simultaneous reload + suspend (PtpFilterSelfManagedIoSuspend) cancels in-flight reload,
//      unpublishes HapticTrackpad (gating actuation too), and never crosses PowerEpoch boundaries
//   4. Simultaneous reload + suspend/disconnect (PtpFilterSelfManagedIoCleanup + context cleanup)
//      with zero UAF and zero cross-epoch writes
//   5. Failed init / failed restart cannot admit reload or actuation I/O while battery reads
//      remain independent (and #46 ThreeFingerDrag disable still resets drag), and subsequent
//      successful restart recovers
//   6. Multi-threaded stress across reloads, actuation, battery, suspend/resume, failed restart,
//      and disconnect/reconnect (ASan/UBSan and TSan clean)
//   7. Deterministic rejected-release harness (PR #3): click completes, suspend purges target,
//      release is rejected on purged target (aborted transaction, not overlap), resume recovers
//   8. Removal/reconnect lifecycle: PtpFilterEvtDeviceContextCleanup delegates to
//      PtpFilterDeleteControlDevice and tears down BOTH ControlDevice and BatteryDevice (#49),
//      then reconnect recreates both endpoints and serves reload, battery, actuate, and TFD reset
//   9. New Apply while recovery is waiting (both succeeding and failing before recovery fires),
//      followed by PtpFilterRecoveryTimerCallback + deferred PtpFilterHapticWorkItemCallback
//      applying the new coherent pair and skipping redundant writes on a subsequent identical Apply
//  10. Stale settings read rejection across all publishers (recovery PtpFilterConfigureMultiTouch
//      and initialization PtpFilterSelfManagedIoInit) racing with a newer RELOAD_SETTINGS IOCTL,
//      plus verification that transport recovery stays independent of slow feature writes

#define _POSIX_C_SOURCE 200809L

#include <Driver.h>
#include <pthread.h>
#include <time.h>
#include <errno.h>

/* Driver callbacks defined in Device.c / ControlDevice.c */
extern VOID PtpFilterEvtDeviceContextCleanup(WDFOBJECT DeviceObject);
extern VOID PtpFilterEvtIoDeviceControl(
    WDFQUEUE Queue,
    WDFREQUEST Request,
    size_t OutputBufferLength,
    size_t InputBufferLength,
    ULONG IoControlCode);
extern VOID PtpFilterEvtIoBatteryDeviceControl(
    WDFQUEUE Queue,
    WDFREQUEST Request,
    size_t OutputBufferLength,
    size_t InputBufferLength,
    ULONG IoControlCode);

static volatile LONG gChecksPassed = 0;

#define CHECK(expr) do { \
    if (!(expr)) { \
        fprintf(stderr, "FAIL: %s:%d: %s\n", __FILE__, __LINE__, #expr); \
        abort(); \
    } \
    __atomic_add_fetch(&gChecksPassed, 1, __ATOMIC_RELAXED); \
} while (0)

static ULONGLONG NowMs(VOID)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (ULONGLONG)ts.tv_sec * 1000ULL + (ULONGLONG)(ts.tv_nsec / 1000000ULL);
}

static VOID SleepMs(ULONG ms)
{
    struct timespec ts;
    ts.tv_sec = (time_t)(ms / 1000UL);
    ts.tv_nsec = (long)((ms % 1000UL) * 1000000UL);
    nanosleep(&ts, NULL);
}

typedef enum _MOCK_OBJ_TYPE {
    OBJ_DEVICE = 1,
    OBJ_DRIVER,
    OBJ_CONTROL_DEVICE,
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
    PVOID Context;
    PUCHAR Buffer;
    SIZE_T BufferSize;
    BOOLEAN OwnsBuffer;
    volatile LONG RefCount;
    BOOLEAN Deleted;
    NTSTATUS Status;
    SIZE_T Information;
    PVOID InputBuf;
    size_t InputLen;
    PVOID OutputBuf;
    size_t OutputLen;
    IRP Irp;
    pthread_mutex_t Lock;
    pthread_cond_t Cond;
    BOOLEAN TargetPurged;
    BOOLEAN TargetActive;
    BOOLEAN IsHapticTarget;
    LONG InFlightOnTarget;
    struct _MOCK_OBJECT *ChildQueue;
} MOCK_OBJECT;

const UNICODE_STRING SDDL_DEVOBJ_SYS_ALL_ADM_ALL = { 0, 0, NULL };

static struct {
    WDFDRIVER ActiveDriver;
    WDFDEVICE ControlDevice;
    WDFQUEUE ControlQueue;
    WDFDEVICE BatteryDevice;
    WDFQUEUE BatteryQueue;

    pthread_mutex_t StateLock;
    pthread_cond_t StateCond;
    pthread_mutex_t RundownLock;
    pthread_cond_t RundownCond;

    /* Simulated registry settings (paired click/release generation + TFD) */
    ULONG RegGen;
    ULONG RegClick;
    ULONG RegRelease;
    BOOLEAN RegThreeFingerDrag;
    ULONG RegThreeFingerDragReleaseDelayMs;

    /* Injection knobs */
    ULONG HapticDelayMs;
    BOOLEAN FailTargetOpen;
    BOOLEAN FailTargetStart;
    BOOLEAN FailNextFeatureSend;
    LONG FailNextFeatureSendCount;
    BOOLEAN PauseAfterClickComplete;
    BOOLEAN ClickPausedWaitingForRelease;
    BOOLEAN AllowReleaseToProceed;
    ULONG PauseSettingsReadGen;
    BOOLEAN SettingsReadPaused;
    BOOLEAN AllowSettingsReadPublish;

    /* Observed I/O & lifecycle telemetry */
    LONG FeatureSendsStarted;
    LONG FeatureSendsCompleted;
    LONG FeatureSendsCancelled;
    LONG ActiveFeatureSends;
    LONG AbortedReloadTransactions;
    LONG ActuateSendsStarted;
    LONG ActuateSendsCompleted;
    LONG CrossEpochWrites;
    LONG InterleavedWrites;
    LONG TornPairs;
    LONG AdmittedWhileRestartFailed;
    LONG ControlDevicesDeleted;
    LONG TfdResetCalls;
    WDFDEVICE LastTfdResetDevice;
    LONG HapticWorkItemEnqueues;
    WDFWORKITEM PendingHapticWorkItem;
    LONG HapticWorkItemFlushCount;
    BOOLEAN HapticRetryTimerActive;
    LONG HapticRetryTimerStartCount;
    LONG HapticRetryTimerStopCount;
    LONG HapticRetryTimerStopWaitCount;
    LONGLONG HapticRetryDueTimes[16];
    LONG HapticRetryDueCount;
    LONG MultiTouchConfigSends;
    LONG StaleSettingsReadsRejected;
    BOOLEAN ExpectNoHapticIo;

    /* Click/release pairing state on the wire */
    BOOLEAN PendingClick;
    ULONG PendingClickGen;
    pthread_t PendingClickOwner;
    WDFIOTARGET PendingClickTarget;
    ULONG LastCompletedClickGen;
    ULONG LastCompletedReleaseGen;
} gMock;

static VOID InitMockOnce(VOID)
{
    static BOOLEAN initialized = FALSE;
    if (!initialized) {
        pthread_mutex_init(&gMock.StateLock, NULL);
        pthread_cond_init(&gMock.StateCond, NULL);
        pthread_mutex_init(&gMock.RundownLock, NULL);
        pthread_cond_init(&gMock.RundownCond, NULL);
        initialized = TRUE;
    }
}

static VOID ResetMockState(VOID)
{
    InitMockOnce();
    pthread_mutex_lock(&gMock.StateLock);
    gMock.RegGen = 1;
    gMock.RegClick = 0x010101;
    gMock.RegRelease = 0x010101;
    gMock.RegThreeFingerDrag = TRUE;
    gMock.RegThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
    gMock.HapticDelayMs = 0;
    gMock.FailTargetOpen = FALSE;
    gMock.FailTargetStart = FALSE;
    gMock.FailNextFeatureSend = FALSE;
    gMock.FailNextFeatureSendCount = 0;
    gMock.PauseAfterClickComplete = FALSE;
    gMock.ClickPausedWaitingForRelease = FALSE;
    gMock.AllowReleaseToProceed = FALSE;
    gMock.PauseSettingsReadGen = 0;
    gMock.SettingsReadPaused = FALSE;
    gMock.AllowSettingsReadPublish = FALSE;
    gMock.FeatureSendsStarted = 0;
    gMock.FeatureSendsCompleted = 0;
    gMock.FeatureSendsCancelled = 0;
    gMock.ActiveFeatureSends = 0;
    gMock.AbortedReloadTransactions = 0;
    gMock.ActuateSendsStarted = 0;
    gMock.ActuateSendsCompleted = 0;
    gMock.CrossEpochWrites = 0;
    gMock.InterleavedWrites = 0;
    gMock.TornPairs = 0;
    gMock.AdmittedWhileRestartFailed = 0;
    gMock.ControlDevicesDeleted = 0;
    gMock.TfdResetCalls = 0;
    gMock.LastTfdResetDevice = NULL;
    gMock.HapticWorkItemEnqueues = 0;
    gMock.PendingHapticWorkItem = NULL;
    gMock.HapticWorkItemFlushCount = 0;
    gMock.HapticRetryTimerActive = FALSE;
    gMock.HapticRetryTimerStartCount = 0;
    gMock.HapticRetryTimerStopCount = 0;
    gMock.HapticRetryTimerStopWaitCount = 0;
    memset(gMock.HapticRetryDueTimes, 0, sizeof(gMock.HapticRetryDueTimes));
    gMock.HapticRetryDueCount = 0;
    gMock.MultiTouchConfigSends = 0;
    gMock.StaleSettingsReadsRejected = 0;
    gMock.ExpectNoHapticIo = FALSE;
    gMock.PendingClick = FALSE;
    gMock.PendingClickGen = 0;
    gMock.PendingClickTarget = NULL;
    gMock.LastCompletedClickGen = 0;
    gMock.LastCompletedReleaseGen = 0;
    pthread_mutex_unlock(&gMock.StateLock);
}

static VOID SetMockRegistryGen(ULONG gen)
{
    ULONG encoded = ((gen & 0xFFUL) << 16) | ((gen & 0xFFUL) << 8) | (gen & 0xFFUL);
    pthread_mutex_lock(&gMock.StateLock);
    gMock.RegGen = gen;
    gMock.RegClick = encoded;
    gMock.RegRelease = encoded;
    pthread_mutex_unlock(&gMock.StateLock);
}

static MOCK_OBJECT *AllocObj(MOCK_OBJ_TYPE type, WDFOBJECT parent, SIZE_T ctxSize)
{
    MOCK_OBJECT *o = (MOCK_OBJECT *)calloc(1, sizeof(MOCK_OBJECT));
    CHECK(o != NULL);
    o->Type = type;
    o->Parent = parent;
    o->RefCount = 1;
    pthread_mutex_init(&o->Lock, NULL);
    pthread_cond_init(&o->Cond, NULL);
    if (ctxSize > 0) {
        o->Context = calloc(1, ctxSize);
        CHECK(o->Context != NULL);
    }
    return o;
}

static VOID FreeObj(MOCK_OBJECT *o)
{
    if (!o) {
        return;
    }
    if (o->Type == OBJ_DEVICE && o->Context != NULL) {
        PDEVICE_CONTEXT ctx = (PDEVICE_CONTEXT)o->Context;
        if (ctx->HapticIoTarget) {
            WdfObjectDelete(ctx->HapticIoTarget);
            ctx->HapticIoTarget = NULL;
        }
        if (ctx->HidIoTarget) {
            WdfObjectDelete(ctx->HidIoTarget);
            ctx->HidIoTarget = NULL;
        }
        for (ULONG i = 0; i < HID_READ_REQUEST_POOL_SIZE; i++) {
            if (ctx->HidReadRequestPool[i].Memory) {
                WdfObjectDelete(ctx->HidReadRequestPool[i].Memory);
            }
            if (ctx->HidReadRequestPool[i].Request) {
                WdfObjectDelete(ctx->HidReadRequestPool[i].Request);
            }
        }
        if (ctx->RecoveryLock) {
            WdfObjectDelete(ctx->RecoveryLock);
        }
        if (ctx->HapticFeedbackLock) {
            WdfObjectDelete(ctx->HapticFeedbackLock);
        }
        if (ctx->InputStateLock) {
            WdfObjectDelete(ctx->InputStateLock);
        }
        if (ctx->ThreeFingerDragLock) {
            WdfObjectDelete(ctx->ThreeFingerDragLock);
        }
        if (ctx->ThreeFingerDragTimer) {
            WdfObjectDelete(ctx->ThreeFingerDragTimer);
        }
        if (ctx->HidReadQueue) {
            WdfObjectDelete(ctx->HidReadQueue);
        }
        if (ctx->HidReadBufferLookaside) {
            WdfObjectDelete(ctx->HidReadBufferLookaside);
        }
        if (ctx->HidTransportRecoveryTimer) {
            WdfObjectDelete(ctx->HidTransportRecoveryTimer);
        }
        if (ctx->HidTransportRecoveryWorkItem) {
            WdfObjectDelete(ctx->HidTransportRecoveryWorkItem);
        }
        if (ctx->HapticFeedbackWorkItem) {
            WdfObjectDelete(ctx->HapticFeedbackWorkItem);
        }
        if (ctx->HapticFeedbackRetryTimer) {
            WdfObjectDelete(ctx->HapticFeedbackRetryTimer);
        }
    }
    if (o->Type == OBJ_CONTROL_DEVICE) {
        pthread_mutex_lock(&gMock.StateLock);
        gMock.ControlDevicesDeleted++;
        pthread_mutex_unlock(&gMock.StateLock);
    }
    if (o->Type == OBJ_REQUEST && o->InputBuf != NULL) {
        WdfObjectDelete((WDFOBJECT)o->InputBuf);
        o->InputBuf = NULL;
    }
    if (o->ChildQueue) {
        WdfObjectDelete(o->ChildQueue);
        o->ChildQueue = NULL;
    }
    if (o->OwnsBuffer) {
        free(o->Buffer);
    }
    free(o->Context);
    pthread_cond_destroy(&o->Cond);
    pthread_mutex_destroy(&o->Lock);
    free(o);
}

PVOID MockGetContext(WDFOBJECT obj)
{
    CHECK(obj != NULL);
    return obj->Context;
}

VOID WdfObjectReference(WDFOBJECT obj)
{
    CHECK(obj != NULL);
    CHECK(InterlockedIncrement(&obj->RefCount) > 1);
}

VOID WdfObjectDereference(WDFOBJECT obj)
{
    CHECK(obj != NULL);
    if (InterlockedDecrement(&obj->RefCount) == 0) {
        FreeObj(obj);
    }
}

VOID WdfObjectDelete(WDFOBJECT obj)
{
    CHECK(obj != NULL);
    CHECK(!obj->Deleted);
    obj->Deleted = TRUE;
    WdfObjectDereference(obj);
}

NTSTATUS WdfSpinLockCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFSPINLOCK *lock)
{
    *lock = AllocObj(OBJ_SPINLOCK, attrs ? attrs->ParentObject : NULL, 0);
    return STATUS_SUCCESS;
}

VOID WdfSpinLockAcquire(WDFSPINLOCK lock)
{
    CHECK(lock != NULL);
    CHECK(pthread_mutex_lock(&lock->Lock) == 0);
}

VOID WdfSpinLockRelease(WDFSPINLOCK lock)
{
    CHECK(lock != NULL);
    CHECK(pthread_mutex_unlock(&lock->Lock) == 0);
}

NTSTATUS WdfWaitLockCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFWAITLOCK *lock)
{
    *lock = AllocObj(OBJ_WAITLOCK, attrs ? attrs->ParentObject : NULL, 0);
    return STATUS_SUCCESS;
}

NTSTATUS WdfWaitLockAcquire(WDFWAITLOCK lock, LARGE_INTEGER *timeout)
{
    UNREFERENCED_PARAMETER(timeout);
    CHECK(lock != NULL);
    CHECK(pthread_mutex_lock(&lock->Lock) == 0);
    return STATUS_SUCCESS;
}

VOID WdfWaitLockRelease(WDFWAITLOCK lock)
{
    CHECK(lock != NULL);
    CHECK(pthread_mutex_unlock(&lock->Lock) == 0);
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

NTSTATUS WdfIoTargetCreate(WDFDEVICE dev, PWDF_OBJECT_ATTRIBUTES attrs, WDFIOTARGET *target)
{
    UNREFERENCED_PARAMETER(attrs);
    MOCK_OBJECT *t = AllocObj(OBJ_TARGET, dev, 0);
    t->IsHapticTarget = TRUE;
    t->TargetActive = FALSE;
    t->TargetPurged = FALSE;
    *target = t;
    return STATUS_SUCCESS;
}

NTSTATUS WdfIoTargetOpen(WDFIOTARGET target, PWDF_IO_TARGET_OPEN_PARAMS params)
{
    UNREFERENCED_PARAMETER(params);
    CHECK(target != NULL);
    pthread_mutex_lock(&gMock.StateLock);
    BOOLEAN fail = gMock.FailTargetOpen;
    pthread_mutex_unlock(&gMock.StateLock);
    if (fail) {
        return STATUS_UNSUCCESSFUL;
    }
    pthread_mutex_lock(&target->Lock);
    target->TargetActive = TRUE;
    target->TargetPurged = FALSE;
    pthread_mutex_unlock(&target->Lock);
    return STATUS_SUCCESS;
}

NTSTATUS WdfIoTargetStart(WDFIOTARGET target)
{
    CHECK(target != NULL);
    pthread_mutex_lock(&gMock.StateLock);
    BOOLEAN fail = gMock.FailTargetStart;
    pthread_mutex_unlock(&gMock.StateLock);
    if (fail) {
        return STATUS_UNSUCCESSFUL;
    }
    pthread_mutex_lock(&target->Lock);
    target->TargetPurged = FALSE;
    target->TargetActive = TRUE;
    pthread_mutex_unlock(&target->Lock);
    return STATUS_SUCCESS;
}

VOID WdfIoTargetPurge(WDFIOTARGET target, WDF_IO_TARGET_PURGE_IO_ACTION action)
{
    UNREFERENCED_PARAMETER(action);
    CHECK(target != NULL);
    pthread_mutex_lock(&target->Lock);
    target->TargetPurged = TRUE;
    target->TargetActive = FALSE;
    pthread_cond_broadcast(&target->Cond);
    pthread_mutex_unlock(&target->Lock);
}

PDEVICE_OBJECT WdfIoTargetWdmGetTargetDeviceObject(WDFIOTARGET target)
{
    UNREFERENCED_PARAMETER(target);
    static DEVICE_OBJECT dummy = { 0 };
    return &dummy;
}

NTSTATUS WdfRequestCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFIOTARGET target, WDFREQUEST *req)
{
    UNREFERENCED_PARAMETER(target);
    SIZE_T ctxSize = (attrs && attrs->ContextSizeOverride) ? attrs->ContextSizeOverride : 0;
    *req = AllocObj(OBJ_REQUEST, attrs ? attrs->ParentObject : NULL, ctxSize);
    return STATUS_SUCCESS;
}

NTSTATUS WdfRequestReuse(WDFREQUEST req, PWDF_REQUEST_REUSE_PARAMS params)
{
    UNREFERENCED_PARAMETER(req);
    UNREFERENCED_PARAMETER(params);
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
    UNREFERENCED_PARAMETER(poolType);
    UNREFERENCED_PARAMETER(poolTag);
    MOCK_OBJECT *m = AllocObj(OBJ_MEMORY, attrs ? attrs->ParentObject : NULL, 0);
    m->Buffer = (PUCHAR)calloc(1, size);
    CHECK(m->Buffer != NULL);
    m->BufferSize = size;
    m->OwnsBuffer = TRUE;
    *mem = m;
    if (buf) {
        *buf = m->Buffer;
    }
    return STATUS_SUCCESS;
}

NTSTATUS WdfMemoryCreatePreallocated(
    PWDF_OBJECT_ATTRIBUTES attrs,
    PVOID buf,
    SIZE_T size,
    WDFMEMORY *mem)
{
    MOCK_OBJECT *m = AllocObj(OBJ_MEMORY, attrs ? attrs->ParentObject : NULL, 0);
    m->Buffer = (PUCHAR)buf;
    m->BufferSize = size;
    m->OwnsBuffer = FALSE;
    *mem = m;
    return STATUS_SUCCESS;
}

NTSTATUS WdfMemoryCreateFromLookaside(WDFLOOKASIDE lookaside, WDFMEMORY *mem)
{
    UNREFERENCED_PARAMETER(lookaside);
    return WdfMemoryCreate(NULL, NonPagedPoolNx, 0, REPORT_BUFFER_SIZE, mem, NULL);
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
    UNREFERENCED_PARAMETER(inOff);
    UNREFERENCED_PARAMETER(outBuf);
    UNREFERENCED_PARAMETER(outOff);
    req->InputBuf = inBuf;
    return STATUS_SUCCESS;
}

VOID WdfRequestSetCompletionRoutine(
    WDFREQUEST req,
    PFN_WDF_REQUEST_COMPLETION_ROUTINE cb,
    WDFCONTEXT ctx)
{
    UNREFERENCED_PARAMETER(req);
    UNREFERENCED_PARAMETER(cb);
    UNREFERENCED_PARAMETER(ctx);
}

BOOLEAN WdfRequestSend(WDFREQUEST req, WDFIOTARGET target, PWDF_REQUEST_SEND_OPTIONS opts)
{
    UNREFERENCED_PARAMETER(opts);
    CHECK(req != NULL && target != NULL);

    WDFDEVICE dev = target->Parent;
    CHECK(dev != NULL && dev->Type == OBJ_DEVICE);
    PDEVICE_CONTEXT devCtx = PtpFilterGetContext(dev);

    PHID_XFER_PACKET pkt = (PHID_XFER_PACKET)req->Irp.UserBuffer;
    BOOLEAN isClick = FALSE;
    BOOLEAN isRelease = FALSE;
    BOOLEAN isActuate = FALSE;
    BOOLEAN isMultiTouch = FALSE;
    ULONG gen = 0;

    if (pkt != NULL && pkt->reportBuffer != NULL) {
        if (pkt->reportId == 0xF1 && pkt->reportBufferLen >= 3) {
            isMultiTouch = TRUE;
        } else if (pkt->reportId == 0xF2 && pkt->reportBufferLen >= 12) {
            UCHAR subcmd = pkt->reportBuffer[1];
            if (subcmd == 0x22) {
                isClick = TRUE;
                gen = pkt->reportBuffer[3];
            } else if (subcmd == 0x23) {
                isRelease = TRUE;
                gen = pkt->reportBuffer[3];
            } else if (subcmd == 0x53) {
                isActuate = TRUE;
            }
        }
    }

    if (isMultiTouch) {
        pthread_mutex_lock(&gMock.StateLock);
        gMock.MultiTouchConfigSends++;
        pthread_mutex_unlock(&gMock.StateLock);
        req->Status = STATUS_SUCCESS;
        return TRUE;
    }

    pthread_mutex_lock(&target->Lock);
    if (target->TargetPurged || !target->TargetActive) {
        pthread_mutex_unlock(&target->Lock);
        req->Status = STATUS_CANCELLED;
        if (isClick || isRelease) {
            pthread_mutex_lock(&gMock.StateLock);
            gMock.FeatureSendsCancelled++;
            if (isClick) {
                if (gMock.ActiveFeatureSends > 0 || gMock.PendingClick) {
                    gMock.InterleavedWrites++;
                }
            } else if (isRelease) {
                if (gMock.ActiveFeatureSends > 0) {
                    gMock.InterleavedWrites++;
                }
                if (gMock.PendingClick &&
                    gMock.PendingClickGen == gen &&
                    gMock.PendingClickTarget == target &&
                    pthread_equal(gMock.PendingClickOwner, pthread_self())) {
                    /* Click completed before purge and release was rejected by purge:
                     * this is an aborted transaction, not concurrent overlap. */
                    gMock.PendingClick = FALSE;
                    gMock.PendingClickGen = 0;
                    gMock.PendingClickTarget = NULL;
                    gMock.AbortedReloadTransactions++;
                } else {
                    gMock.TornPairs++;
                }
            }
            pthread_cond_broadcast(&gMock.StateCond);
            pthread_mutex_unlock(&gMock.StateLock);
        }
        return FALSE;
    }
    target->InFlightOnTarget++;
    pthread_mutex_unlock(&target->Lock);

    LONG startEpoch = __atomic_load_n(&devCtx->PowerEpoch, __ATOMIC_SEQ_CST);

    pthread_mutex_lock(&gMock.StateLock);
    if (gMock.ExpectNoHapticIo && (isClick || isRelease || isActuate)) {
        gMock.AdmittedWhileRestartFailed++;
    }
    BOOLEAN injectTimeout = FALSE;
    if ((isClick || isRelease) && gMock.FailNextFeatureSend) {
        gMock.FailNextFeatureSend = FALSE;
        injectTimeout = TRUE;
    } else if ((isClick || isRelease) && gMock.FailNextFeatureSendCount > 0) {
        gMock.FailNextFeatureSendCount--;
        injectTimeout = TRUE;
    }
    ULONG delayMs = target->IsHapticTarget ? gMock.HapticDelayMs : 0;
    if (isClick || isRelease) {
        gMock.FeatureSendsStarted++;
        if (isClick) {
            if (gMock.ActiveFeatureSends > 0 || gMock.PendingClick) {
                gMock.InterleavedWrites++;
            }
            gMock.ActiveFeatureSends++;
            if (!injectTimeout) {
                gMock.PendingClick = TRUE;
                gMock.PendingClickGen = gen;
                gMock.PendingClickOwner = pthread_self();
                gMock.PendingClickTarget = target;
            }
        } else if (isRelease) {
            if (gMock.ActiveFeatureSends > 0) {
                gMock.InterleavedWrites++;
            }
            gMock.ActiveFeatureSends++;
            if (!gMock.PendingClick ||
                gMock.PendingClickGen != gen ||
                gMock.PendingClickTarget != target ||
                !pthread_equal(gMock.PendingClickOwner, pthread_self())) {
                gMock.TornPairs++;
            }
            gMock.PendingClick = FALSE;
            gMock.PendingClickGen = 0;
            gMock.PendingClickTarget = NULL;
        }
        pthread_cond_broadcast(&gMock.StateCond);
    } else if (isActuate) {
        gMock.ActuateSendsStarted++;
        pthread_cond_broadcast(&gMock.StateCond);
    }
    pthread_mutex_unlock(&gMock.StateLock);

    if (injectTimeout) {
        pthread_mutex_lock(&target->Lock);
        target->InFlightOnTarget--;
        pthread_mutex_unlock(&target->Lock);

        pthread_mutex_lock(&gMock.StateLock);
        gMock.ActiveFeatureSends--;
        pthread_cond_broadcast(&gMock.StateCond);
        pthread_mutex_unlock(&gMock.StateLock);

        req->Status = STATUS_IO_TIMEOUT;
        return FALSE;
    }

    BOOLEAN cancelled = FALSE;
    if (delayMs > 0) {
        struct timespec deadline;
        clock_gettime(CLOCK_REALTIME, &deadline);
        deadline.tv_sec += (time_t)(delayMs / 1000UL);
        deadline.tv_nsec += (long)((delayMs % 1000UL) * 1000000UL);
        if (deadline.tv_nsec >= 1000000000L) {
            deadline.tv_sec += 1;
            deadline.tv_nsec -= 1000000000L;
        }

        pthread_mutex_lock(&target->Lock);
        while (!target->TargetPurged) {
            int rc = pthread_cond_timedwait(&target->Cond, &target->Lock, &deadline);
            if (rc == ETIMEDOUT) {
                break;
            }
        }
        cancelled = target->TargetPurged;
        pthread_mutex_unlock(&target->Lock);
    }

    LONG endEpoch = __atomic_load_n(&devCtx->PowerEpoch, __ATOMIC_SEQ_CST);

    pthread_mutex_lock(&target->Lock);
    target->InFlightOnTarget--;
    pthread_mutex_unlock(&target->Lock);

    pthread_mutex_lock(&gMock.StateLock);
    if (isClick || isRelease || isActuate) {
        if ((startEpoch & 1) == 0 || (endEpoch & 1) == 0 || startEpoch != endEpoch) {
            gMock.CrossEpochWrites++;
        }
    }
    if (isClick || isRelease) {
        gMock.ActiveFeatureSends--;
    }
    if (cancelled) {
        if (isClick) {
            if (gMock.PendingClick &&
                gMock.PendingClickGen == gen &&
                gMock.PendingClickTarget == target &&
                pthread_equal(gMock.PendingClickOwner, pthread_self())) {
                gMock.PendingClick = FALSE;
                gMock.PendingClickGen = 0;
                gMock.PendingClickTarget = NULL;
            }
            gMock.AbortedReloadTransactions++;
        } else if (isRelease) {
            gMock.AbortedReloadTransactions++;
        }
        if (isClick || isRelease) {
            gMock.FeatureSendsCancelled++;
        }
        req->Status = STATUS_CANCELLED;
    } else {
        if (isClick) {
            gMock.LastCompletedClickGen = gen;
            gMock.FeatureSendsCompleted++;
        } else if (isRelease) {
            gMock.LastCompletedReleaseGen = gen;
            gMock.FeatureSendsCompleted++;
        } else if (isActuate) {
            gMock.ActuateSendsCompleted++;
        }
        req->Status = STATUS_SUCCESS;
    }
    pthread_cond_broadcast(&gMock.StateCond);
    if (!cancelled && isClick && gMock.PauseAfterClickComplete) {
        gMock.ClickPausedWaitingForRelease = TRUE;
        pthread_cond_broadcast(&gMock.StateCond);
        while (!gMock.AllowReleaseToProceed) {
            pthread_cond_wait(&gMock.StateCond, &gMock.StateLock);
        }
    }
    pthread_mutex_unlock(&gMock.StateLock);

    return cancelled ? FALSE : TRUE;
}

NTSTATUS WdfRequestGetStatus(WDFREQUEST req) { return req->Status; }
SIZE_T WdfRequestGetInformation(WDFREQUEST req) { return req->Information; }
VOID WdfRequestSetInformation(WDFREQUEST req, SIZE_T info) { req->Information = info; }
VOID WdfRequestComplete(WDFREQUEST req, NTSTATUS status) { req->Status = status; }
VOID WdfRequestCompleteWithInformation(WDFREQUEST req, NTSTATUS status, SIZE_T info)
{
    req->Status = status;
    req->Information = info;
}

NTSTATUS WdfRequestRetrieveInputBuffer(WDFREQUEST req, size_t minLen, PVOID *buf, size_t *len)
{
    if (req->InputBuf == NULL || req->InputLen < minLen) {
        return STATUS_INVALID_PARAMETER;
    }
    *buf = req->InputBuf;
    if (len) {
        *len = req->InputLen;
    }
    return STATUS_SUCCESS;
}

NTSTATUS WdfRequestRetrieveOutputBuffer(WDFREQUEST req, size_t minLen, PVOID *buf, size_t *len)
{
    if (req->OutputBuf == NULL || req->OutputLen < minLen) {
        return STATUS_INVALID_PARAMETER;
    }
    *buf = req->OutputBuf;
    if (len) {
        *len = req->OutputLen;
    }
    return STATUS_SUCCESS;
}

NTSTATUS WdfRequestForwardToIoQueue(WDFREQUEST req, WDFQUEUE queue)
{
    UNREFERENCED_PARAMETER(req);
    UNREFERENCED_PARAMETER(queue);
    return STATUS_SUCCESS;
}

NTSTATUS WdfRequestRequeue(WDFREQUEST req)
{
    UNREFERENCED_PARAMETER(req);
    return STATUS_SUCCESS;
}

NTSTATUS WdfRequestRetrieveOutputMemory(WDFREQUEST req, WDFMEMORY *mem)
{
    UNREFERENCED_PARAMETER(req);
    *mem = NULL;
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

BOOLEAN WdfTimerStart(WDFTIMER timer, LONGLONG dueTime)
{
    if (timer != NULL && timer->Parent != NULL && timer->Parent->Type == OBJ_DEVICE) {
        PDEVICE_CONTEXT ctx = PtpFilterGetContext(timer->Parent);
        if (timer == ctx->HapticFeedbackRetryTimer) {
            pthread_mutex_lock(&gMock.StateLock);
            gMock.HapticRetryTimerActive = TRUE;
            gMock.HapticRetryTimerStartCount++;
            if (gMock.HapticRetryDueCount < 16) {
                gMock.HapticRetryDueTimes[gMock.HapticRetryDueCount++] = dueTime;
            }
            pthread_mutex_unlock(&gMock.StateLock);
        }
    }
    return TRUE;
}

BOOLEAN WdfTimerStop(WDFTIMER timer, BOOLEAN wait)
{
    if (timer != NULL && timer->Parent != NULL && timer->Parent->Type == OBJ_DEVICE) {
        PDEVICE_CONTEXT ctx = PtpFilterGetContext(timer->Parent);
        if (timer == ctx->HapticFeedbackRetryTimer) {
            pthread_mutex_lock(&gMock.StateLock);
            gMock.HapticRetryTimerActive = FALSE;
            gMock.HapticRetryTimerStopCount++;
            if (wait) {
                gMock.HapticRetryTimerStopWaitCount++;
            }
            pthread_mutex_unlock(&gMock.StateLock);
        }
    }
    return TRUE;
}

VOID WdfWorkItemEnqueue(WDFWORKITEM workItem)
{
    if (workItem != NULL && workItem->Parent != NULL && workItem->Parent->Type == OBJ_DEVICE) {
        PDEVICE_CONTEXT ctx = PtpFilterGetContext(workItem->Parent);
        if (workItem == ctx->HapticFeedbackWorkItem) {
            pthread_mutex_lock(&gMock.StateLock);
            gMock.HapticWorkItemEnqueues++;
            gMock.PendingHapticWorkItem = workItem;
            pthread_mutex_unlock(&gMock.StateLock);
        }
    }
}

VOID WdfWorkItemFlush(WDFWORKITEM workItem)
{
    if (workItem != NULL && workItem->Parent != NULL && workItem->Parent->Type == OBJ_DEVICE) {
        PDEVICE_CONTEXT ctx = PtpFilterGetContext(workItem->Parent);
        if (workItem == ctx->HapticFeedbackWorkItem) {
            pthread_mutex_lock(&gMock.StateLock);
            gMock.HapticWorkItemFlushCount++;
            pthread_mutex_unlock(&gMock.StateLock);
        }
    }
}
WDFDEVICE WdfWorkItemGetParentObject(WDFWORKITEM workItem) { return workItem ? workItem->Parent : NULL; }
WDFDEVICE WdfTimerGetParentObject(WDFTIMER timer) { return timer ? timer->Parent : NULL; }
WDFDRIVER WdfGetDriver(VOID) { return gMock.ActiveDriver; }
WDFDRIVER WdfDeviceGetDriver(WDFDEVICE dev)
{
    UNREFERENCED_PARAMETER(dev);
    return gMock.ActiveDriver;
}

WDFDEVICE WdfIoQueueGetDevice(WDFQUEUE queue) { return queue ? queue->Parent : NULL; }

NTSTATUS WdfIoQueueCreate(
    WDFDEVICE dev,
    PWDF_IO_QUEUE_CONFIG cfg,
    PWDF_OBJECT_ATTRIBUTES attrs,
    WDFQUEUE *queue)
{
    UNREFERENCED_PARAMETER(cfg);
    UNREFERENCED_PARAMETER(attrs);
    MOCK_OBJECT *q = AllocObj(OBJ_QUEUE, dev, 0);
    if (dev && dev->Type == OBJ_CONTROL_DEVICE && dev->ChildQueue == NULL) {
        dev->ChildQueue = q;
    }
    *queue = q;
    return STATUS_SUCCESS;
}

VOID WdfIoQueueGetState(WDFQUEUE queue, ULONG *queueRequests, ULONG *driverRequests)
{
    UNREFERENCED_PARAMETER(queue);
    if (queueRequests) *queueRequests = 0;
    if (driverRequests) *driverRequests = 0;
}

NTSTATUS WdfIoQueueRetrieveNextRequest(WDFQUEUE queue, WDFREQUEST *req)
{
    UNREFERENCED_PARAMETER(queue);
    UNREFERENCED_PARAMETER(req);
    return STATUS_NO_MORE_ENTRIES;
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

PIRP WdfRequestWdmGetIrp(WDFREQUEST req) { return &req->Irp; }
LARGE_INTEGER KeQueryPerformanceCounter(LARGE_INTEGER *freq)
{
    UNREFERENCED_PARAMETER(freq);
    LARGE_INTEGER li = { .QuadPart = 1000 };
    return li;
}

ULONGLONG KeQueryInterruptTime(VOID)
{
    return NowMs() * 10000ULL;
}

VOID WdfDeviceInitSetPnpPowerEventCallbacks(PWDFDEVICE_INIT init, WDF_PNPPOWER_EVENT_CALLBACKS *cb)
{
    UNREFERENCED_PARAMETER(init);
    UNREFERENCED_PARAMETER(cb);
}

PWDFDEVICE_INIT WdfControlDeviceInitAllocate(WDFDRIVER drv, PCUNICODE_STRING sddl)
{
    UNREFERENCED_PARAMETER(sddl);
    return AllocObj(OBJ_CONTROL_DEVICE, drv, 0);
}

NTSTATUS WdfDeviceInitAssignName(PWDFDEVICE_INIT init, PCUNICODE_STRING name)
{
    UNREFERENCED_PARAMETER(init);
    UNREFERENCED_PARAMETER(name);
    return STATUS_SUCCESS;
}

VOID WdfDeviceInitFree(PWDFDEVICE_INIT init)
{
    if (init) {
        WdfObjectDelete(init);
    }
}

VOID WdfDeviceInitSetFileObjectConfig(
    PWDFDEVICE_INIT init,
    PWDF_FILEOBJECT_CONFIG cfg,
    PWDF_OBJECT_ATTRIBUTES attrs)
{
    UNREFERENCED_PARAMETER(init);
    UNREFERENCED_PARAMETER(cfg);
    UNREFERENCED_PARAMETER(attrs);
}

NTSTATUS WdfDeviceCreate(PWDFDEVICE_INIT *init, PWDF_OBJECT_ATTRIBUTES attrs, WDFDEVICE *dev)
{
    UNREFERENCED_PARAMETER(attrs);
    *dev = *init;
    *init = NULL;
    return STATUS_SUCCESS;
}

NTSTATUS WdfDeviceCreateSymbolicLink(WDFDEVICE dev, PCUNICODE_STRING symLink)
{
    UNREFERENCED_PARAMETER(dev);
    UNREFERENCED_PARAMETER(symLink);
    return STATUS_SUCCESS;
}

VOID WdfControlFinishInitializing(WDFDEVICE dev) { UNREFERENCED_PARAMETER(dev); }
WDFDEVICE WdfFileObjectGetDevice(WDFFILEOBJECT fileObj) { return fileObj ? fileObj->Parent : NULL; }

PDEVICE_OBJECT WdfDeviceWdmGetDeviceObject(WDFDEVICE dev)
{
    UNREFERENCED_PARAMETER(dev);
    static DEVICE_OBJECT dummy = { 0 };
    return &dummy;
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
    *list = AllocObj(OBJ_LOOKASIDE, NULL, 0);
    return STATUS_SUCCESS;
}

NTSTATUS WdfTimerCreate(WDF_TIMER_CONFIG *cfg, PWDF_OBJECT_ATTRIBUTES attrs, WDFTIMER *timer)
{
    UNREFERENCED_PARAMETER(cfg);
    *timer = AllocObj(OBJ_TIMER, attrs ? attrs->ParentObject : NULL, 0);
    return STATUS_SUCCESS;
}

NTSTATUS WdfWorkItemCreate(WDF_WORKITEM_CONFIG *cfg, PWDF_OBJECT_ATTRIBUTES attrs, WDFWORKITEM *wi)
{
    UNREFERENCED_PARAMETER(cfg);
    *wi = AllocObj(OBJ_WORKITEM, attrs ? attrs->ParentObject : NULL, 0);
    return STATUS_SUCCESS;
}

PIO_WORKITEM IoAllocateWorkItem(PDEVICE_OBJECT devObj)
{
    UNREFERENCED_PARAMETER(devObj);
    return NULL;
}

VOID IoQueueWorkItem(PIO_WORKITEM wi, IO_WORKITEM_ROUTINE *routine, WORK_QUEUE_TYPE queueType, PVOID ctx)
{
    UNREFERENCED_PARAMETER(wi);
    UNREFERENCED_PARAMETER(routine);
    UNREFERENCED_PARAMETER(queueType);
    UNREFERENCED_PARAMETER(ctx);
}

VOID IoFreeWorkItem(PIO_WORKITEM wi) { UNREFERENCED_PARAMETER(wi); }

/* Stubs for other AmtPtpHidFilter translation units */
NTSTATUS PtpFilterDetourWindowsHIDStack(WDFDEVICE Device)
{
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(Device);
    ctx->IsHidIoDetourCompleted = TRUE;
    ctx->HidIoTarget = AllocObj(OBJ_TARGET, Device, 0);
    ctx->HidIoTarget->TargetActive = TRUE;
    return STATUS_SUCCESS;
}

NTSTATUS PtpFilterIoQueueInitialize(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); return STATUS_SUCCESS; }
VOID PtpFilterInputReplenishTransportRequests(WDFDEVICE d) { UNREFERENCED_PARAMETER(d); }
VOID PtpFilterWorkItemCallback(WDFWORKITEM w) { UNREFERENCED_PARAMETER(w); }
VOID PtpFilterThreeFingerDragTimerCallback(WDFTIMER t) { UNREFERENCED_PARAMETER(t); }

VOID PtpFilterResetThreeFingerDrag(WDFDEVICE Device)
{
    pthread_mutex_lock(&gMock.StateLock);
    gMock.TfdResetCalls++;
    gMock.LastTfdResetDevice = Device;
    pthread_mutex_unlock(&gMock.StateLock);
}

ULONG PtpFilterReadSettingValue(PWCHAR SettingName, ULONG DefaultValue)
{
    UNREFERENCED_PARAMETER(SettingName);
    return DefaultValue;
}

/* Matches AmtPtpHidFilter/Driver.c: stamps read sequence before querying registry,
 * reads outside HapticLock, and publishes via PtpFilterPublishSettingsSnapshot
 * so stale concurrent reads are rejected without blocking on ReloadLock. */
VOID PtpFilterReadSettings(PDRIVER_CONTEXT DriverContext)
{
    LONG readSequence;
    ULONG readGen;
    PTP_SETTINGS_SNAPSHOT snapshot;

    readSequence = PtpFilterBeginSettingsRead(DriverContext);
    memset(&snapshot, 0, sizeof(snapshot));
    snapshot.StopPressure = 0xffffffff;
    snapshot.StopSize = 0xffffffff;
    snapshot.IgnoreNearFingers = TRUE;

    pthread_mutex_lock(&gMock.StateLock);
    readGen = gMock.RegGen;
    snapshot.FeedbackClick = gMock.RegClick;
    snapshot.FeedbackRelease = gMock.RegRelease;
    snapshot.ThreeFingerDrag = gMock.RegThreeFingerDrag;
    snapshot.ThreeFingerDragReleaseDelayMs = TfdClampReleaseDelay(gMock.RegThreeFingerDragReleaseDelayMs);
    pthread_mutex_unlock(&gMock.StateLock);

    /* Optional deterministic pause right after releasing StateLock and before acquiring HapticLock */
    pthread_mutex_lock(&gMock.StateLock);
    if (gMock.PauseSettingsReadGen != 0 && gMock.PauseSettingsReadGen == readGen) {
        gMock.PauseSettingsReadGen = 0;
        gMock.SettingsReadPaused = TRUE;
        pthread_cond_broadcast(&gMock.StateCond);
        while (!gMock.AllowSettingsReadPublish) {
            pthread_cond_wait(&gMock.StateCond, &gMock.StateLock);
        }
        gMock.SettingsReadPaused = FALSE;
    }
    pthread_mutex_unlock(&gMock.StateLock);

    if (!PtpFilterPublishSettingsSnapshot(DriverContext, readSequence, &snapshot)) {
        pthread_mutex_lock(&gMock.StateLock);
        gMock.StaleSettingsReadsRejected++;
        pthread_mutex_unlock(&gMock.StateLock);
    }
}

VOID PtpBatteryInitialize(WDFDEVICE Device)
{
    UNREFERENCED_PARAMETER(Device);
}

VOID PtpBatteryStart(WDFDEVICE Device)
{
    BATTERY_CONTEXT *battery = &PtpFilterGetContext(Device)->Battery;
    if ((battery->Epoch & 1) == 0) {
        LONG nextEpoch = InterlockedIncrement(&battery->Epoch);
        LONG64 sample = ((LONG64)(ULONG)nextEpoch << 8) | 85LL;
        __atomic_store_n(&battery->Cached, sample, __ATOMIC_SEQ_CST);
    }
}

NTSTATUS PtpBatterySuspend(WDFDEVICE Device)
{
    BATTERY_CONTEXT *battery = &PtpFilterGetContext(Device)->Battery;
    if ((battery->Epoch & 1) != 0) {
        InterlockedIncrement(&battery->Epoch);
    }
    return STATUS_SUCCESS;
}

VOID PtpBatteryCleanup(WDFDEVICE Device)
{
    (void)PtpBatterySuspend(Device);
}

/* Test helpers */
static WDFDRIVER CreateTestDriver(VOID)
{
    InitMockOnce();
    WDFDRIVER drv = AllocObj(OBJ_DRIVER, NULL, sizeof(DRIVER_CONTEXT));
    PDRIVER_CONTEXT dctx = PtpFilterDriverGetContext(drv);
    CHECK(NT_SUCCESS(WdfWaitLockCreate(NULL, &dctx->HapticLock)));
    CHECK(NT_SUCCESS(WdfWaitLockCreate(NULL, &dctx->ReloadLock)));
    CHECK(NT_SUCCESS(WdfSpinLockCreate(NULL, &dctx->SettingsLock)));
    PtpFilterPublishHapticSettings(dctx, PTP_DEFAULT_FEEDBACK_CLICK, PTP_DEFAULT_FEEDBACK_RELEASE);
    dctx->ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
    gMock.ActiveDriver = drv;
    gMock.ControlDevice = AllocObj(OBJ_CONTROL_DEVICE, drv, 0);
    gMock.ControlQueue = AllocObj(OBJ_QUEUE, gMock.ControlDevice, 0);
    gMock.BatteryDevice = AllocObj(OBJ_CONTROL_DEVICE, drv, 0);
    gMock.BatteryQueue = AllocObj(OBJ_QUEUE, gMock.BatteryDevice, 0);
    return drv;
}

static VOID DestroyTestDriver(WDFDRIVER drv)
{
    PDRIVER_CONTEXT dctx = PtpFilterDriverGetContext(drv);
    if (dctx->HapticDevice) {
        WdfObjectDelete(dctx->HapticDevice);
        dctx->HapticDevice = NULL;
    }
    if (dctx->BatteryDevice) {
        WdfObjectDelete(dctx->BatteryDevice);
        dctx->BatteryDevice = NULL;
    }
    if (dctx->ControlDevice) {
        WdfObjectDelete(dctx->ControlDevice);
        dctx->ControlDevice = NULL;
    }
    WdfObjectDelete(gMock.BatteryQueue);
    WdfObjectDelete(gMock.BatteryDevice);
    WdfObjectDelete(gMock.ControlQueue);
    WdfObjectDelete(gMock.ControlDevice);
    WdfObjectDelete(dctx->SettingsLock);
    WdfObjectDelete(dctx->ReloadLock);
    WdfObjectDelete(dctx->HapticLock);
    WdfObjectDelete(drv);
    gMock.ActiveDriver = NULL;
    gMock.BatteryQueue = NULL;
    gMock.BatteryDevice = NULL;
    gMock.ControlQueue = NULL;
    gMock.ControlDevice = NULL;
}

static WDFDEVICE CreateTestTrackpad(WDFDRIVER drv)
{
    WDFDEVICE dev = AllocObj(OBJ_DEVICE, drv, sizeof(DEVICE_CONTEXT));
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    ctx->Device = dev;
    ctx->HapticGeneration = 1;
    ExInitializeRundownProtection(&ctx->HapticRundown);
    CHECK(NT_SUCCESS(WdfSpinLockCreate(NULL, &ctx->RecoveryLock)));
    CHECK(NT_SUCCESS(WdfWaitLockCreate(NULL, &ctx->HapticFeedbackLock)));
    ctx->PrevPtpReportAux1.Id = (UINT32)-1;
    ctx->PrevPtpReportAux2.Id = (UINT32)-1;
    CHECK(NT_SUCCESS(WdfSpinLockCreate(NULL, &ctx->InputStateLock)));
    TfdInit(&ctx->ThreeFingerDragState);
    CHECK(NT_SUCCESS(WdfSpinLockCreate(NULL, &ctx->ThreeFingerDragLock)));
    ctx->ThreeFingerDragTimer = AllocObj(OBJ_TIMER, dev, 0);
    ctx->HidReadQueue = AllocObj(OBJ_QUEUE, dev, 0);
    ctx->HidReadBufferLookaside = AllocObj(OBJ_LOOKASIDE, dev, 0);
    ctx->HidTransportRecoveryTimer = AllocObj(OBJ_TIMER, dev, 0);
    ctx->HidTransportRecoveryWorkItem = AllocObj(OBJ_WORKITEM, dev, 0);
    ctx->HapticFeedbackWorkItem = AllocObj(OBJ_WORKITEM, dev, 0);
    ctx->HapticFeedbackRetryTimer = AllocObj(OBJ_TIMER, dev, 0);
    PtpFilterHapticTrackpadAdded(drv);
    return dev;
}

static VOID DestroyTestTrackpad(WDFDEVICE dev)
{
    PtpFilterEvtDeviceContextCleanup(dev);
    WdfObjectDereference(dev);
}

static NTSTATUS SendControlIoctlOnQueue(WDFQUEUE queue, ULONG ioctl, PVOID inBuf, size_t inLen, PVOID outBuf, size_t outLen, SIZE_T *bytesOut)
{
    MOCK_OBJECT req;
    memset(&req, 0, sizeof(req));
    req.Type = OBJ_REQUEST;
    req.InputBuf = inBuf;
    req.InputLen = inLen;
    req.OutputBuf = outBuf;
    req.OutputLen = outLen;
    PtpFilterEvtIoDeviceControl(queue, &req, outLen, inLen, ioctl);
    if (bytesOut) {
        *bytesOut = req.Information;
    }
    return req.Status;
}

static NTSTATUS SendControlIoctl(ULONG ioctl, PVOID inBuf, size_t inLen, PVOID outBuf, size_t outLen, SIZE_T *bytesOut)
{
    return SendControlIoctlOnQueue(gMock.ControlQueue, ioctl, inBuf, inLen, outBuf, outLen, bytesOut);
}

static NTSTATUS SendBatteryIoctlOnQueue(WDFQUEUE queue, ULONG ioctl, PVOID inBuf, size_t inLen, PVOID outBuf, size_t outLen, SIZE_T *bytesOut)
{
    MOCK_OBJECT req;
    memset(&req, 0, sizeof(req));
    req.Type = OBJ_REQUEST;
    req.InputBuf = inBuf;
    req.InputLen = inLen;
    req.OutputBuf = outBuf;
    req.OutputLen = outLen;
    PtpFilterEvtIoBatteryDeviceControl(queue, &req, outLen, inLen, ioctl);
    if (bytesOut) {
        *bytesOut = req.Information;
    }
    return req.Status;
}

static NTSTATUS QueryBattery(ULONG *outPct)
{
    ULONG pct = 0;
    SIZE_T bytes = 0;
    NTSTATUS st = SendControlIoctl(IOCTL_PTPFILTER_GET_BATTERY, NULL, 0, &pct, sizeof(pct), &bytes);
    if (NT_SUCCESS(st)) {
        CHECK(bytes == sizeof(ULONG));
        if (outPct) {
            *outPct = pct;
        }
    }
    return st;
}

static NTSTATUS SendActuate(ULONG feedback)
{
    return SendControlIoctl(IOCTL_PTPFILTER_ACTUATE, &feedback, sizeof(feedback), NULL, 0, NULL);
}

typedef struct _RELOAD_WORKER_ARG {
    ULONG RegGen;
    BOOLEAN SetGenBeforeCall;
    NTSTATUS Status;
    ULONGLONG ElapsedMs;
} RELOAD_WORKER_ARG;

static void *ReloadWorkerFn(void *arg)
{
    RELOAD_WORKER_ARG *a = (RELOAD_WORKER_ARG *)arg;
    if (a->SetGenBeforeCall) {
        SetMockRegistryGen(a->RegGen);
    }
    ULONGLONG t0 = NowMs();
    a->Status = SendControlIoctl(IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0, NULL, 0, NULL);
    a->ElapsedMs = NowMs() - t0;
    return NULL;
}

static VOID WaitForFeatureSendsStarted(LONG minCount)
{
    pthread_mutex_lock(&gMock.StateLock);
    while (gMock.FeatureSendsStarted < minCount) {
        pthread_cond_wait(&gMock.StateCond, &gMock.StateLock);
    }
    pthread_mutex_unlock(&gMock.StateLock);
}

/* Test 1: Slow settings reload must not block IOCTL_PTPFILTER_GET_BATTERY */
static VOID TestSlowReloadDoesNotBlockBattery(VOID)
{
    ResetMockState();
    WDFDRIVER drv = CreateTestDriver();
    WDFDEVICE dev = CreateTestTrackpad(drv);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));

    pthread_mutex_lock(&gMock.StateLock);
    gMock.HapticDelayMs = 150;
    pthread_mutex_unlock(&gMock.StateLock);

    RELOAD_WORKER_ARG arg = { .RegGen = 2, .SetGenBeforeCall = TRUE };
    pthread_t th;
    CHECK(pthread_create(&th, NULL, ReloadWorkerFn, &arg) == 0);

    WaitForFeatureSendsStarted(1);

    ULONGLONG t0 = NowMs();
    ULONG pct = 0;
    CHECK(NT_SUCCESS(QueryBattery(&pct)));
    ULONGLONG batMs = NowMs() - t0;
    CHECK(pct == 85);
    CHECK(batMs < 50);

    CHECK(pthread_join(th, NULL) == 0);
    CHECK(NT_SUCCESS(arg.Status));
    CHECK(gMock.FeatureSendsCompleted == 2);
    CHECK(gMock.CrossEpochWrites == 0);
    CHECK(gMock.InterleavedWrites == 0);
    CHECK(gMock.TornPairs == 0);
    CHECK(!gMock.PendingClick);
    CHECK(gMock.ActiveFeatureSends == 0);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestTrackpad(dev);
    DestroyTestDriver(drv);
    printf("PASS: TestSlowReloadDoesNotBlockBattery (battery_ms=%llu)\n", (unsigned long long)batMs);
}

/* Test 2: Two concurrent reloads serialize via ReloadLock with zero interleaving */
static VOID TestConcurrentReloadsSerializedByReloadLock(VOID)
{
    ResetMockState();
    WDFDRIVER drv = CreateTestDriver();
    WDFDEVICE dev = CreateTestTrackpad(drv);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));

    pthread_mutex_lock(&gMock.StateLock);
    gMock.HapticDelayMs = 50;
    pthread_mutex_unlock(&gMock.StateLock);

    RELOAD_WORKER_ARG a = { .RegGen = 10, .SetGenBeforeCall = TRUE };
    RELOAD_WORKER_ARG b = { .RegGen = 20, .SetGenBeforeCall = FALSE };
    pthread_t ta, tb;
    CHECK(pthread_create(&ta, NULL, ReloadWorkerFn, &a) == 0);
    WaitForFeatureSendsStarted(1);

    SetMockRegistryGen(20);
    CHECK(pthread_create(&tb, NULL, ReloadWorkerFn, &b) == 0);

    ULONG pct = 0;
    ULONGLONG t0 = NowMs();
    CHECK(NT_SUCCESS(QueryBattery(&pct)));
    CHECK(pct == 85);
    CHECK((NowMs() - t0) < 50);

    CHECK(pthread_join(ta, NULL) == 0);
    CHECK(pthread_join(tb, NULL) == 0);
    CHECK(NT_SUCCESS(a.Status));
    CHECK(NT_SUCCESS(b.Status));
    CHECK(gMock.FeatureSendsCompleted == 4);
    CHECK(gMock.InterleavedWrites == 0);
    CHECK(gMock.TornPairs == 0);
    CHECK(gMock.CrossEpochWrites == 0);
    CHECK(!gMock.PendingClick);
    CHECK(gMock.ActiveFeatureSends == 0);
    CHECK(gMock.LastCompletedClickGen == 20);
    CHECK(gMock.LastCompletedReleaseGen == 20);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestTrackpad(dev);
    DestroyTestDriver(drv);
    printf("PASS: TestConcurrentReloadsSerializedByReloadLock\n");
}

/*
 * Test 3: Simultaneous reload + suspend (PtpFilterSelfManagedIoSuspend):
 * - Cancels in-flight reload promptly and skips transfer #2
 * - Unpublishes HapticTrackpad so actuation is ALSO gated while suspended
 * - No feature write crosses PowerEpoch boundaries
 * - Restart restores reload, actuation, and battery in the new active epoch
 */
static VOID TestSimultaneousReloadAndSuspendNoEpochCrossing(VOID)
{
    ResetMockState();
    WDFDRIVER drv = CreateTestDriver();
    PDRIVER_CONTEXT dctx = PtpFilterDriverGetContext(drv);
    WDFDEVICE dev = CreateTestTrackpad(drv);
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK((ctx->PowerEpoch & 1) == 1);

    pthread_mutex_lock(&gMock.StateLock);
    gMock.HapticDelayMs = 2000;
    pthread_mutex_unlock(&gMock.StateLock);

    RELOAD_WORKER_ARG a = { .RegGen = 3, .SetGenBeforeCall = TRUE };
    RELOAD_WORKER_ARG b = { .RegGen = 4, .SetGenBeforeCall = FALSE };
    pthread_t ta, tb;
    CHECK(pthread_create(&ta, NULL, ReloadWorkerFn, &a) == 0);
    WaitForFeatureSendsStarted(1);

    CHECK(pthread_create(&tb, NULL, ReloadWorkerFn, &b) == 0);
    SleepMs(20);

    ULONGLONG t0 = NowMs();
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    ULONGLONG suspendMs = NowMs() - t0;

    CHECK(suspendMs < 200);
    CHECK(ctx->HapticStopped == 1);
    CHECK(dctx->HapticTrackpad == NULL);
    CHECK(dctx->BatteryTrackpad == NULL);
    CHECK((ctx->PowerEpoch & 1) == 0);

    CHECK(pthread_join(ta, NULL) == 0);
    CHECK(pthread_join(tb, NULL) == 0);
    CHECK(a.Status == STATUS_CANCELLED);
    CHECK(b.Status == STATUS_DEVICE_NOT_CONNECTED);
    CHECK(gMock.FeatureSendsStarted == 1);
    CHECK(gMock.FeatureSendsCompleted == 0);
    CHECK(gMock.FeatureSendsCancelled == 1);
    CHECK(gMock.CrossEpochWrites == 0);

    /* While suspended, neither reload nor actuation may admit I/O */
    CHECK(SendControlIoctl(IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0, NULL, 0, NULL) == STATUS_DEVICE_NOT_CONNECTED);
    CHECK(SendActuate(0x060617) == STATUS_DEVICE_NOT_CONNECTED);
    CHECK(QueryBattery(NULL) == STATUS_DEVICE_NOT_CONNECTED);
    CHECK(gMock.FeatureSendsStarted == 1);
    CHECK(gMock.ActuateSendsStarted == 0);

    /* Resume into a new active epoch and verify reload + actuation + battery work */
    pthread_mutex_lock(&gMock.StateLock);
    gMock.HapticDelayMs = 0;
    pthread_mutex_unlock(&gMock.StateLock);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    CHECK((ctx->PowerEpoch & 1) == 1);
    CHECK(dctx->HapticTrackpad == dev);
    CHECK(dctx->BatteryTrackpad == dev);

    SetMockRegistryGen(5);
    CHECK(NT_SUCCESS(SendControlIoctl(IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0, NULL, 0, NULL)));
    CHECK(NT_SUCCESS(SendActuate(0x060617)));
    ULONG pct = 0;
    CHECK(NT_SUCCESS(QueryBattery(&pct)));
    CHECK(pct == 85);
    CHECK(gMock.FeatureSendsCompleted == 2);
    CHECK(gMock.ActuateSendsCompleted == 1);
    CHECK(gMock.CrossEpochWrites == 0);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestTrackpad(dev);
    DestroyTestDriver(drv);
    printf("PASS: TestSimultaneousReloadAndSuspendNoEpochCrossing (suspend_ms=%llu)\n",
        (unsigned long long)suspendMs);
}

/*
 * Test 4: Simultaneous reload + suspend/disconnect (both suspend->cleanup->remove
 * and direct cleanup->remove) with real WdfObjectReference/Dereference teardown.
 */
static VOID RunReloadDisconnectCase(BOOLEAN suspendBeforeCleanup)
{
    ResetMockState();
    WDFDRIVER drv = CreateTestDriver();
    PDRIVER_CONTEXT dctx = PtpFilterDriverGetContext(drv);
    WDFDEVICE dev = CreateTestTrackpad(drv);
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));

    pthread_mutex_lock(&gMock.StateLock);
    gMock.HapticDelayMs = 2000;
    pthread_mutex_unlock(&gMock.StateLock);

    RELOAD_WORKER_ARG a = { .RegGen = 7, .SetGenBeforeCall = TRUE };
    RELOAD_WORKER_ARG b = { .RegGen = 8, .SetGenBeforeCall = FALSE };
    pthread_t ta, tb;
    CHECK(pthread_create(&ta, NULL, ReloadWorkerFn, &a) == 0);
    WaitForFeatureSendsStarted(1);

    CHECK(pthread_create(&tb, NULL, ReloadWorkerFn, &b) == 0);
    SleepMs(20);

    ULONGLONG t0 = NowMs();
    if (suspendBeforeCleanup) {
        CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    }
    PtpFilterSelfManagedIoCleanup(dev);
    ULONGLONG stopMs = NowMs() - t0;

    CHECK(stopMs < 200);
    CHECK(ctx->HapticStopped == 1);
    CHECK(dctx->HapticTrackpad == NULL);
    CHECK(dctx->BatteryTrackpad == NULL);

    /* Free trackpad immediately after cleanup (real refcount frees when Reload A derefs) */
    DestroyTestTrackpad(dev);

    CHECK(pthread_join(ta, NULL) == 0);
    CHECK(pthread_join(tb, NULL) == 0);
    CHECK(a.Status == STATUS_CANCELLED);
    CHECK(b.Status == STATUS_DEVICE_NOT_CONNECTED);
    CHECK(gMock.FeatureSendsStarted == 1);
    CHECK(gMock.FeatureSendsCompleted == 0);
    CHECK(gMock.FeatureSendsCancelled == 1);
    CHECK(gMock.CrossEpochWrites == 0);

    DestroyTestDriver(drv);
}

static VOID TestSimultaneousReloadAndSuspendDisconnect(VOID)
{
    RunReloadDisconnectCase(TRUE);
    RunReloadDisconnectCase(FALSE);
    printf("PASS: TestSimultaneousReloadAndSuspendDisconnect\n");
}

/*
 * Test 5: Failed init or failed restart cannot admit new reload or actuation I/O,
 * while battery reads remain completely independent (and disabling ThreeFingerDrag
 * still resets drag state on the active trackpad), and subsequent restart recovers.
 */
static VOID TestFailedRestartCannotAdmitIoAndBatteryIndependent(VOID)
{
    /* Subcase 5a: HapticIoTarget open fails during SelfManagedIoInit */
    ResetMockState();
    WDFDRIVER drv = CreateTestDriver();
    PDRIVER_CONTEXT dctx = PtpFilterDriverGetContext(drv);
    WDFDEVICE dev = CreateTestTrackpad(drv);
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    gMock.FailTargetOpen = TRUE;
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(ctx->HapticIoTarget == NULL);
    CHECK(dctx->HapticTrackpad == NULL);
    CHECK(dctx->BatteryTrackpad == dev);

    gMock.ExpectNoHapticIo = TRUE;
    gMock.RegThreeFingerDrag = FALSE;
    CHECK(SendControlIoctl(IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0, NULL, 0, NULL) == STATUS_DEVICE_NOT_CONNECTED);
    CHECK(gMock.TfdResetCalls == 1 && gMock.LastTfdResetDevice == dev);
    CHECK(SendActuate(0x060617) == STATUS_DEVICE_NOT_CONNECTED);
    ULONG pct = 0;
    CHECK(NT_SUCCESS(QueryBattery(&pct)));
    CHECK(pct == 85);
    CHECK(gMock.AdmittedWhileRestartFailed == 0);
    CHECK(gMock.FeatureSendsStarted == 0);
    CHECK(gMock.ActuateSendsStarted == 0);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestTrackpad(dev);
    DestroyTestDriver(drv);

    /* Subcase 5b: HapticIoTarget start fails during SelfManagedIoRestart */
    ResetMockState();
    drv = CreateTestDriver();
    dctx = PtpFilterDriverGetContext(drv);
    dev = CreateTestTrackpad(drv);
    ctx = PtpFilterGetContext(dev);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
    CHECK(dctx->HapticTrackpad == dev);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    CHECK(dctx->HapticTrackpad == NULL);

    gMock.FailTargetStart = TRUE;
    gMock.ExpectNoHapticIo = TRUE;
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    CHECK(dctx->HapticTrackpad == NULL);
    CHECK(ctx->HapticStopped == 1);
    CHECK(dctx->BatteryTrackpad == dev);

    /* Failed restart must admit neither reload nor actuation */
    CHECK(SendControlIoctl(IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0, NULL, 0, NULL) == STATUS_DEVICE_NOT_CONNECTED);
    CHECK(SendActuate(0x060617) == STATUS_DEVICE_NOT_CONNECTED);
    CHECK(gMock.AdmittedWhileRestartFailed == 0);
    CHECK(gMock.FeatureSendsStarted == 0);
    CHECK(gMock.ActuateSendsStarted == 0);

    /* Battery reads remain independent and succeed */
    pct = 0;
    CHECK(NT_SUCCESS(QueryBattery(&pct)));
    CHECK(pct == 85);

    /* Subcase 5c: Subsequent suspend + successful restart recovers */
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    gMock.FailTargetStart = FALSE;
    gMock.ExpectNoHapticIo = FALSE;
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    CHECK(dctx->HapticTrackpad == dev);
    CHECK(ctx->HapticStopped == 0);

    SetMockRegistryGen(9);
    CHECK(NT_SUCCESS(SendControlIoctl(IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0, NULL, 0, NULL)));
    CHECK(NT_SUCCESS(SendActuate(0x060617)));
    CHECK(NT_SUCCESS(QueryBattery(&pct)));
    CHECK(pct == 85);
    CHECK(gMock.FeatureSendsCompleted == 2);
    CHECK(gMock.ActuateSendsCompleted == 1);
    CHECK(gMock.CrossEpochWrites == 0);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestTrackpad(dev);
    DestroyTestDriver(drv);
    printf("PASS: TestFailedRestartCannotAdmitIoAndBatteryIndependent\n");
}

/*
 * Test 6: Multi-threaded stress test exercising concurrent reloads, actuation,
 * battery reads, suspend/resume, failed restart, and disconnect/reconnect.
 */
typedef struct _STRESS_CTX {
    volatile LONG Stop;
    volatile LONG ReloadCalls;
    volatile LONG ActuateCalls;
    volatile LONG BatteryOk;
} STRESS_CTX;

static void *StressReloadWorker(void *arg)
{
    STRESS_CTX *s = (STRESS_CTX *)arg;
    ULONG gen = 1;
    while (!__atomic_load_n(&s->Stop, __ATOMIC_SEQ_CST)) {
        gen = (gen % 200UL) + 1UL;
        SetMockRegistryGen(gen);
        (void)SendControlIoctl(IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0, NULL, 0, NULL);
        __atomic_add_fetch(&s->ReloadCalls, 1, __ATOMIC_RELAXED);
    }
    return NULL;
}

static void *StressActuateWorker(void *arg)
{
    STRESS_CTX *s = (STRESS_CTX *)arg;
    while (!__atomic_load_n(&s->Stop, __ATOMIC_SEQ_CST)) {
        (void)SendActuate(0x060617);
        __atomic_add_fetch(&s->ActuateCalls, 1, __ATOMIC_RELAXED);
        SleepMs(2);
    }
    return NULL;
}

static void *StressBatteryWorker(void *arg)
{
    STRESS_CTX *s = (STRESS_CTX *)arg;
    while (!__atomic_load_n(&s->Stop, __ATOMIC_SEQ_CST)) {
        ULONG pct = 0;
        if (NT_SUCCESS(QueryBattery(&pct))) {
            CHECK(pct == 85);
            __atomic_add_fetch(&s->BatteryOk, 1, __ATOMIC_RELAXED);
        }
        SleepMs(1);
    }
    return NULL;
}

static VOID TestMultithreadedPowerAndDisconnectStress(VOID)
{
    ResetMockState();
    WDFDRIVER drv = CreateTestDriver();
    pthread_mutex_lock(&gMock.StateLock);
    gMock.HapticDelayMs = 4;
    pthread_mutex_unlock(&gMock.StateLock);

    STRESS_CTX s = { 0 };
    pthread_t r1, r2, act, bat;
    CHECK(pthread_create(&r1, NULL, StressReloadWorker, &s) == 0);
    CHECK(pthread_create(&r2, NULL, StressReloadWorker, &s) == 0);
    CHECK(pthread_create(&act, NULL, StressActuateWorker, &s) == 0);
    CHECK(pthread_create(&bat, NULL, StressBatteryWorker, &s) == 0);

    for (int cycle = 0; cycle < 20; cycle++) {
        WDFDEVICE dev = CreateTestTrackpad(drv);
        CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));
        SleepMs(10);

        /* Suspend -> failed restart (verify no haptic I/O admitted) */
        CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
        pthread_mutex_lock(&gMock.StateLock);
        gMock.FailTargetStart = TRUE;
        gMock.ExpectNoHapticIo = TRUE;
        pthread_mutex_unlock(&gMock.StateLock);

        CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
        SleepMs(8);

        /* Suspend -> successful restart */
        CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
        pthread_mutex_lock(&gMock.StateLock);
        gMock.FailTargetStart = FALSE;
        gMock.ExpectNoHapticIo = FALSE;
        pthread_mutex_unlock(&gMock.StateLock);

        CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
        SleepMs(10);

        /* Half cycles suspend before disconnect; half disconnect directly */
        if ((cycle & 1) == 0) {
            CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
        }
        PtpFilterSelfManagedIoCleanup(dev);
        DestroyTestTrackpad(dev);
    }

    __atomic_store_n(&s.Stop, 1, __ATOMIC_SEQ_CST);
    CHECK(pthread_join(r1, NULL) == 0);
    CHECK(pthread_join(r2, NULL) == 0);
    CHECK(pthread_join(act, NULL) == 0);
    CHECK(pthread_join(bat, NULL) == 0);

    CHECK(gMock.CrossEpochWrites == 0);
    CHECK(gMock.InterleavedWrites == 0);
    CHECK(gMock.TornPairs == 0);
    CHECK(!gMock.PendingClick);
    CHECK(gMock.ActiveFeatureSends == 0);
    CHECK(gMock.AdmittedWhileRestartFailed == 0);
    CHECK(s.ReloadCalls > 0);
    CHECK(s.BatteryOk > 0);

    DestroyTestDriver(drv);
    printf("PASS: TestMultithreadedPowerAndDisconnectStress (reloads=%ld, actuates=%ld, battery_ok=%ld, aborted=%ld)\n",
        (long)s.ReloadCalls, (long)s.ActuateCalls, (long)s.BatteryOk, (long)gMock.AbortedReloadTransactions);
}

typedef struct _SUSPEND_WORKER_ARG {
    WDFDEVICE Dev;
    NTSTATUS Status;
} SUSPEND_WORKER_ARG;

static void *SuspendWorkerFn(void *arg)
{
    SUSPEND_WORKER_ARG *a = (SUSPEND_WORKER_ARG *)arg;
    a->Status = PtpFilterSelfManagedIoSuspend(a->Dev);
    return NULL;
}

/*
 * Test 7 (PR #3 rejected-release harness): Deterministic test for an aborted reload
 * transaction where transfer #1 (click) completes normally, suspend purges HapticIoTarget
 * before transfer #2 (release) is sent, and release is rejected on the purged target.
 * Verify this is classified as an aborted transaction rather than concurrent overlap,
 * and a post-resume reload succeeds cleanly.
 */
static VOID TestAbortedReloadOnRejectedReleaseNotOverlap(VOID)
{
    ResetMockState();
    WDFDRIVER drv = CreateTestDriver();
    WDFDEVICE dev = CreateTestTrackpad(drv);
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));

    pthread_mutex_lock(&gMock.StateLock);
    gMock.PauseAfterClickComplete = TRUE;
    pthread_mutex_unlock(&gMock.StateLock);

    RELOAD_WORKER_ARG reloadA = { .RegGen = 11, .SetGenBeforeCall = TRUE };
    pthread_t thReload;
    CHECK(pthread_create(&thReload, NULL, ReloadWorkerFn, &reloadA) == 0);

    /* Wait until transfer #1 (click) has completed and is paused before release */
    pthread_mutex_lock(&gMock.StateLock);
    while (!gMock.ClickPausedWaitingForRelease) {
        pthread_cond_wait(&gMock.StateCond, &gMock.StateLock);
    }
    CHECK(gMock.FeatureSendsCompleted == 1);
    CHECK(gMock.PendingClick == TRUE);
    pthread_mutex_unlock(&gMock.StateLock);

    /* Start suspend on a separate thread; it purges HapticIoTarget then waits on HapticRundown */
    SUSPEND_WORKER_ARG susp = { .Dev = dev, .Status = STATUS_UNSUCCESSFUL };
    pthread_t thSuspend;
    CHECK(pthread_create(&thSuspend, NULL, SuspendWorkerFn, &susp) == 0);

    /* Wait until HapticIoTarget has been purged by suspend */
    WDFIOTARGET target = ctx->HapticIoTarget;
    for (;;) {
        pthread_mutex_lock(&target->Lock);
        BOOLEAN purged = target->TargetPurged;
        pthread_mutex_unlock(&target->Lock);
        if (purged) {
            break;
        }
        SleepMs(1);
    }

    /* Let Reload A proceed to send transfer #2 (release) into the purged target */
    pthread_mutex_lock(&gMock.StateLock);
    gMock.AllowReleaseToProceed = TRUE;
    pthread_cond_broadcast(&gMock.StateCond);
    pthread_mutex_unlock(&gMock.StateLock);

    CHECK(pthread_join(thReload, NULL) == 0);
    CHECK(pthread_join(thSuspend, NULL) == 0);
    CHECK(NT_SUCCESS(susp.Status));
    CHECK(reloadA.Status == STATUS_CANCELLED);
    CHECK(gMock.FeatureSendsCompleted == 1);
    CHECK(gMock.FeatureSendsCancelled == 1);
    CHECK(gMock.AbortedReloadTransactions == 1);
    CHECK(!gMock.PendingClick);
    CHECK(gMock.ActiveFeatureSends == 0);
    CHECK(gMock.InterleavedWrites == 0);
    CHECK(gMock.TornPairs == 0);
    CHECK(gMock.CrossEpochWrites == 0);

    /* Resume and verify a subsequent reload succeeds without false overlap */
    pthread_mutex_lock(&gMock.StateLock);
    gMock.PauseAfterClickComplete = FALSE;
    pthread_mutex_unlock(&gMock.StateLock);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    SetMockRegistryGen(12);
    CHECK(NT_SUCCESS(SendControlIoctl(IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0, NULL, 0, NULL)));
    CHECK(gMock.FeatureSendsCompleted == 3);
    CHECK(gMock.InterleavedWrites == 0);
    CHECK(gMock.TornPairs == 0);
    CHECK(gMock.CrossEpochWrites == 0);
    CHECK(!gMock.PendingClick);
    CHECK(gMock.ActiveFeatureSends == 0);
    CHECK(gMock.LastCompletedClickGen == 12);
    CHECK(gMock.LastCompletedReleaseGen == 12);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestTrackpad(dev);
    DestroyTestDriver(drv);
    printf("PASS: TestAbortedReloadOnRejectedReleaseNotOverlap\n");
}

/*
 * Test 8: Removal/reconnect lifecycle verifying PtpFilterEvtDeviceContextCleanup tears
 * down BOTH ControlDevice and BatteryDevice (#49) via PtpFilterDeleteControlDevice,
 * and reconnecting a new trackpad recreates both endpoints cleanly with working reload,
 * both battery endpoints, actuation, and #46 ThreeFingerDrag settings + reset logic.
 */
static VOID TestRemovalAndReconnectDeletesAndRecreatesControlAndBatteryDevices(VOID)
{
    ResetMockState();
    WDFDRIVER drv = CreateTestDriver();
    PDRIVER_CONTEXT dctx = PtpFilterDriverGetContext(drv);

    /* Trackpad 1: create control + read-only battery endpoints and start */
    WDFDEVICE dev1 = CreateTestTrackpad(drv);
    WdfWaitLockAcquire(dctx->HapticLock, NULL);
    CHECK(dctx->CDFirstDevice == NULL && dctx->ControlDevice == NULL && dctx->BatteryDevice == NULL);
    CHECK(NT_SUCCESS(PtpFilterCreateControlDevice(drv)));
    dctx->CDFirstDevice = dev1;
    WdfWaitLockRelease(dctx->HapticLock);

    CHECK(dctx->ControlDevice != NULL);
    CHECK(dctx->BatteryDevice != NULL);
    CHECK(dctx->HapticDevice != NULL);
    WDFQUEUE ctrlQueue1 = dctx->ControlDevice->ChildQueue;
    WDFQUEUE batQueue1 = dctx->BatteryDevice->ChildQueue;
    CHECK(ctrlQueue1 != NULL && batQueue1 != NULL);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev1)));

    /* Both #49 battery endpoints return battery; BatteryDevice rejects reload and actuate */
    ULONG pct = 0;
    SIZE_T bytes = 0;
    CHECK(SendControlIoctlOnQueue(ctrlQueue1, IOCTL_PTPFILTER_GET_BATTERY, NULL, 0,
            &pct, sizeof(pct), &bytes) == STATUS_SUCCESS);
    CHECK(bytes == sizeof(ULONG) && pct == 85);

    pct = 0;
    bytes = 0;
    CHECK(SendBatteryIoctlOnQueue(batQueue1, IOCTL_PTPFILTER_GET_BATTERY, NULL, 0,
            &pct, sizeof(pct), &bytes) == STATUS_SUCCESS);
    CHECK(bytes == sizeof(ULONG) && pct == 85);
    CHECK(SendBatteryIoctlOnQueue(batQueue1, IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0,
            NULL, 0, &bytes) == STATUS_INVALID_DEVICE_REQUEST);
    CHECK(SendBatteryIoctlOnQueue(batQueue1, IOCTL_PTPFILTER_ACTUATE, NULL, 0,
            NULL, 0, &bytes) == STATUS_INVALID_DEVICE_REQUEST);

    /* Reload on ControlDevice updates #46 drag settings and resets drag when disabled */
    SetMockRegistryGen(21);
    gMock.RegThreeFingerDrag = FALSE;
    gMock.RegThreeFingerDragReleaseDelayMs = 99999; /* clamped by TfdClampReleaseDelay */
    CHECK(SendControlIoctlOnQueue(ctrlQueue1, IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0,
            NULL, 0, NULL) == STATUS_SUCCESS);
    CHECK(dctx->ThreeFingerDrag == FALSE);
    CHECK(dctx->ThreeFingerDragReleaseDelayMs == TFD_MAX_RELEASE_DELAY_MS);
    CHECK(gMock.TfdResetCalls == 1 && gMock.LastTfdResetDevice == dev1);

    /* Remove Trackpad 1: MUST delete ControlDevice, BatteryDevice, and HapticDevice */
    LONG deletedBefore = gMock.ControlDevicesDeleted;
    PtpFilterSelfManagedIoCleanup(dev1);
    DestroyTestTrackpad(dev1);

    CHECK(dctx->CDFirstDevice == NULL);
    CHECK(dctx->ControlDevice == NULL);
    CHECK(dctx->BatteryDevice == NULL);
    CHECK(dctx->HapticDevice == NULL);
    CHECK(dctx->HapticTrackpad == NULL);
    CHECK(dctx->BatteryTrackpad == NULL);
    CHECK(gMock.ControlDevicesDeleted == deletedBefore + 3); /* HapticDevice + BatteryDevice + ControlDevice */

    /* Reconnect Trackpad 2: recreates ControlDevice, BatteryDevice, and HapticDevice */
    WDFDEVICE dev2 = CreateTestTrackpad(drv);
    WdfWaitLockAcquire(dctx->HapticLock, NULL);
    CHECK(dctx->CDFirstDevice == NULL && dctx->ControlDevice == NULL && dctx->BatteryDevice == NULL);
    CHECK(NT_SUCCESS(PtpFilterCreateControlDevice(drv)));
    dctx->CDFirstDevice = dev2;
    WdfWaitLockRelease(dctx->HapticLock);

    CHECK(dctx->ControlDevice != NULL);
    CHECK(dctx->BatteryDevice != NULL);
    CHECK(dctx->HapticDevice != NULL);
    WDFQUEUE ctrlQueue2 = dctx->ControlDevice->ChildQueue;
    WDFQUEUE batQueue2 = dctx->BatteryDevice->ChildQueue;
    CHECK(ctrlQueue2 != NULL && batQueue2 != NULL);

    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev2)));

    /* Reload, both battery endpoints, actuation, and TFD reset all work on Trackpad 2 */
    SetMockRegistryGen(22);
    gMock.RegThreeFingerDrag = TRUE;
    gMock.RegThreeFingerDragReleaseDelayMs = 450;
    CHECK(SendControlIoctlOnQueue(ctrlQueue2, IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0,
            NULL, 0, NULL) == STATUS_SUCCESS);
    CHECK(dctx->ThreeFingerDrag == TRUE);
    CHECK(dctx->ThreeFingerDragReleaseDelayMs == 450);
    CHECK(gMock.TfdResetCalls == 1); /* enabled -> no reset */

    gMock.RegThreeFingerDrag = FALSE;
    CHECK(SendControlIoctlOnQueue(ctrlQueue2, IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0,
            NULL, 0, NULL) == STATUS_SUCCESS);
    CHECK(gMock.TfdResetCalls == 2 && gMock.LastTfdResetDevice == dev2);
    /* Second reload with unchanged haptics sent zero additional 0xF2 reports */
    CHECK(gMock.FeatureSendsCompleted == 4); /* 2 on dev1 + 2 on dev2 */

    pct = 0;
    bytes = 0;
    CHECK(SendBatteryIoctlOnQueue(batQueue2, IOCTL_PTPFILTER_GET_BATTERY, NULL, 0,
            &pct, sizeof(pct), &bytes) == STATUS_SUCCESS);
    CHECK(bytes == sizeof(ULONG) && pct == 85);
    CHECK(SendControlIoctlOnQueue(ctrlQueue2, IOCTL_PTPFILTER_ACTUATE, NULL, 0,
            NULL, 0, NULL) == STATUS_SUCCESS);

    /* Final removal cleans up all 3 control devices cleanly */
    deletedBefore = gMock.ControlDevicesDeleted;
    PtpFilterSelfManagedIoCleanup(dev2);
    DestroyTestTrackpad(dev2);
    CHECK(dctx->ControlDevice == NULL);
    CHECK(dctx->BatteryDevice == NULL);
    CHECK(dctx->HapticDevice == NULL);
    CHECK(gMock.ControlDevicesDeleted == deletedBefore + 3);

    DestroyTestDriver(drv);
    printf("PASS: TestRemovalAndReconnectDeletesAndRecreatesControlAndBatteryDevices\n");
}

/*
 * Test 9: New Apply arriving while recovery is waiting.
 * - Subcase 9a: Recovery is waiting (DeviceConfigured == FALSE after transport error),
 *   a new Apply fails with STATUS_IO_TIMEOUT on the flaky link while still publishing
 *   the new coherent settings and resetting ThreeFingerDrag; recovery then fires (0xF1),
 *   advances HapticGeneration, enqueues HapticFeedbackWorkItem, and the deferred worker
 *   applies the new Apply's settings. A subsequent identical Apply sends 0 reports.
 * - Subcase 9b: Recovery is waiting again, a new Apply succeeds before recovery fires;
 *   when recovery fires (0xF1) and advances HapticGeneration, the deferred worker
 *   re-applies the new Apply's settings for the new generation and an identical Apply
 *   afterwards sends 0 reports.
 */
static VOID TestNewApplyWhileRecoveryIsWaiting(VOID)
{
    ResetMockState();
    WDFDRIVER drv = CreateTestDriver();
    WDFDEVICE dev = CreateTestTrackpad(drv);
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));

    /* Subcase 9a: simulate transport failure -> recovery waiting (DeviceConfigured == FALSE) */
    WdfSpinLockAcquire(ctx->RecoveryLock);
    InterlockedExchange(&ctx->DeviceConfigured, FALSE);
    PtpFilterAdvanceHapticGeneration(ctx);
    WdfSpinLockRelease(ctx->RecoveryLock);

    SetMockRegistryGen(31);
    gMock.RegThreeFingerDrag = FALSE;
    gMock.FailNextFeatureSend = TRUE;
    CHECK(SendControlIoctl(IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0, NULL, 0, NULL) == STATUS_IO_TIMEOUT);
    CHECK(gMock.TfdResetCalls == 1 && gMock.LastTfdResetDevice == dev);
    CHECK(gMock.FeatureSendsCompleted == 0);

    /* Recovery timer fires -> configures multitouch (0xF1), advances generation, enqueues worker */
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(gMock.MultiTouchConfigSends == 1);
    CHECK(ctx->DeviceConfigured != FALSE);
    CHECK(gMock.HapticWorkItemEnqueues == 1);
    CHECK(gMock.PendingHapticWorkItem == ctx->HapticFeedbackWorkItem);

    /* Deferred haptic worker runs and applies the new Apply's settings (gen 31) */
    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);
    CHECK(gMock.FeatureSendsCompleted == 2);
    CHECK(gMock.LastCompletedClickGen == 31);
    CHECK(gMock.LastCompletedReleaseGen == 31);
    CHECK(ctx->AppliedFeedbackClick == 0x1F1F1FUL);
    CHECK(ctx->AppliedFeedbackRelease == 0x1F1F1FUL);

    /* Subsequent identical Apply is a no-op (0 additional 0xF2 writes) */
    CHECK(SendControlIoctl(IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0, NULL, 0, NULL) == STATUS_SUCCESS);
    CHECK(gMock.FeatureSendsCompleted == 2);

    /* Subcase 9b: recovery waiting again, new Apply (gen 32) succeeds before recovery fires */
    WdfSpinLockAcquire(ctx->RecoveryLock);
    InterlockedExchange(&ctx->DeviceConfigured, FALSE);
    PtpFilterAdvanceHapticGeneration(ctx);
    WdfSpinLockRelease(ctx->RecoveryLock);

    SetMockRegistryGen(32);
    CHECK(SendControlIoctl(IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0, NULL, 0, NULL) == STATUS_SUCCESS);
    CHECK(gMock.FeatureSendsCompleted == 4);
    CHECK(gMock.LastCompletedClickGen == 32);
    CHECK(gMock.LastCompletedReleaseGen == 32);

    /* Recovery timer fires (0xF1 may reset pad haptics -> generation advances -> worker re-applies gen 32) */
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(gMock.MultiTouchConfigSends == 2);
    CHECK(gMock.HapticWorkItemEnqueues == 2);

    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);
    CHECK(gMock.FeatureSendsCompleted == 6);
    CHECK(gMock.LastCompletedClickGen == 32);
    CHECK(gMock.LastCompletedReleaseGen == 32);

    /* Identical Apply after recovery sends 0 reports */
    CHECK(SendControlIoctl(IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0, NULL, 0, NULL) == STATUS_SUCCESS);
    CHECK(gMock.FeatureSendsCompleted == 6);
    CHECK(gMock.CrossEpochWrites == 0);
    CHECK(gMock.InterleavedWrites == 0);
    CHECK(gMock.TornPairs == 0);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestTrackpad(dev);
    DestroyTestDriver(drv);
    printf("PASS: TestNewApplyWhileRecoveryIsWaiting\n");
}

typedef struct _RECOVERY_WORKER_ARG {
    WDFTIMER Timer;
} RECOVERY_WORKER_ARG;

static void *RecoveryTimerWorker(void *arg)
{
    RECOVERY_WORKER_ARG *a = (RECOVERY_WORKER_ARG *)arg;
    PtpFilterRecoveryTimerCallback(a->Timer);
    return NULL;
}

typedef struct _INIT_WORKER_ARG {
    WDFDEVICE Device;
    NTSTATUS Status;
} INIT_WORKER_ARG;

static void *SelfManagedIoInitWorker(void *arg)
{
    INIT_WORKER_ARG *a = (INIT_WORKER_ARG *)arg;
    a->Status = PtpFilterSelfManagedIoInit(a->Device);
    return NULL;
}

typedef struct _SLOW_RELOAD_ARG {
    NTSTATUS Status;
} SLOW_RELOAD_ARG;

static void *SlowReloadWorker(void *arg)
{
    SLOW_RELOAD_ARG *a = (SLOW_RELOAD_ARG *)arg;
    a->Status = SendControlIoctl(IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0, NULL, 0, NULL);
    return NULL;
}

/*
 * Test 10: Stale settings read rejection across all publishers (recovery and
 * initialization) plus independence of transport recovery from slow feature writes.
 *
 * - Subcase 10a (exact interleaving): PtpFilterConfigureMultiTouch (Device.c:1059)
 *   reads gen 31 and pauses after releasing StateLock and before acquiring HapticLock
 *   to publish. While paused, the registry moves to gen 32 (0x202020) with updated
 *   ThreeFingerDrag settings and a real RELOAD_SETTINGS IOCTL completes so both click
 *   and release reach gen 32. Resuming the recovery read and running the queued haptic
 *   worker must reject the stale gen 31 read and keep both click/release and drag
 *   settings at gen 32.
 * - Subcase 10b (initialization publisher): PtpFilterSelfManagedIoInit (Device.c:523)
 *   reads gen 31 and pauses before acquiring HapticLock while a real RELOAD_SETTINGS
 *   publishes gen 32 and updated drag settings. Resuming init must reject the stale
 *   gen 31 read and keep published/applied haptic and drag settings at gen 32.
 * - Subcase 10c (recovery independence): While a slow RELOAD_SETTINGS IOCTL holds
 *   ReloadLock during a slow 0xF2 feature write, PtpFilterRecoveryTimerCallback
 *   completes 0xF1 promptly without blocking on ReloadLock or slow feature writes.
 */
static VOID TestStaleRecoveryAndInitReadRejectedAcrossNewerReload(VOID)
{
    ResetMockState();
    WDFDRIVER drv = CreateTestDriver();
    PDRIVER_CONTEXT dctx = PtpFilterDriverGetContext(drv);
    WDFDEVICE dev = CreateTestTrackpad(drv);
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));

    /* --- Subcase 10a: PtpFilterConfigureMultiTouch stale read vs real RELOAD_SETTINGS --- */
    SetMockRegistryGen(31);
    pthread_mutex_lock(&gMock.StateLock);
    gMock.RegThreeFingerDrag = FALSE;
    gMock.RegThreeFingerDragReleaseDelayMs = 200;
    gMock.PauseSettingsReadGen = 31;
    gMock.SettingsReadPaused = FALSE;
    gMock.AllowSettingsReadPublish = FALSE;
    pthread_mutex_unlock(&gMock.StateLock);

    RECOVERY_WORKER_ARG recArg = { ctx->HidTransportRecoveryTimer };
    pthread_t recThread;
    CHECK(pthread_create(&recThread, NULL, RecoveryTimerWorker, &recArg) == 0);

    pthread_mutex_lock(&gMock.StateLock);
    while (!gMock.SettingsReadPaused) {
        pthread_cond_wait(&gMock.StateCond, &gMock.StateLock);
    }
    pthread_mutex_unlock(&gMock.StateLock);

    /* Recovery has read gen 31 and paused before acquiring HapticLock.
     * Move registry to gen 32 + updated drag settings and complete a real RELOAD_SETTINGS IOCTL. */
    SetMockRegistryGen(32);
    pthread_mutex_lock(&gMock.StateLock);
    gMock.RegThreeFingerDrag = TRUE;
    gMock.RegThreeFingerDragReleaseDelayMs = 350;
    pthread_mutex_unlock(&gMock.StateLock);

    CHECK(SendControlIoctl(IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0, NULL, 0, NULL) == STATUS_SUCCESS);
    CHECK(gMock.LastCompletedClickGen == 32);
    CHECK(gMock.LastCompletedReleaseGen == 32);
    CHECK(ctx->AppliedFeedbackClick == 0x202020UL);
    CHECK(ctx->AppliedFeedbackRelease == 0x202020UL);
    CHECK(dctx->ThreeFingerDrag == TRUE);
    CHECK(dctx->ThreeFingerDragReleaseDelayMs == 350);

    /* Resume recovery read and let PtpFilterRecoveryTimerCallback finish */
    pthread_mutex_lock(&gMock.StateLock);
    gMock.AllowSettingsReadPublish = TRUE;
    pthread_cond_broadcast(&gMock.StateCond);
    pthread_mutex_unlock(&gMock.StateLock);
    CHECK(pthread_join(recThread, NULL) == 0);

    CHECK(gMock.StaleSettingsReadsRejected == 1);
    CHECK(gMock.MultiTouchConfigSends == 1);
    CHECK(gMock.HapticWorkItemEnqueues == 1);
    CHECK(gMock.PendingHapticWorkItem == ctx->HapticFeedbackWorkItem);

    /* Run the queued deferred haptic worker: must stay at gen 32 (never regress to 31) */
    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);

    ULONG pubClick = 0;
    ULONG pubRelease = 0;
    PtpFilterReadHapticSettings(dctx, &pubClick, &pubRelease);
    CHECK(pubClick == 0x202020UL);
    CHECK(pubRelease == 0x202020UL);
    CHECK(gMock.LastCompletedClickGen == 32);
    CHECK(gMock.LastCompletedReleaseGen == 32);
    CHECK(ctx->AppliedFeedbackClick == 0x202020UL);
    CHECK(ctx->AppliedFeedbackRelease == 0x202020UL);
    CHECK(dctx->ThreeFingerDrag == TRUE);
    CHECK(dctx->ThreeFingerDragReleaseDelayMs == 350);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestTrackpad(dev);

    /* --- Subcase 10b: PtpFilterSelfManagedIoInit stale read vs real RELOAD_SETTINGS --- */
    WDFDEVICE dev2 = CreateTestTrackpad(drv);
    PDEVICE_CONTEXT ctx2 = PtpFilterGetContext(dev2);

    SetMockRegistryGen(31);
    pthread_mutex_lock(&gMock.StateLock);
    gMock.RegThreeFingerDrag = FALSE;
    gMock.RegThreeFingerDragReleaseDelayMs = 200;
    gMock.PauseSettingsReadGen = 31;
    gMock.SettingsReadPaused = FALSE;
    gMock.AllowSettingsReadPublish = FALSE;
    pthread_mutex_unlock(&gMock.StateLock);

    INIT_WORKER_ARG initArg = { dev2, STATUS_UNSUCCESSFUL };
    pthread_t initThread;
    CHECK(pthread_create(&initThread, NULL, SelfManagedIoInitWorker, &initArg) == 0);

    pthread_mutex_lock(&gMock.StateLock);
    while (!gMock.SettingsReadPaused) {
        pthread_cond_wait(&gMock.StateCond, &gMock.StateLock);
    }
    pthread_mutex_unlock(&gMock.StateLock);

    /* Init has read gen 31 and paused before HapticLock.
     * Move registry to gen 32 + updated drag settings and run RELOAD_SETTINGS. */
    SetMockRegistryGen(32);
    pthread_mutex_lock(&gMock.StateLock);
    gMock.RegThreeFingerDrag = TRUE;
    gMock.RegThreeFingerDragReleaseDelayMs = 350;
    pthread_mutex_unlock(&gMock.StateLock);

    CHECK(SendControlIoctl(IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0, NULL, 0, NULL) == STATUS_DEVICE_NOT_CONNECTED);

    pthread_mutex_lock(&gMock.StateLock);
    gMock.AllowSettingsReadPublish = TRUE;
    pthread_cond_broadcast(&gMock.StateCond);
    pthread_mutex_unlock(&gMock.StateLock);
    CHECK(pthread_join(initThread, NULL) == 0);
    CHECK(NT_SUCCESS(initArg.Status));

    CHECK(gMock.StaleSettingsReadsRejected == 2);
    PtpFilterReadHapticSettings(dctx, &pubClick, &pubRelease);
    CHECK(pubClick == 0x202020UL);
    CHECK(pubRelease == 0x202020UL);
    CHECK(dctx->ThreeFingerDrag == TRUE);
    CHECK(dctx->ThreeFingerDragReleaseDelayMs == 350);

    /* Recovery + deferred haptic worker on dev2 must apply gen 32 */
    PtpFilterRecoveryTimerCallback(ctx2->HidTransportRecoveryTimer);
    PtpFilterHapticWorkItemCallback(ctx2->HapticFeedbackWorkItem);
    CHECK(gMock.LastCompletedClickGen == 32);
    CHECK(gMock.LastCompletedReleaseGen == 32);
    CHECK(ctx2->AppliedFeedbackClick == 0x202020UL);
    CHECK(ctx2->AppliedFeedbackRelease == 0x202020UL);
    CHECK(dctx->ThreeFingerDrag == TRUE);
    CHECK(dctx->ThreeFingerDragReleaseDelayMs == 350);

    /* --- Subcase 10c: Transport recovery stays independent of slow 0xF2 feature writes --- */
    SetMockRegistryGen(33);
    pthread_mutex_lock(&gMock.StateLock);
    gMock.RegThreeFingerDrag = FALSE;
    gMock.RegThreeFingerDragReleaseDelayMs = 150;
    gMock.HapticDelayMs = 150;
    pthread_mutex_unlock(&gMock.StateLock);

    SLOW_RELOAD_ARG slowArg = { STATUS_UNSUCCESSFUL };
    pthread_t slowThread;
    CHECK(pthread_create(&slowThread, NULL, SlowReloadWorker, &slowArg) == 0);

    pthread_mutex_lock(&gMock.StateLock);
    while (gMock.ActiveFeatureSends == 0) {
        pthread_cond_wait(&gMock.StateCond, &gMock.StateLock);
    }
    pthread_mutex_unlock(&gMock.StateLock);

    /* While RELOAD_SETTINGS holds ReloadLock inside a 150ms 0xF2 write, recovery must finish 0xF1 promptly */
    ULONGLONG t0 = NowMs();
    PtpFilterRecoveryTimerCallback(ctx2->HidTransportRecoveryTimer);
    ULONGLONG recoveryMs = NowMs() - t0;
    CHECK(recoveryMs < 100);

    CHECK(pthread_join(slowThread, NULL) == 0);
    CHECK(slowArg.Status == STATUS_SUCCESS);

    pthread_mutex_lock(&gMock.StateLock);
    gMock.HapticDelayMs = 0;
    pthread_mutex_unlock(&gMock.StateLock);

    PtpFilterHapticWorkItemCallback(ctx2->HapticFeedbackWorkItem);
    CHECK(gMock.LastCompletedClickGen == 33);
    CHECK(gMock.LastCompletedReleaseGen == 33);
    CHECK(ctx2->AppliedFeedbackClick == 0x212121UL);
    CHECK(ctx2->AppliedFeedbackRelease == 0x212121UL);
    CHECK(dctx->ThreeFingerDrag == FALSE);
    CHECK(dctx->ThreeFingerDragReleaseDelayMs == 150);
    CHECK(gMock.CrossEpochWrites == 0);
    CHECK(gMock.InterleavedWrites == 0);
    CHECK(gMock.TornPairs == 0);

    PtpFilterSelfManagedIoCleanup(dev2);
    DestroyTestTrackpad(dev2);
    DestroyTestDriver(drv);
    printf("PASS: TestStaleRecoveryAndInitReadRejectedAcrossNewerReload (recovery_ms=%llu)\n",
        (unsigned long long)recoveryMs);
}

/*
 * Test 11: Transient 1-2 timeouts on 0xF2 haptic feature reports after wake/recovery
 * trigger bounded exponential backoff (500 ms, 1000 ms) and converge both
 * AppliedFeedbackClickGeneration and AppliedFeedbackReleaseGeneration.
 */
static VOID TestHapticRecoveryTransientTimeoutsConvergeWithBackoff(VOID)
{
    ResetMockState();
    WDFDRIVER drv = CreateTestDriver();
    WDFDEVICE dev = CreateTestTrackpad(drv);
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    SetMockRegistryGen(41);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));

    /* Fail first 2 feature report sends (initial attempt + retry 1), then succeed on retry 2. */
    pthread_mutex_lock(&gMock.StateLock);
    gMock.FailNextFeatureSendCount = 2;
    pthread_mutex_unlock(&gMock.StateLock);

    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(gMock.HapticWorkItemEnqueues == 1);
    LONG expectedGen = InterlockedCompareExchange(&ctx->HapticGeneration, 0, 0);

    /* Initial attempt fails -> arms retry 1 at 500 ms */
    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);
    CHECK(gMock.HapticRetryTimerActive == TRUE);
    CHECK(gMock.HapticRetryTimerStartCount == 1);
    CHECK(gMock.HapticRetryDueCount == 1);
    CHECK(gMock.HapticRetryDueTimes[0] == WDF_REL_TIMEOUT_IN_MS(500));
    CHECK(ctx->HapticFeedbackRetryCount == 1);
    CHECK(ctx->AppliedFeedbackClickGeneration != expectedGen);
    CHECK(ctx->AppliedFeedbackReleaseGeneration != expectedGen);

    /* Retry 1 timer fires -> enqueues worker -> fails -> arms retry 2 at 1000 ms */
    PtpFilterHapticRetryTimerCallback(ctx->HapticFeedbackRetryTimer);
    CHECK(gMock.HapticWorkItemEnqueues == 2);
    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);
    CHECK(gMock.HapticRetryTimerActive == TRUE);
    CHECK(gMock.HapticRetryTimerStartCount == 2);
    CHECK(gMock.HapticRetryDueCount == 2);
    CHECK(gMock.HapticRetryDueTimes[1] == WDF_REL_TIMEOUT_IN_MS(1000));
    CHECK(ctx->HapticFeedbackRetryCount == 2);

    /* Retry 2 timer fires -> enqueues worker -> both 0x22 and 0x23 succeed -> converges */
    PtpFilterHapticRetryTimerCallback(ctx->HapticFeedbackRetryTimer);
    CHECK(gMock.HapticWorkItemEnqueues == 3);
    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);
    CHECK(gMock.HapticRetryTimerActive == FALSE);
    CHECK(ctx->HapticFeedbackRetryCount == 0);
    CHECK(ctx->AppliedFeedbackClickGeneration == expectedGen);
    CHECK(ctx->AppliedFeedbackReleaseGeneration == expectedGen);
    CHECK(ctx->AppliedFeedbackClick == 0x292929UL);
    CHECK(ctx->AppliedFeedbackRelease == 0x292929UL);
    CHECK(gMock.CrossEpochWrites == 0);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestTrackpad(dev);
    DestroyTestDriver(drv);
    printf("PASS: TestHapticRecoveryTransientTimeoutsConvergeWithBackoff\n");
}

/*
 * Test 12: HapticIoTarget transiently NULL or HapticRundown refused enters bounded
 * retry and converges once the target and rundown become ready.
 */
static VOID TestHapticRecoveryTargetNotReadyAndRundownRefusedRetriesAndConverges(VOID)
{
    ResetMockState();
    WDFDRIVER drv = CreateTestDriver();
    WDFDEVICE dev = CreateTestTrackpad(drv);
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    SetMockRegistryGen(42);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));

    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(gMock.HapticWorkItemEnqueues == 1);
    LONG expectedGen = InterlockedCompareExchange(&ctx->HapticGeneration, 0, 0);

    /* Simulate HapticIoTarget temporarily NULL on initial attempt */
    WDFIOTARGET savedTarget = ctx->HapticIoTarget;
    ctx->HapticIoTarget = NULL;
    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);
    CHECK(gMock.HapticRetryTimerActive == TRUE);
    CHECK(gMock.HapticRetryTimerStartCount == 1);
    CHECK(gMock.HapticRetryDueTimes[0] == WDF_REL_TIMEOUT_IN_MS(500));
    CHECK(ctx->HapticFeedbackRetryCount == 1);

    /* Restore target, but simulate rundown refused on retry 1 */
    ctx->HapticIoTarget = savedTarget;
    ExWaitForRundownProtectionRelease(&ctx->HapticRundown);
    PtpFilterHapticRetryTimerCallback(ctx->HapticFeedbackRetryTimer);
    CHECK(gMock.HapticWorkItemEnqueues == 2);
    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);
    CHECK(gMock.HapticRetryTimerActive == TRUE);
    CHECK(gMock.HapticRetryTimerStartCount == 2);
    CHECK(gMock.HapticRetryDueTimes[1] == WDF_REL_TIMEOUT_IN_MS(1000));
    CHECK(ctx->HapticFeedbackRetryCount == 2);

    /* Reinitialize rundown -> retry 2 converges */
    ExReInitializeRundownProtection(&ctx->HapticRundown);
    PtpFilterHapticRetryTimerCallback(ctx->HapticFeedbackRetryTimer);
    CHECK(gMock.HapticWorkItemEnqueues == 3);
    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);
    CHECK(gMock.HapticRetryTimerActive == FALSE);
    CHECK(ctx->HapticFeedbackRetryCount == 0);
    CHECK(ctx->AppliedFeedbackClickGeneration == expectedGen);
    CHECK(ctx->AppliedFeedbackReleaseGeneration == expectedGen);
    CHECK(ctx->AppliedFeedbackClick == 0x2A2A2AUL);
    CHECK(ctx->AppliedFeedbackRelease == 0x2A2A2AUL);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestTrackpad(dev);
    DestroyTestDriver(drv);
    printf("PASS: TestHapticRecoveryTargetNotReadyAndRundownRefusedRetriesAndConverges\n");
}

/*
 * Test 13: Consecutive failures exceeding PTP_HAPTIC_RETRY_MAX_ATTEMPTS (3)
 * follow 500 ms -> 1000 ms -> 2000 ms backoff and then stop scheduling cleanly.
 */
static VOID TestHapticRecoveryExhaustsMaxRetriesAndStops(VOID)
{
    ResetMockState();
    WDFDRIVER drv = CreateTestDriver();
    WDFDEVICE dev = CreateTestTrackpad(drv);
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    SetMockRegistryGen(43);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));

    pthread_mutex_lock(&gMock.StateLock);
    gMock.FailNextFeatureSendCount = 10;
    pthread_mutex_unlock(&gMock.StateLock);

    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    CHECK(gMock.HapticWorkItemEnqueues == 1);

    /* Initial attempt fails -> retry 1 (500 ms) */
    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);
    CHECK(gMock.HapticRetryTimerActive == TRUE);
    CHECK(gMock.HapticRetryDueTimes[0] == WDF_REL_TIMEOUT_IN_MS(500));

    /* Retry 1 fails -> retry 2 (1000 ms) */
    PtpFilterHapticRetryTimerCallback(ctx->HapticFeedbackRetryTimer);
    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);
    CHECK(gMock.HapticRetryTimerActive == TRUE);
    CHECK(gMock.HapticRetryDueTimes[1] == WDF_REL_TIMEOUT_IN_MS(1000));

    /* Retry 2 fails -> retry 3 (2000 ms) */
    PtpFilterHapticRetryTimerCallback(ctx->HapticFeedbackRetryTimer);
    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);
    CHECK(gMock.HapticRetryTimerActive == TRUE);
    CHECK(gMock.HapticRetryDueTimes[2] == WDF_REL_TIMEOUT_IN_MS(2000));

    /* Retry 3 fails -> exhausted, must NOT start timer again */
    pthread_mutex_lock(&gMock.StateLock);
    gMock.HapticRetryTimerActive = FALSE;
    pthread_mutex_unlock(&gMock.StateLock);

    PtpFilterHapticRetryTimerCallback(ctx->HapticFeedbackRetryTimer);
    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);
    CHECK(gMock.HapticRetryTimerStartCount == 3);
    CHECK(gMock.HapticRetryTimerActive == FALSE);
    CHECK(ctx->HapticFeedbackRetryCount == PTP_HAPTIC_RETRY_MAX_ATTEMPTS);

    PtpFilterSelfManagedIoCleanup(dev);
    DestroyTestTrackpad(dev);
    DestroyTestDriver(drv);
    printf("PASS: TestHapticRecoveryExhaustsMaxRetriesAndStops\n");
}

/*
 * Test 14: During the retry window:
 *   (a) Control Panel RELOAD_SETTINGS succeeds -> subsequent retry callback sees
 *       AppliedFeedback*Generation == HapticGeneration, sends 0 extra reports, and
 *       resets HapticFeedbackRetryCount to 0.
 *   (b) PtpFilterSelfManagedIoSuspend and PtpFilterSelfManagedIoCleanup set the stop
 *       guard, drain timer -> work item -> timer, and prevent any cross-PowerEpoch
 *       writes even under concurrent reload/retry activity.
 */
static VOID TestHapticRecoverySuspendCleanupAndConcurrentReloadDuringRetryWindow(VOID)
{
    ResetMockState();
    WDFDRIVER drv = CreateTestDriver();
    WDFDEVICE dev = CreateTestTrackpad(drv);
    PDEVICE_CONTEXT ctx = PtpFilterGetContext(dev);

    SetMockRegistryGen(44);
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoInit(dev)));

    /* Subcase 14a: Initial worker times out -> retry 1 armed -> user runs RELOAD_SETTINGS */
    pthread_mutex_lock(&gMock.StateLock);
    gMock.FailNextFeatureSendCount = 1;
    pthread_mutex_unlock(&gMock.StateLock);

    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);
    CHECK(gMock.HapticRetryTimerActive == TRUE);
    CHECK(ctx->HapticFeedbackRetryCount == 1);

    /* User updates settings to gen 45 and applies via Control Panel */
    SetMockRegistryGen(45);
    CHECK(SendControlIoctl(IOCTL_PTPFILTER_RELOAD_SETTINGS, NULL, 0, NULL, 0, NULL) == STATUS_SUCCESS);
    LONG sendsAfterManualApply = gMock.FeatureSendsCompleted;
    LONG expectedGen = InterlockedCompareExchange(&ctx->HapticGeneration, 0, 0);
    CHECK(ctx->AppliedFeedbackClickGeneration == expectedGen);
    CHECK(ctx->AppliedFeedbackReleaseGeneration == expectedGen);
    CHECK(ctx->AppliedFeedbackClick == 0x2D2D2DUL);
    CHECK(ctx->AppliedFeedbackRelease == 0x2D2D2DUL);

    /* Pending retry timer fires -> worker converges with 0 extra HID reports & resets count */
    PtpFilterHapticRetryTimerCallback(ctx->HapticFeedbackRetryTimer);
    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);
    CHECK(gMock.FeatureSendsCompleted == sendsAfterManualApply);
    CHECK(ctx->HapticFeedbackRetryCount == 0);
    CHECK(gMock.HapticRetryTimerActive == FALSE);

    /* Subcase 14b: Arm retry again, then suspend -> must drain timer -> workitem -> timer */
    SetMockRegistryGen(46);
    pthread_mutex_lock(&gMock.StateLock);
    gMock.FailNextFeatureSendCount = 1;
    pthread_mutex_unlock(&gMock.StateLock);

    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);
    CHECK(gMock.HapticRetryTimerActive == TRUE);
    CHECK(ctx->HapticFeedbackRetryCount == 1);

    LONG flushesBeforeSuspend = gMock.HapticWorkItemFlushCount;
    LONG stopWaitsBeforeSuspend = gMock.HapticRetryTimerStopWaitCount;
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoSuspend(dev)));
    CHECK(ctx->HapticFeedbackRetryStopping == TRUE);
    CHECK(ctx->HapticFeedbackRetryCount == 0);
    CHECK(gMock.HapticRetryTimerActive == FALSE);
    CHECK(gMock.HapticWorkItemFlushCount >= flushesBeforeSuspend + 1);
    CHECK(gMock.HapticRetryTimerStopWaitCount >= stopWaitsBeforeSuspend + 2);

    /* Late timer/worker callbacks after suspend must be no-ops and never cross epochs */
    LONG enqueuesBefore = gMock.HapticWorkItemEnqueues;
    PtpFilterHapticRetryTimerCallback(ctx->HapticFeedbackRetryTimer);
    CHECK(gMock.HapticWorkItemEnqueues == enqueuesBefore);
    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);
    CHECK(gMock.HapticRetryTimerActive == FALSE);

    /* Restart, arm retry again, then cleanup/disconnect */
    CHECK(NT_SUCCESS(PtpFilterSelfManagedIoRestart(dev)));
    CHECK(ctx->HapticFeedbackRetryStopping == FALSE);
    pthread_mutex_lock(&gMock.StateLock);
    gMock.FailNextFeatureSendCount = 1;
    pthread_mutex_unlock(&gMock.StateLock);
    PtpFilterRecoveryTimerCallback(ctx->HidTransportRecoveryTimer);
    PtpFilterHapticWorkItemCallback(ctx->HapticFeedbackWorkItem);
    CHECK(gMock.HapticRetryTimerActive == TRUE);

    PtpFilterSelfManagedIoCleanup(dev);
    CHECK(ctx->HapticFeedbackRetryStopping == TRUE);
    CHECK(gMock.HapticRetryTimerActive == FALSE);
    CHECK(gMock.CrossEpochWrites == 0);
    CHECK(gMock.InterleavedWrites == 0);
    CHECK(gMock.TornPairs == 0);

    DestroyTestTrackpad(dev);
    DestroyTestDriver(drv);
    printf("PASS: TestHapticRecoverySuspendCleanupAndConcurrentReloadDuringRetryWindow\n");
}

int main(void)
{
    TestSlowReloadDoesNotBlockBattery();
    TestConcurrentReloadsSerializedByReloadLock();
    TestSimultaneousReloadAndSuspendNoEpochCrossing();
    TestSimultaneousReloadAndSuspendDisconnect();
    TestFailedRestartCannotAdmitIoAndBatteryIndependent();
    TestMultithreadedPowerAndDisconnectStress();
    TestAbortedReloadOnRejectedReleaseNotOverlap();
    TestRemovalAndReconnectDeletesAndRecreatesControlAndBatteryDevices();
    TestNewApplyWhileRecoveryIsWaiting();
    TestStaleRecoveryAndInitReadRejectedAcrossNewerReload();
    TestHapticRecoveryTransientTimeoutsConvergeWithBackoff();
    TestHapticRecoveryTargetNotReadyAndRundownRefusedRetriesAndConverges();
    TestHapticRecoveryExhaustsMaxRetriesAndStops();
    TestHapticRecoverySuspendCleanupAndConcurrentReloadDuringRetryWindow();
    printf("PASSED: %ld checks across all haptic reload, power-transition, removal/reconnect, and recovery scenarios.\n",
        (long)gChecksPassed);
    return 0;
}
