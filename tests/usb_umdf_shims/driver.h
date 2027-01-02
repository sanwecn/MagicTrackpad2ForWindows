// driver.h: Unified UMDF2/WDF/Win32 shim header for host-side testing of AmtPtpDeviceUsbUm.
#pragma once

#ifndef _POSIX_C_SOURCE
#define _POSIX_C_SOURCE 200809L
#endif

#include <pthread.h>
#include <stddef.h>
#include <stdint.h>
#include <string.h>
#include <wchar.h>

#include "../win_shims/win_compat.h"
#include "../win_shims/hidport.h"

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
#ifndef PASSIVE_LEVEL
#define PASSIVE_LEVEL 0
#endif
#ifndef PAGED_CODE
#define PAGED_CODE() ((void)0)
#endif
#ifndef UNREFERENCED_PARAMETER
#define UNREFERENCED_PARAMETER(x) ((void)(x))
#endif
#ifndef CONST
#define CONST const
#endif
#ifndef WINAPI
#define WINAPI
#endif
#ifndef RTL_FIELD_SIZE
#define RTL_FIELD_SIZE(type, field) (sizeof(((type *)0)->field))
#endif
#ifndef ARRAYSIZE
#define ARRAYSIZE(a) (sizeof(a) / sizeof((a)[0]))
#endif
#ifndef min
#define min(a, b) (((a) < (b)) ? (a) : (b))
#endif

typedef int32_t       NTSTATUS;
typedef int32_t       BOOL;
typedef uint32_t      DWORD;
typedef int64_t       LONGLONG;
typedef uint64_t      ULONGLONG;
typedef char          CHAR, *PCHAR;
typedef wchar_t       WCHAR, *PWCHAR;
typedef const WCHAR  *PCWSTR, *LPCWSTR;
typedef void         *LPVOID;
typedef const void   *LPCVOID;
typedef void         *HANDLE;
typedef void         *PSID;

#ifndef WdfTrue
#define WdfTrue 1
#endif
#ifndef WdfFalse
#define WdfFalse 0
#endif
#ifndef WDF_NO_HANDLE
#define WDF_NO_HANDLE ((PVOID)NULL)
#endif
#ifndef WDF_NO_OBJECT_ATTRIBUTES
#define WDF_NO_OBJECT_ATTRIBUTES NULL
#endif

#define NT_SUCCESS(Status) (((NTSTATUS)(Status)) >= 0)

#define STATUS_SUCCESS                ((NTSTATUS)0x00000000L)
#define STATUS_UNSUCCESSFUL           ((NTSTATUS)0xC0000001L)
#define STATUS_INVALID_PARAMETER      ((NTSTATUS)0xC000000DL)
#define STATUS_NO_MORE_ENTRIES        ((NTSTATUS)0x8000001AL)
#define STATUS_BUFFER_TOO_SMALL       ((NTSTATUS)0xC0000023L)
#define STATUS_UNKNOWN_REVISION       ((NTSTATUS)0xC0000058L)
#define STATUS_INSUFFICIENT_RESOURCES ((NTSTATUS)0xC000009AL)
#define STATUS_DEVICE_DATA_ERROR      ((NTSTATUS)0xC000009CL)
#define STATUS_IO_TIMEOUT             ((NTSTATUS)0xC00000B5L)
#define STATUS_NOT_SUPPORTED          ((NTSTATUS)0xC00000BBL)
#define STATUS_CANCELLED              ((NTSTATUS)0xC0000120L)
#define STATUS_INVALID_DEVICE_STATE   ((NTSTATUS)0xC0000184L)
#define STATUS_INVALID_BUFFER_SIZE    ((NTSTATUS)0xC0000206L)
#define STATUS_DEVICE_REMOVED         ((NTSTATUS)0xC00002B6L)

#define PagedPool 1
#define KEY_READ  0x20019

#define INVALID_HANDLE_VALUE          ((HANDLE)(intptr_t)-1)
#define INFINITE                      ((DWORD)0xFFFFFFFFu)

#define WAIT_OBJECT_0                 ((DWORD)0x00000000u)
#define WAIT_TIMEOUT                  ((DWORD)0x00000102u)
#define WAIT_FAILED                   ((DWORD)0xFFFFFFFFu)

