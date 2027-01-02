/*
 * Self-contained unit test suite for AmtPtpDeviceUsbUm/ControlPanel.c.
 *
 * Build & run on Linux/macOS with gcc or clang:
 *   gcc   -Wall -Wextra -Werror -std=c99 -pthread -Itests/mock_win32 tests/test_control_panel_pipe.c -o /tmp/test_control_panel_pipe && /tmp/test_control_panel_pipe
 *   clang -Wall -Wextra -Werror -std=c99 -pthread -Itests/mock_win32 tests/test_control_panel_pipe.c -o /tmp/test_control_panel_pipe && /tmp/test_control_panel_pipe
 */

#define _POSIX_C_SOURCE 200809L

#include <assert.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

/* -------------------------------------------------------------------------
 * Minimal Win32 / WDF type & constant definitions for ControlPanel.c
 * ------------------------------------------------------------------------- */

#define _In_
#define _Out_
#define _Inout_
#define _IRQL_requires_(x)
#define PAGED_CODE() ((void)0)
#define WINAPI

typedef void VOID;
typedef void* PVOID;
typedef void* LPVOID;
typedef const void* LPCVOID;
typedef void* HANDLE;
typedef int BOOL;
typedef unsigned char BOOLEAN;
typedef unsigned char UCHAR;
typedef unsigned char BYTE;
typedef unsigned short USHORT;
typedef unsigned int UINT;
typedef uint32_t UINT32;
typedef uint32_t ULONG;
typedef uint32_t DWORD;
typedef int32_t LONG;
typedef int32_t NTSTATUS;
typedef uint64_t ULONGLONG;
typedef int64_t LONGLONG;
typedef const wchar_t* LPCWSTR;
typedef const wchar_t* PCWSTR;
typedef PVOID PSID;

#define TRUE  1
#define FALSE 0

#define STATUS_SUCCESS           ((NTSTATUS)0x00000000)
#define STATUS_NOT_SUPPORTED     ((NTSTATUS)0xC00000BB)
#define STATUS_DEVICE_DATA_ERROR ((NTSTATUS)0xC000009C)
#define STATUS_INSUFFICIENT_RESOURCES ((NTSTATUS)0xC000009A)
#define NT_SUCCESS(st)           (((NTSTATUS)(st)) >= 0)

#define INVALID_HANDLE_VALUE ((HANDLE)(intptr_t)-1)
#define WDF_NO_HANDLE        ((PVOID)NULL)
#define INFINITE             ((DWORD)0xFFFFFFFFu)

#define WAIT_OBJECT_0  ((DWORD)0x00000000u)
#define WAIT_TIMEOUT   ((DWORD)0x00000102u)
#define WAIT_FAILED    ((DWORD)0xFFFFFFFFu)

#define ERROR_SUCCESS            0u
#define ERROR_ACCESS_DENIED      5u
#define ERROR_BROKEN_PIPE        109u
#define ERROR_NO_DATA            232u
#define ERROR_PIPE_CONNECTED     535u
#define ERROR_OPERATION_ABORTED  995u
#define ERROR_IO_PENDING         997u
#define ERROR_CANT_OPEN_ANONYMOUS 1347u

#define PIPE_ACCESS_DUPLEX           0x00000003u
#define FILE_FLAG_OVERLAPPED         0x40000000u
#define FILE_FLAG_FIRST_PIPE_INSTANCE 0x00080000u
#define PIPE_WAIT                    0x00000000u
#define PIPE_TYPE_MESSAGE            0x00000004u
#define PIPE_READMODE_MESSAGE        0x00000002u
#define PIPE_REJECT_REMOTE_CLIENTS   0x00000008u
#define PIPE_UNLIMITED_INSTANCES     255u

#define SDDL_REVISION_1              1u

#define SECURITY_NT_AUTHORITY        { { 0, 0, 0, 0, 0, 5 } }
#define SECURITY_BUILTIN_DOMAIN_RID  0x00000020u
#define DOMAIN_ALIAS_RID_ADMINS      0x00000220u
#define SECURITY_LOCAL_SYSTEM_RID    0x00000012u

#define TRACE_LEVEL_ERROR       2
#define TRACE_LEVEL_WARNING     3
#define TRACE_LEVEL_INFORMATION 4
#define TRACE_DEVICE            1
#define TraceEvents(level, flags, ...) ((void)(level), (void)(flags))

#define RtlZeroMemory(dst, len) memset((dst), 0, (len))

typedef union _LARGE_INTEGER {
    LONGLONG QuadPart;
} LARGE_INTEGER;

typedef struct _SID_IDENTIFIER_AUTHORITY {
    BYTE Value[6];
} SID_IDENTIFIER_AUTHORITY;

typedef struct _SECURITY_ATTRIBUTES {
    DWORD  nLength;
    LPVOID lpSecurityDescriptor;
    BOOL   bInheritHandle;
} SECURITY_ATTRIBUTES, *LPSECURITY_ATTRIBUTES;

typedef struct _OVERLAPPED {
    HANDLE hEvent;
} OVERLAPPED, *LPOVERLAPPED;

typedef PVOID WDFUSBDEVICE;

typedef struct _WDF_MEMORY_DESCRIPTOR {
    PVOID Buffer;
    ULONG Size;
} WDF_MEMORY_DESCRIPTOR, *PWDF_MEMORY_DESCRIPTOR;

typedef struct _WDF_USB_CONTROL_SETUP_PACKET {
    struct {
        struct {
            struct {
                UCHAR Type;
            } Request;
        } bm;
    } Packet;
} WDF_USB_CONTROL_SETUP_PACKET, *PWDF_USB_CONTROL_SETUP_PACKET;

typedef struct _WDF_REQUEST_SEND_OPTIONS {
    ULONG    Size;
    ULONG    Flags;
    LONGLONG Timeout;
} WDF_REQUEST_SEND_OPTIONS, *PWDF_REQUEST_SEND_OPTIONS;

#define WDF_REQUEST_SEND_OPTION_TIMEOUT 0x00000001u
#define WDF_REL_TIMEOUT_IN_SEC(Time)    ((LONGLONG)(Time) * -10000000LL)
#define AMT_PTP_USB_CONTROL_TIMEOUT     WDF_REL_TIMEOUT_IN_SEC(3)

#define BmRequestDeviceToHost 1
#define BmRequestToInterface  1
#define BmRequestClass        1

#define WDF_MEMORY_DESCRIPTOR_INIT_BUFFER(desc, buf, sz) \
    do { (desc)->Buffer = (buf); (desc)->Size = (ULONG)(sz); } while (0)

#define WDF_USB_CONTROL_SETUP_PACKET_INIT(pkt, dir, rec, req, val, idx) \
    do { (void)(pkt); (void)(dir); (void)(rec); (void)(req); (void)(val); (void)(idx); } while (0)

#define WDF_REQUEST_SEND_OPTIONS_INIT(opts, flags) \
    do { \
        RtlZeroMemory((opts), sizeof(WDF_REQUEST_SEND_OPTIONS)); \
        (opts)->Size = sizeof(WDF_REQUEST_SEND_OPTIONS); \
        (opts)->Flags = (flags); \
    } while (0)

#define WDF_REQUEST_SEND_OPTIONS_SET_TIMEOUT(opts, timeout) \
    do { \
        (opts)->Flags |= WDF_REQUEST_SEND_OPTION_TIMEOUT; \
        (opts)->Timeout = (timeout); \
    } while (0)

typedef struct _PTP_SETTINGS {
    BOOL      ButtonDisabled;
    ULONG     StopPressure;
    ULONG     StopSize;
    BOOL      IgnoreButtonFinger;
    BOOL      IgnoreNearFingers;
    BOOL      PalmRejection;
    BOOL      InvertMovement;
    ULONG     FeedbackClick;
    ULONG     FeedbackRelease;
    BOOL      ThreeFingerDrag;
    ULONG     ThreeFingerDragReleaseDelayMs;
    ULONGLONG Generation;
} PTP_SETTINGS, *PPTP_SETTINGS;

typedef struct _DEVICE_CONTEXT {
    WDFUSBDEVICE   UsbDevice;
    BOOL           IsMt2;
    PTP_SETTINGS   Settings;
    HANDLE         ControlPanelPipeThread;
    HANDLE         ControlPanelPipeHandle;
    HANDLE         BatteryPipeThread;
    HANDLE         BatteryPipeHandle;
    HANDLE         ControlPanelStopEvent;
    volatile LONG  ControlPanelPipeRunning;
} DEVICE_CONTEXT, *PDEVICE_CONTEXT;

#define AmtPtpIsMagicTrackpad2(ctx) ((ctx)->IsMt2)

typedef DWORD (WINAPI *LPTHREAD_START_ROUTINE)(LPVOID);

/* -------------------------------------------------------------------------
 * Deterministic Win32 / WDF Mock State
 * ------------------------------------------------------------------------- */

typedef enum _MOCK_CLIENT_IDENTITY {
    MOCK_ID_UNPRIVILEGED = 0,
    MOCK_ID_ADMIN,
    MOCK_ID_SYSTEM,
    MOCK_ID_ANONYMOUS
} MOCK_CLIENT_IDENTITY;

typedef enum _MOCK_IO_MODE {
    MOCK_IO_SYNC = 0,
    MOCK_IO_ASYNC_OK,
    MOCK_IO_ASYNC_TIMEOUT,
    MOCK_IO_ASYNC_STOP_WAIT,
    MOCK_IO_FAIL_BROKEN_PIPE
} MOCK_IO_MODE;

typedef struct _MOCK_SESSION {
    MOCK_CLIENT_IDENTITY identity;
    BOOL                 failRevertToSelf;

    MOCK_IO_MODE         connectMode;
    MOCK_IO_MODE         readMode;
    UCHAR                requestBytes[4];
    DWORD                requestLen;

    MOCK_IO_MODE         writeMode;
    MOCK_IO_MODE         drainMode;

    /* Captured results for this session */
    BOOL                 gotResponse;
    UCHAR                responseBytes[4];
    DWORD                responseLen;
    BOOL                 disconnected;
} MOCK_SESSION;

typedef struct _MOCK_SID {
    DWORD subAuthorityCount;
    DWORD sub0;
    DWORD sub1;
} MOCK_SID;

typedef struct _MOCK_EVENT {
    pthread_mutex_t mu;
    pthread_cond_t  cv;
    BOOL            manualReset;
    BOOL            signaled;
    BOOL            closed;
    BOOL            isIdlePipe;
} MOCK_EVENT;

typedef struct _MOCK_THREAD {
    pthread_t               tid;
    LPTHREAD_START_ROUTINE  fn;
    LPVOID                  arg;
    BOOL                    joined;
} MOCK_THREAD;

#define MAX_MOCK_SESSIONS 16

static struct {
    /* Settings */
    ULONG allowNonAdminAccess;
    ULONG feedbackClickSetting;
    ULONG feedbackReleaseSetting;
    UCHAR batteryReportId;
    UCHAR batteryRawFlags;
    UCHAR batteryLevel;
    ULONG batteryReportLen;
    BOOL  testBatteryPipe;

    /* Sessions queued for the pipe server */
    MOCK_SESSION sessions[MAX_MOCK_SESSIONS];
    int          sessionCount;
    int          sessionIndex;
    int          readPhase; /* 0 = request read, 1 = post-write drain read */

    /* Runtime state */
    BOOL         impersonating;
    MOCK_CLIENT_IDENTITY impersonatedId;
    int          activeSids;
    int          activeEvents;
    int          activeControlPipeHandles;
    int          activeBatteryPipeHandles;
    int          activePipeHandles;
    int          activeSdAllocs;

    /* Recorded observations */
    int          createNamedPipeCount;
    DWORD        lastOpenMode;
    DWORD        lastPipeMode;
    DWORD        lastMaxInstances;
    BOOL         lastPipeHadCustomSd;

