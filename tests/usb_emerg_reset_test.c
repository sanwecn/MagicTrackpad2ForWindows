/*
 * Host-side concurrency and regression tests for AmtPtpDeviceUsbUm emergency-reset
 * cancellation, RequestedCollection gating, WellspringModeLock serialization,
 * and failed mode-change handling.
 *
 * Compiles the real AmtPtpDeviceUsbUm/Device.c, AmtPtpDeviceUsbUm/Hid.c, and
 * AmtPtpDeviceUsbUm/InputInterrupt.c directly against pthread-backed WDF/USB shims.
 */

#define _POSIX_C_SOURCE 200809L

#include <assert.h>
#include <pthread.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#include "win_compat.h"

/* -------------------------------------------------------------------------
 * Minimal UMDF/WDF types, SAL annotations, and interlocked helpers
 * ------------------------------------------------------------------------- */

#define EXTERN_C_START
#define EXTERN_C_END
#ifndef _In_
#define _In_
#endif
#ifndef _In_opt_
#define _In_opt_
#endif
#ifndef _Out_
#define _Out_
#endif
#ifndef _Out_opt_
#define _Out_opt_
#endif
#ifndef _Inout_
#define _Inout_
#endif
#ifndef _IRQL_requires_
#define _IRQL_requires_(x)
#endif
#ifndef PASSIVE_LEVEL
#define PASSIVE_LEVEL 0
#endif
#ifndef PAGED_CODE
#define PAGED_CODE() ((void)0)
#endif
#ifndef UNREFERENCED_PARAMETER
#define UNREFERENCED_PARAMETER(x) ((void)(x))
#endif
#ifndef CONST
#define CONST const
#endif
#ifndef C_ASSERT
#define C_ASSERT(e) _Static_assert((e), #e)
#endif
#ifndef RTL_FIELD_SIZE
#define RTL_FIELD_SIZE(type, field) (sizeof(((type *)0)->field))
#endif
#ifndef ARRAYSIZE
#define ARRAYSIZE(a) (sizeof(a) / sizeof((a)[0]))
#endif
#ifndef min
#define min(a, b) (((a) < (b)) ? (a) : (b))
#endif
#ifndef __declspec
#define __declspec(x)
#endif

typedef int BOOL;
typedef unsigned char BYTE;
typedef BYTE *PBYTE;
typedef char CHAR, *PCHAR;
typedef wchar_t WCHAR, *PWCHAR;
typedef const WCHAR *PCWSTR;
typedef int32_t LONG;
typedef uint32_t ULONG, *PULONG;
typedef int64_t LONGLONG;
typedef uint64_t ULONGLONG;
typedef int32_t NTSTATUS;
typedef PVOID HANDLE;

#define WdfTrue 1
#define WdfFalse 0
#define WDF_NO_HANDLE NULL
#define WDF_NO_OBJECT_ATTRIBUTES NULL

#define STATUS_SUCCESS                ((NTSTATUS)0x00000000L)
#define STATUS_UNSUCCESSFUL           ((NTSTATUS)0xC0000001L)
#define STATUS_NOT_SUPPORTED          ((NTSTATUS)0xC00000BBL)
#define STATUS_INVALID_DEVICE_STATE   ((NTSTATUS)0xC0000184L)
#define STATUS_CANCELLED              ((NTSTATUS)0xC0000120L)
#define STATUS_IO_TIMEOUT             ((NTSTATUS)0xC00000B5L)
#define STATUS_DEVICE_REMOVED         ((NTSTATUS)0xC00002B6L)
#define STATUS_UNKNOWN_REVISION       ((NTSTATUS)0xC0000058L)
#define STATUS_INVALID_PARAMETER      ((NTSTATUS)0xC000000DL)
#define STATUS_INVALID_BUFFER_SIZE    ((NTSTATUS)0xC0000206L)
#define STATUS_NO_MORE_ENTRIES        ((NTSTATUS)0x8000001AL)
#define NT_SUCCESS(Status)            (((NTSTATUS)(Status)) >= 0)

#define PagedPool 1
#define KEY_READ 0x20019

typedef union _LARGE_INTEGER {
	LONGLONG QuadPart;
} LARGE_INTEGER, *PLARGE_INTEGER;

typedef struct _UNICODE_STRING {
	USHORT Length;
	USHORT MaximumLength;
	PCWSTR Buffer;
} UNICODE_STRING, *PUNICODE_STRING;

typedef struct _SRWLOCK {
	pthread_rwlock_t Lock;
} SRWLOCK, *PSRWLOCK;

static void InitializeSRWLock(PSRWLOCK lock) { pthread_rwlock_init(&lock->Lock, NULL); }
static void AcquireSRWLockExclusive(PSRWLOCK lock) { pthread_rwlock_wrlock(&lock->Lock); }
static void ReleaseSRWLockExclusive(PSRWLOCK lock) { pthread_rwlock_unlock(&lock->Lock); }
static void AcquireSRWLockShared(PSRWLOCK lock) { pthread_rwlock_rdlock(&lock->Lock); }
static void ReleaseSRWLockShared(PSRWLOCK lock) { pthread_rwlock_unlock(&lock->Lock); }

static void RtlZeroMemory(PVOID dst, size_t len) { memset(dst, 0, len); }
static void RtlCopyMemory(PVOID dst, const void *src, size_t len) { memcpy(dst, src, len); }
static void RtlInitUnicodeString(PUNICODE_STRING dst, PCWSTR src)
{
	dst->Length = 0;
	dst->MaximumLength = 0;
	dst->Buffer = src;
}
static BOOL QueryPerformanceCounter(PLARGE_INTEGER counter)
{
	counter->QuadPart = 123456;
	return TRUE;
}
static BOOL QueryPerformanceFrequency(PLARGE_INTEGER freq)
{
	freq->QuadPart = 1000000;
	return TRUE;
}
static ULONGLONG GetTickCount64(void) { return 1000; }

static inline LONG InterlockedExchange(volatile LONG *Target, LONG Value)
{
	return __atomic_exchange_n(Target, Value, __ATOMIC_SEQ_CST);
}

static inline LONG InterlockedCompareExchange(volatile LONG *Target, LONG Exchange, LONG Comparand)
{
	LONG expected = Comparand;
	__atomic_compare_exchange_n(Target, &expected, Exchange, false, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
	return expected;
}

static inline LONG InterlockedIncrement(volatile LONG *Target)
{
	return __atomic_add_fetch(Target, 1, __ATOMIC_SEQ_CST);
}

/* ---- Tracing stubs ---- */
#define TRACE_LEVEL_ERROR 1
#define TRACE_LEVEL_WARNING 2
#define TRACE_LEVEL_INFORMATION 3
#define TRACE_LEVEL_VERBOSE 4
#define TRACE_DRIVER 1
#define TRACE_DEVICE 2
#define TRACE_INPUT 3
#define TraceEvents(...) ((void)0)
#define TraceLoggingWrite(...) ((void)0)
#define TraceLoggingString(a, b) 0
#define TraceLoggingUInt16(a, b) 0
#define EVENT_DEVICE_IDENTIFICATION 0
#define EVENT_DEVICE_ID_SUBTYPE_NOTFOUND ""
#define EVENT_DEVICE_ID_SUBTYPE_HIDREG_NOTFOUND ""
#define EVENT_DRIVER_FUNC_SUBTYPE ""
static int g_hAmtPtpDeviceTraceProvider = 0;

/* ---- WDF / USB / HID handle & struct stubs ---- */
typedef PVOID WDFDRIVER;
typedef PVOID PWDFDEVICE_INIT;
typedef PVOID WDFDEVICE;
typedef PVOID WDFOBJECT;
typedef PVOID WDFUSBDEVICE;
typedef PVOID WDFUSBPIPE;
typedef PVOID WDFUSBINTERFACE;
typedef PVOID WDFQUEUE;
typedef PVOID WDFREQUEST;
typedef PVOID WDFMEMORY;
typedef PVOID WDFKEY;
typedef struct _MOCK_WAITLOCK *WDFWAITLOCK;
typedef struct _MOCK_TIMER *WDFTIMER;
typedef struct _MOCK_WORKITEM *WDFWORKITEM;
typedef PVOID WDFIOTARGET;
typedef PVOID WDFCMRESLIST;
typedef PVOID WDFCONTEXT;
typedef ULONG USBD_STATUS;
typedef ULONG GUID;
static const GUID GUID_DEVINTERFACE_AmtPtpDevice = 1;

typedef enum _WDF_POWER_DEVICE_STATE {
	WdfPowerDeviceInvalid = 0,
	WdfPowerDeviceD0,
	WdfPowerDeviceD1,
	WdfPowerDeviceD2,
	WdfPowerDeviceD3,
	WdfPowerDeviceD3Final,
	WdfPowerDevicePrepareForHibernation,
	WdfPowerDeviceMaximum
} WDF_POWER_DEVICE_STATE;

typedef enum _WDF_IO_TARGET_SENT_IO_ACTION {
	WdfIoTargetCancelSentIo = 1
} WDF_IO_TARGET_SENT_IO_ACTION;

typedef enum _WDF_USB_PIPE_TYPE {
	WdfUsbPipeTypeInterrupt = 1
} WDF_USB_PIPE_TYPE;

typedef struct _USB_DEVICE_DESCRIPTOR {
	USHORT idVendor;
	USHORT idProduct;
	USHORT bcdDevice;
} USB_DEVICE_DESCRIPTOR;

typedef struct _WDF_USB_DEVICE_INFORMATION {
	ULONG Traits;
} WDF_USB_DEVICE_INFORMATION;
#define WDF_USB_DEVICE_TRAIT_AT_HIGH_SPEED 1
#define WDF_USB_DEVICE_TRAIT_SELF_POWERED 2
#define WDF_USB_DEVICE_TRAIT_REMOTE_WAKE_CAPABLE 4
#define WDF_USB_DEVICE_INFORMATION_INIT(p) memset((p), 0, sizeof(*(p)))

typedef struct _WDF_USB_PIPE_INFORMATION {
	WDF_USB_PIPE_TYPE PipeType;
} WDF_USB_PIPE_INFORMATION;
#define WDF_USB_PIPE_INFORMATION_INIT(p) memset((p), 0, sizeof(*(p)))

typedef struct _WDF_USB_DEVICE_SELECT_CONFIG_PARAMS {
	struct {
		struct {
			WDFUSBINTERFACE ConfiguredUsbInterface;
			UCHAR NumberConfiguredPipes;
		} SingleInterface;
	} Types;
} WDF_USB_DEVICE_SELECT_CONFIG_PARAMS;
#define WDF_USB_DEVICE_SELECT_CONFIG_PARAMS_INIT_SINGLE_INTERFACE(p) memset((p), 0, sizeof(*(p)))

typedef struct _WDF_MEMORY_DESCRIPTOR {
	PVOID Buffer;
	ULONG BufferLength;
} WDF_MEMORY_DESCRIPTOR, *PWDF_MEMORY_DESCRIPTOR;
#define WDF_MEMORY_DESCRIPTOR_INIT_BUFFER(desc, buf, len) do { (desc)->Buffer = (buf); (desc)->BufferLength = (len); } while (0)

typedef enum _WDF_USB_BMREQUEST_DIRECTION {
	BmRequestHostToDevice = 0,
	BmRequestDeviceToHost = 1
} WDF_USB_BMREQUEST_DIRECTION;

typedef enum _WDF_USB_BMREQUEST_RECIPIENT {
	BmRequestToInterface = 1
} WDF_USB_BMREQUEST_RECIPIENT;

typedef enum _WDF_USB_BMREQUEST_TYPE {
	BmRequestClass = 1
} WDF_USB_BMREQUEST_TYPE;

typedef struct _WDF_USB_CONTROL_SETUP_PACKET {
	struct {
		union {
			struct {
				UCHAR Direction;
				UCHAR Type;
				UCHAR Recipient;
			} Request;
		} bm;
		UCHAR bRequest;
		USHORT wValue;
		USHORT wIndex;
	} Packet;
} WDF_USB_CONTROL_SETUP_PACKET, *PWDF_USB_CONTROL_SETUP_PACKET;

#define WDF_USB_CONTROL_SETUP_PACKET_INIT(pkt, dir, recip, req, val, idx) do { \
	memset((pkt), 0, sizeof(*(pkt))); \
	(pkt)->Packet.bm.Request.Direction = (UCHAR)(dir); \
	(pkt)->Packet.bm.Request.Recipient = (UCHAR)(recip); \
	(pkt)->Packet.bRequest = (UCHAR)(req); \
	(pkt)->Packet.wValue = (USHORT)(val); \
	(pkt)->Packet.wIndex = (USHORT)(idx); \
} while (0)

