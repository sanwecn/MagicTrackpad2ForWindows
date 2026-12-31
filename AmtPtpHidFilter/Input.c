// Input.c: Input handler routines

#include <Driver.h>
#include <Mt2Decoder.h>
#include "Input.tmh"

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

	deviceContext = PtpFilterGetContext(Device);

	// Only issue reads while DeviceConfigured is set: from device start, and again after
	// the recovery timer has reconfigured the device following a transport failure.
	if (deviceContext->DeviceConfigured != TRUE) {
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
	outstandingReads = deviceContext->OutstandingTransportReads;
	deficit = (LONG) queuedRequests - outstandingReads;

	if (deficit > 1) {
		TraceEvents(TRACE_LEVEL_WARNING, TRACE_INPUT, "%!FUNC! Transport reads fell behind: queued = %lu, outstanding = %ld, issuing %ld",
			queuedRequests, outstandingReads, deficit);
	}

	while (deficit > 0) {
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

	deviceContext = PtpFilterGetContext(Device);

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
			deviceContext->DeviceConfigured = FALSE;
			WdfTimerStart(deviceContext->HidTransportRecoveryTimer, WDF_REL_TIMEOUT_IN_SEC(3));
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
		// Not sent, so the completion routine will not run for this request.
		InterlockedDecrement(&deviceContext->OutstandingTransportReads);

		// Retry after 3 seconds, in case this is a transportation issue.
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfRequestSend failed, status = %!STATUS!", WdfRequestGetStatus(hidReadRequest));
		deviceContext->DeviceConfigured = FALSE;
		WdfTimerStart(deviceContext->HidTransportRecoveryTimer, WDF_REL_TIMEOUT_IN_SEC(3));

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

static
VOID
PtpFilterInputParseMT2Report(
	_In_ PUCHAR Buffer,
	_In_ SIZE_T BufferLength,
	_In_ PDEVICE_CONTEXT DeviceContext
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
		WdfTimerStart(DeviceContext->HidTransportRecoveryTimer, WDF_REL_TIMEOUT_IN_SEC(3));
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
	
	DeviceContext->PrevIsButtonClicked = ptpOutputReport.IsButtonClicked;

	status = WdfRequestRetrieveOutputMemory(ptpRequest, &ptpRequestMemory);
	if (!NT_SUCCESS(status))
	{
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_INPUT, "%!FUNC! WdfRequestRetrieveOutputBuffer failed with %!STATUS!", status);
		WdfRequestComplete(ptpRequest, status);
		return;
	}

	status = WdfMemoryCopyFromBuffer(ptpRequestMemory, 0, (PVOID)&ptpOutputReport, sizeof(PTP_REPORT));
	if (!NT_SUCCESS(status))
	{
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_INPUT, "%!FUNC! WdfMemoryCopyFromBuffer failed with %!STATUS!", status);
		WdfRequestComplete(ptpRequest, status);
		WdfDeviceSetFailed(DeviceContext->Device, WdfDeviceFailedAttemptRestart);
		return;
	}

	WdfRequestSetInformation(ptpRequest, sizeof(PTP_REPORT));
	WdfRequestComplete(ptpRequest, status);
}

static
VOID
PtpFilterInputParseReport(
	_In_ PUCHAR Buffer,
	_In_ SIZE_T BufferLength,
	_In_ PDEVICE_CONTEXT DeviceContext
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
			PtpFilterInputParseReport(Buffer, BufferLength, DeviceContext);
		}
		else
		{
			TraceEvents(TRACE_LEVEL_WARNING, TRACE_INPUT,
				"%!FUNC! Mouse Packet - Setting Wellspring mode");
			WdfTimerStart(DeviceContext->HidTransportRecoveryTimer, WDF_REL_TIMEOUT_IN_SEC(3));
		}
		break;

	case 0x31: // MT2 report
		PtpFilterInputParseMT2Report(Buffer, BufferLength, DeviceContext);
		break;

	case 0xF7: // Two packets in one (0xF7, pkt 1 len, <pkt 1>, <pkt 2>)
	case 0xFC: // Part one of large packet
	case 0xFE: // Part two of large packet
	case 0x90: // Battery status
	default:
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_INPUT,
			"%!FUNC! Unhandled packet (Report ID: 0x%x)", reportId);
		WdfWorkItemEnqueue(DeviceContext->HidTransportRecoveryWorkItem);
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

	UNREFERENCED_PARAMETER(Target);
	
	requestContext = (PWORKER_REQUEST_CONTEXT)Context;
	deviceContext = requestContext->DeviceContext;
	WDFMEMORY finishedMemory = requestContext->RequestMemory;
	poolSlot = requestContext->PoolSlot;

	// This read is no longer in flight. Decrement first so a replenish triggered from
	// this routine (recovery work item) sees the right count.
	InterlockedDecrement(&deviceContext->OutstandingTransportReads);

	responseLength = WdfRequestGetInformation(Request);
    if (!NT_SUCCESS(Params->IoStatus.Status) || responseLength > REPORT_BUFFER_SIZE) {
        TraceEvents(TRACE_LEVEL_WARNING, TRACE_INPUT, "Transport read: %!STATUS!, length=%Iu", Params->IoStatus.Status, responseLength);
        responseLength = 0;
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
		WdfWorkItemEnqueue(requestContext->DeviceContext->HidTransportRecoveryWorkItem);
		goto cleanup;
	}

	PtpFilterInputParseReport(responseBuffer, responseLength, deviceContext);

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
