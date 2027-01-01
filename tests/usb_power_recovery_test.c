/*
 * Host-side unit tests for AmtPtpDeviceUsbUm D0Entry Wellspring recovery,
 * requested-collection tracking across D0Exit/D0Entry, and D3Final teardown.
 *
 * Compiles the real AmtPtpDeviceUsbUm/Device.c and AmtPtpDeviceUsbUm/Hid.c
 * against deterministic WDF/USB shims.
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
static BOOL QueryPerformanceCounter(PLARGE_INTEGER counter)
{
	counter->QuadPart = 123456;
	return TRUE;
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

/* HID types not in win_shims/hidport.h */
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

/* Context accessor macro */
#define WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(type, name) \
	static type *name(WDFOBJECT obj);

#include "../AmtPtpDeviceUsbUm/include/AppleDefinition.h"
#include "../AmtPtpDeviceUsbUm/include/Hid.h"
#include "../AmtPtpDeviceUsbUm/include/Device.h"

/* Stubs for ControlPanel / Queue / InputInterrupt functions called by Device.c */
static NTSTATUS AmtPtpControlPanelPipeStart(PDEVICE_CONTEXT ctx) { UNREFERENCED_PARAMETER(ctx); return STATUS_SUCCESS; }
static VOID AmtPtpControlPanelPipeStop(PDEVICE_CONTEXT ctx) { UNREFERENCED_PARAMETER(ctx); }
static NTSTATUS AmtPtpDeviceQueueInitialize(WDFDEVICE dev) { UNREFERENCED_PARAMETER(dev); return STATUS_SUCCESS; }
NTSTATUS AmtPtpConfigContReaderForInterruptEndPoint(PDEVICE_CONTEXT ctx) { UNREFERENCED_PARAMETER(ctx); return STATUS_SUCCESS; }
VOID AmtPtpThreeFingerDragTimerCallback(WDFTIMER t) { UNREFERENCED_PARAMETER(t); }

/* ---- Test harness mock state ---- */
typedef struct _MOCK_MEM {
	void *buf;
	size_t len;
} MOCK_MEM;

typedef struct _MOCK_REQUEST {
	MOCK_MEM inMem;
	MOCK_MEM outMem;
	size_t info;
} MOCK_REQUEST;

typedef struct _MOCK_WAITLOCK {
	pthread_mutex_t mutex;
} MOCK_WAITLOCK;

typedef struct _MOCK_PAUSE_GATE {
	pthread_mutex_t mutex;
	pthread_cond_t cond;
	BOOLEAN armed;
	BOOLEAN paused;
	BOOLEAN resume;
	pthread_t targetThread;
} MOCK_PAUSE_GATE;

typedef struct _MOCK_STATE {
	DEVICE_CONTEXT ctx;
	pthread_mutex_t stateLock;
	BOOLEAN stateLockInitialized;
	MOCK_WAITLOCK *waitLocks[16];
	int waitLockCount;
	int usbControlTransferCalls;
	int usbModeReadCalls;
	int usbModeWriteCalls;
	int usbModeWriteOnCalls;
	int usbHapticWriteCalls;
	int usbHapticWriteSucceededCalls;
	int resetThreeFingerDragCalls;
	NTSTATUS usbControlStatus;
	int failNextWellspringCalls;   /* number of upcoming Wellspring mode writes/reads to fail */
	int failNextWellspringWriteCalls; /* number of upcoming Wellspring mode writes to fail */
	NTSTATUS failWellspringStatus;
	int failNextHapticCalls;       /* number of upcoming haptic (0x0322/0x0323) writes to fail */
	NTSTATUS failHapticStatus;
	BOOLEAN hardwareWellspringOn;
	BOOLEAN ioTargetStarted;
	NTSTATUS ioTargetStartStatus;
	BOOLEAN timerActive;
	int timerStartCount;
	int timerStopCount;
	int workItemEnqueueCount;
	int workItemFlushCount;
	BOOLEAN workItemQueued;
	BOOLEAN runWorkItemOnFlush;
	BOOLEAN flushWaitsForAsyncWorker;
	pthread_t asyncWorkerThread;
	BOOLEAN asyncWorkerRunning;
	EVT_WDF_WORKITEM *workItemFunc;
	EVT_WDF_TIMER *timerFunc;
	/* Independent HapticRestore timer/workitem tracking */
	BOOLEAN hapticTimerActive;
	int hapticTimerStartCount;
	int hapticTimerStopCount;
	int hapticTimerStopWaitCount;
	LONGLONG hapticTimerDueTimes[16];
	int hapticTimerDueCount;
	int hapticWorkItemEnqueueCount;
	int hapticWorkItemFlushCount;
	BOOLEAN hapticWorkItemQueued;
	BOOLEAN flushWaitsForAsyncHapticWorker;
	pthread_t asyncHapticWorkerThread;
	BOOLEAN asyncHapticWorkerRunning;
	EVT_WDF_WORKITEM *hapticWorkItemFunc;
	EVT_WDF_TIMER *hapticTimerFunc;
	/* Deterministic pause gates for concurrency tests */
	MOCK_PAUSE_GATE pauseBeforeWellspringOnWrite;
	MOCK_PAUSE_GATE pauseAfterWellspringOffLockRelease;
	MOCK_PAUSE_GATE pauseAfterFailedEmergResetLockRelease;
	MOCK_PAUSE_GATE pauseBeforeRetryTimerStart;
	MOCK_PAUSE_GATE pauseInsideHapticWrite;
	BOOLEAN sawWellspringOffWrite;
	int failedWellspringWriteCount;
} MOCK_STATE;

static MOCK_STATE g_mock;

static void PauseGateInit(MOCK_PAUSE_GATE *gate)
{
	assert(pthread_mutex_init(&gate->mutex, NULL) == 0);
	assert(pthread_cond_init(&gate->cond, NULL) == 0);
	gate->armed = FALSE;
	gate->paused = FALSE;
	gate->resume = FALSE;
}

static void PauseGateDestroy(MOCK_PAUSE_GATE *gate)
{
	pthread_cond_destroy(&gate->cond);
	pthread_mutex_destroy(&gate->mutex);
}

static void PauseGateArm(MOCK_PAUSE_GATE *gate, pthread_t targetThread)
{
	pthread_mutex_lock(&gate->mutex);
	gate->armed = TRUE;
	gate->paused = FALSE;
	gate->resume = FALSE;
	gate->targetThread = targetThread;
	pthread_mutex_unlock(&gate->mutex);
}