typedef struct _WDF_REQUEST_SEND_OPTIONS {
	ULONG Flags;
	LONGLONG Timeout;
} WDF_REQUEST_SEND_OPTIONS, *PWDF_REQUEST_SEND_OPTIONS;
#define WDF_REQUEST_SEND_OPTION_TIMEOUT 1
#define WDF_REQUEST_SEND_OPTIONS_INIT(o, f) do { (o)->Flags = (f); (o)->Timeout = 0; } while (0)
#define WDF_REQUEST_SEND_OPTIONS_SET_TIMEOUT(o, t) do { (o)->Timeout = (t); } while (0)
#define WDF_REL_TIMEOUT_IN_SEC(s) ((LONGLONG)(s) * -10000000LL)
#define WDF_REL_TIMEOUT_IN_MS(ms) ((LONGLONG)(ms) * -10000LL)

typedef struct _WDF_OBJECT_ATTRIBUTES {
	WDFOBJECT ParentObject;
} WDF_OBJECT_ATTRIBUTES, *PWDF_OBJECT_ATTRIBUTES;
#define WDF_OBJECT_ATTRIBUTES_INIT(a) memset((a), 0, sizeof(*(a)))
#define WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(a, t) memset((a), 0, sizeof(*(a)))

typedef NTSTATUS EVT_WDF_DEVICE_PREPARE_HARDWARE(WDFDEVICE, WDFCMRESLIST, WDFCMRESLIST);
typedef NTSTATUS EVT_WDF_DEVICE_D0_ENTRY(WDFDEVICE, WDF_POWER_DEVICE_STATE);
typedef NTSTATUS EVT_WDF_DEVICE_D0_EXIT(WDFDEVICE, WDF_POWER_DEVICE_STATE);
typedef VOID EVT_WDF_WORKITEM(WDFWORKITEM);
typedef VOID EVT_WDF_TIMER(WDFTIMER);
typedef VOID EVT_WDF_USB_READER_COMPLETION_ROUTINE(WDFUSBPIPE, WDFMEMORY, size_t, WDFCONTEXT);
typedef BOOLEAN EVT_WDF_USB_READERS_FAILED(WDFUSBPIPE, NTSTATUS, USBD_STATUS);

typedef struct _WDF_PNPPOWER_EVENT_CALLBACKS {
	EVT_WDF_DEVICE_PREPARE_HARDWARE *EvtDevicePrepareHardware;
	EVT_WDF_DEVICE_D0_ENTRY *EvtDeviceD0Entry;
	EVT_WDF_DEVICE_D0_EXIT *EvtDeviceD0Exit;
} WDF_PNPPOWER_EVENT_CALLBACKS;
#define WDF_PNPPOWER_EVENT_CALLBACKS_INIT(p) memset((p), 0, sizeof(*(p)))

typedef struct _WDF_DEVICE_PNP_CAPABILITIES {
	int SurpriseRemovalOK;
} WDF_DEVICE_PNP_CAPABILITIES;
#define WDF_DEVICE_PNP_CAPABILITIES_INIT(p) memset((p), 0, sizeof(*(p)))

typedef struct _WDF_WORKITEM_CONFIG {
	EVT_WDF_WORKITEM *EvtWorkItemFunc;
} WDF_WORKITEM_CONFIG;
#define WDF_WORKITEM_CONFIG_INIT(c, fn) do { (c)->EvtWorkItemFunc = (fn); } while (0)

typedef struct _WDF_TIMER_CONFIG {
	EVT_WDF_TIMER *EvtTimerFunc;
	BOOLEAN AutomaticSerialization;
} WDF_TIMER_CONFIG;
#define WDF_TIMER_CONFIG_INIT(c, fn) do { (c)->EvtTimerFunc = (fn); (c)->AutomaticSerialization = TRUE; } while (0)

typedef struct _WDF_USB_CONTINUOUS_READER_CONFIG {
	EVT_WDF_USB_READER_COMPLETION_ROUTINE *EvtUsbTargetPipeReadComplete;
	WDFCONTEXT EvtUsbTargetPipeReadCompleteContext;
	size_t TransferLength;
	EVT_WDF_USB_READERS_FAILED *EvtUsbTargetPipeReadersFailed;
} WDF_USB_CONTINUOUS_READER_CONFIG;
#define WDF_USB_CONTINUOUS_READER_CONFIG_INIT(c, fn, ctx, len) do { \
	memset((c), 0, sizeof(*(c))); \
	(c)->EvtUsbTargetPipeReadComplete = (fn); \
	(c)->EvtUsbTargetPipeReadCompleteContext = (ctx); \
	(c)->TransferLength = (len); \
} while (0)

typedef struct _HID_XFER_PACKET {
	PUCHAR reportBuffer;
	ULONG  reportBufferLen;
	UCHAR  reportId;
} HID_XFER_PACKET, *PHID_XFER_PACKET;

typedef struct _HID_DEVICE_ATTRIBUTES {
	ULONG  Size;
	USHORT VendorID;
	USHORT ProductID;
	USHORT VersionNumber;
	USHORT Reserved[11];
} HID_DEVICE_ATTRIBUTES, *PHID_DEVICE_ATTRIBUTES;

#define WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(type, name) \
	static type *name(WDFOBJECT obj);

#include "../AmtPtpDeviceUsbUm/include/AppleDefinition.h"
#include "../AmtPtpDeviceUsbUm/include/Hid.h"
#include "../AmtPtpDeviceUsbUm/include/Device.h"

/* Stubs for ControlPanel / Queue */
static NTSTATUS AmtPtpControlPanelPipeStart(PDEVICE_CONTEXT ctx) { UNREFERENCED_PARAMETER(ctx); return STATUS_SUCCESS; }
static VOID AmtPtpControlPanelPipeStop(PDEVICE_CONTEXT ctx) { UNREFERENCED_PARAMETER(ctx); }
static NTSTATUS AmtPtpDeviceQueueInitialize(WDFDEVICE dev) { UNREFERENCED_PARAMETER(dev); return STATUS_SUCCESS; }

/* -------------------------------------------------------------------------
 * Pthread-backed WDF runtime + deterministic pause / injection hooks
 * ------------------------------------------------------------------------- */

typedef struct _MOCK_WAITLOCK {
	pthread_mutex_t Mutex;
	pthread_mutex_t StateLock;
	pthread_cond_t  StateCond;
	int             Held;
	int             Waiting;
} MOCK_WAITLOCK;

typedef struct _MOCK_TIMER {
	WDFOBJECT       Parent;
	EVT_WDF_TIMER  *Callback;
	pthread_mutex_t Lock;
	pthread_cond_t  Cond;
	int             Armed;
	int             Running;
	int             StartCount;
	int             StopCount;
} MOCK_TIMER;

typedef struct _MOCK_WORKITEM {
	WDFOBJECT         Parent;
	EVT_WDF_WORKITEM *Callback;
	pthread_mutex_t   Lock;
	pthread_cond_t    Cond;
	int               Running;
	int               Queued;
	int               EnqueueCount;
	int               FlushCount;
	pthread_t         WorkerThread;
	int               HasWorkerThread;
} MOCK_WORKITEM;

typedef struct _MOCK_MEM {
	void  *buf;
	size_t len;
} MOCK_MEM;

typedef struct _MOCK_REQUEST {
	MOCK_MEM inMem;
	MOCK_MEM outMem;
	size_t   info;
} MOCK_REQUEST;

typedef void (*POST_FLUSH_HOOK)(void);

typedef struct _MOCK_STATE {
	DEVICE_CONTEXT  ctx;
	MOCK_WAITLOCK   waitLocks[8];
	int             waitLockCount;
	MOCK_TIMER      timers[4];
	int             timerCount;
	MOCK_WORKITEM   workItem;

	pthread_mutex_t hwLock;
	pthread_cond_t  hwCond;
	BOOL            hwWellspringOn;
	NTSTATUS        nextReadStatus;
	NTSTATUS        nextWriteTrueStatus;
	NTSTATUS        nextWriteFalseStatus;
	int             modeReadCalls;
	int             modeWriteTrueCalls;
	int             modeWriteFalseCalls;
	int             hapticWriteCalls;
	int             ioTargetStarted;

	/* Deterministic pause hook on Wellspring mode reads and writes */
	int             pauseInRead;
	int             pausedInRead;
	int             releaseInRead;

	int             pauseAfterWriteFalse;
	int             pausedAfterWriteFalse;
	int             releaseAfterWriteFalse;

	int             pauseInWriteTrue;
	int             pausedInWriteTrue;
	int             releaseInWriteTrue;

	/* Optional hook fired immediately after WdfWorkItemFlush returns */
	POST_FLUSH_HOOK postFlushHook;
	int             postFlushHookFired;

	/* Optional one-shot hook fired just before acquiring WellspringModeLock */
	POST_FLUSH_HOOK preWellspringLockHook;
	int             preWellspringLockHookFired;
} MOCK_STATE;

