// Input.c: Input handler routines

#include <Driver.h>
#include <Mt2Decoder.h>
#include "Input.tmh"

_IRQL_requires_max_(DISPATCH_LEVEL)
static BOOLEAN
PtpFilterTryDeliverPendingRelease(
	_In_ PDEVICE_CONTEXT DeviceContext
);

static VOID
PtpFilterArmRecoveryTimerForEpoch(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ LONG ExpectedEpoch,
	_In_ LONGLONG Timeout
)
{
	if ((ExpectedEpoch & 1) == 0) {
		return;
	}

	WdfSpinLockAcquire(DeviceContext->RecoveryLock);
	if (DeviceContext->PowerEpoch == ExpectedEpoch) {
		WdfTimerStart(DeviceContext->HidTransportRecoveryTimer, Timeout);
	}
	WdfSpinLockRelease(DeviceContext->RecoveryLock);
}

// A bad Bluetooth packet need not mean that the pad has left multitouch mode.
// Retry on a fresh stack, then back off if the transport keeps failing.
#define BT_FAST_READ_RETRIES 4U
#define BT_MAX_BACKOFF_STEP 5U

static VOID
PtpFilterScheduleTransportRecovery(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ LONG ExpectedEpoch,
	_In_ NTSTATUS Status
)
{
	ULONG delayMs = 3000;

	if ((ExpectedEpoch & 1) == 0) {
		return;
	}

	WdfSpinLockAcquire(DeviceContext->RecoveryLock);
	if (DeviceContext->PowerEpoch == ExpectedEpoch &&
		DeviceContext->DeviceConfigured != FALSE) {
		if (Status == STATUS_DEVICE_DATA_ERROR && DeviceContext->VendorID == HID_VID_APPLE_BT) {
			ULONG failures = DeviceContext->BluetoothDataErrors;
			if (failures < BT_FAST_READ_RETRIES + BT_MAX_BACKOFF_STEP) {
				DeviceContext->BluetoothDataErrors++;
			}
			if (failures < BT_FAST_READ_RETRIES) {
				WdfWorkItemEnqueue(DeviceContext->HidTransportRecoveryWorkItem);
				WdfSpinLockRelease(DeviceContext->RecoveryLock);
				return;
			}
			if (failures < BT_FAST_READ_RETRIES + BT_MAX_BACKOFF_STEP) {
				delayMs = 100U << (failures - BT_FAST_READ_RETRIES);
			}
		}
		InterlockedExchange(&DeviceContext->DeviceConfigured, FALSE);
		PtpFilterAdvanceHapticGeneration(DeviceContext);
		WdfTimerStart(DeviceContext->HidTransportRecoveryTimer, WDF_REL_TIMEOUT_IN_MS(delayMs));
	}
	WdfSpinLockRelease(DeviceContext->RecoveryLock);
}

static VOID
PtpFilterEnqueueRecoveryWorkItemForEpoch(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ LONG ExpectedEpoch
)
{
	if ((ExpectedEpoch & 1) == 0) {
		return;
	}

	WdfSpinLockAcquire(DeviceContext->RecoveryLock);
	if (DeviceContext->PowerEpoch == ExpectedEpoch &&
		DeviceContext->DeviceConfigured != FALSE) {
		WdfWorkItemEnqueue(DeviceContext->HidTransportRecoveryWorkItem);
	}
	WdfSpinLockRelease(DeviceContext->RecoveryLock);
}

VOID
PtpFilterInputProcessRequest(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
)
{
	NTSTATUS status;
	PDEVICE_CONTEXT deviceContext;

	deviceContext = PtpFilterGetContext(Device);
	status = WdfRequestForwardToIoQueue(Request, deviceContext->HidReadQueue);
	if (!NT_SUCCESS(status)) {
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_INPUT, "%!FUNC! WdfRequestForwardToIoQueue fails, status = %!STATUS!", status);
		WdfRequestComplete(Request, status);
		return;
	}

	// If a synthetic three-finger drag button-up could not be delivered earlier
	// because HidReadQueue was empty, deliver it immediately on this read.
	PtpFilterTryDeliverPendingRelease(deviceContext);

	// Match the transport reads to what is now queued. While the device is not
	// configured this is a no-op and the recovery path replenishes later.
	PtpFilterInputReplenishTransportRequests(Device);
}

