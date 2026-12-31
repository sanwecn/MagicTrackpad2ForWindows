using System;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using AmtPtpControlPanel.WinUI3;

internal static class ElevationHelperTests
{
    public static int RunAll()
    {
        int passed = 0;

        VerifySettingsValidationAndSerialization();
        Console.WriteLine("[PASS] ElevationHelper.SettingsValidationAndSerialization");
        passed++;

        VerifyAppLaunchOptionsParsing();
        Console.WriteLine("[PASS] ElevationHelper.AppLaunchOptionsParsing");
        passed++;

        VerifyTempPayloadPathScoping();
        Console.WriteLine("[PASS] ElevationHelper.TempPayloadPathScoping");
        passed++;

        VerifyWorkerNeverDeletesOrWritesSiblingErrFiles();
        Console.WriteLine("[PASS] ElevationHelper.WorkerNeverDeletesOrWritesSiblingErrFiles");
        passed++;

        VerifyWorkerRejectsSymlinksAndOversizedPayloads();
        Console.WriteLine("[PASS] ElevationHelper.WorkerRejectsSymlinksAndOversizedPayloads");
        passed++;

        VerifyCallerOwnsTempCleanup();
        Console.WriteLine("[PASS] ElevationHelper.CallerOwnsTempCleanup");
        passed++;

        VerifyIndividualReloadResultsAndExitCodeEncoding();
        Console.WriteLine("[PASS] ElevationHelper.IndividualReloadResultsAndExitCodeEncoding");
        passed++;

        VerifyTransportReloadErrorClassification();
        Console.WriteLine("[PASS] ElevationHelper.TransportReloadErrorClassification");
        passed++;

        return passed;
    }

    private static void VerifySettingsValidationAndSerialization()
    {
        TrackpadSettings defaults = new TrackpadSettings();
        Assert(SettingsService.TryValidate(defaults, out string? error) && error == null, "Default settings should be valid");

        string serialized = SettingsService.Serialize(defaults);
        Assert(SettingsService.TryDeserialize(serialized, out TrackpadSettings? roundTripped, out string? deserError), $"Round-trip failed: {deserError}");
        Assert(roundTripped != null, "Deserialized settings should not be null");
        Assert(roundTripped!.FeedbackClick == defaults.FeedbackClick, "FeedbackClick mismatch");
        Assert(roundTripped.FeedbackRelease == defaults.FeedbackRelease, "FeedbackRelease mismatch");
        Assert(roundTripped.IgnoreNearFingers == defaults.IgnoreNearFingers, "IgnoreNearFingers mismatch");

        TrackpadSettings validPressure = new TrackpadSettings
        {
            ButtonDisabled = 1,
            FeedbackClick = 0,
            FeedbackRelease = 0,
            StopPressure = 255,
            StopSize = -1,
            AllowNonAdminAccess = 1,
        };
        Assert(SettingsService.TryValidate(validPressure, out _), "Disabled button with pressure=255 should be valid");

        TrackpadSettings invalidPressureHigh = new TrackpadSettings { StopPressure = 256 };
        Assert(!SettingsService.TryValidate(invalidPressureHigh, out _), "StopPressure > 255 must be rejected");

        TrackpadSettings invalidSizeHigh = new TrackpadSettings { StopSize = 256 };
        Assert(!SettingsService.TryValidate(invalidSizeHigh, out _), "StopSize > 255 must be rejected");

        TrackpadSettings bothStops = new TrackpadSettings { StopPressure = 10, StopSize = 7 };
        Assert(!SettingsService.TryValidate(bothStops, out _), "Both StopPressure and StopSize enabled must be rejected");

        TrackpadSettings badFeedback = new TrackpadSettings { ButtonDisabled = 0, FeedbackClick = 0x123456, FeedbackRelease = 0x654321 };
        Assert(!SettingsService.TryValidate(badFeedback, out _), "Unknown haptic feedback pair must be rejected");

        TrackpadSettings badFlag = new TrackpadSettings { PalmRejection = 2 };
        Assert(!SettingsService.TryValidate(badFlag, out _), "Non-binary boolean flag must be rejected");

        bool threwOnInvalidSave = false;
        try
        {
            SettingsService.Save(badFlag);
        }
        catch (ArgumentException)
        {
            threwOnInvalidSave = true;
        }
        Assert(threwOnInvalidSave, "SettingsService.Save must validate before touching registry");

        Assert(!SettingsService.TryDeserialize("", out _, out _), "Empty payload must be rejected");
        Assert(!SettingsService.TryDeserialize(serialized + "UnknownKey=1\n", out _, out _), "Unknown key must be rejected");
        Assert(!SettingsService.TryDeserialize(serialized + "PalmRejection=1\n", out _, out _), "Duplicate key must be rejected");
    }

