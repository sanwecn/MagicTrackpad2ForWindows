// mt2_protocol_test.c: Repeatable comparison tests for shared Magic Trackpad 2 protocol
// headers (common/include/*), generated USB & Bluetooth HID report descriptors, and
// AmtPtpMt2DecodeContacts across both transport wrappers.

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "win_compat.h"
#include <HidCommon.h>
#include <WindowsHidCommon.h>
#include <MagicTrackpad2Descriptor.h>
#include <PtpProtocol.h>
#include <Mt2Decoder.h>

#include "golden_descriptors.h"

// Exports from usb_descriptor_tu.c (compiled with AmtPtpDeviceUsbUm/include)
extern const UCHAR* TestGetUsbMt2ReportDescriptor(size_t* OutLen);
extern USHORT TestGetUsbMt2HidDescriptorLength(void);
extern const UCHAR* TestGetUsbHqaBlob(size_t* OutLen);
extern USHORT TestGetUsbDeviceVid(void);
extern USHORT TestGetUsbDeviceVersion(void);
extern size_t TestGetUsbSizePtpContactMt2(void);
extern size_t TestGetUsbSizePtpReportMt2(void);
extern size_t TestGetUsbSizePtpContactLegacy(void);
extern size_t TestGetUsbSizeTrackpadFingerType5(void);
extern size_t TestGetUsbSizeTrackpadReportType5(void);
extern size_t TestGetUsbSizeTrackpadCombinedType5(void);
extern size_t TestGetUsbSizeMouseReport(void);

// Exports from bt_descriptor_tu.c (compiled with AmtPtpHidFilter/include)
extern const UCHAR* TestGetBtMt2ReportDescriptor(size_t* OutLen);
extern USHORT TestGetBtMt2HidDescriptorLength(void);
extern const UCHAR* TestGetBtHqaBlob(size_t* OutLen);
extern USHORT TestGetBtDeviceVid(void);
extern USHORT TestGetBtDeviceVersion(void);
extern size_t TestGetBtSizePtpContact(void);
extern size_t TestGetBtSizePtpReport(void);
extern size_t TestGetBtSizeTrackpadFingerType5(void);
extern size_t TestGetBtSizeTrackpadReportType5(void);
extern size_t TestGetBtSizeMouseReport(void);

static int g_Checks = 0;
static int g_Failures = 0;

#define CHECK(cond, ...) \
	do { \
		g_Checks++; \
		if (!(cond)) { \
			g_Failures++; \
			fprintf(stderr, "FAIL [%s:%d]: ", __FILE__, __LINE__); \
			fprintf(stderr, __VA_ARGS__); \
			fprintf(stderr, "\n"); \
		} \
	} while (0)

#define CHECK_EQ_U32(actual, expected, label) \
	CHECK((UINT32)(actual) == (UINT32)(expected), \
		"%s: actual=%u (0x%x), expected=%u (0x%x)", \
		(label), (unsigned)(actual), (unsigned)(actual), \
		(unsigned)(expected), (unsigned)(expected))

// MT2 axis bounds used identically by both AmtPtpDeviceUsbUm and AmtPtpHidFilter
static const AMT_MT2_AXIS_BOUNDS MT2_BOUNDS = {
	-3678, 3934, -2479, 2586
};

// ============================================================================
// Reference pre-refactor decoder (verbatim copy of the original driver loop
// prior to extracting AmtPtpMt2DecodeContacts) for differential comparison.
// ============================================================================

static ULONG RefIsqrt(ULONG v)
{
	ULONG r = 0, bit = 1UL << 30;
	while (bit > v) bit >>= 2;
	while (bit) {
		if (v >= r + bit) { v -= r + bit; r = (r >> 1) + bit; }
		else r >>= 1;
		bit >>= 2;
	}
	return r;
}

static VOID RefContactBox(UCHAR touchMajor, UCHAR touchMinor, UCHAR orientation, USHORT* width, USHORT* height)
{
	static const USHORT cosK[5] = { 1024, 946, 724, 392, 0 };
	static const USHORT sinK[5] = { 0, 392, 724, 946, 1024 };
	INT k = (INT)(orientation & 7) - 4;
	ULONG a = (ULONG)(touchMajor ? touchMajor : 1) << 2;
	ULONG b = (ULONG)(touchMinor ? touchMinor : 1) << 2;
	ULONG ac, as, bc, bs, w, h;
	if (k < 0) k = -k;
	ac = (a * cosK[k] + 512) >> 10; as = (a * sinK[k] + 512) >> 10;
	bc = (b * cosK[k] + 512) >> 10; bs = (b * sinK[k] + 512) >> 10;
	w = RefIsqrt(as * as + bc * bc);
	h = RefIsqrt(ac * ac + bs * bs);
	*width = (USHORT)(w ? w : 1);
	*height = (USHORT)(h ? h : 1);
}

static UINT32 RefSetMsb(UINT32 v)
{
	return v | ((UINT32)1 << 31);
}

static VOID RefDecodeMt2Contacts(
	const TRACKPAD_FINGER_TYPE5* fingers,
	size_t raw_n,
	const AMT_MT2_AXIS_BOUNDS* bounds,
	const AMT_MT2_DECODER_SETTINGS* settings,
	PPTP_REPORT_AUX prevAux1,
	PPTP_REPORT_AUX prevAux2,
	UCHAR prevIsButtonClicked,
	PPTP_REPORT_MT2 ptpReport,
	PAMT_MT2_RELEASED_SLOTS releasedSlots
)
{
	size_t i;

	if (releasedSlots != NULL) {
		releasedSlots->Count = 0;
		releasedSlots->ReleasedIds[0] = (UINT32)-1;
		releasedSlots->ReleasedIds[1] = (UINT32)-1;
	}

	{
		USHORT presentSlots = 0;
		for (size_t k = 0; k < raw_n; k++) {
			presentSlots |= (USHORT)(1u << fingers[k].Id);
		}
		for (size_t k = 0; k < 2; k++) {
			PPTP_REPORT_AUX aux = !k ? prevAux1 : prevAux2;
			if (aux->Id != (UINT32)-1 && (presentSlots & (USHORT)(1u << (aux->Id & 0xF))) == 0) {
				if (releasedSlots != NULL) {
					releasedSlots->ReleasedIds[releasedSlots->Count++] = aux->Id;
				}
				aux->Id = (UINT32)-1;
				aux->TipSwitch = 0;
			}
		}
	}

	if (raw_n >= PTP_MAX_CONTACT_POINTS) raw_n = PTP_MAX_CONTACT_POINTS;
	ptpReport->ContactCount = (UCHAR)raw_n;

	for (i = 0; i < raw_n; i++) {
		const TRACKPAD_FINGER_TYPE5* f = &fingers[i];
		INT x = (SHORT)(f->AbsoluteX << 3) >> 3;
		INT y = -(SHORT)(f->AbsoluteY << 3) >> 3;

		x = (x - bounds->XMin) > 0 ? (x - bounds->XMin) : 0;
		y = (y - bounds->YMin) > 0 ? (y - bounds->YMin) : 0;

		if (settings->InvertMovement) {
			x = (bounds->XMax - bounds->XMin) - x;
			y = (bounds->YMax - bounds->YMin) - y;
			if (x < 0) x = 0;
			if (y < 0) y = 0;
		}

		ptpReport->Contacts[i].ContactID = f->Id;
		ptpReport->Contacts[i].TipSwitch = (settings->IgnoreNearFingers == FALSE ? (f->State & 0x4) != 0 : (f->State >= 3 && f->State <= 5)) ? 1 : 0;
		ptpReport->Contacts[i].Confidence = (settings->PalmRejection == FALSE ? TRUE : f->Finger != 6) ? 1 : 0;

		PPTP_REPORT_AUX prev_contact = NULL;
		if (
			prevAux1->Id != RefSetMsb(f->Id) &&
			prevAux2->Id != RefSetMsb(f->Id) &&
			(settings->IgnoreButtonFinger == FALSE ? TRUE : (!prevIsButtonClicked || !ptpReport->IsButtonClicked)) &&
			(settings->StopPressure == 0xffffffff ? TRUE : f->Pressure > settings->StopPressure) &&
			(settings->StopSize == 0xffffffff ? TRUE : f->Size > settings->StopSize)
		) {
			PPTP_REPORT_AUX contact;
			if (prevAux1->Id == f->Id) contact = prevAux1;
			else if (prevAux2->Id == f->Id) contact = prevAux2;
			else if (!prevAux1->TipSwitch) contact = prevAux1;
			else contact = prevAux2;

			contact->X = (USHORT)x;
			contact->Y = (USHORT)y;
			contact->Id = f->Id;
			contact->TipSwitch = ptpReport->Contacts[i].TipSwitch;
		} else {
			for (size_t j = 0; j < 2; j++) {
				PPTP_REPORT_AUX contact = !j ? prevAux1 : prevAux2;
				if (contact->Id == f->Id || contact->Id == RefSetMsb(f->Id)) {
					contact->TipSwitch = ptpReport->Contacts[i].TipSwitch;
					if (contact->TipSwitch) {
						prev_contact = contact;
						contact->Id = RefSetMsb(contact->Id);
					} else {
						contact->Id = (UINT32)-1;
					}
				}
			}
		}

		ptpReport->Contacts[i].X = prev_contact ? prev_contact->X : (USHORT)x;
		ptpReport->Contacts[i].Y = prev_contact ? prev_contact->Y : (USHORT)y;

		if (ptpReport->Contacts[i].TipSwitch) {
			USHORT width, height;
			RefContactBox(f->TouchMajor, f->TouchMinor, (UCHAR)f->Orientation, &width, &height);
			ptpReport->Contacts[i].Width = width;
			ptpReport->Contacts[i].Height = height;
		}
		ptpReport->Contacts[i].Pressure = f->Pressure;
		ptpReport->MechanicalForce = (USHORT)(ptpReport->MechanicalForce + f->Pressure);
		ptpReport->Contacts[i].Size = f->Size;
		ptpReport->Contacts[i].TouchMajor = f->TouchMajor;
		ptpReport->Contacts[i].TouchMinor = f->TouchMinor;
		ptpReport->Contacts[i].Orientation = (UCHAR)f->Orientation;
		ptpReport->Contacts[i].Finger = (UCHAR)f->Finger;
		ptpReport->Contacts[i].State = (UCHAR)f->State;
	}
}

// ============================================================================
// Transport wrapper helpers (mirroring AmtPtpDeviceUsbUm/InputInterrupt.c and
// AmtPtpHidFilter/Input.c)
// ============================================================================

typedef struct _TRANSPORT_STATE {
	PTP_REPORT_AUX PrevAux1;
	PTP_REPORT_AUX PrevAux2;
	UCHAR          PrevIsButtonClicked;
	USHORT         ConfidenceRejectedMask;
	BOOLEAN        ButtonDisabled;
	BOOLEAN        IsSurfaceReportOn; // Used by USB transport
	AMT_MT2_DECODER_SETTINGS Settings;
} TRANSPORT_STATE;

static VOID TransportStateInit(TRANSPORT_STATE* s)
{
	memset(s, 0, sizeof(*s));
	s->PrevAux1.Id = (UINT32)-1;
	s->PrevAux2.Id = (UINT32)-1;
	s->IsSurfaceReportOn = TRUE;
	s->Settings.StopPressure = 0xffffffffu;
	s->Settings.StopSize = 0xffffffffu;
	s->Settings.IgnoreNearFingers = TRUE;
}