static void PauseGateHitIfArmed(MOCK_PAUSE_GATE *gate)
{
	pthread_mutex_lock(&gate->mutex);
	if (gate->armed && pthread_equal(pthread_self(), gate->targetThread)) {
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

VOID AmtPtpResetThreeFingerDrag(PDEVICE_CONTEXT ctx)
{
	UNREFERENCED_PARAMETER(ctx);
	pthread_mutex_lock(&g_mock.stateLock);
	g_mock.resetThreeFingerDragCalls++;
	pthread_mutex_unlock(&g_mock.stateLock);
}

static DEVICE_CONTEXT *DeviceGetContext(WDFOBJECT obj)
{
	UNREFERENCED_PARAMETER(obj);
	return &g_mock.ctx;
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
	return STATUS_SUCCESS;
}
static void WdfWaitLockRelease(WDFWAITLOCK l)
{
	MOCK_WAITLOCK *lock = (MOCK_WAITLOCK *)l;
	assert(lock != NULL);
	BOOLEAN isWellspringLock = (l == g_mock.ctx.WellspringModeLock);
	assert(pthread_mutex_unlock(&lock->mutex) == 0);
	if (isWellspringLock) {
		pthread_mutex_lock(&g_mock.stateLock);
		BOOLEAN offDone = g_mock.sawWellspringOffWrite;
		int failedWrites = g_mock.failedWellspringWriteCount;
		pthread_mutex_unlock(&g_mock.stateLock);
		if (offDone) {
			PauseGateHitIfArmed(&g_mock.pauseAfterWellspringOffLockRelease);
		}
		if (failedWrites >= 2) {
			PauseGateHitIfArmed(&g_mock.pauseAfterFailedEmergResetLockRelease);
		}
	}
}
static NTSTATUS WdfWorkItemCreate(WDF_WORKITEM_CONFIG *c, PWDF_OBJECT_ATTRIBUTES a, WDFWORKITEM *w)
{
	UNREFERENCED_PARAMETER(a);
	if (c->EvtWorkItemFunc == AmtPtpEvtEmergResetWorkItem) {
		g_mock.workItemFunc = c->EvtWorkItemFunc;
		*w = (WDFWORKITEM)0x1001;
	} else if (c->EvtWorkItemFunc == AmtPtpEvtHapticRestoreWorkItem) {
		g_mock.hapticWorkItemFunc = c->EvtWorkItemFunc;
		*w = (WDFWORKITEM)0x1002;
	} else {
		*w = (WDFWORKITEM)0x1003;
	}
	return STATUS_SUCCESS;
}
static WDFOBJECT WdfWorkItemGetParentObject(WDFWORKITEM w)
{
	UNREFERENCED_PARAMETER(w);
	return (WDFOBJECT)&g_mock.ctx;
}
static void WdfWorkItemEnqueue(WDFWORKITEM w)
{
	pthread_mutex_lock(&g_mock.stateLock);
	if (w == (WDFWORKITEM)0x1002) {
		g_mock.hapticWorkItemEnqueueCount++;
		g_mock.hapticWorkItemQueued = TRUE;
	} else {
		g_mock.workItemEnqueueCount++;
		g_mock.workItemQueued = TRUE;
	}
	pthread_mutex_unlock(&g_mock.stateLock);
}
static void WdfWorkItemFlush(WDFWORKITEM w)
{
	if (w == (WDFWORKITEM)0x1002) {
		pthread_mutex_lock(&g_mock.stateLock);
		g_mock.hapticWorkItemFlushCount++;
		BOOLEAN waitAsync = g_mock.flushWaitsForAsyncHapticWorker && g_mock.asyncHapticWorkerRunning;
		pthread_t workerThread = g_mock.asyncHapticWorkerThread;
		if (waitAsync) {
			g_mock.asyncHapticWorkerRunning = FALSE;
		}
		BOOLEAN queued = g_mock.hapticWorkItemQueued;
		g_mock.hapticWorkItemQueued = FALSE;
		pthread_mutex_unlock(&g_mock.stateLock);

		if (waitAsync) {
			assert(pthread_join(workerThread, NULL) == 0);
			return;
		}

		if (queued && g_mock.runWorkItemOnFlush && g_mock.hapticWorkItemFunc != NULL) {
			g_mock.hapticWorkItemFunc(w);
		}
		return;
	}

	pthread_mutex_lock(&g_mock.stateLock);
	g_mock.workItemFlushCount++;
	BOOLEAN waitAsync = g_mock.flushWaitsForAsyncWorker && g_mock.asyncWorkerRunning;
	pthread_t workerThread = g_mock.asyncWorkerThread;
	if (waitAsync) {
		g_mock.asyncWorkerRunning = FALSE;
	}
	pthread_mutex_unlock(&g_mock.stateLock);

	if (waitAsync) {
		assert(pthread_join(workerThread, NULL) == 0);
		return;
	}

	if (g_mock.workItemQueued && g_mock.runWorkItemOnFlush && g_mock.workItemFunc != NULL) {
		g_mock.workItemQueued = FALSE;
		g_mock.workItemFunc(w);
	} else {
		g_mock.workItemQueued = FALSE;
	}
}
static NTSTATUS WdfTimerCreate(WDF_TIMER_CONFIG *c, PWDF_OBJECT_ATTRIBUTES a, WDFTIMER *t)
{
	UNREFERENCED_PARAMETER(a);
	if (c->EvtTimerFunc == AmtPtpEvtEmergResetRetryTimer) {
		g_mock.timerFunc = c->EvtTimerFunc;
		*t = (WDFTIMER)0x2001;
	} else if (c->EvtTimerFunc == AmtPtpEvtHapticRestoreRetryTimer) {
		g_mock.hapticTimerFunc = c->EvtTimerFunc;
		*t = (WDFTIMER)0x2003;
	} else {
		*t = (WDFTIMER)0x2002;
	}
	return STATUS_SUCCESS;
}
static WDFOBJECT WdfTimerGetParentObject(WDFTIMER t)
{
	UNREFERENCED_PARAMETER(t);
	return (WDFOBJECT)&g_mock.ctx;
}
static BOOLEAN WdfTimerStart(WDFTIMER t, LONGLONG dueTime)
{
	if (t == (WDFTIMER)0x2003) {
		pthread_mutex_lock(&g_mock.stateLock);
		g_mock.hapticTimerStartCount++;
		g_mock.hapticTimerActive = TRUE;
		if (g_mock.hapticTimerDueCount < (int)ARRAYSIZE(g_mock.hapticTimerDueTimes)) {
			g_mock.hapticTimerDueTimes[g_mock.hapticTimerDueCount++] = dueTime;
		}
		pthread_mutex_unlock(&g_mock.stateLock);
		return TRUE;
	}
	PauseGateHitIfArmed(&g_mock.pauseBeforeRetryTimerStart);
	pthread_mutex_lock(&g_mock.stateLock);
	g_mock.timerStartCount++;
	g_mock.timerActive = TRUE;
	pthread_mutex_unlock(&g_mock.stateLock);
	return TRUE;
}
static BOOLEAN WdfTimerStop(WDFTIMER t, BOOLEAN wait)
{
	pthread_mutex_lock(&g_mock.stateLock);
	if (t == (WDFTIMER)0x2003) {
		g_mock.hapticTimerStopCount++;
		if (wait) {
			g_mock.hapticTimerStopWaitCount++;
		}
		g_mock.hapticTimerActive = FALSE;
	} else {
		g_mock.timerStopCount++;
		g_mock.timerActive = FALSE;
	}
	pthread_mutex_unlock(&g_mock.stateLock);
	return TRUE;
}

static WDFIOTARGET WdfUsbTargetPipeGetIoTarget(WDFUSBPIPE p) { return (WDFIOTARGET)p; }
static NTSTATUS WdfIoTargetStart(WDFIOTARGET t)
{
	UNREFERENCED_PARAMETER(t);
	if (NT_SUCCESS(g_mock.ioTargetStartStatus)) {
		g_mock.ioTargetStarted = TRUE;
	}
	return g_mock.ioTargetStartStatus;
}
static void WdfIoTargetStop(WDFIOTARGET t, WDF_IO_TARGET_SENT_IO_ACTION a)
{
	UNREFERENCED_PARAMETER(t);
	UNREFERENCED_PARAMETER(a);
	g_mock.ioTargetStarted = FALSE;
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

	/* If armed, pause the worker immediately after its final RequestedCollection check
	 * and before the Wellspring TRUE USB write executes (while holding WellspringModeLock). */
	if (SetupPacket->Packet.bm.Request.Direction == BmRequestHostToDevice &&
		SetupPacket->Packet.wValue != 0x0322 &&
		SetupPacket->Packet.wValue != 0x0323) {
		const struct BCM5974_CONFIG *cfgCheck = g_mock.ctx.DeviceInfo;
		unsigned char *bufCheck = (unsigned char *)MemoryDescriptor->Buffer;
		if (bufCheck[cfgCheck->um_switch_idx] == (unsigned char)cfgCheck->um_switch_on) {
			PauseGateHitIfArmed(&g_mock.pauseBeforeWellspringOnWrite);
		}
	}

	pthread_mutex_lock(&g_mock.stateLock);
	g_mock.usbControlTransferCalls++;

	/* Haptic feature reports (0x0322 / 0x0323) */
	if (SetupPacket->Packet.wValue == 0x0322 || SetupPacket->Packet.wValue == 0x0323) {
		g_mock.usbHapticWriteCalls++;
		pthread_mutex_unlock(&g_mock.stateLock);
		PauseGateHitIfArmed(&g_mock.pauseInsideHapticWrite);
		pthread_mutex_lock(&g_mock.stateLock);
		if (g_mock.failNextHapticCalls > 0) {
			g_mock.failNextHapticCalls--;
			NTSTATUS hapticErr = g_mock.failHapticStatus;
			pthread_mutex_unlock(&g_mock.stateLock);
			if (BytesTransferred != NULL) {
				*BytesTransferred = 0;
			}
			return hapticErr;
		}
		g_mock.usbHapticWriteSucceededCalls++;
		pthread_mutex_unlock(&g_mock.stateLock);
		if (BytesTransferred != NULL) {
			*BytesTransferred = MemoryDescriptor->BufferLength;
		}
		return STATUS_SUCCESS;
	}

	/* Wellspring mode read/write */
	if (g_mock.failNextWellspringCalls > 0) {
		g_mock.failNextWellspringCalls--;
		if (SetupPacket->Packet.bm.Request.Direction == BmRequestHostToDevice) {
			g_mock.failedWellspringWriteCount++;
		}
		NTSTATUS failSt = g_mock.failWellspringStatus;
		pthread_mutex_unlock(&g_mock.stateLock);
		if (BytesTransferred != NULL) {
			*BytesTransferred = 0;
		}
		return failSt;
	}

	if (SetupPacket->Packet.bm.Request.Direction == BmRequestHostToDevice &&
		g_mock.failNextWellspringWriteCalls > 0) {
		g_mock.failNextWellspringWriteCalls--;
		g_mock.failedWellspringWriteCount++;
		NTSTATUS failSt = g_mock.failWellspringStatus;
		pthread_mutex_unlock(&g_mock.stateLock);
		if (BytesTransferred != NULL) {
			*BytesTransferred = 0;
		}
		return failSt;
	}

	if (!NT_SUCCESS(g_mock.usbControlStatus)) {
		if (SetupPacket->Packet.bm.Request.Direction == BmRequestHostToDevice) {
			g_mock.failedWellspringWriteCount++;
		}
		NTSTATUS errSt = g_mock.usbControlStatus;
		pthread_mutex_unlock(&g_mock.stateLock);
		if (BytesTransferred != NULL) {
			*BytesTransferred = 0;
		}
		return errSt;
	}

	const struct BCM5974_CONFIG *cfg = g_mock.ctx.DeviceInfo;
	unsigned char *buf = (unsigned char *)MemoryDescriptor->Buffer;
	if (SetupPacket->Packet.bm.Request.Direction == BmRequestDeviceToHost) {
		g_mock.usbModeReadCalls++;
		buf[cfg->um_switch_idx] = g_mock.hardwareWellspringOn
			? (unsigned char)cfg->um_switch_on
			: (unsigned char)cfg->um_switch_off;
	} else {
		g_mock.usbModeWriteCalls++;
		g_mock.hardwareWellspringOn = (buf[cfg->um_switch_idx] == (unsigned char)cfg->um_switch_on)
			? TRUE
			: FALSE;
		if (g_mock.hardwareWellspringOn) {
			g_mock.usbModeWriteOnCalls++;
		} else {
			g_mock.sawWellspringOffWrite = TRUE;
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

static void CleanupMockDevice(void)
{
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
		PauseGateDestroy(&g_mock.pauseBeforeWellspringOnWrite);
		PauseGateDestroy(&g_mock.pauseAfterWellspringOffLockRelease);
		PauseGateDestroy(&g_mock.pauseAfterFailedEmergResetLockRelease);
		PauseGateDestroy(&g_mock.pauseBeforeRetryTimerStart);
		PauseGateDestroy(&g_mock.pauseInsideHapticWrite);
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
	PauseGateInit(&g_mock.pauseBeforeWellspringOnWrite);
	PauseGateInit(&g_mock.pauseAfterWellspringOffLockRelease);
	PauseGateInit(&g_mock.pauseAfterFailedEmergResetLockRelease);
	PauseGateInit(&g_mock.pauseBeforeRetryTimerStart);
	PauseGateInit(&g_mock.pauseInsideHapticWrite);
	g_mock.usbControlStatus = STATUS_SUCCESS;
	g_mock.failWellspringStatus = STATUS_IO_TIMEOUT;
	g_mock.failHapticStatus = STATUS_IO_TIMEOUT;
	g_mock.ioTargetStartStatus = STATUS_SUCCESS;
	g_mock.runWorkItemOnFlush = TRUE;

	WDFDEVICE dev = (WDFDEVICE)&g_mock.ctx;
	assert(NT_SUCCESS(AmtPtpCreateDevice((WDFDRIVER)1, NULL)));
	assert(NT_SUCCESS(AmtPtpEvtDevicePrepareHardware(dev, NULL, NULL)));
	assert(g_mock.ctx.DeviceInfo != NULL);
	assert(g_mock.ctx.DeviceInfo->tp_type == TYPE5);
	assert(g_mock.ctx.WellspringModeLock != NULL);
	assert(g_mock.ctx.EmergResetRetryTimer != NULL);
	assert(g_mock.ctx.EmergResetWorkItem != NULL);
	assert(g_mock.ctx.HapticRestoreRetryTimer != NULL);
	assert(g_mock.ctx.HapticRestoreWorkItem != NULL);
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
	/* UMDF HID stores reportId in OutputBufferLength */
	req.outMem.buf = dummyOut;
	req.outMem.len = REPORTID_REPORTMODE;

	return AmtPtpSetFeatures((WDFDEVICE)&g_mock.ctx, (WDFREQUEST)&req);
}

static NTSTATUS SendFuncSwitchFeature(UCHAR buttonReport, UCHAR surfaceReport)
{
	PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT report;
	MOCK_REQUEST req;
	UCHAR dummyOut[REPORTID_FUNCSWITCH];

	memset(&report, 0, sizeof(report));
	report.ReportID = REPORTID_FUNCSWITCH;
	report.ButtonReport = buttonReport;
	report.SurfaceReport = surfaceReport;

	memset(&req, 0, sizeof(req));
	req.inMem.buf = &report;
	req.inMem.len = sizeof(report);
	/* UMDF HID stores reportId in OutputBufferLength */
	req.outMem.buf = dummyOut;
	req.outMem.len = REPORTID_FUNCSWITCH;

	return AmtPtpSetFeatures((WDFDEVICE)&g_mock.ctx, (WDFREQUEST)&req);
}

static void Test1_WindowsSurfaceOnlyResumeRestoresWellspring(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(NT_SUCCESS(SendFuncSwitchFeature(0, 1)));
	assert(g_mock.ctx.IsSurfaceReportOn == TRUE);
	assert(g_mock.ctx.IsButtonReportOn == FALSE);
	assert(g_mock.ctx.RequestedCollection == PTP_COLLECTION_WINDOWS);
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);

	/* Sleep -> Wake in Windows surface-only mode must restore Wellspring */
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(g_mock.hardwareWellspringOn == FALSE);
	assert(g_mock.ctx.RequestedCollection == PTP_COLLECTION_WINDOWS);

	NTSTATUS st = AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3);
	assert(NT_SUCCESS(st));
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);
	assert(g_mock.hardwareWellspringOn == TRUE);
	assert(g_mock.ctx.IsDeviceActive == 1);
	assert(g_mock.ctx.EmergResetRecoveryPending == 0);
	assert(g_mock.timerActive == FALSE);
	assert(g_mock.ioTargetStarted == TRUE);
	printf("PASS: Test1_WindowsSurfaceOnlyResumeRestoresWellspring\n");
}

static void Test2_MouseSwitchWithSurfaceOnlyStaysOffAcrossSleepWake(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(NT_SUCCESS(SendFuncSwitchFeature(0, 1)));
	assert(g_mock.ctx.IsSurfaceReportOn == TRUE);
	assert(g_mock.ctx.IsButtonReportOn == FALSE);
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);

	/* Host switches to Mouse mode; IsSurfaceReportOn remains TRUE */
	int dragResetsBefore = g_mock.resetThreeFingerDragCalls;
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_MOUSE)));
	assert(g_mock.ctx.RequestedCollection == PTP_COLLECTION_MOUSE);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(g_mock.hardwareWellspringOn == FALSE);
	assert(g_mock.ctx.IsSurfaceReportOn == TRUE);
	assert(g_mock.ctx.IsButtonReportOn == FALSE);
	assert(g_mock.resetThreeFingerDragCalls == dragResetsBefore + 1);

	/* Sleep -> Wake must NOT force Wellspring back on or arm a retry even if USB fails */
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);
	int callsBeforeWake = g_mock.usbControlTransferCalls;
	g_mock.usbControlStatus = STATUS_IO_TIMEOUT;

	NTSTATUS st = AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3);
	assert(NT_SUCCESS(st));
	assert(g_mock.usbControlTransferCalls == callsBeforeWake);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(g_mock.hardwareWellspringOn == FALSE);
	assert(g_mock.ctx.EmergResetRecoveryPending == 0);
	assert(g_mock.timerActive == FALSE);
	assert(g_mock.timerStartCount == 0);
	printf("PASS: Test2_MouseSwitchWithSurfaceOnlyStaysOffAcrossSleepWake\n");
}

