// ThreeFingerDrag.h: Shared three-finger drag state machine for both
// AmtPtpHidFilter (Bluetooth KMDF) and AmtPtpDeviceUsbUm (USB UMDF).
//
// Pure C, header-only, integer-only, zero heap/paged allocations, safe at
// DISPATCH_LEVEL in KMDF and PASSIVE_LEVEL in UMDF.

#pragma once

#if defined(_WIN32) || defined(_KERNEL_MODE)
typedef unsigned char      TFD_U8;
typedef unsigned short     TFD_U16;
typedef unsigned long      TFD_U32;
typedef unsigned long long TFD_U64;
typedef long               TFD_I32;
typedef unsigned char      TFD_BOOL;
#else
#include <stdint.h>
typedef uint8_t  TFD_U8;
typedef uint16_t TFD_U16;
typedef uint32_t TFD_U32;
typedef uint64_t TFD_U64;
typedef int32_t  TFD_I32;
typedef uint8_t  TFD_BOOL;
#endif

#ifndef TFD_TRUE
#define TFD_TRUE  ((TFD_BOOL)1)
#endif
#ifndef TFD_FALSE
#define TFD_FALSE ((TFD_BOOL)0)
#endif

#ifdef _MSC_VER
#define TFD_INLINE static __inline
#else
#define TFD_INLINE static inline
#endif

#define TFD_MAX_CONTACTS              5U
#define TFD_DEFAULT_RELEASE_DELAY_MS  300U
#define TFD_MAX_RELEASE_DELAY_MS      5000U

// Movement deadzone before entering active drag (~1.3 mm on Magic Trackpad 2,
// where logical resolution is ~45 units/mm).
#define TFD_DEADZONE_UNITS            60
#define TFD_DEADZONE_SQ               (TFD_DEADZONE_UNITS * TFD_DEADZONE_UNITS)

// Maximum duration for a 3-finger touch-and-lift within the deadzone to be
// replayed as a native Windows PTP 3-finger tap.
#define TFD_TAP_MAX_DURATION_MS       250U

// Brief grace window for staggered finger lift-off (3 -> 2 -> 1 -> 0) during
// a 3-finger tap before aborting tap detection and passing through.
#define TFD_TAP_STAGGER_GRACE_MS      60U

// Brief grace window when 1 or 2 fingers touch down during LIFT_DELAY,
// allowing a staggered 3-finger landing (0 -> 1 -> 2 -> 3) to continue a
// long drag while releasing quickly on single-finger move or 2-finger scroll.
#define TFD_RETOUCH_GRACE_MS          30U

// Movement threshold (~0.65 mm) for 1 or 2 fingers during RETOUCH_PENDING to
// immediately release the held drag and hand off to cursor move / 2-finger scroll.
#define TFD_RETOUCH_MOVE_UNITS        30
#define TFD_RETOUCH_MOVE_SQ           (TFD_RETOUCH_MOVE_UNITS * TFD_RETOUCH_MOVE_UNITS)

// Brief tolerance window in DRAGGING when validCount drops from 3 to 2
// (e.g. one finger briefly lifts slightly during a long drag), allowing smooth
// movement from the remaining 2 matched contacts before freezing position.
#define TFD_TWO_FINGER_DRAG_GRACE_MS  120U

#define TFD_DEFAULT_CONTACT_WIDTH     200U
#define TFD_DEFAULT_CONTACT_HEIGHT    200U

typedef enum _TFD_PHASE {
    TFD_STATE_IDLE = 0,
    TFD_STATE_ARMED = 1,
    TFD_STATE_DRAGGING = 2,
    TFD_STATE_LIFT_DELAY = 3,
    TFD_STATE_RETOUCH_PENDING = 4
} TFD_PHASE;

typedef enum _TFD_REPORT_ACTION {
    TFD_ACTION_PASSTHROUGH = 0,
    TFD_ACTION_OVERRIDE_REPORT = 1
} TFD_REPORT_ACTION;

typedef enum _TFD_TIMER_ACTION {
    TFD_TIMER_NONE = 0,
    TFD_TIMER_STOP = 1,
    TFD_TIMER_START = 2
} TFD_TIMER_ACTION;

typedef struct _TFD_CONTACT {
    TFD_U32 ContactId;
    TFD_U16 X;
    TFD_U16 Y;
    TFD_U16 Width;
    TFD_U16 Height;
    TFD_U16 Pressure;
    TFD_U8  TipSwitch;
    TFD_U8  Confidence;
} TFD_CONTACT;

typedef struct _TFD_INPUT_FRAME {
    TFD_U64     NowMs;
    TFD_U16     ScanTime;
    TFD_U8      PhysicalButton;
    TFD_U8      ContactCount;
    TFD_CONTACT Contacts[TFD_MAX_CONTACTS];
} TFD_INPUT_FRAME;

typedef struct _TFD_CONFIG {
    TFD_BOOL Enabled;
    TFD_U32  ReleaseDelayMs;
    TFD_U16  MaxX;
    TFD_U16  MaxY;
} TFD_CONFIG;

typedef struct _TFD_SYNTH_REPORT {
    TFD_U8      IsButtonClicked;
    TFD_U8      ContactCount;
    TFD_U16     MechanicalForce;
    TFD_CONTACT Contact;
    TFD_CONTACT Contacts[TFD_MAX_CONTACTS];
} TFD_SYNTH_REPORT;

typedef struct _TFD_ACTION {
    TFD_REPORT_ACTION ReportAction;
    TFD_TIMER_ACTION  TimerAction;
    TFD_U32           TimerDelayMs;
    TFD_SYNTH_REPORT  Report;
} TFD_ACTION;

typedef struct _TFD_TRACKED_FINGER {
    TFD_U32 ContactId;
    TFD_U16 X;
    TFD_U16 Y;
} TFD_TRACKED_FINGER;

