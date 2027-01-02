// Hid.c: HID specific routines

#include <Driver.h>
#include "Hid.tmh"

// DEFAULT_PTP_HQA_BLOB is a comma-separated list of byte literals. Materialize it once
// so the whole blob can be copied into the feature report. Assigning the macro to the
// first array element only stores the first byte (comma operator) and leaves the rest
// of the 256-byte report untouched.
static const UCHAR PtpHqaCertificationBlob[] = { DEFAULT_PTP_HQA_BLOB };
C_ASSERT(sizeof(PtpHqaCertificationBlob) == RTL_FIELD_SIZE(PTP_DEVICE_HQA_CERTIFICATION_REPORT, CertificationBlob));

static UCHAR
PtpFilterGetCurrentHapticsIntensity(
	_In_ WDFDEVICE Device,
	_In_ PDEVICE_CONTEXT DeviceContext
)
{
	WDFDRIVER driver = WdfDeviceGetDriver(Device);
	PDRIVER_CONTEXT driverContext = (driver != NULL) ? PtpFilterDriverGetContext(driver) : NULL;
	ULONG feedbackClick = 0;
	ULONG lastSynced = (ULONG)InterlockedCompareExchange(&DeviceContext->HapticsLastSyncedFeedbackClick, 0, 0);
	LONG storedIntensity = InterlockedCompareExchange(&DeviceContext->HapticsIntensity, 0, 0);

	if (driverContext != NULL) {
		PtpFilterReadHapticSettings(driverContext, &feedbackClick, NULL);
		if (feedbackClick != lastSynced) {
			return AmtPtpHapticsIntensityFromFeedback(feedbackClick);
		}
	}

	if (storedIntensity < (LONG)HAPTICS_INTENSITY_MIN) {
		return (UCHAR)HAPTICS_INTENSITY_MIN;
	}
	if (storedIntensity > (LONG)HAPTICS_INTENSITY_MAX) {
		return (UCHAR)HAPTICS_INTENSITY_MAX;
	}
	return (UCHAR)storedIntensity;
}

static USHORT
PtpFilterGetCurrentAutoTrigger(
	_In_ PDEVICE_CONTEXT DeviceContext
)
{
	LONG autoTrigger = InterlockedCompareExchange(&DeviceContext->HapticsAutoTrigger, 0, 0);
	if (autoTrigger == 0) {
		return (USHORT)HAPTICS_WAVEFORM_CLICK;
	}
	return (USHORT)autoTrigger;
}

static VOID
PtpFilterApplyHapticsState(
	_In_ WDFDEVICE Device,
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ USHORT AutoTrigger,
	_In_ UCHAR Intensity
)
{
	WDFDRIVER driver = WdfDeviceGetDriver(Device);
	PDRIVER_CONTEXT driverContext = (driver != NULL) ? PtpFilterDriverGetContext(driver) : NULL;
	ULONG feedbackClick = MT2_FEEDBACK_CLICK_SILENT;
	ULONG feedbackRelease = MT2_FEEDBACK_RELEASE_SILENT;

	if (AutoTrigger != HAPTICS_WAVEFORM_NONE && Intensity > 0) {
		AmtPtpHapticsFeedbackFromIntensity(Intensity, &feedbackClick, &feedbackRelease);
	}

	InterlockedExchange(&DeviceContext->HapticsLastSyncedFeedbackClick, (LONG)feedbackClick);

	if (driverContext != NULL) {
		PtpFilterPublishHapticSettings(driverContext, feedbackClick, feedbackRelease);
	}

	PtpFilterScheduleHapticFeedbackApply(Device, TRUE);
}

