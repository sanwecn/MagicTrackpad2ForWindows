// usb_input_interrupt_test.c: Host-side unit & ASan/UBSan tests for AmtPtpDeviceUsbUm/InputInterrupt.c.
//
// Compiles the real AmtPtpDeviceUsbUm/InputInterrupt.c and common/ThreeFingerDrag.c
// against deterministic WDF/Win32 shims to verify:
//   1. Legacy AmtPtpServiceTouchInputInterrupt completes dequeued WDFREQUEST on all error paths.
//   2. Type 5 AmtPtpServiceTouchInputInterruptType5 completes dequeued WDFREQUEST on all error paths
//      and never double-completes on success, requeue, or synthetic button-up delivery.
//   3. Type 5 validates buffer length >= 12 and MTReport.ReportId == 0x31 before dequeuing.
//   4. Type 5 computes raw_n from sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5) (12 bytes),
//      preventing heap-buffer-overflow on short/unaligned packets while keeping 12-byte 0-finger
//      and valid 12 + 9*N packets exact.
//   5. Type 5 enforces both DeviceContext->IsButtonReportOn and settings.ButtonDisabled.

#include <driver.h>
#include <Mt2Decoder.h>

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

// ---------------------------------------------------------------------------
// Minimal test assertion framework
// ---------------------------------------------------------------------------

static int g_checks = 0;
static int g_failures = 0;

#define CHECK(cond, msg) do { \
	g_checks++; \
	if (!(cond)) { \
		fprintf(stderr, "FAIL [%s:%d]: %s\n", __FILE__, __LINE__, (msg)); \
		g_failures++; \
	} \
} while (0)

#define CHECK_EQ_INT(actual, expected, msg) do { \
	long long _a = (long long)(actual); \
	long long _e = (long long)(expected); \
	g_checks++; \
	if (_a != _e) { \
		fprintf(stderr, "FAIL [%s:%d]: %s (actual=%lld, expected=%lld)\n", \
			__FILE__, __LINE__, (msg), _a, _e); \
		g_failures++; \
	} \
} while (0)

// ---------------------------------------------------------------------------
// Deterministic WDF / Win32 mock state
// ---------------------------------------------------------------------------

typedef struct _MOCK_MEMORY {
	UCHAR  Data[512];
	size_t Size;
} MOCK_MEMORY;

typedef struct _MOCK_REQUEST {
	int         Id;
	int         DequeuedCount;
	int         CompletedCount;
	int         RequeuedCount;
	NTSTATUS    CompletedStatus;
	size_t      Information;
	MOCK_MEMORY OutputMemory;
} MOCK_REQUEST;

#define MAX_MOCK_QUEUE 8

typedef struct _MOCK_QUEUE {
	MOCK_REQUEST* Items[MAX_MOCK_QUEUE];
	int           Head;
	int           Tail;
} MOCK_QUEUE;

static MOCK_QUEUE   g_queue;
static NTSTATUS     g_retrieveMemStatus = STATUS_SUCCESS;
static NTSTATUS     g_copyFromBufStatus = STATUS_SUCCESS;
static NTSTATUS     g_requeueStatus = STATUS_SUCCESS;
static int          g_queueRetrieveCalls = 0;
static int          g_totalCompletedCalls = 0;
static int          g_doubleCompleteCount = 0;
static int          g_workItemEnqueueCalls = 0;
static int          g_timerStartCalls = 0;
static int          g_timerStopCalls = 0;
static int          g_waitLockAcquireCalls = 0;
static int          g_setPendingReleaseOnAcquire = 0;
static int          g_setReleaseInProgressOnAcquire = 0;
static LONGLONG     g_perfCounter = 10000;
static DEVICE_CONTEXT* g_activeContext = NULL;

static void ResetMockState(void)
{
	memset(&g_queue, 0, sizeof(g_queue));
	g_retrieveMemStatus = STATUS_SUCCESS;
	g_copyFromBufStatus = STATUS_SUCCESS;
	g_requeueStatus = STATUS_SUCCESS;
	g_queueRetrieveCalls = 0;
	g_totalCompletedCalls = 0;
	g_doubleCompleteCount = 0;
	g_workItemEnqueueCalls = 0;
	g_timerStartCalls = 0;
	g_timerStopCalls = 0;
	g_waitLockAcquireCalls = 0;
	g_setPendingReleaseOnAcquire = 0;
	g_setReleaseInProgressOnAcquire = 0;
	g_perfCounter = 10000;
}

static void InitMockRequest(MOCK_REQUEST* req, int id)
{
	memset(req, 0, sizeof(*req));
	req->Id = id;
	req->CompletedStatus = (NTSTATUS)0xDEADBEEF;
	req->OutputMemory.Size = sizeof(req->OutputMemory.Data);
}

static void EnqueueMockRequest(MOCK_REQUEST* req)
{
	if (g_queue.Tail >= MAX_MOCK_QUEUE) abort();
	g_queue.Items[g_queue.Tail++] = req;
}

static int QueuePendingCount(void)
{
	return g_queue.Tail - g_queue.Head;
}

// ---------------------------------------------------------------------------
// Mocked WDF / Win32 implementations
// ---------------------------------------------------------------------------

PDEVICE_CONTEXT DeviceGetContext(WDFDEVICE Device)
{
	return (PDEVICE_CONTEXT)Device;
}

NTSTATUS WdfUsbTargetPipeConfigContinuousReader(WDFUSBPIPE Pipe, PWDF_USB_CONTINUOUS_READER_CONFIG Config)
{
	UNREFERENCED_PARAMETER(Pipe);
	UNREFERENCED_PARAMETER(Config);
	return STATUS_SUCCESS;
}

WDFDEVICE WdfObjectContextGetObject(WDFCONTEXT Context)
{
	return (WDFDEVICE)Context;
}

LONG InterlockedCompareExchange(volatile LONG* Destination, LONG Exchange, LONG Comparand)
{
	LONG prev = *Destination;
	if (prev == Comparand) {
		*Destination = Exchange;
	}
	return prev;
}

LONG InterlockedExchange(volatile LONG* Target, LONG Value)
{
	LONG prev = *Target;
	*Target = Value;
	return prev;
}

VOID WdfWorkItemEnqueue(WDFWORKITEM WorkItem)
{
	UNREFERENCED_PARAMETER(WorkItem);
	g_workItemEnqueueCalls++;
}

PVOID WdfMemoryGetBuffer(WDFMEMORY Memory, size_t* BufferSize)
{
	MOCK_MEMORY* m = (MOCK_MEMORY*)Memory;
	if (BufferSize != NULL) {
		*BufferSize = m->Size;
	}
	return m->Data;
}

