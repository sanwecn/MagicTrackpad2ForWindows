/*
 * Host-side unit test for AmtPtpHidFilter/Driver.c (PtpFilterReadSettings).
 *
 * Compiles the real AmtPtpHidFilter/Driver.c against minimal KMDF registry shims
 * to verify:
 *   1. PtpFilterReadSettings opens and closes the Parameters registry key exactly ONCE
 *      per reload while reading all 11 settings from common/include/PtpSettings.h.
 *   2. Missing registry values fall back to the exact PTP_DEFAULT_* constants.
 *   3. Registry key open failure falls back to defaults without closing a NULL key.
 *   4. ThreeFingerDragReleaseDelayMs is clamped via TfdClampReleaseDelay.
 *   5. PtpFilterReadSettingValue remains functional for single-value reads.
 */

#include <assert.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

#include <ntddk.h>
#include <wdf.h>

typedef const WCHAR* PCWSTR;
typedef ULONG        ACCESS_MASK;
typedef PVOID        WDFKEY;

#ifndef KEY_READ
#define KEY_READ 0x20019UL
#endif

#ifndef STATUS_OBJECT_NAME_NOT_FOUND
#define STATUS_OBJECT_NAME_NOT_FOUND ((NTSTATUS)0xC0000034L)
#endif

#define WPP_INIT_TRACING(drv, reg) ((void)(drv), (void)(reg))
#define WPP_CLEANUP(drv)           ((void)(drv))

typedef struct _WDF_DRIVER_CONFIG {
    ULONG Size;
    PVOID EvtDriverDeviceAdd;
} WDF_DRIVER_CONFIG, *PWDF_DRIVER_CONFIG;

static inline VOID WDF_DRIVER_CONFIG_INIT(PWDF_DRIVER_CONFIG Config, PVOID EvtDeviceAdd) {
    memset(Config, 0, sizeof(*Config));
    Config->Size = sizeof(*Config);
    Config->EvtDriverDeviceAdd = EvtDeviceAdd;
}

typedef struct _MOCK_KEY_OBJ {
    int magic;
} MOCK_KEY_OBJ;

typedef struct _MOCK_REG_ENTRY {
    const wchar_t* Name;
    ULONG          Value;
    BOOLEAN        Present;
} MOCK_REG_ENTRY;

static struct {
    NTSTATUS       OpenKeyStatus;
    int            OpenKeyCalls;
    int            CloseKeyCalls;
    int            QueryCalls;
    MOCK_KEY_OBJ   KeyObj;
    MOCK_REG_ENTRY Entries[16];
    int            EntryCount;
} gRegMock;

static void ResetRegMock(void) {
    memset(&gRegMock, 0, sizeof(gRegMock));
    gRegMock.OpenKeyStatus = STATUS_SUCCESS;
    gRegMock.KeyObj.magic = 0x5245474B;
}

static void SetRegEntry(const wchar_t* name, ULONG value) {
    assert(gRegMock.EntryCount < 16);
    gRegMock.Entries[gRegMock.EntryCount].Name = name;
    gRegMock.Entries[gRegMock.EntryCount].Value = value;
    gRegMock.Entries[gRegMock.EntryCount].Present = TRUE;
    gRegMock.EntryCount++;
}

static inline VOID RtlInitUnicodeString(PUNICODE_STRING DestinationString, PCWSTR SourceString) {
    size_t len = SourceString ? wcslen(SourceString) : 0;
    DestinationString->Length = (USHORT)(len * sizeof(WCHAR));
    DestinationString->MaximumLength = (USHORT)((len + 1) * sizeof(WCHAR));
    DestinationString->Buffer = (PWCHAR)SourceString;
}

struct _MOCK_OBJECT {
    int dummy;
};

static struct _MOCK_OBJECT gMockDriverObj;
static struct _MOCK_OBJECT gMockLockObj;

WDFDRIVER WdfGetDriver(VOID) {
    return &gMockDriverObj;
}

static inline PDRIVER_OBJECT WdfDriverWdmGetDriverObject(WDFDRIVER Driver) {
    (void)Driver;
    return NULL;
}

