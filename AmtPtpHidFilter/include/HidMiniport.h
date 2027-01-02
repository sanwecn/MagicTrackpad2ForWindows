// Hidminiport.h: HID miniport communication structures
#pragma once

#include <PtpProtocol.h>

// AmtPtpHidFilter only targets Magic Trackpad 2 (TYPE5), so alias PTP_CONTACT / PTP_REPORT
// to the shared packed MT2 report structures.
typedef PTP_CONTACT_MT2 PTP_CONTACT, *PPTP_CONTACT;
typedef PTP_REPORT_MT2 PTP_REPORT, *PPTP_REPORT;

// HID routines
NTSTATUS
PtpFilterGetHidDescriptor(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
);

NTSTATUS
PtpFilterGetDeviceAttribs(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
);

NTSTATUS
PtpFilterGetReportDescriptor(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
);

NTSTATUS
PtpFilterGetStrings(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request,
	_Out_ BOOLEAN* Pending
);

NTSTATUS
PtpFilterGetHidFeatures(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
);

NTSTATUS
PtpFilterSetHidFeatures(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
);

NTSTATUS
PtpFilterWriteReport(
	_In_ WDFDEVICE Device,
	_In_ WDFREQUEST Request
);
