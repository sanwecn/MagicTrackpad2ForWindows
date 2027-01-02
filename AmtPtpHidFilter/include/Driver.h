// Driver.h: common definition
#pragma once

#include <ntddk.h>
#include <wdf.h>
#include <usb.h>
#include <usbdlib.h>
#include <wdfusb.h>
#include <initguid.h>
#include <hidport.h>

#include "Trace.h"

EXTERN_C_START

// Driver context
typedef struct _DRIVER_CONTEXT {
    WDFDEVICE ControlDevice;
    WDFDEVICE BatteryDevice;
	WDFDEVICE CDFirstDevice;

	// \\.\AmtPtpHapticDeviceUm. Unlike the control device it is not deleted with the trackpad
	// while an app holds it open: the app's handle keeps working across a reconnect, and the
	// name stays free for the next trackpad. HapticLock guards the fields below.
	WDFWAITLOCK HapticLock;
	WDFWAITLOCK ReloadLock;       // serializes IOCTL_PTPFILTER_RELOAD_SETTINGS (acquired before HapticLock)
	WDFSPINLOCK SettingsLock;     // DISPATCH_LEVEL-safe leaf lock guarding settings snapshot reads/writes
	WDFDEVICE HapticDevice;
	LONG HapticHandles;           // open file objects on HapticDevice
	LONG Trackpads;               // trackpad devices that exist (created, not yet cleaned up)
	WDFDEVICE HapticTrackpad;     // started trackpad with an active haptic target for IOCTL_PTPFILTER_ACTUATE and IOCTL_PTPFILTER_RELOAD_SETTINGS
	WDFDEVICE BatteryTrackpad;    // started trackpad that IOCTL_PTPFILTER_GET_BATTERY reads cached battery from
	ULONGLONG LastActuateTime;    // KeQueryInterruptTime() of the last actuation
	BOOLEAN HapticActuateInProgress; // TRUE while an actuation HID report is in flight
	
	BOOLEAN ButtonDisabled;
	ULONG StopPressure;
	ULONG StopSize;
	BOOLEAN IgnoreButtonFinger;
	BOOLEAN IgnoreNearFingers;
	BOOLEAN PalmRejection;
	BOOLEAN InvertMovement;
	// Coherent (FeedbackClick, FeedbackRelease) pair: low 32 bits = FeedbackClick,
	// high 32 bits = FeedbackRelease. Published atomically by PtpFilterReadSettings
	// and read under deviceContext->HapticFeedbackLock.
	volatile LONG64 HapticFeedbackSettings;
	BOOLEAN ThreeFingerDrag;
	ULONG ThreeFingerDragReleaseDelayMs;
	// Monotonic read/publish sequence for PtpFilterReadSettings so an older
	// concurrent registry read (e.g. from PtpFilterSelfManagedIoInit or
	// PtpFilterConfigureMultiTouch) cannot overwrite a newer publication
	// (e.g. from IOCTL_PTPFILTER_RELOAD_SETTINGS), without forcing recovery
	// or initialization to block on ReloadLock / slow HID feature writes.
	volatile LONG SettingsReadSequence;
	volatile LONG SettingsPublishedSequence; // written under HapticLock, read atomically by input path
} DRIVER_CONTEXT, *PDRIVER_CONTEXT;

typedef struct _PTP_SETTINGS_SNAPSHOT {
	BOOLEAN ButtonDisabled;
	ULONG StopPressure;
	ULONG StopSize;
	BOOLEAN IgnoreButtonFinger;
	BOOLEAN IgnoreNearFingers;
	BOOLEAN PalmRejection;
	BOOLEAN InvertMovement;
	ULONG FeedbackClick;
	ULONG FeedbackRelease;
	BOOLEAN ThreeFingerDrag;
	ULONG ThreeFingerDragReleaseDelayMs;
	LONG SettingsGeneration;
} PTP_SETTINGS_SNAPSHOT, *PPTP_SETTINGS_SNAPSHOT;

#define PTP_DEFAULT_FEEDBACK_CLICK   0x08081EUL
#define PTP_DEFAULT_FEEDBACK_RELEASE 0x020218UL

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(DRIVER_CONTEXT, PtpFilterDriverGetContext)

FORCEINLINE
LONG
PtpFilterBeginSettingsRead(
	_Inout_ PDRIVER_CONTEXT DriverContext
)
{
	return InterlockedIncrement(&DriverContext->SettingsReadSequence);
}

FORCEINLINE
VOID
PtpFilterPublishHapticSettings(
	_Inout_ PDRIVER_CONTEXT DriverContext,
	_In_ ULONG FeedbackClick,
	_In_ ULONG FeedbackRelease
)
{
	LONG64 packed = (LONG64)(((ULONGLONG)FeedbackRelease << 32) | (ULONGLONG)FeedbackClick);
	InterlockedExchange64(&DriverContext->HapticFeedbackSettings, packed);
}