#define ERROR_SUCCESS                 0u
#define ERROR_ACCESS_DENIED           5u
#define ERROR_BROKEN_PIPE             109u
#define ERROR_NO_DATA                 232u
#define ERROR_PIPE_CONNECTED          535u
#define ERROR_OPERATION_ABORTED       995u
#define ERROR_IO_PENDING              997u
#define ERROR_CANT_OPEN_ANONYMOUS     1347u

#define PIPE_ACCESS_DUPLEX            0x00000003u
#define FILE_FLAG_OVERLAPPED          0x40000000u
#define FILE_FLAG_FIRST_PIPE_INSTANCE 0x00080000u
#define PIPE_WAIT                     0x00000000u
#define PIPE_TYPE_MESSAGE             0x00000004u
#define PIPE_READMODE_MESSAGE         0x00000002u
#define PIPE_REJECT_REMOTE_CLIENTS    0x00000008u
#define PIPE_UNLIMITED_INSTANCES      255u

#define SDDL_REVISION_1               1u

#define SECURITY_NT_AUTHORITY         { { 0, 0, 0, 0, 0, 5 } }
#define SECURITY_BUILTIN_DOMAIN_RID   0x00000020u
#define DOMAIN_ALIAS_RID_ADMINS       0x00000220u
#define SECURITY_LOCAL_SYSTEM_RID     0x00000012u

typedef union _LARGE_INTEGER {
	LONGLONG QuadPart;
} LARGE_INTEGER, *PLARGE_INTEGER;

typedef struct _UNICODE_STRING {
	USHORT Length;
	USHORT MaximumLength;
	PCWSTR Buffer;
} UNICODE_STRING, *PUNICODE_STRING;

typedef struct _SRWLOCK {
	pthread_rwlock_t rwlock;
	int initialized;
} SRWLOCK, *PSRWLOCK;

typedef struct _SID_IDENTIFIER_AUTHORITY {
	BYTE Value[6];
} SID_IDENTIFIER_AUTHORITY, *PSID_IDENTIFIER_AUTHORITY;

typedef struct _SECURITY_ATTRIBUTES {
	DWORD  nLength;
	LPVOID lpSecurityDescriptor;
	BOOL   bInheritHandle;
} SECURITY_ATTRIBUTES, *LPSECURITY_ATTRIBUTES;

typedef struct _OVERLAPPED {
	HANDLE hEvent;
} OVERLAPPED, *LPOVERLAPPED;

typedef DWORD (WINAPI *LPTHREAD_START_ROUTINE)(LPVOID);

/* Tracing stubs */
#define TRACE_LEVEL_ERROR       2
#define TRACE_LEVEL_WARNING     3
#define TRACE_LEVEL_INFORMATION 4
#define TRACE_LEVEL_VERBOSE     5
#define TRACE_DRIVER            1
#define TRACE_DEVICE            2
#define TRACE_INPUT             3
#define TraceEvents(...)        do { } while (0)
#define TraceLoggingWrite(...)  do { } while (0)
#define TraceLoggingString(a, b) 0
#define TraceLoggingUInt16(a, b) 0
#define EVENT_DEVICE_IDENTIFICATION 0
#define EVENT_DEVICE_ID_SUBTYPE_NOTFOUND ""
#define EVENT_DEVICE_ID_SUBTYPE_HIDREG_NOTFOUND ""
#define EVENT_DRIVER_FUNC_SUBTYPE ""
extern int g_hAmtPtpDeviceTraceProvider;

/* WDF / USB / HID handle types */
typedef PVOID WDFDRIVER;
typedef PVOID PWDFDEVICE_INIT;
typedef PVOID WDFDEVICE;
typedef PVOID WDFOBJECT;
typedef PVOID WDFUSBDEVICE;
typedef PVOID WDFUSBPIPE;
typedef PVOID WDFUSBINTERFACE;
typedef PVOID WDFQUEUE;
typedef PVOID WDFREQUEST;
typedef PVOID WDFMEMORY;
typedef PVOID WDFKEY;
typedef PVOID WDFWAITLOCK;
typedef PVOID WDFTIMER;
typedef PVOID WDFWORKITEM;
typedef PVOID WDFIOTARGET;
typedef PVOID WDFCMRESLIST;
typedef PVOID WDFCONTEXT;
typedef ULONG USBD_STATUS;
typedef ULONG GUID;
extern const GUID GUID_DEVINTERFACE_AmtPtpDevice;

