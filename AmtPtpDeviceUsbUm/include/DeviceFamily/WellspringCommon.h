#pragma once

#include <HidCommon.h>

#define AAPL_WELLSPRING_PTP_FINGER_COLLECTION_BODY(x_log_lo, x_log_hi, x_phy_lo, x_phy_hi, y_phy_lo, y_phy_hi, y_log_lo, y_log_hi) \
		/* Begin a byte */ \
		LOGICAL_MAXIMUM, 0x01, /* Logical Maximum: 1 */ \
		USAGE, 0x47, /* Usage: Confidence */ \
		USAGE, 0x42, /* Usage: Tip switch */ \
		REPORT_COUNT, 0x02, /* Report Count: 2 */ \
		REPORT_SIZE, 0x01, /* Report Size: 1 */ \
		INPUT, 0x02, /* Input: (Data, Var, Abs) */ \
		REPORT_SIZE, 0x01, /* Report Size: 1 */ \
		REPORT_COUNT, 0x06, /* Report Count: 6 */ \
		INPUT, 0x03, /* Input: (Const, Var, Abs) */ \
		/* End of a byte */ \
		/* Begin of 4 bytes */ \
		REPORT_COUNT, 0x01, /* Report Count: 1 */ \
		REPORT_SIZE, 0x20, /* Report Size: 0x20 (4 bytes) */ \
		LOGICAL_MAXIMUM_3, 0xff, 0xff, 0xff, 0xff, /* Logical Maximum: 0xffffffff */ \
		USAGE, 0x51, /* Usage: Contract Identifier */ \
		INPUT, 0x02, /* Input: (Data, Var, Abs) */ \
		/* End of 4 bytes */ \
		/* Begin of 4 bytes */ \
		USAGE_PAGE, 0x01, /* Usage Page: Generic Desktop */ \
		LOGICAL_MAXIMUM_2, (x_log_lo), (x_log_hi), /* Logical Maximum: X */ \
		REPORT_SIZE, 0x10, /* Report Size: 0x10 (2 bytes) */ \
		UNIT_EXPONENT, 0x0e, /* Unit exponent: -2 */ \
		UNIT, 0x11, /* Unit: SI Length (cm) */ \
		USAGE, 0x30, /* Usage: X */ \
		PHYSICAL_MAXIMUM_2, (x_phy_lo), (x_phy_hi), /* Physical Maximum: X */ \
		REPORT_COUNT, 0x01, /* Report count: 1 */ \
		INPUT, 0x02, /* Input: (Data, Var, Abs) */ \
		PHYSICAL_MAXIMUM_2, (y_phy_lo), (y_phy_hi), /* Physical Maximum: Y */ \
		LOGICAL_MAXIMUM_2, (y_log_lo), (y_log_hi), /* Logical Maximum: Y */ \
		USAGE, 0x31, /* Usage: Y */ \
		INPUT, 0x02 /* Input: (Data, Var, Abs) */

#define AAPL_WELLSPRING_PTP_FINGER_COLLECTION_1(x_log_lo, x_log_hi, x_phy_lo, x_phy_hi, y_phy_lo, y_phy_hi, y_log_lo, y_log_hi) \
	BEGIN_COLLECTION, 0x02, /* Begin Collection: Logical */ \
		AAPL_WELLSPRING_PTP_FINGER_COLLECTION_BODY(x_log_lo, x_log_hi, x_phy_lo, x_phy_hi, y_phy_lo, y_phy_hi, y_log_lo, y_log_hi), \
		PHYSICAL_MAXIMUM, 0x00, /* Physical Maximum: 0 */ \
		UNIT_EXPONENT, 0x00, /* Unit exponent: 0 */ \
		UNIT, 0x00, /* Unit: None */ \
		/* End of 4 bytes */ \
	END_COLLECTION /* End Collection */

#define AAPL_WELLSPRING_PTP_FINGER_COLLECTION_2(x_log_lo, x_log_hi, x_phy_lo, x_phy_hi, y_phy_lo, y_phy_hi, y_log_lo, y_log_hi) \
	BEGIN_COLLECTION, 0x02, /* Begin Collection: Logical */ \
		AAPL_WELLSPRING_PTP_FINGER_COLLECTION_BODY(x_log_lo, x_log_hi, x_phy_lo, x_phy_hi, y_phy_lo, y_phy_hi, y_log_lo, y_log_hi), \
		/* End of 4 bytes */ \
	END_COLLECTION /* End Collection */