    private static void VerifyAppLaunchOptionsParsing()
    {
        AppLaunchOptions normal = AppLaunchOptions.Parse(Array.Empty<string>());
        Assert(normal.Mode == AppLaunchMode.Normal, "Empty args should be Normal");

        AppLaunchOptions apply = AppLaunchOptions.Parse(new[] { "--apply-settings", "/tmp/test.settings" });
        Assert(apply.Mode == AppLaunchMode.ElevatedApply, "--apply-settings should parse as ElevatedApply");
        Assert(apply.PayloadPath == "/tmp/test.settings", "PayloadPath should match");

        AppLaunchOptions legacy = AppLaunchOptions.Parse(new[] { "--elevated-apply", "/tmp/legacy.settings" });
        Assert(legacy.Mode == AppLaunchMode.ElevatedApply, "--elevated-apply alias should parse as ElevatedApply");
        Assert(legacy.PayloadPath == "/tmp/legacy.settings", "Legacy PayloadPath should match");
    }

    private static void VerifyTempPayloadPathScoping()
    {
        string validPath = ElevationHelper.CreateTempPayloadPath();
        Assert(ElevationHelper.IsAllowedTempPayloadPath(validPath, out string? normalized), "Generated temp path must be allowed");
        Assert(normalized != null, "Normalized path must not be null");

        Assert(!ElevationHelper.IsAllowedTempPayloadPath(null, out _), "Null path must be rejected");
        Assert(!ElevationHelper.IsAllowedTempPayloadPath("", out _), "Empty path must be rejected");
        Assert(!ElevationHelper.IsAllowedTempPayloadPath("/etc/passwd", out _), "Path outside temp dir must be rejected");

        string wrongName = Path.Combine(Path.GetTempPath(), "arbitrary.settings");
        Assert(!ElevationHelper.IsAllowedTempPayloadPath(wrongName, out _), "Wrong filename prefix must be rejected");

        string nonGuid = Path.Combine(Path.GetTempPath(), "AmtPtpControlPanel-not-a-valid-guid.settings");
        Assert(!ElevationHelper.IsAllowedTempPayloadPath(nonGuid, out _), "Non-GUID filename must be rejected");

        string nestedPath = Path.Combine(Path.GetTempPath(), "subdir", $"AmtPtpControlPanel-{Guid.NewGuid():N}.settings");
        Assert(!ElevationHelper.IsAllowedTempPayloadPath(nestedPath, out _), "Subdirectory inside temp dir must be rejected");
    }

