// Unit tests for common/ThreeFingerDrag.h
// Build & run:
//   gcc -std=c17 -Wall -Wextra -Werror -Icommon tests/test_three_finger_drag.c -o /tmp/test_tfd && /tmp/test_tfd

#include <assert.h>
#include <stdio.h>
#include <string.h>

#include "../common/ThreeFingerDrag.h"

static TFD_CONFIG
MakeConfig(TFD_BOOL enabled, TFD_U32 releaseDelayMs)
{
    TFD_CONFIG cfg;
    cfg.Enabled = enabled;
    cfg.ReleaseDelayMs = releaseDelayMs;
    cfg.MaxX = 7612;
    cfg.MaxY = 5065;
    return cfg;
}

static TFD_CONTACT
MakeContact(TFD_U32 id, TFD_U16 x, TFD_U16 y, TFD_U8 tip, TFD_U8 conf)
{
    TFD_CONTACT c;
    memset(&c, 0, sizeof(c));
    c.ContactId = id;
    c.X = x;
    c.Y = y;
    c.Width = 240;
    c.Height = 220;
    c.Pressure = 40;
    c.TipSwitch = tip;
    c.Confidence = conf;
    return c;
}

static TFD_INPUT_FRAME
MakeFrame(TFD_U64 nowMs, TFD_U16 scanTime, TFD_U8 physBtn, TFD_U8 count)
{
    TFD_INPUT_FRAME f;
    memset(&f, 0, sizeof(f));
    f.NowMs = nowMs;
    f.ScanTime = scanTime;
    f.PhysicalButton = physBtn;
    f.ContactCount = count;
    return f;
}

static void
TestDisabledPassthrough(void)
{
    TFD_STATE state;
    TFD_CONFIG cfg = MakeConfig(TFD_FALSE, 300);
    TFD_INPUT_FRAME f = MakeFrame(100, 1000, 0, 3);
    TFD_ACTION act;

    TfdInit(&state);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);

    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(act.ReportAction == TFD_ACTION_PASSTHROUGH);
    assert(act.TimerAction == TFD_TIMER_NONE);

    // Move far with 3 fingers while disabled -> still pure passthrough.
    f.NowMs = 110;
    f.Contacts[0].X += 300;
    f.Contacts[1].X += 300;
    f.Contacts[2].X += 300;
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(act.ReportAction == TFD_ACTION_PASSTHROUGH);
}

static void
TestDeadzoneAndBasicDrag(void)
{
    TFD_STATE state;
    TFD_CONFIG cfg = MakeConfig(TFD_TRUE, 300);
    TFD_INPUT_FRAME f;
    TFD_ACTION act;

    TfdInit(&state);

    // Frame 1: 3 fingers touch down -> ARMED, contacts suppressed (0 contacts, button up)
    f = MakeFrame(100, 1000, 0, 3);
    f.Contacts[0] = MakeContact(1, 1000, 2000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 2000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 2000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_ARMED);
    assert(act.ReportAction == TFD_ACTION_OVERRIDE_REPORT);
    assert(act.Report.ContactCount == 0);
    assert(act.Report.IsButtonClicked == 0);

    // Frame 2: small jitter within deadzone (< 60 units) -> stays ARMED
    f.NowMs = 110;
    f.Contacts[0].X += 20;
    f.Contacts[1].X += 20;
    f.Contacts[2].X += 20;
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_ARMED);
    assert(act.Report.IsButtonClicked == 0);

    // Frame 3: move past deadzone (+80 X, +40 Y) -> enters DRAGGING with 1 synthetic contact + button down
    f.NowMs = 120;
    f.Contacts[0].X = 1080; f.Contacts[0].Y = 2040;
    f.Contacts[1].X = 1280; f.Contacts[1].Y = 2040;
    f.Contacts[2].X = 1480; f.Contacts[2].Y = 2040;
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_DRAGGING);
    assert(act.ReportAction == TFD_ACTION_OVERRIDE_REPORT);
    assert(act.Report.IsButtonClicked == 1);
    assert(act.Report.ContactCount == 1);
    assert(act.Report.Contact.TipSwitch == 1);
    assert(act.Report.Contact.Confidence == 1);
    assert(act.Report.Contact.X == 1280);
    assert(act.Report.Contact.Y == 2040);
    assert(act.Report.Contact.Width > 0 && act.Report.Contact.Height > 0);

    // Frame 4: continue moving (+100 X, -50 Y) -> average delta applied smoothly
    f.NowMs = 130;
    f.Contacts[0].X += 100; f.Contacts[0].Y -= 50;
    f.Contacts[1].X += 100; f.Contacts[1].Y -= 50;
    f.Contacts[2].X += 100; f.Contacts[2].Y -= 50;
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_DRAGGING);
    assert(act.Report.IsButtonClicked == 1);
    assert(act.Report.ContactCount == 1);
    assert(act.Report.Contact.X == 1380);
    assert(act.Report.Contact.Y == 1990);
}

static void
TestPalmAndHoverExcluded(void)
{
    TFD_STATE state;
    TFD_CONFIG cfg = MakeConfig(TFD_TRUE, 300);
    TFD_INPUT_FRAME f;
    TFD_ACTION act;

    TfdInit(&state);

    // 2 valid fingers + 1 palm (Confidence=0) -> must NOT enter ARMED/DRAGGING
    f = MakeFrame(100, 1000, 0, 3);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 5000, 4000, 1, 0); // palm
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(act.ReportAction == TFD_ACTION_PASSTHROUGH);

    // 2 valid fingers + 1 hovering finger (TipSwitch=0) -> must NOT enter ARMED/DRAGGING
    f.Contacts[2] = MakeContact(3, 1400, 1000, 0, 1); // hovering
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(act.ReportAction == TFD_ACTION_PASSTHROUGH);

    // 3 valid fingers + 1 palm -> SHOULD enter ARMED and then DRAGGING using only the 3 valid fingers
    f = MakeFrame(200, 1100, 0, 4);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
    f.Contacts[3] = MakeContact(4, 6000, 4000, 1, 0); // palm
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_ARMED);

    f.NowMs = 220;
    f.Contacts[0].X += 100;
    f.Contacts[1].X += 100;
    f.Contacts[2].X += 100;
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_DRAGGING);
    assert(act.Report.IsButtonClicked == 1);
    assert(act.Report.ContactCount == 1);
    assert(act.Report.Contact.X == 1300); // centroid of 3 valid fingers, unaffected by palm at 6000
}

static void
TestLiftDelayAndTimerRelease(void)
{
    TFD_STATE state;
    TFD_CONFIG cfg = MakeConfig(TFD_TRUE, 300);
    TFD_INPUT_FRAME f;
    TFD_ACTION act;
    TFD_U16 scanTime = 0;

    TfdInit(&state);

    // Start drag
    f = MakeFrame(100, 1000, 0, 3);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);

    f.NowMs = 110;
    f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_DRAGGING);

    // Staggered lift-off (3 -> 2 -> 1 -> 0): holds button down without jumping
    f = MakeFrame(120, 1200, 0, 2);
    f.Contacts[0] = MakeContact(1, 1105, 1005, 1, 1);
    f.Contacts[1] = MakeContact(2, 1305, 1005, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_DRAGGING);
    assert(act.Report.IsButtonClicked == 1);
    assert(act.Report.Contact.X == 1300); // frozen during lift-off

    // All fingers lifted -> LIFT_DELAY, finger-up with button still held, timer armed for 300ms
    f = MakeFrame(130, 1300, 0, 0);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_LIFT_DELAY);
    assert(act.ReportAction == TFD_ACTION_OVERRIDE_REPORT);
    assert(act.Report.IsButtonClicked == 1);
    assert(act.Report.ContactCount == 1);
    assert(act.Report.Contact.TipSwitch == 0);
    assert(act.TimerAction == TFD_TIMER_START);
    assert(act.TimerDelayMs == 300);

    // Stale/early timer callback at +100ms -> re-arms for remaining 200ms, does NOT release
    assert(TfdOnTimeout(&state, 230, &act, &scanTime) == TFD_FALSE);
    assert(state.Phase == TFD_STATE_LIFT_DELAY);
    assert(act.TimerAction == TFD_TIMER_START);
    assert(act.TimerDelayMs == 200);

    // Timer fires at +300ms -> transitions to IDLE and marks pending release until delivered
    assert(TfdOnTimeout(&state, 430, &act, &scanTime) == TFD_TRUE);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(TfdHasPendingRelease(&state) == TFD_TRUE);
    assert(act.ReportAction == TFD_ACTION_OVERRIDE_REPORT);
    assert(act.Report.IsButtonClicked == 0);
    assert(act.Report.ContactCount == 0);
    assert(scanTime == 1310);

    // Driver consumes pending release once a HID read request is retrieved
    {
        TFD_PENDING_RELEASE_INFO relInfo;
        memset(&relInfo, 0, sizeof(relInfo));
        assert(TfdConsumePendingRelease(&state, &relInfo) == TFD_TRUE);
        assert(relInfo.ScanTime == 1310);
        assert(relInfo.HasLiftContact == TFD_FALSE);
        assert(TfdHasPendingRelease(&state) == TFD_FALSE);
    }
}