typedef struct _TFD_STATE {
    TFD_PHASE          Phase;
    TFD_I32            AnchorX;
    TFD_I32            AnchorY;
    TFD_I32            SynthX;
    TFD_I32            SynthY;
    TFD_U32            SyntheticContactId;
    TFD_U64            ArmedStartMs;
    TFD_U64            ArmedStaggerStartMs;
    TFD_U8             ArmedContactCount;
    TFD_CONTACT        ArmedContacts[TFD_MAX_CONTACTS];
    TFD_BOOL           TwoFingerGraceActive;
    TFD_U64            TwoFingerGraceStartMs;
    TFD_U64            LiftStartMs;
    TFD_U64            RetouchStartMs;
    TFD_I32            RetouchAnchorX;
    TFD_I32            RetouchAnchorY;
    TFD_U8             RetouchFingerCount;
    TFD_U32            ActiveReleaseDelayMs;
    TFD_U16            LastScanTime;
    TFD_BOOL           PendingRelease;
    TFD_BOOL           PendingReleaseInProgress;
    TFD_U32            SyntheticDownInFlight;
    TFD_U16            PendingReleaseScanTime;
    TFD_BOOL           PendingFollowUp;
    TFD_BOOL           PendingFollowUpInProgress;
    TFD_BOOL           PendingFollowUpNeedsResetRelease;
    TFD_U16            PendingFollowUpScanTime;
    TFD_SYNTH_REPORT   PendingFollowUpReport;
    TFD_U8             PrevFingerCount;
    TFD_TRACKED_FINGER PrevFingers[TFD_MAX_CONTACTS];
} TFD_STATE;

TFD_INLINE void
TfdZeroMemory(
    void* Buffer,
    TFD_U32 Size
)
{
    TFD_U8* p = (TFD_U8*)Buffer;
    TFD_U32 i;
    for (i = 0; i < Size; i++) {
        p[i] = 0;
    }
}

TFD_INLINE TFD_U32
TfdClampReleaseDelay(
    TFD_U32 DelayMs
)
{
    return (DelayMs > TFD_MAX_RELEASE_DELAY_MS) ? TFD_MAX_RELEASE_DELAY_MS : DelayMs;
}

TFD_INLINE TFD_U16
TfdClampCoord(
    TFD_I32 Value,
    TFD_U16 MaxValue
)
{
    if (Value < 0) {
        return 0;
    }
    if (MaxValue > 0 && Value > (TFD_I32)MaxValue) {
        return MaxValue;
    }
    return (TFD_U16)Value;
}

TFD_INLINE void
TfdInit(
    TFD_STATE* State
)
{
    TfdZeroMemory(State, (TFD_U32)sizeof(*State));
    State->Phase = TFD_STATE_IDLE;
}

// Returns TFD_TRUE if a synthetic button-up release is pending delivery to HIDCLASS.
TFD_INLINE TFD_BOOL
TfdHasPendingRelease(
    const TFD_STATE* State
)
{
    return State->PendingRelease ? TFD_TRUE : TFD_FALSE;
}

// Returns TFD_TRUE if a synthetic button-up release or follow-up report is
// currently being completed outside the state lock (between request retrieval
// and WdfRequestComplete).
TFD_INLINE TFD_BOOL
TfdIsReleaseInProgress(
    const TFD_STATE* State
)
{
    return (State->PendingReleaseInProgress || State->PendingFollowUpInProgress)
           ? TFD_TRUE : TFD_FALSE;
}

// Returns TFD_TRUE if a synthetic follow-up report (e.g., 3-finger tap lift or
// preserved 1/2-finger handoff frame) is pending delivery to HIDCLASS.
TFD_INLINE TFD_BOOL
TfdHasPendingFollowUp(
    const TFD_STATE* State
)
{
    return State->PendingFollowUp ? TFD_TRUE : TFD_FALSE;
}

// Returns TFD_TRUE if one or more synthetic button-down reports are currently
// being completed outside the state lock (between TfdProcessFrame and
// WdfRequestComplete).
TFD_INLINE TFD_BOOL
TfdHasInFlightSyntheticDown(
    const TFD_STATE* State
)
{
    return (State->SyntheticDownInFlight > 0) ? TFD_TRUE : TFD_FALSE;
}

// Returns TFD_TRUE if Action produces a synthetic button-down report that must
// be tracked until WdfRequestComplete returns so a concurrent reset or timeout
// cannot complete a button-up ahead of it.
TFD_INLINE TFD_BOOL
TfdActionIsSyntheticDown(
    const TFD_ACTION* Action
)
{
    return (Action != 0 &&
            Action->ReportAction == TFD_ACTION_OVERRIDE_REPORT &&
            Action->Report.IsButtonClicked != 0)
           ? TFD_TRUE : TFD_FALSE;
}

// Marks a synthetic button-down report as in-flight before releasing the state
// lock to complete its WDFREQUEST.
TFD_INLINE void
TfdBeginSyntheticDown(
    TFD_STATE* State
)
{
    State->SyntheticDownInFlight++;
}

// Marks an in-flight synthetic button-down report as finished after its
// WDFREQUEST completion (or failure) returns outside the state lock.
TFD_INLINE void
TfdFinishSyntheticDown(
    TFD_STATE* State
)
{
    if (State->SyntheticDownInFlight > 0) {
        State->SyntheticDownInFlight--;
    }
}

// Begins delivery of a pending synthetic button-up release once the caller has
// acquired a HID read request to complete. Transitions PendingRelease ->
// PendingReleaseInProgress so concurrent new input reports cannot overtake the
// button-up while WdfRequestComplete executes outside the state lock. Refuses
// to start delivery while any synthetic button-down report is still in flight.
TFD_INLINE TFD_BOOL
TfdBeginPendingReleaseDelivery(
    TFD_STATE* State,
    TFD_U16* OutScanTime
)
{
    if (!State->PendingRelease ||
        State->PendingReleaseInProgress ||
        State->SyntheticDownInFlight > 0) {
        return TFD_FALSE;
    }
    State->PendingRelease = TFD_FALSE;
    State->PendingReleaseInProgress = TFD_TRUE;
    if (OutScanTime != 0) {
        *OutScanTime = State->PendingReleaseScanTime;
    }
    return TFD_TRUE;
}

