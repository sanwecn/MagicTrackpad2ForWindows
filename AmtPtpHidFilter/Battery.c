// Periodic battery telemetry. The touch read queue is independent of this target.
#include <Driver.h>

#include "Battery.tmh"

#include <devpropdef.h>

#define AMT_BATTERY_POLL_INTERVAL_SEC 60
#define AMT_BATTERY_REQUEST_TIMEOUT_SEC 1

// Battery percentage property used by Windows Bluetooth device enumeration.
static const DEVPROPKEY AmtBatteryPercentKey = {
    {0x104ea319, 0x6ee2, 0x4701, {0xbd, 0x47, 0x8d, 0xdb, 0xf4, 0x25, 0xbb, 0xe5}}, 2
};

// System.Devices.BatteryLife (PKEY_Devices_BatteryLife), a BYTE percentage.
// https://learn.microsoft.com/windows/win32/properties/props-system-devices-batterylife
static const DEVPROPKEY AmtBatteryLifeKey = {
    {0x49cd1f76, 0x5626, 0x4b17, {0xa4, 0xe8, 0x18, 0xb4, 0xaa, 0x1a, 0x22, 0x13}}, 10
};

static EVT_WDF_TIMER BatteryTick;
static EVT_WDF_REQUEST_COMPLETION_ROUTINE BatteryComplete;
static IO_WORKITEM_ROUTINE BatteryPublish;

static VOID BatteryDone(PDEVICE_CONTEXT context)
{
    WDFDEVICE device = context->Device;
    InterlockedExchange(&context->Battery.Busy, 0);
    WdfObjectDereference(device);
}

static VOID BatteryPublish(PDEVICE_OBJECT associatedDevice, PVOID argument)
{
    PDEVICE_CONTEXT context = (PDEVICE_CONTEXT)argument;
    BATTERY_CONTEXT* battery = &context->Battery;
    UCHAR level = battery->Report[2];
    UCHAR rawFlags = battery->Report[1];
    LONG sampleEpoch = battery->SampleEpoch;
    NTSTATUS first, second;
    UNREFERENCED_PARAMETER(associatedDevice);

    // This native work item holds its own PDO and device-context references.
    // PnP callbacks never wait for a property write on the PnP manager.
    if (InterlockedCompareExchange(&battery->Epoch, 0, 0) == sampleEpoch) {
        first = IoSetDevicePropertyData(battery->Pdo, &AmtBatteryPercentKey, LOCALE_NEUTRAL,
            0, DEVPROP_TYPE_BYTE, sizeof(level), &level);
        second = IoSetDevicePropertyData(battery->Pdo, &AmtBatteryLifeKey, LOCALE_NEUTRAL,
            0, DEVPROP_TYPE_BYTE, sizeof(level), &level);
        if (NT_SUCCESS(first) && NT_SUCCESS(second)) {
            InterlockedExchange64(&battery->Published, AmtPackBatteryCache(sampleEpoch, level, rawFlags));
        }
        TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "Battery %u (flags 0x%02X), properties %!STATUS! / %!STATUS!",
            (ULONG)level, (ULONG)rawFlags, first, second);
    }
    ObDereferenceObject(battery->Pdo);
    IoFreeWorkItem(battery->Work);
    BatteryDone(context);
}

static BOOLEAN BatteryTryQueuePublish(PDEVICE_CONTEXT context, LONG epoch, UCHAR level)
{
    BATTERY_CONTEXT* battery = &context->Battery;
    LONG64 published = InterlockedCompareExchange64(&battery->Published, 0, 0);

    if (!AmtBatteryNeedsPublish(published, epoch, level) || context->WdmDeviceObject == NULL) {
        return FALSE;
    }

    battery->Work = IoAllocateWorkItem(context->WdmDeviceObject);
    if (battery->Work == NULL) {
        return FALSE;
    }

    battery->Pdo = WdfDeviceWdmGetPhysicalDevice(context->Device);
    ObReferenceObject(battery->Pdo);
    IoQueueWorkItem(battery->Work, BatteryPublish, DelayedWorkQueue, context);
    return TRUE;
}