typedef enum _WDF_POWER_DEVICE_STATE {
	WdfPowerDeviceInvalid = 0,
	WdfPowerDeviceD0,
	WdfPowerDeviceD1,
	WdfPowerDeviceD2,
	WdfPowerDeviceD3,
	WdfPowerDeviceD3Final,
	WdfPowerDevicePrepareForHibernation,
	WdfPowerDeviceMaximum
} WDF_POWER_DEVICE_STATE;

typedef enum _WDF_IO_TARGET_SENT_IO_ACTION {
	WdfIoTargetCancelSentIo = 1
} WDF_IO_TARGET_SENT_IO_ACTION;

typedef enum _WDF_USB_PIPE_TYPE {
	WdfUsbPipeTypeInterrupt = 1
} WDF_USB_PIPE_TYPE;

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

typedef struct _WDF_USB_DEVICE_INFORMATION {
	ULONG Traits;
} WDF_USB_DEVICE_INFORMATION, *PWDF_USB_DEVICE_INFORMATION;
#define WDF_USB_DEVICE_TRAIT_AT_HIGH_SPEED      1
#define WDF_USB_DEVICE_TRAIT_SELF_POWERED       2
#define WDF_USB_DEVICE_TRAIT_REMOTE_WAKE_CAPABLE 4
#define WDF_USB_DEVICE_INFORMATION_INIT(p) memset((p), 0, sizeof(*(p)))

typedef struct _WDF_USB_PIPE_INFORMATION {
	WDF_USB_PIPE_TYPE PipeType;
} WDF_USB_PIPE_INFORMATION, *PWDF_USB_PIPE_INFORMATION;
#define WDF_USB_PIPE_INFORMATION_INIT(p) memset((p), 0, sizeof(*(p)))

typedef struct _WDF_USB_DEVICE_SELECT_CONFIG_PARAMS {
	struct {
		struct {
			WDFUSBINTERFACE ConfiguredUsbInterface;
			UCHAR NumberConfiguredPipes;
		} SingleInterface;
	} Types;
} WDF_USB_DEVICE_SELECT_CONFIG_PARAMS, *PWDF_USB_DEVICE_SELECT_CONFIG_PARAMS;
#define WDF_USB_DEVICE_SELECT_CONFIG_PARAMS_INIT_SINGLE_INTERFACE(p) memset((p), 0, sizeof(*(p)))

typedef struct _WDF_MEMORY_DESCRIPTOR {
	PVOID Buffer;
	ULONG BufferLength;
} WDF_MEMORY_DESCRIPTOR, *PWDF_MEMORY_DESCRIPTOR;
#define WDF_MEMORY_DESCRIPTOR_INIT_BUFFER(desc, buf, len) \
	do { (desc)->Buffer = (buf); (desc)->BufferLength = (ULONG)(len); } while (0)

typedef enum _WDF_USB_BMREQUEST_DIRECTION {
	BmRequestHostToDevice = 0,
	BmRequestDeviceToHost = 1
} WDF_USB_BMREQUEST_DIRECTION;

typedef enum _WDF_USB_BMREQUEST_RECIPIENT {
	BmRequestToInterface = 1
} WDF_USB_BMREQUEST_RECIPIENT;

typedef enum _WDF_USB_BMREQUEST_TYPE {
	BmRequestClass = 1
} WDF_USB_BMREQUEST_TYPE;

typedef struct _WDF_USB_CONTROL_SETUP_PACKET {
	struct {
		union {
			struct {
				UCHAR Direction;
				UCHAR Type;
				UCHAR Recipient;
			} Request;
		} bm;
		UCHAR  bRequest;
		USHORT wValue;
		USHORT wIndex;
	} Packet;
} WDF_USB_CONTROL_SETUP_PACKET, *PWDF_USB_CONTROL_SETUP_PACKET;

#define WDF_USB_CONTROL_SETUP_PACKET_INIT(pkt, dir, recip, req, val, idx) do { \
	memset((pkt), 0, sizeof(*(pkt))); \
	(pkt)->Packet.bm.Request.Direction = (UCHAR)(dir); \
	(pkt)->Packet.bm.Request.Recipient = (UCHAR)(recip); \
	(pkt)->Packet.bRequest = (UCHAR)(req); \
	(pkt)->Packet.wValue = (USHORT)(val); \
	(pkt)->Packet.wIndex = (USHORT)(idx); \
} while (0)

