// PtpProtocol.h: Shared PTP feature reports, Apple Type 5 input reports, and MT2 PTP structs
#pragma once

#pragma pack(push, 1)
#ifdef _MSC_VER
#pragma warning(push)
#pragma warning(disable : 4200)
#endif

// PTP device capabilities Feature Report
typedef struct _PTP_DEVICE_CAPS_FEATURE_REPORT {
	UCHAR ReportID;
	UCHAR MaximumContactPoints;
	UCHAR ButtonType;
} PTP_DEVICE_CAPS_FEATURE_REPORT, *PPTP_DEVICE_CAPS_FEATURE_REPORT;

// PTP device certification Feature Report
typedef struct _PTP_DEVICE_HQA_CERTIFICATION_REPORT {
	UCHAR ReportID;
	UCHAR CertificationBlob[256];
} PTP_DEVICE_HQA_CERTIFICATION_REPORT, *PPTP_DEVICE_HQA_CERTIFICATION_REPORT;

// PTP input mode Feature Report
typedef struct _PTP_DEVICE_INPUT_MODE_REPORT {
	UCHAR ReportID;
	UCHAR Mode;
} PTP_DEVICE_INPUT_MODE_REPORT, *PPTP_DEVICE_INPUT_MODE_REPORT;

// PTP input selection Feature Report
typedef struct _PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT {
	UCHAR ReportID;
	UCHAR ButtonReport : 1;
	UCHAR SurfaceReport : 1;
	UCHAR Padding : 6;
} PTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT, *PPTP_DEVICE_SELECTIVE_REPORT_MODE_REPORT;

// Number of supported waveforms exposed by Simple Haptics Controller
#define PTP_HAPTICS_WAVEFORM_COUNT 8

// Digitizer Button Press Threshold Feature Report (Page 0x0D, Usage 0xB0)
typedef struct _PTP_BUTTON_PRESS_THRESHOLD_REPORT {
	UCHAR ReportID;
	UCHAR Threshold; // 0..100
} PTP_BUTTON_PRESS_THRESHOLD_REPORT, *PPTP_BUTTON_PRESS_THRESHOLD_REPORT;

// Simple Haptics Controller Waveform List Feature Report (Page 0x0E, Usage 0x10)
typedef struct _PTP_HAPTICS_WAVEFORM_LIST_REPORT {
	UCHAR  ReportID;
	USHORT Waveforms[PTP_HAPTICS_WAVEFORM_COUNT];
} PTP_HAPTICS_WAVEFORM_LIST_REPORT, *PPTP_HAPTICS_WAVEFORM_LIST_REPORT;

// Simple Haptics Controller Duration List Feature Report (Page 0x0E, Usage 0x11)
typedef struct _PTP_HAPTICS_DURATION_LIST_REPORT {
	UCHAR  ReportID;
	USHORT Durations[PTP_HAPTICS_WAVEFORM_COUNT]; // milliseconds
} PTP_HAPTICS_DURATION_LIST_REPORT, *PPTP_HAPTICS_DURATION_LIST_REPORT;

// Simple Haptics Controller Auto Trigger Feature Report (Page 0x0E, Usage 0x20)
typedef struct _PTP_HAPTICS_AUTO_TRIGGER_REPORT {
	UCHAR  ReportID;
	USHORT Waveform;
} PTP_HAPTICS_AUTO_TRIGGER_REPORT, *PPTP_HAPTICS_AUTO_TRIGGER_REPORT;

// Simple Haptics Controller Intensity Feature Report (Page 0x0E, Usage 0x23)
typedef struct _PTP_HAPTICS_INTENSITY_REPORT {
	UCHAR ReportID;
	UCHAR Intensity; // 0..100
} PTP_HAPTICS_INTENSITY_REPORT, *PPTP_HAPTICS_INTENSITY_REPORT;

// Simple Haptics Controller Manual Trigger Output Report (Page 0x0E, Usage 0x21)
typedef struct _PTP_HAPTICS_MANUAL_TRIGGER_REPORT {
	UCHAR  ReportID;
	USHORT Waveform;
	UCHAR  Intensity;       // 0..100
	UCHAR  RepeatCount;     // 0..255
	USHORT RetriggerPeriod; // milliseconds
} PTP_HAPTICS_MANUAL_TRIGGER_REPORT, *PPTP_HAPTICS_MANUAL_TRIGGER_REPORT;