VOID
PtpFilterWorkItemCallback(
	_In_ WDFWORKITEM WorkItem
)
{
	WDFDEVICE Device = WdfWorkItemGetParentObject(WorkItem);
	PtpFilterInputReplenishTransportRequests(Device);
}

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
PtpFilterInputReplenishTransportRequests(
	_In_ WDFDEVICE Device
)
{
	PDEVICE_CONTEXT deviceContext;
	ULONG queuedRequests = 0;
	LONG outstandingReads;
	LONG deficit;
	LONG powerEpoch;

	deviceContext = PtpFilterGetContext(Device);

	// WdfRequestSend can complete synchronously and HIDCLASS can submit another
	// read from WdfRequestComplete. Never nest sends or hold a lock over either
	// framework call. A racing caller asks for one more pass on a worker stack.
	WdfSpinLockAcquire(deviceContext->RecoveryLock);
	powerEpoch = deviceContext->PowerEpoch;
	if ((powerEpoch & 1) == 0 || !deviceContext->DeviceConfigured) {
		WdfSpinLockRelease(deviceContext->RecoveryLock);
		return;
	}
	if (deviceContext->ReplenishActive) {
		deviceContext->ReplenishPendingEpoch = powerEpoch;
		WdfSpinLockRelease(deviceContext->RecoveryLock);
		return;
	}
	deviceContext->ReplenishActive = TRUE;
	WdfSpinLockRelease(deviceContext->RecoveryLock);

	// Target one transport read per waiting HIDCLASS request. Only service the
	// deficit seen on entry, even with a large inline backlog.
	WdfIoQueueGetState(deviceContext->HidReadQueue, &queuedRequests, NULL);
	outstandingReads = deviceContext->OutstandingTransportReads;
	deficit = (LONG) queuedRequests - outstandingReads;

	if (deficit > 1) {
		TraceEvents(TRACE_LEVEL_WARNING, TRACE_INPUT, "%!FUNC! Transport reads fell behind: queued = %lu, outstanding = %ld, issuing %ld",
			queuedRequests, outstandingReads, deficit);
	}

	while (deficit > 0) {
		if (InterlockedCompareExchange(&deviceContext->PowerEpoch, 0, 0) != powerEpoch ||
			InterlockedCompareExchange(&deviceContext->DeviceConfigured, 0, 0) == FALSE) {
			break;
		}
		// A synthetic down/up is still being completed. Park until its owner
		// finishes instead of draining and discarding reports in a worker loop.
		WdfSpinLockAcquire(deviceContext->ThreeFingerDragLock);
		if (TfdIsReleaseInProgress(&deviceContext->ThreeFingerDragState) ||
			TfdHasInFlightSyntheticDown(&deviceContext->ThreeFingerDragState)) {
			deviceContext->DeferredReadEpoch = powerEpoch;
			WdfSpinLockRelease(deviceContext->ThreeFingerDragLock);
			break;
		}
		WdfSpinLockRelease(deviceContext->ThreeFingerDragLock);

		if (!PtpFilterInputIssueTransportRequest(Device)) {
			break;
		}
		deficit--;
	}

	WdfSpinLockAcquire(deviceContext->RecoveryLock);
	deviceContext->ReplenishActive = FALSE;
	if (deviceContext->ReplenishPendingEpoch == deviceContext->PowerEpoch &&
		deviceContext->DeviceConfigured && (deviceContext->PowerEpoch & 1) != 0) {
		WdfWorkItemEnqueue(deviceContext->HidTransportRecoveryWorkItem);
	}
	deviceContext->ReplenishPendingEpoch = 0;
	WdfSpinLockRelease(deviceContext->RecoveryLock);
}