static TRACKPAD_FINGER_TYPE5 MakeFinger(
	INT x13,
	INT y13,
	UCHAR id,
	UCHAR state,
	UCHAR fingerType,
	UCHAR pressure,
	UCHAR size,
	UCHAR touchMajor,
	UCHAR touchMinor,
	UCHAR orientation
)
{
	TRACKPAD_FINGER_TYPE5 f;
	memset(&f, 0, sizeof(f));
	f.AbsoluteX = (UINT32)(x13 & 0x1FFF);
	f.AbsoluteY = (UINT32)(y13 & 0x1FFF);
	f.TouchMajor = touchMajor;
	f.TouchMinor = touchMinor;
	f.Size = size;
	f.Pressure = pressure;
	f.Id = id & 0xF;
	f.Orientation = orientation & 0x7;
	f.Finger = fingerType & 0x7;
	f.State = state & 0x7;
	return f;
}

// Build a USB combined wire packet (8-byte MOUSE_REPORT + 4-byte TRACKPAD_REPORT_TYPE5 + N fingers)
static size_t BuildUsbPacket(
	UCHAR* buf,
	size_t bufCap,
	UINT32 timestamp18,
	UCHAR button,
	const TRACKPAD_FINGER_TYPE5* fingers,
	size_t fingerCount
)
{
	size_t needed = sizeof(MOUSE_REPORT) + sizeof(TRACKPAD_REPORT_TYPE5) + fingerCount * sizeof(TRACKPAD_FINGER_TYPE5);
	if (needed > bufCap) abort();

	memset(buf, 0, needed);
	buf[0] = 0x02; // Mouse ReportId

	TRACKPAD_REPORT_TYPE5* mt = (TRACKPAD_REPORT_TYPE5*)(buf + sizeof(MOUSE_REPORT));
	mt->ReportId = 0x31;
	mt->Button = button & 0x1;
	mt->TimestampLow = timestamp18 & 0x1F;
	mt->TimestampHigh = (timestamp18 >> 5) & 0x1FFF;

	if (fingerCount > 0) {
		memcpy(buf + sizeof(MOUSE_REPORT) + sizeof(TRACKPAD_REPORT_TYPE5),
		       fingers, fingerCount * sizeof(TRACKPAD_FINGER_TYPE5));
	}
	return needed;
}

// Build a Bluetooth wire packet (4-byte TRACKPAD_REPORT_TYPE5 + N fingers)
static size_t BuildBtPacket(
	UCHAR* buf,
	size_t bufCap,
	UINT32 timestamp18,
	UCHAR button,
	const TRACKPAD_FINGER_TYPE5* fingers,
	size_t fingerCount
)
{
	size_t needed = sizeof(TRACKPAD_REPORT_TYPE5) + fingerCount * sizeof(TRACKPAD_FINGER_TYPE5);
	if (needed > bufCap) abort();

	memset(buf, 0, needed);
	TRACKPAD_REPORT_TYPE5* mt = (TRACKPAD_REPORT_TYPE5*)buf;
	mt->ReportId = 0x31;
	mt->Button = button & 0x1;
	mt->TimestampLow = timestamp18 & 0x1F;
	mt->TimestampHigh = (timestamp18 >> 5) & 0x1FFF;

	if (fingerCount > 0) {
		memcpy(buf + sizeof(TRACKPAD_REPORT_TYPE5),
		       fingers, fingerCount * sizeof(TRACKPAD_FINGER_TYPE5));
	}
	return needed;
}

// Run USB wrapper (AmtPtpDeviceUsbUm/InputInterrupt.c: AmtPtpServiceTouchInputInterruptType5)
static VOID RunUsbTransport(
	const UCHAR* packet,
	size_t packetLen,
	TRANSPORT_STATE* state,
	PTP_REPORT_MT2* outReport,
	AMT_MT2_RELEASED_SLOTS* outReleased,
	BOOLEAN useReference
)
{
	const TRACKPAD_REPORT_TYPE5* mt = (const TRACKPAD_REPORT_TYPE5*)(packet + sizeof(MOUSE_REPORT));
	const TRACKPAD_FINGER_TYPE5* fingers = (const TRACKPAD_FINGER_TYPE5*)(packet + sizeof(MOUSE_REPORT) + sizeof(TRACKPAD_REPORT_TYPE5));
	size_t raw_n = (packetLen - sizeof(MOUSE_REPORT) - sizeof(TRACKPAD_REPORT_TYPE5)) / sizeof(TRACKPAD_FINGER_TYPE5);
	UINT32 timestamp = (mt->TimestampHigh << 5) | mt->TimestampLow;

	memset(outReport, 0, sizeof(*outReport));
	outReport->ReportID = REPORTID_MULTITOUCH;
	outReport->ScanTime = (USHORT)((USHORT)timestamp * 10);
	outReport->IsButtonClicked = state->ButtonDisabled ? 0 : (UCHAR)mt->Button;

	if (outReleased != NULL) {
		outReleased->Count = 0;
		outReleased->ReleasedIds[0] = (UINT32)-1;
		outReleased->ReleasedIds[1] = (UINT32)-1;
	}

	if (state->IsSurfaceReportOn) {
		if (useReference) {
			RefDecodeMt2Contacts(fingers, raw_n, &MT2_BOUNDS, &state->Settings,
				&state->PrevAux1, &state->PrevAux2, state->PrevIsButtonClicked, outReport, outReleased);
		} else {
			AmtPtpMt2DecodeContacts(fingers, raw_n, &MT2_BOUNDS, &state->Settings,
				&state->PrevAux1, &state->PrevAux2, state->PrevIsButtonClicked,
				&state->ConfidenceRejectedMask, outReport, outReleased);
		}
	}

	state->PrevIsButtonClicked = outReport->IsButtonClicked;
}

// Run Bluetooth filter wrapper (AmtPtpHidFilter/Input.c: PtpFilterInputParseReport / PtpFilterInputParseMT2Report)
static BOOLEAN RunBtTransport(
	const UCHAR* packet,
	size_t packetLen,
	TRANSPORT_STATE* state,
	PTP_REPORT_MT2* outReport,
	AMT_MT2_RELEASED_SLOTS* outReleased,
	BOOLEAN useReference
)
{
	// Mirror mouse-report stripping in PtpFilterInputParseReport
	if (packetLen > 0 && packet[0] == 0x02) {
		if (packetLen <= sizeof(MOUSE_REPORT)) return FALSE;
		packet += sizeof(MOUSE_REPORT);
		packetLen -= sizeof(MOUSE_REPORT);
	}

	if (packetLen < sizeof(TRACKPAD_REPORT_TYPE5) ||
		(packetLen - sizeof(TRACKPAD_REPORT_TYPE5)) % sizeof(TRACKPAD_FINGER_TYPE5) != 0 ||
		packet[0] != 0x31) {
		return FALSE;
	}

	const TRACKPAD_REPORT_TYPE5* mt = (const TRACKPAD_REPORT_TYPE5*)packet;
	const TRACKPAD_FINGER_TYPE5* fingers = (const TRACKPAD_FINGER_TYPE5*)(packet + sizeof(TRACKPAD_REPORT_TYPE5));
	size_t raw_n = (packetLen - sizeof(TRACKPAD_REPORT_TYPE5)) / sizeof(TRACKPAD_FINGER_TYPE5);
	UINT32 timestamp = (mt->TimestampHigh << 5) | mt->TimestampLow;

	memset(outReport, 0, sizeof(*outReport));
	outReport->ReportID = REPORTID_MULTITOUCH;
	outReport->ScanTime = (USHORT)((USHORT)timestamp * 10);
	outReport->IsButtonClicked = state->ButtonDisabled ? 0 : (UCHAR)mt->Button;

	if (useReference) {
		RefDecodeMt2Contacts(fingers, raw_n, &MT2_BOUNDS, &state->Settings,
			&state->PrevAux1, &state->PrevAux2, state->PrevIsButtonClicked, outReport, outReleased);
	} else {
		AmtPtpMt2DecodeContacts(fingers, raw_n, &MT2_BOUNDS, &state->Settings,
			&state->PrevAux1, &state->PrevAux2, state->PrevIsButtonClicked,
			&state->ConfidenceRejectedMask, outReport, outReleased);
	}

	state->PrevIsButtonClicked = outReport->IsButtonClicked;
	return TRUE;
}

static BOOLEAN ReleasedSlotsEqual(const AMT_MT2_RELEASED_SLOTS* a, const AMT_MT2_RELEASED_SLOTS* b)
{
	return a->Count == b->Count &&
		a->ReleasedIds[0] == b->ReleasedIds[0] &&
		a->ReleasedIds[1] == b->ReleasedIds[1];
}

static BOOLEAN AuxEqual(const PTP_REPORT_AUX* a, const PTP_REPORT_AUX* b)
{
	return a->Id == b->Id &&
		a->X == b->X &&
		a->Y == b->Y &&
		a->TipSwitch == b->TipSwitch;
}

// Helper to run one frame through BOTH USB and Bluetooth transports (shared + reference)
// and verify all four outputs (USB shared, USB ref, BT shared, BT ref) are byte-for-byte identical.
static VOID StepAndCompareBothTransports(
	UINT32 timestamp18,
	UCHAR button,
	const TRACKPAD_FINGER_TYPE5* fingers,
	size_t fingerCount,
	TRANSPORT_STATE* usbSharedState,
	TRANSPORT_STATE* usbRefState,
	TRANSPORT_STATE* btSharedState,
	TRANSPORT_STATE* btRefState,
	PTP_REPORT_MT2* outReport,
	AMT_MT2_RELEASED_SLOTS* outReleased,
	const char* label
)
{
	UCHAR usbPkt[sizeof(MOUSE_REPORT) + sizeof(TRACKPAD_REPORT_TYPE5) + 16 * sizeof(TRACKPAD_FINGER_TYPE5)];
	UCHAR btPkt[sizeof(TRACKPAD_REPORT_TYPE5) + 16 * sizeof(TRACKPAD_FINGER_TYPE5)];
	size_t usbLen = BuildUsbPacket(usbPkt, sizeof(usbPkt), timestamp18, button, fingers, fingerCount);
	size_t btLen  = BuildBtPacket(btPkt, sizeof(btPkt), timestamp18, button, fingers, fingerCount);

	PTP_REPORT_MT2 usbSharedRep, usbRefRep, btSharedRep, btRefRep;
	AMT_MT2_RELEASED_SLOTS usbSharedRel, usbRefRel, btSharedRel, btRefRel;

	RunUsbTransport(usbPkt, usbLen, usbSharedState, &usbSharedRep, &usbSharedRel, FALSE);
	RunUsbTransport(usbPkt, usbLen, usbRefState,    &usbRefRep,    &usbRefRel,    TRUE);

	BOOLEAN btOkShared = RunBtTransport(btPkt, btLen, btSharedState, &btSharedRep, &btSharedRel, FALSE);
	BOOLEAN btOkRef    = RunBtTransport(btPkt, btLen, btRefState,    &btRefRep,    &btRefRel,    TRUE);

	CHECK(btOkShared && btOkRef, "%s: BT packet parsing failed", label);
	CHECK(memcmp(&usbSharedRep, &usbRefRep, sizeof(PTP_REPORT_MT2)) == 0, "%s: USB shared vs ref report mismatch", label);
	CHECK(memcmp(&btSharedRep,  &btRefRep,  sizeof(PTP_REPORT_MT2)) == 0, "%s: BT shared vs ref report mismatch", label);
	CHECK(memcmp(&usbSharedRep, &btSharedRep, sizeof(PTP_REPORT_MT2)) == 0, "%s: USB vs BT report mismatch", label);

	CHECK(ReleasedSlotsEqual(&usbSharedRel, &usbRefRel), "%s: USB shared vs ref releasedSlots mismatch", label);
	CHECK(ReleasedSlotsEqual(&btSharedRel,  &btRefRel),  "%s: BT shared vs ref releasedSlots mismatch", label);
	CHECK(ReleasedSlotsEqual(&usbSharedRel, &btSharedRel), "%s: USB vs BT releasedSlots mismatch", label);

	CHECK(AuxEqual(&usbSharedState->PrevAux1, &usbRefState->PrevAux1), "%s: USB PrevAux1 mismatch", label);
	CHECK(AuxEqual(&usbSharedState->PrevAux2, &usbRefState->PrevAux2), "%s: USB PrevAux2 mismatch", label);
	CHECK(AuxEqual(&btSharedState->PrevAux1,  &btRefState->PrevAux1),  "%s: BT PrevAux1 mismatch", label);
	CHECK(AuxEqual(&btSharedState->PrevAux2,  &btRefState->PrevAux2),  "%s: BT PrevAux2 mismatch", label);
	CHECK(AuxEqual(&usbSharedState->PrevAux1, &btSharedState->PrevAux1), "%s: USB vs BT PrevAux1 mismatch", label);
	CHECK(AuxEqual(&usbSharedState->PrevAux2, &btSharedState->PrevAux2), "%s: USB vs BT PrevAux2 mismatch", label);
	CHECK(usbSharedState->ConfidenceRejectedMask == btSharedState->ConfidenceRejectedMask, "%s: USB vs BT ConfidenceRejectedMask mismatch", label);

	if (outReport != NULL) *outReport = usbSharedRep;
	if (outReleased != NULL) *outReleased = usbSharedRel;
}

