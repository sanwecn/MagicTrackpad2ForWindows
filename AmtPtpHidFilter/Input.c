// Input.c: Input handler routines
//
// Error-handling policy across the input path:
//   1. Single-frame safe completion (WdfRequestComplete(ptpRequest, status)):
//      Upstream buffer/requeue failures where the HID transport remains healthy
//      (e.g. WdfRequestRetrieveOutputMemory or WdfRequestRequeue failure).
//   2. Delayed recovery timer (PtpFilterScheduleTransportRecovery /
//      PtpFilterArmRecoveryTimerForEpoch / PtpFilterHandleSpuriousTransportRead):
//      Transient transport or request-creation errors, malformed MT2 lengths,
//      mouse fallback packets, and consecutive empty/unhandled reads.
//   3. Device restart (WdfDeviceSetFailed):
//      Unrecoverable framework/lookaside/format/output-copy failures or
//      unsupported hardware VIDs.

#include <Driver.h>
#include <Mt2Decoder.h>
#include "Input.tmh"

_IRQL_requires_max_(DISPATCH_LEVEL)
static BOOLEAN
PtpFilterTryDeliverPendingRelease(
	_In_ PDEVICE_CONTEXT DeviceContext
);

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
	LONG activeEpochReads = 0;
	LONG outstandingReads = 0;
	LONG deficit;
	LONG powerEpoch = 0;

	deviceContext = PtpFilterGetContext(Device);

	// Only issue reads while in an active power epoch and DeviceConfigured is set:
	// from device start, and again after the recovery timer has reconfigured the device
	// following a transport failure.
	if (!PtpFilterRecoveryIsActiveAndConfigured(deviceContext, &powerEpoch, NULL)) {
		return;
	}

	// Invariant: one transport read in flight per upstream IOCTL_HID_READ_REPORT
	// waiting in HidReadQueue. Earlier recovery paths reissued exactly one read, so
	// every lost pairing permanently reduced the read depth HIDCLASS keeps (normally 2).
	//
	// No lock here on purpose: a synchronous completion inside WdfRequestSend can
	// complete the upstream request, which lets HIDCLASS send the next read back into
	// FilterEvtIoIntDeviceControl on this same thread. The interlocked counter is
	// enough: over-issue costs one dropped frame (that completion finds no queued
	// request and does not reissue), under-issue is corrected by the next upstream
	// request.
	WdfIoQueueGetState(deviceContext->HidReadQueue, &queuedRequests, NULL);
	if (!PtpFilterRecoveryQueryReadDepth(deviceContext, powerEpoch, &activeEpochReads, &outstandingReads)) {
		return;
	}
	deficit = (LONG) queuedRequests - activeEpochReads;

	if (deficit > 1) {
		TraceEvents(TRACE_LEVEL_WARNING, TRACE_INPUT, "%!FUNC! Transport reads fell behind: queued = %lu, active = %ld, outstanding = %ld, issuing %ld",
			queuedRequests, activeEpochReads,
			outstandingReads,
			deficit);
	}

	while (deficit > 0) {
		if (!PtpFilterRecoveryIsEpochActiveAndConfigured(deviceContext, powerEpoch)) {
			break;
		}
		// A failed issue has already armed the recovery timer or failed the device.
		if (!PtpFilterInputIssueTransportRequest(Device)) {
			break;
		}
		deficit--;
	}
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
	LONG transportGeneration;

	deviceContext = PtpFilterGetContext(Device);

	if (!PtpFilterRecoveryIsActiveAndConfigured(deviceContext, &powerEpoch, &transportGeneration)) {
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
			PtpFilterScheduleTransportRecovery(deviceContext, powerEpoch, transportGeneration);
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

	if (!PtpFilterRecoveryTryBeginTransportRead(deviceContext, powerEpoch, &transportGeneration, poolSlot)) {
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
	requestContext->TransportFailureGeneration = transportGeneration;

	requestStatus = WdfRequestSend(hidReadRequest, deviceContext->HidIoTarget, NULL);
	if (!requestStatus) {
		NTSTATUS sendStatus = WdfRequestGetStatus(hidReadRequest);

		PtpFilterRecoveryAbortTransportRead(deviceContext, powerEpoch, transportGeneration);

		// Retry after 3 seconds, in case this is a transportation issue (skip on cancellation).
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfRequestSend failed, status = %!STATUS!", sendStatus);
		if (sendStatus != STATUS_CANCELLED) {
			PtpFilterScheduleTransportRecovery(deviceContext, powerEpoch, transportGeneration);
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

	if (DeviceContext == NULL || DeviceContext->ThreeFingerDrag.ThreeFingerDragLock == NULL) {
		return TRUE;
	}

	for (;;) {
		ptpRequest = NULL;
		scanTime = 0;

		WdfSpinLockAcquire(DeviceContext->ThreeFingerDrag.ThreeFingerDragLock);
		if (TfdIsReleaseInProgress(&DeviceContext->ThreeFingerDrag.ThreeFingerDragState) ||
			TfdHasInFlightSyntheticDown(&DeviceContext->ThreeFingerDrag.ThreeFingerDragState)) {
			WdfSpinLockRelease(DeviceContext->ThreeFingerDrag.ThreeFingerDragLock);
			return FALSE;
		}
		if (!TfdHasPendingRelease(&DeviceContext->ThreeFingerDrag.ThreeFingerDragState)) {
			WdfSpinLockRelease(DeviceContext->ThreeFingerDrag.ThreeFingerDragLock);
			return TRUE;
		}

		status = WdfIoQueueRetrieveNextRequest(DeviceContext->HidReadQueue, &ptpRequest);
		if (!NT_SUCCESS(status)) {
			WdfSpinLockRelease(DeviceContext->ThreeFingerDrag.ThreeFingerDragLock);
			return FALSE;
		}

		TfdBeginPendingReleaseDelivery(&DeviceContext->ThreeFingerDrag.ThreeFingerDragState, &scanTime);
		WdfSpinLockRelease(DeviceContext->ThreeFingerDrag.ThreeFingerDragLock);

		delivered = PtpFilterCompleteButtonUpRequest(ptpRequest, scanTime);

		WdfSpinLockAcquire(DeviceContext->ThreeFingerDrag.ThreeFingerDragLock);
		TfdFinishPendingReleaseDelivery(
			&DeviceContext->ThreeFingerDrag.ThreeFingerDragState,
			delivered ? TFD_TRUE : TFD_FALSE,
			scanTime
		);
		WdfSpinLockRelease(DeviceContext->ThreeFingerDrag.ThreeFingerDragLock);
	}
}

_IRQL_requires_max_(DISPATCH_LEVEL)
static VOID
PtpFilterFinishSyntheticDown(
	_In_ PDEVICE_CONTEXT DeviceContext
)
{
	BOOLEAN hasPendingRelease;

	WdfSpinLockAcquire(DeviceContext->ThreeFingerDrag.ThreeFingerDragLock);
	TfdFinishSyntheticDown(&DeviceContext->ThreeFingerDrag.ThreeFingerDragState);
	hasPendingRelease = TfdHasPendingRelease(&DeviceContext->ThreeFingerDrag.ThreeFingerDragState) ? TRUE : FALSE;
	WdfSpinLockRelease(DeviceContext->ThreeFingerDrag.ThreeFingerDragLock);

	if (hasPendingRelease) {
		PtpFilterTryDeliverPendingRelease(DeviceContext);
	}
}

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
PtpFilterReopenThreeFingerDragTimer(
	_In_ PDEVICE_CONTEXT DeviceContext
)
{
	if (DeviceContext->ThreeFingerDrag.ThreeFingerDragLock != NULL) {
		WdfSpinLockAcquire(DeviceContext->ThreeFingerDrag.ThreeFingerDragLock);
		DeviceContext->ThreeFingerDrag.ThreeFingerDragTimerStopping = FALSE;
		WdfSpinLockRelease(DeviceContext->ThreeFingerDrag.ThreeFingerDragLock);
	}
	else {
		DeviceContext->ThreeFingerDrag.ThreeFingerDragTimerStopping = FALSE;
	}
}

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID
PtpFilterStopThreeFingerDragTimer(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ BOOLEAN WaitForCallbacks
)
{
	BOOLEAN alreadyStopping = FALSE;

	PAGED_CODE();

	if (DeviceContext->ThreeFingerDrag.ThreeFingerDragTimer == NULL) {
		return;
	}

	// Publish the stopping gate and cancel any armed timer under ThreeFingerDragLock
	// after PowerEpoch has been closed so neither PtpFilterThreeFingerDragTimerCallback,
	// PtpFilterResetThreeFingerDrag, nor input parsing can start or stop the timer
	// concurrently with the synchronous drain below.
	if (DeviceContext->ThreeFingerDrag.ThreeFingerDragLock != NULL) {
		WdfSpinLockAcquire(DeviceContext->ThreeFingerDrag.ThreeFingerDragLock);
		alreadyStopping = DeviceContext->ThreeFingerDrag.ThreeFingerDragTimerStopping;
		DeviceContext->ThreeFingerDrag.ThreeFingerDragTimerStopping = TRUE;
		if (!alreadyStopping) {
			WdfTimerStop(DeviceContext->ThreeFingerDrag.ThreeFingerDragTimer, FALSE);
		}
		WdfSpinLockRelease(DeviceContext->ThreeFingerDrag.ThreeFingerDragLock);
	}
	else {
		alreadyStopping = DeviceContext->ThreeFingerDrag.ThreeFingerDragTimerStopping;
		DeviceContext->ThreeFingerDrag.ThreeFingerDragTimerStopping = TRUE;
		if (!alreadyStopping) {
			WdfTimerStop(DeviceContext->ThreeFingerDrag.ThreeFingerDragTimer, FALSE);
		}
	}

	// Blocking waits must run at PASSIVE_LEVEL outside ThreeFingerDragLock and RecoveryLock
	// per the centralized lock-ordering contract in Device.h.
	if (WaitForCallbacks) {
		WdfTimerStop(DeviceContext->ThreeFingerDrag.ThreeFingerDragTimer, TRUE);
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
	BOOLEAN active;

	device = WdfTimerGetParentObject(Timer);
	deviceContext = PtpFilterGetContext(device);
	if (!PtpFilterRecoveryIsEpochActive(deviceContext)) {
		return;
	}
	nowMs = KeQueryInterruptTime() / 10000ULL;

	WdfSpinLockAcquire(deviceContext->ThreeFingerDrag.ThreeFingerDragLock);
	active = !deviceContext->ThreeFingerDrag.ThreeFingerDragTimerStopping &&
		PtpFilterRecoveryIsEpochActive(deviceContext);
	if (active) {
		TfdOnTimeout(&deviceContext->ThreeFingerDrag.ThreeFingerDragState, nowMs, &action, &scanTime);
		if (action.TimerAction == TFD_TIMER_START && deviceContext->ThreeFingerDrag.ThreeFingerDragTimer != NULL) {
			WdfTimerStart(deviceContext->ThreeFingerDrag.ThreeFingerDragTimer, WDF_REL_TIMEOUT_IN_MS(action.TimerDelayMs));
		}
	}
	WdfSpinLockRelease(deviceContext->ThreeFingerDrag.ThreeFingerDragLock);

	if (!active || !PtpFilterRecoveryIsEpochActive(deviceContext)) {
		return;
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
	if (deviceContext->ThreeFingerDrag.ThreeFingerDragLock == NULL) {
		return;
	}

	WdfSpinLockAcquire(deviceContext->ThreeFingerDrag.ThreeFingerDragLock);
	if (deviceContext->ThreeFingerDrag.ThreeFingerDragTimer != NULL &&
		!deviceContext->ThreeFingerDrag.ThreeFingerDragTimerStopping) {
		WdfTimerStop(deviceContext->ThreeFingerDrag.ThreeFingerDragTimer, FALSE);
	}
	TfdReset(&deviceContext->ThreeFingerDrag.ThreeFingerDragState, &scanTime);
	WdfSpinLockRelease(deviceContext->ThreeFingerDrag.ThreeFingerDragLock);

	PtpFilterTryDeliverPendingRelease(deviceContext);
}

typedef struct _PTP_MT2_DECODED_FRAME {
	WDFREQUEST PtpRequest;
	PTP_REPORT OutputReport;
	PTP_SETTINGS_SNAPSHOT SettingsSnapshot;
	BOOLEAN IsSurfaceReportOn;
	LONG SurfaceReportGeneration;
	LONG ButtonReportGeneration;
} PTP_MT2_DECODED_FRAME;

typedef enum _PTP_MT2_STAGE2_DISPOSITION {
	PTP_MT2_DISPOSITION_COMMIT = 0,
	PTP_MT2_DISPOSITION_HANDLED
} PTP_MT2_STAGE2_DISPOSITION;

// Stage 1: Pre-flight length check, pending release drain, upstream queue pop,
// and synchronized settings snapshot + contact decoding.
_IRQL_requires_max_(DISPATCH_LEVEL)
static BOOLEAN
PtpFilterInputDecodeMT2Frame(
	_In_reads_bytes_(BufferLength) PUCHAR Buffer,
	_In_ SIZE_T BufferLength,
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ LONG PowerEpoch,
	_Out_ PTP_MT2_DECODED_FRAME* Frame
)
{
	NTSTATUS status;
	WDFDRIVER driver;
	PDRIVER_CONTEXT driverContext;
	const TRACKPAD_REPORT_TYPE5* mt_report;
	UINT32 timestamp;
	AMT_MT2_AXIS_BOUNDS bounds;
	AMT_MT2_DECODER_SETTINGS settings;
	AMT_MT2_RELEASED_SLOTS releasedSlots;
	size_t k;

	driver = WdfGetDriver();
	if (driver == NULL) {
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_INPUT, "%!FUNC! driver == NULL");
		return FALSE;
	}
	driverContext = PtpFilterDriverGetContext(driver);
	mt_report = (const TRACKPAD_REPORT_TYPE5*)Buffer;

	// Pre-flight check 1: the response size should be sane
	if (BufferLength < sizeof(TRACKPAD_REPORT_TYPE5) ||
		(BufferLength - sizeof(TRACKPAD_REPORT_TYPE5)) % sizeof(TRACKPAD_FINGER_TYPE5) != 0) {
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_INPUT, "%!FUNC! Malformed input received. Length = %llu. Attempt to reconfigure the device.", BufferLength);
		PtpFilterResetThreeFingerDrag(DeviceContext->Device);
		PtpFilterArmRecoveryTimerForEpoch(DeviceContext, PowerEpoch, WDF_REL_TIMEOUT_IN_SEC(3));
		return FALSE;
	}

	PtpFilterRecoveryResetEmptyReads(DeviceContext);

	// Deliver any pending synthetic button-up before processing new contacts.
	// If a release is still pending (queue empty) or currently being completed
	// by another thread, do not allow this new report to overtake it.
	if (!PtpFilterTryDeliverPendingRelease(DeviceContext)) {
		PtpFilterInputReplenishTransportRequests(DeviceContext->Device);
		return FALSE;
	}

	// Retrieve PTP output request
	status = WdfIoQueueRetrieveNextRequest(DeviceContext->HidReadQueue, &Frame->PtpRequest);
	if (!NT_SUCCESS(status)) {
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_INPUT, "%!FUNC! WdfIoQueueRetrieveNextRequest failed with %!STATUS!", status);
		return FALSE;
	}

	timestamp = (mt_report->TimestampHigh << 5) | mt_report->TimestampLow;

	// Clear the whole report so the contact slots beyond ContactCount do not
	// carry stack data.
	RtlZeroMemory(&Frame->OutputReport, sizeof(Frame->OutputReport));
	Frame->OutputReport.ReportID = REPORTID_MULTITOUCH;
	Frame->OutputReport.IsButtonClicked = (UCHAR)mt_report->Button;
	Frame->OutputReport.ScanTime = (USHORT)timestamp * 10;

	releasedSlots.Count = 0;

	// Lock order: InputStateLock -> SettingsLock (leaf); see Device.h.
	// Read the settings snapshot under InputStateLock so concurrent completions
	// consume a monotonic generation and cannot roll InputSettingsGeneration
	// backwards or clear newer decoder state.
	WdfSpinLockAcquire(DeviceContext->InputStateLock);

	PtpFilterReadSettingsSnapshot(driverContext, &Frame->SettingsSnapshot);

	// Sample ButtonReportGeneration before IsButtonReportOn so a concurrent
	// button-off (which clears IsButtonReportOn before incrementing
	// ButtonReportGeneration) cannot be paired with a pre-off TRUE flag.
	Frame->ButtonReportGeneration = InterlockedCompareExchange(&DeviceContext->ButtonReportGeneration, 0, 0);
	if (InterlockedCompareExchange(&DeviceContext->IsButtonReportOn, 0, 0) == FALSE ||
		Frame->SettingsSnapshot.ButtonDisabled) {
		Frame->OutputReport.IsButtonClicked = 0;
	}

	if (DeviceContext->InputSettingsGeneration != Frame->SettingsSnapshot.SettingsGeneration) {
		DeviceContext->PrevPtpReportAux1.Id = (UINT32)-1;
		DeviceContext->PrevPtpReportAux1.TipSwitch = 0;
		DeviceContext->PrevPtpReportAux2.Id = (UINT32)-1;
		DeviceContext->PrevPtpReportAux2.TipSwitch = 0;
		DeviceContext->PrevIsButtonClicked = 0;
		DeviceContext->InputSettingsGeneration = Frame->SettingsSnapshot.SettingsGeneration;
	}

	// Touch: sample SurfaceReportGeneration before IsSurfaceReportOn so a
	// concurrent surface-off (which clears IsSurfaceReportOn before
	// incrementing SurfaceReportGeneration) cannot be paired with a pre-off
	// TRUE flag.
	Frame->SurfaceReportGeneration = InterlockedCompareExchange(&DeviceContext->SurfaceReportGeneration, 0, 0);
	Frame->IsSurfaceReportOn = (InterlockedCompareExchange(&DeviceContext->IsSurfaceReportOn, 0, 0) != FALSE);
	if (Frame->IsSurfaceReportOn) {
		SIZE_T raw_n = (BufferLength - sizeof(TRACKPAD_REPORT_TYPE5)) / sizeof(TRACKPAD_FINGER_TYPE5);

		bounds.XMin = DeviceContext->X.min;
		bounds.XMax = DeviceContext->X.max;
		bounds.YMin = DeviceContext->Y.min;
		bounds.YMax = DeviceContext->Y.max;

		settings.StopPressure = Frame->SettingsSnapshot.StopPressure;
		settings.StopSize = Frame->SettingsSnapshot.StopSize;
		settings.IgnoreButtonFinger = Frame->SettingsSnapshot.IgnoreButtonFinger;
		settings.IgnoreNearFingers = Frame->SettingsSnapshot.IgnoreNearFingers;
		settings.PalmRejection = Frame->SettingsSnapshot.PalmRejection;
		settings.InvertMovement = Frame->SettingsSnapshot.InvertMovement;

		AmtPtpMt2DecodeContacts(
			mt_report->Fingers,
			raw_n,
			&bounds,
			&settings,
			&DeviceContext->PrevPtpReportAux1,
			&DeviceContext->PrevPtpReportAux2,
			DeviceContext->PrevIsButtonClicked,
			&Frame->OutputReport,
			&releasedSlots
		);
	}

	// Track physical button state for IgnoreButtonFinger before three-finger drag synthesis.
	DeviceContext->PrevIsButtonClicked = Frame->OutputReport.IsButtonClicked;
	WdfSpinLockRelease(DeviceContext->InputStateLock);

	if (Frame->IsSurfaceReportOn) {
		for (k = 0; k < releasedSlots.Count; k++) {
			UINT32 releasedId = releasedSlots.ReleasedIds[k];
			TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_INPUT, "%!FUNC! Slot %lu absent from frame, releasing pointer-lock entry (Id 0x%08lx)", (ULONG)(releasedId & 0xF), (ULONG)releasedId);
		}
	}

	return TRUE;
}

// Stage 2: Four-way generation verification (PowerEpoch, TransportFailureGeneration,
// SurfaceReportGeneration, ButtonReportGeneration), three-finger drag state advancement,
// and 6-way output report dispatch.
_IRQL_requires_max_(DISPATCH_LEVEL)
static PTP_MT2_STAGE2_DISPOSITION
PtpFilterInputAdvanceMT2State(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ LONG PowerEpoch,
	_In_ LONG TransportFailureGeneration,
	_Inout_ PTP_MT2_DECODED_FRAME* Frame,
	_Out_ PBOOLEAN SyntheticDownInFlight
)
{
	NTSTATUS status;
	TFD_CONFIG tfdConfig;
	TFD_INPUT_FRAME tfdInput;
	TFD_ACTION tfdAction;
	BOOLEAN deferFrame = FALSE;
	BOOLEAN staleFrame = FALSE;
	BOOLEAN deliverPendingNow = FALSE;
	BOOLEAN surfaceSuppressed = FALSE;
	BOOLEAN buttonSuppressed = FALSE;
	TFD_U16 pendingScanTime = 0;

	*SyntheticDownInFlight = FALSE;

	RtlZeroMemory(&tfdConfig, sizeof(tfdConfig));
	RtlZeroMemory(&tfdInput, sizeof(tfdInput));
	RtlZeroMemory(&tfdAction, sizeof(tfdAction));
	tfdAction.ReportAction = TFD_ACTION_PASSTHROUGH;
	tfdAction.TimerAction = TFD_TIMER_NONE;

	if (Frame->IsSurfaceReportOn) {
		UCHAR c;

		tfdConfig.Enabled = Frame->SettingsSnapshot.ThreeFingerDrag ? TFD_TRUE : TFD_FALSE;
		tfdConfig.ReleaseDelayMs = Frame->SettingsSnapshot.ThreeFingerDragReleaseDelayMs;
		tfdConfig.MaxX = (TFD_U16)(DeviceContext->X.max - DeviceContext->X.min);
		tfdConfig.MaxY = (TFD_U16)(DeviceContext->Y.max - DeviceContext->Y.min);

		tfdInput.NowMs = KeQueryInterruptTime() / 10000ULL;
		tfdInput.ScanTime = Frame->OutputReport.ScanTime;
		tfdInput.PhysicalButton = Frame->OutputReport.IsButtonClicked;
		tfdInput.ContactCount = Frame->OutputReport.ContactCount;
		for (c = 0; c < Frame->OutputReport.ContactCount && c < PTP_MAX_CONTACT_POINTS; c++) {
			tfdInput.Contacts[c].ContactId = Frame->OutputReport.Contacts[c].ContactID;
			tfdInput.Contacts[c].X = Frame->OutputReport.Contacts[c].X;
			tfdInput.Contacts[c].Y = Frame->OutputReport.Contacts[c].Y;
			tfdInput.Contacts[c].Width = Frame->OutputReport.Contacts[c].Width;
			tfdInput.Contacts[c].Height = Frame->OutputReport.Contacts[c].Height;
			tfdInput.Contacts[c].Pressure = Frame->OutputReport.Contacts[c].Pressure;
			tfdInput.Contacts[c].TipSwitch = Frame->OutputReport.Contacts[c].TipSwitch;
			tfdInput.Contacts[c].Confidence = Frame->OutputReport.Contacts[c].Confidence;
		}
	}

	WdfSpinLockAcquire(DeviceContext->ThreeFingerDrag.ThreeFingerDragLock);
	if (!PtpFilterRecoveryIsFrameCurrent(DeviceContext, PowerEpoch, TransportFailureGeneration)) {
		staleFrame = TRUE;
	} else if (TfdIsReleaseInProgress(&DeviceContext->ThreeFingerDrag.ThreeFingerDragState) ||
		TfdHasInFlightSyntheticDown(&DeviceContext->ThreeFingerDrag.ThreeFingerDragState)) {
		deferFrame = TRUE;
	} else if (TfdHasPendingRelease(&DeviceContext->ThreeFingerDrag.ThreeFingerDragState)) {
		TfdBeginPendingReleaseDelivery(&DeviceContext->ThreeFingerDrag.ThreeFingerDragState, &pendingScanTime);
		deliverPendingNow = TRUE;
	} else {
		if (InterlockedCompareExchange(&DeviceContext->IsButtonReportOn, 0, 0) == FALSE ||
			InterlockedCompareExchange(&DeviceContext->ButtonReportGeneration, 0, 0) != Frame->ButtonReportGeneration) {
			buttonSuppressed = TRUE;
			tfdInput.PhysicalButton = 0;
		}

		if (Frame->IsSurfaceReportOn) {
			if (InterlockedCompareExchange(&DeviceContext->IsSurfaceReportOn, 0, 0) == FALSE ||
				InterlockedCompareExchange(&DeviceContext->SurfaceReportGeneration, 0, 0) != Frame->SurfaceReportGeneration) {
				surfaceSuppressed = TRUE;
			} else {
				TfdProcessFrame(&DeviceContext->ThreeFingerDrag.ThreeFingerDragState, &tfdConfig, &tfdInput, &tfdAction);
				if (TfdActionIsSyntheticDown(&tfdAction)) {
					TfdBeginSyntheticDown(&DeviceContext->ThreeFingerDrag.ThreeFingerDragState);
					*SyntheticDownInFlight = TRUE;
				}
				if (DeviceContext->ThreeFingerDrag.ThreeFingerDragTimer != NULL &&
					!DeviceContext->ThreeFingerDrag.ThreeFingerDragTimerStopping) {
					if (tfdAction.TimerAction == TFD_TIMER_STOP) {
						WdfTimerStop(DeviceContext->ThreeFingerDrag.ThreeFingerDragTimer, FALSE);
					} else if (tfdAction.TimerAction == TFD_TIMER_START &&
						PtpFilterRecoveryIsEpochActive(DeviceContext)) {
						WdfTimerStart(DeviceContext->ThreeFingerDrag.ThreeFingerDragTimer, WDF_REL_TIMEOUT_IN_MS(tfdAction.TimerDelayMs));
					}
				}
			}
		}
	}
	WdfSpinLockRelease(DeviceContext->ThreeFingerDrag.ThreeFingerDragLock);

	if (staleFrame) {
		status = WdfRequestRequeue(Frame->PtpRequest);
		if (!NT_SUCCESS(status)) {
			WdfRequestComplete(Frame->PtpRequest, status);
		}
		PtpFilterRecoveryEnqueueReplenishIfActive(DeviceContext);
		return PTP_MT2_DISPOSITION_HANDLED;
	}

	if (deferFrame) {
		status = WdfRequestRequeue(Frame->PtpRequest);
		if (!NT_SUCCESS(status)) {
			WdfRequestComplete(Frame->PtpRequest, status);
		}
		PtpFilterInputReplenishTransportRequests(DeviceContext->Device);
		return PTP_MT2_DISPOSITION_HANDLED;
	}

	if (deliverPendingNow) {
		BOOLEAN delivered = PtpFilterCompleteButtonUpRequest(Frame->PtpRequest, pendingScanTime);
		WdfSpinLockAcquire(DeviceContext->ThreeFingerDrag.ThreeFingerDragLock);
		TfdFinishPendingReleaseDelivery(
			&DeviceContext->ThreeFingerDrag.ThreeFingerDragState,
			delivered ? TFD_TRUE : TFD_FALSE,
			pendingScanTime
		);
		WdfSpinLockRelease(DeviceContext->ThreeFingerDrag.ThreeFingerDragLock);
		if (!delivered) {
			PtpFilterTryDeliverPendingRelease(DeviceContext);
		}
		return PTP_MT2_DISPOSITION_HANDLED;
	}

	if (surfaceSuppressed) {
		// Surface reporting was turned off (and three-finger drag reset)
		// after this frame sampled IsSurfaceReportOn. Suppress decoded
		// contacts so this pre-switch frame neither emits stale contacts
		// nor re-arms three-finger drag.
		RtlZeroMemory(Frame->OutputReport.Contacts, sizeof(Frame->OutputReport.Contacts));
		Frame->OutputReport.ContactCount = 0;
		if (buttonSuppressed) {
			Frame->OutputReport.IsButtonClicked = 0;
		}
	} else if (tfdAction.ReportAction == TFD_ACTION_OVERRIDE_REPORT) {
		RtlZeroMemory(Frame->OutputReport.Contacts, sizeof(Frame->OutputReport.Contacts));
		Frame->OutputReport.ContactCount = tfdAction.Report.ContactCount;
		Frame->OutputReport.IsButtonClicked = tfdAction.Report.IsButtonClicked;
		Frame->OutputReport.MechanicalForce = tfdAction.Report.MechanicalForce;
		if (tfdAction.Report.ContactCount == 1) {
			Frame->OutputReport.Contacts[0].ContactID = tfdAction.Report.Contact.ContactId;
			Frame->OutputReport.Contacts[0].TipSwitch = tfdAction.Report.Contact.TipSwitch;
			Frame->OutputReport.Contacts[0].Confidence = tfdAction.Report.Contact.Confidence;
			Frame->OutputReport.Contacts[0].X = tfdAction.Report.Contact.X;
			Frame->OutputReport.Contacts[0].Y = tfdAction.Report.Contact.Y;
			Frame->OutputReport.Contacts[0].Width = tfdAction.Report.Contact.Width;
			Frame->OutputReport.Contacts[0].Height = tfdAction.Report.Contact.Height;
			Frame->OutputReport.Contacts[0].Pressure = tfdAction.Report.Contact.Pressure;
		}
	} else if (buttonSuppressed) {
		// Physical button reporting was turned off after this frame sampled
		// IsButtonReportOn (including frames started in button-only mode).
		Frame->OutputReport.IsButtonClicked = 0;
	}

	return PTP_MT2_DISPOSITION_COMMIT;
}

// Stage 3: Copy assembled PTP_REPORT into the upstream read request, complete it,
// release synthetic-down ordering state, and apply the tiered error policy.
_IRQL_requires_max_(DISPATCH_LEVEL)
static VOID
PtpFilterInputCommitMT2Report(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ const PTP_MT2_DECODED_FRAME* Frame,
	_In_ BOOLEAN SyntheticDownInFlight
)
{
	NTSTATUS status;
	WDFMEMORY ptpRequestMemory;

	status = WdfRequestRetrieveOutputMemory(Frame->PtpRequest, &ptpRequestMemory);
	if (!NT_SUCCESS(status)) {
		// Tier 1 (single-frame safe completion): upstream request has no valid output memory.
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_INPUT, "%!FUNC! WdfRequestRetrieveOutputBuffer failed with %!STATUS!", status);
		WdfRequestComplete(Frame->PtpRequest, status);
		if (SyntheticDownInFlight) {
			PtpFilterFinishSyntheticDown(DeviceContext);
		}
		return;
	}

	status = WdfMemoryCopyFromBuffer(ptpRequestMemory, 0, (PVOID)&Frame->OutputReport, sizeof(PTP_REPORT));
	if (!NT_SUCCESS(status)) {
		// Tier 3 (device restart): copying into a validated output memory failed unexpectedly.
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_INPUT, "%!FUNC! WdfMemoryCopyFromBuffer failed with %!STATUS!", status);
		WdfRequestComplete(Frame->PtpRequest, status);
		if (SyntheticDownInFlight) {
			PtpFilterFinishSyntheticDown(DeviceContext);
		}
		WdfDeviceSetFailed(DeviceContext->Device, WdfDeviceFailedAttemptRestart);
		return;
	}

	WdfRequestSetInformation(Frame->PtpRequest, sizeof(PTP_REPORT));
	WdfRequestComplete(Frame->PtpRequest, status);
	if (SyntheticDownInFlight) {
		PtpFilterFinishSyntheticDown(DeviceContext);
	}
}