    int          impersonateCallCount;
    int          revertCallCount;
    int          disconnectCallCount;
    int          cancelIoExCallCount;
    int          reapGetOverlappedCount;
    int          timeoutWaitCount;
    DWORD        lastReadTimeoutMs;
    DWORD        lastWriteTimeoutMs;
    DWORD        lastDrainTimeoutMs;

    int          loadSettingsCount;
    NTSTATUS     loadSettingsStatus;
    int          applyHapticFeedbackCount;
    int          setHapticFeedbackCount;
    NTSTATUS     setHapticFeedbackStatus;
    ULONG        lastFeedbackClick;
    ULONG        lastFeedbackRelease;
    int          activeHapticTransfers;
    int          interleavedHapticTransfers;
    int          tornHapticPairs;
    ULONG        lastClickTransferValue;
    ULONG        lastReleaseTransferValue;
    ULONG        appliedClickHistory[16];
    ULONG        appliedReleaseHistory[16];
    int          appliedPairCount;
    BOOL         pauseBetweenClickAndReleaseOnce;
    MOCK_EVENT*  pausedBetweenTransfersEvent;
    MOCK_EVENT*  resumeBetweenTransfersEvent;
    MOCK_EVENT*  afterLoadSettingsEvent;
    int          actuateCount;
    ULONG        lastActuateStrength;
    int          batteryControlTransferCount;
    BOOL         lastBatteryTransferHadOptions;
    ULONG        lastBatteryTransferOptionsSize;
    ULONG        lastBatteryTransferFlags;
    LONGLONG     lastBatteryTransferTimeout;

    /* Blocking hook for orderly stop tests */
    BOOL         blockConnectUntilStop;
    BOOL         blockReadUntilStop;
    MOCK_EVENT*  workerEnteredWaitEvent;

    /* Thread-local-ish last error (single worker thread in tests) */
    DWORD        lastError;
    DWORD        pendingWaitMode; /* tracks what the current pending op expects */
    DWORD        pendingBytes;
    BOOL         pendingOpIsConnect;
    BOOL         pendingOpIsRead;
    BOOL         pendingOpIsWrite;
    BOOL         pendingOpIsDrain;
    BOOL         pendingOpCancelled;

    ULONGLONG    fakeClockMs;
    pthread_mutex_t mu;
    pthread_mutex_t settingsLock;
    pthread_mutex_t hapticFeedbackLock;
} g_mock;

static __thread BOOL g_tlsImpersonating = FALSE;

static void mock_reset(void)
{
    memset(&g_mock, 0, sizeof(g_mock));
    pthread_mutex_init(&g_mock.mu, NULL);
    pthread_mutex_init(&g_mock.settingsLock, NULL);
    pthread_mutex_init(&g_mock.hapticFeedbackLock, NULL);
    g_tlsImpersonating = FALSE;
    g_mock.feedbackClickSetting = 0x08081E;
    g_mock.batteryReportId = 0x90;
    g_mock.batteryRawFlags = 0x00;
    g_mock.batteryReportLen = 3;
    g_mock.feedbackReleaseSetting = 0x020218;
    g_mock.batteryLevel = 87;
    g_mock.fakeClockMs = 1000;
}

static MOCK_EVENT* mock_event_create(BOOL manualReset, BOOL initialState)
{
    MOCK_EVENT* ev = (MOCK_EVENT*)calloc(1, sizeof(MOCK_EVENT));
    assert(ev != NULL);
    pthread_mutex_init(&ev->mu, NULL);
    pthread_cond_init(&ev->cv, NULL);
    ev->manualReset = manualReset;
    ev->signaled = initialState;
    return ev;
}

/* -------------------------------------------------------------------------
 * Mock Win32 / WDF API Implementations
 * ------------------------------------------------------------------------- */

static __thread DWORD g_tlsLastError = 0;

static DWORD GetLastError(void) { return g_tlsLastError; }
static void SetMockLastError(DWORD err) { g_tlsLastError = err; }

static BOOL QueryPerformanceCounter(LARGE_INTEGER* out)
{
    g_mock.fakeClockMs += 25;
    out->QuadPart = (LONGLONG)(g_mock.fakeClockMs * 1000);
    return TRUE;
}

static BOOL QueryPerformanceFrequency(LARGE_INTEGER* out)
{
    out->QuadPart = 1000000;
    return TRUE;
}

static void Sleep(DWORD ms)
{
    g_mock.fakeClockMs += ms;
}

static ULONG ReadSettingValue(LPCWSTR name, ULONG defaultValue)
{
    if (wcscmp(name, L"AllowNonAdminAccess") == 0) {
        return g_mock.allowNonAdminAccess;
    }
    if (wcscmp(name, L"FeedbackClick") == 0) {
        return g_mock.feedbackClickSetting;
    }
    if (wcscmp(name, L"FeedbackRelease") == 0) {
        return g_mock.feedbackReleaseSetting;
    }
    return defaultValue;
}

static NTSTATUS AmtPtpLoadSettings(PDEVICE_CONTEXT ctx, BOOLEAN useDefaultsOnOpenFailure)
{
    MOCK_EVENT* notifyEv;

    /* Must NEVER be called while impersonating a pipe client! */
    assert(!g_tlsImpersonating);
    pthread_mutex_lock(&g_mock.settingsLock);
    g_mock.loadSettingsCount++;
    if (!NT_SUCCESS(g_mock.loadSettingsStatus)) {
        assert(!useDefaultsOnOpenFailure);
        pthread_mutex_unlock(&g_mock.settingsLock);
        return g_mock.loadSettingsStatus;
    }
    ctx->Settings.FeedbackClick = g_mock.feedbackClickSetting;
    ctx->Settings.FeedbackRelease = g_mock.feedbackReleaseSetting;
    ctx->Settings.Generation++;
    notifyEv = g_mock.afterLoadSettingsEvent;
    pthread_mutex_unlock(&g_mock.settingsLock);

    if (notifyEv != NULL) {
        pthread_mutex_lock(&notifyEv->mu);
        notifyEv->signaled = TRUE;
        pthread_cond_broadcast(&notifyEv->cv);
        pthread_mutex_unlock(&notifyEv->mu);
    }
    return STATUS_SUCCESS;
}

static VOID AmtPtpGetSettings(PDEVICE_CONTEXT ctx, PPTP_SETTINGS settings)
{
    assert(!g_tlsImpersonating);
    pthread_mutex_lock(&g_mock.settingsLock);
    *settings = ctx->Settings;
    pthread_mutex_unlock(&g_mock.settingsLock);
}

static NTSTATUS AmtPtpSetHapticFeedbackLocked(PDEVICE_CONTEXT ctx, ULONG click, ULONG release)
{
    BOOL shouldPause = FALSE;
    MOCK_EVENT* pausedEv = NULL;
    MOCK_EVENT* resumeEv = NULL;
    NTSTATUS status;

    (void)ctx;
    /* Must NEVER be called while impersonating a pipe client! */
    assert(!g_tlsImpersonating);

    /* Simulate 0x0322 (click) transfer */
    pthread_mutex_lock(&g_mock.mu);
    g_mock.activeHapticTransfers++;
    if (g_mock.activeHapticTransfers > 1) {
        g_mock.interleavedHapticTransfers++;
    }
    g_mock.lastClickTransferValue = click;
    if (g_mock.pauseBetweenClickAndReleaseOnce) {
        g_mock.pauseBetweenClickAndReleaseOnce = FALSE;
        shouldPause = TRUE;
        pausedEv = g_mock.pausedBetweenTransfersEvent;
        resumeEv = g_mock.resumeBetweenTransfersEvent;
    }
    pthread_mutex_unlock(&g_mock.mu);

    if (shouldPause) {
        if (pausedEv != NULL) {
            pthread_mutex_lock(&pausedEv->mu);
            pausedEv->signaled = TRUE;
            pthread_cond_broadcast(&pausedEv->cv);
            pthread_mutex_unlock(&pausedEv->mu);
        }
        if (resumeEv != NULL) {
            pthread_mutex_lock(&resumeEv->mu);
            while (!resumeEv->signaled) {
                pthread_cond_wait(&resumeEv->cv, &resumeEv->mu);
            }
            pthread_mutex_unlock(&resumeEv->mu);
        }
    }

    /* Simulate 0x0323 (release) transfer */
    pthread_mutex_lock(&g_mock.mu);
    if (g_mock.lastClickTransferValue != click) {
        g_mock.tornHapticPairs++;
    }
    g_mock.lastReleaseTransferValue = release;
    g_mock.setHapticFeedbackCount++;
    g_mock.lastFeedbackClick = click;
    g_mock.lastFeedbackRelease = release;
    if (g_mock.appliedPairCount < 16) {
        g_mock.appliedClickHistory[g_mock.appliedPairCount] = click;
        g_mock.appliedReleaseHistory[g_mock.appliedPairCount] = release;
    }
    g_mock.appliedPairCount++;
    g_mock.activeHapticTransfers--;
    status = g_mock.setHapticFeedbackStatus;
    pthread_mutex_unlock(&g_mock.mu);

    return status;
}

static NTSTATUS AmtPtpSetHapticFeedback(PDEVICE_CONTEXT ctx, ULONG click, ULONG release)
{
    NTSTATUS status;

    assert(!g_tlsImpersonating);
    pthread_mutex_lock(&g_mock.hapticFeedbackLock);
    status = AmtPtpSetHapticFeedbackLocked(ctx, click, release);
    pthread_mutex_unlock(&g_mock.hapticFeedbackLock);
    return status;
}

static NTSTATUS AmtPtpApplyHapticFeedback(PDEVICE_CONTEXT ctx)
{
    PTP_SETTINGS settings;
    NTSTATUS status;

    /* Lock order: HapticFeedbackLock -> SettingsLock */
    assert(!g_tlsImpersonating);
    pthread_mutex_lock(&g_mock.hapticFeedbackLock);
    pthread_mutex_lock(&g_mock.mu);
    g_mock.applyHapticFeedbackCount++;
    pthread_mutex_unlock(&g_mock.mu);
    AmtPtpGetSettings(ctx, &settings);
    status = AmtPtpSetHapticFeedbackLocked(ctx, settings.FeedbackClick, settings.FeedbackRelease);
    pthread_mutex_unlock(&g_mock.hapticFeedbackLock);
    return status;
}

static VOID AmtPtpResetThreeFingerDrag(PDEVICE_CONTEXT ctx)
{
    (void)ctx;
    /* Must NEVER be called while impersonating a pipe client! */
    assert(!g_mock.impersonating);
}

static NTSTATUS AmtPtpActuate(PDEVICE_CONTEXT ctx, ULONG feedback)
{
    (void)ctx;
    assert(!g_mock.impersonating);
    g_mock.actuateCount++;
    g_mock.lastActuateStrength = feedback;
    return STATUS_SUCCESS;
}

static NTSTATUS WdfUsbTargetDeviceSendControlTransferSynchronously(
    WDFUSBDEVICE dev,
    PVOID req,
    PWDF_REQUEST_SEND_OPTIONS opts,
    PWDF_USB_CONTROL_SETUP_PACKET pkt,
    PWDF_MEMORY_DESCRIPTOR mem,
    ULONG* cbTransferred)
{
    UCHAR* buf;
    (void)dev; (void)req; (void)pkt;
    assert(!g_mock.impersonating);
    g_mock.batteryControlTransferCount++;
    g_mock.lastBatteryTransferHadOptions = (opts != NULL);
    if (opts != NULL) {
        g_mock.lastBatteryTransferOptionsSize = opts->Size;
        g_mock.lastBatteryTransferFlags = opts->Flags;
        g_mock.lastBatteryTransferTimeout = opts->Timeout;
    } else {
        g_mock.lastBatteryTransferOptionsSize = 0;
        g_mock.lastBatteryTransferFlags = 0;
        g_mock.lastBatteryTransferTimeout = 0;
    }
    buf = (UCHAR*)mem->Buffer;
    buf[0] = g_mock.batteryReportId;
    buf[1] = g_mock.batteryRawFlags;
    buf[2] = g_mock.batteryLevel;
    *cbTransferred = g_mock.batteryReportLen;
    return STATUS_SUCCESS;
}