static inline NTSTATUS WdfDriverCreate(
    PDRIVER_OBJECT DriverObject,
    PUNICODE_STRING RegistryPath,
    PWDF_OBJECT_ATTRIBUTES DriverAttributes,
    PWDF_DRIVER_CONFIG DriverConfig,
    WDFDRIVER* Driver
) {
    (void)DriverObject;
    (void)RegistryPath;
    (void)DriverAttributes;
    (void)DriverConfig;
    if (Driver) {
        *Driver = &gMockDriverObj;
    }
    return STATUS_SUCCESS;
}

static inline VOID WdfFdoInitSetFilter(PWDFDEVICE_INIT DeviceInit) {
    (void)DeviceInit;
}

static inline NTSTATUS WdfDriverOpenParametersRegistryKey(
    WDFDRIVER Driver,
    ACCESS_MASK DesiredAccess,
    PWDF_OBJECT_ATTRIBUTES KeyAttributes,
    WDFKEY* Key
) {
    (void)Driver;
    (void)DesiredAccess;
    (void)KeyAttributes;
    gRegMock.OpenKeyCalls++;
    if (!NT_SUCCESS(gRegMock.OpenKeyStatus)) {
        *Key = NULL;
        return gRegMock.OpenKeyStatus;
    }
    *Key = (WDFKEY)&gRegMock.KeyObj;
    return STATUS_SUCCESS;
}

static inline NTSTATUS WdfRegistryQueryULong(
    WDFKEY Key,
    PCUNICODE_STRING ValueName,
    PULONG Value
) {
    gRegMock.QueryCalls++;
    assert(Key == (WDFKEY)&gRegMock.KeyObj);
    assert(ValueName != NULL && ValueName->Buffer != NULL);
    for (int i = 0; i < gRegMock.EntryCount; i++) {
        if (gRegMock.Entries[i].Present && wcscmp(gRegMock.Entries[i].Name, ValueName->Buffer) == 0) {
            *Value = gRegMock.Entries[i].Value;
            return STATUS_SUCCESS;
        }
    }
    return STATUS_OBJECT_NAME_NOT_FOUND;
}

static inline VOID WdfRegistryClose(WDFKEY Key) {
    assert(Key == (WDFKEY)&gRegMock.KeyObj);
    gRegMock.CloseKeyCalls++;
}

NTSTATUS WdfWaitLockCreate(PWDF_OBJECT_ATTRIBUTES LockAttributes, WDFWAITLOCK* Lock) {
    (void)LockAttributes;
    *Lock = &gMockLockObj;
    return STATUS_SUCCESS;
}

NTSTATUS WdfWaitLockAcquire(WDFWAITLOCK Lock, LARGE_INTEGER* Timeout) {
    (void)Lock;
    (void)Timeout;
    return STATUS_SUCCESS;
}

VOID WdfWaitLockRelease(WDFWAITLOCK Lock) {
    (void)Lock;
}

NTSTATUS WdfSpinLockCreate(PWDF_OBJECT_ATTRIBUTES attrs, WDFSPINLOCK* lock) {
    (void)attrs;
    *lock = &gMockLockObj;
    return STATUS_SUCCESS;
}

VOID WdfSpinLockAcquire(WDFSPINLOCK lock) {
    (void)lock;
}

VOID WdfSpinLockRelease(WDFSPINLOCK lock) {
    (void)lock;
}

NTSTATUS PtpFilterCreateDevice(PWDFDEVICE_INIT DeviceInit, WDFDRIVER Driver) {
    (void)DeviceInit;
    (void)Driver;
    return STATUS_SUCCESS;
}

#include <Driver.h>

static DRIVER_CONTEXT gMockDriverContext;

PVOID MockGetContext(WDFOBJECT obj) {
    (void)obj;
    return &gMockDriverContext;
}

/* Avoid signature mismatch with wdf_shims/ntddk.h's simplified DRIVER_INITIALIZE typedef */
#define DriverEntry BtSettingsTest_DriverEntry
#include "../AmtPtpHidFilter/Driver.c"
#undef DriverEntry

static void InitDriverContext(PDRIVER_CONTEXT ctx) {
    memset(ctx, 0, sizeof(*ctx));
    assert(NT_SUCCESS(WdfWaitLockCreate(WDF_NO_OBJECT_ATTRIBUTES, &ctx->HapticLock)));
    assert(NT_SUCCESS(WdfWaitLockCreate(WDF_NO_OBJECT_ATTRIBUTES, &ctx->ReloadLock)));
    assert(NT_SUCCESS(WdfSpinLockCreate(WDF_NO_OBJECT_ATTRIBUTES, &ctx->SettingsLock)));
}

