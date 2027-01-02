// ControlPanel.c: Control Panel named-pipe server.

#include <driver.h>
#include <sddl.h>
#include "../common/include/BatteryProtocol.h"
#include "ControlPanel.tmh"

//
// Named pipes exposed to user mode.
// - Control pipe: client connects with "AmtPtpControlPanelUsbUmInterface" (admin-only unless AllowNonAdminAccess != 0).
// - Battery pipe: client connects with "AmtPtpBatteryUsbUmInterface" (interactive users, GET_BATTERY_LEVEL only).
//
#define CONTROLPANEL_PIPE_NAME          L"\\\\.\\pipe\\AmtPtpControlPanelUsbUmInterface"
#define CONTROLPANEL_BATTERY_PIPE_NAME  L"\\\\.\\pipe\\AmtPtpBatteryUsbUmInterface"
#define CONTROLPANEL_PIPE_BUFFER        64
#define CONTROLPANEL_PIPE_IO_TIMEOUT_MS 1000

//
// Command bytes that a client may send.
//
#define CONTROLPANEL_CMD_RELOAD_SETTINGS    0x00
#define CONTROLPANEL_CMD_GET_BATTERY_LEVEL  0x01
// Fires the haptic actuator once. Optionally followed, in the same write, by three bytes:
// the strength in the encoding of the FeedbackClick setting, low byte first (e.g. 17 06 06
// for 0x060617, a medium click). Without them the current FeedbackClick setting is used.
// Actuations are at least 20 ms apart.
#define CONTROLPANEL_CMD_ACTUATE            0x02

// Minimum time between two actuations, in ms (as LinuxMagicForce uses).
#define ACTUATE_MIN_GAP_MS                  20

// SYSTEM, Administrators, the UMDF host (LocalService, User-Mode Drivers): all access.
// Interactive users: read/write, so that an app in the user's session can fire the actuator
// without elevation. This DACL is only applied when the AllowNonAdminAccess setting is
// present and non-zero; otherwise the pipe keeps its default (admin-only) DACL.
#define CONTROLPANEL_PIPE_SDDL L"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;LS)(A;;GA;;;UD)(A;;GRGW;;;IU)"

//
// Response status bytes.
//
#define CONTROLPANEL_STATUS_OK      0x00
#define CONTROLPANEL_STATUS_FAIL    0xFF
#define CONTROLPANEL_STATUS_UNKNOWN 0xFE

