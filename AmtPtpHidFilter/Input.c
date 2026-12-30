// Input.c: Input handler routines

#include <Driver.h>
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
	WDFREQUEST hidReadRequest;
	WDFMEMORY hidReadOutputMemory;
	PWORKER_REQUEST_CONTEXT requestContext;
	BOOLEAN requestStatus = FALSE;

	deviceContext = PtpFilterGetContext(Device);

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

	// Assign context information
	// And format HID read request.
	requestContext = WorkerRequestGetContext(hidReadRequest);
	requestContext->DeviceContext = deviceContext;
	requestContext->RequestMemory = hidReadOutputMemory;
	status = WdfIoTargetFormatRequestForInternalIoctl(deviceContext->HidIoTarget, hidReadRequest,
		IOCTL_HID_READ_REPORT, NULL, 0, hidReadOutputMemory, 0);
	if (!NT_SUCCESS(status)) {
		// tbh if you fail here, something seriously went wrong...request a restart.
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfIoTargetFormatRequestForInternalIoctl fails, status = %!STATUS!", status);

		if (hidReadOutputMemory != NULL) {
			WdfObjectDelete(hidReadOutputMemory);
		}

		if (hidReadRequest != NULL) {
			WdfObjectDelete(hidReadRequest);
		}

		WdfDeviceSetFailed(deviceContext->Device, WdfDeviceFailedAttemptRestart);
		return FALSE;
	}

	// Set callback
	WdfRequestSetCompletionRoutine(hidReadRequest, PtpFilterInputRequestCompletionCallback, requestContext);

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

		if (hidReadOutputMemory != NULL) {
			WdfObjectDelete(hidReadOutputMemory);
		}

		if (hidReadRequest != NULL) {
			WdfObjectDelete(hidReadRequest);
		}

		return FALSE;
	}

	return TRUE;
}

// Axis-aligned bounding box (PTP Width/Height, in X/Y logical units) of the Apple touch
// ellipse. TouchMajor/TouchMinor are the ellipse axes; << 2 maps them to X/Y units as Linux
// hid-magicmouse does. Orientation is 3-bit: 4 = major axis along Y, one step = 22.5 deg
// (measured on an MT2). The box is symmetric in the rotation sign, so only |k| matters.
static ULONG
AmtPtpIsqrt(
	_In_ ULONG v
)
{
	ULONG r = 0, bit = 1UL << 30;
	while (bit > v) bit >>= 2;
	while (bit) {
		if (v >= r + bit) { v -= r + bit; r = (r >> 1) + bit; }
		else r >>= 1;
		bit >>= 2;
	}
	return r;
}

