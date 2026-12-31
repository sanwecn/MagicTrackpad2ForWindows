// Minimal WDF/driver shim for compiling AmtPtpDeviceUsbUm/ControlPanel.c as a
// real Windows user-mode test server DLL against real kernel32.lib + advapi32.lib
// (no Win32 API mocks).
#pragma once

#include <windows.h>

#ifndef _IRQL_requires_
#define _IRQL_requires_(level)
#endif

typedef LONG NTSTATUS;

#ifndef NT_SUCCESS
#define NT_SUCCESS(Status) (((NTSTATUS)(Status)) >= 0)
#endif

#ifndef STATUS_SUCCESS
#define STATUS_SUCCESS ((NTSTATUS)0x00000000L)
#endif
#ifndef STATUS_NOT_SUPPORTED
#define STATUS_NOT_SUPPORTED ((NTSTATUS)0xC00000BBL)
#endif
#ifndef STATUS_DEVICE_DATA_ERROR
#define STATUS_DEVICE_DATA_ERROR ((NTSTATUS)0xC000009CL)
#endif
#ifndef STATUS_INSUFFICIENT_RESOURCES
#define STATUS_INSUFFICIENT_RESOURCES ((NTSTATUS)0xC000009AL)
#endif
#ifndef STATUS_UNSUCCESSFUL
#define STATUS_UNSUCCESSFUL ((NTSTATUS)0xC0000001L)
#endif
#ifndef STATUS_INVALID_PARAMETER
#define STATUS_INVALID_PARAMETER ((NTSTATUS)0xC000000DL)
#endif

#define PAGED_CODE() ((void)0)

#define TRACE_LEVEL_INFORMATION 0
#define TRACE_LEVEL_WARNING     0
#define TRACE_LEVEL_ERROR       0
#define TRACE_DEVICE            0
#define TraceEvents(...)        ((void)0)

typedef PVOID WDFUSBDEVICE;
#define WDF_NO_HANDLE NULL

#define BmRequestDeviceToHost 1
#define BmRequestToInterface  1
#define BmRequestClass        1

#define WDF_REQUEST_SEND_OPTION_TIMEOUT 0x00000001UL
#define WDF_REL_TIMEOUT_IN_SEC(Time)    ((LONGLONG)(Time) * -10000000LL)
#define AMT_PTP_USB_CONTROL_TIMEOUT     WDF_REL_TIMEOUT_IN_SEC(3)

typedef struct _WDF_REQUEST_SEND_OPTIONS {
    ULONG    Size;
    ULONG    Flags;
    LONGLONG Timeout;
} WDF_REQUEST_SEND_OPTIONS, *PWDF_REQUEST_SEND_OPTIONS;

typedef struct _WDF_MEMORY_DESCRIPTOR {
    PVOID Buffer;
    ULONG BufferLength;
} WDF_MEMORY_DESCRIPTOR, *PWDF_MEMORY_DESCRIPTOR;

typedef struct _WDF_USB_CONTROL_SETUP_PACKET {
    struct {
        struct {
            struct {
                UCHAR Type;
            } Request;
        } bm;
    } Packet;
} WDF_USB_CONTROL_SETUP_PACKET, *PWDF_USB_CONTROL_SETUP_PACKET;

static __inline void WDF_MEMORY_DESCRIPTOR_INIT_BUFFER(
    _Out_ PWDF_MEMORY_DESCRIPTOR Descriptor,
    _In_  PVOID Buffer,
    _In_  ULONG BufferLength
)
{
    Descriptor->Buffer = Buffer;
    Descriptor->BufferLength = BufferLength;
}

static __inline void WDF_USB_CONTROL_SETUP_PACKET_INIT(
    _Out_ PWDF_USB_CONTROL_SETUP_PACKET Packet,
    _In_  int Direction,
    _In_  int Recipient,
    _In_  UCHAR Request,
    _In_  USHORT Value,
    _In_  USHORT Index
)
{
    (void)Direction;
    (void)Recipient;
    (void)Request;
    (void)Value;
    (void)Index;
    ZeroMemory(Packet, sizeof(*Packet));
}

