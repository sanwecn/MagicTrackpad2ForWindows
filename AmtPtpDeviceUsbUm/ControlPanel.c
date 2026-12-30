// ControlPanel.c: Control Panel named-pipe server.

#include <driver.h>
#include <sddl.h>
#include "ControlPanel.tmh"

//
// Named pipe exposed to user mode. Client connects with just "AmtPtpControlPanelUsbUmInterface".
//
#define CONTROLPANEL_PIPE_NAME                      L"\\\\.\\pipe\\AmtPtpControlPanelUsbUmInterface"
#define CONTROLPANEL_PIPE_BUFFER                    64
#define CONTROLPANEL_PIPE_IO_TIMEOUT_MS             1000
#define CONTROLPANEL_PIPE_MAX_REQUESTS_PER_SESSION  16
#define CONTROLPANEL_PIPE_MAX_SESSION_MS            2000

#ifndef CREATE_WAITABLE_TIMER_HIGH_RESOLUTION
#define CREATE_WAITABLE_TIMER_HIGH_RESOLUTION 0x00000002
#endif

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

	status = WdfUsbTargetDeviceSendControlTransferSynchronously(
		DeviceContext->UsbDevice,
		WDF_NO_HANDLE,
		NULL,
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
// Checks whether the connected named-pipe client is an Administrator or SYSTEM.
// Always calls RevertToSelf() before returning if impersonation succeeded.
//
static
BOOL
AmtPtpIsPipeClientPrivileged(
    _In_ HANDLE hPipe
)
{
    SID_IDENTIFIER_AUTHORITY ntAuthority = SECURITY_NT_AUTHORITY;
    PSID adminSid = NULL;
    PSID systemSid = NULL;
    BOOL isMember = FALSE;
    BOOL isPrivileged = FALSE;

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
        isPrivileged = TRUE;
    }
    else {
        isMember = FALSE;
        if (CheckTokenMembership(NULL, systemSid, &isMember) && isMember) {
            isPrivileged = TRUE;
        }
    }

    if (!RevertToSelf()) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
            "%!FUNC! RevertToSelf failed %lu", GetLastError());
        isPrivileged = FALSE;
    }

cleanup:
    if (systemSid != NULL) {
        FreeSid(systemSid);
    }
    if (adminSid != NULL) {
        FreeSid(adminSid);
    }

    return isPrivileged;
}

typedef enum _AMTP_PIPE_WAIT_RESULT {
    AmtPtpPipeWaitCompleted = 0,
    AmtPtpPipeWaitStopped,
    AmtPtpPipeWaitTimedOut
} AMTP_PIPE_WAIT_RESULT;

//
// Waits on either the overlapped I/O event or the stop event, with an optional timeout.
// Returns AmtPtpPipeWaitCompleted if the I/O completed (caller must call GetOverlappedResult),
// or cancels and reaps the pending I/O before returning AmtPtpPipeWaitStopped / AmtPtpPipeWaitTimedOut.
//
static
AMTP_PIPE_WAIT_RESULT
AmtPtpWaitForOverlappedIoOrStop(
    _In_  HANDLE          hPipe,
    _In_  PDEVICE_CONTEXT devCtx,
    _In_  LPOVERLAPPED    pov,
    _In_  DWORD           timeoutMs
)
{
    HANDLE waitHandles[2];
    DWORD  waitResult;

    //
    // Place the stop event first so a simultaneous stop signal takes priority.
    //
    waitHandles[0] = devCtx->ControlPanelStopEvent;
    waitHandles[1] = pov->hEvent;

    waitResult = WaitForMultipleObjects(2, waitHandles, FALSE, timeoutMs);

    if (waitResult == WAIT_OBJECT_0 + 1) {
        return AmtPtpPipeWaitCompleted;
    }

    //
    // Stop requested, timeout expired, or wait failed. Cancel the pending I/O
    // and reap it so the OVERLAPPED is no longer in use before we return.
    //
    CancelIoEx(hPipe, pov);
    {
        DWORD dummy = 0;
        GetOverlappedResult(hPipe, pov, &dummy, TRUE);
    }

    if (waitResult == WAIT_TIMEOUT) {
        return AmtPtpPipeWaitTimedOut;
    }

    return AmtPtpPipeWaitStopped;
}