NTSTATUS WdfIoQueueRetrieveNextRequest(WDFQUEUE Queue, WDFREQUEST* OutRequest)
{
	UNREFERENCED_PARAMETER(Queue);
	g_queueRetrieveCalls++;
	if (g_queue.Head >= g_queue.Tail) {
		// Deliberately leave *OutRequest untouched (or sentinel) to verify driver
		// does not rely on WDF zeroing *OutRequest on failure.
		return STATUS_NO_MORE_ENTRIES;
	}
	MOCK_REQUEST* req = g_queue.Items[g_queue.Head++];
	req->DequeuedCount++;
	*OutRequest = (WDFREQUEST)req;
	return STATUS_SUCCESS;
}

BOOL QueryPerformanceCounter(LARGE_INTEGER* lpPerformanceCount)
{
	g_perfCounter += 1000;
	lpPerformanceCount->QuadPart = g_perfCounter;
	return TRUE;
}

BOOL QueryPerformanceFrequency(LARGE_INTEGER* lpFrequency)
{
	lpFrequency->QuadPart = 1000000;
	return TRUE;
}

ULONGLONG GetTickCount64(VOID)
{
	return 1000;
}

NTSTATUS WdfRequestRetrieveOutputMemory(WDFREQUEST Request, WDFMEMORY* Memory)
{
	MOCK_REQUEST* req = (MOCK_REQUEST*)Request;
	if (!NT_SUCCESS(g_retrieveMemStatus)) {
		return g_retrieveMemStatus;
	}
	*Memory = (WDFMEMORY)&req->OutputMemory;
	return STATUS_SUCCESS;
}

NTSTATUS WdfMemoryCopyFromBuffer(WDFMEMORY DestinationMemory, size_t DestinationOffset, PVOID Buffer, size_t NumBytesToCopyFrom)
{
	MOCK_MEMORY* m = (MOCK_MEMORY*)DestinationMemory;
	if (!NT_SUCCESS(g_copyFromBufStatus)) {
		return g_copyFromBufStatus;
	}
	if (DestinationOffset + NumBytesToCopyFrom > m->Size) {
		return STATUS_BUFFER_TOO_SMALL;
	}
	memcpy(m->Data + DestinationOffset, Buffer, NumBytesToCopyFrom);
	return STATUS_SUCCESS;
}

VOID WdfRequestSetInformation(WDFREQUEST Request, size_t Information)
{
	MOCK_REQUEST* req = (MOCK_REQUEST*)Request;
	req->Information = Information;
}

VOID WdfRequestComplete(WDFREQUEST Request, NTSTATUS Status)
{
	MOCK_REQUEST* req = (MOCK_REQUEST*)Request;
	if (req == NULL) {
		fprintf(stderr, "FAIL: WdfRequestComplete called with NULL request!\n");
		g_failures++;
		return;
	}
	req->CompletedCount++;
	req->CompletedStatus = Status;
	g_totalCompletedCalls++;
	if (req->CompletedCount > 1) {
		g_doubleCompleteCount++;
	}
}

NTSTATUS WdfRequestRequeue(WDFREQUEST Request)
{
	MOCK_REQUEST* req = (MOCK_REQUEST*)Request;
	if (!NT_SUCCESS(g_requeueStatus)) {
		return g_requeueStatus;
	}
	req->RequeuedCount++;
	if (g_queue.Head > 0) {
		g_queue.Items[--g_queue.Head] = req;
	} else {
		EnqueueMockRequest(req);
	}
	return STATUS_SUCCESS;
}

NTSTATUS WdfWaitLockAcquire(WDFWAITLOCK Lock, LONGLONG* Timeout)
{
	UNREFERENCED_PARAMETER(Timeout);
	if (g_activeContext != NULL && Lock == g_activeContext->ThreeFingerDragLock) {
		g_waitLockAcquireCalls++;
		if (g_setReleaseInProgressOnAcquire > 0 && g_waitLockAcquireCalls == g_setReleaseInProgressOnAcquire) {
			g_activeContext->ThreeFingerDragState.PendingReleaseInProgress = TFD_TRUE;
		}
		if (g_setPendingReleaseOnAcquire > 0 && g_waitLockAcquireCalls == g_setPendingReleaseOnAcquire) {
			g_activeContext->ThreeFingerDragState.PendingRelease = TFD_TRUE;
			g_activeContext->ThreeFingerDragState.PendingReleaseScanTime = 77;
		}
	}
	return STATUS_SUCCESS;
}

VOID WdfWaitLockRelease(WDFWAITLOCK Lock)
{
	UNREFERENCED_PARAMETER(Lock);
}

WDFDEVICE WdfTimerGetParentObject(WDFTIMER Timer)
{
	UNREFERENCED_PARAMETER(Timer);
	return (WDFDEVICE)g_activeContext;
}

BOOLEAN WdfTimerStart(WDFTIMER Timer, LONGLONG DueTime)
{
	UNREFERENCED_PARAMETER(Timer);
	UNREFERENCED_PARAMETER(DueTime);
	g_timerStartCalls++;
	return TRUE;
}

BOOLEAN WdfTimerStop(WDFTIMER Timer, BOOLEAN Wait)
{
	UNREFERENCED_PARAMETER(Timer);
	UNREFERENCED_PARAMETER(Wait);
	g_timerStopCalls++;
	return TRUE;
}

VOID AmtPtpGetSettings(_In_ PDEVICE_CONTEXT DeviceContext, _Out_ PPTP_SETTINGS Settings)
{
	*Settings = DeviceContext->Settings;
}

// ---------------------------------------------------------------------------
// Helpers to initialize DEVICE_CONTEXT and build packets
// ---------------------------------------------------------------------------

static const struct BCM5974_CONFIG g_type2Config = {
	USB_DEVICE_ID_APPLE_WELLSPRING5_ANSI,
	USB_DEVICE_ID_APPLE_WELLSPRING5_ISO,
	USB_DEVICE_ID_APPLE_WELLSPRING5_JIS,
	HAS_INTEGRATED_BUTTON,
	0x84, sizeof(struct TRACKPAD_BUTTON_DATA),
	0x81, DATAFORMAT(TYPE2),
	{ SN_PRESSURE, 0, 300 },
	{ SN_WIDTH, 0, 2048 },
	{ SN_COORD, -4415, 5050 },
	{ SN_COORD, -55, 6680 },
	{ SN_ORIENT, -MAX_FINGER_ORIENTATION, MAX_FINGER_ORIENTATION }
};

static const struct BCM5974_CONFIG g_type5Config = {
	USB_DEVICE_ID_APPLE_MAGICTRACKPAD2,
	USB_DEVICE_ID_APPLE_MAGICTRACKPAD2,
	USB_DEVICE_ID_APPLE_MAGICTRACKPAD2,
	HAS_INTEGRATED_BUTTON,
	0x84, sizeof(struct TRACKPAD_BUTTON_DATA),
	0x83, DATAFORMAT(TYPE5),
	{ SN_PRESSURE, 0, 300 },
	{ SN_WIDTH, 0, 2048 },
	{ SN_COORD, -3678, 3934 },
	{ SN_COORD, -2479, 2586 },
	{ SN_ORIENT, -MAX_FINGER_ORIENTATION, MAX_FINGER_ORIENTATION }
};

