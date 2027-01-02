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

#include <driver.h>
#include <usb_fake_runtime.h>
#include <Mt2Decoder.h>

#include <pthread.h>
#include <sched.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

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

typedef USB_FAKE_WAITLOCK MOCK_WAITLOCK;
typedef USB_FAKE_QUEUE    MOCK_QUEUE;

typedef struct _MOCK_REQUEST {
	USB_FAKE_REQUEST Base;
	UCHAR            Storage[256];
} MOCK_REQUEST;

static USB_FAKE_PAUSE_GATE gBeforeInputLockGate;

static NTSTATUS HookWaitLockAcquire(WDFWAITLOCK lock, LONGLONG *timeout)
{
	USB_FAKE_WAITLOCK *wl = (USB_FAKE_WAITLOCK *)lock;
	UNREFERENCED_PARAMETER(timeout);
	if (wl->tag == 1) {
		/* Pause hook right before acquiring InputStateLock. */
		UsbFakePauseGateHitIfArmed(&gBeforeInputLockGate);
	}
	pthread_mutex_lock(&wl->mutex);
	return STATUS_SUCCESS;
}

static NTSTATUS HookMemoryCopyFromBuffer(WDFMEMORY mem, size_t offset, PVOID src, size_t len)
{
	USB_FAKE_MEMORY *m = (USB_FAKE_MEMORY *)mem;
	CHECK(offset + len <= m->len);
	memcpy((UCHAR *)m->buf + offset, src, len);
	return STATUS_SUCCESS;
}

static VOID MockQueuePush(MOCK_QUEUE *q, MOCK_REQUEST *req)
{
	CHECK(UsbFakeQueueCount(q) < USB_FAKE_QUEUE_CAPACITY);
	UsbFakeQueuePush(q, (WDFREQUEST)&req->Base);
}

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
	UsbFakeRuntimeReset();
	g_usb_fake.hooks.WaitLockAcquire = HookWaitLockAcquire;
	g_usb_fake.hooks.MemoryCopyFromBuffer = HookMemoryCopyFromBuffer;

	memset(ctx, 0, sizeof(*ctx));
	UsbFakeQueueInit(queue);
	memset(inputLock, 0, sizeof(*inputLock));
	memset(tfdLock, 0, sizeof(*tfdLock));

	pthread_mutex_init(&inputLock->mutex, NULL);
	inputLock->tag = 1; /* InputStateLock */
	pthread_mutex_init(&tfdLock->mutex, NULL);
	InitializeSRWLock(&ctx->SettingsLock);

	ctx->DeviceInfo = &gMt2Config;
	ctx->InputQueue = (WDFQUEUE)queue;
	ctx->InputStateLock = (WDFWAITLOCK)inputLock;
	ctx->ThreeFingerDragLock = (WDFWAITLOCK)tfdLock;
	ctx->IsWellspringModeOn = TRUE;
	ctx->IsSurfaceReportOn = TRUE;
	ctx->IsButtonReportOn = TRUE;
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
	UsbFakeDestroySrwLock(&ctx->SettingsLock);
	pthread_mutex_destroy(&tfdLock->mutex);
	pthread_mutex_destroy(&inputLock->mutex);
	UsbFakeQueueDestroy(queue);
}

