/*
 * Host-side unit tests for AmtPtpDeviceUsbUm/Hid.c emergency-reset cancellation
 * during REPORTID_REPORTMODE switches (PTP_COLLECTION_MOUSE and PTP_COLLECTION_WINDOWS).
 *
 * Compiles the real AmtPtpDeviceUsbUm/Hid.c directly against minimal UMDF/WDF shims
 * and exercises the interaction with AmtPtpEvtEmergResetRetryTimer and
 * AmtPtpEvtEmergResetWorkItem (mirroring AmtPtpDeviceUsbUm/Device.c:1383-1503).
 */

#define _POSIX_C_SOURCE 200809L

#include <pthread.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "win_compat.h"
#include <Hid.h>

/* -------------------------------------------------------------------------
 * Minimal UMDF/WDF types and constants needed by AmtPtpDeviceUsbUm/Hid.c
 * ------------------------------------------------------------------------- */

#ifndef _In_
#define _In_
#endif
#ifndef _Out_
#define _Out_
#endif
#ifndef _Inout_
#define _Inout_
#endif
#ifndef _IRQL_requires_
#define _IRQL_requires_(x)
#endif
#ifndef PAGED_CODE
#define PAGED_CODE() ((void)0)
#endif
#ifndef UNREFERENCED_PARAMETER
#define UNREFERENCED_PARAMETER(x) ((void)(x))
#endif
#ifndef C_ASSERT
#define C_ASSERT(e) _Static_assert((e), #e)
#endif
#ifndef RTL_FIELD_SIZE
#define RTL_FIELD_SIZE(type, field) (sizeof(((type *)0)->field))
#endif
#ifndef RtlCopyMemory
#define RtlCopyMemory(dst, src, len) memcpy((dst), (src), (len))
#endif

typedef int BOOL;
typedef int32_t LONG;
typedef int32_t NTSTATUS;
typedef int64_t LONGLONG;
typedef uint32_t ULONG;

#define STATUS_SUCCESS ((NTSTATUS)0x00000000L)
#define STATUS_UNSUCCESSFUL ((NTSTATUS)0xC0000001L)
#define STATUS_NOT_SUPPORTED ((NTSTATUS)0xC00000BBL)
#define STATUS_INVALID_BUFFER_SIZE ((NTSTATUS)0xC0000206L)
#define STATUS_INVALID_PARAMETER ((NTSTATUS)0xC000000DL)
#define STATUS_INVALID_DEVICE_STATE ((NTSTATUS)0xC0000184L)
#define NT_SUCCESS(status) (((NTSTATUS)(status)) >= 0)

#define TRACE_LEVEL_ERROR 2
#define TRACE_LEVEL_WARNING 3
#define TRACE_LEVEL_INFORMATION 4
#define TRACE_LEVEL_VERBOSE 5
#define TRACE_DRIVER 1
#define TraceEvents(level, flags, ...) ((void)0)
#define TraceLoggingWrite(...) ((void)0)

#define AMT_PTP_EMERG_RESET_MAX_RETRIES 3
#define AMT_PTP_EMERG_RESET_RETRY_DELAY ((LONGLONG)-10000000LL)

typedef struct _USB_DEVICE_DESCRIPTOR {
	USHORT idVendor;
	USHORT idProduct;
	USHORT bcdDevice;
} USB_DEVICE_DESCRIPTOR;

typedef struct _HID_DEVICE_ATTRIBUTES {
	ULONG  Size;
	USHORT VendorID;
	USHORT ProductID;
	USHORT VersionNumber;
	USHORT Reserved[11];
} HID_DEVICE_ATTRIBUTES, *PHID_DEVICE_ATTRIBUTES;

typedef struct _HID_XFER_PACKET {
	PUCHAR reportBuffer;
	ULONG  reportBufferLen;
	UCHAR  reportId;
} HID_XFER_PACKET, *PHID_XFER_PACKET;

typedef struct _MOCK_DEVICE *WDFDEVICE;
typedef struct _MOCK_REQUEST *WDFREQUEST;
typedef struct _MOCK_MEMORY *WDFMEMORY;
typedef struct _MOCK_TIMER *WDFTIMER;
typedef struct _MOCK_WORKITEM *WDFWORKITEM;

typedef VOID (*PFN_WDF_TIMER)(WDFTIMER Timer);
typedef VOID (*PFN_WDF_WORKITEM)(WDFWORKITEM WorkItem);

typedef struct _MOCK_TIMER {
	WDFDEVICE     Parent;
	PFN_WDF_TIMER Callback;
	pthread_mutex_t Lock;
	int           Armed;
	int           StartCount;
	int           StopCount;
	int           StopWaitCount;
} MOCK_TIMER;

