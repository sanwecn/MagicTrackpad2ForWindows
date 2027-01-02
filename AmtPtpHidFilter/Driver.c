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
    PtpFilterDriverGetContext(driver)->ThreeFingerDragReleaseDelayMs = PTP_DEFAULT_THREE_FINGER_DRAG_DELAY;
	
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

static
ULONG
PtpFilterReadSettingValueFromKey(
    _In_ WDFKEY Key,
    _In_ PCWSTR SettingName,
    _In_ ULONG DefaultValue
)
{
    NTSTATUS status;
    ULONG value = DefaultValue;
    UNICODE_STRING valueName;

    PAGED_CODE();

    RtlInitUnicodeString(&valueName, SettingName);

    status = WdfRegistryQueryULong(Key, &valueName, &value);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DRIVER, "%!FUNC! WdfRegistryQueryULong (%ws) failed with %!STATUS! - Using default", SettingName, status);
        value = DefaultValue;
    } else {
        TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DRIVER, "%!FUNC! Read value of %ws is %u", SettingName, value);
    }

    return value;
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

    value = PtpFilterReadSettingValueFromKey(key, SettingName, DefaultValue);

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
	WDFKEY key = NULL;
	NTSTATUS status;
	LONG readSequence;
	PTP_SETTINGS_SNAPSHOT snapshot;

	PAGED_CODE();

	RtlZeroMemory(&snapshot, sizeof(snapshot));
	readSequence = PtpFilterBeginSettingsRead(DriverContext);

	status = WdfDriverOpenParametersRegistryKey(
		WdfGetDriver(),
		KEY_READ,
		WDF_NO_OBJECT_ATTRIBUTES,
		&key
	);

	if (!NT_SUCCESS(status)) {
		TraceEvents(
			TRACE_LEVEL_ERROR,
			TRACE_DRIVER,
			"%!FUNC! WdfDriverOpenParametersRegistryKey failed with %!STATUS! - Using defaults",
			status
		);
		snapshot.ButtonDisabled = PTP_DEFAULT_BUTTON_DISABLED ? TRUE : FALSE;
		snapshot.StopPressure = PTP_DEFAULT_STOP_PRESSURE;
		snapshot.StopSize = PTP_DEFAULT_STOP_SIZE;
		snapshot.IgnoreButtonFinger = PTP_DEFAULT_IGNORE_BUTTON_FINGER ? TRUE : FALSE;
		snapshot.IgnoreNearFingers = PTP_DEFAULT_IGNORE_NEAR_FINGERS ? TRUE : FALSE;
		snapshot.PalmRejection = PTP_DEFAULT_PALM_REJECTION ? TRUE : FALSE;
		snapshot.InvertMovement = PTP_DEFAULT_INVERT_MOVEMENT ? TRUE : FALSE;
		snapshot.FeedbackClick = PTP_DEFAULT_FEEDBACK_CLICK;
		snapshot.FeedbackRelease = PTP_DEFAULT_FEEDBACK_RELEASE;
		snapshot.ThreeFingerDrag = PTP_DEFAULT_THREE_FINGER_DRAG ? TRUE : FALSE;
		snapshot.ThreeFingerDragReleaseDelayMs = TfdClampReleaseDelay(PTP_DEFAULT_THREE_FINGER_DRAG_DELAY);
	} else {
		snapshot.ButtonDisabled = PtpFilterReadSettingValueFromKey(key, PTP_SETTING_BUTTON_DISABLED, PTP_DEFAULT_BUTTON_DISABLED) ? TRUE : FALSE;
		snapshot.StopPressure = PtpFilterReadSettingValueFromKey(key, PTP_SETTING_STOP_PRESSURE, PTP_DEFAULT_STOP_PRESSURE);
		snapshot.StopSize = PtpFilterReadSettingValueFromKey(key, PTP_SETTING_STOP_SIZE, PTP_DEFAULT_STOP_SIZE);
		snapshot.IgnoreButtonFinger = PtpFilterReadSettingValueFromKey(key, PTP_SETTING_IGNORE_BUTTON_FINGER, PTP_DEFAULT_IGNORE_BUTTON_FINGER) ? TRUE : FALSE;
		snapshot.IgnoreNearFingers = PtpFilterReadSettingValueFromKey(key, PTP_SETTING_IGNORE_NEAR_FINGERS, PTP_DEFAULT_IGNORE_NEAR_FINGERS) ? TRUE : FALSE;
		snapshot.PalmRejection = PtpFilterReadSettingValueFromKey(key, PTP_SETTING_PALM_REJECTION, PTP_DEFAULT_PALM_REJECTION) ? TRUE : FALSE;
		snapshot.InvertMovement = PtpFilterReadSettingValueFromKey(key, PTP_SETTING_INVERT_MOVEMENT, PTP_DEFAULT_INVERT_MOVEMENT) ? TRUE : FALSE;
		snapshot.FeedbackClick = PtpFilterReadSettingValueFromKey(key, PTP_SETTING_FEEDBACK_CLICK, PTP_DEFAULT_FEEDBACK_CLICK);
		snapshot.FeedbackRelease = PtpFilterReadSettingValueFromKey(key, PTP_SETTING_FEEDBACK_RELEASE, PTP_DEFAULT_FEEDBACK_RELEASE);
		snapshot.ThreeFingerDrag = PtpFilterReadSettingValueFromKey(key, PTP_SETTING_THREE_FINGER_DRAG, PTP_DEFAULT_THREE_FINGER_DRAG) ? TRUE : FALSE;
		snapshot.ThreeFingerDragReleaseDelayMs = TfdClampReleaseDelay(
			PtpFilterReadSettingValueFromKey(key, PTP_SETTING_THREE_FINGER_DRAG_RELEASE_DELAY_MS, PTP_DEFAULT_THREE_FINGER_DRAG_DELAY)
		);
		WdfRegistryClose(key);
	}

	(void)PtpFilterPublishSettingsSnapshot(DriverContext, readSequence, &snapshot);
}