// ============================================================================
// Test 1: Struct packing, versions, and generated descriptor bytes
// ============================================================================

static VOID TestDescriptorsAndPacking(void)
{
	// Packing across both driver include graphs
	CHECK_EQ_U32(TestGetUsbSizePtpContactMt2(), 21, "USB sizeof(PTP_CONTACT_MT2)");
	CHECK_EQ_U32(TestGetUsbSizePtpReportMt2(), 112, "USB sizeof(PTP_REPORT_MT2)");
	CHECK_EQ_U32(TestGetUsbSizePtpContactLegacy(), 9, "USB sizeof(legacy PTP_CONTACT)");
	CHECK_EQ_U32(TestGetUsbSizeTrackpadFingerType5(), 9, "USB sizeof(TRACKPAD_FINGER_TYPE5)");
	CHECK_EQ_U32(TestGetUsbSizeTrackpadReportType5(), 4, "USB sizeof(TRACKPAD_REPORT_TYPE5)");
	CHECK_EQ_U32(TestGetUsbSizeTrackpadCombinedType5(), 12, "USB sizeof(TRACKPAD_COMBINED_REPORT_TYPE5)");
	CHECK_EQ_U32(TestGetUsbSizeMouseReport(), 8, "USB sizeof(MOUSE_REPORT)");

	CHECK_EQ_U32(TestGetBtSizePtpContact(), 21, "BT sizeof(PTP_CONTACT)");
	CHECK_EQ_U32(TestGetBtSizePtpReport(), 112, "BT sizeof(PTP_REPORT)");
	CHECK_EQ_U32(TestGetBtSizeTrackpadFingerType5(), 9, "BT sizeof(TRACKPAD_FINGER_TYPE5)");
	CHECK_EQ_U32(TestGetBtSizeTrackpadReportType5(), 4, "BT sizeof(TRACKPAD_REPORT_TYPE5)");
	CHECK_EQ_U32(TestGetBtSizeMouseReport(), 8, "BT sizeof(MOUSE_REPORT)");

	// Driver-specific DEVICE_VERSION and shared DEVICE_VID
	CHECK_EQ_U32(TestGetUsbDeviceVid(), 0x8910, "USB DEVICE_VID");
	CHECK_EQ_U32(TestGetBtDeviceVid(), 0x8910, "BT DEVICE_VID");
	CHECK_EQ_U32(TestGetUsbDeviceVersion(), 0x01, "USB DEVICE_VERSION");
	CHECK_EQ_U32(TestGetBtDeviceVersion(), 0x100, "BT DEVICE_VERSION");

	// USB generated HID report descriptor (822 bytes)
	size_t usbDescLen = 0;
	const UCHAR* usbDesc = TestGetUsbMt2ReportDescriptor(&usbDescLen);
	CHECK_EQ_U32(usbDescLen, sizeof(EXPECTED_USB_MT2_DESCRIPTOR), "USB descriptor byte length");
	CHECK_EQ_U32(TestGetUsbMt2HidDescriptorLength(), sizeof(EXPECTED_USB_MT2_DESCRIPTOR), "USB HID_DESCRIPTOR wReportLength");
	if (usbDescLen == sizeof(EXPECTED_USB_MT2_DESCRIPTOR)) {
		size_t diffIdx = 0;
		for (; diffIdx < usbDescLen; diffIdx++) {
			if (usbDesc[diffIdx] != EXPECTED_USB_MT2_DESCRIPTOR[diffIdx]) break;
		}
		CHECK(diffIdx == usbDescLen,
			"USB descriptor mismatch at byte %zu: actual=0x%02x expected=0x%02x",
			diffIdx,
			diffIdx < usbDescLen ? usbDesc[diffIdx] : 0,
			diffIdx < usbDescLen ? EXPECTED_USB_MT2_DESCRIPTOR[diffIdx] : 0);
	}

	// Bluetooth generated HID report descriptor (799 bytes)
	size_t btDescLen = 0;
	const UCHAR* btDesc = TestGetBtMt2ReportDescriptor(&btDescLen);
	CHECK_EQ_U32(btDescLen, sizeof(EXPECTED_BT_MT2_DESCRIPTOR), "BT descriptor byte length");
	CHECK_EQ_U32(TestGetBtMt2HidDescriptorLength(), sizeof(EXPECTED_BT_MT2_DESCRIPTOR), "BT HID_DESCRIPTOR wReportLength");
	if (btDescLen == sizeof(EXPECTED_BT_MT2_DESCRIPTOR)) {
		size_t diffIdx = 0;
		for (; diffIdx < btDescLen; diffIdx++) {
			if (btDesc[diffIdx] != EXPECTED_BT_MT2_DESCRIPTOR[diffIdx]) break;
		}
		CHECK(diffIdx == btDescLen,
			"BT descriptor mismatch at byte %zu: actual=0x%02x expected=0x%02x",
			diffIdx,
			diffIdx < btDescLen ? btDesc[diffIdx] : 0,
			diffIdx < btDescLen ? EXPECTED_BT_MT2_DESCRIPTOR[diffIdx] : 0);
	}

	// USB descriptor must be BT descriptor (799 bytes) + 23-byte usermode config TLC
	CHECK(usbDescLen == btDescLen + 23, "USB descriptor should be BT descriptor + 23 bytes");
	if (usbDescLen >= btDescLen) {
		CHECK(memcmp(usbDesc, btDesc, btDescLen) == 0, "USB descriptor prefix differs from BT descriptor");
	}

	// HQA certification blob (256 bytes) in both transports
	size_t usbHqaLen = 0, btHqaLen = 0;
	const UCHAR* usbHqa = TestGetUsbHqaBlob(&usbHqaLen);
	const UCHAR* btHqa = TestGetBtHqaBlob(&btHqaLen);
	CHECK_EQ_U32(usbHqaLen, sizeof(EXPECTED_HQA_BLOB), "USB HQA blob length");
	CHECK_EQ_U32(btHqaLen, sizeof(EXPECTED_HQA_BLOB), "BT HQA blob length");
	CHECK(memcmp(usbHqa, EXPECTED_HQA_BLOB, sizeof(EXPECTED_HQA_BLOB)) == 0, "USB HQA blob bytes mismatch");
	CHECK(memcmp(btHqa, EXPECTED_HQA_BLOB, sizeof(EXPECTED_HQA_BLOB)) == 0, "BT HQA blob bytes mismatch");
}

// ============================================================================
// Test 2: Ellipse math (AmtPtpIsqrt and AmtPtpMt2ContactBox)
// ============================================================================

static VOID TestEllipseMath(void)
{
	CHECK_EQ_U32(AmtPtpIsqrt(0), 0, "isqrt(0)");
	CHECK_EQ_U32(AmtPtpIsqrt(1), 1, "isqrt(1)");
	CHECK_EQ_U32(AmtPtpIsqrt(15), 3, "isqrt(15)");
	CHECK_EQ_U32(AmtPtpIsqrt(16), 4, "isqrt(16)");
	CHECK_EQ_U32(AmtPtpIsqrt(1020UL * 1020UL), 1020, "isqrt(1020^2)");

	// Orientation 4 = major axis along Y -> Width = minor<<2, Height = major<<2
	USHORT w = 0, h = 0;
	AmtPtpMt2ContactBox(50, 20, 4, &w, &h);
	CHECK_EQ_U32(w, 80, "ContactBox orient=4 Width");
	CHECK_EQ_U32(h, 200, "ContactBox orient=4 Height");

	// Orientation 0 = major axis along X -> Width = major<<2, Height = minor<<2
	AmtPtpMt2ContactBox(50, 20, 0, &w, &h);
	CHECK_EQ_U32(w, 200, "ContactBox orient=0 Width");
	CHECK_EQ_U32(h, 80, "ContactBox orient=0 Height");

	// Zero inputs must still produce non-zero bounding box (spec: never zero while touching)
	AmtPtpMt2ContactBox(0, 0, 2, &w, &h);
	CHECK(w >= 1 && h >= 1, "ContactBox(0,0) must be >= 1");

	// Verify symmetry across all orientations 0..7 against reference
	for (UCHAR ori = 0; ori < 8; ori++) {
		USHORT rw = 0, rh = 0;
		AmtPtpMt2ContactBox(255, 100, ori, &w, &h);
		RefContactBox(255, 100, ori, &rw, &rh);
		CHECK_EQ_U32(w, rw, "ContactBox Width vs ref");
		CHECK_EQ_U32(h, rh, "ContactBox Height vs ref");
	}
}

// ============================================================================
// Test 3: Coordinates, sign extension, clamping, pressure, Force & extras
// ============================================================================