typedef struct _MOCK_WORKITEM {
	WDFDEVICE        Parent;
	PFN_WDF_WORKITEM Callback;
	pthread_mutex_t  Lock;
	pthread_cond_t   Cond;
	int              Queued;
	int              Running;
	int              FlushCount;
	int              EnqueueCount;
	pthread_t        WorkerThread;
	int              HasWorkerThread;
} MOCK_WORKITEM;

typedef struct _DEVICE_CONTEXT {
	USB_DEVICE_DESCRIPTOR DeviceDescriptor;
	UCHAR                 PressureQualLevel;
	UCHAR                 SgContactSizeQualLevel;
	UCHAR                 MuContactSizeQualLevel;
	_Atomic BOOL          IsWellspringModeOn;
	BOOL                  IsSurfaceReportOn;
	BOOL                  IsButtonReportOn;
	WDFWORKITEM           EmergResetWorkItem;
	WDFTIMER              EmergResetRetryTimer;
	_Atomic LONG          EmergResetInProgress;
	_Atomic LONG          IsDeviceActive;
	_Atomic LONG          EmergResetRecoveryPending;
	_Atomic LONG          EmergResetRetryCount;
} DEVICE_CONTEXT, *PDEVICE_CONTEXT;

typedef struct _MOCK_DEVICE {
	DEVICE_CONTEXT Context;
} MOCK_DEVICE;

typedef struct _MOCK_MEMORY {
	void  *Buffer;
	size_t Length;
} MOCK_MEMORY;

typedef struct _MOCK_REQUEST {
	HID_XFER_PACKET Packet;
	MOCK_MEMORY     OutputMemory;
	MOCK_MEMORY     InputMemory;
	size_t          Information;
} MOCK_REQUEST;

/* Interlocked helpers */
static inline LONG InterlockedExchange(_Atomic LONG *Target, LONG Value)
{
	return atomic_exchange_explicit(Target, Value, memory_order_seq_cst);
}

static inline LONG InterlockedCompareExchange(_Atomic LONG *Target, LONG Exchange, LONG Comperand)
{
	LONG expected = Comperand;
	atomic_compare_exchange_strong_explicit(
		Target, &expected, Exchange, memory_order_seq_cst, memory_order_seq_cst);
	return expected;
}

static inline LONG InterlockedIncrement(_Atomic LONG *Target)
{
	return atomic_fetch_add_explicit(Target, 1, memory_order_seq_cst) + 1;
}

/* -------------------------------------------------------------------------
 * Mock hardware + WDF runtime state
 * ------------------------------------------------------------------------- */

typedef struct _MOCK_HW_STATE {
	pthread_mutex_t Lock;
	pthread_cond_t  Cond;
	BOOL            HwWellspringOn;
	NTSTATUS        NextSetTrueStatus;
	NTSTATUS        NextSetFalseStatus;
	int             SetTrueCalls;
	int             SetFalseCalls;
	int             GetModeCalls;

	/* Optional deterministic pause hook inside AmtPtpEmergResetDevice */
	int             PauseInEmergReset;
	int             InEmergReset;
	int             ReleaseEmergReset;
	NTSTATUS        EmergResetResultStatus;
} MOCK_HW_STATE;

static MOCK_HW_STATE g_Hw;

static PDEVICE_CONTEXT DeviceGetContext(WDFDEVICE Device)
{
	return &Device->Context;
}

static WDFDEVICE WdfTimerGetParentObject(WDFTIMER Timer)
{
	return Timer->Parent;
}

static WDFDEVICE WdfWorkItemGetParentObject(WDFWORKITEM WorkItem)
{
	return WorkItem->Parent;
}

static BOOLEAN WdfTimerStart(WDFTIMER Timer, LONGLONG DueTime)
{
	BOOLEAN wasArmed;
	UNREFERENCED_PARAMETER(DueTime);
	pthread_mutex_lock(&Timer->Lock);
	wasArmed = Timer->Armed ? TRUE : FALSE;
	Timer->Armed = 1;
	Timer->StartCount++;
	pthread_mutex_unlock(&Timer->Lock);
	return wasArmed;
}

static BOOLEAN WdfTimerStop(WDFTIMER Timer, BOOLEAN Wait)
{
	BOOLEAN wasArmed;
	pthread_mutex_lock(&Timer->Lock);
	wasArmed = Timer->Armed ? TRUE : FALSE;
	Timer->Armed = 0;
	Timer->StopCount++;
	if (Wait) {
		Timer->StopWaitCount++;
	}
	pthread_mutex_unlock(&Timer->Lock);
	return wasArmed;
}

