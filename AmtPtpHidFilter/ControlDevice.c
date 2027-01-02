// ControlDevice.c: control device routines

#include <Driver.h>
#include "ControlDevice.tmh"

// Minimum time between two actuations, in 100 ns units (20 ms, as LinuxMagicForce uses).
#define ACTUATE_MIN_GAP (20 * 10000ULL)

static NTSTATUS
PtpFilterControlActuate(
    _In_ PDRIVER_CONTEXT DriverContext,
    _In_ WDFREQUEST Request,
    _In_ size_t InputBufferLength
)
{
	NTSTATUS status;
	PULONG pInputBuffer = NULL;
	ULONG feedback;
	ULONGLONG now;
	WDFDEVICE trackpad = NULL;
	PDEVICE_CONTEXT deviceContext = NULL;

	// The input is optional: without it the actuator fires with the current FeedbackClick setting.
	PtpFilterReadHapticSettings(DriverContext, &feedback, NULL);
	if (InputBufferLength != 0) {
		status = WdfRequestRetrieveInputBuffer(Request, sizeof(ULONG), (PVOID*)&pInputBuffer, NULL);
		if (!NT_SUCCESS(status)) {
			TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! WdfRequestRetrieveInputBuffer failed: %!STATUS!", status);
			return status;
		}
		feedback = *pInputBuffer & 0xFFFFFF;
	}

	// HapticLock guards only quick pointer/state updates so admin battery reads and PnP
	// teardown never block behind haptic HID I/O.
	WdfWaitLockAcquire(DriverContext->HapticLock, NULL);

	if (DriverContext->HapticTrackpad == NULL) {
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! No trackpad started");
		WdfWaitLockRelease(DriverContext->HapticLock);
		return STATUS_DEVICE_NOT_CONNECTED;
	}

	now = KeQueryInterruptTime();
	if (DriverContext->HapticActuateInProgress ||
		(DriverContext->LastActuateTime != 0 && (now - DriverContext->LastActuateTime) < ACTUATE_MIN_GAP)) {
		WdfWaitLockRelease(DriverContext->HapticLock);
		return STATUS_DEVICE_BUSY;
	}

	trackpad = DriverContext->HapticTrackpad;
	deviceContext = PtpFilterGetContext(trackpad);
	if (deviceContext->HapticStopping ||
		deviceContext->HapticIoTarget == NULL ||
		!ExAcquireRundownProtection(&deviceContext->HapticRundown)) {
		TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! Trackpad stopping");
		WdfWaitLockRelease(DriverContext->HapticLock);
		return STATUS_DEVICE_NOT_CONNECTED;
	}

	WdfObjectReference(trackpad);
	DriverContext->HapticActuateInProgress = TRUE;
	DriverContext->LastActuateTime = now;

	WdfWaitLockRelease(DriverContext->HapticLock);

	status = PtpFilterActuate(trackpad, feedback);

	WdfWaitLockAcquire(DriverContext->HapticLock, NULL);
	DriverContext->LastActuateTime = KeQueryInterruptTime();
	DriverContext->HapticActuateInProgress = FALSE;
	WdfWaitLockRelease(DriverContext->HapticLock);

	ExReleaseRundownProtection(&deviceContext->HapticRundown);
	WdfObjectDereference(trackpad);

	return status;
}