static void Test3_InitialD0EntryDoesNotForceWellspringBeforeHostRequestsWindows(void)
{
	ResetMockDevice();
	assert(g_mock.ctx.IsSurfaceReportOn == TRUE);
	assert(g_mock.ctx.IsButtonReportOn == TRUE);
	assert(g_mock.ctx.RequestedCollection == PTP_COLLECTION_MOUSE);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);

	NTSTATUS st = AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final);
	assert(NT_SUCCESS(st));
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(g_mock.hardwareWellspringOn == FALSE);
	assert(g_mock.usbControlTransferCalls == 0);
	assert(g_mock.ctx.EmergResetRecoveryPending == 0);
	assert(g_mock.timerActive == FALSE);
	printf("PASS: Test3_InitialD0EntryDoesNotForceWellspringBeforeHostRequestsWindows\n");
}

static void Test4_D0EntryTransientTimeoutArmsRecoveryAndRecovers(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(NT_SUCCESS(SendFuncSwitchFeature(0, 1)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	g_mock.failNextWellspringCalls = 1;
	g_mock.failWellspringStatus = STATUS_IO_TIMEOUT;

	NTSTATUS st = AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3);
	assert(NT_SUCCESS(st));
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(g_mock.ctx.IsDeviceActive == 1);
	assert(g_mock.ioTargetStarted == TRUE);
	assert(g_mock.ctx.EmergResetRecoveryPending == 1);
	assert(g_mock.timerActive == TRUE);
	assert(g_mock.timerStartCount == 1);

	/* Simulate retry timer firing after bus settles */
	AmtPtpEvtEmergResetRetryTimer(g_mock.ctx.EmergResetRetryTimer);
	assert(g_mock.workItemQueued == TRUE);
	assert(g_mock.ctx.EmergResetInProgress == 1);

	/* Run work item */
	g_mock.workItemQueued = FALSE;
	AmtPtpEvtEmergResetWorkItem(g_mock.ctx.EmergResetWorkItem);

	assert(g_mock.ctx.IsWellspringModeOn == TRUE);
	assert(g_mock.hardwareWellspringOn == TRUE);
	assert(g_mock.ctx.EmergResetRecoveryPending == 0);
	assert(g_mock.ctx.EmergResetRetryCount == 0);
	assert(g_mock.ctx.EmergResetInProgress == 0);
	assert(g_mock.timerActive == FALSE);
	printf("PASS: Test4_D0EntryTransientTimeoutArmsRecoveryAndRecovers\n");
}

static void Test5_D0EntryBoundedRetriesExhaustAndStop(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	g_mock.usbControlStatus = STATUS_IO_TIMEOUT;

	NTSTATUS st = AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3);
	assert(NT_SUCCESS(st));
	assert(g_mock.ctx.EmergResetRecoveryPending == 1);
	assert(g_mock.timerActive == TRUE);

	for (int attempt = 1; attempt <= AMT_PTP_EMERG_RESET_MAX_RETRIES; attempt++) {
		AmtPtpEvtEmergResetRetryTimer(g_mock.ctx.EmergResetRetryTimer);
		assert(g_mock.workItemQueued == TRUE);
		g_mock.workItemQueued = FALSE;
		AmtPtpEvtEmergResetWorkItem(g_mock.ctx.EmergResetWorkItem);
		assert(g_mock.ctx.EmergResetRetryCount == attempt);
		assert(g_mock.ctx.EmergResetRecoveryPending == 1);
		assert(g_mock.timerActive == TRUE);
	}

	/* One more attempt exceeds AMT_PTP_EMERG_RESET_MAX_RETRIES and stops retrying */
	AmtPtpEvtEmergResetRetryTimer(g_mock.ctx.EmergResetRetryTimer);
	assert(g_mock.workItemQueued == TRUE);
	g_mock.workItemQueued = FALSE;
	g_mock.timerActive = FALSE;
	AmtPtpEvtEmergResetWorkItem(g_mock.ctx.EmergResetWorkItem);
	assert(g_mock.ctx.EmergResetRecoveryPending == 0);
	assert(g_mock.timerActive == FALSE);
	printf("PASS: Test5_D0EntryBoundedRetriesExhaustAndStop\n");
}