static void *MockWorkItemThreadProc(void *Arg)
{
	WDFWORKITEM item = (WDFWORKITEM)Arg;
	item->Callback(item);

	pthread_mutex_lock(&item->Lock);
	item->Running = 0;
	pthread_cond_broadcast(&item->Cond);
	pthread_mutex_unlock(&item->Lock);
	return NULL;
}

static VOID WdfWorkItemEnqueue(WDFWORKITEM WorkItem)
{
	int shouldSpawn = 0;
	pthread_mutex_lock(&WorkItem->Lock);
	WorkItem->EnqueueCount++;
	if (!WorkItem->Running) {
		WorkItem->Running = 1;
		WorkItem->Queued = 0;
		shouldSpawn = 1;
	} else {
		WorkItem->Queued = 1;
	}
	pthread_mutex_unlock(&WorkItem->Lock);

	if (shouldSpawn) {
		if (WorkItem->HasWorkerThread) {
			pthread_join(WorkItem->WorkerThread, NULL);
			WorkItem->HasWorkerThread = 0;
		}
		if (pthread_create(&WorkItem->WorkerThread, NULL, MockWorkItemThreadProc, WorkItem) == 0) {
			WorkItem->HasWorkerThread = 1;
		}
	}
}

static VOID WdfWorkItemFlush(WDFWORKITEM WorkItem)
{
	pthread_t threadToJoin;
	int needJoin = 0;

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
}

static NTSTATUS WdfRequestRetrieveOutputMemory(WDFREQUEST Request, WDFMEMORY *Memory)
{
	*Memory = &Request->OutputMemory;
	return STATUS_SUCCESS;
}

static NTSTATUS WdfRequestRetrieveInputMemory(WDFREQUEST Request, WDFMEMORY *Memory)
{
	*Memory = &Request->InputMemory;
	return STATUS_SUCCESS;
}

static NTSTATUS MockWdfRequestRetrieveOutputBuffer(
	WDFREQUEST Request,
	size_t MinimumRequiredLength,
	PVOID *Buffer,
	size_t *Length)
{
	if (Request->OutputMemory.Length < MinimumRequiredLength) {
		return STATUS_INVALID_BUFFER_SIZE;
	}
	*Buffer = Request->OutputMemory.Buffer;
	if (Length != NULL) {
		*Length = Request->OutputMemory.Length;
	}
	return STATUS_SUCCESS;
}

#define WdfRequestRetrieveOutputBuffer(req, minLen, bufPtr, lenPtr) \
	MockWdfRequestRetrieveOutputBuffer((req), (minLen), (PVOID *)(bufPtr), (lenPtr))

static PVOID WdfMemoryGetBuffer(WDFMEMORY Memory, size_t *BufferSize)
{
	if (BufferSize != NULL) {
		*BufferSize = Memory->Length;
	}
	return Memory->Buffer;
}

static NTSTATUS WdfMemoryCopyFromBuffer(
	WDFMEMORY DestinationMemory,
	size_t DestinationOffset,
	PVOID Buffer,
	size_t NumBytesToCopyFrom)
{
	if (DestinationOffset + NumBytesToCopyFrom > DestinationMemory->Length) {
		return STATUS_INVALID_BUFFER_SIZE;
	}
	memcpy((UCHAR *)DestinationMemory->Buffer + DestinationOffset, Buffer, NumBytesToCopyFrom);
	return STATUS_SUCCESS;
}

static VOID WdfRequestSetInformation(WDFREQUEST Request, size_t Information)
{
	Request->Information = Information;
}

static NTSTATUS AmtPtpGetWellspringMode(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_Out_ BOOL *IsWellspringModeOn)
{
	UNREFERENCED_PARAMETER(DeviceContext);
	pthread_mutex_lock(&g_Hw.Lock);
	g_Hw.GetModeCalls++;
	*IsWellspringModeOn = g_Hw.HwWellspringOn;
	pthread_mutex_unlock(&g_Hw.Lock);
	return STATUS_SUCCESS;
}

static NTSTATUS AmtPtpSetWellspringMode(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ BOOL IsWellspringModeOn)
{
	NTSTATUS status;
	pthread_mutex_lock(&g_Hw.Lock);
	if (IsWellspringModeOn) {
		g_Hw.SetTrueCalls++;
		status = g_Hw.NextSetTrueStatus;
	} else {
		g_Hw.SetFalseCalls++;
		status = g_Hw.NextSetFalseStatus;
	}
	if (NT_SUCCESS(status)) {
		g_Hw.HwWellspringOn = IsWellspringModeOn;
		atomic_store_explicit(&DeviceContext->IsWellspringModeOn, IsWellspringModeOn, memory_order_seq_cst);
	}
	pthread_mutex_unlock(&g_Hw.Lock);
	return status;
}