_IRQL_requires_max_(DISPATCH_LEVEL)
BOOLEAN
PtpFilterInputIssueTransportRequest(
	_In_ WDFDEVICE Device
)
{
	NTSTATUS status;
	PDEVICE_CONTEXT deviceContext;

	WDF_OBJECT_ATTRIBUTES attributes;
	WDF_REQUEST_REUSE_PARAMS reuseParams;
	WDFREQUEST hidReadRequest = NULL;
	WDFMEMORY hidReadOutputMemory = NULL;
	PHID_READ_REQUEST_SLOT poolSlot = NULL;
	PWORKER_REQUEST_CONTEXT requestContext;
	BOOLEAN requestStatus = FALSE;
	LONG powerEpoch;

	deviceContext = PtpFilterGetContext(Device);

	powerEpoch = InterlockedCompareExchange(&deviceContext->PowerEpoch, 0, 0);
	if ((powerEpoch & 1) == 0 ||
		InterlockedCompareExchange(&deviceContext->DeviceConfigured, 0, 0) == FALSE) {
		return FALSE;
	}

	// Try to claim a preallocated request/memory slot lock-free.
	for (ULONG i = 0; i < HID_READ_REQUEST_POOL_SIZE; i++) {
		PHID_READ_REQUEST_SLOT candidate = &deviceContext->HidReadRequestPool[i];
		if (candidate->Request != NULL && candidate->Memory != NULL &&
			InterlockedCompareExchange(&candidate->OwnerMask, HID_READ_SLOT_SENDER_OWNED, HID_READ_SLOT_FREE) == HID_READ_SLOT_FREE) {
			WDF_REQUEST_REUSE_PARAMS_INIT(
				&reuseParams,
				WDF_REQUEST_REUSE_NO_FLAGS,
				STATUS_SUCCESS
			);
			status = WdfRequestReuse(candidate->Request, &reuseParams);
			if (NT_SUCCESS(status)) {
				poolSlot = candidate;
				hidReadRequest = candidate->Request;
				hidReadOutputMemory = candidate->Memory;
				break;
			}

			TraceEvents(TRACE_LEVEL_WARNING, TRACE_INPUT,
				"%!FUNC! WdfRequestReuse failed for pool slot %lu, status = %!STATUS!", i, status);
			InterlockedExchange(&candidate->OwnerMask, HID_READ_SLOT_FREE);
		}
	}

	if (poolSlot == NULL) {
		WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attributes, WORKER_REQUEST_CONTEXT);
		attributes.ParentObject = Device;
		status = WdfRequestCreate(&attributes, deviceContext->HidIoTarget, &hidReadRequest);
		if (!NT_SUCCESS(status)) {
			// This can fail for Bluetooth devices. We will set up a 3 second timer for retry triage.
			// Typically this should not fail for USB transport.
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfRequestCreate fails, status = %!STATUS!", status);
			PtpFilterScheduleTransportRecovery(deviceContext, powerEpoch, status);
			return FALSE;
		}

		status = WdfMemoryCreateFromLookaside(deviceContext->HidReadBufferLookaside, &hidReadOutputMemory);
		if (!NT_SUCCESS(status)) {
			// tbh if you fail here, something seriously went wrong...request a restart.
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfMemoryCreateFromLookaside fails, status = %!STATUS!", status);
			WdfObjectDelete(hidReadRequest);
			WdfDeviceSetFailed(deviceContext->Device, WdfDeviceFailedAttemptRestart);
			return FALSE;
		}
	}

	// Assign context information
	// And format HID read request.
	requestContext = WorkerRequestGetContext(hidReadRequest);
	requestContext->DeviceContext = deviceContext;
	requestContext->RequestMemory = hidReadOutputMemory;
	requestContext->PoolSlot = poolSlot;
	requestContext->PowerEpoch = powerEpoch;
	status = WdfIoTargetFormatRequestForInternalIoctl(deviceContext->HidIoTarget, hidReadRequest,
		IOCTL_HID_READ_REPORT, NULL, 0, hidReadOutputMemory, 0);
	if (!NT_SUCCESS(status)) {
		// tbh if you fail here, something seriously went wrong...request a restart.
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfIoTargetFormatRequestForInternalIoctl fails, status = %!STATUS!", status);

		if (poolSlot != NULL) {
			InterlockedExchange(&poolSlot->OwnerMask, HID_READ_SLOT_FREE);
		}
		else {
			if (hidReadOutputMemory != NULL) {
				WdfObjectDelete(hidReadOutputMemory);
			}

			if (hidReadRequest != NULL) {
				WdfObjectDelete(hidReadRequest);
			}
		}

		WdfDeviceSetFailed(deviceContext->Device, WdfDeviceFailedAttemptRestart);
		return FALSE;
	}

	// Set callback
	WdfRequestSetCompletionRoutine(hidReadRequest, PtpFilterInputRequestCompletionCallback, requestContext);

	// Re-check epoch and configured state right before sending so we don't dispatch
	// a read after suspend/D0 exit started.
	if (InterlockedCompareExchange(&deviceContext->PowerEpoch, 0, 0) != powerEpoch ||
		InterlockedCompareExchange(&deviceContext->DeviceConfigured, 0, 0) == FALSE) {
		if (poolSlot != NULL) {
			InterlockedExchange(&poolSlot->OwnerMask, HID_READ_SLOT_FREE);
		}
		else {
			if (hidReadOutputMemory != NULL) {
				WdfObjectDelete(hidReadOutputMemory);
			}
			if (hidReadRequest != NULL) {
				WdfObjectDelete(hidReadRequest);
			}
		}
		return FALSE;
	}

	// Grant completion-callback ownership before WdfRequestSend while retaining
	// sender ownership until WdfRequestSend has fully unwound.
	if (poolSlot != NULL) {
		InterlockedExchange(&poolSlot->OwnerMask, HID_READ_SLOT_SENDER_OWNED | HID_READ_SLOT_COMPLETION_OWNED);
	}

	// Count before sending: the completion routine, which decrements, can run before
	// WdfRequestSend returns.
	InterlockedIncrement(&deviceContext->OutstandingTransportReads);
	requestStatus = WdfRequestSend(hidReadRequest, deviceContext->HidIoTarget, NULL);
	if (!requestStatus) {
		NTSTATUS sendStatus = WdfRequestGetStatus(hidReadRequest);

		// Not sent, so the completion routine will not run for this request.
		InterlockedDecrement(&deviceContext->OutstandingTransportReads);

		// A cancelled request belongs to teardown, not transport recovery.
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfRequestSend failed, status = %!STATUS!", sendStatus);
		if (sendStatus != STATUS_CANCELLED) {
			PtpFilterScheduleTransportRecovery(deviceContext, powerEpoch, sendStatus);
		}

		if (poolSlot != NULL) {
			InterlockedExchange(&poolSlot->OwnerMask, HID_READ_SLOT_FREE);
		}
		else {
			if (hidReadOutputMemory != NULL) {
				WdfObjectDelete(hidReadOutputMemory);
			}

			if (hidReadRequest != NULL) {
				WdfObjectDelete(hidReadRequest);
			}
		}

		return FALSE;
	}

	// WdfRequestSend has unwound; release sender ownership. If the completion
	// callback already finished on another thread or inline, this returns the
	// slot to HID_READ_SLOT_FREE.
	if (poolSlot != NULL) {
		InterlockedAnd(&poolSlot->OwnerMask, ~HID_READ_SLOT_SENDER_OWNED);
	}

	return TRUE;
}