static void
TestLongDragContinuationStaggered(void)
{
    TFD_STATE state;
    TFD_CONFIG cfg = MakeConfig(TFD_TRUE, 300);
    TFD_INPUT_FRAME f;
    TFD_ACTION act;
    TFD_U32 firstContactId;

    TfdInit(&state);

    // Start drag near right edge
    f = MakeFrame(100, 1000, 0, 3);
    f.Contacts[0] = MakeContact(1, 6000, 2000, 1, 1);
    f.Contacts[1] = MakeContact(2, 6200, 2000, 1, 1);
    f.Contacts[2] = MakeContact(3, 6400, 2000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);

    f.NowMs = 110;
    f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_DRAGGING);
    firstContactId = act.Report.Contact.ContactId;

    // Lift all 3 fingers at t=150
    f = MakeFrame(150, 1500, 0, 0);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_LIFT_DELAY);
    assert(act.Report.IsButtonClicked == 1);

    // Reposition to left side of trackpad with staggered landing (0 -> 1 -> 2 -> 3 within 30ms)
    f = MakeFrame(250, 2500, 0, 1);
    f.Contacts[0] = MakeContact(5, 1000, 2000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_RETOUCH_PENDING);
    assert(act.Report.IsButtonClicked == 1);

    f = MakeFrame(260, 2600, 0, 2);
    f.Contacts[0] = MakeContact(5, 1000, 2000, 1, 1);
    f.Contacts[1] = MakeContact(6, 1200, 2000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_RETOUCH_PENDING);
    assert(act.Report.IsButtonClicked == 1);

    f = MakeFrame(270, 2700, 0, 3);
    f.Contacts[0] = MakeContact(5, 1000, 2000, 1, 1);
    f.Contacts[1] = MakeContact(6, 1200, 2000, 1, 1);
    f.Contacts[2] = MakeContact(7, 1400, 2000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_DRAGGING);
    assert(act.Report.IsButtonClicked == 1);
    assert(act.Report.ContactCount == 1);
    assert(act.Report.Contact.TipSwitch == 1);
    assert(act.Report.Contact.ContactId != firstContactId); // fresh ContactID avoids cursor jump
    assert(act.Report.Contact.X == 1200);
    assert(act.TimerAction == TFD_TIMER_STOP);

    // Move rightward from new position
    f.NowMs = 280;
    f.Contacts[0].X += 150; f.Contacts[1].X += 150; f.Contacts[2].X += 150;
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_DRAGGING);
    assert(act.Report.Contact.X == 1350);
}

static void
TestImmediateReleaseTriggers(void)
{
    TFD_STATE state;
    TFD_CONFIG cfg = MakeConfig(TFD_TRUE, 300);
    TFD_INPUT_FRAME f;
    TFD_ACTION act;

    // 1. Single tap during LIFT_DELAY releases immediately
    TfdInit(&state);
    f = MakeFrame(100, 1000, 0, 3);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    f.NowMs = 110;
    f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
    TfdProcessFrame(&state, &cfg, &f, &act);
    f = MakeFrame(120, 1200, 0, 0);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_LIFT_DELAY);

    // Touch 1 finger down then lift (single tap)
    f = MakeFrame(150, 1500, 0, 1);
    f.Contacts[0] = MakeContact(4, 2000, 2000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_RETOUCH_PENDING);
    f = MakeFrame(170, 1700, 0, 0);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(act.Report.IsButtonClicked == 0);
    assert(act.TimerAction == TFD_TIMER_STOP);

    // 2. Physical button press during LIFT_DELAY releases immediately
    f = MakeFrame(300, 3000, 0, 3);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    f.NowMs = 310;
    f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
    TfdProcessFrame(&state, &cfg, &f, &act);
    f = MakeFrame(320, 3200, 0, 0);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_LIFT_DELAY);

    f = MakeFrame(350, 3500, 1, 1);
    f.Contacts[0] = MakeContact(4, 2000, 2000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(act.ReportAction == TFD_ACTION_PASSTHROUGH);
    assert(act.TimerAction == TFD_TIMER_STOP);

    // 3. Placing 4 fingers during LIFT_DELAY releases immediately
    f = MakeFrame(500, 5000, 0, 3);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    f.NowMs = 510;
    f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
    TfdProcessFrame(&state, &cfg, &f, &act);
    f = MakeFrame(520, 5200, 0, 0);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_LIFT_DELAY);

    f = MakeFrame(550, 5500, 0, 4);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
    f.Contacts[3] = MakeContact(4, 1600, 1000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(act.Report.IsButtonClicked == 0);
    assert(act.TimerAction == TFD_TIMER_STOP);
}

static void
TestZeroDelayAndReset(void)
{
    TFD_STATE state;
    TFD_CONFIG cfg = MakeConfig(TFD_TRUE, 0);
    TFD_INPUT_FRAME f;
    TFD_ACTION act;
    TFD_U16 scanTime = 0;

    TfdInit(&state);

    // Zero release delay -> lifting fingers releases immediately with no timer
    f = MakeFrame(100, 1000, 0, 3);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    f.NowMs = 110;
    f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_DRAGGING);

    f = MakeFrame(120, 1200, 0, 0);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(act.Report.IsButtonClicked == 0);
    assert(act.Report.ContactCount == 1);
    assert(act.Report.Contact.ContactId == 0);
    assert(act.Report.Contact.TipSwitch == 0);
    assert(act.Report.Contact.Confidence == 1);
    assert(act.Report.Contact.Width == 0);
    assert(act.Report.Contact.Height == 0);
    assert(act.Report.Contact.Pressure == 0);
    assert(act.Report.MechanicalForce == 0);
    assert(act.TimerAction == TFD_TIMER_STOP);

    // Reset while IDLE -> needButtonUp == FALSE
    assert(TfdReset(&state, &scanTime) == TFD_FALSE);

    // Start drag again, then simulate disconnect/D0Exit reset -> needButtonUp == TRUE
    f = MakeFrame(200, 2000, 0, 3);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    f.NowMs = 210;
    f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_DRAGGING);

    assert(TfdReset(&state, &scanTime) == TFD_TRUE);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(scanTime == 2010);
}

static void
TestDisableMidDrag(void)
{
    TFD_STATE state;
    TFD_CONFIG cfgOn = MakeConfig(TFD_TRUE, 300);
    TFD_CONFIG cfgOff = MakeConfig(TFD_FALSE, 300);
    TFD_INPUT_FRAME f;
    TFD_ACTION act;

    TfdInit(&state);
    f = MakeFrame(100, 1000, 0, 3);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
    TfdProcessFrame(&state, &cfgOn, &f, &act);
    f.NowMs = 110;
    f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
    TfdProcessFrame(&state, &cfgOn, &f, &act);
    assert(state.Phase == TFD_STATE_DRAGGING);

    // Disable toggle mid-drag -> emits closing lift + button-up and stops timer
    f.NowMs = 120;
    TfdProcessFrame(&state, &cfgOff, &f, &act);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(act.ReportAction == TFD_ACTION_OVERRIDE_REPORT);
    assert(act.Report.IsButtonClicked == 0);
    assert(act.Report.ContactCount == 1);
    assert(act.Report.Contact.ContactId == 0);
    assert(act.Report.Contact.TipSwitch == 0);
    assert(act.Report.Contact.Confidence == 1);
    assert(act.Report.Contact.Width == 0);
    assert(act.Report.Contact.Height == 0);
    assert(act.Report.Contact.Pressure == 0);
    assert(act.Report.MechanicalForce == 0);
    assert(act.TimerAction == TFD_TIMER_STOP);

    // Subsequent frame -> normal passthrough
    f.NowMs = 130;
    TfdProcessFrame(&state, &cfgOff, &f, &act);
    assert(act.ReportAction == TFD_ACTION_PASSTHROUGH);
}

// Simulated driver queue + report log mirroring both AmtPtpHidFilter (HidReadQueue)
// and AmtPtpDeviceUsbUm (InputQueue).
typedef struct _SIM_REPORT {
    TFD_U16 ScanTime;
    TFD_U8  IsButtonClicked;
    TFD_U8  ContactCount;
    TFD_U32 FirstContactId;
    TFD_U16 FirstX;
    TFD_U16 FirstY;
    TFD_U8  FirstTip;
} SIM_REPORT;

typedef enum _SIM_TRANSPORT {
    SIM_TRANSPORT_BLUETOOTH = 0,
    SIM_TRANSPORT_USB = 1
} SIM_TRANSPORT;

typedef struct _SIM_DRIVER {
    SIM_TRANSPORT            Transport;
    TFD_STATE                State;
    int                      QueuedReads;
    int                      FailNextComplete;
    int                      PauseNextComplete;
    int                      Paused;
    TFD_PENDING_RELEASE_INFO PausedReleaseInfo;
    int                      PauseNextSyntheticDown;
    int                      PausedSyntheticDown;
    SIM_REPORT               PausedSyntheticDownReport;
    int                      ReplenishCalls;
    int                      RequeuedReads;
    int                      DeliveredCount;
    SIM_REPORT               Delivered[32];
} SIM_DRIVER;

static void
SimInitTransport(SIM_DRIVER* drv, SIM_TRANSPORT transport)
{
    memset(drv, 0, sizeof(*drv));
    drv->Transport = transport;
    TfdInit(&drv->State);
}

static void
SimInit(SIM_DRIVER* drv)
{
    SimInitTransport(drv, SIM_TRANSPORT_BLUETOOTH);
}

static TFD_BOOL
SimCompleteButtonUp(SIM_DRIVER* drv, const TFD_PENDING_RELEASE_INFO* relInfo)
{
    SIM_REPORT* r;
    if (drv->FailNextComplete) {
        drv->FailNextComplete = 0;
        return TFD_FALSE;
    }
    assert(drv->DeliveredCount < 32);
    r = &drv->Delivered[drv->DeliveredCount++];
    memset(r, 0, sizeof(*r));
    r->ScanTime = relInfo->ScanTime;
    r->IsButtonClicked = 0;
    if (relInfo->HasLiftContact) {
        r->ContactCount = 1;
        r->FirstContactId = relInfo->ContactId;
        r->FirstX = relInfo->X;
        r->FirstY = relInfo->Y;
        r->FirstTip = 0;
    } else {
        r->ContactCount = 0;
    }
    return TFD_TRUE;
}