static NTSTATUS
PtpFilterControlReloadSettings(
    _In_ PDRIVER_CONTEXT DriverContext
)
{
    NTSTATUS status;
    WDFDEVICE device = NULL;
    WDFDEVICE resetDevice = NULL;
    PDEVICE_CONTEXT deviceContext = NULL;
    WDFIOTARGET target = NULL;
    BOOLEAN threeFingerDrag;

    // Serialize the entire reload transaction separately from HapticLock so two
    // concurrent reloads on the parallel control queue cannot interleave their
    // registry reads or click/release writes, while battery queries and stop
    // paths remain unblocked. Lock order: ReloadLock -> HapticLock -> HapticFeedbackLock.
    WdfWaitLockAcquire(DriverContext->ReloadLock, NULL);

    PtpFilterReadSettings(DriverContext);

    status = STATUS_DEVICE_NOT_CONNECTED;
    WdfWaitLockAcquire(DriverContext->HapticLock, NULL);
    threeFingerDrag = DriverContext->ThreeFingerDrag;
    if (DriverContext->HapticTrackpad != NULL) {
        device = DriverContext->HapticTrackpad;
        deviceContext = PtpFilterGetContext(device);
        if (!deviceContext->HapticStopping &&
            deviceContext->HapticIoTarget != NULL &&
            ExAcquireRundownProtection(&deviceContext->HapticRundown)) {
            WdfObjectReference(device);
            target = deviceContext->HapticIoTarget;
        } else {
            device = NULL;
            deviceContext = NULL;
        }
    }
    if (!threeFingerDrag) {
        resetDevice = (device != NULL) ? device : DriverContext->BatteryTrackpad;
        if (resetDevice != NULL) {
            WdfObjectReference(resetDevice);
        }
    }
    WdfWaitLockRelease(DriverContext->HapticLock);

    if (resetDevice != NULL) {
        PtpFilterResetThreeFingerDrag(resetDevice);
        WdfObjectDereference(resetDevice);
    }

    if (device == NULL) {
        WdfWaitLockRelease(DriverContext->ReloadLock);
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "%!FUNC! Trackpad not ready for settings reload: %!STATUS!", status);
        return status;
    }

    status = PtpFilterApplyHapticFeedbackOnTarget(device, target);

    ExReleaseRundownProtection(&deviceContext->HapticRundown);
    WdfWaitLockRelease(DriverContext->ReloadLock);

    WdfObjectDereference(device);
    return status;
}

static NTSTATUS
PtpFilterControlGetBattery(
    _In_ PDRIVER_CONTEXT DriverContext,
    _In_ WDFREQUEST Request,
    _In_ size_t OutputBufferLength,
    _Out_ size_t* BytesReturned
)
{
    NTSTATUS status;

    *BytesReturned = 0;

    WdfWaitLockAcquire(DriverContext->HapticLock, NULL);
    status = STATUS_DEVICE_NOT_CONNECTED;
    if (DriverContext->BatteryTrackpad != NULL) {
        BATTERY_CONTEXT* battery = &PtpFilterGetContext(DriverContext->BatteryTrackpad)->Battery;
        LONG64 sample = InterlockedCompareExchange64(&battery->Cached, 0, 0);
        LONG epoch = InterlockedCompareExchange(&battery->Epoch, 0, 0);
        UCHAR level = 0;
        UCHAR rawFlags = 0;
        BOOLEAN hasFlags = FALSE;
        status = STATUS_DEVICE_NOT_READY;
        if (AmtUnpackBatteryCache(sample, epoch, &level, &rawFlags, &hasFlags)) {
            if (OutputBufferLength >= sizeof(AMT_BATTERY_INFO_V1)) {
                PAMT_BATTERY_INFO_V1 pBatteryInfo = NULL;
                status = WdfRequestRetrieveOutputBuffer(Request, sizeof(AMT_BATTERY_INFO_V1), (PVOID*)&pBatteryInfo, NULL);
                if (NT_SUCCESS(status)) {
                    pBatteryInfo->Level = (ULONG)level;
                    pBatteryInfo->ChargingState = hasFlags
                        ? (UCHAR)AmtParseBatteryChargingState(rawFlags, level)
                        : (UCHAR)AmtBatteryChargingUnknown;
                    pBatteryInfo->RawFlags = hasFlags ? rawFlags : 0;
                    pBatteryInfo->Version = AMT_BATTERY_IOCTL_VERSION_1;
                    pBatteryInfo->Reserved = 0;
                    *BytesReturned = sizeof(AMT_BATTERY_INFO_V1);
                }
            } else {
                PULONG pOutputBuffer = NULL;
                status = WdfRequestRetrieveOutputBuffer(Request, sizeof(ULONG), (PVOID*)&pOutputBuffer, NULL);
                if (NT_SUCCESS(status)) {
                    *pOutputBuffer = (ULONG)level;
                    *BytesReturned = sizeof(ULONG);
                }
            }
        }
    }
    WdfWaitLockRelease(DriverContext->HapticLock);

    return status;
}

