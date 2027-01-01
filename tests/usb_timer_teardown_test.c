/*
 * Host-side deterministic concurrency & teardown tests for AmtPtpDeviceUsbUm
 * ThreeFingerDragTimer stop gate and synchronous drain.
 *
 * Compiles the real AmtPtpDeviceUsbUm/Device.c, AmtPtpDeviceUsbUm/Hid.c,
 * AmtPtpDeviceUsbUm/InputInterrupt.c, and common/ThreeFingerDrag.h against
 * deterministic WDF/USB shims.
 */

#define _POSIX_C_SOURCE 200809L

#include <assert.h>
#include <pthread.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

/* ---- Minimal Windows / WDF types and SAL annotations ---- */
#define EXTERN_C_START
#define EXTERN_C_END
#define _In_
#define _In_opt_
#define _Out_
#define _Out_opt_
#define _Inout_
#define _IRQL_requires_(x)
#define PASSIVE_LEVEL 0
#define PAGED_CODE() ((void)0)
#define UNREFERENCED_PARAMETER(x) ((void)(x))
#define CONST const
#define C_ASSERT(e) typedef char __C_ASSERT__[(e) ? 1 : -1]
#define RTL_FIELD_SIZE(type, field) (sizeof(((type *)0)->field))
#define ARRAYSIZE(a) (sizeof(a) / sizeof((a)[0]))
#define min(a, b) (((a) < (b)) ? (a) : (b))
#define __declspec(x)

typedef int BOOL;
typedef unsigned char BOOLEAN;
typedef unsigned char BYTE;
typedef unsigned char UCHAR, *PUCHAR;
typedef char CHAR, *PCHAR;
typedef unsigned short USHORT;
typedef short SHORT;
typedef unsigned int UINT;
typedef int INT;
typedef uint8_t UINT8;
typedef uint16_t UINT16;
typedef uint32_t UINT32;
typedef int32_t LONG;
typedef uint32_t ULONG, *PULONG;
typedef int64_t LONGLONG;
typedef uint64_t ULONGLONG;
typedef void VOID, *PVOID;
typedef BYTE *PBYTE;
typedef wchar_t WCHAR, *PWCHAR;
typedef const WCHAR *PCWSTR;
typedef LONG NTSTATUS;
typedef PVOID HANDLE;

#define TRUE 1
#define FALSE 0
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
#define STATUS_BUFFER_TOO_SMALL       ((NTSTATUS)0xC0000023L)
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
	pthread_rwlock_t rwlock;
	int initialized;
} SRWLOCK, *PSRWLOCK;

static void InitializeSRWLock(PSRWLOCK lock)
{
	assert(pthread_rwlock_init(&lock->rwlock, NULL) == 0);
	lock->initialized = 1;
}
static void AcquireSRWLockExclusive(PSRWLOCK lock)
{
	assert(lock->initialized);
	assert(pthread_rwlock_wrlock(&lock->rwlock) == 0);
}
static void ReleaseSRWLockExclusive(PSRWLOCK lock)
{
	assert(lock->initialized);
	assert(pthread_rwlock_unlock(&lock->rwlock) == 0);
}
static void AcquireSRWLockShared(PSRWLOCK lock)
{
	assert(lock->initialized);
	assert(pthread_rwlock_rdlock(&lock->rwlock) == 0);
}
static void ReleaseSRWLockShared(PSRWLOCK lock)
{
	assert(lock->initialized);
	assert(pthread_rwlock_unlock(&lock->rwlock) == 0);
}

static void RtlZeroMemory(PVOID dst, size_t len) { memset(dst, 0, len); }
static void RtlCopyMemory(PVOID dst, const void *src, size_t len) { memcpy(dst, src, len); }
static void RtlInitUnicodeString(PUNICODE_STRING dst, PCWSTR src)
{
	dst->Length = 0;
	dst->MaximumLength = 0;
	dst->Buffer = src;
}

static LONG InterlockedExchange(volatile LONG *target, LONG value)
{
	return __atomic_exchange_n(target, value, __ATOMIC_SEQ_CST);
}

static LONG InterlockedCompareExchange(volatile LONG *dest, LONG exchange, LONG comparand)
{
	LONG expected = comparand;
	__atomic_compare_exchange_n(dest, &expected, exchange, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
	return expected;
}

static LONG InterlockedIncrement(volatile LONG *addend)
{
	return __atomic_add_fetch(addend, 1, __ATOMIC_SEQ_CST);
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
typedef PVOID WDFWAITLOCK;
typedef PVOID WDFTIMER;
typedef PVOID WDFWORKITEM;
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
#define WDF_REL_TIMEOUT_IN_MS(ms) ((LONGLONG)(ms) * -10000LL)
#define WDF_REL_TIMEOUT_IN_SEC(s) ((LONGLONG)(s) * -10000000LL)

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
typedef VOID (*PFN_WDF_USB_READER_COMPLETION_ROUTINE)(WDFUSBPIPE, WDFMEMORY, size_t, WDFCONTEXT);
typedef BOOLEAN (*PFN_WDF_USB_READERS_FAILED)(WDFUSBPIPE, NTSTATUS, USBD_STATUS);

typedef struct _WDF_USB_CONTINUOUS_READER_CONFIG {
	PFN_WDF_USB_READER_COMPLETION_ROUTINE EvtUsbTargetPipeReadComplete;
	WDFCONTEXT EvtUsbTargetPipeReadCompleteContext;
	size_t TransferLength;
	PFN_WDF_USB_READERS_FAILED EvtUsbTargetPipeReadersFailed;
} WDF_USB_CONTINUOUS_READER_CONFIG, *PWDF_USB_CONTINUOUS_READER_CONFIG;

#define WDF_USB_CONTINUOUS_READER_CONFIG_INIT(cfg, cb, ctx, len) do { \
	memset((cfg), 0, sizeof(*(cfg))); \
	(cfg)->EvtUsbTargetPipeReadComplete = (cb); \
	(cfg)->EvtUsbTargetPipeReadCompleteContext = (ctx); \
	(cfg)->TransferLength = (len); \
} while (0)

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

typedef struct _HID_XFER_PACKET {
	PUCHAR reportBuffer;
	ULONG reportBufferLen;
	UCHAR reportId;
} HID_XFER_PACKET;

typedef UCHAR HID_REPORT_DESCRIPTOR, *PHID_REPORT_DESCRIPTOR;

typedef struct _HID_DEVICE_ATTRIBUTES {
	ULONG Size;
	USHORT VendorID;
	USHORT ProductID;
	USHORT VersionNumber;
} HID_DEVICE_ATTRIBUTES, *PHID_DEVICE_ATTRIBUTES;

#define WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(type, name) \
	static type *name(WDFOBJECT obj);

#include "../AmtPtpDeviceUsbUm/include/AppleDefinition.h"
#include "../AmtPtpDeviceUsbUm/include/Hid.h"
#include "../AmtPtpDeviceUsbUm/include/Device.h"

/* Stubs for ControlPanel / Queue functions called by Device.c */
static NTSTATUS AmtPtpControlPanelPipeStart(PDEVICE_CONTEXT ctx) { UNREFERENCED_PARAMETER(ctx); return STATUS_SUCCESS; }
static VOID AmtPtpControlPanelPipeStop(PDEVICE_CONTEXT ctx) { UNREFERENCED_PARAMETER(ctx); }
static NTSTATUS AmtPtpDeviceQueueInitialize(WDFDEVICE dev) { UNREFERENCED_PARAMETER(dev); return STATUS_SUCCESS; }

/* ---- Test harness mock state ---- */
static LONG g_checks = 0;
static int g_failures = 0;

#define CHECK(cond) do { \
	__atomic_add_fetch(&g_checks, 1, __ATOMIC_RELAXED); \
	if (!(cond)) { \
		fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
		__atomic_add_fetch(&g_failures, 1, __ATOMIC_SEQ_CST); \
	} \
} while (0)

typedef struct _MOCK_MEM {
	void *buf;
	size_t len;
} MOCK_MEM;

