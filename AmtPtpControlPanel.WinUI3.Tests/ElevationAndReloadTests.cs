using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using AmtPtpControlPanel.WinUI3;

static class ElevationAndReloadTests
{
    private static readonly Func<string, string, string> Fallback = (_, fallback) => fallback;

    public static int RunAll()
    {
        int passed = 0;

        VerifyUacCancellation();
        Pass("Elevation.UacCancellation", ref passed);

        VerifySaveSuccessAndOneSidedFailuresInProcess();
        Pass("Elevation.SaveSuccessAndOneSidedFailuresInProcess", ref passed);

        VerifyElevatedHelperExitCodeRoundTripAndOneSidedFailures();
        Pass("Elevation.ElevatedHelperExitCodeRoundTripAndOneSidedFailures", ref passed);

        VerifyUsbPipeReloadResponsesAndTimeout();
        Pass("Reload.UsbPipeResponsesAndTimeout", ref passed);

        VerifyBluetoothOverlappedIoctlAndTimeout();
        Pass("Reload.BluetoothOverlappedIoctlAndTimeout", ref passed);

        VerifyBluetoothDelayedCompletionBeyondCancelGracePeriod();
        Pass("Reload.BluetoothDelayedCompletionBeyondCancelGracePeriod", ref passed);

        VerifyElevatedHelperWithOneSidedReloadTimeouts();
        Pass("Elevation.ElevatedHelperWithOneSidedReloadTimeouts", ref passed);

        VerifyElevatedProcessOuterTimeout();
        Pass("Elevation.ElevatedProcessOuterTimeout", ref passed);

        return passed;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception($"Assertion failed: {message}");
    }

    private static void AssertEqual<T>(T actual, T expected, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new Exception($"Assertion failed ({message}): expected '{expected}', got '{actual}'");
    }

    private static void Pass(string name, ref int passed)
    {
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }

    private static TrackpadSettings CreateValidSettings() => new TrackpadSettings
    {
        ButtonDisabled = 0,
        FeedbackClick = 0x060617,
        FeedbackRelease = 0x000014,
        StopPressure = 12,
        StopSize = -1,
        IgnoreButtonFinger = 0,
        IgnoreNearFingers = 1,
        PalmRejection = 1,
        InvertMovement = 0,
        AllowNonAdminAccess = 1
    };

    private static void VerifyUacCancellation()
    {
        string? capturedTempPath = null;
        ApplyResult result = ElevationHelper.ApplySettingsElevatedAsync(
            CreateValidSettings(),
            tempPath =>
            {
                capturedTempPath = tempPath;
                Assert(File.Exists(tempPath), "Temp payload file should exist before launching elevated helper");
                throw new Win32Exception(1223, "The operation was canceled by the user.");
            }).GetAwaiter().GetResult();

        AssertEqual(result.Outcome, ApplyOutcome.Cancelled, "UAC cancel outcome");
        AssertEqual(result.SettingsSaved, false, "UAC cancel must not mark settings saved");
        AssertEqual(result.Usb.Status, TransportReloadStatus.NotAttempted, "UAC cancel USB not attempted");
        AssertEqual(result.Bluetooth.Status, TransportReloadStatus.NotAttempted, "UAC cancel BT not attempted");
        Assert(capturedTempPath != null && !File.Exists(capturedTempPath), "Temp payload file must be deleted after UAC cancel");

        ApplyFeedback feedback = ElevationHelper.BuildApplyFeedback(result);
        AssertEqual(feedback.NoticeKind, ApplyNoticeKind.Informational, "UAC cancel feedback severity");
        AssertEqual(feedback.LocalizationKey, "Elevation.ApplyCancelled", "UAC cancel localization key");
        AssertEqual(feedback.ShouldUpdateLiveViewStopWarning, false, "UAC cancel must not update LiveView stop warning");
    }

