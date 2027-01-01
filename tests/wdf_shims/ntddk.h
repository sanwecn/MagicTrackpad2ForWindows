// ntddk.h: Minimal KMDF/WDK types, macros, and function prototypes for host-side
// testing of AmtPtpHidFilter (Device.c, Input.c, ControlDevice.c, Battery.c).
#pragma once

#include <stdint.h>
#include <stddef.h>
#include <stdbool.h>
#include <stdlib.h>
#include <string.h>
#include <stdio.h>

#define EXTERN_C_START
#define EXTERN_C_END

#define _In_
#define _Out_
#define _Inout_
#define _Inout_opt_
#define _In_opt_
#define _Out_opt_
#define _In_reads_(x)
#define _In_reads_bytes_(x)
#define _IRQL_requires_max_(x)
#define UNREFERENCED_PARAMETER(x) (void)(x)
#define PAGED_CODE() ((void)0)
#define DEFINE_GUID(name, l, w1, w2, b1, b2, b3, b4, b5, b6, b7, b8) \
    static const int name = 0

#if defined(__clang__)
#pragma clang diagnostic ignored "-Wpragma-pack"
#endif

#if !defined(_MSC_VER)
#ifndef __inline
#define __inline inline
#endif
#ifndef FORCEINLINE
#define FORCEINLINE static inline
#endif
#ifndef __declspec
#define __declspec(x)
#endif
#endif

typedef void VOID, *PVOID;
typedef char CHAR, *PCHAR;
typedef uint8_t UCHAR, *PUCHAR, BYTE, *PBYTE, UINT8, *PUINT8;
typedef uint16_t USHORT, *PUSHORT, UINT16, *PUINT16;
typedef wchar_t WCHAR, *PWCHAR;
typedef int16_t SHORT, *PSHORT;
typedef int32_t LONG, *PLONG, INT, *PINT, NTSTATUS;
typedef uint32_t ULONG, *PULONG, UINT, *PUINT, UINT32, *PUINT32;
typedef uintptr_t ULONG_PTR, *PULONG_PTR;
typedef int64_t LONGLONG, LONG64;
typedef uint64_t ULONGLONG;
typedef size_t SIZE_T;
typedef uint8_t BOOLEAN, *PBOOLEAN;

typedef union _LARGE_INTEGER {
    int64_t QuadPart;
} LARGE_INTEGER;

typedef struct _UNICODE_STRING {
    USHORT Length;
    USHORT MaximumLength;
    PWCHAR Buffer;
} UNICODE_STRING, *PUNICODE_STRING;
typedef const UNICODE_STRING *PCUNICODE_STRING;

#define DECLARE_CONST_UNICODE_STRING(name, str) \
    static const UNICODE_STRING name = { \
        (USHORT)(sizeof(str) - sizeof((str)[0])), \
        (USHORT)sizeof(str), \
        (PWCHAR)(str) \
    }

extern const UNICODE_STRING SDDL_DEVOBJ_SYS_ALL_ADM_ALL;

typedef struct _LIST_ENTRY {
    struct _LIST_ENTRY *Flink;
    struct _LIST_ENTRY *Blink;
} LIST_ENTRY;

typedef PVOID PDRIVER_DISPATCH, PDRIVER_ADD_DEVICE, PDRIVER_UNLOAD;
#define IRP_MJ_MAXIMUM_FUNCTION 0x1b
#define NTKERNELAPI
#define NTAPI

typedef struct _HID_DESCRIPTOR {
    UCHAR bLength;
    UCHAR bDescriptorType;
    USHORT bcdHID;
    UCHAR bCountry;
    UCHAR bNumDescriptors;
    struct {
        UCHAR bReportType;
        USHORT wReportLength;
    } DescriptorList[1];
} HID_DESCRIPTOR, *PHID_DESCRIPTOR;

