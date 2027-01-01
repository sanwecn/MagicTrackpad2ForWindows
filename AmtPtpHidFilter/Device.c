// Device.c: Device-specific D0<->D3 handler and other misc procedures

#include <Driver.h>
#include "Device.tmh"

#ifdef ALLOC_PRAGMA
#pragma alloc_text (PAGE, PtpFilterCreateDevice)
#endif

static VOID
PtpFilterReopenThreeFingerDragTimer(
    _In_ PDEVICE_CONTEXT DeviceContext
)
{
    if (DeviceContext->ThreeFingerDragLock != NULL) {
        WdfSpinLockAcquire(DeviceContext->ThreeFingerDragLock);
        DeviceContext->ThreeFingerDragTimerStopping = FALSE;
        WdfSpinLockRelease(DeviceContext->ThreeFingerDragLock);
    }
    else {
        DeviceContext->ThreeFingerDragTimerStopping = FALSE;
    }
}

static VOID
PtpFilterStartTransportRecovery(
    _In_ PDEVICE_CONTEXT DeviceContext
)
{
    // Reopen three-finger drag timer operations before activating PowerEpoch
    // (outside RecoveryLock to avoid nesting RecoveryLock and ThreeFingerDragLock).
    PtpFilterReopenThreeFingerDragTimer(DeviceContext);

    WdfSpinLockAcquire(DeviceContext->RecoveryLock);
    if ((InterlockedCompareExchange(&DeviceContext->PowerEpoch, 0, 0) & 1) == 0) {
        InterlockedIncrement(&DeviceContext->PowerEpoch);
        DeviceContext->ActiveEpochTransportReads = 0;
    }
    PtpFilterAdvanceHapticGeneration(DeviceContext);
    InterlockedExchange(&DeviceContext->ConsecutiveEmptyReads, 0);
    DeviceContext->RecoveryDragResetGeneration = DeviceContext->TransportFailureGeneration;
    DeviceContext->HapticFeedbackRetryCount = 0;
    DeviceContext->HapticFeedbackRetryStopping = FALSE;
    InterlockedExchange(&DeviceContext->DeviceConfigured, TRUE);
    if (DeviceContext->HidTransportRecoveryTimer != NULL) {
        WdfTimerStart(DeviceContext->HidTransportRecoveryTimer, WDF_REL_TIMEOUT_IN_SEC(1));
    }
    WdfSpinLockRelease(DeviceContext->RecoveryLock);
}

static VOID
PtpFilterStopHapticFeedbackRetry(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ BOOLEAN WaitForCallbacks
)
{
    WdfSpinLockAcquire(DeviceContext->RecoveryLock);
    DeviceContext->HapticFeedbackRetryStopping = TRUE;
    DeviceContext->HapticFeedbackRetryCount = 0;
    if (DeviceContext->HapticFeedbackRetryTimer != NULL) {
        WdfTimerStop(DeviceContext->HapticFeedbackRetryTimer, FALSE);
    }
    WdfSpinLockRelease(DeviceContext->RecoveryLock);

    // Blocking waits must run at PASSIVE_LEVEL outside RecoveryLock.
    // Drain order: stop timer -> flush work item -> stop timer again so a worker
    // that raced with the stopping flag cannot leave a live retry timer behind.
    if (WaitForCallbacks) {
        if (DeviceContext->HapticFeedbackRetryTimer != NULL) {
            WdfTimerStop(DeviceContext->HapticFeedbackRetryTimer, TRUE);
        }
        if (DeviceContext->HapticFeedbackWorkItem != NULL) {
            WdfWorkItemFlush(DeviceContext->HapticFeedbackWorkItem);
        }
        if (DeviceContext->HapticFeedbackRetryTimer != NULL) {
            WdfTimerStop(DeviceContext->HapticFeedbackRetryTimer, TRUE);
        }
    }
}