static void Test6_UnsuccessfulModeQueryPreservesPendingRetry(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	/* D0Entry restore fails and arms a needed retry */
	g_mock.failNextWellspringCalls = 1;
	g_mock.failWellspringStatus = STATUS_IO_TIMEOUT;
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3)));
	assert(g_mock.ctx.EmergResetRecoveryPending == 1);
	assert(g_mock.timerActive == TRUE);
	int stopsBeforeQuery = g_mock.timerStopCount;

	/* An unsuccessful AmtPtpGetWellspringMode during REPORTID_REPORTMODE (Mouse or Windows)
	 * must fail without removing the pending retry or altering RequestedCollection. */
	g_mock.failNextWellspringCalls = 1;
	NTSTATUS st = SendReportModeFeature(PTP_COLLECTION_MOUSE);
	assert(st == STATUS_IO_TIMEOUT);
	assert(g_mock.ctx.EmergResetRecoveryPending == 1);
	assert(g_mock.timerActive == TRUE);
	assert(g_mock.timerStopCount == stopsBeforeQuery);
	assert(g_mock.ctx.RequestedCollection == PTP_COLLECTION_WINDOWS);

	g_mock.failNextWellspringCalls = 1;
	st = SendReportModeFeature(PTP_COLLECTION_WINDOWS);
	assert(st == STATUS_IO_TIMEOUT);
	assert(g_mock.ctx.EmergResetRecoveryPending == 1);
	assert(g_mock.timerActive == TRUE);
	assert(g_mock.timerStopCount == stopsBeforeQuery);
	assert(g_mock.ctx.RequestedCollection == PTP_COLLECTION_WINDOWS);

	/* The preserved retry still recovers Wellspring mode once the bus responds */
	AmtPtpEvtEmergResetRetryTimer(g_mock.ctx.EmergResetRetryTimer);
	assert(g_mock.workItemQueued == TRUE);
	g_mock.workItemQueued = FALSE;
	AmtPtpEvtEmergResetWorkItem(g_mock.ctx.EmergResetWorkItem);
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);
	assert(g_mock.hardwareWellspringOn == TRUE);
	assert(g_mock.ctx.EmergResetRecoveryPending == 0);
	assert(g_mock.timerActive == FALSE);
	printf("PASS: Test6_UnsuccessfulModeQueryPreservesPendingRetry\n");
}

static void Test7_D0ExitD3FinalSkipsUsbIoAndReturnsSuccess(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);

	/* Simulate dead USB bus (surprise removal) */
	int callsBeforeExit = g_mock.usbControlTransferCalls;
	g_mock.usbControlStatus = STATUS_DEVICE_REMOVED;

	NTSTATUS st = AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final);
	assert(st == STATUS_SUCCESS);
	assert(g_mock.usbControlTransferCalls == callsBeforeExit);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(g_mock.ctx.IsDeviceActive == 0);
	assert(g_mock.ioTargetStarted == FALSE);
	assert(g_mock.ctx.RequestedCollection == PTP_COLLECTION_WINDOWS);
	printf("PASS: Test7_D0ExitD3FinalSkipsUsbIoAndReturnsSuccess\n");
}

static void Test8_D0ExitNonFinalLogsWarningAndReturnsSuccessOnBusError(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	g_mock.failNextWellspringCalls = 1;
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3)));
	assert(g_mock.ctx.EmergResetRecoveryPending == 1);
	assert(g_mock.timerActive == TRUE);

	/* Bus fails during sleep transition */
	int callsBeforeExit = g_mock.usbControlTransferCalls;
	g_mock.usbControlStatus = STATUS_DEVICE_REMOVED;

	NTSTATUS st = AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3);
	assert(st == STATUS_SUCCESS);
	assert(g_mock.usbControlTransferCalls > callsBeforeExit);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(g_mock.ctx.IsDeviceActive == 0);
	assert(g_mock.ctx.EmergResetRecoveryPending == 0);
	assert(g_mock.ctx.EmergResetRetryCount == 0);
	assert(g_mock.timerActive == FALSE);
	assert(g_mock.ctx.RequestedCollection == PTP_COLLECTION_WINDOWS);
	printf("PASS: Test8_D0ExitNonFinalLogsWarningAndReturnsSuccessOnBusError\n");
}

static void Test9_DragResetPreservedOnMouseAndSurfaceOff(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));

	int dragResets = g_mock.resetThreeFingerDragCalls;
	/* Enabling surface reporting does not trigger a drag reset */
	assert(NT_SUCCESS(SendFuncSwitchFeature(0, 1)));
	assert(g_mock.resetThreeFingerDragCalls == dragResets);

	/* Disabling surface reporting triggers a drag reset (#55) */
	assert(NT_SUCCESS(SendFuncSwitchFeature(1, 0)));
	assert(g_mock.resetThreeFingerDragCalls == dragResets + 1);

	/* Switching to Mouse mode triggers a drag reset (#55) */
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_MOUSE)));
	assert(g_mock.resetThreeFingerDragCalls == dragResets + 2);
	printf("PASS: Test9_DragResetPreservedOnMouseAndSurfaceOff\n");
}

static void Test10_SuccessfulMouseSwitchBeforeRetryPreventsWellspringWrite(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	/* D0Entry Windows restore fails -> EmergResetRecoveryPending=1 and retry timer armed */
	g_mock.failNextWellspringCalls = 1;
	g_mock.failWellspringStatus = STATUS_IO_TIMEOUT;
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3)));
	assert(g_mock.ctx.RequestedCollection == PTP_COLLECTION_WINDOWS);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(g_mock.ctx.EmergResetRecoveryPending == 1);
	assert(g_mock.timerActive == TRUE);

	/* Host successfully switches to Mouse mode before the retry timer fires */
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_MOUSE)));
	assert(g_mock.ctx.RequestedCollection == PTP_COLLECTION_MOUSE);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(g_mock.hardwareWellspringOn == FALSE);

	/* When the armed retry timer fires, it must consult RequestedCollection and NOT enqueue work or write Wellspring TRUE */
	int writesBefore = g_mock.usbModeWriteCalls;
	int enqueuesBefore = g_mock.workItemEnqueueCount;
	AmtPtpEvtEmergResetRetryTimer(g_mock.ctx.EmergResetRetryTimer);
	assert(g_mock.workItemQueued == FALSE);
	assert(g_mock.workItemEnqueueCount == enqueuesBefore);
	assert(g_mock.usbModeWriteCalls == writesBefore);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(g_mock.hardwareWellspringOn == FALSE);
	assert(g_mock.ctx.EmergResetRecoveryPending == 0);
	assert(g_mock.ctx.EmergResetRetryCount == 0);

	/* Even if the work item had already been queued before the Mouse switch succeeded,
	 * the worker must skip recovery and never write Wellspring TRUE or re-arm retries. */
	int timerStartsBefore = g_mock.timerStartCount;
	InterlockedExchange(&g_mock.ctx.EmergResetRecoveryPending, 1);
	InterlockedExchange(&g_mock.ctx.EmergResetInProgress, 1);
	AmtPtpEvtEmergResetWorkItem(g_mock.ctx.EmergResetWorkItem);
	assert(g_mock.usbModeWriteCalls == writesBefore);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(g_mock.hardwareWellspringOn == FALSE);
	assert(g_mock.ctx.EmergResetRecoveryPending == 0);
	assert(g_mock.ctx.EmergResetInProgress == 0);
	assert(g_mock.timerStartCount == timerStartsBefore);

	/* And an in-flight AmtPtpEmergResetDevice must abort with STATUS_CANCELLED before writing Wellspring TRUE */
	NTSTATUS resetStatus = AmtPtpEmergResetDevice(&g_mock.ctx);
	assert(resetStatus == STATUS_CANCELLED);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(g_mock.hardwareWellspringOn == FALSE);
	printf("PASS: Test10_SuccessfulMouseSwitchBeforeRetryPreventsWellspringWrite\n");
}

static void Test11_FirstWindowsRequestSyncsCachedWellspringFlagWhenHardwareAlreadyEnabled(void)
{
	ResetMockDevice();
	/* Hardware already reports Wellspring enabled (e.g. warm reboot / reload), while cached IsWellspringModeOn is FALSE */
	g_mock.hardwareWellspringOn = TRUE;

	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(g_mock.ctx.RequestedCollection == PTP_COLLECTION_MOUSE);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(g_mock.hardwareWellspringOn == TRUE);

	/* First Windows request must not skip AmtPtpSetWellspringMode(TRUE); otherwise IsWellspringModeOn stays FALSE
	 * and InputInterrupt.c keeps dropping touch reports. */
	int writesBefore = g_mock.usbModeWriteCalls;
	int hapticsBefore = g_mock.usbHapticWriteCalls;
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(g_mock.usbModeWriteCalls == writesBefore + 1);
	assert(g_mock.usbHapticWriteCalls > hapticsBefore);
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);
	assert(g_mock.hardwareWellspringOn == TRUE);
	assert(g_mock.ctx.RequestedCollection == PTP_COLLECTION_WINDOWS);

	/* Redundant Windows request once both hardware and cached state are TRUE does not write again */
	writesBefore = g_mock.usbModeWriteCalls;
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(g_mock.usbModeWriteCalls == writesBefore);
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);

	/* Symmetric Mouse request when hardware is already FALSE while cached IsWellspringModeOn is TRUE syncs cached flag */
	g_mock.hardwareWellspringOn = FALSE;
	writesBefore = g_mock.usbModeWriteCalls;
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_MOUSE)));
	assert(g_mock.usbModeWriteCalls == writesBefore + 1);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(g_mock.hardwareWellspringOn == FALSE);
	assert(g_mock.ctx.RequestedCollection == PTP_COLLECTION_MOUSE);
	printf("PASS: Test11_FirstWindowsRequestSyncsCachedWellspringFlagWhenHardwareAlreadyEnabled\n");
}

typedef struct _WORKER_THREAD_ARGS {
	MOCK_PAUSE_GATE *gateToArm;
} WORKER_THREAD_ARGS;

static void *EmergResetWorkerThreadProc(void *arg)
{
	WORKER_THREAD_ARGS *args = (WORKER_THREAD_ARGS *)arg;
	if (args != NULL && args->gateToArm != NULL) {
		PauseGateArm(args->gateToArm, pthread_self());
	}
	AmtPtpEvtEmergResetWorkItem(g_mock.ctx.EmergResetWorkItem);
	return NULL;
}

typedef struct _MOUSE_SWITCH_THREAD_ARGS {
	NTSTATUS status;
	volatile LONG started;
	volatile LONG finished;
} MOUSE_SWITCH_THREAD_ARGS;