    private static void VerifyWorkerNeverDeletesOrWritesSiblingErrFiles()
    {
        // 1. Arbitrary path outside allowed pattern must never be deleted or have a .err sibling created.
        string arbitraryPath = Path.Combine(Path.GetTempPath(), $"victim-{Guid.NewGuid():N}.txt");
        File.WriteAllText(arbitraryPath, "do not delete");
        try
        {
            int code = ElevationHelper.RunElevatedApply(
                arbitraryPath,
                isElevated: () => true,
                applyFunc: _ => throw new InvalidOperationException("Should not be called"));
            Assert(code == ElevationHelper.ExitCodeInvalidPayload, $"Expected ExitCodeInvalidPayload, got {code}");
            Assert(File.Exists(arbitraryPath), "Worker must never delete caller-selected arbitrary paths");
            Assert(!File.Exists(arbitraryPath + ".err"), "Worker must never create sibling .err files");
        }
        finally
        {
            if (File.Exists(arbitraryPath))
                File.Delete(arbitraryPath);
        }

        // 2. Scoped temp file with invalid payload must not be deleted or get a .err sibling.
        string invalidPayloadPath = ElevationHelper.CreateTempPayloadPath();
        File.WriteAllText(invalidPayloadPath, "not valid settings");
        try
        {
            bool applyCalled = false;
            int code = ElevationHelper.RunElevatedApply(
                invalidPayloadPath,
                isElevated: () => true,
                applyFunc: _ =>
                {
                    applyCalled = true;
                    return ApplyResult.Failed("unexpected");
                });
            Assert(code == ElevationHelper.ExitCodeInvalidPayload, $"Expected ExitCodeInvalidPayload, got {code}");
            Assert(!applyCalled, "Invalid payload must be rejected before applyFunc");
            Assert(File.Exists(invalidPayloadPath), "Worker must not delete invalid payload file; caller owns cleanup");
            Assert(!File.Exists(invalidPayloadPath + ".err"), "Worker must not write sibling .err file");
        }
        finally
        {
            if (File.Exists(invalidPayloadPath))
                File.Delete(invalidPayloadPath);
        }

        // 3. Valid payload when not elevated must return ExitCodeNotElevated without deleting or applying.
        string validPayloadPath = ElevationHelper.CreateTempPayloadPath();
        File.WriteAllText(validPayloadPath, SettingsService.Serialize(new TrackpadSettings()));
        try
        {
            int notElevatedCode = ElevationHelper.RunElevatedApply(
                validPayloadPath,
                isElevated: () => false,
                applyFunc: _ => throw new InvalidOperationException("Should not run when unelevated"));
            Assert(notElevatedCode == ElevationHelper.ExitCodeNotElevated, $"Expected ExitCodeNotElevated, got {notElevatedCode}");
            Assert(File.Exists(validPayloadPath), "Worker must not delete payload when unelevated");

            // 4. Valid payload when elevated must succeed, encode reload results, and leave cleanup to caller.
            int okCode = ElevationHelper.RunElevatedApply(
                validPayloadPath,
                isElevated: () => true,
                applyFunc: _ => ApplyResult.FromReloadResults(
                    TransportReloadResult.Succeeded(),
                    TransportReloadResult.NotPresent()));
            Assert(okCode != 0, "Worker must return encoded reload results rather than 0");
            Assert(File.Exists(validPayloadPath), "Worker must leave payload cleanup to unelevated caller");
            Assert(!File.Exists(validPayloadPath + ".err"), "Worker must not write sibling .err file");

            ApplyResult decoded = ElevationHelper.DecodeExitCode(okCode);
            Assert(decoded.Outcome == ApplyOutcome.Succeeded, "Expected Succeeded outcome");
            Assert(decoded.SettingsSaved, "Expected SettingsSaved=true");
            Assert(decoded.Usb.Status == TransportReloadStatus.Succeeded, "Expected USB Succeeded");
            Assert(decoded.Bluetooth.Status == TransportReloadStatus.NotPresent, "Expected BT NotPresent");
        }
        finally
        {
            if (File.Exists(validPayloadPath))
                File.Delete(validPayloadPath);
        }
    }

