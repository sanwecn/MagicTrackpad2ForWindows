/*
 * Unit and concurrency tests compiling the real AmtPtpDeviceUsbUm/InputInterrupt.c
 * against minimal user-mode WDF mocks.
 *
 * Covers:
 *   1. Deterministic two-completion test with a settings reload between Completion 1
 *      entering AmtPtpServiceTouchInputInterruptType5 and acquiring InputStateLock:
 *      verifies InputSettingsGeneration cannot roll back, Completion 2's pointer-lock
 *      state is preserved, and Completion 1 consumes the current (N+1) settings.
 *   2. Deterministic ULONGLONG generation wraparound (UINT64_MAX -> 0) across a
 *      two-completion reload race.
 *   3. Multi-threaded stress test (TSan + ASan/UBSan) exercising concurrent
 *      AmtPtpServiceTouchInputInterruptType5 calls with concurrent settings reloads.
 */

#define _POSIX_C_SOURCE 200809L

#include <pthread.h>
#include <sched.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

/* -------------------------------------------------------------------------
 * Minimal Win32 / WDF types and annotations for AmtPtpDeviceUsbUm/InputInterrupt.c
 * ------------------------------------------------------------------------- */

#define _In_
#define _Out_
#define _Inout_
#define _Out_opt_
#define _In_reads_(x)
#define _IRQL_requires_(x)
#define UNREFERENCED_PARAMETER(x) ((void)(x))
#define EXTERN_C_START
#define EXTERN_C_END

typedef void VOID;
typedef void* PVOID;
typedef int BOOL;
typedef int INT;
typedef short SHORT;
typedef unsigned char BOOLEAN;
typedef unsigned char UCHAR;
typedef unsigned short USHORT;
typedef unsigned int UINT;
typedef uint8_t UINT8;
typedef uint16_t UINT16;
typedef uint32_t UINT32;
#define C_ASSERT(e) _Static_assert(e, #e)
typedef uint32_t ULONG;
typedef int32_t LONG;
typedef int32_t NTSTATUS;
typedef uint64_t ULONGLONG;
typedef int64_t LONGLONG;
typedef uint32_t USBD_STATUS;
typedef struct _LARGE_INTEGER {
	LONGLONG QuadPart;
} LARGE_INTEGER;

#define TRUE  1
#define FALSE 0

#define STATUS_SUCCESS            ((NTSTATUS)0x00000000)
#define STATUS_INVALID_PARAMETER  ((NTSTATUS)0xC000000D)
#define STATUS_NO_MORE_ENTRIES    ((NTSTATUS)0x8000001A)
#define STATUS_UNKNOWN_REVISION   ((NTSTATUS)0xC0000058)
#define STATUS_INVALID_BUFFER_SIZE ((NTSTATUS)0xC0000206)
#define NT_SUCCESS(st)            (((NTSTATUS)(st)) >= 0)

#define WDF_REL_TIMEOUT_IN_MS(ms) (-(LONGLONG)(ms) * 10000LL)

#define TRACE_LEVEL_ERROR       2
#define TRACE_LEVEL_WARNING     3
#define TRACE_LEVEL_INFORMATION 4
#define TRACE_LEVEL_VERBOSE     5
#define TRACE_DRIVER            1
#define TRACE_INPUT             2
#define TraceEvents(level, flags, ...) ((void)(level), (void)(flags))

#define RtlZeroMemory(dst, len) memset((dst), 0, (len))

/* Pull in shared protocol, decoder, and three-finger drag headers. */
#include <PtpProtocol.h>
#include <Mt2Decoder.h>
#include "../common/ThreeFingerDrag.h"

/* Minimal AppleDefinition.h types used by InputInterrupt.c */
enum TRACKPAD_TYPE {
	TYPE1,
	TYPE2,
	TYPE3,
	TYPE4,
	TYPE5
};

#define HEADER_TYPE1 (13 * sizeof(USHORT))
#define HEADER_TYPE2 (15 * sizeof(USHORT))
#define HEADER_TYPE3 (19 * sizeof(USHORT))
#define HEADER_TYPE4 (23 * sizeof(USHORT))
#define HEADER_TYPE5 ( 6 * sizeof(USHORT))

#define FSIZE_TYPE1  (14 * sizeof(USHORT))
#define FSIZE_TYPE2  (14 * sizeof(USHORT))
#define FSIZE_TYPE3  (14 * sizeof(USHORT))
#define FSIZE_TYPE4  (15 * sizeof(USHORT))
#define FSIZE_TYPE5  (9)

#define MAX_FINGERS  16
#define AMT_PTP_EMERG_RESET_MAX_RETRIES 3

struct TRACKPAD_FINGER {
	USHORT origin;
	USHORT abs_x;
	USHORT abs_y;
	USHORT rel_x;
	USHORT rel_y;
	USHORT tool_major;
	USHORT tool_minor;
	USHORT orientation;
	USHORT touch_major;
	USHORT touch_minor;
	USHORT unused[2];
	USHORT pressure;
	USHORT multi;
};

#pragma pack(push, 1)
typedef struct _PTP_CONTACT {
	UCHAR  Confidence : 1;
	UCHAR  TipSwitch : 1;
	UCHAR  ContactID : 3;
	UCHAR  Padding : 3;
	USHORT X;
	USHORT Y;
} PTP_CONTACT, *PPTP_CONTACT;

typedef struct _PTP_REPORT {
	UCHAR       ReportID;
	PTP_CONTACT Contacts[PTP_MAX_CONTACT_POINTS];
	USHORT      ScanTime;
	UCHAR       ContactCount;
	UCHAR       IsButtonClicked;
} PTP_REPORT, *PPTP_REPORT;

struct TRACKPAD_COMBINED_REPORT_TYPE5 {
	struct MOUSE_REPORT Mouse;
	struct TRACKPAD_REPORT_TYPE5 MTReport;
};
#pragma pack(pop)

struct BCM5974_PARAM {
	int snratio;
	int min;
	int max;
};

struct BCM5974_CONFIG {
	int ansi, iso, jis;
	int caps;
	int bt_ep;
	int bt_datalen;
	int tp_ep;
	enum TRACKPAD_TYPE tp_type;
	int tp_header;
	int tp_datalen;
	int tp_button;
	int tp_fsize;
	int tp_delta;
	int um_size;
	int um_req_val;
	int um_req_idx;
	int um_switch_idx;
	int um_switch_on;
	int um_switch_off;
	struct BCM5974_PARAM p;
	struct BCM5974_PARAM w;
	struct BCM5974_PARAM x;
	struct BCM5974_PARAM y;
	struct BCM5974_PARAM o;
};

/* -------------------------------------------------------------------------
 * Mock WDF objects and synchronization primitives
 * ------------------------------------------------------------------------- */

typedef struct _MOCK_WAITLOCK {
	pthread_mutex_t Mutex;
	int IsInputStateLock;
} MOCK_WAITLOCK, *WDFWAITLOCK;

typedef struct _MOCK_MEMORY {
	UCHAR Buffer[256];
	size_t Size;
} MOCK_MEMORY, *WDFMEMORY;

typedef struct _MOCK_QUEUE MOCK_QUEUE, *WDFQUEUE;

typedef struct _MOCK_REQUEST {
	MOCK_MEMORY OutputMemory;
	NTSTATUS Status;
	size_t Information;
	int Completed;
	int HeapAllocated;
	WDFQUEUE OwnerQueue;
} MOCK_REQUEST, *WDFREQUEST;

#define MOCK_QUEUE_CAPACITY 256

struct _MOCK_QUEUE {
	pthread_mutex_t Mutex;
	WDFREQUEST Items[MOCK_QUEUE_CAPACITY];
	size_t Head;
	size_t Tail;
	size_t Count;
};

typedef PVOID WDFDEVICE;
typedef PVOID WDFUSBPIPE;
typedef PVOID WDFCONTEXT;
typedef PVOID WDFTIMER;
typedef PVOID WDFWORKITEM;

typedef VOID (*PFN_WDF_USB_READER_COMPLETION_ROUTINE)(
	WDFUSBPIPE Pipe, WDFMEMORY Buffer, size_t NumBytesTransferred, WDFCONTEXT Context);
typedef BOOLEAN (*PFN_WDF_USB_READERS_FAILED)(
	WDFUSBPIPE Pipe, NTSTATUS Status, USBD_STATUS UsbdStatus);

typedef struct _WDF_USB_CONTINUOUS_READER_CONFIG {
	PFN_WDF_USB_READER_COMPLETION_ROUTINE EvtUsbTargetPipeReadComplete;
	WDFCONTEXT EvtUsbTargetPipeReadCompleteContext;
	size_t TransferLength;
	PFN_WDF_USB_READERS_FAILED EvtUsbTargetPipeReadersFailed;
} WDF_USB_CONTINUOUS_READER_CONFIG;

#define WDF_USB_CONTINUOUS_READER_CONFIG_INIT(cfg, cb, ctx, len) do { \
	memset((cfg), 0, sizeof(*(cfg))); \
	(cfg)->EvtUsbTargetPipeReadComplete = (cb); \
	(cfg)->EvtUsbTargetPipeReadCompleteContext = (ctx); \
	(cfg)->TransferLength = (len); \
} while (0)