//
// Waits for the remaining actuation gap or until stop is requested.
// Returns TRUE if the gap elapsed normally, FALSE if stop was requested.
//
static
BOOL
AmtPtpWaitActuateGapOrStop(
    _In_opt_ HANDLE          actuateTimer,
    _In_     PDEVICE_CONTEXT devCtx,
    _In_     ULONGLONG       waitMs
)
{
    if (actuateTimer != NULL) {
        LARGE_INTEGER dueTime;
        dueTime.QuadPart = -(LONGLONG)(waitMs * 10000ULL);

        if (SetWaitableTimer(actuateTimer, &dueTime, 0, NULL, NULL, FALSE)) {
            HANDLE waitHandles[2];
            DWORD  waitResult;

            waitHandles[0] = devCtx->ControlPanelStopEvent;
            waitHandles[1] = actuateTimer;

            waitResult = WaitForMultipleObjects(2, waitHandles, FALSE, INFINITE);
            if (waitResult == WAIT_OBJECT_0 + 1) {
                return TRUE;
            }

            CancelWaitableTimer(actuateTimer);
            return FALSE;
        }
    }

    return WaitForSingleObject(devCtx->ControlPanelStopEvent, (DWORD)waitMs) == WAIT_TIMEOUT;
}

static
HANDLE
AmtPtpCreateControlPanelPipe(
    _In_     PDEVICE_CONTEXT       devCtx,
    _In_opt_ LPSECURITY_ATTRIBUTES pipeSecurity
)
{
    HANDLE hPipe = CreateNamedPipeW(
        CONTROLPANEL_PIPE_NAME,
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
        pipeSecurity
    );

    if (hPipe == INVALID_HANDLE_VALUE) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
            "%!FUNC! CreateNamedPipeW failed %lu", GetLastError());
        return INVALID_HANDLE_VALUE;
    }

    //
    // Publish the handle so the stop routine can CancelIoEx it.
    // The worker remains the sole owner and will close it on exit or recreation.
    //
    InterlockedExchangePointer(
        (PVOID volatile*)&devCtx->ControlPanelPipeHandle,
        hPipe
    );

    return hPipe;
}

static
VOID
AmtPtpCloseControlPanelPipe(
    _In_    PDEVICE_CONTEXT devCtx,
    _Inout_ HANDLE*         phPipe
)
{
    //
    // Worker is the sole owner of *phPipe. Clear the published pointer
    // and close it here so the stop routine never races with us.
    //
    InterlockedExchangePointer(
        (PVOID volatile*)&devCtx->ControlPanelPipeHandle,
        NULL
    );

    if (*phPipe != INVALID_HANDLE_VALUE) {
        CloseHandle(*phPipe);
        *phPipe = INVALID_HANDLE_VALUE;
    }
}

