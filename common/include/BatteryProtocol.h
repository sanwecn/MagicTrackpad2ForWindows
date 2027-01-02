// BatteryProtocol.h: Shared Magic Trackpad 2 battery report parsing and IPC contract constants.

#pragma once

#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif

#ifndef _In_
#define _In_
#endif
#ifndef _Out_
#define _Out_
#endif
#ifndef _In_reads_bytes_
#define _In_reads_bytes_(size)
#endif

// HID report ID for Magic Trackpad 2 battery telemetry ([0x90, flags, percent]).
#define AMT_BATTERY_REPORT_ID               0x90

// Backward-compatible IPC extension versions.
#define AMT_BATTERY_IOCTL_VERSION_1         1
#define AMT_BATTERY_PIPE_VERSION_1          1

// Normalized hardware charging states shared between C drivers and C# Control Panel.
#define AMT_BATTERY_CHARGING_UNKNOWN        0
#define AMT_BATTERY_CHARGING_DISCHARGING    1
#define AMT_BATTERY_CHARGING_CHARGING       2
#define AMT_BATTERY_CHARGING_CHARGED        3

typedef enum _AMT_BATTERY_CHARGING_STATE {
    AmtBatteryChargingUnknown     = AMT_BATTERY_CHARGING_UNKNOWN,
    AmtBatteryChargingDischarging = AMT_BATTERY_CHARGING_DISCHARGING,
    AmtBatteryChargingCharging    = AMT_BATTERY_CHARGING_CHARGING,
    AmtBatteryChargingCharged     = AMT_BATTERY_CHARGING_CHARGED
} AMT_BATTERY_CHARGING_STATE;

// Observed Magic Trackpad 2 report[1] bit flags. Unrecognized upper bits safely
// degrade to AmtBatteryChargingUnknown while RawFlags preserves the hardware byte.
#define AMT_BATTERY_FLAG_CHARGING           0x01
#define AMT_BATTERY_FLAG_CHARGED            0x02
#define AMT_BATTERY_FLAG_KNOWN_MASK         (AMT_BATTERY_FLAG_CHARGING | AMT_BATTERY_FLAG_CHARGED)

// Extended 8-byte output payload for IOCTL_PTPFILTER_GET_BATTERY when OutputBufferLength >= 8.
// Legacy clients passing a 4-byte ULONG buffer receive only the 4-byte Level field.
typedef struct _AMT_BATTERY_INFO_V1 {
    ULONG Level;
    UCHAR ChargingState;
    UCHAR RawFlags;
    UCHAR Version;
    UCHAR Reserved;
} AMT_BATTERY_INFO_V1, *PAMT_BATTERY_INFO_V1;

// 64-bit atomic BATTERY_CONTEXT.Cached bit layout:
//   bits  0..7 : Level (Report[2], 0..100)
//   bits  8..15: RawFlags (Report[1])
//   bits 16..47: 32-bit SampleEpoch
//   bit  48    : HasChargingFlags (1)
#define AMT_BATTERY_CACHE_HAS_FLAGS_BIT     ((ULONGLONG)1ULL << 48)

static __inline BOOLEAN
AmtIsValidBatteryReport(
    _In_reads_bytes_(Length) const UCHAR* Buffer,
    _In_ size_t Length
)
{
    return (Buffer != NULL &&
            Length >= 3 &&
            Buffer[0] == AMT_BATTERY_REPORT_ID &&
            Buffer[2] <= 100) ? TRUE : FALSE;
}

static __inline AMT_BATTERY_CHARGING_STATE
AmtParseBatteryChargingState(
    _In_ UCHAR RawFlags,
    _In_ UCHAR Level
)
{
    if ((RawFlags & (UCHAR)(~AMT_BATTERY_FLAG_KNOWN_MASK)) != 0) {
        return AmtBatteryChargingUnknown;
    }

    switch (RawFlags) {
    case 0x00:
        return AmtBatteryChargingDischarging;
    case AMT_BATTERY_FLAG_CHARGING:
        return AmtBatteryChargingCharging;
    case AMT_BATTERY_FLAG_CHARGED:
        return AmtBatteryChargingCharged;
    case (AMT_BATTERY_FLAG_CHARGING | AMT_BATTERY_FLAG_CHARGED):
        return (Level >= 100) ? AmtBatteryChargingCharged : AmtBatteryChargingCharging;
    default:
        return AmtBatteryChargingUnknown;
    }
}

static __inline LONGLONG
AmtPackBatteryCache(
    _In_ LONG Epoch,
    _In_ UCHAR Level,
    _In_ UCHAR RawFlags
)
{
    ULONGLONG packed =
        ((ULONGLONG)(ULONG)Epoch << 16) |
        ((ULONGLONG)RawFlags << 8) |
        (ULONGLONG)Level |
        AMT_BATTERY_CACHE_HAS_FLAGS_BIT;
    return (LONGLONG)packed;
}

static __inline BOOLEAN
AmtUnpackBatteryCache(
    _In_ LONGLONG Sample,
    _In_ LONG CurrentEpoch,
    _Out_ UCHAR* Level,
    _Out_ UCHAR* RawFlags,
    _Out_ BOOLEAN* HasChargingFlags
)
{
    ULONGLONG raw = (ULONGLONG)Sample;
    ULONG sampleEpoch;

    if ((CurrentEpoch & 1) == 0) {
        return FALSE;
    }

    if ((raw & AMT_BATTERY_CACHE_HAS_FLAGS_BIT) != 0) {
        sampleEpoch = (ULONG)((raw >> 16) & 0xFFFFFFFFULL);
        if (sampleEpoch != (ULONG)CurrentEpoch) {
            return FALSE;
        }
        *Level = (UCHAR)(raw & 0xFFULL);
        *RawFlags = (UCHAR)((raw >> 8) & 0xFFULL);
        *HasChargingFlags = TRUE;
        return TRUE;
    }

    return FALSE;
}

static __inline BOOLEAN
AmtBatteryNeedsPublish(
    _In_ LONGLONG PublishedSample,
    _In_ LONG CurrentEpoch,
    _In_ UCHAR Level
)
{
    ULONGLONG raw = (ULONGLONG)PublishedSample;
    ULONG publishedEpoch;
    UCHAR publishedLevel;

    if ((raw & AMT_BATTERY_CACHE_HAS_FLAGS_BIT) == 0) {
        return TRUE;
    }

    publishedEpoch = (ULONG)((raw >> 16) & 0xFFFFFFFFULL);
    publishedLevel = (UCHAR)(raw & 0xFFULL);
    return (publishedEpoch != (ULONG)CurrentEpoch || publishedLevel != Level) ? TRUE : FALSE;
}

#ifdef __cplusplus
}
#endif