typedef struct _PTP_SETTINGS {
	BOOL      ButtonDisabled;
	ULONG     StopPressure;
	ULONG     StopSize;
	BOOL      IgnoreButtonFinger;
	BOOL      IgnoreNearFingers;
	BOOL      PalmRejection;
	BOOL      InvertMovement;
	ULONG     FeedbackClick;
	ULONG     FeedbackRelease;
	BOOL      ThreeFingerDrag;
	ULONG     ThreeFingerDragReleaseDelayMs;
	ULONGLONG Generation;
} PTP_SETTINGS, *PPTP_SETTINGS;

typedef struct _DEVICE_CONTEXT {
	WDFUSBPIPE                   InterruptPipe;
	WDFQUEUE                     InputQueue;
	const struct BCM5974_CONFIG* DeviceInfo;
	BOOL                         IsWellspringModeOn;
	volatile LONG                IsSurfaceReportOn;
	volatile LONG                IsButtonReportOn;
	volatile LONG                SurfaceReportGeneration;
	volatile LONG                ButtonReportGeneration;
	LARGE_INTEGER                PerfCounter;

	WDFWAITLOCK                  InputStateLock;
	PTP_REPORT_AUX               PrevPtpReportAux1, PrevPtpReportAux2;
	ULONGLONG                    InputSettingsGeneration;
	UCHAR                        PrevIsButtonClicked;

	pthread_rwlock_t             SettingsLock;
	PTP_SETTINGS                 Settings;

	TFD_STATE                    ThreeFingerDragState;
	WDFWAITLOCK                  ThreeFingerDragLock;
	WDFTIMER                     ThreeFingerDragTimer;

	WDFWORKITEM                  EmergResetWorkItem;
	volatile LONG                EmergResetInProgress;
	volatile LONG                IsDeviceActive;
	volatile LONG                EmergResetRecoveryPending;
	volatile LONG                EmergResetRetryCount;
	volatile LONG                EmergResetGeneration;
	volatile LONG                EmergResetQueuedGeneration;
	volatile LONG                EmergResetQueuedFromRetry;
} DEVICE_CONTEXT, *PDEVICE_CONTEXT;

/* Forward declarations of functions from InputInterrupt.c */
VOID AmtPtpEvtUsbInterruptPipeReadComplete(WDFUSBPIPE Pipe, WDFMEMORY Buffer, size_t NumBytesTransferred, WDFCONTEXT Context);
BOOLEAN AmtPtpEvtUsbInterruptReadersFailed(WDFUSBPIPE Pipe, NTSTATUS Status, USBD_STATUS UsbdStatus);
NTSTATUS AmtPtpServiceTouchInputInterrupt(PDEVICE_CONTEXT DeviceContext, UCHAR* Buffer, size_t NumBytesTransferred);
NTSTATUS AmtPtpServiceTouchInputInterruptType5(PDEVICE_CONTEXT DeviceContext, UCHAR* Buffer, size_t NumBytesTransferred);
static inline INT AmtRawToInteger(_In_ USHORT x);

/* -------------------------------------------------------------------------
 * Test harness state & deterministic pause hook for WdfWaitLockAcquire
 * ------------------------------------------------------------------------- */

static int gFailures = 0;
static LONG gChecks = 0;

#define CHECK(cond) do { \
	__atomic_add_fetch(&gChecks, 1, __ATOMIC_RELAXED); \
	if (!(cond)) { \
		fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
		__atomic_add_fetch(&gFailures, 1, __ATOMIC_SEQ_CST); \
	} \
} while (0)

typedef struct _PAUSE_GATE {
	pthread_mutex_t Mutex;
	pthread_cond_t  Cond;
	int             Armed;
	pthread_t       TargetThread;
	int             Reached;
	int             Released;
} PAUSE_GATE;

static PAUSE_GATE gBeforeInputLockGate = { PTHREAD_MUTEX_INITIALIZER, PTHREAD_COND_INITIALIZER, 0, 0, 0, 0 };
static PAUSE_GATE gAfterInputLockReleaseGate = { PTHREAD_MUTEX_INITIALIZER, PTHREAD_COND_INITIALIZER, 0, 0, 0, 0 };
static volatile LONG gTimerStartCount = 0;
static volatile LONG gTimerStopCount = 0;
static int gDummyTimerObj = 1;

static VOID PauseGateInit(PAUSE_GATE* g)
{
	memset(g, 0, sizeof(*g));
	pthread_mutex_init(&g->Mutex, NULL);
	pthread_cond_init(&g->Cond, NULL);
}

static VOID PauseGateDestroy(PAUSE_GATE* g)
{
	pthread_cond_destroy(&g->Cond);
	pthread_mutex_destroy(&g->Mutex);
}

static VOID PauseGateDisarm(PAUSE_GATE* g)
{
	pthread_mutex_lock(&g->Mutex);
	g->Armed = 0;
	g->Released = 1;
	pthread_cond_broadcast(&g->Cond);
	pthread_mutex_unlock(&g->Mutex);
}

static VOID PauseGateWaitUntilReached(PAUSE_GATE* g)
{
	pthread_mutex_lock(&g->Mutex);
	while (!g->Reached) {
		pthread_cond_wait(&g->Cond, &g->Mutex);
	}
	pthread_mutex_unlock(&g->Mutex);
}

static VOID PauseGateRelease(PAUSE_GATE* g)
{
	pthread_mutex_lock(&g->Mutex);
	g->Released = 1;
	pthread_cond_broadcast(&g->Cond);
	pthread_mutex_unlock(&g->Mutex);
}

static VOID PauseGateHitIfTarget(PAUSE_GATE* g)
{
	pthread_mutex_lock(&g->Mutex);
	if (g->Armed && pthread_equal(pthread_self(), g->TargetThread) && !g->Reached) {
		g->Reached = 1;
		pthread_cond_broadcast(&g->Cond);
		while (!g->Released) {
			pthread_cond_wait(&g->Cond, &g->Mutex);
		}
	}
	pthread_mutex_unlock(&g->Mutex);
}

/* Mock WDF and Win32 implementations */

