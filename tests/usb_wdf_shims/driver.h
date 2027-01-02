// driver.h: Minimal UMDF2/WDF shim header for host-side testing of AmtPtpDeviceUsbUm/InputInterrupt.c.
#pragma once

#include <stddef.h>
#include <stdint.h>
#include <string.h>

#include "../win_shims/win_compat.h"

#ifndef EXTERN_C_START
#define EXTERN_C_START
#endif
#ifndef EXTERN_C_END
#define EXTERN_C_END
#endif

#ifndef _IRQL_requires_
#define _IRQL_requires_(level)
#endif
#ifndef _In_opt_
#define _In_opt_
#endif
#ifndef UNREFERENCED_PARAMETER
#define UNREFERENCED_PARAMETER(x) ((void)(x))
#endif

typedef int32_t  NTSTATUS;
typedef int32_t  BOOL;
typedef int64_t  LONGLONG;
typedef uint64_t ULONGLONG;
typedef char*    PCHAR;
typedef uint16_t WCHAR, *PWCHAR;
typedef void*    HANDLE;
typedef void*    SRWLOCK;

typedef union _LARGE_INTEGER {
	LONGLONG QuadPart;
} LARGE_INTEGER, *PLARGE_INTEGER;

typedef void* WDFDRIVER;
typedef void* WDFDEVICE;
typedef void* PWDFDEVICE_INIT;
typedef void* WDFUSBDEVICE;
typedef void* WDFUSBPIPE;
typedef void* WDFUSBINTERFACE;
typedef void* WDFQUEUE;
typedef void* WDFREQUEST;
typedef void* WDFMEMORY;
typedef void* WDFCONTEXT;
typedef void* WDFWAITLOCK;
typedef void* WDFTIMER;
typedef void* WDFWORKITEM;
typedef uint32_t USBD_STATUS;
typedef uint32_t WDF_POWER_DEVICE_STATE;

typedef struct _USB_DEVICE_DESCRIPTOR {
	UCHAR  bLength;
	UCHAR  bDescriptorType;
	USHORT bcdUSB;
	UCHAR  bDeviceClass;
	UCHAR  bDeviceSubClass;
	UCHAR  bDeviceProtocol;
	UCHAR  bMaxPacketSize0;
	USHORT idVendor;
	USHORT idProduct;
	USHORT bcdDevice;
	UCHAR  iManufacturer;
	UCHAR  iProduct;
	UCHAR  iSerialNumber;
	UCHAR  bNumConfigurations;
} USB_DEVICE_DESCRIPTOR, *PUSB_DEVICE_DESCRIPTOR;

typedef VOID (*EVT_WDF_USB_READER_COMPLETION_ROUTINE)(
	WDFUSBPIPE Pipe,
	WDFMEMORY Buffer,
	size_t NumBytesTransferred,
	WDFCONTEXT Context
);
typedef BOOLEAN (*EVT_WDF_USB_READERS_FAILED)(
	WDFUSBPIPE Pipe,
	NTSTATUS Status,
	USBD_STATUS UsbdStatus
);
typedef NTSTATUS EVT_WDF_DEVICE_PREPARE_HARDWARE(WDFDEVICE Device, PVOID ResourcesRaw, PVOID ResourcesTranslated);
typedef NTSTATUS EVT_WDF_DEVICE_D0_ENTRY(WDFDEVICE Device, WDF_POWER_DEVICE_STATE PreviousState);
typedef NTSTATUS EVT_WDF_DEVICE_D0_EXIT(WDFDEVICE Device, WDF_POWER_DEVICE_STATE TargetState);
typedef VOID EVT_WDF_WORKITEM(WDFWORKITEM WorkItem);
typedef VOID EVT_WDF_TIMER(WDFTIMER Timer);

typedef struct _WDF_USB_CONTINUOUS_READER_CONFIG {
	ULONG Size;
	size_t TransferLength;
	size_t HeaderLength;
	size_t TrailerLength;
	UCHAR NumPendingReads;
	EVT_WDF_USB_READER_COMPLETION_ROUTINE EvtUsbTargetPipeReadComplete;
	WDFCONTEXT EvtUsbTargetPipeReadCompleteContext;
	EVT_WDF_USB_READERS_FAILED EvtUsbTargetPipeReadersFailed;
} WDF_USB_CONTINUOUS_READER_CONFIG, *PWDF_USB_CONTINUOUS_READER_CONFIG;

