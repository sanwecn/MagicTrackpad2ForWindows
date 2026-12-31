// HidDevice.h: devicei-specific HID structures
#pragma once

#include <PtpProtocol.h>


/* button data structure */
typedef struct _TRACKPAD_BUTTON_DATA {
	UCHAR unknown1;			/* constant */
	UCHAR button;			/* left button */
	UCHAR rel_x;			/* relative x coordinate */
	UCHAR rel_y;			/* relative y coordinate */
} TRACKPAD_BUTTON_DATA, *PTRACKPAD_BUTTON_DATA;

#include <pshpack2.h>
/* trackpad finger structure, le16-aligned */
typedef struct _TRACKPAD_FINGER {
	USHORT origin;		/* zero when switching track finger */
	USHORT abs_x;		/* absolute x coodinate */
	USHORT abs_y;		/* absolute y coodinate */
	USHORT rel_x;		/* relative x coodinate */
	USHORT rel_y;		/* relative y coodinate */
	USHORT tool_major;	/* tool area, major axis */
	USHORT tool_minor;	/* tool area, minor axis */
	USHORT orientation;	/* 16384 when point, else 15 bit angle */
	USHORT touch_major;	/* touch area, major axis */
	USHORT touch_minor;	/* touch area, minor axis */
	USHORT unused[2];	/* zeros */
	USHORT pressure;	/* pressure on forcetouch touchpad */
	USHORT multi;		/* one finger: varies, more fingers: constant */
} TRACKPAD_FINGER, *PTRACKPAD_FINGER;

#include <poppack.h>