FORCEINLINE
BOOLEAN
PtpFilterPublishSettingsSnapshot(
	_Inout_ PDRIVER_CONTEXT DriverContext,
	_In_ LONG ReadSequence,
	_In_ const PTP_SETTINGS_SNAPSHOT* Snapshot
)
{
	BOOLEAN published = FALSE;

	WdfWaitLockAcquire(DriverContext->HapticLock, NULL);
	if ((LONG)((ULONG)ReadSequence - (ULONG)DriverContext->SettingsPublishedSequence) > 0) {
		WdfSpinLockAcquire(DriverContext->SettingsLock);
		DriverContext->ButtonDisabled = Snapshot->ButtonDisabled;
		DriverContext->StopPressure = Snapshot->StopPressure;
		DriverContext->StopSize = Snapshot->StopSize;
		DriverContext->IgnoreButtonFinger = Snapshot->IgnoreButtonFinger;
		DriverContext->IgnoreNearFingers = Snapshot->IgnoreNearFingers;
		DriverContext->PalmRejection = Snapshot->PalmRejection;
		DriverContext->InvertMovement = Snapshot->InvertMovement;
		DriverContext->ThreeFingerDrag = Snapshot->ThreeFingerDrag;
		DriverContext->ThreeFingerDragReleaseDelayMs = Snapshot->ThreeFingerDragReleaseDelayMs;
		InterlockedExchange(&DriverContext->SettingsPublishedSequence, ReadSequence);
		WdfSpinLockRelease(DriverContext->SettingsLock);
		PtpFilterPublishHapticSettings(DriverContext, Snapshot->FeedbackClick, Snapshot->FeedbackRelease);
		published = TRUE;
	}
	WdfWaitLockRelease(DriverContext->HapticLock);

	return published;
}

FORCEINLINE
VOID
PtpFilterReadHapticSettings(
	_In_ PDRIVER_CONTEXT DriverContext,
	_Out_opt_ PULONG FeedbackClick,
	_Out_opt_ PULONG FeedbackRelease
)
{
	ULONGLONG packed = (ULONGLONG)InterlockedCompareExchange64(&DriverContext->HapticFeedbackSettings, 0, 0);
	if (FeedbackClick != NULL) {
		*FeedbackClick = (ULONG)packed;
	}
	if (FeedbackRelease != NULL) {
		*FeedbackRelease = (ULONG)(packed >> 32);
	}
}

FORCEINLINE
VOID
PtpFilterReadSettingsSnapshot(
	_In_ PDRIVER_CONTEXT DriverContext,
	_Out_ PPTP_SETTINGS_SNAPSHOT Snapshot
)
{
	WdfSpinLockAcquire(DriverContext->SettingsLock);
	Snapshot->ButtonDisabled = DriverContext->ButtonDisabled;
	Snapshot->StopPressure = DriverContext->StopPressure;
	Snapshot->StopSize = DriverContext->StopSize;
	Snapshot->IgnoreButtonFinger = DriverContext->IgnoreButtonFinger;
	Snapshot->IgnoreNearFingers = DriverContext->IgnoreNearFingers;
	Snapshot->PalmRejection = DriverContext->PalmRejection;
	Snapshot->InvertMovement = DriverContext->InvertMovement;
	Snapshot->ThreeFingerDrag = DriverContext->ThreeFingerDrag;
	Snapshot->ThreeFingerDragReleaseDelayMs = DriverContext->ThreeFingerDragReleaseDelayMs;
	Snapshot->SettingsGeneration = DriverContext->SettingsPublishedSequence;
	WdfSpinLockRelease(DriverContext->SettingsLock);

	PtpFilterReadHapticSettings(
		DriverContext,
		&Snapshot->FeedbackClick,
		&Snapshot->FeedbackRelease
	);
}

VOID
PtpFilterReadSettings(
	_Inout_ PDRIVER_CONTEXT DriverContext
);

ULONG
PtpFilterReadSettingValue(
	_In_ PWCHAR SettingName,
	_In_ ULONG DefaultValue
);

NTSTATUS
PtpFilterWriteSettingValue(
	_In_ PWCHAR SettingName,
	_In_ ULONG Value
);

// Common entry points
DRIVER_INITIALIZE DriverEntry;
EVT_WDF_DRIVER_DEVICE_ADD PtpFilterEvtDeviceAdd;
EVT_WDF_OBJECT_CONTEXT_CLEANUP PtpFilterEvtDriverContextCleanup;

// Device specific routines
#include "Device.h"
#include "Queue.h"
#include "Hac.h"
#include "Diagnostics.h"
#include "Metadata/StaticHidRegistry.h"
#include "HidMiniport.h"
#include "HidDevice.h"
#include "Input.h"
#include "ControlDevice.h"

// Pool Tag
#define PTP_LIST_POOL_TAG 'LTPA'
#define REPORT_BUFFER_SIZE   1024

EXTERN_C_END