static VOID TestCoordinatesPressureAndExtras(void)
{
	TRANSPORT_STATE uS, uR, bS, bR;
	TransportStateInit(&uS); TransportStateInit(&uR);
	TransportStateInit(&bS); TransportStateInit(&bR);

	// 4 fingers covering negative/positive 13-bit coordinates, clamping, and TipSwitch=0
	TRACKPAD_FINGER_TYPE5 fingers[4] = {
		// f0: raw X=-3678 -> 0; raw Y=+2479 -> -2479 -> 0; active touch
		MakeFinger(-3678, 2479, 1, 4, 2, 120, 30, 50, 20, 4),
		// f1: raw X=+3934 -> 7612; raw Y=-2586 -> +2586 -> 5065; active touch
		MakeFinger(3934, -2586, 2, 4, 1, 255, 45, 60, 30, 0),
		// f2: out-of-range below min: raw X=-4000 -> clamped 0; raw Y=+3000 -> -3000 -> clamped 0
		MakeFinger(-4000, 3000, 3, 4, 3, 10, 12, 20, 10, 2),
		// f3: TipSwitch=0 (State=2 floating with IgnoreNearFingers=TRUE): Width/Height must stay 0
		MakeFinger(0, 0, 4, 2, 4, 5, 8, 40, 20, 4),
	};

	PTP_REPORT_MT2 rep;
	AMT_MT2_RELEASED_SLOTS rel;
	StepAndCompareBothTransports(0x1234, 1, fingers, 4, &uS, &uR, &bS, &bR, &rep, &rel, "CoordsPressure");

	CHECK_EQ_U32(rep.ReportID, REPORTID_MULTITOUCH, "ReportID");
	CHECK_EQ_U32(rep.ScanTime, (USHORT)(0x1234 * 10), "ScanTime");
	CHECK_EQ_U32(rep.IsButtonClicked, 1, "IsButtonClicked");
	CHECK_EQ_U32(rep.ContactCount, 4, "ContactCount");
	CHECK_EQ_U32(rep.MechanicalForce, 120 + 255 + 10 + 5, "MechanicalForce sum");

	CHECK_EQ_U32(rep.Contacts[0].X, 0, "f0 X");
	CHECK_EQ_U32(rep.Contacts[0].Y, 0, "f0 Y");
	CHECK_EQ_U32(rep.Contacts[0].TipSwitch, 1, "f0 TipSwitch");
	CHECK_EQ_U32(rep.Contacts[0].Width, 80, "f0 Width");
	CHECK_EQ_U32(rep.Contacts[0].Height, 200, "f0 Height");
	CHECK_EQ_U32(rep.Contacts[0].Pressure, 120, "f0 Pressure");
	CHECK_EQ_U32(rep.Contacts[0].Size, 30, "f0 Size");
	CHECK_EQ_U32(rep.Contacts[0].TouchMajor, 50, "f0 TouchMajor");
	CHECK_EQ_U32(rep.Contacts[0].TouchMinor, 20, "f0 TouchMinor");
	CHECK_EQ_U32(rep.Contacts[0].Orientation, 4, "f0 Orientation");
	CHECK_EQ_U32(rep.Contacts[0].Finger, 2, "f0 Finger");
	CHECK_EQ_U32(rep.Contacts[0].State, 4, "f0 State");

	CHECK_EQ_U32(rep.Contacts[1].X, 7612, "f1 X");
	CHECK_EQ_U32(rep.Contacts[1].Y, 5065, "f1 Y");
	CHECK_EQ_U32(rep.Contacts[1].Width, 240, "f1 Width");
	CHECK_EQ_U32(rep.Contacts[1].Height, 120, "f1 Height");
	CHECK_EQ_U32(rep.Contacts[1].Pressure, 255, "f1 Pressure");

	CHECK_EQ_U32(rep.Contacts[2].X, 0, "f2 clamped X");
	CHECK_EQ_U32(rep.Contacts[2].Y, 0, "f2 clamped Y");

	CHECK_EQ_U32(rep.Contacts[3].X, 3678, "f3 X");
	CHECK_EQ_U32(rep.Contacts[3].Y, 2479, "f3 Y");
	CHECK_EQ_U32(rep.Contacts[3].TipSwitch, 0, "f3 TipSwitch");
	CHECK_EQ_U32(rep.Contacts[3].Width, 0, "f3 Width on up report");
	CHECK_EQ_U32(rep.Contacts[3].Height, 0, "f3 Height on up report");
}

// ============================================================================
// Test 4: InvertMovement (normal, out-of-range clamping, and pointer lock)
// ============================================================================

static VOID TestInversion(void)
{
	TRANSPORT_STATE uS, uR, bS, bR;
	TransportStateInit(&uS); TransportStateInit(&uR);
	TransportStateInit(&bS); TransportStateInit(&bR);
	uS.Settings.InvertMovement = uR.Settings.InvertMovement = TRUE;
	bS.Settings.InvertMovement = bR.Settings.InvertMovement = TRUE;
	uS.Settings.StopPressure = uR.Settings.StopPressure = 20;
	bS.Settings.StopPressure = bR.Settings.StopPressure = 20;

	// Frame 1: normal + beyond-max coordinate clamping under inversion
	TRACKPAD_FINGER_TYPE5 f1[2] = {
		// raw X=0 -> x=3678 -> inverted 7612-3678 = 3934; raw Y=0 -> y=2479 -> inverted 5065-2479 = 2586
		MakeFinger(0, 0, 5, 4, 2, 50, 20, 30, 15, 4),
		// raw X=+4050 (>3934) -> x=7728 -> inverted 7612-7728 < 0 -> clamped to 0
		// raw Y=-2800 (negated +2800 > 2586) -> y=5279 -> inverted 5065-5279 < 0 -> clamped to 0
		MakeFinger(4050, -2800, 6, 4, 2, 50, 20, 30, 15, 4),
	};
	PTP_REPORT_MT2 rep;
	AMT_MT2_RELEASED_SLOTS rel;
	StepAndCompareBothTransports(10, 0, f1, 2, &uS, &uR, &bS, &bR, &rep, &rel, "Invert Frame1");
	CHECK_EQ_U32(rep.Contacts[0].X, 3934, "Inverted f0 X");
	CHECK_EQ_U32(rep.Contacts[0].Y, 2586, "Inverted f0 Y");
	CHECK_EQ_U32(rep.Contacts[1].X, 0, "Inverted clamped f1 X");
	CHECK_EQ_U32(rep.Contacts[1].Y, 0, "Inverted clamped f1 Y");

	// Frame 2: finger 5 drops below StopPressure while moving -> must lock at inverted (3934, 2586)
	TRACKPAD_FINGER_TYPE5 f2[1] = {
		MakeFinger(500, -500, 5, 4, 2, 15, 20, 30, 15, 4),
	};
	StepAndCompareBothTransports(20, 0, f2, 1, &uS, &uR, &bS, &bR, &rep, &rel, "Invert Frame2 Lock");
	CHECK_EQ_U32(rep.Contacts[0].X, 3934, "Inverted locked X");
	CHECK_EQ_U32(rep.Contacts[0].Y, 2586, "Inverted locked Y");
	CHECK_EQ_U32(uS.PrevAux1.Id, 5u | (1u << 31), "Inverted locked MSB set");
}

// ============================================================================
// Test 5: Missing slots & ID reuse (stale pointer-lock prevention)
// ============================================================================

static VOID TestMissingSlotsAndIdReuse(void)
{
	TRANSPORT_STATE uS, uR, bS, bR;
	TransportStateInit(&uS); TransportStateInit(&uR);
	TransportStateInit(&bS); TransportStateInit(&bR);
	uS.Settings.StopPressure = uR.Settings.StopPressure = 30;
	bS.Settings.StopPressure = bR.Settings.StopPressure = 30;

	PTP_REPORT_MT2 rep;
	AMT_MT2_RELEASED_SLOTS rel;

	// Frame 1: Establish two contacts: id=3 at (1000, 1000), id=7 at (5000, 3000)
	TRACKPAD_FINGER_TYPE5 f1[2] = {
		MakeFinger(-2678, 1479, 3, 4, 2, 80, 20, 30, 15, 4), // x=1000, y=1000
		MakeFinger(1322, -521,  7, 4, 2, 80, 20, 30, 15, 4), // x=5000, y=3000
	};
	StepAndCompareBothTransports(100, 0, f1, 2, &uS, &uR, &bS, &bR, &rep, &rel, "LockSetup");
	CHECK_EQ_U32(rep.Contacts[0].X, 1000, "id=3 initial X");
	CHECK_EQ_U32(rep.Contacts[0].Y, 1000, "id=3 initial Y");
	CHECK_EQ_U32(rep.Contacts[1].X, 5000, "id=7 initial X");
	CHECK_EQ_U32(rep.Contacts[1].Y, 3000, "id=7 initial Y");
	CHECK_EQ_U32(rel.Count, 0, "no released slots on setup");

	// Frame 2: Both drop pressure <= 30 while moving -> both lock at (1000,1000) and (5000,3000)
	TRACKPAD_FINGER_TYPE5 f2[2] = {
		MakeFinger(-2000, 1000, 3, 4, 2, 10, 20, 30, 15, 4),
		MakeFinger(2000, -1000, 7, 4, 2, 10, 20, 30, 15, 4),
	};
	StepAndCompareBothTransports(110, 0, f2, 2, &uS, &uR, &bS, &bR, &rep, &rel, "LockBoth");
	CHECK_EQ_U32(rep.Contacts[0].X, 1000, "id=3 locked X");
	CHECK_EQ_U32(rep.Contacts[0].Y, 1000, "id=3 locked Y");
	CHECK_EQ_U32(rep.Contacts[1].X, 5000, "id=7 locked X");
	CHECK_EQ_U32(rep.Contacts[1].Y, 3000, "id=7 locked Y");
	CHECK_EQ_U32(uS.PrevAux1.Id, 3u | (1u << 31), "PrevAux1 locked id=3");
	CHECK_EQ_U32(uS.PrevAux2.Id, 7u | (1u << 31), "PrevAux2 locked id=7");

	// Frame 3: Missing slot! id=3 disappears without TipSwitch==0 (e.g. BT packet drop); id=7 stays
	TRACKPAD_FINGER_TYPE5 f3[1] = {
		MakeFinger(2500, -1200, 7, 4, 2, 10, 20, 30, 15, 4),
	};
	StepAndCompareBothTransports(120, 0, f3, 1, &uS, &uR, &bS, &bR, &rep, &rel, "MissingSlot3");
	CHECK_EQ_U32(rel.Count, 1, "exactly 1 slot released");
	CHECK_EQ_U32(rel.ReleasedIds[0], 3u | (1u << 31), "released id=3 with MSB");
	CHECK_EQ_U32(uS.PrevAux1.Id, (UINT32)-1, "PrevAux1 cleared");
	CHECK_EQ_U32(uS.PrevAux1.TipSwitch, 0, "PrevAux1 TipSwitch cleared");
	CHECK_EQ_U32(uS.PrevAux2.Id, 7u | (1u << 31), "PrevAux2 still locked");
	CHECK_EQ_U32(rep.Contacts[0].X, 5000, "id=7 stays locked at 5000");
	CHECK_EQ_U32(rep.Contacts[0].Y, 3000, "id=7 stays locked at 3000");

	// Frame 4: ID reuse! New finger reuses id=3 at (2500, 2000) with high pressure -> must NOT report stale (1000,1000)
	TRACKPAD_FINGER_TYPE5 f4[2] = {
		MakeFinger(-1178, 479,  3, 4, 2, 90, 25, 30, 15, 4), // x=2500, y=2000
		MakeFinger(2500, -1200, 7, 4, 2, 10, 20, 30, 15, 4), // still locked
	};
	StepAndCompareBothTransports(130, 0, f4, 2, &uS, &uR, &bS, &bR, &rep, &rel, "IdReuseAfterMissingSlot");
	CHECK_EQ_U32(rep.Contacts[0].ContactID, 3, "reused id=3");
	CHECK_EQ_U32(rep.Contacts[0].X, 2500, "reused id=3 fresh X (not stale 1000)");
	CHECK_EQ_U32(rep.Contacts[0].Y, 2000, "reused id=3 fresh Y (not stale 1000)");
	CHECK_EQ_U32(uS.PrevAux1.Id, 3u, "PrevAux1 now tracks fresh unlocked id=3");
	CHECK_EQ_U32(rep.Contacts[1].X, 5000, "id=7 remains locked");

	// Frame 5: 0-contact frame releases BOTH remaining entries (id=3 and locked id=7)
	StepAndCompareBothTransports(140, 0, NULL, 0, &uS, &uR, &bS, &bR, &rep, &rel, "ZeroContactReleasesAll");
	CHECK_EQ_U32(rep.ContactCount, 0, "0 contacts");
	CHECK_EQ_U32(rel.Count, 2, "both slots released on 0-contact frame");
	CHECK_EQ_U32(rel.ReleasedIds[0], 3u, "released unlocked id=3");
	CHECK_EQ_U32(rel.ReleasedIds[1], 7u | (1u << 31), "released locked id=7");
	CHECK_EQ_U32(uS.PrevAux1.Id, (UINT32)-1, "PrevAux1 cleared");
	CHECK_EQ_U32(uS.PrevAux2.Id, (UINT32)-1, "PrevAux2 cleared");

	// Frame 6 -> 7 -> 8: Explicit lift (TipSwitch==0) release followed by ID reuse
	TRACKPAD_FINGER_TYPE5 f6[1] = { MakeFinger(-1678, 979, 9, 4, 2, 80, 20, 30, 15, 4) }; // x=2000, y=1500
	StepAndCompareBothTransports(150, 0, f6, 1, &uS, &uR, &bS, &bR, &rep, &rel, "ExplicitLift Setup");
	TRACKPAD_FINGER_TYPE5 f7[1] = { MakeFinger(-1000, 500, 9, 4, 2, 10, 20, 30, 15, 4) }; // lock id=9 at (2000,1500)
	StepAndCompareBothTransports(160, 0, f7, 1, &uS, &uR, &bS, &bR, &rep, &rel, "ExplicitLift Lock");
	CHECK_EQ_U32(rep.Contacts[0].X, 2000, "id=9 locked X");
	TRACKPAD_FINGER_TYPE5 f8[1] = { MakeFinger(-500, 200,  9, 2, 2, 10, 20, 30, 15, 4) }; // TipSwitch==0 -> releases lock
	StepAndCompareBothTransports(170, 0, f8, 1, &uS, &uR, &bS, &bR, &rep, &rel, "ExplicitLift Release");
	CHECK_EQ_U32(rep.Contacts[0].TipSwitch, 0, "id=9 TipSwitch=0");
	CHECK_EQ_U32(uS.PrevAux1.Id, (UINT32)-1, "id=9 released on TipSwitch=0");
	TRACKPAD_FINGER_TYPE5 f9[1] = { MakeFinger(322, -21,   9, 4, 2, 95, 25, 30, 15, 4) }; // x=4000, y=2500
	StepAndCompareBothTransports(180, 0, f9, 1, &uS, &uR, &bS, &bR, &rep, &rel, "ExplicitLift IdReuse");
	CHECK_EQ_U32(rep.Contacts[0].X, 4000, "reused id=9 fresh X");
	CHECK_EQ_U32(rep.Contacts[0].Y, 2500, "reused id=9 fresh Y");
}

