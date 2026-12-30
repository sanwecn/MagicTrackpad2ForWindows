#pragma once

#include "WellspringCommon.h"

/* X Logical Max: 9760 (0x2620), X Physical Max: 1067 (0x042b),
   Y Physical Max: 762 (0x02fa), Y Logical Max: 6750 (0x1a5e) */
#define AAPL_WELLSPRING_6_PTP_TLC \
	AAPL_WELLSPRING_PTP_TLC(0x20, 0x26, 0x2b, 0x04, 0xfa, 0x02, 0x5e, 0x1a)