#define TRUE 1
#define FALSE 0
#define STATUS_SUCCESS ((NTSTATUS)0x00000000)
#define STATUS_UNSUCCESSFUL ((NTSTATUS)0xC0000001)
#define STATUS_INSUFFICIENT_RESOURCES ((NTSTATUS)0xC000009A)
#define STATUS_INVALID_PARAMETER ((NTSTATUS)0xC000000D)
#define STATUS_NOT_SUPPORTED ((NTSTATUS)0xC00000BB)
#define STATUS_CANCELLED ((NTSTATUS)0xC0000120)
#define STATUS_DEVICE_NOT_CONNECTED ((NTSTATUS)0xC000009D)
#define STATUS_DEVICE_BUSY ((NTSTATUS)0x80000011)
#define STATUS_DEVICE_NOT_READY ((NTSTATUS)0xC00000A3)
#define STATUS_IO_TIMEOUT ((NTSTATUS)0xC00000B5)
#define STATUS_INVALID_DEVICE_STATE ((NTSTATUS)0xC0000184)
#define STATUS_INVALID_DEVICE_REQUEST ((NTSTATUS)0xC0000010)
#define STATUS_DELETE_PENDING ((NTSTATUS)0xC0000056)
#define STATUS_INVALID_STATE_TRANSITION ((NTSTATUS)0xC000A003)
#define STATUS_NO_MORE_ENTRIES ((NTSTATUS)0x8000001A)
#define STATUS_BUFFER_TOO_SMALL ((NTSTATUS)0xC0000023)
#define STATUS_INVALID_BUFFER_SIZE ((NTSTATUS)0xC0000206)
#define NT_SUCCESS(Status) (((NTSTATUS)(Status)) >= 0)

#define RTL_FIELD_SIZE(type, field) (sizeof(((type *)0)->field))

#define RtlZeroMemory(dst, len) memset((dst), 0, (len))
#define RtlCopyMemory(dst, src, len) memcpy((dst), (src), (len))
#ifndef min
#define min(a, b) ((a) < (b) ? (a) : (b))
#endif

#define NonPagedPoolNx 512
#define FILE_DEVICE_UNKNOWN 0x00000022
#define METHOD_BUFFERED     0
#define FILE_ANY_ACCESS     0
#define FILE_WRITE_ACCESS   0x0002
#define CTL_CODE(DeviceType, Function, Method, Access) \
    (((ULONG)(DeviceType) << 16) | ((ULONG)(Access) << 14) | ((ULONG)(Function) << 2) | (ULONG)(Method))

#define IOCTL_HID_READ_REPORT 0x000B000B
#define IOCTL_HID_GET_DEVICE_ATTRIBUTES 0x000B0027
#define IOCTL_HID_SET_FEATURE 0x000B0191
#define IOCTL_HID_WRITE_REPORT 0x000B000F
#define IOCTL_HID_GET_INPUT_REPORT 0x000B01A3

#define TRACE_LEVEL_ERROR 2
#define TRACE_LEVEL_WARNING 3
#define TRACE_LEVEL_INFORMATION 4
#define TRACE_DRIVER 1
#define TRACE_DEVICE 2
#define TRACE_QUEUE 3
#define TRACE_HID 4
#define TRACE_INPUT 5
#define TraceEvents(level, flags, ...) ((void)0)

typedef struct _DEVICE_OBJECT {
    int dummy;
} DEVICE_OBJECT, *PDEVICE_OBJECT;

typedef struct _DRIVER_OBJECT {
    int dummy;
} DRIVER_OBJECT, *PDRIVER_OBJECT;

typedef struct _IRP {
    PVOID UserBuffer;
} IRP, *PIRP;

typedef struct _IO_WORKITEM *PIO_WORKITEM;

typedef struct _MOCK_OBJECT *WDFOBJECT;
typedef struct _MOCK_OBJECT *WDFDEVICE;
typedef struct _MOCK_OBJECT *WDFDRIVER;
typedef struct _MOCK_OBJECT *WDFQUEUE;
typedef struct _MOCK_OBJECT *WDFREQUEST;
typedef struct _MOCK_OBJECT *WDFMEMORY;
typedef struct _MOCK_OBJECT *WDFIOTARGET;
typedef struct _MOCK_OBJECT *WDFTIMER;
typedef struct _MOCK_OBJECT *WDFWORKITEM;
typedef struct _MOCK_OBJECT *WDFLOOKASIDE;
typedef struct _MOCK_OBJECT *WDFSPINLOCK;
typedef struct _MOCK_OBJECT *WDFWAITLOCK;
typedef struct _MOCK_OBJECT *WDFFILEOBJECT;
typedef struct _MOCK_OBJECT *PWDFDEVICE_INIT;
typedef struct _MOCK_OBJECT *WDFCMRESLIST;
typedef PVOID WDFCONTEXT;