static MOCK_STATE g_mock;

static DEVICE_CONTEXT *DeviceGetContext(WDFOBJECT obj)
{
	UNREFERENCED_PARAMETER(obj);
	return &g_mock.ctx;
}

static WDFOBJECT WdfObjectContextGetObject(PVOID ctx)
{
	UNREFERENCED_PARAMETER(ctx);
	return (WDFOBJECT)&g_mock.ctx;
}

static WDFDRIVER WdfGetDriver(void) { return (WDFDRIVER)1; }
static NTSTATUS WdfDriverOpenParametersRegistryKey(WDFDRIVER d, ULONG a, PWDF_OBJECT_ATTRIBUTES attr, WDFKEY *k)
{
	UNREFERENCED_PARAMETER(d);
	UNREFERENCED_PARAMETER(a);
	UNREFERENCED_PARAMETER(attr);
	*k = NULL;
	return STATUS_UNSUCCESSFUL;
}
static NTSTATUS WdfRegistryQueryULong(WDFKEY k, PUNICODE_STRING n, PULONG v)
{
	UNREFERENCED_PARAMETER(k);
	UNREFERENCED_PARAMETER(n);
	UNREFERENCED_PARAMETER(v);
	return STATUS_UNSUCCESSFUL;
}
static void WdfRegistryClose(WDFKEY k) { UNREFERENCED_PARAMETER(k); }

static void WdfDeviceInitSetPnpPowerEventCallbacks(PWDFDEVICE_INIT i, WDF_PNPPOWER_EVENT_CALLBACKS *c)
{
	UNREFERENCED_PARAMETER(i);
	UNREFERENCED_PARAMETER(c);
}
static NTSTATUS WdfDeviceCreate(PWDFDEVICE_INIT *i, PWDF_OBJECT_ATTRIBUTES a, WDFDEVICE *d)
{
	UNREFERENCED_PARAMETER(i);
	UNREFERENCED_PARAMETER(a);
	*d = (WDFDEVICE)&g_mock.ctx;
	return STATUS_SUCCESS;
}
static void WdfDeviceSetPnpCapabilities(WDFDEVICE d, WDF_DEVICE_PNP_CAPABILITIES *c)
{
	UNREFERENCED_PARAMETER(d);
	UNREFERENCED_PARAMETER(c);
}
static NTSTATUS WdfDeviceCreateDeviceInterface(WDFDEVICE d, const GUID *g, PCWSTR r)
{
	UNREFERENCED_PARAMETER(d);
	UNREFERENCED_PARAMETER(g);
	UNREFERENCED_PARAMETER(r);
	return STATUS_SUCCESS;
}

static NTSTATUS WdfWaitLockCreate(PWDF_OBJECT_ATTRIBUTES a, WDFWAITLOCK *l)
{
	UNREFERENCED_PARAMETER(a);
	assert(g_mock.waitLockCount < (int)ARRAYSIZE(g_mock.waitLocks));
	MOCK_WAITLOCK *wl = &g_mock.waitLocks[g_mock.waitLockCount++];
	memset(wl, 0, sizeof(*wl));
	pthread_mutex_init(&wl->Mutex, NULL);
	pthread_mutex_init(&wl->StateLock, NULL);
	pthread_cond_init(&wl->StateCond, NULL);
	*l = wl;
	return STATUS_SUCCESS;
}
static NTSTATUS WdfWaitLockAcquire(WDFWAITLOCK l, LONGLONG *timeout)
{
	POST_FLUSH_HOOK preHook = NULL;
	UNREFERENCED_PARAMETER(timeout);
	assert(l != NULL);

	if (l == g_mock.ctx.WellspringModeLock) {
		pthread_mutex_lock(&g_mock.hwLock);
		if (g_mock.preWellspringLockHook != NULL) {
			preHook = g_mock.preWellspringLockHook;
			g_mock.preWellspringLockHook = NULL;
			g_mock.preWellspringLockHookFired++;
		}
		pthread_mutex_unlock(&g_mock.hwLock);
		if (preHook != NULL) {
			preHook();
		}
	}

	pthread_mutex_lock(&l->StateLock);
	l->Waiting++;
	pthread_cond_broadcast(&l->StateCond);
	pthread_mutex_unlock(&l->StateLock);

	pthread_mutex_lock(&l->Mutex);

	pthread_mutex_lock(&l->StateLock);
	l->Waiting--;
	l->Held = 1;
	pthread_cond_broadcast(&l->StateCond);
	pthread_mutex_unlock(&l->StateLock);
	return STATUS_SUCCESS;
}
static void WdfWaitLockRelease(WDFWAITLOCK l)
{
	assert(l != NULL);
	pthread_mutex_lock(&l->StateLock);
	l->Held = 0;
	pthread_cond_broadcast(&l->StateCond);
	pthread_mutex_unlock(&l->StateLock);

	pthread_mutex_unlock(&l->Mutex);
}

static void *MockWorkItemThreadProc(void *Arg)
{
	WDFWORKITEM item = (WDFWORKITEM)Arg;
	for (;;) {
		item->Callback(item);

		pthread_mutex_lock(&item->Lock);
		if (item->Queued) {
			item->Queued = 0;
			pthread_mutex_unlock(&item->Lock);
			continue;
		}
		item->Running = 0;
		pthread_cond_broadcast(&item->Cond);
		pthread_mutex_unlock(&item->Lock);
		break;
	}
	return NULL;
}

static NTSTATUS WdfWorkItemCreate(WDF_WORKITEM_CONFIG *c, PWDF_OBJECT_ATTRIBUTES a, WDFWORKITEM *w)
{
	MOCK_WORKITEM *item = &g_mock.workItem;
	memset(item, 0, sizeof(*item));
	pthread_mutex_init(&item->Lock, NULL);
	pthread_cond_init(&item->Cond, NULL);
	item->Parent = a ? a->ParentObject : (WDFOBJECT)&g_mock.ctx;
	item->Callback = c->EvtWorkItemFunc;
	*w = item;
	return STATUS_SUCCESS;
}
static WDFOBJECT WdfWorkItemGetParentObject(WDFWORKITEM w) { return w->Parent; }

static void WdfWorkItemEnqueue(WDFWORKITEM WorkItem)
{
	int shouldSpawn = 0;
	pthread_t oldThread;
	int joinOld = 0;

	pthread_mutex_lock(&WorkItem->Lock);
	WorkItem->EnqueueCount++;
	if (!WorkItem->Running) {
		WorkItem->Running = 1;
		WorkItem->Queued = 0;
		if (WorkItem->HasWorkerThread) {
			oldThread = WorkItem->WorkerThread;
			WorkItem->HasWorkerThread = 0;
			joinOld = 1;
		}
		shouldSpawn = 1;
	} else {
		WorkItem->Queued = 1;
	}
	pthread_mutex_unlock(&WorkItem->Lock);

	if (joinOld) {
		pthread_join(oldThread, NULL);
	}
	if (shouldSpawn) {
		pthread_mutex_lock(&WorkItem->Lock);
		if (pthread_create(&WorkItem->WorkerThread, NULL, MockWorkItemThreadProc, WorkItem) == 0) {
			WorkItem->HasWorkerThread = 1;
		}
		pthread_mutex_unlock(&WorkItem->Lock);
	}
}

static void WdfWorkItemFlush(WDFWORKITEM WorkItem)
{
	pthread_t threadToJoin;
	int needJoin = 0;
	POST_FLUSH_HOOK hook = NULL;

	pthread_mutex_lock(&WorkItem->Lock);
	WorkItem->FlushCount++;
	while (WorkItem->Running) {
		pthread_cond_wait(&WorkItem->Cond, &WorkItem->Lock);
	}
	if (WorkItem->HasWorkerThread) {
		threadToJoin = WorkItem->WorkerThread;
		WorkItem->HasWorkerThread = 0;
		needJoin = 1;
	}
	pthread_mutex_unlock(&WorkItem->Lock);

	if (needJoin) {
		pthread_join(threadToJoin, NULL);
	}

	pthread_mutex_lock(&g_mock.hwLock);
	if (g_mock.postFlushHook != NULL) {
		hook = g_mock.postFlushHook;
		g_mock.postFlushHook = NULL;
		g_mock.postFlushHookFired++;
	}
	pthread_mutex_unlock(&g_mock.hwLock);

	if (hook != NULL) {
		hook();
	}
}

static NTSTATUS WdfTimerCreate(WDF_TIMER_CONFIG *c, PWDF_OBJECT_ATTRIBUTES a, WDFTIMER *t)
{
	assert(g_mock.timerCount < (int)ARRAYSIZE(g_mock.timers));
	MOCK_TIMER *tm = &g_mock.timers[g_mock.timerCount++];
	memset(tm, 0, sizeof(*tm));
	pthread_mutex_init(&tm->Lock, NULL);
	pthread_cond_init(&tm->Cond, NULL);
	tm->Parent = a ? a->ParentObject : (WDFOBJECT)&g_mock.ctx;
	tm->Callback = c->EvtTimerFunc;
	*t = tm;
	return STATUS_SUCCESS;
}
static WDFOBJECT WdfTimerGetParentObject(WDFTIMER t) { return t->Parent; }
static BOOLEAN WdfTimerStart(WDFTIMER t, LONGLONG dueTime)
{
	BOOLEAN wasArmed;
	UNREFERENCED_PARAMETER(dueTime);
	pthread_mutex_lock(&t->Lock);
	wasArmed = t->Armed ? TRUE : FALSE;
	t->Armed = 1;
	t->StartCount++;
	pthread_mutex_unlock(&t->Lock);
	return wasArmed;
}
static BOOLEAN WdfTimerStop(WDFTIMER t, BOOLEAN wait)
{
	BOOLEAN wasArmed;
	pthread_mutex_lock(&t->Lock);
	wasArmed = t->Armed ? TRUE : FALSE;
	t->Armed = 0;
	t->StopCount++;
	if (wait) {
		while (t->Running) {
			pthread_cond_wait(&t->Cond, &t->Lock);
		}
	}
	pthread_mutex_unlock(&t->Lock);
	return wasArmed;
}

