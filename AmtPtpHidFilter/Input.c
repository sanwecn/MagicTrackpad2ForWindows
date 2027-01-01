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
	if (InterlockedCompareExchange(&DeviceContext->PowerEpoch, 0, 0) == ExpectedEpoch) {
		WdfTimerStart(DeviceContext->HidTransportRecoveryTimer, Timeout);
	}
	WdfSpinLockRelease(DeviceContext->RecoveryLock);
}

static VOID
PtpFilterScheduleTransportRecovery(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ LONG ExpectedEpoch,
	_In_ LONG ExpectedGeneration
)
{
	BOOLEAN shouldResetDrag = FALSE;

	if ((ExpectedEpoch & 1) == 0) {
		return;
	}

	WdfSpinLockAcquire(DeviceContext->RecoveryLock);
	if (InterlockedCompareExchange(&DeviceContext->PowerEpoch, 0, 0) == ExpectedEpoch &&
		InterlockedCompareExchange(&DeviceContext->TransportFailureGeneration, 0, 0) == ExpectedGeneration &&
		InterlockedCompareExchange(&DeviceContext->DeviceConfigured, 0, 0) != FALSE) {
		InterlockedExchange(&DeviceContext->DeviceConfigured, FALSE);
		InterlockedIncrement(&DeviceContext->TransportFailureGeneration);
		DeviceContext->ActiveEpochTransportReads = 0;
		PtpFilterAdvanceHapticGeneration(DeviceContext);
		WdfTimerStart(DeviceContext->HidTransportRecoveryTimer, WDF_REL_TIMEOUT_IN_SEC(3));
		shouldResetDrag = TRUE;
	}
	WdfSpinLockRelease(DeviceContext->RecoveryLock);

	if (shouldResetDrag) {
		// Release any active three-finger drag immediately so the left button
		// never sticks down during a Bluetooth transport outage.
		PtpFilterResetThreeFingerDrag(DeviceContext->Device);
	}
}