//
// Sends the command 0x90 to the device and returns the battery level, charging state, and raw flags.
//
_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpReadBatteryStatus(
	_In_  PDEVICE_CONTEXT DeviceContext,
	_Out_ UCHAR* BatteryLevel,
	_Out_ UCHAR* ChargingState,
	_Out_ UCHAR* RawFlags
)
{
	NTSTATUS                        status;
	WDF_USB_CONTROL_SETUP_PACKET    setupPacket;
	WDF_MEMORY_DESCRIPTOR           memoryDescriptor;
	WDF_REQUEST_SEND_OPTIONS        sendOptions;
	ULONG                           cbTransferred = 0;
	UCHAR                           buffer[128];

	PAGED_CODE();

	*BatteryLevel = 0;
	*ChargingState = AMT_BATTERY_CHARGING_UNKNOWN;
	*RawFlags = 0;

	if (!AmtPtpIsMagicTrackpad2(DeviceContext)) {
		TraceEvents(
			TRACE_LEVEL_INFORMATION,
			TRACE_DEVICE,
			"%!FUNC! Device family has no battery, skipping"
		);
		return STATUS_NOT_SUPPORTED;
	}

	RtlZeroMemory(buffer, sizeof(buffer));

	//
	// Prepare the output buffer
	// descriptor.
	//
	WDF_MEMORY_DESCRIPTOR_INIT_BUFFER(
		&memoryDescriptor,
		buffer,
		sizeof(buffer)
	);

	//
	// Class request, device-to-host,
	// recipient = interface.
	//
	WDF_USB_CONTROL_SETUP_PACKET_INIT(
		&setupPacket,
		BmRequestDeviceToHost,
		BmRequestToInterface,
		1,
		0x0190,
		0
	);
	setupPacket.Packet.bm.Request.Type = BmRequestClass;

	WDF_REQUEST_SEND_OPTIONS_INIT(&sendOptions, WDF_REQUEST_SEND_OPTION_TIMEOUT);
	WDF_REQUEST_SEND_OPTIONS_SET_TIMEOUT(&sendOptions, AMT_PTP_USB_CONTROL_TIMEOUT);

	status = WdfUsbTargetDeviceSendControlTransferSynchronously(
		DeviceContext->UsbDevice,
		WDF_NO_HANDLE,
		&sendOptions,
		&setupPacket,
		&memoryDescriptor,
		&cbTransferred
	);

	if (!NT_SUCCESS(status)) {
		TraceEvents(
			TRACE_LEVEL_ERROR,
			TRACE_DEVICE,
			"%!FUNC! battery control transfer failed %!STATUS!, cbTransferred = %lu",
			status,
			cbTransferred
		);
		return status;
	}

	if (!AmtIsValidBatteryReport(buffer, (size_t)cbTransferred)) {
		TraceEvents(
			TRACE_LEVEL_WARNING,
			TRACE_DEVICE,
			"%!FUNC! invalid battery report (cbTransferred = %lu, id = 0x%02X, level = %u)",
			cbTransferred,
			(UINT)buffer[0],
			(UINT)buffer[2]
		);
		return STATUS_DEVICE_DATA_ERROR;
	}

	//
	// Return the battery level, raw hardware flags, and normalized charging state.
	//
	*BatteryLevel = buffer[2];
	*RawFlags = buffer[1];
	*ChargingState = (UCHAR)AmtParseBatteryChargingState(buffer[1], buffer[2]);

	TraceEvents(
		TRACE_LEVEL_INFORMATION,
		TRACE_DEVICE,
		"%!FUNC! battery level = %u, flags = 0x%02X, chargingState = %u",
		(UINT)*BatteryLevel,
		(UINT)*RawFlags,
		(UINT)*ChargingState
	);

	return STATUS_SUCCESS;
}

//
// Sends the command 0x90 to the device and returns the battery level.
//
_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpReadBatteryLevel(
	_In_  PDEVICE_CONTEXT DeviceContext,
	_Out_ UCHAR* BatteryLevel
)
{
	UCHAR chargingState = AMT_BATTERY_CHARGING_UNKNOWN;
	UCHAR rawFlags = 0;

	return AmtPtpReadBatteryStatus(DeviceContext, BatteryLevel, &chargingState, &rawFlags);
}

// Milliseconds on a precise monotonic clock (GetTickCount64 steps by ~16 ms).
static
ULONGLONG
AmtPtpMilliseconds(VOID)
{
    LARGE_INTEGER counter, frequency;

    QueryPerformanceCounter(&counter);
    QueryPerformanceFrequency(&frequency);
    return (ULONGLONG)(counter.QuadPart / (frequency.QuadPart / 1000));
}

//
// Result of verifying whether the connected pipe client is Administrator or SYSTEM.
//
typedef enum _AMTPTP_PIPE_AUTH_RESULT {
    AmtPtpPipeAuthDenied = 0,
    AmtPtpPipeAuthAllowed,
    AmtPtpPipeAuthRevertFailed
} AMTPTP_PIPE_AUTH_RESULT;

//
// Result of waiting for an overlapped pipe I/O operation or server stop.
//
typedef enum _AMTPTP_PIPE_WAIT_RESULT {
    AmtPtpPipeWaitCompleted = 0,
    AmtPtpPipeWaitTimedOut,
    AmtPtpPipeWaitStoppedOrFailed
} AMTPTP_PIPE_WAIT_RESULT;