static WDFIOTARGET WdfUsbTargetPipeGetIoTarget(WDFUSBPIPE p) { return (WDFIOTARGET)p; }
static NTSTATUS WdfIoTargetStart(WDFIOTARGET t)
{
	UNREFERENCED_PARAMETER(t);
	g_mock.ioTargetStarted = 1;
	return STATUS_SUCCESS;
}
static void WdfIoTargetStop(WDFIOTARGET t, WDF_IO_TARGET_SENT_IO_ACTION a)
{
	UNREFERENCED_PARAMETER(t);
	UNREFERENCED_PARAMETER(a);
	g_mock.ioTargetStarted = 0;
}
static NTSTATUS WdfUsbTargetPipeConfigContinuousReader(WDFUSBPIPE p, WDF_USB_CONTINUOUS_READER_CONFIG *c)
{
	UNREFERENCED_PARAMETER(p);
	UNREFERENCED_PARAMETER(c);
	return STATUS_SUCCESS;
}
static NTSTATUS WdfUsbTargetDeviceCreate(WDFDEVICE d, PWDF_OBJECT_ATTRIBUTES a, WDFUSBDEVICE *u)
{
	UNREFERENCED_PARAMETER(d);
	UNREFERENCED_PARAMETER(a);
	*u = (WDFUSBDEVICE)0x3001;
	return STATUS_SUCCESS;
}
static void WdfUsbTargetDeviceGetDeviceDescriptor(WDFUSBDEVICE u, USB_DEVICE_DESCRIPTOR *desc)
{
	UNREFERENCED_PARAMETER(u);
	desc->idVendor = USB_VENDOR_ID_APPLE;
	desc->idProduct = USB_DEVICE_ID_APPLE_MAGICTRACKPAD2;
}
static NTSTATUS WdfUsbTargetDeviceRetrieveInformation(WDFUSBDEVICE u, WDF_USB_DEVICE_INFORMATION *info)
{
	UNREFERENCED_PARAMETER(u);
	info->Traits = WDF_USB_DEVICE_TRAIT_AT_HIGH_SPEED;
	return STATUS_SUCCESS;
}
static WDFUSBINTERFACE WdfUsbTargetDeviceGetInterface(WDFUSBDEVICE u, UCHAR idx)
{
	UNREFERENCED_PARAMETER(u);
	UNREFERENCED_PARAMETER(idx);
	return (WDFUSBINTERFACE)0x4001;
}
static UCHAR WdfUsbInterfaceGetNumConfiguredPipes(WDFUSBINTERFACE i)
{
	UNREFERENCED_PARAMETER(i);
	return 1;
}
static WDFUSBPIPE WdfUsbInterfaceGetConfiguredPipe(WDFUSBINTERFACE i, UCHAR idx, WDF_USB_PIPE_INFORMATION *info)
{
	UNREFERENCED_PARAMETER(i);
	UNREFERENCED_PARAMETER(idx);
	info->PipeType = WdfUsbPipeTypeInterrupt;
	return (WDFUSBPIPE)0x5001;
}
static void WdfUsbTargetPipeSetNoMaximumPacketSizeCheck(WDFUSBPIPE p) { UNREFERENCED_PARAMETER(p); }

static NTSTATUS MockWdfMemoryCreate(PWDF_OBJECT_ATTRIBUTES a, int pool, ULONG tag, size_t size, WDFMEMORY *mem, PVOID *buf)
{
	UNREFERENCED_PARAMETER(a);
	UNREFERENCED_PARAMETER(pool);
	UNREFERENCED_PARAMETER(tag);
	MOCK_MEM *m = (MOCK_MEM *)calloc(1, sizeof(MOCK_MEM));
	assert(m != NULL);
	m->buf = calloc(1, size);
	assert(m->buf != NULL);
	m->len = size;
	*mem = (WDFMEMORY)m;
	if (buf != NULL) {
		*buf = m->buf;
	}
	return STATUS_SUCCESS;
}
#define WdfMemoryCreate(a, pool, tag, size, mem, buf) \
	MockWdfMemoryCreate((a), (pool), (tag), (size), (mem), (PVOID *)(buf))
static void WdfObjectDelete(WDFOBJECT obj)
{
	MOCK_MEM *m = (MOCK_MEM *)obj;
	if (m != NULL) {
		free(m->buf);
		free(m);
	}
}
static PVOID WdfMemoryGetBuffer(WDFMEMORY mem, size_t *len)
{
	MOCK_MEM *m = (MOCK_MEM *)mem;
	if (len != NULL) {
		*len = m->len;
	}
	return m->buf;
}
static NTSTATUS WdfMemoryCopyFromBuffer(WDFMEMORY mem, size_t off, PVOID src, size_t len)
{
	MOCK_MEM *m = (MOCK_MEM *)mem;
	if (off + len > m->len) {
		return STATUS_INVALID_BUFFER_SIZE;
	}
	memcpy((UCHAR *)m->buf + off, src, len);
	return STATUS_SUCCESS;
}
static NTSTATUS WdfIoQueueRetrieveNextRequest(WDFQUEUE q, WDFREQUEST *req)
{
	UNREFERENCED_PARAMETER(q);
	*req = NULL;
	return STATUS_NO_MORE_ENTRIES;
}
static NTSTATUS WdfRequestRetrieveInputMemory(WDFREQUEST req, WDFMEMORY *mem)
{
	MOCK_REQUEST *r = (MOCK_REQUEST *)req;
	*mem = (WDFMEMORY)&r->inMem;
	return STATUS_SUCCESS;
}
static NTSTATUS WdfRequestRetrieveOutputMemory(WDFREQUEST req, WDFMEMORY *mem)
{
	MOCK_REQUEST *r = (MOCK_REQUEST *)req;
	*mem = (WDFMEMORY)&r->outMem;
	return STATUS_SUCCESS;
}
static NTSTATUS MockWdfRequestRetrieveOutputBuffer(WDFREQUEST req, size_t minLen, PVOID *buf, size_t *len)
{
	MOCK_REQUEST *r = (MOCK_REQUEST *)req;
	if (r->outMem.len < minLen) {
		return STATUS_INVALID_BUFFER_SIZE;
	}
	*buf = r->outMem.buf;
	if (len != NULL) {
		*len = r->outMem.len;
	}
	return STATUS_SUCCESS;
}
#define WdfRequestRetrieveOutputBuffer(req, minLen, buf, len) \
	MockWdfRequestRetrieveOutputBuffer((req), (minLen), (PVOID *)(buf), (len))
static void WdfRequestSetInformation(WDFREQUEST req, size_t info)
{
	MOCK_REQUEST *r = (MOCK_REQUEST *)req;
	r->info = info;
}
static void WdfRequestComplete(WDFREQUEST req, NTSTATUS status)
{
	UNREFERENCED_PARAMETER(req);
	UNREFERENCED_PARAMETER(status);
}
static NTSTATUS WdfRequestRequeue(WDFREQUEST req)
{
	UNREFERENCED_PARAMETER(req);
	return STATUS_SUCCESS;
}

static NTSTATUS WdfUsbTargetDeviceSendControlTransferSynchronously(
	WDFUSBDEVICE UsbDevice,
	WDFREQUEST Request,
	PWDF_REQUEST_SEND_OPTIONS RequestOptions,
	PWDF_USB_CONTROL_SETUP_PACKET SetupPacket,
	PWDF_MEMORY_DESCRIPTOR MemoryDescriptor,
	PULONG BytesTransferred
)
{
	UNREFERENCED_PARAMETER(UsbDevice);
	UNREFERENCED_PARAMETER(Request);
	UNREFERENCED_PARAMETER(RequestOptions);

	pthread_mutex_lock(&g_mock.hwLock);

	/* Haptic feature reports (0x0322 / 0x0323) */
	if (SetupPacket->Packet.wValue == 0x0322 || SetupPacket->Packet.wValue == 0x0323) {
		g_mock.hapticWriteCalls++;
		if (BytesTransferred != NULL) {
			*BytesTransferred = MemoryDescriptor->BufferLength;
		}
		pthread_mutex_unlock(&g_mock.hwLock);
		return STATUS_SUCCESS;
	}

	const struct BCM5974_CONFIG *cfg = g_mock.ctx.DeviceInfo;
	unsigned char *buf = (unsigned char *)MemoryDescriptor->Buffer;

	if (SetupPacket->Packet.bm.Request.Direction == BmRequestDeviceToHost) {
		if (g_mock.pauseInRead) {
			g_mock.pauseInRead = 0;
			g_mock.pausedInRead = 1;
			pthread_cond_broadcast(&g_mock.hwCond);
			while (!g_mock.releaseInRead) {
				pthread_cond_wait(&g_mock.hwCond, &g_mock.hwLock);
			}
			g_mock.pausedInRead = 0;
		}
		g_mock.modeReadCalls++;
		if (!NT_SUCCESS(g_mock.nextReadStatus)) {
			NTSTATUS st = g_mock.nextReadStatus;
			if (BytesTransferred != NULL) {
				*BytesTransferred = 0;
			}
			pthread_mutex_unlock(&g_mock.hwLock);
			return st;
		}
		buf[cfg->um_switch_idx] = g_mock.hwWellspringOn
			? (unsigned char)cfg->um_switch_on
			: (unsigned char)cfg->um_switch_off;
		if (BytesTransferred != NULL) {
			*BytesTransferred = MemoryDescriptor->BufferLength;
		}
		pthread_mutex_unlock(&g_mock.hwLock);
		return STATUS_SUCCESS;
	}

	/* HostToDevice mode write */
	BOOL turningOn = (buf[cfg->um_switch_idx] == (unsigned char)cfg->um_switch_on) ? TRUE : FALSE;

	if (turningOn) {
		if (g_mock.pauseInWriteTrue) {
			g_mock.pauseInWriteTrue = 0;
			g_mock.pausedInWriteTrue = 1;
			pthread_cond_broadcast(&g_mock.hwCond);
			while (!g_mock.releaseInWriteTrue) {
				pthread_cond_wait(&g_mock.hwCond, &g_mock.hwLock);
			}
			g_mock.pausedInWriteTrue = 0;
		}

		g_mock.modeWriteTrueCalls++;
		if (!NT_SUCCESS(g_mock.nextWriteTrueStatus)) {
			NTSTATUS st = g_mock.nextWriteTrueStatus;
			if (BytesTransferred != NULL) {
				*BytesTransferred = 0;
			}
			pthread_mutex_unlock(&g_mock.hwLock);
			return st;
		}
		g_mock.hwWellspringOn = TRUE;
	} else {
		g_mock.modeWriteFalseCalls++;
		if (!NT_SUCCESS(g_mock.nextWriteFalseStatus)) {
			NTSTATUS st = g_mock.nextWriteFalseStatus;
			if (BytesTransferred != NULL) {
				*BytesTransferred = 0;
			}
			pthread_mutex_unlock(&g_mock.hwLock);
			return st;
		}
		g_mock.hwWellspringOn = FALSE;

		if (g_mock.pauseAfterWriteFalse) {
			g_mock.pauseAfterWriteFalse = 0;
			g_mock.pausedAfterWriteFalse = 1;
			pthread_cond_broadcast(&g_mock.hwCond);
			while (!g_mock.releaseAfterWriteFalse) {
				pthread_cond_wait(&g_mock.hwCond, &g_mock.hwLock);
			}
			g_mock.pausedAfterWriteFalse = 0;
		}
	}

	if (BytesTransferred != NULL) {
		*BytesTransferred = MemoryDescriptor->BufferLength;
	}
	pthread_mutex_unlock(&g_mock.hwLock);
	return STATUS_SUCCESS;
}

