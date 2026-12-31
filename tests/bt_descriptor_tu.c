// bt_descriptor_tu.c: Compiles AmtPtpHidFilter headers against common/include
// to expose the generated Bluetooth MT2 HID report descriptor, HQA blob, version, and struct sizes.

#include "win_compat.h"
#include <Metadata/StaticHidRegistry.h>
#include <PtpProtocol.h>

// Match AmtPtpHidFilter/include/HidMiniport.h aliases
typedef PTP_CONTACT_MT2 PTP_CONTACT, *PPTP_CONTACT;
typedef PTP_REPORT_MT2  PTP_REPORT,  *PPTP_REPORT;

static const UCHAR g_BtHqaBlob[] = { DEFAULT_PTP_HQA_BLOB };

const UCHAR* TestGetBtMt2ReportDescriptor(size_t* OutLen)
{
	*OutLen = sizeof(PtpReportDescriptorMagicTrackpad2);
	return PtpReportDescriptorMagicTrackpad2;
}

USHORT TestGetBtMt2HidDescriptorLength(void)
{
	return PtpDefaultHidDescriptorMagicTrackpad2.DescriptorList[0].wReportLength;
}

const UCHAR* TestGetBtHqaBlob(size_t* OutLen)
{
	*OutLen = sizeof(g_BtHqaBlob);
	return g_BtHqaBlob;
}

USHORT TestGetBtDeviceVid(void)
{
	return DEVICE_VID;
}

USHORT TestGetBtDeviceVersion(void)
{
	return DEVICE_VERSION;
}

size_t TestGetBtSizePtpContact(void) { return sizeof(PTP_CONTACT); }
size_t TestGetBtSizePtpReport(void) { return sizeof(PTP_REPORT); }
size_t TestGetBtSizeTrackpadFingerType5(void) { return sizeof(TRACKPAD_FINGER_TYPE5); }
size_t TestGetBtSizeTrackpadReportType5(void) { return sizeof(TRACKPAD_REPORT_TYPE5); }
size_t TestGetBtSizeMouseReport(void) { return sizeof(MOUSE_REPORT); }