static VOID InitMockRequest(MOCK_REQUEST* req)
{
	memset(req, 0, sizeof(*req));
	req->Base.outMem.buf = req->Storage;
	req->Base.outMem.len = sizeof(PTP_REPORT_MT2);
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
	UsbFakePauseGateInit(&gBeforeInputLockGate);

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
	pthread_mutex_lock(&gBeforeInputLockGate.mutex);
	gBeforeInputLockGate.armed = TRUE;
	gBeforeInputLockGate.paused = FALSE;
	gBeforeInputLockGate.resume = FALSE;
	CHECK(pthread_create(&t1, NULL, RunSingleCompletion, &comp1Args) == 0);
	gBeforeInputLockGate.targetThread = t1;
	pthread_mutex_unlock(&gBeforeInputLockGate.mutex);

	/* Wait deterministically until Completion 1 is paused before InputStateLock. */
	UsbFakePauseGateWaitUntilPaused(&gBeforeInputLockGate);

	/* While Completion 1 is paused, reload settings to generation N+1 = 2 (StopPressure = 20). */
	AcquireSRWLockExclusive(&ctx.SettingsLock);
	ctx.Settings.StopPressure = 20;
	ctx.Settings.Generation = 2;
	ReleaseSRWLockExclusive(&ctx.SettingsLock);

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
	UsbFakePauseGateResume(&gBeforeInputLockGate);
	CHECK(pthread_join(t1, NULL) == 0);
	CHECK(NT_SUCCESS(comp1Args.Result));
	UsbFakePauseGateDisarm(&gBeforeInputLockGate);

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

	CHECK(__atomic_load_n(&req1.Base.completedCount, __ATOMIC_ACQUIRE) == 1);
	CHECK(__atomic_load_n(&req2.Base.completedCount, __ATOMIC_ACQUIRE) == 1);
	memcpy(&out1, req1.Storage, sizeof(out1));
	memcpy(&out2, req2.Storage, sizeof(out2));
	CHECK(out1.ContactCount == 1);
	CHECK(out1.Contacts[0].X == expectedLockedX);
	CHECK(out1.Contacts[0].Y == expectedLockedY);
	CHECK(out2.ContactCount == 1);
	CHECK(out2.Contacts[0].X == expectedLockedX);
	CHECK(out2.Contacts[0].Y == expectedLockedY);

	UsbFakePauseGateDestroy(&gBeforeInputLockGate);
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
	UsbFakePauseGateInit(&gBeforeInputLockGate);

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

	pthread_mutex_lock(&gBeforeInputLockGate.mutex);
	gBeforeInputLockGate.armed = TRUE;
	gBeforeInputLockGate.paused = FALSE;
	gBeforeInputLockGate.resume = FALSE;
	CHECK(pthread_create(&t1, NULL, RunSingleCompletion, &comp1Args) == 0);
	gBeforeInputLockGate.targetThread = t1;
	pthread_mutex_unlock(&gBeforeInputLockGate.mutex);

	UsbFakePauseGateWaitUntilPaused(&gBeforeInputLockGate);

	/* Reload wraps generation UINT64_MAX -> 0 and enables ButtonDisabled. */
	AcquireSRWLockExclusive(&ctx.SettingsLock);
	ctx.Settings.ButtonDisabled = TRUE;
	ctx.Settings.Generation = ctx.Settings.Generation + 1; /* wraps to 0 */
	ReleaseSRWLockExclusive(&ctx.SettingsLock);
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
	UsbFakePauseGateResume(&gBeforeInputLockGate);
	CHECK(pthread_join(t1, NULL) == 0);
	CHECK(NT_SUCCESS(comp1Args.Result));
	UsbFakePauseGateDisarm(&gBeforeInputLockGate);

	/* Verify generation stays 0 (no rollback to UINT64_MAX) and ButtonDisabled=TRUE applied. */
	CHECK(ctx.InputSettingsGeneration == 0ULL);
	CHECK(ctx.PrevPtpReportAux1.Id == 7);
	CHECK(ctx.PrevIsButtonClicked == 0);

	memcpy(&out1, req1.Storage, sizeof(out1));
	memcpy(&out2, req2.Storage, sizeof(out2));
	CHECK(out1.IsButtonClicked == 0);
	CHECK(out2.IsButtonClicked == 0);

	UsbFakePauseGateDestroy(&gBeforeInputLockGate);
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
		AcquireSRWLockExclusive(&st->Ctx.SettingsLock);
		st->Ctx.Settings.ButtonDisabled = (iter & 1) ? TRUE : FALSE;
		st->Ctx.Settings.StopPressure = (iter & 1) ? 25 : 10;
		st->Ctx.Settings.StopSize = (iter & 1) ? 18 : 8;
		st->Ctx.Settings.IgnoreButtonFinger = (iter & 1) ? TRUE : FALSE;
		st->Ctx.Settings.IgnoreNearFingers = (iter & 1) ? FALSE : TRUE;
		st->Ctx.Settings.PalmRejection = (iter & 1) ? TRUE : FALSE;
		st->Ctx.Settings.InvertMovement = (iter & 1) ? TRUE : FALSE;
		st->Ctx.Settings.Generation++;
		ReleaseSRWLockExclusive(&st->Ctx.SettingsLock);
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
		req->Base.outMem.buf = req->Storage;
		req->Base.outMem.len = sizeof(PTP_REPORT_MT2);
		req->Base.heapAllocated = TRUE;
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
	UsbFakePauseGateInit(&gBeforeInputLockGate);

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
	AcquireSRWLockShared(&st.Ctx.SettingsLock);
	CHECK((LONGLONG)(st.Ctx.Settings.Generation - st.Ctx.InputSettingsGeneration) >= 0);
	ReleaseSRWLockShared(&st.Ctx.SettingsLock);

	UsbFakePauseGateDestroy(&gBeforeInputLockGate);
	DestroyMockDevice(&st.Ctx, &st.Queue, &st.InputLock, &st.TfdLock);
	printf("PASS: TestConcurrentUsbInterruptType5Stress\n");
}

int main(void)
{
	TestDeterministicTwoCompletionReloadNoRollback();
	TestDeterministicGenerationWraparound();
	TestConcurrentUsbInterruptType5Stress();

	if (gFailures != 0) {
		fprintf(stderr, "FAILED: %d check(s) failed out of %ld.\n", gFailures, (long)gChecks);
		return 1;
	}

	printf("PASSED: %ld checks across all USB InputInterrupt concurrency and generation-ordering scenarios.\n",
		(long)gChecks);
	return 0;
}