// ============================================================================
// Test 6: More than five raw fingers (>5 clamping + absent-slot scan >5)
// ============================================================================

static VOID TestMoreThanFiveRawFingers(void)
{
	TRANSPORT_STATE uS, uR, bS, bR;
	TransportStateInit(&uS); TransportStateInit(&uR);
	TransportStateInit(&bS); TransportStateInit(&bR);
	uS.Settings.StopPressure = uR.Settings.StopPressure = 25;
	bS.Settings.StopPressure = bR.Settings.StopPressure = 25;

	PTP_REPORT_MT2 rep;
	AMT_MT2_RELEASED_SLOTS rel;

	// Lock slot id=10 at (3000, 2000)
	TRACKPAD_FINGER_TYPE5 setup[1] = { MakeFinger(-678, 479, 10, 4, 2, 80, 20, 30, 15, 4) };
	StepAndCompareBothTransports(200, 0, setup, 1, &uS, &uR, &bS, &bR, &rep, &rel, "Over5 Setup");
	TRACKPAD_FINGER_TYPE5 lock10[1] = { MakeFinger(-500, 300, 10, 4, 2, 10, 20, 30, 15, 4) };
	StepAndCompareBothTransports(210, 0, lock10, 1, &uS, &uR, &bS, &bR, &rep, &rel, "Over5 Lock10");
	CHECK_EQ_U32(uS.PrevAux1.Id, 10u | (1u << 31), "id=10 locked");

	// Now send 8 raw fingers where locked id=10 is at raw index 6 (>= PTP_MAX_CONTACT_POINTS).
	// Absent-slot scan covers all 8 raw fingers so id=10 must NOT be released;
	// ContactCount must clamp to 5, and MechanicalForce must sum only the first 5 pressures.
	TRACKPAD_FINGER_TYPE5 eight[8] = {
		MakeFinger(-3000, 2000, 1,  4, 2, 40, 20, 30, 15, 4),
		MakeFinger(-2000, 1500, 2,  4, 2, 50, 20, 30, 15, 4),
		MakeFinger(-1000, 1000, 3,  4, 2, 60, 20, 30, 15, 4),
		MakeFinger(0,     500,  4,  4, 2, 70, 20, 30, 15, 4),
		MakeFinger(1000,  0,    5,  4, 2, 80, 20, 30, 15, 4),
		MakeFinger(2000, -500,  6,  4, 2, 90, 20, 30, 15, 4), // index 5: clamped out
		MakeFinger(-400,  200,  10, 4, 2, 10, 20, 30, 15, 4), // index 6: present locked slot!
		MakeFinger(3000, -1000, 11, 4, 2, 95, 20, 30, 15, 4), // index 7: clamped out
	};
	StepAndCompareBothTransports(220, 0, eight, 8, &uS, &uR, &bS, &bR, &rep, &rel, "Over5 EightFingers");
	CHECK_EQ_U32(rep.ContactCount, PTP_MAX_CONTACT_POINTS, "8 raw fingers clamped to 5");
	CHECK_EQ_U32(rep.MechanicalForce, 40 + 50 + 60 + 70 + 80, "MechanicalForce sums only first 5 contacts");
	CHECK_EQ_U32(rel.Count, 0, "locked id=10 at raw index 6 must NOT be released as absent");
	CHECK_EQ_U32(uS.PrevAux1.Id, 10u | (1u << 31), "locked id=10 preserved across >5-finger frame");

	// Also verify 12 raw fingers without id=10 releases id=10 and clamps to 5
	TRACKPAD_FINGER_TYPE5 twelve[12];
	for (size_t i = 0; i < 12; i++) {
		UCHAR id = (UCHAR)((i < 9) ? (i + 1) : (i + 3)); // skips id=10
		twelve[i] = MakeFinger((INT)(-3000 + (INT)i * 500), (INT)(2000 - (INT)i * 300),
			id, 4, 2, (UCHAR)(30 + i * 5), 20, 25, 15, (UCHAR)(i & 7));
	}
	StepAndCompareBothTransports(230, 0, twelve, 12, &uS, &uR, &bS, &bR, &rep, &rel, "Over5 TwelveFingers");
	CHECK_EQ_U32(rep.ContactCount, PTP_MAX_CONTACT_POINTS, "12 raw fingers clamped to 5");
	CHECK_EQ_U32(rep.MechanicalForce, 30 + 35 + 40 + 45 + 50, "12 raw fingers MechanicalForce sums first 5");
	CHECK_EQ_U32(rel.Count, 1, "id=10 absent in 12-finger frame -> released");
	CHECK_EQ_U32(rel.ReleasedIds[0], 10u | (1u << 31), "released id=10");
}

// ============================================================================
// Test 7: Transport-specific wrappers (BT mouse stripping, USB surface off,
//         ButtonDisabled) + exhaustive 16-combination settings matrix
// ============================================================================

static VOID TestTransportSpecificsAndSettingsMatrix(void)
{
	// 7a. Bluetooth mouse-report stripping (0x02 prefix before 0x31 MT2 report)
	{
		TRANSPORT_STATE bS, bR;
		TransportStateInit(&bS); TransportStateInit(&bR);

		TRACKPAD_FINGER_TYPE5 f[1] = { MakeFinger(0, 0, 1, 4, 2, 100, 20, 30, 15, 4) };
		UCHAR combinedPkt[sizeof(MOUSE_REPORT) + sizeof(TRACKPAD_REPORT_TYPE5) + sizeof(TRACKPAD_FINGER_TYPE5)];
		size_t len = BuildUsbPacket(combinedPkt, sizeof(combinedPkt), 0x55, 1, f, 1);

		PTP_REPORT_MT2 repS, repR;
		AMT_MT2_RELEASED_SLOTS relS, relR;
		CHECK(RunBtTransport(combinedPkt, len, &bS, &repS, &relS, FALSE), "BT strips 0x02 mouse prefix");
		CHECK(RunBtTransport(combinedPkt, len, &bR, &repR, &relR, TRUE),  "BT ref strips 0x02 mouse prefix");
		CHECK(memcmp(&repS, &repR, sizeof(PTP_REPORT_MT2)) == 0, "BT mouse-stripped shared vs ref");
		CHECK_EQ_U32(repS.ContactCount, 1, "BT mouse-stripped ContactCount");
		CHECK_EQ_U32(repS.Contacts[0].X, 3678, "BT mouse-stripped X");
	}

	// 7b. USB IsSurfaceReportOn = FALSE leaves ContactCount=0 while preserving button/ScanTime
	{
		TRANSPORT_STATE uS;
		TransportStateInit(&uS);
		uS.IsSurfaceReportOn = FALSE;

		TRACKPAD_FINGER_TYPE5 f[1] = { MakeFinger(0, 0, 1, 4, 2, 100, 20, 30, 15, 4) };
		UCHAR usbPkt[sizeof(MOUSE_REPORT) + sizeof(TRACKPAD_REPORT_TYPE5) + sizeof(TRACKPAD_FINGER_TYPE5)];
		size_t len = BuildUsbPacket(usbPkt, sizeof(usbPkt), 0x77, 1, f, 1);

		PTP_REPORT_MT2 rep;
		AMT_MT2_RELEASED_SLOTS rel;
		RunUsbTransport(usbPkt, len, &uS, &rep, &rel, FALSE);
		CHECK_EQ_U32(rep.ContactCount, 0, "USB surface-off ContactCount");
		CHECK_EQ_U32(rep.IsButtonClicked, 1, "USB surface-off IsButtonClicked");
		CHECK_EQ_U32(rep.ScanTime, (USHORT)(0x77 * 10), "USB surface-off ScanTime");
	}

	// 7c. All 16 combinations of {InvertMovement, IgnoreNearFingers, PalmRejection, IgnoreButtonFinger}
	// across a 5-frame sequence exercising palm, near-finger, StopPressure, StopSize, button click,
	// missing slot, ID reuse, and >5 fingers on BOTH USB and Bluetooth transports.
	for (unsigned mask = 0; mask < 16; mask++) {
		TRANSPORT_STATE uS, uR, bS, bR;
		TransportStateInit(&uS); TransportStateInit(&uR);
		TransportStateInit(&bS); TransportStateInit(&bR);

		AMT_MT2_DECODER_SETTINGS cfg;
		cfg.StopPressure = 30;
		cfg.StopSize = 15;
		cfg.InvertMovement     = (mask & 1u) ? TRUE : FALSE;
		cfg.IgnoreNearFingers  = (mask & 2u) ? TRUE : FALSE;
		cfg.PalmRejection      = (mask & 4u) ? TRUE : FALSE;
		cfg.IgnoreButtonFinger = (mask & 8u) ? TRUE : FALSE;

		uS.Settings = uR.Settings = bS.Settings = bR.Settings = cfg;

		TRACKPAD_FINGER_TYPE5 seq1[3] = {
			MakeFinger(-1500, 1200, 1, 4, 2, 80, 25, 40, 20, 1),
			MakeFinger(1500, -1200, 2, 6, 6, 80, 25, 60, 30, 5), // State=6 (near), Finger=6 (palm)
			MakeFinger(0, 0,        3, 3, 1, 20, 10, 20, 10, 3), // low pressure & size
		};
		TRACKPAD_FINGER_TYPE5 seq2[2] = {
			MakeFinger(-1200, 900,  1, 4, 2, 25, 25, 40, 20, 2), // locks id=1
			MakeFinger(1800, -1000, 2, 5, 6, 90, 10, 60, 30, 6), // locks id=2 (size <= 15)
		};
		TRACKPAD_FINGER_TYPE5 seq3[6] = {
			MakeFinger(-1000, 800,  1, 4, 2, 25, 25, 40, 20, 2),
			MakeFinger(2000, -800,  4, 4, 2, 90, 30, 35, 18, 0),
			MakeFinger(-500, -500,  5, 2, 3, 50, 20, 25, 12, 7),
			MakeFinger(500,  500,   6, 4, 6, 60, 22, 50, 25, 4),
			MakeFinger(2500, 1000,  7, 4, 2, 70, 24, 30, 15, 3),
			MakeFinger(-2500,-1000, 8, 4, 2, 80, 26, 30, 15, 1), // id=2 missing -> released!
		};
		TRACKPAD_FINGER_TYPE5 seq4[2] = {
			MakeFinger(-800, 600,   1, 1, 2, 10, 10, 15, 10, 4), // TipSwitch=0
			MakeFinger(100, -100,   2, 4, 2, 95, 30, 35, 20, 4), // id=2 reused!
		};

		char label[64];
		snprintf(label, sizeof(label), "Matrix mask=%u frame1", mask);
		StepAndCompareBothTransports(300, 1, seq1, 3, &uS, &uR, &bS, &bR, NULL, NULL, label);
		snprintf(label, sizeof(label), "Matrix mask=%u frame2", mask);
		StepAndCompareBothTransports(310, 1, seq2, 2, &uS, &uR, &bS, &bR, NULL, NULL, label);
		snprintf(label, sizeof(label), "Matrix mask=%u frame3", mask);
		StepAndCompareBothTransports(320, 1, seq3, 6, &uS, &uR, &bS, &bR, NULL, NULL, label);
		snprintf(label, sizeof(label), "Matrix mask=%u frame4", mask);
		StepAndCompareBothTransports(330, 0, seq4, 2, &uS, &uR, &bS, &bR, NULL, NULL, label);
		snprintf(label, sizeof(label), "Matrix mask=%u frame5(empty)", mask);
		StepAndCompareBothTransports(340, 0, NULL, 0, &uS, &uR, &bS, &bR, NULL, NULL, label);
	}
}