static LONG InterlockedCompareExchange(volatile LONG* dest, LONG exch, LONG comp)
{
	LONG expected = comp;
	__atomic_compare_exchange_n(dest, &expected, exch, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
	return expected;
}

static LONG InterlockedExchange(volatile LONG* target, LONG value)
{
	return __atomic_exchange_n(target, value, __ATOMIC_SEQ_CST);
}

static LONG InterlockedIncrement(volatile LONG* addend)
{
	return __atomic_add_fetch(addend, 1, __ATOMIC_SEQ_CST);
}

static WDFDEVICE WdfObjectContextGetObject(PVOID ctx) { return ctx; }
static PDEVICE_CONTEXT DeviceGetContext(WDFDEVICE dev) { return (PDEVICE_CONTEXT)dev; }
static WDFDEVICE WdfTimerGetParentObject(WDFTIMER timer) { return timer; }

static NTSTATUS WdfUsbTargetPipeConfigContinuousReader(WDFUSBPIPE pipe, WDF_USB_CONTINUOUS_READER_CONFIG* cfg)
{
	UNREFERENCED_PARAMETER(pipe);
	UNREFERENCED_PARAMETER(cfg);
	return STATUS_SUCCESS;
}

static VOID WdfWorkItemEnqueue(WDFWORKITEM wi) { UNREFERENCED_PARAMETER(wi); }
static BOOLEAN WdfTimerStart(WDFTIMER t, LONGLONG due)
{
	UNREFERENCED_PARAMETER(t);
	UNREFERENCED_PARAMETER(due);
	__atomic_add_fetch(&gTimerStartCount, 1, __ATOMIC_SEQ_CST);
	return TRUE;
}

static BOOLEAN WdfTimerStop(WDFTIMER t, BOOLEAN wait)
{
	UNREFERENCED_PARAMETER(t);
	UNREFERENCED_PARAMETER(wait);
	__atomic_add_fetch(&gTimerStopCount, 1, __ATOMIC_SEQ_CST);
	return TRUE;
}

static VOID WdfWaitLockAcquire(WDFWAITLOCK lock, LARGE_INTEGER* timeout)
{
	UNREFERENCED_PARAMETER(timeout);
	if (lock->IsInputStateLock) {
		/* Pause hook right before acquiring InputStateLock. */
		PauseGateHitIfTarget(&gBeforeInputLockGate);
	}
	pthread_mutex_lock(&lock->Mutex);
}

static VOID WdfWaitLockRelease(WDFWAITLOCK lock)
{
	int isInputLock = lock->IsInputStateLock;
	pthread_mutex_unlock(&lock->Mutex);
	if (isInputLock) {
		/* Pause hook right after releasing InputStateLock (before ThreeFingerDragLock). */
		PauseGateHitIfTarget(&gAfterInputLockReleaseGate);
	}
}

static VOID AmtPtpGetSettings(PDEVICE_CONTEXT DeviceContext, PPTP_SETTINGS Settings)
{
	pthread_rwlock_rdlock(&DeviceContext->SettingsLock);
	*Settings = DeviceContext->Settings;
	pthread_rwlock_unlock(&DeviceContext->SettingsLock);
}

static VOID MockQueuePush(WDFQUEUE q, WDFREQUEST req)
{
	req->OwnerQueue = q;
	pthread_mutex_lock(&q->Mutex);
	CHECK(q->Count < MOCK_QUEUE_CAPACITY);
	if (q->Count < MOCK_QUEUE_CAPACITY) {
		q->Items[q->Tail] = req;
		q->Tail = (q->Tail + 1) % MOCK_QUEUE_CAPACITY;
		q->Count++;
	}
	pthread_mutex_unlock(&q->Mutex);
}

static VOID MockQueueEnsureDepth(WDFQUEUE q, size_t minDepth)
{
	pthread_mutex_lock(&q->Mutex);
	while (q->Count < minDepth && q->Count < MOCK_QUEUE_CAPACITY) {
		MOCK_REQUEST* req = (MOCK_REQUEST*)calloc(1, sizeof(MOCK_REQUEST));
		CHECK(req != NULL);
		if (req == NULL) {
			break;
		}
		req->OutputMemory.Size = sizeof(PTP_REPORT_MT2);
		req->HeapAllocated = 1;
		req->OwnerQueue = q;
		q->Items[q->Tail] = req;
		q->Tail = (q->Tail + 1) % MOCK_QUEUE_CAPACITY;
		q->Count++;
	}
	pthread_mutex_unlock(&q->Mutex);
}

static NTSTATUS WdfIoQueueRetrieveNextRequest(WDFQUEUE q, WDFREQUEST* outReq)
{
	NTSTATUS st = STATUS_NO_MORE_ENTRIES;
	pthread_mutex_lock(&q->Mutex);
	if (q->Count > 0) {
		*outReq = q->Items[q->Head];
		q->Head = (q->Head + 1) % MOCK_QUEUE_CAPACITY;
		q->Count--;
		st = STATUS_SUCCESS;
	}
	pthread_mutex_unlock(&q->Mutex);
	return st;
}

static NTSTATUS WdfRequestRequeue(WDFREQUEST req)
{
	if (req != NULL && req->OwnerQueue != NULL) {
		WDFQUEUE q = req->OwnerQueue;
		pthread_mutex_lock(&q->Mutex);
		if (q->Count < MOCK_QUEUE_CAPACITY) {
			q->Items[q->Tail] = req;
			q->Tail = (q->Tail + 1) % MOCK_QUEUE_CAPACITY;
			q->Count++;
			pthread_mutex_unlock(&q->Mutex);
			return STATUS_SUCCESS;
		}
		pthread_mutex_unlock(&q->Mutex);
	}
	return STATUS_INVALID_PARAMETER;
}

static NTSTATUS WdfRequestRetrieveOutputMemory(WDFREQUEST req, WDFMEMORY* outMem)
{
	*outMem = &req->OutputMemory;
	return STATUS_SUCCESS;
}

static PVOID WdfMemoryGetBuffer(WDFMEMORY mem, size_t* size)
{
	if (size) {
		*size = mem->Size;
	}
	return mem->Buffer;
}

static NTSTATUS WdfMemoryCopyFromBuffer(WDFMEMORY mem, size_t offset, PVOID src, size_t len)
{
	CHECK(offset + len <= mem->Size);
	memcpy(mem->Buffer + offset, src, len);
	return STATUS_SUCCESS;
}

static VOID WdfRequestSetInformation(WDFREQUEST req, size_t info)
{
	req->Information = info;
}

static VOID WdfRequestComplete(WDFREQUEST req, NTSTATUS status)
{
	req->Status = status;
	__atomic_store_n(&req->Completed, 1, __ATOMIC_RELEASE);
	if (req->HeapAllocated) {
		free(req);
	}
}

static BOOL QueryPerformanceFrequency(LARGE_INTEGER* freq)
{
	freq->QuadPart = 10000000LL;
	return TRUE;
}

static BOOL QueryPerformanceCounter(LARGE_INTEGER* counter)
{
	struct timespec ts;
	clock_gettime(CLOCK_MONOTONIC, &ts);
	counter->QuadPart = (LONGLONG)ts.tv_sec * 10000000LL + (LONGLONG)(ts.tv_nsec / 100);
	return TRUE;
}

static ULONGLONG GetTickCount64(VOID)
{
	struct timespec ts;
	clock_gettime(CLOCK_MONOTONIC, &ts);
	return (ULONGLONG)ts.tv_sec * 1000ULL + (ULONGLONG)(ts.tv_nsec / 1000000);
}

/* Compile the real production AmtPtpDeviceUsbUm/InputInterrupt.c! */
#include "../AmtPtpDeviceUsbUm/InputInterrupt.c"

/* -------------------------------------------------------------------------
 * Helpers for building MT2 TYPE5 USB combined reports
 * ------------------------------------------------------------------------- */

static const struct BCM5974_CONFIG gMt2Config = {
	.tp_type   = TYPE5,
	.tp_header = HEADER_TYPE5,
	.tp_fsize  = FSIZE_TYPE5,
	.x         = { 250, -3678, 3934 },
	.y         = { 250, -2478, 2587 },
};

static VOID InitMockDevice(
	PDEVICE_CONTEXT ctx,
	MOCK_QUEUE* queue,
	MOCK_WAITLOCK* inputLock,
	MOCK_WAITLOCK* tfdLock)
{
	memset(ctx, 0, sizeof(*ctx));
	memset(queue, 0, sizeof(*queue));
	memset(inputLock, 0, sizeof(*inputLock));
	memset(tfdLock, 0, sizeof(*tfdLock));

	pthread_mutex_init(&queue->Mutex, NULL);
	pthread_mutex_init(&inputLock->Mutex, NULL);
	inputLock->IsInputStateLock = 1;
	pthread_mutex_init(&tfdLock->Mutex, NULL);
	pthread_rwlock_init(&ctx->SettingsLock, NULL);

	ctx->DeviceInfo = &gMt2Config;
	ctx->InputQueue = queue;
	ctx->InputStateLock = inputLock;
	ctx->ThreeFingerDragLock = tfdLock;
	ctx->ThreeFingerDragTimer = &gDummyTimerObj;
	ctx->IsWellspringModeOn = TRUE;
	InterlockedExchange(&ctx->IsSurfaceReportOn, TRUE);
	InterlockedExchange(&ctx->IsButtonReportOn, TRUE);
	InterlockedExchange(&ctx->SurfaceReportGeneration, 0);
	InterlockedExchange(&ctx->ButtonReportGeneration, 0);
	ctx->PrevPtpReportAux1.Id = (UINT32)-1;
	ctx->PrevPtpReportAux2.Id = (UINT32)-1;
	TfdInit(&ctx->ThreeFingerDragState);

	ctx->Settings.StopPressure = 10;
	ctx->Settings.StopSize = 0xffffffffUL;
	ctx->Settings.IgnoreNearFingers = TRUE;
	ctx->Settings.ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
	ctx->Settings.Generation = 1;
	ctx->InputSettingsGeneration = 1;
}

static VOID DestroyMockDevice(
	PDEVICE_CONTEXT ctx,
	MOCK_QUEUE* queue,
	MOCK_WAITLOCK* inputLock,
	MOCK_WAITLOCK* tfdLock)
{
	pthread_rwlock_destroy(&ctx->SettingsLock);
	pthread_mutex_destroy(&tfdLock->Mutex);
	pthread_mutex_destroy(&inputLock->Mutex);
	pthread_mutex_destroy(&queue->Mutex);
}

static VOID InitMockRequest(MOCK_REQUEST* req)
{
	memset(req, 0, sizeof(*req));
	req->OutputMemory.Size = sizeof(PTP_REPORT_MT2);
}

static size_t BuildSingleFingerCombinedReport(
	UCHAR* buf,
	UCHAR button,
	UCHAR fingerId,
	INT rawX,
	INT rawY,
	UCHAR pressure,
	UCHAR state)
{
	struct TRACKPAD_COMBINED_REPORT_TYPE5* full = (struct TRACKPAD_COMBINED_REPORT_TYPE5*)buf;
	struct TRACKPAD_FINGER_TYPE5* f;

	memset(buf, 0, sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5) + sizeof(struct TRACKPAD_FINGER_TYPE5));
	full->MTReport.ReportId = 0x31;
	full->MTReport.Button = button;
	full->MTReport.TimestampLow = 1;
	full->MTReport.TimestampHigh = 0;

	f = &full->MTReport.Fingers[0];
	f->AbsoluteX = rawX;
	f->AbsoluteY = rawY;
	f->TouchMajor = 14;
	f->TouchMinor = 12;
	f->Size = 10;
	f->Pressure = pressure;
	f->Id = fingerId;
	f->State = state;
	f->Orientation = 4;
	f->Finger = 2;

	/*
	 * AmtPtpServiceTouchInputInterruptType5 computes:
	 *   raw_n = (NumBytesTransferred - sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5))
	 *           / sizeof(struct TRACKPAD_FINGER_TYPE5)
	 * Pass sizeof(TRACKPAD_COMBINED_REPORT_TYPE5) + 1 * sizeof(TRACKPAD_FINGER_TYPE5)
	 * so raw_n == 1.
	 */
	return sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5) + sizeof(struct TRACKPAD_FINGER_TYPE5);
}

