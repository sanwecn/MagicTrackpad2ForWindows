// PtpSettingsDefaults.h: Single source of truth for driver registry setting defaults
#pragma once

#include "../ThreeFingerDrag.h"

#define PTP_DEFAULT_BUTTON_DISABLED         0UL
#define PTP_DEFAULT_STOP_PRESSURE           0xffffffffUL
#define PTP_DEFAULT_STOP_SIZE               0xffffffffUL
#define PTP_DEFAULT_IGNORE_BUTTON_FINGER    0UL
#define PTP_DEFAULT_IGNORE_NEAR_FINGERS     1UL
#define PTP_DEFAULT_PALM_REJECTION          0UL
#define PTP_DEFAULT_INVERT_MOVEMENT         0UL
#define PTP_DEFAULT_FEEDBACK_CLICK          0x08081EUL
#define PTP_DEFAULT_FEEDBACK_RELEASE        0x020218UL
#define PTP_DEFAULT_THREE_FINGER_DRAG       0UL
#define PTP_DEFAULT_THREE_FINGER_DRAG_DELAY TFD_DEFAULT_RELEASE_DELAY_MS