static BOOLEAN
PtpFilterCompleteButtonUpRequest(
	_In_ WDFREQUEST PtpRequest,
	_In_ USHORT ScanTime
)
{
	NTSTATUS status;
	WDFMEMORY ptpRequestMemory;
	PTP_REPORT ptpOutputReport;

	RtlZeroMemory(&ptpOutputReport, sizeof(ptpOutputReport));
	ptpOutputReport.ReportID = REPORTID_MULTITOUCH;
	ptpOutputReport.ScanTime = ScanTime;
	ptpOutputReport.ContactCount = 0;
	ptpOutputReport.IsButtonClicked = 0;

	status = WdfRequestRetrieveOutputMemory(PtpRequest, &ptpRequestMemory);
	if (!NT_SUCCESS(status)) {
		WdfRequestComplete(PtpRequest, status);
		return FALSE;
	}

	status = WdfMemoryCopyFromBuffer(ptpRequestMemory, 0, (PVOID)&ptpOutputReport, sizeof(PTP_REPORT));
	if (!NT_SUCCESS(status)) {
		WdfRequestComplete(PtpRequest, status);
		return FALSE;
	}

	WdfRequestSetInformation(PtpRequest, sizeof(PTP_REPORT));
	WdfRequestComplete(PtpRequest, status);
	return TRUE;
}

// Drop the drag lock before taking RecoveryLock. The waiter and the owner
// exchange the epoch under the same lock so a wakeup cannot be lost.
static VOID
PtpFilterUnlockAfterSyntheticCompletion(
	_In_ PDEVICE_CONTEXT DeviceContext
)
{
	LONG epoch = DeviceContext->DeferredReadEpoch;
	DeviceContext->DeferredReadEpoch = 0;
	WdfSpinLockRelease(DeviceContext->ThreeFingerDragLock);
	if (epoch != 0) {
		PtpFilterEnqueueRecoveryWorkItemForEpoch(DeviceContext, epoch);
	}
}

// Returns TRUE if no pending release remains pending or in-progress (safe to
// emit a new hardware report), or FALSE if a release is still waiting for a
// queued read request or is currently being completed by another thread.
_IRQL_requires_max_(DISPATCH_LEVEL)
static BOOLEAN
PtpFilterTryDeliverPendingRelease(
	_In_ PDEVICE_CONTEXT DeviceContext
)
{
	NTSTATUS status;
	WDFREQUEST ptpRequest;
	TFD_U16 scanTime;
	BOOLEAN delivered;

	if (DeviceContext == NULL || DeviceContext->ThreeFingerDragLock == NULL) {
		return TRUE;
	}

	for (;;) {
		ptpRequest = NULL;
		scanTime = 0;

		WdfSpinLockAcquire(DeviceContext->ThreeFingerDragLock);
		if (TfdIsReleaseInProgress(&DeviceContext->ThreeFingerDragState) ||
			TfdHasInFlightSyntheticDown(&DeviceContext->ThreeFingerDragState)) {
			WdfSpinLockRelease(DeviceContext->ThreeFingerDragLock);
			return FALSE;
		}
		if (!TfdHasPendingRelease(&DeviceContext->ThreeFingerDragState)) {
			WdfSpinLockRelease(DeviceContext->ThreeFingerDragLock);
			return TRUE;
		}

		status = WdfIoQueueRetrieveNextRequest(DeviceContext->HidReadQueue, &ptpRequest);
		if (!NT_SUCCESS(status)) {
			WdfSpinLockRelease(DeviceContext->ThreeFingerDragLock);
			return FALSE;
		}

		TfdBeginPendingReleaseDelivery(&DeviceContext->ThreeFingerDragState, &scanTime);
		WdfSpinLockRelease(DeviceContext->ThreeFingerDragLock);

		delivered = PtpFilterCompleteButtonUpRequest(ptpRequest, scanTime);

		WdfSpinLockAcquire(DeviceContext->ThreeFingerDragLock);
		TfdFinishPendingReleaseDelivery(
			&DeviceContext->ThreeFingerDragState,
			delivered ? TFD_TRUE : TFD_FALSE,
			scanTime
		);
		PtpFilterUnlockAfterSyntheticCompletion(DeviceContext);
	}
}

_IRQL_requires_max_(DISPATCH_LEVEL)
static VOID
PtpFilterFinishSyntheticDown(
	_In_ PDEVICE_CONTEXT DeviceContext
)
{
	BOOLEAN hasPendingRelease;

	WdfSpinLockAcquire(DeviceContext->ThreeFingerDragLock);
	TfdFinishSyntheticDown(&DeviceContext->ThreeFingerDragState);
	hasPendingRelease = TfdHasPendingRelease(&DeviceContext->ThreeFingerDragState) ? TRUE : FALSE;
	PtpFilterUnlockAfterSyntheticCompletion(DeviceContext);

	if (hasPendingRelease) {
		PtpFilterTryDeliverPendingRelease(DeviceContext);
	}
}

