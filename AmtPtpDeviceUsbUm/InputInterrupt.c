// InputInterrupt.c: Handles device input event

#include <driver.h>
#include "InputInterrupt.tmh"

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpConfigContReaderForInterruptEndPoint(
	_In_ PDEVICE_CONTEXT DeviceContext
)
{

	WDF_USB_CONTINUOUS_READER_CONFIG contReaderConfig;
	NTSTATUS status;
	size_t transferLength = 0;

	TraceEvents(
		TRACE_LEVEL_INFORMATION,
		TRACE_DRIVER,
		"%!FUNC! Entry"
	);

	switch (DeviceContext->DeviceInfo->tp_type)
	{
		case TYPE1:
			transferLength = HEADER_TYPE1 + FSIZE_TYPE1 * MAX_FINGERS;
			break;
		case TYPE2:
			transferLength = HEADER_TYPE2 + FSIZE_TYPE2 * MAX_FINGERS;
			break;
		case TYPE3:
			transferLength = HEADER_TYPE3 + FSIZE_TYPE3 * MAX_FINGERS;
			break;
		case TYPE4:
			transferLength = HEADER_TYPE4 + FSIZE_TYPE4 * MAX_FINGERS;
			break;
		case TYPE5:
			transferLength = HEADER_TYPE5 + FSIZE_TYPE5 * MAX_FINGERS;
			break;
	}

	if (transferLength <= 0) {
		status = STATUS_UNKNOWN_REVISION;
		return status;
	}

	WDF_USB_CONTINUOUS_READER_CONFIG_INIT(
		&contReaderConfig,
		AmtPtpEvtUsbInterruptPipeReadComplete,
		DeviceContext,		// Context
		transferLength		// Calculate transferred length by device information
	);

	contReaderConfig.EvtUsbTargetPipeReadersFailed = AmtPtpEvtUsbInterruptReadersFailed;

	// Remember to turn it on in D0 entry
	status = WdfUsbTargetPipeConfigContinuousReader(
		DeviceContext->InterruptPipe,
		&contReaderConfig
	);

	if (!NT_SUCCESS(status)) {
		TraceEvents(
			TRACE_LEVEL_ERROR,
			TRACE_DRIVER,
			"%!FUNC! AmtPtpConfigContReaderForInterruptEndPoint failed with Status code %!STATUS!",
			status
		);
		return status;
	}

	TraceEvents(
		TRACE_LEVEL_INFORMATION,
		TRACE_DRIVER,
		"%!FUNC! Exit"
	);

	return STATUS_SUCCESS;

}

_IRQL_requires_(PASSIVE_LEVEL)
VOID
AmtPtpEvtUsbInterruptPipeReadComplete(
	_In_ WDFUSBPIPE  Pipe,
	_In_ WDFMEMORY   Buffer,
	_In_ size_t      NumBytesTransferred,
	_In_ WDFCONTEXT  Context
)
{
	UNREFERENCED_PARAMETER(Pipe);

	WDFDEVICE       device;
	PDEVICE_CONTEXT pDeviceContext = Context;
	UCHAR*			pBuffer = NULL;
	NTSTATUS        status;

	TraceEvents(
		TRACE_LEVEL_INFORMATION,
		TRACE_DRIVER,
		"%!FUNC! Entry"
	);

	device = WdfObjectContextGetObject(pDeviceContext);
	size_t headerSize = (unsigned int) pDeviceContext->DeviceInfo->tp_header;
	size_t fingerprintSize = (unsigned int) pDeviceContext->DeviceInfo->tp_fsize;

	if (NumBytesTransferred < headerSize || (NumBytesTransferred - headerSize) % fingerprintSize != 0) {

		TraceEvents(
			TRACE_LEVEL_INFORMATION,
			TRACE_DRIVER,
			"%!FUNC! Malformed input received. Length = %llu. Attempt to reset device.",
			NumBytesTransferred
		);

		status = AmtPtpEmergResetDevice(pDeviceContext);
		if (!NT_SUCCESS(status)) {

			TraceEvents(
				TRACE_LEVEL_INFORMATION,
				TRACE_DRIVER,
				"%!FUNC! AmtPtpEmergResetDevice failed with %!STATUS!",
				status
			);

		}

		return;
	}

	if (!pDeviceContext->IsWellspringModeOn) {

		TraceEvents(
			TRACE_LEVEL_WARNING,
			TRACE_DRIVER,
			"%!FUNC! Routine is called without enabling Wellspring mode"
		);

		return;
	}

	// Dispatch USB Interrupt routine by device family
	switch (pDeviceContext->DeviceInfo->tp_type) {
		case TYPE1:
		{
			TraceEvents(
				TRACE_LEVEL_WARNING,
				TRACE_DRIVER,
				"%!FUNC! Mode not yet supported"
			);
			break;
		}
		// Universal routine handler
		case TYPE2:
		case TYPE3:
		case TYPE4:
		{
			pBuffer = WdfMemoryGetBuffer(
				Buffer,
				NULL
			);

			status = AmtPtpServiceTouchInputInterrupt(
				pDeviceContext,
				pBuffer,
				NumBytesTransferred
			);

			if (!NT_SUCCESS(status)) {
				TraceEvents(
					TRACE_LEVEL_WARNING,
					TRACE_DRIVER,
					"%!FUNC! AmtPtpServiceTouchInputInterrupt failed with %!STATUS!",
					status
				);
			}
			break;
		}
		// Magic Trackpad 2
		case TYPE5:
		{
			pBuffer = WdfMemoryGetBuffer(
				Buffer,
				NULL
			);
			status = AmtPtpServiceTouchInputInterruptType5(
				pDeviceContext,
				pBuffer,
				NumBytesTransferred
			);

			if (!NT_SUCCESS(status)) {
				TraceEvents(
					TRACE_LEVEL_WARNING,
					TRACE_DRIVER,
					"%!FUNC! AmtPtpServiceTouchInputInterrupt5 failed with %!STATUS!",
					status
				);
			}
			break;
		}
	}

	TraceEvents(
		TRACE_LEVEL_INFORMATION,
		TRACE_DRIVER,
		"%!FUNC! Exit"
	);

}