typedef struct _WDF_REQUEST_SEND_OPTIONS {
	ULONG    Size;
	ULONG    Flags;
	LONGLONG Timeout;
} WDF_REQUEST_SEND_OPTIONS, *PWDF_REQUEST_SEND_OPTIONS;

#define WDF_REQUEST_SEND_OPTION_TIMEOUT 0x00000001u
#define WDF_REQUEST_SEND_OPTIONS_INIT(o, f) do { \
	memset((o), 0, sizeof(*(o))); \
	(o)->Size = (ULONG)sizeof(*(o)); \
	(o)->Flags = (f); \
} while (0)
#define WDF_REQUEST_SEND_OPTIONS_SET_TIMEOUT(o, t) do { \
	(o)->Flags |= WDF_REQUEST_SEND_OPTION_TIMEOUT; \
	(o)->Timeout = (t); \
} while (0)

#define WDF_REL_TIMEOUT_IN_MS(ms)  (-((LONGLONG)(ms) * 10000LL))
#define WDF_REL_TIMEOUT_IN_SEC(s)  (-((LONGLONG)(s) * 10000000LL))

typedef struct _WDF_OBJECT_ATTRIBUTES {
	WDFOBJECT ParentObject;
} WDF_OBJECT_ATTRIBUTES, *PWDF_OBJECT_ATTRIBUTES;
#define WDF_OBJECT_ATTRIBUTES_INIT(a) memset((a), 0, sizeof(*(a)))
#define WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(a, t) memset((a), 0, sizeof(*(a)))

typedef VOID (*EVT_WDF_USB_READER_COMPLETION_ROUTINE)(
	WDFUSBPIPE Pipe, WDFMEMORY Buffer, size_t NumBytesTransferred, WDFCONTEXT Context);
typedef BOOLEAN (*EVT_WDF_USB_READERS_FAILED)(
	WDFUSBPIPE Pipe, NTSTATUS Status, USBD_STATUS UsbdStatus);

typedef NTSTATUS EVT_WDF_DEVICE_PREPARE_HARDWARE(WDFDEVICE Device, WDFCMRESLIST ResourcesRaw, WDFCMRESLIST ResourcesTranslated);
typedef NTSTATUS EVT_WDF_DEVICE_D0_ENTRY(WDFDEVICE Device, WDF_POWER_DEVICE_STATE PreviousState);
typedef NTSTATUS EVT_WDF_DEVICE_D0_EXIT(WDFDEVICE Device, WDF_POWER_DEVICE_STATE TargetState);
typedef VOID EVT_WDF_WORKITEM(WDFWORKITEM WorkItem);
typedef VOID EVT_WDF_TIMER(WDFTIMER Timer);
typedef VOID EVT_WDF_IO_QUEUE_IO_DEVICE_CONTROL(WDFQUEUE Queue, WDFREQUEST Request, size_t OutputBufferLength, size_t InputBufferLength, ULONG IoControlCode);
typedef VOID EVT_WDF_IO_QUEUE_IO_STOP(WDFQUEUE Queue, WDFREQUEST Request, ULONG ActionFlags);