typedef struct _EX_RUNDOWN_REF {
    volatile LONG ActiveCount;
    volatile LONG RundownActive;
} EX_RUNDOWN_REF, *PEX_RUNDOWN_REF;

typedef enum _WORK_QUEUE_TYPE {
    CriticalWorkQueue = 0,
    DelayedWorkQueue = 1
} WORK_QUEUE_TYPE;

typedef VOID IO_WORKITEM_ROUTINE(PDEVICE_OBJECT DeviceObject, PVOID Context);
typedef IO_WORKITEM_ROUTINE *PIO_WORKITEM_ROUTINE;

typedef struct _HID_XFER_PACKET {
    PUCHAR reportBuffer;
    ULONG reportBufferLen;
    UCHAR reportId;
} HID_XFER_PACKET, *PHID_XFER_PACKET;

typedef struct _HID_DEVICE_ATTRIBUTES {
    ULONG Size;
    USHORT VendorID;
    USHORT ProductID;
    USHORT VersionNumber;
    USHORT Reserved[11];
} HID_DEVICE_ATTRIBUTES, *PHID_DEVICE_ATTRIBUTES;

typedef struct _WDF_OBJECT_ATTRIBUTES {
    ULONG Size;
    VOID (*EvtCleanupCallback)(WDFOBJECT);
    ULONG ExecutionLevel;
    WDFOBJECT ParentObject;
    SIZE_T ContextSizeOverride;
} WDF_OBJECT_ATTRIBUTES, *PWDF_OBJECT_ATTRIBUTES;

#define WDF_NO_OBJECT_ATTRIBUTES ((PWDF_OBJECT_ATTRIBUTES)NULL)
#define WdfExecutionLevelPassive 2
#define WDF_OBJECT_ATTRIBUTES_INIT(attr) do { \
    memset((attr), 0, sizeof(*(attr))); \
    (attr)->Size = sizeof(*(attr)); \
} while (0)
#define WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(attr, type) do { \
    memset((attr), 0, sizeof(*(attr))); \
    (attr)->Size = sizeof(*(attr)); \
    (attr)->ContextSizeOverride = sizeof(type); \
} while (0)

typedef struct _WDF_REQUEST_REUSE_PARAMS {
    ULONG Size;
    ULONG Flags;
    NTSTATUS Status;
    PIRP NewIrp;
} WDF_REQUEST_REUSE_PARAMS, *PWDF_REQUEST_REUSE_PARAMS;

#define WDF_REQUEST_REUSE_NO_FLAGS 0x0
static inline VOID WDF_REQUEST_REUSE_PARAMS_INIT(
    PWDF_REQUEST_REUSE_PARAMS p,
    ULONG flags,
    NTSTATUS status)
{
    memset(p, 0, sizeof(*p));
    p->Size = sizeof(*p);
    p->Flags = flags;
    p->Status = status;
}

typedef struct _WDF_MEMORY_DESCRIPTOR {
    PVOID Buffer;
    ULONG Length;
} WDF_MEMORY_DESCRIPTOR, *PWDF_MEMORY_DESCRIPTOR;

static inline VOID WDF_MEMORY_DESCRIPTOR_INIT_BUFFER(
    PWDF_MEMORY_DESCRIPTOR d,
    PVOID buf,
    ULONG len)
{
    d->Buffer = buf;
    d->Length = len;
}

typedef struct _WDF_REQUEST_SEND_OPTIONS {
    ULONG Size;
    ULONG Flags;
    LONGLONG Timeout;
} WDF_REQUEST_SEND_OPTIONS, *PWDF_REQUEST_SEND_OPTIONS;

#define WDF_REQUEST_SEND_OPTION_TIMEOUT         0x1
#define WDF_REQUEST_SEND_OPTION_SYNCHRONOUS     0x2
#define WDF_REQUEST_SEND_OPTION_SEND_AND_FORGET 0x8
static inline VOID WDF_REQUEST_SEND_OPTIONS_INIT(PWDF_REQUEST_SEND_OPTIONS o, ULONG flags)
{
    memset(o, 0, sizeof(*o));
    o->Size = sizeof(*o);
    o->Flags = flags;
}