static VOID AmtPtpResetThreeFingerDrag(
	_In_ PDEVICE_CONTEXT DeviceContext)
{
	UNREFERENCED_PARAMETER(DeviceContext);
}

/* Forward declarations needed by Hid.c */
NTSTATUS AmtPtpGetHidDescriptor(_In_ WDFDEVICE Device, _In_ WDFREQUEST Request);
NTSTATUS AmtPtpGetReportDescriptor(_In_ WDFDEVICE Device, _In_ WDFREQUEST Request);
NTSTATUS AmtPtpGetDeviceAttribs(_In_ WDFDEVICE Device, _In_ WDFREQUEST Request);
NTSTATUS AmtPtpReportFeatures(_In_ WDFDEVICE Device, _In_ WDFREQUEST Request);
NTSTATUS AmtPtpSetFeatures(_In_ WDFDEVICE Device, _In_ WDFREQUEST Request);

/* Compile the real AmtPtpDeviceUsbUm/Hid.c directly! */
#include "../AmtPtpDeviceUsbUm/Hid.c"

/* -------------------------------------------------------------------------
 * Mirror of AmtPtpEmergResetDevice, AmtPtpEvtEmergResetRetryTimer, and
 * AmtPtpEvtEmergResetWorkItem from AmtPtpDeviceUsbUm/Device.c:1328-1503
 * ------------------------------------------------------------------------- */

static NTSTATUS AmtPtpEmergResetDevice(PDEVICE_CONTEXT DeviceContext)
{
	NTSTATUS status;

	pthread_mutex_lock(&g_Hw.Lock);
	if (g_Hw.PauseInEmergReset) {
		g_Hw.InEmergReset = 1;
		pthread_cond_broadcast(&g_Hw.Cond);
		while (!g_Hw.ReleaseEmergReset) {
			pthread_cond_wait(&g_Hw.Cond, &g_Hw.Lock);
		}
		g_Hw.InEmergReset = 0;
		status = g_Hw.EmergResetResultStatus;
		if (NT_SUCCESS(status)) {
			g_Hw.HwWellspringOn = TRUE;
			atomic_store_explicit(&DeviceContext->IsWellspringModeOn, TRUE, memory_order_seq_cst);
		} else {
			g_Hw.HwWellspringOn = FALSE;
			atomic_store_explicit(&DeviceContext->IsWellspringModeOn, FALSE, memory_order_seq_cst);
		}
		pthread_mutex_unlock(&g_Hw.Lock);
		return status;
	}
	pthread_mutex_unlock(&g_Hw.Lock);

	status = AmtPtpSetWellspringMode(DeviceContext, FALSE);
	if (!NT_SUCCESS(status)) {
		return status;
	}

	status = AmtPtpSetWellspringMode(DeviceContext, TRUE);
	return status;
}

static VOID AmtPtpEvtEmergResetRetryTimer(WDFTIMER Timer)
{
	PDEVICE_CONTEXT pDeviceContext = DeviceGetContext(WdfTimerGetParentObject(Timer));

	if (InterlockedCompareExchange(&pDeviceContext->IsDeviceActive, 0, 0) != 0 &&
		InterlockedCompareExchange(&pDeviceContext->EmergResetRecoveryPending, 0, 0) != 0 &&
		pDeviceContext->EmergResetWorkItem != NULL &&
		InterlockedCompareExchange(&pDeviceContext->EmergResetInProgress, 1, 0) == 0) {
		WdfWorkItemEnqueue(pDeviceContext->EmergResetWorkItem);
	}
}

