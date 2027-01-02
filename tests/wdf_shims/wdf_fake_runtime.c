// wdf_fake_runtime.c: Shared host-side KMDF/NT fake runtime for AmtPtpHidFilter tests.
#include "wdf_fake_runtime.h"

const UNICODE_STRING SDDL_DEVOBJ_SYS_ALL_ADM_ALL = {
    0, 0, NULL
};

WDF_FAKE_RUNTIME g_wdf_fake = {
    .DriverObject = NULL,
    .DefaultDevice = NULL,
    .DefaultWdmDevice = { 0 },
    .DefaultPdo = { 0 },
    .InterruptTime = 0,
    .PerfCounter = { .QuadPart = 0 },
    .PerfFreq = { .QuadPart = 10000000LL },
    .Hooks = { 0 },
    .StateLock = PTHREAD_MUTEX_INITIALIZER,
    .RundownLock = PTHREAD_MUTEX_INITIALIZER,
    .RundownCond = PTHREAD_COND_INITIALIZER,
};

VOID WdfFakeRuntimeReset(VOID)
{
    pthread_mutex_lock(&g_wdf_fake.StateLock);
    g_wdf_fake.DriverObject = NULL;
    g_wdf_fake.DefaultDevice = NULL;
    memset(&g_wdf_fake.DefaultWdmDevice, 0, sizeof(g_wdf_fake.DefaultWdmDevice));
    memset(&g_wdf_fake.DefaultPdo, 0, sizeof(g_wdf_fake.DefaultPdo));
    g_wdf_fake.InterruptTime = 0;
    g_wdf_fake.PerfCounter.QuadPart = 0;
    g_wdf_fake.PerfFreq.QuadPart = 10000000LL;
    memset(&g_wdf_fake.Hooks, 0, sizeof(g_wdf_fake.Hooks));
    pthread_mutex_unlock(&g_wdf_fake.StateLock);
}

VOID WdfFakeInitObject(MOCK_OBJECT *obj, WDF_FAKE_OBJ_TYPE type, MOCK_OBJECT *parent)
{
    memset(obj, 0, sizeof(*obj));
    obj->Type = type;
    obj->Parent = parent;
    obj->RefCount = 1;
    pthread_mutex_init(&obj->Lock, NULL);
    pthread_cond_init(&obj->Cond, NULL);
    obj->LockInitialized = TRUE;
    if (type == WDF_OBJ_TIMER) {
        pthread_mutex_init(&obj->TimerLock, NULL);
        pthread_cond_init(&obj->TimerCond, NULL);
        obj->TimerLockInitialized = TRUE;
    }
}

MOCK_OBJECT *WdfFakeAllocObject(WDF_FAKE_OBJ_TYPE type, MOCK_OBJECT *parent)
{
    MOCK_OBJECT *obj = (MOCK_OBJECT *)calloc(1, sizeof(MOCK_OBJECT));
    if (obj != NULL) {
        WdfFakeInitObject(obj, type, parent);
    }
    return obj;
}

VOID WdfFakeFreeObject(MOCK_OBJECT *obj)
{
    if (obj == NULL) {
        return;
    }
    if (obj->OwnsBuffer && obj->Buffer != NULL) {
        free(obj->Buffer);
        obj->Buffer = NULL;
    }
    if (obj->OwnsContext && obj->Context != NULL) {
        free(obj->Context);
        obj->Context = NULL;
    }
    if (obj->TimerLockInitialized) {
        pthread_cond_destroy(&obj->TimerCond);
        pthread_mutex_destroy(&obj->TimerLock);
        obj->TimerLockInitialized = FALSE;
    }
    if (obj->LockInitialized) {
        pthread_cond_destroy(&obj->Cond);
        pthread_mutex_destroy(&obj->Lock);
        obj->LockInitialized = FALSE;
    }
    free(obj);
}

VOID WdfFakeSetInterruptTime(ULONGLONG t)
{
    pthread_mutex_lock(&g_wdf_fake.StateLock);
    g_wdf_fake.InterruptTime = t;
    pthread_mutex_unlock(&g_wdf_fake.StateLock);
}

ULONGLONG WdfFakeGetInterruptTime(VOID)
{
    ULONGLONG t;
    pthread_mutex_lock(&g_wdf_fake.StateLock);
    t = g_wdf_fake.InterruptTime;
    pthread_mutex_unlock(&g_wdf_fake.StateLock);
    return t;
}

/* ============================================================================
 * Object / Context / Reference Counting
 * ============================================================================ */

PVOID MockGetContext(WDFOBJECT obj)
{
    if (g_wdf_fake.Hooks.MockGetContext != NULL) {
        return g_wdf_fake.Hooks.MockGetContext(obj);
    }
    return obj ? obj->Context : NULL;
}

VOID WdfObjectReference(WDFOBJECT handle)
{
    if (g_wdf_fake.Hooks.WdfObjectReference != NULL) {
        g_wdf_fake.Hooks.WdfObjectReference(handle);
        return;
    }
    if (handle != NULL) {
        InterlockedIncrement(&handle->RefCount);
    }
}

VOID WdfObjectDereference(WDFOBJECT handle)
{
    if (g_wdf_fake.Hooks.WdfObjectDereference != NULL) {
        g_wdf_fake.Hooks.WdfObjectDereference(handle);
        return;
    }
    if (handle != NULL) {
        LONG remaining = InterlockedDecrement(&handle->RefCount);
        if (remaining == 0 && handle->Deleted) {
            WdfFakeFreeObject(handle);
        }
    }
}

VOID WdfObjectDelete(WDFOBJECT obj)
{
    if (g_wdf_fake.Hooks.WdfObjectDelete != NULL) {
        g_wdf_fake.Hooks.WdfObjectDelete(obj);
        return;
    }
    if (obj == NULL) {
        return;
    }
    obj->Deleted = TRUE;
    if (obj->ChildMemory != NULL) {
        WDFMEMORY mem = obj->ChildMemory;
        obj->ChildMemory = NULL;
        WdfObjectDelete(mem);
    }
    WdfObjectDereference(obj);
}

/* ============================================================================
 * Synchronization Primitives (SpinLock, WaitLock, RundownProtection)
 * ============================================================================ */

