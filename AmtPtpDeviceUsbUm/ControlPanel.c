// ControlPanel.c: Control Panel named-pipe server.

#include <driver.h>
#include <PtpControlContract.h>
#include <sddl.h>
#include "ControlPanel.tmh"

// SYSTEM, Administrators, the UMDF host (LocalService, User-Mode Drivers): all access.
// Interactive users: read/write, so that an app in the user's session can fire the actuator
// without elevation. This DACL is only applied when the AllowNonAdminAccess setting is
// present and non-zero; otherwise the pipe keeps its default (admin-only) DACL.
#define CONTROLPANEL_PIPE_SDDL L"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;LS)(A;;GA;;;UD)(A;;GRGW;;;IU)"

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
	NTSTATUS                        status;
	WDF_USB_CONTROL_SETUP_PACKET    setupPacket;
	WDF_MEMORY_DESCRIPTOR           memoryDescriptor;
	WDF_REQUEST_SEND_OPTIONS        sendOptions;
	ULONG                           cbTransferred = 0;
	UCHAR                           buffer[128];

	PAGED_CODE();

	*BatteryLevel = 0;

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

	if (cbTransferred < 3) {
		TraceEvents(
			TRACE_LEVEL_WARNING,
			TRACE_DEVICE,
			"%!FUNC! battery control transfer returned less than 3 bytes"
		);
		return STATUS_DEVICE_DATA_ERROR;
	}

	//
	// Return the battery level.
	//
	*BatteryLevel = buffer[2];

	TraceEvents(
		TRACE_LEVEL_INFORMATION,
		TRACE_DEVICE,
		"%!FUNC! battery level = %u",
		(UINT)*BatteryLevel
	);

	return STATUS_SUCCESS;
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

//
// Result of an overlapped pipe I/O primitive.
//
typedef enum _AMTPTP_PIPE_IO_STATUS {
    AmtPtpPipeIoOk = 0,
    AmtPtpPipeIoClientDisconnected,
    AmtPtpPipeIoStopOrFatal
} AMTPTP_PIPE_IO_STATUS;

//
// Result of dispatching a pipe command.
//
typedef enum _AMTPTP_PIPE_COMMAND_RESULT {
    AmtPtpPipeCommandHandled = 0,
    AmtPtpPipeCommandAbortWorker
} AMTPTP_PIPE_COMMAND_RESULT;

static
VOID
AmtPtpInitOverlapped(
    _Out_ LPOVERLAPPED Overlapped,
    _In_  HANDLE       IoEvent
)
{
    RtlZeroMemory(Overlapped, sizeof(*Overlapped));
    Overlapped->hEvent = IoEvent;
    ResetEvent(IoEvent);
}

static
AMTPTP_PIPE_IO_STATUS
AmtPtpPipeCompleteOverlappedIo(
    _In_  HANDLE          hPipe,
    _In_  PDEVICE_CONTEXT devCtx,
    _In_  LPOVERLAPPED    pov,
    _In_  BOOL            ioSucceeded,
    _In_  DWORD           timeoutMs,
    _Out_ DWORD*          bytesTransferred
)
{
    AMTPTP_PIPE_WAIT_RESULT waitRes;

    if (ioSucceeded) {
        return AmtPtpPipeIoOk;
    }

    if (GetLastError() != ERROR_IO_PENDING) {
        return AmtPtpPipeIoClientDisconnected;
    }

    waitRes = AmtPtpWaitForOverlappedIoOrStop(hPipe, devCtx, pov, timeoutMs);
    if (waitRes == AmtPtpPipeWaitStoppedOrFailed) {
        return AmtPtpPipeIoStopOrFatal;
    }
    if (waitRes == AmtPtpPipeWaitTimedOut ||
        !GetOverlappedResult(hPipe, pov, bytesTransferred, FALSE)) {
        return AmtPtpPipeIoClientDisconnected;
    }

    return AmtPtpPipeIoOk;
}