static size_t BuildMultiFingerCombinedReport(
	UCHAR* buf,
	UCHAR button,
	UINT timestamp,
	size_t fingerCount,
	const INT* rawX,
	const INT* rawY,
	const UCHAR* fingerIds)
{
	struct TRACKPAD_COMBINED_REPORT_TYPE5* full = (struct TRACKPAD_COMBINED_REPORT_TYPE5*)buf;
	size_t totalSize = sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5) + fingerCount * sizeof(struct TRACKPAD_FINGER_TYPE5);

	memset(buf, 0, totalSize);
	full->MTReport.ReportId = 0x31;
	full->MTReport.Button = button;
	full->MTReport.TimestampLow = timestamp & 0x1F;
	full->MTReport.TimestampHigh = (timestamp >> 5) & 0x1FFF;

	for (size_t i = 0; i < fingerCount; i++) {
		struct TRACKPAD_FINGER_TYPE5* f = &full->MTReport.Fingers[i];
		f->AbsoluteX = rawX[i];
		f->AbsoluteY = rawY[i];
		f->TouchMajor = 14;
		f->TouchMinor = 12;
		f->Size = 10;
		f->Pressure = 30;
		f->Id = fingerIds[i];
		f->State = 4;
		f->Orientation = 4;
		f->Finger = 2;
	}

	return totalSize;
}

/* Mirrors AmtPtpSetFeatures(REPORTID_FUNCSWITCH) in AmtPtpDeviceUsbUm/Hid.c. */
static VOID SimulateFuncSwitch(
	PDEVICE_CONTEXT ctx,
	BOOLEAN buttonReportOn,
	BOOLEAN surfaceReportOn)
{
	InterlockedExchange(&ctx->IsButtonReportOn, buttonReportOn ? TRUE : FALSE);
	if (!buttonReportOn) {
		InterlockedIncrement(&ctx->ButtonReportGeneration);
	}
	InterlockedExchange(&ctx->IsSurfaceReportOn, surfaceReportOn ? TRUE : FALSE);
	if (!surfaceReportOn) {
		InterlockedIncrement(&ctx->SurfaceReportGeneration);
		AmtPtpResetThreeFingerDrag(ctx);
	}
}

/* -------------------------------------------------------------------------
 * Test 1: Deterministic two-completion test with reload between entry and lock
 * ------------------------------------------------------------------------- */

typedef struct _SINGLE_COMPLETION_ARGS {
	PDEVICE_CONTEXT Ctx;
	UCHAR           Packet[128];
	size_t          PacketLen;
	NTSTATUS        Result;
} SINGLE_COMPLETION_ARGS;

static void* RunSingleCompletion(void* arg)
{
	SINGLE_COMPLETION_ARGS* a = (SINGLE_COMPLETION_ARGS*)arg;
	a->Result = AmtPtpServiceTouchInputInterruptType5(a->Ctx, a->Packet, a->PacketLen);
	return NULL;
}

static VOID TestDeterministicTwoCompletionReloadNoRollback(VOID)
{
	DEVICE_CONTEXT ctx;
	MOCK_QUEUE queue;
	MOCK_WAITLOCK inputLock, tfdLock;
	MOCK_REQUEST req1, req2;
	SINGLE_COMPLETION_ARGS comp1Args, comp2Args;
	pthread_t t1;
	PTP_REPORT_MT2 out1, out2;
	USHORT expectedLockedX, expectedLockedY;

	InitMockDevice(&ctx, &queue, &inputLock, &tfdLock);
	PauseGateInit(&gBeforeInputLockGate);

	/* Start at generation N = 1 with StopPressure = 10. */
	ctx.Settings.StopPressure = 10;
	ctx.Settings.Generation = 1;
	ctx.InputSettingsGeneration = 1;

	/* Enqueue two upstream PTP requests (one for Completion 1, one for Completion 2). */
	InitMockRequest(&req1);
	InitMockRequest(&req2);
	MockQueuePush(&queue, &req1);
	MockQueuePush(&queue, &req2);

	/*
	 * Completion 1 carries finger Id=3 at (900, 800) with Pressure=15.
	 * Under stale gen 1 (StopPressure=10), Pressure=15 > 10 would NOT lock.
	 * Under current gen 2 (StopPressure=20), Pressure=15 <= 20 MUST lock to
	 * Completion 2's saved coordinates (500, 400).
	 */
	memset(&comp1Args, 0, sizeof(comp1Args));
	comp1Args.Ctx = &ctx;
	comp1Args.PacketLen = BuildSingleFingerCombinedReport(
		comp1Args.Packet, 0, 3, 900, 800, 15, 4);

	/* Arm pause gate for Completion 1 right before WdfWaitLockAcquire(InputStateLock). */
	pthread_mutex_lock(&gBeforeInputLockGate.Mutex);
	gBeforeInputLockGate.Armed = 1;
	gBeforeInputLockGate.Reached = 0;
	gBeforeInputLockGate.Released = 0;
	CHECK(pthread_create(&t1, NULL, RunSingleCompletion, &comp1Args) == 0);
	gBeforeInputLockGate.TargetThread = t1;
	pthread_mutex_unlock(&gBeforeInputLockGate.Mutex);

	/* Wait deterministically until Completion 1 is paused before InputStateLock. */
	PauseGateWaitUntilReached(&gBeforeInputLockGate);

	/* While Completion 1 is paused, reload settings to generation N+1 = 2 (StopPressure = 20). */
	pthread_rwlock_wrlock(&ctx.SettingsLock);
	ctx.Settings.StopPressure = 20;
	ctx.Settings.Generation = 2;
	pthread_rwlock_unlock(&ctx.SettingsLock);

	/*
	 * Now run Completion 2 to completion under generation 2:
	 * Finger Id=3 at (500, 400) with Pressure=25 (> 20) and Button=1.
	 * This advances InputSettingsGeneration to 2 and populates PrevPtpReportAux1.
	 */
	memset(&comp2Args, 0, sizeof(comp2Args));
	comp2Args.Ctx = &ctx;
	comp2Args.PacketLen = BuildSingleFingerCombinedReport(
		comp2Args.Packet, 1, 3, 500, 400, 25, 4);
	comp2Args.Result = AmtPtpServiceTouchInputInterruptType5(
		comp2Args.Ctx, comp2Args.Packet, comp2Args.PacketLen);
	CHECK(NT_SUCCESS(comp2Args.Result));

	/* Verify state established by Completion 2 before releasing Completion 1. */
	expectedLockedX = (USHORT)(500 - gMt2Config.x.min);
	expectedLockedY = (USHORT)(-400 - gMt2Config.y.min);
	CHECK(ctx.InputSettingsGeneration == 2);
	CHECK(ctx.PrevPtpReportAux1.Id == 3);
	CHECK(ctx.PrevPtpReportAux1.TipSwitch == 1);
	CHECK(ctx.PrevPtpReportAux1.X == expectedLockedX);
	CHECK(ctx.PrevPtpReportAux1.Y == expectedLockedY);
	CHECK(ctx.PrevIsButtonClicked == 1);

	/* Release Completion 1 and wait for it to finish. */
	PauseGateRelease(&gBeforeInputLockGate);
	CHECK(pthread_join(t1, NULL) == 0);
	CHECK(NT_SUCCESS(comp1Args.Result));
	PauseGateDisarm(&gBeforeInputLockGate);

	/*
	 * Verify NO rollback occurred:
	 *  - InputSettingsGeneration remains 2 (not rolled back to 1)
	 *  - PrevPtpReportAux1 was NOT cleared; instead Completion 1 locked it (MSB set)
	 *  - Completion 1's output report used Completion 2's locked X/Y under gen 2's StopPressure=20
	 */
	CHECK(ctx.InputSettingsGeneration == 2);
	CHECK(ctx.PrevPtpReportAux1.Id == AmtPtpMt2SetMsb(3));
	CHECK(ctx.PrevPtpReportAux1.TipSwitch == 1);
	CHECK(ctx.PrevPtpReportAux1.X == expectedLockedX);
	CHECK(ctx.PrevPtpReportAux1.Y == expectedLockedY);

	CHECK(__atomic_load_n(&req1.Completed, __ATOMIC_ACQUIRE) == 1);
	CHECK(__atomic_load_n(&req2.Completed, __ATOMIC_ACQUIRE) == 1);
	memcpy(&out1, req1.OutputMemory.Buffer, sizeof(out1));
	memcpy(&out2, req2.OutputMemory.Buffer, sizeof(out2));
	CHECK(out1.ContactCount == 1);
	CHECK(out1.Contacts[0].X == expectedLockedX);
	CHECK(out1.Contacts[0].Y == expectedLockedY);
	CHECK(out2.ContactCount == 1);
	CHECK(out2.Contacts[0].X == expectedLockedX);
	CHECK(out2.Contacts[0].Y == expectedLockedY);

	PauseGateDestroy(&gBeforeInputLockGate);
	DestroyMockDevice(&ctx, &queue, &inputLock, &tfdLock);
	printf("PASS: TestDeterministicTwoCompletionReloadNoRollback\n");
}