static __inline void WDF_REQUEST_SEND_OPTIONS_INIT(
    _Out_ PWDF_REQUEST_SEND_OPTIONS Options,
    _In_  ULONG Flags
)
{
    ZeroMemory(Options, sizeof(*Options));
    Options->Size = sizeof(*Options);
    Options->Flags = Flags;
}

static __inline void WDF_REQUEST_SEND_OPTIONS_SET_TIMEOUT(
    _Inout_ PWDF_REQUEST_SEND_OPTIONS Options,
    _In_    LONGLONG Timeout
)
{
    Options->Flags |= WDF_REQUEST_SEND_OPTION_TIMEOUT;
    Options->Timeout = Timeout;
}

typedef struct _PTP_SETTINGS {
    BOOL      ButtonDisabled;
    ULONG     StopPressure;
    ULONG     StopSize;
    BOOL      IgnoreButtonFinger;
    BOOL      IgnoreNearFingers;
    BOOL      PalmRejection;
    BOOL      InvertMovement;
    ULONG     FeedbackClick;
    ULONG     FeedbackRelease;
    BOOL      ThreeFingerDrag;
    ULONG     ThreeFingerDragReleaseDelayMs;
    ULONGLONG Generation;
} PTP_SETTINGS, *PPTP_SETTINGS;

typedef struct _DEVICE_CONTEXT {
    WDFUSBDEVICE  UsbDevice;
    PTP_SETTINGS  Settings;
    HANDLE        ControlPanelPipeThread;
    HANDLE        ControlPanelPipeHandle;
    HANDLE        BatteryPipeThread;
    HANDLE        BatteryPipeHandle;
    HANDLE        ControlPanelStopEvent;
    volatile LONG ControlPanelPipeRunning;
} DEVICE_CONTEXT, *PDEVICE_CONTEXT;

BOOL AmtPtpIsMagicTrackpad2(_In_ PDEVICE_CONTEXT DeviceContext);

NTSTATUS WdfUsbTargetDeviceSendControlTransferSynchronously(
    _In_      WDFUSBDEVICE UsbDevice,
    _In_opt_  PVOID Request,
    _In_opt_  PWDF_REQUEST_SEND_OPTIONS RequestOptions,
    _In_      PWDF_USB_CONTROL_SETUP_PACKET SetupPacket,
    _Inout_   PWDF_MEMORY_DESCRIPTOR MemoryDescriptor,
    _Out_opt_ PULONG BytesTransferred
);

ULONG ReadSettingValue(_In_ PCWSTR SettingName, _In_ ULONG DefaultValue);
NTSTATUS AmtPtpLoadSettings(_Inout_ PDEVICE_CONTEXT DeviceContext, _In_ BOOLEAN UseDefaultsOnOpenFailure);
VOID AmtPtpGetSettings(_In_ PDEVICE_CONTEXT DeviceContext, _Out_ PPTP_SETTINGS Settings);
NTSTATUS AmtPtpSetHapticFeedback(_In_ PDEVICE_CONTEXT DeviceContext, _In_ ULONG FeedbackClick, _In_ ULONG FeedbackRelease);
NTSTATUS AmtPtpApplyHapticFeedback(_In_ PDEVICE_CONTEXT DeviceContext);
NTSTATUS AmtPtpActuate(_In_ PDEVICE_CONTEXT DeviceContext, _In_ ULONG Feedback);
VOID AmtPtpResetThreeFingerDrag(_In_ PDEVICE_CONTEXT DeviceContext);

NTSTATUS AmtPtpReadBatteryLevel(_In_ PDEVICE_CONTEXT DeviceContext, _Out_ UCHAR* BatteryLevel);
NTSTATUS AmtPtpControlPanelPipeStart(_In_ PDEVICE_CONTEXT DeviceContext);
VOID AmtPtpControlPanelPipeStop(_In_ PDEVICE_CONTEXT DeviceContext);