C_ASSERT(sizeof(PTP_BUTTON_PRESS_THRESHOLD_REPORT) == 2);
C_ASSERT(sizeof(PTP_HAPTICS_WAVEFORM_LIST_REPORT) == 1 + PTP_HAPTICS_WAVEFORM_COUNT * 2);
C_ASSERT(sizeof(PTP_HAPTICS_DURATION_LIST_REPORT) == 1 + PTP_HAPTICS_WAVEFORM_COUNT * 2);
C_ASSERT(sizeof(PTP_HAPTICS_AUTO_TRIGGER_REPORT) == 3);
C_ASSERT(sizeof(PTP_HAPTICS_INTENSITY_REPORT) == 2);
C_ASSERT(sizeof(PTP_HAPTICS_MANUAL_TRIGGER_REPORT) == 7);

// Magic Trackpad 2 (TYPE5): extended contact with the optional Precision Touchpad
// usages Width (0x48) / Height (0x49) in X/Y units and Pressure (0x30), followed by
// vendor-defined extras (page 0xFF00: 0x02 Size, 0x03/0x04 raw TouchMajor/Minor,
// 0x05 Orientation, 0x06 Finger type, 0x07 State). Layout must match
// AAPL_MAGIC_TRACKPAD2_PTP_FINGER_EXTRAS.
typedef struct _PTP_CONTACT_MT2 {
	UCHAR		Confidence : 1;
	UCHAR		TipSwitch  : 1;
	UCHAR		Padding    : 6;
	ULONG		ContactID;
	USHORT		X;
	USHORT		Y;
	USHORT		Width;
	USHORT		Height;
	USHORT		Pressure;
	UCHAR		Size;
	UCHAR		TouchMajor;
	UCHAR		TouchMinor;
	UCHAR		Orientation;
	UCHAR		Finger;
	UCHAR		State;
} PTP_CONTACT_MT2, *PPTP_CONTACT_MT2;

// Magic Trackpad 2 single scan frame Input Report
typedef struct _PTP_REPORT_MT2 {
	UCHAR           ReportID;
	PTP_CONTACT_MT2 Contacts[5];
	USHORT          ScanTime;
	UCHAR           ContactCount;
	USHORT          MechanicalForce; // Sensors page 0x20 / 0x494: sum of all contact pressures
	UCHAR           IsButtonClicked;
} PTP_REPORT_MT2, *PPTP_REPORT_MT2;

C_ASSERT(sizeof(PTP_CONTACT_MT2) == 21);
C_ASSERT(sizeof(PTP_REPORT_MT2) == 1 + 5 * 21 + 2 + 1 + 2 + 1);

/* Trackpad finger structure for type5 (magic trackpad) */
typedef struct TRACKPAD_FINGER_TYPE5
{
	UINT32 AbsoluteX : 13;		/* absolute x coordinate */
	UINT32 AbsoluteY : 13;		/* absolute y coordinate */
	UINT32 Finger : 3;			/* finger type */
	UINT32 State : 3;			/* finger State */
	UCHAR TouchMajor;			/* touch area, major axis */
	UCHAR TouchMinor;			/* touch area, minor axis */
	UCHAR Size;					/* tool area, size */
	UCHAR Pressure;				/* pressure on forcetouch touchpad */
	UCHAR Id : 4;				/* slot id */
	UCHAR _ : 1;
	UCHAR Orientation : 3;		/* contact angle */
} TRACKPAD_FINGER_TYPE5, *PTRACKPAD_FINGER_TYPE5;

/* Appended Mouse report on front of MT2 USB reports */
typedef struct MOUSE_REPORT
{
	UCHAR ReportId;
	UCHAR Button;
	UCHAR X;
	UCHAR Y;
	UCHAR _[4];
} MOUSE_REPORT, *PMOUSE_REPORT;

/* Multitouch report from MT2 */
typedef struct TRACKPAD_REPORT_TYPE5
{
	UCHAR ReportId;
	UINT8 Button : 1;
	UINT8 _ : 2;
	UINT8 TimestampLow : 5;
	UINT16 TimestampHigh;
	struct TRACKPAD_FINGER_TYPE5 Fingers[];
} TRACKPAD_REPORT_TYPE5, *PTRACKPAD_REPORT_TYPE5;

C_ASSERT(sizeof(TRACKPAD_FINGER_TYPE5) == 9);
C_ASSERT(sizeof(TRACKPAD_REPORT_TYPE5) == 4);

#ifdef _MSC_VER
#pragma warning(pop)
#endif
#pragma pack(pop)

// Pointer-lock tracking state for a contact slot
typedef struct _PTP_REPORT_AUX {
	USHORT      X, Y;
	UINT32      Id;
	UCHAR		TipSwitch;
} PTP_REPORT_AUX, *PPTP_REPORT_AUX;
