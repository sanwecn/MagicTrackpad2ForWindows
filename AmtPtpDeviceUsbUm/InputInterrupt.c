// InputInterrupt.c: Handles device input event

#include <driver.h>
#include <Mt2Decoder.h>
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
		TRACE_LEVEL_VERBOSE,
		TRACE_DRIVER,
		"%!FUNC! Entry"
	);

	device = WdfObjectContextGetObject(pDeviceContext);

	if (!pDeviceContext->IsWellspringModeOn) {

		TraceEvents(
			TRACE_LEVEL_WARNING,
			TRACE_DRIVER,
			"%!FUNC! Routine is called without enabling Wellspring mode"
		);

		return;
	}

	size_t headerSize = (unsigned int) pDeviceContext->DeviceInfo->tp_header;
	size_t fingerprintSize = (unsigned int) pDeviceContext->DeviceInfo->tp_fsize;

	if (NumBytesTransferred < headerSize || (NumBytesTransferred - headerSize) % fingerprintSize != 0) {

		TraceEvents(
			TRACE_LEVEL_INFORMATION,
			TRACE_DRIVER,
			"%!FUNC! Malformed input received. Length = %llu. Attempt to reset device.",
			NumBytesTransferred
		);

		AmtPtpResetThreeFingerDrag(pDeviceContext);

		LONG generation = InterlockedCompareExchange(&pDeviceContext->EmergResetGeneration, 0, 0);

		if (InterlockedCompareExchange(&pDeviceContext->IsDeviceActive, 0, 0) != 0 &&
			InterlockedCompareExchange(&pDeviceContext->EmergResetRecoveryPending, 0, 0) == 0 &&
			InterlockedCompareExchange(&pDeviceContext->EmergResetRetryCount, 0, 0) <= AMT_PTP_EMERG_RESET_MAX_RETRIES &&
			pDeviceContext->EmergResetWorkItem != NULL &&
			InterlockedCompareExchange(&pDeviceContext->EmergResetInProgress, 1, 0) == 0) {
			InterlockedExchange(&pDeviceContext->EmergResetQueuedGeneration, generation);
			InterlockedExchange(&pDeviceContext->EmergResetQueuedFromRetry, 0);
			WdfWorkItemEnqueue(pDeviceContext->EmergResetWorkItem);
		}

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
		TRACE_LEVEL_VERBOSE,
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
	WDFREQUEST Request = NULL;
	WDFMEMORY  RequestMemory = NULL;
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
		Request = NULL;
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
	if (InterlockedCompareExchange(&DeviceContext->IsSurfaceReportOn, 0, 0) != FALSE) {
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
	if (InterlockedCompareExchange(&DeviceContext->IsButtonReportOn, 0, 0) != FALSE) {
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
	Request = NULL;

exit:
	if (Request != NULL) {
		WdfRequestComplete(
			Request,
			Status
		);
	}
	TraceEvents(
		TRACE_LEVEL_INFORMATION,
		TRACE_DRIVER,
		"%!FUNC! Exit"
	);
	return Status;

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
AmtPtpCompleteSynthReportRequest(
	_In_ WDFREQUEST Request,
	_In_ const TFD_SYNTH_REPORT* SynthReport,
	_In_ USHORT ScanTime
)
{
	NTSTATUS status;
	WDFMEMORY requestMemory;
	PTP_REPORT_MT2 ptpReport;
	UCHAR c;

	RtlZeroMemory(&ptpReport, sizeof(ptpReport));
	ptpReport.ReportID = REPORTID_MULTITOUCH;
	ptpReport.ScanTime = ScanTime;
	if (SynthReport != NULL) {
		UCHAR count = SynthReport->ContactCount;
		if (count > PTP_MAX_CONTACT_POINTS) {
			count = PTP_MAX_CONTACT_POINTS;
		}
		ptpReport.ContactCount = count;
		ptpReport.IsButtonClicked = SynthReport->IsButtonClicked;
		ptpReport.MechanicalForce = SynthReport->MechanicalForce;
		for (c = 0; c < count; c++) {
			ptpReport.Contacts[c].ContactID = SynthReport->Contacts[c].ContactId;
			ptpReport.Contacts[c].TipSwitch = SynthReport->Contacts[c].TipSwitch;
			ptpReport.Contacts[c].Confidence = SynthReport->Contacts[c].Confidence;
			ptpReport.Contacts[c].X = SynthReport->Contacts[c].X;
			ptpReport.Contacts[c].Y = SynthReport->Contacts[c].Y;
			ptpReport.Contacts[c].Width = SynthReport->Contacts[c].Width;
			ptpReport.Contacts[c].Height = SynthReport->Contacts[c].Height;
			ptpReport.Contacts[c].Pressure = SynthReport->Contacts[c].Pressure;
		}
	}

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

static BOOLEAN
AmtPtpCompleteButtonUpRequest(
	_In_ WDFREQUEST Request,
	_In_ USHORT ScanTime
)
{
	return AmtPtpCompleteSynthReportRequest(Request, NULL, ScanTime);
}

// Returns TRUE if no pending release or follow-up remains pending or in-progress
// (safe to emit a new hardware report), or FALSE if a release/follow-up is still
// waiting for a queued read request or is currently being completed by another thread.
_IRQL_requires_(PASSIVE_LEVEL)
BOOLEAN
AmtPtpTryDeliverPendingRelease(
	_In_ PDEVICE_CONTEXT DeviceContext
)
{
	NTSTATUS status;
	WDFREQUEST request;
	TFD_U16 scanTime;
	BOOLEAN delivered;
	BOOLEAN deliveringRelease;
	TFD_SYNTH_REPORT followUpReport;

	if (DeviceContext == NULL || DeviceContext->ThreeFingerDragLock == NULL) {
		return TRUE;
	}

	for (;;) {
		request = NULL;
		scanTime = 0;
		deliveringRelease = FALSE;
		RtlZeroMemory(&followUpReport, sizeof(followUpReport));

		WdfWaitLockAcquire(DeviceContext->ThreeFingerDragLock, NULL);
		if (TfdIsReleaseInProgress(&DeviceContext->ThreeFingerDragState) ||
			TfdHasInFlightSyntheticDown(&DeviceContext->ThreeFingerDragState)) {
			WdfWaitLockRelease(DeviceContext->ThreeFingerDragLock);
			return FALSE;
		}
		if (TfdHasPendingRelease(&DeviceContext->ThreeFingerDragState)) {
			deliveringRelease = TRUE;
		} else if (!TfdHasPendingFollowUp(&DeviceContext->ThreeFingerDragState)) {
			WdfWaitLockRelease(DeviceContext->ThreeFingerDragLock);
			return TRUE;
		}

		status = WdfIoQueueRetrieveNextRequest(DeviceContext->InputQueue, &request);
		if (!NT_SUCCESS(status)) {
			WdfWaitLockRelease(DeviceContext->ThreeFingerDragLock);
			return FALSE;
		}

		if (deliveringRelease) {
			TfdBeginPendingReleaseDelivery(&DeviceContext->ThreeFingerDragState, &scanTime);
		} else {
			TfdBeginPendingFollowUpDelivery(&DeviceContext->ThreeFingerDragState, &followUpReport, &scanTime);
		}
		WdfWaitLockRelease(DeviceContext->ThreeFingerDragLock);

		if (deliveringRelease) {
			delivered = AmtPtpCompleteButtonUpRequest(request, scanTime);
		} else {
			delivered = AmtPtpCompleteSynthReportRequest(request, &followUpReport, scanTime);
		}

		WdfWaitLockAcquire(DeviceContext->ThreeFingerDragLock, NULL);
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
		WdfWaitLockRelease(DeviceContext->ThreeFingerDragLock);
	}
}

_IRQL_requires_(PASSIVE_LEVEL)
static VOID
AmtPtpFinishSyntheticDown(
	_In_ PDEVICE_CONTEXT DeviceContext
)
{
	BOOLEAN hasPending;

	WdfWaitLockAcquire(DeviceContext->ThreeFingerDragLock, NULL);
	TfdFinishSyntheticDown(&DeviceContext->ThreeFingerDragState);
	hasPending = (TfdHasPendingRelease(&DeviceContext->ThreeFingerDragState) ||
		TfdHasPendingFollowUp(&DeviceContext->ThreeFingerDragState)) ? TRUE : FALSE;
	WdfWaitLockRelease(DeviceContext->ThreeFingerDragLock);

	if (hasPending) {
		AmtPtpTryDeliverPendingRelease(DeviceContext);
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

	device = WdfTimerGetParentObject(Timer);
	deviceContext = DeviceGetContext(device);
	nowMs = AmtPtpGetMonotonicMs();

	WdfWaitLockAcquire(deviceContext->ThreeFingerDragLock, NULL);
	TfdOnTimeout(&deviceContext->ThreeFingerDragState, nowMs, &action, &scanTime);
	if (action.TimerAction == TFD_TIMER_START && deviceContext->ThreeFingerDragTimer != NULL) {
		WdfTimerStart(deviceContext->ThreeFingerDragTimer, WDF_REL_TIMEOUT_IN_MS(action.TimerDelayMs));
	}
	WdfWaitLockRelease(deviceContext->ThreeFingerDragLock);

	AmtPtpTryDeliverPendingRelease(deviceContext);
}

_IRQL_requires_(PASSIVE_LEVEL)
VOID
AmtPtpResetThreeFingerDrag(
	_In_ PDEVICE_CONTEXT DeviceContext
)
{
	TFD_U16 scanTime = 0;

	if (DeviceContext == NULL || DeviceContext->ThreeFingerDragLock == NULL) {
		return;
	}

	WdfWaitLockAcquire(DeviceContext->ThreeFingerDragLock, NULL);
	if (DeviceContext->ThreeFingerDragTimer != NULL) {
		WdfTimerStop(DeviceContext->ThreeFingerDragTimer, FALSE);
	}
	TfdReset(&DeviceContext->ThreeFingerDragState, &scanTime);
	WdfWaitLockRelease(DeviceContext->ThreeFingerDragLock);

	AmtPtpTryDeliverPendingRelease(DeviceContext);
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
	WDFREQUEST Request = NULL;
	WDFMEMORY  RequestMemory = NULL;
	PTP_REPORT_MT2 PtpReport;
	PTP_SETTINGS settings;
	BOOLEAN syntheticDownInFlight = FALSE;
	BOOLEAN isSurfaceReportOn = FALSE;
	LONG surfaceReportGeneration = 0;
	LONG buttonReportGeneration = 0;

	const struct TRACKPAD_REPORT_TYPE5* mt_report;
	const struct TRACKPAD_COMBINED_REPORT_TYPE5* full_report;

	TraceEvents(
		TRACE_LEVEL_VERBOSE, 
		TRACE_DRIVER, 
		"%!FUNC! Entry"
	);

	Status = STATUS_SUCCESS;

	// Validate buffer length and Type 5 ReportId (0x31) before touching InputQueue.
	if (Buffer == NULL || NumBytesTransferred < sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5)) {
		Status = (Buffer == NULL) ? STATUS_INVALID_PARAMETER : STATUS_INVALID_BUFFER_SIZE;
		TraceEvents(
			TRACE_LEVEL_WARNING,
			TRACE_DRIVER,
			"%!FUNC! Invalid Type 5 report buffer or length (%llu bytes)",
			(ULONGLONG) NumBytesTransferred
		);
		goto exit;
	}

	full_report = (const struct TRACKPAD_COMBINED_REPORT_TYPE5 *) Buffer;
	mt_report = &full_report->MTReport;

	if (mt_report->ReportId != 0x31) {
		TraceEvents(
			TRACE_LEVEL_VERBOSE,
			TRACE_DRIVER,
			"%!FUNC! Dropping non-0x31 report (ReportId = 0x%02x)",
			mt_report->ReportId
		);
		Status = STATUS_SUCCESS;
		goto exit;
	}

	// Clear the whole report so the contact slots beyond ContactCount, and
	// ContactCount itself when surface reporting is off, do not carry stack data.
	RtlZeroMemory(&PtpReport, sizeof(PtpReport));
	PtpReport.ReportID = REPORTID_MULTITOUCH;
	PtpReport.IsButtonClicked = 0;

	UINT timestamp;
	size_t raw_n;

	// Deliver any pending synthetic button-up before processing new contacts.
	// If a release is still pending (queue empty) or currently being completed
	// by another thread, do not allow this new report to overtake it.
	if (!AmtPtpTryDeliverPendingRelease(DeviceContext)) {
		goto exit;
	}

	Status = WdfIoQueueRetrieveNextRequest(
		DeviceContext->InputQueue,
		&Request
	);

	if (!NT_SUCCESS(Status)) {
		Request = NULL;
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

	timestamp = (mt_report->TimestampHigh << 5) | mt_report->TimestampLow;
	PtpReport.ScanTime = (USHORT) timestamp * 10;
	PtpReport.IsButtonClicked = (UCHAR) mt_report->Button;

	{
		AMT_MT2_RELEASED_SLOTS releasedSlots;
		size_t k;

		releasedSlots.Count = 0;

		// Lock order: InputStateLock -> SettingsLock (leaf).
		// Read the settings snapshot under InputStateLock so concurrent completions
		// consume a monotonic generation and cannot roll InputSettingsGeneration
		// backwards or clear newer decoder state.
		WdfWaitLockAcquire(DeviceContext->InputStateLock, NULL);

		AmtPtpGetSettings(DeviceContext, &settings);

		// Sample ButtonReportGeneration before IsButtonReportOn so a concurrent
		// button-off (which clears IsButtonReportOn before incrementing
		// ButtonReportGeneration) cannot be paired with a pre-off TRUE flag.
		buttonReportGeneration = InterlockedCompareExchange(&DeviceContext->ButtonReportGeneration, 0, 0);
		if (InterlockedCompareExchange(&DeviceContext->IsButtonReportOn, 0, 0) == FALSE || settings.ButtonDisabled)
			PtpReport.IsButtonClicked = 0;

		if ((LONGLONG)(settings.Generation - DeviceContext->InputSettingsGeneration) > 0)
		{
			DeviceContext->PrevPtpReportAux1.Id = (UINT32)-1;
			DeviceContext->PrevPtpReportAux1.TipSwitch = 0;
			DeviceContext->PrevPtpReportAux2.Id = (UINT32)-1;
			DeviceContext->PrevPtpReportAux2.TipSwitch = 0;
			DeviceContext->PrevIsButtonClicked = 0;
			DeviceContext->InputSettingsGeneration = settings.Generation;
		}

		// Type 5 finger report: sample SurfaceReportGeneration before
		// IsSurfaceReportOn so a concurrent surface-off cannot be paired with a
		// pre-off TRUE flag.
		surfaceReportGeneration = InterlockedCompareExchange(&DeviceContext->SurfaceReportGeneration, 0, 0);
		isSurfaceReportOn = (InterlockedCompareExchange(&DeviceContext->IsSurfaceReportOn, 0, 0) != FALSE);
		if (isSurfaceReportOn) {
			AMT_MT2_AXIS_BOUNDS bounds;
			AMT_MT2_DECODER_SETTINGS decoderSettings;

			raw_n = (NumBytesTransferred - sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5)) / sizeof(struct TRACKPAD_FINGER_TYPE5);

			bounds.XMin = DeviceContext->DeviceInfo->x.min;
			bounds.XMax = DeviceContext->DeviceInfo->x.max;
			bounds.YMin = DeviceContext->DeviceInfo->y.min;
			bounds.YMax = DeviceContext->DeviceInfo->y.max;

			decoderSettings.StopPressure = settings.StopPressure;
			decoderSettings.StopSize = settings.StopSize;
			decoderSettings.IgnoreButtonFinger = settings.IgnoreButtonFinger ? TRUE : FALSE;
			decoderSettings.IgnoreNearFingers = settings.IgnoreNearFingers ? TRUE : FALSE;
			decoderSettings.PalmRejection = settings.PalmRejection ? TRUE : FALSE;
			decoderSettings.InvertMovement = settings.InvertMovement ? TRUE : FALSE;

			AmtPtpMt2DecodeContacts(
				mt_report->Fingers,
				raw_n,
				&bounds,
				&decoderSettings,
				&DeviceContext->PrevPtpReportAux1,
				&DeviceContext->PrevPtpReportAux2,
				DeviceContext->PrevIsButtonClicked,
				&PtpReport,
				&releasedSlots
			);
		}

		// Track physical button state for IgnoreButtonFinger before three-finger drag synthesis.
		DeviceContext->PrevIsButtonClicked = PtpReport.IsButtonClicked;

		WdfWaitLockRelease(DeviceContext->InputStateLock);

		if (isSurfaceReportOn) {
			for (k = 0; k < releasedSlots.Count; k++) {
				UINT32 releasedId = releasedSlots.ReleasedIds[k];
				TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_INPUT, "%!FUNC! Slot %lu absent from frame, releasing pointer-lock entry (Id 0x%08lx)", (ULONG)(releasedId & 0xF), (ULONG)releasedId);
			}

#ifdef INPUT_CONTENT_TRACE
			TraceEvents(
				TRACE_LEVEL_INFORMATION,
				TRACE_DRIVER,
				"%!FUNC! with %llu points.",
				(size_t)PtpReport.ContactCount
			);
#endif

#ifdef INPUT_CONTENT_TRACE
			for (size_t i = 0; i < PtpReport.ContactCount; i++) {
				const struct TRACKPAD_FINGER_TYPE5* f = &mt_report->Fingers[i];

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
			}
#endif
		}
	}

	// Run shared three-finger drag state machine and drain pending releases
	// under ThreeFingerDragLock for all MT2 reports (including when Surface=0).
	{
		TFD_CONFIG tfdConfig;
		TFD_INPUT_FRAME tfdInput;
		TFD_ACTION tfdAction;
		BOOLEAN deferFrame = FALSE;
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

			tfdConfig.Enabled = settings.ThreeFingerDrag ? TFD_TRUE : TFD_FALSE;
			tfdConfig.ReleaseDelayMs = settings.ThreeFingerDragReleaseDelayMs;
			tfdConfig.MaxX = (TFD_U16)(DeviceContext->DeviceInfo->x.max - DeviceContext->DeviceInfo->x.min);
			tfdConfig.MaxY = (TFD_U16)(DeviceContext->DeviceInfo->y.max - DeviceContext->DeviceInfo->y.min);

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
		}

		WdfWaitLockAcquire(DeviceContext->ThreeFingerDragLock, NULL);
		if (TfdIsReleaseInProgress(&DeviceContext->ThreeFingerDragState) ||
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
					if (DeviceContext->ThreeFingerDragTimer != NULL) {
						if (tfdAction.TimerAction == TFD_TIMER_STOP) {
							WdfTimerStop(DeviceContext->ThreeFingerDragTimer, FALSE);
						} else if (tfdAction.TimerAction == TFD_TIMER_START) {
							WdfTimerStart(DeviceContext->ThreeFingerDragTimer, WDF_REL_TIMEOUT_IN_MS(tfdAction.TimerDelayMs));
						}
					}
				}
			}
		}
		WdfWaitLockRelease(DeviceContext->ThreeFingerDragLock);

		if (deferFrame) {
			Status = WdfRequestRequeue(Request);
			if (!NT_SUCCESS(Status)) {
				WdfRequestComplete(Request, Status);
			}
			Request = NULL;
			goto exit;
		} else if (deliverPendingNow) {
			BOOLEAN delivered = AmtPtpCompleteButtonUpRequest(Request, pendingScanTime);
			Request = NULL;
			WdfWaitLockAcquire(DeviceContext->ThreeFingerDragLock, NULL);
			TfdFinishPendingReleaseDelivery(
				&DeviceContext->ThreeFingerDragState,
				delivered ? TFD_TRUE : TFD_FALSE,
				pendingScanTime
			);
			WdfWaitLockRelease(DeviceContext->ThreeFingerDragLock);
			if (!delivered) {
				AmtPtpTryDeliverPendingRelease(DeviceContext);
			}
			goto exit;
		} else if (deliverFollowUpNow) {
			BOOLEAN delivered = AmtPtpCompleteSynthReportRequest(Request, &pendingFollowUpReport, pendingScanTime);
			Request = NULL;
			WdfWaitLockAcquire(DeviceContext->ThreeFingerDragLock, NULL);
			TfdFinishPendingFollowUpDelivery(
				&DeviceContext->ThreeFingerDragState,
				delivered ? TFD_TRUE : TFD_FALSE,
				&pendingFollowUpReport,
				pendingScanTime
			);
			WdfWaitLockRelease(DeviceContext->ThreeFingerDragLock);
			if (!delivered) {
				AmtPtpTryDeliverPendingRelease(DeviceContext);
			}
			goto exit;
		} else if (surfaceSuppressed) {
			// Surface reporting was turned off (and three-finger drag reset)
			// after this frame sampled IsSurfaceReportOn. Suppress decoded
			// contacts so this pre-switch frame neither emits stale contacts
			// nor re-arms three-finger drag.
			RtlZeroMemory(PtpReport.Contacts, sizeof(PtpReport.Contacts));
			PtpReport.ContactCount = 0;
			if (buttonSuppressed) {
				PtpReport.IsButtonClicked = 0;
			}
		} else if (tfdAction.ReportAction == TFD_ACTION_OVERRIDE_REPORT) {
			UCHAR c;
			UCHAR count = tfdAction.Report.ContactCount;
			if (count > PTP_MAX_CONTACT_POINTS) {
				count = PTP_MAX_CONTACT_POINTS;
			}
			RtlZeroMemory(PtpReport.Contacts, sizeof(PtpReport.Contacts));
			PtpReport.ContactCount = count;
			PtpReport.IsButtonClicked = tfdAction.Report.IsButtonClicked;
			PtpReport.MechanicalForce = tfdAction.Report.MechanicalForce;
			for (c = 0; c < count; c++) {
				PtpReport.Contacts[c].ContactID = tfdAction.Report.Contacts[c].ContactId;
				PtpReport.Contacts[c].TipSwitch = tfdAction.Report.Contacts[c].TipSwitch;
				PtpReport.Contacts[c].Confidence = tfdAction.Report.Contacts[c].Confidence;
				PtpReport.Contacts[c].X = tfdAction.Report.Contacts[c].X;
				PtpReport.Contacts[c].Y = tfdAction.Report.Contacts[c].Y;
				PtpReport.Contacts[c].Width = tfdAction.Report.Contacts[c].Width;
				PtpReport.Contacts[c].Height = tfdAction.Report.Contacts[c].Height;
				PtpReport.Contacts[c].Pressure = tfdAction.Report.Contacts[c].Pressure;
			}
		} else if (buttonSuppressed) {
			// Physical button reporting was turned off after this frame sampled
			// IsButtonReportOn (including frames started in button-only mode).
			PtpReport.IsButtonClicked = 0;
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
		WdfRequestComplete(Request, Status);
		Request = NULL;
		if (syntheticDownInFlight) {
			AmtPtpFinishSyntheticDown(DeviceContext);
		}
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
	Request = NULL;

	if (syntheticDownInFlight) {
		AmtPtpFinishSyntheticDown(DeviceContext);
	}

exit:
	if (Request != NULL) {
		WdfRequestComplete(
			Request,
			Status
		);
	}
	TraceEvents(
		TRACE_LEVEL_VERBOSE, 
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