NTSTATUS
PtpFilterGetHidDescriptor(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
)
{

	NTSTATUS        status = STATUS_SUCCESS;
	PDEVICE_CONTEXT deviceContext;
	size_t			hidDescriptorSize = 0;
	WDFMEMORY       requestMemory;
	PHID_DESCRIPTOR pSelectedHidDescriptor = NULL;

	TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Entry");
	deviceContext = PtpFilterGetContext(Device);

	status = WdfRequestRetrieveOutputMemory(Request, &requestMemory);
	if (!NT_SUCCESS(status)) {
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! WdfRequestRetrieveOutputBuffer failed with %!STATUS!", status);
		goto exit;
	}

	switch (deviceContext->ProductID) {
		case HID_PID_MAGIC_TRACKPAD_2:
		case HID_PID_MAGIC_TRACKPAD_2_USBC:
		{
			TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Request HID Report Descriptor for Apple Magic Trackpad 2 Family");
			hidDescriptorSize = PtpDefaultHidDescriptorMagicTrackpad2.bLength;
			pSelectedHidDescriptor = &PtpDefaultHidDescriptorMagicTrackpad2;
			break;
		}
	}

	if (pSelectedHidDescriptor != NULL && hidDescriptorSize > 0) {
		status = WdfMemoryCopyFromBuffer(requestMemory, 0, (PVOID)pSelectedHidDescriptor, hidDescriptorSize);
		if (!NT_SUCCESS(status)) {
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! WdfMemoryCopyFromBuffer failed with %!STATUS!", status);
			goto exit;
		}

		WdfRequestSetInformation(Request, hidDescriptorSize);
	}
	else {
		TraceEvents(TRACE_LEVEL_WARNING, TRACE_HID, "%!FUNC! Device HID registry is not found");
		status = STATUS_NOT_SUPPORTED;
		goto exit;
	}

exit:
	TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Exit");
	return status;
}

NTSTATUS
PtpFilterGetDeviceAttribs(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
)
{

	NTSTATUS               status = STATUS_SUCCESS;
	PDEVICE_CONTEXT        deviceContext;
	PHID_DEVICE_ATTRIBUTES pDeviceAttributes = NULL;

	TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Entry");
	deviceContext = PtpFilterGetContext(Device);

	status = WdfRequestRetrieveOutputBuffer(Request, sizeof(HID_DEVICE_ATTRIBUTES), &pDeviceAttributes, NULL);
	if (!NT_SUCCESS(status)) {
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! WdfRequestRetrieveOutputBuffer failed with %!STATUS!", status);
		goto exit;
	}

	pDeviceAttributes->Size = sizeof(HID_DEVICE_ATTRIBUTES);
	// Okay here's one thing: we cannot report the real ID here, otherwise there's will be some great conflict with the USB/BT driver.
	// Therefore Vendor ID is changed to a hardcoded number
	pDeviceAttributes->ProductID = deviceContext->ProductID;
	pDeviceAttributes->VendorID = DEVICE_VID;
	pDeviceAttributes->VersionNumber = DEVICE_VERSION;
	WdfRequestSetInformation(Request, sizeof(HID_DEVICE_ATTRIBUTES));

exit:
	TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Exit");
	return status;
}

NTSTATUS
PtpFilterGetReportDescriptor(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
)
{

	NTSTATUS               status = STATUS_SUCCESS;
	PDEVICE_CONTEXT        deviceContext;
	size_t			       hidDescriptorSize = 0;
	WDFMEMORY              requestMemory;
	PHID_REPORT_DESCRIPTOR selectedHidDescriptor = NULL;

	TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Entry");
	deviceContext = PtpFilterGetContext(Device);

	status = WdfRequestRetrieveOutputMemory(Request, &requestMemory);
	if (!NT_SUCCESS(status)) {
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! WdfRequestRetrieveOutputBuffer failed with %!STATUS!", status);
		goto exit;
	}

	switch (deviceContext->ProductID) {
		case HID_PID_MAGIC_TRACKPAD_2:
		case HID_PID_MAGIC_TRACKPAD_2_USBC:
		{
			hidDescriptorSize = PtpDefaultHidDescriptorMagicTrackpad2.DescriptorList[0].wReportLength;
			selectedHidDescriptor = PtpReportDescriptorMagicTrackpad2;
			break;
		}
	}

	if (selectedHidDescriptor != NULL && hidDescriptorSize > 0) {
		status = WdfMemoryCopyFromBuffer(requestMemory, 0, (PVOID)selectedHidDescriptor, hidDescriptorSize);
		if (!NT_SUCCESS(status)) {
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! WdfMemoryCopyFromBuffer failed with %!STATUS!", status);
			goto exit;
		}

		WdfRequestSetInformation(Request, hidDescriptorSize);
	}
	else {
		TraceEvents(TRACE_LEVEL_WARNING, TRACE_HID, "%!FUNC! Device HID registry is not found");
		status = STATUS_NOT_SUPPORTED;
		goto exit;
	}

exit:
	TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Exit");
	return status;
}

