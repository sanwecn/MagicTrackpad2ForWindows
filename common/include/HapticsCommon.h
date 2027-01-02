// HapticsCommon.h: Shared Windows 11 Simple Haptics Controller (Page 0x0E)
// waveform definitions, intensity <-> MT2 feedback mappings, and safety clamps.
#pragma once

#include "PtpProtocol.h"

// Standard HUT Page 0x0E (Haptics) Waveform Usage IDs
#define HAPTICS_WAVEFORM_NONE    0x1001U
#define HAPTICS_WAVEFORM_STOP    0x1002U
#define HAPTICS_WAVEFORM_CLICK   0x1003U
#define HAPTICS_WAVEFORM_PRESS   0x1006U
#define HAPTICS_WAVEFORM_RELEASE 0x1007U
#define HAPTICS_WAVEFORM_HOVER   0x1008U
#define HAPTICS_WAVEFORM_SUCCESS 0x1009U
#define HAPTICS_WAVEFORM_ERROR   0x100AU

// Vendor-range waveforms (0x2001..0x2FFF per HUT 1.5 Page 0x0E) for Windows 11 touchpad haptics
#define HAPTICS_WAVEFORM_ALIGN   0x2001U
#define HAPTICS_WAVEFORM_STEP    0x2002U

// Defaults & bounds
#define HAPTICS_INTENSITY_MIN          0U
#define HAPTICS_INTENSITY_MAX          100U
#define HAPTICS_DEFAULT_INTENSITY      100U
#define HAPTICS_DEFAULT_THRESHOLD      50U
#define HAPTICS_THRESHOLD_MAX          100U
#define HAPTICS_MIN_ACTUATE_INTERVAL_MS 20ULL

// Known Apple Magic Trackpad 2 feedback encodings (ControlDevice.h)
#define MT2_FEEDBACK_CLICK_SILENT      0x000000UL
#define MT2_FEEDBACK_RELEASE_SILENT    0x000000UL
#define MT2_FEEDBACK_CLICK_LIGHT       0x040415UL
#define MT2_FEEDBACK_RELEASE_LIGHT     0x010114UL
#define MT2_FEEDBACK_CLICK_MEDIUM      0x060617UL
#define MT2_FEEDBACK_RELEASE_MEDIUM    0x020116UL
#define MT2_FEEDBACK_CLICK_FIRM        0x08081EUL
#define MT2_FEEDBACK_RELEASE_FIRM      0x020218UL

// Hardware safety clamps for MT2 0x53 actuation bytes 5 and 10
#define MT2_ACTUATE_BYTE5_MAX          0x20UL
#define MT2_ACTUATE_BYTE10_MAX         0x40UL

static __inline ULONG
AmtPtpHapticsClampFeedback(
	_In_ ULONG Feedback
)
{
	ULONG b0 = (Feedback >> 0) & 0xFFUL;
	ULONG b1 = (Feedback >> 8) & 0xFFUL;
	ULONG b2 = (Feedback >> 16) & 0xFFUL;

	if (b1 > MT2_ACTUATE_BYTE5_MAX) {
		b1 = MT2_ACTUATE_BYTE5_MAX;
	}
	if (b2 > MT2_ACTUATE_BYTE10_MAX) {
		b2 = MT2_ACTUATE_BYTE10_MAX;
	}

	return (b2 << 16) | (b1 << 8) | b0;
}

static __inline VOID
AmtPtpHapticsWriteLe16Array(
	_Out_ PVOID Dest,
	_In_ const USHORT *Values,
	_In_ ULONG Count
)
{
	PUCHAR out = (PUCHAR)Dest;
	ULONG i;

	for (i = 0; i < Count; i++) {
		out[i * 2] = (UCHAR)(Values[i] & 0xFFU);
		out[i * 2 + 1] = (UCHAR)((Values[i] >> 8) & 0xFFU);
	}
}

static __inline VOID
AmtPtpHapticsFillWaveformList(
	_Out_ PVOID Waveforms
)
{
	static const USHORT kWaveforms[PTP_HAPTICS_WAVEFORM_COUNT] = {
		(USHORT)HAPTICS_WAVEFORM_CLICK,
		(USHORT)HAPTICS_WAVEFORM_PRESS,
		(USHORT)HAPTICS_WAVEFORM_RELEASE,
		(USHORT)HAPTICS_WAVEFORM_HOVER,
		(USHORT)HAPTICS_WAVEFORM_SUCCESS,
		(USHORT)HAPTICS_WAVEFORM_ERROR,
		(USHORT)HAPTICS_WAVEFORM_ALIGN,
		(USHORT)HAPTICS_WAVEFORM_STEP
	};
	AmtPtpHapticsWriteLe16Array(Waveforms, kWaveforms, PTP_HAPTICS_WAVEFORM_COUNT);
}

