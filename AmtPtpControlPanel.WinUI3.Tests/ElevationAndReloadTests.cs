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

        VerifyCrossAccountPayloadHandoffAndNoArbitraryFileDeletion();
        Pass("Elevation.CrossAccountPayloadHandoffAndNoArbitraryFileDeletion", ref passed);

        VerifyElevatedReloadOnlyAndRetryFeedback();
        Pass("Elevation.ElevatedReloadOnlyAndRetryFeedback", ref passed);

        VerifyTransportReloadMappingAndBatteryAccessDenied();
        Pass("Reload.TransportMappingAndBatteryAccessDenied", ref passed);

        VerifySettingsRoundTripWithoutUac();
        Pass("Elevation.SettingsRoundTripWithoutUac", ref passed);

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
        AllowNonAdminAccess = 1,
        ThreeFingerDrag = 1,
        ThreeFingerDragReleaseDelayMs = 450
    };

    private static void VerifyUacCancellation()
    {
        string? capturedPayload = null;
        ApplyResult result = ElevationHelper.ApplySettingsElevatedAsync(
            CreateValidSettings(),
            encodedPayload =>
            {
                capturedPayload = encodedPayload;
                Assert(!string.IsNullOrWhiteSpace(encodedPayload), "Encoded payload should be passed to elevated helper");
                throw new Win32Exception(1223, "The operation was canceled by the user.");
            }).GetAwaiter().GetResult();

        AssertEqual(result.Outcome, ApplyOutcome.Cancelled, "UAC cancel outcome");
        AssertEqual(result.SettingsSaved, false, "UAC cancel must not mark settings saved");
        AssertEqual(result.Usb.Status, TransportReloadStatus.NotAttempted, "UAC cancel USB not attempted");
        AssertEqual(result.Bluetooth.Status, TransportReloadStatus.NotAttempted, "UAC cancel BT not attempted");
        Assert(capturedPayload != null && !File.Exists(capturedPayload), "Inline payload must not create files on disk");

        ApplyFeedback feedback = ElevationHelper.BuildApplyFeedback(result, allowNonAdminChanged: false, Fallback);
        AssertEqual(feedback.Severity, ApplyStatusSeverity.Informational, "UAC cancel feedback severity");
        AssertEqual(feedback.RetryAction, ApplyRetryAction.None, "UAC cancel feedback retry action");
        Assert(feedback.Message.Contains("canceled", StringComparison.OrdinalIgnoreCase), "UAC cancel message");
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
        ApplyFeedback usbFeedback = ElevationHelper.BuildApplyFeedback(usbFailBtOk, allowNonAdminChanged: false, Fallback);
        AssertEqual(usbFeedback.Severity, ApplyStatusSeverity.Error, "USB partial success severity");
        AssertEqual(usbFeedback.RetryAction, ApplyRetryAction.RetryReload, "USB partial success retry action");
        Assert(usbFeedback.Message.Contains("USB"), "USB partial success message mentions USB");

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
        ApplyFeedback btFeedback = ElevationHelper.BuildApplyFeedback(usbOkBtFail, allowNonAdminChanged: false, Fallback);
        AssertEqual(btFeedback.Severity, ApplyStatusSeverity.Error, "BT partial success severity");
        AssertEqual(btFeedback.RetryAction, ApplyRetryAction.RetryReload, "BT partial success retry action");
        Assert(btFeedback.Message.Contains("Bluetooth"), "BT partial success message mentions Bluetooth");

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
        ApplyFeedback okFeedback = ElevationHelper.BuildApplyFeedback(usbAbsentBtOk, allowNonAdminChanged: false, Fallback);
        AssertEqual(okFeedback.Severity, ApplyStatusSeverity.Success, "Success feedback severity");
        AssertEqual(okFeedback.RetryAction, ApplyRetryAction.None, "Success feedback retry action");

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
        DeviceIpcFailureKind[] kinds =
        {
            DeviceIpcFailureKind.None,
            DeviceIpcFailureKind.Disconnected,
            DeviceIpcFailureKind.TimedOut,
            DeviceIpcFailureKind.DeviceError
        };

        foreach (DeviceIpcFailureKind usbKind in kinds)
        {
            foreach (DeviceIpcFailureKind btKind in kinds)
            {
                DeviceReloadResult expectedReload = new DeviceReloadResult(
                    usbSucceeded: usbKind == DeviceIpcFailureKind.None,
                    bluetoothSucceeded: btKind == DeviceIpcFailureKind.None,
                    usbFailureKind: usbKind,
                    bluetoothFailureKind: btKind);

                ApplyResult decoded = ElevationHelper.ApplySettingsElevatedAsync(
                    CreateValidSettings(),
                    encodedPayload =>
                    {
                        int exitCode = ElevationHelper.RunElevatedApply(
                            encodedPayload,
                            () => true,
                            s => ApplyResult.FromReloadResult(expectedReload, settingsSaved: true));
                        return Task.FromResult(exitCode);
                    }).GetAwaiter().GetResult();

                AssertEqual(decoded.SettingsSaved, true, $"Saved preserved for ({usbKind}, {btKind})");
                Assert(decoded.ReloadResult.HasValue, $"ReloadResult preserved for ({usbKind}, {btKind})");
                AssertEqual(decoded.ReloadResult!.Value.UsbSucceeded, expectedReload.UsbSucceeded, $"USB succeeded round-trip ({usbKind}, {btKind})");
                AssertEqual(decoded.ReloadResult.Value.BluetoothSucceeded, expectedReload.BluetoothSucceeded, $"BT succeeded round-trip ({usbKind}, {btKind})");
                AssertEqual(decoded.ReloadResult.Value.UsbFailureKind, expectedReload.UsbFailureKind, $"USB failure kind round-trip ({usbKind}, {btKind})");
                AssertEqual(decoded.ReloadResult.Value.BluetoothFailureKind, expectedReload.BluetoothFailureKind, $"BT failure kind round-trip ({usbKind}, {btKind})");

                bool anyFailed = usbKind == DeviceIpcFailureKind.TimedOut || usbKind == DeviceIpcFailureKind.DeviceError
                    || btKind == DeviceIpcFailureKind.TimedOut || btKind == DeviceIpcFailureKind.DeviceError;
                ApplyOutcome expectedOutcome = anyFailed ? ApplyOutcome.PartialSuccess : ApplyOutcome.Succeeded;
                AssertEqual(decoded.Outcome, expectedOutcome, $"Outcome for ({usbKind}, {btKind})");
            }
        }
    }

    private static void VerifyCrossAccountPayloadHandoffAndNoArbitraryFileDeletion()
    {
        // Simulate standard-user profile temp root vs a completely different administrator profile temp root.
        string standardUserTemp = Path.Combine(Path.GetTempPath(), $"amtptp-std-{Guid.NewGuid():N}");
        string adminProfileTemp = Path.Combine(Path.GetTempPath(), $"amtptp-adm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(standardUserTemp);
        Directory.CreateDirectory(adminProfileTemp);

        string? originalTemp = Environment.GetEnvironmentVariable("TEMP");
        string? originalTmp = Environment.GetEnvironmentVariable("TMP");
        string? originalTmpDir = Environment.GetEnvironmentVariable("TMPDIR");
        string sentinelFile = Path.Combine(standardUserTemp, "do-not-delete.txt");
        File.WriteAllText(sentinelFile, "sensitive user file");

        try
        {
            // 1. Standard user encodes payload under their own temp profile.
            Environment.SetEnvironmentVariable("TEMP", standardUserTemp);
            Environment.SetEnvironmentVariable("TMP", standardUserTemp);
            Environment.SetEnvironmentVariable("TMPDIR", standardUserTemp);

            TrackpadSettings expected = CreateValidSettings();
            string encodedPayload = ElevationHelper.EncodePayload(expected);
            Assert(Directory.GetFiles(standardUserTemp).Length == 1, "Encoding payload must not write temp files");

            // 2. Different administrator account decodes and applies payload under a completely different temp profile.
            Environment.SetEnvironmentVariable("TEMP", adminProfileTemp);
            Environment.SetEnvironmentVariable("TMP", adminProfileTemp);
            Environment.SetEnvironmentVariable("TMPDIR", adminProfileTemp);

            string[] helperArgs = { "AmtPtpControlPanel.WinUI3.exe", ElevationHelper.ApplySettingsFlag, encodedPayload };
            Assert(ElevationHelper.TryExtractApplyPayload(helperArgs, out string? extracted) && extracted == encodedPayload,
                "Helper must extract inline payload from CLI args");

            TrackpadSettings? applied = null;
            int exitCode = ElevationHelper.RunElevatedApply(
                extracted!,
                () => true,
                s =>
                {
                    applied = s;
                    return ApplyResult.FromReloadResult(new DeviceReloadResult(true, true), settingsSaved: true);
                });

            ApplyResult decoded = ElevationHelper.DecodeExitCode(exitCode);
            AssertEqual(decoded.Outcome, ApplyOutcome.Succeeded, "Cross-account elevated apply must succeed");
            AssertEqual(decoded.SettingsSaved, true, "Cross-account elevated apply must save settings");
            Assert(applied != null && applied.ValueEquals(expected), "Cross-account elevated apply must preserve exact settings");
            Assert(Directory.GetFiles(adminProfileTemp).Length == 0, "Elevated helper must not create temp files");

            // 3. Passing an arbitrary file path (including an existing file) must be rejected and MUST NOT delete the file.
            int pathExitCode = ElevationHelper.RunElevatedApply(
                sentinelFile,
                () => true,
                _ => throw new InvalidOperationException("Arbitrary file path must never reach apply callback"));
            AssertEqual(pathExitCode, ElevationHelper.ExitCodeInvalidPayload, "Arbitrary file path must be rejected");
            Assert(File.Exists(sentinelFile), "Elevated helper must NEVER delete arbitrary files");
            AssertEqual(File.ReadAllText(sentinelFile), "sensitive user file", "Sentinel file contents must remain intact");

            // 4. Malformed, oversized, and non-Base64Url payloads must be rejected before checking elevation.
            Assert(!ElevationHelper.TryDecodePayload("", out _, out _), "Empty payload rejected");
            Assert(!ElevationHelper.TryDecodePayload("not valid!@#", out _, out _), "Invalid characters rejected");
            Assert(!ElevationHelper.TryDecodePayload(new string('A', 7000), out _, out _), "Oversized payload rejected");

            int notAdminExitCode = ElevationHelper.RunElevatedApply(
                encodedPayload,
                () => false,
                _ => throw new InvalidOperationException("Non-admin must never reach apply callback"));
            AssertEqual(notAdminExitCode, ElevationHelper.ExitCodeNotElevated, "Non-admin helper must return ExitCodeNotElevated");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEMP", originalTemp);
            Environment.SetEnvironmentVariable("TMP", originalTmp);
            Environment.SetEnvironmentVariable("TMPDIR", originalTmpDir);
            try { Directory.Delete(standardUserTemp, true); } catch { }
            try { Directory.Delete(adminProfileTemp, true); } catch { }
        }
    }

    private static void VerifyElevatedReloadOnlyAndRetryFeedback()
    {
        string[] reloadArgs = { "AmtPtpControlPanel.WinUI3.exe", ElevationHelper.ReloadSettingsFlag };
        Assert(ElevationHelper.HasReloadFlag(reloadArgs), "Reload flag should be detected");

        // 1. Elevated retry reload succeeds without saving registry settings.
        ApplyResult reloadOk = ElevationHelper.ReloadSettingsElevatedAsync(
            () => Task.FromResult(ElevationHelper.RunElevatedReload(
                () => true,
                () => new DeviceReloadResult(usbSucceeded: true, bluetoothSucceeded: false, DeviceIpcFailureKind.None, DeviceIpcFailureKind.TimedOut))))
            .GetAwaiter().GetResult();

        AssertEqual(reloadOk.SettingsSaved, false, "Reload-only mode must not claim registry save");
        AssertEqual(reloadOk.Outcome, ApplyOutcome.PartialSuccess, "Reload-only partial failure outcome");
        Assert(reloadOk.ReloadResult.HasValue, "Reload-only preserves DeviceReloadResult");
        AssertEqual(reloadOk.ReloadResult!.Value.BluetoothFailureKind, DeviceIpcFailureKind.TimedOut, "Reload-only preserves BT TimedOut");

        ApplyFeedback partialFeedback = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            reloadOk.ReloadResult.Value,
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(partialFeedback.Severity, ApplyStatusSeverity.Error, "Reload-only partial failure severity");
        AssertEqual(partialFeedback.RetryAction, ApplyRetryAction.RetryReload, "Reload-only partial failure keeps RetryReload");
        Assert(partialFeedback.Detail != null && partialFeedback.Detail.Contains("Timed out"), "Reload-only preserves timeout detail");

        // 2. UAC cancellation during Retry reload preserves RetryReload action.
        ApplyResult reloadCancelled = ElevationHelper.ReloadSettingsElevatedAsync(
            () => throw new Win32Exception(1223, "The operation was canceled by the user."))
            .GetAwaiter().GetResult();
        AssertEqual(reloadCancelled.Outcome, ApplyOutcome.Cancelled, "Reload-only UAC cancel outcome");
        ApplyFeedback cancelFeedback = ElevationHelper.BuildApplyFeedback(
            reloadCancelled,
            allowNonAdminChanged: false,
            Fallback,
            ApplyRetryAction.RetryReload);
        AssertEqual(cancelFeedback.Severity, ApplyStatusSeverity.Informational, "Reload-only cancel severity");
        AssertEqual(cancelFeedback.RetryAction, ApplyRetryAction.RetryReload, "Reload-only cancel keeps RetryReload");

        // 3. Non-admin reload helper returns ExitCodeNotElevated.
        int notElevated = ElevationHelper.RunElevatedReload(
            () => false,
            () => throw new InvalidOperationException("Non-admin must not invoke reload"));
        AssertEqual(notElevated, ElevationHelper.ExitCodeNotElevated, "Non-admin reload returns ExitCodeNotElevated");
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

    private static void VerifySettingsRoundTripWithoutUac()
    {
        // 1. Validate ThreeFingerDrag and ThreeFingerDragReleaseDelayMs bounds.
        TrackpadSettings valid = CreateValidSettings();
        Assert(SettingsService.TryValidate(valid, out string? validErr) && validErr == null,
            $"Expected valid settings to pass validation, got: {validErr}");

        foreach (int boundaryDelay in new[] { SettingsService.MinThreeFingerDragDelayMs, 300, SettingsService.MaxThreeFingerDragDelayMs })
        {
            TrackpadSettings boundary = CreateValidSettings();
            boundary.ThreeFingerDrag = boundaryDelay == 0 ? 0 : 1;
            boundary.ThreeFingerDragReleaseDelayMs = boundaryDelay;
            Assert(SettingsService.TryValidate(boundary, out string? err) && err == null,
                $"Expected delay {boundaryDelay} to be valid, got: {err}");

            string serialized = SettingsService.Serialize(boundary);
            Assert(SettingsService.TryDeserialize(serialized, out TrackpadSettings? deserialized, out string? deserErr) && deserialized != null,
                $"Expected round-trip deserialize to succeed for delay {boundaryDelay}, got: {deserErr}");
            AssertEqual(deserialized!.ThreeFingerDrag, boundary.ThreeFingerDrag, $"ThreeFingerDrag round-trip ({boundaryDelay})");
            AssertEqual(deserialized.ThreeFingerDragReleaseDelayMs, boundaryDelay, $"ThreeFingerDragReleaseDelayMs round-trip ({boundaryDelay})");
        }

        foreach (int badFlag in new[] { -1, 2 })
        {
            TrackpadSettings invalid = CreateValidSettings();
            invalid.ThreeFingerDrag = badFlag;
            Assert(!SettingsService.TryValidate(invalid, out _), $"Expected ThreeFingerDrag={badFlag} to fail validation");
        }

        foreach (int value in new[] { -2, -1, 0, 255, 256, int.MaxValue })
        {
            bool validThreshold = value >= -1 && value <= 255;
            TrackpadSettings threshold = CreateValidSettings();
            threshold.StopPressure = value;
            AssertEqual(SettingsService.TryValidate(threshold, out _), validThreshold, $"Pressure threshold {value}");
            threshold.StopPressure = -1;
            threshold.StopSize = value;
            AssertEqual(SettingsService.TryValidate(threshold, out _), validThreshold, $"Size threshold {value}");
        }

        foreach (int badDelay in new[] { -1, 5001 })
        {
            TrackpadSettings invalid = CreateValidSettings();
            invalid.ThreeFingerDragReleaseDelayMs = badDelay;
            Assert(!SettingsService.TryValidate(invalid, out _), $"Expected ThreeFingerDragReleaseDelayMs={badDelay} to fail validation");
        }

        // Missing ThreeFingerDrag / ThreeFingerDragReleaseDelayMs or unknown keys must be rejected.
        string validPayload = SettingsService.Serialize(valid);
        string missingTfd = string.Join('\n',
            Array.FindAll(validPayload.Split('\n', StringSplitOptions.RemoveEmptyEntries),
                line => !line.StartsWith("ThreeFingerDrag=", StringComparison.Ordinal)));
        Assert(!SettingsService.TryDeserialize(missingTfd, out _, out _), "Payload missing ThreeFingerDrag must be rejected");

        string missingDelay = string.Join('\n',
            Array.FindAll(validPayload.Split('\n', StringSplitOptions.RemoveEmptyEntries),
                line => !line.StartsWith("ThreeFingerDragReleaseDelayMs=", StringComparison.Ordinal)));
        Assert(!SettingsService.TryDeserialize(missingDelay, out _, out _), "Payload missing ThreeFingerDragReleaseDelayMs must be rejected");

        Assert(!SettingsService.TryDeserialize(validPayload + "UnknownKey=1\n", out _, out _), "Payload with unknown key must be rejected");

        // 2. End-to-end elevated payload round-trip without UAC -> WriteValues -> ReadValues.
        Dictionary<string, int> usbStore = new Dictionary<string, int>(StringComparer.Ordinal);
        Dictionary<string, int> btStore = new Dictionary<string, int>(StringComparer.Ordinal);
        TrackpadSettings expected = new TrackpadSettings
        {
            ButtonDisabled = 0,
            FeedbackClick = 0x08081E,
            FeedbackRelease = 0x020218,
            StopPressure = -1,
            StopSize = 9,
            IgnoreButtonFinger = 1,
            IgnoreNearFingers = 0,
            PalmRejection = 1,
            InvertMovement = 1,
            AllowNonAdminAccess = 1,
            ThreeFingerDrag = 1,
            ThreeFingerDragReleaseDelayMs = 750
        };

        ApplyResult elevatedRoundTrip = ElevationHelper.ApplySettingsElevatedAsync(
            expected,
            encodedPayload =>
            {
                int exitCode = ElevationHelper.RunElevatedApply(
                    encodedPayload,
                    () => true,
                    s => ElevationHelper.ApplySettingsInProcess(
                        s,
                        toSave =>
                        {
                            SettingsService.WriteValues((k, v) => usbStore[k] = v, toSave);
                            SettingsService.WriteValues((k, v) => btStore[k] = v, toSave);
                        },
                        () => TransportReloadResult.Succeeded(),
                        () => TransportReloadResult.Succeeded()));
                return Task.FromResult(exitCode);
            }).GetAwaiter().GetResult();

        AssertEqual(elevatedRoundTrip.Outcome, ApplyOutcome.Succeeded, "Elevated round-trip without UAC outcome");
        AssertEqual(elevatedRoundTrip.SettingsSaved, true, "Elevated round-trip without UAC SettingsSaved");
        AssertEqual(usbStore.Count, 12, "USB store received all 12 settings");
        AssertEqual(btStore.Count, 12, "BT store received all 12 settings");

        TrackpadSettings reloadedFromUsb = SettingsService.ReadValues(
            k => usbStore.TryGetValue(k, out int v) ? v : (int?)null,
            k => btStore.TryGetValue(k, out int v) ? v : (int?)null);
        TrackpadSettings reloadedFromBtFallback = SettingsService.ReadValues(
            _ => null,
            k => btStore.TryGetValue(k, out int v) ? v : (int?)null);

        foreach (TrackpadSettings loaded in new[] { reloadedFromUsb, reloadedFromBtFallback })
        {
            AssertEqual(loaded.ButtonDisabled, expected.ButtonDisabled, "Round-trip ButtonDisabled");
            AssertEqual(loaded.FeedbackClick, expected.FeedbackClick, "Round-trip FeedbackClick");
            AssertEqual(loaded.FeedbackRelease, expected.FeedbackRelease, "Round-trip FeedbackRelease");
            AssertEqual(loaded.StopPressure, expected.StopPressure, "Round-trip StopPressure");
            AssertEqual(loaded.StopSize, expected.StopSize, "Round-trip StopSize");
            AssertEqual(loaded.IgnoreButtonFinger, expected.IgnoreButtonFinger, "Round-trip IgnoreButtonFinger");
            AssertEqual(loaded.IgnoreNearFingers, expected.IgnoreNearFingers, "Round-trip IgnoreNearFingers");
            AssertEqual(loaded.PalmRejection, expected.PalmRejection, "Round-trip PalmRejection");
            AssertEqual(loaded.InvertMovement, expected.InvertMovement, "Round-trip InvertMovement");
            AssertEqual(loaded.AllowNonAdminAccess, expected.AllowNonAdminAccess, "Round-trip AllowNonAdminAccess");
            AssertEqual(loaded.ThreeFingerDrag, expected.ThreeFingerDrag, "Round-trip ThreeFingerDrag");
            AssertEqual(loaded.ThreeFingerDragReleaseDelayMs, expected.ThreeFingerDragReleaseDelayMs, "Round-trip ThreeFingerDragReleaseDelayMs");
        }

        // 3. In-process (already-elevated, no UAC) round-trip.
        Dictionary<string, int> inProcStore = new Dictionary<string, int>(StringComparer.Ordinal);
        expected.ThreeFingerDrag = 0;
        expected.ThreeFingerDragReleaseDelayMs = 0;

        ApplyResult inProcRoundTrip = ElevationHelper.ApplySettingsInProcessAsync(
            expected,
            (toSave, _) =>
            {
                SettingsService.WriteValues((k, v) => inProcStore[k] = v, toSave);
                return Task.CompletedTask;
            },
            _ => Task.FromResult(new DeviceReloadResult(true, true))).GetAwaiter().GetResult();

        AssertEqual(inProcRoundTrip.Outcome, ApplyOutcome.Succeeded, "In-process round-trip outcome");
        TrackpadSettings reloadedInProc = SettingsService.ReadValues(
            k => inProcStore.TryGetValue(k, out int v) ? v : (int?)null,
            _ => null);
        AssertEqual(reloadedInProc.ThreeFingerDrag, 0, "In-process ThreeFingerDrag");
        AssertEqual(reloadedInProc.ThreeFingerDragReleaseDelayMs, 0, "In-process ThreeFingerDragReleaseDelayMs");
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
            encodedPayload => Task.FromResult(ElevationHelper.RunElevatedApply(
                encodedPayload,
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
        AssertEqual(usbTimedOutResult.ReloadResult!.Value.UsbFailureKind, DeviceIpcFailureKind.TimedOut, "USB timeout preserves TimedOut kind");

        // 2. Save succeeds + USB succeeds + BT DeviceIoControl hangs (times out) -> saved result reaches user as PartialSuccess("Bluetooth")
        DeviceIpcClient btHungClient = new DeviceIpcClient(
            new FakeUsbTransport(new UsbPipeResult(true, 0u, string.Empty, DeviceIpcFailureKind.None)),
            new BluetoothDeviceClient(shortTimeoutOptions, new HungBluetoothExecutor()));

        ApplyResult btTimedOutResult = ElevationHelper.ApplySettingsElevatedAsync(
            settings,
            encodedPayload => Task.FromResult(ElevationHelper.RunElevatedApply(
                encodedPayload,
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
        AssertEqual(btTimedOutResult.ReloadResult!.Value.BluetoothFailureKind, DeviceIpcFailureKind.TimedOut, "BT timeout preserves TimedOut kind");

        // 3. Save succeeds + BOTH USB and BT time out -> bounded completion with PartialSuccess("USB, Bluetooth")
        DeviceIpcClient bothHungClient = new DeviceIpcClient(
            new UsbPipeClient(shortTimeoutOptions, new FakeConnector(() => new HungReadStream())),
            new BluetoothDeviceClient(shortTimeoutOptions, new HungBluetoothExecutor()));

        Stopwatch sw = Stopwatch.StartNew();
        ApplyResult bothTimedOutResult = ElevationHelper.ApplySettingsElevatedAsync(
            settings,
            encodedPayload => Task.FromResult(ElevationHelper.RunElevatedApply(
                encodedPayload,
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
        TaskCompletionSource<int> hungProcess = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        Stopwatch sw = Stopwatch.StartNew();
        ApplyResult result = ElevationHelper.ApplySettingsElevatedAsync(
            CreateValidSettings(),
            _ => hungProcess.Task,
            TimeSpan.FromMilliseconds(120)).GetAwaiter().GetResult();
        sw.Stop();

        AssertEqual(result.Outcome, ApplyOutcome.Failed, "Outer process timeout outcome");
        AssertEqual(result.SettingsSaved, false, "Outer process timeout SettingsSaved");
        Assert(sw.Elapsed < TimeSpan.FromSeconds(2), $"Outer process timeout should return promptly, took {sw.ElapsedMilliseconds}ms");
    }

    private sealed class FakeUsbTransport : IUsbDeviceTransport
    {
        private readonly UsbPipeResult _result;
        public FakeUsbTransport(UsbPipeResult result) => _result = result;
        public Task<UsbPipeResult> ReloadSettingsAsync(CancellationToken cancellationToken = default) => Task.FromResult(_result);
        public Task<UsbPipeResult> GetBatteryAsync(CancellationToken cancellationToken = default) => Task.FromResult(_result);
        public Task<UsbPipeResult> ActuateAsync(uint feedbackClick, CancellationToken cancellationToken = default) => Task.FromResult(_result);
    }

    private sealed class FakeBluetoothTransport : IBluetoothDeviceTransport
    {
        private readonly IoctlResult _result;
        public FakeBluetoothTransport(IoctlResult result) => _result = result;
        public Task<IoctlResult> ReloadSettingsAsync(CancellationToken cancellationToken = default) => Task.FromResult(_result);
        public Task<IoctlResult> GetBatteryAsync(CancellationToken cancellationToken = default) => Task.FromResult(_result);
        public Task<IoctlResult> ActuateAsync(uint feedbackClick, CancellationToken cancellationToken = default) => Task.FromResult(_result);
    }

    private sealed class FakeConnector : IUsbPipeConnector
    {
        private readonly Func<Stream> _factory;
        public FakeConnector(Func<Stream> factory) => _factory = factory;
        public Task<Stream> ConnectAsync(string pipeName, TimeSpan connectTimeout, CancellationToken cancellationToken)
            => Task.FromResult(_factory());
    }

    private sealed class HungBluetoothExecutor : IBluetoothIoctlExecutor
    {
        public Task<IoctlResult> ExecuteAsync(string devicePath, uint controlCode, bool expectData, CancellationToken cancellationToken)
        {
            TaskCompletionSource<IoctlResult> tcs = new TaskCompletionSource<IoctlResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            return tcs.Task;
        }

        public Task<IoctlResult> ExecuteAsync(string devicePath, uint controlCode, uint input, bool hasInput, bool expectData, CancellationToken cancellationToken)
            => ExecuteAsync(devicePath, controlCode, expectData, cancellationToken);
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