VOID
PtpFilterEvtIoDeviceControl(
    _In_ WDFQUEUE Queue,
    _In_ WDFREQUEST Request,
    _In_ size_t OutputBufferLength,
    _In_ size_t InputBufferLength,
    _In_ ULONG IoControlCode
)
{
    NTSTATUS status = STATUS_SUCCESS;
    size_t bytesReturned = 0;
	WDFDEVICE controlDevice;
	WDFDRIVER driver;
	PDRIVER_CONTEXT driverContext;

    UNREFERENCED_PARAMETER(Queue);
	UNREFERENCED_PARAMETER(InputBufferLength);
	
	controlDevice = WdfIoQueueGetDevice(Queue);
	driver = WdfDeviceGetDriver(controlDevice);
	driverContext = PtpFilterDriverGetContext(driver);

    switch (IoControlCode)
    {
    case IOCTL_PTPFILTER_RELOAD_SETTINGS:
        status = PtpFilterControlReloadSettings(driverContext);
        break;
		
    case IOCTL_PTPFILTER_GET_BATTERY:
        status = PtpFilterControlGetBattery(driverContext, Request, OutputBufferLength, &bytesReturned);
        break;

	case IOCTL_PTPFILTER_ACTUATE:
		status = PtpFilterControlActuate(driverContext, Request, InputBufferLength);
		break;

    default:
        TraceEvents(TRACE_LEVEL_WARNING, TRACE_DRIVER, 
            "Unsupported IOCTL: 0x%08lX", IoControlCode);
        status = STATUS_INVALID_DEVICE_REQUEST;
        break;
    }

    WdfRequestCompleteWithInformation(Request, status, bytesReturned);
}

// Read-only battery device: opened by interactive users without elevation, so it accepts
// IOCTL_PTPFILTER_GET_BATTERY and rejects all other IOCTLs (settings reload, actuation, etc.).
VOID
PtpFilterEvtIoBatteryDeviceControl(
    _In_ WDFQUEUE Queue,
    _In_ WDFREQUEST Request,
    _In_ size_t OutputBufferLength,
    _In_ size_t InputBufferLength,
    _In_ ULONG IoControlCode
)
{
    NTSTATUS status;
    size_t bytesReturned = 0;
    PDRIVER_CONTEXT driverContext;

    UNREFERENCED_PARAMETER(InputBufferLength);

    driverContext = PtpFilterDriverGetContext(WdfDeviceGetDriver(WdfIoQueueGetDevice(Queue)));

    if (IoControlCode == IOCTL_PTPFILTER_GET_BATTERY) {
        status = PtpFilterControlGetBattery(driverContext, Request, OutputBufferLength, &bytesReturned);
    } else {
        TraceEvents(TRACE_LEVEL_WARNING, TRACE_DRIVER,
            "Unsupported IOCTL on the battery device: 0x%08lX", IoControlCode);
        status = STATUS_INVALID_DEVICE_REQUEST;
    }

    WdfRequestCompleteWithInformation(Request, status, bytesReturned);
}

// Haptic device: opened by unprivileged apps, so it accepts IOCTL_PTPFILTER_ACTUATE and nothing else.
VOID
PtpFilterEvtIoHapticDeviceControl(
    _In_ WDFQUEUE Queue,
    _In_ WDFREQUEST Request,
    _In_ size_t OutputBufferLength,
    _In_ size_t InputBufferLength,
    _In_ ULONG IoControlCode
)
{
	NTSTATUS status;
	PDRIVER_CONTEXT driverContext;

	UNREFERENCED_PARAMETER(OutputBufferLength);

	driverContext = PtpFilterDriverGetContext(WdfDeviceGetDriver(WdfIoQueueGetDevice(Queue)));

	if (IoControlCode == IOCTL_PTPFILTER_ACTUATE) {
		status = PtpFilterControlActuate(driverContext, Request, InputBufferLength);
	} else {
		TraceEvents(TRACE_LEVEL_WARNING, TRACE_DRIVER, "Unsupported IOCTL on the haptic device: 0x%08lX", IoControlCode);
		status = STATUS_INVALID_DEVICE_REQUEST;
	}

	WdfRequestComplete(Request, status);
}