/* Compile the real driver C files directly! */
#include "../AmtPtpDeviceUsbUm/Device.c"
#include "../AmtPtpDeviceUsbUm/Hid.c"
#include "../AmtPtpDeviceUsbUm/InputInterrupt.c"

/* -------------------------------------------------------------------------
 * Test harness helpers
 * ------------------------------------------------------------------------- */

static int g_Checks = 0;

#define CHECK(cond) do { \
	g_Checks++; \
	if (!(cond)) { \
		fprintf(stderr, "FAIL at %s:%d: %s\n", __FILE__, __LINE__, #cond); \
		exit(1); \
	} \
} while (0)

static void FixtureInit(void)
{
	memset(&g_mock, 0, sizeof(g_mock));
	pthread_mutex_init(&g_mock.hwLock, NULL);
	pthread_cond_init(&g_mock.hwCond, NULL);
	g_mock.nextReadStatus = STATUS_SUCCESS;
	g_mock.nextWriteTrueStatus = STATUS_SUCCESS;
	g_mock.nextWriteFalseStatus = STATUS_SUCCESS;

	WDFDEVICE dev = (WDFDEVICE)&g_mock.ctx;
	CHECK(NT_SUCCESS(AmtPtpCreateDevice((WDFDRIVER)1, NULL)));
	CHECK(NT_SUCCESS(AmtPtpEvtDevicePrepareHardware(dev, NULL, NULL)));
	CHECK(NT_SUCCESS(AmtPtpEvtDeviceD0Entry(dev, WdfPowerDeviceD3)));
	CHECK(g_mock.ctx.DeviceInfo != NULL);
	CHECK(g_mock.ctx.ModeTransitionLock != NULL);
	CHECK(g_mock.ctx.WellspringModeLock != NULL);
	CHECK(g_mock.ctx.EmergResetRetryTimer != NULL);
	CHECK(g_mock.ctx.EmergResetWorkItem != NULL);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.IsDeviceActive, 0, 0) == 1);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_MOUSE);
}

static void FixtureDestroy(void)
{
	if (g_mock.ctx.EmergResetWorkItem != NULL) {
		WdfWorkItemFlush(g_mock.ctx.EmergResetWorkItem);
	}
	pthread_cond_destroy(&g_mock.workItem.Cond);
	pthread_mutex_destroy(&g_mock.workItem.Lock);
	for (int i = 0; i < g_mock.timerCount; i++) {
		pthread_cond_destroy(&g_mock.timers[i].Cond);
		pthread_mutex_destroy(&g_mock.timers[i].Lock);
	}
	for (int i = 0; i < g_mock.waitLockCount; i++) {
		pthread_cond_destroy(&g_mock.waitLocks[i].StateCond);
		pthread_mutex_destroy(&g_mock.waitLocks[i].StateLock);
		pthread_mutex_destroy(&g_mock.waitLocks[i].Mutex);
	}
	pthread_rwlock_destroy(&g_mock.ctx.SettingsLock.Lock);
	pthread_cond_destroy(&g_mock.hwCond);
	pthread_mutex_destroy(&g_mock.hwLock);
}

static NTSTATUS SendSetReportMode(UCHAR Mode)
{
	PTP_DEVICE_INPUT_MODE_REPORT report;
	MOCK_REQUEST req;
	UCHAR dummyOut[REPORTID_REPORTMODE];

	memset(&report, 0, sizeof(report));
	memset(&req, 0, sizeof(req));
	report.ReportID = REPORTID_REPORTMODE;
	report.Mode = Mode;

	req.inMem.buf = &report;
	req.inMem.len = sizeof(report);
	req.outMem.buf = dummyOut;
	req.outMem.len = REPORTID_REPORTMODE;

	return AmtPtpSetFeatures((WDFDEVICE)&g_mock.ctx, (WDFREQUEST)&req);
}

static void SendMalformedInterrupt(void)
{
	UCHAR badPacket[2] = { 0x02, 0x00 };
	MOCK_MEM mem = { badPacket, sizeof(badPacket) };
	/* NumBytesTransferred = 1 < headerSize (TYPE5 header is 46 bytes) */
	AmtPtpEvtUsbInterruptPipeReadComplete(
		g_mock.ctx.InterruptPipe,
		(WDFMEMORY)&mem,
		1,
		&g_mock.ctx
	);
}

static void FireRetryTimerIfArmed(void)
{
	MOCK_TIMER *tm = g_mock.ctx.EmergResetRetryTimer;
	int shouldFire = 0;
	pthread_mutex_lock(&tm->Lock);
	if (tm->Armed) {
		tm->Armed = 0;
		tm->Running = 1;
		shouldFire = 1;
	}
	pthread_mutex_unlock(&tm->Lock);

	if (shouldFire) {
		tm->Callback(tm);
		pthread_mutex_lock(&tm->Lock);
		tm->Running = 0;
		pthread_cond_broadcast(&tm->Cond);
		pthread_mutex_unlock(&tm->Lock);
		WdfWorkItemFlush(g_mock.ctx.EmergResetWorkItem);
	}
}

static void *FireRetryTimerAsyncProc(void *Arg)
{
	int *fired = (int *)Arg;
	MOCK_TIMER *tm = g_mock.ctx.EmergResetRetryTimer;
	int shouldFire = 0;

	pthread_mutex_lock(&tm->Lock);
	if (tm->Armed) {
		tm->Armed = 0;
		tm->Running = 1;
		shouldFire = 1;
	}
	pthread_mutex_unlock(&tm->Lock);

	if (fired != NULL) {
		*fired = shouldFire;
	}

	if (shouldFire) {
		tm->Callback(tm);
		pthread_mutex_lock(&tm->Lock);
		tm->Running = 0;
		pthread_cond_broadcast(&tm->Cond);
		pthread_mutex_unlock(&tm->Lock);
	}
	return NULL;
}

static int IsRetryTimerArmed(void)
{
	MOCK_TIMER *tm = g_mock.ctx.EmergResetRetryTimer;
	int armed;
	pthread_mutex_lock(&tm->Lock);
	armed = tm->Armed;
	pthread_mutex_unlock(&tm->Lock);
	return armed;
}

static int GetWorkItemEnqueueCount(void)
{
	int count;
	pthread_mutex_lock(&g_mock.workItem.Lock);
	count = g_mock.workItem.EnqueueCount;
	pthread_mutex_unlock(&g_mock.workItem.Lock);
	return count;
}

/* Helper thread to release a paused worker after main thread enters WdfWorkItemFlush */
static void *ReleasePausedAfterWriteFalseProc(void *Arg)
{
	UNREFERENCED_PARAMETER(Arg);
	struct timespec ts = { 0, 5000000 }; /* 5 ms */
	nanosleep(&ts, NULL);

	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.releaseAfterWriteFalse = 1;
	pthread_cond_broadcast(&g_mock.hwCond);
	pthread_mutex_unlock(&g_mock.hwLock);
	return NULL;
}

static void *ReleasePausedInWriteTrueProc(void *Arg)
{
	UNREFERENCED_PARAMETER(Arg);
	struct timespec ts = { 0, 5000000 }; /* 5 ms */
	nanosleep(&ts, NULL);

	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.releaseInWriteTrue = 1;
	pthread_cond_broadcast(&g_mock.hwCond);
	pthread_mutex_unlock(&g_mock.hwLock);
	return NULL;
}

static void InjectMalformedInterruptPostFlush(void)
{
	/* Simulate the interrupt reader firing right after WdfWorkItemFlush returns,
	 * even if IsWellspringModeOn were still TRUE and EmergResetRecoveryPending == 0. */
	SendMalformedInterrupt();
}

/* -------------------------------------------------------------------------
 * Test cases
 * ------------------------------------------------------------------------- */

/* TEST 1: Pending emergency reset cancelled on Mouse mode switch */
static void TestMouseModeSwitchCancelsPendingEmergReset(void)
{
	FixtureInit();
	CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_WINDOWS)));
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);
	CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);

	/* Fail emergency reset triggered by a malformed interrupt */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextWriteTrueStatus = STATUS_IO_TIMEOUT;
	pthread_mutex_unlock(&g_mock.hwLock);

	SendMalformedInterrupt();
	WdfWorkItemFlush(g_mock.ctx.EmergResetWorkItem);

	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 1);
	CHECK(IsRetryTimerArmed() == 1);
	CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);

	/* Allow writes again; host switches to Mouse mode */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextWriteTrueStatus = STATUS_SUCCESS;
	g_mock.modeWriteTrueCalls = 0;
	pthread_mutex_unlock(&g_mock.hwLock);

	CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_MOUSE)));
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_MOUSE);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 0);
	CHECK(IsRetryTimerArmed() == 0);
	CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
	CHECK(g_mock.hwWellspringOn == FALSE);

	/* Even if the timer callback runs late, it must not enqueue or re-enable */
	FireRetryTimerIfArmed();
	AmtPtpEvtEmergResetRetryTimer(g_mock.ctx.EmergResetRetryTimer);
	WdfWorkItemFlush(g_mock.ctx.EmergResetWorkItem);
	CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
	CHECK(g_mock.hwWellspringOn == FALSE);
	CHECK(g_mock.modeWriteTrueCalls == 0);

	FixtureDestroy();
	printf("PASS: TestMouseModeSwitchCancelsPendingEmergReset\n");
}

/* TEST 2 (PR #70 review scenario): Worker paused before re-enable + malformed
 * interrupt arriving right after WdfWorkItemFlush cannot undo Mouse switch. */