//
// Checks whether the connected named-pipe client is an Administrator or SYSTEM.
// Always calls RevertToSelf() before returning if impersonation succeeded.
// If RevertToSelf() fails, returns AmtPtpPipeAuthRevertFailed so the caller
// fails closed and terminates the worker thread immediately.
//
static
AMTPTP_PIPE_AUTH_RESULT
AmtPtpIsPipeClientPrivileged(
    _In_ HANDLE hPipe
)
{
    SID_IDENTIFIER_AUTHORITY ntAuthority = SECURITY_NT_AUTHORITY;
    PSID adminSid = NULL;
    PSID systemSid = NULL;
    BOOL isMember = FALSE;
    AMTPTP_PIPE_AUTH_RESULT authResult = AmtPtpPipeAuthDenied;

    if (!AllocateAndInitializeSid(
            &ntAuthority,
            2,
            SECURITY_BUILTIN_DOMAIN_RID,
            DOMAIN_ALIAS_RID_ADMINS,
            0, 0, 0, 0, 0, 0,
            &adminSid)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
            "%!FUNC! AllocateAndInitializeSid(Admins) failed %lu", GetLastError());
        goto cleanup;
    }

    if (!AllocateAndInitializeSid(
            &ntAuthority,
            1,
            SECURITY_LOCAL_SYSTEM_RID,
            0, 0, 0, 0, 0, 0, 0,
            &systemSid)) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
            "%!FUNC! AllocateAndInitializeSid(System) failed %lu", GetLastError());
        goto cleanup;
    }

    if (!ImpersonateNamedPipeClient(hPipe)) {
        TraceEvents(TRACE_LEVEL_WARNING, TRACE_DEVICE,
            "%!FUNC! ImpersonateNamedPipeClient failed %lu", GetLastError());
        goto cleanup;
    }

    if (CheckTokenMembership(NULL, adminSid, &isMember) && isMember) {
        authResult = AmtPtpPipeAuthAllowed;
    }
    else {
        isMember = FALSE;
        if (CheckTokenMembership(NULL, systemSid, &isMember) && isMember) {
            authResult = AmtPtpPipeAuthAllowed;
        }
    }

    if (!RevertToSelf()) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
            "%!FUNC! RevertToSelf failed %lu; failing closed and terminating pipe worker",
            GetLastError());
        authResult = AmtPtpPipeAuthRevertFailed;
    }

cleanup:
    if (systemSid != NULL) {
        FreeSid(systemSid);
    }
    if (adminSid != NULL) {
        FreeSid(adminSid);
    }

    return authResult;
}

//
// Waits on either the overlapped I/O event or the stop event, up to timeoutMs.
// Returns AmtPtpPipeWaitCompleted if the I/O completed (caller must call
// GetOverlappedResult), AmtPtpPipeWaitTimedOut if the wait timed out, or
// AmtPtpPipeWaitStoppedOrFailed if stop was requested or the wait failed.
// On timeout, stop, or wait failure this function cancels and reaps the pending I/O.
//
static
AMTPTP_PIPE_WAIT_RESULT
AmtPtpWaitForOverlappedIoOrStop(
    _In_  HANDLE          hPipe,
    _In_  PDEVICE_CONTEXT devCtx,
    _In_  LPOVERLAPPED    pov,
    _In_  DWORD           timeoutMs
)
{
    HANDLE waitHandles[2];
    DWORD  waitResult;

    waitHandles[0] = pov->hEvent;
    waitHandles[1] = devCtx->ControlPanelStopEvent;

    waitResult = WaitForMultipleObjects(2, waitHandles, FALSE, timeoutMs);

    if (waitResult == WAIT_OBJECT_0) {
        return AmtPtpPipeWaitCompleted;
    }

    //
    // Stop requested, timed out, or wait failed. Cancel the pending I/O and
    // reap it so the OVERLAPPED is no longer in use before we return.
    //
    if (waitResult == WAIT_TIMEOUT) {
        TraceEvents(TRACE_LEVEL_WARNING, TRACE_DEVICE,
            "%!FUNC! overlapped pipe I/O timed out after %lu ms", timeoutMs);
    }
    else if (waitResult != WAIT_OBJECT_0 + 1) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
            "%!FUNC! WaitForMultipleObjects returned %lu (err=%lu)",
            waitResult, GetLastError());
    }

    CancelIoEx(hPipe, pov);
    {
        DWORD dummy = 0;
        GetOverlappedResult(hPipe, pov, &dummy, TRUE);
    }

    if (waitResult == WAIT_TIMEOUT) {
        return AmtPtpPipeWaitTimedOut;
    }

    return AmtPtpPipeWaitStoppedOrFailed;
}

