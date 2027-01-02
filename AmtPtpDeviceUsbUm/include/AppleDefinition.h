#pragma once

#include <PtpProtocol.h>

#define USB_VENDOR_ID_APPLE		0x05ac

/* Magic Trackpad 2 (2015) */
#define USB_DEVICE_ID_APPLE_MAGICTRACKPAD2	0x0265
/* Magic Trackpad 2 USB C (2024) */
#define USB_DEVICE_ID_APPLE_MAGICTRACKPAD2_USBC	0x0324

/* trackpad header types */
enum TRACKPAD_TYPE {
	TYPE5			/* format for magic trackpad 2 */
};

/* Trackpad finger data offsets, le16-aligned */
#define HEADER_TYPE5		( 6 * sizeof(USHORT))

/* Trackpad finger data block size */
#define FSIZE_TYPE5		(9)

/* USB control message mode switch data */
#define USBMSG_TYPE5	2, 0x302, 1, 1, 0x1, 0x0

/* Wellspring initialization constants */
#define BCM5974_WELLSPRING_MODE_READ_REQUEST_ID		1
#define BCM5974_WELLSPRING_MODE_WRITE_REQUEST_ID	9

/* Trackpad finger data size, empirically at least ten fingers */
#define MAX_FINGERS		16

#pragma pack( push, 1 )
#pragma warning( push )
#pragma warning( disable : 4200 )

/* Full trackpad report for mt2 over USB */
struct TRACKPAD_COMBINED_REPORT_TYPE5
{
	struct MOUSE_REPORT Mouse;
	struct TRACKPAD_REPORT_TYPE5 MTReport;
};

#pragma warning( pop )
#pragma pack( pop )

/* device-specific parameters */
struct BCM5974_PARAM {
	int min;			/* device minimum reading */
	int max;			/* device maximum reading */
};

/* device-specific configuration */
struct BCM5974_CONFIG {
	int ansi, iso, jis;				/* the product id of this device */
	enum TRACKPAD_TYPE tp_type;		/* type of trackpad interface */
	int tp_header;					/* bytes in header block */
	int tp_fsize;					/* bytes in single finger block */
	int um_size;					/* usb control message length */
	int um_req_val;					/* usb control message value */
	int um_req_idx;					/* usb control message index */
	int um_switch_idx;				/* usb control message mode switch index */
	int um_switch_on;				/* usb control message mode switch on */
	int um_switch_off;				/* usb control message mode switch off */
	struct BCM5974_PARAM x;			/* horizontal limits */
	struct BCM5974_PARAM y;			/* vertical limits */
};

#define DATAFORMAT(type)				\
	type,						\
	HEADER_##type,					\
	FSIZE_##type,					\
	USBMSG_##type

/* device constants */
static const struct BCM5974_CONFIG Bcm5974ConfigTable[] = {
	{
		USB_DEVICE_ID_APPLE_MAGICTRACKPAD2,
		USB_DEVICE_ID_APPLE_MAGICTRACKPAD2,
		USB_DEVICE_ID_APPLE_MAGICTRACKPAD2,
		DATAFORMAT(TYPE5),
		{ -3678, 3934 },
		{ -2479, 2586 }
	},
	{
		USB_DEVICE_ID_APPLE_MAGICTRACKPAD2_USBC,
		USB_DEVICE_ID_APPLE_MAGICTRACKPAD2_USBC,
		USB_DEVICE_ID_APPLE_MAGICTRACKPAD2_USBC,
		DATAFORMAT(TYPE5),
		{ -3678, 3934 },
		{ -2479, 2586 }
	},
};