static void *MouseSwitchThreadProc(void *arg)
{
	MOUSE_SWITCH_THREAD_ARGS *args = (MOUSE_SWITCH_THREAD_ARGS *)arg;
	InterlockedExchange(&args->started, 1);
	args->status = SendReportModeFeature(PTP_COLLECTION_MOUSE);
	InterlockedExchange(&args->finished, 1);
	return NULL;
}

typedef struct _D0EXIT_THREAD_ARGS {
	WDF_POWER_DEVICE_STATE targetState;
	NTSTATUS status;
	volatile LONG finished;
} D0EXIT_THREAD_ARGS;

static void *D0ExitThreadProc(void *arg)
{
	D0EXIT_THREAD_ARGS *args = (D0EXIT_THREAD_ARGS *)arg;
	args->status = AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, args->targetState);
	InterlockedExchange(&args->finished, 1);
	return NULL;
}

static void SleepMilliseconds(long ms)
{
	struct timespec ts;
	ts.tv_sec = ms / 1000;
	ts.tv_nsec = (ms % 1000) * 1000000L;
	nanosleep(&ts, NULL);
}

static void Test12_PausedWorkerAfterFinalCheckSerializedWithMouseSwitch(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(NT_SUCCESS(SendFuncSwitchFeature(0, 1)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	/* D0Entry transient timeout arms recovery */
	g_mock.failNextWellspringCalls = 1;
	g_mock.failWellspringStatus = STATUS_IO_TIMEOUT;
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3)));
	assert(g_mock.ctx.EmergResetRecoveryPending == 1);
	assert(g_mock.timerActive == TRUE);

	/* Retry timer queues the work item */
	AmtPtpEvtEmergResetRetryTimer(g_mock.ctx.EmergResetRetryTimer);
	assert(g_mock.workItemQueued == TRUE);
	assert(g_mock.ctx.EmergResetInProgress == 1);
	g_mock.workItemQueued = FALSE;

	/* Run the worker on a separate thread and pause it immediately after its final
	 * RequestedCollection check, right before the Wellspring TRUE USB write executes
	 * while the hardware is still OFF. */
	WORKER_THREAD_ARGS workerArgs = { &g_mock.pauseBeforeWellspringOnWrite };
	pthread_t workerThread;
	assert(pthread_create(&workerThread, NULL, EmergResetWorkerThreadProc, &workerArgs) == 0);

	PauseGateWaitUntilPaused(&g_mock.pauseBeforeWellspringOnWrite);
	pthread_mutex_lock(&g_mock.stateLock);
	assert(g_mock.hardwareWellspringOn == FALSE);
	pthread_mutex_unlock(&g_mock.stateLock);

	/* Issue SendReportModeFeature(PTP_COLLECTION_MOUSE) concurrently on another thread.
	 * Because the worker's final decision + USB write is serialized under WellspringModeLock,
	 * the Mouse switch waits for the worker's critical section rather than completing while
	 * the worker is poised to overwrite hardware/cache back to ON. */
	MOUSE_SWITCH_THREAD_ARGS mouseArgs = { STATUS_UNSUCCESSFUL, 0, 0 };
	pthread_t mouseThread;
	assert(pthread_create(&mouseThread, NULL, MouseSwitchThreadProc, &mouseArgs) == 0);

	while (InterlockedCompareExchange(&mouseArgs.started, 0, 0) == 0) {
		SleepMilliseconds(1);
	}
	SleepMilliseconds(20);
	assert(InterlockedCompareExchange(&mouseArgs.finished, 0, 0) == 0);

	/* Resume the paused worker and wait for both threads to complete */
	PauseGateResume(&g_mock.pauseBeforeWellspringOnWrite);
	assert(pthread_join(workerThread, NULL) == 0);
	assert(pthread_join(mouseThread, NULL) == 0);

	assert(NT_SUCCESS(mouseArgs.status));
	assert(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_MOUSE);
	assert(g_mock.hardwareWellspringOn == FALSE);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetInProgress, 0, 0) == 0);
	printf("PASS: Test12_PausedWorkerAfterFinalCheckSerializedWithMouseSwitch\n");
}

static void Test13_PausedWorkerBetweenOffAndFinalCheckCancelsAfterMouseSwitch(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	g_mock.failNextWellspringCalls = 1;
	g_mock.failWellspringStatus = STATUS_IO_TIMEOUT;
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3)));
	assert(g_mock.ctx.EmergResetRecoveryPending == 1);

	AmtPtpEvtEmergResetRetryTimer(g_mock.ctx.EmergResetRetryTimer);
	assert(g_mock.workItemQueued == TRUE);
	g_mock.workItemQueued = FALSE;

	int onWritesBefore = g_mock.usbModeWriteOnCalls;
	WORKER_THREAD_ARGS workerArgs = { &g_mock.pauseAfterWellspringOffLockRelease };
	pthread_t workerThread;
	assert(pthread_create(&workerThread, NULL, EmergResetWorkerThreadProc, &workerArgs) == 0);

	/* Pause right after the worker's Wellspring FALSE step releases WellspringModeLock */
	PauseGateWaitUntilPaused(&g_mock.pauseAfterWellspringOffLockRelease);
	assert(g_mock.hardwareWellspringOn == FALSE);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);

	/* Complete SendReportModeFeature(PTP_COLLECTION_MOUSE) while the hardware is OFF */
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_MOUSE)));
	assert(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_MOUSE);
	assert(g_mock.hardwareWellspringOn == FALSE);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);

	/* Resume the worker: it must observe RequestedCollection == PTP_COLLECTION_MOUSE under
	 * WellspringModeLock and cancel without issuing a Wellspring TRUE write. */
	PauseGateResume(&g_mock.pauseAfterWellspringOffLockRelease);
	assert(pthread_join(workerThread, NULL) == 0);

	assert(g_mock.usbModeWriteOnCalls == onWritesBefore);
	assert(InterlockedCompareExchange(&g_mock.ctx.RequestedCollection, 0, 0) == PTP_COLLECTION_MOUSE);
	assert(g_mock.hardwareWellspringOn == FALSE);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetInProgress, 0, 0) == 0);
	printf("PASS: Test13_PausedWorkerBetweenOffAndFinalCheckCancelsAfterMouseSwitch\n");
}

static void Test14_D0ExitFlushesPausedWorkerWithoutDeadlock(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	g_mock.failNextWellspringCalls = 1;
	g_mock.failWellspringStatus = STATUS_IO_TIMEOUT;
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3)));

	AmtPtpEvtEmergResetRetryTimer(g_mock.ctx.EmergResetRetryTimer);
	assert(g_mock.workItemQueued == TRUE);
	g_mock.workItemQueued = FALSE;

	/* Start the worker and pause it while it holds WellspringModeLock */
	WORKER_THREAD_ARGS workerArgs = { &g_mock.pauseBeforeWellspringOnWrite };
	pthread_t workerThread;
	assert(pthread_create(&workerThread, NULL, EmergResetWorkerThreadProc, &workerArgs) == 0);

	PauseGateWaitUntilPaused(&g_mock.pauseBeforeWellspringOnWrite);

	pthread_mutex_lock(&g_mock.stateLock);
	g_mock.flushWaitsForAsyncWorker = TRUE;
	g_mock.asyncWorkerThread = workerThread;
	g_mock.asyncWorkerRunning = TRUE;
	pthread_mutex_unlock(&g_mock.stateLock);

	/* Start D0Exit(D3Final) on another thread; WdfWorkItemFlush waits for workerThread.
	 * Because D0Exit does NOT hold WellspringModeLock across WdfWorkItemFlush, resuming the
	 * worker must complete cleanly without deadlocking. */
	D0EXIT_THREAD_ARGS exitArgs = { WdfPowerDeviceD3Final, STATUS_UNSUCCESSFUL, 0 };
	pthread_t exitThread;
	assert(pthread_create(&exitThread, NULL, D0ExitThreadProc, &exitArgs) == 0);

	SleepMilliseconds(20);
	assert(InterlockedCompareExchange(&exitArgs.finished, 0, 0) == 0);

	PauseGateResume(&g_mock.pauseBeforeWellspringOnWrite);
	assert(pthread_join(exitThread, NULL) == 0);

	assert(exitArgs.status == STATUS_SUCCESS);
	assert(InterlockedCompareExchange(&g_mock.ctx.IsDeviceActive, 0, 0) == 0);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetInProgress, 0, 0) == 0);
	printf("PASS: Test14_D0ExitFlushesPausedWorkerWithoutDeadlock\n");
}

static void Test15_SuccessfulWindowsSwitchRetiresPendingD0RetryTimer(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	/* D0Entry Windows restore times out -> arms retry timer */
	g_mock.failNextWellspringCalls = 1;
	g_mock.failWellspringStatus = STATUS_IO_TIMEOUT;
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3)));
	assert(g_mock.ctx.RequestedCollection == PTP_COLLECTION_WINDOWS);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(g_mock.hardwareWellspringOn == FALSE);
	assert(g_mock.ctx.EmergResetRecoveryPending == 1);
	assert(g_mock.timerActive == TRUE);

	/* Before firing the timer, host successfully sends REPORTMODE WINDOWS */
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(g_mock.hardwareWellspringOn == TRUE);
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);
	assert(g_mock.ctx.RequestedCollection == PTP_COLLECTION_WINDOWS);
	assert(g_mock.ctx.EmergResetRecoveryPending == 0);
	assert(g_mock.ctx.EmergResetRetryCount == 0);
	assert(g_mock.timerActive == FALSE);

	/* Firing the old retry timer must not enqueue a reset, write modes, or reset drag */
	int writesBefore = g_mock.usbModeWriteCalls;
	int dragResetsBefore = g_mock.resetThreeFingerDragCalls;
	int enqueuesBefore = g_mock.workItemEnqueueCount;
	AmtPtpEvtEmergResetRetryTimer(g_mock.ctx.EmergResetRetryTimer);
	assert(g_mock.workItemQueued == FALSE);
	assert(g_mock.workItemEnqueueCount == enqueuesBefore);
	assert(g_mock.usbModeWriteCalls == writesBefore);
	assert(g_mock.resetThreeFingerDragCalls == dragResetsBefore);
	assert(g_mock.hardwareWellspringOn == TRUE);
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);
	printf("PASS: Test15_SuccessfulWindowsSwitchRetiresPendingD0RetryTimer\n");
}