NTSTATUS
PtpFilterGetStrings(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request,
	_Out_ BOOLEAN* Pending
)
{
	NTSTATUS status = STATUS_SUCCESS;
	PDEVICE_CONTEXT deviceContext;
	BOOLEAN requestSent;
	WDF_REQUEST_SEND_OPTIONS sendOptions;

	TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Entry");
	deviceContext = PtpFilterGetContext(Device);

	// Forward the IRP to our upstream IO target
	// We don't really care about the content
	WdfRequestFormatRequestUsingCurrentType(Request);
	WDF_REQUEST_SEND_OPTIONS_INIT(&sendOptions, WDF_REQUEST_SEND_OPTION_SEND_AND_FORGET);

	// This IOCTL is METHOD_NEITHER, so we just send it without IRP modification
	requestSent = WdfRequestSend(Request, deviceContext->HidIoTarget, &sendOptions);
	*Pending = TRUE;

	if (!requestSent)
	{
		status = WdfRequestGetStatus(Request);
		*Pending = FALSE;
	}

	TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Exit");
	return status;
}

NTSTATUS
PtpFilterGetHidFeatures(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
)
{
	NTSTATUS status = STATUS_SUCCESS;
	PDEVICE_CONTEXT deviceContext;
	
	WDF_REQUEST_PARAMETERS requestParameters;
	size_t reportSize;
	PHID_XFER_PACKET hidContent;

	TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Entry");
	deviceContext = PtpFilterGetContext(Device);

	WDF_REQUEST_PARAMETERS_INIT(&requestParameters);
	WdfRequestGetParameters(Request, &requestParameters);
	if (requestParameters.Parameters.DeviceIoControl.OutputBufferLength < sizeof(HID_XFER_PACKET))
	{
		status = STATUS_BUFFER_TOO_SMALL;
		goto exit;
	}

	hidContent = (PHID_XFER_PACKET)WdfRequestWdmGetIrp(Request)->UserBuffer;
	if (hidContent == NULL)
	{
		status = STATUS_INVALID_DEVICE_REQUEST;
		goto exit;
	}

	if (hidContent->reportBuffer == NULL)
	{
		status = STATUS_INVALID_PARAMETER;
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! Report buffer is NULL");
		goto exit;
	}

	switch (hidContent->reportId)
	{
	case REPORTID_DEVICE_CAPS:
	{
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Report REPORTID_DEVICE_CAPS is requested");

		// Size sanity check
		reportSize = sizeof(PTP_DEVICE_CAPS_FEATURE_REPORT);
		if (hidContent->reportBufferLen < reportSize) {
			status = STATUS_INVALID_BUFFER_SIZE;
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! Report buffer is too small");
			goto exit;
		}

		PPTP_DEVICE_CAPS_FEATURE_REPORT capsReport = (PPTP_DEVICE_CAPS_FEATURE_REPORT)hidContent->reportBuffer;
		capsReport->MaximumContactPoints = PTP_MAX_CONTACT_POINTS;
		capsReport->ButtonType = PTP_BUTTON_TYPE_PRESSURE_PAD;
		capsReport->ReportID = REPORTID_DEVICE_CAPS;
		WdfRequestSetInformation(Request, reportSize);

		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Report REPORTID_DEVICE_CAPS has maximum contact points of %d", capsReport->MaximumContactPoints);
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Report REPORTID_DEVICE_CAPS has touchpad type %d", capsReport->ButtonType);
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Report REPORTID_DEVICE_CAPS is fulfilled");
		break;
	}
	case REPORTID_PTPHQA:
	{
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Report REPORTID_PTPHQA is requested");

		// Size sanity check
		reportSize = sizeof(PTP_DEVICE_HQA_CERTIFICATION_REPORT);
		if (hidContent->reportBufferLen < reportSize)
		{
			status = STATUS_INVALID_BUFFER_SIZE;
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! Report buffer is too small.");
			goto exit;
		}

		PPTP_DEVICE_HQA_CERTIFICATION_REPORT certReport = (PPTP_DEVICE_HQA_CERTIFICATION_REPORT)hidContent->reportBuffer;
		RtlCopyMemory(certReport->CertificationBlob, PtpHqaCertificationBlob, sizeof(certReport->CertificationBlob));
		certReport->ReportID = REPORTID_PTPHQA;
		WdfRequestSetInformation(Request, reportSize);

		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Report REPORTID_PTPHQA is fulfilled");
		break;
	}
	case REPORTID_BUTTON_PRESS_THRESHOLD:
	{
		reportSize = sizeof(PTP_BUTTON_PRESS_THRESHOLD_REPORT);
		if (hidContent->reportBufferLen < reportSize)
		{
			status = STATUS_INVALID_BUFFER_SIZE;
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! Report buffer is too small");
			goto exit;
		}

		PPTP_BUTTON_PRESS_THRESHOLD_REPORT threshReport = (PPTP_BUTTON_PRESS_THRESHOLD_REPORT)hidContent->reportBuffer;
		LONG threshold = InterlockedCompareExchange(&deviceContext->ButtonPressThreshold, 0, 0);
		if (threshold < 0) {
			threshold = 0;
		}
		else if (threshold > (LONG)HAPTICS_THRESHOLD_MAX) {
			threshold = (LONG)HAPTICS_THRESHOLD_MAX;
		}

		threshReport->ReportID = REPORTID_BUTTON_PRESS_THRESHOLD;
		threshReport->Threshold = (UCHAR)threshold;
		WdfRequestSetInformation(Request, reportSize);
		break;
	}
	case REPORTID_HAPTICS_WAVEFORM_LIST:
	{
		reportSize = sizeof(PTP_HAPTICS_WAVEFORM_LIST_REPORT);
		if (hidContent->reportBufferLen < reportSize)
		{
			status = STATUS_INVALID_BUFFER_SIZE;
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! Report buffer is too small");
			goto exit;
		}

		PPTP_HAPTICS_WAVEFORM_LIST_REPORT listReport = (PPTP_HAPTICS_WAVEFORM_LIST_REPORT)hidContent->reportBuffer;
		listReport->ReportID = REPORTID_HAPTICS_WAVEFORM_LIST;
		AmtPtpHapticsFillWaveformList(listReport->Waveforms);
		WdfRequestSetInformation(Request, reportSize);
		break;
	}
	case REPORTID_HAPTICS_DURATION_LIST:
	{
		reportSize = sizeof(PTP_HAPTICS_DURATION_LIST_REPORT);
		if (hidContent->reportBufferLen < reportSize)
		{
			status = STATUS_INVALID_BUFFER_SIZE;
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! Report buffer is too small");
			goto exit;
		}

		PPTP_HAPTICS_DURATION_LIST_REPORT durReport = (PPTP_HAPTICS_DURATION_LIST_REPORT)hidContent->reportBuffer;
		durReport->ReportID = REPORTID_HAPTICS_DURATION_LIST;
		AmtPtpHapticsFillDurationList(durReport->Durations);
		WdfRequestSetInformation(Request, reportSize);
		break;
	}
	case REPORTID_HAPTICS_AUTO_TRIGGER:
	{
		reportSize = sizeof(PTP_HAPTICS_AUTO_TRIGGER_REPORT);
		if (hidContent->reportBufferLen < reportSize)
		{
			status = STATUS_INVALID_BUFFER_SIZE;
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! Report buffer is too small");
			goto exit;
		}

		PPTP_HAPTICS_AUTO_TRIGGER_REPORT autoReport = (PPTP_HAPTICS_AUTO_TRIGGER_REPORT)hidContent->reportBuffer;
		autoReport->ReportID = REPORTID_HAPTICS_AUTO_TRIGGER;
		autoReport->Waveform = PtpFilterGetCurrentAutoTrigger(deviceContext);
		WdfRequestSetInformation(Request, reportSize);
		break;
	}
	case REPORTID_HAPTICS_INTENSITY:
	{
		reportSize = sizeof(PTP_HAPTICS_INTENSITY_REPORT);
		if (hidContent->reportBufferLen < reportSize)
		{
			status = STATUS_INVALID_BUFFER_SIZE;
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! Report buffer is too small");
			goto exit;
		}

		PPTP_HAPTICS_INTENSITY_REPORT intensityReport = (PPTP_HAPTICS_INTENSITY_REPORT)hidContent->reportBuffer;
		intensityReport->ReportID = REPORTID_HAPTICS_INTENSITY;
		intensityReport->Intensity = PtpFilterGetCurrentHapticsIntensity(Device, deviceContext);
		WdfRequestSetInformation(Request, reportSize);
		break;
	}
	default:
	{
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Unsupported type %d is requested", hidContent->reportId);
		status = STATUS_NOT_SUPPORTED;
		goto exit;
	}
	}

exit:
	TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Exit");
	return status;
}