//
// Overlapped ConnectNamedPipe primitive.
//
static
AMTPTP_PIPE_IO_STATUS
AmtPtpPipeConnectClient(
    _In_ HANDLE          hPipe,
    _In_ PDEVICE_CONTEXT devCtx,
    _In_ HANDLE          ioEvent
)
{
    OVERLAPPED ov;
    DWORD      err;

    AmtPtpInitOverlapped(&ov, ioEvent);

    if (ConnectNamedPipe(hPipe, &ov)) {
        return AmtPtpPipeIoOk;
    }

    err = GetLastError();
    if (err == ERROR_IO_PENDING) {
        DWORD dummy = 0;

        if (AmtPtpWaitForOverlappedIoOrStop(hPipe, devCtx, &ov, INFINITE) != AmtPtpPipeWaitCompleted) {
            return AmtPtpPipeIoStopOrFatal;
        }
        if (!GetOverlappedResult(hPipe, &ov, &dummy, FALSE)) {
            DWORD ovErr = GetLastError();
            if (InterlockedCompareExchange(&devCtx->ControlPanelPipeRunning, 0, 0) == 0) {
                return AmtPtpPipeIoStopOrFatal;
            }
            if (ovErr == ERROR_NO_DATA || ovErr == ERROR_BROKEN_PIPE) {
                return AmtPtpPipeIoClientDisconnected;
            }
            TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
                "%!FUNC! ConnectNamedPipe overlapped failed %lu", ovErr);
            return AmtPtpPipeIoStopOrFatal;
        }
        return AmtPtpPipeIoOk;
    }

    if (err == ERROR_PIPE_CONNECTED) {
        return AmtPtpPipeIoOk;
    }

    if (err == ERROR_NO_DATA) {
        //
        // Client connected and disconnected before ConnectNamedPipe.
        // Disconnect to recycle the persistent pipe instance.
        //
        return AmtPtpPipeIoClientDisconnected;
    }

    TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
        "%!FUNC! ConnectNamedPipe failed %lu", err);
    return AmtPtpPipeIoStopOrFatal;
}

//
// Overlapped ReadFile primitive with bounded timeout.
//
static
AMTPTP_PIPE_IO_STATUS
AmtPtpPipeReadOverlapped(
    _In_  HANDLE          hPipe,
    _In_  PDEVICE_CONTEXT devCtx,
    _In_  HANDLE          ioEvent,
    _Out_ LPVOID          buffer,
    _In_  DWORD           bufferSize,
    _In_  DWORD           timeoutMs,
    _Out_ DWORD*          bytesRead
)
{
    OVERLAPPED ov;
    BOOL       ok;

    *bytesRead = 0;
    AmtPtpInitOverlapped(&ov, ioEvent);
    ok = ReadFile(hPipe, buffer, bufferSize, bytesRead, &ov);

    return AmtPtpPipeCompleteOverlappedIo(hPipe, devCtx, &ov, ok, timeoutMs, bytesRead);
}

//
// Overlapped WriteFile primitive with bounded timeout.
//
static
AMTPTP_PIPE_IO_STATUS
AmtPtpPipeWriteOverlapped(
    _In_  HANDLE          hPipe,
    _In_  PDEVICE_CONTEXT devCtx,
    _In_  HANDLE          ioEvent,
    _In_  LPCVOID         buffer,
    _In_  DWORD           bufferSize,
    _In_  DWORD           timeoutMs,
    _Out_ DWORD*          bytesWritten
)
{
    OVERLAPPED ov;
    BOOL       ok;

    *bytesWritten = 0;
    AmtPtpInitOverlapped(&ov, ioEvent);
    ok = WriteFile(hPipe, buffer, bufferSize, bytesWritten, &ov);

    return AmtPtpPipeCompleteOverlappedIo(hPipe, devCtx, &ov, ok, timeoutMs, bytesWritten);
}