static int g_dummyLock = 1;
static int g_dummyInputLock = 5;
static int g_dummyTimer = 2;
static int g_dummyQueue = 3;
static int g_dummyWorkItem = 4;

static void InitDeviceContext(DEVICE_CONTEXT* ctx, const struct BCM5974_CONFIG* cfg)
{
	memset(ctx, 0, sizeof(*ctx));
	ctx->DeviceInfo = cfg;
	ctx->InputQueue = (WDFQUEUE)&g_dummyQueue;
	ctx->InputStateLock = (WDFWAITLOCK)&g_dummyInputLock;
	ctx->ThreeFingerDragLock = (WDFWAITLOCK)&g_dummyLock;
	ctx->ThreeFingerDragTimer = (WDFTIMER)&g_dummyTimer;
	ctx->EmergResetWorkItem = (WDFWORKITEM)&g_dummyWorkItem;
	ctx->IsWellspringModeOn = TRUE;
	ctx->IsSurfaceReportOn = TRUE;
	ctx->IsButtonReportOn = TRUE;
	ctx->IsDeviceActive = 1;
	ctx->PrevPtpReportAux1.Id = (UINT32)-1;
	ctx->PrevPtpReportAux2.Id = (UINT32)-1;
	ctx->Settings.StopPressure = 0xFFFFFFFFu;
	ctx->Settings.StopSize = 0xFFFFFFFFu;
	ctx->Settings.Generation = 1;
	ctx->InputSettingsGeneration = 1;
	TfdInit(&ctx->ThreeFingerDragState);
	g_activeContext = ctx;
}

static TRACKPAD_FINGER_TYPE5 MakeFinger(
	INT rawX,
	INT rawY,
	UCHAR id,
	UCHAR state,
	UCHAR pressure,
	UCHAR size
)
{
	TRACKPAD_FINGER_TYPE5 f;
	memset(&f, 0, sizeof(f));
	f.AbsoluteX = (UINT32)(rawX & 0x1FFF);
	f.AbsoluteY = (UINT32)((-rawY) & 0x1FFF);
	f.Finger = 2; // index
	f.State = state & 0x7;
	f.TouchMajor = 40;
	f.TouchMinor = 30;
	f.Size = size;
	f.Pressure = pressure;
	f.Id = id & 0xF;
	f.Orientation = 4;
	return f;
}

// Allocate an exact-sized heap buffer so AddressSanitizer detects any 1-byte OOB read.
static UCHAR* AllocType5Packet(
	size_t totalBytes,
	UCHAR mtReportId,
	UCHAR button,
	UINT32 timestamp,
	const TRACKPAD_FINGER_TYPE5* fingers,
	size_t fingerCount
)
{
	UCHAR* buf = (UCHAR*)calloc(1, totalBytes ? totalBytes : 1);
	if (!buf) abort();

	if (totalBytes >= sizeof(struct MOUSE_REPORT)) {
		buf[0] = 0x02;
	}
	if (totalBytes >= sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5)) {
		struct TRACKPAD_COMBINED_REPORT_TYPE5* combined = (struct TRACKPAD_COMBINED_REPORT_TYPE5*)buf;
		combined->MTReport.ReportId = mtReportId;
		combined->MTReport.Button = button & 1;
		combined->MTReport.TimestampLow = timestamp & 0x1F;
		combined->MTReport.TimestampHigh = (UINT16)((timestamp >> 5) & 0x1FFF);
	}
	if (fingers != NULL && fingerCount > 0 &&
		totalBytes >= sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5) + fingerCount * sizeof(TRACKPAD_FINGER_TYPE5)) {
		memcpy(buf + sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5),
			fingers,
			fingerCount * sizeof(TRACKPAD_FINGER_TYPE5));
	}
	return buf;
}

// ---------------------------------------------------------------------------
// Test 1: Legacy AmtPtpServiceTouchInputInterrupt request lifecycle & leak paths
// ---------------------------------------------------------------------------

static void TestLegacyRequestCompletionPaths(void)
{
	DEVICE_CONTEXT ctx;
	MOCK_REQUEST req;
	UCHAR packet[HEADER_TYPE2 + FSIZE_TYPE2];
	NTSTATUS st;

	memset(packet, 0, sizeof(packet));

	// 1a. Queue empty -> returns error, zero completions
	ResetMockState();
	InitDeviceContext(&ctx, &g_type2Config);
	st = AmtPtpServiceTouchInputInterrupt(&ctx, packet, sizeof(packet));
	CHECK_EQ_INT(st, STATUS_NO_MORE_ENTRIES, "legacy: empty queue status");
	CHECK_EQ_INT(g_totalCompletedCalls, 0, "legacy: empty queue completes 0 requests");

	// 1b. WdfRequestRetrieveOutputMemory fails -> dequeued request completed once with error
	ResetMockState();
	InitDeviceContext(&ctx, &g_type2Config);
	InitMockRequest(&req, 1);
	EnqueueMockRequest(&req);
	g_retrieveMemStatus = STATUS_INVALID_BUFFER_SIZE;
	st = AmtPtpServiceTouchInputInterrupt(&ctx, packet, sizeof(packet));
	CHECK_EQ_INT(st, STATUS_INVALID_BUFFER_SIZE, "legacy: RetrieveOutputMemory failure status");
	CHECK_EQ_INT(req.DequeuedCount, 1, "legacy: request dequeued once");
	CHECK_EQ_INT(req.CompletedCount, 1, "legacy: RetrieveOutputMemory failure completes request once");
	CHECK_EQ_INT(req.CompletedStatus, STATUS_INVALID_BUFFER_SIZE, "legacy: RetrieveOutputMemory completion status");
	CHECK_EQ_INT(g_doubleCompleteCount, 0, "legacy: zero double completions");

	// 1c. WdfMemoryCopyFromBuffer fails -> dequeued request completed once with error
	ResetMockState();
	InitDeviceContext(&ctx, &g_type2Config);
	InitMockRequest(&req, 2);
	EnqueueMockRequest(&req);
	g_copyFromBufStatus = STATUS_BUFFER_TOO_SMALL;
	st = AmtPtpServiceTouchInputInterrupt(&ctx, packet, sizeof(packet));
	CHECK_EQ_INT(st, STATUS_BUFFER_TOO_SMALL, "legacy: CopyFromBuffer failure status");
	CHECK_EQ_INT(req.DequeuedCount, 1, "legacy: request dequeued once");
	CHECK_EQ_INT(req.CompletedCount, 1, "legacy: CopyFromBuffer failure completes request once");
	CHECK_EQ_INT(req.CompletedStatus, STATUS_BUFFER_TOO_SMALL, "legacy: CopyFromBuffer completion status");
	CHECK_EQ_INT(g_doubleCompleteCount, 0, "legacy: zero double completions");

	// 1d. Success -> request completed once with STATUS_SUCCESS and sizeof(PTP_REPORT)
	ResetMockState();
	InitDeviceContext(&ctx, &g_type2Config);
	InitMockRequest(&req, 3);
	EnqueueMockRequest(&req);
	packet[BUTTON_TYPE2] = 1;
	st = AmtPtpServiceTouchInputInterrupt(&ctx, packet, sizeof(packet));
	CHECK_EQ_INT(st, STATUS_SUCCESS, "legacy: success status");
	CHECK_EQ_INT(req.CompletedCount, 1, "legacy: success completes request once");
	CHECK_EQ_INT(req.CompletedStatus, STATUS_SUCCESS, "legacy: success completion status");
	CHECK_EQ_INT(req.Information, sizeof(PTP_REPORT), "legacy: success info size");
	CHECK_EQ_INT(g_doubleCompleteCount, 0, "legacy: zero double completions");
}