    private static void VerifySaveSuccessAndOneSidedFailuresInProcess()
    {
        TrackpadSettings settings = CreateValidSettings();

        // USB fails, Bluetooth succeeds -> saved + PartialSuccess("USB")
        ApplyResult usbFailBtOk = ElevationHelper.ApplySettingsInProcess(
            settings,
            _ => { },
            () => TransportReloadResult.Failed("USB rejected"),
            () => TransportReloadResult.Succeeded());
        AssertEqual(usbFailBtOk.Outcome, ApplyOutcome.PartialSuccess, "USB failed + BT succeeded outcome");
        AssertEqual(usbFailBtOk.SettingsSaved, true, "USB failed + BT succeeded saved");
        AssertEqual(usbFailBtOk.GetFailedTransportsDisplay(), "USB", "USB failed display");
        ApplyFeedback usbFeedback = ElevationHelper.BuildApplyFeedback(usbFailBtOk);
        AssertEqual(usbFeedback.NoticeKind, ApplyNoticeKind.Warning, "USB partial success severity");
        AssertEqual(usbFeedback.LocalizationKey, "Elevation.ApplyPartialReloadFailed", "USB partial success key");
        Assert(usbFeedback.FormatMessage(Fallback).Contains("USB"), "USB partial success message mentions USB");
        AssertEqual(usbFeedback.ShouldUpdateLiveViewStopWarning, true, "USB partial success updates LiveView warning");

        // USB fails, Bluetooth not present -> saved + PartialSuccess("USB")
        ApplyResult usbFailBtAbsent = ElevationHelper.ApplySettingsInProcess(
            settings,
            _ => { },
            () => TransportReloadResult.Failed("USB rejected"),
            () => TransportReloadResult.NotPresent());
        AssertEqual(usbFailBtAbsent.Outcome, ApplyOutcome.PartialSuccess, "USB failed + BT absent outcome");
        AssertEqual(usbFailBtAbsent.SettingsSaved, true, "USB failed + BT absent saved");
        AssertEqual(usbFailBtAbsent.GetFailedTransportsDisplay(), "USB", "USB failed + BT absent display");

        // USB succeeds, Bluetooth fails -> saved + PartialSuccess("Bluetooth")
        ApplyResult usbOkBtFail = ElevationHelper.ApplySettingsInProcess(
            settings,
            _ => { },
            () => TransportReloadResult.Succeeded(),
            () => TransportReloadResult.Failed("BT rejected", 5));
        AssertEqual(usbOkBtFail.Outcome, ApplyOutcome.PartialSuccess, "USB succeeded + BT failed outcome");
        AssertEqual(usbOkBtFail.SettingsSaved, true, "USB succeeded + BT failed saved");
        AssertEqual(usbOkBtFail.GetFailedTransportsDisplay(), "Bluetooth", "BT failed display");
        ApplyFeedback btFeedback = ElevationHelper.BuildApplyFeedback(usbOkBtFail);
        AssertEqual(btFeedback.NoticeKind, ApplyNoticeKind.Warning, "BT partial success severity");
        Assert(btFeedback.FormatMessage(Fallback).Contains("Bluetooth"), "BT partial success message mentions Bluetooth");

        // USB not present, Bluetooth fails -> saved + PartialSuccess("Bluetooth")
        ApplyResult usbAbsentBtFail = ElevationHelper.ApplySettingsInProcess(
            settings,
            _ => { },
            () => TransportReloadResult.NotPresent(),
            () => TransportReloadResult.Failed("BT rejected", 5));
        AssertEqual(usbAbsentBtFail.Outcome, ApplyOutcome.PartialSuccess, "USB absent + BT failed outcome");
        AssertEqual(usbAbsentBtFail.SettingsSaved, true, "USB absent + BT failed saved");
        AssertEqual(usbAbsentBtFail.GetFailedTransportsDisplay(), "Bluetooth", "USB absent + BT failed display");

        // Both fail -> saved + PartialSuccess("USB, Bluetooth")
        ApplyResult bothFail = ElevationHelper.ApplySettingsInProcess(
            settings,
            _ => { },
            () => TransportReloadResult.Failed("USB rejected"),
            () => TransportReloadResult.Failed("BT rejected"));
        AssertEqual(bothFail.Outcome, ApplyOutcome.PartialSuccess, "Both failed outcome");
        AssertEqual(bothFail.SettingsSaved, true, "Both failed saved");
        AssertEqual(bothFail.GetFailedTransportsDisplay(), "USB, Bluetooth", "Both failed display");

        // Absent device on one or both sides without failures -> Succeeded
        ApplyResult usbAbsentBtOk = ElevationHelper.ApplySettingsInProcess(
            settings,
            _ => { },
            () => TransportReloadResult.NotPresent(),
            () => TransportReloadResult.Succeeded());
        AssertEqual(usbAbsentBtOk.Outcome, ApplyOutcome.Succeeded, "USB absent + BT ok outcome");
        AssertEqual(usbAbsentBtOk.SettingsSaved, true, "USB absent + BT ok saved");
        AssertEqual(ElevationHelper.BuildApplyFeedback(usbAbsentBtOk).NoticeKind, ApplyNoticeKind.None, "Success feedback none");

        // Registry save failure -> Failed, SettingsSaved == false, reloads not invoked
        bool usbCalled = false;
        bool btCalled = false;
        ApplyResult saveFailed = ElevationHelper.ApplySettingsInProcess(
            settings,
            _ => throw new UnauthorizedAccessException("HKLM denied"),
            () => { usbCalled = true; return TransportReloadResult.Succeeded(); },
            () => { btCalled = true; return TransportReloadResult.Succeeded(); });
        AssertEqual(saveFailed.Outcome, ApplyOutcome.Failed, "Save failed outcome");
        AssertEqual(saveFailed.SettingsSaved, false, "Save failed SettingsSaved");
        Assert(!usbCalled && !btCalled, "Reloads must not run when save fails");
    }

