// Device.h: Device-specific struct and routines

#pragma once

#include <PtpProtocol.h>
#include "../../common/ThreeFingerDrag.h"

EXTERN_C_START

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

// Recovery timer scheduling parameters (milliseconds / shift cap).
// Unexpected 0x02 mouse reports and malformed MT2 packets arm recovery with a short
// debounce timeout when no timer is queued; failed PtpFilterConfigureMultiTouch calls
// retry with bounded exponential backoff: 250 ms, 500 ms, 1000 ms, 2000 ms (cap).
#define PTP_RECOVERY_INPUT_TRIGGER_MS 150UL
#define PTP_RECOVERY_RETRY_INITIAL_MS 250UL
#define PTP_RECOVERY_RETRY_MAX_SHIFT  3UL

typedef enum _PTP_RECOVERY_TIMER_ARM_MODE {
    // Only arm when idle (ConfigurationInProgress == 0 and RecoveryTimerArmed == FALSE).
    PtpRecoveryArmIfIdle = 0,
    // Arm when idle, or reschedule if already armed with a strictly later deadline.
    PtpRecoveryArmIfEarlier = 1,
    // Unconditionally arm/reset to the requested timeout (epoch start or outage backoff).
    PtpRecoveryArmForce = 2
} PTP_RECOVERY_TIMER_ARM_MODE;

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
    WDFIOTARGET HapticIoTarget;
    EX_RUNDOWN_REF HapticRundown;
    volatile LONG HapticStopped;
    BOOLEAN     HapticStopping;
    BOOLEAN     IsHidIoDetourCompleted;
    WDFTIMER    HidTransportRecoveryTimer;
    WDFWORKITEM HidTransportRecoveryWorkItem;
    WDFWORKITEM HapticFeedbackWorkItem;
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
    // Guarded by RecoveryLock: tracks whether HidTransportRecoveryTimer is currently
    // queued for the active PowerEpoch, its monotonic 100ns deadline (KeQueryInterruptTime),
    // and consecutive PtpFilterConfigureMultiTouch failures for bounded exponential backoff.
    BOOLEAN RecoveryTimerArmed;
    ULONGLONG RecoveryTimerDeadline100ns;
    ULONG RecoveryRetryCount;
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

	// Three-finger drag state machine (non-paged, dispatch-safe)
	TFD_STATE       ThreeFingerDragState;
	WDFSPINLOCK     ThreeFingerDragLock;
	WDFTIMER        ThreeFingerDragTimer;
	// TRUE from PtpFilterStopThreeFingerDragTimer until the next active PowerEpoch
	// starts; guarded by ThreeFingerDragLock to exclude WdfTimerStart/WdfTimerStop
	// while a synchronous WdfTimerStop(..., TRUE) drain is in progress.
	BOOLEAN         ThreeFingerDragTimerStopping;
	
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

VOID
PtpFilterRecoveryTimerCallback(
    WDFTIMER Timer
);

EVT_WDF_WORKITEM PtpFilterHapticWorkItemCallback;

FORCEINLINE
LONG
PtpFilterAdvanceHapticGeneration(
    _In_ PDEVICE_CONTEXT DeviceContext
)
{
    LONG generation = InterlockedIncrement(&DeviceContext->HapticGeneration);
    if (generation == 0) {
        generation = InterlockedIncrement(&DeviceContext->HapticGeneration);
    }
    return generation;
}

// Arms HidTransportRecoveryTimer with idempotent anti-pushout gating.
// Caller MUST hold DeviceContext->RecoveryLock.
_IRQL_requires_max_(DISPATCH_LEVEL)
FORCEINLINE
BOOLEAN
PtpFilterArmRecoveryTimerLocked(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ LONGLONG Timeout,
    _In_ PTP_RECOVERY_TIMER_ARM_MODE Mode
)
{
    ULONGLONG now100ns;
    ULONGLONG delay100ns;
    ULONGLONG newDeadline100ns;

    if (DeviceContext->HidTransportRecoveryTimer == NULL ||
        (InterlockedCompareExchange(&DeviceContext->PowerEpoch, 0, 0) & 1) == 0) {
        return FALSE;
    }

    delay100ns = (Timeout < 0) ? ((ULONGLONG)(-(Timeout + 1)) + 1ULL) : 0ULL;
    now100ns = KeQueryInterruptTime();
    newDeadline100ns = (now100ns > (~0ULL - delay100ns)) ? ~0ULL : (now100ns + delay100ns);

    if (Mode == PtpRecoveryArmIfIdle) {
        if (InterlockedCompareExchange(&DeviceContext->ConfigurationInProgress, 0, 0) != 0 ||
            DeviceContext->RecoveryTimerArmed) {
            return FALSE;
        }
    }
    else if (Mode == PtpRecoveryArmIfEarlier) {
        if (InterlockedCompareExchange(&DeviceContext->ConfigurationInProgress, 0, 0) != 0) {
            return FALSE;
        }
        if (DeviceContext->RecoveryTimerArmed &&
            newDeadline100ns >= DeviceContext->RecoveryTimerDeadline100ns) {
            return FALSE;
        }
    }

    DeviceContext->RecoveryTimerArmed = TRUE;
    DeviceContext->RecoveryTimerDeadline100ns = newDeadline100ns;
    WdfTimerStart(DeviceContext->HidTransportRecoveryTimer, Timeout);
    return TRUE;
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

VOID PtpBatteryInitialize(WDFDEVICE Device);
VOID PtpBatteryStart(WDFDEVICE Device);
EVT_WDF_DEVICE_SELF_MANAGED_IO_SUSPEND PtpBatterySuspend;
VOID PtpBatteryCleanup(WDFDEVICE Device);

EXTERN_C_END