static LONG InterlockedExchange(volatile LONG* target, LONG value)
{
    return __sync_lock_test_and_set(target, value);
}

static LONG InterlockedCompareExchange(volatile LONG* target, LONG exchange, LONG comparand)
{
    return __sync_val_compare_and_swap(target, comparand, exchange);
}

static PVOID InterlockedExchangePointer(PVOID volatile* target, PVOID value)
{
    return __sync_lock_test_and_set(target, value);
}

static BOOL AllocateAndInitializeSid(
    SID_IDENTIFIER_AUTHORITY* auth,
    BYTE subCount,
    DWORD sub0, DWORD sub1, DWORD sub2, DWORD sub3,
    DWORD sub4, DWORD sub5, DWORD sub6, DWORD sub7,
    PSID* pSid)
{
    MOCK_SID* sid;
    (void)auth; (void)sub2; (void)sub3; (void)sub4; (void)sub5; (void)sub6; (void)sub7;
    sid = (MOCK_SID*)calloc(1, sizeof(MOCK_SID));
    assert(sid != NULL);
    sid->subAuthorityCount = subCount;
    sid->sub0 = sub0;
    sid->sub1 = sub1;
    *pSid = sid;
    g_mock.activeSids++;
    return TRUE;
}

static PVOID FreeSid(PSID pSid)
{
    assert(pSid != NULL);
    free(pSid);
    g_mock.activeSids--;
    return NULL;
}

static BOOL ImpersonateNamedPipeClient(HANDLE hPipe)
{
    MOCK_SESSION* s;
    (void)hPipe;
    assert(g_mock.sessionIndex < g_mock.sessionCount);
    s = &g_mock.sessions[g_mock.sessionIndex];
    g_mock.impersonateCallCount++;

    if (s->identity == MOCK_ID_ANONYMOUS) {
        g_mock.lastError = ERROR_CANT_OPEN_ANONYMOUS;
        return FALSE;
    }

    g_mock.impersonating = TRUE;
    g_tlsImpersonating = TRUE;
    g_mock.impersonatedId = s->identity;
    return TRUE;
}

static BOOL CheckTokenMembership(HANDLE token, PSID sidToCheck, BOOL* isMember)
{
    MOCK_SID* sid = (MOCK_SID*)sidToCheck;
    (void)token;
    assert(g_tlsImpersonating);
    *isMember = FALSE;

    if (sid->subAuthorityCount == 2 &&
        sid->sub0 == SECURITY_BUILTIN_DOMAIN_RID &&
        sid->sub1 == DOMAIN_ALIAS_RID_ADMINS) {
        *isMember = (g_mock.impersonatedId == MOCK_ID_ADMIN) ? TRUE : FALSE;
        return TRUE;
    }
    if (sid->subAuthorityCount == 1 &&
        sid->sub0 == SECURITY_LOCAL_SYSTEM_RID) {
        *isMember = (g_mock.impersonatedId == MOCK_ID_SYSTEM) ? TRUE : FALSE;
        return TRUE;
    }
    return TRUE;
}

static BOOL RevertToSelf(void)
{
    MOCK_SESSION* s;
    assert(g_tlsImpersonating);
    s = &g_mock.sessions[g_mock.sessionIndex];
    g_mock.revertCallCount++;
    if (s->failRevertToSelf) {
        SetMockLastError(ERROR_ACCESS_DENIED);
        /* Deliberately leave g_mock.impersonating == TRUE to verify fail-closed! */
        return FALSE;
    }
    g_mock.impersonating = FALSE;
    g_tlsImpersonating = FALSE;
    return TRUE;
}

static BOOL ConvertStringSecurityDescriptorToSecurityDescriptorW(
    LPCWSTR sddl, DWORD rev, PVOID* outSd, ULONG* outLen)
{
    (void)sddl; (void)rev; (void)outLen;
    *outSd = malloc(16);
    assert(*outSd != NULL);
    pthread_mutex_lock(&g_mock.mu);
    g_mock.activeSdAllocs++;
    pthread_mutex_unlock(&g_mock.mu);
    return TRUE;
}

static PVOID LocalFree(PVOID mem)
{
    free(mem);
    pthread_mutex_lock(&g_mock.mu);
    g_mock.activeSdAllocs--;
    pthread_mutex_unlock(&g_mock.mu);
    return NULL;
}

static HANDLE CreateEventW(PVOID sec, BOOL manualReset, BOOL initialState, LPCWSTR name)
{
    MOCK_EVENT* ev;
    (void)sec; (void)name;
    ev = mock_event_create(manualReset, initialState);
    pthread_mutex_lock(&g_mock.mu);
    g_mock.activeEvents++;
    pthread_mutex_unlock(&g_mock.mu);
    return (HANDLE)ev;
}

static BOOL SetEvent(HANDLE hEvent)
{
    MOCK_EVENT* ev = (MOCK_EVENT*)hEvent;
    pthread_mutex_lock(&ev->mu);
    ev->signaled = TRUE;
    pthread_cond_broadcast(&ev->cv);
    pthread_mutex_unlock(&ev->mu);
    return TRUE;
}

static BOOL ResetEvent(HANDLE hEvent)
{
    MOCK_EVENT* ev = (MOCK_EVENT*)hEvent;
    pthread_mutex_lock(&ev->mu);
    ev->signaled = FALSE;
    pthread_mutex_unlock(&ev->mu);
    return TRUE;
}

static int g_pipeToken = 0x50495045; /* sentinel address for control pipe handle */
static int g_batteryPipeToken = 0x42415454; /* sentinel address for battery pipe handle */

static BOOL is_target_pipe(HANDLE hPipe)
{
    BOOL isBattery = (hPipe == (HANDLE)&g_batteryPipeToken) ? TRUE : FALSE;
    return (isBattery == g_mock.testBatteryPipe) ? TRUE : FALSE;
}

static HANDLE CreateNamedPipeW(
    LPCWSTR name, DWORD openMode, DWORD pipeMode, DWORD maxInst,
    DWORD outBuf, DWORD inBuf, DWORD defTimeout, LPSECURITY_ATTRIBUTES sec)
{
    BOOL isBattery = (name != NULL && wcsstr(name, L"Battery") != NULL) ? TRUE : FALSE;
    (void)outBuf; (void)inBuf; (void)defTimeout;
    pthread_mutex_lock(&g_mock.mu);
    if (isBattery == g_mock.testBatteryPipe) {
        g_mock.createNamedPipeCount++;
        g_mock.lastOpenMode = openMode;
        g_mock.lastPipeMode = pipeMode;
        g_mock.lastMaxInstances = maxInst;
        g_mock.lastPipeHadCustomSd = (sec != NULL && sec->lpSecurityDescriptor != NULL) ? TRUE : FALSE;
    }
    if (isBattery) {
        g_mock.activeBatteryPipeHandles++;
    } else {
        g_mock.activeControlPipeHandles++;
    }
    g_mock.activePipeHandles++;
    pthread_mutex_unlock(&g_mock.mu);
    return isBattery ? (HANDLE)&g_batteryPipeToken : (HANDLE)&g_pipeToken;
}

static BOOL ConnectNamedPipe(HANDLE hPipe, LPOVERLAPPED ov)
{
    MOCK_SESSION* s;
    if (!is_target_pipe(hPipe)) {
        if (ov != NULL && ov->hEvent != NULL) {
            ((MOCK_EVENT*)ov->hEvent)->isIdlePipe = TRUE;
        }
        SetMockLastError(ERROR_IO_PENDING);
        return FALSE;
    }
    assert(!g_mock.impersonating);

    g_mock.readPhase = 0;
    g_mock.pendingOpIsConnect = FALSE;
    g_mock.pendingOpIsRead = FALSE;
    g_mock.pendingOpIsWrite = FALSE;
    g_mock.pendingOpIsDrain = FALSE;
    g_mock.pendingOpCancelled = FALSE;

    if (g_mock.blockConnectUntilStop) {
        g_mock.pendingOpIsConnect = TRUE;
        g_mock.pendingWaitMode = MOCK_IO_ASYNC_STOP_WAIT;
        SetMockLastError(ERROR_IO_PENDING);
        return FALSE;
    }

    if (g_mock.sessionIndex >= g_mock.sessionCount) {
        /* No more sessions; simulate waiting until stop */
        g_mock.pendingOpIsConnect = TRUE;
        g_mock.pendingWaitMode = MOCK_IO_ASYNC_STOP_WAIT;
        SetMockLastError(ERROR_IO_PENDING);
        return FALSE;
    }

    s = &g_mock.sessions[g_mock.sessionIndex];
    if (s->connectMode == MOCK_IO_SYNC) {
        SetMockLastError(ERROR_PIPE_CONNECTED);
        return FALSE;
    }
    g_mock.pendingOpIsConnect = TRUE;
    g_mock.pendingWaitMode = (DWORD)s->connectMode;
    SetMockLastError(ERROR_IO_PENDING);
    return FALSE;
}

static BOOL ReadFile(HANDLE hPipe, LPVOID buf, DWORD len, DWORD* bytesRead, LPOVERLAPPED ov)
{
    MOCK_SESSION* s;
    (void)hPipe; (void)ov;
    assert(!g_mock.impersonating);
    s = &g_mock.sessions[g_mock.sessionIndex];

    g_mock.pendingOpIsConnect = FALSE;
    g_mock.pendingOpIsRead = FALSE;
    g_mock.pendingOpIsWrite = FALSE;
    g_mock.pendingOpIsDrain = FALSE;
    g_mock.pendingOpCancelled = FALSE;

    if (g_mock.readPhase == 0) {
        g_mock.readPhase = 1;
        if (g_mock.blockReadUntilStop) {
            g_mock.pendingOpIsRead = TRUE;
            g_mock.pendingWaitMode = MOCK_IO_ASYNC_STOP_WAIT;
            SetMockLastError(ERROR_IO_PENDING);
            return FALSE;
        }
        if (s->readMode == MOCK_IO_FAIL_BROKEN_PIPE) {
            SetMockLastError(ERROR_BROKEN_PIPE);
            return FALSE;
        }
        if (s->readMode == MOCK_IO_SYNC) {
            DWORD n = s->requestLen < len ? s->requestLen : len;
            memcpy(buf, s->requestBytes, n);
            *bytesRead = n;
            return TRUE;
        }
        if (s->readMode == MOCK_IO_ASYNC_OK) {
            DWORD n = s->requestLen < len ? s->requestLen : len;
            memcpy(buf, s->requestBytes, n);
            g_mock.pendingBytes = n;
            g_mock.pendingOpIsRead = TRUE;
            g_mock.pendingWaitMode = MOCK_IO_ASYNC_OK;
            SetMockLastError(ERROR_IO_PENDING);
            return FALSE;
        }
        /* MOCK_IO_ASYNC_TIMEOUT or MOCK_IO_ASYNC_STOP_WAIT */
        g_mock.pendingOpIsRead = TRUE;
        g_mock.pendingWaitMode = (DWORD)s->readMode;
        SetMockLastError(ERROR_IO_PENDING);
        return FALSE;
    }

    /* Post-write drain read */
    if (s->drainMode == MOCK_IO_SYNC || s->drainMode == MOCK_IO_FAIL_BROKEN_PIPE) {
        SetMockLastError(ERROR_BROKEN_PIPE);
        return FALSE;
    }
    g_mock.pendingOpIsDrain = TRUE;
    g_mock.pendingWaitMode = (DWORD)s->drainMode;
    SetMockLastError(ERROR_IO_PENDING);
    return FALSE;
}

