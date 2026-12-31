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
	WDFDEVICE CDFirstDevice;

	// \\.\AmtPtpHapticDeviceUm. Unlike the control device it is not deleted with the trackpad
	// while an app holds it open: the app's handle keeps working across a reconnect, and the
	// name stays free for the next trackpad. HapticLock guards only short in-memory updates
	// to HapticDevice, HapticHandles, Trackpads, HapticTrackpad, BatteryTrackpad, and
	// HapticGeneration (never held across sleeps or blocking I/O).
	WDFWAITLOCK HapticLock;
	WDFDEVICE HapticDevice;
	LONG HapticHandles;           // open file objects on HapticDevice
	LONG Trackpads;               // trackpad devices that exist (created, not yet cleaned up)
	WDFDEVICE HapticTrackpad;     // started trackpad with an open/started HapticIoTarget for IOCTL_PTPFILTER_ACTUATE
	WDFDEVICE BatteryTrackpad;    // started trackpad that IOCTL_PTPFILTER_GET_BATTERY reads from (independent of HapticIoTarget)
	volatile LONG HapticGeneration; // bumped whenever HapticTrackpad is published or unpublished

	// Serializes LastActuateTime pacing and PtpFilterActuate across both control devices.
	// Lock ordering: HapticLock, ActuateLock, and SettingsLock are never nested.
	WDFWAITLOCK ActuateLock;
	ULONGLONG LastActuateTime;    // KeQueryInterruptTime() of the last actuation

	// Serializes IOCTL_PTPFILTER_RELOAD_SETTINGS on the parallel admin control queue.
	WDFWAITLOCK SettingsLock;
	
	BOOLEAN ButtonDisabled;
	ULONG StopPressure;
	ULONG StopSize;
	BOOLEAN IgnoreButtonFinger;
	BOOLEAN IgnoreNearFingers;
	BOOLEAN PalmRejection;
	BOOLEAN InvertMovement;
	ULONG FeedbackClick;
	ULONG FeedbackRelease;
} DRIVER_CONTEXT, *PDRIVER_CONTEXT;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(DRIVER_CONTEXT, PtpFilterDriverGetContext)

VOID
PtpFilterReadSettings(
	_Inout_ PDRIVER_CONTEXT DriverContext
);

ULONG
PtpFilterReadSettingValue(
	_In_ PWCHAR SettingName,
	_In_ ULONG DefaultValue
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