typedef struct _MOCK_REQUEST {
	MOCK_MEM inMem;
	MOCK_MEM outMem;
	UCHAR outBuf[256];
	size_t info;
	NTSTATUS status;
	BOOLEAN isDynamic;
} MOCK_REQUEST;

typedef struct _MOCK_WAITLOCK {
	pthread_mutex_t mutex;
} MOCK_WAITLOCK;

static _Thread_local int g_tfdLockDepth = 0;

typedef struct _MOCK_TIMER {
	pthread_mutex_t lock;
	pthread_cond_t cond;
	EVT_WDF_TIMER *cb;
	WDFOBJECT parent;
	BOOLEAN armed;
	LONG activeCallbacks;
	LONG activeStops;
	LONG waitersBlocked;
	LONG startCalls;
	LONG stopCalls;
	LONG stopWaitFalseCalls;
	LONG stopWaitTrueCalls;
	LONG overlappingStopCalls;
	LONG startDuringStopCalls;
} MOCK_TIMER;

typedef struct _MOCK_PAUSE_GATE {
	pthread_mutex_t mutex;
	pthread_cond_t cond;
	BOOLEAN armed;
	BOOLEAN paused;
	BOOLEAN resume;
	BOOLEAN hasTargetThread;
	pthread_t targetThread;
} MOCK_PAUSE_GATE;

typedef struct _MOCK_STATE {
	DEVICE_CONTEXT ctx;
	pthread_mutex_t stateLock;
	BOOLEAN stateLockInitialized;
	MOCK_WAITLOCK *waitLocks[16];
	int waitLockCount;
	MOCK_TIMER *timers[8];
	int timerCount;
	BOOLEAN hardwareWellspringOn;
	BOOLEAN ioTargetStarted;
	NTSTATUS ioTargetStartStatus;
	ULONGLONG monotonicMs;
	LONG queuedInputReads;
	LONG queueRetrieveCalls;
	LONG completedButtonUpCalls;
	LONG completedReportCalls;
	LONG requeuedReadCalls;
	MOCK_PAUSE_GATE tfdCallbackTimePause;
	MOCK_PAUSE_GATE syncStopPause;
	MOCK_PAUSE_GATE ioTargetStartPause;
	MOCK_TIMER *pauseSyncStopTimer;
} MOCK_STATE;

static MOCK_STATE g_mock;
static int g_dummyInputQueue = 1;

static void PauseGateInit(MOCK_PAUSE_GATE *gate)
{
	assert(pthread_mutex_init(&gate->mutex, NULL) == 0);
	assert(pthread_cond_init(&gate->cond, NULL) == 0);
	gate->armed = FALSE;
	gate->paused = FALSE;
	gate->resume = FALSE;
	gate->hasTargetThread = FALSE;
}

static void PauseGateDestroy(MOCK_PAUSE_GATE *gate)
{
	pthread_cond_destroy(&gate->cond);
	pthread_mutex_destroy(&gate->mutex);
}

static void PauseGateArmAny(MOCK_PAUSE_GATE *gate)
{
	pthread_mutex_lock(&gate->mutex);
	gate->armed = TRUE;
	gate->paused = FALSE;
	gate->resume = FALSE;
	gate->hasTargetThread = FALSE;
	pthread_mutex_unlock(&gate->mutex);
}

static void PauseGateArmThread(MOCK_PAUSE_GATE *gate, pthread_t targetThread)
{
	pthread_mutex_lock(&gate->mutex);
	gate->armed = TRUE;
	gate->paused = FALSE;
	gate->resume = FALSE;
	gate->hasTargetThread = TRUE;
	gate->targetThread = targetThread;
	pthread_mutex_unlock(&gate->mutex);
}

static void PauseGateHitIfArmed(MOCK_PAUSE_GATE *gate)
{
	pthread_mutex_lock(&gate->mutex);
	if (gate->armed && (!gate->hasTargetThread || pthread_equal(pthread_self(), gate->targetThread))) {
		gate->armed = FALSE;
		gate->paused = TRUE;
		pthread_cond_broadcast(&gate->cond);
		while (!gate->resume) {
			pthread_cond_wait(&gate->cond, &gate->mutex);
		}
		gate->paused = FALSE;
	}
	pthread_mutex_unlock(&gate->mutex);
}

static void PauseGateWaitUntilPaused(MOCK_PAUSE_GATE *gate)
{
	pthread_mutex_lock(&gate->mutex);
	while (!gate->paused) {
		pthread_cond_wait(&gate->cond, &gate->mutex);
	}
	pthread_mutex_unlock(&gate->mutex);
}

static void PauseGateResume(MOCK_PAUSE_GATE *gate)
{
	pthread_mutex_lock(&gate->mutex);
	gate->resume = TRUE;
	pthread_cond_broadcast(&gate->cond);
	pthread_mutex_unlock(&gate->mutex);
}

static BOOL QueryPerformanceFrequency(PLARGE_INTEGER freq)
{
	freq->QuadPart = 1000;
	return TRUE;
}

static BOOL QueryPerformanceCounter(PLARGE_INTEGER counter)
{
	PauseGateHitIfArmed(&g_mock.tfdCallbackTimePause);
	counter->QuadPart = (LONGLONG)__atomic_load_n(&g_mock.monotonicMs, __ATOMIC_SEQ_CST);
	return TRUE;
}

static ULONGLONG GetTickCount64(void)
{
	return __atomic_load_n(&g_mock.monotonicMs, __ATOMIC_SEQ_CST);
}

static DEVICE_CONTEXT *DeviceGetContext(WDFOBJECT obj)
{
	UNREFERENCED_PARAMETER(obj);
	return &g_mock.ctx;
}

static WDFOBJECT WdfObjectContextGetObject(PVOID ctx)
{
	return (WDFOBJECT)ctx;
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
	MOCK_WAITLOCK *lock = (MOCK_WAITLOCK *)calloc(1, sizeof(MOCK_WAITLOCK));
	assert(lock != NULL);
	assert(pthread_mutex_init(&lock->mutex, NULL) == 0);
	assert(g_mock.waitLockCount < (int)ARRAYSIZE(g_mock.waitLocks));
	g_mock.waitLocks[g_mock.waitLockCount++] = lock;
	*l = (WDFWAITLOCK)lock;
	return STATUS_SUCCESS;
}

static NTSTATUS WdfWaitLockAcquire(WDFWAITLOCK l, LONGLONG *timeout)
{
	UNREFERENCED_PARAMETER(timeout);
	MOCK_WAITLOCK *lock = (MOCK_WAITLOCK *)l;
	assert(lock != NULL);
	assert(pthread_mutex_lock(&lock->mutex) == 0);
	if (l == g_mock.ctx.ThreeFingerDragLock) {
		g_tfdLockDepth++;
	}
	return STATUS_SUCCESS;
}

static void WdfWaitLockRelease(WDFWAITLOCK l)
{
	MOCK_WAITLOCK *lock = (MOCK_WAITLOCK *)l;
	assert(lock != NULL);
	if (l == g_mock.ctx.ThreeFingerDragLock) {
		g_tfdLockDepth--;
	}
	assert(pthread_mutex_unlock(&lock->mutex) == 0);
}

static BOOLEAN IsWaitLockHeldByCurrentThread(WDFWAITLOCK l)
{
	if (l == NULL || l != g_mock.ctx.ThreeFingerDragLock) {
		return FALSE;
	}
	return (g_tfdLockDepth > 0) ? TRUE : FALSE;
}

static NTSTATUS WdfWorkItemCreate(WDF_WORKITEM_CONFIG *c, PWDF_OBJECT_ATTRIBUTES a, WDFWORKITEM *w)
{
	UNREFERENCED_PARAMETER(c);
	UNREFERENCED_PARAMETER(a);
	*w = (WDFWORKITEM)0x1001;
	return STATUS_SUCCESS;
}
static WDFOBJECT WdfWorkItemGetParentObject(WDFWORKITEM w)
{
	UNREFERENCED_PARAMETER(w);
	return (WDFOBJECT)&g_mock.ctx;
}
static void WdfWorkItemEnqueue(WDFWORKITEM w) { UNREFERENCED_PARAMETER(w); }
static void WdfWorkItemFlush(WDFWORKITEM w) { UNREFERENCED_PARAMETER(w); }