/* -------------------------------------------------------------------------
 * Test 2: Deterministic wraparound (UINT64_MAX -> 0) across two completions
 * ------------------------------------------------------------------------- */

static VOID TestDeterministicGenerationWraparound(VOID)
{
	DEVICE_CONTEXT ctx;
	MOCK_QUEUE queue;
	MOCK_WAITLOCK inputLock, tfdLock;
	MOCK_REQUEST req1, req2;
	SINGLE_COMPLETION_ARGS comp1Args, comp2Args;
	pthread_t t1;
	PTP_REPORT_MT2 out1, out2;

	InitMockDevice(&ctx, &queue, &inputLock, &tfdLock);
	PauseGateInit(&gBeforeInputLockGate);

	/* Position generation at UINT64_MAX with prior decoder state. */
	ctx.Settings.ButtonDisabled = FALSE;
	ctx.Settings.StopPressure = 0xffffffffUL;
	ctx.Settings.Generation = UINT64_MAX;
	ctx.InputSettingsGeneration = UINT64_MAX;
	ctx.PrevPtpReportAux1.Id = AmtPtpMt2SetMsb(5);
	ctx.PrevPtpReportAux1.TipSwitch = 1;
	ctx.PrevIsButtonClicked = 1;

	InitMockRequest(&req1);
	InitMockRequest(&req2);
	MockQueuePush(&queue, &req1);
	MockQueuePush(&queue, &req2);

	/* Completion 1: finger Id=7 with physical Button=1. */
	memset(&comp1Args, 0, sizeof(comp1Args));
	comp1Args.Ctx = &ctx;
	comp1Args.PacketLen = BuildSingleFingerCombinedReport(
		comp1Args.Packet, 1, 7, 200, 100, 20, 4);

	pthread_mutex_lock(&gBeforeInputLockGate.Mutex);
	gBeforeInputLockGate.Armed = 1;
	gBeforeInputLockGate.Reached = 0;
	gBeforeInputLockGate.Released = 0;
	CHECK(pthread_create(&t1, NULL, RunSingleCompletion, &comp1Args) == 0);
	gBeforeInputLockGate.TargetThread = t1;
	pthread_mutex_unlock(&gBeforeInputLockGate.Mutex);

	PauseGateWaitUntilReached(&gBeforeInputLockGate);

	/* Reload wraps generation UINT64_MAX -> 0 and enables ButtonDisabled. */
	pthread_rwlock_wrlock(&ctx.SettingsLock);
	ctx.Settings.ButtonDisabled = TRUE;
	ctx.Settings.Generation = ctx.Settings.Generation + 1; /* wraps to 0 */
	pthread_rwlock_unlock(&ctx.SettingsLock);
	CHECK(ctx.Settings.Generation == 0ULL);

	/* Completion 2 runs under wrapped generation 0. */
	memset(&comp2Args, 0, sizeof(comp2Args));
	comp2Args.Ctx = &ctx;
	comp2Args.PacketLen = BuildSingleFingerCombinedReport(
		comp2Args.Packet, 1, 7, 100, 100, 20, 4);
	comp2Args.Result = AmtPtpServiceTouchInputInterruptType5(
		comp2Args.Ctx, comp2Args.Packet, comp2Args.PacketLen);
	CHECK(NT_SUCCESS(comp2Args.Result));

	/* Generation 0 must have cleared old Id=5, installed Id=7, and masked button. */
	CHECK(ctx.InputSettingsGeneration == 0ULL);
	CHECK(ctx.PrevPtpReportAux1.Id == 7);
	CHECK(ctx.PrevIsButtonClicked == 0);

	/* Release Completion 1. */
	PauseGateRelease(&gBeforeInputLockGate);
	CHECK(pthread_join(t1, NULL) == 0);
	CHECK(NT_SUCCESS(comp1Args.Result));
	PauseGateDisarm(&gBeforeInputLockGate);

	/* Verify generation stays 0 (no rollback to UINT64_MAX) and ButtonDisabled=TRUE applied. */
	CHECK(ctx.InputSettingsGeneration == 0ULL);
	CHECK(ctx.PrevPtpReportAux1.Id == 7);
	CHECK(ctx.PrevIsButtonClicked == 0);

	memcpy(&out1, req1.OutputMemory.Buffer, sizeof(out1));
	memcpy(&out2, req2.OutputMemory.Buffer, sizeof(out2));
	CHECK(out1.IsButtonClicked == 0);
	CHECK(out2.IsButtonClicked == 0);

	PauseGateDestroy(&gBeforeInputLockGate);
	DestroyMockDevice(&ctx, &queue, &inputLock, &tfdLock);
	printf("PASS: TestDeterministicGenerationWraparound\n");
}

/* -------------------------------------------------------------------------
 * Test 3: Multi-threaded TSan / ASan stress test on real InputInterrupt.c
 * ------------------------------------------------------------------------- */

typedef struct _STRESS_STATE {
	DEVICE_CONTEXT Ctx;
	MOCK_QUEUE     Queue;
	MOCK_WAITLOCK  InputLock;
	MOCK_WAITLOCK  TfdLock;
	volatile LONG  StopFlag;
} STRESS_STATE;

typedef struct _STRESS_WORKER_ARGS {
	STRESS_STATE* State;
	ULONG         WorkerId;
} STRESS_WORKER_ARGS;

static void* StressReloaderThread(void* arg)
{
	STRESS_STATE* st = (STRESS_STATE*)arg;
	ULONG iter = 0;

	while (__atomic_load_n(&st->StopFlag, __ATOMIC_ACQUIRE) == 0) {
		pthread_rwlock_wrlock(&st->Ctx.SettingsLock);
		st->Ctx.Settings.ButtonDisabled = (iter & 1) ? TRUE : FALSE;
		st->Ctx.Settings.StopPressure = (iter & 1) ? 25 : 10;
		st->Ctx.Settings.StopSize = (iter & 1) ? 18 : 8;
		st->Ctx.Settings.IgnoreButtonFinger = (iter & 1) ? TRUE : FALSE;
		st->Ctx.Settings.IgnoreNearFingers = (iter & 1) ? FALSE : TRUE;
		st->Ctx.Settings.PalmRejection = (iter & 1) ? TRUE : FALSE;
		st->Ctx.Settings.InvertMovement = (iter & 1) ? TRUE : FALSE;
		st->Ctx.Settings.Generation++;
		pthread_rwlock_unlock(&st->Ctx.SettingsLock);
		iter++;
		if ((iter & 63) == 0) {
			sched_yield();
		}
	}
	return NULL;
}

static void* StressInterruptWorker(void* arg)
{
	STRESS_WORKER_ARGS* a = (STRESS_WORKER_ARGS*)arg;
	STRESS_STATE* st = a->State;
	UCHAR pkt[128];

	for (ULONG i = 0; i < 1500; i++) {
		MOCK_REQUEST* req = (MOCK_REQUEST*)calloc(1, sizeof(MOCK_REQUEST));
		CHECK(req != NULL);
		req->OutputMemory.Size = sizeof(PTP_REPORT_MT2);
		req->HeapAllocated = 1;
		MockQueuePush(&st->Queue, req);

		size_t pktLen = BuildSingleFingerCombinedReport(
			pkt,
			(UCHAR)((i + a->WorkerId) & 1),
			(UCHAR)((i + a->WorkerId) & 3),
			(INT)(-1000 + (INT)((i * 37 + a->WorkerId * 13) % 3000)),
			(INT)(-1000 + (INT)((i * 29 + a->WorkerId * 17) % 2500)),
			(UCHAR)(5 + ((i * 5 + a->WorkerId * 3) % 35)),
			(UCHAR)(2 + ((i + a->WorkerId) % 5))
		);

		NTSTATUS status = AmtPtpServiceTouchInputInterruptType5(&st->Ctx, pkt, pktLen);
		CHECK(NT_SUCCESS(status));
	}
	return NULL;
}