// Finishes an in-progress synthetic button-up delivery after WdfRequestComplete
// returns. Clears PendingReleaseInProgress and, if completion failed, restores
// PendingRelease so a subsequent read request will retry delivery.
TFD_INLINE void
TfdFinishPendingReleaseDelivery(
    TFD_STATE* State,
    TFD_BOOL Succeeded,
    TFD_U16 ScanTime
)
{
    State->PendingReleaseInProgress = TFD_FALSE;
    if (!Succeeded && State->Phase == TFD_STATE_IDLE) {
        State->PendingRelease = TFD_TRUE;
        State->PendingReleaseScanTime = ScanTime;
    }
}

// Consumes a pending synthetic button-up release directly (for callers that
// complete synchronously without a separate finish step).
TFD_INLINE TFD_BOOL
TfdConsumePendingRelease(
    TFD_STATE* State,
    TFD_U16* OutScanTime
)
{
    if (!State->PendingRelease ||
        State->PendingReleaseInProgress ||
        State->SyntheticDownInFlight > 0) {
        return TFD_FALSE;
    }
    State->PendingRelease = TFD_FALSE;
    if (OutScanTime != 0) {
        *OutScanTime = State->PendingReleaseScanTime;
    }
    return TFD_TRUE;
}

// Restores a pending release if completing the retrieved HID read request failed.
TFD_INLINE void
TfdRequeuePendingRelease(
    TFD_STATE* State,
    TFD_U16 ScanTime
)
{
    if (State->Phase == TFD_STATE_IDLE) {
        State->PendingRelease = TFD_TRUE;
        State->PendingReleaseScanTime = ScanTime;
    }
}

// Begins delivery of a pending follow-up report once the caller has acquired
// a HID read request to complete. Refuses to start while a pending release,
// another pending delivery, or any in-flight synthetic report is active.
TFD_INLINE TFD_BOOL
TfdBeginPendingFollowUpDelivery(
    TFD_STATE* State,
    TFD_SYNTH_REPORT* OutReport,
    TFD_U16* OutScanTime
)
{
    if (!State->PendingFollowUp ||
        State->PendingRelease ||
        State->PendingReleaseInProgress ||
        State->PendingFollowUpInProgress ||
        State->SyntheticDownInFlight > 0) {
        return TFD_FALSE;
    }
    State->PendingFollowUp = TFD_FALSE;
    State->PendingFollowUpInProgress = TFD_TRUE;
    if (OutReport != 0) {
        *OutReport = State->PendingFollowUpReport;
    }
    if (OutScanTime != 0) {
        *OutScanTime = State->PendingFollowUpScanTime;
    }
    return TFD_TRUE;
}

// Finishes an in-progress follow-up delivery after WdfRequestComplete returns.
// If completion failed and no reset/release superseded it, restores
// PendingFollowUp so a subsequent read request will retry delivery.
TFD_INLINE void
TfdFinishPendingFollowUpDelivery(
    TFD_STATE* State,
    TFD_BOOL Succeeded,
    const TFD_SYNTH_REPORT* Report,
    TFD_U16 ScanTime
)
{
    State->PendingFollowUpInProgress = TFD_FALSE;
    if (!Succeeded &&
        State->Phase == TFD_STATE_IDLE &&
        !State->PendingRelease &&
        Report != 0) {
        State->PendingFollowUp = TFD_TRUE;
        State->PendingFollowUpReport = *Report;
        State->PendingFollowUpScanTime = ScanTime;
    }
}

// Consumes a pending follow-up report directly (for callers that complete
// synchronously without a separate finish step).
TFD_INLINE TFD_BOOL
TfdConsumePendingFollowUp(
    TFD_STATE* State,
    TFD_SYNTH_REPORT* OutReport,
    TFD_U16* OutScanTime
)
{
    if (!State->PendingFollowUp ||
        State->PendingRelease ||
        State->PendingReleaseInProgress ||
        State->PendingFollowUpInProgress ||
        State->SyntheticDownInFlight > 0) {
        return TFD_FALSE;
    }
    State->PendingFollowUp = TFD_FALSE;
    State->PendingFollowUpNeedsResetRelease = TFD_FALSE;
    if (OutReport != 0) {
        *OutReport = State->PendingFollowUpReport;
    }
    if (OutScanTime != 0) {
        *OutScanTime = State->PendingFollowUpScanTime;
    }
    return TFD_TRUE;
}

// Resets the state machine to IDLE (e.g., on D0Exit, disconnect, disable, or
// malformed input recovery). If a synthetic left button was held down (or a
// release was already pending, or a 3-finger tap down had an undelivered up),
// marks PendingRelease = TFD_TRUE so the release is kept until a HID read
// request is available to deliver it. Preserves PendingReleaseInProgress,
// PendingFollowUpInProgress, and SyntheticDownInFlight so a concurrent reset
// cannot allow new input to overtake an in-flight report.
TFD_INLINE TFD_BOOL
TfdReset(
    TFD_STATE* State,
    TFD_U16* OutScanTime
)
{
    TFD_BOOL inProgress = State->PendingReleaseInProgress ? TFD_TRUE : TFD_FALSE;
    TFD_BOOL followUpInProgress = State->PendingFollowUpInProgress ? TFD_TRUE : TFD_FALSE;
    TFD_U32 synthDownInFlight = State->SyntheticDownInFlight;
    TFD_BOOL needButtonUp = (State->Phase == TFD_STATE_DRAGGING ||
                             State->Phase == TFD_STATE_LIFT_DELAY ||
                             State->Phase == TFD_STATE_RETOUCH_PENDING ||
                             State->PendingRelease ||
                             (State->PendingFollowUp && State->PendingFollowUpNeedsResetRelease))
                            ? TFD_TRUE : TFD_FALSE;
    TFD_U16 scanTime = State->PendingRelease
                       ? State->PendingReleaseScanTime
                       : (TFD_U16)(State->LastScanTime + 10U);

    TfdZeroMemory(State, (TFD_U32)sizeof(*State));
    State->Phase = TFD_STATE_IDLE;
    State->LastScanTime = scanTime;
    State->PendingReleaseInProgress = inProgress;
    State->PendingFollowUpInProgress = followUpInProgress;
    State->SyntheticDownInFlight = synthDownInFlight;
    if (needButtonUp) {
        State->PendingRelease = TFD_TRUE;
        State->PendingReleaseScanTime = scanTime;
    }

    if (OutScanTime != 0) {
        *OutScanTime = scanTime;
    }
    return needButtonUp;
}