static NTSTATUS WdfTimerCreate(WDF_TIMER_CONFIG *c, PWDF_OBJECT_ATTRIBUTES a, WDFTIMER *t)
{
	MOCK_TIMER *timer = (MOCK_TIMER *)calloc(1, sizeof(MOCK_TIMER));
	assert(timer != NULL);
	assert(pthread_mutex_init(&timer->lock, NULL) == 0);
	assert(pthread_cond_init(&timer->cond, NULL) == 0);
	timer->cb = c->EvtTimerFunc;
	timer->parent = (a != NULL) ? a->ParentObject : (WDFOBJECT)&g_mock.ctx;
	assert(g_mock.timerCount < (int)ARRAYSIZE(g_mock.timers));
	g_mock.timers[g_mock.timerCount++] = timer;
	*t = (WDFTIMER)timer;
	return STATUS_SUCCESS;
}

static WDFOBJECT WdfTimerGetParentObject(WDFTIMER t)
{
	MOCK_TIMER *timer = (MOCK_TIMER *)t;
	return timer->parent;
}

static BOOLEAN WdfTimerStart(WDFTIMER t, LONGLONG dueTime)
{
	UNREFERENCED_PARAMETER(dueTime);
	MOCK_TIMER *timer = (MOCK_TIMER *)t;
	BOOLEAN wasArmed;
	pthread_mutex_lock(&timer->lock);
	wasArmed = timer->armed;
	timer->armed = TRUE;
	timer->startCalls++;
	if (timer->activeStops > 0) {
		timer->startDuringStopCalls++;
	}
	pthread_mutex_unlock(&timer->lock);
	return wasArmed;
}

static BOOLEAN WdfTimerStop(WDFTIMER t, BOOLEAN wait)
{
	MOCK_TIMER *timer = (MOCK_TIMER *)t;
	BOOLEAN wasArmed;

	if (wait) {
		/* Blocking WdfTimerStop(..., TRUE) must NEVER run while holding ThreeFingerDragLock! */
		CHECK(!IsWaitLockHeldByCurrentThread(g_mock.ctx.ThreeFingerDragLock));
	}

	pthread_mutex_lock(&timer->lock);
	wasArmed = timer->armed;
	timer->armed = FALSE;
	timer->stopCalls++;
	if (wait) {
		timer->stopWaitTrueCalls++;
	} else {
		timer->stopWaitFalseCalls++;
	}
	if (timer->activeStops > 0) {
		timer->overlappingStopCalls++;
	}
	timer->activeStops++;

	if (wait) {
		if (__atomic_load_n(&g_mock.pauseSyncStopTimer, __ATOMIC_ACQUIRE) == timer) {
			pthread_mutex_unlock(&timer->lock);
			PauseGateHitIfArmed(&g_mock.syncStopPause);
			pthread_mutex_lock(&timer->lock);
		}
		timer->waitersBlocked++;
		pthread_cond_broadcast(&timer->cond);
		while (timer->activeCallbacks > 0) {
			pthread_cond_wait(&timer->cond, &timer->lock);
		}
		timer->waitersBlocked--;
	}

	timer->activeStops--;
	pthread_cond_broadcast(&timer->cond);
	pthread_mutex_unlock(&timer->lock);
	return wasArmed;
}

static void WaitUntilTimerWaiterBlocked(WDFTIMER t)
{
	MOCK_TIMER *timer = (MOCK_TIMER *)t;
	pthread_mutex_lock(&timer->lock);
	while (timer->waitersBlocked == 0) {
		pthread_cond_wait(&timer->cond, &timer->lock);
	}
	pthread_mutex_unlock(&timer->lock);
}

static void ReadTimerCounters(
	WDFTIMER t,
	LONG *startCalls,
	LONG *stopCalls,
	LONG *stopWaitFalseCalls,
	LONG *stopWaitTrueCalls,
	LONG *activeStops,
	LONG *overlappingStops,
	LONG *startsDuringStop,
	BOOLEAN *armed)
{
	MOCK_TIMER *timer = (MOCK_TIMER *)t;
	pthread_mutex_lock(&timer->lock);
	if (startCalls) *startCalls = timer->startCalls;
	if (stopCalls) *stopCalls = timer->stopCalls;
	if (stopWaitFalseCalls) *stopWaitFalseCalls = timer->stopWaitFalseCalls;
	if (stopWaitTrueCalls) *stopWaitTrueCalls = timer->stopWaitTrueCalls;
	if (activeStops) *activeStops = timer->activeStops;
	if (overlappingStops) *overlappingStops = timer->overlappingStopCalls;
	if (startsDuringStop) *startsDuringStop = timer->startDuringStopCalls;
	if (armed) *armed = timer->armed;
	pthread_mutex_unlock(&timer->lock);
}

static WDFIOTARGET WdfUsbTargetPipeGetIoTarget(WDFUSBPIPE p) { return (WDFIOTARGET)p; }
static NTSTATUS WdfIoTargetStart(WDFIOTARGET t)
{
	UNREFERENCED_PARAMETER(t);
	PauseGateHitIfArmed(&g_mock.ioTargetStartPause);
	NTSTATUS st = __atomic_load_n(&g_mock.ioTargetStartStatus, __ATOMIC_SEQ_CST);
	if (NT_SUCCESS(st)) {
		__atomic_store_n(&g_mock.ioTargetStarted, TRUE, __ATOMIC_SEQ_CST);
	}
	return st;
}
static void WdfIoTargetStop(WDFIOTARGET t, WDF_IO_TARGET_SENT_IO_ACTION a)
{
	UNREFERENCED_PARAMETER(t);
	UNREFERENCED_PARAMETER(a);
	__atomic_store_n(&g_mock.ioTargetStarted, FALSE, __ATOMIC_SEQ_CST);
}

static NTSTATUS WdfUsbTargetPipeConfigContinuousReader(WDFUSBPIPE p, PWDF_USB_CONTINUOUS_READER_CONFIG c)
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
	m->buf = calloc(1, size ? size : 1);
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

static NTSTATUS WdfIoQueueRetrieveNextRequest(WDFQUEUE q, WDFREQUEST *outReq)
{
	UNREFERENCED_PARAMETER(q);
	__atomic_add_fetch(&g_mock.queueRetrieveCalls, 1, __ATOMIC_SEQ_CST);
	pthread_mutex_lock(&g_mock.stateLock);
	if (g_mock.queuedInputReads <= 0) {
		pthread_mutex_unlock(&g_mock.stateLock);
		*outReq = NULL;
		return STATUS_NO_MORE_ENTRIES;
	}
	g_mock.queuedInputReads--;
	pthread_mutex_unlock(&g_mock.stateLock);

	MOCK_REQUEST *req = (MOCK_REQUEST *)calloc(1, sizeof(MOCK_REQUEST));
	assert(req != NULL);
	req->outMem.buf = req->outBuf;
	req->outMem.len = sizeof(req->outBuf);
	req->isDynamic = TRUE;
	*outReq = (WDFREQUEST)req;
	return STATUS_SUCCESS;
}

