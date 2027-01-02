// Device.c: Device-specific D0<->D3 handler and other misc procedures

#include <Driver.h>
#include "Device.tmh"

#ifdef ALLOC_PRAGMA
#pragma alloc_text (PAGE, PtpFilterCreateDevice)
#endif

VOID
PtpFilterEvtDeviceContextCleanup(
    _In_ WDFOBJECT DeviceObject
)
{
	WDFDRIVER driver;
	PDRIVER_CONTEXT driverContext;
	BOOLEAN deleteControlDevices = FALSE;
	
    PAGED_CODE();
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DRIVER, "%!FUNC! Cleanup");

	PtpFilterHapticTrackpadRemoved((WDFDEVICE)DeviceObject);

	// Delete the control and read-only battery devices via PtpFilterDeleteControlDevice
	// (which detaches both under HapticLock and deletes them outside HapticLock).
	driver = WdfDeviceGetDriver((WDFDEVICE)DeviceObject);
	driverContext = PtpFilterDriverGetContext(driver);
	WdfWaitLockAcquire(driverContext->HapticLock, NULL);
	if (driverContext->CDFirstDevice == (WDFDEVICE)DeviceObject) {
		driverContext->CDFirstDevice = NULL;
		deleteControlDevices = TRUE;
	}
	WdfWaitLockRelease(driverContext->HapticLock);

	if (deleteControlDevices) {
		PtpFilterDeleteControlDevice((WDFOBJECT)driver);
	}
}

