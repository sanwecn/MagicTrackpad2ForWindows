// usb_descriptor_tu.c: Compiles AmtPtpDeviceUsbUm headers against common/include
// to expose the generated USB MT2 HID report descriptor, HQA blob, version, and struct sizes.

#include "win_compat.h"
#include <Hid.h>
#include <StaticHidRegistry.h>

static const UCHAR g_UsbHqaBlob[] = { DEFAULT_PTP_HQA_BLOB };

const UCHAR* TestGetUsbMt2ReportDescriptor(size_t* OutLen)
{
	*OutLen = sizeof(AmtPtpMt2ReportDescriptor);
	return AmtPtpMt2ReportDescriptor;
}

USHORT TestGetUsbMt2HidDescriptorLength(void)
{
	return AmtPtpMt2DefaultHidDescriptor.DescriptorList[0].wReportLength;
}

const UCHAR* TestGetUsbHqaBlob(size_t* OutLen)
{
	*OutLen = sizeof(g_UsbHqaBlob);
	return g_UsbHqaBlob;
}

USHORT TestGetUsbDeviceVid(void)
{
	return DEVICE_VID;
}

USHORT TestGetUsbDeviceVersion(void)
{
	return DEVICE_VERSION;
}

size_t TestGetUsbSizePtpContactMt2(void) { return sizeof(PTP_CONTACT_MT2); }
size_t TestGetUsbSizePtpReportMt2(void) { return sizeof(PTP_REPORT_MT2); }
size_t TestGetUsbSizePtpContactLegacy(void) { return sizeof(PTP_CONTACT); }
size_t TestGetUsbSizeTrackpadFingerType5(void) { return sizeof(struct TRACKPAD_FINGER_TYPE5); }
size_t TestGetUsbSizeTrackpadReportType5(void) { return sizeof(struct TRACKPAD_REPORT_TYPE5); }
size_t TestGetUsbSizeTrackpadCombinedType5(void) { return sizeof(struct TRACKPAD_COMBINED_REPORT_TYPE5); }
size_t TestGetUsbSizeMouseReport(void) { return sizeof(struct MOUSE_REPORT); }