typedef struct _WDF_REQUEST_PARAMETERS {
    USHORT Size;
    UCHAR MinorFunction;
    ULONG Type;
    union {
        struct {
            size_t OutputBufferLength;
            size_t InputBufferLength;
            ULONG IoControlCode;
            PVOID Type3InputBuffer;
        } DeviceIoControl;
    } Parameters;
} WDF_REQUEST_PARAMETERS, *PWDF_REQUEST_PARAMETERS;

static inline VOID WDF_REQUEST_PARAMETERS_INIT(PWDF_REQUEST_PARAMETERS Parameters)
{
    memset(Parameters, 0, sizeof(*Parameters));
    Parameters->Size = sizeof(*Parameters);
}

static inline VOID WDF_REQUEST_SEND_OPTIONS_SET_TIMEOUT(PWDF_REQUEST_SEND_OPTIONS o, LONGLONG t)
{
    o->Timeout = t;
}

#define WDF_REL_TIMEOUT_IN_SEC(s) ((LONGLONG)(s) * -10000000LL)
#define WDF_REL_TIMEOUT_IN_MS(ms) ((LONGLONG)(ms) * -10000LL)

typedef enum _WDF_POWER_DEVICE_STATE {
    WdfPowerDeviceD0 = 1,
    WdfPowerDeviceD3Final = 5
} WDF_POWER_DEVICE_STATE;

typedef enum _WDF_DEVICE_FAILED_ACTION {
    WdfDeviceFailedAttemptRestart = 1,
    WdfDeviceFailedNoRestart = 2
} WDF_DEVICE_FAILED_ACTION;

typedef struct _WDF_IO_STATUS_BLOCK {
    NTSTATUS Status;
    SIZE_T Information;
} WDF_IO_STATUS_BLOCK;

typedef struct _WDF_REQUEST_COMPLETION_PARAMS {
    WDF_IO_STATUS_BLOCK IoStatus;
    struct {
        struct {
            struct {
                WDFMEMORY Buffer;
            } Output;
        } Ioctl;
    } Parameters;
} WDF_REQUEST_COMPLETION_PARAMS, *PWDF_REQUEST_COMPLETION_PARAMS;

typedef enum _WDF_IO_TARGET_PURGE_IO_ACTION {
    WdfIoTargetPurgeIoAndWait = 1,
    WdfIoTargetPurgeIo = 2
} WDF_IO_TARGET_PURGE_IO_ACTION;

typedef struct _WDF_IO_TARGET_OPEN_PARAMS {
    ULONG Size;
    PDEVICE_OBJECT TargetDeviceObject;
} WDF_IO_TARGET_OPEN_PARAMS, *PWDF_IO_TARGET_OPEN_PARAMS;

static inline VOID WDF_IO_TARGET_OPEN_PARAMS_INIT_EXISTING_DEVICE(
    PWDF_IO_TARGET_OPEN_PARAMS Params,
    PDEVICE_OBJECT DeviceObject)
{
    memset(Params, 0, sizeof(*Params));
    Params->Size = sizeof(*Params);
    Params->TargetDeviceObject = DeviceObject;
}

typedef enum _WDF_IO_QUEUE_DISPATCH_TYPE {
    WdfIoQueueDispatchSequential = 1,
    WdfIoQueueDispatchParallel = 2,
    WdfIoQueueDispatchManual = 3
} WDF_IO_QUEUE_DISPATCH_TYPE;

typedef VOID EVT_WDF_REQUEST_COMPLETION_ROUTINE(
    WDFREQUEST,
    WDFIOTARGET,
    PWDF_REQUEST_COMPLETION_PARAMS,
    WDFCONTEXT);
typedef EVT_WDF_REQUEST_COMPLETION_ROUTINE *PFN_WDF_REQUEST_COMPLETION_ROUTINE;

