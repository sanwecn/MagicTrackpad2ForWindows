// win_compat.h: Minimal portable Windows/WDK type and SAL shims for host-side protocol tests.
// Allows compiling common/include/* and driver metadata headers under GCC, Clang, and MSVC.
#pragma once

#include <stddef.h>
#include <stdint.h>

#if !defined(_MSC_VER)
#ifndef __inline
#define __inline inline
#endif
#ifndef __declspec
#define __declspec(x)
#endif
#endif

typedef uint8_t  UCHAR, *PUCHAR;
typedef uint8_t  BYTE, *PBYTE;
typedef uint8_t  UINT8, *PUINT8;
typedef int16_t  SHORT, *PSHORT;
typedef uint16_t USHORT, *PUSHORT;
typedef uint16_t UINT16, *PUINT16;
typedef int32_t  INT, *PINT;
typedef uint32_t UINT, *PUINT;
typedef uint32_t UINT32, *PUINT32;
typedef int32_t  LONG, *PLONG;
typedef uint32_t ULONG, *PULONG;
typedef uint8_t  BOOLEAN, *PBOOLEAN;
typedef void     VOID, *PVOID;
typedef size_t   SIZE_T;

#ifndef TRUE
#define TRUE 1
#endif

#ifndef FALSE
#define FALSE 0
#endif

#ifndef C_ASSERT
#define C_ASSERT(expr) _Static_assert((expr), #expr)
#endif

// SAL annotations (no-ops for host-side unit tests)
#ifndef _In_
#define _In_
#endif
#ifndef _Out_
#define _Out_
#endif
#ifndef _Out_opt_
#define _Out_opt_
#endif
#ifndef _Inout_
#define _Inout_
#endif
#ifndef _Inout_opt_
#define _Inout_opt_
#endif
#ifndef _In_reads_
#define _In_reads_(n)
#endif