static VOID
PtpFilterStopTransportRecovery(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ BOOLEAN WaitForCallbacks
)
{
    // Atomically advance PowerEpoch from odd (active) to even (inactive), clear
    // DeviceConfigured, and cancel any pending recovery/haptic retry timers while
    // holding RecoveryLock. Any stale completion, timer, or work-item submitter
    // acquiring RecoveryLock afterwards sees the updated epoch and stopping flag
    // and will neither touch DeviceConfigured nor arm/stop the timers or enqueue
    // the work items.
    WdfSpinLockAcquire(DeviceContext->RecoveryLock);
    if ((InterlockedCompareExchange(&DeviceContext->PowerEpoch, 0, 0) & 1) != 0) {
        InterlockedIncrement(&DeviceContext->PowerEpoch);
        DeviceContext->ActiveEpochTransportReads = 0;
    }
    InterlockedExchange(&DeviceContext->DeviceConfigured, FALSE);
    InterlockedExchange(&DeviceContext->ConsecutiveEmptyReads, 0);
    DeviceContext->RecoveryDragResetGeneration = DeviceContext->TransportFailureGeneration;
    DeviceContext->HapticFeedbackRetryStopping = TRUE;
    DeviceContext->HapticFeedbackRetryCount = 0;
    PtpFilterAdvanceHapticGeneration(DeviceContext);
    if (DeviceContext->HidTransportRecoveryTimer != NULL) {
        WdfTimerStop(DeviceContext->HidTransportRecoveryTimer, FALSE);
    }
    if (DeviceContext->HapticFeedbackRetryTimer != NULL) {
        WdfTimerStop(DeviceContext->HapticFeedbackRetryTimer, FALSE);
    }
    WdfSpinLockRelease(DeviceContext->RecoveryLock);

    // Blocking waits must run at PASSIVE_LEVEL outside RecoveryLock.
    if (WaitForCallbacks && DeviceContext->HidTransportRecoveryTimer != NULL) {
        WdfTimerStop(DeviceContext->HidTransportRecoveryTimer, TRUE);
    }

    if (DeviceContext->HidTransportRecoveryWorkItem != NULL) {
        WdfWorkItemFlush(DeviceContext->HidTransportRecoveryWorkItem);
    }

    if (WaitForCallbacks) {
        if (DeviceContext->HapticFeedbackRetryTimer != NULL) {
            WdfTimerStop(DeviceContext->HapticFeedbackRetryTimer, TRUE);
        }
        if (DeviceContext->HapticFeedbackWorkItem != NULL) {
            WdfWorkItemFlush(DeviceContext->HapticFeedbackWorkItem);
        }
        if (DeviceContext->HapticFeedbackRetryTimer != NULL) {
            WdfTimerStop(DeviceContext->HapticFeedbackRetryTimer, TRUE);
        }
    }
}

