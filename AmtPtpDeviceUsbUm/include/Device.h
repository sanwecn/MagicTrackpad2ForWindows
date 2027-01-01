// Device.h: Device definitions

#include "../../common/ThreeFingerDrag.h"

EXTERN_C_START

typedef struct _PTP_SETTINGS {
	BOOL                        ButtonDisabled;
	ULONG                       StopPressure;
	ULONG                       StopSize;
	BOOL                        IgnoreButtonFinger;
	BOOL                        IgnoreNearFingers;
	BOOL                        PalmRejection;
	BOOL                        InvertMovement;
	ULONG                       FeedbackClick;
	ULONG                       FeedbackRelease;
	BOOL                        ThreeFingerDrag;
	ULONG                       ThreeFingerDragReleaseDelayMs;
	ULONGLONG                   Generation;
} PTP_SETTINGS, *PPTP_SETTINGS;

// Device context struct
typedef struct _DEVICE_CONTEXT
{
	WDFUSBDEVICE                UsbDevice;
	WDFUSBPIPE                  InterruptPipe;
	WDFUSBINTERFACE             UsbInterface;
	WDFQUEUE                    InputQueue;

	USB_DEVICE_DESCRIPTOR       DeviceDescriptor;

	const struct BCM5974_CONFIG *DeviceInfo;

	ULONG                       UsbDeviceTraits;

	UCHAR						PressureQualLevel;
	UCHAR						SgContactSizeQualLevel;
	UCHAR						MuContactSizeQualLevel;

	BOOL                        IsWellspringModeOn;
	BOOL                        IsSurfaceReportOn;
	BOOL                        IsButtonReportOn;
	volatile LONG               RequestedCollection;
	// Serializes Wellspring mode queries/writes and RequestedCollection transitions
	// across HID feature requests, D0Entry/D0Exit, and emergency-reset recovery.
	// Lock order: WellspringModeLock -> HapticFeedbackLock -> SettingsLock.
	WDFWAITLOCK                 WellspringModeLock;

	LARGE_INTEGER				PerfCounter;

	// Guarded by InputStateLock. Lock order: InputStateLock -> SettingsLock.
	WDFWAITLOCK                 InputStateLock;
	PTP_REPORT_AUX              PrevPtpReportAux1, PrevPtpReportAux2;
	ULONGLONG                   InputSettingsGeneration;
	UCHAR                       PrevIsButtonClicked;
	SRWLOCK                     SettingsLock;
	PTP_SETTINGS                Settings;
	BOOLEAN                     SettingsInitialized;
	// Serializes USB haptic reads/writes (0x0322 + 0x0323). Lock order: HapticFeedbackLock -> SettingsLock.
	WDFWAITLOCK                 HapticFeedbackLock;

	// Three-finger drag state machine
	TFD_STATE                   ThreeFingerDragState;
	WDFWAITLOCK                 ThreeFingerDragLock;
	WDFTIMER                    ThreeFingerDragTimer;

	//
	// Emergency reset work item and delayed retry timer
	//
	WDFWORKITEM                 EmergResetWorkItem;
	WDFTIMER                    EmergResetRetryTimer;
	volatile LONG               EmergResetInProgress;
	volatile LONG               IsDeviceActive;
	volatile LONG               EmergResetRecoveryPending;
	volatile LONG               EmergResetRetryCount;
	volatile LONG               EmergResetGeneration;
	volatile LONG               EmergResetQueuedGeneration;
	volatile LONG               EmergResetQueuedFromRetry;

	//
	// Independent haptic restore work item and bounded exponential-backoff retry timer.
	// Kept completely separate from EmergReset* so haptic failures never fail Wellspring
	// mode entry or trigger emergency device resets.
	// Lock order: WellspringModeLock -> HapticFeedbackLock -> SettingsLock.
	// Draining (WdfTimerStop(..., TRUE) / WdfWorkItemFlush) must run without holding
	// WellspringModeLock or HapticFeedbackLock.
	//
	WDFWORKITEM                 HapticRestoreWorkItem;
	WDFTIMER                    HapticRestoreRetryTimer;
	volatile LONG               HapticRestoreInProgress;
	volatile LONG               HapticRestorePending;
	volatile LONG               HapticRestoreRetryCount;
	volatile LONG               HapticRestoreGeneration;
	volatile LONG               HapticRestoreQueuedGeneration;
	volatile LONG               HapticRestoreStopping;

	//
	// Control panel and read-only battery named-pipe servers
	//
	HANDLE                      ControlPanelPipeThread;
	HANDLE                      ControlPanelPipeHandle;
	HANDLE                      BatteryPipeThread;
	HANDLE                      BatteryPipeHandle;
	HANDLE                      ControlPanelStopEvent;
	volatile LONG               ControlPanelPipeRunning;

} DEVICE_CONTEXT, *PDEVICE_CONTEXT;