static BOOL WriteFile(HANDLE hPipe, LPCVOID buf, DWORD len, DWORD* bytesWritten, LPOVERLAPPED ov)
{
    MOCK_SESSION* s;
    (void)hPipe; (void)ov;
    assert(!g_mock.impersonating);
    s = &g_mock.sessions[g_mock.sessionIndex];

    g_mock.pendingOpIsConnect = FALSE;
    g_mock.pendingOpIsRead = FALSE;
    g_mock.pendingOpIsWrite = FALSE;
    g_mock.pendingOpIsDrain = FALSE;
    g_mock.pendingOpCancelled = FALSE;

    if (s->writeMode == MOCK_IO_SYNC) {
        if (len == 2 || len == 4) {
            memcpy(s->responseBytes, buf, len);
            s->responseLen = len;
            s->gotResponse = TRUE;
        }
        *bytesWritten = len;
        return TRUE;
    }
    if (s->writeMode == MOCK_IO_ASYNC_OK) {
        if (len == 2 || len == 4) {
            memcpy(s->responseBytes, buf, len);
            s->responseLen = len;
            s->gotResponse = TRUE;
        }
        g_mock.pendingBytes = len;
        g_mock.pendingOpIsWrite = TRUE;
        g_mock.pendingWaitMode = MOCK_IO_ASYNC_OK;
        SetMockLastError(ERROR_IO_PENDING);
        return FALSE;
    }
    g_mock.pendingOpIsWrite = TRUE;
    g_mock.pendingWaitMode = (DWORD)s->writeMode;
    SetMockLastError(ERROR_IO_PENDING);
    return FALSE;
}

static DWORD WaitForMultipleObjects(DWORD count, const HANDLE* handles, BOOL waitAll, DWORD timeoutMs)
{
    MOCK_EVENT* ioEv;
    MOCK_EVENT* stopEv;
    (void)count; (void)waitAll;
    ioEv = (MOCK_EVENT*)handles[0];
    stopEv = (MOCK_EVENT*)handles[1];

    if (ioEv != NULL && ioEv->isIdlePipe) {
        pthread_mutex_lock(&stopEv->mu);
        while (!stopEv->signaled) {
            pthread_cond_wait(&stopEv->cv, &stopEv->mu);
        }
        pthread_mutex_unlock(&stopEv->mu);
        return WAIT_OBJECT_0 + 1;
    }

    if (g_mock.pendingOpIsRead) {
        g_mock.lastReadTimeoutMs = timeoutMs;
    } else if (g_mock.pendingOpIsWrite) {
        g_mock.lastWriteTimeoutMs = timeoutMs;
    } else if (g_mock.pendingOpIsDrain) {
        g_mock.lastDrainTimeoutMs = timeoutMs;
    }

    if (g_mock.pendingWaitMode == MOCK_IO_ASYNC_OK) {
        return WAIT_OBJECT_0;
    }
    if (g_mock.pendingWaitMode == MOCK_IO_ASYNC_TIMEOUT) {
        g_mock.timeoutWaitCount++;
        return WAIT_TIMEOUT;
    }

    /* MOCK_IO_ASYNC_STOP_WAIT: block until stopEv is signaled */
    if (g_mock.workerEnteredWaitEvent != NULL) {
        SetEvent((HANDLE)g_mock.workerEnteredWaitEvent);
    }

    pthread_mutex_lock(&stopEv->mu);
    while (!stopEv->signaled) {
        pthread_cond_wait(&stopEv->cv, &stopEv->mu);
    }
    pthread_mutex_unlock(&stopEv->mu);
    return WAIT_OBJECT_0 + 1;
}

static BOOL CancelIoEx(HANDLE hPipe, LPOVERLAPPED ov)
{
    assert(ov != NULL);
    pthread_mutex_lock(&g_mock.mu);
    if (hPipe == (HANDLE)&g_batteryPipeToken) {
        assert(g_mock.activeBatteryPipeHandles > 0);
    } else if (hPipe == (HANDLE)&g_pipeToken) {
        assert(g_mock.activeControlPipeHandles > 0);
    } else {
        assert(FALSE && "CancelIoEx called with unknown pipe handle");
    }
    if (is_target_pipe(hPipe)) {
        g_mock.cancelIoExCallCount++;
        g_mock.pendingOpCancelled = TRUE;
    }
    pthread_mutex_unlock(&g_mock.mu);
    return TRUE;
}

static BOOL GetOverlappedResult(HANDLE hPipe, LPOVERLAPPED ov, DWORD* transferred, BOOL wait)
{
    if (!is_target_pipe(hPipe)) {
        *transferred = 0;
        SetMockLastError(ERROR_OPERATION_ABORTED);
        return FALSE;
    }
    (void)ov;
    if (wait) {
        g_mock.reapGetOverlappedCount++;
        *transferred = 0;
        SetMockLastError(ERROR_OPERATION_ABORTED);
        return FALSE;
    }
    if (g_mock.pendingOpIsDrain) {
        *transferred = 0;
        SetMockLastError(ERROR_BROKEN_PIPE);
        return FALSE;
    }
    *transferred = g_mock.pendingBytes;
    return TRUE;
}

static BOOL DisconnectNamedPipe(HANDLE hPipe)
{
    if (!is_target_pipe(hPipe)) {
        return TRUE;
    }
    assert(!g_mock.impersonating);
    g_mock.disconnectCallCount++;
    if (g_mock.sessionIndex < g_mock.sessionCount) {
        g_mock.sessions[g_mock.sessionIndex].disconnected = TRUE;
        g_mock.sessionIndex++;
    }
    return TRUE;
}

static void* mock_thread_trampoline(void* arg)
{
    MOCK_THREAD* th = (MOCK_THREAD*)arg;
    th->fn(th->arg);
    return NULL;
}

static HANDLE CreateThread(
    PVOID sec, size_t stackSize, LPTHREAD_START_ROUTINE fn,
    LPVOID param, DWORD flags, DWORD* tidOut)
{
    MOCK_THREAD* th;
    (void)sec; (void)stackSize; (void)flags; (void)tidOut;
    th = (MOCK_THREAD*)calloc(1, sizeof(MOCK_THREAD));
    assert(th != NULL);
    th->fn = fn;
    th->arg = param;
    assert(pthread_create(&th->tid, NULL, mock_thread_trampoline, th) == 0);
    return (HANDLE)th;
}

static DWORD WaitForSingleObject(HANDLE hHandle, DWORD timeoutMs)
{
    MOCK_THREAD* th = (MOCK_THREAD*)hHandle;
    (void)timeoutMs;
    if (!th->joined) {
        assert(pthread_join(th->tid, NULL) == 0);
        th->joined = TRUE;
    }
    return WAIT_OBJECT_0;
}

/* Track thread handles so CloseHandle cleans up threads, pipe handles, and events. */
#define CloseHandle MockCloseHandle

static MOCK_THREAD* g_activeThreads[8];
static int g_activeThreadCount = 0;

static HANDLE MockCreateThread(
    PVOID sec, size_t stackSize, LPTHREAD_START_ROUTINE fn,
    LPVOID param, DWORD flags, DWORD* tidOut)
{
    HANDLE h = CreateThread(sec, stackSize, fn, param, flags, tidOut);
    pthread_mutex_lock(&g_mock.mu);
    g_activeThreads[g_activeThreadCount++] = (MOCK_THREAD*)h;
    pthread_mutex_unlock(&g_mock.mu);
    return h;
}

#define CreateThread MockCreateThread

static BOOL MockCloseHandle(HANDLE hHandle)
{
    int i;
    if (hHandle == NULL || hHandle == INVALID_HANDLE_VALUE) {
        return FALSE;
    }
    if (hHandle == (HANDLE)&g_pipeToken || hHandle == (HANDLE)&g_batteryPipeToken) {
        pthread_mutex_lock(&g_mock.mu);
        if (hHandle == (HANDLE)&g_batteryPipeToken) {
            g_mock.activeBatteryPipeHandles--;
        } else {
            g_mock.activeControlPipeHandles--;
        }
        g_mock.activePipeHandles--;
        pthread_mutex_unlock(&g_mock.mu);
        return TRUE;
    }
    pthread_mutex_lock(&g_mock.mu);
    for (i = 0; i < g_activeThreadCount; i++) {
        if ((HANDLE)g_activeThreads[i] == hHandle) {
            MOCK_THREAD* th = g_activeThreads[i];
            g_activeThreads[i] = g_activeThreads[--g_activeThreadCount];
            pthread_mutex_unlock(&g_mock.mu);
            free(th);
            return TRUE;
        }
    }
    pthread_mutex_unlock(&g_mock.mu);
    /* Otherwise it's a MOCK_EVENT */
    {
        MOCK_EVENT* ev = (MOCK_EVENT*)hHandle;
        pthread_mutex_destroy(&ev->mu);
        pthread_cond_destroy(&ev->cv);
        free(ev);
        pthread_mutex_lock(&g_mock.mu);
        g_mock.activeEvents--;
        pthread_mutex_unlock(&g_mock.mu);
    }
    return TRUE;
}

/* -------------------------------------------------------------------------
 * Include the production ControlPanel.c directly under test
 * ------------------------------------------------------------------------- */
#include "../AmtPtpDeviceUsbUm/ControlPanel.c"

/* -------------------------------------------------------------------------
 * Test Helpers
 * ------------------------------------------------------------------------- */

static void run_sessions_and_stop(PDEVICE_CONTEXT devCtx)
{
    MOCK_EVENT* waitEv = mock_event_create(TRUE, FALSE);
    g_mock.workerEnteredWaitEvent = waitEv;

    assert(AmtPtpControlPanelPipeStart(devCtx) == STATUS_SUCCESS);

    /* Wait until worker finishes all queued sessions and blocks on ConnectNamedPipe */
    pthread_mutex_lock(&waitEv->mu);
    while (!waitEv->signaled) {
        pthread_cond_wait(&waitEv->cv, &waitEv->mu);
    }
    pthread_mutex_unlock(&waitEv->mu);

    AmtPtpControlPanelPipeStop(devCtx);

    g_mock.workerEnteredWaitEvent = NULL;
    pthread_mutex_destroy(&waitEv->mu);
    pthread_cond_destroy(&waitEv->cv);
    free(waitEv);
}

/* -------------------------------------------------------------------------
 * Test Cases
 * ------------------------------------------------------------------------- */