NTSTATUS
PtpFilterSetHidFeatures(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
)
{
	NTSTATUS status = STATUS_SUCCESS;
	PDEVICE_CONTEXT deviceContext;
	PHID_XFER_PACKET hidPacket;
	WDF_REQUEST_PARAMETERS requestParameters;

	TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Entry");
	deviceContext = PtpFilterGetContext(Device);

	WDF_REQUEST_PARAMETERS_INIT(&requestParameters);
	WdfRequestGetParameters(Request, &requestParameters);
	if (requestParameters.Parameters.DeviceIoControl.InputBufferLength < sizeof(HID_XFER_PACKET))
	{
		status = STATUS_BUFFER_TOO_SMALL;
		goto exit;
	}

	hidPacket = (PHID_XFER_PACKET)WdfRequestWdmGetIrp(Request)->UserBuffer;
	if (hidPacket == NULL)
	{
		status = STATUS_INVALID_DEVICE_REQUEST;
		goto exit;
	}

	if (hidPacket->reportBuffer == NULL)
	{
		status = STATUS_INVALID_PARAMETER;
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! Report buffer is NULL");
		goto exit;
	}

	switch (hidPacket->reportId)
	{
	case REPORTID_REPORTMODE:
	{
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Report REPORTID_REPORTMODE is requested");

		if (hidPacket->reportBufferLen < sizeof(PTP_DEVICE_INPUT_MODE_REPORT))
		{
			status = STATUS_INVALID_BUFFER_SIZE;
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! Report buffer is too small");
			goto exit;
		}

		PPTP_DEVICE_INPUT_MODE_REPORT DeviceInputMode = (PPTP_DEVICE_INPUT_MODE_REPORT)hidPacket->reportBuffer;
		switch (DeviceInputMode->Mode)
		{
		case PTP_COLLECTION_MOUSE:
		{
			TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Report REPORTID_REPORTMODE requested Mouse Input");
			break;
		}
		case PTP_COLLECTION_WINDOWS:
		{
			TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Report REPORTID_REPORTMODE requested Windows PTP Input");
			break;
		}
		}

		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Report REPORTID_REPORTMODE is fulfilled");
		break;
	}
	case REPORTID_FUNCSWITCH:
	{
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Report REPORTID_FUNCSWITCH is requested");

		if (hidPacket->reportBufferLen < sizeof(PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT))
		{
			status = STATUS_INVALID_BUFFER_SIZE;
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! Report buffer is too small");
			goto exit;
		}

		PPTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT InputSelection = (PPTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT)hidPacket->reportBuffer;
		BOOLEAN buttonReportOn = InputSelection->ButtonReport ? TRUE : FALSE;
		BOOLEAN surfaceReportOn = InputSelection->SurfaceReport ? TRUE : FALSE;

		InterlockedExchange(&deviceContext->IsButtonReportOn, buttonReportOn ? TRUE : FALSE);
		if (!buttonReportOn)
		{
			InterlockedIncrement(&deviceContext->ButtonReportGeneration);
		}
		InterlockedExchange(&deviceContext->IsSurfaceReportOn, surfaceReportOn ? TRUE : FALSE);
		if (!surfaceReportOn)
		{
			InterlockedIncrement(&deviceContext->SurfaceReportGeneration);
			PtpFilterResetThreeFingerDrag(Device);
		}

		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Report REPORTID_FUNCSWITCH requested Button = %d, Surface = %d",
			InputSelection->ButtonReport, InputSelection->SurfaceReport);
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Report REPORTID_FUNCSWITCH is fulfilled");
		break;
	}
	case REPORTID_BUTTON_PRESS_THRESHOLD:
	{
		if (hidPacket->reportBufferLen < sizeof(PTP_BUTTON_PRESS_THRESHOLD_REPORT))
		{
			status = STATUS_INVALID_BUFFER_SIZE;
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! Report buffer is too small");
			goto exit;
		}

		PPTP_BUTTON_PRESS_THRESHOLD_REPORT threshReport = (PPTP_BUTTON_PRESS_THRESHOLD_REPORT)hidPacket->reportBuffer;
		UCHAR threshold = threshReport->Threshold;
		if (threshold > HAPTICS_THRESHOLD_MAX) {
			threshold = (UCHAR)HAPTICS_THRESHOLD_MAX;
		}
		InterlockedExchange(&deviceContext->ButtonPressThreshold, (LONG)threshold);
		break;
	}
	case REPORTID_HAPTICS_AUTO_TRIGGER:
	{
		if (hidPacket->reportBufferLen < sizeof(PTP_HAPTICS_AUTO_TRIGGER_REPORT))
		{
			status = STATUS_INVALID_BUFFER_SIZE;
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! Report buffer is too small");
			goto exit;
		}

		PPTP_HAPTICS_AUTO_TRIGGER_REPORT autoReport = (PPTP_HAPTICS_AUTO_TRIGGER_REPORT)hidPacket->reportBuffer;
		if (!AmtPtpHapticsIsValidAutoTrigger(autoReport->Waveform))
		{
			status = STATUS_INVALID_PARAMETER;
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! Unsupported auto trigger waveform 0x%04x", autoReport->Waveform);
			goto exit;
		}

		UCHAR intensity = PtpFilterGetCurrentHapticsIntensity(Device, deviceContext);
		InterlockedExchange(&deviceContext->HapticsAutoTrigger, (LONG)autoReport->Waveform);
		PtpFilterApplyHapticsState(Device, deviceContext, autoReport->Waveform, intensity);
		break;
	}
	case REPORTID_HAPTICS_INTENSITY:
	{
		if (hidPacket->reportBufferLen < sizeof(PTP_HAPTICS_INTENSITY_REPORT))
		{
			status = STATUS_INVALID_BUFFER_SIZE;
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! Report buffer is too small");
			goto exit;
		}

		PPTP_HAPTICS_INTENSITY_REPORT intensityReport = (PPTP_HAPTICS_INTENSITY_REPORT)hidPacket->reportBuffer;
		UCHAR intensity = intensityReport->Intensity;
		if (intensity > HAPTICS_INTENSITY_MAX) {
			intensity = (UCHAR)HAPTICS_INTENSITY_MAX;
		}

		USHORT autoTrigger = PtpFilterGetCurrentAutoTrigger(deviceContext);
		InterlockedExchange(&deviceContext->HapticsIntensity, (LONG)intensity);
		PtpFilterApplyHapticsState(Device, deviceContext, autoTrigger, intensity);
		break;
	}
	default:
	{
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Unsupported type %d is requested", hidPacket->reportId);
		status = STATUS_NOT_SUPPORTED;
		goto exit;
	}
	}