static void TestInterruptAfterFlushAndWorkerPausedBeforeReEnable(void)
{
	pthread_t releaser;

	FixtureInit();
	CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_WINDOWS)));
	CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);
	CHECK(g_mock.hwWellspringOn == TRUE);

	/* Pause the worker immediately after AmtPtpSetWellspringMode(FALSE),
	 * right before AmtPtpEmergResetDevice checks IsDeviceActive/RequestedCollection
	 * and writes TRUE. */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.modeWriteTrueCalls = 0;
	g_mock.pauseAfterWriteFalse = 1;
	g_mock.postFlushHook = InjectMalformedInterruptPostFlush;
	pthread_mutex_unlock(&g_mock.hwLock);

	SendMalformedInterrupt();

	/* Wait until the worker is paused right before re-enable */
	pthread_mutex_lock(&g_mock.hwLock);
	while (!g_mock.pausedAfterWriteFalse) {
		pthread_cond_wait(&g_mock.hwCond, &g_mock.hwLock);
	}
	pthread_mutex_unlock(&g_mock.hwLock);

	int enqueuesBeforeSwitch = GetWorkItemEnqueueCount();
	CHECK(enqueuesBeforeSwitch == 1);

	/* Release the paused worker while Mouse switch is flushing it */
	CHECK(pthread_create(&releaser, NULL, ReleasePausedAfterWriteFalseProc, NULL) == 0);

	CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_MOUSE)));
	pthread_join(releaser, NULL);

	/* Verify:
	 * 1. Post-flush interrupt hook actually fired.
	 * 2. No new work item was enqueued by the post-flush malformed interrupt.
	 * 3. The paused worker saw RequestedCollection != PTP_COLLECTION_WINDOWS and
	 *    aborted without writing TRUE (modeWriteTrueCalls == 0).
	 * 4. Recovery state and retry timer remain clear, and Mouse mode holds. */
	CHECK(g_mock.postFlushHookFired == 1);
	CHECK(GetWorkItemEnqueueCount() == enqueuesBeforeSwitch);
	CHECK(g_mock.modeWriteTrueCalls == 0);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_MOUSE);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 0);
	CHECK(IsRetryTimerArmed() == 0);
	CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
	CHECK(g_mock.hwWellspringOn == FALSE);

	FixtureDestroy();
	printf("PASS: TestInterruptAfterFlushAndWorkerPausedBeforeReEnable\n");
}

/* TEST 3: Malformed interrupt arriving right after flush while IsWellspringModeOn
 * is still TRUE (no prior worker running) is gated by RequestedCollection. */
static void TestInterruptAfterFlushWhileWellspringStillTrueIsGated(void)
{
	FixtureInit();
	CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_WINDOWS)));
	CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);
	CHECK(g_mock.hwWellspringOn == TRUE);

	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.modeWriteTrueCalls = 0;
	g_mock.postFlushHook = InjectMalformedInterruptPostFlush;
	pthread_mutex_unlock(&g_mock.hwLock);

	/* At the moment WdfWorkItemFlush returns, IsWellspringModeOn is STILL TRUE
	 * and EmergResetRecoveryPending == 0. The post-flush hook fires
	 * AmtPtpEvtUsbInterruptPipeReadComplete with a malformed packet. */
	CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_MOUSE)));

	CHECK(g_mock.postFlushHookFired == 1);
	CHECK(GetWorkItemEnqueueCount() == 0);
	CHECK(g_mock.modeWriteTrueCalls == 0);
	CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
	CHECK(g_mock.hwWellspringOn == FALSE);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_MOUSE);

	FixtureDestroy();
	printf("PASS: TestInterruptAfterFlushWhileWellspringStillTrueIsGated\n");
}

/* TEST 4: Worker already inside SetWellspringMode(TRUE) is serialized with Mouse
 * switch via WellspringModeLock, and Mouse switch turns Wellspring back OFF. */
static void TestWorkerPausedInWriteTrueSerializedWithMouseSwitch(void)
{
	pthread_t releaser;

	FixtureInit();
	CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_WINDOWS)));

	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.pauseInWriteTrue = 1;
	g_mock.modeWriteFalseCalls = 0;
	pthread_mutex_unlock(&g_mock.hwLock);

	SendMalformedInterrupt();

	/* Wait until the worker has passed the pre-write check and is paused inside Write(TRUE) */
	pthread_mutex_lock(&g_mock.hwLock);
	while (!g_mock.pausedInWriteTrue) {
		pthread_cond_wait(&g_mock.hwCond, &g_mock.hwLock);
	}
	pthread_mutex_unlock(&g_mock.hwLock);

	CHECK(pthread_create(&releaser, NULL, ReleasePausedInWriteTrueProc, NULL) == 0);

	/* Mouse switch drains the worker, acquires WellspringModeLock after the worker
	 * finishes Write(TRUE), observes Wellspring ON, and writes FALSE. */
	CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_MOUSE)));
	pthread_join(releaser, NULL);

	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_MOUSE);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	CHECK(IsRetryTimerArmed() == 0);
	CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
	CHECK(g_mock.hwWellspringOn == FALSE);
	/* One FALSE from AmtPtpEmergResetDevice + one FALSE from Mouse switch */
	CHECK(g_mock.modeWriteFalseCalls == 2);

	FixtureDestroy();
	printf("PASS: TestWorkerPausedInWriteTrueSerializedWithMouseSwitch\n");
}

/* TEST 5: Failed Mouse switch (SetWellspringMode(FALSE) or GetWellspringMode fails)
 * restores RequestedCollection so driver state stays consistent with hardware. */
static void TestFailedMouseSwitchRestoresRequestedCollection(void)
{
	FixtureInit();
	CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_WINDOWS)));
	CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);

	/* Case A: AmtPtpSetWellspringMode(FALSE) fails */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextWriteFalseStatus = STATUS_IO_TIMEOUT;
	pthread_mutex_unlock(&g_mock.hwLock);

	NTSTATUS status = SendSetReportMode(PTP_COLLECTION_MOUSE);
	CHECK(status == STATUS_IO_TIMEOUT);
	CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);
	CHECK(g_mock.hwWellspringOn == TRUE);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);

	/* Case B: AmtPtpGetWellspringMode fails */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextWriteFalseStatus = STATUS_SUCCESS;
	g_mock.nextReadStatus = STATUS_IO_TIMEOUT;
	pthread_mutex_unlock(&g_mock.hwLock);

	status = SendSetReportMode(PTP_COLLECTION_MOUSE);
	CHECK(status == STATUS_IO_TIMEOUT);
	CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);

	/* Subsequent malformed interrupt can still recover Wellspring mode once USB recovers */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextReadStatus = STATUS_SUCCESS;
	pthread_mutex_unlock(&g_mock.hwLock);

	int enqueuesBefore = GetWorkItemEnqueueCount();
	SendMalformedInterrupt();
	WdfWorkItemFlush(g_mock.ctx.EmergResetWorkItem);
	CHECK(GetWorkItemEnqueueCount() == enqueuesBefore + 1);
	CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);
	CHECK(g_mock.hwWellspringOn == TRUE);

	FixtureDestroy();
	printf("PASS: TestFailedMouseSwitchRestoresRequestedCollection\n");
}

/* TEST 6: Explicit PTP_COLLECTION_WINDOWS success clears stale recovery state */
static void TestWindowsModeSwitchClearsStaleRecoveryOnSuccess(void)
{
	FixtureInit();
	CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_WINDOWS)));

	/* Fail an emergency reset so recovery is pending and retry timer is armed */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextWriteTrueStatus = STATUS_IO_TIMEOUT;
	pthread_mutex_unlock(&g_mock.hwLock);

	SendMalformedInterrupt();
	WdfWorkItemFlush(g_mock.ctx.EmergResetWorkItem);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
	CHECK(IsRetryTimerArmed() == 1);

	/* Now explicit PTP_COLLECTION_WINDOWS succeeds */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextWriteTrueStatus = STATUS_SUCCESS;
	pthread_mutex_unlock(&g_mock.hwLock);

	CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_WINDOWS)));
	CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);
	CHECK(g_mock.hwWellspringOn == TRUE);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 0);
	CHECK(IsRetryTimerArmed() == 0);

	FixtureDestroy();
	printf("PASS: TestWindowsModeSwitchClearsStaleRecoveryOnSuccess\n");
}

/* TEST 7: Failed PTP_COLLECTION_WINDOWS from Mouse keeps RequestedCollection == MOUSE,
 * while failed PTP_COLLECTION_WINDOWS during pending Windows recovery preserves recovery. */
static void TestFailedWindowsSwitchHandlesBothOriginModes(void)
{
	FixtureInit();

	/* Origin: Mouse mode */
	CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_MOUSE)));
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_MOUSE);
	CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
	CHECK(g_mock.hwWellspringOn == FALSE);

	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextWriteTrueStatus = STATUS_IO_TIMEOUT;
	pthread_mutex_unlock(&g_mock.hwLock);

	CHECK(SendSetReportMode(PTP_COLLECTION_WINDOWS) == STATUS_IO_TIMEOUT);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_MOUSE);
	CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
	CHECK(IsRetryTimerArmed() == 0);

	/* Switch to Windows mode successfully, then fail an emergency reset */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextWriteTrueStatus = STATUS_SUCCESS;
	pthread_mutex_unlock(&g_mock.hwLock);
	CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_WINDOWS)));

	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextWriteTrueStatus = STATUS_IO_TIMEOUT;
	pthread_mutex_unlock(&g_mock.hwLock);
	SendMalformedInterrupt();
	WdfWorkItemFlush(g_mock.ctx.EmergResetWorkItem);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
	CHECK(IsRetryTimerArmed() == 1);

	/* Re-requesting Windows mode while failing preserves pending recovery */
	CHECK(SendSetReportMode(PTP_COLLECTION_WINDOWS) == STATUS_IO_TIMEOUT);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
	CHECK(IsRetryTimerArmed() == 1);

	/* Retry timer recovers once hardware responds */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextWriteTrueStatus = STATUS_SUCCESS;
	pthread_mutex_unlock(&g_mock.hwLock);
	FireRetryTimerIfArmed();

	CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);
	CHECK(g_mock.hwWellspringOn == TRUE);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	CHECK(IsRetryTimerArmed() == 0);

	FixtureDestroy();
	printf("PASS: TestFailedWindowsSwitchHandlesBothOriginModes\n");
}