// ---------------------------------------------------------------------------
// Test 2: Type 5 request completion paths (error, success, requeue, pending release)
// ---------------------------------------------------------------------------

static void TestType5RequestCompletionPaths(void)
{
	DEVICE_CONTEXT ctx;
	MOCK_REQUEST req;
	UCHAR* pkt;
	NTSTATUS st;

	// 2a. WdfRequestRetrieveOutputMemory fails -> request completed once with error
	ResetMockState();
	InitDeviceContext(&ctx, &g_type5Config);
	InitMockRequest(&req, 10);
	EnqueueMockRequest(&req);
	g_retrieveMemStatus = STATUS_INVALID_BUFFER_SIZE;
	pkt = AllocType5Packet(sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5), 0x31, 0, 10, NULL, 0);
	st = AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5));
	free(pkt);
	CHECK_EQ_INT(st, STATUS_INVALID_BUFFER_SIZE, "type5: RetrieveOutputMemory failure status");
	CHECK_EQ_INT(req.CompletedCount, 1, "type5: RetrieveOutputMemory failure completes request once");
	CHECK_EQ_INT(req.CompletedStatus, STATUS_INVALID_BUFFER_SIZE, "type5: RetrieveOutputMemory completion status");
	CHECK_EQ_INT(g_doubleCompleteCount, 0, "type5: zero double completions");

	// 2b. WdfMemoryCopyFromBuffer fails -> request completed once with error
	ResetMockState();
	InitDeviceContext(&ctx, &g_type5Config);
	InitMockRequest(&req, 11);
	EnqueueMockRequest(&req);
	g_copyFromBufStatus = STATUS_BUFFER_TOO_SMALL;
	pkt = AllocType5Packet(sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5), 0x31, 0, 10, NULL, 0);
	st = AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5));
	free(pkt);
	CHECK_EQ_INT(st, STATUS_BUFFER_TOO_SMALL, "type5: CopyFromBuffer failure status");
	CHECK_EQ_INT(req.CompletedCount, 1, "type5: CopyFromBuffer failure completes request once");
	CHECK_EQ_INT(req.CompletedStatus, STATUS_BUFFER_TOO_SMALL, "type5: CopyFromBuffer completion status");
	CHECK_EQ_INT(g_doubleCompleteCount, 0, "type5: zero double completions");

	// 2c. Queue empty -> returns error, zero completions
	ResetMockState();
	InitDeviceContext(&ctx, &g_type5Config);
	pkt = AllocType5Packet(sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5), 0x31, 0, 10, NULL, 0);
	st = AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5));
	free(pkt);
	CHECK_EQ_INT(st, STATUS_NO_MORE_ENTRIES, "type5: empty queue status");
	CHECK_EQ_INT(g_totalCompletedCalls, 0, "type5: empty queue completes 0 requests");

	// 2d. Success -> request completed once with STATUS_SUCCESS and sizeof(PTP_REPORT_MT2)
	ResetMockState();
	InitDeviceContext(&ctx, &g_type5Config);
	InitMockRequest(&req, 12);
	EnqueueMockRequest(&req);
	pkt = AllocType5Packet(sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5), 0x31, 1, 20, NULL, 0);
	st = AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5));
	free(pkt);
	CHECK_EQ_INT(st, STATUS_SUCCESS, "type5: success status");
	CHECK_EQ_INT(req.CompletedCount, 1, "type5: success completes request once");
	CHECK_EQ_INT(req.CompletedStatus, STATUS_SUCCESS, "type5: success completion status");
	CHECK_EQ_INT(req.Information, sizeof(PTP_REPORT_MT2), "type5: success info size");
	CHECK_EQ_INT(g_doubleCompleteCount, 0, "type5: zero double completions");

	// 2e. Early PendingReleaseInProgress -> blocks before dequeuing
	ResetMockState();
	InitDeviceContext(&ctx, &g_type5Config);
	InitMockRequest(&req, 13);
	EnqueueMockRequest(&req);
	ctx.ThreeFingerDragState.PendingReleaseInProgress = TFD_TRUE;
	pkt = AllocType5Packet(sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5), 0x31, 0, 21, NULL, 0);
	st = AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5));
	free(pkt);
	CHECK_EQ_INT(st, STATUS_SUCCESS, "type5: PendingReleaseInProgress returns STATUS_SUCCESS");
	CHECK_EQ_INT(g_queueRetrieveCalls, 0, "type5: PendingReleaseInProgress does not dequeue");
	CHECK_EQ_INT(g_totalCompletedCalls, 0, "type5: PendingReleaseInProgress completes 0 requests");

	// 2f. deferFrame with requeue success -> request requeued, NOT completed
	ResetMockState();
	InitDeviceContext(&ctx, &g_type5Config);
	InitMockRequest(&req, 14);
	EnqueueMockRequest(&req);
	g_setReleaseInProgressOnAcquire = 2; // 1st acquire is AmtPtpTryDeliverPendingRelease; 2nd is TFD lock
	pkt = AllocType5Packet(sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5), 0x31, 0, 22, NULL, 0);
	st = AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5));
	free(pkt);
	CHECK_EQ_INT(st, STATUS_SUCCESS, "type5: deferFrame requeue success status");
	CHECK_EQ_INT(req.RequeuedCount, 1, "type5: deferFrame requeues request");
	CHECK_EQ_INT(req.CompletedCount, 0, "type5: deferFrame requeue success does NOT complete request");

	// 2g. deferFrame with requeue failure -> request completed once with requeue error
	ResetMockState();
	InitDeviceContext(&ctx, &g_type5Config);
	InitMockRequest(&req, 15);
	EnqueueMockRequest(&req);
	g_setReleaseInProgressOnAcquire = 2;
	g_requeueStatus = STATUS_CANCELLED;
	pkt = AllocType5Packet(sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5), 0x31, 0, 23, NULL, 0);
	st = AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5));
	free(pkt);
	CHECK_EQ_INT(st, STATUS_CANCELLED, "type5: deferFrame requeue failure status");
	CHECK_EQ_INT(req.CompletedCount, 1, "type5: deferFrame requeue failure completes request once");
	CHECK_EQ_INT(req.CompletedStatus, STATUS_CANCELLED, "type5: deferFrame requeue failure completion status");
	CHECK_EQ_INT(g_doubleCompleteCount, 0, "type5: zero double completions");

	// 2h. deliverPendingNow -> AmtPtpCompleteButtonUpRequest completes request once (no double complete)
	ResetMockState();
	InitDeviceContext(&ctx, &g_type5Config);
	InitMockRequest(&req, 16);
	EnqueueMockRequest(&req);
	g_setPendingReleaseOnAcquire = 2;
	pkt = AllocType5Packet(sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5), 0x31, 0, 24, NULL, 0);
	st = AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5));
	free(pkt);
	CHECK_EQ_INT(st, STATUS_SUCCESS, "type5: deliverPendingNow status");
	CHECK_EQ_INT(req.CompletedCount, 1, "type5: deliverPendingNow completes request once");
	CHECK_EQ_INT(req.CompletedStatus, STATUS_SUCCESS, "type5: deliverPendingNow completion status");
	CHECK_EQ_INT(g_doubleCompleteCount, 0, "type5: zero double completions");
}