NTSTATUS
PtpFilterCreateDevice(
    _Inout_ PWDFDEVICE_INIT DeviceInit,
	_In_ WDFDRIVER Driver
)
{
    WDF_OBJECT_ATTRIBUTES deviceAttributes;
    WDF_PNPPOWER_EVENT_CALLBACKS pnpPowerCallbacks;
    WDF_TIMER_CONFIG timerConfig;
    WDFDEVICE device;
    PDEVICE_CONTEXT deviceContext;
	PDRIVER_CONTEXT driverContext;
    NTSTATUS status;

    PAGED_CODE();
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Entry");

    // Initialize Power Callback
    WDF_PNPPOWER_EVENT_CALLBACKS_INIT(&pnpPowerCallbacks);
    pnpPowerCallbacks.EvtDevicePrepareHardware = PtpFilterPrepareHardware;
    pnpPowerCallbacks.EvtDeviceD0Entry = PtpFilterDeviceD0Entry;
    pnpPowerCallbacks.EvtDeviceD0Exit = PtpFilterDeviceD0Exit;
    pnpPowerCallbacks.EvtDeviceSelfManagedIoInit = PtpFilterSelfManagedIoInit;
    pnpPowerCallbacks.EvtDeviceSelfManagedIoRestart = PtpFilterSelfManagedIoRestart;
    pnpPowerCallbacks.EvtDeviceSelfManagedIoSuspend = PtpFilterSelfManagedIoSuspend;
    pnpPowerCallbacks.EvtDeviceSelfManagedIoCleanup = PtpFilterSelfManagedIoCleanup;
    WdfDeviceInitSetPnpPowerEventCallbacks(DeviceInit, &pnpPowerCallbacks);

    // Create WDF device object
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&deviceAttributes, DEVICE_CONTEXT);
	deviceAttributes.EvtCleanupCallback = PtpFilterEvtDeviceContextCleanup;
    status = WdfDeviceCreate(&DeviceInit, &deviceAttributes, &device);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfDeviceCreate failed: %!STATUS!", status);
        goto exit;
    }

    // Initialize context and interface. Initialize HapticRundown before HapticTrackpadAdded
    // so cleanup always sees a valid rundown reference even if creation fails below.
    deviceContext = PtpFilterGetContext(device);
    PtpFilterHapticInitRundown(deviceContext);

    // Paired with PtpFilterHapticTrackpadRemoved in the cleanup callback, which runs even if
    // the rest of this function fails.
    PtpFilterHapticTrackpadAdded(Driver);

    deviceContext->Device = device;
    deviceContext->WdmDeviceObject = WdfDeviceWdmGetDeviceObject(device);
    if (deviceContext->WdmDeviceObject == NULL) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfDeviceWdmGetDeviceObject failed");
        status = STATUS_UNSUCCESSFUL;
        goto exit;
    }

    status = WdfDeviceCreateDeviceInterface(device,&GUID_DEVICEINTERFACE_AmtPtpHidFilter, NULL);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfDeviceCreateDeviceInterface failed: %!STATUS!", status);
        goto exit;
    }
	
	// Initialize selective reporting defaults, pointer lock vars, and spin lock
	deviceContext->IsSurfaceReportOn = TRUE;
	deviceContext->IsButtonReportOn = TRUE;
	deviceContext->SurfaceReportGeneration = 0;
	deviceContext->ButtonReportGeneration = 0;
	deviceContext->PrevPtpReportAux1.Id = (UINT32)-1;
	deviceContext->PrevPtpReportAux2.Id = (UINT32)-1;
	deviceContext->InputSettingsGeneration = 0;

	WDF_OBJECT_ATTRIBUTES_INIT(&deviceAttributes);
	deviceAttributes.ParentObject = device;
	status = WdfSpinLockCreate(&deviceAttributes, &deviceContext->InputStateLock);
	if (!NT_SUCCESS(status)) {
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfSpinLockCreate (InputState) failed: %!STATUS!", status);
		goto exit;
	}

	// Initialize three-finger drag state machine, lock, and release timer
	TfdInit(&deviceContext->ThreeFingerDrag.ThreeFingerDragState);

	WDF_OBJECT_ATTRIBUTES_INIT(&deviceAttributes);
	deviceAttributes.ParentObject = device;
	status = WdfSpinLockCreate(&deviceAttributes, &deviceContext->ThreeFingerDrag.ThreeFingerDragLock);
	if (!NT_SUCCESS(status)) {
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfSpinLockCreate (ThreeFingerDrag) failed: %!STATUS!", status);
		goto exit;
	}

	WDF_TIMER_CONFIG_INIT(&timerConfig, PtpFilterThreeFingerDragTimerCallback);
	timerConfig.AutomaticSerialization = FALSE;
	WDF_OBJECT_ATTRIBUTES_INIT(&deviceAttributes);
	deviceAttributes.ParentObject = device;
	status = WdfTimerCreate(&timerConfig, &deviceAttributes, &deviceContext->ThreeFingerDrag.ThreeFingerDragTimer);
	if (!NT_SUCCESS(status)) {
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfTimerCreate (ThreeFingerDrag) failed: %!STATUS!", status);
		goto exit;
	}

    // Initialize read buffer. Parent the lookaside to the device so it goes away with
    // the device instance; a driver-parented list leaked once per reconnect.
    WDF_OBJECT_ATTRIBUTES_INIT(&deviceAttributes);
    deviceAttributes.ParentObject = device;
    status = WdfLookasideListCreate(&deviceAttributes, REPORT_BUFFER_SIZE,
        NonPagedPoolNx, WDF_NO_OBJECT_ATTRIBUTES, PTP_LIST_POOL_TAG,
        &deviceContext->HidReadBufferLookaside
    );
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfLookasideListCreate failed: %!STATUS!", status);
        goto exit;
    }

    // Initialize transport recovery subsystem
    status = PtpFilterRecoveryInitialize(device);
    if (!NT_SUCCESS(status)) {
        goto exit;
    }

    // Initialize haptic feedback subsystem
    status = PtpFilterHapticInitialize(device);
    if (!NT_SUCCESS(status)) {
        goto exit;
    }

    // Set initial state
    deviceContext->VendorID = 0;
    deviceContext->ProductID = 0;
    deviceContext->VersionNumber = 0;
    deviceContext->ThreeFingerDrag.ThreeFingerDragTimerStopping = FALSE;

    // Initialize IO queue
    status = PtpFilterIoQueueInitialize(device);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "PtpFilterIoQueueInitialize failed: %!STATUS!", status);
        goto exit;
    }
	
	// Create the control device. Only the Control Panel talks to it, so a failure here
	// is not fatal: the trackpad must keep working without the settings interface.
	driverContext = PtpFilterDriverGetContext(Driver);
	WdfWaitLockAcquire(driverContext->HapticLock, NULL);
	if (driverContext->CDFirstDevice == NULL &&
		driverContext->ControlDevice == NULL &&
		driverContext->BatteryDevice == NULL) {
		status = PtpFilterCreateControlDevice(Driver);
		if (!NT_SUCCESS(status)) {
			TraceEvents(TRACE_LEVEL_WARNING, TRACE_DRIVER, "PtpFilterCreateControlDevice failed %!STATUS!, continuing without the control device", status);
			status = STATUS_SUCCESS;
		}
		else {
			driverContext->CDFirstDevice = device;
		}
	}
	WdfWaitLockRelease(driverContext->HapticLock);

