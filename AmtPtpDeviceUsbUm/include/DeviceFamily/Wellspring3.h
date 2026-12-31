#pragma once

#include "WellspringCommon.h"

/* X Logical Max: 9626 (0x259a), X Physical Max: 1050 (0x041a),
   Y Physical Max: 760 (0x02f8), Y Logical Max: 6775 (0x1a77) */
#define AAPL_WELLSPRING_3_PTP_TLC \
	AAPL_WELLSPRING_PTP_TLC(0x9a, 0x25, 0x1a, 0x04, 0xf8, 0x02, 0x77, 0x1a)