    private static void VerifyElevatedHelperExitCodeRoundTripAndOneSidedFailures()
    {
        TransportReloadStatus[] statuses =
        {
            TransportReloadStatus.Succeeded,
            TransportReloadStatus.NotPresent,
            TransportReloadStatus.Failed
        };

        foreach (TransportReloadStatus usbStatus in statuses)
        {
            foreach (TransportReloadStatus btStatus in statuses)
            {
                string? capturedPath = null;
                ApplyResult decoded = ElevationHelper.ApplySettingsElevatedAsync(
                    CreateValidSettings(),
                    tempPath =>
                    {
                        capturedPath = tempPath;
                        int exitCode = ElevationHelper.RunElevatedApply(
                            tempPath,
                            () => true,
                            s => ElevationHelper.ApplySettingsInProcess(
                                s,
                                _ => { },
                                () => new TransportReloadResult(usbStatus),
                                () => new TransportReloadResult(btStatus)));
                        return Task.FromResult(exitCode);
                    }).GetAwaiter().GetResult();

                Assert(capturedPath != null && !File.Exists(capturedPath), "Helper must delete payload file");
                AssertEqual(decoded.SettingsSaved, true, $"Saved preserved for ({usbStatus}, {btStatus})");
                AssertEqual(decoded.Usb.Status, usbStatus, $"USB status round-trip ({usbStatus}, {btStatus})");
                AssertEqual(decoded.Bluetooth.Status, btStatus, $"BT status round-trip ({usbStatus}, {btStatus})");

                ApplyOutcome expectedOutcome = (usbStatus == TransportReloadStatus.Failed || btStatus == TransportReloadStatus.Failed)
                    ? ApplyOutcome.PartialSuccess
                    : ApplyOutcome.Succeeded;
                AssertEqual(decoded.Outcome, expectedOutcome, $"Outcome for ({usbStatus}, {btStatus})");
            }
        }
    }

    private static void VerifyUsbPipeReloadResponsesAndTimeout()
    {
        // StatusOk -> Succeeded
        using (ResponsePipeStream okStream = new ResponsePipeStream(new byte[] { 0x00, 0x00 }))
        {
            TransportReloadResult res = UsbDevice.ReloadSettingsFromStream(okStream, TimeSpan.FromSeconds(1));
            AssertEqual(res.Status, TransportReloadStatus.Succeeded, "USB StatusOk");
            AssertEqual(okStream.LastCommandWritten, (byte)0x00, "USB CmdReloadSettings written");
        }

        // StatusFail -> Failed
        using (ResponsePipeStream failStream = new ResponsePipeStream(new byte[] { 0xFF, 0x00 }))
        {
            TransportReloadResult res = UsbDevice.ReloadSettingsFromStream(failStream, TimeSpan.FromSeconds(1));
            AssertEqual(res.Status, TransportReloadStatus.Failed, "USB StatusFail");
        }

        // StatusUnknown -> Failed
        using (ResponsePipeStream unknownStream = new ResponsePipeStream(new byte[] { 0xFE, 0x00 }))
        {
            TransportReloadResult res = UsbDevice.ReloadSettingsFromStream(unknownStream, TimeSpan.FromSeconds(1));
            AssertEqual(res.Status, TransportReloadStatus.Failed, "USB StatusUnknown");
        }

        // Closed pipe -> Failed
        using (ResponsePipeStream eofStream = new ResponsePipeStream(Array.Empty<byte>()))
        {
            TransportReloadResult res = UsbDevice.ReloadSettingsFromStream(eofStream, TimeSpan.FromSeconds(1));
            AssertEqual(res.Status, TransportReloadStatus.Failed, "USB EOF");
        }

        // Hung pipe.Read that honors cancellation/dispose -> bounded Failed(ERROR_TIMEOUT)
        using (HungReadStream hungCancelable = new HungReadStream(ignoreCancellation: false))
        {
            Stopwatch sw = Stopwatch.StartNew();
            TransportReloadResult res = UsbDevice.ReloadSettingsFromStream(hungCancelable, TimeSpan.FromMilliseconds(120));
            sw.Stop();
            AssertEqual(res.Status, TransportReloadStatus.Failed, "USB hung pipe status");
            AssertEqual(res.ErrorCode, 1460, "USB hung pipe ERROR_TIMEOUT");
            Assert(sw.Elapsed < TimeSpan.FromSeconds(2), $"USB hung pipe should return promptly, took {sw.ElapsedMilliseconds}ms");
            Assert(hungCancelable.WasDisposed, "USB timeout should dispose stream to cancel pending I/O");
        }

        // Hung pipe.Read that ignores CancellationToken -> still bounded by WaitAsync
        using (HungReadStream hungUncancelable = new HungReadStream(ignoreCancellation: true))
        {
            Stopwatch sw = Stopwatch.StartNew();
            TransportReloadResult res = UsbDevice.ReloadSettingsFromStream(hungUncancelable, TimeSpan.FromMilliseconds(120));
            sw.Stop();
            AssertEqual(res.Status, TransportReloadStatus.Failed, "USB uncancelable hung pipe status");
            AssertEqual(res.ErrorCode, 1460, "USB uncancelable hung pipe ERROR_TIMEOUT");
            Assert(sw.Elapsed < TimeSpan.FromSeconds(2), $"USB uncancelable hung pipe should return promptly, took {sw.ElapsedMilliseconds}ms");
        }

        // Connect exception classification
        AssertEqual(UsbDevice.ClassifyConnectException(new TimeoutException()).Status, TransportReloadStatus.NotPresent, "Connect TimeoutException");
        AssertEqual(UsbDevice.ClassifyConnectException(new FileNotFoundException()).Status, TransportReloadStatus.NotPresent, "Connect FileNotFoundException");
        AssertEqual(UsbDevice.ClassifyConnectException(new UnauthorizedAccessException()).Status, TransportReloadStatus.Failed, "Connect UnauthorizedAccessException");
    }