exit:
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Exit, Status = %!STATUS!", status);
    return status;
}

NTSTATUS
PtpFilterPrepareHardware(
    _In_ WDFDEVICE Device,
    _In_ WDFCMRESLIST ResourceList,
    _In_ WDFCMRESLIST ResourceListTranslated
)
{
    PDEVICE_CONTEXT deviceContext;
    NTSTATUS status = STATUS_SUCCESS;
    
    // We don't need to retrieve resources since this works as a filter now
    UNREFERENCED_PARAMETER(ResourceList);
    UNREFERENCED_PARAMETER(ResourceListTranslated);

    PAGED_CODE();
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Entry");
    deviceContext = PtpFilterGetContext(Device);

    // Initialize IDs, set to zero
    deviceContext->VendorID = 0;
    deviceContext->ProductID = 0;
    deviceContext->VersionNumber = 0;
    PtpFilterRecoveryResetForPrepareHardware(deviceContext);

    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Exit, Status = %!STATUS!", status);
    return status;
}

NTSTATUS
PtpFilterDeviceD0Entry(
    _In_ WDFDEVICE Device,
    _In_ WDF_POWER_DEVICE_STATE PreviousState
)
{
    NTSTATUS status = STATUS_SUCCESS;

    PAGED_CODE();
    UNREFERENCED_PARAMETER(Device);
    UNREFERENCED_PARAMETER(PreviousState);
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Entry");

    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Exit, Status = %!STATUS!", status);
    return status;
}

NTSTATUS
PtpFilterDeviceD0Exit(
    _In_ WDFDEVICE Device,
    _In_ WDF_POWER_DEVICE_STATE TargetState
)
{
    PDEVICE_CONTEXT deviceContext;
    NTSTATUS status = STATUS_SUCCESS;
    WDFREQUEST outstandingRequest;

    UNREFERENCED_PARAMETER(TargetState);

    PAGED_CODE();
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Entry");
    deviceContext = PtpFilterGetContext(Device);

    // Invalidate current power epoch and haptic generation, clear DeviceConfigured,
    // stop recovery timer, and flush recovery work item before cancelling queued reads.
    PtpFilterStopTransportRecovery(deviceContext, FALSE);

    // Release any active three-finger drag before cancelling queued reads so the
    // left button never sticks down across sleep or disconnect.
    PtpFilterResetThreeFingerDrag(Device);

    // Cancelling all outstanding requests
    while (NT_SUCCESS(status)) {
        status = WdfIoQueueRetrieveNextRequest(
            deviceContext->HidReadQueue,
            &outstandingRequest
        );

        if (NT_SUCCESS(status)) {
            WdfRequestComplete(outstandingRequest, STATUS_CANCELLED);
        }
    }

    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Exit, Status = %!STATUS!", STATUS_SUCCESS);
    return STATUS_SUCCESS;
}