static VOID
AmtPtpMt2ContactBox(
	_In_ UCHAR TouchMajor,
	_In_ UCHAR TouchMinor,
	_In_ UCHAR Orientation,
	_Out_ USHORT* Width,
	_Out_ USHORT* Height
)
{
	// cos and sin of k * 22.5 degrees, scaled by 1024, for k = 0..4
	static const USHORT cosK[5] = { 1024, 946, 724, 392, 0 };
	static const USHORT sinK[5] = { 0, 392, 724, 946, 1024 };
	INT k = (INT)(Orientation & 7) - 4;
	ULONG a = (ULONG)(TouchMajor ? TouchMajor : 1) << 2;
	ULONG b = (ULONG)(TouchMinor ? TouchMinor : 1) << 2;
	ULONG ac, as, bc, bs, w, h;
	if (k < 0) k = -k;
	ac = (a * cosK[k] + 512) >> 10; as = (a * sinK[k] + 512) >> 10;
	bc = (b * cosK[k] + 512) >> 10; bs = (b * sinK[k] + 512) >> 10;
	w = AmtPtpIsqrt(as * as + bc * bc);  // X extent: major axis tilted away from Y
	h = AmtPtpIsqrt(ac * ac + bs * bs);  // Y extent
	*Width = (USHORT)(w ? w : 1);        // never zero while touching (spec)
	*Height = (USHORT)(h ? h : 1);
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
	const TRACKPAD_FINGER_TYPE5* f;
	SIZE_T raw_n;
	INT x, y = 0;
	UINT32 timestamp;
	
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

	// Release pointer-lock and origin-zone state for slots that are not in this frame. A
	// locked slot (Id with the MSB set) is normally released by a later frame that still
	// carries the slot with TipSwitch clear. If the contact simply disappears (Bluetooth
	// packet loss, or the pad dropping the slot) the entry would stay stuck forever and
	// the next finger reusing that slot id would inherit stale X/Y or origin state.
	// A frame with no contacts therefore releases all 5 entries.
	C_ASSERT(RTL_NUMBER_OF(DeviceContext->PrevPtpReportAux) == PTP_MAX_CONTACT_POINTS);
	{
		USHORT presentSlots = 0;
		size_t k;

		for (k = 0; k < raw_n; k++) {
			presentSlots |= (USHORT)(1u << mt_report->Fingers[k].Id);
		}

		for (k = 0; k < PTP_MAX_CONTACT_POINTS; k++) {
			PPTP_REPORT_AUX aux = &DeviceContext->PrevPtpReportAux[k];

			if (aux->Id != (UINT32)-1 && (presentSlots & (USHORT)(1u << (aux->Id & 0xF))) == 0) {
				TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_INPUT, "%!FUNC! Slot %lu absent from frame, releasing pointer-lock entry (Id 0x%08lx)", (ULONG)(aux->Id & 0xF), (ULONG)aux->Id);
				aux->Id = (UINT32)-1;
				aux->TipSwitch = 0;
				aux->StartedInBottomZone = 0;
				aux->LockArmed = 0;
			}
		}
	}

	// Calibrated upper bound for Magic Trackpad 2 raw TouchMajor / TouchMinor (0..255).
	// On MT2 (PIDs 0x0265 and 0x0324), raw units << 2 map 1020 logical units to 21.4 mm
	// (~0.084 mm per raw unit). 220 raw units (~18.5 mm) stays safely above normal index
	// and flat thumb contacts while rejecting oversized palm contacts.