    private static void VerifyBluetoothOverlappedIoctlAndTimeout()
    {
        int baselineAllocations = BtDevice.ActiveOverlappedAllocations;
        int baselineEventRefs = BtDevice.ActiveEventHandleReferences;

        // Absent device (ERROR_FILE_NOT_FOUND / ERROR_PATH_NOT_FOUND) -> NotPresent
        FakeBtTransport notFound = new FakeBtTransport { OpenSuccess = false, OpenError = 2 };
        AssertEqual(
            BtDevice.SendIoctlWithResult(BtDevice.IOCTL_RELOAD_SETTINGS, TimeSpan.FromMilliseconds(200), notFound).Status,
            TransportReloadStatus.NotPresent,
            "BT ERROR_FILE_NOT_FOUND");

        FakeBtTransport pathNotFound = new FakeBtTransport { OpenSuccess = false, OpenError = 3 };
        AssertEqual(
            BtDevice.SendIoctlWithResult(BtDevice.IOCTL_RELOAD_SETTINGS, TimeSpan.FromMilliseconds(200), pathNotFound).Status,
            TransportReloadStatus.NotPresent,
            "BT ERROR_PATH_NOT_FOUND");

        // Access denied -> Failed(5)
        FakeBtTransport denied = new FakeBtTransport { OpenSuccess = false, OpenError = 5 };
        TransportReloadResult deniedRes = BtDevice.SendIoctlWithResult(BtDevice.IOCTL_RELOAD_SETTINGS, TimeSpan.FromMilliseconds(200), denied);
        AssertEqual(deniedRes.Status, TransportReloadStatus.Failed, "BT ERROR_ACCESS_DENIED status");
        AssertEqual(deniedRes.ErrorCode, 5, "BT ERROR_ACCESS_DENIED code");

        // Synchronous completion -> Succeeded
        FakeBtTransport syncOk = new FakeBtTransport { StartIoctlSuccess = true };
        AssertEqual(
            BtDevice.SendIoctlWithResult(BtDevice.IOCTL_RELOAD_SETTINGS, TimeSpan.FromMilliseconds(200), syncOk).Status,
            TransportReloadStatus.Succeeded,
            "BT sync success");

        // Immediate rejection -> Failed(31)
        FakeBtTransport syncFail = new FakeBtTransport { StartIoctlSuccess = false, StartIoctlError = 31 };
        TransportReloadResult syncFailRes = BtDevice.SendIoctlWithResult(BtDevice.IOCTL_RELOAD_SETTINGS, TimeSpan.FromMilliseconds(200), syncFail);
        AssertEqual(syncFailRes.Status, TransportReloadStatus.Failed, "BT sync fail status");
        AssertEqual(syncFailRes.ErrorCode, 31, "BT sync fail code");

        // ERROR_IO_PENDING completing before deadline -> Succeeded
        FakeBtTransport pendingOk = new FakeBtTransport
        {
            StartIoctlSuccess = false,
            StartIoctlError = BtDevice.ERROR_IO_PENDING,
            WaitCompletes = true,
            OverlappedResultSuccess = true
        };
        AssertEqual(
            BtDevice.SendIoctlWithResult(BtDevice.IOCTL_RELOAD_SETTINGS, TimeSpan.FromMilliseconds(200), pendingOk).Status,
            TransportReloadStatus.Succeeded,
            "BT pending -> succeeded");
        AssertEqual(pendingOk.CancelCalls, 0, "BT pending -> succeeded must not cancel");

        // ERROR_IO_PENDING completing with driver error -> Failed(1167)
        FakeBtTransport pendingFail = new FakeBtTransport
        {
            StartIoctlSuccess = false,
            StartIoctlError = BtDevice.ERROR_IO_PENDING,
            WaitCompletes = true,
            OverlappedResultSuccess = false,
            OverlappedResultError = 1167
        };
        TransportReloadResult pendingFailRes = BtDevice.SendIoctlWithResult(BtDevice.IOCTL_RELOAD_SETTINGS, TimeSpan.FromMilliseconds(200), pendingFail);
        AssertEqual(pendingFailRes.Status, TransportReloadStatus.Failed, "BT pending -> failed status");
        AssertEqual(pendingFailRes.ErrorCode, 1167, "BT pending -> failed code");

        // ERROR_IO_PENDING timing out -> calls CancelIo and returns Failed(ERROR_TIMEOUT)
        FakeBtTransport pendingTimeout = new FakeBtTransport
        {
            StartIoctlSuccess = false,
            StartIoctlError = BtDevice.ERROR_IO_PENDING,
            WaitCompletes = false,
            CancelWaitCompletes = true
        };
        TransportReloadResult timeoutRes = BtDevice.SendIoctlWithResult(BtDevice.IOCTL_RELOAD_SETTINGS, TimeSpan.FromMilliseconds(100), pendingTimeout);
        AssertEqual(timeoutRes.Status, TransportReloadStatus.Failed, "BT timeout status");
        AssertEqual(timeoutRes.ErrorCode, BtDevice.ERROR_TIMEOUT, "BT timeout ERROR_TIMEOUT");
        AssertEqual(pendingTimeout.CancelCalls, 1, "BT timeout must call CancelIoEx");
        Assert(pendingTimeout.HandleDisposed, "BT timeout must close device handle");

        // Normal and cancel-within-grace-period paths must immediately return allocations and handle refs to baseline
        AssertEqual(BtDevice.ActiveOverlappedAllocations, baselineAllocations, "BT normal/cancel paths overlapped allocations baseline");
        AssertEqual(BtDevice.ActiveEventHandleReferences, baselineEventRefs, "BT normal/cancel paths event handle refs baseline");

        // ERROR_IO_PENDING where driver ignores CancelIo during grace period -> returns Failed(ERROR_TIMEOUT),
        // keeps resources alive until late completion, then cleans up exactly once back to baseline
        FakeBtTransport stuckDriver = new FakeBtTransport
        {
            StartIoctlSuccess = false,
            StartIoctlError = BtDevice.ERROR_IO_PENDING,
            WaitCompletes = false,
            CancelWaitCompletes = false
        };
        TransportReloadResult stuckRes = BtDevice.SendIoctlWithResult(
            BtDevice.IOCTL_RELOAD_SETTINGS,
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(40),
            stuckDriver);
        AssertEqual(stuckRes.Status, TransportReloadStatus.Failed, "BT stuck driver status");
        AssertEqual(stuckRes.ErrorCode, BtDevice.ERROR_TIMEOUT, "BT stuck driver ERROR_TIMEOUT");
        AssertEqual(stuckDriver.CancelCalls, 1, "BT stuck driver calls CancelIoEx");
        AssertEqual(BtDevice.ActiveOverlappedAllocations, baselineAllocations + 1, "BT stuck driver retains overlapped allocation while pending");
        AssertEqual(BtDevice.ActiveEventHandleReferences, baselineEventRefs + 1, "BT stuck driver retains event handle ref while pending");
        Assert(stuckDriver.CapturedSafeWaitHandle != null && !stuckDriver.CapturedSafeWaitHandle.IsClosed, "BT stuck driver event handle stays open while pending");

        // Simulate late completion after caller returned
        Assert(stuckDriver.CapturedWaitEvent != null, "BT stuck driver must capture wait event");
        stuckDriver.CapturedWaitEvent!.Set();

        Assert(
            WaitUntil(() =>
                BtDevice.ActiveOverlappedAllocations == baselineAllocations
                && BtDevice.ActiveEventHandleReferences == baselineEventRefs
                && stuckDriver.CapturedSafeWaitHandle!.IsClosed,
                TimeSpan.FromSeconds(2)),
            "BT stuck driver late completion must return overlapped allocations, handle refs, and SafeWaitHandle to baseline");
    }