static void TestReadSettingsOpensRegistryKeyOnce(void) {
    DRIVER_CONTEXT ctx;
    PTP_SETTINGS_SNAPSHOT snap;

    InitDriverContext(&ctx);
    ResetRegMock();

    SetRegEntry(PTP_SETTING_BUTTON_DISABLED, 1);
    SetRegEntry(PTP_SETTING_STOP_PRESSURE, 120);
    SetRegEntry(PTP_SETTING_STOP_SIZE, 240);
    SetRegEntry(PTP_SETTING_IGNORE_BUTTON_FINGER, 1);
    SetRegEntry(PTP_SETTING_IGNORE_NEAR_FINGERS, 0);
    SetRegEntry(PTP_SETTING_PALM_REJECTION, 1);
    SetRegEntry(PTP_SETTING_INVERT_MOVEMENT, 1);
    SetRegEntry(PTP_SETTING_FEEDBACK_CLICK, 0x060617UL);
    SetRegEntry(PTP_SETTING_FEEDBACK_RELEASE, 0x010110UL);
    SetRegEntry(PTP_SETTING_THREE_FINGER_DRAG, 1);
    SetRegEntry(PTP_SETTING_THREE_FINGER_DRAG_RELEASE_DELAY_MS, 450);

    PtpFilterReadSettings(&ctx);

    assert(gRegMock.OpenKeyCalls == 1);
    assert(gRegMock.CloseKeyCalls == 1);
    assert(gRegMock.QueryCalls == 11);

    PtpFilterReadSettingsSnapshot(&ctx, &snap);
    assert(snap.ButtonDisabled == TRUE);
    assert(snap.StopPressure == 120);
    assert(snap.StopSize == 240);
    assert(snap.IgnoreButtonFinger == TRUE);
    assert(snap.IgnoreNearFingers == FALSE);
    assert(snap.PalmRejection == TRUE);
    assert(snap.InvertMovement == TRUE);
    assert(snap.FeedbackClick == 0x060617UL);
    assert(snap.FeedbackRelease == 0x010110UL);
    assert(snap.ThreeFingerDrag == TRUE);
    assert(snap.ThreeFingerDragReleaseDelayMs == 450);

    printf("PASS: TestReadSettingsOpensRegistryKeyOnce\n");
}

static void TestReadSettingsDefaultsWhenValuesMissing(void) {
    DRIVER_CONTEXT ctx;
    PTP_SETTINGS_SNAPSHOT snap;

    InitDriverContext(&ctx);
    ResetRegMock();

    PtpFilterReadSettings(&ctx);

    assert(gRegMock.OpenKeyCalls == 1);
    assert(gRegMock.CloseKeyCalls == 1);
    assert(gRegMock.QueryCalls == 11);

    PtpFilterReadSettingsSnapshot(&ctx, &snap);
    assert(snap.ButtonDisabled == (PTP_DEFAULT_BUTTON_DISABLED ? TRUE : FALSE));
    assert(snap.StopPressure == PTP_DEFAULT_STOP_PRESSURE);
    assert(snap.StopSize == PTP_DEFAULT_STOP_SIZE);
    assert(snap.IgnoreButtonFinger == (PTP_DEFAULT_IGNORE_BUTTON_FINGER ? TRUE : FALSE));
    assert(snap.IgnoreNearFingers == (PTP_DEFAULT_IGNORE_NEAR_FINGERS ? TRUE : FALSE));
    assert(snap.PalmRejection == (PTP_DEFAULT_PALM_REJECTION ? TRUE : FALSE));
    assert(snap.InvertMovement == (PTP_DEFAULT_INVERT_MOVEMENT ? TRUE : FALSE));
    assert(snap.FeedbackClick == PTP_DEFAULT_FEEDBACK_CLICK);
    assert(snap.FeedbackRelease == PTP_DEFAULT_FEEDBACK_RELEASE);
    assert(snap.ThreeFingerDrag == (PTP_DEFAULT_THREE_FINGER_DRAG ? TRUE : FALSE));
    assert(snap.ThreeFingerDragReleaseDelayMs == PTP_DEFAULT_THREE_FINGER_DRAG_DELAY);

    printf("PASS: TestReadSettingsDefaultsWhenValuesMissing\n");
}