/* TEST 8: Normal emergency reset in Windows PTP mode remains unchanged */
static void TestNormalEmergResetInWindowsModeUnchanged(void)
{
	FixtureInit();
	CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_WINDOWS)));

	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextWriteTrueStatus = STATUS_IO_TIMEOUT;
	pthread_mutex_unlock(&g_mock.hwLock);

	SendMalformedInterrupt();
	WdfWorkItemFlush(g_mock.ctx.EmergResetWorkItem);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 1);
	CHECK(IsRetryTimerArmed() == 1);
	CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);

	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextWriteTrueStatus = STATUS_SUCCESS;
	pthread_mutex_unlock(&g_mock.hwLock);
	FireRetryTimerIfArmed();

	CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);
	CHECK(g_mock.hwWellspringOn == TRUE);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 0);
	CHECK(IsRetryTimerArmed() == 0);

	FixtureDestroy();
	printf("PASS: TestNormalEmergResetInWindowsModeUnchanged\n");
}

/* TEST 9 (PR #70 follow-up): Failed Mouse mode query/write with an armed retry
 * restores bounded recovery (RequestedCollection, EmergResetRecoveryPending,
 * EmergResetRetryCount, and EmergResetRetryTimer), recovers once USB responds,
 * and respects AMT_PTP_EMERG_RESET_MAX_RETRIES exhaustion. */
static void TestFailedMouseQueryWithArmedRetryRestoresBoundedRecovery(void)
{
	/* Part A: Failed AmtPtpGetWellspringMode restores pending retry and recovers */
	FixtureInit();
	CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_WINDOWS)));
	CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);

	/* Fail an emergency reset so Wellspring is OFF and retry #1 is armed */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextWriteTrueStatus = STATUS_IO_TIMEOUT;
	pthread_mutex_unlock(&g_mock.hwLock);

	SendMalformedInterrupt();
	WdfWorkItemFlush(g_mock.ctx.EmergResetWorkItem);
	CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 1);
	CHECK(IsRetryTimerArmed() == 1);

	/* Mouse switch fails during AmtPtpGetWellspringMode after cancelling recovery */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextReadStatus = STATUS_IO_TIMEOUT;
	pthread_mutex_unlock(&g_mock.hwLock);

	CHECK(SendSetReportMode(PTP_COLLECTION_MOUSE) == STATUS_IO_TIMEOUT);
	CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 1);
	CHECK(IsRetryTimerArmed() == 1);

	/* Also verify failed AmtPtpSetWellspringMode(FALSE) when hardware reports ON
	 * while IsWellspringModeOn == FALSE restores bounded recovery. */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextReadStatus = STATUS_SUCCESS;
	g_mock.hwWellspringOn = TRUE;
	g_mock.nextWriteFalseStatus = STATUS_IO_TIMEOUT;
	pthread_mutex_unlock(&g_mock.hwLock);

	CHECK(SendSetReportMode(PTP_COLLECTION_MOUSE) == STATUS_IO_TIMEOUT);
	CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 1);
	CHECK(IsRetryTimerArmed() == 1);

	/* Once USB responds, the restored retry timer recovers Wellspring mode */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextWriteFalseStatus = STATUS_SUCCESS;
	g_mock.nextWriteTrueStatus = STATUS_SUCCESS;
	pthread_mutex_unlock(&g_mock.hwLock);

	FireRetryTimerIfArmed();
	CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);
	CHECK(g_mock.hwWellspringOn == TRUE);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 0);
	CHECK(IsRetryTimerArmed() == 0);
	FixtureDestroy();

	/* Part B: Bounded retries remain strictly bounded across failed Mouse queries
	 * and exhausted retries are NOT re-armed by subsequent failed Mouse queries. */
	FixtureInit();
	CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_WINDOWS)));

	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextWriteTrueStatus = STATUS_IO_TIMEOUT;
	pthread_mutex_unlock(&g_mock.hwLock);

	SendMalformedInterrupt();
	WdfWorkItemFlush(g_mock.ctx.EmergResetWorkItem);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 1);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
	CHECK(IsRetryTimerArmed() == 1);

	/* Fail Mouse query mid-backoff; retry count must stay 1 (not reset to 0) */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextReadStatus = STATUS_IO_TIMEOUT;
	pthread_mutex_unlock(&g_mock.hwLock);
	CHECK(SendSetReportMode(PTP_COLLECTION_MOUSE) == STATUS_IO_TIMEOUT);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 1);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
	CHECK(IsRetryTimerArmed() == 1);

	/* Exhaust remaining retries (2, 3, then 4 > MAX stops retries) */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextReadStatus = STATUS_SUCCESS;
	pthread_mutex_unlock(&g_mock.hwLock);

	for (LONG attempt = 2; attempt <= AMT_PTP_EMERG_RESET_MAX_RETRIES; attempt++) {
		FireRetryTimerIfArmed();
		CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == attempt);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
		CHECK(IsRetryTimerArmed() == 1);
	}
	FireRetryTimerIfArmed();
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == AMT_PTP_EMERG_RESET_MAX_RETRIES + 1);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	CHECK(IsRetryTimerArmed() == 0);

	/* A subsequent failed Mouse query must NOT re-arm exhausted retries */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextReadStatus = STATUS_IO_TIMEOUT;
	pthread_mutex_unlock(&g_mock.hwLock);
	CHECK(SendSetReportMode(PTP_COLLECTION_MOUSE) == STATUS_IO_TIMEOUT);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == AMT_PTP_EMERG_RESET_MAX_RETRIES + 1);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	CHECK(IsRetryTimerArmed() == 0);

	FixtureDestroy();
	printf("PASS: TestFailedMouseQueryWithArmedRetryRestoresBoundedRecovery\n");
}

typedef struct _SET_MODE_THREAD_ARGS {
	UCHAR    Mode;
	NTSTATUS Status;
} SET_MODE_THREAD_ARGS;

static void *SetModeThreadProc(void *Arg)
{
	SET_MODE_THREAD_ARGS *args = (SET_MODE_THREAD_ARGS *)Arg;
	args->Status = SendSetReportMode(args->Mode);
	return NULL;
}

/* TEST 10 (PR #70 follow-up): Concurrent parallel REPORTID_REPORTMODE Mouse
 * requests in Windows mode with retry #1 armed are serialized across snapshot,
 * cancellation/flush, hardware query/write, and rollback under ModeTransitionLock.
 * When both fail with STATUS_IO_TIMEOUT, request B must NOT snapshot request A's
 * provisional PTP_COLLECTION_MOUSE value; the final state stays WindowsRequested=1,
 * MouseRequested=0, pending=1, retryCount=1, timer=1, and recovers once USB responds. */
static void TestConcurrentFailedMouseSwitchesPreserveWindowsRecovery(void)
{
	pthread_t threadA;
	pthread_t threadB;
	SET_MODE_THREAD_ARGS argsA = { PTP_COLLECTION_MOUSE, STATUS_SUCCESS };
	SET_MODE_THREAD_ARGS argsB = { PTP_COLLECTION_MOUSE, STATUS_SUCCESS };

	FixtureInit();
	CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_WINDOWS)));
	CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);

	/* Fail an emergency reset so Wellspring is OFF and retry #1 is armed */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextWriteTrueStatus = STATUS_IO_TIMEOUT;
	pthread_mutex_unlock(&g_mock.hwLock);

	SendMalformedInterrupt();
	WdfWorkItemFlush(g_mock.ctx.EmergResetWorkItem);
	CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 1);
	CHECK(IsRetryTimerArmed() == 1);

	/* Pause Mouse request A inside AmtPtpGetWellspringMode (holding ModeTransitionLock
	 * and WellspringModeLock) and fail both mode queries with STATUS_IO_TIMEOUT. */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextReadStatus = STATUS_IO_TIMEOUT;
	g_mock.pauseInRead = 1;
	g_mock.pausedInRead = 0;
	g_mock.releaseInRead = 0;
	pthread_mutex_unlock(&g_mock.hwLock);

	CHECK(pthread_create(&threadA, NULL, SetModeThreadProc, &argsA) == 0);

	/* Wait until request A has acquired both locks and entered AmtPtpGetWellspringMode */
	pthread_mutex_lock(&g_mock.hwLock);
	while (!g_mock.pausedInRead) {
		pthread_cond_wait(&g_mock.hwCond, &g_mock.hwLock);
	}
	pthread_mutex_unlock(&g_mock.hwLock);

	/* Launch concurrent Mouse request B and wait until it blocks on ModeTransitionLock
	 * before snapshotting previousCollection or cancelling recovery. */
	CHECK(pthread_create(&threadB, NULL, SetModeThreadProc, &argsB) == 0);

	MOCK_WAITLOCK *modeLock = g_mock.ctx.ModeTransitionLock;
	pthread_mutex_lock(&modeLock->StateLock);
	while (modeLock->Waiting == 0) {
		pthread_cond_wait(&modeLock->StateCond, &modeLock->StateLock);
	}
	pthread_mutex_unlock(&modeLock->StateLock);

	/* Release request A so both A and B fail with STATUS_IO_TIMEOUT */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.releaseInRead = 1;
	pthread_cond_broadcast(&g_mock.hwCond);
	pthread_mutex_unlock(&g_mock.hwLock);

	pthread_join(threadA, NULL);
	pthread_join(threadB, NULL);

	CHECK(argsA.Status == STATUS_IO_TIMEOUT);
	CHECK(argsB.Status == STATUS_IO_TIMEOUT);
	CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 1);
	CHECK(IsRetryTimerArmed() == 1);

	/* Once USB responds, the preserved retry timer recovers Wellspring mode */
	pthread_mutex_lock(&g_mock.hwLock);
	g_mock.nextReadStatus = STATUS_SUCCESS;
	g_mock.nextWriteTrueStatus = STATUS_SUCCESS;
	pthread_mutex_unlock(&g_mock.hwLock);

	FireRetryTimerIfArmed();
	CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);
	CHECK(g_mock.hwWellspringOn == TRUE);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 0);
	CHECK(IsRetryTimerArmed() == 0);

	FixtureDestroy();
	printf("PASS: TestConcurrentFailedMouseSwitchesPreserveWindowsRecovery\n");
}

static void FireRetryTimerBeforeWellspringLockAcquireHook(void)
{
	MOCK_TIMER *tm = g_mock.ctx.EmergResetRetryTimer;
	int shouldFire = 0;

	pthread_mutex_lock(&tm->Lock);
	if (tm->Armed) {
		tm->Armed = 0;
		tm->Running = 1;
		shouldFire = 1;
	}
	pthread_mutex_unlock(&tm->Lock);

	CHECK(shouldFire == 1);
	/* Timer observes provisional PTP_COLLECTION_MOUSE under WellspringModeLock,
	 * consumes pending=0, and preserves EmergResetRetryCount == 1. */
	tm->Callback(tm);

	pthread_mutex_lock(&tm->Lock);
	tm->Running = 0;
	pthread_cond_broadcast(&tm->Cond);
	pthread_mutex_unlock(&tm->Lock);

	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 1);
	CHECK(IsRetryTimerArmed() == 0);
}