    private static void VerifyBluetoothDelayedCompletionBeyondCancelGracePeriod()
    {
        int baselineAllocations = BtDevice.ActiveOverlappedAllocations;
        int baselineEventRefs = BtDevice.ActiveEventHandleReferences;

        // 1. Real timed delayed completion strictly beyond timeout + cancellation grace period
        using ManualResetEvent releaseLateCompletion = new ManualResetEvent(false);
        DelayedCompletionBtTransport delayedTransport = new DelayedCompletionBtTransport(releaseLateCompletion);

        Stopwatch sw = Stopwatch.StartNew();
        TransportReloadResult res = BtDevice.SendIoctlWithResult(
            BtDevice.IOCTL_RELOAD_SETTINGS,
            TimeSpan.FromMilliseconds(60),
            TimeSpan.FromMilliseconds(50),
            delayedTransport);
        sw.Stop();

        AssertEqual(res.Status, TransportReloadStatus.Failed, "BT delayed completion timeout status");
        AssertEqual(res.ErrorCode, BtDevice.ERROR_TIMEOUT, "BT delayed completion ERROR_TIMEOUT");
        AssertEqual(delayedTransport.CancelCalls, 1, "BT delayed completion must invoke CancelIoEx");
        Assert(delayedTransport.HandleDisposed, "BT delayed completion must close device handle");
        Assert(sw.Elapsed < TimeSpan.FromSeconds(2), $"BT delayed completion must return after grace period, took {sw.ElapsedMilliseconds}ms");

        // While the driver has still not completed the IRP beyond the cancellation grace period,
        // the OVERLAPPED allocation and event DangerousAddRef must remain live.
        AssertEqual(BtDevice.ActiveOverlappedAllocations, baselineAllocations + 1, "Delayed completion keeps unmanaged OVERLAPPED allocated while in flight");
        AssertEqual(BtDevice.ActiveEventHandleReferences, baselineEventRefs + 1, "Delayed completion keeps event DangerousAddRef active while in flight");
        Assert(delayedTransport.CapturedSafeWaitHandle != null && !delayedTransport.CapturedSafeWaitHandle.IsClosed, "Delayed completion keeps event SafeWaitHandle open while in flight");

        // Wait past an additional delay beyond the grace period, then signal late completion.
        Thread.Sleep(80);
        AssertEqual(BtDevice.ActiveOverlappedAllocations, baselineAllocations + 1, "Overlapped allocation must remain live until event is signaled");
        AssertEqual(BtDevice.ActiveEventHandleReferences, baselineEventRefs + 1, "Event handle ref must remain live until event is signaled");

        releaseLateCompletion.Set();
        Assert(delayedTransport.WaitForLateSignalCompleted(TimeSpan.FromSeconds(2)), "Background late-completion signaler should finish");

        Assert(
            WaitUntil(() =>
                BtDevice.ActiveOverlappedAllocations == baselineAllocations
                && BtDevice.ActiveEventHandleReferences == baselineEventRefs
                && delayedTransport.CapturedSafeWaitHandle!.IsClosed,
                TimeSpan.FromSeconds(2)),
            $"Delayed completion beyond grace period must return allocations ({BtDevice.ActiveOverlappedAllocations} vs {baselineAllocations}), handle refs ({BtDevice.ActiveEventHandleReferences} vs {baselineEventRefs}), and SafeWaitHandle.IsClosed ({delayedTransport.CapturedSafeWaitHandle!.IsClosed}) to baseline");

        // 2. Race boundary: event signaled right as cancel grace wait returns false (before RegisterWaitForSingleObject)
        FakeBtTransport signalAtHandoff = new FakeBtTransport
        {
            StartIoctlSuccess = false,
            StartIoctlError = BtDevice.ERROR_IO_PENDING,
            WaitCompletes = false,
            CancelWaitCompletes = false,
            SignalEventOnCancelTimeout = true
        };
        TransportReloadResult raceRes = BtDevice.SendIoctlWithResult(
            BtDevice.IOCTL_RELOAD_SETTINGS,
            TimeSpan.FromMilliseconds(40),
            TimeSpan.FromMilliseconds(30),
            signalAtHandoff);
        AssertEqual(raceRes.Status, TransportReloadStatus.Failed, "BT handoff-race timeout status");
        AssertEqual(raceRes.ErrorCode, BtDevice.ERROR_TIMEOUT, "BT handoff-race ERROR_TIMEOUT");
        Assert(
            WaitUntil(() =>
                BtDevice.ActiveOverlappedAllocations == baselineAllocations
                && BtDevice.ActiveEventHandleReferences == baselineEventRefs
                && signalAtHandoff.CapturedSafeWaitHandle != null
                && signalAtHandoff.CapturedSafeWaitHandle.IsClosed,
                TimeSpan.FromSeconds(2)),
            "BT handoff-race late completion must clean up exactly once back to baseline");

        // 3. Repeated delayed completions prove strictly exactly-once cleanup (no leaks, no double-free/underflow)
        List<SafeWaitHandle> handles = new List<SafeWaitHandle>();
        for (int i = 0; i < 8; i++)
        {
            using ManualResetEvent gate = new ManualResetEvent(false);
            DelayedCompletionBtTransport iterTransport = new DelayedCompletionBtTransport(gate);
            TransportReloadResult iterRes = BtDevice.SendIoctlWithResult(
                BtDevice.IOCTL_RELOAD_SETTINGS,
                TimeSpan.FromMilliseconds(20),
                TimeSpan.FromMilliseconds(20),
                iterTransport);
            AssertEqual(iterRes.Status, TransportReloadStatus.Failed, $"BT repeated delayed completion {i} status");
            AssertEqual(iterRes.ErrorCode, BtDevice.ERROR_TIMEOUT, $"BT repeated delayed completion {i} ERROR_TIMEOUT");
            Assert(iterTransport.CapturedSafeWaitHandle != null, $"BT repeated delayed completion {i} captured handle");
            handles.Add(iterTransport.CapturedSafeWaitHandle!);
            gate.Set();
            Assert(iterTransport.WaitForLateSignalCompleted(TimeSpan.FromSeconds(2)), $"BT repeated delayed completion {i} signaler finished");
        }

        Assert(
            WaitUntil(() =>
                BtDevice.ActiveOverlappedAllocations == baselineAllocations
                && BtDevice.ActiveEventHandleReferences == baselineEventRefs
                && handles.TrueForAll(h => h.IsClosed),
                TimeSpan.FromSeconds(2)),
            $"Repeated delayed completions must return allocations ({BtDevice.ActiveOverlappedAllocations} vs {baselineAllocations}), handle refs ({BtDevice.ActiveEventHandleReferences} vs {baselineEventRefs}), and all SafeWaitHandles to baseline");
    }