VOID
PtpFilterThreeFingerDragTimerCallback(
	_In_ WDFTIMER Timer
)
{
	WDFDEVICE device;
	PDEVICE_CONTEXT deviceContext;
	TFD_ACTION action;
	TFD_U16 scanTime = 0;
	TFD_U64 nowMs;

	device = WdfTimerGetParentObject(Timer);
	deviceContext = PtpFilterGetContext(device);
	nowMs = KeQueryInterruptTime() / 10000ULL;

	WdfSpinLockAcquire(deviceContext->ThreeFingerDragLock);
	TfdOnTimeout(&deviceContext->ThreeFingerDragState, nowMs, &action, &scanTime);
	WdfSpinLockRelease(deviceContext->ThreeFingerDragLock);

	if (action.TimerAction == TFD_TIMER_START) {
		WdfTimerStart(deviceContext->ThreeFingerDragTimer, WDF_REL_TIMEOUT_IN_MS(action.TimerDelayMs));
	}
	PtpFilterTryDeliverPendingRelease(deviceContext);
}

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
PtpFilterResetThreeFingerDrag(
	_In_ WDFDEVICE Device
)
{
	PDEVICE_CONTEXT deviceContext;
	TFD_U16 scanTime = 0;

	if (Device == NULL) {
		return;
	}

	deviceContext = PtpFilterGetContext(Device);
	if (deviceContext->ThreeFingerDragLock == NULL) {
		return;
	}

	if (deviceContext->ThreeFingerDragTimer != NULL) {
		WdfTimerStop(deviceContext->ThreeFingerDragTimer, FALSE);
	}

	WdfSpinLockAcquire(deviceContext->ThreeFingerDragLock);
	TfdReset(&deviceContext->ThreeFingerDragState, &scanTime);
	WdfSpinLockRelease(deviceContext->ThreeFingerDragLock);

	PtpFilterTryDeliverPendingRelease(deviceContext);
}
static
VOID
PtpFilterInputParseMT2Report(
	_In_ PUCHAR Buffer,
	_In_ SIZE_T BufferLength,
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ LONG PowerEpoch
)
{
	NTSTATUS status;

	WDFREQUEST ptpRequest;
	WDFMEMORY  ptpRequestMemory;
	PTP_REPORT ptpOutputReport;
	PDRIVER_CONTEXT driverContext;
	WDFDRIVER driver;

	const TRACKPAD_REPORT_TYPE5* mt_report;
	SIZE_T raw_n;
	UINT32 timestamp;
	AMT_MT2_AXIS_BOUNDS bounds;
	AMT_MT2_DECODER_SETTINGS settings;
	AMT_MT2_RELEASED_SLOTS releasedSlots;
	size_t k;
	BOOLEAN syntheticDownInFlight = FALSE;
	
	driver = WdfGetDriver();
	if (driver == NULL)
	{
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_INPUT, "%!FUNC! driver == NULL");
		return;
	}
	driverContext = PtpFilterDriverGetContext(driver);

	mt_report = (const TRACKPAD_REPORT_TYPE5*)Buffer;

	// Pre-flight check 1: the response size should be sane
	if (BufferLength < sizeof(TRACKPAD_REPORT_TYPE5) ||
		(BufferLength - sizeof(TRACKPAD_REPORT_TYPE5)) % sizeof(TRACKPAD_FINGER_TYPE5) != 0)
	{
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_INPUT, "%!FUNC! Malformed input received. Length = %llu. Attempt to reconfigure the device.", BufferLength);
		PtpFilterResetThreeFingerDrag(DeviceContext->Device);
		PtpFilterArmRecoveryTimerForEpoch(DeviceContext, PowerEpoch, WDF_REL_TIMEOUT_IN_SEC(3));
		return;
	}

	// Only a valid MT2 frame restores the retry budget. A successful SET_FEATURE
	// alone does not establish that input has resumed.
	WdfSpinLockAcquire(DeviceContext->RecoveryLock);
	if (DeviceContext->PowerEpoch == PowerEpoch && DeviceContext->DeviceConfigured) {
		DeviceContext->BluetoothDataErrors = 0;
	}
	WdfSpinLockRelease(DeviceContext->RecoveryLock);

	// Deliver any pending synthetic button-up before processing new contacts.
	// If a release is still pending (queue empty) or currently being completed
	// by another thread, do not allow this new report to overtake it.
	if (!PtpFilterTryDeliverPendingRelease(DeviceContext)) {
		PtpFilterEnqueueRecoveryWorkItemForEpoch(DeviceContext, PowerEpoch);
		return;
	}

	// Retrieve PTP output 
	status = WdfIoQueueRetrieveNextRequest(DeviceContext->HidReadQueue, &ptpRequest);
	if (!NT_SUCCESS(status))
	{
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_INPUT, "%!FUNC! WdfIoQueueRetrieveNextRequest failed with %!STATUS!", status);
		return;
	}

	timestamp = (mt_report->TimestampHigh << 5) | mt_report->TimestampLow;

	// Clear the whole report so the contact slots beyond ContactCount do not
	// carry stack data.
	RtlZeroMemory(&ptpOutputReport, sizeof(ptpOutputReport));

	// Report header
	ptpOutputReport.ReportID = REPORTID_MULTITOUCH;
	ptpOutputReport.IsButtonClicked = (UCHAR) mt_report->Button;
	ptpOutputReport.ScanTime = (USHORT) timestamp * 10;

	if (driverContext->ButtonDisabled)
		ptpOutputReport.IsButtonClicked = 0;

	// Report required content
	// Touch
	raw_n = (BufferLength - sizeof(TRACKPAD_REPORT_TYPE5)) / sizeof(TRACKPAD_FINGER_TYPE5);

	bounds.XMin = DeviceContext->X.min;
	bounds.XMax = DeviceContext->X.max;
	bounds.YMin = DeviceContext->Y.min;
	bounds.YMax = DeviceContext->Y.max;

	settings.StopPressure = driverContext->StopPressure;
	settings.StopSize = driverContext->StopSize;
	settings.IgnoreButtonFinger = driverContext->IgnoreButtonFinger;
	settings.IgnoreNearFingers = driverContext->IgnoreNearFingers;
	settings.PalmRejection = driverContext->PalmRejection;
	settings.InvertMovement = driverContext->InvertMovement;

	AmtPtpMt2DecodeContacts(
		mt_report->Fingers,
		raw_n,
		&bounds,
		&settings,
		&DeviceContext->PrevPtpReportAux1,
		&DeviceContext->PrevPtpReportAux2,
		DeviceContext->PrevIsButtonClicked,
		&ptpOutputReport,
		&releasedSlots
	);

	for (k = 0; k < releasedSlots.Count; k++) {
		UINT32 releasedId = releasedSlots.ReleasedIds[k];
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_INPUT, "%!FUNC! Slot %lu absent from frame, releasing pointer-lock entry (Id 0x%08lx)", (ULONG)(releasedId & 0xF), (ULONG)releasedId);
	}
	
	// Track physical button state for IgnoreButtonFinger before three-finger drag synthesis.
	DeviceContext->PrevIsButtonClicked = ptpOutputReport.IsButtonClicked;

	// Run shared three-finger drag state machine (dispatch-safe, no allocations).
	{
		TFD_CONFIG tfdConfig;
		TFD_INPUT_FRAME tfdInput;
		TFD_ACTION tfdAction;
		UCHAR c;

		tfdConfig.Enabled = driverContext->ThreeFingerDrag ? TFD_TRUE : TFD_FALSE;
		tfdConfig.ReleaseDelayMs = driverContext->ThreeFingerDragReleaseDelayMs;
		tfdConfig.MaxX = (TFD_U16)(DeviceContext->X.max - DeviceContext->X.min);
		tfdConfig.MaxY = (TFD_U16)(DeviceContext->Y.max - DeviceContext->Y.min);

		RtlZeroMemory(&tfdInput, sizeof(tfdInput));
		tfdInput.NowMs = KeQueryInterruptTime() / 10000ULL;
		tfdInput.ScanTime = ptpOutputReport.ScanTime;
		tfdInput.PhysicalButton = ptpOutputReport.IsButtonClicked;
		tfdInput.ContactCount = ptpOutputReport.ContactCount;
		for (c = 0; c < ptpOutputReport.ContactCount && c < PTP_MAX_CONTACT_POINTS; c++) {
			tfdInput.Contacts[c].ContactId = ptpOutputReport.Contacts[c].ContactID;
			tfdInput.Contacts[c].X = ptpOutputReport.Contacts[c].X;
			tfdInput.Contacts[c].Y = ptpOutputReport.Contacts[c].Y;
			tfdInput.Contacts[c].Width = ptpOutputReport.Contacts[c].Width;
			tfdInput.Contacts[c].Height = ptpOutputReport.Contacts[c].Height;
			tfdInput.Contacts[c].Pressure = ptpOutputReport.Contacts[c].Pressure;
			tfdInput.Contacts[c].TipSwitch = ptpOutputReport.Contacts[c].TipSwitch;
			tfdInput.Contacts[c].Confidence = ptpOutputReport.Contacts[c].Confidence;
		}

		RtlZeroMemory(&tfdAction, sizeof(tfdAction));
		tfdAction.ReportAction = TFD_ACTION_PASSTHROUGH;
		tfdAction.TimerAction = TFD_TIMER_NONE;

		{
			BOOLEAN deferFrame = FALSE;
			BOOLEAN deliverPendingNow = FALSE;
			TFD_U16 pendingScanTime = 0;

			WdfSpinLockAcquire(DeviceContext->ThreeFingerDragLock);
			if (TfdIsReleaseInProgress(&DeviceContext->ThreeFingerDragState) ||
				TfdHasInFlightSyntheticDown(&DeviceContext->ThreeFingerDragState)) {
				deferFrame = TRUE;
			} else if (TfdHasPendingRelease(&DeviceContext->ThreeFingerDragState)) {
				TfdBeginPendingReleaseDelivery(&DeviceContext->ThreeFingerDragState, &pendingScanTime);
				deliverPendingNow = TRUE;
			} else {
				TfdProcessFrame(&DeviceContext->ThreeFingerDragState, &tfdConfig, &tfdInput, &tfdAction);
				if (TfdActionIsSyntheticDown(&tfdAction)) {
					TfdBeginSyntheticDown(&DeviceContext->ThreeFingerDragState);
					syntheticDownInFlight = TRUE;
				}
			}
			WdfSpinLockRelease(DeviceContext->ThreeFingerDragLock);

			if (deferFrame) {
				status = WdfRequestRequeue(ptpRequest);
				if (!NT_SUCCESS(status)) {
					WdfRequestComplete(ptpRequest, status);
				}
				PtpFilterEnqueueRecoveryWorkItemForEpoch(DeviceContext, PowerEpoch);
				return;
			} else if (deliverPendingNow) {
				BOOLEAN delivered = PtpFilterCompleteButtonUpRequest(ptpRequest, pendingScanTime);
				WdfSpinLockAcquire(DeviceContext->ThreeFingerDragLock);
				TfdFinishPendingReleaseDelivery(
					&DeviceContext->ThreeFingerDragState,
					delivered ? TFD_TRUE : TFD_FALSE,
					pendingScanTime
				);
				PtpFilterUnlockAfterSyntheticCompletion(DeviceContext);
				if (!delivered) {
					PtpFilterTryDeliverPendingRelease(DeviceContext);
				}
				return;
			} else {
				if (tfdAction.TimerAction == TFD_TIMER_STOP) {
					WdfTimerStop(DeviceContext->ThreeFingerDragTimer, FALSE);
				} else if (tfdAction.TimerAction == TFD_TIMER_START) {
					WdfTimerStart(DeviceContext->ThreeFingerDragTimer, WDF_REL_TIMEOUT_IN_MS(tfdAction.TimerDelayMs));
				}

				if (tfdAction.ReportAction == TFD_ACTION_OVERRIDE_REPORT) {
					RtlZeroMemory(ptpOutputReport.Contacts, sizeof(ptpOutputReport.Contacts));
					ptpOutputReport.ContactCount = tfdAction.Report.ContactCount;
					ptpOutputReport.IsButtonClicked = tfdAction.Report.IsButtonClicked;
					ptpOutputReport.MechanicalForce = tfdAction.Report.MechanicalForce;
					if (tfdAction.Report.ContactCount == 1) {
						ptpOutputReport.Contacts[0].ContactID = tfdAction.Report.Contact.ContactId;
						ptpOutputReport.Contacts[0].TipSwitch = tfdAction.Report.Contact.TipSwitch;
						ptpOutputReport.Contacts[0].Confidence = tfdAction.Report.Contact.Confidence;
						ptpOutputReport.Contacts[0].X = tfdAction.Report.Contact.X;
						ptpOutputReport.Contacts[0].Y = tfdAction.Report.Contact.Y;
						ptpOutputReport.Contacts[0].Width = tfdAction.Report.Contact.Width;
						ptpOutputReport.Contacts[0].Height = tfdAction.Report.Contact.Height;
						ptpOutputReport.Contacts[0].Pressure = tfdAction.Report.Contact.Pressure;
					}
				}
			}
		}
	}

	status = WdfRequestRetrieveOutputMemory(ptpRequest, &ptpRequestMemory);
	if (!NT_SUCCESS(status))
	{
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_INPUT, "%!FUNC! WdfRequestRetrieveOutputBuffer failed with %!STATUS!", status);
		WdfRequestComplete(ptpRequest, status);
		if (syntheticDownInFlight) {
			PtpFilterFinishSyntheticDown(DeviceContext);
		}
		return;
	}

	status = WdfMemoryCopyFromBuffer(ptpRequestMemory, 0, (PVOID)&ptpOutputReport, sizeof(PTP_REPORT));
	if (!NT_SUCCESS(status))
	{
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_INPUT, "%!FUNC! WdfMemoryCopyFromBuffer failed with %!STATUS!", status);
		WdfRequestComplete(ptpRequest, status);
		if (syntheticDownInFlight) {
			PtpFilterFinishSyntheticDown(DeviceContext);
		}
		WdfDeviceSetFailed(DeviceContext->Device, WdfDeviceFailedAttemptRestart);
		return;
	}

	WdfRequestSetInformation(ptpRequest, sizeof(PTP_REPORT));
	WdfRequestComplete(ptpRequest, status);
	if (syntheticDownInFlight) {
		PtpFilterFinishSyntheticDown(DeviceContext);
	}
}