NTSTATUS
PtpFilterControlDeviceQueueInitialize(
    _In_ WDFDEVICE Device,
    _In_ PFN_WDF_IO_QUEUE_IO_DEVICE_CONTROL EvtIoDeviceControl,
    _In_ WDF_IO_QUEUE_DISPATCH_TYPE DispatchType
)
{
    WDF_IO_QUEUE_CONFIG queueConfig;
    NTSTATUS status;
    WDFQUEUE queue;

    WDF_IO_QUEUE_CONFIG_INIT_DEFAULT_QUEUE(&queueConfig, DispatchType);
    queueConfig.EvtIoDeviceControl = EvtIoDeviceControl;

    status = WdfIoQueueCreate(Device,
                              &queueConfig,
                              WDF_NO_OBJECT_ATTRIBUTES,
                              &queue);

    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DRIVER, 
            "WdfIoQueueCreate failed: %!STATUS!", status);
    }

    return status;
}

static NTSTATUS
PtpFilterCreateNamedControlDevice(
    _In_ WDFDRIVER Driver,
    _In_ PCUNICODE_STRING DeviceName,
    _In_ PCUNICODE_STRING SymLink,
    _In_ PCUNICODE_STRING Sddl,
    _In_ PFN_WDF_IO_QUEUE_IO_DEVICE_CONTROL EvtIoDeviceControl,
    _In_ WDF_IO_QUEUE_DISPATCH_TYPE DispatchType,
    _In_opt_ PWDF_FILEOBJECT_CONFIG FileObjectConfig,
    _Out_ WDFDEVICE* Device
)
{
    NTSTATUS status;
    PWDFDEVICE_INIT deviceInit = NULL;
    WDFDEVICE controlDevice;
    WDF_OBJECT_ATTRIBUTES attributes;

    *Device = NULL;

    deviceInit = WdfControlDeviceInitAllocate(Driver, Sddl);
    if (deviceInit == NULL) {
        status = STATUS_INSUFFICIENT_RESOURCES;
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DRIVER, 
            "WdfControlDeviceInitAllocate failed");
        return status;
    }

    status = WdfDeviceInitAssignName(deviceInit, DeviceName);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DRIVER, 
            "WdfDeviceInitAssignName failed: %!STATUS!", status);
        WdfDeviceInitFree(deviceInit);
        return status;
    }

    if (FileObjectConfig != NULL) {
        WdfDeviceInitSetFileObjectConfig(deviceInit, FileObjectConfig, WDF_NO_OBJECT_ATTRIBUTES);
    }

    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    status = WdfDeviceCreate(&deviceInit, &attributes, &controlDevice);
    if (!NT_SUCCESS(status)) {
        // E.g. STATUS_OBJECT_NAME_COLLISION. On failure the init is still ours to free.
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DRIVER, 
            "WdfDeviceCreate (control) failed: %!STATUS!", status);
        WdfDeviceInitFree(deviceInit);
        return status;
    }

    status = WdfDeviceCreateSymbolicLink(controlDevice, SymLink);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DRIVER, 
            "WdfDeviceCreateSymbolicLink failed: %!STATUS!", status);
        WdfObjectDelete(controlDevice); 
        return status;
    }

    status = PtpFilterControlDeviceQueueInitialize(controlDevice, EvtIoDeviceControl, DispatchType);
    if (!NT_SUCCESS(status)) {
        WdfObjectDelete(controlDevice);
        return status;
    }

    WdfControlFinishInitializing(controlDevice);

    *Device = controlDevice;
    return STATUS_SUCCESS;
}

