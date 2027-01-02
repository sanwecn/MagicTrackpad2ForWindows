// wdf_fake_runtime.h: Shared host-side KMDF/NT fake runtime for AmtPtpHidFilter tests.
#pragma once

#include <Driver.h>
#include <pthread.h>

typedef enum _WDF_FAKE_OBJ_TYPE {
    WDF_OBJ_GENERIC = 0,
    WDF_OBJ_DRIVER,
    WDF_OBJ_DEVICE,
    WDF_OBJ_CONTROL_DEVICE,
    WDF_OBJ_QUEUE,
    WDF_OBJ_REQUEST,
    WDF_OBJ_MEMORY,
    WDF_OBJ_IOTARGET,
    WDF_OBJ_TIMER,
    WDF_OBJ_WORKITEM,
    WDF_OBJ_LOOKASIDE,
    WDF_OBJ_SPINLOCK,
    WDF_OBJ_WAITLOCK,
    WDF_OBJ_FILEOBJECT,
    WDF_OBJ_DEVICE_INIT
} WDF_FAKE_OBJ_TYPE;

typedef struct _MOCK_OBJECT {
    WDF_FAKE_OBJ_TYPE Type;
    struct _MOCK_OBJECT *Parent;
    struct _MOCK_OBJECT *ChildMemory;
    struct _MOCK_OBJECT *ChildQueue;
    PVOID Context;
    SIZE_T ContextSize;
    BOOLEAN OwnsContext;
    PUCHAR Buffer;
    SIZE_T BufferSize;
    BOOLEAN OwnsBuffer;
    volatile LONG RefCount;
    BOOLEAN Deleted;
    BOOLEAN Formatted;
    BOOLEAN Reused;
    BOOLEAN TargetStarted;
    BOOLEAN TargetPurged;
    BOOLEAN TargetActive;
    BOOLEAN IsHapticTarget;
    LONG InFlightOnTarget;
    ULONG Ioctl;
    volatile LONG InWdfRequestSend;
    volatile LONG InFlight;
    NTSTATUS Status;
    SIZE_T Information;
    int SetInfoCalls;
    BOOLEAN Completed;
    BOOLEAN Requeued;
    PVOID InputBuffer;
    SIZE_T InputBufferLen;
    PVOID OutputBuffer;
    SIZE_T OutputBufferLen;
    WDFMEMORY OutMemory;
    PFN_WDF_REQUEST_COMPLETION_ROUTINE CompletionCb;
    WDFCONTEXT CompletionCtx;
    EVT_WDF_TIMER *TimerCb;
    EVT_WDF_WORKITEM *WorkItemCb;
    PFN_WDF_IO_QUEUE_IO_DEVICE_CONTROL QueueIoDeviceControl;
    IRP Irp;
    WDF_REQUEST_PARAMETERS Params;
    pthread_mutex_t Lock;
    pthread_cond_t Cond;
    BOOLEAN LockInitialized;
    volatile LONG LockOwnerTid;
    /* Timer tracking fields (initialized for WDF_OBJ_TIMER) */
    pthread_mutex_t TimerLock;
    pthread_cond_t TimerCond;
    BOOLEAN TimerLockInitialized;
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
    PVOID UserData;
} MOCK_OBJECT, WDF_FAKE_OBJECT;

struct _IO_WORKITEM {
    PDEVICE_OBJECT DeviceObject;
    PIO_WORKITEM_ROUTINE Routine;
    PVOID Context;
};