NTSTATUS
PtpFilterSelfManagedIoInit(
    _In_ WDFDEVICE Device
)
{
    NTSTATUS status;
    PDEVICE_CONTEXT deviceContext;
    PDRIVER_CONTEXT driverContext;
    WDF_MEMORY_DESCRIPTOR hidAttributeMemoryDescriptor;
    HID_DEVICE_ATTRIBUTES deviceAttributes;

    PAGED_CODE();
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Entry");

    deviceContext = PtpFilterGetContext(Device);
    status = PtpFilterDetourWindowsHIDStack(Device);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! PtpFilterDetourWindowsHIDStack failed, Status = %!STATUS!", status);
        goto exit;
    }

    // Preallocate reusable transport read requests and buffers. Partial or zero
    // allocation is non-fatal: PtpFilterInputIssueTransportRequest falls back to
    // per-read allocation from HidReadBufferLookaside when no pooled slot is free.
    for (ULONG i = 0; i < HID_READ_REQUEST_POOL_SIZE; i++) {
        PHID_READ_REQUEST_SLOT slot = &deviceContext->HidReadRequestPool[i];
        WDF_OBJECT_ATTRIBUTES requestAttributes;
        WDF_OBJECT_ATTRIBUTES memoryAttributes;
        WDFREQUEST poolRequest = NULL;
        WDFMEMORY poolMemory = NULL;
        NTSTATUS poolStatus;

        WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&requestAttributes, WORKER_REQUEST_CONTEXT);
        requestAttributes.ParentObject = Device;
        poolStatus = WdfRequestCreate(&requestAttributes, deviceContext->HidIoTarget, &poolRequest);
        if (!NT_SUCCESS(poolStatus)) {
            TraceEvents(TRACE_LEVEL_WARNING, TRACE_DEVICE,
                "%!FUNC! WdfRequestCreate for read pool slot %lu failed, Status = %!STATUS!", i, poolStatus);
            break;
        }

        WDF_OBJECT_ATTRIBUTES_INIT(&memoryAttributes);
        memoryAttributes.ParentObject = poolRequest;
        poolStatus = WdfMemoryCreate(
            &memoryAttributes,
            NonPagedPoolNx,
            PTP_LIST_POOL_TAG,
            REPORT_BUFFER_SIZE,
            &poolMemory,
            NULL
        );
        if (!NT_SUCCESS(poolStatus)) {
            TraceEvents(TRACE_LEVEL_WARNING, TRACE_DEVICE,
                "%!FUNC! WdfMemoryCreate for read pool slot %lu failed, Status = %!STATUS!", i, poolStatus);
            WdfObjectDelete(poolRequest);
            break;
        }

        slot->Request = poolRequest;
        slot->Memory = poolMemory;
        slot->OwnerMask = HID_READ_SLOT_FREE;
    }

    // Request device attribute descriptor for self-identification.
    RtlZeroMemory(&deviceAttributes, sizeof(deviceAttributes));
    WDF_MEMORY_DESCRIPTOR_INIT_BUFFER(
        &hidAttributeMemoryDescriptor,
        (PVOID)&deviceAttributes,
        sizeof(deviceAttributes)
    );

    status = WdfIoTargetSendInternalIoctlSynchronously(
        deviceContext->HidIoTarget, NULL,
        IOCTL_HID_GET_DEVICE_ATTRIBUTES,
        NULL, &hidAttributeMemoryDescriptor, NULL, NULL);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfIoTargetSendInternalIoctlSynchronously failed, Status = %!STATUS!", status);
        goto exit;
    }

    deviceContext->VendorID = deviceAttributes.VendorID;
    deviceContext->ProductID = deviceAttributes.ProductID;
    deviceContext->VersionNumber = deviceAttributes.VersionNumber;
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Device %x:%x, Version 0x%x", deviceContext->VendorID,
        deviceContext->ProductID, deviceContext->VersionNumber);

    // Coordinate ranges (the same over USB and Bluetooth). Set here, not in
    // PtpFilterConfigureMultiTouch, because input is parsed before that has run.
    deviceContext->X.min = -3678;
    deviceContext->X.max = 3934;
    deviceContext->Y.min = -2479;
    deviceContext->Y.max = 2586;

    // Input processing also needs the settings.
    driverContext = PtpFilterDriverGetContext(WdfDeviceGetDriver(Device));
    PtpFilterReadSettings(driverContext);

    // Configure from the recovery timer, not here: this callback is on the PnP start path,
    // and after a fresh pairing the pad may never acknowledge the first SET_FEATURE, which
    // held the start (and the touch pad above it) until the Bluetooth link dropped. Allow
    // reads now: the pad may still be in multitouch mode from its previous host.
    // Activate power epoch, advance haptic generation, allow reads, and arm the initial
    // 1-second timer atomically under RecoveryLock so stale completions cannot race with
    // timer/state ownership.
    PtpFilterStartTransportRecovery(deviceContext);
    PtpFilterHapticEnable(deviceContext);

    // The HID transport is usable from here on: IOCTL_PTPFILTER_ACTUATE may send to its
    // dedicated target, which self-managed I/O suspend and cleanup can purge independently of touch reads.
    // Only publish the trackpad for haptics if its dedicated target initialized; ordinary input still works without it.
    if (NT_SUCCESS(PtpFilterHapticTargetInitialize(Device))) {
        PtpFilterHapticTrackpadStarted(Device);
    }

    PtpBatteryInitialize(Device);
    PtpBatteryStart(Device);
    PtpFilterBatteryTrackpadStarted(Device);