TFD_INLINE void
TfdFillButtonUpAction(
    TFD_ACTION* Action,
    TFD_TIMER_ACTION TimerAction
)
{
    TfdZeroMemory(Action, (TFD_U32)sizeof(*Action));
    Action->ReportAction = TFD_ACTION_OVERRIDE_REPORT;
    Action->TimerAction = TimerAction;
    Action->Report.IsButtonClicked = 0;
    Action->Report.ContactCount = 0;
    Action->Report.MechanicalForce = 0;
}

TFD_INLINE void
TfdFillHoldEmptyAction(
    TFD_ACTION* Action,
    TFD_TIMER_ACTION TimerAction,
    TFD_U32 TimerDelayMs
)
{
    TfdZeroMemory(Action, (TFD_U32)sizeof(*Action));
    Action->ReportAction = TFD_ACTION_OVERRIDE_REPORT;
    Action->TimerAction = TimerAction;
    Action->TimerDelayMs = TimerDelayMs;
    Action->Report.IsButtonClicked = 1;
    Action->Report.ContactCount = 0;
    Action->Report.MechanicalForce = 0;
}

TFD_INLINE void
TfdFillDragContactAction(
    const TFD_STATE* State,
    const TFD_CONFIG* Config,
    TFD_U8 TipSwitch,
    TFD_U16 Width,
    TFD_U16 Height,
    TFD_U16 Pressure,
    TFD_TIMER_ACTION TimerAction,
    TFD_U32 TimerDelayMs,
    TFD_ACTION* Action
)
{
    TfdZeroMemory(Action, (TFD_U32)sizeof(*Action));
    Action->ReportAction = TFD_ACTION_OVERRIDE_REPORT;
    Action->TimerAction = TimerAction;
    Action->TimerDelayMs = TimerDelayMs;
    Action->Report.IsButtonClicked = 1;
    Action->Report.ContactCount = 1;
    Action->Report.Contact.ContactId = State->SyntheticContactId;
    Action->Report.Contact.TipSwitch = TipSwitch;
    Action->Report.Contact.Confidence = 1;
    Action->Report.Contact.X = TfdClampCoord(State->SynthX, Config->MaxX);
    Action->Report.Contact.Y = TfdClampCoord(State->SynthY, Config->MaxY);
    if (TipSwitch) {
        Action->Report.Contact.Width = Width ? Width : (TFD_U16)TFD_DEFAULT_CONTACT_WIDTH;
        Action->Report.Contact.Height = Height ? Height : (TFD_U16)TFD_DEFAULT_CONTACT_HEIGHT;
        Action->Report.Contact.Pressure = Pressure;
        Action->Report.MechanicalForce = Pressure;
    } else {
        Action->Report.Contact.Width = 0;
        Action->Report.Contact.Height = 0;
        Action->Report.Contact.Pressure = 0;
        Action->Report.MechanicalForce = 0;
    }
    Action->Report.Contacts[0] = Action->Report.Contact;
}

TFD_INLINE void
TfdFillContactsReport(
    TFD_SYNTH_REPORT* Report,
    const TFD_CONTACT* Contacts,
    TFD_U8 ContactCount,
    TFD_U8 TipSwitch
)
{
    TFD_U8 i;
    TFD_U8 count = ContactCount;

    if (count > TFD_MAX_CONTACTS) {
        count = TFD_MAX_CONTACTS;
    }
    TfdZeroMemory(Report, (TFD_U32)sizeof(*Report));
    Report->IsButtonClicked = 0;
    Report->ContactCount = count;
    Report->MechanicalForce = 0;
    for (i = 0; i < count; i++) {
        Report->Contacts[i] = Contacts[i];
        Report->Contacts[i].TipSwitch = TipSwitch;
        Report->Contacts[i].Confidence = 1;
        if (TipSwitch) {
            if (Report->Contacts[i].Width == 0) {
                Report->Contacts[i].Width = (TFD_U16)TFD_DEFAULT_CONTACT_WIDTH;
            }
            if (Report->Contacts[i].Height == 0) {
                Report->Contacts[i].Height = (TFD_U16)TFD_DEFAULT_CONTACT_HEIGHT;
            }
        } else {
            Report->Contacts[i].Width = 0;
            Report->Contacts[i].Height = 0;
            Report->Contacts[i].Pressure = 0;
        }
    }
    if (count > 0) {
        Report->Contact = Report->Contacts[0];
    }
}

TFD_INLINE void
TfdQueuePendingFollowUp(
    TFD_STATE* State,
    const TFD_CONTACT* Contacts,
    TFD_U8 ContactCount,
    TFD_U8 TipSwitch,
    TFD_U16 ScanTime,
    TFD_BOOL NeedsResetRelease
)
{
    TfdFillContactsReport(&State->PendingFollowUpReport, Contacts, ContactCount, TipSwitch);
    State->PendingFollowUp = TFD_TRUE;
    State->PendingFollowUpNeedsResetRelease = NeedsResetRelease;
    State->PendingFollowUpScanTime = ScanTime;
}

