// Hid.h: Device-related HID definitions
#pragma once

#include <hidport.h>

#include <AppleDefinition.h>
#include <HidCommon.h>
#include <WindowsHidCommon.h>
#include <MagicTrackpad2Descriptor.h>
#include <PtpProtocol.h>

// Device family metadata
#include "DeviceFamily/Wellspring3.h"
#include "DeviceFamily/Wellspring5.h"
#include "DeviceFamily/Wellspring6.h"
#include "DeviceFamily/Wellspring7A.h"
#include "DeviceFamily/Wellspring8.h"

typedef UCHAR HID_REPORT_DESCRIPTOR, *PHID_REPORT_DESCRIPTOR;

#define DEVICE_VERSION 0x01

typedef struct _HID_AAPL_MOUSE_REPORT {
	struct {
		UCHAR  bButtons;
		UCHAR  wXData;
		UCHAR  wYData;
		UINT   Padding;
	} InputReport;
} HID_AAPL_MOUSE_REPORT, *PHID_AAPL_MOUSE_REPORT;

typedef struct _HID_INPUT_REPORT {
	UCHAR ReportID;
	HID_AAPL_MOUSE_REPORT MouseReport;
} HID_INPUT_REPORT, *PHID_INPUT_REPORT;

#pragma pack(1)
typedef struct _PTP_CONTACT {
	UCHAR		Confidence : 1;
	UCHAR		TipSwitch  : 1;
	UCHAR		Padding    : 6;
	ULONG		ContactID;
	USHORT		X;
	USHORT		Y;
} PTP_CONTACT, *PPTP_CONTACT;
#pragma pack()

typedef struct _PTP_REPORT {
	UCHAR       ReportID;
	PTP_CONTACT Contacts[5];
	USHORT      ScanTime;
	UCHAR       ContactCount;
	UCHAR       IsButtonClicked;
} PTP_REPORT, *PPTP_REPORT;

typedef struct _PTP_USERMODEAPP_CONF_REPORT {
	UCHAR		ReportID;
	UCHAR		PressureQualificationLevel;
	UCHAR		SingleContactSizeQualificationLevel;
	UCHAR		MultipleContactSizeQualificationLevel;
} PTP_USERMODEAPP_CONF_REPORT, *PPTP_USERMODEAPP_CONF_REPORT;
