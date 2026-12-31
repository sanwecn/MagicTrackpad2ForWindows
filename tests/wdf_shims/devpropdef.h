// Minimal devpropdef.h shim for host-side testing of AmtPtpHidFilter/Battery.c.
#pragma once

#include <stdint.h>

typedef struct _GUID {
    uint32_t Data1;
    uint16_t Data2;
    uint16_t Data3;
    uint8_t Data4[8];
} GUID;

typedef struct _DEVPROPKEY {
    GUID fmtid;
    uint32_t pid;
} DEVPROPKEY, *PDEVPROPKEY;

typedef uint32_t DEVPROPTYPE;

#define DEVPROP_TYPE_BYTE 0x00000003
#define LOCALE_NEUTRAL    0x00000000
