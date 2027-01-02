/*
 * Host-side unit tests for AmtPtpDeviceUsbUm D0Entry Wellspring recovery,
 * requested-collection tracking across D0Exit/D0Entry, and D3Final teardown.
 *
 * Compiles the real AmtPtpDeviceUsbUm/Device.c and AmtPtpDeviceUsbUm/Hid.c
 * against deterministic WDF/USB shims.
 */

#define _POSIX_C_SOURCE 200809L

#include <driver.h>
#include <usb_fake_runtime.h>

#include <assert.h>
#include <pthread.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

typedef USB_FAKE_REQUEST    MOCK_REQUEST;
typedef USB_FAKE_PAUSE_GATE MOCK_PAUSE_GATE;

#define PauseGateInit(g)            UsbFakePauseGateInit(g)
#define PauseGateDestroy(g)         UsbFakePauseGateDestroy(g)
#define PauseGateArm(g, t)          UsbFakePauseGateArm((g), (t))
#define PauseGateHitIfArmed(g)      UsbFakePauseGateHitIfArmed(g)
#define PauseGateWaitUntilPaused(g) UsbFakePauseGateWaitUntilPaused(g)
#define PauseGateResume(g)          UsbFakePauseGateResume(g)

typedef struct _MOCK_STATE {
	DEVICE_CONTEXT ctx;
	pthread_mutex_t stateLock;
	BOOLEAN stateLockInitialized;
	int usbControlTransferCalls;
	int usbModeReadCalls;
	int usbModeWriteCalls;
	int usbModeWriteOnCalls;
	int usbHapticWriteCalls;
	int resetThreeFingerDragCalls;
	NTSTATUS usbControlStatus;
	int failNextWellspringCalls;   /* number of upcoming Wellspring mode writes/reads to fail */
	int failNextWellspringWriteCalls; /* number of upcoming Wellspring mode writes to fail */
	NTSTATUS failWellspringStatus;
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
	/* Deterministic pause gates for concurrency tests */
	MOCK_PAUSE_GATE pauseBeforeWellspringOnWrite;
	MOCK_PAUSE_GATE pauseAfterWellspringOffLockRelease;
	MOCK_PAUSE_GATE pauseAfterFailedEmergResetLockRelease;
	MOCK_PAUSE_GATE pauseBeforeRetryTimerStart;
	BOOLEAN sawWellspringOffWrite;
	int failedWellspringWriteCount;
} MOCK_STATE;

static MOCK_STATE g_mock;

static VOID HookResetThreeFingerDrag(PDEVICE_CONTEXT ctx)
{
	UNREFERENCED_PARAMETER(ctx);
	pthread_mutex_lock(&g_mock.stateLock);
	g_mock.resetThreeFingerDragCalls++;
	pthread_mutex_unlock(&g_mock.stateLock);
}

static PVOID HookGetContext(WDFOBJECT obj)
{
	UNREFERENCED_PARAMETER(obj);
	return &g_mock.ctx;
}