static
VOID
PtpFilterInputParseMT2Report(
	_In_ PUCHAR Buffer,
	_In_ SIZE_T BufferLength,
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ LONG PowerEpoch,
	_In_ LONG TransportFailureGeneration
)
{
	PTP_MT2_DECODED_FRAME frame;
	BOOLEAN syntheticDownInFlight = FALSE;

	if (!PtpFilterInputDecodeMT2Frame(Buffer, BufferLength, DeviceContext, PowerEpoch, &frame)) {
		return;
	}

	if (PtpFilterInputAdvanceMT2State(
		DeviceContext,
		PowerEpoch,
		TransportFailureGeneration,
		&frame,
		&syntheticDownInFlight) == PTP_MT2_DISPOSITION_HANDLED) {
		return;
	}

	PtpFilterInputCommitMT2Report(DeviceContext, &frame, syntheticDownInFlight);
}

static
VOID
PtpFilterInputParseReport(
	_In_ PUCHAR Buffer,
	_In_ SIZE_T BufferLength,
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ LONG PowerEpoch,
	_In_ LONG TransportFailureGeneration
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
			PtpFilterInputParseReport(Buffer, BufferLength, DeviceContext, PowerEpoch, TransportFailureGeneration);
		}
		else
		{
			PtpFilterRecoveryResetEmptyReads(DeviceContext);
			TraceEvents(TRACE_LEVEL_WARNING, TRACE_INPUT,
				"%!FUNC! Mouse Packet - Setting Wellspring mode");
			PtpFilterResetThreeFingerDrag(DeviceContext->Device);
			PtpFilterArmRecoveryTimerForEpoch(DeviceContext, PowerEpoch, WDF_REL_TIMEOUT_IN_SEC(3));
		}
		break;

	case 0x31: // MT2 report
		PtpFilterInputParseMT2Report(Buffer, BufferLength, DeviceContext, PowerEpoch, TransportFailureGeneration);
		break;

	case 0xF7: // Two packets in one (0xF7, pkt 1 len, <pkt 1>, <pkt 2>)
	case 0xFC: // Part one of large packet
	case 0xFE: // Part two of large packet
	case 0x90: // Battery status
	default:
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_INPUT,
			"%!FUNC! Unhandled packet (Report ID: 0x%x)", reportId);
		PtpFilterHandleSpuriousTransportRead(DeviceContext, PowerEpoch, TransportFailureGeneration);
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
	LONG requestGeneration;
	LONG currentGeneration;
	BOOLEAN isStale;
	NTSTATUS ioStatus;

	UNREFERENCED_PARAMETER(Target);
	
	requestContext = (PWORKER_REQUEST_CONTEXT)Context;
	deviceContext = requestContext->DeviceContext;
	WDFMEMORY finishedMemory = requestContext->RequestMemory;
	poolSlot = requestContext->PoolSlot;
	requestEpoch = requestContext->PowerEpoch;
	requestGeneration = requestContext->TransportFailureGeneration;
	ioStatus = Params->IoStatus.Status;

	isStale = PtpFilterRecoveryCompleteTransportRead(
		deviceContext,
		requestEpoch,
		requestGeneration,
		&currentEpoch,
		&currentGeneration
	);

	// Ignore completions from a prior power epoch, a prior failed transport
	// generation, or while the device is no longer active.
	if (isStale) {
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_INPUT,
			"Ignoring stale transport read: %!STATUS! (epoch %ld != %ld, gen %ld != %ld)",
			ioStatus, requestEpoch, currentEpoch, requestGeneration, currentGeneration);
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
		PtpFilterScheduleTransportRecovery(deviceContext, requestEpoch, requestGeneration);
		goto cleanup;
	}
	responseBuffer = WdfMemoryGetBuffer(Params->Parameters.Ioctl.Output.Buffer, NULL);

	// Pre-flight check 0: Right now we only have Magic Trackpad 2 (BT and USB)
	if (deviceContext->VendorID != HID_VID_APPLE_USB && deviceContext->VendorID != HID_VID_APPLE_BT) {
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_INPUT, "%!FUNC! Unsupported device entered this routine");
		WdfDeviceSetFailed(deviceContext->Device, WdfDeviceFailedNoRestart);
		goto cleanup;
	}

	// Pre-flight check 1: if size is 0, this is not something we need. Ignore the read, and issue next request
	// until consecutive empty completions exceed the threshold and back off to timer-based recovery.
	if (responseLength <= 0) {
		PtpFilterHandleSpuriousTransportRead(deviceContext, requestEpoch, requestGeneration);
		goto cleanup;
	}

	PtpFilterInputParseReport(responseBuffer, responseLength, deviceContext, requestEpoch, requestGeneration);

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
