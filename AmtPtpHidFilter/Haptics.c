// Haptics.c: Dedicated haptic I/O target, 0xF2 0x22/0x23 feedback configuration,
// 0xF2 0x53 actuation, and deferred post-recovery haptic work item.

#include <Driver.h>
#include "Haptics.tmh"

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID
PtpFilterHapticInitRundown(
    _In_ PDEVICE_CONTEXT DeviceContext
)
{
    PAGED_CODE();
    ExInitializeRundownProtection(&DeviceContext->Haptic.HapticRundown);
}

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS
PtpFilterHapticInitialize(
    _In_ WDFDEVICE Device
)
{
    NTSTATUS status;
    PDEVICE_CONTEXT deviceContext = PtpFilterGetContext(Device);
    WDF_WORKITEM_CONFIG workitemConfig;
    WDF_OBJECT_ATTRIBUTES attributes;

    PAGED_CODE();

    // Initialize deferred haptic feedback workitem
    WDF_WORKITEM_CONFIG_INIT(&workitemConfig, PtpFilterHapticWorkItemCallback);
    workitemConfig.AutomaticSerialization = FALSE;
    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ParentObject = Device;
    status = WdfWorkItemCreate(&workitemConfig, &attributes, &deviceContext->Haptic.HapticFeedbackWorkItem);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfWorkItemCreate (haptic) failed: %!STATUS!", status);
        return status;
    }

    // Initialize haptic feedback state lock
    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ParentObject = Device;
    status = WdfWaitLockCreate(&attributes, &deviceContext->Haptic.HapticFeedbackLock);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE, "WdfWaitLockCreate (haptic) failed: %!STATUS!", status);
        return status;
    }

    deviceContext->Haptic.HapticGeneration = 1;
    deviceContext->Haptic.AppliedFeedbackClickGeneration = 0;
    deviceContext->Haptic.AppliedFeedbackReleaseGeneration = 0;
    deviceContext->Haptic.HapticFeedbackEnabled = FALSE;

    return STATUS_SUCCESS;
}

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS
PtpFilterHapticTargetInitialize(
    _In_ WDFDEVICE Device
)
{
    PDEVICE_CONTEXT deviceContext = PtpFilterGetContext(Device);
    WDF_IO_TARGET_OPEN_PARAMS openParams;
    WDFIOTARGET target = NULL;
    NTSTATUS status;

    PAGED_CODE();

    if (deviceContext->Haptic.HapticIoTarget != NULL) {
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

    deviceContext->Haptic.HapticIoTarget = target;
    return STATUS_SUCCESS;
}

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS
PtpFilterHapticTargetRestart(
    _In_ WDFDEVICE Device
)
{
    PDEVICE_CONTEXT deviceContext = PtpFilterGetContext(Device);
    NTSTATUS status;

    PAGED_CODE();

    if (deviceContext->Haptic.HapticIoTarget == NULL) {
        return PtpFilterHapticTargetInitialize(Device);
    }

    status = WdfIoTargetStart(deviceContext->Haptic.HapticIoTarget);
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_WARNING, TRACE_DEVICE, "%!FUNC! WdfIoTargetStart failed: %!STATUS!", status);
    }

    return status;
}

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID
PtpFilterHapticEnable(
    _In_ PDEVICE_CONTEXT DeviceContext
)
{
    PAGED_CODE();

    // Allow per-device haptic configuration writes before publishing the trackpad to
    // control IOCTLs.
    WdfWaitLockAcquire(DeviceContext->Haptic.HapticFeedbackLock, NULL);
    DeviceContext->Haptic.HapticFeedbackEnabled = TRUE;
    WdfWaitLockRelease(DeviceContext->Haptic.HapticFeedbackLock);
}

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID
PtpFilterHapticCleanup(
    _In_ PDEVICE_CONTEXT DeviceContext
)
{
    PAGED_CODE();

    // Wait for any in-flight PtpFilterSetHapticFeedback on this device and prevent any
    // late haptic configuration write from touching an I/O target during teardown.
    WdfWaitLockAcquire(DeviceContext->Haptic.HapticFeedbackLock, NULL);
    DeviceContext->Haptic.HapticFeedbackEnabled = FALSE;
    WdfWaitLockRelease(DeviceContext->Haptic.HapticFeedbackLock);

    if (DeviceContext->Haptic.HapticFeedbackWorkItem != NULL) {
        WdfWorkItemFlush(DeviceContext->Haptic.HapticFeedbackWorkItem);
    }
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
    return PtpFilterSendHidReport(PtpFilterGetContext(Device)->Haptic.HapticIoTarget, IOCTL_HID_WRITE_REPORT, ReportId, pReportData, ReportDataSize, WDF_REL_TIMEOUT_IN_SEC(3));
}