static
VOID
PtpFilterInputParseReport(
	_In_ PUCHAR Buffer,
	_In_ SIZE_T BufferLength,
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ LONG PowerEpoch
)
{
	UCHAR reportId = Buffer[0];

	switch (reportId) {
	case 0x2: // Mouse report
		// USB devices have mouse reports prepended, so skip over it to get to next input report
		if (BufferLength > sizeof(MOUSE_REPORT))
		{
			Buffer += sizeof(MOUSE_REPORT);
			BufferLength -= sizeof(MOUSE_REPORT);
			PtpFilterInputParseReport(Buffer, BufferLength, DeviceContext, PowerEpoch);
		}
		else
		{
			TraceEvents(TRACE_LEVEL_WARNING, TRACE_INPUT,
				"%!FUNC! Mouse Packet - Setting Wellspring mode");
			PtpFilterResetThreeFingerDrag(DeviceContext->Device);
			PtpFilterArmRecoveryTimerForEpoch(DeviceContext, PowerEpoch, WDF_REL_TIMEOUT_IN_SEC(3));
		}
		break;

	case 0x31: // MT2 report
		PtpFilterInputParseMT2Report(Buffer, BufferLength, DeviceContext, PowerEpoch);
		break;

	case 0xF7: // Two packets in one (0xF7, pkt 1 len, <pkt 1>, <pkt 2>)
	case 0xFC: // Part one of large packet
	case 0xFE: // Part two of large packet
	case 0x90: // Battery status
	default:
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_INPUT,
			"%!FUNC! Unhandled packet (Report ID: 0x%x)", reportId);
		PtpFilterEnqueueRecoveryWorkItemForEpoch(DeviceContext, PowerEpoch);
		break;
	}
}

