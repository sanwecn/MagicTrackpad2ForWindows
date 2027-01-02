// Device.h: Device-specific struct and routines

#pragma once

#include <PtpProtocol.h>
#include "../../common/ThreeFingerDrag.h"

EXTERN_C_START

// =============================================================================
// Centralized Driver Lock-Ordering & Synchronization Contract
// =============================================================================
// All 9 synchronization primitives in AmtPtpHidFilter are listed below with
// their IRQL constraints, allowed nesting order, and I/O discipline. Any new
// lock acquisition MUST conform to this table.
//
// Primitive                                     | Type           | IRQL               | Protects
// ----------------------------------------------+----------------+--------------------+------------------------------------------------------------
// 1. DRIVER_CONTEXT.ReloadLock                  | WDFWAITLOCK    | PASSIVE_LEVEL      | Serializes IOCTL_PTPFILTER_RELOAD_SETTINGS transactions.
// 2. DRIVER_CONTEXT.HapticLock                  | WDFWAITLOCK    | PASSIVE_LEVEL      | Control/Battery/Haptic device handles, HapticTrackpad,
//                                               |                |                    | BatteryTrackpad, Trackpads, HapticHandles, Actuate gate,
//                                               |                |                    | SettingsPublishedSequence writes, Haptic.HapticStopping.
// 3. DEVICE_CONTEXT.Haptic.HapticRundown        | EX_RUNDOWN_REF | Acq <= DISPATCH    | Protects Haptic.HapticIoTarget lifetime across in-flight
//                                               |                | Wait PASSIVE_LEVEL | actuation, reload haptic writes, and deferred haptic work.
// 4. DEVICE_CONTEXT.Haptic.HapticFeedbackLock   | WDFWAITLOCK    | PASSIVE_LEVEL      | 0xF2 0x22/0x23 haptic writes, AppliedFeedback* cache,
//                                               |                |                    | HapticFeedbackEnabled teardown gate.
// 5. DEVICE_CONTEXT.Recovery.RecoveryLock       | WDFSPINLOCK    | <= DISPATCH_LEVEL  | PowerEpoch, DeviceConfigured, ActiveEpochTransportReads,
//                                               |                |                    | TransportFailureGeneration, RecoveryDragResetGeneration,
//                                               |                |                    | ConfigurationInProgress, recovery timer/workitem ownership.
// 6. DEVICE_CONTEXT.InputStateLock              | WDFSPINLOCK    | <= DISPATCH_LEVEL  | PrevPtpReportAux1/2, PrevIsButtonClicked,
//                                               |                |                    | InputSettingsGeneration.
// 7. DEVICE_CONTEXT.ThreeFingerDrag.            | WDFSPINLOCK    | <= DISPATCH_LEVEL  | ThreeFingerDragState, ThreeFingerDragTimerStopping,
//    ThreeFingerDragLock                        |                |                    | ThreeFingerDragTimer start/stop serialization.
// 8. DEVICE_CONTEXT.Battery.Lock                | WDFSPINLOCK    | <= DISPATCH_LEVEL  | Battery.Epoch transitions and Battery.Timer start/stop.
// 9. DRIVER_CONTEXT.SettingsLock                | WDFSPINLOCK    | <= DISPATCH_LEVEL  | Leaf lock for coherent DRIVER_CONTEXT settings snapshots.
//
// Allowed nesting hierarchies (outer -> inner):
//   - ReloadLock -> HapticLock -> SettingsLock (leaf)
//   - ReloadLock -> HapticLock -> HapticRundown (ExAcquireRundownProtection only)
//   - ReloadLock -> HapticRundown (held across I/O) -> HapticFeedbackLock
//   - InputStateLock -> SettingsLock (leaf)
//
// Forbidden nesting:
//   - RecoveryLock, InputStateLock, ThreeFingerDragLock, and Battery.Lock are
//     mutually independent and MUST NEVER be nested with each other.
//   - HapticLock MUST NEVER be nested with HapticFeedbackLock.
//   - SettingsLock is a pure leaf spinlock; NEVER acquire any lock inside it.
//
// Synchronous I/O & blocking-wait rules:
//   - NEVER perform synchronous I/O, WdfIoTargetPurge, WdfTimerStop(..., TRUE),
//     WdfWorkItemFlush, or ExWaitForRundownProtectionRelease while holding any
//     WDFSPINLOCK (RecoveryLock, InputStateLock, ThreeFingerDragLock,
//     Battery.Lock, SettingsLock) or DRIVER_CONTEXT.HapticLock.
//   - HapticFeedbackLock (PASSIVE_LEVEL WDFWAITLOCK) is the sole lock held
//     across bounded synchronous 0xF2 0x22/0x23 haptic feature writes; teardown
//     purges HapticIoTarget outside HapticLock before waiting on HapticRundown.
// =============================================================================