// ---------------------------------------------------------------------------
// Test 3: Pre-dequeue validation of length and ReportId == 0x31
// ---------------------------------------------------------------------------

static void TestType5PreDequeueValidation(void)
{
	DEVICE_CONTEXT ctx;
	MOCK_REQUEST req;
	NTSTATUS st;

	// 3a. NULL buffer -> rejected before touching InputQueue
	ResetMockState();
	InitDeviceContext(&ctx, &g_type5Config);
	InitMockRequest(&req, 20);
	EnqueueMockRequest(&req);
	st = AmtPtpServiceTouchInputInterruptType5(&ctx, NULL, 21);
	CHECK_EQ_INT(st, STATUS_INVALID_PARAMETER, "type5: NULL buffer returns STATUS_INVALID_PARAMETER");
	CHECK_EQ_INT(g_queueRetrieveCalls, 0, "type5: NULL buffer does not dequeue");
	CHECK_EQ_INT(QueuePendingCount(), 1, "type5: NULL buffer leaves request queued");
	CHECK_EQ_INT(g_totalCompletedCalls, 0, "type5: NULL buffer completes 0 requests");

	// 3b. Truncated buffers 0..11 bytes (exact heap allocations for ASan) -> rejected before dequeuing
	for (size_t len = 0; len < sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5); len++) {
		ResetMockState();
		InitDeviceContext(&ctx, &g_type5Config);
		InitMockRequest(&req, 21);
		EnqueueMockRequest(&req);
		UCHAR* shortPkt = AllocType5Packet(len, 0x31, 0, 0, NULL, 0);
		st = AmtPtpServiceTouchInputInterruptType5(&ctx, shortPkt, len);
		free(shortPkt);
		CHECK_EQ_INT(st, STATUS_INVALID_BUFFER_SIZE, "type5: short buffer returns STATUS_INVALID_BUFFER_SIZE");
		CHECK_EQ_INT(g_queueRetrieveCalls, 0, "type5: short buffer does not dequeue");
		CHECK_EQ_INT(QueuePendingCount(), 1, "type5: short buffer leaves request queued");
		CHECK_EQ_INT(g_totalCompletedCalls, 0, "type5: short buffer completes 0 requests");
	}

	// 3c. Non-0x31 ReportIds -> dropped cleanly without dequeuing or completing any request
	const UCHAR badIds[] = { 0x00, 0x02, 0x30, 0x90, 0xF7, 0xFC, 0xFE, 0xFF };
	for (size_t i = 0; i < sizeof(badIds) / sizeof(badIds[0]); i++) {
		ResetMockState();
		InitDeviceContext(&ctx, &g_type5Config);
		InitMockRequest(&req, 22);
		EnqueueMockRequest(&req);
		UCHAR* badPkt = AllocType5Packet(sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5) + sizeof(TRACKPAD_FINGER_TYPE5),
			badIds[i], 1, 5, NULL, 0);
		st = AmtPtpServiceTouchInputInterruptType5(&ctx, badPkt,
			sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5) + sizeof(TRACKPAD_FINGER_TYPE5));
		free(badPkt);
		CHECK_EQ_INT(st, STATUS_SUCCESS, "type5: non-0x31 dropped with STATUS_SUCCESS");
		CHECK_EQ_INT(g_queueRetrieveCalls, 0, "type5: non-0x31 does not dequeue");
		CHECK_EQ_INT(QueuePendingCount(), 1, "type5: non-0x31 leaves request queued");
		CHECK_EQ_INT(g_totalCompletedCalls, 0, "type5: non-0x31 completes 0 requests");
	}
}

// ---------------------------------------------------------------------------
// Test 4: Type 5 raw_n bounds under ASan (0-finger, unaligned 13..20B, valid 12+9*N)
// ---------------------------------------------------------------------------