exit:
	TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Exit");
	return status;
}

NTSTATUS
PtpFilterWriteReport(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
)
{
	NTSTATUS status = STATUS_SUCCESS;
	PDEVICE_CONTEXT deviceContext;
	PHID_XFER_PACKET hidPacket;
	WDF_REQUEST_PARAMETERS requestParameters;

	TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Entry");
	deviceContext = PtpFilterGetContext(Device);

	WDF_REQUEST_PARAMETERS_INIT(&requestParameters);
	WdfRequestGetParameters(Request, &requestParameters);
	if (requestParameters.Parameters.DeviceIoControl.InputBufferLength < sizeof(HID_XFER_PACKET))
	{
		status = STATUS_BUFFER_TOO_SMALL;
		goto exit;
	}

	hidPacket = (PHID_XFER_PACKET)WdfRequestWdmGetIrp(Request)->UserBuffer;
	if (hidPacket == NULL)
	{
		status = STATUS_INVALID_DEVICE_REQUEST;
		goto exit;
	}

	if (hidPacket->reportBuffer == NULL)
	{
		status = STATUS_INVALID_PARAMETER;
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! Report buffer is NULL");
		goto exit;
	}

	switch (hidPacket->reportId)
	{
	case REPORTID_HAPTICS_MANUAL_TRIGGER:
	{
		PPTP_HAPTICS_MANUAL_TRIGGER_REPORT manualReport;
		UCHAR deviceIntensity;
		UCHAR reqIntensity;
		UCHAR effectiveIntensity;
		ULONG feedback = 0;

		if (hidPacket->reportBufferLen < sizeof(PTP_HAPTICS_MANUAL_TRIGGER_REPORT))
		{
			status = STATUS_INVALID_BUFFER_SIZE;
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_HID, "%!FUNC! Report buffer is too small");
			goto exit;
		}

		manualReport = (PPTP_HAPTICS_MANUAL_TRIGGER_REPORT)hidPacket->reportBuffer;
		deviceIntensity = PtpFilterGetCurrentHapticsIntensity(Device, deviceContext);
		reqIntensity = manualReport->Intensity;
		if (reqIntensity > HAPTICS_INTENSITY_MAX) {
			reqIntensity = (UCHAR)HAPTICS_INTENSITY_MAX;
		}

		if (reqIntensity == 0 || deviceIntensity == 0) {
			effectiveIntensity = 0;
		}
		else {
			ULONG scaled = ((ULONG)reqIntensity * (ULONG)deviceIntensity + 50UL) / 100UL;
			effectiveIntensity = (UCHAR)(scaled > 0 ? scaled : 1UL);
		}

		if (!AmtPtpHapticsWaveformToFeedback(manualReport->Waveform, effectiveIntensity, &feedback))
		{
			status = STATUS_NOT_SUPPORTED;
			TraceEvents(TRACE_LEVEL_WARNING, TRACE_HID, "%!FUNC! Unsupported manual trigger waveform 0x%04x", manualReport->Waveform);
			goto exit;
		}

		if (feedback != 0) {
			status = PtpFilterScheduleManualTrigger(Device, feedback);
		}
		if (NT_SUCCESS(status)) {
			WdfRequestSetInformation(Request, sizeof(PTP_HAPTICS_MANUAL_TRIGGER_REPORT));
		}
		break;
	}
	default:
	{
		TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Unsupported output report %d", hidPacket->reportId);
		status = STATUS_NOT_SUPPORTED;
		goto exit;
	}
	}

exit:
	TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_HID, "%!FUNC! Exit");
	return status;
}