typedef struct _WDF_FAKE_HOOKS {
    PVOID (*MockGetContext)(WDFOBJECT obj);
    NTSTATUS (*WdfRequestCreate)(PWDF_OBJECT_ATTRIBUTES attrs, WDFIOTARGET target, WDFREQUEST *req);
    NTSTATUS (*WdfRequestReuse)(WDFREQUEST req, PWDF_REQUEST_REUSE_PARAMS params);
    NTSTATUS (*WdfMemoryCreate)(PWDF_OBJECT_ATTRIBUTES attrs, ULONG poolType, ULONG poolTag, SIZE_T size, WDFMEMORY *mem, PVOID *buf);
    NTSTATUS (*WdfMemoryCreatePreallocated)(PWDF_OBJECT_ATTRIBUTES attrs, PVOID buf, SIZE_T size, WDFMEMORY *mem);
    NTSTATUS (*WdfMemoryCreateFromLookaside)(WDFLOOKASIDE lookaside, WDFMEMORY *mem);
    NTSTATUS (*WdfIoTargetFormatRequestForInternalIoctl)(WDFIOTARGET target, WDFREQUEST req, ULONG ioctl, WDFMEMORY inBuf, PVOID inOff, WDFMEMORY outBuf, PVOID outOff);
    VOID (*WdfRequestSetCompletionRoutine)(WDFREQUEST req, PFN_WDF_REQUEST_COMPLETION_ROUTINE cb, WDFCONTEXT ctx);
    BOOLEAN (*WdfRequestSend)(WDFREQUEST req, WDFIOTARGET target, PWDF_REQUEST_SEND_OPTIONS opts);
    NTSTATUS (*WdfRequestGetStatus)(WDFREQUEST req);
    SIZE_T (*WdfRequestGetInformation)(WDFREQUEST req);
    VOID (*WdfRequestSetInformation)(WDFREQUEST req, SIZE_T info);
    VOID (*WdfRequestComplete)(WDFREQUEST req, NTSTATUS status);
    VOID (*WdfRequestCompleteWithInformation)(WDFREQUEST req, NTSTATUS status, SIZE_T info);
    NTSTATUS (*WdfRequestForwardToIoQueue)(WDFREQUEST req, WDFQUEUE queue);
    NTSTATUS (*WdfRequestRequeue)(WDFREQUEST req);
    NTSTATUS (*WdfRequestRetrieveOutputMemory)(WDFREQUEST req, WDFMEMORY *mem);
    NTSTATUS (*WdfRequestRetrieveInputBuffer)(WDFREQUEST req, SIZE_T minLen, PVOID *buf, SIZE_T *len);
    NTSTATUS (*WdfRequestRetrieveOutputBuffer)(WDFREQUEST req, SIZE_T minSize, PVOID *buf, SIZE_T *len);
    VOID (*WdfRequestFormatRequestUsingCurrentType)(WDFREQUEST req);
    VOID (*WdfRequestGetParameters)(WDFREQUEST req, PWDF_REQUEST_PARAMETERS params);
    PIRP (*WdfRequestWdmGetIrp)(WDFREQUEST req);
    NTSTATUS (*WdfMemoryCopyFromBuffer)(WDFMEMORY mem, SIZE_T offset, PVOID buf, SIZE_T numBytes);
    PVOID (*WdfMemoryGetBuffer)(WDFMEMORY mem, SIZE_T *size);
    VOID (*WdfObjectDelete)(WDFOBJECT obj);
    VOID (*WdfObjectReference)(WDFOBJECT handle);
    VOID (*WdfObjectDereference)(WDFOBJECT handle);
    VOID (*WdfDeviceSetFailed)(WDFDEVICE dev, WDF_DEVICE_FAILED_ACTION action);
    NTSTATUS (*WdfTimerCreate)(WDF_TIMER_CONFIG *cfg, PWDF_OBJECT_ATTRIBUTES attrs, WDFTIMER *timer);
    BOOLEAN (*WdfTimerStart)(WDFTIMER timer, LONGLONG dueTime);
    BOOLEAN (*WdfTimerStop)(WDFTIMER timer, BOOLEAN wait);
    WDFDEVICE (*WdfTimerGetParentObject)(WDFTIMER timer);
    NTSTATUS (*WdfWorkItemCreate)(WDF_WORKITEM_CONFIG *cfg, PWDF_OBJECT_ATTRIBUTES attrs, WDFWORKITEM *wi);
    VOID (*WdfWorkItemEnqueue)(WDFWORKITEM workItem);
    VOID (*WdfWorkItemFlush)(WDFWORKITEM workItem);
    WDFDEVICE (*WdfWorkItemGetParentObject)(WDFWORKITEM workItem);
    NTSTATUS (*WdfSpinLockCreate)(PWDF_OBJECT_ATTRIBUTES attrs, WDFSPINLOCK *lock);
    VOID (*WdfSpinLockAcquire)(WDFSPINLOCK lock);
    VOID (*WdfSpinLockRelease)(WDFSPINLOCK lock);
    NTSTATUS (*WdfWaitLockCreate)(PWDF_OBJECT_ATTRIBUTES attrs, WDFWAITLOCK *lock);
    NTSTATUS (*WdfWaitLockAcquire)(WDFWAITLOCK lock, LARGE_INTEGER *timeout);
    VOID (*WdfWaitLockRelease)(WDFWAITLOCK lock);
    WDFDRIVER (*WdfGetDriver)(VOID);
    WDFDRIVER (*WdfDeviceGetDriver)(WDFDEVICE dev);
    VOID (*WdfIoQueueGetState)(WDFQUEUE queue, ULONG *queueRequests, ULONG *driverRequests);
    NTSTATUS (*WdfIoQueueRetrieveNextRequest)(WDFQUEUE queue, WDFREQUEST *req);
    WDFDEVICE (*WdfIoQueueGetDevice)(WDFQUEUE queue);
    NTSTATUS (*WdfIoQueueCreate)(WDFDEVICE dev, PWDF_IO_QUEUE_CONFIG cfg, PWDF_OBJECT_ATTRIBUTES attrs, WDFQUEUE *queue);
    NTSTATUS (*WdfIoTargetCreate)(WDFDEVICE dev, PWDF_OBJECT_ATTRIBUTES attrs, WDFIOTARGET *target);
    NTSTATUS (*WdfIoTargetOpen)(WDFIOTARGET target, PWDF_IO_TARGET_OPEN_PARAMS params);
    NTSTATUS (*WdfIoTargetStart)(WDFIOTARGET target);
    VOID (*WdfIoTargetPurge)(WDFIOTARGET target, WDF_IO_TARGET_PURGE_IO_ACTION action);
    PDEVICE_OBJECT (*WdfIoTargetWdmGetTargetDeviceObject)(WDFIOTARGET target);
    NTSTATUS (*WdfIoTargetSendInternalIoctlSynchronously)(
        WDFIOTARGET target,
        WDFREQUEST req,
        ULONG ioctl,
        PWDF_MEMORY_DESCRIPTOR inDesc,
        PWDF_MEMORY_DESCRIPTOR outDesc,
        PWDF_REQUEST_SEND_OPTIONS opts,
        PULONG_PTR bytes);
    VOID (*WdfDeviceInitSetPnpPowerEventCallbacks)(PWDFDEVICE_INIT init, WDF_PNPPOWER_EVENT_CALLBACKS *cb);
    NTSTATUS (*WdfDeviceCreate)(PWDFDEVICE_INIT *init, PWDF_OBJECT_ATTRIBUTES attrs, WDFDEVICE *dev);
    PDEVICE_OBJECT (*WdfDeviceWdmGetDeviceObject)(WDFDEVICE dev);
    PDEVICE_OBJECT (*WdfDeviceWdmGetPhysicalDevice)(WDFDEVICE dev);
    NTSTATUS (*WdfDeviceCreateDeviceInterface)(WDFDEVICE dev, const int *guid, PVOID ref);
    NTSTATUS (*WdfLookasideListCreate)(PWDF_OBJECT_ATTRIBUTES attrs, SIZE_T bufSize, ULONG poolType, PWDF_OBJECT_ATTRIBUTES memAttrs, ULONG poolTag, WDFLOOKASIDE *list);
    PWDFDEVICE_INIT (*WdfControlDeviceInitAllocate)(WDFDRIVER driver, PCUNICODE_STRING sddl);
    NTSTATUS (*WdfDeviceInitAssignName)(PWDFDEVICE_INIT init, PCUNICODE_STRING name);
    VOID (*WdfDeviceInitFree)(PWDFDEVICE_INIT init);
    VOID (*WdfDeviceInitSetFileObjectConfig)(PWDFDEVICE_INIT init, PWDF_FILEOBJECT_CONFIG cfg, PWDF_OBJECT_ATTRIBUTES attrs);
    NTSTATUS (*WdfDeviceCreateSymbolicLink)(WDFDEVICE dev, PCUNICODE_STRING symLink);
    VOID (*WdfControlFinishInitializing)(WDFDEVICE dev);
    WDFDEVICE (*WdfFileObjectGetDevice)(WDFFILEOBJECT fileObj);
    PIO_WORKITEM (*IoAllocateWorkItem)(PDEVICE_OBJECT devObj);
    VOID (*IoQueueWorkItem)(PIO_WORKITEM wi, PIO_WORKITEM_ROUTINE routine, WORK_QUEUE_TYPE queueType, PVOID ctx);
    VOID (*IoFreeWorkItem)(PIO_WORKITEM wi);
    NTSTATUS (*IoSetDevicePropertyData)(PDEVICE_OBJECT pdo, const VOID *key, ULONG lcid, ULONG flags, ULONG type, ULONG size, PVOID data);
    VOID (*ObReferenceObject)(PVOID obj);
    VOID (*ObDereferenceObject)(PVOID obj);
    LARGE_INTEGER (*KeQueryPerformanceCounter)(LARGE_INTEGER *freq);
    ULONGLONG (*KeQueryInterruptTime)(VOID);
    VOID (*ExInitializeRundownProtection)(PEX_RUNDOWN_REF runRef);
    VOID (*ExReInitializeRundownProtection)(PEX_RUNDOWN_REF runRef);
    BOOLEAN (*ExAcquireRundownProtection)(PEX_RUNDOWN_REF runRef);
    VOID (*ExReleaseRundownProtection)(PEX_RUNDOWN_REF runRef);
    VOID (*ExWaitForRundownProtectionRelease)(PEX_RUNDOWN_REF runRef);
    VOID (*PtpFilterReadSettings)(PDRIVER_CONTEXT driverCtx);
    ULONG (*PtpFilterReadSettingValue)(PWCHAR settingName, ULONG defaultValue);
    NTSTATUS (*PtpFilterDetourWindowsHIDStack)(WDFDEVICE dev);
    NTSTATUS (*PtpFilterIoQueueInitialize)(WDFDEVICE dev);
    VOID (*PtpFilterResetThreeFingerDrag)(WDFDEVICE dev);
    VOID (*PtpBatteryInitialize)(WDFDEVICE dev);
    VOID (*PtpBatteryStart)(WDFDEVICE dev);
    NTSTATUS (*PtpBatterySuspend)(WDFDEVICE dev);
    VOID (*PtpBatteryCleanup)(WDFDEVICE dev);
} WDF_FAKE_HOOKS;