VOID
PtpFilterInputRequestCompletionCallback(
	_In_ WDFREQUEST Request,
	_In_ WDFIOTARGET Target,
	_In_ PWDF_REQUEST_COMPLETION_PARAMS Params,
	_In_ WDFCONTEXT Context
)
{
	PWORKER_REQUEST_CONTEXT requestContext;
	PDEVICE_CONTEXT deviceContext;
	PHID_READ_REQUEST_SLOT poolSlot;

	size_t responseLength;
	PUCHAR responseBuffer;
	LONG requestEpoch;
	LONG currentEpoch;
	NTSTATUS ioStatus;

	UNREFERENCED_PARAMETER(Target);
	
	requestContext = (PWORKER_REQUEST_CONTEXT)Context;
	deviceContext = requestContext->DeviceContext;
	WDFMEMORY finishedMemory = requestContext->RequestMemory;
	poolSlot = requestContext->PoolSlot;
	requestEpoch = requestContext->PowerEpoch;
	ioStatus = Params->IoStatus.Status;

	// This read is no longer in flight. Decrement first so a replenish triggered from
	// this routine (recovery work item) sees the right count.
	InterlockedDecrement(&deviceContext->OutstandingTransportReads);

	// Ignore completions from a prior power epoch or while the device is no longer active.
	currentEpoch = InterlockedCompareExchange(&deviceContext->PowerEpoch, 0, 0);
	if ((currentEpoch & 1) == 0 || currentEpoch != requestEpoch) {
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_INPUT, "Ignoring stale transport read: %!STATUS! (epoch %ld != %ld)",
			ioStatus, requestEpoch, currentEpoch);
		goto cleanup;
	}

	// Cancelled reads (e.g. D0 exit, target stop/purge, or teardown) must not schedule recovery.
	if (ioStatus == STATUS_CANCELLED) {
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_INPUT, "Transport read cancelled");
		goto cleanup;
	}

	responseLength = WdfRequestGetInformation(Request);
	if (!NT_SUCCESS(ioStatus) || responseLength > REPORT_BUFFER_SIZE) {
		TraceEvents(TRACE_LEVEL_WARNING, TRACE_INPUT, "Transport read: %!STATUS!, length=%Iu", ioStatus, responseLength);
		PtpFilterScheduleTransportRecovery(deviceContext, requestEpoch, ioStatus);
		goto cleanup;
	}
	responseBuffer = WdfMemoryGetBuffer(Params->Parameters.Ioctl.Output.Buffer, NULL);

	// Pre-flight check 0: Right now we only have Magic Trackpad 2 (BT and USB)
	if (deviceContext->VendorID != HID_VID_APPLE_USB && deviceContext->VendorID != HID_VID_APPLE_BT) {
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_INPUT, "%!FUNC! Unsupported device entered this routine");
		WdfDeviceSetFailed(deviceContext->Device, WdfDeviceFailedNoRestart);
		goto cleanup;
	}

	// Pre-flight check 1: if size is 0, this is not something we need. Ignore the read, and issue next request.
	if (responseLength <= 0) {
		PtpFilterEnqueueRecoveryWorkItemForEpoch(deviceContext, requestEpoch);
		goto cleanup;
	}

	PtpFilterInputParseReport(responseBuffer, responseLength, deviceContext, requestEpoch);

cleanup:
	if (poolSlot != NULL) {
		InterlockedAnd(&poolSlot->OwnerMask, ~HID_READ_SLOT_COMPLETION_OWNED);
	}
	else {
		WdfObjectDelete(Request);
		if (finishedMemory != NULL) {
			WdfObjectDelete(finishedMemory);
		}
	}

	// We don't issue new request here (unless it's a spurious request - which is handled earlier) to
	// keep the request pipe go through one-way.
}