NTSTATUS
PtpFilterCreateControlDevice(
    _In_ WDFDRIVER Driver
)
{
    NTSTATUS status;
    WDFDEVICE controlDevice;
    WDFDEVICE batteryDevice;
    PDRIVER_CONTEXT driverContext;
    
    DECLARE_CONST_UNICODE_STRING(controlDeviceName, L"\\Device\\AmtPtpControlDeviceUm");
    DECLARE_CONST_UNICODE_STRING(controlDeviceSymLink, L"\\DosDevices\\AmtPtpControlDeviceUm");
    DECLARE_CONST_UNICODE_STRING(batteryDeviceName, L"\\Device\\AmtPtpBatteryDeviceUm");
    DECLARE_CONST_UNICODE_STRING(batteryDeviceSymLink, L"\\DosDevices\\AmtPtpBatteryDeviceUm");
    // SYSTEM and Administrators: all access. Interactive users: read-only access to query
    // battery status via IOCTL_PTPFILTER_GET_BATTERY without elevation.
    DECLARE_CONST_UNICODE_STRING(batteryDeviceSddl, L"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GR;;;IU)");

    status = PtpFilterCreateNamedControlDevice(Driver, &controlDeviceName, &controlDeviceSymLink,
        &SDDL_DEVOBJ_SYS_ALL_ADM_ALL, PtpFilterEvtIoDeviceControl, WdfIoQueueDispatchParallel, NULL, &controlDevice);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    driverContext = PtpFilterDriverGetContext(Driver);
    driverContext->ControlDevice = controlDevice;

    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DRIVER, 
        "Control device created successfully");

    // The read-only battery device is optional: if creation fails, keep the admin control device.
    if (driverContext->BatteryDevice == NULL) {
        NTSTATUS batteryStatus = PtpFilterCreateNamedControlDevice(Driver, &batteryDeviceName, &batteryDeviceSymLink,
            &batteryDeviceSddl, PtpFilterEvtIoBatteryDeviceControl, WdfIoQueueDispatchParallel, NULL, &batteryDevice);
        if (NT_SUCCESS(batteryStatus)) {
            driverContext->BatteryDevice = batteryDevice;
            TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DRIVER,
                "Battery device created successfully");
        } else {
            TraceEvents(TRACE_LEVEL_WARNING, TRACE_DRIVER,
                "Battery device not created: %!STATUS!, continuing without it", batteryStatus);
        }
    }
    
    return STATUS_SUCCESS;
}

VOID
PtpFilterDeleteControlDevice(
    _In_ WDFOBJECT Context
)
{
    PDRIVER_CONTEXT driverContext = PtpFilterDriverGetContext((WDFDRIVER)Context);
    WDFDEVICE controlDevice = NULL;
    WDFDEVICE batteryDevice = NULL;

    WdfWaitLockAcquire(driverContext->HapticLock, NULL);
    batteryDevice = driverContext->BatteryDevice;
    driverContext->BatteryDevice = NULL;
    controlDevice = driverContext->ControlDevice;
    driverContext->ControlDevice = NULL;
    WdfWaitLockRelease(driverContext->HapticLock);

    if (batteryDevice != NULL) {
        TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DRIVER, "Deleting Battery Device");
        WdfObjectDelete(batteryDevice);
    }

    if (controlDevice != NULL) {
        TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DRIVER, "Deleting Control Device");
        WdfObjectDelete(controlDevice);
    }
}

//
// Haptic device lifetime. It exists while a trackpad exists or an app holds it open, so a
// handle held across a reconnect stays valid and the name is never taken by a deleted device.
// All of it runs at PASSIVE_LEVEL under HapticLock.
//

static VOID
PtpFilterDeleteHapticDeviceIfUnused(
    _In_ PDRIVER_CONTEXT DriverContext
)
{
    if (DriverContext->HapticDevice != NULL && DriverContext->Trackpads == 0 && DriverContext->HapticHandles == 0) {
        TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DRIVER, "Deleting Haptic Device");
        WdfObjectDelete(DriverContext->HapticDevice);
        DriverContext->HapticDevice = NULL;
    }
}

static EVT_WDF_DEVICE_FILE_CREATE PtpFilterEvtHapticFileCreate;
static EVT_WDF_FILE_CLOSE PtpFilterEvtHapticFileClose;

static VOID
PtpFilterEvtHapticFileCreate(
    _In_ WDFDEVICE Device,
    _In_ WDFREQUEST Request,
    _In_ WDFFILEOBJECT FileObject
)
{
    NTSTATUS status = STATUS_SUCCESS;
    PDRIVER_CONTEXT driverContext = PtpFilterDriverGetContext(WdfDeviceGetDriver(Device));

    UNREFERENCED_PARAMETER(FileObject);

    WdfWaitLockAcquire(driverContext->HapticLock, NULL);
    if (Device == driverContext->HapticDevice) {
        driverContext->HapticHandles++;
    } else {
        // The open raced with the deletion of this device.
        status = STATUS_DELETE_PENDING;
    }
    WdfWaitLockRelease(driverContext->HapticLock);

    WdfRequestComplete(Request, status);
}

static IO_WORKITEM_ROUTINE PtpFilterHapticDeleteWorkItem;