#define WDF_USB_CONTINUOUS_READER_CONFIG_INIT(cfg, cb, ctx, len) do { \
	memset((cfg), 0, sizeof(*(cfg))); \
	(cfg)->Size = (ULONG)sizeof(*(cfg)); \
	(cfg)->EvtUsbTargetPipeReadComplete = (cb); \
	(cfg)->EvtUsbTargetPipeReadCompleteContext = (ctx); \
	(cfg)->TransferLength = (len); \
} while (0)

#define WDF_REL_TIMEOUT_IN_MS(ms)  (-((LONGLONG)(ms) * 10000LL))
#define WDF_REL_TIMEOUT_IN_SEC(s)  (-((LONGLONG)(s) * 10000000LL))

#define NT_SUCCESS(Status) (((NTSTATUS)(Status)) >= 0)

#define STATUS_SUCCESS              ((NTSTATUS)0x00000000L)
#define STATUS_UNSUCCESSFUL         ((NTSTATUS)0xC0000001L)
#define STATUS_INVALID_PARAMETER    ((NTSTATUS)0xC000000DL)
#define STATUS_INVALID_DEVICE_REQUEST ((NTSTATUS)0xC0000010L)
#define STATUS_NO_MORE_ENTRIES      ((NTSTATUS)0x8000001AL)
#define STATUS_BUFFER_TOO_SMALL     ((NTSTATUS)0xC0000023L)
#define STATUS_UNKNOWN_REVISION     ((NTSTATUS)0xC0000058L)
#define STATUS_INVALID_BUFFER_SIZE  ((NTSTATUS)0xC0000206L)
#define STATUS_CANCELLED            ((NTSTATUS)0xC0000120L)

#define RtlZeroMemory(dst, len) memset((dst), 0, (len))

#define TRACE_LEVEL_ERROR       2
#define TRACE_LEVEL_WARNING     3
#define TRACE_LEVEL_INFORMATION 4
#define TRACE_LEVEL_VERBOSE     5
#define TRACE_DRIVER            1
#define TRACE_INPUT             2
#define TraceEvents(...)        do { } while (0)

#define WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(type, fn) \
	type* fn(WDFDEVICE Device);

typedef struct _HID_XFER_PACKET {
	PUCHAR reportBuffer;
	ULONG  reportBufferLen;
	UCHAR  reportId;
} HID_XFER_PACKET, *PHID_XFER_PACKET;

#include <AppleDefinition.h>
#include <Hid.h>
#include <Device.h>

// Mocked WDF / Win32 APIs implemented by tests/usb_input_interrupt_test.c
NTSTATUS WdfUsbTargetPipeConfigContinuousReader(WDFUSBPIPE Pipe, PWDF_USB_CONTINUOUS_READER_CONFIG Config);
WDFDEVICE WdfObjectContextGetObject(WDFCONTEXT Context);
LONG InterlockedCompareExchange(volatile LONG* Destination, LONG Exchange, LONG Comparand);
LONG InterlockedExchange(volatile LONG* Target, LONG Value);
VOID WdfWorkItemEnqueue(WDFWORKITEM WorkItem);
PVOID WdfMemoryGetBuffer(WDFMEMORY Memory, size_t* BufferSize);
NTSTATUS WdfIoQueueRetrieveNextRequest(WDFQUEUE Queue, WDFREQUEST* OutRequest);
BOOL QueryPerformanceCounter(LARGE_INTEGER* lpPerformanceCount);
BOOL QueryPerformanceFrequency(LARGE_INTEGER* lpFrequency);
ULONGLONG GetTickCount64(VOID);
NTSTATUS WdfRequestRetrieveOutputMemory(WDFREQUEST Request, WDFMEMORY* Memory);
NTSTATUS WdfMemoryCopyFromBuffer(WDFMEMORY DestinationMemory, size_t DestinationOffset, PVOID Buffer, size_t NumBytesToCopyFrom);
VOID WdfRequestSetInformation(WDFREQUEST Request, size_t Information);
VOID WdfRequestComplete(WDFREQUEST Request, NTSTATUS Status);
NTSTATUS WdfRequestRequeue(WDFREQUEST Request);
NTSTATUS WdfWaitLockAcquire(WDFWAITLOCK Lock, LONGLONG* Timeout);
VOID WdfWaitLockRelease(WDFWAITLOCK Lock);
WDFDEVICE WdfTimerGetParentObject(WDFTIMER Timer);
BOOLEAN WdfTimerStart(WDFTIMER Timer, LONGLONG DueTime);
BOOLEAN WdfTimerStop(WDFTIMER Timer, BOOLEAN Wait);