static VOID TestConcurrentUsbInterruptType5Stress(VOID)
{
	STRESS_STATE st;
	pthread_t reloader;
	pthread_t workers[4];
	STRESS_WORKER_ARGS args[4];
	WDFREQUEST rem = NULL;

	memset(&st, 0, sizeof(st));
	InitMockDevice(&st.Ctx, &st.Queue, &st.InputLock, &st.TfdLock);
	PauseGateInit(&gBeforeInputLockGate);

	/*
	 * Each worker pushes its own request and retrieves one from the shared queue.
	 * Track allocations in a simple array? Since workers run 4 * 1500 = 6000 requests
	 * and each call consumes 1 request, we can instead use a fixed pool so every
	 * request is cleanly freed at the end without leaks under ASan.
	 */
	CHECK(pthread_create(&reloader, NULL, StressReloaderThread, &st) == 0);
	for (ULONG i = 0; i < 4; i++) {
		args[i].State = &st;
		args[i].WorkerId = i;
		CHECK(pthread_create(&workers[i], NULL, StressInterruptWorker, &args[i]) == 0);
	}
	for (ULONG i = 0; i < 4; i++) {
		CHECK(pthread_join(workers[i], NULL) == 0);
	}
	__atomic_store_n(&st.StopFlag, 1, __ATOMIC_RELEASE);
	CHECK(pthread_join(reloader, NULL) == 0);

	while (NT_SUCCESS(WdfIoQueueRetrieveNextRequest(&st.Queue, &rem))) {
		free(rem);
	}

	/* Verify generation advanced monotonically and never exceeded published generation. */
	pthread_rwlock_rdlock(&st.Ctx.SettingsLock);
	CHECK((LONGLONG)(st.Ctx.Settings.Generation - st.Ctx.InputSettingsGeneration) >= 0);
	pthread_rwlock_unlock(&st.Ctx.SettingsLock);

	PauseGateDestroy(&gBeforeInputLockGate);
	DestroyMockDevice(&st.Ctx, &st.Queue, &st.InputLock, &st.TfdLock);
	printf("PASS: TestConcurrentUsbInterruptType5Stress\n");
}

/* -------------------------------------------------------------------------
 * Test 4: Deterministic REPORTID_FUNCSWITCH surface-off & ABA race tests
 * ------------------------------------------------------------------------- */

static VOID TestDeterministicFuncSwitchSurfaceOffRace(VOID)
{
	const INT xs[3] = { -2678, -2478, -2278 };
	const INT ys[3] = { -1479, -1479, -1479 };
	const INT xsMoved[3] = { -2578, -2378, -2178 };
	const UCHAR ids[3] = { 1, 2, 3 };

	/*
	 * Subtest A: 3-finger frame paused right after InputStateLock release
	 * (after sampling Surface=TRUE and decoding 3 contacts). Concurrent
	 * REPORTID_FUNCSWITCH(Button=1, Surface=0) resets TFD and bumps
	 * SurfaceReportGeneration. Resumed frame must suppress contacts, must
	 * NOT arm TFD, and must NOT start ThreeFingerDragTimer.
	 */
	{
		DEVICE_CONTEXT ctx;
		MOCK_QUEUE queue;
		MOCK_WAITLOCK inputLock, tfdLock;
		MOCK_REQUEST req1, req2;
		SINGLE_COMPLETION_ARGS compArgs;
		pthread_t t1;
		PTP_REPORT_MT2 out;
		LONG timerStartsBefore;

		InitMockDevice(&ctx, &queue, &inputLock, &tfdLock);
		PauseGateInit(&gBeforeInputLockGate);
		PauseGateInit(&gAfterInputLockReleaseGate);
		ctx.Settings.ThreeFingerDrag = TRUE;

		InitMockRequest(&req1);
		MockQueuePush(&queue, &req1);

		memset(&compArgs, 0, sizeof(compArgs));
		compArgs.Ctx = &ctx;
		compArgs.PacketLen = BuildMultiFingerCombinedReport(
			compArgs.Packet, 0, 0x100, 3, xs, ys, ids);

		timerStartsBefore = __atomic_load_n(&gTimerStartCount, __ATOMIC_SEQ_CST);

		pthread_mutex_lock(&gAfterInputLockReleaseGate.Mutex);
		gAfterInputLockReleaseGate.Armed = 1;
		gAfterInputLockReleaseGate.Reached = 0;
		gAfterInputLockReleaseGate.Released = 0;
		CHECK(pthread_create(&t1, NULL, RunSingleCompletion, &compArgs) == 0);
		gAfterInputLockReleaseGate.TargetThread = t1;
		pthread_mutex_unlock(&gAfterInputLockReleaseGate.Mutex);

		PauseGateWaitUntilReached(&gAfterInputLockReleaseGate);

		SimulateFuncSwitch(&ctx, TRUE, FALSE);
		CHECK(InterlockedCompareExchange(&ctx.IsSurfaceReportOn, 0, 0) == FALSE);
		CHECK(InterlockedCompareExchange(&ctx.SurfaceReportGeneration, 0, 0) == 1);
		CHECK(ctx.ThreeFingerDragState.Phase == TFD_STATE_IDLE);

		PauseGateRelease(&gAfterInputLockReleaseGate);
		CHECK(pthread_join(t1, NULL) == 0);
		CHECK(NT_SUCCESS(compArgs.Result));
		PauseGateDisarm(&gAfterInputLockReleaseGate);

		CHECK(ctx.ThreeFingerDragState.Phase == TFD_STATE_IDLE);
		CHECK(__atomic_load_n(&gTimerStartCount, __ATOMIC_SEQ_CST) == timerStartsBefore);
		CHECK(__atomic_load_n(&req1.Completed, __ATOMIC_ACQUIRE) == 1);
		memcpy(&out, req1.OutputMemory.Buffer, sizeof(out));
		CHECK(out.ContactCount == 0);
		CHECK(out.IsButtonClicked == 0);

		/* Re-enable surface and confirm a fresh 1-finger frame decodes cleanly. */
		SimulateFuncSwitch(&ctx, TRUE, TRUE);
		InitMockRequest(&req2);
		MockQueuePush(&queue, &req2);
		UCHAR pkt[128];
		size_t pktLen = BuildSingleFingerCombinedReport(pkt, 0, 5, -1278, -879, 30, 4);
		CHECK(NT_SUCCESS(AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, pktLen)));
		memcpy(&out, req2.OutputMemory.Buffer, sizeof(out));
		CHECK(out.ContactCount == 1);
		CHECK(out.IsButtonClicked == 0);

		PauseGateDestroy(&gAfterInputLockReleaseGate);
		PauseGateDestroy(&gBeforeInputLockGate);
		DestroyMockDevice(&ctx, &queue, &inputLock, &tfdLock);
	}

	/*
	 * Subtest B: Active DRAGGING -> lift frame (which would normally start
	 * ThreeFingerDragTimer) paused after InputStateLock release. Concurrent
	 * Surface=0 resets TFD and delivers pending release. Resumed lift frame
	 * must NOT re-arm ThreeFingerDragTimer or leave TFD non-IDLE.
	 */
	{
		DEVICE_CONTEXT ctx;
		MOCK_QUEUE queue;
		MOCK_WAITLOCK inputLock, tfdLock;
		MOCK_REQUEST reqArm, reqDrag, reqLift, reqResetRelease;
		SINGLE_COMPLETION_ARGS liftArgs;
		pthread_t t1;
		UCHAR pkt[128];
		size_t pktLen;
		LONG timerStartsBefore;

		InitMockDevice(&ctx, &queue, &inputLock, &tfdLock);
		PauseGateInit(&gBeforeInputLockGate);
		PauseGateInit(&gAfterInputLockReleaseGate);
		ctx.Settings.ThreeFingerDrag = TRUE;

		/* Frame 1: 3 fingers down -> ARMED */
		InitMockRequest(&reqArm);
		MockQueuePush(&queue, &reqArm);
		pktLen = BuildMultiFingerCombinedReport(pkt, 0, 0x100, 3, xs, ys, ids);
		CHECK(NT_SUCCESS(AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, pktLen)));
		CHECK(ctx.ThreeFingerDragState.Phase == TFD_STATE_ARMED);

		/* Frame 2: 3 fingers move -> DRAGGING */
		InitMockRequest(&reqDrag);
		MockQueuePush(&queue, &reqDrag);
		pktLen = BuildMultiFingerCombinedReport(pkt, 0, 0x110, 3, xsMoved, ys, ids);
		CHECK(NT_SUCCESS(AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, pktLen)));
		CHECK(ctx.ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);

		/* Frame 3: 0-finger lift paused after InputStateLock release */
		InitMockRequest(&reqLift);
		InitMockRequest(&reqResetRelease);
		MockQueuePush(&queue, &reqLift);
		MockQueuePush(&queue, &reqResetRelease);

		memset(&liftArgs, 0, sizeof(liftArgs));
		liftArgs.Ctx = &ctx;
		liftArgs.PacketLen = BuildMultiFingerCombinedReport(
			liftArgs.Packet, 0, 0x120, 0, NULL, NULL, NULL);

		timerStartsBefore = __atomic_load_n(&gTimerStartCount, __ATOMIC_SEQ_CST);

		pthread_mutex_lock(&gAfterInputLockReleaseGate.Mutex);
		gAfterInputLockReleaseGate.Armed = 1;
		gAfterInputLockReleaseGate.Reached = 0;
		gAfterInputLockReleaseGate.Released = 0;
		CHECK(pthread_create(&t1, NULL, RunSingleCompletion, &liftArgs) == 0);
		gAfterInputLockReleaseGate.TargetThread = t1;
		pthread_mutex_unlock(&gAfterInputLockReleaseGate.Mutex);

		PauseGateWaitUntilReached(&gAfterInputLockReleaseGate);

		/* Surface-off resets TFD and delivers button-up release using reqResetRelease */
		SimulateFuncSwitch(&ctx, TRUE, FALSE);
		CHECK(ctx.ThreeFingerDragState.Phase == TFD_STATE_IDLE);

		PauseGateRelease(&gAfterInputLockReleaseGate);
		CHECK(pthread_join(t1, NULL) == 0);
		CHECK(NT_SUCCESS(liftArgs.Result));
		PauseGateDisarm(&gAfterInputLockReleaseGate);

		CHECK(ctx.ThreeFingerDragState.Phase == TFD_STATE_IDLE);
		CHECK(__atomic_load_n(&gTimerStartCount, __ATOMIC_SEQ_CST) == timerStartsBefore);

		PauseGateDestroy(&gAfterInputLockReleaseGate);
		PauseGateDestroy(&gBeforeInputLockGate);
		DestroyMockDevice(&ctx, &queue, &inputLock, &tfdLock);
	}

	/*
	 * Subtest C (ABA): Surface turns OFF then back ON while a 3-finger frame
	 * is paused after InputStateLock release. SurfaceReportGeneration must
	 * still suppress the stale frame and keep TFD IDLE; subsequent 3-finger
	 * frames must arm and drag cleanly.
	 */
	{
		DEVICE_CONTEXT ctx;
		MOCK_QUEUE queue;
		MOCK_WAITLOCK inputLock, tfdLock;
		MOCK_REQUEST req1, req2, req3;
		SINGLE_COMPLETION_ARGS compArgs;
		pthread_t t1;
		PTP_REPORT_MT2 out;
		UCHAR pkt[128];
		size_t pktLen;

		InitMockDevice(&ctx, &queue, &inputLock, &tfdLock);
		PauseGateInit(&gBeforeInputLockGate);
		PauseGateInit(&gAfterInputLockReleaseGate);
		ctx.Settings.ThreeFingerDrag = TRUE;

		InitMockRequest(&req1);
		MockQueuePush(&queue, &req1);

		memset(&compArgs, 0, sizeof(compArgs));
		compArgs.Ctx = &ctx;
		compArgs.PacketLen = BuildMultiFingerCombinedReport(
			compArgs.Packet, 0, 0x100, 3, xs, ys, ids);

		pthread_mutex_lock(&gAfterInputLockReleaseGate.Mutex);
		gAfterInputLockReleaseGate.Armed = 1;
		gAfterInputLockReleaseGate.Reached = 0;
		gAfterInputLockReleaseGate.Released = 0;
		CHECK(pthread_create(&t1, NULL, RunSingleCompletion, &compArgs) == 0);
		gAfterInputLockReleaseGate.TargetThread = t1;
		pthread_mutex_unlock(&gAfterInputLockReleaseGate.Mutex);

		PauseGateWaitUntilReached(&gAfterInputLockReleaseGate);

		/* ABA: OFF -> ON */
		SimulateFuncSwitch(&ctx, TRUE, FALSE);
		SimulateFuncSwitch(&ctx, TRUE, TRUE);
		CHECK(InterlockedCompareExchange(&ctx.IsSurfaceReportOn, 0, 0) == TRUE);
		CHECK(InterlockedCompareExchange(&ctx.SurfaceReportGeneration, 0, 0) == 1);

		PauseGateRelease(&gAfterInputLockReleaseGate);
		CHECK(pthread_join(t1, NULL) == 0);
		CHECK(NT_SUCCESS(compArgs.Result));
		PauseGateDisarm(&gAfterInputLockReleaseGate);

		CHECK(ctx.ThreeFingerDragState.Phase == TFD_STATE_IDLE);
		memcpy(&out, req1.OutputMemory.Buffer, sizeof(out));
		CHECK(out.ContactCount == 0);

		/* Fresh 3-finger gesture after re-enable arms and drags cleanly */
		InitMockRequest(&req2);
		MockQueuePush(&queue, &req2);
		pktLen = BuildMultiFingerCombinedReport(pkt, 0, 0x200, 3, xs, ys, ids);
		CHECK(NT_SUCCESS(AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, pktLen)));
		CHECK(ctx.ThreeFingerDragState.Phase == TFD_STATE_ARMED);

		InitMockRequest(&req3);
		MockQueuePush(&queue, &req3);
		pktLen = BuildMultiFingerCombinedReport(pkt, 0, 0x210, 3, xsMoved, ys, ids);
		CHECK(NT_SUCCESS(AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, pktLen)));
		CHECK(ctx.ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);
		memcpy(&out, req3.OutputMemory.Buffer, sizeof(out));
		CHECK(out.IsButtonClicked == 1);
		CHECK(out.ContactCount == 1);

		PauseGateDestroy(&gAfterInputLockReleaseGate);
		PauseGateDestroy(&gBeforeInputLockGate);
		DestroyMockDevice(&ctx, &queue, &inputLock, &tfdLock);
	}

	printf("PASS: TestDeterministicFuncSwitchSurfaceOffRace\n");
}

