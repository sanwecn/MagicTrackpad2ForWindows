using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.Shared;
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

        VerifyAsyncApplyInProcessWithDeviceIpcClient();
        Pass("Elevation.AsyncApplyInProcessWithDeviceIpcClient", ref passed);

        VerifyElevatedHelperExitCodeRoundTripAndOneSidedFailures();
        Pass("Elevation.ElevatedHelperExitCodeRoundTripAndOneSidedFailures", ref passed);

        VerifyTransportReloadMappingAndBatteryAccessDenied();
        Pass("Reload.TransportMappingAndBatteryAccessDenied", ref passed);

        VerifyReadOnlyBatteryEndpointsAndFallback();
        Pass("Reload.ReadOnlyBatteryEndpointsAndFallback", ref passed);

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

    private static void VerifyAsyncApplyInProcessWithDeviceIpcClient()
    {
        TrackpadSettings settings = CreateValidSettings();

        ApplyResult disconnectedUsbOkBt = ElevationHelper.ApplySettingsInProcessAsync(
            settings,
            (_, _) => Task.CompletedTask,
            _ => Task.FromResult(new DeviceReloadResult(false, true, DeviceIpcFailureKind.Disconnected, DeviceIpcFailureKind.None)))
            .GetAwaiter().GetResult();
        AssertEqual(disconnectedUsbOkBt.Outcome, ApplyOutcome.Succeeded, "Async disconnected USB + ok BT is Succeeded");
        AssertEqual(disconnectedUsbOkBt.Usb.Status, TransportReloadStatus.NotPresent, "Disconnected USB maps to NotPresent");
        AssertEqual(disconnectedUsbOkBt.Bluetooth.Status, TransportReloadStatus.Succeeded, "Ok BT maps to Succeeded");

        ApplyResult timedOutBt = ElevationHelper.ApplySettingsInProcessAsync(
            settings,
            (_, _) => Task.CompletedTask,
            _ => Task.FromResult(new DeviceReloadResult(true, false, DeviceIpcFailureKind.None, DeviceIpcFailureKind.TimedOut)))
            .GetAwaiter().GetResult();
        AssertEqual(timedOutBt.Outcome, ApplyOutcome.PartialSuccess, "Async timed out BT is PartialSuccess");
        AssertEqual(timedOutBt.SettingsSaved, true, "Async timed out BT keeps SettingsSaved");
        AssertEqual(timedOutBt.GetFailedTransportsDisplay(), "Bluetooth", "Async timed out BT display");

        ApplyResult deviceErrorUsb = ElevationHelper.ApplySettingsInProcessAsync(
            settings,
            (_, _) => Task.CompletedTask,
            _ => Task.FromResult(new DeviceReloadResult(false, false, DeviceIpcFailureKind.DeviceError, DeviceIpcFailureKind.Disconnected)))
            .GetAwaiter().GetResult();
        AssertEqual(deviceErrorUsb.Outcome, ApplyOutcome.PartialSuccess, "Async device error USB is PartialSuccess");
        AssertEqual(deviceErrorUsb.GetFailedTransportsDisplay(), "USB", "Async device error USB display");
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

    private static void VerifyTransportReloadMappingAndBatteryAccessDenied()
    {
        AssertEqual(TransportReloadResult.FromIpc(true, DeviceIpcFailureKind.None).Status, TransportReloadStatus.Succeeded, "FromIpc Succeeded");
        AssertEqual(TransportReloadResult.FromIpc(false, DeviceIpcFailureKind.Disconnected).Status, TransportReloadStatus.NotPresent, "FromIpc Disconnected");
        TransportReloadResult timedOut = TransportReloadResult.FromIpc(false, DeviceIpcFailureKind.TimedOut);
        AssertEqual(timedOut.Status, TransportReloadStatus.Failed, "FromIpc TimedOut status");
        AssertEqual(timedOut.ErrorCode, 1460, "FromIpc TimedOut error code");
        AssertEqual(TransportReloadResult.FromIpc(false, DeviceIpcFailureKind.DeviceError).Status, TransportReloadStatus.Failed, "FromIpc DeviceError");

        // Bluetooth ERROR_ACCESS_DENIED + USB absent -> BluetoothAccessDenied == true, Success == false
        DeviceIpcClient deniedNoUsb = new DeviceIpcClient(
            new FakeUsbTransport(new UsbPipeResult(false, 0u, "Not found", DeviceIpcFailureKind.Disconnected)),
            new FakeBluetoothTransport(new IoctlResult(false, 0u, IoctlResult.ErrorAccessDenied, true)));
        BatteryQueryResult deniedNoUsbRes = deniedNoUsb.GetBatteryAsync().GetAwaiter().GetResult();
        AssertEqual(deniedNoUsbRes.Success, false, "BT denied + USB absent Success");
        AssertEqual(deniedNoUsbRes.BluetoothAccessDenied, true, "BT denied + USB absent BluetoothAccessDenied");

        // Bluetooth ERROR_ACCESS_DENIED + USB succeeds -> BluetoothAccessDenied == true, Success == true (USB)
        DeviceIpcClient deniedWithUsb = new DeviceIpcClient(
            new FakeUsbTransport(new UsbPipeResult(true, 88u, string.Empty, DeviceIpcFailureKind.None)),
            new FakeBluetoothTransport(new IoctlResult(false, 0u, IoctlResult.ErrorAccessDenied, true)));
        BatteryQueryResult deniedWithUsbRes = deniedWithUsb.GetBatteryAsync().GetAwaiter().GetResult();
        AssertEqual(deniedWithUsbRes.Success, true, "BT denied + USB ok Success");
        AssertEqual(deniedWithUsbRes.Source, DeviceBatterySource.Usb, "BT denied + USB ok Source");
        AssertEqual(deniedWithUsbRes.Level, 88u, "BT denied + USB ok Level");
        AssertEqual(deniedWithUsbRes.BluetoothAccessDenied, true, "BT denied + USB ok BluetoothAccessDenied");

        // Bluetooth succeeds -> BluetoothAccessDenied == false
        DeviceIpcClient btOk = new DeviceIpcClient(
            new FakeUsbTransport(new UsbPipeResult(false, 0u, "Not found", DeviceIpcFailureKind.Disconnected)),
            new FakeBluetoothTransport(new IoctlResult(true, 75u, 0, false)));
        BatteryQueryResult btOkRes = btOk.GetBatteryAsync().GetAwaiter().GetResult();
        AssertEqual(btOkRes.Success, true, "BT ok Success");
        AssertEqual(btOkRes.Source, DeviceBatterySource.Bluetooth, "BT ok Source");
        AssertEqual(btOkRes.BluetoothAccessDenied, false, "BT ok BluetoothAccessDenied");
    }

    private static void VerifyReadOnlyBatteryEndpointsAndFallback()
    {
        // 1. USB GetBatteryAsync prefers the read-only battery pipe when available.
        List<string> usbPrimaryPipes = new List<string>();
        UsbPipeClient usbPrimaryClient = new UsbPipeClient(
            new DeviceIpcOptions(),
            new RecordingConnector((pipeName, _, _) =>
            {
                usbPrimaryPipes.Add(pipeName);
                return Task.FromResult<Stream>(new ResponseStream(UsbPipeClient.StatusOk, 91));
            }));
        UsbPipeResult usbPrimary = usbPrimaryClient.GetBatteryAsync().GetAwaiter().GetResult();
        AssertEqual(usbPrimary.Success, true, "USB read-only battery success");
        AssertEqual(usbPrimary.Payload, 91u, "USB read-only battery level");
        AssertEqual(usbPrimaryPipes.Count, 1, "USB read-only battery single attempt");
        AssertEqual(usbPrimaryPipes[0], DeviceIpcOptions.DefaultBatteryPipeName, "USB read-only battery pipe name");

        // 2. USB GetBatteryAsync falls back to the control pipe on older drivers without the read-only pipe,
        // while ReloadSettingsAsync always targets the control pipe directly.
        List<string> usbFallbackPipes = new List<string>();
        UsbPipeClient usbFallbackClient = new UsbPipeClient(
            new DeviceIpcOptions(),
            new RecordingConnector((pipeName, _, _) =>
            {
                usbFallbackPipes.Add(pipeName);
                if (string.Equals(pipeName, DeviceIpcOptions.DefaultBatteryPipeName, StringComparison.OrdinalIgnoreCase))
                    throw new FileNotFoundException("Read-only battery pipe absent");
                return Task.FromResult<Stream>(new ResponseStream(UsbPipeClient.StatusOk, 73));
            }));
        UsbPipeResult usbFallback = usbFallbackClient.GetBatteryAsync().GetAwaiter().GetResult();
        AssertEqual(usbFallback.Success, true, "USB fallback battery success");
        AssertEqual(usbFallback.Payload, 73u, "USB fallback battery level");
        AssertEqual(usbFallbackPipes.Count, 2, "USB fallback battery attempts");
        AssertEqual(usbFallbackPipes[0], DeviceIpcOptions.DefaultBatteryPipeName, "USB fallback first pipe");
        AssertEqual(usbFallbackPipes[1], DeviceIpcOptions.DefaultPipeName, "USB fallback second pipe");

        usbFallbackPipes.Clear();
        UsbPipeResult usbReload = usbFallbackClient.ReloadSettingsAsync().GetAwaiter().GetResult();
        AssertEqual(usbReload.Success, true, "USB reload success");
        AssertEqual(usbFallbackPipes.Count, 1, "USB reload single attempt");
        AssertEqual(usbFallbackPipes[0], DeviceIpcOptions.DefaultPipeName, "USB reload uses control pipe");

        // 3. Bluetooth GetBatteryAsync prefers the read-only battery device when available.
        List<string> btPrimaryPaths = new List<string>();
        BluetoothDeviceClient btPrimaryClient = new BluetoothDeviceClient(
            new DeviceIpcOptions(),
            new RecordingBluetoothExecutor((path, code, _, _) =>
            {
                btPrimaryPaths.Add(path);
                AssertEqual(code, BluetoothDeviceClient.IOCTL_GET_BATTERY, "BT read-only battery IOCTL");
                return Task.FromResult(new IoctlResult(true, 84u, 0, false));
            }));
        IoctlResult btPrimary = btPrimaryClient.GetBatteryAsync().GetAwaiter().GetResult();
        AssertEqual(btPrimary.Success, true, "BT read-only battery success");
        AssertEqual(btPrimary.Value, 84u, "BT read-only battery level");
        AssertEqual(btPrimaryPaths.Count, 1, "BT read-only battery single attempt");
        AssertEqual(btPrimaryPaths[0], DeviceIpcOptions.DefaultBluetoothBatteryDevicePath, "BT read-only battery path");

        // 4. Bluetooth GetBatteryAsync falls back to the admin control device on older drivers,
        // propagating ERROR_ACCESS_DENIED into BatteryQueryResult.BluetoothAccessDenied,
        // while ReloadSettingsAsync always targets the admin control device directly.
        List<string> btFallbackPaths = new List<string>();
        BluetoothDeviceClient btFallbackClient = new BluetoothDeviceClient(
            new DeviceIpcOptions(),
            new RecordingBluetoothExecutor((path, _, _, _) =>
            {
                btFallbackPaths.Add(path);
                if (string.Equals(path, DeviceIpcOptions.DefaultBluetoothBatteryDevicePath, StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new IoctlResult(false, 0u, IoctlResult.ErrorFileNotFound, true));
                return Task.FromResult(new IoctlResult(false, 0u, IoctlResult.ErrorAccessDenied, true));
            }));
        DeviceIpcClient combinedFallback = new DeviceIpcClient(
            new FakeUsbTransport(new UsbPipeResult(false, 0u, "Not found", DeviceIpcFailureKind.Disconnected)),
            btFallbackClient);
        BatteryQueryResult combinedRes = combinedFallback.GetBatteryAsync().GetAwaiter().GetResult();
        AssertEqual(combinedRes.Success, false, "BT fallback denied overall Success");
        AssertEqual(combinedRes.BluetoothAccessDenied, true, "BT fallback denied propagates BluetoothAccessDenied");
        AssertEqual(btFallbackPaths.Count, 2, "BT fallback attempts");
        AssertEqual(btFallbackPaths[0], DeviceIpcOptions.DefaultBluetoothBatteryDevicePath, "BT fallback first path");
        AssertEqual(btFallbackPaths[1], DeviceIpcOptions.DefaultBluetoothDevicePath, "BT fallback second path");

        btFallbackPaths.Clear();
        IoctlResult btReload = btFallbackClient.ReloadSettingsAsync().GetAwaiter().GetResult();
        AssertEqual(btReload.Success, false, "BT reload denied returns failure");
        AssertEqual(btFallbackPaths.Count, 1, "BT reload single attempt");
        AssertEqual(btFallbackPaths[0], DeviceIpcOptions.DefaultBluetoothDevicePath, "BT reload uses control device");
    }

    private static void VerifyElevatedHelperWithOneSidedReloadTimeouts()
    {
        TrackpadSettings settings = CreateValidSettings();
        DeviceIpcOptions shortTimeoutOptions = new DeviceIpcOptions
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(100),
            ReadTimeout = TimeSpan.FromMilliseconds(100),
            BluetoothTimeout = TimeSpan.FromMilliseconds(100)
        };

        // 1. Save succeeds + USB pipe hangs (times out) + BT succeeds -> saved result reaches user as PartialSuccess("USB")
        DeviceIpcClient usbHungClient = new DeviceIpcClient(
            new UsbPipeClient(shortTimeoutOptions, new FakeConnector(() => new HungReadStream())),
            new FakeBluetoothTransport(new IoctlResult(true, 0u, 0, false)));

        ApplyResult usbTimedOutResult = ElevationHelper.ApplySettingsElevatedAsync(
            settings,
            tempPath => Task.FromResult(ElevationHelper.RunElevatedApply(
                tempPath,
                () => true,
                s => ElevationHelper.ApplySettingsInProcessAsync(
                    s,
                    (_, _) => Task.CompletedTask,
                    ct => usbHungClient.ReloadSettingsAsync(ct)).GetAwaiter().GetResult()))).GetAwaiter().GetResult();

        AssertEqual(usbTimedOutResult.SettingsSaved, true, "USB timeout still reports SettingsSaved");
        AssertEqual(usbTimedOutResult.Outcome, ApplyOutcome.PartialSuccess, "USB timeout reports PartialSuccess");
        AssertEqual(usbTimedOutResult.Usb.Status, TransportReloadStatus.Failed, "USB timeout marks USB Failed");
        AssertEqual(usbTimedOutResult.Bluetooth.Status, TransportReloadStatus.Succeeded, "USB timeout preserves BT Succeeded");
        AssertEqual(usbTimedOutResult.GetFailedTransportsDisplay(), "USB", "USB timeout display");

        // 2. Save succeeds + USB succeeds + BT DeviceIoControl hangs (times out) -> saved result reaches user as PartialSuccess("Bluetooth")
        DeviceIpcClient btHungClient = new DeviceIpcClient(
            new FakeUsbTransport(new UsbPipeResult(true, 0u, string.Empty, DeviceIpcFailureKind.None)),
            new BluetoothDeviceClient(shortTimeoutOptions, new HungBluetoothExecutor()));

        ApplyResult btTimedOutResult = ElevationHelper.ApplySettingsElevatedAsync(
            settings,
            tempPath => Task.FromResult(ElevationHelper.RunElevatedApply(
                tempPath,
                () => true,
                s => ElevationHelper.ApplySettingsInProcessAsync(
                    s,
                    (_, _) => Task.CompletedTask,
                    ct => btHungClient.ReloadSettingsAsync(ct)).GetAwaiter().GetResult()))).GetAwaiter().GetResult();

        AssertEqual(btTimedOutResult.SettingsSaved, true, "BT timeout still reports SettingsSaved");
        AssertEqual(btTimedOutResult.Outcome, ApplyOutcome.PartialSuccess, "BT timeout reports PartialSuccess");
        AssertEqual(btTimedOutResult.Usb.Status, TransportReloadStatus.Succeeded, "BT timeout preserves USB Succeeded");
        AssertEqual(btTimedOutResult.Bluetooth.Status, TransportReloadStatus.Failed, "BT timeout marks BT Failed");
        AssertEqual(btTimedOutResult.GetFailedTransportsDisplay(), "Bluetooth", "BT timeout display");

        // 3. Save succeeds + BOTH USB and BT time out -> bounded completion with PartialSuccess("USB, Bluetooth")
        DeviceIpcClient bothHungClient = new DeviceIpcClient(
            new UsbPipeClient(shortTimeoutOptions, new FakeConnector(() => new HungReadStream())),
            new BluetoothDeviceClient(shortTimeoutOptions, new HungBluetoothExecutor()));

        Stopwatch sw = Stopwatch.StartNew();
        ApplyResult bothTimedOutResult = ElevationHelper.ApplySettingsElevatedAsync(
            settings,
            tempPath => Task.FromResult(ElevationHelper.RunElevatedApply(
                tempPath,
                () => true,
                s => ElevationHelper.ApplySettingsInProcessAsync(
                    s,
                    (_, _) => Task.CompletedTask,
                    ct => bothHungClient.ReloadSettingsAsync(ct)).GetAwaiter().GetResult()))).GetAwaiter().GetResult();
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

    private sealed class FakeUsbTransport : IUsbDeviceTransport
    {
        private readonly UsbPipeResult _result;
        public FakeUsbTransport(UsbPipeResult result) => _result = result;
        public Task<UsbPipeResult> ReloadSettingsAsync(CancellationToken cancellationToken = default) => Task.FromResult(_result);
        public Task<UsbPipeResult> GetBatteryAsync(CancellationToken cancellationToken = default) => Task.FromResult(_result);
    }

    private sealed class FakeBluetoothTransport : IBluetoothDeviceTransport
    {
        private readonly IoctlResult _result;
        public FakeBluetoothTransport(IoctlResult result) => _result = result;
        public Task<IoctlResult> ReloadSettingsAsync(CancellationToken cancellationToken = default) => Task.FromResult(_result);
        public Task<IoctlResult> GetBatteryAsync(CancellationToken cancellationToken = default) => Task.FromResult(_result);
    }

    private sealed class FakeConnector : IUsbPipeConnector
    {
        private readonly Func<Stream> _factory;
        public FakeConnector(Func<Stream> factory) => _factory = factory;
        public Task<Stream> ConnectAsync(string pipeName, TimeSpan connectTimeout, CancellationToken cancellationToken)
            => Task.FromResult(_factory());
    }

    private sealed class RecordingConnector : IUsbPipeConnector
    {
        private readonly Func<string, TimeSpan, CancellationToken, Task<Stream>> _connect;
        public RecordingConnector(Func<string, TimeSpan, CancellationToken, Task<Stream>> connect) => _connect = connect;
        public Task<Stream> ConnectAsync(string pipeName, TimeSpan connectTimeout, CancellationToken cancellationToken)
            => _connect(pipeName, connectTimeout, cancellationToken);
    }

    private sealed class RecordingBluetoothExecutor : IBluetoothIoctlExecutor
    {
        private readonly Func<string, uint, bool, CancellationToken, Task<IoctlResult>> _execute;
        public RecordingBluetoothExecutor(Func<string, uint, bool, CancellationToken, Task<IoctlResult>> execute) => _execute = execute;
        public Task<IoctlResult> ExecuteAsync(string devicePath, uint controlCode, bool expectData, CancellationToken cancellationToken)
            => _execute(devicePath, controlCode, expectData, cancellationToken);
    }

    private sealed class ResponseStream : Stream
    {
        private readonly byte[] _response;
        private int _offset;
        public ResponseStream(byte status, byte payload) => _response = new[] { status, payload };
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _response.Length;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Write(byte[] buffer, int offset, int count) { }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count)
        {
            int toCopy = Math.Min(count, _response.Length - _offset);
            if (toCopy <= 0)
                return 0;
            Array.Copy(_response, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromResult(Read(buffer, offset, count));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class HungBluetoothExecutor : IBluetoothIoctlExecutor
    {
        public Task<IoctlResult> ExecuteAsync(string devicePath, uint controlCode, bool expectData, CancellationToken cancellationToken)
        {
            TaskCompletionSource<IoctlResult> tcs = new TaskCompletionSource<IoctlResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            return tcs.Task;
        }
    }

    private sealed class HungReadStream : Stream
    {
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
            return Task.Delay(Timeout.Infinite, cancellationToken).ContinueWith<int>(_ => 0, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