exit:
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Exit, Status = %!STATUS!", status);
    return status;
}

NTSTATUS
PtpFilterSelfManagedIoSuspend(
    _In_ WDFDEVICE Device
)
{
    PDEVICE_CONTEXT deviceContext;

    PAGED_CODE();
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Entry");
    deviceContext = PtpFilterGetContext(Device);

    // Unpublish and quiesce haptics (reload, deferred recovery haptics, and actuation)
    // before closing the power epoch so no feature write can span a power transition.
    PtpFilterHapticTrackpadStopped(Device);
    PtpFilterStopTransportRecovery(deviceContext, FALSE);
    PtpFilterStopThreeFingerDragTimer(deviceContext, TRUE);
    PtpFilterBatteryTrackpadStopped(Device);
    (void)PtpBatterySuspend(Device);

    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Exit, Status = %!STATUS!", STATUS_SUCCESS);
    return STATUS_SUCCESS;
}

VOID
PtpFilterSelfManagedIoCleanup(
    _In_ WDFDEVICE Device
)
{
    PDEVICE_CONTEXT deviceContext;

    PAGED_CODE();
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Entry");
    deviceContext = PtpFilterGetContext(Device);

    // Unpublish and quiesce haptics before the device and its I/O targets are deleted.
    // HapticLock is never held across haptic I/O and HapticIoTarget is purged before
    // waiting on HapticRundown, so in-flight reload/actuation cancels promptly.
    PtpFilterHapticTrackpadStopped(Device);
    // Synchronously drain recovery timer and work item before device teardown, and
    // advance PowerEpoch to even so any remaining haptic path aborts promptly.
    PtpFilterStopTransportRecovery(deviceContext, TRUE);
    PtpFilterStopThreeFingerDragTimer(deviceContext, TRUE);
    PtpFilterBatteryTrackpadStopped(Device);
    PtpBatteryCleanup(Device);
    PtpFilterHapticCleanup(deviceContext);
}

