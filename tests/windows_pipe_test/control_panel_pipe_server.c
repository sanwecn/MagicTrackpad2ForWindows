// Native Windows user-mode test server DLL that compiles the real
// AmtPtpDeviceUsbUm/ControlPanel.c against real kernel32.lib + advapi32.lib
// (no Win32 mocks) so Windows pipe and token-impersonation contracts are
// verified end-to-end without installing a driver or changing privileges.

#include <driver.h>

static DEVICE_CONTEXT g_devCtx;
static volatile LONG  g_allowNonAdminAccess = 1;
static volatile LONG  g_batteryLevel = 77;
static volatile LONG  g_reloadCount = 0;
static volatile LONG  g_batteryCount = 0;
static volatile LONG   g_actuateCount = 0;
static volatile LONG   g_lastActuateFeedback = 0;
static volatile LONG   g_lastBatteryTransferFlags = 0;
static volatile LONG64 g_lastBatteryTransferTimeout = 0;

BOOL AmtPtpIsMagicTrackpad2(_In_ PDEVICE_CONTEXT DeviceContext)
{
    (void)DeviceContext;
    return TRUE;
}

NTSTATUS WdfUsbTargetDeviceSendControlTransferSynchronously(
    _In_      WDFUSBDEVICE UsbDevice,
    _In_opt_  PVOID Request,
    _In_opt_  PWDF_REQUEST_SEND_OPTIONS RequestOptions,
    _In_      PWDF_USB_CONTROL_SETUP_PACKET SetupPacket,
    _Inout_   PWDF_MEMORY_DESCRIPTOR MemoryDescriptor,
    _Out_opt_ PULONG BytesTransferred
)
{
    (void)UsbDevice;
    (void)Request;
    (void)SetupPacket;

    if (RequestOptions == NULL ||
        RequestOptions->Size != sizeof(WDF_REQUEST_SEND_OPTIONS) ||
        (RequestOptions->Flags & WDF_REQUEST_SEND_OPTION_TIMEOUT) == 0 ||
        RequestOptions->Timeout != AMT_PTP_USB_CONTROL_TIMEOUT) {
        return STATUS_INVALID_PARAMETER;
    }

    if (MemoryDescriptor == NULL || MemoryDescriptor->Buffer == NULL || MemoryDescriptor->BufferLength < 3) {
        return STATUS_DEVICE_DATA_ERROR;
    }

    InterlockedExchange(&g_lastBatteryTransferFlags, (LONG)RequestOptions->Flags);
    InterlockedExchange64(&g_lastBatteryTransferTimeout, RequestOptions->Timeout);
    InterlockedIncrement(&g_batteryCount);
    ((UCHAR*)MemoryDescriptor->Buffer)[0] = 0x90;
    ((UCHAR*)MemoryDescriptor->Buffer)[1] = 0x01;
    ((UCHAR*)MemoryDescriptor->Buffer)[2] = (UCHAR)InterlockedCompareExchange(&g_batteryLevel, 0, 0);
    if (BytesTransferred != NULL) {
        *BytesTransferred = 3;
    }
    return STATUS_SUCCESS;
}

ULONG ReadSettingValue(_In_ PCWSTR SettingName, _In_ ULONG DefaultValue)
{
    if (SettingName != NULL && lstrcmpW(SettingName, L"AllowNonAdminAccess") == 0) {
        return (ULONG)InterlockedCompareExchange(&g_allowNonAdminAccess, 0, 0);
    }
    return DefaultValue;
}

NTSTATUS AmtPtpLoadSettings(_Inout_ PDEVICE_CONTEXT DeviceContext, _In_ BOOLEAN UseDefaultsOnOpenFailure)
{
    (void)UseDefaultsOnOpenFailure;
    DeviceContext->Settings.FeedbackClick = 0x08081E;
    DeviceContext->Settings.FeedbackRelease = 0x020218;
    DeviceContext->Settings.Generation++;
    return STATUS_SUCCESS;
}

VOID AmtPtpGetSettings(_In_ PDEVICE_CONTEXT DeviceContext, _Out_ PPTP_SETTINGS Settings)
{
    *Settings = DeviceContext->Settings;
}

NTSTATUS AmtPtpSetHapticFeedback(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ ULONG FeedbackClick,
    _In_ ULONG FeedbackRelease
)
{
    (void)DeviceContext;
    (void)FeedbackClick;
    (void)FeedbackRelease;
    InterlockedIncrement(&g_reloadCount);
    return STATUS_SUCCESS;
}

NTSTATUS AmtPtpApplyHapticFeedback(_In_ PDEVICE_CONTEXT DeviceContext)
{
    PTP_SETTINGS settings;

    AmtPtpGetSettings(DeviceContext, &settings);
    return AmtPtpSetHapticFeedback(DeviceContext, settings.FeedbackClick, settings.FeedbackRelease);
}

NTSTATUS AmtPtpActuate(_In_ PDEVICE_CONTEXT DeviceContext, _In_ ULONG Feedback)
{
    (void)DeviceContext;
    InterlockedIncrement(&g_actuateCount);
    InterlockedExchange(&g_lastActuateFeedback, (LONG)Feedback);
    return STATUS_SUCCESS;
}

