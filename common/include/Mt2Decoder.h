// Mt2Decoder.h: Header-only pure C Magic Trackpad 2 contact decoder and ellipse math
#pragma once

#include "WindowsHidCommon.h"
#include "PtpProtocol.h"

typedef struct _AMT_MT2_AXIS_BOUNDS {
	INT XMin;
	INT XMax;
	INT YMin;
	INT YMax;
} AMT_MT2_AXIS_BOUNDS, *PAMT_MT2_AXIS_BOUNDS;

typedef struct _AMT_MT2_DECODER_SETTINGS {
	ULONG   StopPressure;
	ULONG   StopSize;
	BOOLEAN IgnoreButtonFinger;
	BOOLEAN IgnoreNearFingers;
	BOOLEAN PalmRejection;
	BOOLEAN InvertMovement;
} AMT_MT2_DECODER_SETTINGS, *PAMT_MT2_DECODER_SETTINGS;

typedef struct _AMT_MT2_RELEASED_SLOTS {
	UCHAR  Count;
	UINT32 ReleasedIds[2];
} AMT_MT2_RELEASED_SLOTS, *PAMT_MT2_RELEASED_SLOTS;

// Axis-aligned bounding box (PTP Width/Height, in X/Y logical units) of the Apple touch
// ellipse. TouchMajor/TouchMinor are the ellipse axes; << 2 maps them to X/Y units as Linux
// hid-magicmouse does. Orientation is 3-bit: 4 = major axis along Y, one step = 22.5 deg
// (measured on an MT2). The box is symmetric in the rotation sign, so only |k| matters.
static __inline ULONG
AmtPtpIsqrt(
	_In_ ULONG v
)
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

static __inline VOID
AmtPtpMt2ContactBox(
	_In_ UCHAR TouchMajor,
	_In_ UCHAR TouchMinor,
	_In_ UCHAR Orientation,
	_Out_ USHORT* Width,
	_Out_ USHORT* Height
)
{
	// cos and sin of k * 22.5 degrees, scaled by 1024, for k = 0..4
	static const USHORT cosK[5] = { 1024, 946, 724, 392, 0 };
	static const USHORT sinK[5] = { 0, 392, 724, 946, 1024 };
	INT k = (INT)(Orientation & 7) - 4;
	ULONG a = (ULONG)(TouchMajor ? TouchMajor : 1) << 2;
	ULONG b = (ULONG)(TouchMinor ? TouchMinor : 1) << 2;
	ULONG ac, as, bc, bs, w, h;
	if (k < 0) k = -k;
	ac = (a * cosK[k] + 512) >> 10; as = (a * sinK[k] + 512) >> 10;
	bc = (b * cosK[k] + 512) >> 10; bs = (b * sinK[k] + 512) >> 10;
	w = AmtPtpIsqrt(as * as + bc * bc);  // X extent: major axis tilted away from Y
	h = AmtPtpIsqrt(ac * ac + bs * bs);  // Y extent
	*Width = (USHORT)(w ? w : 1);        // never zero while touching (spec)
	*Height = (USHORT)(h ? h : 1);
}

static __inline UINT32
AmtPtpMt2SetMsb(
	_In_ UINT32 v
)
{
	return v | ((UINT32)1 << 31);
}

static __inline BOOLEAN
AmtPtpMt2IsSlotLocked(
	_In_ const PTP_REPORT_AUX* Slot
)
{
	return (Slot->Id != (UINT32)-1 && (Slot->Id & 0x80000000u) != 0) ? TRUE : FALSE;
}