// ============================================================================
// Test 8: Upper X/Y coordinate clamping (non-inverted, inverted, invalid bounds)
// ============================================================================

static VOID TestUpperCoordinateClamping(void)
{
	const USHORT maxX = (USHORT)(MT2_BOUNDS.XMax - MT2_BOUNDS.XMin); // 7612
	const USHORT maxY = (USHORT)(MT2_BOUNDS.YMax - MT2_BOUNDS.YMin); // 5065

	// 8a. Non-inverted upper and lower out-of-range coordinates (BUG-2)
	{
		TRANSPORT_STATE uS, bS;
		TransportStateInit(&uS);
		TransportStateInit(&bS);
		uS.Settings.InvertMovement = bS.Settings.InvertMovement = FALSE;

		TRACKPAD_FINGER_TYPE5 fingers[3] = {
			// Max positive 13-bit X (+4095 -> 7773 before clamp) and min negative 13-bit Y (-4096 -> negated +4096 -> 6575 before clamp)
			MakeFinger(4095, -4096, 1, 4, 2, 80, 20, 30, 15, 4),
			// Moderately above max (+4050 -> 7728, -2800 -> +2800 -> 5279)
			MakeFinger(4050, -2800, 2, 4, 2, 80, 20, 30, 15, 4),
			// Below min (-4096, +4095) -> clamped to (0, 0)
			MakeFinger(-4096, 4095, 3, 4, 2, 80, 20, 30, 15, 4),
		};

		UCHAR usbPkt[sizeof(MOUSE_REPORT) + sizeof(TRACKPAD_REPORT_TYPE5) + 3 * sizeof(TRACKPAD_FINGER_TYPE5)];
		UCHAR btPkt[sizeof(TRACKPAD_REPORT_TYPE5) + 3 * sizeof(TRACKPAD_FINGER_TYPE5)];
		size_t usbLen = BuildUsbPacket(usbPkt, sizeof(usbPkt), 0x100, 0, fingers, 3);
		size_t btLen  = BuildBtPacket(btPkt, sizeof(btPkt), 0x100, 0, fingers, 3);

		PTP_REPORT_MT2 usbRep, btRep;
		RunUsbTransport(usbPkt, usbLen, &uS, &usbRep, NULL, FALSE);
		CHECK(RunBtTransport(btPkt, btLen, &bS, &btRep, NULL, FALSE), "UpperClamp BT parse");
		CHECK(memcmp(&usbRep, &btRep, sizeof(PTP_REPORT_MT2)) == 0, "UpperClamp USB vs BT parity");

		CHECK_EQ_U32(usbRep.Contacts[0].X, maxX, "Non-inverted +4095 X clamped to 7612");
		CHECK_EQ_U32(usbRep.Contacts[0].Y, maxY, "Non-inverted -4096 Y clamped to 5065");
		CHECK_EQ_U32(usbRep.Contacts[1].X, maxX, "Non-inverted +4050 X clamped to 7612");
		CHECK_EQ_U32(usbRep.Contacts[1].Y, maxY, "Non-inverted -2800 Y clamped to 5065");
		CHECK_EQ_U32(usbRep.Contacts[2].X, 0,    "Non-inverted -4096 X clamped to 0");
		CHECK_EQ_U32(usbRep.Contacts[2].Y, 0,    "Non-inverted +4095 Y clamped to 0");
	}

	// 8b. Inverted extreme coordinates stay within [0, maxX] and [0, maxY]
	{
		TRANSPORT_STATE uS;
		TransportStateInit(&uS);
		uS.Settings.InvertMovement = TRUE;

		TRACKPAD_FINGER_TYPE5 fingers[2] = {
			MakeFinger(4095, -4096, 1, 4, 2, 80, 20, 30, 15, 4), // pre-invert (7612, 5065) -> (0, 0)
			MakeFinger(-4096, 4095, 2, 4, 2, 80, 20, 30, 15, 4), // pre-invert (0, 0) -> (7612, 5065)
		};
		UCHAR usbPkt[sizeof(MOUSE_REPORT) + sizeof(TRACKPAD_REPORT_TYPE5) + 2 * sizeof(TRACKPAD_FINGER_TYPE5)];
		size_t usbLen = BuildUsbPacket(usbPkt, sizeof(usbPkt), 0x101, 0, fingers, 2);
		PTP_REPORT_MT2 rep;
		RunUsbTransport(usbPkt, usbLen, &uS, &rep, NULL, FALSE);

		CHECK_EQ_U32(rep.Contacts[0].X, 0,    "Inverted +4095 X -> 0");
		CHECK_EQ_U32(rep.Contacts[0].Y, 0,    "Inverted -4096 Y -> 0");
		CHECK_EQ_U32(rep.Contacts[1].X, maxX, "Inverted -4096 X -> 7612");
		CHECK_EQ_U32(rep.Contacts[1].Y, maxY, "Inverted +4095 Y -> 5065");
	}

	// 8c. Reversed/degenerate bounds (XMax < XMin, YMax < YMin) never produce negative/wrapped values
	{
		AMT_MT2_AXIS_BOUNDS badBounds = { 100, -100, 50, -50 };
		AMT_MT2_DECODER_SETTINGS cfg;
		memset(&cfg, 0, sizeof(cfg));
		cfg.StopPressure = 0xffffffffu;
		cfg.StopSize = 0xffffffffu;
		cfg.IgnoreNearFingers = TRUE;

		TRACKPAD_FINGER_TYPE5 f[1] = { MakeFinger(500, -500, 1, 4, 2, 80, 20, 30, 15, 4) };
		PTP_REPORT_AUX aux1 = { 0, 0, (UINT32)-1, 0 };
		PTP_REPORT_AUX aux2 = { 0, 0, (UINT32)-1, 0 };
		PTP_REPORT_MT2 rep;

		memset(&rep, 0, sizeof(rep));
		AmtPtpMt2DecodeContacts(f, 1, &badBounds, &cfg, &aux1, &aux2, 0, NULL, &rep, NULL);
		CHECK_EQ_U32(rep.Contacts[0].X, 0, "Reversed bounds normal X clamped to 0");
		CHECK_EQ_U32(rep.Contacts[0].Y, 0, "Reversed bounds normal Y clamped to 0");

		cfg.InvertMovement = TRUE;
		memset(&rep, 0, sizeof(rep));
		AmtPtpMt2DecodeContacts(f, 1, &badBounds, &cfg, &aux1, &aux2, 0, NULL, &rep, NULL);
		CHECK_EQ_U32(rep.Contacts[0].X, 0, "Reversed bounds inverted X clamped to 0");
		CHECK_EQ_U32(rep.Contacts[0].Y, 0, "Reversed bounds inverted Y clamped to 0");
	}
}

// ============================================================================
// Test 9: Protect active pointer-locked slots from 3rd-finger eviction (BUG-3a)
// ============================================================================

