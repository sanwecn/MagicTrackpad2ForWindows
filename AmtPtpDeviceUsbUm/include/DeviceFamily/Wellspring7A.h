#pragma once

#include "WellspringCommon.h"

/* MacBookPro 11,1:
   X Logical Max: 10030 (0x272e), X Physical Max: 1064 (0x0428),
   Y Physical Max: 773 (0x0305), Y Logical Max: 6880 (0x1ae0) */
#define AAPL_WELLSPRING_7A_PTP_TLC \
	AAPL_WELLSPRING_PTP_TLC(0x2e, 0x27, 0x28, 0x04, 0x05, 0x03, 0xe0, 0x1a)