#define MT2_PALM_TOUCH_AXIS_MAX 220
#define UINT32_SET_MSB(v) ((UINT32)(v) | ((UINT32)1 << 31))

	INT yRange = DeviceContext->Y.max - DeviceContext->Y.min;
	ULONG bottomDeadZonePercent = driverContext->BottomDeadZonePercent > 40 ? 40 : driverContext->BottomDeadZonePercent;
	INT bottomThreshold = (yRange > 0 && bottomDeadZonePercent > 0)
		? (yRange * (100 - (INT)bottomDeadZonePercent)) / 100
		: yRange + 1;

	if (raw_n >= PTP_MAX_CONTACT_POINTS) raw_n = PTP_MAX_CONTACT_POINTS;
	ptpOutputReport.ContactCount = (UCHAR) raw_n;
	for (size_t i = 0; i < raw_n; i++) {
		f = &mt_report->Fingers[i];

		// Sign extend
		x = (SHORT)(f->AbsoluteX << 3) >> 3;
		y = -(SHORT)(f->AbsoluteY << 3) >> 3;
		x = (x - DeviceContext->X.min) > 0 ? (x - DeviceContext->X.min) : 0;
		y = (y - DeviceContext->Y.min) > 0 ? (y - DeviceContext->Y.min) : 0;

		// Optional movement inversion: when the trackpad is used upside-down (USB-C port
		// facing the opposite way), mirror X and Y so the reported movement follows the finger.
		if (driverContext->InvertMovement) {
			x = (DeviceContext->X.max - DeviceContext->X.min) - x;
			y = (DeviceContext->Y.max - DeviceContext->Y.min) - y;
			if (x < 0) x = 0;
			if (y < 0) y = 0;
		}

		ptpOutputReport.Contacts[i].ContactID = f->Id;

		// 0x1 = Transition between states
		// 0x2 = Floating finger
		// 0x4 = Contact/Valid
		// I've gotten 0x6 if I press on the trackpad and then keep my finger close
		// Note: These values come from my MBP9,2. These also are valid on my MT2
		UCHAR tipSwitch = driverContext->IgnoreNearFingers == FALSE ? ((f->State & 0x4) != 0 ? 1 : 0) : ((f->State >= 3 && f->State <= 5) ? 1 : 0);
		ptpOutputReport.Contacts[i].TipSwitch = tipSwitch;

		// Find existing slot for f->Id or allocate a free slot among the 5 tracked slots.
		PPTP_REPORT_AUX slot = NULL;
		PPTP_REPORT_AUX freeSlot = NULL;
		PPTP_REPORT_AUX inactiveSlot = NULL;
		for (size_t j = 0; j < PTP_MAX_CONTACT_POINTS; j++) {
			PPTP_REPORT_AUX candidate = &DeviceContext->PrevPtpReportAux[j];
			if (candidate->Id == f->Id || candidate->Id == UINT32_SET_MSB(f->Id)) {
				slot = candidate;
				break;
			}
			if (freeSlot == NULL && candidate->Id == (UINT32)-1) {
				freeSlot = candidate;
			}
			if (inactiveSlot == NULL && !candidate->TipSwitch) {
				inactiveSlot = candidate;
			}
		}

		BOOLEAN isLocked = (slot != NULL && slot->Id == UINT32_SET_MSB(f->Id)) ? TRUE : FALSE;
		BOOLEAN wasActive = (slot != NULL && slot->TipSwitch != 0) ? TRUE : FALSE;
		if (slot == NULL) {
			slot = freeSlot != NULL ? freeSlot : (inactiveSlot != NULL ? inactiveSlot : &DeviceContext->PrevPtpReportAux[i]);
		}

		// Evaluate bottom-zone membership after InvertMovement coordinate mirroring.
		// Contacts that originate in the bottom dead zone stay low confidence until lift;
		// contacts that start above the zone remain high confidence if they slide into it.
		BOOLEAN inBottomZone = (bottomDeadZonePercent > 0 && yRange > 0 && y >= bottomThreshold) ? TRUE : FALSE;
		BOOLEAN startedInBottomZone;
		if (tipSwitch) {
			startedInBottomZone = wasActive ? (slot->StartedInBottomZone != 0) : inBottomZone;
		} else {
			startedInBottomZone = wasActive ? (slot->StartedInBottomZone != 0) : FALSE;
		}

		// Size-based and firmware-based palm rejection:
		// 1 = thumb, 2 = index, 6 = palm on MT2.
		BOOLEAN validPalm = TRUE;
		if (driverContext->PalmRejection != FALSE) {
			BOOLEAN validSize = (f->TouchMajor < MT2_PALM_TOUCH_AXIS_MAX) &&
								(f->TouchMinor < MT2_PALM_TOUCH_AXIS_MAX);
			BOOLEAN validFinger = (f->Finger != 6);
			validPalm = validSize && validFinger;
		}
		ptpOutputReport.Contacts[i].Confidence = (validPalm && !startedInBottomZone) ? 1 : 0;

		PPTP_REPORT_AUX prev_contact = NULL;
		if (
			!isLocked &&
			(driverContext->IgnoreButtonFinger == FALSE ? TRUE : (!DeviceContext->PrevIsButtonClicked || !ptpOutputReport.IsButtonClicked)) &&
			(driverContext->StopPressure == 0xffffffff ? TRUE : f->Pressure > driverContext->StopPressure) &&
			(driverContext->StopSize == 0xffffffff ? TRUE : f->Size > driverContext->StopSize)
		)
		{
			if (tipSwitch) {
				slot->X = (USHORT)x;
				slot->Y = (USHORT)y;
				slot->Id = f->Id;
				slot->TipSwitch = tipSwitch;
				slot->StartedInBottomZone = startedInBottomZone ? 1 : 0;
				slot->LockArmed = 1;
			} else {
				slot->Id = (UINT32)-1;
				slot->TipSwitch = 0;
				slot->StartedInBottomZone = 0;
				slot->LockArmed = 0;
			}
		}
		else // lock the pointer:
		{
			if ((slot->Id == f->Id && slot->LockArmed) || isLocked)
			{
				slot->TipSwitch = tipSwitch;

				if (tipSwitch)
				{
					prev_contact = slot;
					slot->Id = UINT32_SET_MSB(f->Id);
					slot->StartedInBottomZone = startedInBottomZone ? 1 : 0;
				}
				else
				{
					slot->Id = (UINT32)-1;
					slot->StartedInBottomZone = 0;
					slot->LockArmed = 0;
				}
			}
			else if (tipSwitch)
			{
				// Contact arrived while pointer-lock condition is already active (e.g.
				// dragging with an index finger while the button is held). Track its
				// origin-zone state without arming pointer-lock on it.
				slot->X = (USHORT)x;
				slot->Y = (USHORT)y;
				slot->Id = f->Id;
				slot->TipSwitch = tipSwitch;
				slot->StartedInBottomZone = startedInBottomZone ? 1 : 0;
				slot->LockArmed = 0;
			}
			else if (slot->Id == f->Id)
			{
				slot->Id = (UINT32)-1;
				slot->TipSwitch = 0;
				slot->StartedInBottomZone = 0;
				slot->LockArmed = 0;
			}
		}
		ptpOutputReport.Contacts[i].X = prev_contact ? prev_contact->X : (USHORT)x;
		ptpOutputReport.Contacts[i].Y = prev_contact ? prev_contact->Y : (USHORT)y;

		// Optional PTP usages: contact box in X/Y units (zero only on an "up" report, per spec),
		// per-contact pressure, and the Mechanical Force total; then the vendor extras.
		if (ptpOutputReport.Contacts[i].TipSwitch) {
			USHORT width, height; // locals: the report is packed, field addresses may be unaligned
			AmtPtpMt2ContactBox(f->TouchMajor, f->TouchMinor, (UCHAR)f->Orientation, &width, &height);
			ptpOutputReport.Contacts[i].Width = width;
			ptpOutputReport.Contacts[i].Height = height;
		}
		ptpOutputReport.Contacts[i].Pressure = f->Pressure;
		ptpOutputReport.MechanicalForce += f->Pressure;
		ptpOutputReport.Contacts[i].Size = f->Size;
		ptpOutputReport.Contacts[i].TouchMajor = f->TouchMajor;
		ptpOutputReport.Contacts[i].TouchMinor = f->TouchMinor;
		ptpOutputReport.Contacts[i].Orientation = (UCHAR)f->Orientation;
		ptpOutputReport.Contacts[i].Finger = (UCHAR)f->Finger;
		ptpOutputReport.Contacts[i].State = (UCHAR)f->State;
	}
#undef UINT32_SET_MSB
#undef MT2_PALM_TOUCH_AXIS_MAX
	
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

	size_t responseLength;
	PUCHAR responseBuffer;

	UNREFERENCED_PARAMETER(Target);
	
	requestContext = (PWORKER_REQUEST_CONTEXT)Context;
	deviceContext = requestContext->DeviceContext;
	WDFMEMORY finishedMemory = requestContext->RequestMemory;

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
	WdfObjectDelete(Request);
	if (finishedMemory != NULL) {
		WdfObjectDelete(finishedMemory);
	}

	// We don't issue new request here (unless it's a spurious request - which is handled earlier) to
	// keep the request pipe go through one-way.
}