static VOID
PtpFilterHapticDeleteWorkItem(
    _In_ PDEVICE_OBJECT DeviceObject,
    _In_opt_ PVOID Context
)
{
    PDRIVER_CONTEXT driverContext = PtpFilterDriverGetContext(WdfGetDriver());

    WdfWaitLockAcquire(driverContext->HapticLock, NULL);
    if (driverContext->HapticDevice != NULL && WdfDeviceWdmGetDeviceObject(driverContext->HapticDevice) == DeviceObject) {
        PtpFilterDeleteHapticDeviceIfUnused(driverContext);
    }
    WdfWaitLockRelease(driverContext->HapticLock);

    if (Context != NULL) {
        IoFreeWorkItem((PIO_WORKITEM)Context);
    }
}

static VOID
PtpFilterEvtHapticFileClose(
    _In_ WDFFILEOBJECT FileObject
)
{
    WDFDEVICE device = WdfFileObjectGetDevice(FileObject);
    PDRIVER_CONTEXT driverContext = PtpFilterDriverGetContext(WdfDeviceGetDriver(device));
    PIO_WORKITEM workItem;

    WdfWaitLockAcquire(driverContext->HapticLock, NULL);
    if (device == driverContext->HapticDevice) {
        driverContext->HapticHandles--;
        // The last handle closed after the last trackpad went away. Delete the device from a
        // work item rather than from its own close callback; the work item references the
        // device object, so the driver can't unload before it runs.
        if (driverContext->HapticHandles == 0 && driverContext->Trackpads == 0) {
            workItem = IoAllocateWorkItem(WdfDeviceWdmGetDeviceObject(device));
            if (workItem != NULL) {
                IoQueueWorkItem(workItem, PtpFilterHapticDeleteWorkItem, DelayedWorkQueue, workItem);
            } else {
                TraceEvents(TRACE_LEVEL_WARNING, TRACE_DRIVER, "IoAllocateWorkItem failed, Haptic Device kept until the next trackpad");
            }
        }
    }
    WdfWaitLockRelease(driverContext->HapticLock);
}

VOID
PtpFilterHapticTrackpadAdded(
    _In_ WDFDRIVER Driver
)
{
    NTSTATUS status;
    PDRIVER_CONTEXT driverContext = PtpFilterDriverGetContext(Driver);
    WDF_FILEOBJECT_CONFIG fileConfig;
    WDFDEVICE hapticDevice;
    PCUNICODE_STRING hapticDeviceSddl;

    DECLARE_CONST_UNICODE_STRING(hapticDeviceName, L"\\Device\\AmtPtpHapticDeviceUm");
    DECLARE_CONST_UNICODE_STRING(hapticDeviceSymLink, L"\\DosDevices\\AmtPtpHapticDeviceUm");
    // SYSTEM and Administrators: all access. Interactive users: read/write, so that an app
    // running in the user's session can fire the actuator without elevation.
    DECLARE_CONST_UNICODE_STRING(hapticDeviceSddlNonAdmin, L"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;IU)");

    // Non-admins may open \\.\AmtPtpHapticDeviceUm only when the AllowNonAdminAccess
    // setting is present and non-zero; otherwise keep it admin-only, like the control device.
    hapticDeviceSddl = (PtpFilterReadSettingValue(L"AllowNonAdminAccess", 0) != 0)
        ? &hapticDeviceSddlNonAdmin
        : &SDDL_DEVOBJ_SYS_ALL_ADM_ALL;

    WdfWaitLockAcquire(driverContext->HapticLock, NULL);

    driverContext->Trackpads++;

    // The haptic device is optional: the trackpad, settings and battery work without it.
    // If it can't be created now, the next trackpad device retries.
    if (driverContext->HapticDevice == NULL) {
        WDF_FILEOBJECT_CONFIG_INIT(&fileConfig, PtpFilterEvtHapticFileCreate, PtpFilterEvtHapticFileClose, WDF_NO_EVENT_CALLBACK);
        status = PtpFilterCreateNamedControlDevice(Driver, &hapticDeviceName, &hapticDeviceSymLink,
            hapticDeviceSddl, PtpFilterEvtIoHapticDeviceControl, WdfIoQueueDispatchSequential, &fileConfig, &hapticDevice);
        if (NT_SUCCESS(status)) {
            driverContext->HapticDevice = hapticDevice;
            driverContext->HapticHandles = 0;
            TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DRIVER, "Haptic device created successfully");
        } else {
            TraceEvents(TRACE_LEVEL_WARNING, TRACE_DRIVER, 
                "Haptic device not created: %!STATUS!, continuing without it", status);
        }
    }

    WdfWaitLockRelease(driverContext->HapticLock);
}