static VOID AmtPtpEvtEmergResetWorkItem(WDFWORKITEM WorkItem)
{
	PDEVICE_CONTEXT pDeviceContext = DeviceGetContext(WdfWorkItemGetParentObject(WorkItem));
	NTSTATUS status;
	BOOLEAN scheduleRetryTimer = FALSE;

	if (InterlockedCompareExchange(&pDeviceContext->IsDeviceActive, 0, 0) == 0) {
		goto exit;
	}

	if (!atomic_load_explicit(&pDeviceContext->IsWellspringModeOn, memory_order_seq_cst) &&
		InterlockedCompareExchange(&pDeviceContext->EmergResetRecoveryPending, 0, 0) == 0) {
		goto exit;
	}

	status = AmtPtpEmergResetDevice(pDeviceContext);
	if (NT_SUCCESS(status)) {
		InterlockedExchange(&pDeviceContext->EmergResetRecoveryPending, 0);
		InterlockedExchange(&pDeviceContext->EmergResetRetryCount, 0);
		if (pDeviceContext->EmergResetRetryTimer != NULL) {
			WdfTimerStop(pDeviceContext->EmergResetRetryTimer, FALSE);
		}
	} else {
		LONG retryCount;
		if (InterlockedCompareExchange(&pDeviceContext->IsDeviceActive, 0, 0) != 0) {
			retryCount = InterlockedIncrement(&pDeviceContext->EmergResetRetryCount);
			if (retryCount <= AMT_PTP_EMERG_RESET_MAX_RETRIES) {
				InterlockedExchange(&pDeviceContext->EmergResetRecoveryPending, 1);
				scheduleRetryTimer = TRUE;
			} else {
				InterlockedExchange(&pDeviceContext->EmergResetRecoveryPending, 0);
			}
		} else {
			InterlockedExchange(&pDeviceContext->EmergResetRecoveryPending, 0);
		}
	}

exit:
	InterlockedExchange(&pDeviceContext->EmergResetInProgress, 0);

	if (scheduleRetryTimer &&
		pDeviceContext->EmergResetRetryTimer != NULL &&
		InterlockedCompareExchange(&pDeviceContext->IsDeviceActive, 0, 0) != 0 &&
		InterlockedCompareExchange(&pDeviceContext->EmergResetRecoveryPending, 0, 0) != 0) {
		WdfTimerStart(
			pDeviceContext->EmergResetRetryTimer,
			AMT_PTP_EMERG_RESET_RETRY_DELAY
		);
	}
}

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

typedef struct _TEST_FIXTURE {
	MOCK_DEVICE   Device;
	MOCK_TIMER    RetryTimer;
	MOCK_WORKITEM WorkItem;
} TEST_FIXTURE;

static void FixtureInit(TEST_FIXTURE *f)
{
	memset(f, 0, sizeof(*f));
	memset(&g_Hw, 0, sizeof(g_Hw));
	pthread_mutex_init(&g_Hw.Lock, NULL);
	pthread_cond_init(&g_Hw.Cond, NULL);
	g_Hw.NextSetTrueStatus = STATUS_SUCCESS;
	g_Hw.NextSetFalseStatus = STATUS_SUCCESS;

	pthread_mutex_init(&f->RetryTimer.Lock, NULL);
	f->RetryTimer.Parent = &f->Device;
	f->RetryTimer.Callback = AmtPtpEvtEmergResetRetryTimer;

	pthread_mutex_init(&f->WorkItem.Lock, NULL);
	pthread_cond_init(&f->WorkItem.Cond, NULL);
	f->WorkItem.Parent = &f->Device;
	f->WorkItem.Callback = AmtPtpEvtEmergResetWorkItem;

	f->Device.Context.DeviceDescriptor.idProduct = USB_DEVICE_ID_APPLE_MAGICTRACKPAD2;
	f->Device.Context.EmergResetRetryTimer = &f->RetryTimer;
	f->Device.Context.EmergResetWorkItem = &f->WorkItem;
	atomic_store(&f->Device.Context.IsDeviceActive, 1);
}

static void FixtureDestroy(TEST_FIXTURE *f)
{
	WdfWorkItemFlush(&f->WorkItem);
	pthread_cond_destroy(&f->WorkItem.Cond);
	pthread_mutex_destroy(&f->WorkItem.Lock);
	pthread_mutex_destroy(&f->RetryTimer.Lock);
	pthread_cond_destroy(&g_Hw.Cond);
	pthread_mutex_destroy(&g_Hw.Lock);
}

static NTSTATUS SendSetReportMode(TEST_FIXTURE *f, UCHAR Mode)
{
	PTP_DEVICE_INPUT_MODE_REPORT report;
	MOCK_REQUEST req;

	memset(&report, 0, sizeof(report));
	memset(&req, 0, sizeof(req));
	report.ReportID = REPORTID_REPORTMODE;
	report.Mode = Mode;

	/* UMDF HID_SET_FEATURE passes reportId via OutputBufferLength and report data via InputMemory */
	req.OutputMemory.Buffer = NULL;
	req.OutputMemory.Length = REPORTID_REPORTMODE;
	req.InputMemory.Buffer = &report;
	req.InputMemory.Length = sizeof(report);

	return AmtPtpSetFeatures(&f->Device, &req);
}

static void FireTimerIfArmed(TEST_FIXTURE *f)
{
	int shouldFire = 0;
	pthread_mutex_lock(&f->RetryTimer.Lock);
	if (f->RetryTimer.Armed) {
		f->RetryTimer.Armed = 0;
		shouldFire = 1;
	}
	pthread_mutex_unlock(&f->RetryTimer.Lock);

	if (shouldFire) {
		f->RetryTimer.Callback(&f->RetryTimer);
		WdfWorkItemFlush(&f->WorkItem);
	}
}