//
// This macro will generate an inline function called DeviceGetContext
// which will be used to get a pointer to the device context memory
// in a type safe manner.
//
WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(DEVICE_CONTEXT, DeviceGetContext)

//
// Pool tags
//
#define POOL_TAG_PTP_CONTROL 'PTPC'

//
// Timeout for synchronous USB control transfers
//
#define AMT_PTP_USB_CONTROL_TIMEOUT WDF_REL_TIMEOUT_IN_SEC(3)

//
// Maximum retry attempts and backoff delay after a failed emergency reset while the device is active
//
#define AMT_PTP_EMERG_RESET_MAX_RETRIES 3
#define AMT_PTP_EMERG_RESET_RETRY_DELAY WDF_REL_TIMEOUT_IN_SEC(1)

//
// Bounded exponential backoff for independent USB haptic configuration retries
// (500 ms, 1000 ms, 2000 ms; up to 3 retry attempts after initial failure).
//
#define AMT_PTP_HAPTIC_RETRY_MAX_RETRIES 3
#define AMT_PTP_HAPTIC_RETRY_BASE_DELAY_MS 500UL

//
// Only the Magic Trackpad 2 family (TYPE5: PIDs 0x0265 and 0x0324) has haptic
// feedback and a battery. The older MacBook trackpads must not receive those
// vendor requests. DeviceInfo is always set once EvtDevicePrepareHardware has
// succeeded, so no NULL check is needed here.
//
#define AmtPtpIsMagicTrackpad2(DeviceContext) ((DeviceContext)->DeviceInfo->tp_type == TYPE5)

//
// Function to initialize the device's queues and callbacks
//
NTSTATUS
AmtPtpCreateDevice(
	_In_    WDFDRIVER       Driver,
	_Inout_ PWDFDEVICE_INIT DeviceInit
);

//
// Function to select the device's USB configuration and get a WDFUSBDEVICE
// handle
//
EVT_WDF_DEVICE_PREPARE_HARDWARE AmtPtpEvtDevicePrepareHardware;
EVT_WDF_DEVICE_D0_ENTRY AmtPtpEvtDeviceD0Entry;
EVT_WDF_DEVICE_D0_EXIT AmtPtpEvtDeviceD0Exit;
EVT_WDF_WORKITEM AmtPtpEvtEmergResetWorkItem;
EVT_WDF_TIMER AmtPtpEvtEmergResetRetryTimer;
EVT_WDF_WORKITEM AmtPtpEvtHapticRestoreWorkItem;
EVT_WDF_TIMER AmtPtpEvtHapticRestoreRetryTimer;

_IRQL_requires_(PASSIVE_LEVEL)
VOID
AmtPtpStartPendingHapticRestore(
	_In_ PDEVICE_CONTEXT DeviceContext
);

_IRQL_requires_(PASSIVE_LEVEL)
VOID
AmtPtpCancelHapticRestore(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ BOOLEAN SetStopping,
	_In_ BOOLEAN WaitForCallbacks
);