static VOID
PtpFilterStopThreeFingerDragTimer(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ BOOLEAN WaitForCallbacks
)
{
    BOOLEAN alreadyStopping = FALSE;

    if (DeviceContext->ThreeFingerDragTimer == NULL) {
        return;
    }

    // Publish the stopping gate and cancel any armed timer under ThreeFingerDragLock
    // after PowerEpoch has been closed so neither PtpFilterThreeFingerDragTimerCallback,
    // PtpFilterResetThreeFingerDrag, nor input parsing can start or stop the timer
    // concurrently with the synchronous drain below.
    if (DeviceContext->ThreeFingerDragLock != NULL) {
        WdfSpinLockAcquire(DeviceContext->ThreeFingerDragLock);
        alreadyStopping = DeviceContext->ThreeFingerDragTimerStopping;
        DeviceContext->ThreeFingerDragTimerStopping = TRUE;
        if (!alreadyStopping) {
            WdfTimerStop(DeviceContext->ThreeFingerDragTimer, FALSE);
        }
        WdfSpinLockRelease(DeviceContext->ThreeFingerDragLock);
    }
    else {
        alreadyStopping = DeviceContext->ThreeFingerDragTimerStopping;
        DeviceContext->ThreeFingerDragTimerStopping = TRUE;
        if (!alreadyStopping) {
            WdfTimerStop(DeviceContext->ThreeFingerDragTimer, FALSE);
        }
    }

    // Blocking waits must run at PASSIVE_LEVEL outside ThreeFingerDragLock and RecoveryLock.
    if (WaitForCallbacks) {
        WdfTimerStop(DeviceContext->ThreeFingerDragTimer, TRUE);
    }
}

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
    WDF_WORKITEM_CONFIG workitemConfig;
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
    ExInitializeRundownProtection(&deviceContext->HapticRundown);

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
	TfdInit(&deviceContext->ThreeFingerDragState);

	WDF_OBJECT_ATTRIBUTES_INIT(&deviceAttributes);
	deviceAttributes.ParentObject = device;
	status = WdfSpinLockCreate(&deviceAttributes, &deviceContext->ThreeFingerDragLock);
	if (!NT_SUCCESS(status)) {
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfSpinLockCreate (ThreeFingerDrag) failed: %!STATUS!", status);
		goto exit;
	}

	WDF_TIMER_CONFIG_INIT(&timerConfig, PtpFilterThreeFingerDragTimerCallback);
	timerConfig.AutomaticSerialization = FALSE;
	WDF_OBJECT_ATTRIBUTES_INIT(&deviceAttributes);
	deviceAttributes.ParentObject = device;
	status = WdfTimerCreate(&timerConfig, &deviceAttributes, &deviceContext->ThreeFingerDragTimer);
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

    // Initialize recovery state spin lock
    WDF_OBJECT_ATTRIBUTES_INIT(&deviceAttributes);
    deviceAttributes.ParentObject = device;
    status = WdfSpinLockCreate(&deviceAttributes, &deviceContext->RecoveryLock);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfSpinLockCreate failed: %!STATUS!", status);
        goto exit;
    }

    // Initialize HID recovery timer
    WDF_TIMER_CONFIG_INIT(&timerConfig, PtpFilterRecoveryTimerCallback);
    timerConfig.AutomaticSerialization = TRUE;
    WDF_OBJECT_ATTRIBUTES_INIT(&deviceAttributes);
    deviceAttributes.ParentObject = device;
    deviceAttributes.ExecutionLevel = WdfExecutionLevelPassive;
    status = WdfTimerCreate(&timerConfig, &deviceAttributes, &deviceContext->HidTransportRecoveryTimer);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfTimerCreate failed: %!STATUS!", status);
        goto exit;
    }

    // Initialize HID recovery workitem
    WDF_WORKITEM_CONFIG_INIT(&workitemConfig, PtpFilterWorkItemCallback);
    WDF_OBJECT_ATTRIBUTES_INIT(&deviceAttributes);
    deviceAttributes.ParentObject = device;
    status = WdfWorkItemCreate(&workitemConfig, &deviceAttributes, &deviceContext->HidTransportRecoveryWorkItem);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfWorkItemCreate failed: %!STATUS!", status);
        goto exit;
    }

    // Initialize deferred haptic feedback workitem
    WDF_WORKITEM_CONFIG_INIT(&workitemConfig, PtpFilterHapticWorkItemCallback);
    workitemConfig.AutomaticSerialization = FALSE;
    WDF_OBJECT_ATTRIBUTES_INIT(&deviceAttributes);
    deviceAttributes.ParentObject = device;
    status = WdfWorkItemCreate(&workitemConfig, &deviceAttributes, &deviceContext->HapticFeedbackWorkItem);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfWorkItemCreate (haptic) failed: %!STATUS!", status);
        goto exit;
    }

    // Initialize bounded exponential-backoff haptic feedback retry timer
    WDF_TIMER_CONFIG_INIT(&timerConfig, PtpFilterHapticRetryTimerCallback);
    timerConfig.AutomaticSerialization = FALSE;
    WDF_OBJECT_ATTRIBUTES_INIT(&deviceAttributes);
    deviceAttributes.ParentObject = device;
    status = WdfTimerCreate(&timerConfig, &deviceAttributes, &deviceContext->HapticFeedbackRetryTimer);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfTimerCreate (haptic retry) failed: %!STATUS!", status);
        goto exit;
    }

    // Initialize haptic feedback state lock
    WDF_OBJECT_ATTRIBUTES_INIT(&deviceAttributes);
    deviceAttributes.ParentObject = device;
    status = WdfWaitLockCreate(&deviceAttributes, &deviceContext->HapticFeedbackLock);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfWaitLockCreate (haptic) failed: %!STATUS!", status);
        goto exit;
    }

    // Set initial state
    deviceContext->VendorID = 0;
    deviceContext->ProductID = 0;
    deviceContext->VersionNumber = 0;
    InterlockedExchange(&deviceContext->PowerEpoch, 0);
    InterlockedExchange(&deviceContext->DeviceConfigured, FALSE);
    InterlockedExchange(&deviceContext->ConsecutiveEmptyReads, 0);
    deviceContext->ActiveEpochTransportReads = 0;
    deviceContext->HapticGeneration = 1;
    deviceContext->AppliedFeedbackClickGeneration = 0;
    deviceContext->AppliedFeedbackReleaseGeneration = 0;
    deviceContext->HapticFeedbackEnabled = FALSE;
    deviceContext->HapticFeedbackRetryCount = 0;
    deviceContext->HapticFeedbackRetryStopping = FALSE;
    deviceContext->ThreeFingerDragTimerStopping = FALSE;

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
    WdfSpinLockAcquire(deviceContext->RecoveryLock);
    if ((deviceContext->PowerEpoch & 1) != 0) {
        InterlockedIncrement(&deviceContext->PowerEpoch);
        deviceContext->ActiveEpochTransportReads = 0;
    }
    InterlockedExchange(&deviceContext->DeviceConfigured, FALSE);
    InterlockedExchange(&deviceContext->ConsecutiveEmptyReads, 0);
    deviceContext->RecoveryDragResetGeneration = deviceContext->TransportFailureGeneration;
    PtpFilterAdvanceHapticGeneration(deviceContext);
    WdfSpinLockRelease(deviceContext->RecoveryLock);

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