// Mirrors PtpFilterTryDeliverPendingRelease (Bluetooth) and
// AmtPtpTryDeliverPendingRelease (USB). Returns TFD_TRUE when no release is
// pending or in-progress (safe to emit new hardware input).
static TFD_BOOL
SimTryDeliverPendingRelease(SIM_DRIVER* drv)
{
    for (;;) {
        TFD_PENDING_RELEASE_INFO relInfo;
        TFD_BOOL delivered;

        memset(&relInfo, 0, sizeof(relInfo));

        if (TfdIsReleaseInProgress(&drv->State) ||
            TfdHasInFlightSyntheticDown(&drv->State)) {
            return TFD_FALSE;
        }
        if (!TfdHasPendingRelease(&drv->State)) {
            return TFD_TRUE;
        }
        if (drv->QueuedReads <= 0) {
            return TFD_FALSE;
        }

        drv->QueuedReads--;
        assert(TfdBeginPendingReleaseDelivery(&drv->State, &relInfo) == TFD_TRUE);

        if (drv->PauseNextComplete) {
            drv->PauseNextComplete = 0;
            drv->Paused = 1;
            drv->PausedReleaseInfo = relInfo;
            return TFD_FALSE;
        }

        delivered = SimCompleteButtonUp(drv, &relInfo);
        TfdFinishPendingReleaseDelivery(&drv->State, delivered, &relInfo);
    }
}

static void
SimResumePausedRelease(SIM_DRIVER* drv, TFD_BOOL succeed)
{
    TFD_PENDING_RELEASE_INFO relInfo;
    TFD_BOOL delivered;

    assert(drv->Paused == 1);
    assert(TfdIsReleaseInProgress(&drv->State) == TFD_TRUE);
    drv->Paused = 0;
    relInfo = drv->PausedReleaseInfo;

    if (!succeed) {
        drv->FailNextComplete = 1;
    }
    delivered = SimCompleteButtonUp(drv, &relInfo);
    TfdFinishPendingReleaseDelivery(&drv->State, delivered, &relInfo);

    // Mirror the loop continuation in TryDeliverPendingRelease: if delivery
    // failed and another read is already queued, retry immediately.
    SimTryDeliverPendingRelease(drv);
}

static void
SimResumePausedSyntheticDown(SIM_DRIVER* drv, TFD_BOOL succeed)
{
    assert(drv->PausedSyntheticDown == 1);
    assert(TfdHasInFlightSyntheticDown(&drv->State) == TFD_TRUE);
    drv->PausedSyntheticDown = 0;

    if (succeed) {
        assert(drv->DeliveredCount < 32);
        drv->Delivered[drv->DeliveredCount++] = drv->PausedSyntheticDownReport;
    }

    TfdFinishSyntheticDown(&drv->State);
    if (TfdHasPendingRelease(&drv->State)) {
        SimTryDeliverPendingRelease(drv);
    }
}

static void
SimEnqueueHidRead(SIM_DRIVER* drv)
{
    drv->QueuedReads++;
    SimTryDeliverPendingRelease(drv);
    if (drv->Transport == SIM_TRANSPORT_BLUETOOTH) {
        drv->ReplenishCalls++;
    }
}

static void
SimTimerFire(SIM_DRIVER* drv, TFD_U64 nowMs)
{
    TFD_ACTION act;
    TFD_U16 scanTime = 0;

    TfdOnTimeout(&drv->State, nowMs, &act, &scanTime);
    SimTryDeliverPendingRelease(drv);
}

static void
SimReset(SIM_DRIVER* drv)
{
    TFD_U16 scanTime = 0;

    TfdReset(&drv->State, &scanTime);
    SimTryDeliverPendingRelease(drv);
}

// Simulates a hardware touch report arriving. If skipPreCheck is TFD_TRUE,
// simulates the narrow race where the pre-check passed before a concurrent
// timer/reset began delivery, so the frame already retrieved a WDFREQUEST and
// hits the lock check right before TfdProcessFrame.
static TFD_BOOL
SimHardwareFrameEx(
    SIM_DRIVER* drv,
    const TFD_CONFIG* cfg,
    const TFD_INPUT_FRAME* frame,
    TFD_BOOL skipPreCheck
)
{
    TFD_ACTION act;
    SIM_REPORT* r;

    if (!skipPreCheck) {
        if (!SimTryDeliverPendingRelease(drv)) {
            if (drv->Transport == SIM_TRANSPORT_BLUETOOTH) {
                drv->ReplenishCalls++;
            }
            return TFD_FALSE;
        }
    }

    if (drv->QueuedReads <= 0) {
        return TFD_FALSE;
    }
    drv->QueuedReads--;

    if (TfdIsReleaseInProgress(&drv->State) ||
        TfdHasInFlightSyntheticDown(&drv->State)) {
        // Mirror WdfRequestRequeue(ptpRequest / Request)
        drv->QueuedReads++;
        drv->RequeuedReads++;
        if (drv->Transport == SIM_TRANSPORT_BLUETOOTH) {
            drv->ReplenishCalls++;
        }
        return TFD_FALSE;
    }

    if (TfdHasPendingRelease(&drv->State)) {
        TFD_PENDING_RELEASE_INFO relInfo;
        TFD_BOOL delivered;
        memset(&relInfo, 0, sizeof(relInfo));
        assert(TfdBeginPendingReleaseDelivery(&drv->State, &relInfo) == TFD_TRUE);
        delivered = SimCompleteButtonUp(drv, &relInfo);
        TfdFinishPendingReleaseDelivery(&drv->State, delivered, &relInfo);
        if (!delivered) {
            SimTryDeliverPendingRelease(drv);
        }
        return delivered;
    }

    {
        TFD_BOOL syntheticDownInFlight = TFD_FALSE;
        SIM_REPORT report;

        TfdProcessFrame(&drv->State, cfg, frame, &act);
        if (TfdActionIsSyntheticDown(&act)) {
            TfdBeginSyntheticDown(&drv->State);
            syntheticDownInFlight = TFD_TRUE;
        }

        memset(&report, 0, sizeof(report));
        report.ScanTime = frame->ScanTime;

        if (act.ReportAction == TFD_ACTION_OVERRIDE_REPORT) {
            report.IsButtonClicked = act.Report.IsButtonClicked;
            report.ContactCount = act.Report.ContactCount;
            if (act.Report.ContactCount > 0) {
                report.FirstX = act.Report.Contact.X;
                report.FirstY = act.Report.Contact.Y;
                report.FirstTip = act.Report.Contact.TipSwitch;
            }
        } else {
            report.IsButtonClicked = frame->PhysicalButton;
            report.ContactCount = frame->ContactCount;
            if (frame->ContactCount > 0) {
                report.FirstX = frame->Contacts[0].X;
                report.FirstY = frame->Contacts[0].Y;
                report.FirstTip = frame->Contacts[0].TipSwitch;
            }
        }

        if (syntheticDownInFlight && drv->PauseNextSyntheticDown) {
            drv->PauseNextSyntheticDown = 0;
            drv->PausedSyntheticDown = 1;
            drv->PausedSyntheticDownReport = report;
            return TFD_FALSE;
        }

        if (drv->FailNextComplete) {
            drv->FailNextComplete = 0;
            if (syntheticDownInFlight) {
                TfdFinishSyntheticDown(&drv->State);
                if (TfdHasPendingRelease(&drv->State)) {
                    SimTryDeliverPendingRelease(drv);
                }
            }
            return TFD_FALSE;
        }

        assert(drv->DeliveredCount < 32);
        r = &drv->Delivered[drv->DeliveredCount++];
        *r = report;

        if (syntheticDownInFlight) {
            TfdFinishSyntheticDown(&drv->State);
            if (TfdHasPendingRelease(&drv->State)) {
                SimTryDeliverPendingRelease(drv);
            }
        }
        return TFD_TRUE;
    }
}

static TFD_BOOL
SimHardwareFrame(SIM_DRIVER* drv, const TFD_CONFIG* cfg, const TFD_INPUT_FRAME* frame)
{
    return SimHardwareFrameEx(drv, cfg, frame, TFD_FALSE);
}

static void
SimStartActiveDrag(SIM_DRIVER* drv, const TFD_CONFIG* cfg)
{
    TFD_INPUT_FRAME f;

    SimEnqueueHidRead(drv);
    f = MakeFrame(100, 1000, 0, 3);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
    assert(SimHardwareFrame(drv, cfg, &f) == TFD_TRUE);
    assert(drv->State.Phase == TFD_STATE_ARMED);

    SimEnqueueHidRead(drv);
    f.NowMs = 110;
    f.ScanTime = 1100;
    f.Contacts[0].X += 100;
    f.Contacts[1].X += 100;
    f.Contacts[2].X += 100;
    assert(SimHardwareFrame(drv, cfg, &f) == TFD_TRUE);
    assert(drv->State.Phase == TFD_STATE_DRAGGING);
    assert(drv->Delivered[drv->DeliveredCount - 1].IsButtonClicked == 1);
}