//
// Bounded wait for the client to read the response and close its handle
// before DisconnectNamedPipe purges the pipe buffer. Avoids both blocking
// FlushFileBuffers DoS and racing DisconnectNamedPipe against clients.
//
static
AMTPTP_PIPE_IO_STATUS
AmtPtpPipeDrainClient(
    _In_ HANDLE          hPipe,
    _In_ PDEVICE_CONTEXT devCtx,
    _In_ HANDLE          ioEvent,
    _In_ DWORD           timeoutMs
)
{
    UCHAR drainBuf[1] = { 0 };
    DWORD drainRead = 0;

    return AmtPtpPipeReadOverlapped(
        hPipe, devCtx, ioEvent, drainBuf, sizeof(drainBuf), timeoutMs, &drainRead);
}

//
// Unified authorization guard for privileged pipe commands.
// Fails closed and stops the pipe server if RevertToSelf() fails.
//
static
AMTPTP_PIPE_COMMAND_RESULT
AmtPtpRequirePrivilegedPipeClient(
    _In_  HANDLE          hPipe,
    _In_  PDEVICE_CONTEXT devCtx,
    _In_  const char*     commandName,
    _Out_ UCHAR           response[2],
    _Out_ BOOLEAN*        authorized
)
{
    AMTPTP_PIPE_AUTH_RESULT authResult;

    (void)commandName;
    *authorized = FALSE;
    authResult = AmtPtpIsPipeClientPrivileged(hPipe);
    if (authResult == AmtPtpPipeAuthRevertFailed) {
        InterlockedExchange(&devCtx->ControlPanelPipeRunning, 0);
        if (devCtx->ControlPanelStopEvent != NULL) {
            SetEvent(devCtx->ControlPanelStopEvent);
        }
        return AmtPtpPipeCommandAbortWorker;
    }

    if (authResult != AmtPtpPipeAuthAllowed) {
        TraceEvents(TRACE_LEVEL_WARNING, TRACE_DEVICE,
            "%!FUNC! rejected unprivileged %s request", commandName);
        response[0] = CONTROLPANEL_STATUS_FAIL;
        response[1] = 0;
        return AmtPtpPipeCommandHandled;
    }

    *authorized = TRUE;
    return AmtPtpPipeCommandHandled;
}

static
AMTPTP_PIPE_COMMAND_RESULT
AmtPtpHandleReloadSettingsCommand(
    _In_  HANDLE          hPipe,
    _In_  PDEVICE_CONTEXT devCtx,
    _Out_ UCHAR           response[2]
)
{
    BOOLEAN                    authorized = FALSE;
    AMTPTP_PIPE_COMMAND_RESULT guardResult;
    PTP_SETTINGS               settings;
    NTSTATUS                   st;

    guardResult = AmtPtpRequirePrivilegedPipeClient(
        hPipe, devCtx, "RELOAD_SETTINGS", response, &authorized);
    if (guardResult != AmtPtpPipeCommandHandled || !authorized) {
        return guardResult;
    }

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
    return AmtPtpPipeCommandHandled;
}

static
AMTPTP_PIPE_COMMAND_RESULT
AmtPtpHandleGetBatteryLevelCommand(
    _In_  HANDLE          hPipe,
    _In_  PDEVICE_CONTEXT devCtx,
    _In_  BOOLEAN         batteryOnly,
    _Out_ UCHAR           response[2]
)
{
    UCHAR    level = 0;
    NTSTATUS st;

    if (!batteryOnly) {
        BOOLEAN                    authorized = FALSE;
        AMTPTP_PIPE_COMMAND_RESULT guardResult;

        guardResult = AmtPtpRequirePrivilegedPipeClient(
            hPipe, devCtx, "GET_BATTERY_LEVEL", response, &authorized);
        if (guardResult != AmtPtpPipeCommandHandled || !authorized) {
            return guardResult;
        }
    }

    st = AmtPtpReadBatteryLevel(devCtx, &level);
    response[0] = NT_SUCCESS(st)
        ? CONTROLPANEL_STATUS_OK
        : CONTROLPANEL_STATUS_FAIL;
    response[1] = level;
    return AmtPtpPipeCommandHandled;
}