static NTSTATUS WdfRequestRequeue(WDFREQUEST req)
{
	MOCK_REQUEST *r = (MOCK_REQUEST *)req;
	__atomic_add_fetch(&g_mock.requeuedReadCalls, 1, __ATOMIC_SEQ_CST);
	pthread_mutex_lock(&g_mock.stateLock);
	g_mock.queuedInputReads++;
	pthread_mutex_unlock(&g_mock.stateLock);
	if (r != NULL && r->isDynamic) {
		free(r);
	}
	return STATUS_SUCCESS;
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
	MOCK_REQUEST *r = (MOCK_REQUEST *)req;
	if (r != NULL) {
		r->status = status;
		if (NT_SUCCESS(status) && r->info == sizeof(PTP_REPORT_MT2)) {
			PTP_REPORT_MT2 *rep = (PTP_REPORT_MT2 *)r->outMem.buf;
			__atomic_add_fetch(&g_mock.completedReportCalls, 1, __ATOMIC_SEQ_CST);
			if (rep->ReportID == REPORTID_MULTITOUCH &&
				rep->ContactCount == 0 &&
				rep->IsButtonClicked == 0) {
				__atomic_add_fetch(&g_mock.completedButtonUpCalls, 1, __ATOMIC_SEQ_CST);
			}
		}
		if (r->isDynamic) {
			free(r);
		}
	}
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

	pthread_mutex_lock(&g_mock.stateLock);
	if (SetupPacket->Packet.wValue != 0x0322 && SetupPacket->Packet.wValue != 0x0323) {
		const struct BCM5974_CONFIG *cfg = g_mock.ctx.DeviceInfo;
		unsigned char *buf = (unsigned char *)MemoryDescriptor->Buffer;
		if (SetupPacket->Packet.bm.Request.Direction == BmRequestDeviceToHost) {
			buf[cfg->um_switch_idx] = g_mock.hardwareWellspringOn
				? (unsigned char)cfg->um_switch_on
				: (unsigned char)cfg->um_switch_off;
		} else {
			g_mock.hardwareWellspringOn =
				(buf[cfg->um_switch_idx] == (unsigned char)cfg->um_switch_on) ? TRUE : FALSE;
		}
	}
	pthread_mutex_unlock(&g_mock.stateLock);

	if (BytesTransferred != NULL) {
		*BytesTransferred = MemoryDescriptor->BufferLength;
	}
	return STATUS_SUCCESS;
}

/* Compile the real driver C files directly */
#include "../AmtPtpDeviceUsbUm/Device.c"
#include "../AmtPtpDeviceUsbUm/Hid.c"
#include "../AmtPtpDeviceUsbUm/InputInterrupt.c"

static void CleanupMockDevice(void)
{
	for (int i = 0; i < g_mock.timerCount; i++) {
		if (g_mock.timers[i] != NULL) {
			pthread_cond_destroy(&g_mock.timers[i]->cond);
			pthread_mutex_destroy(&g_mock.timers[i]->lock);
			free(g_mock.timers[i]);
			g_mock.timers[i] = NULL;
		}
	}
	g_mock.timerCount = 0;

	for (int i = 0; i < g_mock.waitLockCount; i++) {
		if (g_mock.waitLocks[i] != NULL) {
			pthread_mutex_destroy(&g_mock.waitLocks[i]->mutex);
			free(g_mock.waitLocks[i]);
			g_mock.waitLocks[i] = NULL;
		}
	}
	g_mock.waitLockCount = 0;

	if (g_mock.ctx.SettingsLock.initialized) {
		pthread_rwlock_destroy(&g_mock.ctx.SettingsLock.rwlock);
		g_mock.ctx.SettingsLock.initialized = 0;
	}
	if (g_mock.stateLockInitialized) {
		PauseGateDestroy(&g_mock.tfdCallbackTimePause);
		PauseGateDestroy(&g_mock.syncStopPause);
		PauseGateDestroy(&g_mock.ioTargetStartPause);
		pthread_mutex_destroy(&g_mock.stateLock);
		g_mock.stateLockInitialized = FALSE;
	}
}

static void ResetMockDevice(void)
{
	CleanupMockDevice();
	memset(&g_mock, 0, sizeof(g_mock));
	assert(pthread_mutex_init(&g_mock.stateLock, NULL) == 0);
	g_mock.stateLockInitialized = TRUE;
	PauseGateInit(&g_mock.tfdCallbackTimePause);
	PauseGateInit(&g_mock.syncStopPause);
	PauseGateInit(&g_mock.ioTargetStartPause);
	g_mock.ioTargetStartStatus = STATUS_SUCCESS;
	g_mock.monotonicMs = 1000ULL;

	WDFDEVICE dev = (WDFDEVICE)&g_mock.ctx;
	assert(NT_SUCCESS(AmtPtpCreateDevice((WDFDRIVER)1, NULL)));
	assert(NT_SUCCESS(AmtPtpEvtDevicePrepareHardware(dev, NULL, NULL)));
	g_mock.ctx.InputQueue = (WDFQUEUE)&g_dummyInputQueue;
	assert(g_mock.ctx.DeviceInfo != NULL);
	assert(g_mock.ctx.DeviceInfo->tp_type == TYPE5);
	assert(g_mock.ctx.ThreeFingerDragLock != NULL);
	assert(g_mock.ctx.ThreeFingerDragTimer != NULL);
}

static NTSTATUS SendReportModeFeature(UCHAR mode)
{
	PTP_DEVICE_INPUT_MODE_REPORT report;
	MOCK_REQUEST req;
	UCHAR dummyOut[REPORTID_REPORTMODE];

	memset(&report, 0, sizeof(report));
	report.ReportID = REPORTID_REPORTMODE;
	report.Mode = mode;

	memset(&req, 0, sizeof(req));
	req.inMem.buf = &report;
	req.inMem.len = sizeof(report);
	req.outMem.buf = dummyOut;
	req.outMem.len = REPORTID_REPORTMODE;

	return AmtPtpSetFeatures((WDFDEVICE)&g_mock.ctx, (WDFREQUEST)&req);
}

static void EnableThreeFingerDrag(PDEVICE_CONTEXT ctx)
{
	AcquireSRWLockExclusive(&ctx->SettingsLock);
	ctx->Settings.ThreeFingerDrag = TRUE;
	ctx->Settings.ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
	ctx->Settings.StopPressure = 0xFFFFFFFFu;
	ctx->Settings.StopSize = 0xFFFFFFFFu;
	ctx->Settings.Generation++;
	ReleaseSRWLockExclusive(&ctx->SettingsLock);
}

static void SetQueuedInputReads(LONG count)
{
	pthread_mutex_lock(&g_mock.stateLock);
	g_mock.queuedInputReads = count;
	pthread_mutex_unlock(&g_mock.stateLock);
}

static size_t BuildType5Report(
	UCHAR *buf,
	size_t bufSize,
	UCHAR button,
	UINT32 timestamp,
	size_t fingerCount,
	INT baseX,
	INT baseY)
{
	size_t total = sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5) +
		fingerCount * sizeof(struct TRACKPAD_FINGER_TYPE5);
	assert(total <= bufSize);
	memset(buf, 0, total);

	struct TRACKPAD_COMBINED_REPORT_TYPE5 *full = (struct TRACKPAD_COMBINED_REPORT_TYPE5 *)buf;
	buf[0] = 0x02;
	full->MTReport.ReportId = 0x31;
	full->MTReport.Button = button;
	full->MTReport.TimestampLow = (UCHAR)(timestamp & 0x1F);
	full->MTReport.TimestampHigh = (USHORT)((timestamp >> 5) & 0xFFFF);

	for (size_t i = 0; i < fingerCount; i++) {
		struct TRACKPAD_FINGER_TYPE5 *f = &full->MTReport.Fingers[i];
		INT rawX = baseX + (INT)(i * 200);
		INT rawY = baseY;
		f->AbsoluteX = (UINT32)(rawX & 0x1FFF);
		f->AbsoluteY = (UINT32)((-rawY) & 0x1FFF);
		f->Finger = 2;
		f->State = 4; /* touching */
		f->TouchMajor = 40;
		f->TouchMinor = 30;
		f->Size = 10;
		f->Pressure = 30;
		f->Id = (UCHAR)(i + 1);
		f->Orientation = 4;
	}
	return total;
}

/* Drive real AmtPtpServiceTouchInputInterruptType5 into TFD_STATE_LIFT_DELAY
 * with ThreeFingerDragTimer armed. */