/* -------------------------------------------------------------------------
 * Test cases
 * ------------------------------------------------------------------------- */

/* TEST 1 (audit TEST 4): Mouse mode switch cancels pending emergency reset */
static void TestMouseModeSwitchCancelsPendingEmergReset(void)
{
	TEST_FIXTURE f;
	NTSTATUS status;

	FixtureInit(&f);

	/* Start in Windows PTP mode, then fail an emergency reset attempt */
	g_Hw.HwWellspringOn = TRUE;
	atomic_store(&f.Device.Context.IsWellspringModeOn, TRUE);
	g_Hw.NextSetTrueStatus = STATUS_UNSUCCESSFUL;

	CHECK(InterlockedCompareExchange(&f.Device.Context.EmergResetInProgress, 1, 0) == 0);
	WdfWorkItemEnqueue(&f.WorkItem);
	WdfWorkItemFlush(&f.WorkItem);

	CHECK(atomic_load(&f.Device.Context.EmergResetRecoveryPending) == 1);
	CHECK(atomic_load(&f.Device.Context.EmergResetRetryCount) == 1);
	CHECK(f.RetryTimer.Armed == 1);
	CHECK(atomic_load(&f.Device.Context.IsWellspringModeOn) == FALSE);
	CHECK(g_Hw.HwWellspringOn == FALSE);

	/* Hardware would now accept Wellspring=TRUE if retry were allowed to run */
	g_Hw.NextSetTrueStatus = STATUS_SUCCESS;
	g_Hw.SetTrueCalls = 0;

	/* Host switches to Mouse mode */
	status = SendSetReportMode(&f, PTP_COLLECTION_MOUSE);
	CHECK(NT_SUCCESS(status));
	CHECK(atomic_load(&f.Device.Context.EmergResetRecoveryPending) == 0);
	CHECK(atomic_load(&f.Device.Context.EmergResetRetryCount) == 0);
	CHECK(f.RetryTimer.Armed == 0);
	CHECK(atomic_load(&f.Device.Context.IsWellspringModeOn) == FALSE);
	CHECK(g_Hw.HwWellspringOn == FALSE);

	/* Timer window elapses (also directly invoke callback to verify defense in depth) */
	FireTimerIfArmed(&f);
	AmtPtpEvtEmergResetRetryTimer(&f.RetryTimer);
	WdfWorkItemFlush(&f.WorkItem);

	CHECK(atomic_load(&f.Device.Context.EmergResetRecoveryPending) == 0);
	CHECK(f.RetryTimer.Armed == 0);
	CHECK(atomic_load(&f.Device.Context.IsWellspringModeOn) == FALSE);
	CHECK(g_Hw.HwWellspringOn == FALSE);
	CHECK(g_Hw.SetTrueCalls == 0);

	FixtureDestroy(&f);
	printf("PASS: TestMouseModeSwitchCancelsPendingEmergReset\n");
}

/* Helper thread to release a paused emergency reset once flush is underway */
static void *ReleasePausedEmergResetProc(void *Arg)
{
	TEST_FIXTURE *f = (TEST_FIXTURE *)Arg;
	UNREFERENCED_PARAMETER(f);

	/* Small yield so main thread enters WdfWorkItemFlush */
	struct timespec ts = { 0, 5000000 }; /* 5 ms */
	nanosleep(&ts, NULL);

	pthread_mutex_lock(&g_Hw.Lock);
	g_Hw.ReleaseEmergReset = 1;
	pthread_cond_broadcast(&g_Hw.Cond);
	pthread_mutex_unlock(&g_Hw.Lock);
	return NULL;
}