_IRQL_requires_(PASSIVE_LEVEL)
BOOLEAN
AmtPtpEvtUsbInterruptReadersFailed(
	_In_ WDFUSBPIPE Pipe,
	_In_ NTSTATUS Status,
	_In_ USBD_STATUS UsbdStatus
)
{
	UNREFERENCED_PARAMETER(Pipe);
	UNREFERENCED_PARAMETER(UsbdStatus);
	UNREFERENCED_PARAMETER(Status);

	return TRUE;
}

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpServiceTouchInputInterrupt(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ UCHAR* Buffer,
	_In_ size_t NumBytesTransferred
)
{
	NTSTATUS Status;
	WDFREQUEST Request;
	WDFMEMORY  RequestMemory;
	PTP_REPORT PtpReport;
	LARGE_INTEGER CurrentPerfCounter;
	LONGLONG PerfCounterDelta;

	const struct TRACKPAD_FINGER *f;

	TraceEvents(
		TRACE_LEVEL_INFORMATION,
		TRACE_DRIVER,
		"%!FUNC! Entry"
	);

	size_t raw_n, i = 0;
	size_t headerSize = (unsigned int) DeviceContext->DeviceInfo->tp_header;
	size_t fingerprintSize = (unsigned int) DeviceContext->DeviceInfo->tp_fsize;
	USHORT x = 0, y = 0;

	Status = STATUS_SUCCESS;

	// Clear the whole report so the contact slots beyond ContactCount, and
	// ContactCount itself when surface reporting is off, do not carry stack data.
	RtlZeroMemory(&PtpReport, sizeof(PtpReport));
	PtpReport.ReportID = REPORTID_MULTITOUCH;
	PtpReport.IsButtonClicked = 0;

	// Retrieve next PTP touchpad request.
	Status = WdfIoQueueRetrieveNextRequest(
		DeviceContext->InputQueue,
		&Request
	);

	if (!NT_SUCCESS(Status)) {
		TraceEvents(
			TRACE_LEVEL_INFORMATION,
			TRACE_DRIVER,
			"%!FUNC! No pending PTP request. Interrupt disposed"
		);
		goto exit;
	}

	QueryPerformanceCounter(
		&CurrentPerfCounter
	);

	// Scan time is in 100us
	PerfCounterDelta = (CurrentPerfCounter.QuadPart - DeviceContext->PerfCounter.QuadPart) / 100;
	// Only two bytes allocated
	if (PerfCounterDelta > 0xFF)
	{
		PerfCounterDelta = 0xFF;
	}

	PtpReport.ScanTime = (USHORT) PerfCounterDelta;

	// Allocate output memory.
	Status = WdfRequestRetrieveOutputMemory(
		Request,
		&RequestMemory
	);

	if (!NT_SUCCESS(Status)) {
		TraceEvents(
			TRACE_LEVEL_ERROR,
			TRACE_DRIVER,
			"%!FUNC! WdfRequestRetrieveOutputMemory failed with %!STATUS!",
			Status
		);
		goto exit;
	}

	// Type 2 touchpad surface report
	if (DeviceContext->IsSurfaceReportOn) {
		// Handles trackpad surface report here.
		raw_n = (NumBytesTransferred - headerSize) / fingerprintSize;
		if (raw_n >= PTP_MAX_CONTACT_POINTS) raw_n = PTP_MAX_CONTACT_POINTS;
		PtpReport.ContactCount = (UCHAR) raw_n;

#ifdef INPUT_CONTENT_TRACE
		TraceEvents(
			TRACE_LEVEL_INFORMATION,
			TRACE_DRIVER,
			"%!FUNC! with %llu points.",
			raw_n
		);
#endif

		// Fingers
		for (i = 0; i < raw_n; i++) {

			UCHAR *f_base = Buffer + headerSize + DeviceContext->DeviceInfo->tp_delta;
			f = (const struct TRACKPAD_FINGER*) (f_base + i * fingerprintSize);

			// Translate X and Y
			x = (AmtRawToInteger(f->abs_x) - DeviceContext->DeviceInfo->x.min) > 0 ? 
				((USHORT)(AmtRawToInteger(f->abs_x) - DeviceContext->DeviceInfo->x.min)) : 0;
			y = (DeviceContext->DeviceInfo->y.max - AmtRawToInteger(f->abs_y)) > 0 ? 
				((USHORT)(DeviceContext->DeviceInfo->y.max - AmtRawToInteger(f->abs_y))) : 0;

			// Defuzz functions remain the same
			// TODO: Implement defuzz later
			PtpReport.Contacts[i].ContactID = (UCHAR) i;
			PtpReport.Contacts[i].X = x;
			PtpReport.Contacts[i].Y = y;
			PtpReport.Contacts[i].TipSwitch = (AmtRawToInteger(f->touch_major) << 1) >= 200;
			PtpReport.Contacts[i].Confidence = (AmtRawToInteger(f->touch_minor) << 1) > 0;

#ifdef INPUT_CONTENT_TRACE
			TraceEvents(
				TRACE_LEVEL_INFORMATION,
				TRACE_INPUT,
				"%!FUNC!: Point %llu, X = %d, Y = %d, TipSwitch = %d, Confidence = %d, tMajor = %d, tMinor = %d, origin = %d, PTP Origin = %d",
				i,
				PtpReport.Contacts[i].X,
				PtpReport.Contacts[i].Y,
				PtpReport.Contacts[i].TipSwitch,
				PtpReport.Contacts[i].Confidence,
				AmtRawToInteger(f->touch_major) << 1,
				AmtRawToInteger(f->touch_minor) << 1,
				AmtRawToInteger(f->origin),
				(UCHAR) i
			);
#endif
		}
	}

	// Type 2 touchpad contains integrated trackpad buttons
	if (DeviceContext->IsButtonReportOn) {
		// Handles trackpad button input here.
		if (Buffer[DeviceContext->DeviceInfo->tp_button]) {
			PtpReport.IsButtonClicked = TRUE;
		}
	}

	// Compose final report and write it back
	Status = WdfMemoryCopyFromBuffer(
		RequestMemory,
		0,
		(PVOID) &PtpReport,
		sizeof(PTP_REPORT)
	);

	if (!NT_SUCCESS(Status)) {
		TraceEvents(
			TRACE_LEVEL_ERROR,
			TRACE_DRIVER,
			"%!FUNC! WdfMemoryCopyFromBuffer failed with %!STATUS!",
			Status
		);
		goto exit;
	}

	// Set result
	WdfRequestSetInformation(
		Request,
		sizeof(PTP_REPORT)
	);

	// Set completion flag
	WdfRequestComplete(
		Request,
		Status
	);

exit:
	TraceEvents(
		TRACE_LEVEL_INFORMATION,
		TRACE_DRIVER,
		"%!FUNC! Exit"
	);
	return Status;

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
static TFD_U64
AmtPtpGetMonotonicMs(VOID)
{
	LARGE_INTEGER counter, frequency;
	if (QueryPerformanceFrequency(&frequency) && frequency.QuadPart >= 1000) {
		QueryPerformanceCounter(&counter);
		return (TFD_U64)(counter.QuadPart / (frequency.QuadPart / 1000));
	}
	return (TFD_U64)GetTickCount64();
}

static BOOLEAN
AmtPtpCompleteButtonUpRequest(
	_In_ WDFREQUEST Request,
	_In_ USHORT ScanTime
)
{
	NTSTATUS status;
	WDFMEMORY requestMemory;
	PTP_REPORT_MT2 ptpReport;

	RtlZeroMemory(&ptpReport, sizeof(ptpReport));
	ptpReport.ReportID = REPORTID_MULTITOUCH;
	ptpReport.ScanTime = ScanTime;
	ptpReport.ContactCount = 0;
	ptpReport.IsButtonClicked = 0;

	status = WdfRequestRetrieveOutputMemory(Request, &requestMemory);
	if (!NT_SUCCESS(status)) {
		WdfRequestComplete(Request, status);
		return FALSE;
	}

	status = WdfMemoryCopyFromBuffer(requestMemory, 0, (PVOID)&ptpReport, sizeof(PTP_REPORT_MT2));
	if (!NT_SUCCESS(status)) {
		WdfRequestComplete(Request, status);
		return FALSE;
	}

	WdfRequestSetInformation(Request, sizeof(PTP_REPORT_MT2));
	WdfRequestComplete(Request, status);
	return TRUE;
}

_IRQL_requires_(PASSIVE_LEVEL)
VOID
AmtPtpTryDeliverPendingRelease(
	_In_ PDEVICE_CONTEXT DeviceContext
)
{
	NTSTATUS status;
	WDFREQUEST request = NULL;
	TFD_U16 scanTime = 0;

	if (DeviceContext == NULL || DeviceContext->ThreeFingerDragLock == NULL) {
		return;
	}

	WdfWaitLockAcquire(DeviceContext->ThreeFingerDragLock, NULL);
	if (TfdHasPendingRelease(&DeviceContext->ThreeFingerDragState)) {
		status = WdfIoQueueRetrieveNextRequest(DeviceContext->InputQueue, &request);
		if (NT_SUCCESS(status)) {
			TfdConsumePendingRelease(&DeviceContext->ThreeFingerDragState, &scanTime);
		} else {
			request = NULL;
		}
	}
	WdfWaitLockRelease(DeviceContext->ThreeFingerDragLock);

	if (request != NULL) {
		if (!AmtPtpCompleteButtonUpRequest(request, scanTime)) {
			WdfWaitLockAcquire(DeviceContext->ThreeFingerDragLock, NULL);
			TfdRequeuePendingRelease(&DeviceContext->ThreeFingerDragState, scanTime);
			WdfWaitLockRelease(DeviceContext->ThreeFingerDragLock);
		}
	}
}

VOID
AmtPtpThreeFingerDragTimerCallback(
	_In_ WDFTIMER Timer
)
{
	WDFDEVICE device;
	PDEVICE_CONTEXT deviceContext;
	TFD_ACTION action;
	TFD_U16 scanTime = 0;
	TFD_U64 nowMs;
	WDFREQUEST request = NULL;
	NTSTATUS status;

	device = WdfTimerGetParentObject(Timer);
	deviceContext = DeviceGetContext(device);
	nowMs = AmtPtpGetMonotonicMs();

	WdfWaitLockAcquire(deviceContext->ThreeFingerDragLock, NULL);
	TfdOnTimeout(&deviceContext->ThreeFingerDragState, nowMs, &action, &scanTime);
	if (TfdHasPendingRelease(&deviceContext->ThreeFingerDragState)) {
		status = WdfIoQueueRetrieveNextRequest(deviceContext->InputQueue, &request);
		if (NT_SUCCESS(status)) {
			TfdConsumePendingRelease(&deviceContext->ThreeFingerDragState, &scanTime);
		} else {
			request = NULL;
		}
	}
	WdfWaitLockRelease(deviceContext->ThreeFingerDragLock);

	if (action.TimerAction == TFD_TIMER_START) {
		WdfTimerStart(deviceContext->ThreeFingerDragTimer, WDF_REL_TIMEOUT_IN_MS(action.TimerDelayMs));
	}
	if (request != NULL) {
		if (!AmtPtpCompleteButtonUpRequest(request, scanTime)) {
			WdfWaitLockAcquire(deviceContext->ThreeFingerDragLock, NULL);
			TfdRequeuePendingRelease(&deviceContext->ThreeFingerDragState, scanTime);
			WdfWaitLockRelease(deviceContext->ThreeFingerDragLock);
		}
	}
}

_IRQL_requires_(PASSIVE_LEVEL)
VOID
AmtPtpResetThreeFingerDrag(
	_In_ PDEVICE_CONTEXT DeviceContext
)
{
	TFD_U16 scanTime = 0;
	WDFREQUEST request = NULL;
	NTSTATUS status;

	if (DeviceContext == NULL || DeviceContext->ThreeFingerDragLock == NULL) {
		return;
	}

	if (DeviceContext->ThreeFingerDragTimer != NULL) {
		WdfTimerStop(DeviceContext->ThreeFingerDragTimer, FALSE);
	}

	WdfWaitLockAcquire(DeviceContext->ThreeFingerDragLock, NULL);
	TfdReset(&DeviceContext->ThreeFingerDragState, &scanTime);
	if (TfdHasPendingRelease(&DeviceContext->ThreeFingerDragState)) {
		status = WdfIoQueueRetrieveNextRequest(DeviceContext->InputQueue, &request);
		if (NT_SUCCESS(status)) {
			TfdConsumePendingRelease(&DeviceContext->ThreeFingerDragState, &scanTime);
		} else {
			request = NULL;
		}
	}
	WdfWaitLockRelease(DeviceContext->ThreeFingerDragLock);

	if (request != NULL) {
		if (!AmtPtpCompleteButtonUpRequest(request, scanTime)) {
			WdfWaitLockAcquire(DeviceContext->ThreeFingerDragLock, NULL);
			TfdRequeuePendingRelease(&DeviceContext->ThreeFingerDragState, scanTime);
			WdfWaitLockRelease(DeviceContext->ThreeFingerDragLock);
		}
	}
}

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpServiceTouchInputInterruptType5(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ UCHAR* Buffer,
	_In_ size_t NumBytesTransferred
)
{

	NTSTATUS   Status;
	WDFREQUEST Request;
	WDFMEMORY  RequestMemory;
	PTP_REPORT_MT2 PtpReport;

	const struct TRACKPAD_FINGER_TYPE5* f;
	const struct TRACKPAD_REPORT_TYPE5* mt_report;
	const struct TRACKPAD_COMBINED_REPORT_TYPE5* full_report;

	TraceEvents(
		TRACE_LEVEL_INFORMATION, 
		TRACE_DRIVER, 
		"%!FUNC! Entry"
	);

	Status = STATUS_SUCCESS;

	// Clear the whole report so the contact slots beyond ContactCount, and
	// ContactCount itself when surface reporting is off, do not carry stack data.
	RtlZeroMemory(&PtpReport, sizeof(PtpReport));
	PtpReport.ReportID = REPORTID_MULTITOUCH;
	PtpReport.IsButtonClicked = 0;

	UINT timestamp;
	INT x, y = 0;
	size_t raw_n, i = 0;

	// Deliver any pending synthetic button-up before processing new contacts.
	AmtPtpTryDeliverPendingRelease(DeviceContext);

	Status = WdfIoQueueRetrieveNextRequest(
		DeviceContext->InputQueue,
		&Request
	);

	if (!NT_SUCCESS(Status)) {
		TraceEvents(
			TRACE_LEVEL_INFORMATION, 
			TRACE_DRIVER, 
			"%!FUNC! No pending PTP request. Interrupt disposed"
		);
		goto exit;
	}

	Status = WdfRequestRetrieveOutputMemory(
		Request, 
		&RequestMemory
	);
	if (!NT_SUCCESS(Status)) {
		TraceEvents(
			TRACE_LEVEL_ERROR, 
			TRACE_DRIVER, 
			"%!FUNC! WdfRequestRetrieveOutputBuffer failed with %!STATUS!", 
			Status
		);
		goto exit;
	}

	full_report = (const struct TRACKPAD_COMBINED_REPORT_TYPE5 *) Buffer;
	mt_report = &full_report->MTReport;

	timestamp = (mt_report->TimestampHigh << 5) | mt_report->TimestampLow;
	PtpReport.ScanTime = (USHORT) timestamp * 10;
	PtpReport.IsButtonClicked = (UCHAR) mt_report->Button;

	if (!DeviceContext->PrevPtpReportAuxAndSettingsInited)
	{
		DeviceContext->PrevPtpReportAuxAndSettingsInited = TRUE;
		DeviceContext->PrevPtpReportAux1.Id = (UINT32)-1;
		DeviceContext->PrevPtpReportAux2.Id = (UINT32)-1;
		DeviceContext->ButtonDisabled = ReadSettingValue(L"ButtonDisabled", 0) ? TRUE : FALSE;
		DeviceContext->StopPressure = ReadSettingValue(L"StopPressure", 0xffffffff);
		DeviceContext->StopSize = ReadSettingValue(L"StopSize", 0xffffffff);
		DeviceContext->IgnoreButtonFinger = ReadSettingValue(L"IgnoreButtonFinger", 0) ? TRUE : FALSE;
		DeviceContext->IgnoreNearFingers = ReadSettingValue(L"IgnoreNearFingers", 1) ? TRUE : FALSE;
		DeviceContext->PalmRejection = ReadSettingValue(L"PalmRejection", 0) ? TRUE : FALSE;
		DeviceContext->InvertMovement = ReadSettingValue(L"InvertMovement", 0) ? TRUE : FALSE;
		DeviceContext->ThreeFingerDrag = ReadSettingValue(L"ThreeFingerDrag", 0) ? TRUE : FALSE;
		DeviceContext->ThreeFingerDragReleaseDelayMs = TfdClampReleaseDelay(
			ReadSettingValue(L"ThreeFingerDragReleaseDelayMs", TFD_DEFAULT_RELEASE_DELAY_MS)
		);
	}

	if (DeviceContext->ButtonDisabled)
		PtpReport.IsButtonClicked = 0;

	// Type 5 finger report
	if (DeviceContext->IsSurfaceReportOn) {
		raw_n = (NumBytesTransferred - sizeof(struct TRACKPAD_REPORT_TYPE5)) / sizeof(struct TRACKPAD_FINGER_TYPE5);

		// Release pointer-lock state for slots that are not in this frame. A locked slot
		// (Id with the MSB set) is normally released by a later frame that still carries
		// the slot with TipSwitch clear. If the contact simply disappears (Bluetooth packet
		// loss, or the pad dropping the slot) the entry would stay locked forever and the
		// next finger reusing that slot id would be reported at the stale X/Y until lifted.
		// A frame with no contacts therefore releases both entries.
		{
			USHORT presentSlots = 0;
			size_t k;

			for (k = 0; k < raw_n; k++) {
				presentSlots |= (USHORT)(1u << mt_report->Fingers[k].Id);
			}

			for (k = 0; k < 2; k++) {
				PPTP_REPORT_AUX aux = !k ? &DeviceContext->PrevPtpReportAux1 : &DeviceContext->PrevPtpReportAux2;

				if (aux->Id != (UINT32)-1 && (presentSlots & (USHORT)(1u << (aux->Id & 0xF))) == 0) {
					TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_INPUT, "%!FUNC! Slot %lu absent from frame, releasing pointer-lock entry (Id 0x%08lx)", (ULONG)(aux->Id & 0xF), (ULONG)aux->Id);
					aux->Id = (UINT32)-1;
					aux->TipSwitch = 0;
				}
			}
		}

		if (raw_n >= PTP_MAX_CONTACT_POINTS) raw_n = PTP_MAX_CONTACT_POINTS;
		PtpReport.ContactCount = (UCHAR)raw_n;

#ifdef INPUT_CONTENT_TRACE
		TraceEvents(
			TRACE_LEVEL_INFORMATION,
			TRACE_DRIVER,
			"%!FUNC! with %llu points.",
			raw_n
		);
#endif

		// Fingers to array
		for (i = 0; i < raw_n; i++) {
			f = &mt_report->Fingers[i];

			// Sign extend
			x = (SHORT) (f->AbsoluteX << 3) >> 3;
			y = -(SHORT) (f->AbsoluteY << 3) >> 3;

			x = (x - DeviceContext->DeviceInfo->x.min) > 0 ? (x - DeviceContext->DeviceInfo->x.min) : 0;
			y = (y - DeviceContext->DeviceInfo->y.min) > 0 ? (y - DeviceContext->DeviceInfo->y.min) : 0;

			// Optional movement inversion: when the trackpad is used upside-down (USB-C port
			// facing the opposite way), mirror X and Y so the reported movement follows the finger.
			if (DeviceContext->InvertMovement) {
				x = (DeviceContext->DeviceInfo->x.max - DeviceContext->DeviceInfo->x.min) - x;
				y = (DeviceContext->DeviceInfo->y.max - DeviceContext->DeviceInfo->y.min) - y;
				if (x < 0) x = 0;
				if (y < 0) y = 0;
			}

			PtpReport.Contacts[i].ContactID = f->Id;
			// 0x1 = Transition between states
			// 0x2 = Floating finger
			// 0x4 = Contact/Valid
			// I've gotten 0x6 if I press on the trackpad and then keep my finger close
			// Note: These values come from my MBP9,2. These also are valid on my MT2
			PtpReport.Contacts[i].TipSwitch = DeviceContext->IgnoreNearFingers == FALSE ? (f->State & 0x4) != 0 : (f->State >= 3 && f->State <= 5);

			// The Microsoft spec says reject any input larger than 25mm. This is not ideal
			// for Magic Trackpad 2 - so we raised the threshold a bit higher.
			// Or maybe I used the wrong unit? IDK
			// BOOL valid_size = (AmtRawToInteger(f->TouchMinor) << 1) < 345 &&
			// 	(AmtRawToInteger(f->TouchMinor) << 1) < 345;

			// 1 = thumb, 2 = index, etc etc
			// 6 = palm on MT2, 7 = palm on my MBP9,2 (why are these different?)
			// BOOL valid_finger = f->Finger != 6;
			PtpReport.Contacts[i].Confidence = DeviceContext->PalmRejection == FALSE ? TRUE : f->Finger != 6; // valid_size && valid_finger;

#define UINT32_SET_MSB(v) ((UINT32)v | ((UINT32)1 << 31))

			PPTP_REPORT_AUX prev_contact = NULL;
			if (
				DeviceContext->PrevPtpReportAux1.Id != UINT32_SET_MSB(f->Id) &&
				DeviceContext->PrevPtpReportAux2.Id != UINT32_SET_MSB(f->Id) &&
				(DeviceContext->IgnoreButtonFinger == FALSE ? TRUE : (!DeviceContext->PrevIsButtonClicked || !PtpReport.IsButtonClicked)) &&
				(DeviceContext->StopPressure == 0xffffffff ? TRUE : f->Pressure > DeviceContext->StopPressure) &&
				(DeviceContext->StopSize == 0xffffffff ? TRUE : f->Size > DeviceContext->StopSize)
			)
			{
				PPTP_REPORT_AUX contact;

				if (DeviceContext->PrevPtpReportAux1.Id == f->Id)
					contact = &DeviceContext->PrevPtpReportAux1;
				else if (DeviceContext->PrevPtpReportAux2.Id == f->Id)
					contact = &DeviceContext->PrevPtpReportAux2;
				else if (!DeviceContext->PrevPtpReportAux1.TipSwitch)
					contact = &DeviceContext->PrevPtpReportAux1;
				else
					contact = &DeviceContext->PrevPtpReportAux2;

				contact->X = (USHORT)x;
				contact->Y = (USHORT)y;
				contact->Id = f->Id;
				contact->TipSwitch = PtpReport.Contacts[i].TipSwitch;
			}
			else // lock the pointer:
			{
				size_t j;
				for (j = 0; j < 2; j++)
				{
					PPTP_REPORT_AUX contact = !j ? &DeviceContext->PrevPtpReportAux1 : &DeviceContext->PrevPtpReportAux2;

					if (contact->Id == f->Id || contact->Id == UINT32_SET_MSB(f->Id))
					{
						contact->TipSwitch = PtpReport.Contacts[i].TipSwitch;

						if (contact->TipSwitch)
						{
							prev_contact = contact;
							contact->Id = UINT32_SET_MSB(contact->Id);
						}
						else
						{
							contact->Id = (UINT32)-1;
						}
					}
				}
			}
			PtpReport.Contacts[i].X = prev_contact ? prev_contact->X : (USHORT)x;
			PtpReport.Contacts[i].Y = prev_contact ? prev_contact->Y : (USHORT)y;

			// Optional PTP usages: contact size in X/Y units (zero only on an "up" report, per
			// spec), per-contact pressure and the Mechanical Force total; then vendor extras.
			if (PtpReport.Contacts[i].TipSwitch) {
				USHORT width, height; // locals: the report is packed, field addresses may be unaligned
				AmtPtpMt2ContactBox(f->TouchMajor, f->TouchMinor, (UCHAR)f->Orientation, &width, &height);
				PtpReport.Contacts[i].Width = width;
				PtpReport.Contacts[i].Height = height;
			}
			PtpReport.Contacts[i].Pressure = f->Pressure;
			PtpReport.MechanicalForce += f->Pressure;
			PtpReport.Contacts[i].Size = f->Size;
			PtpReport.Contacts[i].TouchMajor = f->TouchMajor;
			PtpReport.Contacts[i].TouchMinor = f->TouchMinor;
			PtpReport.Contacts[i].Orientation = (UCHAR)f->Orientation;
			PtpReport.Contacts[i].Finger = (UCHAR)f->Finger;
			PtpReport.Contacts[i].State = (UCHAR)f->State;

#undef UINT32_SET_MSB

//#ifdef INPUT_CONTENT_TRACE
			TraceEvents(
				TRACE_LEVEL_INFORMATION,
				TRACE_INPUT,
				"%!FUNC!: Point %llu, ContactID = %lu, X = %d, Y = %d, TipSwitch = %d, Confidence = %d, tMajor = %d, tMinor = %d, finger type = %d, rotate = %d, pressure = %d, size = %d",
				i,
				PtpReport.Contacts[i].ContactID,
				PtpReport.Contacts[i].X,
				PtpReport.Contacts[i].Y,
				PtpReport.Contacts[i].TipSwitch,
				PtpReport.Contacts[i].Confidence,
				AmtRawToInteger(f->TouchMajor) << 1,
				AmtRawToInteger(f->TouchMinor) << 1,
				f->Finger,
				f->Orientation,
				f->Pressure,
				f->Size
			);
//#endif
		}
	}

	// Track physical button state for IgnoreButtonFinger before three-finger drag synthesis.
	DeviceContext->PrevIsButtonClicked = PtpReport.IsButtonClicked;

	// Run shared three-finger drag state machine.
	if (DeviceContext->IsSurfaceReportOn) {
		TFD_CONFIG tfdConfig;
		TFD_INPUT_FRAME tfdInput;
		TFD_ACTION tfdAction;
		UCHAR c;

		tfdConfig.Enabled = DeviceContext->ThreeFingerDrag ? TFD_TRUE : TFD_FALSE;
		tfdConfig.ReleaseDelayMs = DeviceContext->ThreeFingerDragReleaseDelayMs;
		tfdConfig.MaxX = (TFD_U16)(DeviceContext->DeviceInfo->x.max - DeviceContext->DeviceInfo->x.min);
		tfdConfig.MaxY = (TFD_U16)(DeviceContext->DeviceInfo->y.max - DeviceContext->DeviceInfo->y.min);

		RtlZeroMemory(&tfdInput, sizeof(tfdInput));
		tfdInput.NowMs = AmtPtpGetMonotonicMs();
		tfdInput.ScanTime = PtpReport.ScanTime;
		tfdInput.PhysicalButton = PtpReport.IsButtonClicked;
		tfdInput.ContactCount = PtpReport.ContactCount;
		for (c = 0; c < PtpReport.ContactCount && c < PTP_MAX_CONTACT_POINTS; c++) {
			tfdInput.Contacts[c].ContactId = PtpReport.Contacts[c].ContactID;
			tfdInput.Contacts[c].X = PtpReport.Contacts[c].X;
			tfdInput.Contacts[c].Y = PtpReport.Contacts[c].Y;
			tfdInput.Contacts[c].Width = PtpReport.Contacts[c].Width;
			tfdInput.Contacts[c].Height = PtpReport.Contacts[c].Height;
			tfdInput.Contacts[c].Pressure = PtpReport.Contacts[c].Pressure;
			tfdInput.Contacts[c].TipSwitch = PtpReport.Contacts[c].TipSwitch;
			tfdInput.Contacts[c].Confidence = PtpReport.Contacts[c].Confidence;
		}

		WdfWaitLockAcquire(DeviceContext->ThreeFingerDragLock, NULL);
		TfdProcessFrame(&DeviceContext->ThreeFingerDragState, &tfdConfig, &tfdInput, &tfdAction);
		WdfWaitLockRelease(DeviceContext->ThreeFingerDragLock);

		if (tfdAction.TimerAction == TFD_TIMER_STOP) {
			WdfTimerStop(DeviceContext->ThreeFingerDragTimer, FALSE);
		} else if (tfdAction.TimerAction == TFD_TIMER_START) {
			WdfTimerStart(DeviceContext->ThreeFingerDragTimer, WDF_REL_TIMEOUT_IN_MS(tfdAction.TimerDelayMs));
		}

		if (tfdAction.ReportAction == TFD_ACTION_OVERRIDE_REPORT) {
			RtlZeroMemory(PtpReport.Contacts, sizeof(PtpReport.Contacts));
			PtpReport.ContactCount = tfdAction.Report.ContactCount;
			PtpReport.IsButtonClicked = tfdAction.Report.IsButtonClicked;
			PtpReport.MechanicalForce = tfdAction.Report.MechanicalForce;
			if (tfdAction.Report.ContactCount == 1) {
				PtpReport.Contacts[0].ContactID = tfdAction.Report.Contact.ContactId;
				PtpReport.Contacts[0].TipSwitch = tfdAction.Report.Contact.TipSwitch;
				PtpReport.Contacts[0].Confidence = tfdAction.Report.Contact.Confidence;
				PtpReport.Contacts[0].X = tfdAction.Report.Contact.X;
				PtpReport.Contacts[0].Y = tfdAction.Report.Contact.Y;
				PtpReport.Contacts[0].Width = tfdAction.Report.Contact.Width;
				PtpReport.Contacts[0].Height = tfdAction.Report.Contact.Height;
				PtpReport.Contacts[0].Pressure = tfdAction.Report.Contact.Pressure;
			}
		}
	}

	// Write output
	Status = WdfMemoryCopyFromBuffer(
		RequestMemory, 
		0, 
		(PVOID) &PtpReport, 
		sizeof(PTP_REPORT_MT2)
	);

	if (!NT_SUCCESS(Status)) {
		TraceEvents(
			TRACE_LEVEL_ERROR, 
			TRACE_DRIVER, 
			"%!FUNC! WdfMemoryCopyFromBuffer failed with %!STATUS!", 
			Status
		);
		goto exit;
	}

	// Set result
	WdfRequestSetInformation(
		Request, 
		sizeof(PTP_REPORT_MT2)
	);

	// Set completion flag
	WdfRequestComplete(
		Request, 
		Status
	);

exit:
	TraceEvents(
		TRACE_LEVEL_INFORMATION, 
		TRACE_DRIVER, 
		"%!FUNC! Exit"
	);
	return Status;

}

// Helper function for numberic operation
static inline INT AmtRawToInteger(
	_In_ USHORT x
)
{
	return (signed short) x;
}