VOID
PtpFilterHapticTrackpadStarted(
    _In_ WDFDEVICE Device
)
{
    PDRIVER_CONTEXT driverContext = PtpFilterDriverGetContext(WdfDeviceGetDriver(Device));
    PDEVICE_CONTEXT deviceContext = PtpFilterGetContext(Device);

    WdfWaitLockAcquire(driverContext->HapticLock, NULL);
    if (!deviceContext->HapticStopping && deviceContext->HapticIoTarget != NULL) {
        if (InterlockedExchange(&deviceContext->HapticStopped, 0) != 0) {
            ExReInitializeRundownProtection(&deviceContext->HapticRundown);
        }
        if (driverContext->HapticTrackpad == NULL) {
            driverContext->HapticTrackpad = Device;
        }
    }
    WdfWaitLockRelease(driverContext->HapticLock);
}

static VOID
PtpFilterHapticTrackpadQuiesce(
    _In_ WDFDEVICE Device
)
{
    PDEVICE_CONTEXT deviceContext = PtpFilterGetContext(Device);

    if (InterlockedExchange(&deviceContext->HapticStopped, 1) != 0) {
        return;
    }

    // Cancel any in-flight actuation on this device's dedicated target before waiting for
    // rundown release, so an unresponsive Bluetooth send cannot stall PnP teardown.
    if (deviceContext->HapticIoTarget != NULL) {
        WdfIoTargetPurge(deviceContext->HapticIoTarget, WdfIoTargetPurgeIo);
    }

    ExWaitForRundownProtectionRelease(&deviceContext->HapticRundown);
}

VOID
PtpFilterHapticTrackpadStopped(
    _In_ WDFDEVICE Device
)
{
    PDRIVER_CONTEXT driverContext = PtpFilterDriverGetContext(WdfDeviceGetDriver(Device));

    WdfWaitLockAcquire(driverContext->HapticLock, NULL);
    if (driverContext->HapticTrackpad == Device) {
        driverContext->HapticTrackpad = NULL;
    }
    WdfWaitLockRelease(driverContext->HapticLock);

    // Purge and wait outside HapticLock to avoid deadlocking with in-flight actuations.
    PtpFilterHapticTrackpadQuiesce(Device);
}

VOID
PtpFilterHapticTrackpadRemoved(
    _In_ WDFDEVICE Device
)
{
    PDRIVER_CONTEXT driverContext = PtpFilterDriverGetContext(WdfDeviceGetDriver(Device));
    PDEVICE_CONTEXT deviceContext = PtpFilterGetContext(Device);

    WdfWaitLockAcquire(driverContext->HapticLock, NULL);
    deviceContext->HapticStopping = TRUE;
    if (driverContext->HapticTrackpad == Device) {
        driverContext->HapticTrackpad = NULL;
    }
    if (driverContext->BatteryTrackpad == Device) {
        driverContext->BatteryTrackpad = NULL;
    }
    driverContext->Trackpads--;
    // With a handle still open the device stays, and the last close deletes it.
    PtpFilterDeleteHapticDeviceIfUnused(driverContext);
    WdfWaitLockRelease(driverContext->HapticLock);

    PtpFilterHapticTrackpadQuiesce(Device);
}

VOID
PtpFilterBatteryTrackpadStarted(
    _In_ WDFDEVICE Device
)
{
    PDRIVER_CONTEXT driverContext = PtpFilterDriverGetContext(WdfDeviceGetDriver(Device));

    WdfWaitLockAcquire(driverContext->HapticLock, NULL);
    if (driverContext->BatteryTrackpad == NULL) {
        driverContext->BatteryTrackpad = Device;
    }
    WdfWaitLockRelease(driverContext->HapticLock);
}

VOID
PtpFilterBatteryTrackpadStopped(
    _In_ WDFDEVICE Device
)
{
    PDRIVER_CONTEXT driverContext = PtpFilterDriverGetContext(WdfDeviceGetDriver(Device));

    WdfWaitLockAcquire(driverContext->HapticLock, NULL);
    if (driverContext->BatteryTrackpad == Device) {
        driverContext->BatteryTrackpad = NULL;
    }
    WdfWaitLockRelease(driverContext->HapticLock);
}