// Caller must hold DeviceContext->Haptic.HapticFeedbackLock at PASSIVE_LEVEL.
// See the centralized lock-ordering contract in Device.h.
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

    if (!DeviceContext->Haptic.HapticFeedbackEnabled || IoTarget == NULL) {
        TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Device is stopping or not started");
        return STATUS_DEVICE_NOT_CONNECTED;
    }

    epoch = PtpFilterRecoveryGetPowerEpoch(DeviceContext);
    if ((epoch & 1) == 0) {
        TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Device not in active power epoch (%ld)", epoch);
        return STATUS_DEVICE_NOT_READY;
    }

    generation = InterlockedCompareExchange(&DeviceContext->Haptic.HapticGeneration, 0, 0);
    updateClick = (DeviceContext->Haptic.AppliedFeedbackClickGeneration != generation ||
                   DeviceContext->Haptic.AppliedFeedbackClick != FeedbackClick);
    updateRelease = (DeviceContext->Haptic.AppliedFeedbackReleaseGeneration != generation ||
                     DeviceContext->Haptic.AppliedFeedbackRelease != FeedbackRelease);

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

        if (PtpFilterRecoveryGetPowerEpoch(DeviceContext) != epoch) {
            TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Power epoch changed during click report (%ld)", epoch);
            return STATUS_DEVICE_NOT_READY;
        }

        DeviceContext->Haptic.AppliedFeedbackClick = FeedbackClick;
        DeviceContext->Haptic.AppliedFeedbackClickGeneration = generation;
    }

    if (updateRelease) {
        if (PtpFilterRecoveryGetPowerEpoch(DeviceContext) != epoch) {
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

        if (PtpFilterRecoveryGetPowerEpoch(DeviceContext) != epoch) {
            TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "%!FUNC! Power epoch changed during release report (%ld)", epoch);
            return STATUS_DEVICE_NOT_READY;
        }

        DeviceContext->Haptic.AppliedFeedbackRelease = FeedbackRelease;
        DeviceContext->Haptic.AppliedFeedbackReleaseGeneration = generation;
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
    WdfWaitLockAcquire(deviceContext->Haptic.HapticFeedbackLock, NULL);
    PtpFilterReadHapticSettings(driverContext, &feedbackClick, &feedbackRelease);
    status = PtpFilterSetHapticFeedbackLocked(deviceContext, IoTarget, feedbackClick, feedbackRelease);
    WdfWaitLockRelease(deviceContext->Haptic.HapticFeedbackLock);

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
    WdfWaitLockAcquire(deviceContext->Haptic.HapticFeedbackLock, NULL);
    status = PtpFilterSetHapticFeedbackLocked(deviceContext, deviceContext->HidIoTarget, FeedbackClick, FeedbackRelease);
    WdfWaitLockRelease(deviceContext->Haptic.HapticFeedbackLock);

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

VOID
PtpFilterHapticWorkItemCallback(
    _In_ WDFWORKITEM WorkItem
)
{
    WDFDEVICE device;
    PDEVICE_CONTEXT deviceContext;
    WDFIOTARGET target = NULL;

    PAGED_CODE();

    device = WdfWorkItemGetParentObject(WorkItem);
    deviceContext = PtpFilterGetContext(device);

    // Clear before applying so a new recovery completing while this callback runs can
    // re-enqueue the work item for the new generation.
    InterlockedExchange(&deviceContext->Haptic.HapticFeedbackInProgress, 0);

    if (!PtpFilterRecoveryIsActiveAndConfigured(deviceContext, NULL, NULL) ||
        deviceContext->VendorID != HID_VID_APPLE_BT) {
        return;
    }

    if (deviceContext->Haptic.HapticIoTarget != NULL &&
        ExAcquireRundownProtection(&deviceContext->Haptic.HapticRundown)) {
        target = deviceContext->Haptic.HapticIoTarget;
        (void)PtpFilterApplyHapticFeedbackOnTarget(device, target);
        ExReleaseRundownProtection(&deviceContext->Haptic.HapticRundown);
    }
}
