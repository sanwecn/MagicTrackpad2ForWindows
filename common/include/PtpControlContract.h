// PtpControlContract.h: Shared control-plane IPC contract constants for
// AmtPtpDeviceUsbUm (USB UMDF) and AmtPtpHidFilter (Bluetooth KMDF).
//
// Single source of truth for USB named-pipe endpoints, command opcodes,
// 2-byte response status codes, and the cross-driver minimum haptic actuation
// interval. Keep aligned with AmtPtpControlPanel.Shared/DeviceIpcClient.cs
// (verified by tools/check_protocol_contracts.py).

#pragma once

//
// USB UMDF named pipes exposed to user mode.
// - Control pipe: client connects with "AmtPtpControlPanelUsbUmInterface"
//   (admin-only unless AllowNonAdminAccess != 0).
// - Battery pipe: client connects with "AmtPtpBatteryUsbUmInterface"
//   (interactive users, GET_BATTERY_LEVEL only).
//
#define CONTROLPANEL_PIPE_NAME              L"\\\\.\\pipe\\AmtPtpControlPanelUsbUmInterface"
#define CONTROLPANEL_BATTERY_PIPE_NAME      L"\\\\.\\pipe\\AmtPtpBatteryUsbUmInterface"
#define CONTROLPANEL_PIPE_BUFFER            64
#define CONTROLPANEL_PIPE_IO_TIMEOUT_MS     1000

//
// USB named-pipe command bytes that a client may send.
// Must stay aligned with UsbPipeClient.Cmd* in DeviceIpcClient.cs.
//
#define CONTROLPANEL_CMD_RELOAD_SETTINGS    0x00
#define CONTROLPANEL_CMD_GET_BATTERY_LEVEL  0x01
// Fires the haptic actuator once. Optionally followed, in the same write, by three bytes:
// the strength in the encoding of the FeedbackClick setting, low byte first (e.g. 17 06 06
// for 0x060617, a medium click). Without them the current FeedbackClick setting is used.
// Actuations are at least ACTUATE_MIN_GAP_MS ms apart.
#define CONTROLPANEL_CMD_ACTUATE            0x02

//
// USB named-pipe response status bytes (byte 0 of the 2-byte response frame).
// Must stay aligned with UsbPipeClient.Status* in DeviceIpcClient.cs.
//
#define CONTROLPANEL_STATUS_OK              0x00
#define CONTROLPANEL_STATUS_FAIL            0xFF
#define CONTROLPANEL_STATUS_UNKNOWN         0xFE

//
// Minimum time between two haptic actuations (shared by USB and Bluetooth drivers,
// matching LinuxMagicForce).
//
#define ACTUATE_MIN_GAP_MS                  20
#define ACTUATE_MIN_GAP_100NS               ((unsigned long long)ACTUATE_MIN_GAP_MS * 10000ULL)