static VOID HookWaitLockRelease(WDFWAITLOCK l)
{
	USB_FAKE_WAITLOCK *lock = (USB_FAKE_WAITLOCK *)l;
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

static NTSTATUS HookWorkItemCreate(WDF_WORKITEM_CONFIG *c, PWDF_OBJECT_ATTRIBUTES a, WDFWORKITEM *w)
{
	UNREFERENCED_PARAMETER(a);
	g_mock.workItemFunc = c->EvtWorkItemFunc;
	*w = (WDFWORKITEM)(intptr_t)0x1001;
	return STATUS_SUCCESS;
}

static VOID HookWorkItemEnqueue(WDFWORKITEM w)
{
	UNREFERENCED_PARAMETER(w);
	g_mock.workItemEnqueueCount++;
	g_mock.workItemQueued = TRUE;
}

static VOID HookWorkItemFlush(WDFWORKITEM w)
{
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

static NTSTATUS HookTimerCreate(WDF_TIMER_CONFIG *c, PWDF_OBJECT_ATTRIBUTES a, WDFTIMER *t)
{
	UNREFERENCED_PARAMETER(a);
	if (c->EvtTimerFunc == AmtPtpEvtEmergResetRetryTimer) {
		g_mock.timerFunc = c->EvtTimerFunc;
		*t = (WDFTIMER)(intptr_t)0x2001;
	} else {
		*t = (WDFTIMER)(intptr_t)0x2002;
	}
	return STATUS_SUCCESS;
}

static BOOLEAN HookTimerStart(WDFTIMER t, LONGLONG dueTime)
{
	UNREFERENCED_PARAMETER(t);
	UNREFERENCED_PARAMETER(dueTime);
	PauseGateHitIfArmed(&g_mock.pauseBeforeRetryTimerStart);
	pthread_mutex_lock(&g_mock.stateLock);
	g_mock.timerStartCount++;
	g_mock.timerActive = TRUE;
	pthread_mutex_unlock(&g_mock.stateLock);
	return TRUE;
}

static BOOLEAN HookTimerStop(WDFTIMER t, BOOLEAN wait)
{
	UNREFERENCED_PARAMETER(t);
	UNREFERENCED_PARAMETER(wait);
	pthread_mutex_lock(&g_mock.stateLock);
	g_mock.timerStopCount++;
	g_mock.timerActive = FALSE;
	pthread_mutex_unlock(&g_mock.stateLock);
	return TRUE;
}

static NTSTATUS HookIoTargetStart(WDFIOTARGET t)
{
	UNREFERENCED_PARAMETER(t);
	if (NT_SUCCESS(g_mock.ioTargetStartStatus)) {
		g_mock.ioTargetStarted = TRUE;
	}
	return g_mock.ioTargetStartStatus;
}

static VOID HookIoTargetStop(WDFIOTARGET t, WDF_IO_TARGET_SENT_IO_ACTION a)
{
	UNREFERENCED_PARAMETER(t);
	UNREFERENCED_PARAMETER(a);
	g_mock.ioTargetStarted = FALSE;
}

static NTSTATUS HookUsbControlTransfer(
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

static void CleanupMockDevice(void)
{
	UsbFakeDestroySrwLock(&g_mock.ctx.SettingsLock);
	if (g_mock.stateLockInitialized) {
		PauseGateDestroy(&g_mock.pauseBeforeWellspringOnWrite);
		PauseGateDestroy(&g_mock.pauseAfterWellspringOffLockRelease);
		PauseGateDestroy(&g_mock.pauseAfterFailedEmergResetLockRelease);
		PauseGateDestroy(&g_mock.pauseBeforeRetryTimerStart);
		pthread_mutex_destroy(&g_mock.stateLock);
		g_mock.stateLockInitialized = FALSE;
	}
	UsbFakeRuntimeReset();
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
	g_mock.usbControlStatus = STATUS_SUCCESS;
	g_mock.failWellspringStatus = STATUS_IO_TIMEOUT;
	g_mock.ioTargetStartStatus = STATUS_SUCCESS;
	g_mock.runWorkItemOnFlush = TRUE;

	g_usb_fake.defaultDeviceContext = &g_mock.ctx;
	g_usb_fake.hooks.GetContext = HookGetContext;
	g_usb_fake.hooks.WaitLockRelease = HookWaitLockRelease;
	g_usb_fake.hooks.WorkItemCreate = HookWorkItemCreate;
	g_usb_fake.hooks.WorkItemEnqueue = HookWorkItemEnqueue;
	g_usb_fake.hooks.WorkItemFlush = HookWorkItemFlush;
	g_usb_fake.hooks.TimerCreate = HookTimerCreate;
	g_usb_fake.hooks.TimerStart = HookTimerStart;
	g_usb_fake.hooks.TimerStop = HookTimerStop;
	g_usb_fake.hooks.IoTargetStart = HookIoTargetStart;
	g_usb_fake.hooks.IoTargetStop = HookIoTargetStop;
	g_usb_fake.hooks.UsbControlTransfer = HookUsbControlTransfer;
	g_usb_fake.hooks.ResetThreeFingerDrag = HookResetThreeFingerDrag;

	WDFDEVICE dev = (WDFDEVICE)&g_mock.ctx;
	assert(NT_SUCCESS(AmtPtpCreateDevice((WDFDRIVER)(intptr_t)1, NULL)));
	assert(NT_SUCCESS(AmtPtpEvtDevicePrepareHardware(dev, NULL, NULL)));
	assert(g_mock.ctx.DeviceInfo != NULL);
	assert(g_mock.ctx.DeviceInfo->tp_type == TYPE5);
	assert(g_mock.ctx.WellspringModeLock != NULL);
	assert(g_mock.ctx.EmergResetRetryTimer != NULL);
	assert(g_mock.ctx.EmergResetWorkItem != NULL);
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
	CleanupMockDevice();
	printf("PASSED: All 20 USB D0Entry recovery, requested-collection, concurrency, and D3Final teardown tests.\n");
	return 0;
}