static __inline VOID
AmtPtpHapticsFillDurationList(
	_Out_ PVOID Durations
)
{
	static const USHORT kDurations[PTP_HAPTICS_WAVEFORM_COUNT] = {
		10, // Click
		12, // Press
		8,  // Release
		6,  // Hover
		15, // Success
		20, // Error
		8,  // Align
		6   // Step
	};
	AmtPtpHapticsWriteLe16Array(Durations, kDurations, PTP_HAPTICS_WAVEFORM_COUNT);
}

static __inline BOOLEAN
AmtPtpHapticsIsSupportedWaveform(
	_In_ USHORT Waveform
)
{
	switch (Waveform) {
	case HAPTICS_WAVEFORM_CLICK:
	case HAPTICS_WAVEFORM_PRESS:
	case HAPTICS_WAVEFORM_RELEASE:
	case HAPTICS_WAVEFORM_HOVER:
	case HAPTICS_WAVEFORM_SUCCESS:
	case HAPTICS_WAVEFORM_ERROR:
	case HAPTICS_WAVEFORM_ALIGN:
	case HAPTICS_WAVEFORM_STEP:
		return TRUE;
	default:
		return FALSE;
	}
}

static __inline BOOLEAN
AmtPtpHapticsIsValidAutoTrigger(
	_In_ USHORT Waveform
)
{
	return (Waveform == HAPTICS_WAVEFORM_NONE ||
		AmtPtpHapticsIsSupportedWaveform(Waveform)) ? TRUE : FALSE;
}

static __inline ULONG
AmtPtpHapticsLerpU32(
	_In_ ULONG Start,
	_In_ ULONG End,
	_In_ ULONG Num,
	_In_ ULONG Den
)
{
	if (Den == 0 || Num == 0) {
		return Start;
	}
	if (Num >= Den) {
		return End;
	}
	return Start + ((End - Start) * Num + (Den / 2UL)) / Den;
}

// Monotonic piecewise mapping from Windows 11 Intensity (0..100%) to MT2
// FeedbackClick and FeedbackRelease 24-bit hardware encodings.
// Exact anchor points:
//   0%   -> Click 0x000000, Release 0x000000 (silent)
//   33%  -> Click 0x040415, Release 0x010114 (light)
//   66%  -> Click 0x060617, Release 0x020116 (medium)
//   100% -> Click 0x08081E, Release 0x020218 (firm / default)
static __inline VOID
AmtPtpHapticsFeedbackFromIntensity(
	_In_ UCHAR Intensity,
	_Out_ PULONG FeedbackClick,
	_Out_ PULONG FeedbackRelease
)
{
	ULONG b0, b1, b2;
	ULONG r0, r1, r2;

	if (Intensity > HAPTICS_INTENSITY_MAX) {
		Intensity = (UCHAR)HAPTICS_INTENSITY_MAX;
	}

	if (Intensity == 0) {
		*FeedbackClick = MT2_FEEDBACK_CLICK_SILENT;
		*FeedbackRelease = MT2_FEEDBACK_RELEASE_SILENT;
		return;
	}

	if (Intensity <= 33) {
		ULONG n = (ULONG)(Intensity - 1);
		ULONG d = 32UL;
		b0 = AmtPtpHapticsLerpU32(0x10UL, 0x15UL, n, d);
		b1 = AmtPtpHapticsLerpU32(0x02UL, 0x04UL, n, d);
		b2 = AmtPtpHapticsLerpU32(0x02UL, 0x04UL, n, d);

		r0 = AmtPtpHapticsLerpU32(0x10UL, 0x14UL, n, d);
		r1 = 0x01UL;
		r2 = 0x01UL;
	} else if (Intensity <= 66) {
		ULONG n = (ULONG)(Intensity - 33);
		ULONG d = 33UL;
		b0 = AmtPtpHapticsLerpU32(0x15UL, 0x17UL, n, d);
		b1 = AmtPtpHapticsLerpU32(0x04UL, 0x06UL, n, d);
		b2 = AmtPtpHapticsLerpU32(0x04UL, 0x06UL, n, d);

		r0 = AmtPtpHapticsLerpU32(0x14UL, 0x16UL, n, d);
		r1 = 0x01UL;
		r2 = AmtPtpHapticsLerpU32(0x01UL, 0x02UL, n, d);
	} else {
		ULONG n = (ULONG)(Intensity - 66);
		ULONG d = 34UL;
		b0 = AmtPtpHapticsLerpU32(0x17UL, 0x1EUL, n, d);
		b1 = AmtPtpHapticsLerpU32(0x06UL, 0x08UL, n, d);
		b2 = AmtPtpHapticsLerpU32(0x06UL, 0x08UL, n, d);

		r0 = AmtPtpHapticsLerpU32(0x16UL, 0x18UL, n, d);
		r1 = AmtPtpHapticsLerpU32(0x01UL, 0x02UL, n, d);
		r2 = 0x02UL;
	}

	*FeedbackClick = AmtPtpHapticsClampFeedback((b2 << 16) | (b1 << 8) | b0);
	*FeedbackRelease = AmtPtpHapticsClampFeedback((r2 << 16) | (r1 << 8) | r0);
}

