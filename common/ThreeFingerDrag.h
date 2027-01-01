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

// Brief grace window when 1 or 2 fingers touch down during LIFT_DELAY,
// allowing a staggered 3-finger landing (0 -> 1 -> 2 -> 3) to continue a
// long drag while still releasing quickly on a single-finger tap or hold.
#define TFD_RETOUCH_GRACE_MS          60U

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

typedef struct _TFD_PENDING_RELEASE_INFO {
    TFD_U16  ScanTime;
    TFD_BOOL HasLiftContact;
    TFD_U32  ContactId;
    TFD_U16  X;
    TFD_U16  Y;
} TFD_PENDING_RELEASE_INFO;

typedef struct _TFD_STATE {
    TFD_PHASE          Phase;
    TFD_I32            AnchorX;
    TFD_I32            AnchorY;
    TFD_I32            SynthX;
    TFD_I32            SynthY;
    TFD_U32            SyntheticContactId;
    TFD_BOOL           SyntheticContactActive;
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
    TFD_BOOL           PendingReleaseHasLift;
    TFD_U32            PendingReleaseContactId;
    TFD_U16            PendingReleaseX;
    TFD_U16            PendingReleaseY;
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

// Returns TFD_TRUE if a synthetic button-up release is currently being completed
// outside the state lock (between request retrieval and WdfRequestComplete).
TFD_INLINE TFD_BOOL
TfdIsReleaseInProgress(
    const TFD_STATE* State
)
{
    return State->PendingReleaseInProgress ? TFD_TRUE : TFD_FALSE;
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
    TFD_PENDING_RELEASE_INFO* OutInfo
)
{
    if (!State->PendingRelease ||
        State->PendingReleaseInProgress ||
        State->SyntheticDownInFlight > 0) {
        return TFD_FALSE;
    }
    if (OutInfo != 0) {
        OutInfo->ScanTime = State->PendingReleaseScanTime;
        OutInfo->HasLiftContact = State->PendingReleaseHasLift ? TFD_TRUE : TFD_FALSE;
        OutInfo->ContactId = State->PendingReleaseContactId;
        OutInfo->X = State->PendingReleaseX;
        OutInfo->Y = State->PendingReleaseY;
    }
    State->PendingRelease = TFD_FALSE;
    State->PendingReleaseHasLift = TFD_FALSE;
    State->PendingReleaseContactId = 0;
    State->PendingReleaseX = 0;
    State->PendingReleaseY = 0;
    State->PendingReleaseInProgress = TFD_TRUE;
    return TFD_TRUE;
}

// Finishes an in-progress synthetic button-up delivery after WdfRequestComplete
// returns. Clears PendingReleaseInProgress and, if completion failed, restores
// PendingRelease (including any closing synthetic lift contact) so a subsequent
// read request will retry delivery.
TFD_INLINE void
TfdFinishPendingReleaseDelivery(
    TFD_STATE* State,
    TFD_BOOL Succeeded,
    const TFD_PENDING_RELEASE_INFO* ReleaseInfo
)
{
    State->PendingReleaseInProgress = TFD_FALSE;
    if (!Succeeded && State->Phase == TFD_STATE_IDLE && ReleaseInfo != 0) {
        State->PendingRelease = TFD_TRUE;
        State->PendingReleaseScanTime = ReleaseInfo->ScanTime;
        State->PendingReleaseHasLift = ReleaseInfo->HasLiftContact ? TFD_TRUE : TFD_FALSE;
        State->PendingReleaseContactId = ReleaseInfo->ContactId;
        State->PendingReleaseX = ReleaseInfo->X;
        State->PendingReleaseY = ReleaseInfo->Y;
    }
}

// Consumes a pending synthetic button-up release directly (for callers that
// complete synchronously without a separate finish step).
TFD_INLINE TFD_BOOL
TfdConsumePendingRelease(
    TFD_STATE* State,
    TFD_PENDING_RELEASE_INFO* OutInfo
)
{
    if (!State->PendingRelease ||
        State->PendingReleaseInProgress ||
        State->SyntheticDownInFlight > 0) {
        return TFD_FALSE;
    }
    if (OutInfo != 0) {
        OutInfo->ScanTime = State->PendingReleaseScanTime;
        OutInfo->HasLiftContact = State->PendingReleaseHasLift ? TFD_TRUE : TFD_FALSE;
        OutInfo->ContactId = State->PendingReleaseContactId;
        OutInfo->X = State->PendingReleaseX;
        OutInfo->Y = State->PendingReleaseY;
    }
    State->PendingRelease = TFD_FALSE;
    State->PendingReleaseHasLift = TFD_FALSE;
    State->PendingReleaseContactId = 0;
    State->PendingReleaseX = 0;
    State->PendingReleaseY = 0;
    return TFD_TRUE;
}

// Restores a pending release if completing the retrieved HID read request failed.
TFD_INLINE void
TfdRequeuePendingRelease(
    TFD_STATE* State,
    const TFD_PENDING_RELEASE_INFO* ReleaseInfo
)
{
    if (State->Phase == TFD_STATE_IDLE && ReleaseInfo != 0) {
        State->PendingRelease = TFD_TRUE;
        State->PendingReleaseScanTime = ReleaseInfo->ScanTime;
        State->PendingReleaseHasLift = ReleaseInfo->HasLiftContact ? TFD_TRUE : TFD_FALSE;
        State->PendingReleaseContactId = ReleaseInfo->ContactId;
        State->PendingReleaseX = ReleaseInfo->X;
        State->PendingReleaseY = ReleaseInfo->Y;
    }
}

// Resets the state machine to IDLE (e.g., on D0Exit, disconnect, disable, or
// malformed input recovery). If a synthetic left button was held down (or a
// release was already pending), marks PendingRelease = TFD_TRUE so the release
// is kept until a HID read request is available to deliver it. If a synthetic
// contact was still down (SyntheticContactActive == TFD_TRUE) or an existing
// pending release already carried a closing lift frame, snapshots the contact
// ID and clamped coordinates so the delivered release closes the contact with
// TipSwitch = 0. Preserves PendingReleaseInProgress and SyntheticDownInFlight.
TFD_INLINE TFD_BOOL
TfdReset(
    TFD_STATE* State,
    TFD_U16* OutScanTime
)
{
    TFD_BOOL inProgress = State->PendingReleaseInProgress ? TFD_TRUE : TFD_FALSE;
    TFD_U32 synthDownInFlight = State->SyntheticDownInFlight;
    TFD_BOOL needButtonUp = (State->Phase == TFD_STATE_DRAGGING ||
                             State->Phase == TFD_STATE_LIFT_DELAY ||
                             State->Phase == TFD_STATE_RETOUCH_PENDING ||
                             State->PendingRelease)
                            ? TFD_TRUE : TFD_FALSE;
    TFD_U16 scanTime = State->PendingRelease
                       ? State->PendingReleaseScanTime
                       : (TFD_U16)(State->LastScanTime + 10U);
    TFD_BOOL pendingHasLift = TFD_FALSE;
    TFD_U32 pendingContactId = 0;
    TFD_U16 pendingX = 0;
    TFD_U16 pendingY = 0;

    if (State->SyntheticContactActive) {
        pendingHasLift = TFD_TRUE;
        pendingContactId = State->SyntheticContactId;
        pendingX = TfdClampCoord(State->SynthX, 0);
        pendingY = TfdClampCoord(State->SynthY, 0);
    } else if (State->PendingRelease && State->PendingReleaseHasLift) {
        pendingHasLift = TFD_TRUE;
        pendingContactId = State->PendingReleaseContactId;
        pendingX = State->PendingReleaseX;
        pendingY = State->PendingReleaseY;
    }

    TfdZeroMemory(State, (TFD_U32)sizeof(*State));
    State->Phase = TFD_STATE_IDLE;
    State->LastScanTime = scanTime;
    State->PendingReleaseInProgress = inProgress;
    State->SyntheticDownInFlight = synthDownInFlight;
    if (needButtonUp) {
        State->PendingRelease = TFD_TRUE;
        State->PendingReleaseScanTime = scanTime;
        State->PendingReleaseHasLift = pendingHasLift;
        State->PendingReleaseContactId = pendingContactId;
        State->PendingReleaseX = pendingX;
        State->PendingReleaseY = pendingY;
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
TfdFillButtonUpLiftAction(
    TFD_U32 ContactId,
    TFD_U16 X,
    TFD_U16 Y,
    TFD_TIMER_ACTION TimerAction,
    TFD_ACTION* Action
)
{
    TfdZeroMemory(Action, (TFD_U32)sizeof(*Action));
    Action->ReportAction = TFD_ACTION_OVERRIDE_REPORT;
    Action->TimerAction = TimerAction;
    Action->Report.IsButtonClicked = 0;
    Action->Report.ContactCount = 1;
    Action->Report.MechanicalForce = 0;
    Action->Report.Contact.ContactId = ContactId;
    Action->Report.Contact.TipSwitch = 0;
    Action->Report.Contact.Confidence = 1;
    Action->Report.Contact.X = X;
    Action->Report.Contact.Y = Y;
    Action->Report.Contact.Width = 0;
    Action->Report.Contact.Height = 0;
    Action->Report.Contact.Pressure = 0;
}

// Emits either a single-frame closing synthetic lift + button-up (if the
// synthetic contact is currently down) or an empty button-up (if the closing
// lift was already sent on entry to LIFT_DELAY).
TFD_INLINE void
TfdFillReleaseAction(
    TFD_STATE* State,
    const TFD_CONFIG* Config,
    TFD_TIMER_ACTION TimerAction,
    TFD_ACTION* Action
)
{
    if (State->SyntheticContactActive) {
        State->SyntheticContactActive = TFD_FALSE;
        TfdFillButtonUpLiftAction(
            State->SyntheticContactId,
            TfdClampCoord(State->SynthX, Config->MaxX),
            TfdClampCoord(State->SynthY, Config->MaxY),
            TimerAction,
            Action
        );
    } else {
        TfdFillButtonUpAction(Action, TimerAction);
    }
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
        TFD_BOOL hasLift = State->PendingReleaseHasLift ? TFD_TRUE : TFD_FALSE;
        TFD_U32 contactId = State->PendingReleaseContactId;
        TFD_U16 liftX = State->PendingReleaseX;
        TFD_U16 liftY = State->PendingReleaseY;

        State->PendingRelease = TFD_FALSE;
        State->PendingReleaseHasLift = TFD_FALSE;
        State->PendingReleaseContactId = 0;
        State->PendingReleaseX = 0;
        State->PendingReleaseY = 0;
        State->SyntheticContactActive = TFD_FALSE;
        State->Phase = TFD_STATE_IDLE;
        State->PrevFingerCount = 0;
        if (hasLift) {
            TfdFillButtonUpLiftAction(contactId, liftX, liftY, TFD_TIMER_STOP, Action);
        } else {
            TfdFillButtonUpAction(Action, TFD_TIMER_STOP);
        }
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
        if (wasHolding) {
            TfdFillReleaseAction(State, Config, TFD_TIMER_STOP, Action);
        } else {
            State->SyntheticContactActive = TFD_FALSE;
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
            TfdSavePrevFingers(State, valid, validCount);
            // Suppress contacts during deadzone so Windows PTP does not start a 3-finger swipe.
            TfdFillButtonUpAction(Action, TFD_TIMER_NONE);
        }
        break;

    case TFD_STATE_ARMED:
        if (Input->PhysicalButton || validCount != 3) {
            State->Phase = TFD_STATE_IDLE;
            State->PrevFingerCount = 0;
            // Passthrough raw report (handles 4-finger gestures, physical clicks, or lift).
            break;
        }
        {
            TFD_I32 dx = centroidX - State->AnchorX;
            TFD_I32 dy = centroidY - State->AnchorY;
            TFD_I32 distSq = dx * dx + dy * dy;
            if (distSq >= TFD_DEADZONE_SQ) {
                State->Phase = TFD_STATE_DRAGGING;
                State->SynthX = (TFD_I32)TfdClampCoord(centroidX, Config->MaxX);
                State->SynthY = (TFD_I32)TfdClampCoord(centroidY, Config->MaxY);
                State->SyntheticContactId = 0;
                State->SyntheticContactActive = TFD_TRUE;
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
            State->SyntheticContactActive = TFD_FALSE;
            State->PrevFingerCount = 0;
            Action->ReportAction = TFD_ACTION_PASSTHROUGH;
            Action->TimerAction = TFD_TIMER_STOP;
            break;
        }
        if (validCount >= 4) {
            // Different finger count added (4+ fingers): release cleanly with closing lift frame.
            State->Phase = TFD_STATE_IDLE;
            State->PrevFingerCount = 0;
            TfdFillReleaseAction(State, Config, TFD_TIMER_STOP, Action);
            break;
        }
        if (validCount == 0) {
            // All fingers lifted.
            State->PrevFingerCount = 0;
            if (releaseDelayMs == 0) {
                State->Phase = TFD_STATE_IDLE;
                TfdFillReleaseAction(State, Config, TFD_TIMER_STOP, Action);
            } else {
                State->Phase = TFD_STATE_LIFT_DELAY;
                State->SyntheticContactActive = TFD_FALSE;
                State->LiftStartMs = Input->NowMs;
                State->ActiveReleaseDelayMs = releaseDelayMs;
                // Emit synthetic finger-up with button still held so re-touching
                // elsewhere on the pad continues the drag without jumping.
                TfdFillDragContactAction(State, Config, 0, 0, 0, 0,
                                         TFD_TIMER_START, releaseDelayMs, Action);
            }
            break;
        }

        // Active dragging with 1..3 fingers (3 normally, or 1..2 briefly during staggered lift-off).
        // Only apply movement when all 3 fingers are down to avoid end-of-drag jitter as fingers lift.
        if (validCount == 3) {
            TFD_I32 deltaSumX = 0;
            TFD_I32 deltaSumY = 0;
            TFD_I32 matchCount = 0;
            TFD_U8 j;

            for (i = 0; i < validCount; i++) {
                for (j = 0; j < State->PrevFingerCount; j++) {
                    if (valid[i].ContactId == State->PrevFingers[j].ContactId) {
                        deltaSumX += (TFD_I32)valid[i].X - (TFD_I32)State->PrevFingers[j].X;
                        deltaSumY += (TFD_I32)valid[i].Y - (TFD_I32)State->PrevFingers[j].Y;
                        matchCount++;
                        break;
                    }
                }
            }

            if (matchCount > 0) {
                State->SynthX = (TFD_I32)TfdClampCoord(State->SynthX + (deltaSumX / matchCount), Config->MaxX);
                State->SynthY = (TFD_I32)TfdClampCoord(State->SynthY + (deltaSumY / matchCount), Config->MaxY);
            }
            TfdSavePrevFingers(State, valid, validCount);
        } else {
            TfdSavePrevFingers(State, valid, validCount);
        }

        State->SyntheticContactActive = TFD_TRUE;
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
            State->SyntheticContactId = (State->SyntheticContactId + 1U) & 0x0FU;
            State->SyntheticContactActive = TFD_TRUE;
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
        // staggered 3-finger landing from a single-finger tap or 1-2 finger gesture.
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
            State->SyntheticContactId = (State->SyntheticContactId + 1U) & 0x0FU;
            State->SyntheticContactActive = TFD_TRUE;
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
                if ((dx * dx + dy * dy) >= TFD_DEADZONE_SQ) {
                    // User moved 1 or 2 fingers: release immediately.
                    shouldRelease = TFD_TRUE;
                }
            }

            if (shouldRelease) {
                State->Phase = TFD_STATE_IDLE;
                State->PrevFingerCount = 0;
                TfdFillButtonUpAction(Action, TFD_TIMER_STOP);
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
    State->SyntheticContactActive = TFD_FALSE;
    State->PrevFingerCount = 0;
    State->LastScanTime = (TFD_U16)(State->LastScanTime + 10U);
    State->PendingRelease = TFD_TRUE;
    State->PendingReleaseScanTime = State->LastScanTime;
    State->PendingReleaseHasLift = TFD_FALSE;
    State->PendingReleaseContactId = 0;
    State->PendingReleaseX = 0;
    State->PendingReleaseY = 0;
    if (OutScanTime != 0) {
        *OutScanTime = State->PendingReleaseScanTime;
    }
    TfdFillButtonUpAction(Action, TFD_TIMER_NONE);
    return TFD_TRUE;
}