static NTSTATUS
PtpFilterHapticTargetInitialize(
    _In_ WDFDEVICE Device
)
{
    PDEVICE_CONTEXT deviceContext = PtpFilterGetContext(Device);
    WDF_IO_TARGET_OPEN_PARAMS openParams;
    WDFIOTARGET target = NULL;
    NTSTATUS status;

    PAGED_CODE();

    if (deviceContext->HapticIoTarget != NULL) {
        return STATUS_SUCCESS;
    }

    status = WdfIoTargetCreate(Device, WDF_NO_OBJECT_ATTRIBUTES, &target);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_WARNING, TRACE_DEVICE, "%!FUNC! WdfIoTargetCreate failed: %!STATUS!", status);
        return status;
    }

    WDF_IO_TARGET_OPEN_PARAMS_INIT_EXISTING_DEVICE(&openParams,
        WdfIoTargetWdmGetTargetDeviceObject(deviceContext->HidIoTarget));
    status = WdfIoTargetOpen(target, &openParams);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_WARNING, TRACE_DEVICE, "%!FUNC! WdfIoTargetOpen failed: %!STATUS!", status);
        WdfObjectDelete(target);
        return status;
    }

    deviceContext->HapticIoTarget = target;
    return STATUS_SUCCESS;
}

static NTSTATUS
PtpFilterHapticTargetRestart(
    _In_ WDFDEVICE Device
)
{
    PDEVICE_CONTEXT deviceContext = PtpFilterGetContext(Device);
    NTSTATUS status;

    PAGED_CODE();

    if (deviceContext->HapticIoTarget == NULL) {
        return PtpFilterHapticTargetInitialize(Device);
    }

    status = WdfIoTargetStart(deviceContext->HapticIoTarget);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_WARNING, TRACE_DEVICE, "%!FUNC! WdfIoTargetStart failed: %!STATUS!", status);
    }

    return status;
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

    // Allow per-device haptic configuration writes before publishing the trackpad to
    // control IOCTLs.
    WdfWaitLockAcquire(deviceContext->HapticFeedbackLock, NULL);
    deviceContext->HapticFeedbackEnabled = TRUE;
    WdfWaitLockRelease(deviceContext->HapticFeedbackLock);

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
    // HapticIoTarget is already purged and HapticRundown drained above, so draining
    // the haptic retry timer and work item completes promptly without waiting on the
    // 8-second multitouch recovery timer.
    PtpFilterStopHapticFeedbackRetry(deviceContext, TRUE);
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

    // Wait for any in-flight PtpFilterSetHapticFeedback on this device and prevent any
    // late haptic configuration write from touching an I/O target during teardown.
    WdfWaitLockAcquire(deviceContext->HapticFeedbackLock, NULL);
    deviceContext->HapticFeedbackEnabled = FALSE;
    WdfWaitLockRelease(deviceContext->HapticFeedbackLock);

    PtpFilterStopHapticFeedbackRetry(deviceContext, TRUE);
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
static NTSTATUS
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
PtpFilterSendHidOutputReport(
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
    // A click that comes seconds late is useless, and the actuation queue is sequential:
    // don't let a link that is up but unresponsive hold it. A send takes ~70 ms, up to ~2 s
    // around a reconnect. Sent on the dedicated haptic target so PnP stop can purge it.
    return PtpFilterSendHidReport(PtpFilterGetContext(Device)->HapticIoTarget, IOCTL_HID_WRITE_REPORT, ReportId, pReportData, ReportDataSize, WDF_REL_TIMEOUT_IN_SEC(3));
}