/* TEST 11 (PR #77 review): Retry timer overlapping a failed Mouse switch in
 * both orderings (timer finishing after rollback vs. timer finishing before
 * rollback) preserves live recovery and retry budget, and a successful Mouse
 * switch while the retry timer is blocked on WellspringModeLock cancels cleanly
 * without deadlock. */
static void TestRetryTimerOverlappingMouseSwitchBothOrderings(void)
{
	/* Ordering A: Timer fires while Mouse request A holds WellspringModeLock
	 * (paused in AmtPtpGetWellspringMode with STATUS_IO_TIMEOUT); A rolls back
	 * first, then the timer acquires WellspringModeLock and observes the newer
	 * EmergResetGeneration without clearing the restored state. */
	{
		pthread_t threadA;
		pthread_t timerThread;
		SET_MODE_THREAD_ARGS argsA = { PTP_COLLECTION_MOUSE, STATUS_SUCCESS };
		int timerFired = 0;

		FixtureInit();
		CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_WINDOWS)));
		CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);

		pthread_mutex_lock(&g_mock.hwLock);
		g_mock.nextWriteTrueStatus = STATUS_IO_TIMEOUT;
		pthread_mutex_unlock(&g_mock.hwLock);

		SendMalformedInterrupt();
		WdfWorkItemFlush(g_mock.ctx.EmergResetWorkItem);
		CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 1);
		CHECK(IsRetryTimerArmed() == 1);

		int enqueuesBefore = GetWorkItemEnqueueCount();

		pthread_mutex_lock(&g_mock.hwLock);
		g_mock.nextReadStatus = STATUS_IO_TIMEOUT;
		g_mock.pauseInRead = 1;
		g_mock.pausedInRead = 0;
		g_mock.releaseInRead = 0;
		pthread_mutex_unlock(&g_mock.hwLock);

		CHECK(pthread_create(&threadA, NULL, SetModeThreadProc, &argsA) == 0);

		pthread_mutex_lock(&g_mock.hwLock);
		while (!g_mock.pausedInRead) {
			pthread_cond_wait(&g_mock.hwCond, &g_mock.hwLock);
		}
		pthread_mutex_unlock(&g_mock.hwLock);

		/* Fire the armed timer while Mouse request A is paused in mode query */
		CHECK(pthread_create(&timerThread, NULL, FireRetryTimerAsyncProc, &timerFired) == 0);

		/* Wait until the timer thread has captured the pre-rollback generation
		 * and blocked on WellspringModeLock. */
		MOCK_WAITLOCK *wsLock = g_mock.ctx.WellspringModeLock;
		pthread_mutex_lock(&wsLock->StateLock);
		while (wsLock->Waiting == 0) {
			pthread_cond_wait(&wsLock->StateCond, &wsLock->StateLock);
		}
		pthread_mutex_unlock(&wsLock->StateLock);

		/* Release A so its failed query rolls back to Windows, then timer resumes */
		pthread_mutex_lock(&g_mock.hwLock);
		g_mock.releaseInRead = 1;
		pthread_cond_broadcast(&g_mock.hwCond);
		pthread_mutex_unlock(&g_mock.hwLock);

		pthread_join(threadA, NULL);
		pthread_join(timerThread, NULL);
		WdfWorkItemFlush(g_mock.ctx.EmergResetWorkItem);

		CHECK(timerFired == 1);
		CHECK(argsA.Status == STATUS_IO_TIMEOUT);
		CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 1);
		CHECK(IsRetryTimerArmed() == 1);
		CHECK(GetWorkItemEnqueueCount() == enqueuesBefore);

		/* Restoring USB success and firing the re-armed timer restores hardware */
		pthread_mutex_lock(&g_mock.hwLock);
		g_mock.nextReadStatus = STATUS_SUCCESS;
		g_mock.nextWriteTrueStatus = STATUS_SUCCESS;
		pthread_mutex_unlock(&g_mock.hwLock);

		FireRetryTimerIfArmed();
		CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);
		CHECK(g_mock.hwWellspringOn == TRUE);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 0);
		CHECK(IsRetryTimerArmed() == 0);

		FixtureDestroy();
	}

	/* Ordering B: Timer fires and completes after Mouse request A publishes
	 * provisional PTP_COLLECTION_MOUSE but before A acquires WellspringModeLock
	 * and rolls back. Timer consumes pending=0 without resetting retry budget,
	 * and rollback re-arms recovery with retry count preserved. */
	{
		FixtureInit();
		CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_WINDOWS)));
		CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);

		pthread_mutex_lock(&g_mock.hwLock);
		g_mock.nextWriteTrueStatus = STATUS_IO_TIMEOUT;
		pthread_mutex_unlock(&g_mock.hwLock);

		SendMalformedInterrupt();
		WdfWorkItemFlush(g_mock.ctx.EmergResetWorkItem);
		CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 1);
		CHECK(IsRetryTimerArmed() == 1);

		pthread_mutex_lock(&g_mock.hwLock);
		g_mock.nextReadStatus = STATUS_IO_TIMEOUT;
		g_mock.preWellspringLockHook = FireRetryTimerBeforeWellspringLockAcquireHook;
		g_mock.preWellspringLockHookFired = 0;
		pthread_mutex_unlock(&g_mock.hwLock);

		CHECK(SendSetReportMode(PTP_COLLECTION_MOUSE) == STATUS_IO_TIMEOUT);
		CHECK(g_mock.preWellspringLockHookFired == 1);
		CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 1);
		CHECK(IsRetryTimerArmed() == 1);

		/* Restoring USB success and firing the re-armed timer restores hardware */
		pthread_mutex_lock(&g_mock.hwLock);
		g_mock.nextReadStatus = STATUS_SUCCESS;
		g_mock.nextWriteTrueStatus = STATUS_SUCCESS;
		pthread_mutex_unlock(&g_mock.hwLock);

		FireRetryTimerIfArmed();
		CHECK(g_mock.ctx.IsWellspringModeOn == TRUE);
		CHECK(g_mock.hwWellspringOn == TRUE);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_WINDOWS);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 0);
		CHECK(IsRetryTimerArmed() == 0);

		FixtureDestroy();
	}

	/* Ordering C: Successful Mouse switch while retry timer is blocked on
	 * WellspringModeLock drains the timer via WdfTimerStop(..., TRUE) after
	 * releasing WellspringModeLock without deadlock and leaves Mouse active. */
	{
		pthread_t threadA;
		pthread_t timerThread;
		SET_MODE_THREAD_ARGS argsA = { PTP_COLLECTION_MOUSE, STATUS_UNSUCCESSFUL };
		int timerFired = 0;

		FixtureInit();
		CHECK(NT_SUCCESS(SendSetReportMode(PTP_COLLECTION_WINDOWS)));

		pthread_mutex_lock(&g_mock.hwLock);
		g_mock.nextWriteTrueStatus = STATUS_IO_TIMEOUT;
		pthread_mutex_unlock(&g_mock.hwLock);

		SendMalformedInterrupt();
		WdfWorkItemFlush(g_mock.ctx.EmergResetWorkItem);
		CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 1);
		CHECK(IsRetryTimerArmed() == 1);

		pthread_mutex_lock(&g_mock.hwLock);
		g_mock.nextReadStatus = STATUS_SUCCESS;
		g_mock.nextWriteTrueStatus = STATUS_SUCCESS;
		g_mock.modeWriteTrueCalls = 0;
		g_mock.pauseInRead = 1;
		g_mock.pausedInRead = 0;
		g_mock.releaseInRead = 0;
		pthread_mutex_unlock(&g_mock.hwLock);

		CHECK(pthread_create(&threadA, NULL, SetModeThreadProc, &argsA) == 0);

		pthread_mutex_lock(&g_mock.hwLock);
		while (!g_mock.pausedInRead) {
			pthread_cond_wait(&g_mock.hwCond, &g_mock.hwLock);
		}
		pthread_mutex_unlock(&g_mock.hwLock);

		CHECK(pthread_create(&timerThread, NULL, FireRetryTimerAsyncProc, &timerFired) == 0);

		MOCK_WAITLOCK *wsLock = g_mock.ctx.WellspringModeLock;
		pthread_mutex_lock(&wsLock->StateLock);
		while (wsLock->Waiting == 0) {
			pthread_cond_wait(&wsLock->StateCond, &wsLock->StateLock);
		}
		pthread_mutex_unlock(&wsLock->StateLock);

		pthread_mutex_lock(&g_mock.hwLock);
		g_mock.releaseInRead = 1;
		pthread_cond_broadcast(&g_mock.hwCond);
		pthread_mutex_unlock(&g_mock.hwLock);

		pthread_join(threadA, NULL);
		pthread_join(timerThread, NULL);
		WdfWorkItemFlush(g_mock.ctx.EmergResetWorkItem);

		CHECK(timerFired == 1);
		CHECK(NT_SUCCESS(argsA.Status));
		CHECK(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_MOUSE);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
		CHECK(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 0);
		CHECK(IsRetryTimerArmed() == 0);
		CHECK(g_mock.ctx.IsWellspringModeOn == FALSE);
		CHECK(g_mock.hwWellspringOn == FALSE);
		CHECK(g_mock.modeWriteTrueCalls == 0);

		FixtureDestroy();
	}

	printf("PASS: TestRetryTimerOverlappingMouseSwitchBothOrderings\n");
}

int main(void)
{
	TestMouseModeSwitchCancelsPendingEmergReset();
	TestInterruptAfterFlushAndWorkerPausedBeforeReEnable();
	TestInterruptAfterFlushWhileWellspringStillTrueIsGated();
	TestWorkerPausedInWriteTrueSerializedWithMouseSwitch();
	TestFailedMouseSwitchRestoresRequestedCollection();
	TestWindowsModeSwitchClearsStaleRecoveryOnSuccess();
	TestFailedWindowsSwitchHandlesBothOriginModes();
	TestNormalEmergResetInWindowsModeUnchanged();
	TestFailedMouseQueryWithArmedRetryRestoresBoundedRecovery();
	TestConcurrentFailedMouseSwitchesPreserveWindowsRecovery();
	TestRetryTimerOverlappingMouseSwitchBothOrderings();

	printf("PASSED: %d checks across real-driver USB emergency-reset and mode-switch concurrency tests.\n", g_Checks);
	return 0;
}
