#pragma once

#include "WellspringCommon.h"

/* X Logical Max: 9465 (0x24f9), X Physical Max: 1050 (0x041a),
   Y Physical Max: 810 (0x032a), Y Logical Max: 6735 (0x1a4f) */
#define AAPL_WELLSPRING_5_PTP_TLC \
	AAPL_WELLSPRING_PTP_TLC(0xf9, 0x24, 0x1a, 0x04, 0x2a, 0x03, 0x4f, 0x1a)