static void TestType5RawNBoundsAndAsan(void)
{
	DEVICE_CONTEXT ctx;
	MOCK_REQUEST req;
	NTSTATUS st;
	const PTP_REPORT_MT2* report;

	// 4a. 12-byte 0-finger packet with button click -> raw_n=0, ContactCount=0, button delivered
	ResetMockState();
	InitDeviceContext(&ctx, &g_type5Config);
	InitMockRequest(&req, 30);
	EnqueueMockRequest(&req);
	UCHAR* zeroPkt = AllocType5Packet(sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5), 0x31, 1, 42, NULL, 0);
	st = AmtPtpServiceTouchInputInterruptType5(&ctx, zeroPkt, sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5));
	free(zeroPkt);
	CHECK_EQ_INT(st, STATUS_SUCCESS, "type5 0-finger: status");
	CHECK_EQ_INT(req.CompletedCount, 1, "type5 0-finger: completed once");
	report = (const PTP_REPORT_MT2*)req.OutputMemory.Data;
	CHECK_EQ_INT(report->ReportID, REPORTID_MULTITOUCH, "type5 0-finger: ReportID");
	CHECK_EQ_INT(report->ContactCount, 0, "type5 0-finger: ContactCount == 0");
	CHECK_EQ_INT(report->IsButtonClicked, 1, "type5 0-finger: button click delivered");
	CHECK_EQ_INT(report->ScanTime, (USHORT)(42 * 10), "type5 0-finger: ScanTime");

	// 4b. Unaligned 13..20-byte packets (exact heap allocations) -> previously caused ASan
	//     heap-buffer-overflow at Mt2Decoder.h:117 because (13-4)/9 == 1.
	//     Now (13..20 - 12)/9 == 0 -> zero OOB reads, ContactCount == 0!
	for (size_t len = sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5) + 1;
		 len < sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5) + sizeof(TRACKPAD_FINGER_TYPE5);
		 len++) {
		ResetMockState();
		InitDeviceContext(&ctx, &g_type5Config);
		InitMockRequest(&req, 31);
		EnqueueMockRequest(&req);
		UCHAR* partialPkt = AllocType5Packet(len, 0x31, 0, 7, NULL, 0);
		st = AmtPtpServiceTouchInputInterruptType5(&ctx, partialPkt, len);
		free(partialPkt);
		CHECK_EQ_INT(st, STATUS_SUCCESS, "type5 partial finger: status");
		CHECK_EQ_INT(req.CompletedCount, 1, "type5 partial finger: completed once");
		report = (const PTP_REPORT_MT2*)req.OutputMemory.Data;
		CHECK_EQ_INT(report->ContactCount, 0, "type5 partial finger: ContactCount == 0 (no OOB read)");
	}

	// 4c. Valid 12 + 9*N packets for N = 1, 2, 5, 6 -> exact ContactCount & coordinates
	const size_t counts[] = { 1, 2, 5, 6 };
	for (size_t ci = 0; ci < sizeof(counts) / sizeof(counts[0]); ci++) {
		size_t n = counts[ci];
		TRACKPAD_FINGER_TYPE5 fingers[6];
		for (size_t i = 0; i < n; i++) {
			fingers[i] = MakeFinger((INT)(100 * (int)(i + 1)), (INT)(200 * (int)(i + 1)), (UCHAR)(i + 1), 0x4, 50, 10);
		}
		size_t pktLen = sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5) + n * sizeof(TRACKPAD_FINGER_TYPE5);
		UCHAR* pkt = AllocType5Packet(pktLen, 0x31, 0, 100, fingers, n);

		ResetMockState();
		InitDeviceContext(&ctx, &g_type5Config);
		InitMockRequest(&req, 32);
		EnqueueMockRequest(&req);
		st = AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, pktLen);
		free(pkt);

		CHECK_EQ_INT(st, STATUS_SUCCESS, "type5 valid N fingers: status");
		CHECK_EQ_INT(req.CompletedCount, 1, "type5 valid N fingers: completed once");
		report = (const PTP_REPORT_MT2*)req.OutputMemory.Data;
		size_t expectedContacts = n > PTP_MAX_CONTACT_POINTS ? PTP_MAX_CONTACT_POINTS : n;
		CHECK_EQ_INT(report->ContactCount, expectedContacts, "type5 valid N fingers: ContactCount");
		for (size_t i = 0; i < expectedContacts; i++) {
			INT expectedX = 100 * (int)(i + 1) - g_type5Config.x.min;
			INT expectedY = 200 * (int)(i + 1) - g_type5Config.y.min;
			CHECK_EQ_INT(report->Contacts[i].ContactID, i + 1, "type5 valid N fingers: ContactID");
			CHECK_EQ_INT(report->Contacts[i].X, expectedX, "type5 valid N fingers: X");
			CHECK_EQ_INT(report->Contacts[i].Y, expectedY, "type5 valid N fingers: Y");
			CHECK_EQ_INT(report->Contacts[i].TipSwitch, 1, "type5 valid N fingers: TipSwitch");
		}
	}
}

// ---------------------------------------------------------------------------
// Test 5: Type 5 IsButtonReportOn & ButtonDisabled 2x2 gating matrix
// ---------------------------------------------------------------------------

static void TestType5ButtonReportGating(void)
{
	const struct {
		BOOL  isButtonReportOn;
		BOOL  buttonDisabled;
		UCHAR expectedClicked;
	} cases[] = {
		{ TRUE,  FALSE, 1 },
		{ FALSE, FALSE, 0 },
		{ TRUE,  TRUE,  0 },
		{ FALSE, TRUE,  0 },
	};

	for (size_t i = 0; i < sizeof(cases) / sizeof(cases[0]); i++) {
		DEVICE_CONTEXT ctx;
		MOCK_REQUEST req;
		NTSTATUS st;
		const PTP_REPORT_MT2* report;

		ResetMockState();
		InitDeviceContext(&ctx, &g_type5Config);
		ctx.IsButtonReportOn = cases[i].isButtonReportOn;
		ctx.Settings.ButtonDisabled = cases[i].buttonDisabled;
		InitMockRequest(&req, 40 + (int)i);
		EnqueueMockRequest(&req);

		UCHAR* pkt = AllocType5Packet(sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5), 0x31, 1, 15, NULL, 0);
		st = AmtPtpServiceTouchInputInterruptType5(&ctx, pkt, sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5));
		free(pkt);

		CHECK_EQ_INT(st, STATUS_SUCCESS, "type5 button gating: status");
		CHECK_EQ_INT(req.CompletedCount, 1, "type5 button gating: completed once");
		report = (const PTP_REPORT_MT2*)req.OutputMemory.Data;
		CHECK_EQ_INT(report->IsButtonClicked, cases[i].expectedClicked, "type5 button gating: IsButtonClicked");
		CHECK_EQ_INT(ctx.PrevIsButtonClicked, cases[i].expectedClicked, "type5 button gating: PrevIsButtonClicked");
	}
}

// ---------------------------------------------------------------------------
// Test 6: Type 5 ButtonReport = 0 resets and gates three-finger drag
// ---------------------------------------------------------------------------

static void FeedUsbType5Frame(
	DEVICE_CONTEXT* ctx,
	UCHAR button,
	UINT32 timestamp,
	const TRACKPAD_FINGER_TYPE5* fingers,
	size_t fingerCount,
	MOCK_REQUEST* outReq
)
{
	size_t pktLen = sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5) + fingerCount * sizeof(TRACKPAD_FINGER_TYPE5);
	UCHAR* pkt = AllocType5Packet(pktLen, 0x31, button, timestamp, fingers, fingerCount);
	InitMockRequest(outReq, (int)timestamp);
	EnqueueMockRequest(outReq);
	NTSTATUS st = AmtPtpServiceTouchInputInterruptType5(ctx, pkt, pktLen);
	free(pkt);
	CHECK_EQ_INT(st, STATUS_SUCCESS, "usb tfd: frame status");
	CHECK_EQ_INT(outReq->CompletedCount, 1, "usb tfd: frame completed once");
}