/* -------------------------------------------------------------------------
 * Test 5: Deterministic REPORTID_FUNCSWITCH button-off & ABA race tests
 *         (covering both full mode and button-only mode)
 * ------------------------------------------------------------------------- */

static VOID TestDeterministicFuncSwitchButtonOffRace(VOID)
{
	const INT x1[1] = { -1278 };
	const INT y1[1] = { -879 };
	const UCHAR id1[1] = { 5 };

	for (UCHAR initialSurface = 0; initialSurface <= 1; initialSurface++) {
		for (int aba = 0; aba <= 1; aba++) {
			DEVICE_CONTEXT ctx;
			MOCK_QUEUE queue;
			MOCK_WAITLOCK inputLock, tfdLock;
			MOCK_REQUEST req1, req2;
			SINGLE_COMPLETION_ARGS compArgs;
			pthread_t t1;
			PTP_REPORT_MT2 out;
			UCHAR pkt[128];
			size_t pktLen;

			InitMockDevice(&ctx, &queue, &inputLock, &tfdLock);
			PauseGateInit(&gBeforeInputLockGate);
			PauseGateInit(&gAfterInputLockReleaseGate);
			SimulateFuncSwitch(&ctx, TRUE, initialSurface ? TRUE : FALSE);

			InitMockRequest(&req1);
			MockQueuePush(&queue, &req1);

			memset(&compArgs, 0, sizeof(compArgs));
			compArgs.Ctx = &ctx;
			compArgs.PacketLen = BuildMultiFingerCombinedReport(
				compArgs.Packet,
				1,
				0x100,
				initialSurface ? 1 : 0,
				initialSurface ? x1 : NULL,
				initialSurface ? y1 : NULL,
				initialSurface ? id1 : NULL
			);

			pthread_mutex_lock(&gAfterInputLockReleaseGate.Mutex);
			gAfterInputLockReleaseGate.Armed = 1;
			gAfterInputLockReleaseGate.Reached = 0;
			gAfterInputLockReleaseGate.Released = 0;
			CHECK(pthread_create(&t1, NULL, RunSingleCompletion, &compArgs) == 0);
			gAfterInputLockReleaseGate.TargetThread = t1;
			pthread_mutex_unlock(&gAfterInputLockReleaseGate.Mutex);

			PauseGateWaitUntilReached(&gAfterInputLockReleaseGate);

			SimulateFuncSwitch(&ctx, FALSE, FALSE);
			if (aba) {
				SimulateFuncSwitch(&ctx, TRUE, initialSurface ? TRUE : FALSE);
			}

			PauseGateRelease(&gAfterInputLockReleaseGate);
			CHECK(pthread_join(t1, NULL) == 0);
			CHECK(NT_SUCCESS(compArgs.Result));
			PauseGateDisarm(&gAfterInputLockReleaseGate);

			memcpy(&out, req1.OutputMemory.Buffer, sizeof(out));
			CHECK(out.ContactCount == 0);
			CHECK(out.IsButtonClicked == 0);

			/* Re-enable and verify a fresh physical click succeeds. */
			if (!aba) {
				SimulateFuncSwitch(&ctx, TRUE, initialSurface ? TRUE : FALSE);
			}
			InitMockRequest(&req2);
			MockQueuePush(&queue, &req2);
			pktLen = BuildMultiFingerCombinedReport(
				pkt,
				1,
				0x200,
				initialSurface ? 1 : 0,
				initialSurface ? x1 : NULL,
				initialSurface ? y1 : NULL,
				initialSurface ? id1 : NULL
			);
			CHECK(NT_SUCCESS(AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, pktLen)));
			memcpy(&out, req2.OutputMemory.Buffer, sizeof(out));
			CHECK(out.ContactCount == (initialSurface ? 1 : 0));
			CHECK(out.IsButtonClicked == 1);

			PauseGateDestroy(&gAfterInputLockReleaseGate);
			PauseGateDestroy(&gBeforeInputLockGate);
			DestroyMockDevice(&ctx, &queue, &inputLock, &tfdLock);
		}
	}

	printf("PASS: TestDeterministicFuncSwitchButtonOffRace\n");
}