    private static void VerifyWorkerRejectsSymlinksAndOversizedPayloads()
    {
        string targetPath = Path.Combine(Path.GetTempPath(), $"target-{Guid.NewGuid():N}.txt");
        string symlinkPath = ElevationHelper.CreateTempPayloadPath();
        File.WriteAllText(targetPath, SettingsService.Serialize(new TrackpadSettings()));

        try
        {
            File.CreateSymbolicLink(symlinkPath, targetPath);
            int symlinkCode = ElevationHelper.RunElevatedApply(
                symlinkPath,
                isElevated: () => true,
                applyFunc: _ => throw new InvalidOperationException("Symlink must not be applied"));
            Assert(symlinkCode == ElevationHelper.ExitCodeInvalidPayload, $"Expected ExitCodeInvalidPayload for symlink, got {symlinkCode}");
            Assert(File.Exists(targetPath), "Symlink target must remain untouched");
        }
        finally
        {
            if (File.Exists(symlinkPath))
                File.Delete(symlinkPath);
            if (File.Exists(targetPath))
                File.Delete(targetPath);
        }

        string oversizedPath = ElevationHelper.CreateTempPayloadPath();
        File.WriteAllText(oversizedPath, new string('A', 5000));
        try
        {
            int oversizedCode = ElevationHelper.RunElevatedApply(
                oversizedPath,
                isElevated: () => true,
                applyFunc: _ => throw new InvalidOperationException("Oversized payload must not be applied"));
            Assert(oversizedCode == ElevationHelper.ExitCodeInvalidPayload, $"Expected ExitCodeInvalidPayload for oversized file, got {oversizedCode}");
            Assert(File.Exists(oversizedPath), "Oversized payload must not be deleted by worker");
        }
        finally
        {
            if (File.Exists(oversizedPath))
                File.Delete(oversizedPath);
        }
    }

    private static void VerifyCallerOwnsTempCleanup()
    {
        TrackpadSettings valid = new TrackpadSettings();
        string? capturedPath = null;

        // Success case: caller writes scoped temp file and deletes it in finally.
        ApplyResult okResult = ElevationHelper.ApplySettingsElevatedAsync(valid, tempPath =>
        {
            capturedPath = tempPath;
            Assert(File.Exists(tempPath), "Temp payload must exist while worker runs");
            int exitCode = ElevationHelper.RunElevatedApply(
                tempPath,
                isElevated: () => true,
                applyFunc: _ => ApplyResult.FromReloadResults(
                    TransportReloadResult.Succeeded(),
                    TransportReloadResult.Failed("BT failed")));
            Assert(File.Exists(tempPath), "Worker must not delete temp payload");
            return Task.FromResult(exitCode);
        }).GetAwaiter().GetResult();

        Assert(capturedPath != null && !File.Exists(capturedPath), "Unelevated caller must delete temp payload in finally");
        Assert(okResult.Outcome == ApplyOutcome.PartialSuccess, "Expected PartialSuccess");
        Assert(okResult.SettingsSaved, "Expected SettingsSaved=true");
        Assert(okResult.Usb.Status == TransportReloadStatus.Succeeded, "Expected USB Succeeded");
        Assert(okResult.Bluetooth.Status == TransportReloadStatus.Failed, "Expected BT Failed");
        Assert(okResult.GetFailedTransportsDisplay() == "Bluetooth", "Expected Bluetooth failed display");

        // UAC cancelled case: caller still cleans up temp file.
        string? cancelledPath = null;
        ApplyResult cancelled = ElevationHelper.ApplySettingsElevatedAsync(valid, tempPath =>
        {
            cancelledPath = tempPath;
            throw new Win32Exception(1223);
        }).GetAwaiter().GetResult();

        Assert(cancelled.Outcome == ApplyOutcome.Cancelled, "Expected Cancelled outcome");
        Assert(!cancelled.SettingsSaved, "Cancelled must have SettingsSaved=false");
        Assert(cancelledPath != null && !File.Exists(cancelledPath), "Unelevated caller must clean up temp payload after UAC cancel");

        // Invalid settings rejected before spawning worker.
        bool spawned = false;
        ApplyResult invalid = ElevationHelper.ApplySettingsElevatedAsync(
            new TrackpadSettings { StopPressure = 999 },
            _ =>
            {
                spawned = true;
                return Task.FromResult(0);
            }).GetAwaiter().GetResult();
        Assert(!spawned, "Invalid settings must not spawn elevated worker");
        Assert(invalid.Outcome == ApplyOutcome.Failed, "Invalid settings must return Failed");
    }

