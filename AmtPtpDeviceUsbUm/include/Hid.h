// Hid.h: Device-related HID definitions
#pragma once

#include <hidport.h>

#include <AppleDefinition.h>
#include <HidCommon.h>
#include <WindowsHidCommon.h>
#include <MagicTrackpad2Descriptor.h>
#include <PtpProtocol.h>

typedef UCHAR HID_REPORT_DESCRIPTOR, *PHID_REPORT_DESCRIPTOR;

#define DEVICE_VERSION 0x01