static void
TestTimeoutWithNoQueuedRead(void)
{
    SIM_DRIVER drv;
    TFD_CONFIG cfg = MakeConfig(TFD_TRUE, 300);
    TFD_INPUT_FRAME f;
    int beforeCount;

    SimInit(&drv);
    SimStartActiveDrag(&drv, &cfg);

    // Lift all 3 fingers -> LIFT_DELAY with button held down
    SimEnqueueHidRead(&drv);
    f = MakeFrame(130, 1300, 0, 0);
    assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_TRUE);
    assert(drv.State.Phase == TFD_STATE_LIFT_DELAY);
    assert(drv.Delivered[drv.DeliveredCount - 1].IsButtonClicked == 1);
    assert(drv.QueuedReads == 0);

    // Timer expires while HidReadQueue / InputQueue is empty!
    beforeCount = drv.DeliveredCount;
    SimTimerFire(&drv, 430);
    assert(drv.State.Phase == TFD_STATE_IDLE);
    assert(TfdHasPendingRelease(&drv.State) == TFD_TRUE);
    assert(drv.DeliveredCount == beforeCount);

    // Simulate a failed completion on the first read -> pending release must be requeued
    drv.FailNextComplete = 1;
    SimEnqueueHidRead(&drv);
    assert(drv.QueuedReads == 0);
    assert(drv.DeliveredCount == beforeCount);
    assert(TfdHasPendingRelease(&drv.State) == TFD_TRUE);

    // Next HID read arrives (with NO new hardware touch report) -> delivers button-up immediately!
    SimEnqueueHidRead(&drv);
    assert(drv.QueuedReads == 0);
    assert(TfdHasPendingRelease(&drv.State) == TFD_FALSE);
    assert(drv.DeliveredCount == beforeCount + 1);
    assert(drv.Delivered[beforeCount].IsButtonClicked == 0);
    assert(drv.Delivered[beforeCount].ContactCount == 0);
    assert(drv.Delivered[beforeCount].ScanTime == 1310);
}

static void
TestPendingReleaseOrderedAgainstNewContacts(void)
{
    // Subtest A: 2 queued reads when a new 1-finger contact arrives ->
    // pending button-up is delivered first, then the new contact second.
    {
        SIM_DRIVER drv;
        TFD_CONFIG cfg = MakeConfig(TFD_TRUE, 300);
        TFD_INPUT_FRAME f;
        int beforeCount;

        SimInit(&drv);
        SimStartActiveDrag(&drv, &cfg);

        SimEnqueueHidRead(&drv);
        f = MakeFrame(130, 1300, 0, 0);
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_TRUE);
        assert(drv.State.Phase == TFD_STATE_LIFT_DELAY);

        // Expire timer with empty queue
        SimTimerFire(&drv, 430);
        assert(TfdHasPendingRelease(&drv.State) == TFD_TRUE);

        // Place 2 reads directly in queue and deliver a new 1-finger contact
        beforeCount = drv.DeliveredCount;
        drv.QueuedReads = 2;
        f = MakeFrame(440, 4400, 0, 1);
        f.Contacts[0] = MakeContact(9, 2500, 1800, 1, 1);
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_TRUE);

        assert(TfdHasPendingRelease(&drv.State) == TFD_FALSE);
        assert(drv.DeliveredCount == beforeCount + 2);
        // Report 0: clean button-up release
        assert(drv.Delivered[beforeCount].IsButtonClicked == 0);
        assert(drv.Delivered[beforeCount].ContactCount == 0);
        assert(drv.Delivered[beforeCount].ScanTime == 1310);
        // Report 1: new 1-finger contact ordered strictly after the release
        assert(drv.Delivered[beforeCount + 1].IsButtonClicked == 0);
        assert(drv.Delivered[beforeCount + 1].ContactCount == 1);
        assert(drv.Delivered[beforeCount + 1].FirstTip == 1);
        assert(drv.Delivered[beforeCount + 1].FirstX == 2500);
        assert(drv.Delivered[beforeCount + 1].FirstY == 1800);
    }

    // Subtest B: Racing new 3-finger contact or physical click entering TfdProcessFrame
    // while PendingRelease is still set -> release is emitted first, never overtaken.
    {
        TFD_STATE state;
        TFD_CONFIG cfg = MakeConfig(TFD_TRUE, 300);
        TFD_INPUT_FRAME f;
        TFD_ACTION act;
        TFD_U16 scanTime = 0;

        TfdInit(&state);
        f = MakeFrame(100, 1000, 0, 3);
        f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
        f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
        f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
        TfdProcessFrame(&state, &cfg, &f, &act);
        f.NowMs = 110;
        f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
        TfdProcessFrame(&state, &cfg, &f, &act);
        f = MakeFrame(120, 1200, 0, 0);
        TfdProcessFrame(&state, &cfg, &f, &act);
        assert(TfdOnTimeout(&state, 420, &act, &scanTime) == TFD_TRUE);
        assert(TfdHasPendingRelease(&state) == TFD_TRUE);

        // New 3-finger touch arrives directly in TfdProcessFrame before pending release consumed
        f = MakeFrame(430, 4300, 0, 3);
        f.Contacts[0] = MakeContact(4, 2000, 2000, 1, 1);
        f.Contacts[1] = MakeContact(5, 2200, 2000, 1, 1);
        f.Contacts[2] = MakeContact(6, 2400, 2000, 1, 1);
        TfdProcessFrame(&state, &cfg, &f, &act);
        assert(TfdHasPendingRelease(&state) == TFD_FALSE);
        assert(state.Phase == TFD_STATE_IDLE);
        assert(act.ReportAction == TFD_ACTION_OVERRIDE_REPORT);
        assert(act.Report.IsButtonClicked == 0);
        assert(act.Report.ContactCount == 0);

        // Next 3-finger frame arms cleanly
        f.NowMs = 440;
        TfdProcessFrame(&state, &cfg, &f, &act);
        assert(state.Phase == TFD_STATE_ARMED);

        // Also test physical button press while PendingRelease is set
        {
            TFD_PENDING_RELEASE_INFO requeueInfo;
            memset(&requeueInfo, 0, sizeof(requeueInfo));
            requeueInfo.ScanTime = 4410;
            state.Phase = TFD_STATE_IDLE;
            TfdRequeuePendingRelease(&state, &requeueInfo);
        }
        assert(TfdHasPendingRelease(&state) == TFD_TRUE);
        f = MakeFrame(450, 4500, 1, 1);
        f.Contacts[0] = MakeContact(7, 3000, 3000, 1, 1);
        TfdProcessFrame(&state, &cfg, &f, &act);
        assert(TfdHasPendingRelease(&state) == TFD_FALSE);
        assert(act.ReportAction == TFD_ACTION_OVERRIDE_REPORT);
        assert(act.Report.IsButtonClicked == 0);
        assert(act.Report.ContactCount == 0);
    }
}

static void
TestReconnectDuringActiveDrag(void)
{
    SIM_DRIVER drv;
    TFD_CONFIG cfg = MakeConfig(TFD_TRUE, 300);
    TFD_INPUT_FRAME f;
    int beforeCount;

    SimInit(&drv);
    SimStartActiveDrag(&drv, &cfg);
    assert(drv.QueuedReads == 0);

    // Disconnect / D0Exit during active drag with NO queued HID read
    beforeCount = drv.DeliveredCount;
    SimReset(&drv);
    assert(drv.State.Phase == TFD_STATE_IDLE);
    assert(TfdHasPendingRelease(&drv.State) == TFD_TRUE);
    assert(drv.DeliveredCount == beforeCount);

    // A second reset before reconnect must NOT drop the undelivered release
    SimReset(&drv);
    assert(TfdHasPendingRelease(&drv.State) == TFD_TRUE);
    assert(drv.DeliveredCount == beforeCount);

    // Reconnect: HIDCLASS queues the first read -> closing lift + button-up delivered immediately!
    SimEnqueueHidRead(&drv);
    assert(TfdHasPendingRelease(&drv.State) == TFD_FALSE);
    assert(drv.DeliveredCount == beforeCount + 1);
    assert(drv.Delivered[beforeCount].IsButtonClicked == 0);
    assert(drv.Delivered[beforeCount].ContactCount == 1);
    assert(drv.Delivered[beforeCount].FirstTip == 0);

    // Subsequent single-finger contact after reconnect passes through normally
    SimEnqueueHidRead(&drv);
    f = MakeFrame(500, 5000, 0, 1);
    f.Contacts[0] = MakeContact(2, 3000, 2000, 1, 1);
    assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_TRUE);
    assert(drv.Delivered[beforeCount + 1].IsButtonClicked == 0);
    assert(drv.Delivered[beforeCount + 1].ContactCount == 1);
    assert(drv.Delivered[beforeCount + 1].FirstX == 3000);
}