static void test_elevated_reload(void)
{
    DEVICE_CONTEXT ctx;
    mock_reset();
    memset(&ctx, 0, sizeof(ctx));
    ctx.IsMt2 = TRUE;
    ctx.Settings.Generation = 1;
    g_mock.allowNonAdminAccess = 1;
    g_mock.feedbackClickSetting = 0x060617;
    g_mock.feedbackReleaseSetting = 0x010110;

    /* Session 0: Elevated Admin sends RELOAD_SETTINGS (0x00) */
    g_mock.sessions[0].identity = MOCK_ID_ADMIN;
    g_mock.sessions[0].connectMode = MOCK_IO_ASYNC_OK;
    g_mock.sessions[0].readMode = MOCK_IO_ASYNC_OK;
    g_mock.sessions[0].requestBytes[0] = CONTROLPANEL_CMD_RELOAD_SETTINGS;
    g_mock.sessions[0].requestLen = 1;
    g_mock.sessions[0].writeMode = MOCK_IO_ASYNC_OK;
    g_mock.sessions[0].drainMode = MOCK_IO_ASYNC_OK;

    /* Session 1: SYSTEM sends GET_BATTERY_LEVEL (0x01) */
    g_mock.sessions[1].identity = MOCK_ID_SYSTEM;
    g_mock.sessions[1].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[1].readMode = MOCK_IO_SYNC;
    g_mock.sessions[1].requestBytes[0] = CONTROLPANEL_CMD_GET_BATTERY_LEVEL;
    g_mock.sessions[1].requestLen = 1;
    g_mock.sessions[1].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[1].drainMode = MOCK_IO_SYNC;
    g_mock.sessionCount = 2;

    run_sessions_and_stop(&ctx);

    assert(g_mock.sessions[0].gotResponse);
    assert(g_mock.sessions[0].responseBytes[0] == CONTROLPANEL_STATUS_OK);
    assert(g_mock.sessions[0].responseBytes[1] == 0);
    assert(g_mock.loadSettingsCount == 1);
    assert(g_mock.setHapticFeedbackCount == 1);
    assert(g_mock.lastFeedbackClick == 0x060617);
    assert(g_mock.lastFeedbackRelease == 0x010110);
    assert(ctx.Settings.Generation == 2);

    assert(g_mock.sessions[1].gotResponse);
    assert(g_mock.sessions[1].responseBytes[0] == CONTROLPANEL_STATUS_OK);
    assert(g_mock.sessions[1].responseBytes[1] == 87);
    assert(g_mock.batteryControlTransferCount == 1);
    assert(g_mock.lastBatteryTransferHadOptions);
    assert(g_mock.lastBatteryTransferOptionsSize == sizeof(WDF_REQUEST_SEND_OPTIONS));
    assert((g_mock.lastBatteryTransferFlags & WDF_REQUEST_SEND_OPTION_TIMEOUT) != 0);
    assert(g_mock.lastBatteryTransferTimeout == AMT_PTP_USB_CONTROL_TIMEOUT);

    assert(g_mock.impersonateCallCount == 2);
    assert(g_mock.revertCallCount == 2);
    assert(!g_mock.impersonating);
    assert(g_mock.createNamedPipeCount == 1);
    assert(g_mock.activeSids == 0);
    assert(ctx.ControlPanelPipeThread == NULL);
    assert(ctx.ControlPanelPipeHandle == NULL);
    assert(ctx.BatteryPipeThread == NULL);
    assert(ctx.BatteryPipeHandle == NULL);
    assert(g_mock.activeControlPipeHandles == 0);
    assert(g_mock.activeBatteryPipeHandles == 0);
    assert(g_mock.activePipeHandles == 0);
    assert(g_mock.activeEvents == 0);
    assert(g_mock.activeSdAllocs == 0);
    printf("PASS: test_elevated_reload\n");
}

static void test_ordinary_haptic_access(void)
{
    DEVICE_CONTEXT ctx;
    mock_reset();
    memset(&ctx, 0, sizeof(ctx));
    ctx.IsMt2 = TRUE;
    ctx.Settings.FeedbackClick = 0x040415;
    g_mock.allowNonAdminAccess = 1;
    g_mock.feedbackClickSetting = 0x040415;

    /* Session 0: Anonymous haptic client (like tools/haptic_test.py) sends 4-byte ACTUATE */
    g_mock.sessions[0].identity = MOCK_ID_ANONYMOUS;
    g_mock.sessions[0].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[0].readMode = MOCK_IO_SYNC;
    g_mock.sessions[0].requestBytes[0] = CONTROLPANEL_CMD_ACTUATE;
    g_mock.sessions[0].requestBytes[1] = 0x17;
    g_mock.sessions[0].requestBytes[2] = 0x06;
    g_mock.sessions[0].requestBytes[3] = 0x06;
    g_mock.sessions[0].requestLen = 4;
    g_mock.sessions[0].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[0].drainMode = MOCK_IO_SYNC;

    /* Session 1: Unprivileged interactive user sends 1-byte ACTUATE (default strength) */
    g_mock.sessions[1].identity = MOCK_ID_UNPRIVILEGED;
    g_mock.sessions[1].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[1].readMode = MOCK_IO_SYNC;
    g_mock.sessions[1].requestBytes[0] = CONTROLPANEL_CMD_ACTUATE;
    g_mock.sessions[1].requestLen = 1;
    g_mock.sessions[1].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[1].drainMode = MOCK_IO_SYNC;
    g_mock.sessionCount = 2;

    run_sessions_and_stop(&ctx);

    assert(g_mock.sessions[0].gotResponse);
    assert(g_mock.sessions[0].responseBytes[0] == CONTROLPANEL_STATUS_OK);
    assert(g_mock.sessions[1].gotResponse);
    assert(g_mock.sessions[1].responseBytes[0] == CONTROLPANEL_STATUS_OK);

    assert(g_mock.actuateCount == 2);
    assert(g_mock.lastActuateStrength == 0x040415);
    /* ACTUATE must not require impersonation so anonymous haptic clients work */
    assert(g_mock.impersonateCallCount == 0);
    assert(g_mock.lastPipeHadCustomSd == TRUE);
    assert(g_mock.activePipeHandles == 0);
    assert(g_mock.activeSdAllocs == 0);
    printf("PASS: test_ordinary_haptic_access\n");
}

static void test_denied_reload(void)
{
    DEVICE_CONTEXT ctx;
    mock_reset();
    memset(&ctx, 0, sizeof(ctx));
    ctx.IsMt2 = TRUE;
    ctx.Settings.Generation = 1;
    g_mock.allowNonAdminAccess = 1;

    /* Session 0: Unprivileged interactive user attempts RELOAD_SETTINGS */
    g_mock.sessions[0].identity = MOCK_ID_UNPRIVILEGED;
    g_mock.sessions[0].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[0].readMode = MOCK_IO_SYNC;
    g_mock.sessions[0].requestBytes[0] = CONTROLPANEL_CMD_RELOAD_SETTINGS;
    g_mock.sessions[0].requestLen = 1;
    g_mock.sessions[0].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[0].drainMode = MOCK_IO_SYNC;

    /* Session 1: Anonymous client attempts RELOAD_SETTINGS */
    g_mock.sessions[1].identity = MOCK_ID_ANONYMOUS;
    g_mock.sessions[1].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[1].readMode = MOCK_IO_SYNC;
    g_mock.sessions[1].requestBytes[0] = CONTROLPANEL_CMD_RELOAD_SETTINGS;
    g_mock.sessions[1].requestLen = 1;
    g_mock.sessions[1].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[1].drainMode = MOCK_IO_SYNC;

    /* Session 2: Unprivileged interactive user attempts GET_BATTERY_LEVEL */
    g_mock.sessions[2].identity = MOCK_ID_UNPRIVILEGED;
    g_mock.sessions[2].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[2].readMode = MOCK_IO_SYNC;
    g_mock.sessions[2].requestBytes[0] = CONTROLPANEL_CMD_GET_BATTERY_LEVEL;
    g_mock.sessions[2].requestLen = 1;
    g_mock.sessions[2].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[2].drainMode = MOCK_IO_SYNC;
    g_mock.sessionCount = 3;

    run_sessions_and_stop(&ctx);

    assert(g_mock.sessions[0].gotResponse && g_mock.sessions[0].responseBytes[0] == CONTROLPANEL_STATUS_FAIL);
    assert(g_mock.sessions[1].gotResponse && g_mock.sessions[1].responseBytes[0] == CONTROLPANEL_STATUS_FAIL);
    assert(g_mock.sessions[2].gotResponse && g_mock.sessions[2].responseBytes[0] == CONTROLPANEL_STATUS_FAIL);
    assert(g_mock.loadSettingsCount == 0);
    assert(g_mock.setHapticFeedbackCount == 0);
    assert(g_mock.batteryControlTransferCount == 0);
    assert(ctx.Settings.Generation == 1);
    /* Impersonation succeeded for sessions 0 and 2 (failed on anonymous session 1) */
    assert(g_mock.impersonateCallCount == 3);
    assert(g_mock.revertCallCount == 2);
    assert(!g_mock.impersonating);
    assert(g_mock.activeSids == 0);
    printf("PASS: test_denied_reload\n");
}

static void test_revert_to_self_failure_fails_closed(void)
{
    DEVICE_CONTEXT ctx;
    mock_reset();
    memset(&ctx, 0, sizeof(ctx));
    ctx.IsMt2 = TRUE;
    ctx.Settings.Generation = 1;
    g_mock.allowNonAdminAccess = 1;

    /* Session 0: RevertToSelf fails during RELOAD_SETTINGS auth check */
    g_mock.sessions[0].identity = MOCK_ID_ADMIN;
    g_mock.sessions[0].failRevertToSelf = TRUE;
    g_mock.sessions[0].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[0].readMode = MOCK_IO_SYNC;
    g_mock.sessions[0].requestBytes[0] = CONTROLPANEL_CMD_RELOAD_SETTINGS;
    g_mock.sessions[0].requestLen = 1;
    g_mock.sessions[0].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[0].drainMode = MOCK_IO_SYNC;

    /* Session 1: Queued right after; must NEVER be served on the same worker! */
    g_mock.sessions[1].identity = MOCK_ID_ANONYMOUS;
    g_mock.sessions[1].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[1].readMode = MOCK_IO_SYNC;
    g_mock.sessions[1].requestBytes[0] = CONTROLPANEL_CMD_ACTUATE;
    g_mock.sessions[1].requestLen = 1;
    g_mock.sessions[1].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[1].drainMode = MOCK_IO_SYNC;
    g_mock.sessionCount = 2;

    assert(AmtPtpControlPanelPipeStart(&ctx) == STATUS_SUCCESS);
    assert(ctx.ControlPanelPipeThread != NULL);
    assert(ctx.BatteryPipeThread != NULL);

    /* Both workers must exit on their own without needing Stop to wake them */
    WaitForSingleObject(ctx.ControlPanelPipeThread, INFINITE);
    WaitForSingleObject(ctx.BatteryPipeThread, INFINITE);

    assert(ctx.ControlPanelPipeRunning == 0);
    assert(ctx.ControlPanelPipeHandle == NULL);
    assert(ctx.BatteryPipeHandle == NULL);
    assert(g_mock.loadSettingsCount == 0);
    assert(g_mock.setHapticFeedbackCount == 0);
    assert(ctx.Settings.Generation == 1);
    assert(g_mock.actuateCount == 0);
    assert(!g_mock.sessions[0].gotResponse);
    assert(!g_mock.sessions[1].gotResponse);
    assert(g_mock.sessionIndex == 0);
    assert(g_mock.activeControlPipeHandles == 0);
    assert(g_mock.activeBatteryPipeHandles == 0);
    assert(g_mock.activePipeHandles == 0);
    assert(g_mock.activeSids == 0);

    /* Calling Stop afterward must still clean up both threads & stop event cleanly */
    AmtPtpControlPanelPipeStop(&ctx);
    assert(ctx.ControlPanelPipeThread == NULL);
    assert(ctx.BatteryPipeThread == NULL);
    assert(ctx.ControlPanelPipeHandle == NULL);
    assert(ctx.BatteryPipeHandle == NULL);
    assert(ctx.ControlPanelStopEvent == NULL);
    assert(g_mock.activeControlPipeHandles == 0);
    assert(g_mock.activeBatteryPipeHandles == 0);
    assert(g_mock.activePipeHandles == 0);
    assert(g_mock.activeEvents == 0);
    assert(g_mock.activeSdAllocs == 0);
    printf("PASS: test_revert_to_self_failure_fails_closed\n");
}