static void EnterThreeFingerDragLiftDelay(PDEVICE_CONTEXT ctx, ULONGLONG baseMs)
{
	UCHAR buf[sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5) + 3 * sizeof(struct TRACKPAD_FINGER_TYPE5)];
	size_t len;

	SetQueuedInputReads(16);

	/* Frame 1: 3 fingers down */
	__atomic_store_n(&g_mock.monotonicMs, baseMs, __ATOMIC_SEQ_CST);
	len = BuildType5Report(buf, sizeof(buf), 0, 10, 3, 0, 0);
	CHECK(NT_SUCCESS(AmtPtpServiceTouchInputInterruptType5(ctx, buf, len)));

	/* Frame 2: 3 fingers move beyond drag threshold -> enters DRAGGING */
	__atomic_store_n(&g_mock.monotonicMs, baseMs + 10ULL, __ATOMIC_SEQ_CST);
	len = BuildType5Report(buf, sizeof(buf), 0, 20, 3, 250, 0);
	CHECK(NT_SUCCESS(AmtPtpServiceTouchInputInterruptType5(ctx, buf, len)));

	/* Frame 3: 0 fingers -> enters LIFT_DELAY and arms ThreeFingerDragTimer */
	__atomic_store_n(&g_mock.monotonicMs, baseMs + 20ULL, __ATOMIC_SEQ_CST);
	len = BuildType5Report(buf, sizeof(buf), 0, 30, 0, 0, 0);
	CHECK(NT_SUCCESS(AmtPtpServiceTouchInputInterruptType5(ctx, buf, len)));

	WdfWaitLockAcquire(ctx->ThreeFingerDragLock, NULL);
	CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_LIFT_DELAY);
	WdfWaitLockRelease(ctx->ThreeFingerDragLock);

	BOOLEAN armed = FALSE;
	ReadTimerCounters(ctx->ThreeFingerDragTimer, NULL, NULL, NULL, NULL, NULL, NULL, NULL, &armed);
	CHECK(armed == TRUE);
}

static void *RunTimerCallbackThread(void *arg)
{
	MOCK_TIMER *timer = (MOCK_TIMER *)arg;
	pthread_mutex_lock(&timer->lock);
	timer->activeCallbacks++;
	pthread_mutex_unlock(&timer->lock);

	timer->cb((WDFTIMER)timer);

	pthread_mutex_lock(&timer->lock);
	timer->activeCallbacks--;
	pthread_cond_broadcast(&timer->cond);
	pthread_mutex_unlock(&timer->lock);
	return NULL;
}

static void *D0ExitThread(void *arg)
{
	WDFDEVICE dev = (WDFDEVICE)arg;
	NTSTATUS st = AmtPtpEvtDeviceD0Exit(dev, WdfPowerDeviceD3);
	CHECK(NT_SUCCESS(st));
	return NULL;
}

typedef struct _D0_ENTRY_ARGS {
	WDFDEVICE dev;
	NTSTATUS status;
} D0_ENTRY_ARGS;

static void *D0EntryThread(void *arg)
{
	D0_ENTRY_ARGS *a = (D0_ENTRY_ARGS *)arg;
	a->status = AmtPtpEvtDeviceD0Entry(a->dev, WdfPowerDeviceD3);
	return NULL;
}

/* Test 1: Active-state timeout delivers pending button-up via InputQueue,
 * and D0Exit still flushes an active drag's pending button-up before closing
 * IsDeviceActive and synchronously draining ThreeFingerDragTimer. */