// Inverse monotonic mapping from MT2 FeedbackClick encoding to Windows 11 Intensity (0..100%).
static __inline UCHAR
AmtPtpHapticsIntensityFromFeedback(
	_In_ ULONG FeedbackClick
)
{
	ULONG b0, b1, b2, score;

	if (FeedbackClick == MT2_FEEDBACK_CLICK_SILENT) {
		return 0;
	}
	if (FeedbackClick == MT2_FEEDBACK_CLICK_LIGHT) {
		return 33;
	}
	if (FeedbackClick == MT2_FEEDBACK_CLICK_MEDIUM) {
		return 66;
	}
	if (FeedbackClick == MT2_FEEDBACK_CLICK_FIRM) {
		return 100;
	}

	b0 = (FeedbackClick >> 0) & 0xFFUL;
	b1 = (FeedbackClick >> 8) & 0xFFUL;
	b2 = (FeedbackClick >> 16) & 0xFFUL;

	// Monotonic composite score across (b0, b1, b2):
	// min non-zero (0x02, 0x02, 0x10) => score = 16 + 4 + 4 = 24
	// light        (0x04, 0x04, 0x15) => score = 21 + 8 + 8 = 37
	// medium       (0x06, 0x06, 0x17) => score = 23 + 12 + 12 = 47
	// firm         (0x08, 0x08, 0x1E) => score = 30 + 16 + 16 = 62
	score = b0 + (b1 * 2UL) + (b2 * 2UL);

	if (score <= 24UL) {
		return 1;
	}
	if (score <= 37UL) {
		return (UCHAR)AmtPtpHapticsLerpU32(1UL, 33UL, score - 24UL, 37UL - 24UL);
	}
	if (score <= 47UL) {
		return (UCHAR)AmtPtpHapticsLerpU32(33UL, 66UL, score - 37UL, 47UL - 37UL);
	}
	if (score < 62UL) {
		return (UCHAR)AmtPtpHapticsLerpU32(66UL, 100UL, score - 47UL, 62UL - 47UL);
	}
	return 100;
}

static __inline ULONG
AmtPtpHapticsScaleByte(
	_In_ ULONG Base,
	_In_ UCHAR Intensity
)
{
	ULONG scaled;

	if (Base == 0 || Intensity == 0) {
		return 0;
	}
	scaled = (Base * (ULONG)Intensity + 50UL) / 100UL;
	return scaled > 0 ? scaled : 1UL;
}

// Maps a Windows 11 Manual Trigger waveform ID + effective intensity (0..100%)
// to a clamped MT2 0x53 feedback word.
// Returns TRUE if the waveform is recognized (including NONE/STOP -> *OutFeedback = 0),
// or FALSE if the waveform is unsupported.
static __inline BOOLEAN
AmtPtpHapticsWaveformToFeedback(
	_In_ USHORT Waveform,
	_In_ UCHAR Intensity,
	_Out_ PULONG OutFeedback
)
{
	ULONG baseFeedback = 0;
	ULONG b0, b1, b2;

	*OutFeedback = 0;

	if (Waveform == HAPTICS_WAVEFORM_NONE || Waveform == HAPTICS_WAVEFORM_STOP) {
		return TRUE;
	}

	switch (Waveform) {
	case HAPTICS_WAVEFORM_CLICK:
		baseFeedback = MT2_FEEDBACK_CLICK_MEDIUM; // 0x060617
		break;
	case HAPTICS_WAVEFORM_PRESS:
		baseFeedback = MT2_FEEDBACK_CLICK_FIRM;   // 0x08081E
		break;
	case HAPTICS_WAVEFORM_RELEASE:
		baseFeedback = MT2_FEEDBACK_RELEASE_FIRM; // 0x020218
		break;
	case HAPTICS_WAVEFORM_HOVER:
		baseFeedback = 0x020210UL;                // subtle tick
		break;
	case HAPTICS_WAVEFORM_SUCCESS:
		baseFeedback = 0x07071AUL;                // confirmation pulse
		break;
	case HAPTICS_WAVEFORM_ERROR:
		baseFeedback = 0x0A0A24UL;                // strong alert thud
		break;
	case HAPTICS_WAVEFORM_ALIGN:
		baseFeedback = 0x050516UL;                // snap detent
		break;
	case HAPTICS_WAVEFORM_STEP:
		baseFeedback = 0x030313UL;                // light step tick
		break;
	default:
		return FALSE;
	}

	if (Intensity > HAPTICS_INTENSITY_MAX) {
		Intensity = (UCHAR)HAPTICS_INTENSITY_MAX;
	}
	if (Intensity == 0) {
		*OutFeedback = 0;
		return TRUE;
	}

	b0 = AmtPtpHapticsScaleByte((baseFeedback >> 0) & 0xFFUL, Intensity);
	b1 = AmtPtpHapticsScaleByte((baseFeedback >> 8) & 0xFFUL, Intensity);
	b2 = AmtPtpHapticsScaleByte((baseFeedback >> 16) & 0xFFUL, Intensity);

	*OutFeedback = AmtPtpHapticsClampFeedback((b2 << 16) | (b1 << 8) | b0);
	return TRUE;
}