typedef NTSTATUS DRIVER_INITIALIZE(PDRIVER_OBJECT, PVOID);
typedef NTSTATUS EVT_WDF_DRIVER_DEVICE_ADD(WDFDRIVER, PWDFDEVICE_INIT);
typedef VOID EVT_WDF_OBJECT_CONTEXT_CLEANUP(WDFOBJECT);
typedef NTSTATUS EVT_WDF_DEVICE_PREPARE_HARDWARE(WDFDEVICE, WDFCMRESLIST, WDFCMRESLIST);
typedef NTSTATUS EVT_WDF_DEVICE_D0_ENTRY(WDFDEVICE, WDF_POWER_DEVICE_STATE);
typedef NTSTATUS EVT_WDF_DEVICE_D0_EXIT(WDFDEVICE, WDF_POWER_DEVICE_STATE);
typedef NTSTATUS EVT_WDF_DEVICE_SELF_MANAGED_IO_INIT(WDFDEVICE);
typedef NTSTATUS EVT_WDF_DEVICE_SELF_MANAGED_IO_RESTART(WDFDEVICE);
typedef NTSTATUS EVT_WDF_DEVICE_SELF_MANAGED_IO_SUSPEND(WDFDEVICE);
typedef VOID EVT_WDF_DEVICE_SELF_MANAGED_IO_CLEANUP(WDFDEVICE);
typedef VOID EVT_WDF_IO_QUEUE_IO_INTERNAL_DEVICE_CONTROL(WDFQUEUE, WDFREQUEST, size_t, size_t, ULONG);
typedef VOID EVT_WDF_IO_QUEUE_IO_DEVICE_CONTROL(WDFQUEUE, WDFREQUEST, size_t, size_t, ULONG);
typedef EVT_WDF_IO_QUEUE_IO_DEVICE_CONTROL *PFN_WDF_IO_QUEUE_IO_DEVICE_CONTROL;
typedef VOID EVT_WDF_IO_QUEUE_IO_STOP(WDFQUEUE, WDFREQUEST, ULONG);
typedef VOID EVT_WDF_DEVICE_FILE_CREATE(WDFDEVICE, WDFREQUEST, WDFFILEOBJECT);
typedef EVT_WDF_DEVICE_FILE_CREATE *PFN_WDF_DEVICE_FILE_CREATE;
typedef VOID EVT_WDF_FILE_CLOSE(WDFFILEOBJECT);
typedef EVT_WDF_FILE_CLOSE *PFN_WDF_FILE_CLOSE;
typedef VOID EVT_WDF_FILE_CLEANUP(WDFFILEOBJECT);
typedef EVT_WDF_FILE_CLEANUP *PFN_WDF_FILE_CLEANUP;
typedef VOID EVT_WDF_TIMER(WDFTIMER);
typedef VOID EVT_WDF_WORKITEM(WDFWORKITEM);

#define WDF_NO_EVENT_CALLBACK NULL

typedef struct _WDF_IO_QUEUE_CONFIG {
    ULONG Size;
    WDF_IO_QUEUE_DISPATCH_TYPE DispatchType;
    BOOLEAN DefaultQueue;
    PFN_WDF_IO_QUEUE_IO_DEVICE_CONTROL EvtIoDeviceControl;
} WDF_IO_QUEUE_CONFIG, *PWDF_IO_QUEUE_CONFIG;

#define WDF_IO_QUEUE_CONFIG_INIT_DEFAULT_QUEUE(c, d) do { \
    memset((c), 0, sizeof(*(c))); \
    (c)->Size = sizeof(*(c)); \
    (c)->DispatchType = (d); \
    (c)->DefaultQueue = TRUE; \
} while (0)

typedef struct _WDF_FILEOBJECT_CONFIG {
    ULONG Size;
    PFN_WDF_DEVICE_FILE_CREATE EvtDeviceFileCreate;
    PFN_WDF_FILE_CLOSE EvtFileClose;
    PFN_WDF_FILE_CLEANUP EvtFileCleanup;
} WDF_FILEOBJECT_CONFIG, *PWDF_FILEOBJECT_CONFIG;

#define WDF_FILEOBJECT_CONFIG_INIT(c, createCb, closeCb, cleanupCb) do { \
    memset((c), 0, sizeof(*(c))); \
    (c)->Size = sizeof(*(c)); \
    (c)->EvtDeviceFileCreate = (createCb); \
    (c)->EvtFileClose = (closeCb); \
    (c)->EvtFileCleanup = (cleanupCb); \
} while (0)