TFD_INLINE void
TfdApplyMatchedFingerDelta(
    TFD_STATE* State,
    const TFD_CONFIG* Config,
    const TFD_CONTACT* ValidContacts,
    TFD_U8 ValidCount
)
{
    TFD_I32 deltaSumX = 0;
    TFD_I32 deltaSumY = 0;
    TFD_I32 matchCount = 0;
    TFD_U8 i;
    TFD_U8 j;

    for (i = 0; i < ValidCount; i++) {
        for (j = 0; j < State->PrevFingerCount; j++) {
            if (ValidContacts[i].ContactId == State->PrevFingers[j].ContactId) {
                deltaSumX += (TFD_I32)ValidContacts[i].X - (TFD_I32)State->PrevFingers[j].X;
                deltaSumY += (TFD_I32)ValidContacts[i].Y - (TFD_I32)State->PrevFingers[j].Y;
                matchCount++;
                break;
            }
        }
    }

    if (matchCount > 0) {
        State->SynthX = (TFD_I32)TfdClampCoord(State->SynthX + (deltaSumX / matchCount), Config->MaxX);
        State->SynthY = (TFD_I32)TfdClampCoord(State->SynthY + (deltaSumY / matchCount), Config->MaxY);
    }
}

TFD_INLINE TFD_BOOL
TfdContactsMatchArmedWithinDeadzone(
    const TFD_STATE* State,
    const TFD_CONTACT* ValidContacts,
    TFD_U8 ValidCount
)
{
    TFD_U8 i;
    TFD_U8 j;

    if (State->ArmedContactCount != 3 || ValidCount == 0 || ValidCount > 2) {
        return TFD_FALSE;
    }

    for (i = 0; i < ValidCount; i++) {
        TFD_BOOL matched = TFD_FALSE;
        for (j = 0; j < State->ArmedContactCount; j++) {
            if (ValidContacts[i].ContactId == State->ArmedContacts[j].ContactId) {
                TFD_I32 dx = (TFD_I32)ValidContacts[i].X - (TFD_I32)State->ArmedContacts[j].X;
                TFD_I32 dy = (TFD_I32)ValidContacts[i].Y - (TFD_I32)State->ArmedContacts[j].Y;
                if ((dx * dx + dy * dy) >= TFD_DEADZONE_SQ) {
                    return TFD_FALSE;
                }
                matched = TFD_TRUE;
                break;
            }
        }
        if (!matched) {
            return TFD_FALSE;
        }
    }

    return TFD_TRUE;
}

TFD_INLINE void
TfdSavePrevFingers(
    TFD_STATE* State,
    const TFD_CONTACT* ValidContacts,
    TFD_U8 ValidCount
)
{
    TFD_U8 i;
    State->PrevFingerCount = ValidCount;
    for (i = 0; i < ValidCount && i < TFD_MAX_CONTACTS; i++) {
        State->PrevFingers[i].ContactId = ValidContacts[i].ContactId;
        State->PrevFingers[i].X = ValidContacts[i].X;
        State->PrevFingers[i].Y = ValidContacts[i].Y;
    }
}