static void
TestDisableDuringActiveDragNoQueuedRead(void)
{
    // Subtest A: Disable via Control Panel reload (reset) with empty queue ->
    // next HID read immediately delivers button-up even without a touch report.
    {
        SIM_DRIVER drv;
        TFD_CONFIG cfgOn = MakeConfig(TFD_TRUE, 300);
        int beforeCount;

        SimInit(&drv);
        SimStartActiveDrag(&drv, &cfgOn);
        assert(drv.QueuedReads == 0);

        beforeCount = drv.DeliveredCount;
        SimReset(&drv);
        assert(drv.State.Phase == TFD_STATE_IDLE);
        assert(TfdHasPendingRelease(&drv.State) == TFD_TRUE);
        assert(drv.DeliveredCount == beforeCount);

        // Next HID read arrives -> delivers closing lift + button-up immediately
        SimEnqueueHidRead(&drv);
        assert(TfdHasPendingRelease(&drv.State) == TFD_FALSE);
        assert(drv.DeliveredCount == beforeCount + 1);
        assert(drv.Delivered[beforeCount].IsButtonClicked == 0);
        assert(drv.Delivered[beforeCount].ContactCount == 1);
        assert(drv.Delivered[beforeCount].FirstTip == 0);
    }

    // Subtest B: Disable via reload with empty queue, then hardware frame arrives
    // directly into TfdProcessFrame with Enabled == FALSE -> pending button-up is
    // still emitted before passthrough resumes on the next frame.
    {
        TFD_STATE state;
        TFD_CONFIG cfgOn = MakeConfig(TFD_TRUE, 300);
        TFD_CONFIG cfgOff = MakeConfig(TFD_FALSE, 300);
        TFD_INPUT_FRAME f;
        TFD_ACTION act;
        TFD_U16 scanTime = 0;

        TfdInit(&state);
        f = MakeFrame(100, 1000, 0, 3);
        f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
        f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
        f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
        TfdProcessFrame(&state, &cfgOn, &f, &act);
        f.NowMs = 110;
        f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
        TfdProcessFrame(&state, &cfgOn, &f, &act);
        assert(state.Phase == TFD_STATE_DRAGGING);

        // Control Panel disables and resets while queue is empty
        assert(TfdReset(&state, &scanTime) == TFD_TRUE);
        assert(TfdHasPendingRelease(&state) == TFD_TRUE);

        // Next hardware frame arrives with Enabled == FALSE and 1 finger down
        f = MakeFrame(120, 1200, 0, 1);
        f.Contacts[0] = MakeContact(8, 2200, 1500, 1, 1);
        TfdProcessFrame(&state, &cfgOff, &f, &act);
        assert(TfdHasPendingRelease(&state) == TFD_FALSE);
        assert(act.ReportAction == TFD_ACTION_OVERRIDE_REPORT);
        assert(act.Report.IsButtonClicked == 0);
        assert(act.Report.ContactCount == 1);
        assert(act.Report.Contact.ContactId == 0);
        assert(act.Report.Contact.TipSwitch == 0);
        assert(act.Report.Contact.Width == 0);
        assert(act.Report.Contact.Height == 0);
        assert(act.Report.Contact.Pressure == 0);
        assert(act.Report.MechanicalForce == 0);

        // Following frame passes through normally
        f.NowMs = 130;
        TfdProcessFrame(&state, &cfgOff, &f, &act);
        assert(act.ReportAction == TFD_ACTION_PASSTHROUGH);
    }
}