NTSTATUS WdfSpinLockCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFSPINLOCK *lock)
{
    if (g_wdf_fake.Hooks.WdfSpinLockCreate != NULL) {
        return g_wdf_fake.Hooks.WdfSpinLockCreate(attrs, lock);
    }
    MOCK_OBJECT *obj = WdfFakeAllocObject(WDF_OBJ_SPINLOCK, attrs ? attrs->ParentObject : NULL);
    if (obj == NULL) {
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    *lock = obj;
    return STATUS_SUCCESS;
}

VOID WdfSpinLockAcquire(WDFSPINLOCK lock)
{
    if (g_wdf_fake.Hooks.WdfSpinLockAcquire != NULL) {
        g_wdf_fake.Hooks.WdfSpinLockAcquire(lock);
        return;
    }
    if (lock != NULL && lock->LockInitialized) {
        pthread_mutex_lock(&lock->Lock);
    }
}

VOID WdfSpinLockRelease(WDFSPINLOCK lock)
{
    if (g_wdf_fake.Hooks.WdfSpinLockRelease != NULL) {
        g_wdf_fake.Hooks.WdfSpinLockRelease(lock);
        return;
    }
    if (lock != NULL && lock->LockInitialized) {
        pthread_mutex_unlock(&lock->Lock);
    }
}

NTSTATUS WdfWaitLockCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFWAITLOCK *lock)
{
    if (g_wdf_fake.Hooks.WdfWaitLockCreate != NULL) {
        return g_wdf_fake.Hooks.WdfWaitLockCreate(attrs, lock);
    }
    MOCK_OBJECT *obj = WdfFakeAllocObject(WDF_OBJ_WAITLOCK, attrs ? attrs->ParentObject : NULL);
    if (obj == NULL) {
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    *lock = obj;
    return STATUS_SUCCESS;
}

NTSTATUS WdfWaitLockAcquire(WDFWAITLOCK lock, LARGE_INTEGER *timeout)
{
    if (g_wdf_fake.Hooks.WdfWaitLockAcquire != NULL) {
        return g_wdf_fake.Hooks.WdfWaitLockAcquire(lock, timeout);
    }
    UNREFERENCED_PARAMETER(timeout);
    if (lock != NULL && lock->LockInitialized) {
        pthread_mutex_lock(&lock->Lock);
    }
    return STATUS_SUCCESS;
}

VOID WdfWaitLockRelease(WDFWAITLOCK lock)
{
    if (g_wdf_fake.Hooks.WdfWaitLockRelease != NULL) {
        g_wdf_fake.Hooks.WdfWaitLockRelease(lock);
        return;
    }
    if (lock != NULL && lock->LockInitialized) {
        pthread_mutex_unlock(&lock->Lock);
    }
}

VOID ExInitializeRundownProtection(PEX_RUNDOWN_REF runRef)
{
    if (g_wdf_fake.Hooks.ExInitializeRundownProtection != NULL) {
        g_wdf_fake.Hooks.ExInitializeRundownProtection(runRef);
        return;
    }
    pthread_mutex_lock(&g_wdf_fake.RundownLock);
    runRef->ActiveCount = 0;
    runRef->RundownActive = 0;
    pthread_mutex_unlock(&g_wdf_fake.RundownLock);
}

VOID ExReInitializeRundownProtection(PEX_RUNDOWN_REF runRef)
{
    if (g_wdf_fake.Hooks.ExReInitializeRundownProtection != NULL) {
        g_wdf_fake.Hooks.ExReInitializeRundownProtection(runRef);
        return;
    }
    pthread_mutex_lock(&g_wdf_fake.RundownLock);
    runRef->ActiveCount = 0;
    runRef->RundownActive = 0;
    pthread_mutex_unlock(&g_wdf_fake.RundownLock);
}

BOOLEAN ExAcquireRundownProtection(PEX_RUNDOWN_REF runRef)
{
    if (g_wdf_fake.Hooks.ExAcquireRundownProtection != NULL) {
        return g_wdf_fake.Hooks.ExAcquireRundownProtection(runRef);
    }
    BOOLEAN ok = FALSE;
    pthread_mutex_lock(&g_wdf_fake.RundownLock);
    if (!runRef->RundownActive) {
        runRef->ActiveCount++;
        ok = TRUE;
    }
    pthread_mutex_unlock(&g_wdf_fake.RundownLock);
    return ok;
}

VOID ExReleaseRundownProtection(PEX_RUNDOWN_REF runRef)
{
    if (g_wdf_fake.Hooks.ExReleaseRundownProtection != NULL) {
        g_wdf_fake.Hooks.ExReleaseRundownProtection(runRef);
        return;
    }
    pthread_mutex_lock(&g_wdf_fake.RundownLock);
    runRef->ActiveCount--;
    if (runRef->ActiveCount == 0 && runRef->RundownActive) {
        pthread_cond_broadcast(&g_wdf_fake.RundownCond);
    }
    pthread_mutex_unlock(&g_wdf_fake.RundownLock);
}

VOID ExWaitForRundownProtectionRelease(PEX_RUNDOWN_REF runRef)
{
    if (g_wdf_fake.Hooks.ExWaitForRundownProtectionRelease != NULL) {
        g_wdf_fake.Hooks.ExWaitForRundownProtectionRelease(runRef);
        return;
    }
    pthread_mutex_lock(&g_wdf_fake.RundownLock);
    runRef->RundownActive = 1;
    while (runRef->ActiveCount > 0) {
        pthread_cond_wait(&g_wdf_fake.RundownCond, &g_wdf_fake.RundownLock);
    }
    pthread_mutex_unlock(&g_wdf_fake.RundownLock);
}

/* ============================================================================
 * Memory & Lookaside Lists
 * ============================================================================ */

NTSTATUS WdfLookasideListCreate(
    PWDF_OBJECT_ATTRIBUTES attrs,
    SIZE_T bufSize,
    ULONG poolType,
    PWDF_OBJECT_ATTRIBUTES memAttrs,
    ULONG poolTag,
    WDFLOOKASIDE *list)
{
    if (g_wdf_fake.Hooks.WdfLookasideListCreate != NULL) {
        return g_wdf_fake.Hooks.WdfLookasideListCreate(attrs, bufSize, poolType, memAttrs, poolTag, list);
    }
    UNREFERENCED_PARAMETER(poolType);
    UNREFERENCED_PARAMETER(memAttrs);
    UNREFERENCED_PARAMETER(poolTag);
    MOCK_OBJECT *obj = WdfFakeAllocObject(WDF_OBJ_LOOKASIDE, attrs ? attrs->ParentObject : NULL);
    if (obj == NULL) {
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    obj->BufferSize = bufSize;
    *list = obj;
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
    if (g_wdf_fake.Hooks.WdfMemoryCreate != NULL) {
        return g_wdf_fake.Hooks.WdfMemoryCreate(attrs, poolType, poolTag, size, mem, buf);
    }
    UNREFERENCED_PARAMETER(poolType);
    UNREFERENCED_PARAMETER(poolTag);
    MOCK_OBJECT *parent = attrs ? attrs->ParentObject : NULL;
    MOCK_OBJECT *obj = WdfFakeAllocObject(WDF_OBJ_MEMORY, parent);
    if (obj == NULL) {
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    if (size > 0) {
        obj->Buffer = (PUCHAR)calloc(1, size);
        if (obj->Buffer == NULL) {
            WdfFakeFreeObject(obj);
            return STATUS_INSUFFICIENT_RESOURCES;
        }
        obj->BufferSize = size;
        obj->OwnsBuffer = TRUE;
    }
    if (parent != NULL && parent->Type == WDF_OBJ_REQUEST) {
        parent->ChildMemory = obj;
    }
    *mem = obj;
    if (buf != NULL) {
        *buf = obj->Buffer;
    }
    return STATUS_SUCCESS;
}

NTSTATUS WdfMemoryCreatePreallocated(
    PWDF_OBJECT_ATTRIBUTES attrs,
    PVOID buf,
    SIZE_T size,
    WDFMEMORY *mem)
{
    if (g_wdf_fake.Hooks.WdfMemoryCreatePreallocated != NULL) {
        return g_wdf_fake.Hooks.WdfMemoryCreatePreallocated(attrs, buf, size, mem);
    }
    MOCK_OBJECT *parent = attrs ? attrs->ParentObject : NULL;
    MOCK_OBJECT *obj = WdfFakeAllocObject(WDF_OBJ_MEMORY, parent);
    if (obj == NULL) {
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    obj->Buffer = (PUCHAR)buf;
    obj->BufferSize = size;
    obj->OwnsBuffer = FALSE;
    if (parent != NULL && parent->Type == WDF_OBJ_REQUEST) {
        parent->ChildMemory = obj;
    }
    *mem = obj;
    return STATUS_SUCCESS;
}

NTSTATUS WdfMemoryCreateFromLookaside(WDFLOOKASIDE lookaside, WDFMEMORY *mem)
{
    if (g_wdf_fake.Hooks.WdfMemoryCreateFromLookaside != NULL) {
        return g_wdf_fake.Hooks.WdfMemoryCreateFromLookaside(lookaside, mem);
    }
    SIZE_T sz = (lookaside != NULL && lookaside->BufferSize > 0) ? lookaside->BufferSize : REPORT_BUFFER_SIZE;
    return WdfMemoryCreate(NULL, NonPagedPoolNx, 0, sz, mem, NULL);
}

PVOID WdfMemoryGetBuffer(WDFMEMORY mem, SIZE_T *size)
{
    if (g_wdf_fake.Hooks.WdfMemoryGetBuffer != NULL) {
        return g_wdf_fake.Hooks.WdfMemoryGetBuffer(mem, size);
    }
    if (size != NULL) {
        *size = mem ? mem->BufferSize : 0;
    }
    return mem ? mem->Buffer : NULL;
}

NTSTATUS WdfMemoryCopyFromBuffer(WDFMEMORY mem, SIZE_T offset, PVOID buf, SIZE_T numBytes)
{
    if (g_wdf_fake.Hooks.WdfMemoryCopyFromBuffer != NULL) {
        return g_wdf_fake.Hooks.WdfMemoryCopyFromBuffer(mem, offset, buf, numBytes);
    }
    if (mem == NULL || mem->Buffer == NULL) {
        return STATUS_INVALID_PARAMETER;
    }
    if (offset > mem->BufferSize || numBytes > mem->BufferSize - offset) {
        return STATUS_BUFFER_TOO_SMALL;
    }
    memcpy(mem->Buffer + offset, buf, numBytes);
    return STATUS_SUCCESS;
}

/* ============================================================================
 * Requests
 * ============================================================================ */

NTSTATUS WdfRequestCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFIOTARGET target, WDFREQUEST *req)
{
    if (g_wdf_fake.Hooks.WdfRequestCreate != NULL) {
        return g_wdf_fake.Hooks.WdfRequestCreate(attrs, target, req);
    }
    UNREFERENCED_PARAMETER(target);
    MOCK_OBJECT *obj = WdfFakeAllocObject(WDF_OBJ_REQUEST, attrs ? attrs->ParentObject : NULL);
    if (obj == NULL) {
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    if (attrs != NULL && attrs->ContextSizeOverride > 0) {
        obj->Context = calloc(1, attrs->ContextSizeOverride);
        if (obj->Context == NULL) {
            WdfFakeFreeObject(obj);
            return STATUS_INSUFFICIENT_RESOURCES;
        }
        obj->ContextSize = attrs->ContextSizeOverride;
        obj->OwnsContext = TRUE;
    }
    *req = obj;
    return STATUS_SUCCESS;
}

NTSTATUS WdfRequestReuse(WDFREQUEST req, PWDF_REQUEST_REUSE_PARAMS params)
{
    if (g_wdf_fake.Hooks.WdfRequestReuse != NULL) {
        return g_wdf_fake.Hooks.WdfRequestReuse(req, params);
    }
    if (req == NULL) {
        return STATUS_INVALID_PARAMETER;
    }
    req->Status = params ? params->Status : STATUS_SUCCESS;
    req->Information = 0;
    req->Formatted = FALSE;
    req->Reused = TRUE;
    req->Completed = FALSE;
    req->Requeued = FALSE;
    req->CompletionCb = NULL;
    req->CompletionCtx = NULL;
    return STATUS_SUCCESS;
}

VOID WdfRequestSetCompletionRoutine(
    WDFREQUEST req,
    PFN_WDF_REQUEST_COMPLETION_ROUTINE cb,
    WDFCONTEXT ctx)
{
    if (g_wdf_fake.Hooks.WdfRequestSetCompletionRoutine != NULL) {
        g_wdf_fake.Hooks.WdfRequestSetCompletionRoutine(req, cb, ctx);
        return;
    }
    if (req != NULL) {
        req->CompletionCb = cb;
        req->CompletionCtx = ctx;
    }
}

BOOLEAN WdfRequestSend(WDFREQUEST req, WDFIOTARGET target, PWDF_REQUEST_SEND_OPTIONS opts)
{
    if (g_wdf_fake.Hooks.WdfRequestSend != NULL) {
        return g_wdf_fake.Hooks.WdfRequestSend(req, target, opts);
    }
    UNREFERENCED_PARAMETER(req);
    UNREFERENCED_PARAMETER(target);
    UNREFERENCED_PARAMETER(opts);
    return FALSE;
}

NTSTATUS WdfRequestGetStatus(WDFREQUEST req)
{
    if (g_wdf_fake.Hooks.WdfRequestGetStatus != NULL) {
        return g_wdf_fake.Hooks.WdfRequestGetStatus(req);
    }
    return req ? req->Status : STATUS_UNSUCCESSFUL;
}

SIZE_T WdfRequestGetInformation(WDFREQUEST req)
{
    if (g_wdf_fake.Hooks.WdfRequestGetInformation != NULL) {
        return g_wdf_fake.Hooks.WdfRequestGetInformation(req);
    }
    return req ? req->Information : 0;
}

VOID WdfRequestSetInformation(WDFREQUEST req, SIZE_T info)
{
    if (g_wdf_fake.Hooks.WdfRequestSetInformation != NULL) {
        g_wdf_fake.Hooks.WdfRequestSetInformation(req, info);
        return;
    }
    if (req != NULL) {
        req->Information = info;
        req->SetInfoCalls++;
    }
}

VOID WdfRequestComplete(WDFREQUEST req, NTSTATUS status)
{
    if (g_wdf_fake.Hooks.WdfRequestComplete != NULL) {
        g_wdf_fake.Hooks.WdfRequestComplete(req, status);
        return;
    }
    if (req != NULL) {
        req->Status = status;
        req->Completed = TRUE;
    }
}

VOID WdfRequestCompleteWithInformation(WDFREQUEST req, NTSTATUS status, SIZE_T info)
{
    if (g_wdf_fake.Hooks.WdfRequestCompleteWithInformation != NULL) {
        g_wdf_fake.Hooks.WdfRequestCompleteWithInformation(req, status, info);
        return;
    }
    if (req != NULL) {
        req->Information = info;
        req->Status = status;
        req->Completed = TRUE;
    }
}

NTSTATUS WdfRequestForwardToIoQueue(WDFREQUEST req, WDFQUEUE queue)
{
    if (g_wdf_fake.Hooks.WdfRequestForwardToIoQueue != NULL) {
        return g_wdf_fake.Hooks.WdfRequestForwardToIoQueue(req, queue);
    }
    UNREFERENCED_PARAMETER(req);
    UNREFERENCED_PARAMETER(queue);
    return STATUS_SUCCESS;
}

NTSTATUS WdfRequestRequeue(WDFREQUEST req)
{
    if (g_wdf_fake.Hooks.WdfRequestRequeue != NULL) {
        return g_wdf_fake.Hooks.WdfRequestRequeue(req);
    }
    if (req != NULL) {
        req->Requeued = TRUE;
    }
    return STATUS_SUCCESS;
}

NTSTATUS WdfRequestRetrieveOutputMemory(WDFREQUEST req, WDFMEMORY *mem)
{
    if (g_wdf_fake.Hooks.WdfRequestRetrieveOutputMemory != NULL) {
        return g_wdf_fake.Hooks.WdfRequestRetrieveOutputMemory(req, mem);
    }
    if (req == NULL || req->OutMemory == NULL) {
        if (mem != NULL) {
            *mem = NULL;
        }
        return STATUS_NOT_SUPPORTED;
    }
    *mem = req->OutMemory;
    return STATUS_SUCCESS;
}

NTSTATUS WdfRequestRetrieveInputBuffer(
    WDFREQUEST req,
    SIZE_T minLen,
    PVOID *buf,
    SIZE_T *len)
{
    if (g_wdf_fake.Hooks.WdfRequestRetrieveInputBuffer != NULL) {
        return g_wdf_fake.Hooks.WdfRequestRetrieveInputBuffer(req, minLen, buf, len);
    }
    if (req == NULL || req->InputBuffer == NULL || req->InputBufferLen < minLen) {
        if (buf != NULL) {
            *buf = NULL;
        }
        if (len != NULL) {
            *len = 0;
        }
        return STATUS_BUFFER_TOO_SMALL;
    }
    *buf = req->InputBuffer;
    if (len != NULL) {
        *len = req->InputBufferLen;
    }
    return STATUS_SUCCESS;
}

NTSTATUS WdfRequestRetrieveOutputBuffer(
    WDFREQUEST req,
    SIZE_T minSize,
    PVOID *buf,
    SIZE_T *len)
{
    if (g_wdf_fake.Hooks.WdfRequestRetrieveOutputBuffer != NULL) {
        return g_wdf_fake.Hooks.WdfRequestRetrieveOutputBuffer(req, minSize, buf, len);
    }
    if (req == NULL || req->OutputBuffer == NULL || req->OutputBufferLen < minSize) {
        if (buf != NULL) {
            *buf = NULL;
        }
        if (len != NULL) {
            *len = 0;
        }
        return STATUS_BUFFER_TOO_SMALL;
    }
    *buf = req->OutputBuffer;
    if (len != NULL) {
        *len = req->OutputBufferLen;
    }
    return STATUS_SUCCESS;
}

VOID WdfRequestFormatRequestUsingCurrentType(WDFREQUEST req)
{
    if (g_wdf_fake.Hooks.WdfRequestFormatRequestUsingCurrentType != NULL) {
        g_wdf_fake.Hooks.WdfRequestFormatRequestUsingCurrentType(req);
        return;
    }
    UNREFERENCED_PARAMETER(req);
}

VOID WdfRequestGetParameters(WDFREQUEST req, PWDF_REQUEST_PARAMETERS params)
{
    if (g_wdf_fake.Hooks.WdfRequestGetParameters != NULL) {
        g_wdf_fake.Hooks.WdfRequestGetParameters(req, params);
        return;
    }
    if (req != NULL && params != NULL) {
        *params = req->Params;
    }
}

PIRP WdfRequestWdmGetIrp(WDFREQUEST req)
{
    if (g_wdf_fake.Hooks.WdfRequestWdmGetIrp != NULL) {
        return g_wdf_fake.Hooks.WdfRequestWdmGetIrp(req);
    }
    return req ? &req->Irp : NULL;
}

/* ============================================================================
 * I/O Targets & Queues
 * ============================================================================ */

NTSTATUS WdfIoTargetCreate(
    WDFDEVICE dev,
    PWDF_OBJECT_ATTRIBUTES attrs,
    WDFIOTARGET *target)
{
    if (g_wdf_fake.Hooks.WdfIoTargetCreate != NULL) {
        return g_wdf_fake.Hooks.WdfIoTargetCreate(dev, attrs, target);
    }
    MOCK_OBJECT *parent = (attrs && attrs->ParentObject) ? attrs->ParentObject : dev;
    MOCK_OBJECT *obj = WdfFakeAllocObject(WDF_OBJ_IOTARGET, parent);
    if (obj == NULL) {
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    *target = obj;
    return STATUS_SUCCESS;
}

NTSTATUS WdfIoTargetOpen(WDFIOTARGET target, PWDF_IO_TARGET_OPEN_PARAMS params)
{
    if (g_wdf_fake.Hooks.WdfIoTargetOpen != NULL) {
        return g_wdf_fake.Hooks.WdfIoTargetOpen(target, params);
    }
    UNREFERENCED_PARAMETER(params);
    if (target != NULL) {
        target->TargetActive = TRUE;
        __atomic_store_n(&target->TargetStarted, TRUE, __ATOMIC_RELEASE);
        target->TargetPurged = FALSE;
    }
    return STATUS_SUCCESS;
}

NTSTATUS WdfIoTargetStart(WDFIOTARGET target)
{
    if (g_wdf_fake.Hooks.WdfIoTargetStart != NULL) {
        return g_wdf_fake.Hooks.WdfIoTargetStart(target);
    }
    if (target != NULL) {
        __atomic_store_n(&target->TargetStarted, TRUE, __ATOMIC_RELEASE);
        target->TargetActive = TRUE;
        target->TargetPurged = FALSE;
    }
    return STATUS_SUCCESS;
}

VOID WdfIoTargetPurge(WDFIOTARGET target, WDF_IO_TARGET_PURGE_IO_ACTION action)
{
    if (g_wdf_fake.Hooks.WdfIoTargetPurge != NULL) {
        g_wdf_fake.Hooks.WdfIoTargetPurge(target, action);
        return;
    }
    UNREFERENCED_PARAMETER(action);
    if (target != NULL) {
        __atomic_store_n(&target->TargetStarted, FALSE, __ATOMIC_RELEASE);
        target->TargetActive = FALSE;
        target->TargetPurged = TRUE;
    }
}

PDEVICE_OBJECT WdfIoTargetWdmGetTargetDeviceObject(WDFIOTARGET target)
{
    if (g_wdf_fake.Hooks.WdfIoTargetWdmGetTargetDeviceObject != NULL) {
        return g_wdf_fake.Hooks.WdfIoTargetWdmGetTargetDeviceObject(target);
    }
    UNREFERENCED_PARAMETER(target);
    return &g_wdf_fake.DefaultWdmDevice;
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
    if (g_wdf_fake.Hooks.WdfIoTargetFormatRequestForInternalIoctl != NULL) {
        return g_wdf_fake.Hooks.WdfIoTargetFormatRequestForInternalIoctl(
            target, req, ioctl, inBuf, inOff, outBuf, outOff);
    }
    UNREFERENCED_PARAMETER(target);
    UNREFERENCED_PARAMETER(inBuf);
    UNREFERENCED_PARAMETER(inOff);
    UNREFERENCED_PARAMETER(outOff);
    if (req != NULL) {
        req->Ioctl = ioctl;
        req->OutMemory = outBuf;
        req->Formatted = TRUE;
    }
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
    if (g_wdf_fake.Hooks.WdfIoTargetSendInternalIoctlSynchronously != NULL) {
        return g_wdf_fake.Hooks.WdfIoTargetSendInternalIoctlSynchronously(
            target, req, ioctl, inDesc, outDesc, opts, bytes);
    }
    UNREFERENCED_PARAMETER(target);
    UNREFERENCED_PARAMETER(req);
    UNREFERENCED_PARAMETER(ioctl);
    UNREFERENCED_PARAMETER(inDesc);
    UNREFERENCED_PARAMETER(outDesc);
    UNREFERENCED_PARAMETER(opts);
    if (bytes != NULL) {
        *bytes = 0;
    }
    return STATUS_SUCCESS;
}

NTSTATUS WdfIoQueueCreate(
    WDFDEVICE dev,
    PWDF_IO_QUEUE_CONFIG cfg,
    PWDF_OBJECT_ATTRIBUTES attrs,
    WDFQUEUE *queue)
{
    if (g_wdf_fake.Hooks.WdfIoQueueCreate != NULL) {
        return g_wdf_fake.Hooks.WdfIoQueueCreate(dev, cfg, attrs, queue);
    }
    MOCK_OBJECT *obj = WdfFakeAllocObject(WDF_OBJ_QUEUE, dev);
    if (obj == NULL) {
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    if (cfg != NULL) {
        obj->QueueIoDeviceControl = cfg->EvtIoDeviceControl;
    }
    if (attrs != NULL && attrs->ContextSizeOverride > 0) {
        obj->Context = calloc(1, attrs->ContextSizeOverride);
        obj->ContextSize = attrs->ContextSizeOverride;
        obj->OwnsContext = TRUE;
    }
    if (dev != NULL) {
        dev->ChildQueue = obj;
    }
    *queue = obj;
    return STATUS_SUCCESS;
}

WDFDEVICE WdfIoQueueGetDevice(WDFQUEUE queue)
{
    if (g_wdf_fake.Hooks.WdfIoQueueGetDevice != NULL) {
        return g_wdf_fake.Hooks.WdfIoQueueGetDevice(queue);
    }
    if (queue != NULL && queue->Parent != NULL) {
        return queue->Parent;
    }
    return g_wdf_fake.DefaultDevice;
}

VOID WdfIoQueueGetState(WDFQUEUE queue, ULONG *queueRequests, ULONG *driverRequests)
{
    if (g_wdf_fake.Hooks.WdfIoQueueGetState != NULL) {
        g_wdf_fake.Hooks.WdfIoQueueGetState(queue, queueRequests, driverRequests);
        return;
    }
    UNREFERENCED_PARAMETER(queue);
    if (queueRequests != NULL) {
        *queueRequests = 0;
    }
    if (driverRequests != NULL) {
        *driverRequests = 0;
    }
}

NTSTATUS WdfIoQueueRetrieveNextRequest(WDFQUEUE queue, WDFREQUEST *req)
{
    if (g_wdf_fake.Hooks.WdfIoQueueRetrieveNextRequest != NULL) {
        return g_wdf_fake.Hooks.WdfIoQueueRetrieveNextRequest(queue, req);
    }
    UNREFERENCED_PARAMETER(queue);
    if (req != NULL) {
        *req = NULL;
    }
    return STATUS_NO_MORE_ENTRIES;
}

/* ============================================================================
 * Timers & Work Items
 * ============================================================================ */

NTSTATUS WdfTimerCreate(WDF_TIMER_CONFIG *cfg, PWDF_OBJECT_ATTRIBUTES attrs, WDFTIMER *timer)
{
    if (g_wdf_fake.Hooks.WdfTimerCreate != NULL) {
        return g_wdf_fake.Hooks.WdfTimerCreate(cfg, attrs, timer);
    }
    MOCK_OBJECT *obj = WdfFakeAllocObject(WDF_OBJ_TIMER, attrs ? attrs->ParentObject : NULL);
    if (obj == NULL) {
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    if (cfg != NULL) {
        obj->TimerCb = cfg->EvtTimerFunc;
    }
    *timer = obj;
    return STATUS_SUCCESS;
}

BOOLEAN WdfTimerStart(WDFTIMER timer, LONGLONG dueTime)
{
    if (g_wdf_fake.Hooks.WdfTimerStart != NULL) {
        return g_wdf_fake.Hooks.WdfTimerStart(timer, dueTime);
    }
    UNREFERENCED_PARAMETER(timer);
    UNREFERENCED_PARAMETER(dueTime);
    return TRUE;
}

BOOLEAN WdfTimerStop(WDFTIMER timer, BOOLEAN wait)
{
    if (g_wdf_fake.Hooks.WdfTimerStop != NULL) {
        return g_wdf_fake.Hooks.WdfTimerStop(timer, wait);
    }
    UNREFERENCED_PARAMETER(timer);
    UNREFERENCED_PARAMETER(wait);
    return TRUE;
}

WDFDEVICE WdfTimerGetParentObject(WDFTIMER timer)
{
    if (g_wdf_fake.Hooks.WdfTimerGetParentObject != NULL) {
        return g_wdf_fake.Hooks.WdfTimerGetParentObject(timer);
    }
    if (timer != NULL && timer->Parent != NULL) {
        return timer->Parent;
    }
    return g_wdf_fake.DefaultDevice;
}

NTSTATUS WdfWorkItemCreate(
    WDF_WORKITEM_CONFIG *cfg,
    PWDF_OBJECT_ATTRIBUTES attrs,
    WDFWORKITEM *wi)
{
    if (g_wdf_fake.Hooks.WdfWorkItemCreate != NULL) {
        return g_wdf_fake.Hooks.WdfWorkItemCreate(cfg, attrs, wi);
    }
    MOCK_OBJECT *obj = WdfFakeAllocObject(WDF_OBJ_WORKITEM, attrs ? attrs->ParentObject : NULL);
    if (obj == NULL) {
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    if (cfg != NULL) {
        obj->WorkItemCb = cfg->EvtWorkItemFunc;
    }
    *wi = obj;
    return STATUS_SUCCESS;
}

VOID WdfWorkItemEnqueue(WDFWORKITEM workItem)
{
    if (g_wdf_fake.Hooks.WdfWorkItemEnqueue != NULL) {
        g_wdf_fake.Hooks.WdfWorkItemEnqueue(workItem);
        return;
    }
    UNREFERENCED_PARAMETER(workItem);
}

VOID WdfWorkItemFlush(WDFWORKITEM workItem)
{
    if (g_wdf_fake.Hooks.WdfWorkItemFlush != NULL) {
        g_wdf_fake.Hooks.WdfWorkItemFlush(workItem);
        return;
    }
    UNREFERENCED_PARAMETER(workItem);
}

WDFDEVICE WdfWorkItemGetParentObject(WDFWORKITEM workItem)
{
    if (g_wdf_fake.Hooks.WdfWorkItemGetParentObject != NULL) {
        return g_wdf_fake.Hooks.WdfWorkItemGetParentObject(workItem);
    }
    if (workItem != NULL && workItem->Parent != NULL) {
        return workItem->Parent;
    }
    return g_wdf_fake.DefaultDevice;
}

/* ============================================================================
 * Device & Control Device
 * ============================================================================ */

WDFDRIVER WdfGetDriver(VOID)
{
    if (g_wdf_fake.Hooks.WdfGetDriver != NULL) {
        return g_wdf_fake.Hooks.WdfGetDriver();
    }
    return g_wdf_fake.DriverObject;
}

WDFDRIVER WdfDeviceGetDriver(WDFDEVICE dev)
{
    if (g_wdf_fake.Hooks.WdfDeviceGetDriver != NULL) {
        return g_wdf_fake.Hooks.WdfDeviceGetDriver(dev);
    }
    UNREFERENCED_PARAMETER(dev);
    return g_wdf_fake.DriverObject;
}

VOID WdfDeviceSetFailed(WDFDEVICE dev, WDF_DEVICE_FAILED_ACTION action)
{
    if (g_wdf_fake.Hooks.WdfDeviceSetFailed != NULL) {
        g_wdf_fake.Hooks.WdfDeviceSetFailed(dev, action);
        return;
    }
    UNREFERENCED_PARAMETER(dev);
    UNREFERENCED_PARAMETER(action);
}

VOID WdfDeviceInitSetPnpPowerEventCallbacks(
    PWDFDEVICE_INIT init,
    WDF_PNPPOWER_EVENT_CALLBACKS *cb)
{
    if (g_wdf_fake.Hooks.WdfDeviceInitSetPnpPowerEventCallbacks != NULL) {
        g_wdf_fake.Hooks.WdfDeviceInitSetPnpPowerEventCallbacks(init, cb);
        return;
    }
    UNREFERENCED_PARAMETER(init);
    UNREFERENCED_PARAMETER(cb);
}

NTSTATUS WdfDeviceCreate(
    PWDFDEVICE_INIT *init,
    PWDF_OBJECT_ATTRIBUTES attrs,
    WDFDEVICE *dev)
{
    if (g_wdf_fake.Hooks.WdfDeviceCreate != NULL) {
        return g_wdf_fake.Hooks.WdfDeviceCreate(init, attrs, dev);
    }
    if (init != NULL && *init != NULL) {
        WdfDeviceInitFree(*init);
        *init = NULL;
    }
    MOCK_OBJECT *obj = WdfFakeAllocObject(WDF_OBJ_DEVICE, attrs ? attrs->ParentObject : NULL);
    if (obj == NULL) {
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    if (attrs != NULL && attrs->ContextSizeOverride > 0) {
        obj->Context = calloc(1, attrs->ContextSizeOverride);
        if (obj->Context == NULL) {
            WdfFakeFreeObject(obj);
            return STATUS_INSUFFICIENT_RESOURCES;
        }
        obj->ContextSize = attrs->ContextSizeOverride;
        obj->OwnsContext = TRUE;
    }
    *dev = obj;
    return STATUS_SUCCESS;
}

PDEVICE_OBJECT WdfDeviceWdmGetDeviceObject(WDFDEVICE dev)
{
    if (g_wdf_fake.Hooks.WdfDeviceWdmGetDeviceObject != NULL) {
        return g_wdf_fake.Hooks.WdfDeviceWdmGetDeviceObject(dev);
    }
    UNREFERENCED_PARAMETER(dev);
    return &g_wdf_fake.DefaultWdmDevice;
}

PDEVICE_OBJECT WdfDeviceWdmGetPhysicalDevice(WDFDEVICE dev)
{
    if (g_wdf_fake.Hooks.WdfDeviceWdmGetPhysicalDevice != NULL) {
        return g_wdf_fake.Hooks.WdfDeviceWdmGetPhysicalDevice(dev);
    }
    UNREFERENCED_PARAMETER(dev);
    return &g_wdf_fake.DefaultPdo;
}

NTSTATUS WdfDeviceCreateDeviceInterface(WDFDEVICE dev, const int *guid, PVOID ref)
{
    if (g_wdf_fake.Hooks.WdfDeviceCreateDeviceInterface != NULL) {
        return g_wdf_fake.Hooks.WdfDeviceCreateDeviceInterface(dev, guid, ref);
    }
    UNREFERENCED_PARAMETER(dev);
    UNREFERENCED_PARAMETER(guid);
    UNREFERENCED_PARAMETER(ref);
    return STATUS_SUCCESS;
}

PWDFDEVICE_INIT WdfControlDeviceInitAllocate(WDFDRIVER driver, PCUNICODE_STRING sddl)
{
    if (g_wdf_fake.Hooks.WdfControlDeviceInitAllocate != NULL) {
        return g_wdf_fake.Hooks.WdfControlDeviceInitAllocate(driver, sddl);
    }
    UNREFERENCED_PARAMETER(sddl);
    return WdfFakeAllocObject(WDF_OBJ_DEVICE_INIT, driver);
}

NTSTATUS WdfDeviceInitAssignName(PWDFDEVICE_INIT init, PCUNICODE_STRING name)
{
    if (g_wdf_fake.Hooks.WdfDeviceInitAssignName != NULL) {
        return g_wdf_fake.Hooks.WdfDeviceInitAssignName(init, name);
    }
    UNREFERENCED_PARAMETER(init);
    UNREFERENCED_PARAMETER(name);
    return STATUS_SUCCESS;
}

VOID WdfDeviceInitFree(PWDFDEVICE_INIT init)
{
    if (g_wdf_fake.Hooks.WdfDeviceInitFree != NULL) {
        g_wdf_fake.Hooks.WdfDeviceInitFree(init);
        return;
    }
    if (init != NULL) {
        WdfFakeFreeObject(init);
    }
}

VOID WdfDeviceInitSetFileObjectConfig(
    PWDFDEVICE_INIT init,
    PWDF_FILEOBJECT_CONFIG cfg,
    PWDF_OBJECT_ATTRIBUTES attrs)
{
    if (g_wdf_fake.Hooks.WdfDeviceInitSetFileObjectConfig != NULL) {
        g_wdf_fake.Hooks.WdfDeviceInitSetFileObjectConfig(init, cfg, attrs);
        return;
    }
    UNREFERENCED_PARAMETER(init);
    UNREFERENCED_PARAMETER(cfg);
    UNREFERENCED_PARAMETER(attrs);
}

VOID WdfDeviceInitSetExclusive(PWDFDEVICE_INIT init, BOOLEAN exclusive)
{
    UNREFERENCED_PARAMETER(init);
    UNREFERENCED_PARAMETER(exclusive);
}

VOID WdfDeviceInitSetIoType(PWDFDEVICE_INIT init, ULONG ioType)
{
    UNREFERENCED_PARAMETER(init);
    UNREFERENCED_PARAMETER(ioType);
}

NTSTATUS WdfDeviceCreateSymbolicLink(WDFDEVICE dev, PCUNICODE_STRING symLink)
{
    if (g_wdf_fake.Hooks.WdfDeviceCreateSymbolicLink != NULL) {
        return g_wdf_fake.Hooks.WdfDeviceCreateSymbolicLink(dev, symLink);
    }
    UNREFERENCED_PARAMETER(dev);
    UNREFERENCED_PARAMETER(symLink);
    return STATUS_SUCCESS;
}

VOID WdfControlFinishInitializing(WDFDEVICE dev)
{
    if (g_wdf_fake.Hooks.WdfControlFinishInitializing != NULL) {
        g_wdf_fake.Hooks.WdfControlFinishInitializing(dev);
        return;
    }
    UNREFERENCED_PARAMETER(dev);
}

WDFDEVICE WdfFileObjectGetDevice(WDFFILEOBJECT fileObj)
{
    if (g_wdf_fake.Hooks.WdfFileObjectGetDevice != NULL) {
        return g_wdf_fake.Hooks.WdfFileObjectGetDevice(fileObj);
    }
    if (fileObj != NULL && fileObj->Parent != NULL) {
        return fileObj->Parent;
    }
    return g_wdf_fake.DefaultDevice;
}

/* ============================================================================
 * WDM / Kernel Utilities (Io*, Ob*, Ke*)
 * ============================================================================ */

PIO_WORKITEM IoAllocateWorkItem(PDEVICE_OBJECT devObj)
{
    if (g_wdf_fake.Hooks.IoAllocateWorkItem != NULL) {
        return g_wdf_fake.Hooks.IoAllocateWorkItem(devObj);
    }
    struct _IO_WORKITEM *wi = (struct _IO_WORKITEM *)calloc(1, sizeof(struct _IO_WORKITEM));
    if (wi != NULL) {
        wi->DeviceObject = devObj;
    }
    return wi;
}

VOID IoQueueWorkItem(
    PIO_WORKITEM wi,
    PIO_WORKITEM_ROUTINE routine,
    WORK_QUEUE_TYPE queueType,
    PVOID ctx)
{
    if (g_wdf_fake.Hooks.IoQueueWorkItem != NULL) {
        g_wdf_fake.Hooks.IoQueueWorkItem(wi, routine, queueType, ctx);
        return;
    }
    UNREFERENCED_PARAMETER(queueType);
    if (wi != NULL && routine != NULL) {
        routine(wi->DeviceObject, ctx);
    }
}

VOID IoFreeWorkItem(PIO_WORKITEM wi)
{
    if (g_wdf_fake.Hooks.IoFreeWorkItem != NULL) {
        g_wdf_fake.Hooks.IoFreeWorkItem(wi);
        return;
    }
    free(wi);
}

NTSTATUS IoSetDevicePropertyData(
    PDEVICE_OBJECT pdo,
    const VOID *key,
    ULONG lcid,
    ULONG flags,
    ULONG type,
    ULONG size,
    PVOID data)
{
    if (g_wdf_fake.Hooks.IoSetDevicePropertyData != NULL) {
        return g_wdf_fake.Hooks.IoSetDevicePropertyData(pdo, key, lcid, flags, type, size, data);
    }
    UNREFERENCED_PARAMETER(pdo);
    UNREFERENCED_PARAMETER(key);
    UNREFERENCED_PARAMETER(lcid);
    UNREFERENCED_PARAMETER(flags);
    UNREFERENCED_PARAMETER(type);
    UNREFERENCED_PARAMETER(size);
    UNREFERENCED_PARAMETER(data);
    return STATUS_SUCCESS;
}

VOID ObReferenceObject(PVOID obj)
{
    if (g_wdf_fake.Hooks.ObReferenceObject != NULL) {
        g_wdf_fake.Hooks.ObReferenceObject(obj);
        return;
    }
    UNREFERENCED_PARAMETER(obj);
}

VOID ObDereferenceObject(PVOID obj)
{
    if (g_wdf_fake.Hooks.ObDereferenceObject != NULL) {
        g_wdf_fake.Hooks.ObDereferenceObject(obj);
        return;
    }
    UNREFERENCED_PARAMETER(obj);
}

LARGE_INTEGER KeQueryPerformanceCounter(LARGE_INTEGER *freq)
{
    if (g_wdf_fake.Hooks.KeQueryPerformanceCounter != NULL) {
        return g_wdf_fake.Hooks.KeQueryPerformanceCounter(freq);
    }
    LARGE_INTEGER counter;
    pthread_mutex_lock(&g_wdf_fake.StateLock);
    if (freq != NULL) {
        *freq = g_wdf_fake.PerfFreq;
    }
    g_wdf_fake.PerfCounter.QuadPart += 10000LL;
    counter = g_wdf_fake.PerfCounter;
    pthread_mutex_unlock(&g_wdf_fake.StateLock);
    return counter;
}

ULONGLONG KeQueryInterruptTime(VOID)
{
    if (g_wdf_fake.Hooks.KeQueryInterruptTime != NULL) {
        return g_wdf_fake.Hooks.KeQueryInterruptTime();
    }
    return WdfFakeGetInterruptTime();
}

/* ============================================================================
 * AmtPtpHidFilter Driver-Level Stubs (Registry, Queue, Detour)
 * ============================================================================ */

VOID PtpFilterReadSettings(PDRIVER_CONTEXT driverCtx)
{
    if (g_wdf_fake.Hooks.PtpFilterReadSettings != NULL) {
        g_wdf_fake.Hooks.PtpFilterReadSettings(driverCtx);
        return;
    }
    UNREFERENCED_PARAMETER(driverCtx);
}

ULONG PtpFilterReadSettingValue(PWCHAR settingName, ULONG defaultValue)
{
    if (g_wdf_fake.Hooks.PtpFilterReadSettingValue != NULL) {
        return g_wdf_fake.Hooks.PtpFilterReadSettingValue(settingName, defaultValue);
    }
    UNREFERENCED_PARAMETER(settingName);
    return defaultValue;
}

NTSTATUS PtpFilterDetourWindowsHIDStack(WDFDEVICE dev)
{
    if (g_wdf_fake.Hooks.PtpFilterDetourWindowsHIDStack != NULL) {
        return g_wdf_fake.Hooks.PtpFilterDetourWindowsHIDStack(dev);
    }
    UNREFERENCED_PARAMETER(dev);
    return STATUS_SUCCESS;
}

NTSTATUS PtpFilterIoQueueInitialize(WDFDEVICE dev)
{
    if (g_wdf_fake.Hooks.PtpFilterIoQueueInitialize != NULL) {
        return g_wdf_fake.Hooks.PtpFilterIoQueueInitialize(dev);
    }
    UNREFERENCED_PARAMETER(dev);
    return STATUS_SUCCESS;
}

/* ============================================================================
 * Weak Cross-TU Driver Stubs (automatically overridden when real TU is linked)
 * ============================================================================ */

__attribute__((weak))
VOID PtpFilterResetThreeFingerDrag(WDFDEVICE dev)
{
    if (g_wdf_fake.Hooks.PtpFilterResetThreeFingerDrag != NULL) {
        g_wdf_fake.Hooks.PtpFilterResetThreeFingerDrag(dev);
        return;
    }
    UNREFERENCED_PARAMETER(dev);
}

__attribute__((weak))
VOID PtpBatteryInitialize(WDFDEVICE dev)
{
    if (g_wdf_fake.Hooks.PtpBatteryInitialize != NULL) {
        g_wdf_fake.Hooks.PtpBatteryInitialize(dev);
        return;
    }
    UNREFERENCED_PARAMETER(dev);
}

__attribute__((weak))
VOID PtpBatteryStart(WDFDEVICE dev)
{
    if (g_wdf_fake.Hooks.PtpBatteryStart != NULL) {
        g_wdf_fake.Hooks.PtpBatteryStart(dev);
        return;
    }
    UNREFERENCED_PARAMETER(dev);
}

__attribute__((weak))
NTSTATUS PtpBatterySuspend(WDFDEVICE dev)
{
    if (g_wdf_fake.Hooks.PtpBatterySuspend != NULL) {
        return g_wdf_fake.Hooks.PtpBatterySuspend(dev);
    }
    UNREFERENCED_PARAMETER(dev);
    return STATUS_SUCCESS;
}

__attribute__((weak))
VOID PtpBatteryCleanup(WDFDEVICE dev)
{
    if (g_wdf_fake.Hooks.PtpBatteryCleanup != NULL) {
        g_wdf_fake.Hooks.PtpBatteryCleanup(dev);
        return;
    }
    UNREFERENCED_PARAMETER(dev);
}

__attribute__((weak))
NTSTATUS PtpFilterCreateControlDevice(WDFDRIVER driver)
{
    UNREFERENCED_PARAMETER(driver);
    return STATUS_SUCCESS;
}

__attribute__((weak))
VOID PtpFilterDeleteControlDevice(WDFOBJECT ctx)
{
    UNREFERENCED_PARAMETER(ctx);
}

__attribute__((weak))
VOID PtpFilterHapticTrackpadAdded(WDFDRIVER driver)
{
    UNREFERENCED_PARAMETER(driver);
}

__attribute__((weak))
VOID PtpFilterHapticTrackpadStarted(WDFDEVICE dev)
{
    UNREFERENCED_PARAMETER(dev);
}

__attribute__((weak))
VOID PtpFilterHapticTrackpadStopped(WDFDEVICE dev)
{
    UNREFERENCED_PARAMETER(dev);
}

__attribute__((weak))
VOID PtpFilterHapticTrackpadRemoved(WDFDEVICE dev)
{
    UNREFERENCED_PARAMETER(dev);
}

__attribute__((weak))
VOID PtpFilterBatteryTrackpadStarted(WDFDEVICE dev)
{
    UNREFERENCED_PARAMETER(dev);
}

__attribute__((weak))
VOID PtpFilterBatteryTrackpadStopped(WDFDEVICE dev)
{
    UNREFERENCED_PARAMETER(dev);
}

__attribute__((weak))
VOID PtpFilterInputReplenishTransportRequests(WDFDEVICE dev)
{
    UNREFERENCED_PARAMETER(dev);
}

__attribute__((weak))
VOID PtpFilterThreeFingerDragTimerCallback(WDFTIMER timer)
{
    UNREFERENCED_PARAMETER(timer);
}

__attribute__((weak))
VOID PtpFilterWorkItemCallback(WDFWORKITEM workItem)
{
    UNREFERENCED_PARAMETER(workItem);
}