static VOID TestPointerLockProtectionOnThirdFinger(void)
{
	// 9a. PrevAux1 unlocked, PrevAux2 locked -> 3rd unlocked finger must NOT evict PrevAux2
	{
		TRANSPORT_STATE s;
		TransportStateInit(&s);
		s.Settings.StopPressure = 30;

		PTP_REPORT_MT2 rep;
		UCHAR pkt[sizeof(TRACKPAD_REPORT_TYPE5) + 4 * sizeof(TRACKPAD_FINGER_TYPE5)];

		// Frame 1: id=1 at (1000, 1000) -> PrevAux1; id=2 at (5000, 3000) -> PrevAux2
		TRACKPAD_FINGER_TYPE5 f1[2] = {
			MakeFinger(-2678, 1479, 1, 4, 2, 80, 20, 30, 15, 4), // (1000, 1000)
			MakeFinger(1322,  -521, 2, 4, 2, 80, 20, 30, 15, 4), // (5000, 3000)
		};
		size_t len = BuildBtPacket(pkt, sizeof(pkt), 10, 0, f1, 2);
		CHECK(RunBtTransport(pkt, len, &s, &rep, NULL, FALSE), "3rdFinger 9a frame1");
		CHECK_EQ_U32(s.PrevAux1.Id, 1u, "9a PrevAux1 tracks id=1");
		CHECK_EQ_U32(s.PrevAux2.Id, 2u, "9a PrevAux2 tracks id=2");

		// Frame 2: id=1 stays unlocked; id=2 drops pressure <= 30 while moving -> locks in PrevAux2 at (5000, 3000)
		TRACKPAD_FINGER_TYPE5 f2[2] = {
			MakeFinger(-2578, 1379, 1, 4, 2, 80, 20, 30, 15, 4), // (1100, 1100) unlocked
			MakeFinger(1622,  -621, 2, 4, 2, 10, 20, 30, 15, 4), // (5300, 3100) -> locked at (5000, 3000)
		};
		len = BuildBtPacket(pkt, sizeof(pkt), 20, 0, f2, 2);
		CHECK(RunBtTransport(pkt, len, &s, &rep, NULL, FALSE), "3rdFinger 9a frame2");
		CHECK_EQ_U32(rep.Contacts[1].X, 5000, "9a id=2 locked X");
		CHECK_EQ_U32(rep.Contacts[1].Y, 3000, "9a id=2 locked Y");
		CHECK_EQ_U32(s.PrevAux2.Id, 2u | (1u << 31), "9a PrevAux2 locked id=2");

		// Frame 3: 3rd unlocked finger id=3 arrives while id=2 is still locked (moving to X=5600)
		TRACKPAD_FINGER_TYPE5 f3[3] = {
			MakeFinger(-2478, 1279, 1, 4, 2, 80, 20, 30, 15, 4), // (1200, 1200) unlocked
			MakeFinger(1922,  -721, 2, 4, 2, 10, 20, 30, 15, 4), // (5600, 3200) must stay locked at (5000, 3000)
			MakeFinger(-178,  479,  3, 4, 2, 80, 20, 30, 15, 4), // (3500, 2000) 3rd finger
		};
		len = BuildBtPacket(pkt, sizeof(pkt), 30, 0, f3, 3);
		CHECK(RunBtTransport(pkt, len, &s, &rep, NULL, FALSE), "3rdFinger 9a frame3");
		CHECK_EQ_U32(rep.Contacts[1].X, 5000, "9a frame3 id=2 stays locked at 5000");
		CHECK_EQ_U32(rep.Contacts[1].Y, 3000, "9a frame3 id=2 stays locked at 3000");
		CHECK_EQ_U32(rep.Contacts[2].X, 3500, "9a frame3 id=3 reports fresh X");
		CHECK_EQ_U32(s.PrevAux2.Id, 2u | (1u << 31), "9a PrevAux2 still holds locked id=2");
		CHECK_EQ_U32(s.PrevAux1.Id, 3u, "9a unlocked PrevAux1 reused for id=3");

		// Frame 4: Follow-up frame confirms id=2 did NOT lose its lock and jump to X=5600
		TRACKPAD_FINGER_TYPE5 f4[3] = {
			MakeFinger(-2478, 1279, 1, 4, 2, 80, 20, 30, 15, 4),
			MakeFinger(1922,  -721, 2, 4, 2, 10, 20, 30, 15, 4), // would jump to 5600 if evicted!
			MakeFinger(-78,   379,  3, 4, 2, 80, 20, 30, 15, 4),
		};
		len = BuildBtPacket(pkt, sizeof(pkt), 40, 0, f4, 3);
		CHECK(RunBtTransport(pkt, len, &s, &rep, NULL, FALSE), "3rdFinger 9a frame4");
		CHECK_EQ_U32(rep.Contacts[1].X, 5000, "9a frame4 id=2 still locked at 5000 (no jump to 5600)");
		CHECK_EQ_U32(rep.Contacts[1].Y, 3000, "9a frame4 id=2 still locked at 3000");

		// Frame 5: Lifting id=2 (TipSwitch=0) releases PrevAux2 cleanly
		TRACKPAD_FINGER_TYPE5 f5[2] = {
			MakeFinger(1922, -721, 2, 2, 2, 10, 20, 30, 15, 4), // TipSwitch=0
			MakeFinger(-78,  379,  3, 4, 2, 80, 20, 30, 15, 4),
		};
		len = BuildBtPacket(pkt, sizeof(pkt), 50, 0, f5, 2);
		CHECK(RunBtTransport(pkt, len, &s, &rep, NULL, FALSE), "3rdFinger 9a frame5");
		CHECK_EQ_U32(s.PrevAux2.Id, (UINT32)-1, "9a id=2 released on lift-off");
	}

	// 9b. Both PrevAux1 and PrevAux2 actively locked -> 3rd unlocked finger skips aux storage
	{
		TRANSPORT_STATE s;
		TransportStateInit(&s);
		s.Settings.StopPressure = 30;

		PTP_REPORT_MT2 rep;
		UCHAR pkt[sizeof(TRACKPAD_REPORT_TYPE5) + 4 * sizeof(TRACKPAD_FINGER_TYPE5)];

		// Frame 1: establish id=1 at (1000, 1000) and id=2 at (5000, 3000)
		TRACKPAD_FINGER_TYPE5 f1[2] = {
			MakeFinger(-2678, 1479, 1, 4, 2, 80, 20, 30, 15, 4),
			MakeFinger(1322,  -521, 2, 4, 2, 80, 20, 30, 15, 4),
		};
		size_t len = BuildBtPacket(pkt, sizeof(pkt), 100, 0, f1, 2);
		CHECK(RunBtTransport(pkt, len, &s, &rep, NULL, FALSE), "3rdFinger 9b frame1");

		// Frame 2: lock both id=1 and id=2
		TRACKPAD_FINGER_TYPE5 f2[2] = {
			MakeFinger(-2000, 1000, 1, 4, 2, 10, 20, 30, 15, 4),
			MakeFinger(1922,  -721, 2, 4, 2, 10, 20, 30, 15, 4),
		};
		len = BuildBtPacket(pkt, sizeof(pkt), 110, 0, f2, 2);
		CHECK(RunBtTransport(pkt, len, &s, &rep, NULL, FALSE), "3rdFinger 9b frame2");
		CHECK_EQ_U32(s.PrevAux1.Id, 1u | (1u << 31), "9b PrevAux1 locked id=1");
		CHECK_EQ_U32(s.PrevAux2.Id, 2u | (1u << 31), "9b PrevAux2 locked id=2");

		// Frame 3: 3rd unlocked finger id=3 arrives while both aux slots are locked
		TRACKPAD_FINGER_TYPE5 f3[3] = {
			MakeFinger(-1500, 800,  1, 4, 2, 10, 20, 30, 15, 4),
			MakeFinger(1922,  -721, 2, 4, 2, 10, 20, 30, 15, 4),
			MakeFinger(-178,  279,  3, 4, 2, 90, 25, 30, 15, 4), // (3500, 2200)
		};
		len = BuildBtPacket(pkt, sizeof(pkt), 120, 0, f3, 3);
		CHECK(RunBtTransport(pkt, len, &s, &rep, NULL, FALSE), "3rdFinger 9b frame3");
		CHECK_EQ_U32(rep.Contacts[0].X, 1000, "9b id=1 stays locked at 1000");
		CHECK_EQ_U32(rep.Contacts[0].Y, 1000, "9b id=1 stays locked at 1000");
		CHECK_EQ_U32(rep.Contacts[1].X, 5000, "9b id=2 stays locked at 5000");
		CHECK_EQ_U32(rep.Contacts[1].Y, 3000, "9b id=2 stays locked at 3000");
		CHECK_EQ_U32(rep.Contacts[2].X, 3500, "9b id=3 reports own X");
		CHECK_EQ_U32(rep.Contacts[2].Y, 2200, "9b id=3 reports own Y");
		CHECK_EQ_U32(s.PrevAux1.Id, 1u | (1u << 31), "9b PrevAux1 not evicted");
		CHECK_EQ_U32(s.PrevAux2.Id, 2u | (1u << 31), "9b PrevAux2 not evicted");
	}
}

// ============================================================================
// Test 10: Unidirectional Confidence latching per ContactID (PTP spec 0x47)
// ============================================================================