static void Test1_ActiveTimeoutAndD0ExitFlush(void)
{
	ResetMockDevice();
	WDFDEVICE dev = (WDFDEVICE)&g_mock.ctx;
	PDEVICE_CONTEXT ctx = &g_mock.ctx;

	CHECK(NT_SUCCESS(AmtPtpEvtDeviceD0Entry(dev, WdfPowerDeviceD3Final)));
	CHECK(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	EnableThreeFingerDrag(ctx);

	/* 1a: Active timeout delivers button-up */
	EnterThreeFingerDragLiftDelay(ctx, 1000ULL);
	__atomic_store_n(&g_mock.monotonicMs, 1000ULL + 20ULL + TFD_DEFAULT_RELEASE_DELAY_MS + 10ULL, __ATOMIC_SEQ_CST);
	LONG btnUpBefore = __atomic_load_n(&g_mock.completedButtonUpCalls, __ATOMIC_SEQ_CST);
	LONG queueBefore = __atomic_load_n(&g_mock.queueRetrieveCalls, __ATOMIC_SEQ_CST);

	AmtPtpThreeFingerDragTimerCallback(ctx->ThreeFingerDragTimer);

	CHECK(__atomic_load_n(&g_mock.completedButtonUpCalls, __ATOMIC_SEQ_CST) == btnUpBefore + 1);
	CHECK(__atomic_load_n(&g_mock.queueRetrieveCalls, __ATOMIC_SEQ_CST) == queueBefore + 1);

	/* 1b: D0Exit flushes active drag pending release and synchronously drains timer */
	EnterThreeFingerDragLiftDelay(ctx, 2000ULL);
	btnUpBefore = __atomic_load_n(&g_mock.completedButtonUpCalls, __ATOMIC_SEQ_CST);
	LONG stopTrueBefore = 0;
	ReadTimerCounters(ctx->ThreeFingerDragTimer, NULL, NULL, NULL, &stopTrueBefore, NULL, NULL, NULL, NULL);

	CHECK(NT_SUCCESS(AmtPtpEvtDeviceD0Exit(dev, WdfPowerDeviceD3)));

	LONG stopTrueAfter = 0;
	BOOLEAN armed = TRUE;
	ReadTimerCounters(ctx->ThreeFingerDragTimer, NULL, NULL, NULL, &stopTrueAfter, NULL, NULL, NULL, &armed);

	CHECK(__atomic_load_n(&g_mock.completedButtonUpCalls, __ATOMIC_SEQ_CST) == btnUpBefore + 1);
	CHECK(InterlockedCompareExchange(&ctx->IsDeviceActive, 0, 0) == 0);
	CHECK(ctx->ThreeFingerDragTimerStopping == TRUE);
	CHECK(stopTrueAfter == stopTrueBefore + 1);
	CHECK(armed == FALSE);

	printf("PASS: Test1_ActiveTimeoutAndD0ExitFlush\n");
}

/* Test 2: In-flight AmtPtpThreeFingerDragTimerCallback paused before ThreeFingerDragLock
 * while AmtPtpEvtDeviceD0Exit runs: verifies no deadlock, no timer re-arm, and no
 * InputQueue access after D0Exit closes IsDeviceActive and ThreeFingerDragTimerStopping. */
static void Test2_InFlightCallbackDrainedByD0ExitNoDeadlockNoRearmNoQueueAccess(void)
{
	/* Run both sub-cases:
	 *   sub=0: clock BEFORE timeout deadline (TfdOnTimeout would request TFD_TIMER_START)
	 *   sub=1: clock AFTER timeout deadline (TfdOnTimeout would emit pending button-up) */
	for (int sub = 0; sub < 2; sub++) {
		ResetMockDevice();
		WDFDEVICE dev = (WDFDEVICE)&g_mock.ctx;
		PDEVICE_CONTEXT ctx = &g_mock.ctx;

		CHECK(NT_SUCCESS(AmtPtpEvtDeviceD0Entry(dev, WdfPowerDeviceD3Final)));
		CHECK(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
		EnableThreeFingerDrag(ctx);

		EnterThreeFingerDragLiftDelay(ctx, 3000ULL);
		if (sub == 0) {
			__atomic_store_n(&g_mock.monotonicMs, 3000ULL + 50ULL, __ATOMIC_SEQ_CST);
		} else {
			__atomic_store_n(&g_mock.monotonicMs, 3000ULL + 20ULL + TFD_DEFAULT_RELEASE_DELAY_MS + 10ULL, __ATOMIC_SEQ_CST);
		}
		SetQueuedInputReads(8);

		/* Pause callback inside AmtPtpGetMonotonicMs (past initial IsDeviceActive check,
		 * right before acquiring ThreeFingerDragLock). */
		PauseGateArmAny(&g_mock.tfdCallbackTimePause);
		pthread_t cbThread;
		CHECK(pthread_create(&cbThread, NULL, RunTimerCallbackThread, ctx->ThreeFingerDragTimer) == 0);
		PauseGateWaitUntilPaused(&g_mock.tfdCallbackTimePause);

		LONG startsBeforeExit = 0;
		ReadTimerCounters(ctx->ThreeFingerDragTimer, &startsBeforeExit, NULL, NULL, NULL, NULL, NULL, NULL, NULL);

		pthread_t exitThread;
		CHECK(pthread_create(&exitThread, NULL, D0ExitThread, dev) == 0);
		WaitUntilTimerWaiterBlocked(ctx->ThreeFingerDragTimer);

		/* D0Exit has flushed the drag reset, cleared IsDeviceActive, set the stopping gate,
		 * and is now waiting outside ThreeFingerDragLock for cbThread to exit. */
		CHECK(InterlockedCompareExchange(&ctx->IsDeviceActive, 0, 0) == 0);
		WdfWaitLockAcquire(ctx->ThreeFingerDragLock, NULL);
		CHECK(ctx->ThreeFingerDragTimerStopping == TRUE);
		WdfWaitLockRelease(ctx->ThreeFingerDragLock);

		LONG queueBeforeResume = __atomic_load_n(&g_mock.queueRetrieveCalls, __ATOMIC_SEQ_CST);
		LONG btnUpBeforeResume = __atomic_load_n(&g_mock.completedButtonUpCalls, __ATOMIC_SEQ_CST);

		PauseGateResume(&g_mock.tfdCallbackTimePause);
		CHECK(pthread_join(cbThread, NULL) == 0);
		CHECK(pthread_join(exitThread, NULL) == 0);

		LONG startsAfter = 0, overlapping = 0, startsDuringStop = 0;
		BOOLEAN armed = TRUE;
		ReadTimerCounters(ctx->ThreeFingerDragTimer, &startsAfter, NULL, NULL, NULL, NULL, &overlapping, &startsDuringStop, &armed);

		CHECK(armed == FALSE);
		CHECK(startsAfter == startsBeforeExit);
		CHECK(overlapping == 0);
		CHECK(startsDuringStop == 0);
		CHECK(__atomic_load_n(&g_mock.queueRetrieveCalls, __ATOMIC_SEQ_CST) == queueBeforeResume);
		CHECK(__atomic_load_n(&g_mock.completedButtonUpCalls, __ATOMIC_SEQ_CST) == btnUpBeforeResume);

		/* Direct callback invocation while inactive must also be a no-op. */
		AmtPtpThreeFingerDragTimerCallback(ctx->ThreeFingerDragTimer);
		ReadTimerCounters(ctx->ThreeFingerDragTimer, &startsAfter, NULL, NULL, NULL, NULL, NULL, NULL, &armed);
		CHECK(armed == FALSE);
		CHECK(startsAfter == startsBeforeExit);
		CHECK(__atomic_load_n(&g_mock.queueRetrieveCalls, __ATOMIC_SEQ_CST) == queueBeforeResume);
	}

	printf("PASS: Test2_InFlightCallbackDrainedByD0ExitNoDeadlockNoRearmNoQueueAccess\n");
}

/* Test 3: AmtPtpEvtDeviceD0Entry failure rollback sets IsDeviceActive = 0, sets
 * ThreeFingerDragTimerStopping = TRUE, and synchronously drains ThreeFingerDragTimer;
 * a subsequent successful D0Entry reopens the gate and restores timer operation. */
static void Test3_D0EntryFailureRollbackStopsAndDrainsThenReopens(void)
{
	ResetMockDevice();
	WDFDEVICE dev = (WDFDEVICE)&g_mock.ctx;
	PDEVICE_CONTEXT ctx = &g_mock.ctx;

	CHECK(NT_SUCCESS(AmtPtpEvtDeviceD0Entry(dev, WdfPowerDeviceD3Final)));
	CHECK(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	EnableThreeFingerDrag(ctx);
	CHECK(NT_SUCCESS(AmtPtpEvtDeviceD0Exit(dev, WdfPowerDeviceD3)));
	CHECK(ctx->ThreeFingerDragTimerStopping == TRUE);

	/* Next D0Entry will reopen the gate, set IsDeviceActive = 1, then pause in
	 * WdfIoTargetStart before failing. While paused, start an in-flight timer callback
	 * to verify failure rollback synchronously drains it. */
	__atomic_store_n(&g_mock.ioTargetStartStatus, STATUS_UNSUCCESSFUL, __ATOMIC_SEQ_CST);
	PauseGateArmAny(&g_mock.ioTargetStartPause);

	D0_ENTRY_ARGS entryArgs = { dev, STATUS_SUCCESS };
	pthread_t entryThread;
	CHECK(pthread_create(&entryThread, NULL, D0EntryThread, &entryArgs) == 0);
	PauseGateWaitUntilPaused(&g_mock.ioTargetStartPause);

	/* Gate is reopened and device is transiently active before WdfIoTargetStart fails. */
	CHECK(InterlockedCompareExchange(&ctx->IsDeviceActive, 0, 0) == 1);
	WdfWaitLockAcquire(ctx->ThreeFingerDragLock, NULL);
	CHECK(ctx->ThreeFingerDragTimerStopping == FALSE);
	WdfWaitLockRelease(ctx->ThreeFingerDragLock);

	/* Launch an in-flight callback and pause it right before ThreeFingerDragLock. */
	PauseGateArmAny(&g_mock.tfdCallbackTimePause);
	pthread_t cbThread;
	CHECK(pthread_create(&cbThread, NULL, RunTimerCallbackThread, ctx->ThreeFingerDragTimer) == 0);
	PauseGateWaitUntilPaused(&g_mock.tfdCallbackTimePause);

	LONG stopTrueBefore = 0, startsBefore = 0;
	ReadTimerCounters(ctx->ThreeFingerDragTimer, &startsBefore, NULL, NULL, &stopTrueBefore, NULL, NULL, NULL, NULL);
	LONG queueBefore = __atomic_load_n(&g_mock.queueRetrieveCalls, __ATOMIC_SEQ_CST);

	/* Let WdfIoTargetStart fail and enter rollback -> blocks in WdfTimerStop(..., TRUE). */
	PauseGateResume(&g_mock.ioTargetStartPause);
	WaitUntilTimerWaiterBlocked(ctx->ThreeFingerDragTimer);

	CHECK(InterlockedCompareExchange(&ctx->IsDeviceActive, 0, 0) == 0);
	WdfWaitLockAcquire(ctx->ThreeFingerDragLock, NULL);
	CHECK(ctx->ThreeFingerDragTimerStopping == TRUE);
	WdfWaitLockRelease(ctx->ThreeFingerDragLock);

	/* Release callback; rollback completes cleanly. */
	PauseGateResume(&g_mock.tfdCallbackTimePause);
	CHECK(pthread_join(cbThread, NULL) == 0);
	CHECK(pthread_join(entryThread, NULL) == 0);
	CHECK(entryArgs.status == STATUS_UNSUCCESSFUL);

	LONG stopTrueAfter = 0, startsAfter = 0;
	BOOLEAN armed = TRUE;
	ReadTimerCounters(ctx->ThreeFingerDragTimer, &startsAfter, NULL, NULL, &stopTrueAfter, NULL, NULL, NULL, &armed);
	CHECK(stopTrueAfter == stopTrueBefore + 1);
	CHECK(startsAfter == startsBefore);
	CHECK(armed == FALSE);
	CHECK(__atomic_load_n(&g_mock.queueRetrieveCalls, __ATOMIC_SEQ_CST) == queueBefore);

	/* Subsequent successful D0Entry reopens the gate and restores full 3FD timer operation. */
	__atomic_store_n(&g_mock.ioTargetStartStatus, STATUS_SUCCESS, __ATOMIC_SEQ_CST);
	CHECK(NT_SUCCESS(AmtPtpEvtDeviceD0Entry(dev, WdfPowerDeviceD3)));
	CHECK(InterlockedCompareExchange(&ctx->IsDeviceActive, 0, 0) == 1);
	CHECK(ctx->ThreeFingerDragTimerStopping == FALSE);

	EnterThreeFingerDragLiftDelay(ctx, 4000ULL);
	__atomic_store_n(&g_mock.monotonicMs, 4000ULL + 20ULL + TFD_DEFAULT_RELEASE_DELAY_MS + 10ULL, __ATOMIC_SEQ_CST);
	LONG btnUpBefore = __atomic_load_n(&g_mock.completedButtonUpCalls, __ATOMIC_SEQ_CST);
	AmtPtpThreeFingerDragTimerCallback(ctx->ThreeFingerDragTimer);
	CHECK(__atomic_load_n(&g_mock.completedButtonUpCalls, __ATOMIC_SEQ_CST) == btnUpBefore + 1);

	printf("PASS: Test3_D0EntryFailureRollbackStopsAndDrainsThenReopens\n");
}

/* Test 4: Pause AmtPtpEvtDeviceD0Exit inside WdfTimerStop(ThreeFingerDragTimer, TRUE)
 * while concurrent AmtPtpResetThreeFingerDrag (directly and via AmtPtpSetFeatures) and
 * concurrent AmtPtpServiceTouchInputInterruptType5 execute.
 * Verifies zero overlapping WdfTimerStop or WdfTimerStart calls during synchronous drain. */
static void Test4_NoOverlappingStopsOrStartsDuringSyncDrain(void)
{
	ResetMockDevice();
	WDFDEVICE dev = (WDFDEVICE)&g_mock.ctx;
	PDEVICE_CONTEXT ctx = &g_mock.ctx;

	CHECK(NT_SUCCESS(AmtPtpEvtDeviceD0Entry(dev, WdfPowerDeviceD3Final)));
	CHECK(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	EnableThreeFingerDrag(ctx);

	EnterThreeFingerDragLiftDelay(ctx, 5000ULL);
	SetQueuedInputReads(16);

	/* Pause D0Exit INSIDE WdfTimerStop(ThreeFingerDragTimer, TRUE). */
	__atomic_store_n(&g_mock.pauseSyncStopTimer, (MOCK_TIMER *)ctx->ThreeFingerDragTimer, __ATOMIC_RELEASE);
	PauseGateArmAny(&g_mock.syncStopPause);

	pthread_t exitThread;
	CHECK(pthread_create(&exitThread, NULL, D0ExitThread, dev) == 0);
	PauseGateWaitUntilPaused(&g_mock.syncStopPause);

	LONG startsBefore = 0, stopsBefore = 0, stopFalseBefore = 0;
	LONG activeStops = 0, overlapping = 0, startsDuringStop = 0;
	ReadTimerCounters(ctx->ThreeFingerDragTimer,
		&startsBefore, &stopsBefore, &stopFalseBefore, NULL,
		&activeStops, &overlapping, &startsDuringStop, NULL);
	CHECK(activeStops == 1);
	CHECK(overlapping == 0);
	CHECK(startsDuringStop == 0);
	CHECK(InterlockedCompareExchange(&ctx->IsDeviceActive, 0, 0) == 0);
	WdfWaitLockAcquire(ctx->ThreeFingerDragLock, NULL);
	CHECK(ctx->ThreeFingerDragTimerStopping == TRUE);
	WdfWaitLockRelease(ctx->ThreeFingerDragLock);

	LONG queueBefore = __atomic_load_n(&g_mock.queueRetrieveCalls, __ATOMIC_SEQ_CST);

	/* 4a: Concurrent touch interrupt frames that drive 3FD into LIFT_DELAY (TFD_TIMER_START)
	 * and physical click (TFD_TIMER_STOP) must NOT call WdfTimerStart or WdfTimerStop. */
	UCHAR buf[sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5) + 3 * sizeof(struct TRACKPAD_FINGER_TYPE5)];
	size_t len;

	__atomic_store_n(&g_mock.monotonicMs, 5100ULL, __ATOMIC_SEQ_CST);
	len = BuildType5Report(buf, sizeof(buf), 0, 40, 3, 0, 0);
	CHECK(NT_SUCCESS(AmtPtpServiceTouchInputInterruptType5(ctx, buf, len)));

	__atomic_store_n(&g_mock.monotonicMs, 5110ULL, __ATOMIC_SEQ_CST);
	len = BuildType5Report(buf, sizeof(buf), 0, 50, 3, 250, 0);
	CHECK(NT_SUCCESS(AmtPtpServiceTouchInputInterruptType5(ctx, buf, len)));

	__atomic_store_n(&g_mock.monotonicMs, 5120ULL, __ATOMIC_SEQ_CST);
	len = BuildType5Report(buf, sizeof(buf), 0, 60, 0, 0, 0);
	CHECK(NT_SUCCESS(AmtPtpServiceTouchInputInterruptType5(ctx, buf, len)));

	__atomic_store_n(&g_mock.monotonicMs, 5130ULL, __ATOMIC_SEQ_CST);
	len = BuildType5Report(buf, sizeof(buf), 1, 70, 0, 0, 0);
	CHECK(NT_SUCCESS(AmtPtpServiceTouchInputInterruptType5(ctx, buf, len)));

	LONG startsAfterTouch = 0, stopsAfterTouch = 0, stopFalseAfterTouch = 0;
	ReadTimerCounters(ctx->ThreeFingerDragTimer,
		&startsAfterTouch, &stopsAfterTouch, &stopFalseAfterTouch, NULL,
		&activeStops, &overlapping, &startsDuringStop, NULL);
	CHECK(startsAfterTouch == startsBefore);
	CHECK(stopsAfterTouch == stopsBefore);
	CHECK(stopFalseAfterTouch == stopFalseBefore);
	CHECK(overlapping == 0);
	CHECK(startsDuringStop == 0);

	/* 4b: Re-seed LIFT_DELAY state and run concurrent AmtPtpResetThreeFingerDrag
	 * (directly and via AmtPtpSetFeatures(PTP_COLLECTION_MOUSE) on parallel queue):
	 * must transition Phase to IDLE without calling WdfTimerStop(FALSE) or touching InputQueue. */
	WdfWaitLockAcquire(ctx->ThreeFingerDragLock, NULL);
	ctx->ThreeFingerDragState.Phase = TFD_STATE_LIFT_DELAY;
	WdfWaitLockRelease(ctx->ThreeFingerDragLock);

	LONG queueBeforeReset = __atomic_load_n(&g_mock.queueRetrieveCalls, __ATOMIC_SEQ_CST);
	AmtPtpResetThreeFingerDrag(ctx);
	CHECK(ctx->ThreeFingerDragState.Phase == TFD_STATE_IDLE);
	CHECK(__atomic_load_n(&g_mock.queueRetrieveCalls, __ATOMIC_SEQ_CST) == queueBeforeReset);

	/* Also trigger via HID SET_FEATURE Mouse mode switch */
	CHECK(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_MOUSE)));
	CHECK(__atomic_load_n(&g_mock.queueRetrieveCalls, __ATOMIC_SEQ_CST) == queueBeforeReset);

	LONG startsAfterReset = 0, stopsAfterReset = 0, stopFalseAfterReset = 0;
	ReadTimerCounters(ctx->ThreeFingerDragTimer,
		&startsAfterReset, &stopsAfterReset, &stopFalseAfterReset, NULL,
		&activeStops, &overlapping, &startsDuringStop, NULL);
	CHECK(activeStops == 1);
	CHECK(startsAfterReset == startsBefore);
	CHECK(stopsAfterReset == stopsBefore);
	CHECK(stopFalseAfterReset == stopFalseBefore);
	CHECK(overlapping == 0);
	CHECK(startsDuringStop == 0);
	(void)queueBefore;

	/* Release synchronous drain and join D0Exit. */
	__atomic_store_n(&g_mock.pauseSyncStopTimer, NULL, __ATOMIC_RELEASE);
	PauseGateResume(&g_mock.syncStopPause);
	CHECK(pthread_join(exitThread, NULL) == 0);

	ReadTimerCounters(ctx->ThreeFingerDragTimer,
		NULL, NULL, NULL, NULL, &activeStops, &overlapping, &startsDuringStop, NULL);
	CHECK(activeStops == 0);
	CHECK(overlapping == 0);
	CHECK(startsDuringStop == 0);

	printf("PASS: Test4_NoOverlappingStopsOrStartsDuringSyncDrain\n");
}

/* Test 5: Repeated D0Exit / AmtPtpStopThreeFingerDragTimer is idempotent (no duplicate
 * async WdfTimerStop(..., FALSE)), and NULL timer/lock pointers are handled safely. */
static void Test5_IdempotentStopAndNullSafety(void)
{
	ResetMockDevice();
	WDFDEVICE dev = (WDFDEVICE)&g_mock.ctx;
	PDEVICE_CONTEXT ctx = &g_mock.ctx;

	CHECK(NT_SUCCESS(AmtPtpEvtDeviceD0Entry(dev, WdfPowerDeviceD3Final)));
	CHECK(NT_SUCCESS(AmtPtpEvtDeviceD0Exit(dev, WdfPowerDeviceD3)));

	LONG stopFalseAfterFirst = 0, stopTrueAfterFirst = 0;
	ReadTimerCounters(ctx->ThreeFingerDragTimer,
		NULL, NULL, &stopFalseAfterFirst, &stopTrueAfterFirst,
		NULL, NULL, NULL, NULL);

	/* Second D0Exit without intervening D0Entry must NOT issue another async WdfTimerStop(FALSE) */
	CHECK(NT_SUCCESS(AmtPtpEvtDeviceD0Exit(dev, WdfPowerDeviceD3Final)));

	LONG stopFalseAfterSecond = 0, stopTrueAfterSecond = 0;
	ReadTimerCounters(ctx->ThreeFingerDragTimer,
		NULL, NULL, &stopFalseAfterSecond, &stopTrueAfterSecond,
		NULL, NULL, NULL, NULL);
	CHECK(stopFalseAfterSecond == stopFalseAfterFirst);
	CHECK(stopTrueAfterSecond == stopTrueAfterFirst + 1);

	/* NULL safety */
	AmtPtpReopenThreeFingerDragTimer(NULL);
	AmtPtpStopThreeFingerDragTimer(NULL, TRUE);

	WDFTIMER savedTimer = ctx->ThreeFingerDragTimer;
	WDFWAITLOCK savedLock = ctx->ThreeFingerDragLock;
	ctx->ThreeFingerDragTimer = NULL;
	AmtPtpStopThreeFingerDragTimer(ctx, TRUE);
	ctx->ThreeFingerDragLock = NULL;
	AmtPtpReopenThreeFingerDragTimer(ctx);
	CHECK(ctx->ThreeFingerDragTimerStopping == FALSE);
	ctx->ThreeFingerDragTimer = savedTimer;
	AmtPtpStopThreeFingerDragTimer(ctx, TRUE);
	CHECK(ctx->ThreeFingerDragTimerStopping == TRUE);
	ctx->ThreeFingerDragLock = savedLock;

	printf("PASS: Test5_IdempotentStopAndNullSafety\n");
}

/* Test 6: Multi-threaded TSan/ASan stress test racing timer callbacks, touch frames,
 * parallel HID resets, and D0Exit/D0Entry cycles (including occasional D0Entry failures). */
typedef struct _STRESS_STATE {
	PDEVICE_CONTEXT ctx;
	volatile LONG stop;
} STRESS_STATE;

static void *StressCallbackWorker(void *arg)
{
	STRESS_STATE *s = (STRESS_STATE *)arg;
	MOCK_TIMER *timer = (MOCK_TIMER *)s->ctx->ThreeFingerDragTimer;
	while (InterlockedCompareExchange(&s->stop, 0, 0) == 0) {
		__atomic_add_fetch(&g_mock.monotonicMs, 25ULL, __ATOMIC_SEQ_CST);
		pthread_mutex_lock(&timer->lock);
		timer->activeCallbacks++;
		pthread_mutex_unlock(&timer->lock);

		AmtPtpThreeFingerDragTimerCallback((WDFTIMER)timer);

		pthread_mutex_lock(&timer->lock);
		timer->activeCallbacks--;
		pthread_cond_broadcast(&timer->cond);
		pthread_mutex_unlock(&timer->lock);
	}
	return NULL;
}

static void *StressTouchWorker(void *arg)
{
	STRESS_STATE *s = (STRESS_STATE *)arg;
	UCHAR buf[sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5) + 3 * sizeof(struct TRACKPAD_FINGER_TYPE5)];
	UINT32 ts = 100;
	while (InterlockedCompareExchange(&s->stop, 0, 0) == 0) {
		SetQueuedInputReads(16);
		size_t len = BuildType5Report(buf, sizeof(buf), 0, ts++, 3, 0, 0);
		(void)AmtPtpServiceTouchInputInterruptType5(s->ctx, buf, len);
		len = BuildType5Report(buf, sizeof(buf), 0, ts++, 3, 250, 0);
		(void)AmtPtpServiceTouchInputInterruptType5(s->ctx, buf, len);
		len = BuildType5Report(buf, sizeof(buf), 0, ts++, 0, 0, 0);
		(void)AmtPtpServiceTouchInputInterruptType5(s->ctx, buf, len);
	}
	return NULL;
}