static
VOID
AmtPtpHandleActuateCommand(
    _In_    PDEVICE_CONTEXT devCtx,
    _In_    const UCHAR     request[4],
    _In_    DWORD           bytesRead,
    _Inout_ ULONGLONG*      lastActuate,
    _Out_   UCHAR           response[2]
)
{
    // One request at a time is served, so the gap needs no lock.
    ULONG     feedback;
    ULONGLONG elapsed = AmtPtpMilliseconds() - *lastActuate;
    NTSTATUS  st;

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
    *lastActuate = AmtPtpMilliseconds();
    st = AmtPtpActuate(devCtx, feedback);

    response[0] = NT_SUCCESS(st)
        ? CONTROLPANEL_STATUS_OK
        : CONTROLPANEL_STATUS_FAIL;
    response[1] = 0;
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
    HANDLE              hPipe = INVALID_HANDLE_VALUE;
    HANDLE              ioEvent = NULL;
    UCHAR               request[4] = { 0 };
    UCHAR               response[2] = { 0 };
    DWORD               bytesRead = 0;
    DWORD               bytesWritten = 0;
    SECURITY_ATTRIBUTES pipeSecurity = { sizeof(SECURITY_ATTRIBUTES), NULL, FALSE };
    ULONGLONG           lastActuate = 0;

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
        AMTPTP_PIPE_IO_STATUS      ioStatus;
        AMTPTP_PIPE_COMMAND_RESULT cmdResult = AmtPtpPipeCommandHandled;

        RtlZeroMemory(request, sizeof(request));
        RtlZeroMemory(response, sizeof(response));

        ioStatus = AmtPtpPipeConnectClient(hPipe, devCtx, ioEvent);
        if (ioStatus == AmtPtpPipeIoStopOrFatal) {
            break;
        }
        if (ioStatus == AmtPtpPipeIoClientDisconnected) {
            DisconnectNamedPipe(hPipe);
            continue;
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
        ioStatus = AmtPtpPipeReadOverlapped(
            hPipe, devCtx, ioEvent, request, sizeof(request),
            CONTROLPANEL_PIPE_IO_TIMEOUT_MS, &bytesRead);
        if (ioStatus == AmtPtpPipeIoStopOrFatal) {
            DisconnectNamedPipe(hPipe);
            break;
        }
        if (ioStatus != AmtPtpPipeIoOk || bytesRead < 1) {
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
            cmdResult = AmtPtpHandleReloadSettingsCommand(hPipe, devCtx, response);
            break;
        case CONTROLPANEL_CMD_GET_BATTERY_LEVEL:
            cmdResult = AmtPtpHandleGetBatteryLevelCommand(hPipe, devCtx, batteryOnly, response);
            break;
        case CONTROLPANEL_CMD_ACTUATE:
            AmtPtpHandleActuateCommand(devCtx, request, bytesRead, &lastActuate, response);
            break;
        default:
            response[0] = CONTROLPANEL_STATUS_UNKNOWN;
            response[1] = 0;
            break;
        }

        if (cmdResult == AmtPtpPipeCommandAbortWorker) {
            goto exit_thread;
        }

        //
        // Overlapped write of the two response bytes.
        //
        ioStatus = AmtPtpPipeWriteOverlapped(
            hPipe, devCtx, ioEvent, response, sizeof(response),
            CONTROLPANEL_PIPE_IO_TIMEOUT_MS, &bytesWritten);
        if (ioStatus == AmtPtpPipeIoStopOrFatal) {
            DisconnectNamedPipe(hPipe);
            break;
        }
        if (ioStatus != AmtPtpPipeIoOk) {
            // Best-effort; skip drain and disconnect.
            goto disconnect_pipe;
        }

        ioStatus = AmtPtpPipeDrainClient(
            hPipe, devCtx, ioEvent, CONTROLPANEL_PIPE_IO_TIMEOUT_MS);
        if (ioStatus == AmtPtpPipeIoStopOrFatal) {
            DisconnectNamedPipe(hPipe);
            break;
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