static void Test16_QueuedStaleRetryWorkerSkippedAfterSuccessfulWindowsSwitch(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	/* D0Entry Windows restore times out -> arms retry timer */
	g_mock.failNextWellspringCalls = 1;
	g_mock.failWellspringStatus = STATUS_IO_TIMEOUT;
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3)));
	assert(g_mock.ctx.EmergResetRecoveryPending == 1);
	assert(g_mock.timerActive == TRUE);

	/* Retry timer fires and queues the worker BEFORE the host request arrives */
	AmtPtpEvtEmergResetRetryTimer(g_mock.ctx.EmergResetRetryTimer);
	assert(g_mock.workItemQueued == TRUE);
	assert(g_mock.ctx.EmergResetInProgress == 1);
	assert(g_mock.ctx.EmergResetQueuedFromRetry == 1);

	/* Host successfully sends REPORTMODE WINDOWS before the queued worker executes */
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(g_mock.hardwareWellspringOn == TRUE);
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);
	assert(g_mock.ctx.EmergResetRecoveryPending == 0);
	assert(g_mock.timerActive == FALSE);

	/* Dispatching the already-queued stale worker must do zero mode writes and zero drag resets */
	int writesBefore = g_mock.usbModeWriteCalls;
	int dragResetsBefore = g_mock.resetThreeFingerDragCalls;
	g_mock.workItemQueued = FALSE;
	AmtPtpEvtEmergResetWorkItem(g_mock.ctx.EmergResetWorkItem);

	assert(g_mock.usbModeWriteCalls == writesBefore);
	assert(g_mock.resetThreeFingerDragCalls == dragResetsBefore);
	assert(g_mock.hardwareWellspringOn == TRUE);
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);
	assert(g_mock.ctx.EmergResetInProgress == 0);
	assert(g_mock.ctx.EmergResetRecoveryPending == 0);
	assert(g_mock.timerActive == FALSE);
	printf("PASS: Test16_QueuedStaleRetryWorkerSkippedAfterSuccessfulWindowsSwitch\n");
}

static void Test17_NewInterruptTriggeredResetRunsAfterRetiredStaleRetry(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	/* D0Entry timeout -> timer queues stale worker -> host recovers with WINDOWS -> stale worker skipped */
	g_mock.failNextWellspringCalls = 1;
	g_mock.failWellspringStatus = STATUS_IO_TIMEOUT;
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3)));
	AmtPtpEvtEmergResetRetryTimer(g_mock.ctx.EmergResetRetryTimer);
	assert(g_mock.workItemQueued == TRUE);
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	g_mock.workItemQueued = FALSE;
	AmtPtpEvtEmergResetWorkItem(g_mock.ctx.EmergResetWorkItem);
	assert(g_mock.ctx.EmergResetInProgress == 0);
	assert(g_mock.hardwareWellspringOn == TRUE);
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);

	/* Now a new malformed interrupt arrives in the healthy Windows session (mirrors InputInterrupt.c) */
	int writesBefore = g_mock.usbModeWriteCalls;
	int dragResetsBefore = g_mock.resetThreeFingerDragCalls;
	LONG generation = InterlockedCompareExchange(&g_mock.ctx.EmergResetGeneration, 0, 0);
	assert(InterlockedCompareExchange(&g_mock.ctx.IsDeviceActive, 0, 0) != 0);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetInProgress, 1, 0) == 0);
	InterlockedExchange(&g_mock.ctx.EmergResetQueuedGeneration, generation);
	InterlockedExchange(&g_mock.ctx.EmergResetQueuedFromRetry, 0);
	WdfWorkItemEnqueue(g_mock.ctx.EmergResetWorkItem);

	/* Dispatching the new interrupt-triggered worker must perform full reset (OFF then ON + drag reset) */
	g_mock.workItemQueued = FALSE;
	AmtPtpEvtEmergResetWorkItem(g_mock.ctx.EmergResetWorkItem);

	assert(g_mock.usbModeWriteCalls == writesBefore + 2);
	assert(g_mock.resetThreeFingerDragCalls == dragResetsBefore + 1);
	assert(g_mock.hardwareWellspringOn == TRUE);
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);
	assert(g_mock.ctx.EmergResetInProgress == 0);
	assert(g_mock.ctx.EmergResetRecoveryPending == 0);
	assert(g_mock.timerActive == FALSE);
	printf("PASS: Test17_NewInterruptTriggeredResetRunsAfterRetiredStaleRetry\n");
}

static void Test18_FailedHostModeWritePreservesPendingD0Retry(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	/* D0Entry Windows restore times out -> arms retry timer */
	g_mock.failNextWellspringCalls = 1;
	g_mock.failWellspringStatus = STATUS_IO_TIMEOUT;
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3)));
	assert(g_mock.ctx.EmergResetRecoveryPending == 1);
	assert(g_mock.timerActive == TRUE);
	int stopsBefore = g_mock.timerStopCount;

	/* Host sends REPORTMODE WINDOWS: query succeeds, but Wellspring mode WRITE fails */
	g_mock.failNextWellspringWriteCalls = 1;
	NTSTATUS st = SendReportModeFeature(PTP_COLLECTION_WINDOWS);
	assert(st == STATUS_IO_TIMEOUT);
	assert(g_mock.ctx.EmergResetRecoveryPending == 1);
	assert(g_mock.timerActive == TRUE);
	assert(g_mock.timerStopCount == stopsBefore);
	assert(g_mock.ctx.IsWellspringModeOn == FALSE);
	assert(g_mock.hardwareWellspringOn == FALSE);

	/* The preserved retry still recovers Wellspring mode once USB responds */
	AmtPtpEvtEmergResetRetryTimer(g_mock.ctx.EmergResetRetryTimer);
	assert(g_mock.workItemQueued == TRUE);
	g_mock.workItemQueued = FALSE;
	AmtPtpEvtEmergResetWorkItem(g_mock.ctx.EmergResetWorkItem);

	assert(g_mock.ctx.IsWellspringModeOn == TRUE);
	assert(g_mock.hardwareWellspringOn == TRUE);
	assert(g_mock.ctx.EmergResetRecoveryPending == 0);
	assert(g_mock.timerActive == FALSE);
	printf("PASS: Test18_FailedHostModeWritePreservesPendingD0Retry\n");
}

typedef struct _REPORT_MODE_THREAD_ARGS {
	UCHAR mode;
	NTSTATUS status;
	volatile LONG started;
	volatile LONG finished;
} REPORT_MODE_THREAD_ARGS;

static void *ReportModeSwitchThreadProc(void *arg)
{
	REPORT_MODE_THREAD_ARGS *args = (REPORT_MODE_THREAD_ARGS *)arg;
	InterlockedExchange(&args->started, 1);
	args->status = SendReportModeFeature(args->mode);
	InterlockedExchange(&args->finished, 1);
	return NULL;
}

static void SimulateMalformedInterruptAndVerifyRecovery(void)
{
	/* Mirror InputInterrupt.c lines 130-140 */
	int writesBefore = g_mock.usbModeWriteCalls;
	int dragResetsBefore = g_mock.resetThreeFingerDragCalls;
	LONG generation = InterlockedCompareExchange(&g_mock.ctx.EmergResetGeneration, 0, 0);

	assert(g_mock.ctx.IsWellspringModeOn == TRUE);
	assert(InterlockedCompareExchange(&g_mock.ctx.IsDeviceActive, 0, 0) != 0);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) <= AMT_PTP_EMERG_RESET_MAX_RETRIES);
	assert(g_mock.ctx.EmergResetWorkItem != NULL);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetInProgress, 1, 0) == 0);

	InterlockedExchange(&g_mock.ctx.EmergResetQueuedGeneration, generation);
	InterlockedExchange(&g_mock.ctx.EmergResetQueuedFromRetry, 0);
	WdfWorkItemEnqueue(g_mock.ctx.EmergResetWorkItem);
	assert(g_mock.workItemQueued == TRUE);

	g_mock.workItemQueued = FALSE;
	AmtPtpEvtEmergResetWorkItem(g_mock.ctx.EmergResetWorkItem);

	assert(g_mock.usbModeWriteCalls == writesBefore + 2);
	assert(g_mock.resetThreeFingerDragCalls == dragResetsBefore + 1);
	assert(g_mock.hardwareWellspringOn == TRUE);
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 0);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetInProgress, 0, 0) == 0);
	assert(g_mock.timerActive == FALSE);
}