VOID AmtPtpResetThreeFingerDrag(_In_ PDEVICE_CONTEXT DeviceContext)
{
    (void)DeviceContext;
}

#include "../../AmtPtpDeviceUsbUm/ControlPanel.c"

__declspec(dllexport) BOOL __cdecl PipeTest_StartServer(ULONG allowNonAdminAccess, UCHAR batteryLevel)
{
    NTSTATUS status;
    DWORD waitedMs = 0;

    ZeroMemory(&g_devCtx, sizeof(g_devCtx));
    g_devCtx.Settings.FeedbackClick = 0x08081E;
    g_devCtx.Settings.FeedbackRelease = 0x020218;
    g_devCtx.Settings.Generation = 1;
    InterlockedExchange(&g_allowNonAdminAccess, (LONG)allowNonAdminAccess);
    InterlockedExchange(&g_batteryLevel, (LONG)batteryLevel);
    InterlockedExchange(&g_reloadCount, 0);
    InterlockedExchange(&g_batteryCount, 0);
    InterlockedExchange(&g_actuateCount, 0);
    InterlockedExchange(&g_lastActuateFeedback, 0);
    InterlockedExchange(&g_lastBatteryTransferFlags, 0);
    InterlockedExchange64(&g_lastBatteryTransferTimeout, 0);

    status = AmtPtpControlPanelPipeStart(&g_devCtx);
    if (!NT_SUCCESS(status)) {
        return FALSE;
    }

    // Wait until the worker publishes the created pipe handle or exits early.
    while (waitedMs < 5000) {
        if (InterlockedCompareExchangePointer(
                (PVOID volatile*)&g_devCtx.ControlPanelPipeHandle,
                NULL,
                NULL) != NULL) {
            // Give the worker a moment to enter ConnectNamedPipe.
            Sleep(25);
            return TRUE;
        }
        if (g_devCtx.ControlPanelPipeThread != NULL &&
            WaitForSingleObject(g_devCtx.ControlPanelPipeThread, 0) == WAIT_OBJECT_0) {
            break;
        }
        Sleep(10);
        waitedMs += 10;
    }

    AmtPtpControlPanelPipeStop(&g_devCtx);
    return FALSE;
}

__declspec(dllexport) void __cdecl PipeTest_StopServer(void)
{
    AmtPtpControlPanelPipeStop(&g_devCtx);
}

__declspec(dllexport) void __cdecl PipeTest_GetStats(
    ULONG* reloadCount,
    ULONG* batteryCount,
    ULONG* actuateCount,
    ULONG* lastActuateFeedback
)
{
    if (reloadCount != NULL) {
        *reloadCount = (ULONG)InterlockedCompareExchange(&g_reloadCount, 0, 0);
    }
    if (batteryCount != NULL) {
        *batteryCount = (ULONG)InterlockedCompareExchange(&g_batteryCount, 0, 0);
    }
    if (actuateCount != NULL) {
        *actuateCount = (ULONG)InterlockedCompareExchange(&g_actuateCount, 0, 0);
    }
    if (lastActuateFeedback != NULL) {
        *lastActuateFeedback = (ULONG)InterlockedCompareExchange(&g_lastActuateFeedback, 0, 0);
    }
}

__declspec(dllexport) void __cdecl PipeTest_GetLastBatteryTransferOptions(
    ULONG* flags,
    LONGLONG* timeout
)
{
    if (flags != NULL) {
        *flags = (ULONG)InterlockedCompareExchange(&g_lastBatteryTransferFlags, 0, 0);
    }
    if (timeout != NULL) {
        *timeout = (LONGLONG)InterlockedCompareExchange64(&g_lastBatteryTransferTimeout, 0, 0);
    }
}

__declspec(dllexport) BOOL __cdecl PipeTest_IsCurrentProcessPrivileged(void)
{
    SID_IDENTIFIER_AUTHORITY ntAuthority = SECURITY_NT_AUTHORITY;
    PSID adminSid = NULL;
    PSID systemSid = NULL;
    BOOL isMember = FALSE;
    BOOL privileged = FALSE;

    if (AllocateAndInitializeSid(
            &ntAuthority,
            2,
            SECURITY_BUILTIN_DOMAIN_RID,
            DOMAIN_ALIAS_RID_ADMINS,
            0, 0, 0, 0, 0, 0,
            &adminSid)) {
        if (CheckTokenMembership(NULL, adminSid, &isMember) && isMember) {
            privileged = TRUE;
        }
        FreeSid(adminSid);
    }

    if (!privileged && AllocateAndInitializeSid(
            &ntAuthority,
            1,
            SECURITY_LOCAL_SYSTEM_RID,
            0, 0, 0, 0, 0, 0, 0,
            &systemSid)) {
        isMember = FALSE;
        if (CheckTokenMembership(NULL, systemSid, &isMember) && isMember) {
            privileged = TRUE;
        }
        FreeSid(systemSid);
    }

    return privileged;
}