static VOID
PtpFilterHandleSpuriousTransportRead(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ LONG ExpectedEpoch,
	_In_ LONG ExpectedGeneration
)
{
	LONG consecutive = 0;
	BOOLEAN backedOff = FALSE;

	if ((ExpectedEpoch & 1) == 0) {
		return;
	}

	WdfSpinLockAcquire(DeviceContext->RecoveryLock);
	if (InterlockedCompareExchange(&DeviceContext->PowerEpoch, 0, 0) == ExpectedEpoch &&
		InterlockedCompareExchange(&DeviceContext->TransportFailureGeneration, 0, 0) == ExpectedGeneration &&
		InterlockedCompareExchange(&DeviceContext->DeviceConfigured, 0, 0) != FALSE) {
		consecutive = InterlockedIncrement(&DeviceContext->ConsecutiveEmptyReads);
		if (consecutive < PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD) {
			WdfWorkItemEnqueue(DeviceContext->HidTransportRecoveryWorkItem);
		}
		else {
			InterlockedExchange(&DeviceContext->DeviceConfigured, FALSE);
			InterlockedIncrement(&DeviceContext->TransportFailureGeneration);
			DeviceContext->ActiveEpochTransportReads = 0;
			PtpFilterAdvanceHapticGeneration(DeviceContext);
			WdfTimerStart(DeviceContext->HidTransportRecoveryTimer, WDF_REL_TIMEOUT_IN_SEC(3));
			backedOff = TRUE;
		}
	}
	WdfSpinLockRelease(DeviceContext->RecoveryLock);

	if (backedOff) {
		TraceEvents(TRACE_LEVEL_WARNING, TRACE_INPUT,
			"%!FUNC! %ld consecutive empty or unhandled transport reads; backing off to recovery timer",
			consecutive);
		// Release any active three-finger drag outside RecoveryLock when entering backoff
		// so the synthetic left button never sticks down while transport reads are paused.
		PtpFilterResetThreeFingerDrag(DeviceContext->Device);
	}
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
	LONG activeEpochReads;
	LONG deficit;
	LONG powerEpoch;

	deviceContext = PtpFilterGetContext(Device);

	// Only issue reads while in an active power epoch and DeviceConfigured is set:
	// from device start, and again after the recovery timer has reconfigured the device
	// following a transport failure.
	powerEpoch = InterlockedCompareExchange(&deviceContext->PowerEpoch, 0, 0);
	if ((powerEpoch & 1) == 0 ||
		InterlockedCompareExchange(&deviceContext->DeviceConfigured, 0, 0) == FALSE) {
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
	WdfSpinLockAcquire(deviceContext->RecoveryLock);
	if (InterlockedCompareExchange(&deviceContext->PowerEpoch, 0, 0) != powerEpoch ||
		InterlockedCompareExchange(&deviceContext->DeviceConfigured, 0, 0) == FALSE) {
		WdfSpinLockRelease(deviceContext->RecoveryLock);
		return;
	}
	activeEpochReads = deviceContext->ActiveEpochTransportReads;
	WdfSpinLockRelease(deviceContext->RecoveryLock);
	deficit = (LONG) queuedRequests - activeEpochReads;

	if (deficit > 1) {
		TraceEvents(TRACE_LEVEL_WARNING, TRACE_INPUT, "%!FUNC! Transport reads fell behind: queued = %lu, active = %ld, outstanding = %ld, issuing %ld",
			queuedRequests, activeEpochReads,
			InterlockedCompareExchange(&deviceContext->OutstandingTransportReads, 0, 0),
			deficit);
	}

	while (deficit > 0) {
		if (InterlockedCompareExchange(&deviceContext->PowerEpoch, 0, 0) != powerEpoch ||
			InterlockedCompareExchange(&deviceContext->DeviceConfigured, 0, 0) == FALSE) {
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

	powerEpoch = InterlockedCompareExchange(&deviceContext->PowerEpoch, 0, 0);
	transportGeneration = InterlockedCompareExchange(&deviceContext->TransportFailureGeneration, 0, 0);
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

	// Re-check epoch and configured state atomically under RecoveryLock before
	// committing to send, so ActiveEpochTransportReads is only incremented for
	// requests belonging to the current active epoch.
	WdfSpinLockAcquire(deviceContext->RecoveryLock);
	if (InterlockedCompareExchange(&deviceContext->PowerEpoch, 0, 0) != powerEpoch ||
		InterlockedCompareExchange(&deviceContext->DeviceConfigured, 0, 0) == FALSE) {
		WdfSpinLockRelease(deviceContext->RecoveryLock);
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
	transportGeneration = InterlockedCompareExchange(&deviceContext->TransportFailureGeneration, 0, 0);
	requestContext->TransportFailureGeneration = transportGeneration;
	if (poolSlot != NULL) {
		InterlockedExchange(&poolSlot->OwnerMask, HID_READ_SLOT_SENDER_OWNED | HID_READ_SLOT_COMPLETION_OWNED);
	}

	// Count before sending: the completion routine, which decrements, can run before
	// WdfRequestSend returns.
	InterlockedIncrement(&deviceContext->OutstandingTransportReads);
	deviceContext->ActiveEpochTransportReads++;
	WdfSpinLockRelease(deviceContext->RecoveryLock);

	requestStatus = WdfRequestSend(hidReadRequest, deviceContext->HidIoTarget, NULL);
	if (!requestStatus) {
		NTSTATUS sendStatus = WdfRequestGetStatus(hidReadRequest);

		// Not sent, so the completion routine will not run for this request.
		InterlockedDecrement(&deviceContext->OutstandingTransportReads);
		WdfSpinLockAcquire(deviceContext->RecoveryLock);
		if (InterlockedCompareExchange(&deviceContext->PowerEpoch, 0, 0) == powerEpoch &&
			InterlockedCompareExchange(&deviceContext->TransportFailureGeneration, 0, 0) == transportGeneration &&
			deviceContext->ActiveEpochTransportReads > 0) {
			deviceContext->ActiveEpochTransportReads--;
		}
		WdfSpinLockRelease(deviceContext->RecoveryLock);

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
PtpFilterCompleteSynthReportRequest(
	_In_ WDFREQUEST PtpRequest,
	_In_ const TFD_SYNTH_REPORT* SynthReport,
	_In_ USHORT ScanTime
)
{
	NTSTATUS status;
	WDFMEMORY ptpRequestMemory;
	PTP_REPORT ptpOutputReport;
	UCHAR c;

	RtlZeroMemory(&ptpOutputReport, sizeof(ptpOutputReport));
	ptpOutputReport.ReportID = REPORTID_MULTITOUCH;
	ptpOutputReport.ScanTime = ScanTime;
	if (SynthReport != NULL) {
		UCHAR count = SynthReport->ContactCount;
		if (count > PTP_MAX_CONTACT_POINTS) {
			count = PTP_MAX_CONTACT_POINTS;
		}
		ptpOutputReport.ContactCount = count;
		ptpOutputReport.IsButtonClicked = SynthReport->IsButtonClicked;
		ptpOutputReport.MechanicalForce = SynthReport->MechanicalForce;
		for (c = 0; c < count; c++) {
			ptpOutputReport.Contacts[c].ContactID = SynthReport->Contacts[c].ContactId;
			ptpOutputReport.Contacts[c].TipSwitch = SynthReport->Contacts[c].TipSwitch;
			ptpOutputReport.Contacts[c].Confidence = SynthReport->Contacts[c].Confidence;
			ptpOutputReport.Contacts[c].X = SynthReport->Contacts[c].X;
			ptpOutputReport.Contacts[c].Y = SynthReport->Contacts[c].Y;
			ptpOutputReport.Contacts[c].Width = SynthReport->Contacts[c].Width;
			ptpOutputReport.Contacts[c].Height = SynthReport->Contacts[c].Height;
			ptpOutputReport.Contacts[c].Pressure = SynthReport->Contacts[c].Pressure;
		}
	}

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

static BOOLEAN
PtpFilterCompleteButtonUpRequest(
	_In_ WDFREQUEST PtpRequest,
	_In_ USHORT ScanTime
)
{
	return PtpFilterCompleteSynthReportRequest(PtpRequest, NULL, ScanTime);
}

// Returns TRUE if no pending release or follow-up remains pending or in-progress
// (safe to emit a new hardware report), or FALSE if a release/follow-up is still
// waiting for a queued read request or is currently being completed by another thread.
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
	BOOLEAN deliveringRelease;
	TFD_SYNTH_REPORT followUpReport;

	if (DeviceContext == NULL || DeviceContext->ThreeFingerDragLock == NULL) {
		return TRUE;
	}

	for (;;) {
		ptpRequest = NULL;
		scanTime = 0;
		deliveringRelease = FALSE;
		RtlZeroMemory(&followUpReport, sizeof(followUpReport));

		WdfSpinLockAcquire(DeviceContext->ThreeFingerDragLock);
		if (TfdIsReleaseInProgress(&DeviceContext->ThreeFingerDragState) ||
			TfdHasInFlightSyntheticDown(&DeviceContext->ThreeFingerDragState)) {
			WdfSpinLockRelease(DeviceContext->ThreeFingerDragLock);
			return FALSE;
		}
		if (TfdHasPendingRelease(&DeviceContext->ThreeFingerDragState)) {
			deliveringRelease = TRUE;
		} else if (!TfdHasPendingFollowUp(&DeviceContext->ThreeFingerDragState)) {
			WdfSpinLockRelease(DeviceContext->ThreeFingerDragLock);
			return TRUE;
		}

		status = WdfIoQueueRetrieveNextRequest(DeviceContext->HidReadQueue, &ptpRequest);
		if (!NT_SUCCESS(status)) {
			WdfSpinLockRelease(DeviceContext->ThreeFingerDragLock);
			return FALSE;
		}

		if (deliveringRelease) {
			TfdBeginPendingReleaseDelivery(&DeviceContext->ThreeFingerDragState, &scanTime);
		} else {
			TfdBeginPendingFollowUpDelivery(&DeviceContext->ThreeFingerDragState, &followUpReport, &scanTime);
		}
		WdfSpinLockRelease(DeviceContext->ThreeFingerDragLock);

		if (deliveringRelease) {
			delivered = PtpFilterCompleteButtonUpRequest(ptpRequest, scanTime);
		} else {
			delivered = PtpFilterCompleteSynthReportRequest(ptpRequest, &followUpReport, scanTime);
		}

		WdfSpinLockAcquire(DeviceContext->ThreeFingerDragLock);
		if (deliveringRelease) {
			TfdFinishPendingReleaseDelivery(
				&DeviceContext->ThreeFingerDragState,
				delivered ? TFD_TRUE : TFD_FALSE,
				scanTime
			);
		} else {
			TfdFinishPendingFollowUpDelivery(
				&DeviceContext->ThreeFingerDragState,
				delivered ? TFD_TRUE : TFD_FALSE,
				&followUpReport,
				scanTime
			);
		}
		WdfSpinLockRelease(DeviceContext->ThreeFingerDragLock);
	}
}

_IRQL_requires_max_(DISPATCH_LEVEL)
static VOID
PtpFilterFinishSyntheticDown(
	_In_ PDEVICE_CONTEXT DeviceContext
)
{
	BOOLEAN hasPending;

	WdfSpinLockAcquire(DeviceContext->ThreeFingerDragLock);
	TfdFinishSyntheticDown(&DeviceContext->ThreeFingerDragState);
	hasPending = (TfdHasPendingRelease(&DeviceContext->ThreeFingerDragState) ||
		TfdHasPendingFollowUp(&DeviceContext->ThreeFingerDragState)) ? TRUE : FALSE;
	WdfSpinLockRelease(DeviceContext->ThreeFingerDragLock);

	if (hasPending) {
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
	BOOLEAN active;

	device = WdfTimerGetParentObject(Timer);
	deviceContext = PtpFilterGetContext(device);
	if ((InterlockedCompareExchange(&deviceContext->PowerEpoch, 0, 0) & 1) == 0) {
		return;
	}
	nowMs = KeQueryInterruptTime() / 10000ULL;

	WdfSpinLockAcquire(deviceContext->ThreeFingerDragLock);
	active = !deviceContext->ThreeFingerDragTimerStopping &&
		(InterlockedCompareExchange(&deviceContext->PowerEpoch, 0, 0) & 1) != 0;
	if (active) {
		TfdOnTimeout(&deviceContext->ThreeFingerDragState, nowMs, &action, &scanTime);
		if (action.TimerAction == TFD_TIMER_START && deviceContext->ThreeFingerDragTimer != NULL) {
			WdfTimerStart(deviceContext->ThreeFingerDragTimer, WDF_REL_TIMEOUT_IN_MS(action.TimerDelayMs));
		}
	}
	WdfSpinLockRelease(deviceContext->ThreeFingerDragLock);

	if (!active || (InterlockedCompareExchange(&deviceContext->PowerEpoch, 0, 0) & 1) == 0) {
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
	if (deviceContext->ThreeFingerDragLock == NULL) {
		return;
	}

	WdfSpinLockAcquire(deviceContext->ThreeFingerDragLock);
	if (deviceContext->ThreeFingerDragTimer != NULL &&
		!deviceContext->ThreeFingerDragTimerStopping) {
		WdfTimerStop(deviceContext->ThreeFingerDragTimer, FALSE);
	}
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
	_In_ LONG PowerEpoch,
	_In_ LONG TransportFailureGeneration
)
{
	NTSTATUS status;

	WDFREQUEST ptpRequest;
	WDFMEMORY  ptpRequestMemory;
	PTP_REPORT ptpOutputReport;
	PDRIVER_CONTEXT driverContext;
	WDFDRIVER driver;

	const TRACKPAD_REPORT_TYPE5* mt_report;
	UINT32 timestamp;
	BOOLEAN isSurfaceReportOn;
	LONG surfaceReportGeneration;
	LONG buttonReportGeneration;
	AMT_MT2_AXIS_BOUNDS bounds;
	AMT_MT2_DECODER_SETTINGS settings;
	AMT_MT2_RELEASED_SLOTS releasedSlots;
	PTP_SETTINGS_SNAPSHOT settingsSnapshot;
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

	InterlockedExchange(&DeviceContext->ConsecutiveEmptyReads, 0);

	// Deliver any pending synthetic button-up before processing new contacts.
	// If a release is still pending (queue empty) or currently being completed
	// by another thread, do not allow this new report to overtake it.
	if (!PtpFilterTryDeliverPendingRelease(DeviceContext)) {
		PtpFilterInputReplenishTransportRequests(DeviceContext->Device);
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
	ptpOutputReport.IsButtonClicked = (UCHAR)mt_report->Button;
	ptpOutputReport.ScanTime = (USHORT) timestamp * 10;

	releasedSlots.Count = 0;

	// Lock order: InputStateLock -> SettingsLock (leaf).
	// Read the settings snapshot under InputStateLock so concurrent completions
	// consume a monotonic generation and cannot roll InputSettingsGeneration
	// backwards or clear newer decoder state.
	WdfSpinLockAcquire(DeviceContext->InputStateLock);

	PtpFilterReadSettingsSnapshot(driverContext, &settingsSnapshot);

	// Sample ButtonReportGeneration before IsButtonReportOn so a concurrent
	// button-off (which clears IsButtonReportOn before incrementing
	// ButtonReportGeneration) cannot be paired with a pre-off TRUE flag.
	buttonReportGeneration = InterlockedCompareExchange(&DeviceContext->ButtonReportGeneration, 0, 0);
	if (InterlockedCompareExchange(&DeviceContext->IsButtonReportOn, 0, 0) == FALSE ||
		settingsSnapshot.ButtonDisabled) {
		ptpOutputReport.IsButtonClicked = 0;
	}

	if (DeviceContext->InputSettingsGeneration != settingsSnapshot.SettingsGeneration)
	{
		DeviceContext->PrevPtpReportAux1.Id = (UINT32)-1;
		DeviceContext->PrevPtpReportAux1.TipSwitch = 0;
		DeviceContext->PrevPtpReportAux2.Id = (UINT32)-1;
		DeviceContext->PrevPtpReportAux2.TipSwitch = 0;
		DeviceContext->PrevIsButtonClicked = 0;
		DeviceContext->InputSettingsGeneration = settingsSnapshot.SettingsGeneration;
	}

	// Report required content
	// Touch: sample SurfaceReportGeneration before IsSurfaceReportOn so a
	// concurrent surface-off (which clears IsSurfaceReportOn before
	// incrementing SurfaceReportGeneration) cannot be paired with a pre-off
	// TRUE flag.
	surfaceReportGeneration = InterlockedCompareExchange(&DeviceContext->SurfaceReportGeneration, 0, 0);
	isSurfaceReportOn = (InterlockedCompareExchange(&DeviceContext->IsSurfaceReportOn, 0, 0) != FALSE);
	if (isSurfaceReportOn) {
		SIZE_T raw_n;

		raw_n = (BufferLength - sizeof(TRACKPAD_REPORT_TYPE5)) / sizeof(TRACKPAD_FINGER_TYPE5);

		bounds.XMin = DeviceContext->X.min;
		bounds.XMax = DeviceContext->X.max;
		bounds.YMin = DeviceContext->Y.min;
		bounds.YMax = DeviceContext->Y.max;

		settings.StopPressure = settingsSnapshot.StopPressure;
		settings.StopSize = settingsSnapshot.StopSize;
		settings.IgnoreButtonFinger = settingsSnapshot.IgnoreButtonFinger;
		settings.IgnoreNearFingers = settingsSnapshot.IgnoreNearFingers;
		settings.PalmRejection = settingsSnapshot.PalmRejection;
		settings.InvertMovement = settingsSnapshot.InvertMovement;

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
	}

	// Track physical button state for IgnoreButtonFinger before three-finger drag synthesis.
	DeviceContext->PrevIsButtonClicked = ptpOutputReport.IsButtonClicked;
	WdfSpinLockRelease(DeviceContext->InputStateLock);

	if (isSurfaceReportOn) {
		for (k = 0; k < releasedSlots.Count; k++) {
			UINT32 releasedId = releasedSlots.ReleasedIds[k];
			TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_INPUT, "%!FUNC! Slot %lu absent from frame, releasing pointer-lock entry (Id 0x%08lx)", (ULONG)(releasedId & 0xF), (ULONG)releasedId);
		}
	}

	// Run shared three-finger drag state machine (dispatch-safe, no allocations)
	// and verify power epoch / transport failure generation under ThreeFingerDragLock
	// for all MT2 reports (including button-only reports when Surface=0).
	{
		TFD_CONFIG tfdConfig;
		TFD_INPUT_FRAME tfdInput;
		TFD_ACTION tfdAction;
		BOOLEAN deferFrame = FALSE;
		BOOLEAN staleFrame = FALSE;
		BOOLEAN deliverPendingNow = FALSE;
		BOOLEAN deliverFollowUpNow = FALSE;
		BOOLEAN surfaceSuppressed = FALSE;
		BOOLEAN buttonSuppressed = FALSE;
		TFD_U16 pendingScanTime = 0;
		TFD_SYNTH_REPORT pendingFollowUpReport;

		RtlZeroMemory(&tfdConfig, sizeof(tfdConfig));
		RtlZeroMemory(&tfdInput, sizeof(tfdInput));
		RtlZeroMemory(&tfdAction, sizeof(tfdAction));
		RtlZeroMemory(&pendingFollowUpReport, sizeof(pendingFollowUpReport));
		tfdAction.ReportAction = TFD_ACTION_PASSTHROUGH;
		tfdAction.TimerAction = TFD_TIMER_NONE;

		if (isSurfaceReportOn) {
			UCHAR c;

			tfdConfig.Enabled = settingsSnapshot.ThreeFingerDrag ? TFD_TRUE : TFD_FALSE;
			tfdConfig.ReleaseDelayMs = settingsSnapshot.ThreeFingerDragReleaseDelayMs;
			tfdConfig.MaxX = (TFD_U16)(DeviceContext->X.max - DeviceContext->X.min);
			tfdConfig.MaxY = (TFD_U16)(DeviceContext->Y.max - DeviceContext->Y.min);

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
		}

		WdfSpinLockAcquire(DeviceContext->ThreeFingerDragLock);
		if (InterlockedCompareExchange(&DeviceContext->PowerEpoch, 0, 0) != PowerEpoch ||
			InterlockedCompareExchange(&DeviceContext->TransportFailureGeneration, 0, 0) != TransportFailureGeneration) {
			staleFrame = TRUE;
		} else if (TfdIsReleaseInProgress(&DeviceContext->ThreeFingerDragState) ||
			TfdHasInFlightSyntheticDown(&DeviceContext->ThreeFingerDragState)) {
			deferFrame = TRUE;
		} else if (TfdHasPendingRelease(&DeviceContext->ThreeFingerDragState)) {
			TfdBeginPendingReleaseDelivery(&DeviceContext->ThreeFingerDragState, &pendingScanTime);
			deliverPendingNow = TRUE;
		} else if (TfdHasPendingFollowUp(&DeviceContext->ThreeFingerDragState)) {
			TfdBeginPendingFollowUpDelivery(&DeviceContext->ThreeFingerDragState, &pendingFollowUpReport, &pendingScanTime);
			deliverFollowUpNow = TRUE;
		} else {
			if (InterlockedCompareExchange(&DeviceContext->IsButtonReportOn, 0, 0) == FALSE ||
				InterlockedCompareExchange(&DeviceContext->ButtonReportGeneration, 0, 0) != buttonReportGeneration) {
				buttonSuppressed = TRUE;
				tfdInput.PhysicalButton = 0;
			}

			if (isSurfaceReportOn) {
				if (InterlockedCompareExchange(&DeviceContext->IsSurfaceReportOn, 0, 0) == FALSE ||
					InterlockedCompareExchange(&DeviceContext->SurfaceReportGeneration, 0, 0) != surfaceReportGeneration) {
					surfaceSuppressed = TRUE;
				} else {
					TfdProcessFrame(&DeviceContext->ThreeFingerDragState, &tfdConfig, &tfdInput, &tfdAction);
					if (TfdActionIsSyntheticDown(&tfdAction) ||
						TfdHasPendingFollowUp(&DeviceContext->ThreeFingerDragState)) {
						TfdBeginSyntheticDown(&DeviceContext->ThreeFingerDragState);
						syntheticDownInFlight = TRUE;
					}
					if (DeviceContext->ThreeFingerDragTimer != NULL &&
						!DeviceContext->ThreeFingerDragTimerStopping) {
						if (tfdAction.TimerAction == TFD_TIMER_STOP) {
							WdfTimerStop(DeviceContext->ThreeFingerDragTimer, FALSE);
						} else if (tfdAction.TimerAction == TFD_TIMER_START &&
							(InterlockedCompareExchange(&DeviceContext->PowerEpoch, 0, 0) & 1) != 0) {
							WdfTimerStart(DeviceContext->ThreeFingerDragTimer, WDF_REL_TIMEOUT_IN_MS(tfdAction.TimerDelayMs));
						}
					}
				}
			}
		}
		WdfSpinLockRelease(DeviceContext->ThreeFingerDragLock);

		if (staleFrame) {
			status = WdfRequestRequeue(ptpRequest);
			if (!NT_SUCCESS(status)) {
				WdfRequestComplete(ptpRequest, status);
			}
			WdfSpinLockAcquire(DeviceContext->RecoveryLock);
			if ((DeviceContext->PowerEpoch & 1) != 0 &&
				DeviceContext->DeviceConfigured != FALSE &&
				DeviceContext->HidTransportRecoveryWorkItem != NULL) {
				WdfWorkItemEnqueue(DeviceContext->HidTransportRecoveryWorkItem);
			}
			WdfSpinLockRelease(DeviceContext->RecoveryLock);
			return;
		} else if (deferFrame) {
			status = WdfRequestRequeue(ptpRequest);
			if (!NT_SUCCESS(status)) {
				WdfRequestComplete(ptpRequest, status);
			}
			PtpFilterInputReplenishTransportRequests(DeviceContext->Device);
			return;
		} else if (deliverPendingNow) {
			BOOLEAN delivered = PtpFilterCompleteButtonUpRequest(ptpRequest, pendingScanTime);
			WdfSpinLockAcquire(DeviceContext->ThreeFingerDragLock);
			TfdFinishPendingReleaseDelivery(
				&DeviceContext->ThreeFingerDragState,
				delivered ? TFD_TRUE : TFD_FALSE,
				pendingScanTime
			);
			WdfSpinLockRelease(DeviceContext->ThreeFingerDragLock);
			if (!delivered) {
				PtpFilterTryDeliverPendingRelease(DeviceContext);
			}
			return;
		} else if (deliverFollowUpNow) {
			BOOLEAN delivered = PtpFilterCompleteSynthReportRequest(ptpRequest, &pendingFollowUpReport, pendingScanTime);
			WdfSpinLockAcquire(DeviceContext->ThreeFingerDragLock);
			TfdFinishPendingFollowUpDelivery(
				&DeviceContext->ThreeFingerDragState,
				delivered ? TFD_TRUE : TFD_FALSE,
				&pendingFollowUpReport,
				pendingScanTime
			);
			WdfSpinLockRelease(DeviceContext->ThreeFingerDragLock);
			if (!delivered) {
				PtpFilterTryDeliverPendingRelease(DeviceContext);
			}
			return;
		} else if (surfaceSuppressed) {
			// Surface reporting was turned off (and three-finger drag reset)
			// after this frame sampled IsSurfaceReportOn. Suppress decoded
			// contacts so this pre-switch frame neither emits stale contacts
			// nor re-arms three-finger drag.
			RtlZeroMemory(ptpOutputReport.Contacts, sizeof(ptpOutputReport.Contacts));
			ptpOutputReport.ContactCount = 0;
			if (buttonSuppressed) {
				ptpOutputReport.IsButtonClicked = 0;
			}
		} else if (tfdAction.ReportAction == TFD_ACTION_OVERRIDE_REPORT) {
			UCHAR c;
			UCHAR count = tfdAction.Report.ContactCount;
			if (count > PTP_MAX_CONTACT_POINTS) {
				count = PTP_MAX_CONTACT_POINTS;
			}
			RtlZeroMemory(ptpOutputReport.Contacts, sizeof(ptpOutputReport.Contacts));
			ptpOutputReport.ContactCount = count;
			ptpOutputReport.IsButtonClicked = tfdAction.Report.IsButtonClicked;
			ptpOutputReport.MechanicalForce = tfdAction.Report.MechanicalForce;
			for (c = 0; c < count; c++) {
				ptpOutputReport.Contacts[c].ContactID = tfdAction.Report.Contacts[c].ContactId;
				ptpOutputReport.Contacts[c].TipSwitch = tfdAction.Report.Contacts[c].TipSwitch;
				ptpOutputReport.Contacts[c].Confidence = tfdAction.Report.Contacts[c].Confidence;
				ptpOutputReport.Contacts[c].X = tfdAction.Report.Contacts[c].X;
				ptpOutputReport.Contacts[c].Y = tfdAction.Report.Contacts[c].Y;
				ptpOutputReport.Contacts[c].Width = tfdAction.Report.Contacts[c].Width;
				ptpOutputReport.Contacts[c].Height = tfdAction.Report.Contacts[c].Height;
				ptpOutputReport.Contacts[c].Pressure = tfdAction.Report.Contacts[c].Pressure;
			}
		} else if (buttonSuppressed) {
			// Physical button reporting was turned off after this frame sampled
			// IsButtonReportOn (including frames started in button-only mode).
			ptpOutputReport.IsButtonClicked = 0;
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
			InterlockedExchange(&DeviceContext->ConsecutiveEmptyReads, 0);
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

	// This read is no longer in flight. Decrement first so a replenish triggered from
	// this routine (recovery work item) sees the right count.
	InterlockedDecrement(&deviceContext->OutstandingTransportReads);

	// Update active-epoch read depth and check whether this completion is stale.
	// If a prior-epoch or pre-outage read drains while the device is active and configured,
	// enqueue the recovery work item to replenish asynchronously without recursing inline.
	WdfSpinLockAcquire(deviceContext->RecoveryLock);
	currentEpoch = InterlockedCompareExchange(&deviceContext->PowerEpoch, 0, 0);
	currentGeneration = InterlockedCompareExchange(&deviceContext->TransportFailureGeneration, 0, 0);
	isStale = ((currentEpoch & 1) == 0 ||
		currentEpoch != requestEpoch ||
		currentGeneration != requestGeneration);
	if (!isStale) {
		if (deviceContext->ActiveEpochTransportReads > 0) {
			deviceContext->ActiveEpochTransportReads--;
		}
	}
	else if ((currentEpoch & 1) != 0 &&
		InterlockedCompareExchange(&deviceContext->DeviceConfigured, 0, 0) != FALSE &&
		deviceContext->HidTransportRecoveryWorkItem != NULL) {
		WdfWorkItemEnqueue(deviceContext->HidTransportRecoveryWorkItem);
	}
	WdfSpinLockRelease(deviceContext->RecoveryLock);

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