static void Test19_TimedOutWorkerPausedBeforeRetryUpdateCannotRepublishPending(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	/* D0Entry Windows restore times out -> arms retry timer */
	g_mock.failNextWellspringCalls = 1;
	g_mock.failWellspringStatus = STATUS_IO_TIMEOUT;
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3)));
	assert(g_mock.ctx.EmergResetRecoveryPending == 1);
	assert(g_mock.timerActive == TRUE);

	/* Retry timer fires and queues the worker */
	AmtPtpEvtEmergResetRetryTimer(g_mock.ctx.EmergResetRetryTimer);
	assert(g_mock.workItemQueued == TRUE);
	assert(g_mock.ctx.EmergResetInProgress == 1);
	g_mock.workItemQueued = FALSE;

	/* Let both mode transfers (OFF and ON) of the retry worker time out, then pause
	 * the worker immediately before AmtPtpEvtEmergResetWorkItem's failure-path
	 * generation check and retry-state update. */
	pthread_mutex_lock(&g_mock.stateLock);
	g_mock.failedWellspringWriteCount = 0;
	g_mock.failNextWellspringWriteCalls = 2;
	g_mock.failWellspringStatus = STATUS_IO_TIMEOUT;
	pthread_mutex_unlock(&g_mock.stateLock);

	WORKER_THREAD_ARGS workerArgs = { &g_mock.pauseAfterFailedEmergResetLockRelease };
	pthread_t workerThread;
	assert(pthread_create(&workerThread, NULL, EmergResetWorkerThreadProc, &workerArgs) == 0);

	PauseGateWaitUntilPaused(&g_mock.pauseAfterFailedEmergResetLockRelease);

	/* On a second thread, complete REPORTMODE WINDOWS successfully and verify
	 * that pending, retryCount, and timer are clear. */
	REPORT_MODE_THREAD_ARGS hostArgs = { PTP_COLLECTION_WINDOWS, STATUS_UNSUCCESSFUL, 0, 0 };
	pthread_t hostThread;
	assert(pthread_create(&hostThread, NULL, ReportModeSwitchThreadProc, &hostArgs) == 0);
	assert(pthread_join(hostThread, NULL) == 0);

	assert(NT_SUCCESS(hostArgs.status));
	assert(g_mock.hardwareWellspringOn == TRUE);
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 0);
	assert(g_mock.timerActive == FALSE);

	/* Resume the timed-out stale worker; it must NOT republish pending=1 or retryCount=1 */
	PauseGateResume(&g_mock.pauseAfterFailedEmergResetLockRelease);
	assert(pthread_join(workerThread, NULL) == 0);

	assert(g_mock.hardwareWellspringOn == TRUE);
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 0);
	assert(g_mock.timerActive == FALSE);
	assert(g_mock.workItemQueued == FALSE);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetInProgress, 0, 0) == 0);

	/* A new malformed interrupt must still be able to queue and run recovery */
	SimulateMalformedInterruptAndVerifyRecovery();
	printf("PASS: Test19_TimedOutWorkerPausedBeforeRetryUpdateCannotRepublishPending\n");
}

static void Test20_TimedOutWorkerRetryUpdateSerializedWithHostWindowsSwitch(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	/* D0Entry Windows restore times out -> arms retry timer */
	g_mock.failNextWellspringCalls = 1;
	g_mock.failWellspringStatus = STATUS_IO_TIMEOUT;
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3)));
	assert(g_mock.ctx.EmergResetRecoveryPending == 1);
	assert(g_mock.timerActive == TRUE);

	/* Retry timer fires and queues the worker */
	AmtPtpEvtEmergResetRetryTimer(g_mock.ctx.EmergResetRetryTimer);
	assert(g_mock.workItemQueued == TRUE);
	assert(g_mock.ctx.EmergResetInProgress == 1);
	g_mock.workItemQueued = FALSE;

	/* Let both mode transfers of the retry worker time out and pause the worker
	 * inside its failure-path WellspringModeLock critical section right before WdfTimerStart. */
	pthread_mutex_lock(&g_mock.stateLock);
	g_mock.failedWellspringWriteCount = 0;
	g_mock.failNextWellspringWriteCalls = 2;
	g_mock.failWellspringStatus = STATUS_IO_TIMEOUT;
	pthread_mutex_unlock(&g_mock.stateLock);

	WORKER_THREAD_ARGS workerArgs = { &g_mock.pauseBeforeRetryTimerStart };
	pthread_t workerThread;
	assert(pthread_create(&workerThread, NULL, EmergResetWorkerThreadProc, &workerArgs) == 0);

	PauseGateWaitUntilPaused(&g_mock.pauseBeforeRetryTimerStart);

	/* Start REPORTMODE WINDOWS on a second thread: it must serialize behind the
	 * worker's WellspringModeLock critical section rather than racing with it. */
	REPORT_MODE_THREAD_ARGS hostArgs = { PTP_COLLECTION_WINDOWS, STATUS_UNSUCCESSFUL, 0, 0 };
	pthread_t hostThread;
	assert(pthread_create(&hostThread, NULL, ReportModeSwitchThreadProc, &hostArgs) == 0);

	while (InterlockedCompareExchange(&hostArgs.started, 0, 0) == 0) {
		SleepMilliseconds(1);
	}
	SleepMilliseconds(20);
	assert(InterlockedCompareExchange(&hostArgs.finished, 0, 0) == 0);

	/* Resume the worker; once it releases WellspringModeLock, the host transition
	 * completes and clears pending, retryCount, and timerActive cleanly. */
	PauseGateResume(&g_mock.pauseBeforeRetryTimerStart);
	assert(pthread_join(workerThread, NULL) == 0);
	assert(pthread_join(hostThread, NULL) == 0);

	assert(NT_SUCCESS(hostArgs.status));
	assert(g_mock.hardwareWellspringOn == TRUE);
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetRecoveryPending, 0, 0) == 0);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetRetryCount, 0, 0) == 0);
	assert(g_mock.timerActive == FALSE);
	assert(g_mock.workItemQueued == FALSE);
	assert(InterlockedCompareExchange(&g_mock.ctx.EmergResetInProgress, 0, 0) == 0);

	/* A new malformed interrupt must still be able to queue and run recovery */
	SimulateMalformedInterruptAndVerifyRecovery();
	printf("PASS: Test20_TimedOutWorkerRetryUpdateSerializedWithHostWindowsSwitch\n");
}

static void *HapticRestoreWorkerThreadProc(void *arg)
{
	MOCK_PAUSE_GATE *gate = (MOCK_PAUSE_GATE *)arg;
	if (gate != NULL) {
		PauseGateArm(gate, pthread_self());
	}
	AmtPtpEvtHapticRestoreWorkItem(g_mock.ctx.HapticRestoreWorkItem);
	return NULL;
}

static void Test21_D0EntryHapticTimeoutDecoupledAndRecoversWithBackoff(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	/* Inject 2 consecutive haptic timeouts (D0Entry initial attempt + 1st retry),
	 * then succeed on the 2nd retry (0x0322 + 0x0323). */
	g_mock.usbHapticWriteCalls = 0;
	g_mock.usbHapticWriteSucceededCalls = 0;
	g_mock.hapticTimerDueCount = 0;
	g_mock.failNextHapticCalls = 2;
	g_mock.failHapticStatus = STATUS_IO_TIMEOUT;

	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3)));

	/* Wellspring mode MUST succeed and EmergResetRetryTimer MUST NOT be armed. */
	assert(g_mock.hardwareWellspringOn == TRUE);
	assert(g_mock.ctx.IsWellspringModeOn == TRUE);
	assert(g_mock.timerActive == FALSE);
	assert(g_mock.ctx.EmergResetRecoveryPending == 0);

	/* Independent haptic restore timer MUST be armed at 500 ms (retry 1/3). */
	assert(g_mock.hapticTimerActive == TRUE);
	assert(g_mock.hapticTimerStartCount == 1);
	assert(g_mock.hapticTimerDueCount == 1);
	assert(g_mock.hapticTimerDueTimes[0] == WDF_REL_TIMEOUT_IN_MS(500));
	assert(g_mock.ctx.HapticRestorePending == 1);
	assert(g_mock.ctx.HapticRestoreRetryCount == 1);

	/* Retry 1 fires -> still times out -> schedules retry 2 at 1000 ms. */
	AmtPtpEvtHapticRestoreRetryTimer(g_mock.ctx.HapticRestoreRetryTimer);
	assert(g_mock.hapticWorkItemQueued == TRUE);
	g_mock.hapticWorkItemQueued = FALSE;
	AmtPtpEvtHapticRestoreWorkItem(g_mock.ctx.HapticRestoreWorkItem);

	assert(g_mock.hapticTimerActive == TRUE);
	assert(g_mock.hapticTimerStartCount == 2);
	assert(g_mock.hapticTimerDueCount == 2);
	assert(g_mock.hapticTimerDueTimes[1] == WDF_REL_TIMEOUT_IN_MS(1000));
	assert(g_mock.ctx.HapticRestorePending == 1);
	assert(g_mock.ctx.HapticRestoreRetryCount == 2);

	/* Retry 2 fires -> both 0x0322 and 0x0323 succeed -> converges cleanly. */
	AmtPtpEvtHapticRestoreRetryTimer(g_mock.ctx.HapticRestoreRetryTimer);
	assert(g_mock.hapticWorkItemQueued == TRUE);
	g_mock.hapticWorkItemQueued = FALSE;
	AmtPtpEvtHapticRestoreWorkItem(g_mock.ctx.HapticRestoreWorkItem);

	assert(g_mock.usbHapticWriteSucceededCalls == 2);
	assert(g_mock.ctx.HapticRestorePending == 0);
	assert(g_mock.ctx.HapticRestoreRetryCount == 0);
	assert(g_mock.ctx.HapticRestoreInProgress == 0);
	assert(g_mock.hapticTimerActive == FALSE);
	assert(g_mock.timerActive == FALSE);
	printf("PASS: Test21_D0EntryHapticTimeoutDecoupledAndRecoversWithBackoff\n");
}