static void test_stalled_clients(void)
{
    DEVICE_CONTEXT ctx;
    mock_reset();
    memset(&ctx, 0, sizeof(ctx));
    ctx.IsMt2 = TRUE;
    g_mock.allowNonAdminAccess = 1;

    /* Session 0: Stalled client connects and never writes request (ReadFile times out) */
    g_mock.sessions[0].identity = MOCK_ID_UNPRIVILEGED;
    g_mock.sessions[0].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[0].readMode = MOCK_IO_ASYNC_TIMEOUT;

    /* Session 1: Stalled client causes WriteFile to time out */
    g_mock.sessions[1].identity = MOCK_ID_ANONYMOUS;
    g_mock.sessions[1].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[1].readMode = MOCK_IO_SYNC;
    g_mock.sessions[1].requestBytes[0] = CONTROLPANEL_CMD_ACTUATE;
    g_mock.sessions[1].requestLen = 1;
    g_mock.sessions[1].writeMode = MOCK_IO_ASYNC_TIMEOUT;

    /* Session 2: Stalled client never reads response / never closes handle (drain ReadFile times out) */
    g_mock.sessions[2].identity = MOCK_ID_ANONYMOUS;
    g_mock.sessions[2].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[2].readMode = MOCK_IO_SYNC;
    g_mock.sessions[2].requestBytes[0] = CONTROLPANEL_CMD_ACTUATE;
    g_mock.sessions[2].requestLen = 1;
    g_mock.sessions[2].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[2].drainMode = MOCK_IO_ASYNC_TIMEOUT;

    /* Session 3: Legitimate elevated reload immediately recovers after all 3 stalled clients */
    g_mock.sessions[3].identity = MOCK_ID_ADMIN;
    g_mock.sessions[3].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[3].readMode = MOCK_IO_SYNC;
    g_mock.sessions[3].requestBytes[0] = CONTROLPANEL_CMD_RELOAD_SETTINGS;
    g_mock.sessions[3].requestLen = 1;
    g_mock.sessions[3].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[3].drainMode = MOCK_IO_SYNC;
    g_mock.sessionCount = 4;

    run_sessions_and_stop(&ctx);

    assert(g_mock.timeoutWaitCount == 3);
    assert(g_mock.lastReadTimeoutMs == CONTROLPANEL_PIPE_IO_TIMEOUT_MS);
    assert(g_mock.lastWriteTimeoutMs == CONTROLPANEL_PIPE_IO_TIMEOUT_MS);
    assert(g_mock.lastDrainTimeoutMs == CONTROLPANEL_PIPE_IO_TIMEOUT_MS);
    assert(g_mock.sessions[0].disconnected);
    assert(g_mock.sessions[1].disconnected);
    assert(g_mock.sessions[2].disconnected);
    assert(g_mock.sessions[3].disconnected);
    assert(g_mock.sessions[3].gotResponse);
    assert(g_mock.sessions[3].responseBytes[0] == CONTROLPANEL_STATUS_OK);
    assert(g_mock.setHapticFeedbackCount == 1);
    assert(g_mock.cancelIoExCallCount >= 3);
    assert(g_mock.reapGetOverlappedCount >= 3);
    assert(g_mock.createNamedPipeCount == 1);
    printf("PASS: test_stalled_clients\n");
}

static void test_orderly_stop(void)
{
    DEVICE_CONTEXT ctx;
    MOCK_EVENT* waitEv;

    /* Subcase A: Orderly stop while worker is waiting in ConnectNamedPipe */
    mock_reset();
    memset(&ctx, 0, sizeof(ctx));
    ctx.IsMt2 = TRUE;
    g_mock.blockConnectUntilStop = TRUE;
    waitEv = mock_event_create(TRUE, FALSE);
    g_mock.workerEnteredWaitEvent = waitEv;

    assert(AmtPtpControlPanelPipeStart(&ctx) == STATUS_SUCCESS);
    pthread_mutex_lock(&waitEv->mu);
    while (!waitEv->signaled) {
        pthread_cond_wait(&waitEv->cv, &waitEv->mu);
    }
    pthread_mutex_unlock(&waitEv->mu);

    AmtPtpControlPanelPipeStop(&ctx);
    assert(ctx.ControlPanelPipeRunning == 0);
    assert(ctx.ControlPanelPipeThread == NULL);
    assert(ctx.ControlPanelPipeHandle == NULL);
    assert(ctx.BatteryPipeThread == NULL);
    assert(ctx.BatteryPipeHandle == NULL);
    assert(ctx.ControlPanelStopEvent == NULL);
    assert(g_mock.cancelIoExCallCount == 1);
    assert(g_mock.reapGetOverlappedCount == 1);
    assert(g_mock.activeControlPipeHandles == 0);
    assert(g_mock.activeBatteryPipeHandles == 0);
    assert(g_mock.activePipeHandles == 0);
    assert(g_mock.activeEvents == 0);

    pthread_mutex_destroy(&waitEv->mu);
    pthread_cond_destroy(&waitEv->cv);
    free(waitEv);

    /* Subcase B: Orderly stop while worker is waiting on in-flight ReadFile */
    mock_reset();
    memset(&ctx, 0, sizeof(ctx));
    ctx.IsMt2 = TRUE;
    g_mock.sessions[0].connectMode = MOCK_IO_SYNC;
    g_mock.sessionCount = 1;
    g_mock.blockReadUntilStop = TRUE;
    waitEv = mock_event_create(TRUE, FALSE);
    g_mock.workerEnteredWaitEvent = waitEv;

    assert(AmtPtpControlPanelPipeStart(&ctx) == STATUS_SUCCESS);
    pthread_mutex_lock(&waitEv->mu);
    while (!waitEv->signaled) {
        pthread_cond_wait(&waitEv->cv, &waitEv->mu);
    }
    pthread_mutex_unlock(&waitEv->mu);

    AmtPtpControlPanelPipeStop(&ctx);
    assert(ctx.ControlPanelPipeRunning == 0);
    assert(ctx.ControlPanelPipeThread == NULL);
    assert(ctx.ControlPanelPipeHandle == NULL);
    assert(ctx.BatteryPipeThread == NULL);
    assert(ctx.BatteryPipeHandle == NULL);
    assert(ctx.ControlPanelStopEvent == NULL);
    assert(g_mock.sessions[0].disconnected);
    assert(g_mock.cancelIoExCallCount == 1);
    assert(g_mock.reapGetOverlappedCount == 1);
    assert(g_mock.activeControlPipeHandles == 0);
    assert(g_mock.activeBatteryPipeHandles == 0);
    assert(g_mock.activePipeHandles == 0);
    assert(g_mock.activeEvents == 0);

    pthread_mutex_destroy(&waitEv->mu);
    pthread_cond_destroy(&waitEv->cv);
    free(waitEv);

    /* Verify CreateNamedPipeW flags reconciled with PR #8 */
    assert((g_mock.lastOpenMode & FILE_FLAG_FIRST_PIPE_INSTANCE) != 0);
    assert((g_mock.lastPipeMode & PIPE_REJECT_REMOTE_CLIENTS) != 0);
    assert(g_mock.lastMaxInstances == 1);
    assert(g_mock.lastPipeHadCustomSd == FALSE); /* AllowNonAdminAccess == 0 */
    printf("PASS: test_orderly_stop\n");
}

static void test_reload_haptic_and_load_outcomes(void)
{
    DEVICE_CONTEXT ctx;

    /* Subcase A: Non-MT2 USB touchpad (STATUS_NOT_SUPPORTED from haptics) returns OK
     * and still advances Settings.Generation for non-haptic settings. */
    mock_reset();
    memset(&ctx, 0, sizeof(ctx));
    ctx.IsMt2 = FALSE;
    ctx.Settings.Generation = 1;
    g_mock.feedbackClickSetting = 0x050516;
    g_mock.feedbackReleaseSetting = 0x010112;
    g_mock.setHapticFeedbackStatus = STATUS_NOT_SUPPORTED;
    g_mock.sessions[0].identity = MOCK_ID_ADMIN;
    g_mock.sessions[0].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[0].readMode = MOCK_IO_SYNC;
    g_mock.sessions[0].requestBytes[0] = CONTROLPANEL_CMD_RELOAD_SETTINGS;
    g_mock.sessions[0].requestLen = 1;
    g_mock.sessions[0].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[0].drainMode = MOCK_IO_SYNC;
    g_mock.sessionCount = 1;

    run_sessions_and_stop(&ctx);

    assert(g_mock.sessions[0].gotResponse);
    assert(g_mock.sessions[0].responseBytes[0] == CONTROLPANEL_STATUS_OK);
    assert(g_mock.loadSettingsCount == 1);
    assert(g_mock.setHapticFeedbackCount == 1);
    assert(ctx.Settings.Generation == 2);
    assert(ctx.ControlPanelPipeThread == NULL);
    assert(ctx.ControlPanelPipeHandle == NULL);
    assert(ctx.BatteryPipeThread == NULL);
    assert(ctx.BatteryPipeHandle == NULL);
    assert(g_mock.activeControlPipeHandles == 0);
    assert(g_mock.activeBatteryPipeHandles == 0);
    assert(g_mock.activePipeHandles == 0);
    assert(g_mock.activeEvents == 0);
    assert(g_mock.activeSdAllocs == 0);

    /* Subcase B: MT2 USB touchpad haptic transfer failure returns FAIL,
     * while still advancing Settings.Generation so non-haptic settings reload. */
    mock_reset();
    memset(&ctx, 0, sizeof(ctx));
    ctx.IsMt2 = TRUE;
    ctx.Settings.Generation = 1;
    g_mock.feedbackClickSetting = 0x070719;
    g_mock.feedbackReleaseSetting = 0x020214;
    g_mock.setHapticFeedbackStatus = STATUS_DEVICE_DATA_ERROR;
    g_mock.sessions[0].identity = MOCK_ID_ADMIN;
    g_mock.sessions[0].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[0].readMode = MOCK_IO_SYNC;
    g_mock.sessions[0].requestBytes[0] = CONTROLPANEL_CMD_RELOAD_SETTINGS;
    g_mock.sessions[0].requestLen = 1;
    g_mock.sessions[0].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[0].drainMode = MOCK_IO_SYNC;
    g_mock.sessionCount = 1;

    run_sessions_and_stop(&ctx);

    assert(g_mock.sessions[0].gotResponse);
    assert(g_mock.sessions[0].responseBytes[0] == CONTROLPANEL_STATUS_FAIL);
    assert(g_mock.loadSettingsCount == 1);
    assert(g_mock.setHapticFeedbackCount == 1);
    assert(ctx.Settings.Generation == 2);
    assert(ctx.ControlPanelPipeThread == NULL);
    assert(ctx.ControlPanelPipeHandle == NULL);
    assert(ctx.BatteryPipeThread == NULL);
    assert(ctx.BatteryPipeHandle == NULL);
    assert(g_mock.activeControlPipeHandles == 0);
    assert(g_mock.activeBatteryPipeHandles == 0);
    assert(g_mock.activePipeHandles == 0);
    assert(g_mock.activeEvents == 0);
    assert(g_mock.activeSdAllocs == 0);

    /* Subcase C: AmtPtpLoadSettings failure returns FAIL, preserves previous
     * settings and generation, and skips AmtPtpSetHapticFeedback. */
    mock_reset();
    memset(&ctx, 0, sizeof(ctx));
    ctx.IsMt2 = TRUE;
    ctx.Settings.FeedbackClick = 0x030311;
    ctx.Settings.FeedbackRelease = 0x010109;
    ctx.Settings.Generation = 4;
    g_mock.loadSettingsStatus = STATUS_DEVICE_DATA_ERROR;
    g_mock.sessions[0].identity = MOCK_ID_ADMIN;
    g_mock.sessions[0].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[0].readMode = MOCK_IO_SYNC;
    g_mock.sessions[0].requestBytes[0] = CONTROLPANEL_CMD_RELOAD_SETTINGS;
    g_mock.sessions[0].requestLen = 1;
    g_mock.sessions[0].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[0].drainMode = MOCK_IO_SYNC;
    g_mock.sessionCount = 1;

    run_sessions_and_stop(&ctx);

    assert(g_mock.sessions[0].gotResponse);
    assert(g_mock.sessions[0].responseBytes[0] == CONTROLPANEL_STATUS_FAIL);
    assert(g_mock.loadSettingsCount == 1);
    assert(g_mock.setHapticFeedbackCount == 0);
    assert(ctx.Settings.Generation == 4);
    assert(ctx.Settings.FeedbackClick == 0x030311);
    assert(ctx.Settings.FeedbackRelease == 0x010109);
    assert(ctx.ControlPanelPipeThread == NULL);
    assert(ctx.ControlPanelPipeHandle == NULL);
    assert(ctx.BatteryPipeThread == NULL);
    assert(ctx.BatteryPipeHandle == NULL);
    assert(g_mock.activeControlPipeHandles == 0);
    assert(g_mock.activeBatteryPipeHandles == 0);
    assert(g_mock.activePipeHandles == 0);
    assert(g_mock.activeEvents == 0);
    assert(g_mock.activeSdAllocs == 0);

    printf("PASS: test_reload_haptic_and_load_outcomes\n");
}