// {FF969022-3111-4441-8F88-875440172C2E} for the device interface
DEFINE_GUID(GUID_DEVICEINTERFACE_AmtPtpHidFilter,
    0xff969022, 0x3111, 0x4441, 0x8f, 0x88, 0x87, 0x54, 0x40, 0x17, 0x2c, 0x2e);

// Definition
#define HID_XFER_PACKET_SIZE 32

// How long to wait for the pad to acknowledge a SET_FEATURE. On a new Bluetooth connection
// the first acknowledgement has been seen to take about 5 s, and sometimes it never comes.
#define PTP_FEATURE_REPORT_TIMEOUT_SEC 8

#define HID_VID_APPLE_USB 0x05ac
#define HID_VID_APPLE_BT  0x004c
#define HID_PID_MAGIC_TRACKPAD_2 0x0265
#define HID_PID_MAGIC_TRACKPAD_2_USBC 0x0324

/* device-specific parameters */
typedef struct _BCM5974_PARAM {
    int min;			/* device minimum reading */
    int max;			/* device maximum reading */
} BCM5974_PARAM, *PBCM5974_PARAM;

// Only one battery sample (including its property write) can be in flight.
typedef struct _BATTERY_CONTEXT {
    WDFIOTARGET Target;
    WDFTIMER Timer;
    WDFSPINLOCK Lock;
    volatile LONG Epoch; // odd while running, even while stopped
    volatile LONG Busy;
    LONG SampleEpoch;
    volatile LONG64 Cached;
    LONG64 Published;
    HID_XFER_PACKET Packet;
    UCHAR Report[64];
    PIO_WORKITEM Work;
    PDEVICE_OBJECT Pdo;
} BATTERY_CONTEXT;

// Transport recovery and power-epoch state machine (non-paged, owned by Recovery.c).
typedef struct _TRANSPORT_RECOVERY_CONTEXT {
    WDFTIMER    HidTransportRecoveryTimer;
    WDFWORKITEM HidTransportRecoveryWorkItem;
    // Serializes PowerEpoch transitions, DeviceConfigured updates, and ownership of
    // HidTransportRecoveryTimer / HidTransportRecoveryWorkItem / HapticFeedbackWorkItem
    // between power transitions and concurrent I/O completions or recovery callbacks.
    WDFSPINLOCK RecoveryLock;
    // IOCTL_HID_READ_REPORT requests in flight to the HID transport. Incremented
    // right before WdfRequestSend, decremented when the send fails or the request
    // completes. Never reset: in-flight reads survive D0 transitions and decrement
    // on completion.
    volatile LONG OutstandingTransportReads;
    // Consecutive zero-byte or unhandled HID transport completions without an
    // intervening valid MT2/mouse frame. Reset on valid frame delivery, recovery
    // completion, and power epoch transitions.
    volatile LONG ConsecutiveEmptyReads;
    // IOCTL_HID_READ_REPORT requests in flight for the current active PowerEpoch.
    // Guarded by RecoveryLock and reset whenever PowerEpoch transitions so stale
    // prior-epoch reads do not suppress replenishment after sleep/wake.
    volatile LONG ActiveEpochTransportReads;
    // Set while PtpFilterRecoveryTimerCallback is configuring the device.
    volatile LONG ConfigurationInProgress;
    // Power epoch: odd while active in D0 (between SelfManagedIoInit/Restart and
    // SelfManagedIoSuspend/D0Exit/SelfManagedIoCleanup), even while stopped/suspended/removing.
    volatile LONG PowerEpoch;
    // Device State. Non-zero (TRUE) while transport reads may be issued. Set when self-managed
    // I/O starts or restarts, before the multitouch configuration has run; cleared on D0
    // exit/suspend and on a transport failure until the recovery timer has reconfigured the
    // device. Always mutated under RecoveryLock and accessed via interlocked operations.
    volatile LONG DeviceConfigured;
    // Incremented under RecoveryLock by PtpFilterScheduleTransportRecovery or
    // PtpFilterHandleSpuriousTransportRead when a transport read failure or
    // spurious-read backoff clears DeviceConfigured in an active power epoch.
    // Compared against RecoveryDragResetGeneration so PtpFilterRecoveryTimerCallback
    // only resets three-finger drag (before publishing DeviceConfigured=TRUE) when
    // recovering from a failed/backed-off transport generation, never on the normal
    // initial/resume configuration timer, and stamped on each WORKER_REQUEST_CONTEXT
    // so delayed same-epoch completions from a pre-outage generation are discarded
    // before parsing.
    volatile LONG TransportFailureGeneration;
    LONG RecoveryDragResetGeneration;
} TRANSPORT_RECOVERY_CONTEXT;