static NTSTATUS
PtpFilterSetHapticFeedbackLocked( // --> Based on: https://github.com/dos1/Linux-Magic-Trackpad-2-Driver/blob/master/linux/drivers/hid/hid-magicmouse.c
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_opt_ WDFIOTARGET IoTarget,
    _In_ ULONG FeedbackClick,
    _In_ ULONG FeedbackRelease
)
{
    NTSTATUS status = STATUS_SUCCESS;
    LONG epoch;
    LONG generation;
    BOOLEAN updateClick;
    BOOLEAN updateRelease;
    BYTE mt2Click[] = { 0x22, 0x01, 0x00, 0x78, 0x02, 0x00, 0x24, 0x30, 0x06, 0x01, 0x00, 0x18, 0x48, 0x13 };
    BYTE mt2Release[] = { 0x23, 0x01, 0x00, 0x78, 0x02, 0x00, 0x24, 0x30, 0x06, 0x01, 0x00, 0x18, 0x48, 0x13 };

    PAGED_CODE();

    if (!DeviceContext->HapticFeedbackEnabled || IoTarget == NULL) {
        TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Device is stopping or not started");
        return STATUS_DEVICE_NOT_CONNECTED;
    }

    epoch = InterlockedCompareExchange(&DeviceContext->PowerEpoch, 0, 0);
    if ((epoch & 1) == 0) {
        TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Device not in active power epoch (%ld)", epoch);
        return STATUS_DEVICE_NOT_READY;
    }

    generation = InterlockedCompareExchange(&DeviceContext->HapticGeneration, 0, 0);
    updateClick = (DeviceContext->AppliedFeedbackClickGeneration != generation ||
                   DeviceContext->AppliedFeedbackClick != FeedbackClick);
    updateRelease = (DeviceContext->AppliedFeedbackReleaseGeneration != generation ||
                     DeviceContext->AppliedFeedbackRelease != FeedbackRelease);

    if (updateClick) {
        mt2Click[2] = (BYTE)(FeedbackClick >> 0);
        mt2Click[5] = (BYTE)(FeedbackClick >> 8);
        mt2Click[10] = (BYTE)(FeedbackClick >> 16);

        status = PtpFilterSendHidReport(
            IoTarget,
            IOCTL_HID_SET_FEATURE,
            0xF2,
            mt2Click,
            sizeof(mt2Click),
            WDF_REL_TIMEOUT_IN_SEC(PTP_FEATURE_REPORT_TIMEOUT_SEC));
        if (!NT_SUCCESS(status)) {
            TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! PtpFilterSendHidReport (click) failed: %!STATUS!", status);
            return status;
        }

        if (InterlockedCompareExchange(&DeviceContext->PowerEpoch, 0, 0) != epoch) {
            TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Power epoch changed during click report (%ld)", epoch);
            return STATUS_DEVICE_NOT_READY;
        }

        DeviceContext->AppliedFeedbackClick = FeedbackClick;
        DeviceContext->AppliedFeedbackClickGeneration = generation;
    }

    if (updateRelease) {
        if (InterlockedCompareExchange(&DeviceContext->PowerEpoch, 0, 0) != epoch) {
            TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Power epoch changed before release report (%ld)", epoch);
            return STATUS_DEVICE_NOT_READY;
        }

        mt2Release[2] = (BYTE)(FeedbackRelease >> 0);
        mt2Release[5] = (BYTE)(FeedbackRelease >> 8);
        mt2Release[10] = (BYTE)(FeedbackRelease >> 16);

        status = PtpFilterSendHidReport(
            IoTarget,
            IOCTL_HID_SET_FEATURE,
            0xF2,
            mt2Release,
            sizeof(mt2Release),
            WDF_REL_TIMEOUT_IN_SEC(PTP_FEATURE_REPORT_TIMEOUT_SEC));
        if (!NT_SUCCESS(status)) {
            TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! PtpFilterSendHidReport (release) failed: %!STATUS!", status);
            return status;
        }

        if (InterlockedCompareExchange(&DeviceContext->PowerEpoch, 0, 0) != epoch) {
            TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Power epoch changed during release report (%ld)", epoch);
            return STATUS_DEVICE_NOT_READY;
        }

        DeviceContext->AppliedFeedbackRelease = FeedbackRelease;
        DeviceContext->AppliedFeedbackReleaseGeneration = generation;
    }

    return status;
}

NTSTATUS
PtpFilterApplyHapticFeedbackOnTarget(
    _In_ WDFDEVICE Device,
    _In_ WDFIOTARGET IoTarget
)
{
    NTSTATUS status;
    PDEVICE_CONTEXT deviceContext;
    PDRIVER_CONTEXT driverContext;
    ULONG feedbackClick = 0;
    ULONG feedbackRelease = 0;

    PAGED_CODE();
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Entry");

    if (Device == NULL) {
        status = STATUS_INVALID_PARAMETER;
        goto Exit;
    }

    deviceContext = PtpFilterGetContext(Device);
    driverContext = PtpFilterDriverGetContext(WdfDeviceGetDriver(Device));

    // Read the latest coherent settings pair under HapticFeedbackLock so a deferred
    // recovery worker paused before acquiring the lock cannot overwrite a newer Apply.
    WdfWaitLockAcquire(deviceContext->HapticFeedbackLock, NULL);
    PtpFilterReadHapticSettings(driverContext, &feedbackClick, &feedbackRelease);
    status = PtpFilterSetHapticFeedbackLocked(deviceContext, IoTarget, feedbackClick, feedbackRelease);
    WdfWaitLockRelease(deviceContext->HapticFeedbackLock);

Exit:
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Exit: %!STATUS!", status);
    return status;
}

NTSTATUS
PtpFilterApplyHapticFeedback(
    _In_ WDFDEVICE Device
)
{
    PAGED_CODE();
    if (Device == NULL) {
        return STATUS_INVALID_PARAMETER;
    }

    return PtpFilterApplyHapticFeedbackOnTarget(Device, PtpFilterGetContext(Device)->HidIoTarget);
}

NTSTATUS
PtpFilterSetHapticFeedback(
    _In_ WDFDEVICE Device,
    _In_ ULONG FeedbackClick,
    _In_ ULONG FeedbackRelease
)
{
    NTSTATUS status;
    PDEVICE_CONTEXT deviceContext;

    PAGED_CODE();
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Entry");

    if (Device == NULL) {
        status = STATUS_INVALID_PARAMETER;
        goto Exit;
    }

    deviceContext = PtpFilterGetContext(Device);
    WdfWaitLockAcquire(deviceContext->HapticFeedbackLock, NULL);
    status = PtpFilterSetHapticFeedbackLocked(deviceContext, deviceContext->HidIoTarget, FeedbackClick, FeedbackRelease);
    WdfWaitLockRelease(deviceContext->HapticFeedbackLock);

Exit:
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Exit: %!STATUS!", status);
    return status;
}