static
VOID
AmtPtpRunPipeServer(
    _In_ PDEVICE_CONTEXT devCtx,
    _In_ PCWSTR pipeName,
    _In_ BOOLEAN batteryOnly,
    _Inout_ HANDLE volatile* publishedHandle
)
{
    HANDLE          hPipe = INVALID_HANDLE_VALUE;
    HANDLE          ioEvent = NULL;
    OVERLAPPED      ov;
    BOOL            connected;
    UCHAR           request[4] = { 0 };
    UCHAR           response[4] = { 0 };
    DWORD           responseLen = 2;
    UCHAR           drainBuf[1] = { 0 };
    DWORD           bytesRead = 0;
    DWORD           bytesWritten = 0;
    DWORD           drainRead = 0;
    SECURITY_ATTRIBUTES pipeSecurity = { sizeof(SECURITY_ATTRIBUTES), NULL, FALSE };
    ULONGLONG       lastActuate = 0;

    ioEvent = CreateEventW(NULL, TRUE /*manual reset*/, FALSE, NULL);
    if (ioEvent == NULL) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
            "%!FUNC! CreateEventW failed %lu", GetLastError());
        return;
    }

    // The dedicated battery pipe always grants interactive users access (and rejects all
    // commands except GET_BATTERY_LEVEL). The full control pipe stays admin-only unless
    // AllowNonAdminAccess is present and non-zero.
    if (batteryOnly || ReadSettingValue(L"AllowNonAdminAccess", 0) != 0) {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(CONTROLPANEL_PIPE_SDDL, SDDL_REVISION_1,
                &pipeSecurity.lpSecurityDescriptor, NULL)) {
            TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
                "%!FUNC! ConvertStringSecurityDescriptorToSecurityDescriptorW failed %lu, using the default DACL", GetLastError());
            pipeSecurity.lpSecurityDescriptor = NULL;
        }
    }

    hPipe = CreateNamedPipeW(
        pipeName,
        PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
        // Message mode so a request is read as one message: the 1-byte commands
        // (RELOAD_SETTINGS / GET_BATTERY_LEVEL) and the 1- or 4-byte ACTUATE command
        // all complete their read as soon as that single write arrives. Byte mode
        // would make the 4-byte read below block forever for the 1-byte commands.
        PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
        1,
        CONTROLPANEL_PIPE_BUFFER,
        CONTROLPANEL_PIPE_BUFFER,
        0,
        pipeSecurity.lpSecurityDescriptor != NULL ? &pipeSecurity : NULL
    );

    if (hPipe == INVALID_HANDLE_VALUE) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
            "%!FUNC! CreateNamedPipeW failed %lu", GetLastError());
        goto exit_thread;
    }

    //
    // Publish the handle for external readiness inspection.
    // The worker remains the sole owner and will cancel/reap I/O and close it on exit.
    //
    InterlockedExchangePointer(
        (PVOID volatile*)publishedHandle,
        hPipe
    );

    while (InterlockedCompareExchange(&devCtx->ControlPanelPipeRunning, 1, 1) == 1) {

        RtlZeroMemory(request, sizeof(request));
        RtlZeroMemory(response, sizeof(response));
        responseLen = 2;
        bytesRead = 0;
        bytesWritten = 0;

        //
        // Overlapped ConnectNamedPipe.
        //
        RtlZeroMemory(&ov, sizeof(ov));
        ov.hEvent = ioEvent;
        ResetEvent(ioEvent);

        connected = ConnectNamedPipe(hPipe, &ov);
        if (!connected) {
            DWORD err = GetLastError();

            if (err == ERROR_IO_PENDING) {
                if (AmtPtpWaitForOverlappedIoOrStop(hPipe, devCtx, &ov, INFINITE) != AmtPtpPipeWaitCompleted) {
                    break;
                }
                {
                    DWORD dummy = 0;
                    if (!GetOverlappedResult(hPipe, &ov, &dummy, FALSE)) {
                        DWORD ovErr = GetLastError();
                        if (InterlockedCompareExchange(&devCtx->ControlPanelPipeRunning, 0, 0) == 0) {
                            break;
                        }
                        if (ovErr == ERROR_NO_DATA || ovErr == ERROR_BROKEN_PIPE) {
                            DisconnectNamedPipe(hPipe);
                            continue;
                        }
                        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
                            "%!FUNC! ConnectNamedPipe overlapped failed %lu", ovErr);
                        break;
                    }
                }
                connected = TRUE;
            }
            else if (err == ERROR_PIPE_CONNECTED) {
                connected = TRUE;
            }
            else if (err == ERROR_NO_DATA) {
                //
                // Client connected and disconnected before ConnectNamedPipe.
                // Disconnect to recycle the persistent pipe instance.
                //
                DisconnectNamedPipe(hPipe);
                continue;
            }
            else {
                TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
                    "%!FUNC! ConnectNamedPipe failed %lu", err);
                break;
            }
        }

        if (InterlockedCompareExchange(&devCtx->ControlPanelPipeRunning, 0, 0) == 0) {
            DisconnectNamedPipe(hPipe);
            break;
        }

        //
        // Overlapped read of one request message: the command byte and, for ACTUATE,
        // its optional three strength bytes. Message mode completes the read as soon as
        // the client's single write arrives, whether it is 1 byte (legacy commands) or
        // 4 bytes (ACTUATE with an explicit strength).
        //
        RtlZeroMemory(&ov, sizeof(ov));
        ov.hEvent = ioEvent;
        ResetEvent(ioEvent);

        if (!ReadFile(hPipe, request, sizeof(request), &bytesRead, &ov)) {
            DWORD err = GetLastError();

            if (err == ERROR_IO_PENDING) {
                AMTPTP_PIPE_WAIT_RESULT waitRes = AmtPtpWaitForOverlappedIoOrStop(
                    hPipe, devCtx, &ov, CONTROLPANEL_PIPE_IO_TIMEOUT_MS);
                if (waitRes == AmtPtpPipeWaitStoppedOrFailed) {
                    DisconnectNamedPipe(hPipe);
                    break;
                }
                if (waitRes == AmtPtpPipeWaitTimedOut ||
                    !GetOverlappedResult(hPipe, &ov, &bytesRead, FALSE)) {
                    goto disconnect_pipe;
                }
            }
            else {
                goto disconnect_pipe;
            }
        }

        if (bytesRead < 1) {
            goto disconnect_pipe;
        }

        //
        // Dispatch the command. The battery-only pipe strictly rejects everything
        // except CONTROLPANEL_CMD_GET_BATTERY_LEVEL.
        //
        if (batteryOnly && request[0] != CONTROLPANEL_CMD_GET_BATTERY_LEVEL) {
            response[0] = CONTROLPANEL_STATUS_UNKNOWN;
            response[1] = 0;
        }
        else switch (request[0]) {
        case CONTROLPANEL_CMD_RELOAD_SETTINGS:
        {
            AMTPTP_PIPE_AUTH_RESULT authResult = AmtPtpIsPipeClientPrivileged(hPipe);
            if (authResult == AmtPtpPipeAuthRevertFailed) {
                InterlockedExchange(&devCtx->ControlPanelPipeRunning, 0);
                if (devCtx->ControlPanelStopEvent != NULL) {
                    SetEvent(devCtx->ControlPanelStopEvent);
                }
                goto exit_thread;
            }
            if (authResult != AmtPtpPipeAuthAllowed) {
                TraceEvents(TRACE_LEVEL_WARNING, TRACE_DEVICE,
                    "%!FUNC! rejected unprivileged RELOAD_SETTINGS request");
                response[0] = CONTROLPANEL_STATUS_FAIL;
                response[1] = 0;
            }
            else {
                PTP_SETTINGS settings;
                NTSTATUS st;

                st = AmtPtpLoadSettings(devCtx, FALSE);
                if (NT_SUCCESS(st)) {
                    AmtPtpGetSettings(devCtx, &settings);
                    if (!settings.ThreeFingerDrag) {
                        AmtPtpResetThreeFingerDrag(devCtx);
                    }
                    st = AmtPtpApplyHapticFeedback(devCtx);
                    if (st == STATUS_NOT_SUPPORTED) {
                        // Non-MT2 USB touchpads do not support haptics; non-haptic
                        // settings were already reloaded via AmtPtpLoadSettings.
                        st = STATUS_SUCCESS;
                    }
                }

                response[0] = NT_SUCCESS(st)
                    ? CONTROLPANEL_STATUS_OK
                    : CONTROLPANEL_STATUS_FAIL;
                response[1] = 0;
            }
            break;
        }
        case CONTROLPANEL_CMD_GET_BATTERY_LEVEL:
        {
            BOOLEAN extendedBattery = (bytesRead >= 2 && request[1] == AMT_BATTERY_PIPE_VERSION_1) ? TRUE : FALSE;
            if (extendedBattery) {
                responseLen = 4;
            }
            if (!batteryOnly) {
                AMTPTP_PIPE_AUTH_RESULT authResult = AmtPtpIsPipeClientPrivileged(hPipe);
                if (authResult == AmtPtpPipeAuthRevertFailed) {
                    InterlockedExchange(&devCtx->ControlPanelPipeRunning, 0);
                    if (devCtx->ControlPanelStopEvent != NULL) {
                        SetEvent(devCtx->ControlPanelStopEvent);
                    }
                    goto exit_thread;
                }
                if (authResult != AmtPtpPipeAuthAllowed) {
                    TraceEvents(TRACE_LEVEL_WARNING, TRACE_DEVICE,
                        "%!FUNC! rejected unprivileged GET_BATTERY_LEVEL request");
                    response[0] = CONTROLPANEL_STATUS_FAIL;
                    response[1] = 0;
                    response[2] = 0;
                    response[3] = 0;
                    break;
                }
            }
            {
                UCHAR    level = 0;
                UCHAR    chargingState = AMT_BATTERY_CHARGING_UNKNOWN;
                UCHAR    rawFlags = 0;
                NTSTATUS st = AmtPtpReadBatteryStatus(devCtx, &level, &chargingState, &rawFlags);

                if (NT_SUCCESS(st)) {
                    response[0] = CONTROLPANEL_STATUS_OK;
                    response[1] = level;
                    if (extendedBattery) {
                        response[2] = chargingState;
                        response[3] = rawFlags;
                    }
                } else {
                    response[0] = CONTROLPANEL_STATUS_FAIL;
                    response[1] = 0;
                    response[2] = 0;
                    response[3] = 0;
                }
            }
            break;
        }
        case CONTROLPANEL_CMD_ACTUATE:
        {
            // One request at a time is served, so the gap needs no lock.
            ULONG       feedback;
            ULONGLONG   elapsed = AmtPtpMilliseconds() - lastActuate;
            NTSTATUS    st;

            if (bytesRead == 4) {
                feedback = (ULONG)request[1] | ((ULONG)request[2] << 8) | ((ULONG)request[3] << 16);
            } else {
                PTP_SETTINGS settings;

                AmtPtpGetSettings(devCtx, &settings);
                feedback = settings.FeedbackClick;
            }

            if (elapsed < ACTUATE_MIN_GAP_MS) {
                Sleep((DWORD)(ACTUATE_MIN_GAP_MS - elapsed));
            }
            lastActuate = AmtPtpMilliseconds();
            st = AmtPtpActuate(devCtx, feedback);

            response[0] = NT_SUCCESS(st)
                ? CONTROLPANEL_STATUS_OK
                : CONTROLPANEL_STATUS_FAIL;
            response[1] = 0;
            break;
        }
        default:
            response[0] = CONTROLPANEL_STATUS_UNKNOWN;
            response[1] = 0;
            break;
        }

        //
        // Overlapped write of the response message (2 bytes legacy, 4 bytes v1 battery).
        //
        RtlZeroMemory(&ov, sizeof(ov));
        ov.hEvent = ioEvent;
        ResetEvent(ioEvent);

        if (!WriteFile(hPipe, response, responseLen, &bytesWritten, &ov)) {
            DWORD err = GetLastError();

            if (err == ERROR_IO_PENDING) {
                AMTPTP_PIPE_WAIT_RESULT waitRes = AmtPtpWaitForOverlappedIoOrStop(
                    hPipe, devCtx, &ov, CONTROLPANEL_PIPE_IO_TIMEOUT_MS);
                if (waitRes == AmtPtpPipeWaitStoppedOrFailed) {
                    DisconnectNamedPipe(hPipe);
                    break;
                }
                if (waitRes == AmtPtpPipeWaitTimedOut ||
                    !GetOverlappedResult(hPipe, &ov, &bytesWritten, FALSE)) {
                    goto disconnect_pipe;
                }
            }
            else {
                // Best-effort; skip drain and disconnect.
                goto disconnect_pipe;
            }
        }

        //
        // Bounded wait for the client to read the response and close its handle
        // before DisconnectNamedPipe purges the pipe buffer. Avoids both blocking
        // FlushFileBuffers DoS and racing DisconnectNamedPipe against clients.
        //
        RtlZeroMemory(&ov, sizeof(ov));
        ov.hEvent = ioEvent;
        ResetEvent(ioEvent);
        drainRead = 0;

        if (!ReadFile(hPipe, drainBuf, sizeof(drainBuf), &drainRead, &ov)) {
            DWORD err = GetLastError();

            if (err == ERROR_IO_PENDING) {
                AMTPTP_PIPE_WAIT_RESULT waitRes = AmtPtpWaitForOverlappedIoOrStop(
                    hPipe, devCtx, &ov, CONTROLPANEL_PIPE_IO_TIMEOUT_MS);
                if (waitRes == AmtPtpPipeWaitStoppedOrFailed) {
                    DisconnectNamedPipe(hPipe);
                    break;
                }
                if (waitRes == AmtPtpPipeWaitCompleted) {
                    GetOverlappedResult(hPipe, &ov, &drainRead, FALSE);
                }
            }
        }