static void TestType5ButtonReportOffThreeFingerDragGating(void)
{
	// Path A: ButtonReport = 0, SurfaceReport = 1 before 3-finger gesture.
	// 3 fingers moving past deadzone must keep IsButtonClicked == 0 and TFD IDLE,
	// while reporting 3 surface contacts normally.
	{
		DEVICE_CONTEXT ctx;
		MOCK_REQUEST req;
		const PTP_REPORT_MT2* report;

		ResetMockState();
		InitDeviceContext(&ctx, &g_type5Config);
		ctx.Settings.ThreeFingerDrag = TRUE;
		ctx.Settings.ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
		ctx.IsButtonReportOn = FALSE;
		ctx.IsSurfaceReportOn = TRUE;

		TRACKPAD_FINGER_TYPE5 f1[3] = {
			MakeFinger(-2678, -1479, 1, 0x4, 80, 10), // (1000, 1000)
			MakeFinger(-2478, -1479, 2, 0x4, 80, 10), // (1200, 1000)
			MakeFinger(-2278, -1479, 3, 0x4, 80, 10), // (1400, 1000)
		};
		FeedUsbType5Frame(&ctx, 0, 100, f1, 3, &req);
		report = (const PTP_REPORT_MT2*)req.OutputMemory.Data;
		CHECK_EQ_INT(ctx.ThreeFingerDragState.Phase, TFD_STATE_IDLE, "USB Path A: frame1 keeps TFD IDLE");
		CHECK_EQ_INT(report->IsButtonClicked, 0, "USB Path A: frame1 IsButtonClicked == 0");
		CHECK_EQ_INT(report->ContactCount, 3, "USB Path A: frame1 passes through 3 contacts");
		CHECK_EQ_INT(report->Contacts[0].X, 1000, "USB Path A: frame1 contact0 X");
		CHECK_EQ_INT(report->Contacts[0].Y, 1000, "USB Path A: frame1 contact0 Y");

		TRACKPAD_FINGER_TYPE5 f2[3] = {
			MakeFinger(-2578, -1479, 1, 0x4, 80, 10), // (1100, 1000)
			MakeFinger(-2378, -1479, 2, 0x4, 80, 10), // (1300, 1000)
			MakeFinger(-2178, -1479, 3, 0x4, 80, 10), // (1500, 1000)
		};
		FeedUsbType5Frame(&ctx, 0, 110, f2, 3, &req);
		report = (const PTP_REPORT_MT2*)req.OutputMemory.Data;
		CHECK_EQ_INT(ctx.ThreeFingerDragState.Phase, TFD_STATE_IDLE, "USB Path A: frame2 keeps TFD IDLE");
		CHECK_EQ_INT(report->IsButtonClicked, 0, "USB Path A: frame2 IsButtonClicked == 0");
		CHECK_EQ_INT(report->ContactCount, 3, "USB Path A: frame2 passes through 3 contacts");
		CHECK_EQ_INT(report->Contacts[0].X, 1100, "USB Path A: frame2 contact0 X");
		CHECK_EQ_INT(report->Contacts[0].Y, 1000, "USB Path A: frame2 contact0 Y");
	}

	// Path B: Enter TFD_STATE_DRAGGING under ButtonReport = 1, then turn ButtonReport = 0
	// (leaving SurfaceReport = 1). Verify TFD resets to IDLE, stops timer, delivers button-up,
	// subsequent 3-finger frames stay IsButtonClicked == 0 with contacts intact, and re-enabling
	// ButtonReport = 1 allows a fresh 3-finger drag.
	{
		DEVICE_CONTEXT ctx;
		MOCK_REQUEST req;
		MOCK_REQUEST releaseReq;
		const PTP_REPORT_MT2* report;

		ResetMockState();
		InitDeviceContext(&ctx, &g_type5Config);
		ctx.Settings.ThreeFingerDrag = TRUE;
		ctx.Settings.ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;

		TRACKPAD_FINGER_TYPE5 f1[3] = {
			MakeFinger(-2678, -1479, 1, 0x4, 80, 10), // (1000, 1000)
			MakeFinger(-2478, -1479, 2, 0x4, 80, 10), // (1200, 1000)
			MakeFinger(-2278, -1479, 3, 0x4, 80, 10), // (1400, 1000)
		};
		FeedUsbType5Frame(&ctx, 0, 200, f1, 3, &req);
		CHECK_EQ_INT(ctx.ThreeFingerDragState.Phase, TFD_STATE_ARMED, "USB Path B: frame1 enters ARMED");

		TRACKPAD_FINGER_TYPE5 f2[3] = {
			MakeFinger(-2578, -1479, 1, 0x4, 80, 10), // (1100, 1000)
			MakeFinger(-2378, -1479, 2, 0x4, 80, 10), // (1300, 1000)
			MakeFinger(-2178, -1479, 3, 0x4, 80, 10), // (1500, 1000)
		};
		FeedUsbType5Frame(&ctx, 0, 210, f2, 3, &req);
		report = (const PTP_REPORT_MT2*)req.OutputMemory.Data;
		CHECK_EQ_INT(ctx.ThreeFingerDragState.Phase, TFD_STATE_DRAGGING, "USB Path B: frame2 enters DRAGGING");
		CHECK_EQ_INT(report->IsButtonClicked, 1, "USB Path B: active drag IsButtonClicked == 1");

		// Simulate REPORTID_FUNCSWITCH(ButtonReport = 0, SurfaceReport = 1)
		InitMockRequest(&releaseReq, 215);
		EnqueueMockRequest(&releaseReq);
		int stopsBefore = g_timerStopCalls;
		ctx.IsButtonReportOn = FALSE;
		AmtPtpResetThreeFingerDrag(&ctx);
		CHECK(g_timerStopCalls > stopsBefore, "USB Path B: WdfTimerStop called on reset");
		CHECK_EQ_INT(ctx.ThreeFingerDragState.Phase, TFD_STATE_IDLE, "USB Path B: TFD reset to IDLE");
		CHECK_EQ_INT(releaseReq.CompletedCount, 1, "USB Path B: button-up release delivered");
		report = (const PTP_REPORT_MT2*)releaseReq.OutputMemory.Data;
		CHECK_EQ_INT(report->IsButtonClicked, 0, "USB Path B: button-up IsButtonClicked == 0");
		CHECK_EQ_INT(report->ContactCount, 0, "USB Path B: button-up ContactCount == 0");

		// Subsequent 3-finger frame while ButtonReport = 0 must NOT re-enter drag
		TRACKPAD_FINGER_TYPE5 f3[3] = {
			MakeFinger(-2478, -1479, 1, 0x4, 80, 10), // (1200, 1000)
			MakeFinger(-2278, -1479, 2, 0x4, 80, 10), // (1400, 1000)
			MakeFinger(-2078, -1479, 3, 0x4, 80, 10), // (1600, 1000)
		};
		FeedUsbType5Frame(&ctx, 0, 220, f3, 3, &req);
		report = (const PTP_REPORT_MT2*)req.OutputMemory.Data;
		CHECK_EQ_INT(ctx.ThreeFingerDragState.Phase, TFD_STATE_IDLE, "USB Path B: stays IDLE while ButtonReport=0");
		CHECK_EQ_INT(report->IsButtonClicked, 0, "USB Path B: post-switch IsButtonClicked == 0");
		CHECK_EQ_INT(report->ContactCount, 3, "USB Path B: post-switch 3 contacts preserved");

		// Re-enable ButtonReport = 1 and verify new 3-finger drag works
		ctx.IsButtonReportOn = TRUE;
		FeedUsbType5Frame(&ctx, 0, 230, f3, 3, &req);
		CHECK_EQ_INT(ctx.ThreeFingerDragState.Phase, TFD_STATE_ARMED, "USB Path B: re-enabled enters ARMED");

		TRACKPAD_FINGER_TYPE5 f4[3] = {
			MakeFinger(-2378, -1479, 1, 0x4, 80, 10), // (1300, 1000)
			MakeFinger(-2178, -1479, 2, 0x4, 80, 10), // (1500, 1000)
			MakeFinger(-1978, -1479, 3, 0x4, 80, 10), // (1700, 1000)
		};
		FeedUsbType5Frame(&ctx, 0, 240, f4, 3, &req);
		report = (const PTP_REPORT_MT2*)req.OutputMemory.Data;
		CHECK_EQ_INT(ctx.ThreeFingerDragState.Phase, TFD_STATE_DRAGGING, "USB Path B: re-enabled enters DRAGGING");
		CHECK_EQ_INT(report->IsButtonClicked, 1, "USB Path B: re-enabled IsButtonClicked == 1");
	}

	// Edge case: ButtonReport = 0 while in TFD_STATE_LIFT_DELAY resets state and cancels timer.
	{
		DEVICE_CONTEXT ctx;
		MOCK_REQUEST req;
		MOCK_REQUEST releaseReq;
		const PTP_REPORT_MT2* report;

		ResetMockState();
		InitDeviceContext(&ctx, &g_type5Config);
		ctx.Settings.ThreeFingerDrag = TRUE;
		ctx.Settings.ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;

		TRACKPAD_FINGER_TYPE5 f1[3] = {
			MakeFinger(-2678, -1479, 1, 0x4, 80, 10),
			MakeFinger(-2478, -1479, 2, 0x4, 80, 10),
			MakeFinger(-2278, -1479, 3, 0x4, 80, 10),
		};
		TRACKPAD_FINGER_TYPE5 f2[3] = {
			MakeFinger(-2578, -1479, 1, 0x4, 80, 10),
			MakeFinger(-2378, -1479, 2, 0x4, 80, 10),
			MakeFinger(-2178, -1479, 3, 0x4, 80, 10),
		};
		FeedUsbType5Frame(&ctx, 0, 300, f1, 3, &req);
		FeedUsbType5Frame(&ctx, 0, 310, f2, 3, &req);
		CHECK_EQ_INT(ctx.ThreeFingerDragState.Phase, TFD_STATE_DRAGGING, "USB LiftDelay: entered DRAGGING");

		// Lift all fingers -> enters LIFT_DELAY
		FeedUsbType5Frame(&ctx, 0, 320, NULL, 0, &req);
		CHECK_EQ_INT(ctx.ThreeFingerDragState.Phase, TFD_STATE_LIFT_DELAY, "USB LiftDelay: entered LIFT_DELAY");

		InitMockRequest(&releaseReq, 325);
		EnqueueMockRequest(&releaseReq);
		int stopsBefore = g_timerStopCalls;
		ctx.IsButtonReportOn = FALSE;
		AmtPtpResetThreeFingerDrag(&ctx);
		CHECK(g_timerStopCalls > stopsBefore, "USB LiftDelay: WdfTimerStop called");
		CHECK_EQ_INT(ctx.ThreeFingerDragState.Phase, TFD_STATE_IDLE, "USB LiftDelay: reset to IDLE");
		CHECK_EQ_INT(releaseReq.CompletedCount, 1, "USB LiftDelay: button-up delivered");
		report = (const PTP_REPORT_MT2*)releaseReq.OutputMemory.Data;
		CHECK_EQ_INT(report->IsButtonClicked, 0, "USB LiftDelay: button-up IsButtonClicked == 0");
	}

	// Independent semantics: ButtonDisabled = TRUE with IsButtonReportOn = TRUE
	// suppresses physical click while still allowing three-finger drag.
	{
		DEVICE_CONTEXT ctx;
		MOCK_REQUEST req;
		const PTP_REPORT_MT2* report;

		ResetMockState();
		InitDeviceContext(&ctx, &g_type5Config);
		ctx.Settings.ButtonDisabled = TRUE;
		ctx.Settings.ThreeFingerDrag = TRUE;
		ctx.Settings.ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
		ctx.IsButtonReportOn = TRUE;

		TRACKPAD_FINGER_TYPE5 oneFinger[1] = { MakeFinger(-2678, -1479, 1, 0x4, 80, 10) };
		FeedUsbType5Frame(&ctx, 1, 400, oneFinger, 1, &req);
		report = (const PTP_REPORT_MT2*)req.OutputMemory.Data;
		CHECK_EQ_INT(report->IsButtonClicked, 0, "USB ButtonDisabled: physical click suppressed");

		TRACKPAD_FINGER_TYPE5 f1[3] = {
			MakeFinger(-2678, -1479, 1, 0x4, 80, 10),
			MakeFinger(-2478, -1479, 2, 0x4, 80, 10),
			MakeFinger(-2278, -1479, 3, 0x4, 80, 10),
		};
		TRACKPAD_FINGER_TYPE5 f2[3] = {
			MakeFinger(-2578, -1479, 1, 0x4, 80, 10),
			MakeFinger(-2378, -1479, 2, 0x4, 80, 10),
			MakeFinger(-2178, -1479, 3, 0x4, 80, 10),
		};
		FeedUsbType5Frame(&ctx, 0, 410, f1, 3, &req);
		FeedUsbType5Frame(&ctx, 0, 420, f2, 3, &req);
		report = (const PTP_REPORT_MT2*)req.OutputMemory.Data;
		CHECK_EQ_INT(ctx.ThreeFingerDragState.Phase, TFD_STATE_DRAGGING, "USB ButtonDisabled: TFD still enters DRAGGING");
		CHECK_EQ_INT(report->IsButtonClicked, 1, "USB ButtonDisabled: TFD still emits IsButtonClicked == 1");
	}
}

int main(void)
{
	TestLegacyRequestCompletionPaths();
	TestType5RequestCompletionPaths();
	TestType5PreDequeueValidation();
	TestType5RawNBoundsAndAsan();
	TestType5ButtonReportGating();
	TestType5ButtonReportOffThreeFingerDragGating();

	if (g_failures > 0) {
		fprintf(stderr, "FAILED: %d of %d checks failed.\n", g_failures, g_checks);
		return 1;
	}

	printf("PASSED: %d checks across USB interrupt request completion, ReportId 0x31, IsButtonReportOn, and Type 5 bounds.\n", g_checks);
	return 0;
}