    private static void VerifyIndividualReloadResultsAndExitCodeEncoding()
    {
        TransportReloadStatus[] statuses =
        {
            TransportReloadStatus.Succeeded,
            TransportReloadStatus.NotPresent,
            TransportReloadStatus.Failed,
        };

        foreach (TransportReloadStatus usb in statuses)
        {
            foreach (TransportReloadStatus bt in statuses)
            {
                ApplyResult original = ApplyResult.FromReloadResults(
                    new TransportReloadResult(usb),
                    new TransportReloadResult(bt));
                int encoded = ElevationHelper.EncodeExitCode(original);
                Assert(encoded != 0, "Encoded exit code must never be 0");

                ApplyResult decoded = ElevationHelper.DecodeExitCode(encoded);
                Assert(decoded.SettingsSaved, "Decoded SettingsSaved must be true");
                Assert(decoded.Usb.Status == usb, $"USB status mismatch for ({usb}, {bt})");
                Assert(decoded.Bluetooth.Status == bt, $"BT status mismatch for ({usb}, {bt})");

                ApplyOutcome expectedOutcome = (usb == TransportReloadStatus.Failed || bt == TransportReloadStatus.Failed)
                    ? ApplyOutcome.PartialSuccess
                    : ApplyOutcome.Succeeded;
                Assert(decoded.Outcome == expectedOutcome, $"Outcome mismatch for ({usb}, {bt})");
            }
        }

        // Exit code 0 must NOT be treated as a valid reload result.
        ApplyResult zeroDecoded = ElevationHelper.DecodeExitCode(0);
        Assert(zeroDecoded.Outcome == ApplyOutcome.Failed, "Exit code 0 must not silently report success");
        Assert(!zeroDecoded.SettingsSaved, "Exit code 0 must not report SettingsSaved=true");

        // In-process apply preserves both individual reload results.
        ApplyResult inProcess = ElevationHelper.ApplySettingsInProcess(
            new TrackpadSettings(),
            _ => { },
            () => TransportReloadResult.Failed("USB error"),
            () => TransportReloadResult.Failed("BT error"));
        Assert(inProcess.Outcome == ApplyOutcome.PartialSuccess, "Both failed should be PartialSuccess");
        Assert(inProcess.GetFailedTransportsDisplay() == "USB, Bluetooth", "Expected 'USB, Bluetooth'");
    }

    private static void VerifyTransportReloadErrorClassification()
    {
        Assert(UsbDevice.ClassifyConnectException(new TimeoutException()).Status == TransportReloadStatus.NotPresent, "USB Timeout -> NotPresent");
        Assert(UsbDevice.ClassifyConnectException(new FileNotFoundException()).Status == TransportReloadStatus.NotPresent, "USB FileNotFound -> NotPresent");
        Assert(UsbDevice.ClassifyConnectException(new UnauthorizedAccessException()).Status == TransportReloadStatus.Failed, "USB AccessDenied -> Failed");
        Assert(UsbDevice.ClassifyReloadResponse(0x00).Status == TransportReloadStatus.Succeeded, "USB StatusOk -> Succeeded");
        Assert(UsbDevice.ClassifyReloadResponse(0xFF).Status == TransportReloadStatus.Failed, "USB StatusFail -> Failed");
        Assert(UsbDevice.ClassifyReloadResponse(0xFE).Status == TransportReloadStatus.Failed, "USB StatusUnknown -> Failed");

        Assert(BtDevice.ClassifyOpenError(2).Status == TransportReloadStatus.NotPresent, "BT ERROR_FILE_NOT_FOUND -> NotPresent");
        Assert(BtDevice.ClassifyOpenError(3).Status == TransportReloadStatus.NotPresent, "BT ERROR_PATH_NOT_FOUND -> NotPresent");
        Assert(BtDevice.ClassifyOpenError(5).Status == TransportReloadStatus.Failed, "BT ERROR_ACCESS_DENIED -> Failed");
        Assert(BtDevice.ClassifyIoctlError(1).Status == TransportReloadStatus.Failed, "BT IOCTL error -> Failed");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