static
DWORD
WINAPI
AmtPtpControlPanelPipeThread(
    _In_ LPVOID Context
)
{
    PDEVICE_CONTEXT       devCtx = (PDEVICE_CONTEXT)Context;
    HANDLE                hPipe = INVALID_HANDLE_VALUE;
    HANDLE                ioEvent = NULL;
    HANDLE                actuateTimer = NULL;
    OVERLAPPED            ov;
    BOOL                  connected;
    BOOL                  stopRequested = FALSE;
    UCHAR                 request[4] = { 0 };
    UCHAR                 response[2] = { 0 };
    DWORD                 bytesRead = 0;
    DWORD                 bytesWritten = 0;
    SECURITY_ATTRIBUTES   pipeSecurity = { sizeof(SECURITY_ATTRIBUTES), NULL, FALSE };
    LPSECURITY_ATTRIBUTES pPipeSecurity = NULL;
    ULONGLONG             lastActuate = 0;

    ioEvent = CreateEventW(NULL, TRUE /*manual reset*/, FALSE, NULL);
    if (ioEvent == NULL) {
        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
            "%!FUNC! CreateEventW failed %lu", GetLastError());
        return 0;
    }

    //
    // High-resolution manual-reset timer for actuation throttling. If unavailable
    // (older Windows builds), AmtPtpWaitActuateGapOrStop falls back to waiting on
    // ControlPanelStopEvent with a timeout.
    //
    actuateTimer = CreateWaitableTimerExW(
        NULL,
        NULL,
        CREATE_WAITABLE_TIMER_MANUAL_RESET | CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
        TIMER_ALL_ACCESS
    );

    // Non-admins may open the pipe only when the AllowNonAdminAccess setting is present
    // and non-zero. Otherwise leave the default DACL, which only lets administrators write.
    if (ReadSettingValue(L"AllowNonAdminAccess", 0) != 0) {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(CONTROLPANEL_PIPE_SDDL, SDDL_REVISION_1,
                &pipeSecurity.lpSecurityDescriptor, NULL)) {
            TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
                "%!FUNC! ConvertStringSecurityDescriptorToSecurityDescriptorW failed %lu, using the default DACL", GetLastError());
            pipeSecurity.lpSecurityDescriptor = NULL;
        }
        else {
            pPipeSecurity = &pipeSecurity;
        }
    }

    if (InterlockedCompareExchange(&devCtx->ControlPanelPipeRunning, 1, 1) == 1) {
        hPipe = AmtPtpCreateControlPanelPipe(devCtx, pPipeSecurity);
        if (hPipe == INVALID_HANDLE_VALUE) {
            stopRequested = TRUE;
        }
    }

    while (!stopRequested &&
           InterlockedCompareExchange(&devCtx->ControlPanelPipeRunning, 1, 1) == 1) {

        if (hPipe == INVALID_HANDLE_VALUE) {
            hPipe = AmtPtpCreateControlPanelPipe(devCtx, pPipeSecurity);
            if (hPipe == INVALID_HANDLE_VALUE) {
                break;
            }
        }

        //
        // Overlapped ConnectNamedPipe on the reused pipe instance.
        //
        RtlZeroMemory(&ov, sizeof(ov));
        ov.hEvent = ioEvent;
        ResetEvent(ioEvent);

        connected = ConnectNamedPipe(hPipe, &ov);
        if (!connected) {
            DWORD err = GetLastError();

            if (err == ERROR_IO_PENDING) {
                AMTP_PIPE_WAIT_RESULT waitRes = AmtPtpWaitForOverlappedIoOrStop(
                    hPipe, devCtx, &ov, INFINITE);

                if (waitRes != AmtPtpPipeWaitCompleted) {
                    stopRequested = TRUE;
                    break;
                }

                {
                    DWORD dummy = 0;
                    if (!GetOverlappedResult(hPipe, &ov, &dummy, FALSE)) {
                        DWORD ovErr = GetLastError();

                        if (ovErr == ERROR_NO_DATA || ovErr == ERROR_BROKEN_PIPE) {
                            DisconnectNamedPipe(hPipe);
                            continue;
                        }
                        if (ovErr == ERROR_OPERATION_ABORTED &&
                            InterlockedCompareExchange(&devCtx->ControlPanelPipeRunning, 0, 0) == 0) {
                            break;
                        }

                        TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
                            "%!FUNC! ConnectNamedPipe GetOverlappedResult failed %lu", ovErr);
                        AmtPtpCloseControlPanelPipe(devCtx, &hPipe);
                        continue;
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
                // Disconnect and loop back to accept the next client on the same handle.
                //
                DisconnectNamedPipe(hPipe);
                continue;
            }
            else {
                TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
                    "%!FUNC! ConnectNamedPipe failed %lu", err);
                AmtPtpCloseControlPanelPipe(devCtx, &hPipe);
                continue;
            }
        }

        if (InterlockedCompareExchange(&devCtx->ControlPanelPipeRunning, 0, 0) == 0) {
            DisconnectNamedPipe(hPipe);
            break;
        }

        //
        // Serve a bounded batch of commands on the connected client handle until the
        // client disconnects (ERROR_BROKEN_PIPE / zero bytes), an I/O idle timeout
        // expires, the per-session request budget or duration cap is reached (so a
        // continuously sending client yields to other callers), or ControlPanelStopEvent
        // fires.
        //
        {
            ULONGLONG sessionStartMs = AmtPtpMilliseconds();
            ULONG     sessionRequests = 0;

            while (!stopRequested &&
                   InterlockedCompareExchange(&devCtx->ControlPanelPipeRunning, 1, 1) == 1) {

                ULONGLONG nowMs;
                ULONGLONG sessionElapsedMs;
                ULONGLONG remainingSessionMs;
                DWORD     readTimeoutMs;

                if (sessionRequests >= CONTROLPANEL_PIPE_MAX_REQUESTS_PER_SESSION) {
                    break;
                }

                nowMs = AmtPtpMilliseconds();
                sessionElapsedMs = (nowMs >= sessionStartMs) ? (nowMs - sessionStartMs) : 0;
                if (sessionElapsedMs >= CONTROLPANEL_PIPE_MAX_SESSION_MS) {
                    break;
                }

                remainingSessionMs = CONTROLPANEL_PIPE_MAX_SESSION_MS - sessionElapsedMs;
                readTimeoutMs = (remainingSessionMs < CONTROLPANEL_PIPE_IO_TIMEOUT_MS)
                    ? (DWORD)remainingSessionMs
                    : CONTROLPANEL_PIPE_IO_TIMEOUT_MS;

                //
                // Overlapped read of one request message: the command byte and, for ACTUATE,
                // its optional three strength bytes. Message mode completes the read as soon as
                // the client's single write arrives, whether it is 1 byte (legacy commands) or
                // 4 bytes (ACTUATE with an explicit strength).
                //
                RtlZeroMemory(request, sizeof(request));
                RtlZeroMemory(response, sizeof(response));
                RtlZeroMemory(&ov, sizeof(ov));
                ov.hEvent = ioEvent;
                ResetEvent(ioEvent);
                bytesRead = 0;

                if (!ReadFile(hPipe, request, sizeof(request), &bytesRead, &ov)) {
                    DWORD err = GetLastError();

                    if (err == ERROR_IO_PENDING) {
                        AMTP_PIPE_WAIT_RESULT waitRes = AmtPtpWaitForOverlappedIoOrStop(
                            hPipe, devCtx, &ov, readTimeoutMs);

                        if (waitRes == AmtPtpPipeWaitStopped) {
                            stopRequested = TRUE;
                            break;
                        }
                        if (waitRes == AmtPtpPipeWaitTimedOut) {
                            break;
                        }

                        if (!GetOverlappedResult(hPipe, &ov, &bytesRead, FALSE)) {
                            break;
                        }
                    }
                    else {
                        break;
                    }
                }

                if (InterlockedCompareExchange(&devCtx->ControlPanelPipeRunning, 0, 0) == 0) {
                    stopRequested = TRUE;
                    break;
                }

                if (bytesRead < 1) {
                    break;
                }

                sessionRequests++;

                //
                // Dispatch the command.
                //
                switch (request[0]) {
                case CONTROLPANEL_CMD_RELOAD_SETTINGS:
                {
                    if (!AmtPtpIsPipeClientPrivileged(hPipe)) {
                        TraceEvents(TRACE_LEVEL_WARNING, TRACE_DEVICE,
                            "%!FUNC! rejected unprivileged RELOAD_SETTINGS request");
                        response[0] = CONTROLPANEL_STATUS_FAIL;
                        response[1] = 0;
                    }
                    else {
                        ULONG feedbackClick = ReadSettingValue(L"FeedbackClick", 0x08081E);
                        ULONG feedbackRelease = ReadSettingValue(L"FeedbackRelease", 0x020218);
                        NTSTATUS st = AmtPtpSetHapticFeedback(devCtx, feedbackClick, feedbackRelease);

                        if (NT_SUCCESS(st)) {
                            devCtx->PrevPtpReportAuxAndSettingsInited = FALSE;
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
                    if (!AmtPtpIsPipeClientPrivileged(hPipe)) {
                        TraceEvents(TRACE_LEVEL_WARNING, TRACE_DEVICE,
                            "%!FUNC! rejected unprivileged GET_BATTERY_LEVEL request");
                        response[0] = CONTROLPANEL_STATUS_FAIL;
                        response[1] = 0;
                    }
                    else {
                        UCHAR    level = 0;
                        NTSTATUS st = AmtPtpReadBatteryLevel(devCtx, &level);

                        response[0] = NT_SUCCESS(st)
                            ? CONTROLPANEL_STATUS_OK
                            : CONTROLPANEL_STATUS_FAIL;
                        response[1] = level;
                    }
                    break;
                }
                case CONTROLPANEL_CMD_ACTUATE:
                {
                    // One request at a time is served, so the gap needs no lock.
                    ULONG     feedback = (bytesRead == 4)
                        ? (ULONG)request[1] | ((ULONG)request[2] << 8) | ((ULONG)request[3] << 16)
                        : ReadSettingValue(L"FeedbackClick", 0x08081E);
                    ULONGLONG now = AmtPtpMilliseconds();
                    NTSTATUS  st;

                    if (lastActuate != 0 && now >= lastActuate) {
                        ULONGLONG elapsed = now - lastActuate;

                        if (elapsed < ACTUATE_MIN_GAP_MS) {
                            if (!AmtPtpWaitActuateGapOrStop(
                                    actuateTimer,
                                    devCtx,
                                    ACTUATE_MIN_GAP_MS - elapsed)) {
                                stopRequested = TRUE;
                                break;
                            }
                        }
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

                if (stopRequested) {
                    break;
                }

                //
                // Overlapped write of the two response bytes. Do not call synchronous
                // FlushFileBuffers; looping back to overlapped ReadFile keeps the response
                // buffered until the client reads and closes or sends another command, while
                // remaining interruptible by ControlPanelStopEvent and bounded timeouts.
                //
                RtlZeroMemory(&ov, sizeof(ov));
                ov.hEvent = ioEvent;
                ResetEvent(ioEvent);
                bytesWritten = 0;

                if (!WriteFile(hPipe, response, sizeof(response), &bytesWritten, &ov)) {
                    DWORD err = GetLastError();

                    if (err == ERROR_IO_PENDING) {
                        AMTP_PIPE_WAIT_RESULT waitRes = AmtPtpWaitForOverlappedIoOrStop(
                            hPipe, devCtx, &ov, CONTROLPANEL_PIPE_IO_TIMEOUT_MS);

                        if (waitRes == AmtPtpPipeWaitStopped) {
                            stopRequested = TRUE;
                            break;
                        }
                        if (waitRes == AmtPtpPipeWaitTimedOut) {
                            break;
                        }

                        if (!GetOverlappedResult(hPipe, &ov, &bytesWritten, FALSE)) {
                            break;
                        }
                    }
                    else {
                        break;
                    }
                }
            }
        }

        if (!DisconnectNamedPipe(hPipe)) {
            DWORD err = GetLastError();
            if (err != ERROR_PIPE_NOT_CONNECTED) {
                TraceEvents(TRACE_LEVEL_ERROR, TRACE_DEVICE,
                    "%!FUNC! DisconnectNamedPipe failed %lu", err);
                AmtPtpCloseControlPanelPipe(devCtx, &hPipe);
            }
        }
    }

    AmtPtpCloseControlPanelPipe(devCtx, &hPipe);

    if (actuateTimer != NULL) {
        CloseHandle(actuateTimer);
    }
    CloseHandle(ioEvent);
    if (pipeSecurity.lpSecurityDescriptor != NULL) {
        LocalFree(pipeSecurity.lpSecurityDescriptor);
    }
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
    HANDLE hPipe;

    PAGED_CODE();

    if (DeviceContext->ControlPanelPipeThread == NULL) {
        return;
    }

    //
    // 1. Tell the worker we are stopping.
    //
    InterlockedExchange(&DeviceContext->ControlPanelPipeRunning, 0);

    //
    // 2. Wake the worker out of any overlapped wait.
    //
    if (DeviceContext->ControlPanelStopEvent != NULL) {
        SetEvent(DeviceContext->ControlPanelStopEvent);
    }

    //
    // 3. Cancel any in-flight overlapped I/O on the published handle.
    //    The worker still owns the handle and will close it in cleanup.
    //
    hPipe = (HANDLE)DeviceContext->ControlPanelPipeHandle;
    if (hPipe != NULL && hPipe != INVALID_HANDLE_VALUE) {
        CancelIoEx(hPipe, NULL);
    }

    //
    // 4. Now it is safe to wait indefinitely: the stop event guarantees
    //    the worker will not stay blocked in ConnectNamedPipe/ReadFile.
    //
    hThread = DeviceContext->ControlPanelPipeThread;
    WaitForSingleObject(hThread, INFINITE);
    CloseHandle(hThread);
    DeviceContext->ControlPanelPipeThread = NULL;

    if (DeviceContext->ControlPanelStopEvent != NULL) {
        CloseHandle(DeviceContext->ControlPanelStopEvent);
        DeviceContext->ControlPanelStopEvent = NULL;
    }

    TraceEvents(TRACE_LEVEL_INFORMATION, TRACE_DEVICE,
        "%!FUNC! control panel pipe server stopped");
}