NTSTATUS
PtpFilterActuate( // --> Based on: https://github.com/Eriskii/LinuxMagicForce (haptic output report 0xF2 0x53)
    _In_ WDFDEVICE Device,
    _In_ ULONG Feedback
)
{
    NTSTATUS status = STATUS_SUCCESS;
    PDEVICE_CONTEXT deviceContext;
    // Same layout as the 0x22/0x23 feature reports of PtpFilterSetHapticFeedback, but sent as an
    // output report: the MT2 fires the actuator once, immediately, instead of storing a setting.
    BYTE mt2Actuate[] = { 0x53, 0x01, 0x00, 0x78, 0x02, 0x00, 0x24, 0x30, 0x06, 0x01, 0x00, 0x18, 0x48, 0x12 };

    PAGED_CODE();
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Entry: Feedback=0x%06lX", Feedback);

    // The filter is only installed on the Bluetooth MT2. The USB MT2 is driven by AmtPtpDeviceUsbUm,
    // where the actuator is a separate interface with a different report layout.
    deviceContext = PtpFilterGetContext(Device);
    if (deviceContext->VendorID != HID_VID_APPLE_BT) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! Vendor not supported: 0x%x", deviceContext->VendorID);
        status = STATUS_NOT_SUPPORTED;
        goto Exit;
    }

    // Feedback uses the encoding of the FeedbackClick setting (e.g. 0x060617 = medium click).
    // Report bytes 6 and 11 are capped where LinuxMagicForce's tuning notes stop: above
    // 0x20 and 0x40 it calls them experimental hardware-stress settings. Byte 3 is the main
    // strength field and is usable across its full range.
    mt2Actuate[2] = (BYTE)(Feedback >> 0);
    mt2Actuate[5] = (BYTE)min((Feedback >> 8) & 0xFF, 0x20UL);
    mt2Actuate[10] = (BYTE)min((Feedback >> 16) & 0xFF, 0x40UL);

    status = PtpFilterSendHidOutputReport(Device, 0xF2, mt2Actuate, sizeof(mt2Actuate));
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! PtpFilterSendHidOutputReport failed: %!STATUS!", status);
        goto Exit;
    }

Exit:

    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Exit: %!STATUS!", status);
    return status;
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

VOID
PtpFilterHapticRetryTimerCallback(
    _In_ WDFTIMER Timer
)
{
    WDFDEVICE device;
    PDEVICE_CONTEXT deviceContext;

    device = WdfTimerGetParentObject(Timer);
    deviceContext = PtpFilterGetContext(device);

    WdfSpinLockAcquire(deviceContext->RecoveryLock);
    if ((deviceContext->PowerEpoch & 1) != 0 &&
        deviceContext->DeviceConfigured != FALSE &&
        !deviceContext->HapticFeedbackRetryStopping &&
        deviceContext->VendorID == HID_VID_APPLE_BT &&
        deviceContext->HapticFeedbackWorkItem != NULL &&
        InterlockedCompareExchange(&deviceContext->HapticFeedbackInProgress, 1, 0) == 0) {
        WdfWorkItemEnqueue(deviceContext->HapticFeedbackWorkItem);
    }
    WdfSpinLockRelease(deviceContext->RecoveryLock);
}

