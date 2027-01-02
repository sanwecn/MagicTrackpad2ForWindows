// Queue.h: IO queue bits
#pragma once

EXTERN_C_START

// Initialization
NTSTATUS
PtpFilterIoQueueInitialize(
    _In_ WDFDEVICE Device
);

// Event handlers
EVT_WDF_IO_QUEUE_IO_INTERNAL_DEVICE_CONTROL FilterEvtIoIntDeviceControl;
EVT_WDF_IO_QUEUE_IO_STOP FilterEvtIoStop;

EXTERN_C_END