disconnect_pipe:
        DisconnectNamedPipe(hPipe);
    }

exit_thread:
    //
    // Worker is the sole owner of hPipe. Clear the published pointer
    // and close it here so the stop routine never races with us.
    //
    InterlockedExchangePointer(
        (PVOID volatile*)publishedHandle,
        NULL
    );

    if (hPipe != INVALID_HANDLE_VALUE) {
        CloseHandle(hPipe);
        hPipe = INVALID_HANDLE_VALUE;
    }

    CloseHandle(ioEvent);
    if (pipeSecurity.lpSecurityDescriptor != NULL) {
        LocalFree(pipeSecurity.lpSecurityDescriptor);
    }
}

static
DWORD
WINAPI
AmtPtpControlPanelPipeThread(
    _In_ LPVOID Context
)
{
    PDEVICE_CONTEXT devCtx = (PDEVICE_CONTEXT)Context;
    AmtPtpRunPipeServer(devCtx, CONTROLPANEL_PIPE_NAME, FALSE, &devCtx->ControlPanelPipeHandle);
    return 0;
}

static
DWORD
WINAPI
AmtPtpBatteryPipeThread(
    _In_ LPVOID Context
)
{
    PDEVICE_CONTEXT devCtx = (PDEVICE_CONTEXT)Context;
    AmtPtpRunPipeServer(devCtx, CONTROLPANEL_BATTERY_PIPE_NAME, TRUE, &devCtx->BatteryPipeHandle);
    return 0;
}

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS
AmtPtpControlPanelPipeStart(
    _In_ PDEVICE_CONTEXT DeviceContext
)
{
    PAGED_CODE();

    if (DeviceContext->ControlPanelPipeThread != NULL) {
        return STATUS_SUCCESS;
    }

    DeviceContext->ControlPanelPipeHandle = NULL;
    DeviceContext->BatteryPipeHandle = NULL;
    DeviceContext->BatteryPipeThread = NULL;

    //
    // Manual-reset event: once stop is requested, every waiter wakes.
    //
    DeviceContext->ControlPanelStopEvent = CreateEventW(NULL, TRUE, FALSE, NULL);
    if (DeviceContext->ControlPanelStopEvent == NULL) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
            "%!FUNC! CreateEventW failed %lu", GetLastError());
        return STATUS_INSUFFICIENT_RESOURCES;
    }

    InterlockedExchange(&DeviceContext->ControlPanelPipeRunning, 1);

    DeviceContext->ControlPanelPipeThread = CreateThread(
        NULL,
        0,
        AmtPtpControlPanelPipeThread,
        DeviceContext,
        0,
        NULL
    );

    if (DeviceContext->ControlPanelPipeThread == NULL) {
        InterlockedExchange(&DeviceContext->ControlPanelPipeRunning, 0);
        CloseHandle(DeviceContext->ControlPanelStopEvent);
        DeviceContext->ControlPanelStopEvent = NULL;

        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
            "%!FUNC! CreateThread failed %lu", GetLastError());
        return STATUS_INSUFFICIENT_RESOURCES;
    }

    // Start the read-only battery pipe server for unprivileged callers.
    DeviceContext->BatteryPipeThread = CreateThread(
        NULL,
        0,
        AmtPtpBatteryPipeThread,
        DeviceContext,
        0,
        NULL
    );

    if (DeviceContext->BatteryPipeThread == NULL) {
        TraceEvents(TRACE_LEVEL_WARNING, TRACE_DEVICE,
            "%!FUNC! CreateThread (battery pipe) failed %lu, continuing without it", GetLastError());
    }

    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE,
        "%!FUNC! control panel pipe server started");

    return STATUS_SUCCESS;
}