static void
RunPausedCompletionSuiteForTransport(SIM_TRANSPORT transport)
{
    TFD_CONFIG cfg = MakeConfig(TFD_TRUE, 300);

    // Case 1: Paused button-up completion followed by concurrent new input
    // (both pre-check entry and mid-frame lock entry), then completion succeeds.
    {
        SIM_DRIVER drv;
        TFD_INPUT_FRAME f;
        int beforeCount;
        int beforeReplenish;

        SimInitTransport(&drv, transport);
        SimStartActiveDrag(&drv, &cfg);

        // Lift 3 fingers -> LIFT_DELAY
        SimEnqueueHidRead(&drv);
        f = MakeFrame(130, 1300, 0, 0);
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_TRUE);
        assert(drv.State.Phase == TFD_STATE_LIFT_DELAY);

        // Queue 2 HID reads, arm pause on CompleteButtonUpRequest, and expire timer.
        // Delivery begins under lock, releases lock, and pauses before completion.
        drv.QueuedReads = 2;
        drv.PauseNextComplete = 1;
        beforeCount = drv.DeliveredCount;
        SimTimerFire(&drv, 430);
        assert(drv.Paused == 1);
        assert(TfdIsReleaseInProgress(&drv.State) == TFD_TRUE);
        assert(TfdHasPendingRelease(&drv.State) == TFD_FALSE);
        assert(drv.QueuedReads == 1);
        assert(drv.DeliveredCount == beforeCount);

        // Concurrent new 1-finger report arrives at pre-check -> must NOT overtake!
        beforeReplenish = drv.ReplenishCalls;
        f = MakeFrame(440, 4400, 0, 1);
        f.Contacts[0] = MakeContact(9, 2500, 1800, 1, 1);
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_FALSE);
        assert(drv.DeliveredCount == beforeCount);
        assert(drv.QueuedReads == 1);
        if (transport == SIM_TRANSPORT_BLUETOOTH) {
            assert(drv.ReplenishCalls == beforeReplenish + 1);
        }

        // Concurrent new 3-finger report already retrieved a request before the lock ->
        // must requeue the request and NOT overtake!
        f = MakeFrame(445, 4450, 0, 3);
        f.Contacts[0] = MakeContact(4, 2000, 2000, 1, 1);
        f.Contacts[1] = MakeContact(5, 2200, 2000, 1, 1);
        f.Contacts[2] = MakeContact(6, 2400, 2000, 1, 1);
        assert(SimHardwareFrameEx(&drv, &cfg, &f, TFD_TRUE) == TFD_FALSE);
        assert(drv.DeliveredCount == beforeCount);
        assert(drv.RequeuedReads == 1);
        assert(drv.QueuedReads == 1);
        assert(drv.State.Phase == TFD_STATE_IDLE);

        // Concurrent reset while completion is paused must preserve PendingReleaseInProgress
        SimReset(&drv);
        assert(TfdIsReleaseInProgress(&drv.State) == TFD_TRUE);
        assert(TfdHasPendingRelease(&drv.State) == TFD_FALSE);

        // Physical click while still paused -> still blocked
        f = MakeFrame(448, 4480, 1, 1);
        f.Contacts[0] = MakeContact(7, 3000, 3000, 1, 1);
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_FALSE);
        assert(drv.DeliveredCount == beforeCount);

        // Resume paused completion (succeeds) -> button-up delivered FIRST!
        SimResumePausedRelease(&drv, TFD_TRUE);
        assert(TfdIsReleaseInProgress(&drv.State) == TFD_FALSE);
        assert(TfdHasPendingRelease(&drv.State) == TFD_FALSE);
        assert(drv.DeliveredCount == beforeCount + 1);
        assert(drv.Delivered[beforeCount].IsButtonClicked == 0);
        assert(drv.Delivered[beforeCount].ContactCount == 0);
        assert(drv.Delivered[beforeCount].ScanTime == 1310);

        // Now new 1-finger input arrives -> delivered cleanly AFTER button-up!
        f = MakeFrame(450, 4500, 0, 1);
        f.Contacts[0] = MakeContact(9, 2500, 1800, 1, 1);
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_TRUE);
        assert(drv.DeliveredCount == beforeCount + 2);
        assert(drv.Delivered[beforeCount + 1].IsButtonClicked == 0);
        assert(drv.Delivered[beforeCount + 1].ContactCount == 1);
        assert(drv.Delivered[beforeCount + 1].FirstX == 2500);
        assert(drv.Delivered[beforeCount + 1].FirstY == 1800);
    }

    // Case 2: Paused button-up completion FAILS while a concurrent new report
    // tried to run and another HID read is queued -> requeues and immediately
    // retries on the queued read before any new input can overtake it.
    {
        SIM_DRIVER drv;
        TFD_INPUT_FRAME f;
        int beforeCount;

        SimInitTransport(&drv, transport);
        SimStartActiveDrag(&drv, &cfg);

        SimEnqueueHidRead(&drv);
        f = MakeFrame(130, 1300, 0, 0);
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_TRUE);

        // 1 read in queue when timer fires and pauses before completion
        drv.QueuedReads = 1;
        drv.PauseNextComplete = 1;
        beforeCount = drv.DeliveredCount;
        SimTimerFire(&drv, 430);
        assert(drv.Paused == 1);
        assert(drv.QueuedReads == 0);

        // A new HID read arrives while completion is paused (stays queued, no second delivery)
        SimEnqueueHidRead(&drv);
        assert(drv.QueuedReads == 1);
        assert(drv.DeliveredCount == beforeCount);

        // Concurrent new input arrives while paused -> blocked
        f = MakeFrame(440, 4400, 0, 1);
        f.Contacts[0] = MakeContact(9, 2600, 1900, 1, 1);
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_FALSE);
        assert(drv.DeliveredCount == beforeCount);

        // Paused completion FAILS -> requeues PendingRelease and immediately retries
        // on the queued read, delivering button-up cleanly!
        SimResumePausedRelease(&drv, TFD_FALSE);
        assert(TfdIsReleaseInProgress(&drv.State) == TFD_FALSE);
        assert(TfdHasPendingRelease(&drv.State) == TFD_FALSE);
        assert(drv.QueuedReads == 0);
        assert(drv.DeliveredCount == beforeCount + 1);
        assert(drv.Delivered[beforeCount].IsButtonClicked == 0);
        assert(drv.Delivered[beforeCount].ContactCount == 0);
        assert(drv.Delivered[beforeCount].ScanTime == 1310);

        // Next read + new input succeeds after the retried button-up
        SimEnqueueHidRead(&drv);
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_TRUE);
        assert(drv.DeliveredCount == beforeCount + 2);
        assert(drv.Delivered[beforeCount + 1].ContactCount == 1);
        assert(drv.Delivered[beforeCount + 1].FirstX == 2600);
    }

    // Case 3: Paused completion FAILS with NO other read queued -> PendingRelease
    // remains TRUE, next read delivers button-up ahead of subsequent input.
    {
        SIM_DRIVER drv;
        TFD_INPUT_FRAME f;
        int beforeCount;

        SimInitTransport(&drv, transport);
        SimStartActiveDrag(&drv, &cfg);

        SimEnqueueHidRead(&drv);
        f = MakeFrame(130, 1300, 0, 0);
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_TRUE);

        drv.QueuedReads = 1;
        drv.PauseNextComplete = 1;
        beforeCount = drv.DeliveredCount;
        SimTimerFire(&drv, 430);
        assert(drv.Paused == 1);
        assert(drv.QueuedReads == 0);

        // Paused completion FAILS with empty queue -> PendingRelease restored
        SimResumePausedRelease(&drv, TFD_FALSE);
        assert(TfdIsReleaseInProgress(&drv.State) == TFD_FALSE);
        assert(TfdHasPendingRelease(&drv.State) == TFD_TRUE);
        assert(drv.DeliveredCount == beforeCount);

        // Next HID read arrives -> delivers button-up immediately
        SimEnqueueHidRead(&drv);
        assert(TfdHasPendingRelease(&drv.State) == TFD_FALSE);
        assert(drv.DeliveredCount == beforeCount + 1);
        assert(drv.Delivered[beforeCount].IsButtonClicked == 0);
        assert(drv.Delivered[beforeCount].ContactCount == 0);
    }

    // Case 4: Reverse-order race — synthetic down is produced by TfdProcessFrame
    // and lock is released, then a concurrent disable/reset runs while a second
    // read is queued and before the down report completes. Reset's button-up must
    // be deferred behind the in-flight synthetic down so HIDCLASS observes down
    // at 1100 first, then up at 1110 second.
    {
        SIM_DRIVER drv;
        TFD_INPUT_FRAME f;
        int beforeCount;
        int beforeReplenish;

        SimInitTransport(&drv, transport);

        // Arm 3 contacts
        SimEnqueueHidRead(&drv);
        f = MakeFrame(100, 1000, 0, 3);
        f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
        f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
        f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_TRUE);
        assert(drv.State.Phase == TFD_STATE_ARMED);

        // Queue two reads for the motion beyond the deadzone, and pause right
        // after TfdProcessFrame produces synthetic down (before completion).
        drv.QueuedReads = 2;
        drv.PauseNextSyntheticDown = 1;
        beforeCount = drv.DeliveredCount;

        f.NowMs = 110;
        f.ScanTime = 1100;
        f.Contacts[0].X += 100;
        f.Contacts[1].X += 100;
        f.Contacts[2].X += 100;
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_FALSE);
        assert(drv.PausedSyntheticDown == 1);
        assert(TfdHasInFlightSyntheticDown(&drv.State) == TFD_TRUE);
        assert(drv.State.Phase == TFD_STATE_DRAGGING);
        assert(drv.QueuedReads == 1);
        assert(drv.DeliveredCount == beforeCount);

        // Concurrent disable/reset runs during the gap while 2nd read is queued!
        SimReset(&drv);
        assert(drv.State.Phase == TFD_STATE_IDLE);
        assert(TfdHasPendingRelease(&drv.State) == TFD_TRUE);
        assert(TfdHasInFlightSyntheticDown(&drv.State) == TFD_TRUE);
        assert(TfdIsReleaseInProgress(&drv.State) == TFD_FALSE);
        assert(drv.QueuedReads == 1);
        assert(drv.DeliveredCount == beforeCount);

        // Concurrent new input arriving during the gap (both pre-check and
        // mid-frame lock entry) must NOT overtake either!
        beforeReplenish = drv.ReplenishCalls;
        f = MakeFrame(115, 1150, 0, 1);
        f.Contacts[0] = MakeContact(9, 2500, 1800, 1, 1);
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_FALSE);
        assert(drv.DeliveredCount == beforeCount);
        assert(drv.QueuedReads == 1);
        if (transport == SIM_TRANSPORT_BLUETOOTH) {
            assert(drv.ReplenishCalls == beforeReplenish + 1);
        }
        assert(SimHardwareFrameEx(&drv, &cfg, &f, TFD_TRUE) == TFD_FALSE);
        assert(drv.DeliveredCount == beforeCount);
        assert(drv.RequeuedReads == 1);
        assert(drv.QueuedReads == 1);

        // Complete the in-flight synthetic down -> down at 1100 is delivered
        // FIRST, then deferred reset button-up at 1110 is delivered SECOND!
        SimResumePausedSyntheticDown(&drv, TFD_TRUE);
        assert(TfdHasInFlightSyntheticDown(&drv.State) == TFD_FALSE);
        assert(TfdHasPendingRelease(&drv.State) == TFD_FALSE);
        assert(TfdIsReleaseInProgress(&drv.State) == TFD_FALSE);
        assert(drv.State.Phase == TFD_STATE_IDLE);
        assert(drv.QueuedReads == 0);
        assert(drv.DeliveredCount == beforeCount + 2);
        assert(drv.Delivered[beforeCount].IsButtonClicked == 1);
        assert(drv.Delivered[beforeCount].ContactCount == 1);
        assert(drv.Delivered[beforeCount].ScanTime == 1100);
        assert(drv.Delivered[beforeCount + 1].IsButtonClicked == 0);
        assert(drv.Delivered[beforeCount + 1].ContactCount == 1);
        assert(drv.Delivered[beforeCount + 1].FirstTip == 0);
        assert(drv.Delivered[beforeCount + 1].ScanTime == 1110);

        // Subsequent 1-finger input works cleanly
        SimEnqueueHidRead(&drv);
        f = MakeFrame(120, 1200, 0, 1);
        f.Contacts[0] = MakeContact(9, 2600, 1900, 1, 1);
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_TRUE);
        assert(drv.DeliveredCount == beforeCount + 3);
        assert(drv.Delivered[beforeCount + 2].IsButtonClicked == 0);
        assert(drv.Delivered[beforeCount + 2].ContactCount == 1);
    }

    // Case 5: Reverse-order race where the in-flight synthetic down FAILS to
    // complete (both with a 2nd read queued and with an empty queue, and on a
    // continuation frame where button was already down). In-flight tracking must
    // clear cleanly so deferred reset's up is never permanently blocked.
    {
        SIM_DRIVER drv;
        TFD_INPUT_FRAME f;
        int beforeCount;

        // Subcase 5a: ARMED -> DRAGGING down fails with 2nd read queued
        SimInitTransport(&drv, transport);
        SimEnqueueHidRead(&drv);
        f = MakeFrame(100, 1000, 0, 3);
        f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
        f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
        f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_TRUE);

        drv.QueuedReads = 2;
        drv.PauseNextSyntheticDown = 1;
        beforeCount = drv.DeliveredCount;

        f.NowMs = 110;
        f.ScanTime = 1100;
        f.Contacts[0].X += 100;
        f.Contacts[1].X += 100;
        f.Contacts[2].X += 100;
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_FALSE);
        assert(drv.PausedSyntheticDown == 1);

        SimReset(&drv);
        assert(TfdHasPendingRelease(&drv.State) == TFD_TRUE);
        assert(TfdHasInFlightSyntheticDown(&drv.State) == TFD_TRUE);
        assert(drv.DeliveredCount == beforeCount);

        // In-flight down fails -> clears in-flight state and flushes deferred up at 1110
        SimResumePausedSyntheticDown(&drv, TFD_FALSE);
        assert(TfdHasInFlightSyntheticDown(&drv.State) == TFD_FALSE);
        assert(TfdHasPendingRelease(&drv.State) == TFD_FALSE);
        assert(drv.State.Phase == TFD_STATE_IDLE);
        assert(drv.QueuedReads == 0);
        assert(drv.DeliveredCount == beforeCount + 1);
        assert(drv.Delivered[beforeCount].IsButtonClicked == 0);
        assert(drv.Delivered[beforeCount].ContactCount == 1);
        assert(drv.Delivered[beforeCount].FirstTip == 0);
        assert(drv.Delivered[beforeCount].ScanTime == 1110);

        // Subcase 5b: Continuation DRAGGING -> DRAGGING down fails with NO 2nd
        // read queued -> PendingRelease remains queued and delivers on next read
        // so the already-held button is not left stuck down.
        SimInitTransport(&drv, transport);
        SimStartActiveDrag(&drv, &cfg);
        assert(drv.Delivered[drv.DeliveredCount - 1].IsButtonClicked == 1);

        drv.QueuedReads = 1;
        drv.PauseNextSyntheticDown = 1;
        beforeCount = drv.DeliveredCount;

        f = MakeFrame(120, 1200, 0, 3);
        f.Contacts[0] = MakeContact(1, 1200, 1000, 1, 1);
        f.Contacts[1] = MakeContact(2, 1400, 1000, 1, 1);
        f.Contacts[2] = MakeContact(3, 1600, 1000, 1, 1);
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_FALSE);
        assert(drv.PausedSyntheticDown == 1);
        assert(drv.QueuedReads == 0);

        SimReset(&drv);
        assert(TfdHasPendingRelease(&drv.State) == TFD_TRUE);
        assert(TfdHasInFlightSyntheticDown(&drv.State) == TFD_TRUE);

        // Continuation down fails with empty queue -> in-flight clears, PendingRelease stays TRUE
        SimResumePausedSyntheticDown(&drv, TFD_FALSE);
        assert(TfdHasInFlightSyntheticDown(&drv.State) == TFD_FALSE);
        assert(TfdHasPendingRelease(&drv.State) == TFD_TRUE);
        assert(drv.DeliveredCount == beforeCount);

        // Next HID read delivers the deferred button-up at 1210 immediately
        SimEnqueueHidRead(&drv);
        assert(TfdHasPendingRelease(&drv.State) == TFD_FALSE);
        assert(drv.DeliveredCount == beforeCount + 1);
        assert(drv.Delivered[beforeCount].IsButtonClicked == 0);
        assert(drv.Delivered[beforeCount].ContactCount == 1);
        assert(drv.Delivered[beforeCount].FirstTip == 0);
        assert(drv.Delivered[beforeCount].ScanTime == 1210);

        // Subcase 5c: Synthetic down fails with NO concurrent reset -> in-flight
        // tracking clears cleanly and does not block subsequent frames.
        SimInitTransport(&drv, transport);
        SimEnqueueHidRead(&drv);
        f = MakeFrame(100, 1000, 0, 3);
        f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
        f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
        f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_TRUE);

        drv.QueuedReads = 1;
        drv.FailNextComplete = 1;
        beforeCount = drv.DeliveredCount;
        f.NowMs = 110;
        f.ScanTime = 1100;
        f.Contacts[0].X += 100;
        f.Contacts[1].X += 100;
        f.Contacts[2].X += 100;
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_FALSE);
        assert(TfdHasInFlightSyntheticDown(&drv.State) == TFD_FALSE);
        assert(TfdHasPendingRelease(&drv.State) == TFD_FALSE);
        assert(drv.DeliveredCount == beforeCount);

        // Subsequent reset succeeds cleanly
        drv.QueuedReads = 1;
        SimReset(&drv);
        assert(TfdHasPendingRelease(&drv.State) == TFD_FALSE);
        assert(drv.DeliveredCount == beforeCount + 1);
        assert(drv.Delivered[beforeCount].IsButtonClicked == 0);
        assert(drv.Delivered[beforeCount].ContactCount == 1);
        assert(drv.Delivered[beforeCount].FirstTip == 0);
    }
}