    private static bool WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (condition())
                return true;
            Thread.Sleep(5);
        }

        return condition();
    }

    private static void VerifyElevatedHelperWithOneSidedReloadTimeouts()
    {
        TrackpadSettings settings = CreateValidSettings();

        // 1. Save succeeds + USB pipe hangs (times out) + BT succeeds -> saved result reaches user as PartialSuccess("USB")
        ApplyResult usbTimedOutResult = ElevationHelper.ApplySettingsElevatedAsync(
            settings,
            tempPath => Task.FromResult(ElevationHelper.RunElevatedApply(
                tempPath,
                () => true,
                s => ElevationHelper.ApplySettingsInProcess(
                    s,
                    _ => { },
                    () =>
                    {
                        using HungReadStream hungUsb = new HungReadStream(ignoreCancellation: false);
                        return UsbDevice.ReloadSettingsFromStream(hungUsb, TimeSpan.FromMilliseconds(100));
                    },
                    () => TransportReloadResult.Succeeded())))).GetAwaiter().GetResult();

        AssertEqual(usbTimedOutResult.SettingsSaved, true, "USB timeout still reports SettingsSaved");
        AssertEqual(usbTimedOutResult.Outcome, ApplyOutcome.PartialSuccess, "USB timeout reports PartialSuccess");
        AssertEqual(usbTimedOutResult.Usb.Status, TransportReloadStatus.Failed, "USB timeout marks USB Failed");
        AssertEqual(usbTimedOutResult.Bluetooth.Status, TransportReloadStatus.Succeeded, "USB timeout preserves BT Succeeded");
        AssertEqual(usbTimedOutResult.GetFailedTransportsDisplay(), "USB", "USB timeout display");

        // 2. Save succeeds + USB succeeds + BT DeviceIoControl hangs (times out) -> saved result reaches user as PartialSuccess("Bluetooth")
        ApplyResult btTimedOutResult = ElevationHelper.ApplySettingsElevatedAsync(
            settings,
            tempPath => Task.FromResult(ElevationHelper.RunElevatedApply(
                tempPath,
                () => true,
                s => ElevationHelper.ApplySettingsInProcess(
                    s,
                    _ => { },
                    () => TransportReloadResult.Succeeded(),
                    () =>
                    {
                        FakeBtTransport hungBt = new FakeBtTransport
                        {
                            StartIoctlSuccess = false,
                            StartIoctlError = BtDevice.ERROR_IO_PENDING,
                            WaitCompletes = false,
                            CancelWaitCompletes = true
                        };
                        return BtDevice.SendIoctlWithResult(BtDevice.IOCTL_RELOAD_SETTINGS, TimeSpan.FromMilliseconds(100), hungBt);
                    })))).GetAwaiter().GetResult();

        AssertEqual(btTimedOutResult.SettingsSaved, true, "BT timeout still reports SettingsSaved");
        AssertEqual(btTimedOutResult.Outcome, ApplyOutcome.PartialSuccess, "BT timeout reports PartialSuccess");
        AssertEqual(btTimedOutResult.Usb.Status, TransportReloadStatus.Succeeded, "BT timeout preserves USB Succeeded");
        AssertEqual(btTimedOutResult.Bluetooth.Status, TransportReloadStatus.Failed, "BT timeout marks BT Failed");
        AssertEqual(btTimedOutResult.GetFailedTransportsDisplay(), "Bluetooth", "BT timeout display");

        // 3. Save succeeds + BOTH USB and BT time out -> bounded completion with PartialSuccess("USB, Bluetooth")
        Stopwatch sw = Stopwatch.StartNew();
        ApplyResult bothTimedOutResult = ElevationHelper.ApplySettingsElevatedAsync(
            settings,
            tempPath => Task.FromResult(ElevationHelper.RunElevatedApply(
                tempPath,
                () => true,
                s => ElevationHelper.ApplySettingsInProcess(
                    s,
                    _ => { },
                    () =>
                    {
                        using HungReadStream hungUsb = new HungReadStream(ignoreCancellation: false);
                        return UsbDevice.ReloadSettingsFromStream(hungUsb, TimeSpan.FromMilliseconds(100));
                    },
                    () =>
                    {
                        FakeBtTransport hungBt = new FakeBtTransport
                        {
                            StartIoctlSuccess = false,
                            StartIoctlError = BtDevice.ERROR_IO_PENDING,
                            WaitCompletes = false,
                            CancelWaitCompletes = true
                        };
                        return BtDevice.SendIoctlWithResult(BtDevice.IOCTL_RELOAD_SETTINGS, TimeSpan.FromMilliseconds(100), hungBt);
                    })))).GetAwaiter().GetResult();
        sw.Stop();

        AssertEqual(bothTimedOutResult.SettingsSaved, true, "Both timed out still reports SettingsSaved");
        AssertEqual(bothTimedOutResult.Outcome, ApplyOutcome.PartialSuccess, "Both timed out reports PartialSuccess");
        AssertEqual(bothTimedOutResult.GetFailedTransportsDisplay(), "USB, Bluetooth", "Both timed out display");
        Assert(sw.Elapsed < TimeSpan.FromSeconds(2), $"Both reload timeouts should complete promptly, took {sw.ElapsedMilliseconds}ms");
    }

    private static void VerifyElevatedProcessOuterTimeout()
    {
        string? capturedPath = null;
        TaskCompletionSource<int> hungProcess = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        Stopwatch sw = Stopwatch.StartNew();
        ApplyResult result = ElevationHelper.ApplySettingsElevatedAsync(
            CreateValidSettings(),
            tempPath =>
            {
                capturedPath = tempPath;
                return hungProcess.Task;
            },
            TimeSpan.FromMilliseconds(120)).GetAwaiter().GetResult();
        sw.Stop();

        AssertEqual(result.Outcome, ApplyOutcome.Failed, "Outer process timeout outcome");
        AssertEqual(result.SettingsSaved, false, "Outer process timeout SettingsSaved");
        Assert(sw.Elapsed < TimeSpan.FromSeconds(2), $"Outer process timeout should return promptly, took {sw.ElapsedMilliseconds}ms");
        Assert(capturedPath != null && !File.Exists(capturedPath), "Outer process timeout must delete temp payload file");
    }

    private sealed class ResponsePipeStream : Stream
    {
        private readonly byte[] _response;
        private int _readOffset;

        public byte? LastCommandWritten { get; private set; }

        public ResponsePipeStream(byte[] response)
        {
            _response = response;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count)
        {
            int remaining = _response.Length - _readOffset;
            if (remaining <= 0)
                return 0;

            int toCopy = Math.Min(count, remaining);
            Array.Copy(_response, _readOffset, buffer, offset, toCopy);
            _readOffset += toCopy;
            return toCopy;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return Task.FromResult(Read(buffer, offset, count));
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count > 0)
                LastCommandWritten = buffer[offset];
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class HungReadStream : Stream
    {
        private readonly bool _ignoreCancellation;
        private readonly TaskCompletionSource<int> _neverCompletes = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool WasDisposed { get; private set; }

        public HungReadStream(bool ignoreCancellation)
        {
            _ignoreCancellation = ignoreCancellation;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Write(byte[] buffer, int offset, int count) { }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_ignoreCancellation)
                return _neverCompletes.Task;

            return Task.Delay(Timeout.Infinite, cancellationToken).ContinueWith<int>(_ => 0, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class FakeBtTransport : BtDevice.IBtOverlappedIoctlTransport
    {
        private sealed class FakeHandle : IDisposable
        {
            private readonly FakeBtTransport _owner;
            public FakeHandle(FakeBtTransport owner) => _owner = owner;
            public void Dispose() => _owner.HandleDisposed = true;
        }

        private int _waitCalls;

        public bool OpenSuccess { get; set; } = true;
        public int OpenError { get; set; }
        public bool StartIoctlSuccess { get; set; }
        public int StartIoctlError { get; set; }
        public bool WaitCompletes { get; set; }
        public bool CancelWaitCompletes { get; set; } = true;
        public bool SignalEventOnCancelTimeout { get; set; }
        public bool OverlappedResultSuccess { get; set; }
        public int OverlappedResultError { get; set; }
        public int CancelCalls { get; private set; }
        public bool HandleDisposed { get; private set; }
        public ManualResetEvent? CapturedWaitEvent { get; private set; }
        public SafeWaitHandle? CapturedSafeWaitHandle { get; private set; }

        public bool TryOpen(out IDisposable? handle, out int openError)
        {
            if (!OpenSuccess)
            {
                handle = null;
                openError = OpenError;
                return false;
            }

            handle = new FakeHandle(this);
            openError = 0;
            return true;
        }

        public bool TryStartIoctl(IDisposable handle, uint code, IntPtr overlapped, out int ioctlError)
        {
            Assert(overlapped != IntPtr.Zero, "Overlapped pointer must be allocated");
            ioctlError = StartIoctlError;
            return StartIoctlSuccess;
        }

        public bool WaitForCompletion(WaitHandle waitHandle, TimeSpan timeout)
        {
            if (CapturedWaitEvent == null && waitHandle is ManualResetEvent mre)
            {
                CapturedWaitEvent = mre;
                CapturedSafeWaitHandle = mre.SafeWaitHandle;
            }

            _waitCalls++;
            if (_waitCalls == 1)
                return WaitCompletes;

            if (!CancelWaitCompletes && SignalEventOnCancelTimeout && CapturedWaitEvent != null)
                CapturedWaitEvent.Set();

            return CancelWaitCompletes;
        }

        public bool TryGetOverlappedResult(IDisposable handle, IntPtr overlapped, out int resultError)
        {
            resultError = OverlappedResultError;
            return OverlappedResultSuccess;
        }

        public void CancelIo(IDisposable handle, IntPtr overlapped)
        {
            CancelCalls++;
        }
    }

    private sealed class DelayedCompletionBtTransport : BtDevice.IBtOverlappedIoctlTransport
    {
        private sealed class FakeHandle : IDisposable
        {
            private readonly DelayedCompletionBtTransport _owner;
            public FakeHandle(DelayedCompletionBtTransport owner) => _owner = owner;
            public void Dispose() => _owner.HandleDisposed = true;
        }

        private readonly ManualResetEvent _releaseLateCompletion;
        private Task? _lateSignalTask;
        private ManualResetEvent? _capturedEvent;

        public int CancelCalls { get; private set; }
        public bool HandleDisposed { get; private set; }
        public SafeWaitHandle? CapturedSafeWaitHandle { get; private set; }

        public DelayedCompletionBtTransport(ManualResetEvent releaseLateCompletion)
        {
            _releaseLateCompletion = releaseLateCompletion;
        }

        public bool TryOpen(out IDisposable? handle, out int openError)
        {
            handle = new FakeHandle(this);
            openError = 0;
            return true;
        }

        public bool TryStartIoctl(IDisposable handle, uint code, IntPtr overlapped, out int ioctlError)
        {
            Assert(overlapped != IntPtr.Zero, "Overlapped pointer must be allocated");
            ioctlError = BtDevice.ERROR_IO_PENDING;
            return false;
        }

        public bool WaitForCompletion(WaitHandle waitHandle, TimeSpan timeout)
        {
            if (_capturedEvent == null && waitHandle is ManualResetEvent mre)
            {
                _capturedEvent = mre;
                CapturedSafeWaitHandle = mre.SafeWaitHandle;
                _lateSignalTask = Task.Run(() =>
                {
                    _releaseLateCompletion.WaitOne();
                    mre.Set();
                });
            }

            return waitHandle.WaitOne(timeout);
        }

        public bool TryGetOverlappedResult(IDisposable handle, IntPtr overlapped, out int resultError)
        {
            resultError = 0;
            return true;
        }

        public void CancelIo(IDisposable handle, IntPtr overlapped)
        {
            CancelCalls++;
        }

        public bool WaitForLateSignalCompleted(TimeSpan timeout)
        {
            return _lateSignalTask == null || _lateSignalTask.Wait(timeout);
        }
    }
}