_IRQL_requires_(PASSIVE_LEVEL)
VOID
AmtPtpControlPanelPipeStop(
    _In_ PDEVICE_CONTEXT DeviceContext
)
{
    HANDLE hThread;

    PAGED_CODE();

    if (DeviceContext->ControlPanelPipeThread == NULL && DeviceContext->BatteryPipeThread == NULL) {
        return;
    }

    //
    // 1. Tell the workers we are stopping.
    //
    InterlockedExchange(&DeviceContext->ControlPanelPipeRunning, 0);

    //
    // 2. Wake the workers out of any overlapped wait.
    //
    if (DeviceContext->ControlPanelStopEvent != NULL) {
        SetEvent(DeviceContext->ControlPanelStopEvent);
    }

    //
    // 3. Now it is safe to wait indefinitely: the stop event guarantees
    //    each worker cancels and reaps its own overlapped I/O before closing
    //    its pipe handle.
    //
    if (DeviceContext->ControlPanelPipeThread != NULL) {
        hThread = DeviceContext->ControlPanelPipeThread;
        WaitForSingleObject(hThread, INFINITE);
        CloseHandle(hThread);
        DeviceContext->ControlPanelPipeThread = NULL;
    }

    if (DeviceContext->BatteryPipeThread != NULL) {
        hThread = DeviceContext->BatteryPipeThread;
        WaitForSingleObject(hThread, INFINITE);
        CloseHandle(hThread);
        DeviceContext->BatteryPipeThread = NULL;
    }

    if (DeviceContext->ControlPanelStopEvent != NULL) {
        CloseHandle(DeviceContext->ControlPanelStopEvent);
        DeviceContext->ControlPanelStopEvent = NULL;
    }

    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE,
        "%!FUNC! control panel pipe server stopped");
}