static void
TestPausedCompletionAndConcurrentInputOnBothTransports(void)
{
    RunPausedCompletionSuiteForTransport(SIM_TRANSPORT_BLUETOOTH);
    RunPausedCompletionSuiteForTransport(SIM_TRANSPORT_USB);
}

static void
TestUsbModeSwitchAndSurfaceOffReset(void)
{
    // Subtest A: Without TfdReset, an active drag frozen during Mouse mode or
    // surface-off causes the next 1-finger frame after resume to hold
    // IsButtonClicked = 1.
    {
        TFD_STATE state;
        TFD_CONFIG cfg = MakeConfig(TFD_TRUE, 300);
        TFD_INPUT_FRAME f;
        TFD_ACTION act;

        TfdInit(&state);

        // Enter TFD_STATE_ARMED -> TFD_STATE_DRAGGING with 3 fingers
        f = MakeFrame(100, 1000, 0, 3);
        f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
        f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
        f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
        TfdProcessFrame(&state, &cfg, &f, &act);
        assert(state.Phase == TFD_STATE_ARMED);

        f.NowMs = 110;
        f.ScanTime = 1100;
        f.Contacts[0].X += 100;
        f.Contacts[1].X += 100;
        f.Contacts[2].X += 100;
        TfdProcessFrame(&state, &cfg, &f, &act);
        assert(state.Phase == TFD_STATE_DRAGGING);
        assert(act.ReportAction == TFD_ACTION_OVERRIDE_REPORT);
        assert(act.Report.IsButtonClicked == 1);

        // Surface reporting or PTP mode resumes without TfdReset:
        // a 1-finger touch still holds IsButtonClicked = 1.
        f = MakeFrame(500, 5000, 0, 1);
        f.Contacts[0] = MakeContact(9, 2400, 1600, 1, 1);
        TfdProcessFrame(&state, &cfg, &f, &act);
        assert(state.Phase == TFD_STATE_DRAGGING);
        assert(act.ReportAction == TFD_ACTION_OVERRIDE_REPORT);
        assert(act.Report.IsButtonClicked == 1);
    }

    // Subtest B: With TfdReset on mode switch / surface-off, a pending release
    // is queued and clean 1-finger passthrough is restored on resume.
    {
        TFD_STATE state;
        TFD_CONFIG cfg = MakeConfig(TFD_TRUE, 300);
        TFD_INPUT_FRAME f;
        TFD_ACTION act;
        TFD_U16 scanTime = 0;

        TfdInit(&state);

        // Enter TFD_STATE_DRAGGING
        f = MakeFrame(100, 1000, 0, 3);
        f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
        f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
        f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
        TfdProcessFrame(&state, &cfg, &f, &act);

        f.NowMs = 110;
        f.ScanTime = 1100;
        f.Contacts[0].X += 100;
        f.Contacts[1].X += 100;
        f.Contacts[2].X += 100;
        TfdProcessFrame(&state, &cfg, &f, &act);
        assert(state.Phase == TFD_STATE_DRAGGING);

        // Mode switch / surface-off triggers TfdReset
        assert(TfdReset(&state, &scanTime) == TFD_TRUE);
        assert(state.Phase == TFD_STATE_IDLE);
        assert(TfdHasPendingRelease(&state) == TFD_TRUE);
        assert(scanTime == 1110);

        // Deliver the queued synthetic closing lift + button-up release
        {
            TFD_PENDING_RELEASE_INFO relInfo;
            memset(&relInfo, 0, sizeof(relInfo));
            assert(TfdConsumePendingRelease(&state, &relInfo) == TFD_TRUE);
            assert(relInfo.ScanTime == 1110);
            assert(relInfo.HasLiftContact == TFD_TRUE);
            assert(relInfo.ContactId == 0);
            assert(relInfo.X == 1300);
            assert(relInfo.Y == 1000);
            assert(TfdHasPendingRelease(&state) == TFD_FALSE);
        }

        // Resume with 1-finger touch -> clean passthrough with button up
        f = MakeFrame(500, 5000, 0, 1);
        f.Contacts[0] = MakeContact(9, 2400, 1600, 1, 1);
        TfdProcessFrame(&state, &cfg, &f, &act);
        assert(state.Phase == TFD_STATE_IDLE);
        assert(act.ReportAction == TFD_ACTION_PASSTHROUGH);
    }

    // Subtest C: End-to-end USB transport simulation when InputQueue is empty
    // at reset time -> pending release flushes on next HID read and subsequent
    // 1-finger contact passes through cleanly with IsButtonClicked = 0.
    {
        SIM_DRIVER drv;
        TFD_CONFIG cfg = MakeConfig(TFD_TRUE, 300);
        TFD_INPUT_FRAME f;
        int beforeCount;

        SimInitTransport(&drv, SIM_TRANSPORT_USB);
        SimStartActiveDrag(&drv, &cfg);
        assert(drv.QueuedReads == 0);

        beforeCount = drv.DeliveredCount;
        SimReset(&drv);
        assert(drv.State.Phase == TFD_STATE_IDLE);
        assert(TfdHasPendingRelease(&drv.State) == TFD_TRUE);
        assert(drv.DeliveredCount == beforeCount);

        // Next HID read flushes the synthetic closing lift + button-up
        SimEnqueueHidRead(&drv);
        assert(TfdHasPendingRelease(&drv.State) == TFD_FALSE);
        assert(drv.DeliveredCount == beforeCount + 1);
        assert(drv.Delivered[beforeCount].IsButtonClicked == 0);
        assert(drv.Delivered[beforeCount].ContactCount == 1);
        assert(drv.Delivered[beforeCount].FirstTip == 0);

        // Resumed 1-finger touch passes through cleanly
        SimEnqueueHidRead(&drv);
        f = MakeFrame(500, 5000, 0, 1);
        f.Contacts[0] = MakeContact(9, 2400, 1600, 1, 1);
        assert(SimHardwareFrame(&drv, &cfg, &f) == TFD_TRUE);
        assert(drv.DeliveredCount == beforeCount + 2);
        assert(drv.Delivered[beforeCount + 1].IsButtonClicked == 0);
        assert(drv.Delivered[beforeCount + 1].ContactCount == 1);
        assert(drv.Delivered[beforeCount + 1].FirstX == 2400);
        assert(drv.Delivered[beforeCount + 1].FirstY == 1600);
    }
}