// Haptic target, rundown protection, and 0xF2 0x22/0x23 configuration state
// (non-paged, owned by Haptics.c and ControlDevice.c lifecycle hooks).
typedef struct _HAPTIC_CONTEXT {
    WDFIOTARGET HapticIoTarget;
    EX_RUNDOWN_REF HapticRundown;
    volatile LONG HapticStopped;
    BOOLEAN     HapticStopping;
    WDFWORKITEM HapticFeedbackWorkItem;
    // Set while HapticFeedbackWorkItem is queued or running.
    volatile LONG HapticFeedbackInProgress;
    // Serializes 0xF2 0x22/0x23 haptic configuration writes, AppliedFeedback* state,
    // and the HapticFeedbackEnabled teardown guard on this device.
    WDFWAITLOCK HapticFeedbackLock;
    // TRUE between SelfManagedIoInit and SelfManagedIoCleanup while HidIoTarget may
    // receive haptic configuration writes. Guarded by HapticFeedbackLock.
    BOOLEAN HapticFeedbackEnabled;
    // Incremented whenever the hardware may have lost its haptic configuration (prepare,
    // D0 exit, self-managed I/O init/suspend/restart/cleanup, transport failure, or
    // multitouch recovery). Never 0; 0 is reserved in AppliedFeedback*Generation to mean
    // "not yet applied".
    volatile LONG HapticGeneration;
    LONG  AppliedFeedbackClickGeneration;
    ULONG AppliedFeedbackClick;
    LONG  AppliedFeedbackReleaseGeneration;
    ULONG AppliedFeedbackRelease;
} HAPTIC_CONTEXT;

// Three-finger drag state machine and release timer runtime (non-paged, dispatch-safe).
typedef struct _TFD_RUNTIME_CONTEXT {
    TFD_STATE       ThreeFingerDragState;
    WDFSPINLOCK     ThreeFingerDragLock;
    WDFTIMER        ThreeFingerDragTimer;
    // TRUE from PtpFilterStopThreeFingerDragTimer until the next active PowerEpoch
    // starts; guarded by ThreeFingerDragLock to exclude WdfTimerStart/WdfTimerStop
    // while a synchronous WdfTimerStop(..., TRUE) drain is in progress.
    BOOLEAN         ThreeFingerDragTimerStopping;
} TFD_RUNTIME_CONTEXT;

// Preallocated transport read request/memory slot.
// OwnerMask tracks both the issuing stack (while WdfRequestSend is unwinding)
// and the in-flight completion callback so a slot is never reused while either
// stack still references the WDFREQUEST.
#define HID_READ_REQUEST_POOL_SIZE     4UL
#define HID_READ_SLOT_FREE             0L
#define HID_READ_SLOT_SENDER_OWNED     1L
#define HID_READ_SLOT_COMPLETION_OWNED 2L

// Maximum consecutive zero-byte or unhandled transport completions before backing off
// from immediate work-item retries to timer-backed recovery.
#define PTP_CONSECUTIVE_EMPTY_READ_THRESHOLD 4L

typedef struct _HID_READ_REQUEST_SLOT {
    WDFREQUEST Request;
    WDFMEMORY Memory;
    volatile LONG OwnerMask;
} HID_READ_REQUEST_SLOT, *PHID_READ_REQUEST_SLOT;

// Device Context
typedef struct _DEVICE_CONTEXT
{
    PDEVICE_OBJECT  WdmDeviceObject;
    WDFDEVICE       Device;
    WDFQUEUE        HidReadQueue;
    BATTERY_CONTEXT Battery;
    TRANSPORT_RECOVERY_CONTEXT Recovery;
    HAPTIC_CONTEXT  Haptic;
    TFD_RUNTIME_CONTEXT ThreeFingerDrag;

    // Device identification
    USHORT VendorID;
    USHORT ProductID;
    USHORT VersionNumber;
    BCM5974_PARAM X;
    BCM5974_PARAM Y;

    // List of buffers
    WDFLOOKASIDE HidReadBufferLookaside;
    HID_READ_REQUEST_SLOT HidReadRequestPool[HID_READ_REQUEST_POOL_SIZE];

    // System HID transport
    WDFIOTARGET HidIoTarget;
    BOOLEAN     IsHidIoDetourCompleted;

	// Selective reporting flags (REPORTID_FUNCSWITCH), defaulting to TRUE.
	// Accessed via interlocked operations; SurfaceReportGeneration increments on
	// every surface-off transition before PtpFilterResetThreeFingerDrag so an
	// in-flight pre-switch frame cannot re-arm three-finger drag after reset, and
	// ButtonReportGeneration increments on every button-off transition so an
	// in-flight pre-switch frame cannot deliver a stale physical click.
	volatile LONG   IsSurfaceReportOn;
	volatile LONG   IsButtonReportOn;
	volatile LONG   SurfaceReportGeneration;
	volatile LONG   ButtonReportGeneration;

	// for locking the pointer (guarded by InputStateLock)
	WDFSPINLOCK     InputStateLock;
	PTP_REPORT_AUX  PrevPtpReportAux1, PrevPtpReportAux2;
	UCHAR           PrevIsButtonClicked;
	LONG            InputSettingsGeneration;

} DEVICE_CONTEXT, *PDEVICE_CONTEXT;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(DEVICE_CONTEXT, PtpFilterGetContext)