_IRQL_requires_(PASSIVE_LEVEL)
VOID
AmtPtpDrainHapticRestore(
	_In_ PDEVICE_CONTEXT DeviceContext
);

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpConfigContReaderForInterruptEndPoint(
	_In_ PDEVICE_CONTEXT DeviceContext
);

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpGetWellspringMode(
	_In_  PDEVICE_CONTEXT DeviceContext,
	_Out_ BOOL* IsWellspringModeOn
);

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
SelectInterruptInterface(
	_In_ WDFDEVICE Device
);

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpSetWellspringMode(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ BOOL IsWellspringModeOn
);

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpSetHapticFeedback(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ ULONG FeedbackClick,
	_In_ ULONG FeedbackRelease
);

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpApplyHapticFeedback(
	_In_ PDEVICE_CONTEXT DeviceContext
);

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpActuate(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ ULONG Feedback
);

_IRQL_requires_(PASSIVE_LEVEL)
ULONG ReadSettingValue(
	_In_ PWCHAR SettingName,
	_In_ ULONG DefaultValue
);

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpLoadSettings(
	_Inout_ PDEVICE_CONTEXT DeviceContext,
	_In_ BOOLEAN UseDefaultsOnOpenFailure
);

_IRQL_requires_(PASSIVE_LEVEL)
VOID
AmtPtpGetSettings(
	_In_  PDEVICE_CONTEXT DeviceContext,
	_Out_ PPTP_SETTINGS Settings
);

_IRQL_requires_(PASSIVE_LEVEL)
PCHAR
DbgDevicePowerString(
	_In_ WDF_POWER_DEVICE_STATE Type
);

_IRQL_requires_(PASSIVE_LEVEL)
VOID
AmtPtpEvtUsbInterruptPipeReadComplete(
	_In_ WDFUSBPIPE  Pipe,
	_In_ WDFMEMORY   Buffer,
	_In_ size_t      NumBytesTransferred,
	_In_ WDFCONTEXT  Context
);

_IRQL_requires_(PASSIVE_LEVEL)
BOOLEAN
AmtPtpEvtUsbInterruptReadersFailed(
	_In_ WDFUSBPIPE Pipe,
	_In_ NTSTATUS Status,
	_In_ USBD_STATUS UsbdStatus
);

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpServiceTouchInputInterrupt(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ UCHAR* Buffer,
	_In_ size_t NumBytesTransferred
);

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpServiceTouchInputInterruptType5(
	_In_ PDEVICE_CONTEXT DeviceContext,
	_In_ UCHAR* Buffer,
	_In_ size_t NumBytesTransferred
);

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpEmergResetDevice(
	_In_ PDEVICE_CONTEXT DeviceContext
);

EVT_WDF_TIMER AmtPtpThreeFingerDragTimerCallback;

_IRQL_requires_(PASSIVE_LEVEL)
VOID
AmtPtpResetThreeFingerDrag(
	_In_ PDEVICE_CONTEXT DeviceContext
);

_IRQL_requires_(PASSIVE_LEVEL)
BOOLEAN
AmtPtpTryDeliverPendingRelease(
	_In_ PDEVICE_CONTEXT DeviceContext
);

///
/// HID sections
///

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpGetHidDescriptor(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
);

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpGetDeviceAttribs(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
);

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpGetReportDescriptor(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
);

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpReportFeatures(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
);

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpSetFeatures(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
);

//
// Utils
//

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
RequestGetHidXferPacketToReadFromDevice(
	_In_  WDFREQUEST        Request,
	_Out_ HID_XFER_PACKET  *Packet
);

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
RequestGetHidXferPacketToWriteToDevice(
	_In_  WDFREQUEST        Request,
	_Out_ HID_XFER_PACKET  *Packet
);

// Helper function for numberic operation
static inline INT AmtRawToInteger(
	_In_ USHORT x
);

EXTERN_C_END