static void
TestDraggingAllExitPathsEmitClosingLift(void)
{
    TFD_CONFIG cfg = MakeConfig(TFD_TRUE, 300);
    TFD_CONFIG cfgZero = MakeConfig(TFD_TRUE, 0);
    TFD_CONFIG cfgOff = MakeConfig(TFD_FALSE, 300);
    TFD_STATE state;
    TFD_INPUT_FRAME f;
    TFD_ACTION act;

    // Path 1: Config->Enabled becomes FALSE mid-drag
    TfdInit(&state);
    f = MakeFrame(100, 1000, 0, 3);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    f.NowMs = 110;
    f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_DRAGGING);
    assert(state.SyntheticContactActive == TFD_TRUE);

    f.NowMs = 120;
    TfdProcessFrame(&state, &cfgOff, &f, &act);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(state.SyntheticContactActive == TFD_FALSE);
    assert(act.ReportAction == TFD_ACTION_OVERRIDE_REPORT);
    assert(act.Report.ContactCount == 1);
    assert(act.Report.Contact.ContactId == 0);
    assert(act.Report.Contact.TipSwitch == 0);
    assert(act.Report.Contact.Confidence == 1);
    assert(act.Report.Contact.X == 1300);
    assert(act.Report.Contact.Y == 1000);
    assert(act.Report.Contact.Width == 0);
    assert(act.Report.Contact.Height == 0);
    assert(act.Report.Contact.Pressure == 0);
    assert(act.Report.MechanicalForce == 0);
    assert(act.Report.IsButtonClicked == 0);

    // Path 2: 4-finger interrupt during TFD_STATE_DRAGGING
    TfdInit(&state);
    f = MakeFrame(200, 2000, 0, 3);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    f.NowMs = 210;
    f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_DRAGGING);

    f = MakeFrame(220, 2200, 0, 4);
    f.Contacts[0] = MakeContact(1, 1100, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1300, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1500, 1000, 1, 1);
    f.Contacts[3] = MakeContact(4, 1700, 1000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(state.SyntheticContactActive == TFD_FALSE);
    assert(act.ReportAction == TFD_ACTION_OVERRIDE_REPORT);
    assert(act.Report.ContactCount == 1);
    assert(act.Report.Contact.ContactId == 0);
    assert(act.Report.Contact.TipSwitch == 0);
    assert(act.Report.Contact.Confidence == 1);
    assert(act.Report.Contact.X == 1300);
    assert(act.Report.Contact.Y == 1000);
    assert(act.Report.Contact.Width == 0);
    assert(act.Report.Contact.Height == 0);
    assert(act.Report.Contact.Pressure == 0);
    assert(act.Report.MechanicalForce == 0);
    assert(act.Report.IsButtonClicked == 0);
    assert(act.TimerAction == TFD_TIMER_STOP);

    // Next 4-finger frame passes through immediately with no swallowed frame
    f.NowMs = 230;
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(act.ReportAction == TFD_ACTION_PASSTHROUGH);

    // Path 3: releaseDelayMs == 0 all fingers lifted
    TfdInit(&state);
    f = MakeFrame(300, 3000, 0, 3);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
    TfdProcessFrame(&state, &cfgZero, &f, &act);
    f.NowMs = 310;
    f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
    TfdProcessFrame(&state, &cfgZero, &f, &act);
    assert(state.Phase == TFD_STATE_DRAGGING);

    f = MakeFrame(320, 3200, 0, 0);
    TfdProcessFrame(&state, &cfgZero, &f, &act);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(state.SyntheticContactActive == TFD_FALSE);
    assert(act.ReportAction == TFD_ACTION_OVERRIDE_REPORT);
    assert(act.Report.ContactCount == 1);
    assert(act.Report.Contact.ContactId == 0);
    assert(act.Report.Contact.TipSwitch == 0);
    assert(act.Report.Contact.Confidence == 1);
    assert(act.Report.Contact.X == 1300);
    assert(act.Report.Contact.Y == 1000);
    assert(act.Report.Contact.Width == 0);
    assert(act.Report.Contact.Height == 0);
    assert(act.Report.Contact.Pressure == 0);
    assert(act.Report.MechanicalForce == 0);
    assert(act.Report.IsButtonClicked == 0);
    assert(act.TimerAction == TFD_TIMER_STOP);

    // Path 4: TfdReset during TFD_STATE_DRAGGING preserves closing lift across
    // back-to-back reset and failed delivery retry
    {
        TFD_U16 scanTime = 0;
        TFD_PENDING_RELEASE_INFO relInfo;

        TfdInit(&state);
        f = MakeFrame(400, 4000, 0, 3);
        f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
        f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
        f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
        TfdProcessFrame(&state, &cfg, &f, &act);
        f.NowMs = 410;
        f.ScanTime = 4100;
        f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
        TfdProcessFrame(&state, &cfg, &f, &act);
        assert(state.Phase == TFD_STATE_DRAGGING);

        assert(TfdReset(&state, &scanTime) == TFD_TRUE);
        // Second reset before delivery must preserve HasLiftContact/ContactId/X/Y
        assert(TfdReset(&state, &scanTime) == TFD_TRUE);

        memset(&relInfo, 0, sizeof(relInfo));
        assert(TfdBeginPendingReleaseDelivery(&state, &relInfo) == TFD_TRUE);
        assert(relInfo.ScanTime == 4110);
        assert(relInfo.HasLiftContact == TFD_TRUE);
        assert(relInfo.ContactId == 0);
        assert(relInfo.X == 1300);
        assert(relInfo.Y == 1000);

        // Simulate failed completion -> must restore closing lift info
        TfdFinishPendingReleaseDelivery(&state, TFD_FALSE, &relInfo);
        assert(TfdHasPendingRelease(&state) == TFD_TRUE);

        memset(&relInfo, 0, sizeof(relInfo));
        assert(TfdConsumePendingRelease(&state, &relInfo) == TFD_TRUE);
        assert(relInfo.HasLiftContact == TFD_TRUE);
        assert(relInfo.ContactId == 0);
        assert(relInfo.X == 1300);
        assert(relInfo.Y == 1000);
    }
}

static void
TestLiftDelayAndRetouchExitNoDuplicateLift(void)
{
    TFD_CONFIG cfg = MakeConfig(TFD_TRUE, 300);
    TFD_CONFIG cfgOff = MakeConfig(TFD_FALSE, 300);
    TFD_STATE state;
    TFD_INPUT_FRAME f;
    TFD_ACTION act;
    TFD_U16 scanTime = 0;
    TFD_PENDING_RELEASE_INFO relInfo;

    // 1. Disable while in TFD_STATE_LIFT_DELAY -> ContactCount == 0 (no duplicate lift)
    TfdInit(&state);
    f = MakeFrame(100, 1000, 0, 3);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    f.NowMs = 110;
    f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
    TfdProcessFrame(&state, &cfg, &f, &act);
    f = MakeFrame(120, 1200, 0, 0);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_LIFT_DELAY);
    assert(state.SyntheticContactActive == TFD_FALSE);
    assert(act.Report.ContactCount == 1 && act.Report.Contact.TipSwitch == 0);

    f = MakeFrame(130, 1300, 0, 0);
    TfdProcessFrame(&state, &cfgOff, &f, &act);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(act.Report.IsButtonClicked == 0);
    assert(act.Report.ContactCount == 0);

    // 2. TfdReset while in TFD_STATE_LIFT_DELAY -> HasLiftContact == TFD_FALSE
    TfdInit(&state);
    f = MakeFrame(200, 2000, 0, 3);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    f.NowMs = 210;
    f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
    TfdProcessFrame(&state, &cfg, &f, &act);
    f = MakeFrame(220, 2200, 0, 0);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_LIFT_DELAY);

    assert(TfdReset(&state, &scanTime) == TFD_TRUE);
    memset(&relInfo, 0, sizeof(relInfo));
    assert(TfdConsumePendingRelease(&state, &relInfo) == TFD_TRUE);
    assert(relInfo.HasLiftContact == TFD_FALSE);

    // 3. Disable and TfdReset while in TFD_STATE_RETOUCH_PENDING -> ContactCount == 0 / HasLiftContact == TFD_FALSE
    TfdInit(&state);
    f = MakeFrame(300, 3000, 0, 3);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    f.NowMs = 310;
    f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
    TfdProcessFrame(&state, &cfg, &f, &act);
    f = MakeFrame(320, 3200, 0, 0);
    TfdProcessFrame(&state, &cfg, &f, &act);
    f = MakeFrame(340, 3400, 0, 1);
    f.Contacts[0] = MakeContact(4, 2000, 2000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_RETOUCH_PENDING);
    assert(state.SyntheticContactActive == TFD_FALSE);

    // Disable during RETOUCH_PENDING -> ContactCount == 0
    f.NowMs = 350;
    TfdProcessFrame(&state, &cfgOff, &f, &act);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(act.Report.IsButtonClicked == 0);
    assert(act.Report.ContactCount == 0);

    // TfdReset during RETOUCH_PENDING -> HasLiftContact == TFD_FALSE
    TfdInit(&state);
    f = MakeFrame(400, 4000, 0, 3);
    f.Contacts[0] = MakeContact(1, 1000, 1000, 1, 1);
    f.Contacts[1] = MakeContact(2, 1200, 1000, 1, 1);
    f.Contacts[2] = MakeContact(3, 1400, 1000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    f.NowMs = 410;
    f.Contacts[0].X += 100; f.Contacts[1].X += 100; f.Contacts[2].X += 100;
    TfdProcessFrame(&state, &cfg, &f, &act);
    f = MakeFrame(420, 4200, 0, 0);
    TfdProcessFrame(&state, &cfg, &f, &act);
    f = MakeFrame(440, 4400, 0, 1);
    f.Contacts[0] = MakeContact(4, 2000, 2000, 1, 1);
    TfdProcessFrame(&state, &cfg, &f, &act);
    assert(state.Phase == TFD_STATE_RETOUCH_PENDING);

    assert(TfdReset(&state, &scanTime) == TFD_TRUE);
    memset(&relInfo, 0, sizeof(relInfo));
    assert(TfdConsumePendingRelease(&state, &relInfo) == TFD_TRUE);
    assert(relInfo.HasLiftContact == TFD_FALSE);
}

int
main(void)
{
    TestDisabledPassthrough();
    TestDeadzoneAndBasicDrag();
    TestPalmAndHoverExcluded();
    TestLiftDelayAndTimerRelease();
    TestLongDragContinuationStaggered();
    TestImmediateReleaseTriggers();
    TestZeroDelayAndReset();
    TestDisableMidDrag();
    TestTimeoutWithNoQueuedRead();
    TestPendingReleaseOrderedAgainstNewContacts();
    TestReconnectDuringActiveDrag();
    TestDisableDuringActiveDragNoQueuedRead();
    TestPausedCompletionAndConcurrentInputOnBothTransports();
    TestUsbModeSwitchAndSurfaceOffReset();
    TestDraggingAllExitPathsEmitClosingLift();
    TestLiftDelayAndRetouchExitNoDuplicateLift();
    printf("All three-finger drag state machine tests passed!\n");
    return 0;
}