static void Test22_HapticRetryExhaustionStopsGracefully(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	/* Fail initial attempt + all 3 retries (4 consecutive failures). */
	g_mock.hapticTimerDueCount = 0;
	g_mock.failNextHapticCalls = 10;
	g_mock.failHapticStatus = STATUS_IO_TIMEOUT;

	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3)));
	assert(g_mock.hardwareWellspringOn == TRUE);
	assert(g_mock.timerActive == FALSE);
	assert(g_mock.hapticTimerActive == TRUE);
	assert(g_mock.hapticTimerDueTimes[0] == WDF_REL_TIMEOUT_IN_MS(500));

	/* Retry 1 fails -> schedules 1000 ms */
	AmtPtpEvtHapticRestoreRetryTimer(g_mock.ctx.HapticRestoreRetryTimer);
	g_mock.hapticWorkItemQueued = FALSE;
	AmtPtpEvtHapticRestoreWorkItem(g_mock.ctx.HapticRestoreWorkItem);
	assert(g_mock.hapticTimerActive == TRUE);
	assert(g_mock.hapticTimerDueTimes[1] == WDF_REL_TIMEOUT_IN_MS(1000));

	/* Retry 2 fails -> schedules 2000 ms */
	AmtPtpEvtHapticRestoreRetryTimer(g_mock.ctx.HapticRestoreRetryTimer);
	g_mock.hapticWorkItemQueued = FALSE;
	AmtPtpEvtHapticRestoreWorkItem(g_mock.ctx.HapticRestoreWorkItem);
	assert(g_mock.hapticTimerActive == TRUE);
	assert(g_mock.hapticTimerDueTimes[2] == WDF_REL_TIMEOUT_IN_MS(2000));

	/* Retry 3 fails -> retry limit (3) reached, stops scheduling */
	g_mock.hapticTimerActive = FALSE;
	AmtPtpEvtHapticRestoreRetryTimer(g_mock.ctx.HapticRestoreRetryTimer);
	g_mock.hapticWorkItemQueued = FALSE;
	AmtPtpEvtHapticRestoreWorkItem(g_mock.ctx.HapticRestoreWorkItem);

	assert(g_mock.hapticTimerStartCount == 3);
	assert(g_mock.hapticTimerActive == FALSE);
	assert(g_mock.ctx.HapticRestorePending == 0);
	assert(g_mock.ctx.HapticRestoreInProgress == 0);
	assert(g_mock.ctx.HapticRestoreRetryCount == AMT_PTP_HAPTIC_RETRY_MAX_RETRIES);
	printf("PASS: Test22_HapticRetryExhaustionStopsGracefully\n");
}

static void Test23_D0ExitDrainsRunningHapticWorkerWithoutDeadlock(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	g_mock.failNextHapticCalls = 2;
	g_mock.failHapticStatus = STATUS_IO_TIMEOUT;
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3)));
	assert(g_mock.hapticTimerActive == TRUE);

	/* Fire retry timer and run worker on a background thread paused inside 0x0322 write
	 * while holding HapticFeedbackLock. */
	AmtPtpEvtHapticRestoreRetryTimer(g_mock.ctx.HapticRestoreRetryTimer);
	assert(g_mock.hapticWorkItemQueued == TRUE);
	g_mock.hapticWorkItemQueued = FALSE;

	g_mock.flushWaitsForAsyncHapticWorker = TRUE;
	g_mock.asyncHapticWorkerRunning = TRUE;
	assert(pthread_create(&g_mock.asyncHapticWorkerThread, NULL,
		HapticRestoreWorkerThreadProc, &g_mock.pauseInsideHapticWrite) == 0);

	PauseGateWaitUntilPaused(&g_mock.pauseInsideHapticWrite);

	/* Start D0Exit on a separate thread; it must not deadlock waiting on HapticFeedbackLock,
	 * and once we resume the worker, D0Exit's drain (stop timer -> flush -> stop timer)
	 * must complete cleanly with no lingering retry timer. */
	typedef struct _D0_EXIT_ARGS {
		NTSTATUS status;
		volatile LONG finished;
	} D0_EXIT_ARGS;
	D0_EXIT_ARGS exitArgs = { STATUS_UNSUCCESSFUL, 0 };

	/* Resume the worker slightly after D0Exit begins draining. */
	PauseGateResume(&g_mock.pauseInsideHapticWrite);
	exitArgs.status = AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3);
	assert(exitArgs.status == STATUS_SUCCESS);
	assert(g_mock.asyncHapticWorkerRunning == FALSE);
	assert(g_mock.hapticWorkItemFlushCount >= 1);
	assert(g_mock.hapticTimerStopWaitCount >= 2);
	assert(g_mock.hapticTimerActive == FALSE);
	assert(g_mock.ctx.HapticRestorePending == 0);
	assert(g_mock.ctx.HapticRestoreStopping == 1);
	assert(g_mock.ctx.HapticRestoreInProgress == 0);
	printf("PASS: Test23_D0ExitDrainsRunningHapticWorkerWithoutDeadlock\n");
}

static void Test24_MouseModeSwitchCancelsAndDrainsHapticRetry(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	g_mock.failNextHapticCalls = 2;
	g_mock.failHapticStatus = STATUS_IO_TIMEOUT;
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3)));
	assert(g_mock.hapticTimerActive == TRUE);

	/* Start haptic restore worker on a background thread paused inside 0x0322 write. */
	AmtPtpEvtHapticRestoreRetryTimer(g_mock.ctx.HapticRestoreRetryTimer);
	g_mock.hapticWorkItemQueued = FALSE;

	g_mock.flushWaitsForAsyncHapticWorker = TRUE;
	g_mock.asyncHapticWorkerRunning = TRUE;
	assert(pthread_create(&g_mock.asyncHapticWorkerThread, NULL,
		HapticRestoreWorkerThreadProc, &g_mock.pauseInsideHapticWrite) == 0);

	PauseGateWaitUntilPaused(&g_mock.pauseInsideHapticWrite);

	/* Switch to Mouse mode while haptic worker is in flight: Mouse switch cancels under
	 * WellspringModeLock, releases WellspringModeLock, then drains without holding any lock. */
	PauseGateResume(&g_mock.pauseInsideHapticWrite);
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_MOUSE)));

	assert(g_mock.asyncHapticWorkerRunning == FALSE);
	assert(g_mock.hapticWorkItemFlushCount >= 1);
	assert(g_mock.hapticTimerStopWaitCount >= 2);
	assert(g_mock.hapticTimerActive == FALSE);
	assert(g_mock.ctx.HapticRestorePending == 0);
	assert(g_mock.ctx.HapticRestoreRetryCount == 0);
	assert(g_mock.ctx.HapticRestoreInProgress == 0);

	/* Late timer callback after Mouse switch must be a no-op */
	int enqueuesBefore = g_mock.hapticWorkItemEnqueueCount;
	AmtPtpEvtHapticRestoreRetryTimer(g_mock.ctx.HapticRestoreRetryTimer);
	assert(g_mock.hapticWorkItemEnqueueCount == enqueuesBefore);
	printf("PASS: Test24_MouseModeSwitchCancelsAndDrainsHapticRetry\n");
}

static void Test25_ControlPanelApplyDuringHapticRetryWindowRetiresPendingRetry(void)
{
	ResetMockDevice();
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3Final)));
	assert(NT_SUCCESS(SendReportModeFeature(PTP_COLLECTION_WINDOWS)));
	assert(AmtPtpEvtDeviceD0Exit((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3) == STATUS_SUCCESS);

	g_mock.failNextHapticCalls = 1;
	g_mock.failHapticStatus = STATUS_IO_TIMEOUT;
	assert(NT_SUCCESS(AmtPtpEvtDeviceD0Entry((WDFDEVICE)&g_mock.ctx, WdfPowerDeviceD3)));
	assert(g_mock.hapticTimerActive == TRUE);
	assert(g_mock.ctx.HapticRestorePending == 1);

	/* User manually applies haptic settings from Control Panel and succeeds */
	assert(NT_SUCCESS(AmtPtpApplyHapticFeedback(&g_mock.ctx)));
	assert(g_mock.ctx.HapticRestorePending == 0);
	assert(g_mock.ctx.HapticRestoreRetryCount == 0);
	assert(g_mock.hapticTimerActive == FALSE);

	/* A late retry timer firing must not enqueue a redundant work item */
	int enqueuesBefore = g_mock.hapticWorkItemEnqueueCount;
	AmtPtpEvtHapticRestoreRetryTimer(g_mock.ctx.HapticRestoreRetryTimer);
	assert(g_mock.hapticWorkItemEnqueueCount == enqueuesBefore);
	printf("PASS: Test25_ControlPanelApplyDuringHapticRetryWindowRetiresPendingRetry\n");
}

int main(void)
{
	Test1_WindowsSurfaceOnlyResumeRestoresWellspring();
	Test2_MouseSwitchWithSurfaceOnlyStaysOffAcrossSleepWake();
	Test3_InitialD0EntryDoesNotForceWellspringBeforeHostRequestsWindows();
	Test4_D0EntryTransientTimeoutArmsRecoveryAndRecovers();
	Test5_D0EntryBoundedRetriesExhaustAndStop();
	Test6_UnsuccessfulModeQueryPreservesPendingRetry();
	Test7_D0ExitD3FinalSkipsUsbIoAndReturnsSuccess();
	Test8_D0ExitNonFinalLogsWarningAndReturnsSuccessOnBusError();
	Test9_DragResetPreservedOnMouseAndSurfaceOff();
	Test10_SuccessfulMouseSwitchBeforeRetryPreventsWellspringWrite();
	Test11_FirstWindowsRequestSyncsCachedWellspringFlagWhenHardwareAlreadyEnabled();
	Test12_PausedWorkerAfterFinalCheckSerializedWithMouseSwitch();
	Test13_PausedWorkerBetweenOffAndFinalCheckCancelsAfterMouseSwitch();
	Test14_D0ExitFlushesPausedWorkerWithoutDeadlock();
	Test15_SuccessfulWindowsSwitchRetiresPendingD0RetryTimer();
	Test16_QueuedStaleRetryWorkerSkippedAfterSuccessfulWindowsSwitch();
	Test17_NewInterruptTriggeredResetRunsAfterRetiredStaleRetry();
	Test18_FailedHostModeWritePreservesPendingD0Retry();
	Test19_TimedOutWorkerPausedBeforeRetryUpdateCannotRepublishPending();
	Test20_TimedOutWorkerRetryUpdateSerializedWithHostWindowsSwitch();
	Test21_D0EntryHapticTimeoutDecoupledAndRecoversWithBackoff();
	Test22_HapticRetryExhaustionStopsGracefully();
	Test23_D0ExitDrainsRunningHapticWorkerWithoutDeadlock();
	Test24_MouseModeSwitchCancelsAndDrainsHapticRetry();
	Test25_ControlPanelApplyDuringHapticRetryWindowRetiresPendingRetry();
	CleanupMockDevice();
	printf("PASSED: All 25 USB D0Entry recovery, haptic retry, requested-collection, concurrency, and D3Final teardown tests.\n");
	return 0;
}