typedef struct _WDF_PNPPOWER_EVENT_CALLBACKS {
    ULONG Size;
    EVT_WDF_DEVICE_PREPARE_HARDWARE *EvtDevicePrepareHardware;
    EVT_WDF_DEVICE_D0_ENTRY *EvtDeviceD0Entry;
    EVT_WDF_DEVICE_D0_EXIT *EvtDeviceD0Exit;
    EVT_WDF_DEVICE_SELF_MANAGED_IO_INIT *EvtDeviceSelfManagedIoInit;
    EVT_WDF_DEVICE_SELF_MANAGED_IO_RESTART *EvtDeviceSelfManagedIoRestart;
    EVT_WDF_DEVICE_SELF_MANAGED_IO_SUSPEND *EvtDeviceSelfManagedIoSuspend;
    EVT_WDF_DEVICE_SELF_MANAGED_IO_CLEANUP *EvtDeviceSelfManagedIoCleanup;
} WDF_PNPPOWER_EVENT_CALLBACKS;
#define WDF_PNPPOWER_EVENT_CALLBACKS_INIT(p) memset((p), 0, sizeof(*(p)))

typedef struct _WDF_TIMER_CONFIG {
    ULONG Size;
    EVT_WDF_TIMER *EvtTimerFunc;
    BOOLEAN AutomaticSerialization;
} WDF_TIMER_CONFIG;
#define WDF_TIMER_CONFIG_INIT(c, fn) do { \
    memset((c), 0, sizeof(*(c))); \
    (c)->EvtTimerFunc = (fn); \
} while (0)

typedef struct _WDF_WORKITEM_CONFIG {
    ULONG Size;
    EVT_WDF_WORKITEM *EvtWorkItemFunc;
    BOOLEAN AutomaticSerialization;
} WDF_WORKITEM_CONFIG;
#define WDF_WORKITEM_CONFIG_INIT(c, fn) do { \
    memset((c), 0, sizeof(*(c))); \
    (c)->EvtWorkItemFunc = (fn); \
} while (0)

PVOID MockGetContext(WDFOBJECT obj);
#define WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(type, funcname) \
    static inline type* funcname(WDFOBJECT obj) { return (type*)MockGetContext(obj); }

static inline LONG InterlockedIncrement(volatile LONG *p)
{
    return __atomic_add_fetch(p, 1, __ATOMIC_SEQ_CST);
}

static inline LONG InterlockedDecrement(volatile LONG *p)
{
    return __atomic_sub_fetch(p, 1, __ATOMIC_SEQ_CST);
}

static inline LONG InterlockedExchange(volatile LONG *p, LONG v)
{
    return __atomic_exchange_n(p, v, __ATOMIC_SEQ_CST);
}

static inline LONG InterlockedAnd(volatile LONG *p, LONG v)
{
    return __atomic_and_fetch(p, v, __ATOMIC_SEQ_CST);
}