/* TEST 2: Mouse mode switch drains an in-flight failing work item that re-arms timer */
static void TestMouseModeSwitchDrainsInFlightFailingWorkItem(void)
{
	TEST_FIXTURE f;
	pthread_t releaser;
	NTSTATUS status;

	FixtureInit(&f);
	g_Hw.HwWellspringOn = TRUE;
	atomic_store(&f.Device.Context.IsWellspringModeOn, TRUE);
	g_Hw.PauseInEmergReset = 1;
	g_Hw.EmergResetResultStatus = STATUS_UNSUCCESSFUL;

	CHECK(InterlockedCompareExchange(&f.Device.Context.EmergResetInProgress, 1, 0) == 0);
	WdfWorkItemEnqueue(&f.WorkItem);

	/* Wait until the worker is paused inside AmtPtpEmergResetDevice */
	pthread_mutex_lock(&g_Hw.Lock);
	while (!g_Hw.InEmergReset) {
		pthread_cond_wait(&g_Hw.Cond, &g_Hw.Lock);
	}
	pthread_mutex_unlock(&g_Hw.Lock);

	/* Release the failing work item while SendSetReportMode is flushing it */
	CHECK(pthread_create(&releaser, NULL, ReleasePausedEmergResetProc, &f) == 0);

	status = SendSetReportMode(&f, PTP_COLLECTION_MOUSE);
	pthread_join(releaser, NULL);

	CHECK(NT_SUCCESS(status));
	CHECK(atomic_load(&f.Device.Context.EmergResetRecoveryPending) == 0);
	CHECK(atomic_load(&f.Device.Context.EmergResetRetryCount) == 0);
	CHECK(f.RetryTimer.Armed == 0);
	CHECK(atomic_load(&f.Device.Context.IsWellspringModeOn) == FALSE);
	CHECK(g_Hw.HwWellspringOn == FALSE);

	/* Ensure retry timer cannot re-enable Wellspring mode */
	g_Hw.PauseInEmergReset = 0;
	FireTimerIfArmed(&f);
	CHECK(atomic_load(&f.Device.Context.IsWellspringModeOn) == FALSE);
	CHECK(g_Hw.HwWellspringOn == FALSE);

	FixtureDestroy(&f);
	printf("PASS: TestMouseModeSwitchDrainsInFlightFailingWorkItem\n");
}

/* TEST 3: Mouse mode switch disables Wellspring even if an in-flight work item just succeeded */
static void TestMouseModeSwitchOverridesInFlightSucceedingWorkItem(void)
{
	TEST_FIXTURE f;
	pthread_t releaser;
	NTSTATUS status;

	FixtureInit(&f);
	/* Hardware initially reports FALSE when AmtPtpGetWellspringMode runs */
	g_Hw.HwWellspringOn = FALSE;
	atomic_store(&f.Device.Context.IsWellspringModeOn, FALSE);
	atomic_store(&f.Device.Context.EmergResetRecoveryPending, 1);
	g_Hw.PauseInEmergReset = 1;
	g_Hw.EmergResetResultStatus = STATUS_SUCCESS;

	CHECK(InterlockedCompareExchange(&f.Device.Context.EmergResetInProgress, 1, 0) == 0);
	WdfWorkItemEnqueue(&f.WorkItem);

	pthread_mutex_lock(&g_Hw.Lock);
	while (!g_Hw.InEmergReset) {
		pthread_cond_wait(&g_Hw.Cond, &g_Hw.Lock);
	}
	pthread_mutex_unlock(&g_Hw.Lock);

	CHECK(pthread_create(&releaser, NULL, ReleasePausedEmergResetProc, &f) == 0);

	status = SendSetReportMode(&f, PTP_COLLECTION_MOUSE);
	pthread_join(releaser, NULL);

	CHECK(NT_SUCCESS(status));
	CHECK(atomic_load(&f.Device.Context.EmergResetRecoveryPending) == 0);
	CHECK(atomic_load(&f.Device.Context.EmergResetRetryCount) == 0);
	CHECK(f.RetryTimer.Armed == 0);
	CHECK(atomic_load(&f.Device.Context.IsWellspringModeOn) == FALSE);
	CHECK(g_Hw.HwWellspringOn == FALSE);
	CHECK(g_Hw.SetFalseCalls == 1);

	FixtureDestroy(&f);
	printf("PASS: TestMouseModeSwitchOverridesInFlightSucceedingWorkItem\n");
}

/* TEST 4: Explicit PTP_COLLECTION_WINDOWS success clears stale recovery state */
static void TestWindowsModeSwitchClearsStaleRecoveryOnSuccess(void)
{
	TEST_FIXTURE f;
	NTSTATUS status;

	FixtureInit(&f);
	g_Hw.HwWellspringOn = FALSE;
	atomic_store(&f.Device.Context.IsWellspringModeOn, FALSE);
	atomic_store(&f.Device.Context.EmergResetRecoveryPending, 1);
	atomic_store(&f.Device.Context.EmergResetRetryCount, 2);
	WdfTimerStart(&f.RetryTimer, AMT_PTP_EMERG_RESET_RETRY_DELAY);

	status = SendSetReportMode(&f, PTP_COLLECTION_WINDOWS);
	CHECK(NT_SUCCESS(status));
	CHECK(atomic_load(&f.Device.Context.IsWellspringModeOn) == TRUE);
	CHECK(g_Hw.HwWellspringOn == TRUE);
	CHECK(atomic_load(&f.Device.Context.EmergResetRecoveryPending) == 0);
	CHECK(atomic_load(&f.Device.Context.EmergResetRetryCount) == 0);
	CHECK(f.RetryTimer.Armed == 0);

	/* No redundant retry should run */
	g_Hw.SetTrueCalls = 0;
	FireTimerIfArmed(&f);
	CHECK(g_Hw.SetTrueCalls == 0);

	FixtureDestroy(&f);
	printf("PASS: TestWindowsModeSwitchClearsStaleRecoveryOnSuccess\n");
}

