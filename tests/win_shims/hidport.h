// hidport.h: Minimal HID_DESCRIPTOR shim for host-side descriptor comparison tests.
#pragma once

#include "win_compat.h"

#pragma pack(push, 1)
typedef struct _HID_DESCRIPTOR {
	UCHAR   bLength;
	UCHAR   bDescriptorType;
	USHORT  bcdHID;
	UCHAR   bCountryCode;
	UCHAR   bNumDescriptors;
	struct _HID_DESCRIPTOR_DESC_LIST {
		UCHAR   bReportType;
		USHORT  wReportLength;
	} DescriptorList[1];
} HID_DESCRIPTOR, *PHID_DESCRIPTOR;
#pragma pack(pop)