// Request context
typedef struct _WORKER_REQUEST_CONTEXT {
    PDEVICE_CONTEXT DeviceContext;
    WDFMEMORY RequestMemory;
    PHID_READ_REQUEST_SLOT PoolSlot;
    LONG PowerEpoch;
    LONG TransportFailureGeneration;
} WORKER_REQUEST_CONTEXT, * PWORKER_REQUEST_CONTEXT;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(WORKER_REQUEST_CONTEXT, WorkerRequestGetContext)

// Initialization routines
NTSTATUS
PtpFilterCreateDevice(
    _Inout_ PWDFDEVICE_INIT DeviceInit,
	_In_ WDFDRIVER Driver
);

// Power Management Handlers
EVT_WDF_DEVICE_PREPARE_HARDWARE PtpFilterPrepareHardware;
EVT_WDF_DEVICE_D0_ENTRY PtpFilterDeviceD0Entry;
EVT_WDF_DEVICE_D0_EXIT PtpFilterDeviceD0Exit;
EVT_WDF_DEVICE_SELF_MANAGED_IO_INIT PtpFilterSelfManagedIoInit;
EVT_WDF_DEVICE_SELF_MANAGED_IO_RESTART PtpFilterSelfManagedIoRestart;
EVT_WDF_DEVICE_SELF_MANAGED_IO_SUSPEND PtpFilterSelfManagedIoSuspend;
EVT_WDF_DEVICE_SELF_MANAGED_IO_CLEANUP PtpFilterSelfManagedIoCleanup;

// Device Management routines
NTSTATUS
PtpFilterConfigureMultiTouch(
    _In_ WDFDEVICE Device
);

NTSTATUS
PtpFilterSendHidReport(
    _In_opt_ WDFIOTARGET IoTarget,
    _In_ ULONG IoControlCode,
    _In_ UCHAR ReportId,
    _In_ PUCHAR pReportData,
    _In_ ULONG ReportDataSize,
    _In_ LONGLONG Timeout
);

NTSTATUS
PtpFilterSendHidFeatureReport(
    _In_ WDFDEVICE Device,
    _In_ UCHAR ReportId,
    _In_ PUCHAR pReportData,
    _In_ ULONG ReportDataSize
);

NTSTATUS
PtpFilterSendHidOutputReport(
    _In_ WDFDEVICE Device,
    _In_ UCHAR ReportId,
    _In_ PUCHAR pReportData,
    _In_ ULONG ReportDataSize
);

// Transport Recovery routines (Recovery.c)
_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS
PtpFilterRecoveryInitialize(
    _In_ WDFDEVICE Device
);

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID
PtpFilterRecoveryResetForPrepareHardware(
    _In_ PDEVICE_CONTEXT DeviceContext
);

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID
PtpFilterStartTransportRecovery(
    _In_ PDEVICE_CONTEXT DeviceContext
);

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID
PtpFilterStopTransportRecovery(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ BOOLEAN WaitForCallbacks
);

VOID
PtpFilterRecoveryTimerCallback(
    WDFTIMER Timer
);

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
PtpFilterArmRecoveryTimerForEpoch(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG ExpectedEpoch,
    _In_ LONGLONG Timeout
);

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
PtpFilterScheduleTransportRecovery(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG ExpectedEpoch,
    _In_ LONG ExpectedGeneration
);

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
PtpFilterHandleSpuriousTransportRead(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG ExpectedEpoch,
    _In_ LONG ExpectedGeneration
);

_IRQL_requires_max_(DISPATCH_LEVEL)
LONG
PtpFilterRecoveryGetPowerEpoch(
    _In_ PDEVICE_CONTEXT DeviceContext
);

