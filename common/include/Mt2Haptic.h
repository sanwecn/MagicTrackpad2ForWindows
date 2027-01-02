// Mt2Haptic.h: Shared Magic Trackpad 2 haptic report templates and byte packing
// Pure C, header-only, safe in both KMDF (Bluetooth) and UMDF (USB) drivers.
#pragma once

#define MT2_HAPTIC_REPORT_SIZE        14U
#define MT2_HAPTIC_REPORT_ID_CLICK    0x22U
#define MT2_HAPTIC_REPORT_ID_RELEASE  0x23U
#define MT2_HAPTIC_REPORT_ID_ACTUATE  0x53U

// Caps from LinuxMagicForce tuning notes: values above 0x20 (byte 5) and 0x40
// (byte 10) are experimental hardware-stress settings.
#define MT2_HAPTIC_ACTUATE_MAX_BYTE5  0x20UL
#define MT2_HAPTIC_ACTUATE_MAX_BYTE10 0x40UL

static __inline VOID
Mt2HapticPackConfigReport(
	_Out_ UCHAR OutReport[MT2_HAPTIC_REPORT_SIZE],
	_In_ UCHAR ReportId,
	_In_ ULONG Feedback
)
{
	static const UCHAR kTemplate[MT2_HAPTIC_REPORT_SIZE] = {
		0x00, 0x01, 0x00, 0x78, 0x02, 0x00, 0x24,
		0x30, 0x06, 0x01, 0x00, 0x18, 0x48, 0x13
	};
	ULONG i;

	for (i = 0; i < MT2_HAPTIC_REPORT_SIZE; i++) {
		OutReport[i] = kTemplate[i];
	}

	OutReport[0] = ReportId;
	OutReport[2] = (UCHAR)(Feedback >> 0);
	OutReport[5] = (UCHAR)(Feedback >> 8);
	OutReport[10] = (UCHAR)(Feedback >> 16);
}

static __inline VOID
Mt2HapticPackClickReport(
	_Out_ UCHAR OutReport[MT2_HAPTIC_REPORT_SIZE],
	_In_ ULONG FeedbackClick
)
{
	Mt2HapticPackConfigReport(OutReport, MT2_HAPTIC_REPORT_ID_CLICK, FeedbackClick);
}

static __inline VOID
Mt2HapticPackReleaseReport(
	_Out_ UCHAR OutReport[MT2_HAPTIC_REPORT_SIZE],
	_In_ ULONG FeedbackRelease
)
{
	Mt2HapticPackConfigReport(OutReport, MT2_HAPTIC_REPORT_ID_RELEASE, FeedbackRelease);
}

// Packs the 14-byte MT2 immediate actuation output report (ID 0x53).
// NOTE: MirrorByte10ToByte8 preserves existing transport wire behavior until
// real MT2 hardware testing confirms firmware semantics for byte 8:
// - USB (AmtPtpDeviceUsbUm) currently mirrors byte 10 into byte 8 (MirrorByte10ToByte8 = TRUE).
// - Bluetooth (AmtPtpHidFilter) currently keeps byte 8 fixed at 0x06 (MirrorByte10ToByte8 = FALSE).
static __inline VOID
Mt2HapticPackActuateReport(
	_Out_ UCHAR OutReport[MT2_HAPTIC_REPORT_SIZE],
	_In_ ULONG Feedback,
	_In_ BOOLEAN MirrorByte10ToByte8
)
{
	static const UCHAR kTemplate[MT2_HAPTIC_REPORT_SIZE] = {
		MT2_HAPTIC_REPORT_ID_ACTUATE, 0x01, 0x00, 0x78, 0x02, 0x00, 0x24,
		0x30, 0x06, 0x01, 0x00, 0x18, 0x48, 0x12
	};
	ULONG byte5;
	ULONG byte10;
	ULONG i;

	for (i = 0; i < MT2_HAPTIC_REPORT_SIZE; i++) {
		OutReport[i] = kTemplate[i];
	}

	byte5 = (Feedback >> 8) & 0xFFUL;
	if (byte5 > MT2_HAPTIC_ACTUATE_MAX_BYTE5) {
		byte5 = MT2_HAPTIC_ACTUATE_MAX_BYTE5;
	}

	byte10 = (Feedback >> 16) & 0xFFUL;
	if (byte10 > MT2_HAPTIC_ACTUATE_MAX_BYTE10) {
		byte10 = MT2_HAPTIC_ACTUATE_MAX_BYTE10;
	}

	OutReport[2] = (UCHAR)(Feedback >> 0);
	OutReport[5] = (UCHAR)byte5;
	OutReport[10] = (UCHAR)byte10;
	if (MirrorByte10ToByte8) {
		OutReport[8] = OutReport[10];
	}
}