NTSTATUS
PtpFilterSelfManagedIoRestart(
    _In_ WDFDEVICE Device
)
{
    NTSTATUS status = STATUS_SUCCESS;
    PDEVICE_CONTEXT deviceContext;

    PAGED_CODE();
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Entry");
    deviceContext = PtpFilterGetContext(Device);

    // If this is first D0, it will be done in self-managed IO init.
    if (!deviceContext->IsHidIoDetourCompleted) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! HID detour should already complete here");
        status = STATUS_INVALID_STATE_TRANSITION;
        goto exit;
    }

    // As in self-managed IO init, do not block the power-up path on the pad:
    // atomically activate the new power epoch, advance haptic generation, allow reads,
    // and arm the 1-second recovery timer under RecoveryLock.
    PtpFilterStartTransportRecovery(deviceContext);
    // Only publish the trackpad for haptics after the dedicated target restarts;
    // a haptic target restart failure must not fail resume or break ordinary input.
    if (NT_SUCCESS(PtpFilterHapticTargetRestart(Device))) {
        PtpFilterHapticTrackpadStarted(Device);
    }
    PtpBatteryStart(Device);
    PtpFilterBatteryTrackpadStarted(Device);

exit:
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Exit, Status = %!STATUS!", status);
    return status;
}

// Sends a report to the HID transport (HidBth) through an IOCTL that takes a
// HID_XFER_PACKET in Irp->UserBuffer: IOCTL_HID_SET_FEATURE or IOCTL_HID_WRITE_REPORT.
NTSTATUS
PtpFilterSendHidReport(
    _In_opt_ WDFIOTARGET IoTarget,
    _In_ ULONG IoControlCode,
    _In_ UCHAR ReportId,
    _In_ PUCHAR pReportData,
    _In_ ULONG ReportDataSize,
    _In_ LONGLONG Timeout       // WDF_REL_TIMEOUT_IN_*, or 0 to wait for completion
    )
{
    NTSTATUS status = STATUS_SUCCESS;
    WDFREQUEST request = NULL;
    WDFMEMORY memory = NULL;
    PHID_XFER_PACKET pHidPacket = NULL;
    ULONG totalBufferSize = 0;
    PUCHAR pAllocatedBuffer = NULL;
	WDF_OBJECT_ATTRIBUTES attributes;

    PAGED_CODE();
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Entry: Ioctl=0x%08lX, ReportId=0x%02x, DataSize=%lu", IoControlCode, ReportId, ReportDataSize);

    if (pReportData == NULL) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! Invalid parameter");
        return STATUS_INVALID_PARAMETER;
    }

    if (IoTarget == NULL) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! I/O target not ready");
        return STATUS_DEVICE_NOT_CONNECTED;
    }

    // Total buffer = ReportId (1 byte) + payload
    totalBufferSize = 1 + ReportDataSize;

    // Allocate request
    status = WdfRequestCreate(WDF_NO_OBJECT_ATTRIBUTES, IoTarget, &request);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfRequestCreate failed: %!STATUS!", status);
        goto Exit;
    }

    // Allocate buffer for HID_XFER_PACKET + report data
    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ParentObject = request;
    status = WdfMemoryCreate(&attributes,
                             NonPagedPoolNx,
                             0,
                             sizeof(HID_XFER_PACKET) + totalBufferSize,
                             &memory,
                             (PVOID*)&pAllocatedBuffer);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfMemoryCreate failed: %!STATUS!", status);
        goto Exit;
    }

    // Layout: [HID_XFER_PACKET][ReportId][Payload...]
    pHidPacket = (PHID_XFER_PACKET)pAllocatedBuffer;
    PUCHAR pReportBuffer = pAllocatedBuffer + sizeof(HID_XFER_PACKET);

    // Build the report buffer
    pReportBuffer[0] = ReportId;
    if (ReportDataSize > 0) {
        RtlCopyMemory(&pReportBuffer[1], pReportData, ReportDataSize);
    }

    // Initialize HID_XFER_PACKET
    RtlZeroMemory(pHidPacket, sizeof(HID_XFER_PACKET));
    pHidPacket->reportId = ReportId;
    pHidPacket->reportBuffer = pReportBuffer;
    pHidPacket->reportBufferLen = totalBufferSize; // Include ReportId byte

    // Format request
    status = WdfIoTargetFormatRequestForInternalIoctl(
        IoTarget,
        request,
        IoControlCode,
        memory,     // Input buffer (report)
        NULL,       // Output buffer
        NULL, NULL);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfIoTargetFormatRequestForInternalIoctl failed: %!STATUS!", status);
        goto Exit;
    }

    PIRP irp = WdfRequestWdmGetIrp(request);
    if (irp == NULL) {
        status = STATUS_UNSUCCESSFUL;
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfRequestWdmGetIrp failed");
        goto Exit;
    }
    irp->UserBuffer = pHidPacket;

    // Send synchronously, with a timeout if the caller gives one: the pad does not always
    // acknowledge a report. On timeout KMDF cancels the request and still waits for the
    // transport to complete it.
    WDF_REQUEST_SEND_OPTIONS sendOptions;
    WDF_REQUEST_SEND_OPTIONS_INIT(&sendOptions, WDF_REQUEST_SEND_OPTION_SYNCHRONOUS);
    if (Timeout != 0) {
        WDF_REQUEST_SEND_OPTIONS_SET_TIMEOUT(&sendOptions, Timeout);
    }

    if (!WdfRequestSend(request, IoTarget, &sendOptions)) {
        status = WdfRequestGetStatus(request);
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfRequestSend failed: %!STATUS!", status);
        goto Exit;
    }

    // A synchronous send returns TRUE once the request is sent; how it completed (a failure or
    // the timeout) is only in its status.
    status = WdfRequestGetStatus(request);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! Report 0x%02x failed: %!STATUS!", ReportId, status);
        goto Exit;
    }

    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Custom report sent successfully");

