// MonotonicClock.h: Shared monotonic millisecond clock for AmtPtpDeviceUsbUm
#pragma once

#ifdef _MSC_VER
#define AMTPTP_CLOCK_INLINE static __inline
#else
#define AMTPTP_CLOCK_INLINE static inline
#endif

// Returns milliseconds on a monotonic clock using QueryPerformanceCounter,
// falling back to GetTickCount64 if the frequency query fails or is < 1000 Hz
// (preventing integer divide-by-zero).
AMTPTP_CLOCK_INLINE ULONGLONG
AmtPtpGetMonotonicMs(VOID)
{
	LARGE_INTEGER counter, frequency;
	if (QueryPerformanceFrequency(&frequency) && frequency.QuadPart >= 1000) {
		QueryPerformanceCounter(&counter);
		return (ULONGLONG)(counter.QuadPart / (frequency.QuadPart / 1000));
	}
	return GetTickCount64();
}