typedef struct _WDF_USB_CONTINUOUS_READER_CONFIG {
	ULONG  Size;
	size_t TransferLength;
	size_t HeaderLength;
	size_t TrailerLength;
	UCHAR  NumPendingReads;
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

typedef struct _WDF_PNPPOWER_EVENT_CALLBACKS {
	EVT_WDF_DEVICE_PREPARE_HARDWARE *EvtDevicePrepareHardware;
	EVT_WDF_DEVICE_D0_ENTRY *EvtDeviceD0Entry;
	EVT_WDF_DEVICE_D0_EXIT *EvtDeviceD0Exit;
} WDF_PNPPOWER_EVENT_CALLBACKS;
#define WDF_PNPPOWER_EVENT_CALLBACKS_INIT(p) memset((p), 0, sizeof(*(p)))

typedef struct _WDF_DEVICE_PNP_CAPABILITIES {
	int SurpriseRemovalOK;
} WDF_DEVICE_PNP_CAPABILITIES;
#define WDF_DEVICE_PNP_CAPABILITIES_INIT(p) memset((p), 0, sizeof(*(p)))

typedef struct _WDF_WORKITEM_CONFIG {
	EVT_WDF_WORKITEM *EvtWorkItemFunc;
} WDF_WORKITEM_CONFIG;
#define WDF_WORKITEM_CONFIG_INIT(c, fn) do { (c)->EvtWorkItemFunc = (fn); } while (0)

typedef struct _WDF_TIMER_CONFIG {
	EVT_WDF_TIMER *EvtTimerFunc;
	BOOLEAN AutomaticSerialization;
} WDF_TIMER_CONFIG;
#define WDF_TIMER_CONFIG_INIT(c, fn) do { (c)->EvtTimerFunc = (fn); (c)->AutomaticSerialization = TRUE; } while (0)

typedef struct _HID_XFER_PACKET {
	PUCHAR reportBuffer;
	ULONG  reportBufferLen;
	UCHAR  reportId;
} HID_XFER_PACKET, *PHID_XFER_PACKET;

typedef struct _HID_DEVICE_ATTRIBUTES {
	ULONG  Size;
	USHORT VendorID;
	USHORT ProductID;
	USHORT VersionNumber;
} HID_DEVICE_ATTRIBUTES, *PHID_DEVICE_ATTRIBUTES;

PVOID UsbFakeGetContext(WDFOBJECT obj);
#define WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(type, fn) \
	static inline type *fn(WDFOBJECT obj) { return (type *)UsbFakeGetContext(obj); }

/* Pull in the real USB driver headers */
#include <AppleDefinition.h>
#include <Hid.h>
#include <Device.h>
#include <ControlPanel.h>
#include <Queue.h>

/* Memory & string helpers */
static inline VOID RtlZeroMemory(PVOID dst, size_t len) { memset(dst, 0, len); }
static inline VOID RtlCopyMemory(PVOID dst, const void *src, size_t len) { memcpy(dst, src, len); }
static inline VOID RtlInitUnicodeString(PUNICODE_STRING dst, PCWSTR src)
{
	dst->Length = 0;
	dst->MaximumLength = 0;
	dst->Buffer = src;
}

/* Interlocked atomics */
static inline LONG InterlockedIncrement(volatile LONG *addend)
{
	return __atomic_add_fetch(addend, 1, __ATOMIC_SEQ_CST);
}
static inline LONG InterlockedExchange(volatile LONG *target, LONG value)
{
	return __atomic_exchange_n(target, value, __ATOMIC_SEQ_CST);
}
static inline LONG InterlockedCompareExchange(volatile LONG *dest, LONG exchange, LONG comparand)
{
	LONG expected = comparand;
	__atomic_compare_exchange_n(dest, &expected, exchange, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
	return expected;
}
static inline PVOID InterlockedExchangePointer(PVOID volatile *target, PVOID value)
{
	return __atomic_exchange_n(target, value, __ATOMIC_SEQ_CST);
}

/* SRWLOCK APIs (implemented in usb_fake_runtime.c) */
VOID InitializeSRWLock(PSRWLOCK lock);
VOID AcquireSRWLockExclusive(PSRWLOCK lock);
VOID ReleaseSRWLockExclusive(PSRWLOCK lock);
VOID AcquireSRWLockShared(PSRWLOCK lock);
VOID ReleaseSRWLockShared(PSRWLOCK lock);

/* WDF / WDFUSB APIs (implemented in usb_fake_runtime.c) */
WDFDRIVER WdfGetDriver(VOID);
NTSTATUS WdfDriverOpenParametersRegistryKey(WDFDRIVER Driver, ULONG DesiredAccess, PWDF_OBJECT_ATTRIBUTES KeyAttributes, WDFKEY *Key);
NTSTATUS WdfRegistryQueryULong(WDFKEY Key, PUNICODE_STRING ValueName, PULONG Value);
VOID WdfRegistryClose(WDFKEY Key);

VOID WdfDeviceInitSetPnpPowerEventCallbacks(PWDFDEVICE_INIT DeviceInit, WDF_PNPPOWER_EVENT_CALLBACKS *PnpPowerEventCallbacks);
NTSTATUS WdfDeviceCreate(PWDFDEVICE_INIT *DeviceInit, PWDF_OBJECT_ATTRIBUTES DeviceAttributes, WDFDEVICE *Device);
VOID WdfDeviceSetPnpCapabilities(WDFDEVICE Device, WDF_DEVICE_PNP_CAPABILITIES *PnpCapabilities);
NTSTATUS WdfDeviceCreateDeviceInterface(WDFDEVICE Device, const GUID *InterfaceClassGUID, PCWSTR ReferenceString);
WDFDEVICE WdfObjectContextGetObject(WDFCONTEXT Context);

NTSTATUS WdfWaitLockCreate(PWDF_OBJECT_ATTRIBUTES LockAttributes, WDFWAITLOCK *Lock);
NTSTATUS WdfWaitLockAcquire(WDFWAITLOCK Lock, LONGLONG *Timeout);
VOID WdfWaitLockRelease(WDFWAITLOCK Lock);

NTSTATUS WdfWorkItemCreate(WDF_WORKITEM_CONFIG *Config, PWDF_OBJECT_ATTRIBUTES Attributes, WDFWORKITEM *WorkItem);
WDFOBJECT WdfWorkItemGetParentObject(WDFWORKITEM WorkItem);
VOID WdfWorkItemEnqueue(WDFWORKITEM WorkItem);
VOID WdfWorkItemFlush(WDFWORKITEM WorkItem);

NTSTATUS WdfTimerCreate(WDF_TIMER_CONFIG *Config, PWDF_OBJECT_ATTRIBUTES Attributes, WDFTIMER *Timer);
WDFOBJECT WdfTimerGetParentObject(WDFTIMER Timer);
BOOLEAN WdfTimerStart(WDFTIMER Timer, LONGLONG DueTime);
BOOLEAN WdfTimerStop(WDFTIMER Timer, BOOLEAN Wait);

WDFIOTARGET WdfUsbTargetPipeGetIoTarget(WDFUSBPIPE Pipe);
NTSTATUS WdfIoTargetStart(WDFIOTARGET IoTarget);
VOID WdfIoTargetStop(WDFIOTARGET IoTarget, WDF_IO_TARGET_SENT_IO_ACTION Action);

NTSTATUS WdfUsbTargetDeviceCreate(WDFDEVICE Device, PWDF_OBJECT_ATTRIBUTES Attributes, WDFUSBDEVICE *UsbDevice);
VOID WdfUsbTargetDeviceGetDeviceDescriptor(WDFUSBDEVICE UsbDevice, PUSB_DEVICE_DESCRIPTOR UsbDeviceDescriptor);
NTSTATUS WdfUsbTargetDeviceRetrieveInformation(WDFUSBDEVICE UsbDevice, PWDF_USB_DEVICE_INFORMATION Information);
WDFUSBINTERFACE WdfUsbTargetDeviceGetInterface(WDFUSBDEVICE UsbDevice, UCHAR InterfaceIndex);
UCHAR WdfUsbInterfaceGetNumConfiguredPipes(WDFUSBINTERFACE UsbInterface);
WDFUSBPIPE WdfUsbInterfaceGetConfiguredPipe(WDFUSBINTERFACE UsbInterface, UCHAR PipeIndex, PWDF_USB_PIPE_INFORMATION PipeInfo);
VOID WdfUsbTargetPipeSetNoMaximumPacketSizeCheck(WDFUSBPIPE Pipe);
NTSTATUS WdfUsbTargetPipeConfigContinuousReader(WDFUSBPIPE Pipe, PWDF_USB_CONTINUOUS_READER_CONFIG Config);
NTSTATUS WdfUsbTargetDeviceSendControlTransferSynchronously(
	WDFUSBDEVICE UsbDevice,
	WDFREQUEST Request,
	PWDF_REQUEST_SEND_OPTIONS RequestOptions,
	PWDF_USB_CONTROL_SETUP_PACKET SetupPacket,
	PWDF_MEMORY_DESCRIPTOR MemoryDescriptor,
	PULONG BytesTransferred);

NTSTATUS UsbFakeWdfMemoryCreate(PWDF_OBJECT_ATTRIBUTES Attributes, int PoolType, ULONG PoolTag, size_t BufferSize, WDFMEMORY *Memory, PVOID *Buffer);
#define WdfMemoryCreate(a, pool, tag, size, mem, buf) \
	UsbFakeWdfMemoryCreate((a), (pool), (tag), (size), (mem), (PVOID *)(buf))
VOID WdfObjectDelete(WDFOBJECT Object);
PVOID WdfMemoryGetBuffer(WDFMEMORY Memory, size_t *BufferSize);
NTSTATUS WdfMemoryCopyFromBuffer(WDFMEMORY DestinationMemory, size_t DestinationOffset, PVOID Buffer, size_t NumBytesToCopyFrom);

NTSTATUS WdfIoQueueRetrieveNextRequest(WDFQUEUE Queue, WDFREQUEST *OutRequest);
NTSTATUS WdfRequestRetrieveInputMemory(WDFREQUEST Request, WDFMEMORY *Memory);
NTSTATUS WdfRequestRetrieveOutputMemory(WDFREQUEST Request, WDFMEMORY *Memory);
NTSTATUS UsbFakeWdfRequestRetrieveOutputBuffer(WDFREQUEST Request, size_t MinimumRequiredSize, PVOID *Buffer, size_t *Length);
#define WdfRequestRetrieveOutputBuffer(req, minLen, buf, len) \
	UsbFakeWdfRequestRetrieveOutputBuffer((req), (minLen), (PVOID *)(buf), (len))
VOID WdfRequestSetInformation(WDFREQUEST Request, size_t Information);
VOID WdfRequestComplete(WDFREQUEST Request, NTSTATUS Status);
NTSTATUS WdfRequestRequeue(WDFREQUEST Request);

/* Win32 timing, pipe, security, event, and thread APIs (implemented in usb_fake_runtime.c) */
BOOL QueryPerformanceCounter(PLARGE_INTEGER lpPerformanceCount);
BOOL QueryPerformanceFrequency(PLARGE_INTEGER lpFrequency);
ULONGLONG GetTickCount64(VOID);
VOID Sleep(DWORD dwMilliseconds);
DWORD GetLastError(VOID);

BOOL ConvertStringSecurityDescriptorToSecurityDescriptorW(LPCWSTR StringSecurityDescriptor, DWORD StringSDRevision, PVOID *SecurityDescriptor, PULONG SecurityDescriptorSize);
PVOID LocalFree(PVOID hMem);
BOOL AllocateAndInitializeSid(PSID_IDENTIFIER_AUTHORITY pIdentifierAuthority, BYTE nSubAuthorityCount, DWORD nSubAuthority0, DWORD nSubAuthority1, DWORD nSubAuthority2, DWORD nSubAuthority3, DWORD nSubAuthority4, DWORD nSubAuthority5, DWORD nSubAuthority6, DWORD nSubAuthority7, PSID *pSid);
PVOID FreeSid(PSID pSid);
BOOL CheckTokenMembership(HANDLE TokenHandle, PSID SidToCheck, BOOL *IsMember);
BOOL ImpersonateNamedPipeClient(HANDLE hNamedPipe);
BOOL RevertToSelf(VOID);

HANDLE CreateNamedPipeW(LPCWSTR lpName, DWORD dwOpenMode, DWORD dwPipeMode, DWORD nMaxInstances, DWORD nOutBufferSize, DWORD nInBufferSize, DWORD nDefaultTimeOut, LPSECURITY_ATTRIBUTES lpSecurityAttributes);
BOOL ConnectNamedPipe(HANDLE hNamedPipe, LPOVERLAPPED lpOverlapped);
BOOL ReadFile(HANDLE hFile, LPVOID lpBuffer, DWORD nNumberOfBytesToRead, DWORD *lpNumberOfBytesRead, LPOVERLAPPED lpOverlapped);
BOOL WriteFile(HANDLE hFile, LPCVOID lpBuffer, DWORD nNumberOfBytesToWrite, DWORD *lpNumberOfBytesWritten, LPOVERLAPPED lpOverlapped);
BOOL CancelIoEx(HANDLE hFile, LPOVERLAPPED lpOverlapped);
BOOL GetOverlappedResult(HANDLE hFile, LPOVERLAPPED lpOverlapped, DWORD *lpNumberOfBytesTransferred, BOOL bWait);
BOOL DisconnectNamedPipe(HANDLE hNamedPipe);

HANDLE CreateEventW(LPSECURITY_ATTRIBUTES lpEventAttributes, BOOL bManualReset, BOOL bInitialState, LPCWSTR lpName);
BOOL SetEvent(HANDLE hEvent);
BOOL ResetEvent(HANDLE hEvent);
DWORD WaitForMultipleObjects(DWORD nCount, const HANDLE *lpHandles, BOOL bWaitAll, DWORD dwMilliseconds);
DWORD WaitForSingleObject(HANDLE hHandle, DWORD dwMilliseconds);
HANDLE CreateThread(LPSECURITY_ATTRIBUTES lpThreadAttributes, size_t dwStackSize, LPTHREAD_START_ROUTINE lpStartAddress, LPVOID lpParameter, DWORD dwCreationFlags, DWORD *lpThreadId);
BOOL CloseHandle(HANDLE hObject);