static VOID BatteryComplete(WDFREQUEST request, WDFIOTARGET target,
    PWDF_REQUEST_COMPLETION_PARAMS params, WDFCONTEXT argument)
{
    PDEVICE_CONTEXT context = (PDEVICE_CONTEXT)argument;
    BATTERY_CONTEXT* battery = &context->Battery;
    NTSTATUS status = params->IoStatus.Status;
    SIZE_T length = params->IoStatus.Information;
    LONG64 sample;
    UNREFERENCED_PARAMETER(target);
    WdfObjectDelete(request);
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "Battery read %!STATUS!, bytes=%Iu", status, length);
    if (NT_SUCCESS(status) && battery->SampleEpoch == InterlockedCompareExchange(&battery->Epoch, 0, 0) &&
        length <= sizeof(battery->Report) && AmtIsValidBatteryReport(battery->Report, length)) {
        sample = AmtPackBatteryCache(battery->SampleEpoch, battery->Report[2], battery->Report[1]);
        InterlockedExchange64(&battery->Cached, sample);
        if (BatteryTryQueuePublish(context, battery->SampleEpoch, battery->Report[2])) {
            return;
        }
    }
    BatteryDone(context);
}

VOID PtpBatteryUpdateFromInputReport(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_reads_bytes_(BufferLength) const UCHAR* Buffer,
    _In_ SIZE_T BufferLength
)
{
    BATTERY_CONTEXT* battery;
    LONG epoch;
    LONG64 sample;
    LONG64 published;

    if (DeviceContext == NULL || !AmtIsValidBatteryReport(Buffer, BufferLength)) {
        return;
    }

    battery = &DeviceContext->Battery;
    epoch = InterlockedCompareExchange(&battery->Epoch, 0, 0);
    if (!(epoch & 1)) {
        return;
    }

    sample = AmtPackBatteryCache(epoch, Buffer[2], Buffer[1]);
    InterlockedExchange64(&battery->Cached, sample);

    published = InterlockedCompareExchange64(&battery->Published, 0, 0);
    if (!AmtBatteryNeedsPublish(published, epoch, Buffer[2])) {
        return;
    }

    if (InterlockedCompareExchange(&battery->Busy, 1, 0) != 0) {
        return;
    }

    if (InterlockedCompareExchange(&battery->Epoch, 0, 0) != epoch) {
        InterlockedExchange(&battery->Busy, 0);
        return;
    }

    WdfObjectReference(DeviceContext->Device);
    battery->SampleEpoch = epoch;
    battery->Report[0] = Buffer[0];
    battery->Report[1] = Buffer[1];
    battery->Report[2] = Buffer[2];

    if (!BatteryTryQueuePublish(DeviceContext, epoch, Buffer[2])) {
        BatteryDone(DeviceContext);
    }
}

static VOID BatteryTick(WDFTIMER timer)
{
    WDFDEVICE device = WdfTimerGetParentObject(timer);
    PDEVICE_CONTEXT context = PtpFilterGetContext(device);
    BATTERY_CONTEXT* battery = &context->Battery;
    LONG epoch;
    WDFREQUEST request = NULL;
    WDFMEMORY output;
    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_REQUEST_SEND_OPTIONS options;
    NTSTATUS status;

    WdfSpinLockAcquire(battery->Lock);
    epoch = InterlockedCompareExchange(&battery->Epoch, 0, 0);
    if (!(epoch & 1)) {
        WdfSpinLockRelease(battery->Lock);
        return;
    }
    if (context->ConfigurationInProgress) {
        WdfTimerStart(timer, WDF_REL_TIMEOUT_IN_SEC(3));
        WdfSpinLockRelease(battery->Lock);
        return;
    }
    WdfTimerStart(timer, WDF_REL_TIMEOUT_IN_SEC(AMT_BATTERY_POLL_INTERVAL_SEC));
    WdfSpinLockRelease(battery->Lock);
    if (InterlockedCompareExchange(&battery->Busy, 1, 0) != 0) return;
    WdfObjectReference(device); // held through completion and optional publication
    battery->SampleEpoch = epoch;
    RtlZeroMemory(battery->Report, sizeof(battery->Report));
    battery->Packet.reportId = battery->Report[0] = 0x90;
    battery->Packet.reportBuffer = battery->Report;
    battery->Packet.reportBufferLen = sizeof(battery->Report);

    status = WdfRequestCreate(WDF_NO_OBJECT_ATTRIBUTES, battery->Target, &request);
    if (!NT_SUCCESS(status)) goto failed;
    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ParentObject = request;
    status = WdfMemoryCreatePreallocated(&attributes, battery->Report, sizeof(battery->Report), &output);
    if (!NT_SUCCESS(status)) goto failed;
    // Let KMDF format the direct-I/O MDL for the actual report bytes.
    status = WdfIoTargetFormatRequestForInternalIoctl(battery->Target, request,
        IOCTL_HID_GET_INPUT_REPORT, NULL, NULL, output, NULL);
    if (!NT_SUCCESS(status)) goto failed;
    WdfRequestWdmGetIrp(request)->UserBuffer = &battery->Packet;
    WdfRequestSetCompletionRoutine(request, BatteryComplete, context);
    WDF_REQUEST_SEND_OPTIONS_INIT(&options, WDF_REQUEST_SEND_OPTION_TIMEOUT);
    WDF_REQUEST_SEND_OPTIONS_SET_TIMEOUT(&options, WDF_REL_TIMEOUT_IN_SEC(AMT_BATTERY_REQUEST_TIMEOUT_SEC));
    if (epoch != InterlockedCompareExchange(&battery->Epoch, 0, 0)) goto failed;
    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE, "Submitting battery read");
    if (WdfRequestSend(request, battery->Target, &options)) return;