// Processes a single input frame through the three-finger drag state machine.
TFD_INLINE void
TfdProcessFrame(
    TFD_STATE* State,
    const TFD_CONFIG* Config,
    const TFD_INPUT_FRAME* Input,
    TFD_ACTION* Action
)
{
    TFD_CONTACT valid[TFD_MAX_CONTACTS];
    TFD_U8 validCount = 0;
    TFD_U8 i;
    TFD_U8 rawCount;
    TFD_I32 sumX = 0;
    TFD_I32 sumY = 0;
    TFD_U32 sumW = 0;
    TFD_U32 sumH = 0;
    TFD_U32 sumP = 0;
    TFD_I32 centroidX = 0;
    TFD_I32 centroidY = 0;
    TFD_U16 avgW = (TFD_U16)TFD_DEFAULT_CONTACT_WIDTH;
    TFD_U16 avgH = (TFD_U16)TFD_DEFAULT_CONTACT_HEIGHT;
    TFD_U16 avgP = 0;
    TFD_U32 releaseDelayMs;

    TfdZeroMemory(Action, (TFD_U32)sizeof(*Action));
    Action->ReportAction = TFD_ACTION_PASSTHROUGH;
    Action->TimerAction = TFD_TIMER_NONE;

    State->LastScanTime = Input->ScanTime;
    releaseDelayMs = TfdClampReleaseDelay(Config->ReleaseDelayMs);

    // If a button-up release is still pending delivery (e.g., timer expired or
    // device reset/disabled while no HID read was queued), deliver it first so
    // it is strictly ordered ahead of any new contacts or passthrough frames.
    if (State->PendingRelease) {
        State->PendingRelease = TFD_FALSE;
        State->PendingFollowUp = TFD_FALSE;
        State->PendingFollowUpNeedsResetRelease = TFD_FALSE;
        State->Phase = TFD_STATE_IDLE;
        State->PrevFingerCount = 0;
        State->ArmedContactCount = 0;
        State->TwoFingerGraceActive = TFD_FALSE;
        TfdFillButtonUpAction(Action, TFD_TIMER_STOP);
        return;
    }

    // If a synthetic follow-up report (e.g., 3-finger tap lift or preserved
    // 1/2-finger handoff frame) was not yet drained via TryDeliverPendingRelease,
    // emit it ahead of new hardware frames so ordering is preserved.
    if (State->PendingFollowUp) {
        State->PendingFollowUp = TFD_FALSE;
        State->PendingFollowUpNeedsResetRelease = TFD_FALSE;
        Action->ReportAction = TFD_ACTION_OVERRIDE_REPORT;
        Action->TimerAction = TFD_TIMER_NONE;
        Action->Report = State->PendingFollowUpReport;
        return;
    }

    // If feature is disabled, cleanly release any active drag and pass through.
    if (!Config->Enabled) {
        TFD_BOOL wasHolding = (State->Phase == TFD_STATE_DRAGGING ||
                               State->Phase == TFD_STATE_LIFT_DELAY ||
                               State->Phase == TFD_STATE_RETOUCH_PENDING)
                              ? TFD_TRUE : TFD_FALSE;
        State->Phase = TFD_STATE_IDLE;
        State->PrevFingerCount = 0;
        State->ArmedContactCount = 0;
        State->TwoFingerGraceActive = TFD_FALSE;
        if (wasHolding) {
            TfdFillButtonUpAction(Action, TFD_TIMER_STOP);
        }
        return;
    }

    // Collect valid, non-palm contacts (TipSwitch != 0 && Confidence != 0).
    rawCount = Input->ContactCount;
    if (rawCount > TFD_MAX_CONTACTS) {
        rawCount = TFD_MAX_CONTACTS;
    }
    for (i = 0; i < rawCount; i++) {
        if (Input->Contacts[i].TipSwitch != 0 && Input->Contacts[i].Confidence != 0) {
            valid[validCount] = Input->Contacts[i];
            sumX += (TFD_I32)Input->Contacts[i].X;
            sumY += (TFD_I32)Input->Contacts[i].Y;
            sumW += (TFD_U32)Input->Contacts[i].Width;
            sumH += (TFD_U32)Input->Contacts[i].Height;
            sumP += (TFD_U32)Input->Contacts[i].Pressure;
            validCount++;
        }
    }

    if (validCount > 0) {
        centroidX = sumX / (TFD_I32)validCount;
        centroidY = sumY / (TFD_I32)validCount;
        avgW = (TFD_U16)(sumW / (TFD_U32)validCount);
        avgH = (TFD_U16)(sumH / (TFD_U32)validCount);
        avgP = (TFD_U16)(sumP / (TFD_U32)validCount);
    }

    switch (State->Phase) {
    case TFD_STATE_IDLE:
        if (validCount == 3 && !Input->PhysicalButton) {
            State->Phase = TFD_STATE_ARMED;
            State->AnchorX = centroidX;
            State->AnchorY = centroidY;
            State->ArmedStartMs = Input->NowMs;
            State->ArmedStaggerStartMs = 0;
            State->ArmedContactCount = 3;
            for (i = 0; i < 3; i++) {
                State->ArmedContacts[i] = valid[i];
            }
            TfdSavePrevFingers(State, valid, validCount);
            // Suppress contacts during deadzone so Windows PTP does not start a 3-finger swipe.
            TfdFillButtonUpAction(Action, TFD_TIMER_NONE);
        }
        break;

    case TFD_STATE_ARMED:
        if (Input->PhysicalButton || validCount >= 4) {
            // Immediately clear armed cache and passthrough for 4-finger gestures or physical clicks.
            State->Phase = TFD_STATE_IDLE;
            State->PrevFingerCount = 0;
            State->ArmedContactCount = 0;
            State->ArmedStaggerStartMs = 0;
            break;
        }
        if (validCount == 0) {
            TFD_BOOL shouldReplayTap = (State->ArmedContactCount == 3 &&
                                        Input->NowMs >= State->ArmedStartMs &&
                                        (Input->NowMs - State->ArmedStartMs) <= TFD_TAP_MAX_DURATION_MS)
                                       ? TFD_TRUE : TFD_FALSE;
            State->Phase = TFD_STATE_IDLE;
            State->PrevFingerCount = 0;
            State->ArmedStaggerStartMs = 0;
            if (shouldReplayTap) {
                // Replay a native 3-finger tap: emit 3 contacts DOWN now and queue
                // 3 contacts UP as an immediate follow-up report.
                Action->ReportAction = TFD_ACTION_OVERRIDE_REPORT;
                Action->TimerAction = TFD_TIMER_NONE;
                TfdFillContactsReport(&Action->Report, State->ArmedContacts, 3, 1);
                TfdQueuePendingFollowUp(
                    State,
                    State->ArmedContacts,
                    3,
                    0,
                    (TFD_U16)(Input->ScanTime + 10U),
                    TFD_TRUE
                );
            }
            State->ArmedContactCount = 0;
            break;
        }
        if (validCount == 1 || validCount == 2) {
            TFD_BOOL withinTapWindow = (Input->NowMs >= State->ArmedStartMs &&
                                        (Input->NowMs - State->ArmedStartMs) <= TFD_TAP_MAX_DURATION_MS)
                                       ? TFD_TRUE : TFD_FALSE;
            if (withinTapWindow && TfdContactsMatchArmedWithinDeadzone(State, valid, validCount)) {
                if (State->ArmedStaggerStartMs == 0) {
                    State->ArmedStaggerStartMs = Input->NowMs;
                }
                if (Input->NowMs >= State->ArmedStaggerStartMs &&
                    (Input->NowMs - State->ArmedStaggerStartMs) <= TFD_TAP_STAGGER_GRACE_MS) {
                    // Brief staggered lift-off (3 -> 2 -> 1 -> 0) during a 3-finger tap:
                    // keep suppressing until all fingers lift.
                    TfdFillButtonUpAction(Action, TFD_TIMER_NONE);
                    break;
                }
            }
            // User transitioned to a 1- or 2-finger gesture: abort ARMED and passthrough.
            State->Phase = TFD_STATE_IDLE;
            State->PrevFingerCount = 0;
            State->ArmedContactCount = 0;
            State->ArmedStaggerStartMs = 0;
            break;
        }
        {
            TFD_I32 dx = centroidX - State->AnchorX;
            TFD_I32 dy = centroidY - State->AnchorY;
            TFD_I32 distSq = dx * dx + dy * dy;
            State->ArmedStaggerStartMs = 0;
            if (distSq >= TFD_DEADZONE_SQ) {
                State->Phase = TFD_STATE_DRAGGING;
                State->ArmedContactCount = 0;
                State->TwoFingerGraceActive = TFD_FALSE;
                State->TwoFingerGraceStartMs = 0;
                State->SynthX = (TFD_I32)TfdClampCoord(centroidX, Config->MaxX);
                State->SynthY = (TFD_I32)TfdClampCoord(centroidY, Config->MaxY);
                State->SyntheticContactId = 0;
                TfdSavePrevFingers(State, valid, validCount);
                TfdFillDragContactAction(State, Config, 1, avgW, avgH, avgP,
                                         TFD_TIMER_STOP, 0, Action);
            } else {
                // Still within deadzone; keep suppressing 3-finger raw contacts.
                TfdFillButtonUpAction(Action, TFD_TIMER_NONE);
            }
        }
        break;

    case TFD_STATE_DRAGGING:
        if (Input->PhysicalButton) {
            // Physical button pressed: immediately hand off to physical click/drag.
            State->Phase = TFD_STATE_IDLE;
            State->PrevFingerCount = 0;
            State->TwoFingerGraceActive = TFD_FALSE;
            Action->ReportAction = TFD_ACTION_PASSTHROUGH;
            Action->TimerAction = TFD_TIMER_STOP;
            break;
        }
        if (validCount >= 4) {
            // Different finger count added (4+ fingers): release cleanly.
            State->Phase = TFD_STATE_IDLE;
            State->PrevFingerCount = 0;
            State->TwoFingerGraceActive = TFD_FALSE;
            TfdFillButtonUpAction(Action, TFD_TIMER_STOP);
            break;
        }
        if (validCount == 0) {
            // All fingers lifted.
            State->PrevFingerCount = 0;
            State->TwoFingerGraceActive = TFD_FALSE;
            if (releaseDelayMs == 0) {
                State->Phase = TFD_STATE_IDLE;
                TfdFillButtonUpAction(Action, TFD_TIMER_STOP);
            } else {
                State->Phase = TFD_STATE_LIFT_DELAY;
                State->LiftStartMs = Input->NowMs;
                State->ActiveReleaseDelayMs = releaseDelayMs;
                // Emit synthetic finger-up with button still held so re-touching
                // elsewhere on the pad continues the drag without jumping.
                TfdFillDragContactAction(State, Config, 0, 0, 0, 0,
                                         TFD_TIMER_START, releaseDelayMs, Action);
            }
            break;
        }

        // Active dragging with 1..3 fingers:
        // - 3 fingers: track matched ContactId average delta normally.
        // - 2 fingers: allow smooth continuation via matched ContactId delta
        //   within TFD_TWO_FINGER_DRAG_GRACE_MS so brief accidental lift of one
        //   finger during a long drag does not freeze the cursor.
        // - 1 finger (or 2 fingers past grace window): freeze position to avoid
        //   end-of-drag jitter during staggered lift-off.
        if (validCount == 3) {
            State->TwoFingerGraceActive = TFD_FALSE;
            State->TwoFingerGraceStartMs = 0;
            TfdApplyMatchedFingerDelta(State, Config, valid, validCount);
            TfdSavePrevFingers(State, valid, validCount);
        } else if (validCount == 2) {
            if (!State->TwoFingerGraceActive && State->PrevFingerCount == 3) {
                State->TwoFingerGraceActive = TFD_TRUE;
                State->TwoFingerGraceStartMs = Input->NowMs;
            }
            if (State->TwoFingerGraceActive &&
                Input->NowMs >= State->TwoFingerGraceStartMs &&
                (Input->NowMs - State->TwoFingerGraceStartMs) <= TFD_TWO_FINGER_DRAG_GRACE_MS) {
                TfdApplyMatchedFingerDelta(State, Config, valid, validCount);
            }
            TfdSavePrevFingers(State, valid, validCount);
        } else {
            State->TwoFingerGraceActive = TFD_FALSE;
            State->TwoFingerGraceStartMs = 0;
            TfdSavePrevFingers(State, valid, validCount);
        }

        TfdFillDragContactAction(State, Config, 1, avgW, avgH, avgP,
                                 TFD_TIMER_NONE, 0, Action);
        break;

    case TFD_STATE_LIFT_DELAY:
        if (Input->PhysicalButton) {
            State->Phase = TFD_STATE_IDLE;
            State->PrevFingerCount = 0;
            Action->ReportAction = TFD_ACTION_PASSTHROUGH;
            Action->TimerAction = TFD_TIMER_STOP;
            break;
        }
        if (Input->NowMs >= State->LiftStartMs &&
            (Input->NowMs - State->LiftStartMs) >= State->ActiveReleaseDelayMs) {
            // Release delay expired.
            State->Phase = TFD_STATE_IDLE;
            State->PrevFingerCount = 0;
            TfdFillButtonUpAction(Action, TFD_TIMER_STOP);
            if (validCount == 1 || validCount == 2) {
                TfdQueuePendingFollowUp(
                    State,
                    valid,
                    validCount,
                    1,
                    (TFD_U16)(Input->ScanTime + 10U),
                    TFD_FALSE
                );
            }
            break;
        }
        if (validCount == 0) {
            // Still lifted within delay window; hold button down.
            TfdFillHoldEmptyAction(Action, TFD_TIMER_NONE, 0);
            break;
        }
        if (validCount == 3) {
            // Re-touched with 3 fingers within delay window: continue long drag!
            State->Phase = TFD_STATE_DRAGGING;
            State->TwoFingerGraceActive = TFD_FALSE;
            State->TwoFingerGraceStartMs = 0;
            State->SyntheticContactId = (State->SyntheticContactId + 1U) & 0x0FU;
            State->SynthX = (TFD_I32)TfdClampCoord(centroidX, Config->MaxX);
            State->SynthY = (TFD_I32)TfdClampCoord(centroidY, Config->MaxY);
            TfdSavePrevFingers(State, valid, validCount);
            TfdFillDragContactAction(State, Config, 1, avgW, avgH, avgP,
                                     TFD_TIMER_STOP, 0, Action);
            break;
        }
        if (validCount >= 4) {
            // Different finger count placed after lifting: release immediately.
            State->Phase = TFD_STATE_IDLE;
            State->PrevFingerCount = 0;
            TfdFillButtonUpAction(Action, TFD_TIMER_STOP);
            break;
        }

        // validCount is 1 or 2: enter brief RETOUCH_PENDING window to distinguish
        // staggered 3-finger landing from a single-finger tap/move or 2-finger scroll.
        State->Phase = TFD_STATE_RETOUCH_PENDING;
        State->RetouchStartMs = Input->NowMs;
        State->RetouchAnchorX = centroidX;
        State->RetouchAnchorY = centroidY;
        State->RetouchFingerCount = validCount;
        TfdFillHoldEmptyAction(Action, TFD_TIMER_NONE, 0);
        break;

    case TFD_STATE_RETOUCH_PENDING:
        if (Input->PhysicalButton) {
            State->Phase = TFD_STATE_IDLE;
            State->PrevFingerCount = 0;
            Action->ReportAction = TFD_ACTION_PASSTHROUGH;
            Action->TimerAction = TFD_TIMER_STOP;
            break;
        }
        if (validCount == 3) {
            // 3rd finger landed within grace window: continue long drag!
            State->Phase = TFD_STATE_DRAGGING;
            State->TwoFingerGraceActive = TFD_FALSE;
            State->TwoFingerGraceStartMs = 0;
            State->SyntheticContactId = (State->SyntheticContactId + 1U) & 0x0FU;
            State->SynthX = (TFD_I32)TfdClampCoord(centroidX, Config->MaxX);
            State->SynthY = (TFD_I32)TfdClampCoord(centroidY, Config->MaxY);
            TfdSavePrevFingers(State, valid, validCount);
            TfdFillDragContactAction(State, Config, 1, avgW, avgH, avgP,
                                     TFD_TIMER_STOP, 0, Action);
            break;
        }
        {
            TFD_BOOL shouldRelease = TFD_FALSE;
            if (validCount == 0 || validCount >= 4) {
                // Single tap completed (0 -> 1 -> 0) or 4+ fingers placed.
                shouldRelease = TFD_TRUE;
            } else if (Input->NowMs >= State->RetouchStartMs &&
                       (Input->NowMs - State->RetouchStartMs) >= TFD_RETOUCH_GRACE_MS) {
                // User intentionally held 1 or 2 fingers instead of landing a 3rd.
                shouldRelease = TFD_TRUE;
            } else if (Input->NowMs >= State->LiftStartMs &&
                       (Input->NowMs - State->LiftStartMs) >= State->ActiveReleaseDelayMs) {
                // Overall release delay expired.
                shouldRelease = TFD_TRUE;
            } else if (validCount != State->RetouchFingerCount) {
                // Another finger landed or lifted (e.g., 1 -> 2 during staggered 3-finger landing);
                // re-anchor so the centroid shift from adding a finger does not falsely trip movement.
                State->RetouchFingerCount = validCount;
                State->RetouchAnchorX = centroidX;
                State->RetouchAnchorY = centroidY;
            } else {
                TFD_I32 dx = centroidX - State->RetouchAnchorX;
                TFD_I32 dy = centroidY - State->RetouchAnchorY;
                if ((dx * dx + dy * dy) >= TFD_RETOUCH_MOVE_SQ) {
                    // User moved 1 or 2 fingers: release immediately and preserve first frame.
                    shouldRelease = TFD_TRUE;
                }
            }

            if (shouldRelease) {
                State->Phase = TFD_STATE_IDLE;
                State->PrevFingerCount = 0;
                TfdFillButtonUpAction(Action, TFD_TIMER_STOP);
                if (validCount == 1 || validCount == 2) {
                    TfdQueuePendingFollowUp(
                        State,
                        valid,
                        validCount,
                        1,
                        (TFD_U16)(Input->ScanTime + 10U),
                        TFD_FALSE
                    );
                }
            } else {
                TfdFillHoldEmptyAction(Action, TFD_TIMER_NONE, 0);
            }
        }
        break;
    }
}