static VOID TestConfidenceUnidirectionalLatch(void)
{
	UCHAR usbPkt[sizeof(MOUSE_REPORT) + sizeof(TRACKPAD_REPORT_TYPE5) + 8 * sizeof(TRACKPAD_FINGER_TYPE5)];
	UCHAR btPkt[sizeof(TRACKPAD_REPORT_TYPE5) + 8 * sizeof(TRACKPAD_FINGER_TYPE5)];
	PTP_REPORT_MT2 usbRep, btRep;
	size_t usbLen, btLen;

	// 10a. Classification jitter (6 -> 2 -> 6 -> lift -> reuse) on both USB and BT
	{
		TRANSPORT_STATE uS, bS;
		TransportStateInit(&uS);
		TransportStateInit(&bS);
		uS.Settings.PalmRejection = bS.Settings.PalmRejection = TRUE;

		// Frame 1: id=3 classified as palm (Finger=6, State=4 -> TipSwitch=1)
		TRACKPAD_FINGER_TYPE5 f1[1] = { MakeFinger(0, 0, 3, 4, 6, 80, 30, 50, 30, 4) };
		usbLen = BuildUsbPacket(usbPkt, sizeof(usbPkt), 10, 0, f1, 1);
		btLen  = BuildBtPacket(btPkt, sizeof(btPkt), 10, 0, f1, 1);
		RunUsbTransport(usbPkt, usbLen, &uS, &usbRep, NULL, FALSE);
		CHECK(RunBtTransport(btPkt, btLen, &bS, &btRep, NULL, FALSE), "10a BT frame1");
		CHECK(memcmp(&usbRep, &btRep, sizeof(PTP_REPORT_MT2)) == 0, "10a frame1 USB vs BT parity");
		CHECK_EQ_U32(usbRep.Contacts[0].TipSwitch, 1, "10a frame1 TipSwitch=1");
		CHECK_EQ_U32(usbRep.Contacts[0].Confidence, 0, "10a frame1 palm Confidence=0");
		CHECK_EQ_U32(uS.ConfidenceRejectedMask, (USHORT)(1u << 3), "10a frame1 latch bit set");
		CHECK_EQ_U32(bS.ConfidenceRejectedMask, (USHORT)(1u << 3), "10a frame1 BT latch bit set");

		// Frame 2: id=3 jitters to Finger=2 (index) while still touching -> Confidence MUST stay 0
		TRACKPAD_FINGER_TYPE5 f2[1] = { MakeFinger(50, -50, 3, 4, 2, 75, 25, 45, 25, 4) };
		usbLen = BuildUsbPacket(usbPkt, sizeof(usbPkt), 20, 0, f2, 1);
		btLen  = BuildBtPacket(btPkt, sizeof(btPkt), 20, 0, f2, 1);
		RunUsbTransport(usbPkt, usbLen, &uS, &usbRep, NULL, FALSE);
		CHECK(RunBtTransport(btPkt, btLen, &bS, &btRep, NULL, FALSE), "10a BT frame2");
		CHECK(memcmp(&usbRep, &btRep, sizeof(PTP_REPORT_MT2)) == 0, "10a frame2 USB vs BT parity");
		CHECK_EQ_U32(usbRep.Contacts[0].TipSwitch, 1, "10a frame2 TipSwitch=1");
		CHECK_EQ_U32(usbRep.Contacts[0].Confidence, 0, "10a frame2 jitter stays Confidence=0");
		CHECK_EQ_U32(uS.ConfidenceRejectedMask, (USHORT)(1u << 3), "10a frame2 latch retained");

		// Frame 3: id=3 returns to Finger=6 -> Confidence still 0
		TRACKPAD_FINGER_TYPE5 f3[1] = { MakeFinger(60, -60, 3, 4, 6, 70, 28, 48, 28, 4) };
		usbLen = BuildUsbPacket(usbPkt, sizeof(usbPkt), 30, 0, f3, 1);
		btLen  = BuildBtPacket(btPkt, sizeof(btPkt), 30, 0, f3, 1);
		RunUsbTransport(usbPkt, usbLen, &uS, &usbRep, NULL, FALSE);
		CHECK(RunBtTransport(btPkt, btLen, &bS, &btRep, NULL, FALSE), "10a BT frame3");
		CHECK_EQ_U32(usbRep.Contacts[0].Confidence, 0, "10a frame3 Confidence=0");
		CHECK_EQ_U32(uS.ConfidenceRejectedMask, (USHORT)(1u << 3), "10a frame3 latch retained");

		// Frame 4: id=3 lifts (State=1 -> TipSwitch=0, Finger=2) -> lift frame MUST keep Confidence=0, then clear latch
		TRACKPAD_FINGER_TYPE5 f4[1] = { MakeFinger(60, -60, 3, 1, 2, 5, 10, 15, 10, 4) };
		usbLen = BuildUsbPacket(usbPkt, sizeof(usbPkt), 40, 0, f4, 1);
		btLen  = BuildBtPacket(btPkt, sizeof(btPkt), 40, 0, f4, 1);
		RunUsbTransport(usbPkt, usbLen, &uS, &usbRep, NULL, FALSE);
		CHECK(RunBtTransport(btPkt, btLen, &bS, &btRep, NULL, FALSE), "10a BT frame4");
		CHECK(memcmp(&usbRep, &btRep, sizeof(PTP_REPORT_MT2)) == 0, "10a frame4 USB vs BT parity");
		CHECK_EQ_U32(usbRep.Contacts[0].TipSwitch, 0, "10a frame4 lift TipSwitch=0");
		CHECK_EQ_U32(usbRep.Contacts[0].Confidence, 0, "10a frame4 lift preserves Confidence=0");
		CHECK_EQ_U32(uS.ConfidenceRejectedMask, 0, "10a frame4 lift clears USB latch");
		CHECK_EQ_U32(bS.ConfidenceRejectedMask, 0, "10a frame4 lift clears BT latch");

		// Frame 5: new normal finger reuses id=3 -> Confidence MUST be 1
		TRACKPAD_FINGER_TYPE5 f5[1] = { MakeFinger(-500, 500, 3, 4, 2, 80, 20, 30, 15, 4) };
		usbLen = BuildUsbPacket(usbPkt, sizeof(usbPkt), 50, 0, f5, 1);
		btLen  = BuildBtPacket(btPkt, sizeof(btPkt), 50, 0, f5, 1);
		RunUsbTransport(usbPkt, usbLen, &uS, &usbRep, NULL, FALSE);
		CHECK(RunBtTransport(btPkt, btLen, &bS, &btRep, NULL, FALSE), "10a BT frame5");
		CHECK(memcmp(&usbRep, &btRep, sizeof(PTP_REPORT_MT2)) == 0, "10a frame5 USB vs BT parity");
		CHECK_EQ_U32(usbRep.Contacts[0].TipSwitch, 1, "10a frame5 reuse TipSwitch=1");
		CHECK_EQ_U32(usbRep.Contacts[0].Confidence, 1, "10a frame5 reuse restores Confidence=1");
		CHECK_EQ_U32(uS.ConfidenceRejectedMask, 0, "10a frame5 mask stays 0");
	}

	// 10b. Bluetooth packet drop (contact disappears without TipSwitch=0) clears latch
	{
		TRANSPORT_STATE bS;
		TransportStateInit(&bS);
		bS.Settings.PalmRejection = TRUE;

		TRACKPAD_FINGER_TYPE5 f1[1] = { MakeFinger(0, 0, 15, 4, 6, 80, 30, 50, 30, 4) };
		btLen = BuildBtPacket(btPkt, sizeof(btPkt), 100, 0, f1, 1);
		CHECK(RunBtTransport(btPkt, btLen, &bS, &btRep, NULL, FALSE), "10b frame1");
		CHECK_EQ_U32(btRep.Contacts[0].Confidence, 0, "10b id=15 palm Confidence=0");
		CHECK_EQ_U32(bS.ConfidenceRejectedMask, (USHORT)(1u << 15), "10b id=15 high bit latched");

		// Frame 2: empty frame (id=15 vanished due to packet drop)
		btLen = BuildBtPacket(btPkt, sizeof(btPkt), 110, 0, NULL, 0);
		CHECK(RunBtTransport(btPkt, btLen, &bS, &btRep, NULL, FALSE), "10b frame2 empty");
		CHECK_EQ_U32(bS.ConfidenceRejectedMask, 0, "10b absent contact clears latch");

		// Frame 3: id=15 reappears as normal finger -> Confidence=1
		TRACKPAD_FINGER_TYPE5 f3[1] = { MakeFinger(100, -100, 15, 4, 2, 80, 20, 30, 15, 4) };
		btLen = BuildBtPacket(btPkt, sizeof(btPkt), 120, 0, f3, 1);
		CHECK(RunBtTransport(btPkt, btLen, &bS, &btRep, NULL, FALSE), "10b frame3");
		CHECK_EQ_U32(btRep.Contacts[0].Confidence, 1, "10b reused id=15 Confidence=1");
	}

	// 10c. Multi-finger concurrency: 1 palm + 1 normal finger are independent
	{
		TRANSPORT_STATE uS;
		TransportStateInit(&uS);
		uS.Settings.PalmRejection = TRUE;

		// Frame 1: id=1 is palm, id=2 is normal finger
		TRACKPAD_FINGER_TYPE5 f1[2] = {
			MakeFinger(-2000, 0, 1, 4, 6, 80, 30, 50, 30, 4),
			MakeFinger(1000,  0, 2, 4, 2, 80, 20, 30, 15, 4),
		};
		usbLen = BuildUsbPacket(usbPkt, sizeof(usbPkt), 200, 0, f1, 2);
		RunUsbTransport(usbPkt, usbLen, &uS, &usbRep, NULL, FALSE);
		CHECK_EQ_U32(usbRep.Contacts[0].Confidence, 0, "10c frame1 palm id=1 Confidence=0");
		CHECK_EQ_U32(usbRep.Contacts[1].Confidence, 1, "10c frame1 normal id=2 Confidence=1");
		CHECK_EQ_U32(uS.ConfidenceRejectedMask, (USHORT)(1u << 1), "10c only id=1 latched");

		// Frame 2: id=1 jitters to Finger=2, id=2 lifts (TipSwitch=0)
		TRACKPAD_FINGER_TYPE5 f2[2] = {
			MakeFinger(-1950, 0, 1, 4, 2, 75, 28, 48, 28, 4),
			MakeFinger(1050,  0, 2, 1, 2, 10, 10, 15, 10, 4),
		};
		usbLen = BuildUsbPacket(usbPkt, sizeof(usbPkt), 210, 0, f2, 2);
		RunUsbTransport(usbPkt, usbLen, &uS, &usbRep, NULL, FALSE);
		CHECK_EQ_U32(usbRep.Contacts[0].Confidence, 0, "10c frame2 id=1 stays Confidence=0");
		CHECK_EQ_U32(usbRep.Contacts[1].Confidence, 1, "10c frame2 id=2 lift stays Confidence=1");
		CHECK_EQ_U32(uS.ConfidenceRejectedMask, (USHORT)(1u << 1), "10c id=1 still latched");
	}

	// 10d. >5 raw fingers: latched contact at raw index >= 5 keeps its latch bit
	{
		TRANSPORT_STATE uS;
		TransportStateInit(&uS);
		uS.Settings.PalmRejection = TRUE;

		// Frame 1: id=9 is palm at index 0
		TRACKPAD_FINGER_TYPE5 f1[1] = { MakeFinger(0, 0, 9, 4, 6, 80, 30, 50, 30, 4) };
		usbLen = BuildUsbPacket(usbPkt, sizeof(usbPkt), 300, 0, f1, 1);
		RunUsbTransport(usbPkt, usbLen, &uS, &usbRep, NULL, FALSE);
		CHECK_EQ_U32(uS.ConfidenceRejectedMask, (USHORT)(1u << 9), "10d frame1 id=9 latched");

		// Frame 2: 6 raw fingers with id=9 at index 5 (>= PTP_MAX_CONTACT_POINTS)
		TRACKPAD_FINGER_TYPE5 f2[6] = {
			MakeFinger(-2000, 0, 1, 4, 2, 80, 20, 30, 15, 4),
			MakeFinger(-1000, 0, 2, 4, 2, 80, 20, 30, 15, 4),
			MakeFinger(0,     0, 3, 4, 2, 80, 20, 30, 15, 4),
			MakeFinger(1000,  0, 4, 4, 2, 80, 20, 30, 15, 4),
			MakeFinger(2000,  0, 5, 4, 2, 80, 20, 30, 15, 4),
			MakeFinger(2500,  0, 9, 4, 2, 80, 20, 30, 15, 4), // index 5: still present!
		};
		usbLen = BuildUsbPacket(usbPkt, sizeof(usbPkt), 310, 0, f2, 6);
		RunUsbTransport(usbPkt, usbLen, &uS, &usbRep, NULL, FALSE);
		CHECK_EQ_U32(usbRep.ContactCount, PTP_MAX_CONTACT_POINTS, "10d frame2 capped at 5");
		CHECK_EQ_U32(uS.ConfidenceRejectedMask, (USHORT)(1u << 9), "10d frame2 id=9 latch preserved at index >= 5");

		// Frame 3: id=9 returns to index 0 with Finger=2 -> still Confidence=0
		TRACKPAD_FINGER_TYPE5 f3[1] = { MakeFinger(2500, 0, 9, 4, 2, 80, 20, 30, 15, 4) };
		usbLen = BuildUsbPacket(usbPkt, sizeof(usbPkt), 320, 0, f3, 1);
		RunUsbTransport(usbPkt, usbLen, &uS, &usbRep, NULL, FALSE);
		CHECK_EQ_U32(usbRep.Contacts[0].Confidence, 0, "10d frame3 id=9 still latched Confidence=0");
	}

	// 10e. Hot-disabling PalmRejection clears mask and outputs Confidence=1
	{
		TRANSPORT_STATE uS;
		TransportStateInit(&uS);
		uS.Settings.PalmRejection = TRUE;

		TRACKPAD_FINGER_TYPE5 f1[1] = { MakeFinger(0, 0, 4, 4, 6, 80, 30, 50, 30, 4) };
		usbLen = BuildUsbPacket(usbPkt, sizeof(usbPkt), 400, 0, f1, 1);
		RunUsbTransport(usbPkt, usbLen, &uS, &usbRep, NULL, FALSE);
		CHECK_EQ_U32(usbRep.Contacts[0].Confidence, 0, "10e frame1 palm rejected");
		CHECK_EQ_U32(uS.ConfidenceRejectedMask, (USHORT)(1u << 4), "10e frame1 bit 4 set");

		// Disable PalmRejection mid-contact
		uS.Settings.PalmRejection = FALSE;
		RunUsbTransport(usbPkt, usbLen, &uS, &usbRep, NULL, FALSE);
		CHECK_EQ_U32(usbRep.Contacts[0].Confidence, 1, "10e frame2 PalmRejection=FALSE Confidence=1");
		CHECK_EQ_U32(uS.ConfidenceRejectedMask, 0, "10e frame2 PalmRejection=FALSE clears mask");

		// Re-enable PalmRejection with normal finger id=4 -> starts fresh with Confidence=1
		uS.Settings.PalmRejection = TRUE;
		TRACKPAD_FINGER_TYPE5 f3[1] = { MakeFinger(10, 10, 4, 4, 2, 80, 20, 30, 15, 4) };
		usbLen = BuildUsbPacket(usbPkt, sizeof(usbPkt), 420, 0, f3, 1);
		RunUsbTransport(usbPkt, usbLen, &uS, &usbRep, NULL, FALSE);
		CHECK_EQ_U32(usbRep.Contacts[0].Confidence, 1, "10e frame3 re-enabled starts fresh");
		CHECK_EQ_U32(uS.ConfidenceRejectedMask, 0, "10e frame3 mask stays 0");
	}
}

int main(void)
{
	TestDescriptorsAndPacking();
	TestEllipseMath();
	TestCoordinatesPressureAndExtras();
	TestInversion();
	TestMissingSlotsAndIdReuse();
	TestMoreThanFiveRawFingers();
	TestTransportSpecificsAndSettingsMatrix();
	TestUpperCoordinateClamping();
	TestPointerLockProtectionOnThirdFinger();
	TestConfidenceUnidirectionalLatch();

	if (g_Failures != 0) {
		fprintf(stderr, "FAILED: %d failure(s) out of %d checks.\n", g_Failures, g_Checks);
		return 1;
	}

	printf("PASSED: %d checks across USB & Bluetooth transports and descriptors.\n", g_Checks);
	return 0;
}