/* TEST 5: Failed PTP_COLLECTION_WINDOWS switch preserves pending recovery */
static void TestWindowsModeSwitchFailurePreservesRecovery(void)
{
	TEST_FIXTURE f;
	NTSTATUS status;

	FixtureInit(&f);
	g_Hw.HwWellspringOn = FALSE;
	atomic_store(&f.Device.Context.IsWellspringModeOn, FALSE);
	atomic_store(&f.Device.Context.EmergResetRecoveryPending, 1);
	atomic_store(&f.Device.Context.EmergResetRetryCount, 1);
	WdfTimerStart(&f.RetryTimer, AMT_PTP_EMERG_RESET_RETRY_DELAY);
	g_Hw.NextSetTrueStatus = STATUS_UNSUCCESSFUL;

	status = SendSetReportMode(&f, PTP_COLLECTION_WINDOWS);
	CHECK(!NT_SUCCESS(status));
	CHECK(atomic_load(&f.Device.Context.EmergResetRecoveryPending) == 1);
	CHECK(atomic_load(&f.Device.Context.EmergResetRetryCount) == 1);
	CHECK(f.RetryTimer.Armed == 1);

	/* Subsequent retry recovers Wellspring mode once hardware responds */
	g_Hw.NextSetTrueStatus = STATUS_SUCCESS;
	FireTimerIfArmed(&f);
	CHECK(atomic_load(&f.Device.Context.IsWellspringModeOn) == TRUE);
	CHECK(g_Hw.HwWellspringOn == TRUE);
	CHECK(atomic_load(&f.Device.Context.EmergResetRecoveryPending) == 0);
	CHECK(atomic_load(&f.Device.Context.EmergResetRetryCount) == 0);
	CHECK(f.RetryTimer.Armed == 0);

	FixtureDestroy(&f);
	printf("PASS: TestWindowsModeSwitchFailurePreservesRecovery\n");
}

/* TEST 6: Normal emergency reset in Windows PTP mode remains unchanged */
static void TestNormalEmergResetInWindowsModeUnchanged(void)
{
	TEST_FIXTURE f;

	FixtureInit(&f);
	g_Hw.HwWellspringOn = TRUE;
	atomic_store(&f.Device.Context.IsWellspringModeOn, TRUE);
	g_Hw.NextSetTrueStatus = STATUS_UNSUCCESSFUL;

	CHECK(InterlockedCompareExchange(&f.Device.Context.EmergResetInProgress, 1, 0) == 0);
	WdfWorkItemEnqueue(&f.WorkItem);
	WdfWorkItemFlush(&f.WorkItem);

	CHECK(atomic_load(&f.Device.Context.EmergResetRecoveryPending) == 1);
	CHECK(atomic_load(&f.Device.Context.EmergResetRetryCount) == 1);
	CHECK(f.RetryTimer.Armed == 1);
	CHECK(atomic_load(&f.Device.Context.IsWellspringModeOn) == FALSE);

	/* Next retry succeeds */
	g_Hw.NextSetTrueStatus = STATUS_SUCCESS;
	FireTimerIfArmed(&f);

	CHECK(atomic_load(&f.Device.Context.IsWellspringModeOn) == TRUE);
	CHECK(g_Hw.HwWellspringOn == TRUE);
	CHECK(atomic_load(&f.Device.Context.EmergResetRecoveryPending) == 0);
	CHECK(atomic_load(&f.Device.Context.EmergResetRetryCount) == 0);
	CHECK(f.RetryTimer.Armed == 0);

	FixtureDestroy(&f);
	printf("PASS: TestNormalEmergResetInWindowsModeUnchanged\n");
}

int main(void)
{
	TestMouseModeSwitchCancelsPendingEmergReset();
	TestMouseModeSwitchDrainsInFlightFailingWorkItem();
	TestMouseModeSwitchOverridesInFlightSucceedingWorkItem();
	TestWindowsModeSwitchClearsStaleRecoveryOnSuccess();
	TestWindowsModeSwitchFailurePreservesRecovery();
	TestNormalEmergResetInWindowsModeUnchanged();

	printf("PASSED: %d checks across USB emergency-reset and mode-switch scenarios.\n", g_Checks);
	return 0;
}