typedef struct _WDF_FAKE_RUNTIME {
    WDFDRIVER DriverObject;
    WDFDEVICE DefaultDevice;
    DEVICE_OBJECT DefaultWdmDevice;
    DEVICE_OBJECT DefaultPdo;
    ULONGLONG InterruptTime;
    LARGE_INTEGER PerfCounter;
    LARGE_INTEGER PerfFreq;
    WDF_FAKE_HOOKS Hooks;
    pthread_mutex_t StateLock;
    pthread_mutex_t RundownLock;
    pthread_cond_t RundownCond;
} WDF_FAKE_RUNTIME;

extern WDF_FAKE_RUNTIME g_wdf_fake;

VOID WdfFakeRuntimeReset(VOID);
MOCK_OBJECT *WdfFakeAllocObject(WDF_FAKE_OBJ_TYPE type, MOCK_OBJECT *parent);
VOID WdfFakeInitObject(MOCK_OBJECT *obj, WDF_FAKE_OBJ_TYPE type, MOCK_OBJECT *parent);
VOID WdfFakeFreeObject(MOCK_OBJECT *obj);
VOID WdfFakeSetInterruptTime(ULONGLONG t);
ULONGLONG WdfFakeGetInterruptTime(VOID);

VOID WdfDeviceInitSetExclusive(PWDFDEVICE_INIT init, BOOLEAN exclusive);
VOID WdfDeviceInitSetIoType(PWDFDEVICE_INIT init, ULONG ioType);