Exit:
    if (request != NULL) {
        WdfObjectDelete(request);
    }

    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Exit: %!STATUS!", status);
    return status;
}

NTSTATUS
PtpFilterSendHidFeatureReport(
    _In_ WDFDEVICE Device,
    _In_ UCHAR ReportId,
    _In_ PUCHAR pReportData,
    _In_ ULONG ReportDataSize
    )
{
    PAGED_CODE();
    if (Device == NULL) {
        return STATUS_INVALID_PARAMETER;
    }
    // Bounded, because the pad may never acknowledge a SET_FEATURE: see PTP_FEATURE_REPORT_TIMEOUT_SEC.
    return PtpFilterSendHidReport(PtpFilterGetContext(Device)->HidIoTarget, IOCTL_HID_SET_FEATURE, ReportId, pReportData, ReportDataSize, WDF_REL_TIMEOUT_IN_SEC(PTP_FEATURE_REPORT_TIMEOUT_SEC));
}

NTSTATUS
PtpFilterConfigureMultiTouch(
    _In_ WDFDEVICE Device
)
{
    NTSTATUS status = STATUS_SUCCESS;
    PDEVICE_CONTEXT deviceContext;

    UCHAR hidPacketBuffer[HID_XFER_PACKET_SIZE];
    PHID_XFER_PACKET pHidPacket;
    WDFMEMORY hidMemory;
    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_REQUEST_SEND_OPTIONS configRequestSendOptions;
    WDFREQUEST configRequest;
    PIRP pConfigIrp = NULL;
	PDRIVER_CONTEXT driverContext = NULL;

    PAGED_CODE();
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Entry");
    deviceContext = PtpFilterGetContext(Device); 
    
    // Check if this device is supported for configuration.
    // So far in this prototype, we support Magic Trackpad 2 in USB (05AC:0265) or Bluetooth mode (004c:0265)
    if (deviceContext->VendorID != HID_VID_APPLE_USB && deviceContext->VendorID != HID_VID_APPLE_BT) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! Vendor not supported: 0x%x", deviceContext->VendorID);
        status = STATUS_NOT_SUPPORTED;
        goto exit;
    }
    if (deviceContext->ProductID != HID_PID_MAGIC_TRACKPAD_2 && deviceContext->ProductID != HID_PID_MAGIC_TRACKPAD_2_USBC) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! Product not supported: 0x%x", deviceContext->ProductID);
        status = STATUS_NOT_SUPPORTED;
        goto exit;
    }

    if (deviceContext->VendorID == HID_VID_APPLE_BT) {
		driverContext = PtpFilterDriverGetContext(WdfDeviceGetDriver(Device));
        PtpFilterReadSettings(driverContext);
    }

    RtlZeroMemory(hidPacketBuffer, sizeof(hidPacketBuffer));
    pHidPacket = (PHID_XFER_PACKET) &hidPacketBuffer;

    if (deviceContext->VendorID == HID_VID_APPLE_USB) {
        pHidPacket->reportId = 0x02;
        pHidPacket->reportBufferLen = 0x04;
        pHidPacket->reportBuffer = (PUCHAR)pHidPacket + sizeof(HID_XFER_PACKET);
        pHidPacket->reportBuffer[0] = 0x02;
        pHidPacket->reportBuffer[1] = 0x01;
        pHidPacket->reportBuffer[2] = 0x00;
        pHidPacket->reportBuffer[3] = 0x00;
    }
    else if (deviceContext->VendorID == HID_VID_APPLE_BT) {
        pHidPacket->reportId = 0xF1;
        pHidPacket->reportBufferLen = 0x03;
        pHidPacket->reportBuffer = (PUCHAR)pHidPacket + sizeof(HID_XFER_PACKET);
        pHidPacket->reportBuffer[0] = 0xF1;
        pHidPacket->reportBuffer[1] = 0x02;
        pHidPacket->reportBuffer[2] = 0x01;
    }
    else {
        // Something we don't support yet.
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! Unrecognized device detected");
        status = STATUS_NOT_SUPPORTED;
        goto exit;
    }

    // Init a request entity.
    // Because we bypassed HIDCLASS driver, there's a few things that we need to manually take care of.
    status = WdfRequestCreate(WDF_NO_OBJECT_ATTRIBUTES, deviceContext->HidIoTarget, &configRequest);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfRequestCreate failed, Status = %!STATUS!", status);
        goto exit;
    }

    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ParentObject = configRequest;
    status = WdfMemoryCreatePreallocated(&attributes, (PVOID) pHidPacket, HID_XFER_PACKET_SIZE, &hidMemory);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfMemoryCreatePreallocated failed, Status = %!STATUS!", status);
        goto cleanup;
    }

    status = WdfIoTargetFormatRequestForInternalIoctl(deviceContext->HidIoTarget,
        configRequest, IOCTL_HID_SET_FEATURE,
        hidMemory, NULL, NULL, NULL);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfIoTargetFormatRequestForInternalIoctl failed, Status = %!STATUS!", status);
        goto cleanup;
    }
    
    // Manually take care of IRP to meet requirements of mini drivers.
    pConfigIrp = WdfRequestWdmGetIrp(configRequest);
    if (pConfigIrp == NULL) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfRequestWdmGetIrp failed");
        status = STATUS_UNSUCCESSFUL;
        goto cleanup;
    }

    // God-damn-it we have to configure it by ourselves :)
    pConfigIrp->UserBuffer = pHidPacket;

    WDF_REQUEST_SEND_OPTIONS_INIT(&configRequestSendOptions, WDF_REQUEST_SEND_OPTION_SYNCHRONOUS);
    WDF_REQUEST_SEND_OPTIONS_SET_TIMEOUT(&configRequestSendOptions, WDF_REL_TIMEOUT_IN_SEC(PTP_FEATURE_REPORT_TIMEOUT_SEC));
    if (WdfRequestSend(configRequest, deviceContext->HidIoTarget, &configRequestSendOptions) == FALSE) {
        status = WdfRequestGetStatus(configRequest);
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfRequestSend failed, Status = %!STATUS!", status);
        goto cleanup;
    }

    status = WdfRequestGetStatus(configRequest);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! Multitouch mode request failed, Status = %!STATUS!", status);
        goto cleanup;
    }
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Changed trackpad status to multitouch mode");

cleanup:
    if (configRequest != NULL) {
        WdfObjectDelete(configRequest);
    }
exit:
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Exit, Status = %!STATUS!", status);
    return status;
}