_IRQL_requires_max_(DISPATCH_LEVEL)
BOOLEAN
PtpFilterRecoveryIsEpochActive(
    _In_ PDEVICE_CONTEXT DeviceContext
);

_IRQL_requires_max_(DISPATCH_LEVEL)
BOOLEAN
PtpFilterRecoveryIsFrameCurrent(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG ExpectedEpoch,
    _In_ LONG ExpectedGeneration
);

_IRQL_requires_max_(DISPATCH_LEVEL)
BOOLEAN
PtpFilterRecoveryIsActiveAndConfigured(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _Out_opt_ PLONG PowerEpoch,
    _Out_opt_ PLONG TransportFailureGeneration
);

_IRQL_requires_max_(DISPATCH_LEVEL)
BOOLEAN
PtpFilterRecoveryIsEpochActiveAndConfigured(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG ExpectedEpoch
);

_IRQL_requires_max_(DISPATCH_LEVEL)
BOOLEAN
PtpFilterRecoveryQueryReadDepth(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG ExpectedEpoch,
    _Out_ PLONG ActiveEpochReads,
    _Out_ PLONG OutstandingReads
);

_IRQL_requires_max_(DISPATCH_LEVEL)
BOOLEAN
PtpFilterRecoveryTryBeginTransportRead(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG ExpectedEpoch,
    _Out_ PLONG OutTransportGeneration,
    _In_opt_ PHID_READ_REQUEST_SLOT PoolSlot
);

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
PtpFilterRecoveryAbortTransportRead(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG PowerEpoch,
    _In_ LONG TransportFailureGeneration
);

_IRQL_requires_max_(DISPATCH_LEVEL)
BOOLEAN
PtpFilterRecoveryCompleteTransportRead(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONG RequestEpoch,
    _In_ LONG RequestGeneration,
    _Out_opt_ PLONG CurrentEpoch,
    _Out_opt_ PLONG CurrentGeneration
);

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
PtpFilterRecoveryResetEmptyReads(
    _In_ PDEVICE_CONTEXT DeviceContext
);

_IRQL_requires_max_(DISPATCH_LEVEL)
VOID
PtpFilterRecoveryEnqueueReplenishIfActive(
    _In_ PDEVICE_CONTEXT DeviceContext
);

// Haptics routines (Haptics.c)
_IRQL_requires_max_(PASSIVE_LEVEL)
VOID
PtpFilterHapticInitRundown(
    _In_ PDEVICE_CONTEXT DeviceContext
);

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS
PtpFilterHapticInitialize(
    _In_ WDFDEVICE Device
);

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS
PtpFilterHapticTargetInitialize(
    _In_ WDFDEVICE Device
);

_IRQL_requires_max_(PASSIVE_LEVEL)
NTSTATUS
PtpFilterHapticTargetRestart(
    _In_ WDFDEVICE Device
);

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID
PtpFilterHapticEnable(
    _In_ PDEVICE_CONTEXT DeviceContext
);

_IRQL_requires_max_(PASSIVE_LEVEL)
VOID
PtpFilterHapticCleanup(
    _In_ PDEVICE_CONTEXT DeviceContext
);

EVT_WDF_WORKITEM PtpFilterHapticWorkItemCallback;

FORCEINLINE
LONG
PtpFilterAdvanceHapticGeneration(
    _In_ PDEVICE_CONTEXT DeviceContext
)
{
    LONG generation = InterlockedIncrement(&DeviceContext->Haptic.HapticGeneration);
    if (generation == 0) {
        generation = InterlockedIncrement(&DeviceContext->Haptic.HapticGeneration);
    }
    return generation;
}

NTSTATUS
PtpFilterApplyHapticFeedbackOnTarget(
    _In_ WDFDEVICE Device,
    _In_ WDFIOTARGET IoTarget
);

NTSTATUS
PtpFilterApplyHapticFeedback(
    _In_ WDFDEVICE Device
);

NTSTATUS
PtpFilterSetHapticFeedback(
    _In_ WDFDEVICE Device,
    _In_ ULONG FeedbackClick,
    _In_ ULONG FeedbackRelease
);

NTSTATUS
PtpFilterActuate(
    _In_ WDFDEVICE Device,
    _In_ ULONG Feedback
);

VOID PtpBatteryInitialize(WDFDEVICE Device);
VOID PtpBatteryStart(WDFDEVICE Device);
EVT_WDF_DEVICE_SELF_MANAGED_IO_SUSPEND PtpBatterySuspend;
VOID PtpBatteryCleanup(WDFDEVICE Device);

EXTERN_C_END