// Decodes MT2 TYPE5 contacts into PtpReport, updating the two-slot pointer-lock state.
// Caller must have initialized PtpReport (zeroed, with ReportID, ScanTime, and IsButtonClicked set).
// ReleasedSlots (optional) receives any pointer-lock slot IDs released because they were absent
// from this frame, so the caller can emit its own WPP TraceEvents messages.
static __inline VOID
AmtPtpMt2DecodeContacts(
	_In_reads_(RawCount) const TRACKPAD_FINGER_TYPE5* Fingers,
	_In_ size_t RawCount,
	_In_ const AMT_MT2_AXIS_BOUNDS* Bounds,
	_In_ const AMT_MT2_DECODER_SETTINGS* Settings,
	_Inout_ PPTP_REPORT_AUX PrevAux1,
	_Inout_ PPTP_REPORT_AUX PrevAux2,
	_In_ UCHAR PrevIsButtonClicked,
	_Inout_opt_ USHORT* ConfidenceRejectedMask,
	_Inout_ PPTP_REPORT_MT2 PtpReport,
	_Out_opt_ PAMT_MT2_RELEASED_SLOTS ReleasedSlots
)
{
	size_t raw_n = RawCount;
	size_t i;
	INT maxX = (Bounds->XMax > Bounds->XMin) ? (Bounds->XMax - Bounds->XMin) : 0;
	INT maxY = (Bounds->YMax > Bounds->YMin) ? (Bounds->YMax - Bounds->YMin) : 0;

	if (ReleasedSlots != NULL) {
		ReleasedSlots->Count = 0;
		ReleasedSlots->ReleasedIds[0] = (UINT32)-1;
		ReleasedSlots->ReleasedIds[1] = (UINT32)-1;
	}

	// Release pointer-lock state for slots that are not in this frame. A locked slot
	// (Id with the MSB set) is normally released by a later frame that still carries
	// the slot with TipSwitch clear. If the contact simply disappears (Bluetooth packet
	// loss, or the pad dropping the slot) the entry would stay locked forever and the
	// next finger reusing that slot id would be reported at the stale X/Y until lifted.
	// A frame with no contacts therefore releases both entries.
	{
		USHORT presentSlots = 0;
		size_t k;

		for (k = 0; k < raw_n; k++) {
			presentSlots |= (USHORT)(1u << (Fingers[k].Id & 0xF));
		}

		if (ConfidenceRejectedMask != NULL) {
			if (Settings->PalmRejection == FALSE) {
				*ConfidenceRejectedMask = 0;
			} else {
				*ConfidenceRejectedMask &= presentSlots;
			}
		}

		for (k = 0; k < 2; k++) {
			PPTP_REPORT_AUX aux = !k ? PrevAux1 : PrevAux2;

			if (aux->Id != (UINT32)-1 && (presentSlots & (USHORT)(1u << (aux->Id & 0xF))) == 0) {
				if (ReleasedSlots != NULL) {
					ReleasedSlots->ReleasedIds[ReleasedSlots->Count++] = aux->Id;
				}
				aux->Id = (UINT32)-1;
				aux->TipSwitch = 0;
			}
		}
	}

	if (raw_n >= PTP_MAX_CONTACT_POINTS) raw_n = PTP_MAX_CONTACT_POINTS;
	PtpReport->ContactCount = (UCHAR)raw_n;

	for (i = 0; i < raw_n; i++) {
		const TRACKPAD_FINGER_TYPE5* f = &Fingers[i];
		INT x, y;
		PPTP_REPORT_AUX prev_contact = NULL;

		// Sign extend
		x = (SHORT)(f->AbsoluteX << 3) >> 3;
		y = -(SHORT)(f->AbsoluteY << 3) >> 3;

		x -= Bounds->XMin;
		if (x < 0) x = 0;
		else if (x > maxX) x = maxX;

		y -= Bounds->YMin;
		if (y < 0) y = 0;
		else if (y > maxY) y = maxY;

		// Optional movement inversion: when the trackpad is used upside-down (USB-C port
		// facing the opposite way), mirror X and Y so the reported movement follows the finger.
		if (Settings->InvertMovement) {
			x = maxX - x;
			y = maxY - y;
		}

		PtpReport->Contacts[i].ContactID = f->Id;

		// 0x1 = Transition between states
		// 0x2 = Floating finger
		// 0x4 = Contact/Valid
		// I've gotten 0x6 if I press on the trackpad and then keep my finger close
		// Note: These values come from my MBP9,2. These also are valid on my MT2
		PtpReport->Contacts[i].TipSwitch = (Settings->IgnoreNearFingers == FALSE ? (f->State & 0x4) != 0 : (f->State >= 3 && f->State <= 5)) ? 1 : 0;

		// 1 = thumb, 2 = index, etc etc
		// 6 = palm on MT2, 7 = palm on my MBP9,2 (why are these different?)
		// Per Windows Precision Touchpad HID spec (Digitizers Usage 0x47), once Confidence
		// drops to 0 for a contact it must stay 0 until lift (including the TipSwitch=0
		// up frame), then clear so a later contact reusing the same ContactID starts fresh.
		if (Settings->PalmRejection == FALSE) {
			PtpReport->Contacts[i].Confidence = 1;
		} else if (ConfidenceRejectedMask != NULL) {
			USHORT bit = (USHORT)(1u << (f->Id & 0xF));
			if (f->Finger == 6) {
				*ConfidenceRejectedMask |= bit;
			}
			PtpReport->Contacts[i].Confidence = ((*ConfidenceRejectedMask & bit) == 0) ? 1 : 0;
			if (PtpReport->Contacts[i].TipSwitch == 0) {
				*ConfidenceRejectedMask &= (USHORT)~bit;
			}
		} else {
			PtpReport->Contacts[i].Confidence = (f->Finger != 6) ? 1 : 0;
		}

		if (
			PrevAux1->Id != AmtPtpMt2SetMsb(f->Id) &&
			PrevAux2->Id != AmtPtpMt2SetMsb(f->Id) &&
			(Settings->IgnoreButtonFinger == FALSE ? TRUE : (!PrevIsButtonClicked || !PtpReport->IsButtonClicked)) &&
			(Settings->StopPressure == 0xffffffff ? TRUE : f->Pressure > Settings->StopPressure) &&
			(Settings->StopSize == 0xffffffff ? TRUE : f->Size > Settings->StopSize)
		)
		{
			PPTP_REPORT_AUX contact = NULL;

			if (PrevAux1->Id == f->Id)
				contact = PrevAux1;
			else if (PrevAux2->Id == f->Id)
				contact = PrevAux2;
			else if (PrevAux1->Id == (UINT32)-1 || (!PrevAux1->TipSwitch && !AmtPtpMt2IsSlotLocked(PrevAux1)))
				contact = PrevAux1;
			else if (PrevAux2->Id == (UINT32)-1 || (!PrevAux2->TipSwitch && !AmtPtpMt2IsSlotLocked(PrevAux2)))
				contact = PrevAux2;
			else if (!AmtPtpMt2IsSlotLocked(PrevAux2))
				contact = PrevAux2;
			else if (!AmtPtpMt2IsSlotLocked(PrevAux1))
				contact = PrevAux1;

			if (contact != NULL) {
				contact->X = (USHORT)x;
				contact->Y = (USHORT)y;
				contact->Id = f->Id;
				contact->TipSwitch = PtpReport->Contacts[i].TipSwitch;
			}
		}
		else // lock the pointer:
		{
			size_t j;
			for (j = 0; j < 2; j++)
			{
				PPTP_REPORT_AUX contact = !j ? PrevAux1 : PrevAux2;

				if (contact->Id == f->Id || contact->Id == AmtPtpMt2SetMsb(f->Id))
				{
					contact->TipSwitch = PtpReport->Contacts[i].TipSwitch;

					if (contact->TipSwitch)
					{
						prev_contact = contact;
						contact->Id = AmtPtpMt2SetMsb(contact->Id);
					}
					else
					{
						contact->Id = (UINT32)-1;
					}
				}
			}
		}

		PtpReport->Contacts[i].X = prev_contact ? prev_contact->X : (USHORT)x;
		PtpReport->Contacts[i].Y = prev_contact ? prev_contact->Y : (USHORT)y;

		// Optional PTP usages: contact box in X/Y units (zero only on an "up" report, per spec),
		// per-contact pressure, and the Mechanical Force total; then the vendor extras.
		if (PtpReport->Contacts[i].TipSwitch) {
			USHORT width, height; // locals: the report is packed, field addresses may be unaligned
			AmtPtpMt2ContactBox(f->TouchMajor, f->TouchMinor, (UCHAR)f->Orientation, &width, &height);
			PtpReport->Contacts[i].Width = width;
			PtpReport->Contacts[i].Height = height;
		}
		PtpReport->Contacts[i].Pressure = f->Pressure;
		PtpReport->MechanicalForce = (USHORT)(PtpReport->MechanicalForce + f->Pressure);
		PtpReport->Contacts[i].Size = f->Size;
		PtpReport->Contacts[i].TouchMajor = f->TouchMajor;
		PtpReport->Contacts[i].TouchMinor = f->TouchMinor;
		PtpReport->Contacts[i].Orientation = (UCHAR)f->Orientation;
		PtpReport->Contacts[i].Finger = (UCHAR)f->Finger;
		PtpReport->Contacts[i].State = (UCHAR)f->State;
	}
}