// Handles release-timer expiration. Returns TFD_TRUE if the caller should emit
// Action->Report (clean button-up), or TFD_FALSE if the timer was stale or
// needs to be re-armed (check Action->TimerAction == TFD_TIMER_START).
TFD_INLINE TFD_BOOL
TfdOnTimeout(
    TFD_STATE* State,
    TFD_U64 NowMs,
    TFD_ACTION* Action,
    TFD_U16* OutScanTime
)
{
    TfdZeroMemory(Action, (TFD_U32)sizeof(*Action));
    Action->ReportAction = TFD_ACTION_PASSTHROUGH;
    Action->TimerAction = TFD_TIMER_NONE;

    if (State->Phase != TFD_STATE_LIFT_DELAY && State->Phase != TFD_STATE_RETOUCH_PENDING) {
        return TFD_FALSE;
    }

    // Guard against stale callbacks from an earlier lift or slightly early timer wakeups.
    if (NowMs >= State->LiftStartMs) {
        TFD_U64 elapsed = NowMs - State->LiftStartMs;
        if (elapsed < State->ActiveReleaseDelayMs) {
            TFD_U32 remaining = (TFD_U32)(State->ActiveReleaseDelayMs - elapsed);
            Action->TimerAction = TFD_TIMER_START;
            Action->TimerDelayMs = remaining;
            return TFD_FALSE;
        }
    }

    State->Phase = TFD_STATE_IDLE;
    State->PrevFingerCount = 0;
    State->LastScanTime = (TFD_U16)(State->LastScanTime + 10U);
    State->PendingRelease = TFD_TRUE;
    State->PendingReleaseScanTime = State->LastScanTime;
    if (OutScanTime != 0) {
        *OutScanTime = State->PendingReleaseScanTime;
    }
    TfdFillButtonUpAction(Action, TFD_TIMER_NONE);
    return TFD_TRUE;
}