static inline LONG InterlockedCompareExchange(volatile LONG *p, LONG exch, LONG comp)
{
    LONG expected = comp;
    __atomic_compare_exchange_n(p, &expected, exch, false, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
    return expected;
}

static inline LONG64 InterlockedExchange64(volatile LONG64 *p, LONG64 v)
{
    return __atomic_exchange_n(p, v, __ATOMIC_SEQ_CST);
}

static inline LONG64 InterlockedCompareExchange64(volatile LONG64 *p, LONG64 exch, LONG64 comp)
{
    LONG64 expected = comp;
    __atomic_compare_exchange_n(p, &expected, exch, false, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
    return expected;
}

NTSTATUS WdfRequestCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFIOTARGET target, WDFREQUEST *req);
NTSTATUS WdfRequestReuse(WDFREQUEST req, PWDF_REQUEST_REUSE_PARAMS params);
NTSTATUS WdfMemoryCreate(PWDF_OBJECT_ATTRIBUTES attrs, ULONG poolType, ULONG poolTag, SIZE_T size, WDFMEMORY *mem, PVOID *buf);
NTSTATUS WdfMemoryCreatePreallocated(PWDF_OBJECT_ATTRIBUTES attrs, PVOID buf, SIZE_T size, WDFMEMORY *mem);
NTSTATUS WdfMemoryCreateFromLookaside(WDFLOOKASIDE lookaside, WDFMEMORY *mem);
NTSTATUS WdfIoTargetFormatRequestForInternalIoctl(WDFIOTARGET target, WDFREQUEST req, ULONG ioctl, WDFMEMORY inBuf, PVOID inOff, WDFMEMORY outBuf, PVOID outOff);
VOID WdfRequestSetCompletionRoutine(WDFREQUEST req, PFN_WDF_REQUEST_COMPLETION_ROUTINE cb, WDFCONTEXT ctx);
BOOLEAN WdfRequestSend(WDFREQUEST req, WDFIOTARGET target, PWDF_REQUEST_SEND_OPTIONS opts);
NTSTATUS WdfRequestGetStatus(WDFREQUEST req);
SIZE_T WdfRequestGetInformation(WDFREQUEST req);
VOID WdfRequestSetInformation(WDFREQUEST req, SIZE_T info);
VOID WdfRequestComplete(WDFREQUEST req, NTSTATUS status);
NTSTATUS WdfRequestForwardToIoQueue(WDFREQUEST req, WDFQUEUE queue);
NTSTATUS WdfRequestRequeue(WDFREQUEST req);
NTSTATUS WdfRequestRetrieveOutputMemory(WDFREQUEST req, WDFMEMORY *mem);
VOID WdfRequestFormatRequestUsingCurrentType(WDFREQUEST req);
VOID WdfRequestGetParameters(WDFREQUEST req, PWDF_REQUEST_PARAMETERS params);
NTSTATUS WdfMemoryCopyFromBuffer(WDFMEMORY mem, SIZE_T offset, PVOID buf, SIZE_T numBytes);
PVOID WdfMemoryGetBuffer(WDFMEMORY mem, SIZE_T *size);
VOID WdfObjectDelete(WDFOBJECT obj);
VOID WdfDeviceSetFailed(WDFDEVICE dev, WDF_DEVICE_FAILED_ACTION action);
BOOLEAN WdfTimerStart(WDFTIMER timer, LONGLONG dueTime);
BOOLEAN WdfTimerStop(WDFTIMER timer, BOOLEAN wait);
VOID WdfWorkItemEnqueue(WDFWORKITEM workItem);
VOID WdfWorkItemFlush(WDFWORKITEM workItem);
NTSTATUS WdfSpinLockCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFSPINLOCK *lock);
VOID WdfSpinLockAcquire(WDFSPINLOCK lock);
VOID WdfSpinLockRelease(WDFSPINLOCK lock);
WDFDEVICE WdfWorkItemGetParentObject(WDFWORKITEM workItem);
WDFDEVICE WdfTimerGetParentObject(WDFTIMER timer);
WDFDRIVER WdfGetDriver(VOID);
WDFDRIVER WdfDeviceGetDriver(WDFDEVICE dev);
VOID WdfIoQueueGetState(WDFQUEUE queue, ULONG *queueRequests, ULONG *driverRequests);
NTSTATUS WdfIoQueueRetrieveNextRequest(WDFQUEUE queue, WDFREQUEST *req);
NTSTATUS WdfIoTargetSendInternalIoctlSynchronously(WDFIOTARGET target, WDFREQUEST req, ULONG ioctl, PWDF_MEMORY_DESCRIPTOR inDesc, PWDF_MEMORY_DESCRIPTOR outDesc, PWDF_REQUEST_SEND_OPTIONS opts, PULONG_PTR bytes);
PIRP WdfRequestWdmGetIrp(WDFREQUEST req);
LARGE_INTEGER KeQueryPerformanceCounter(LARGE_INTEGER *freq);
VOID WdfDeviceInitSetPnpPowerEventCallbacks(PWDFDEVICE_INIT init, WDF_PNPPOWER_EVENT_CALLBACKS *cb);
NTSTATUS WdfDeviceCreate(PWDFDEVICE_INIT *init, PWDF_OBJECT_ATTRIBUTES attrs, WDFDEVICE *dev);
PDEVICE_OBJECT WdfDeviceWdmGetDeviceObject(WDFDEVICE dev);
NTSTATUS WdfDeviceCreateDeviceInterface(WDFDEVICE dev, const int *guid, PVOID ref);
NTSTATUS WdfLookasideListCreate(PWDF_OBJECT_ATTRIBUTES attrs, SIZE_T bufSize, ULONG poolType, PWDF_OBJECT_ATTRIBUTES memAttrs, ULONG poolTag, WDFLOOKASIDE *list);
NTSTATUS WdfTimerCreate(WDF_TIMER_CONFIG *cfg, PWDF_OBJECT_ATTRIBUTES attrs, WDFTIMER *timer);
NTSTATUS WdfWorkItemCreate(WDF_WORKITEM_CONFIG *cfg, PWDF_OBJECT_ATTRIBUTES attrs, WDFWORKITEM *wi);