static void test_battery_pipe_unprivileged_access(void)
{
    DEVICE_CONTEXT ctx;
    mock_reset();
    memset(&ctx, 0, sizeof(ctx));
    ctx.IsMt2 = TRUE;
    g_mock.allowNonAdminAccess = 0; /* Battery pipe must allow IU even when AllowNonAdminAccess == 0 */
    g_mock.testBatteryPipe = TRUE;
    g_mock.batteryLevel = 64;

    /* Session 0: Unprivileged interactive user reads GET_BATTERY_LEVEL -> allowed */
    g_mock.sessions[0].identity = MOCK_ID_UNPRIVILEGED;
    g_mock.sessions[0].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[0].readMode = MOCK_IO_SYNC;
    g_mock.sessions[0].requestBytes[0] = CONTROLPANEL_CMD_GET_BATTERY_LEVEL;
    g_mock.sessions[0].requestLen = 1;
    g_mock.sessions[0].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[0].drainMode = MOCK_IO_SYNC;

    /* Session 1: Admin tries RELOAD_SETTINGS on battery pipe -> CONTROLPANEL_STATUS_UNKNOWN */
    g_mock.sessions[1].identity = MOCK_ID_ADMIN;
    g_mock.sessions[1].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[1].readMode = MOCK_IO_SYNC;
    g_mock.sessions[1].requestBytes[0] = CONTROLPANEL_CMD_RELOAD_SETTINGS;
    g_mock.sessions[1].requestLen = 1;
    g_mock.sessions[1].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[1].drainMode = MOCK_IO_SYNC;

    /* Session 2: Admin tries ACTUATE on battery pipe -> CONTROLPANEL_STATUS_UNKNOWN */
    g_mock.sessions[2].identity = MOCK_ID_ADMIN;
    g_mock.sessions[2].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[2].readMode = MOCK_IO_SYNC;
    g_mock.sessions[2].requestBytes[0] = CONTROLPANEL_CMD_ACTUATE;
    g_mock.sessions[2].requestLen = 1;
    g_mock.sessions[2].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[2].drainMode = MOCK_IO_SYNC;
    g_mock.sessionCount = 3;

    run_sessions_and_stop(&ctx);

    assert(g_mock.sessions[0].gotResponse);
    assert(g_mock.sessions[0].responseBytes[0] == CONTROLPANEL_STATUS_OK);
    assert(g_mock.sessions[0].responseBytes[1] == 64);
    assert(g_mock.batteryControlTransferCount == 1);

    assert(g_mock.sessions[1].gotResponse);
    assert(g_mock.sessions[1].responseBytes[0] == CONTROLPANEL_STATUS_UNKNOWN);
    assert(g_mock.setHapticFeedbackCount == 0);

    assert(g_mock.sessions[2].gotResponse);
    assert(g_mock.sessions[2].responseBytes[0] == CONTROLPANEL_STATUS_UNKNOWN);
    assert(g_mock.actuateCount == 0);

    assert(g_mock.impersonateCallCount == 0);
    assert(g_mock.lastPipeHadCustomSd == TRUE);
    assert((g_mock.lastOpenMode & FILE_FLAG_FIRST_PIPE_INSTANCE) != 0);
    assert((g_mock.lastPipeMode & PIPE_REJECT_REMOTE_CLIENTS) != 0);
    assert(g_mock.lastMaxInstances == 1);
    assert(ctx.ControlPanelPipeThread == NULL);
    assert(ctx.ControlPanelPipeHandle == NULL);
    assert(ctx.BatteryPipeThread == NULL);
    assert(ctx.BatteryPipeHandle == NULL);
    assert(g_mock.activeControlPipeHandles == 0);
    assert(g_mock.activeBatteryPipeHandles == 0);
    assert(g_mock.activePipeHandles == 0);
    assert(g_mock.activeEvents == 0);
    assert(g_mock.activeSdAllocs == 0);
    printf("PASS: test_battery_pipe_unprivileged_access\n");
}

typedef struct _WELLSPRING_RESET_WORKER_ARG {
    PDEVICE_CONTEXT ctx;
    MOCK_EVENT*     pausedBeforeApplyEvent;
    MOCK_EVENT*     resumeBeforeApplyEvent;
    NTSTATUS        status;
} WELLSPRING_RESET_WORKER_ARG;

static void* wellspring_reset_worker(void* arg)
{
    WELLSPRING_RESET_WORKER_ARG* w = (WELLSPRING_RESET_WORKER_ARG*)arg;

    if (w->pausedBeforeApplyEvent != NULL) {
        pthread_mutex_lock(&w->pausedBeforeApplyEvent->mu);
        w->pausedBeforeApplyEvent->signaled = TRUE;
        pthread_cond_broadcast(&w->pausedBeforeApplyEvent->cv);
        pthread_mutex_unlock(&w->pausedBeforeApplyEvent->mu);
    }
    if (w->resumeBeforeApplyEvent != NULL) {
        pthread_mutex_lock(&w->resumeBeforeApplyEvent->mu);
        while (!w->resumeBeforeApplyEvent->signaled) {
            pthread_cond_wait(&w->resumeBeforeApplyEvent->cv, &w->resumeBeforeApplyEvent->mu);
        }
        pthread_mutex_unlock(&w->resumeBeforeApplyEvent->mu);
    }

    w->status = AmtPtpApplyHapticFeedback(w->ctx);
    return NULL;
}

static void mock_event_destroy_local(MOCK_EVENT* ev)
{
    pthread_mutex_destroy(&ev->mu);
    pthread_cond_destroy(&ev->cv);
    free(ev);
}

static void test_concurrent_wellspring_reset_and_reload(void)
{
    DEVICE_CONTEXT ctx;
    pthread_t resetThread;
    WELLSPRING_RESET_WORKER_ARG workerArg;
    const ULONG oldClick = 0x030311u;
    const ULONG oldRelease = 0x010109u;
    const ULONG newClick = 0x09091Fu;
    const ULONG newRelease = 0x04041Au;

    /* Subcase A: Wellspring reset pauses right before acquiring HapticFeedbackLock
     * while CONTROLPANEL_CMD_RELOAD_SETTINGS loads and applies newer settings.
     * When the reset resumes, AmtPtpApplyHapticFeedback reads the latest settings
     * under HapticFeedbackLock and cannot overwrite them with stale values. */
    mock_reset();
    memset(&ctx, 0, sizeof(ctx));
    ctx.IsMt2 = TRUE;
    ctx.Settings.FeedbackClick = oldClick;
    ctx.Settings.FeedbackRelease = oldRelease;
    ctx.Settings.Generation = 1;

    memset(&workerArg, 0, sizeof(workerArg));
    workerArg.ctx = &ctx;
    workerArg.pausedBeforeApplyEvent = mock_event_create(TRUE, FALSE);
    workerArg.resumeBeforeApplyEvent = mock_event_create(TRUE, FALSE);

    assert(pthread_create(&resetThread, NULL, wellspring_reset_worker, &workerArg) == 0);

    pthread_mutex_lock(&workerArg.pausedBeforeApplyEvent->mu);
    while (!workerArg.pausedBeforeApplyEvent->signaled) {
        pthread_cond_wait(&workerArg.pausedBeforeApplyEvent->cv, &workerArg.pausedBeforeApplyEvent->mu);
    }
    pthread_mutex_unlock(&workerArg.pausedBeforeApplyEvent->mu);

    g_mock.feedbackClickSetting = newClick;
    g_mock.feedbackReleaseSetting = newRelease;
    g_mock.sessions[0].identity = MOCK_ID_ADMIN;
    g_mock.sessions[0].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[0].readMode = MOCK_IO_SYNC;
    g_mock.sessions[0].requestBytes[0] = CONTROLPANEL_CMD_RELOAD_SETTINGS;
    g_mock.sessions[0].requestLen = 1;
    g_mock.sessions[0].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[0].drainMode = MOCK_IO_SYNC;
    g_mock.sessionCount = 1;

    run_sessions_and_stop(&ctx);

    assert(g_mock.sessions[0].gotResponse);
    assert(g_mock.sessions[0].responseBytes[0] == CONTROLPANEL_STATUS_OK);
    assert(g_mock.appliedPairCount == 1);
    assert(g_mock.lastFeedbackClick == newClick);
    assert(g_mock.lastFeedbackRelease == newRelease);

    pthread_mutex_lock(&workerArg.resumeBeforeApplyEvent->mu);
    workerArg.resumeBeforeApplyEvent->signaled = TRUE;
    pthread_cond_broadcast(&workerArg.resumeBeforeApplyEvent->cv);
    pthread_mutex_unlock(&workerArg.resumeBeforeApplyEvent->mu);

    assert(pthread_join(resetThread, NULL) == 0);
    assert(workerArg.status == STATUS_SUCCESS);

    assert(g_mock.applyHapticFeedbackCount == 2);
    assert(g_mock.appliedPairCount == 2);
    assert(g_mock.appliedClickHistory[0] == newClick);
    assert(g_mock.appliedReleaseHistory[0] == newRelease);
    assert(g_mock.appliedClickHistory[1] == newClick);
    assert(g_mock.appliedReleaseHistory[1] == newRelease);
    assert(g_mock.lastFeedbackClick == newClick);
    assert(g_mock.lastFeedbackRelease == newRelease);
    assert(g_mock.interleavedHapticTransfers == 0);
    assert(g_mock.tornHapticPairs == 0);

    mock_event_destroy_local(workerArg.pausedBeforeApplyEvent);
    mock_event_destroy_local(workerArg.resumeBeforeApplyEvent);

    /* Subcase B: Wellspring reset pauses between 0x0322 (click) and 0x0323 (release)
     * while holding HapticFeedbackLock. A concurrent CONTROLPANEL_CMD_RELOAD_SETTINGS
     * must wait until 0x0323 completes (no interleaving or torn pair) and then apply
     * the newer settings as the final hardware state. */
    {
        MOCK_EVENT* pausedMidTransferEv = mock_event_create(TRUE, FALSE);
        MOCK_EVENT* resumeMidTransferEv = mock_event_create(TRUE, FALSE);
        MOCK_EVENT* afterLoadEv = mock_event_create(TRUE, FALSE);
        MOCK_EVENT* pipeIdleEv = mock_event_create(TRUE, FALSE);

        mock_reset();
        memset(&ctx, 0, sizeof(ctx));
        ctx.IsMt2 = TRUE;
        ctx.Settings.FeedbackClick = oldClick;
        ctx.Settings.FeedbackRelease = oldRelease;
        ctx.Settings.Generation = 1;

        g_mock.pauseBetweenClickAndReleaseOnce = TRUE;
        g_mock.pausedBetweenTransfersEvent = pausedMidTransferEv;
        g_mock.resumeBetweenTransfersEvent = resumeMidTransferEv;
        g_mock.afterLoadSettingsEvent = afterLoadEv;
        g_mock.workerEnteredWaitEvent = pipeIdleEv;

        memset(&workerArg, 0, sizeof(workerArg));
        workerArg.ctx = &ctx;

        assert(pthread_create(&resetThread, NULL, wellspring_reset_worker, &workerArg) == 0);

        /* Wait until reset worker has sent 0x0322 and is holding HapticFeedbackLock */
        pthread_mutex_lock(&pausedMidTransferEv->mu);
        while (!pausedMidTransferEv->signaled) {
            pthread_cond_wait(&pausedMidTransferEv->cv, &pausedMidTransferEv->mu);
        }
        pthread_mutex_unlock(&pausedMidTransferEv->mu);

        /* Start pipe server to process CONTROLPANEL_CMD_RELOAD_SETTINGS with newer settings */
        g_mock.feedbackClickSetting = newClick;
        g_mock.feedbackReleaseSetting = newRelease;
        g_mock.sessions[0].identity = MOCK_ID_ADMIN;
        g_mock.sessions[0].connectMode = MOCK_IO_SYNC;
        g_mock.sessions[0].readMode = MOCK_IO_SYNC;
        g_mock.sessions[0].requestBytes[0] = CONTROLPANEL_CMD_RELOAD_SETTINGS;
        g_mock.sessions[0].requestLen = 1;
        g_mock.sessions[0].writeMode = MOCK_IO_SYNC;
        g_mock.sessions[0].drainMode = MOCK_IO_SYNC;
        g_mock.sessionCount = 1;

        assert(AmtPtpControlPanelPipeStart(&ctx) == STATUS_SUCCESS);

        /* Wait until pipe thread has reloaded settings and is contending for HapticFeedbackLock */
        pthread_mutex_lock(&afterLoadEv->mu);
        while (!afterLoadEv->signaled) {
            pthread_cond_wait(&afterLoadEv->cv, &afterLoadEv->mu);
        }
        pthread_mutex_unlock(&afterLoadEv->mu);

        /* Verify the pipe thread could not interleave before 0x0323 completes */
        pthread_mutex_lock(&g_mock.mu);
        assert(g_mock.appliedPairCount == 0);
        assert(g_mock.interleavedHapticTransfers == 0);
        pthread_mutex_unlock(&g_mock.mu);

        /* Resume reset worker so 0x0323 finishes and releases HapticFeedbackLock */
        pthread_mutex_lock(&resumeMidTransferEv->mu);
        resumeMidTransferEv->signaled = TRUE;
        pthread_cond_broadcast(&resumeMidTransferEv->cv);
        pthread_mutex_unlock(&resumeMidTransferEv->mu);

        assert(pthread_join(resetThread, NULL) == 0);
        assert(workerArg.status == STATUS_SUCCESS);

        /* Wait until pipe thread finishes RELOAD_SETTINGS and enters idle ConnectNamedPipe */
        pthread_mutex_lock(&pipeIdleEv->mu);
        while (!pipeIdleEv->signaled) {
            pthread_cond_wait(&pipeIdleEv->cv, &pipeIdleEv->mu);
        }
        pthread_mutex_unlock(&pipeIdleEv->mu);

        AmtPtpControlPanelPipeStop(&ctx);

        assert(g_mock.sessions[0].gotResponse);
        assert(g_mock.sessions[0].responseBytes[0] == CONTROLPANEL_STATUS_OK);
        assert(g_mock.interleavedHapticTransfers == 0);
        assert(g_mock.tornHapticPairs == 0);
        assert(g_mock.appliedPairCount == 2);
        assert(g_mock.appliedClickHistory[0] == oldClick);
        assert(g_mock.appliedReleaseHistory[0] == oldRelease);
        assert(g_mock.appliedClickHistory[1] == newClick);
        assert(g_mock.appliedReleaseHistory[1] == newRelease);
        assert(g_mock.lastFeedbackClick == newClick);
        assert(g_mock.lastFeedbackRelease == newRelease);

        /* Also verify direct AmtPtpSetHapticFeedback acquires HapticFeedbackLock cleanly */
        assert(AmtPtpSetHapticFeedback(&ctx, newClick, newRelease) == STATUS_SUCCESS);
        assert(g_mock.appliedPairCount == 3);
        assert(g_mock.interleavedHapticTransfers == 0);
        assert(g_mock.tornHapticPairs == 0);

        g_mock.pausedBetweenTransfersEvent = NULL;
        g_mock.resumeBetweenTransfersEvent = NULL;
        g_mock.afterLoadSettingsEvent = NULL;
        g_mock.workerEnteredWaitEvent = NULL;
        mock_event_destroy_local(pausedMidTransferEv);
        mock_event_destroy_local(resumeMidTransferEv);
        mock_event_destroy_local(afterLoadEv);
        mock_event_destroy_local(pipeIdleEv);
    }

    assert(g_mock.activePipeHandles == 0);
    assert(g_mock.activeEvents == 0);
    assert(g_mock.activeSdAllocs == 0);
    printf("PASS: test_concurrent_wellspring_reset_and_reload\n");
}

