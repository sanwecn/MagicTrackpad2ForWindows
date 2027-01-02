// Driver.c: Common entry point and WPP trace filter handler

#include <Driver.h>
#include "Driver.tmh"

#ifdef ALLOC_PRAGMA
#pragma alloc_text (INIT, DriverEntry)
#pragma alloc_text (PAGE, PtpFilterEvtDeviceAdd)
#pragma alloc_text (PAGE, PtpFilterEvtDriverContextCleanup)
#endif

NTSTATUS
DriverEntry(
    _In_ PDRIVER_OBJECT  DriverObject,
    _In_ PUNICODE_STRING RegistryPath
)
{
    NTSTATUS status;
    WDF_DRIVER_CONFIG config;
    WDF_OBJECT_ATTRIBUTES attributes;
	WDFDRIVER driver;

    PAGED_CODE();

    // Initialize WPP
    WPP_INIT_TRACING(DriverObject, RegistryPath);

    // Register a cleanup callback
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attributes, DRIVER_CONTEXT);
    attributes.EvtCleanupCallback = PtpFilterEvtDriverContextCleanup;

    // Register WDF driver
    WDF_DRIVER_CONFIG_INIT(&config, PtpFilterEvtDeviceAdd);
    status = WdfDriverCreate(DriverObject, RegistryPath, &attributes, &config, &driver);

    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DRIVER, "WdfDriverCreate failed %!STATUS!", status);
        WPP_CLEANUP(DriverObject);
        return status;
    }

    // From here a failure deletes the driver object, and its cleanup callback stops WPP.
    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ParentObject = driver;
    status = WdfWaitLockCreate(&attributes, &PtpFilterDriverGetContext(driver)->HapticLock);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DRIVER, "WdfWaitLockCreate failed %!STATUS!", status);
        return status;
    }

    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ParentObject = driver;
    status = WdfWaitLockCreate(&attributes, &PtpFilterDriverGetContext(driver)->ReloadLock);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DRIVER, "WdfWaitLockCreate (ReloadLock) failed %!STATUS!", status);
        return status;
    }

    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ParentObject = driver;
    status = WdfSpinLockCreate(&attributes, &PtpFilterDriverGetContext(driver)->SettingsLock);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DRIVER, "WdfSpinLockCreate (SettingsLock) failed %!STATUS!", status);
        return status;
    }

    PtpFilterPublishHapticSettings(
        PtpFilterDriverGetContext(driver),
        PTP_DEFAULT_FEEDBACK_CLICK,
        PTP_DEFAULT_FEEDBACK_RELEASE
    );
    PtpFilterDriverGetContext(driver)->ThreeFingerDragReleaseDelayMs = TFD_DEFAULT_RELEASE_DELAY_MS;
	
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DRIVER, "%!FUNC! Driver Initialized");
    return STATUS_SUCCESS;
}

NTSTATUS
PtpFilterEvtDeviceAdd(
    _In_    WDFDRIVER       Driver,
    _Inout_ PWDFDEVICE_INIT DeviceInit
)
{
    NTSTATUS status;

    PAGED_CODE();
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DRIVER, "%!FUNC! Entry");

    // We do not own power control.
    // In addition we do not own every I/O request.
    WdfFdoInitSetFilter(DeviceInit);

    // Create the device.
    status = PtpFilterCreateDevice(DeviceInit, Driver);

    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DRIVER, "%!FUNC! Exit");
    return status;
}

VOID
PtpFilterEvtDriverContextCleanup(
    _In_ WDFOBJECT DriverObject
)
{
    PAGED_CODE();
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DRIVER, "%!FUNC! Cleanup");

    //
    // Stop WPP Tracing
    //
    WPP_CLEANUP(WdfDriverWdmGetDriverObject((WDFDRIVER)DriverObject));
}

ULONG
PtpFilterReadSettingValue(
    _In_ PWCHAR SettingName,
    _In_ ULONG DefaultValue
)
{
    WDFKEY key = NULL;
    NTSTATUS status;
    ULONG value = DefaultValue;
    UNICODE_STRING valueName;

    PAGED_CODE();
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DRIVER, "%!FUNC! Entry (%ws)", SettingName);

    // Open the Parameters Registry Key
    status = WdfDriverOpenParametersRegistryKey(
        WdfGetDriver(),
        KEY_READ,
        WDF_NO_OBJECT_ATTRIBUTES,
        &key
    );

    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DRIVER, "%!FUNC! WdfDriverOpenParametersRegistryKey failed with %!STATUS!", status);
        goto exit;
    }

    RtlInitUnicodeString(&valueName, SettingName);

    status = WdfRegistryQueryULong(key, &valueName, &value);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DRIVER, "%!FUNC! WdfRegistryQueryULong failed with %!STATUS! - Using default", status);
        value = DefaultValue;
    } else {
        TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DRIVER, "%!FUNC! Read value of %ws is %u", SettingName, value);
    }

exit:
    if (key != NULL) {
        WdfRegistryClose(key);
    }

    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DRIVER, "%!FUNC! Exit");
    return value;
}

VOID
PtpFilterReadSettings(
	_Inout_ PDRIVER_CONTEXT DriverContext
)
{
	LONG readSequence;
	PTP_SETTINGS_SNAPSHOT snapshot;

	readSequence = PtpFilterBeginSettingsRead(DriverContext);

	snapshot.ButtonDisabled = PtpFilterReadSettingValue(L"ButtonDisabled", PTP_DEFAULT_BUTTON_DISABLED) ? TRUE : FALSE;
	snapshot.StopPressure = PtpFilterReadSettingValue(L"StopPressure", PTP_DEFAULT_STOP_PRESSURE);
	snapshot.StopSize = PtpFilterReadSettingValue(L"StopSize", PTP_DEFAULT_STOP_SIZE);
	snapshot.IgnoreButtonFinger = PtpFilterReadSettingValue(L"IgnoreButtonFinger", PTP_DEFAULT_IGNORE_BUTTON_FINGER) ? TRUE : FALSE;
	snapshot.IgnoreNearFingers = PtpFilterReadSettingValue(L"IgnoreNearFingers", PTP_DEFAULT_IGNORE_NEAR_FINGERS) ? TRUE : FALSE;
	snapshot.PalmRejection = PtpFilterReadSettingValue(L"PalmRejection", PTP_DEFAULT_PALM_REJECTION) ? TRUE : FALSE;
	snapshot.InvertMovement = PtpFilterReadSettingValue(L"InvertMovement", PTP_DEFAULT_INVERT_MOVEMENT) ? TRUE : FALSE;
	snapshot.FeedbackClick = PtpFilterReadSettingValue(L"FeedbackClick", PTP_DEFAULT_FEEDBACK_CLICK);
	snapshot.FeedbackRelease = PtpFilterReadSettingValue(L"FeedbackRelease", PTP_DEFAULT_FEEDBACK_RELEASE);
	snapshot.ThreeFingerDrag = PtpFilterReadSettingValue(L"ThreeFingerDrag", PTP_DEFAULT_THREE_FINGER_DRAG) ? TRUE : FALSE;
	snapshot.ThreeFingerDragReleaseDelayMs = TfdClampReleaseDelay(
		PtpFilterReadSettingValue(L"ThreeFingerDragReleaseDelayMs", PTP_DEFAULT_THREE_FINGER_DRAG_DELAY)
	);

	(void)PtpFilterPublishSettingsSnapshot(DriverContext, readSequence, &snapshot);
}