static void TestReadSettingsDefaultsWhenKeyOpenFails(void) {
    DRIVER_CONTEXT ctx;
    PTP_SETTINGS_SNAPSHOT snap;

    InitDriverContext(&ctx);
    ResetRegMock();
    gRegMock.OpenKeyStatus = STATUS_OBJECT_NAME_NOT_FOUND;

    PtpFilterReadSettings(&ctx);

    assert(gRegMock.OpenKeyCalls == 1);
    assert(gRegMock.CloseKeyCalls == 0);
    assert(gRegMock.QueryCalls == 0);

    PtpFilterReadSettingsSnapshot(&ctx, &snap);
    assert(snap.ButtonDisabled == (PTP_DEFAULT_BUTTON_DISABLED ? TRUE : FALSE));
    assert(snap.StopPressure == PTP_DEFAULT_STOP_PRESSURE);
    assert(snap.StopSize == PTP_DEFAULT_STOP_SIZE);
    assert(snap.IgnoreButtonFinger == (PTP_DEFAULT_IGNORE_BUTTON_FINGER ? TRUE : FALSE));
    assert(snap.IgnoreNearFingers == (PTP_DEFAULT_IGNORE_NEAR_FINGERS ? TRUE : FALSE));
    assert(snap.PalmRejection == (PTP_DEFAULT_PALM_REJECTION ? TRUE : FALSE));
    assert(snap.InvertMovement == (PTP_DEFAULT_INVERT_MOVEMENT ? TRUE : FALSE));
    assert(snap.FeedbackClick == PTP_DEFAULT_FEEDBACK_CLICK);
    assert(snap.FeedbackRelease == PTP_DEFAULT_FEEDBACK_RELEASE);
    assert(snap.ThreeFingerDrag == (PTP_DEFAULT_THREE_FINGER_DRAG ? TRUE : FALSE));
    assert(snap.ThreeFingerDragReleaseDelayMs == PTP_DEFAULT_THREE_FINGER_DRAG_DELAY);

    printf("PASS: TestReadSettingsDefaultsWhenKeyOpenFails\n");
}

static void TestReadSettingsClampsThreeFingerDragReleaseDelay(void) {
    DRIVER_CONTEXT ctx;
    PTP_SETTINGS_SNAPSHOT snap;

    InitDriverContext(&ctx);
    ResetRegMock();
    SetRegEntry(PTP_SETTING_THREE_FINGER_DRAG_RELEASE_DELAY_MS, TFD_MAX_RELEASE_DELAY_MS + 999U);

    PtpFilterReadSettings(&ctx);

    assert(gRegMock.OpenKeyCalls == 1);
    assert(gRegMock.CloseKeyCalls == 1);

    PtpFilterReadSettingsSnapshot(&ctx, &snap);
    assert(snap.ThreeFingerDragReleaseDelayMs == TFD_MAX_RELEASE_DELAY_MS);

    printf("PASS: TestReadSettingsClampsThreeFingerDragReleaseDelay\n");
}

static void TestReadSingleSettingValueOpensAndClosesOnce(void) {
    ULONG val;

    ResetRegMock();
    SetRegEntry(L"AllowNonAdminAccess", 1);

    val = PtpFilterReadSettingValue(L"AllowNonAdminAccess", 0);
    assert(val == 1);
    assert(gRegMock.OpenKeyCalls == 1);
    assert(gRegMock.CloseKeyCalls == 1);
    assert(gRegMock.QueryCalls == 1);

    ResetRegMock();
    val = PtpFilterReadSettingValue(L"AllowNonAdminAccess", 0);
    assert(val == 0);
    assert(gRegMock.OpenKeyCalls == 1);
    assert(gRegMock.CloseKeyCalls == 1);
    assert(gRegMock.QueryCalls == 1);

    printf("PASS: TestReadSingleSettingValueOpensAndClosesOnce\n");
}

int main(void) {
    TestReadSettingsOpensRegistryKeyOnce();
    TestReadSettingsDefaultsWhenValuesMissing();
    TestReadSettingsDefaultsWhenKeyOpenFails();
    TestReadSettingsClampsThreeFingerDragReleaseDelay();
    TestReadSingleSettingValueOpensAndClosesOnce();
    printf("ALL 5 BT SETTINGS TESTS PASSED!\n");
    return 0;
}