static void test_battery_protocol_v1_and_validation(void)
{
    DEVICE_CONTEXT ctx;
    UCHAR level = 0;
    UCHAR state = 0;
    UCHAR flags = 0;

    /* 1. Direct AmtPtpReadBatteryStatus validation: valid flags, unknown flags, invalid report ID/len/level. */
    mock_reset();
    memset(&ctx, 0, sizeof(ctx));
    ctx.IsMt2 = TRUE;

    g_mock.batteryReportId = 0x90;
    g_mock.batteryRawFlags = AMT_BATTERY_FLAG_CHARGING;
    g_mock.batteryLevel = 62;
    g_mock.batteryReportLen = 3;
    assert(AmtPtpReadBatteryStatus(&ctx, &level, &state, &flags) == STATUS_SUCCESS);
    assert(level == 62 && state == AMT_BATTERY_CHARGING_CHARGING && flags == 0x01);

    g_mock.batteryRawFlags = AMT_BATTERY_FLAG_CHARGED;
    g_mock.batteryLevel = 100;
    assert(AmtPtpReadBatteryStatus(&ctx, &level, &state, &flags) == STATUS_SUCCESS);
    assert(level == 100 && state == AMT_BATTERY_CHARGING_CHARGED && flags == 0x02);

    g_mock.batteryRawFlags = 0x84; /* unrecognized upper bits -> safe Unknown, RawFlags preserved */
    g_mock.batteryLevel = 55;
    assert(AmtPtpReadBatteryStatus(&ctx, &level, &state, &flags) == STATUS_SUCCESS);
    assert(level == 55 && state == AMT_BATTERY_CHARGING_UNKNOWN && flags == 0x84);

    /* Reject bad report ID, short transfer, and level > 100. */
    g_mock.batteryReportId = 0x91;
    g_mock.batteryRawFlags = 0x01;
    g_mock.batteryLevel = 55;
    assert(AmtPtpReadBatteryStatus(&ctx, &level, &state, &flags) == STATUS_DEVICE_DATA_ERROR);

    g_mock.batteryReportId = 0x90;
    g_mock.batteryReportLen = 2;
    assert(AmtPtpReadBatteryStatus(&ctx, &level, &state, &flags) == STATUS_DEVICE_DATA_ERROR);

    g_mock.batteryReportLen = 3;
    g_mock.batteryLevel = 101;
    assert(AmtPtpReadBatteryStatus(&ctx, &level, &state, &flags) == STATUS_DEVICE_DATA_ERROR);

    /* 2. Pipe negotiation on battery pipe: 1-byte legacy [0x01] -> 2 bytes; 2-byte v1 [0x01, 0x01] -> 4 bytes. */
    mock_reset();
    memset(&ctx, 0, sizeof(ctx));
    ctx.IsMt2 = TRUE;
    g_mock.testBatteryPipe = TRUE;
    g_mock.batteryReportId = 0x90;
    g_mock.batteryRawFlags = AMT_BATTERY_FLAG_CHARGED;
    g_mock.batteryLevel = 100;
    g_mock.batteryReportLen = 3;

    g_mock.sessions[0].identity = MOCK_ID_UNPRIVILEGED;
    g_mock.sessions[0].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[0].readMode = MOCK_IO_SYNC;
    g_mock.sessions[0].requestBytes[0] = CONTROLPANEL_CMD_GET_BATTERY_LEVEL;
    g_mock.sessions[0].requestLen = 1;
    g_mock.sessions[0].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[0].drainMode = MOCK_IO_SYNC;

    g_mock.sessions[1].identity = MOCK_ID_UNPRIVILEGED;
    g_mock.sessions[1].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[1].readMode = MOCK_IO_SYNC;
    g_mock.sessions[1].requestBytes[0] = CONTROLPANEL_CMD_GET_BATTERY_LEVEL;
    g_mock.sessions[1].requestBytes[1] = AMT_BATTERY_PIPE_VERSION_1;
    g_mock.sessions[1].requestLen = 2;
    g_mock.sessions[1].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[1].drainMode = MOCK_IO_SYNC;
    g_mock.sessionCount = 2;

    run_sessions_and_stop(&ctx);

    assert(g_mock.sessions[0].gotResponse);
    assert(g_mock.sessions[0].responseLen == 2);
    assert(g_mock.sessions[0].responseBytes[0] == CONTROLPANEL_STATUS_OK);
    assert(g_mock.sessions[0].responseBytes[1] == 100);

    assert(g_mock.sessions[1].gotResponse);
    assert(g_mock.sessions[1].responseLen == 4);
    assert(g_mock.sessions[1].responseBytes[0] == CONTROLPANEL_STATUS_OK);
    assert(g_mock.sessions[1].responseBytes[1] == 100);
    assert(g_mock.sessions[1].responseBytes[2] == AMT_BATTERY_CHARGING_CHARGED);
    assert(g_mock.sessions[1].responseBytes[3] == AMT_BATTERY_FLAG_CHARGED);

    /* 3. Extended v1 failure returns 4 bytes [FAIL, 0, 0, 0]. */
    mock_reset();
    memset(&ctx, 0, sizeof(ctx));
    ctx.IsMt2 = FALSE;
    g_mock.testBatteryPipe = TRUE;

    g_mock.sessions[0].identity = MOCK_ID_UNPRIVILEGED;
    g_mock.sessions[0].connectMode = MOCK_IO_SYNC;
    g_mock.sessions[0].readMode = MOCK_IO_SYNC;
    g_mock.sessions[0].requestBytes[0] = CONTROLPANEL_CMD_GET_BATTERY_LEVEL;
    g_mock.sessions[0].requestBytes[1] = AMT_BATTERY_PIPE_VERSION_1;
    g_mock.sessions[0].requestLen = 2;
    g_mock.sessions[0].writeMode = MOCK_IO_SYNC;
    g_mock.sessions[0].drainMode = MOCK_IO_SYNC;
    g_mock.sessionCount = 1;

    run_sessions_and_stop(&ctx);

    assert(g_mock.sessions[0].gotResponse);
    assert(g_mock.sessions[0].responseLen == 4);
    assert(g_mock.sessions[0].responseBytes[0] == CONTROLPANEL_STATUS_FAIL);
    assert(g_mock.sessions[0].responseBytes[1] == 0);
    assert(g_mock.sessions[0].responseBytes[2] == 0);
    assert(g_mock.sessions[0].responseBytes[3] == 0);

    printf("PASS: test_battery_protocol_v1_and_validation\n");
}

int main(void)
{
    test_elevated_reload();
    test_reload_haptic_and_load_outcomes();
    test_ordinary_haptic_access();
    test_denied_reload();
    test_revert_to_self_failure_fails_closed();
    test_stalled_clients();
    test_orderly_stop();
    test_battery_pipe_unprivileged_access();
    test_battery_protocol_v1_and_validation();
    test_concurrent_wellspring_reset_and_reload();
    printf("ALL 10 CONTROL PANEL PIPE TEST SUITES PASSED!\n");
    return 0;
}