/* -------------------------------------------------------------------------
 * Test 6: Pending TFD release is still delivered in button-only mode
 * ------------------------------------------------------------------------- */

static VOID TestButtonOnlyModeDeliversPendingTfdRelease(VOID)
{
	const INT xs[3] = { -2678, -2478, -2278 };
	const INT ys[3] = { -1479, -1479, -1479 };
	const INT xsMoved[3] = { -2578, -2378, -2178 };
	const UCHAR ids[3] = { 1, 2, 3 };

	DEVICE_CONTEXT ctx;
	MOCK_QUEUE queue;
	MOCK_WAITLOCK inputLock, tfdLock;
	MOCK_REQUEST reqArm, reqDrag, reqRelease, reqBtn;
	PTP_REPORT_MT2 out;
	UCHAR pkt[128];
	size_t pktLen;

	InitMockDevice(&ctx, &queue, &inputLock, &tfdLock);
	PauseGateInit(&gBeforeInputLockGate);
	PauseGateInit(&gAfterInputLockReleaseGate);
	ctx.Settings.ThreeFingerDrag = TRUE;

	/* Arm and enter DRAGGING */
	InitMockRequest(&reqArm);
	MockQueuePush(&queue, &reqArm);
	pktLen = BuildMultiFingerCombinedReport(pkt, 0, 0x100, 3, xs, ys, ids);
	CHECK(NT_SUCCESS(AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, pktLen)));

	InitMockRequest(&reqDrag);
	MockQueuePush(&queue, &reqDrag);
	pktLen = BuildMultiFingerCombinedReport(pkt, 0, 0x110, 3, xsMoved, ys, ids);
	CHECK(NT_SUCCESS(AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, pktLen)));
	CHECK(ctx.ThreeFingerDragState.Phase == TFD_STATE_DRAGGING);

	/* Switch to button-only mode while queue is empty -> pending release queued */
	SimulateFuncSwitch(&ctx, TRUE, FALSE);
	CHECK(TfdHasPendingRelease(&ctx.ThreeFingerDragState));

	/*
	 * Next frame in button-only mode with Button=1: push two requests so
	 * AmtPtpTryDeliverPendingRelease delivers the pending button-up on
	 * reqRelease and the button-only frame completes on reqBtn.
	 */
	InitMockRequest(&reqRelease);
	InitMockRequest(&reqBtn);
	MockQueuePush(&queue, &reqRelease);
	MockQueuePush(&queue, &reqBtn);
	pktLen = BuildMultiFingerCombinedReport(pkt, 1, 0x120, 0, NULL, NULL, NULL);
	CHECK(NT_SUCCESS(AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, pktLen)));
	CHECK(!TfdHasPendingRelease(&ctx.ThreeFingerDragState));
	memcpy(&out, reqRelease.OutputMemory.Buffer, sizeof(out));
	CHECK(out.ContactCount == 0);
	CHECK(out.IsButtonClicked == 0);
	memcpy(&out, reqBtn.OutputMemory.Buffer, sizeof(out));
	CHECK(out.ContactCount == 0);
	CHECK(out.IsButtonClicked == 1);

	PauseGateDestroy(&gAfterInputLockReleaseGate);
	PauseGateDestroy(&gBeforeInputLockGate);
	DestroyMockDevice(&ctx, &queue, &inputLock, &tfdLock);
	printf("PASS: TestButtonOnlyModeDeliversPendingTfdRelease\n");
}

/* -------------------------------------------------------------------------
 * Test 7: Multi-threaded high-frequency REPORTID_FUNCSWITCH + interrupt stress
 * ------------------------------------------------------------------------- */

static void* StressFuncSwitchThread(void* arg)
{
	STRESS_STATE* st = (STRESS_STATE*)arg;
	ULONG iter = 0;

	while (__atomic_load_n(&st->StopFlag, __ATOMIC_ACQUIRE) == 0) {
		BOOLEAN btn = (iter & 1) ? TRUE : FALSE;
		BOOLEAN surf = (iter & 2) ? TRUE : FALSE;
		SimulateFuncSwitch(&st->Ctx, btn, surf);
		iter++;
		if ((iter & 31) == 0) {
			sched_yield();
		}
	}
	return NULL;
}

static void* StressTfdInterruptWorker(void* arg)
{
	STRESS_WORKER_ARGS* a = (STRESS_WORKER_ARGS*)arg;
	STRESS_STATE* st = a->State;
	UCHAR pkt[128];
	const UCHAR ids[3] = { 1, 2, 3 };

	for (ULONG i = 0; i < 1000; i++) {
		/*
		 * Keep the shared input queue stocked without unbounded growth:
		 * when StressFuncSwitchThread disables surface/button reporting,
		 * frames may return without consuming a request or requeue it.
		 */
		MockQueueEnsureDepth(&st->Queue, 16);

		size_t pktLen;
		if ((i % 3) == 0) {
			INT xs[3] = { -2600 + (INT)((i * 7) % 200), -2400 + (INT)((i * 7) % 200), -2200 + (INT)((i * 7) % 200) };
			INT ys[3] = { -1400, -1400, -1400 };
			pktLen = BuildMultiFingerCombinedReport(pkt, (UCHAR)(i & 1), (UINT)(i + 1), 3, xs, ys, ids);
		} else {
			pktLen = BuildSingleFingerCombinedReport(
				pkt,
				(UCHAR)((i + a->WorkerId) & 1),
				(UCHAR)((i + a->WorkerId) & 3),
				(INT)(-1000 + (INT)((i * 37 + a->WorkerId * 13) % 3000)),
				(INT)(-1000 + (INT)((i * 29 + a->WorkerId * 17) % 2500)),
				(UCHAR)(5 + ((i * 5 + a->WorkerId * 3) % 35)),
				(UCHAR)(2 + ((i + a->WorkerId) % 5))
			);
		}

		NTSTATUS status = AmtPtpServiceTouchInputInterruptType5(&st->Ctx, pkt, pktLen);
		CHECK(NT_SUCCESS(status));
	}
	return NULL;
}

static VOID TestConcurrentFuncSwitchAndInterruptStress(VOID)
{
	STRESS_STATE st;
	pthread_t reloader;
	pthread_t switcher;
	pthread_t workers[4];
	STRESS_WORKER_ARGS args[4];
	WDFREQUEST rem = NULL;

	memset(&st, 0, sizeof(st));
	InitMockDevice(&st.Ctx, &st.Queue, &st.InputLock, &st.TfdLock);
	st.Ctx.Settings.ThreeFingerDrag = TRUE;
	PauseGateInit(&gBeforeInputLockGate);
	PauseGateInit(&gAfterInputLockReleaseGate);

	CHECK(pthread_create(&reloader, NULL, StressReloaderThread, &st) == 0);
	CHECK(pthread_create(&switcher, NULL, StressFuncSwitchThread, &st) == 0);
	for (ULONG i = 0; i < 4; i++) {
		args[i].State = &st;
		args[i].WorkerId = i;
		CHECK(pthread_create(&workers[i], NULL, StressTfdInterruptWorker, &args[i]) == 0);
	}
	for (ULONG i = 0; i < 4; i++) {
		CHECK(pthread_join(workers[i], NULL) == 0);
	}
	__atomic_store_n(&st.StopFlag, 1, __ATOMIC_RELEASE);
	CHECK(pthread_join(switcher, NULL) == 0);
	CHECK(pthread_join(reloader, NULL) == 0);

	while (NT_SUCCESS(WdfIoQueueRetrieveNextRequest(&st.Queue, &rem))) {
		free(rem);
	}

	CHECK(InterlockedCompareExchange(&st.Ctx.SurfaceReportGeneration, 0, 0) > 0);
	CHECK(InterlockedCompareExchange(&st.Ctx.ButtonReportGeneration, 0, 0) > 0);

	PauseGateDestroy(&gAfterInputLockReleaseGate);
	PauseGateDestroy(&gBeforeInputLockGate);
	DestroyMockDevice(&st.Ctx, &st.Queue, &st.InputLock, &st.TfdLock);
	printf("PASS: TestConcurrentFuncSwitchAndInterruptStress\n");
}

int main(void)
{
	TestDeterministicTwoCompletionReloadNoRollback();
	TestDeterministicGenerationWraparound();
	TestConcurrentUsbInterruptType5Stress();
	TestDeterministicFuncSwitchSurfaceOffRace();
	TestDeterministicFuncSwitchButtonOffRace();
	TestButtonOnlyModeDeliversPendingTfdRelease();
	TestConcurrentFuncSwitchAndInterruptStress();

	if (gFailures != 0) {
		fprintf(stderr, "FAILED: %d check(s) failed out of %ld.\n", gFailures, (long)gChecks);
		return 1;
	}

	printf("PASSED: %ld checks across all USB InputInterrupt concurrency and generation-ordering scenarios.\n",
		(long)gChecks);
	return 0;
}
