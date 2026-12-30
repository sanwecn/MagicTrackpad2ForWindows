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

    // Timer fires at +300ms -> releases button cleanly
    assert(TfdOnTimeout(&state, 430, &act, &scanTime) == TFD_TRUE);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(act.ReportAction == TFD_ACTION_OVERRIDE_REPORT);
    assert(act.Report.IsButtonClicked == 0);
    assert(act.Report.ContactCount == 0);
    assert(scanTime == 1310);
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
    assert(act.Report.ContactCount == 0);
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

    // Disable toggle mid-drag -> emits clean button-up and stops timer
    f.NowMs = 120;
    TfdProcessFrame(&state, &cfgOff, &f, &act);
    assert(state.Phase == TFD_STATE_IDLE);
    assert(act.ReportAction == TFD_ACTION_OVERRIDE_REPORT);
    assert(act.Report.IsButtonClicked == 0);
    assert(act.Report.ContactCount == 0);
    assert(act.TimerAction == TFD_TIMER_STOP);

    // Subsequent frame -> normal passthrough
    f.NowMs = 130;
    TfdProcessFrame(&state, &cfgOff, &f, &act);
    assert(act.ReportAction == TFD_ACTION_PASSTHROUGH);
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
    printf("All three-finger drag state machine tests passed!\n");
    return 0;
}