failed:
    if (request != NULL) WdfObjectDelete(request);
    BatteryDone(context);
}

VOID PtpBatteryInitialize(WDFDEVICE device)
{
    PDEVICE_CONTEXT context = PtpFilterGetContext(device);
    BATTERY_CONTEXT* battery = &context->Battery;
    WDF_IO_TARGET_OPEN_PARAMS open;
    WDF_TIMER_CONFIG config;
    WDF_OBJECT_ATTRIBUTES attributes;
    NTSTATUS status = WdfIoTargetCreate(device, WDF_NO_OBJECT_ATTRIBUTES, &battery->Target);
    if (NT_SUCCESS(status)) {
        WDF_IO_TARGET_OPEN_PARAMS_INIT_EXISTING_DEVICE(&open,
            WdfIoTargetWdmGetTargetDeviceObject(context->HidIoTarget));
        status = WdfIoTargetOpen(battery->Target, &open);
    }
    if (NT_SUCCESS(status)) {
        WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
        attributes.ParentObject = device;
        status = WdfSpinLockCreate(&attributes, &battery->Lock);
    }
    if (NT_SUCCESS(status)) {
        WDF_TIMER_CONFIG_INIT(&config, BatteryTick);
        config.AutomaticSerialization = FALSE;
        WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
        attributes.ParentObject = device;
        attributes.ExecutionLevel = WdfExecutionLevelPassive;
        status = WdfTimerCreate(&config, &attributes, &battery->Timer);
    }
    if (!NT_SUCCESS(status)) {
        TraceEvents(TRACE_LEVEL_WARNING, TRACE_DEVICE, "Battery initialization: %!STATUS!", status);
    }
}

VOID PtpBatteryStart(WDFDEVICE device)
{
    BATTERY_CONTEXT* battery = &PtpFilterGetContext(device)->Battery;
    if (battery->Timer == NULL || battery->Lock == NULL || (InterlockedCompareExchange(&battery->Epoch, 0, 0) & 1)) return;
    if (!NT_SUCCESS(WdfIoTargetStart(battery->Target))) return;
    WdfSpinLockAcquire(battery->Lock);
    if (!(InterlockedCompareExchange(&battery->Epoch, 0, 0) & 1)) {
        InterlockedIncrement(&battery->Epoch);
        WdfTimerStart(battery->Timer, WDF_REL_TIMEOUT_IN_SEC(3));
    }
    WdfSpinLockRelease(battery->Lock);
}

static VOID PtpBatteryStop(WDFDEVICE device, BOOLEAN wait)
{
    BATTERY_CONTEXT* battery = &PtpFilterGetContext(device)->Battery;
    BOOLEAN shouldPurge = FALSE;
    if (battery->Lock != NULL) {
        WdfSpinLockAcquire(battery->Lock);
        if (InterlockedCompareExchange(&battery->Epoch, 0, 0) & 1) {
            InterlockedIncrement(&battery->Epoch);
            if (battery->Timer != NULL) {
                WdfTimerStop(battery->Timer, FALSE);
            }
            shouldPurge = (battery->Target != NULL);
        }
        WdfSpinLockRelease(battery->Lock);
    }
    if (shouldPurge) {
        WdfIoTargetPurge(battery->Target, WdfIoTargetPurgeIo);
    }
    // Blocking wait must run at PASSIVE_LEVEL outside battery->Lock, and even when
    // Epoch is already even (e.g. cleanup following suspend while BatteryTick ran).
    if (wait && battery->Timer != NULL) {
        WdfTimerStop(battery->Timer, TRUE);
    }
}

NTSTATUS PtpBatterySuspend(WDFDEVICE device)
{
    PtpBatteryStop(device, FALSE);
    return STATUS_SUCCESS;
}

VOID PtpBatteryCleanup(WDFDEVICE device)
{
    PtpBatteryStop(device, TRUE);
}