VOID
PtpFilterHapticWorkItemCallback(
    _In_ WDFWORKITEM WorkItem
)
{
    WDFDEVICE device;
    PDEVICE_CONTEXT deviceContext;
    WDFIOTARGET target = NULL;
    NTSTATUS status;
    LONG epoch;
    LONG generation;
    LONG priorRetries = 0;
    LONG retryAttempt = 0;
    ULONG delayMs = 0;
    BOOLEAN scheduledRetry = FALSE;
    BOOLEAN exhausted = FALSE;

    PAGED_CODE();

    device = WdfWorkItemGetParentObject(WorkItem);
    deviceContext = PtpFilterGetContext(device);

    // Clear before applying so a new recovery completing while this callback runs can
    // re-enqueue the work item for the new generation.
    InterlockedExchange(&deviceContext->HapticFeedbackInProgress, 0);

    epoch = InterlockedCompareExchange(&deviceContext->PowerEpoch, 0, 0);
    if ((epoch & 1) == 0 ||
        InterlockedCompareExchange(&deviceContext->DeviceConfigured, 0, 0) == FALSE ||
        deviceContext->VendorID != HID_VID_APPLE_BT) {
        return;
    }

    generation = InterlockedCompareExchange(&deviceContext->HapticGeneration, 0, 0);
    UNREFERENCED_PARAMETER(generation);

    if (deviceContext->HapticIoTarget != NULL &&
        ExAcquireRundownProtection(&deviceContext->HapticRundown)) {
        target = deviceContext->HapticIoTarget;
        status = PtpFilterApplyHapticFeedbackOnTarget(device, target);
        ExReleaseRundownProtection(&deviceContext->HapticRundown);
    }
    else {
        status = STATUS_DEVICE_NOT_READY;
    }

    if (NT_SUCCESS(status)) {
        WdfSpinLockAcquire(deviceContext->RecoveryLock);
        if (deviceContext->PowerEpoch == epoch) {
            priorRetries = deviceContext->HapticFeedbackRetryCount;
            deviceContext->HapticFeedbackRetryCount = 0;
            if (!deviceContext->HapticFeedbackRetryStopping &&
                deviceContext->HapticFeedbackRetryTimer != NULL) {
                WdfTimerStop(deviceContext->HapticFeedbackRetryTimer, FALSE);
            }
        }
        WdfSpinLockRelease(deviceContext->RecoveryLock);

        if (priorRetries > 0) {
            TraceEvents(
                TRACE_LEVEL_INFORMATION,
                TRACE_DEVICE,
                "%!FUNC! Haptic recovery converged after %ld retry attempt(s) (gen=%ld)",
                priorRetries,
                generation
            );
        }
    }
    else {
        WdfSpinLockAcquire(deviceContext->RecoveryLock);
        if (deviceContext->PowerEpoch == epoch &&
            (epoch & 1) != 0 &&
            deviceContext->DeviceConfigured != FALSE &&
            !deviceContext->HapticFeedbackRetryStopping &&
            deviceContext->HapticFeedbackRetryTimer != NULL) {
            if (deviceContext->HapticFeedbackRetryCount < PTP_HAPTIC_RETRY_MAX_ATTEMPTS) {
                deviceContext->HapticFeedbackRetryCount++;
                retryAttempt = deviceContext->HapticFeedbackRetryCount;
                delayMs = PTP_HAPTIC_RETRY_BASE_DELAY_MS << (retryAttempt - 1);
                WdfTimerStart(deviceContext->HapticFeedbackRetryTimer, WDF_REL_TIMEOUT_IN_MS(delayMs));
                scheduledRetry = TRUE;
            }
            else {
                exhausted = TRUE;
            }
        }
        WdfSpinLockRelease(deviceContext->RecoveryLock);

        if (scheduledRetry) {
            TraceEvents(
                TRACE_LEVEL_WARNING,
                TRACE_DEVICE,
                "%!FUNC! Haptic apply failed with %!STATUS! (gen=%ld); scheduling retry %ld/%ld in %lu ms",
                status,
                generation,
                retryAttempt,
                PTP_HAPTIC_RETRY_MAX_ATTEMPTS,
                delayMs
            );
        }
        else if (exhausted) {
            TraceEvents(
                TRACE_LEVEL_ERROR,
                TRACE_DEVICE,
                "%!FUNC! Haptic apply failed with %!STATUS! (gen=%ld); retry limit (%ld) reached, giving up",
                status,
                generation,
                PTP_HAPTIC_RETRY_MAX_ATTEMPTS
            );
        }
    }
}