VOID ExInitializeRundownProtection(PEX_RUNDOWN_REF RunRef);
VOID ExReInitializeRundownProtection(PEX_RUNDOWN_REF RunRef);
BOOLEAN ExAcquireRundownProtection(PEX_RUNDOWN_REF RunRef);
VOID ExReleaseRundownProtection(PEX_RUNDOWN_REF RunRef);
VOID ExWaitForRundownProtectionRelease(PEX_RUNDOWN_REF RunRef);

NTSTATUS WdfIoTargetCreate(WDFDEVICE Device, PWDF_OBJECT_ATTRIBUTES IoTargetAttributes, WDFIOTARGET *IoTarget);
NTSTATUS WdfIoTargetOpen(WDFIOTARGET IoTarget, PWDF_IO_TARGET_OPEN_PARAMS OpenParams);
NTSTATUS WdfIoTargetStart(WDFIOTARGET IoTarget);
VOID WdfIoTargetPurge(WDFIOTARGET IoTarget, WDF_IO_TARGET_PURGE_IO_ACTION Action);
PDEVICE_OBJECT WdfIoTargetWdmGetTargetDeviceObject(WDFIOTARGET IoTarget);

NTSTATUS WdfWaitLockCreate(PWDF_OBJECT_ATTRIBUTES LockAttributes, WDFWAITLOCK *Lock);
NTSTATUS WdfWaitLockAcquire(WDFWAITLOCK Lock, LARGE_INTEGER *Timeout);
VOID WdfWaitLockRelease(WDFWAITLOCK Lock);

VOID WdfObjectReference(WDFOBJECT Handle);
VOID WdfObjectDereference(WDFOBJECT Handle);

ULONGLONG KeQueryInterruptTime(VOID);

NTSTATUS WdfRequestRetrieveInputBuffer(WDFREQUEST Request, SIZE_T MinimumRequiredLength, PVOID *Buffer, SIZE_T *Length);
NTSTATUS WdfRequestRetrieveOutputBuffer(WDFREQUEST Request, SIZE_T MinimumRequiredSize, PVOID *Buffer, SIZE_T *Length);
VOID WdfRequestCompleteWithInformation(WDFREQUEST Request, NTSTATUS Status, SIZE_T Information);

WDFDEVICE WdfIoQueueGetDevice(WDFQUEUE Queue);
NTSTATUS WdfIoQueueCreate(WDFDEVICE Device, PWDF_IO_QUEUE_CONFIG Config, PWDF_OBJECT_ATTRIBUTES QueueAttributes, WDFQUEUE *Queue);

PWDFDEVICE_INIT WdfControlDeviceInitAllocate(WDFDRIVER Driver, PCUNICODE_STRING SDDLString);
NTSTATUS WdfDeviceInitAssignName(PWDFDEVICE_INIT DeviceInit, PCUNICODE_STRING DeviceName);
VOID WdfDeviceInitFree(PWDFDEVICE_INIT DeviceInit);
VOID WdfDeviceInitSetFileObjectConfig(PWDFDEVICE_INIT DeviceInit, PWDF_FILEOBJECT_CONFIG FileObjectConfig, PWDF_OBJECT_ATTRIBUTES FileObjectAttributes);
NTSTATUS WdfDeviceCreateSymbolicLink(WDFDEVICE Device, PCUNICODE_STRING SymbolicLinkName);
VOID WdfControlFinishInitializing(WDFDEVICE Device);
WDFDEVICE WdfFileObjectGetDevice(WDFFILEOBJECT FileObject);

PIO_WORKITEM IoAllocateWorkItem(PDEVICE_OBJECT DeviceObject);
VOID IoQueueWorkItem(PIO_WORKITEM IoWorkItem, PIO_WORKITEM_ROUTINE WorkerRoutine, WORK_QUEUE_TYPE QueueType, PVOID Context);
VOID IoFreeWorkItem(PIO_WORKITEM IoWorkItem);

PDEVICE_OBJECT WdfDeviceWdmGetPhysicalDevice(WDFDEVICE Device);
VOID ObReferenceObject(PVOID Object);
VOID ObDereferenceObject(PVOID Object);
NTSTATUS IoSetDevicePropertyData(
    PDEVICE_OBJECT Pdo,
    const VOID *PropertyKey,
    ULONG Lcid,
    ULONG Flags,
    ULONG Type,
    ULONG Size,
    PVOID Data);

#define C_ASSERT(e) _Static_assert((e), #e)