#define AAPL_WELLSPRING_PTP_TLC(x_log_lo, x_log_hi, x_phy_lo, x_phy_hi, y_phy_lo, y_phy_hi, y_log_lo, y_log_hi) \
	USAGE_PAGE, 0x0d, /* Usage Page: Digitizer */ \
	USAGE, 0x05, /* Usage: Touch Pad */ \
	BEGIN_COLLECTION, 0x01, /* Begin Collection: Application */ \
		REPORT_ID, REPORTID_MULTITOUCH, /* Report ID: Multi-touch */ \
		USAGE, 0x22, /* Usage: Finger */ \
		AAPL_WELLSPRING_PTP_FINGER_COLLECTION_1(x_log_lo, x_log_hi, x_phy_lo, x_phy_hi, y_phy_lo, y_phy_hi, y_log_lo, y_log_hi), /* 1 */ \
		USAGE_PAGE, 0x0d, /* Usage Page: Digitizer */ \
		USAGE, 0x22, /* Usage: Finger */ \
		AAPL_WELLSPRING_PTP_FINGER_COLLECTION_1(x_log_lo, x_log_hi, x_phy_lo, x_phy_hi, y_phy_lo, y_phy_hi, y_log_lo, y_log_hi), /* 2 */ \
		USAGE_PAGE, 0x0d, /* Usage Page: Digitizer */ \
		USAGE, 0x22, /* Usage: Finger */ \
		AAPL_WELLSPRING_PTP_FINGER_COLLECTION_2(x_log_lo, x_log_hi, x_phy_lo, x_phy_hi, y_phy_lo, y_phy_hi, y_log_lo, y_log_hi), /* 3 */ \
		USAGE_PAGE, 0x0d, /* Usage Page: Digitizer */ \
		USAGE, 0x22, /* Usage: Finger */ \
		AAPL_WELLSPRING_PTP_FINGER_COLLECTION_1(x_log_lo, x_log_hi, x_phy_lo, x_phy_hi, y_phy_lo, y_phy_hi, y_log_lo, y_log_hi), /* 4 */ \
		USAGE_PAGE, 0x0d, /* Usage Page: Digitizer */ \
		USAGE, 0x22, /* Usage: Finger */ \
		AAPL_WELLSPRING_PTP_FINGER_COLLECTION_2(x_log_lo, x_log_hi, x_phy_lo, x_phy_hi, y_phy_lo, y_phy_hi, y_log_lo, y_log_hi), /* 5 */ \
		USAGE_PAGE, 0x0d, /* Usage Page: Digitizer */ \
		UNIT_EXPONENT, 0x0c, /* Unit exponent: -4 */ \
		UNIT_2, 0x01, 0x10, /* Time: Second */ \
		PHYSICAL_MAXIMUM_3, 0xff, 0xff, 0x00, 0x00, \
		LOGICAL_MAXIMUM_3, 0xff, 0xff, 0x00, 0x00, \
		USAGE, 0x56, /* Usage: Scan Time */ \
		INPUT, 0x02, /* Input: (Data, Var, Abs) */ \
		USAGE, 0x54, /* Usage: Contact Count */ \
		LOGICAL_MAXIMUM, 0x7f, \
		REPORT_SIZE, 0x08, \
		INPUT, 0x02, /* Input: (Data, Var, Abs) */ \
		USAGE_PAGE, 0x09, /* Usage Page: Button */ \
		USAGE, 0x01, /* Button 1 */ \
		LOGICAL_MAXIMUM, 0x01, \
		REPORT_SIZE, 0x01, \
		INPUT, 0x02, /* Input: (Data, Var, Abs) */ \
		REPORT_COUNT, 0x07, \
		INPUT, 0x03, /* Input: (Const, Var, Abs) */ \
		USAGE_PAGE, 0x0d, /* Usage Page: Digitizer */ \
		REPORT_ID, REPORTID_DEVICE_CAPS, \
		USAGE, 0x55, /* Usage: Maximum Contacts */ \
		USAGE, 0x59, /* Usage: Touchpad Button Type*/ \
		LOGICAL_MINIMUM, 0x00, \
		LOGICAL_MAXIMUM_2, 0xff, 0x00, \
		REPORT_SIZE, 0x08, \
		REPORT_COUNT, 0x02, \
		FEATURE, 0x02, \
		USAGE_PAGE_1, 0x00, 0xff, \
		REPORT_ID, REPORTID_PTPHQA, \
		USAGE, 0xc5, \
		LOGICAL_MINIMUM, 0x00, \
		LOGICAL_MAXIMUM_2, 0xff, 0x00, \
		REPORT_SIZE, 0x08, \
		REPORT_COUNT_2, 0x00, 0x01, \
		FEATURE, 0x02, \
	END_COLLECTION /* End Collection */