static void *StressResetWorker(void *arg)
{
	STRESS_STATE *s = (STRESS_STATE *)arg;
	while (InterlockedCompareExchange(&s->stop, 0, 0) == 0) {
		AmtPtpResetThreeFingerDrag(s->ctx);
	}
	return NULL;
}

static void Test6_ConcurrentPowerAndTimerStress(void)
{
	ResetMockDevice();
	WDFDEVICE dev = (WDFDEVICE)&g_mock.ctx;
	PDEVICE_CONTEXT ctx = &g_mock.ctx;

	CHECK(NT_SUCCESS(AmtPtpEvtDeviceD0Entry(dev, WdfPowerDeviceD3Final)));
	CHECK(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	EnableThreeFingerDrag(ctx);

	STRESS_STATE stress = { ctx, 0 };
	pthread_t cbThread, touchThread, resetThread;
	CHECK(pthread_create(&cbThread, NULL, StressCallbackWorker, &stress) == 0);
	CHECK(pthread_create(&touchThread, NULL, StressTouchWorker, &stress) == 0);
	CHECK(pthread_create(&resetThread, NULL, StressResetWorker, &stress) == 0);

	for (int i = 0; i < 60; i++) {
		CHECK(NT_SUCCESS(AmtPtpEvtDeviceD0Exit(dev, WdfPowerDeviceD3)));
		if ((i % 7) == 0) {
			/* Exercise D0Entry failure rollback */
			__atomic_store_n(&g_mock.ioTargetStartStatus, STATUS_UNSUCCESSFUL, __ATOMIC_SEQ_CST);
			CHECK(!NT_SUCCESS(AmtPtpEvtDeviceD0Entry(dev, WdfPowerDeviceD3)));
			__atomic_store_n(&g_mock.ioTargetStartStatus, STATUS_SUCCESS, __ATOMIC_SEQ_CST);
		}
		CHECK(NT_SUCCESS(AmtPtpEvtDeviceD0Entry(dev, WdfPowerDeviceD3)));
	}

	InterlockedExchange(&stress.stop, 1);
	CHECK(pthread_join(cbThread, NULL) == 0);
	CHECK(pthread_join(touchThread, NULL) == 0);
	CHECK(pthread_join(resetThread, NULL) == 0);

	LONG overlapping = 0, startsDuringStop = 0;
	ReadTimerCounters(ctx->ThreeFingerDragTimer,
		NULL, NULL, NULL, NULL, NULL, &overlapping, &startsDuringStop, NULL);
	CHECK(overlapping == 0);
	CHECK(startsDuringStop == 0);

	printf("PASS: Test6_ConcurrentPowerAndTimerStress\n");
}

int main(void)
{
	Test1_ActiveTimeoutAndD0ExitFlush();
	Test2_InFlightCallbackDrainedByD0ExitNoDeadlockNoRearmNoQueueAccess();
	Test3_D0EntryFailureRollbackStopsAndDrainsThenReopens();
	Test4_NoOverlappingStopsOrStartsDuringSyncDrain();
	Test5_IdempotentStopAndNullSafety();
	Test6_ConcurrentPowerAndTimerStress();
	CleanupMockDevice();

	if (g_failures != 0) {
		fprintf(stderr, "FAILED: %d failures across %d checks.\n", g_failures, (int)g_checks);
		return 1;
	}
	printf("PASSED: %d checks across all USB ThreeFingerDragTimer stop-gate and teardown scenarios.\n", (int)g_checks);
	return 0;
}
