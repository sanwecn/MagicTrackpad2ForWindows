// PtpSettings.h: Shared registry setting names and default values for both
// AmtPtpDeviceUsbUm (USB UMDF) and AmtPtpHidFilter (Bluetooth KMDF).
//
// Single source of truth for the 11 touchpad registry settings stored under
// each driver's Parameters registry key. Keep aligned with
// AmtPtpControlPanel.WinUI3/SettingsService.cs (verified by
// tools/check_protocol_contracts.py).

#pragma once

#include "../ThreeFingerDrag.h"

//
// Registry value names (under the driver's Parameters key).
//
#define PTP_SETTING_BUTTON_DISABLED                  L"ButtonDisabled"
#define PTP_SETTING_STOP_PRESSURE                    L"StopPressure"
#define PTP_SETTING_STOP_SIZE                        L"StopSize"
#define PTP_SETTING_IGNORE_BUTTON_FINGER             L"IgnoreButtonFinger"
#define PTP_SETTING_IGNORE_NEAR_FINGERS              L"IgnoreNearFingers"
#define PTP_SETTING_PALM_REJECTION                   L"PalmRejection"
#define PTP_SETTING_INVERT_MOVEMENT                  L"InvertMovement"
#define PTP_SETTING_FEEDBACK_CLICK                   L"FeedbackClick"
#define PTP_SETTING_FEEDBACK_RELEASE                 L"FeedbackRelease"
#define PTP_SETTING_THREE_FINGER_DRAG                L"ThreeFingerDrag"
#define PTP_SETTING_THREE_FINGER_DRAG_RELEASE_DELAY_MS L"ThreeFingerDragReleaseDelayMs"

//
// Default fallback values when a registry value is absent or unreadable.
//
#define PTP_DEFAULT_BUTTON_DISABLED                  0UL
#define PTP_DEFAULT_STOP_PRESSURE                    0xffffffffUL
#define PTP_DEFAULT_STOP_SIZE                        0xffffffffUL
#define PTP_DEFAULT_IGNORE_BUTTON_FINGER             0UL
#define PTP_DEFAULT_IGNORE_NEAR_FINGERS              1UL
#define PTP_DEFAULT_PALM_REJECTION                   0UL
#define PTP_DEFAULT_INVERT_MOVEMENT                  0UL
#define PTP_DEFAULT_FEEDBACK_CLICK                   0x08081EUL
#define PTP_DEFAULT_FEEDBACK_RELEASE                 0x020218UL
#define PTP_DEFAULT_THREE_FINGER_DRAG                0UL
#define PTP_DEFAULT_THREE_FINGER_DRAG_DELAY          TFD_DEFAULT_RELEASE_DELAY_MS
