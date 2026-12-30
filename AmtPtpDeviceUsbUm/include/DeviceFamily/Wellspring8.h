#pragma once

#include "WellspringCommon.h"

/* X Logical Max: 9760 (0x2620), X Physical Max: 1045 (0x0415),
   Y Physical Max: 750 (0x02ee), Y Logical Max: 6750 (0x1a5e) */
#define AAPL_WELLSPRING_8_PTP_TLC \
	AAPL_WELLSPRING_PTP_TLC(0x20, 0x26, 0x15, 0x04, 0xee, 0x02, 0x5e, 0x1a)