VOID
PtpFilterRecoveryTimerCallback(
    WDFTIMER Timer
)
{
    WDFDEVICE device;
    PDEVICE_CONTEXT deviceContext;
    NTSTATUS status;
    LONG epoch;
    LONG currentEpoch;
    BOOLEAN shouldReplenish = FALSE;

    device = WdfTimerGetParentObject(Timer);
    deviceContext = PtpFilterGetContext(device);

    if (!deviceContext->IsHidIoDetourCompleted) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! HID detour not completed, not configuring");
        return;
    }

    // A passive-level timer callback runs on a system work item, so a timer re-armed by input
    // while this callback waits on the pad starts a second callback. Check active epoch and
    // claim ConfigurationInProgress atomically under RecoveryLock.
    WdfSpinLockAcquire(deviceContext->RecoveryLock);
    epoch = deviceContext->PowerEpoch;
    if ((epoch & 1) == 0) {
        WdfSpinLockRelease(deviceContext->RecoveryLock);
        TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Device not in active power epoch (%ld), skipping recovery", epoch);
        return;
    }
    if (deviceContext->ConfigurationInProgress != 0) {
        WdfSpinLockRelease(deviceContext->RecoveryLock);
        TraceEvents(TRACE_LEVEL_WARNING, TRACE_DEVICE, "%!FUNC! Configuration already in progress");
        return;
    }
    InterlockedExchange(&deviceContext->ConfigurationInProgress, 1);
    WdfSpinLockRelease(deviceContext->RecoveryLock);

    // Configure here, off the PnP and power paths: a pad that is slow to acknowledge, or
    // never does, then holds up only this callback.
    status = PtpFilterConfigureMultiTouch(device);

    // Only publish DeviceConfigured or schedule a retry if we are still in the same
    // active power epoch. A suspend/D0 exit or removal invalidates this callback.
    WdfSpinLockAcquire(deviceContext->RecoveryLock);
    currentEpoch = deviceContext->PowerEpoch;
    if (currentEpoch != epoch) {
        InterlockedExchange(&deviceContext->ConfigurationInProgress, 0);
        // If the device already resumed into a newer active epoch while we held
        // ConfigurationInProgress, ensure the new epoch still gets configured.
        if ((currentEpoch & 1) != 0) {
            WdfTimerStart(deviceContext->HidTransportRecoveryTimer, WDF_REL_TIMEOUT_IN_SEC(1));
        }
        WdfSpinLockRelease(deviceContext->RecoveryLock);
        TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Power epoch changed during configuration (%ld -> %ld), discarding result",
            epoch, currentEpoch);
        return;
    }

    if (NT_SUCCESS(status)) {
        if (deviceContext->DeviceConfigured == FALSE &&
            deviceContext->TransportFailureGeneration != deviceContext->RecoveryDragResetGeneration) {
            LONG failedGeneration = deviceContext->TransportFailureGeneration;

            // Keep ConfigurationInProgress set and DeviceConfigured FALSE while
            // resetting three-finger drag outside RecoveryLock so stale drag state
            // from the failed transport generation is cleared before publishing the
            // device as ready for new post-recovery input.
            WdfSpinLockRelease(deviceContext->RecoveryLock);
            PtpFilterResetThreeFingerDrag(device);

            WdfSpinLockAcquire(deviceContext->RecoveryLock);
            currentEpoch = deviceContext->PowerEpoch;
            if (currentEpoch != epoch) {
                InterlockedExchange(&deviceContext->ConfigurationInProgress, 0);
                if ((currentEpoch & 1) != 0) {
                    WdfTimerStart(deviceContext->HidTransportRecoveryTimer, WDF_REL_TIMEOUT_IN_SEC(1));
                }
                WdfSpinLockRelease(deviceContext->RecoveryLock);
                TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Power epoch changed during drag reset (%ld -> %ld), discarding result",
                    epoch, currentEpoch);
                return;
            }

            if (deviceContext->TransportFailureGeneration == failedGeneration) {
                deviceContext->RecoveryDragResetGeneration = failedGeneration;
                InterlockedExchange(&deviceContext->ConfigurationInProgress, 0);
                PtpFilterAdvanceHapticGeneration(deviceContext);
                InterlockedExchange(&deviceContext->ConsecutiveEmptyReads, 0);
                InterlockedExchange(&deviceContext->DeviceConfigured, TRUE);
                shouldReplenish = TRUE;
            }
            else {
                // Another transport failure occurred while resetting; leave
                // DeviceConfigured FALSE and let the newly armed timer retry.
                InterlockedExchange(&deviceContext->ConfigurationInProgress, 0);
            }
        }
        else {
            InterlockedExchange(&deviceContext->ConfigurationInProgress, 0);
            PtpFilterAdvanceHapticGeneration(deviceContext);
            InterlockedExchange(&deviceContext->ConsecutiveEmptyReads, 0);
            InterlockedExchange(&deviceContext->DeviceConfigured, TRUE);
            shouldReplenish = TRUE;
        }
    }
    else {
        InterlockedExchange(&deviceContext->ConfigurationInProgress, 0);
        // Retry after 2 seconds while still in the same active power epoch.
        WdfTimerStart(deviceContext->HidTransportRecoveryTimer, WDF_REL_TIMEOUT_IN_SEC(2));
    }
    WdfSpinLockRelease(deviceContext->RecoveryLock);

    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! PtpFilterConfigureMultiTouch failed, Status = %!STATUS!", status);
    }

    if (shouldReplenish) {
        // Bring the transport reads back up to one per queued HID read (a no-op while not configured).
        PtpFilterInputReplenishTransportRequests(device);

        // Defer Bluetooth haptic writes until after multitouch input is flowing again,
        // gated on the same active power epoch under RecoveryLock.
        if (deviceContext->VendorID == HID_VID_APPLE_BT &&
            deviceContext->HapticFeedbackWorkItem != NULL) {
            WdfSpinLockAcquire(deviceContext->RecoveryLock);
            if (deviceContext->PowerEpoch == epoch &&
                deviceContext->DeviceConfigured != FALSE &&
                !deviceContext->HapticFeedbackRetryStopping) {
                deviceContext->HapticFeedbackRetryCount = 0;
                if (deviceContext->HapticFeedbackRetryTimer != NULL) {
                    WdfTimerStop(deviceContext->HapticFeedbackRetryTimer, FALSE);
                }
                if (InterlockedCompareExchange(&deviceContext->HapticFeedbackInProgress, 1, 0) == 0) {
                    WdfWorkItemEnqueue(deviceContext->HapticFeedbackWorkItem);
                }
            }
            WdfSpinLockRelease(deviceContext->RecoveryLock);
        }
    }
}
