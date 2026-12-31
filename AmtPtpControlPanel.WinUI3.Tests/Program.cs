using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using AmtPtpControlPanel.WinUI3;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static async Task<int> Main()
    {
        Run("Matches exact supported USB 0265 and 0324 MI_01 IDs", TestSupportedUsbIds);
        Run("Matches exact supported Bluetooth 0265 and 0324 Col01 IDs", TestSupportedBluetoothIds);
        Run("Rejects composite parent/sibling/child nodes for 0265 and 0324", TestRejectsCompositeSiblings);
        Run("Rejects unrelated HID and non-MT2 Apple devices", TestRejectsUnrelatedHidDevices);
        await RunAsync("RestartTrackpadDriversAsync selects only 0265/0324 exact targets without touching hardware", TestRestartOrchestrationWithoutHardware);
        Run("FormatRestartTargetsPreview shows exact target transport, name, and instance ID", TestRestartTargetPreviewFormatting);
        Run("SetupApiLogExtractor captures both 0265 and 0324 sections", TestSetupApiExtractor0265And0324);
        Run("Shipping INF files stay in sync with PnpHardwareIdMatcher", TestShippingInfAlignment);
        Run("Localization XML has complete key parity across all 10 languages", TestLocalizationParity);
        await RunAsync("Fake PnP backend: transient CM_Enable_DevNode failure re-locates exact instance and recovers", TestFakePnpTransientEnableFailureRecovers);
        await RunAsync("Fake PnP backend: transient locate + enable failure recovers within bounded retries", TestFakePnpTransientLocateAndEnableRecovers);
        await RunAsync("Fake PnP backend: persistent CM_Enable_DevNode failure stops at retry bound and returns actionable recovery", TestFakePnpPersistentEnableFailureRemainsDisabledWithGuidance);
        await RunAsync("Fake PnP backend: CM_Disable_DevNode failure does not retry enable or mark device disabled", TestFakePnpDisableFailureDoesNotRetryEnable);
        await RunAsync("Fake PnP backend: delayed disable reports Unknown (not ConfirmedDisabled), holds guard, and recovers when disable finishes", TestFakePnpDelayedDisableReportsUnknownAndHoldsGuardUntilExit);
        await RunAsync("Fake PnP backend: cancellation after confirmed disable does not stop bounded enable retry", TestFakePnpTimeoutAfterDisableStillRunsBoundedRecovery);
        await RunAsync("Fake PnP backend: post-disable recovery stops at its own bounded RecoveryBudget and reports ConfirmedDisabled", TestFakePnpTimeoutAfterDisableRespectsBoundedRecoveryBudgetAndConfirmedDisabled);
        await RunAsync("Fake PnP backend: second click is rejected while hung worker is running and allowed after worker exits", TestFakePnpSecondClickRejectedWhileWorkerRunningAndAllowedAfterExit);

        Console.WriteLine();
        Console.WriteLine($"Diagnostics/PnP summary: {_passed} passed, {_failed} failed.");
        Console.WriteLine();

        int touchpadExitCode = TouchpadReaderTests.RunAll();
        return _failed == 0 && touchpadExitCode == 0 ? 0 : 1;
    }

    private static void TestSupportedUsbIds()
    {
        string[] acceptedUsb =
        {
            @"USB\VID_05AC&PID_0265&MI_01",
            @"USB\Vid_05ac&Pid_0265&MI_01",
            @"USB\VID_05AC&PID_0265&REV_0804&MI_01",
            @"USB\VID_05AC&PID_0265&MI_01\6&12345678&0&0001",
            @"USB\VID_05AC&PID_0324&MI_01",
            @"USB\Vid_05ac&Pid_0324&MI_01",
            @"USB\VID_05AC&PID_0324&REV_0901&MI_01",
            @"USB\VID_05AC&PID_0324&MI_01\6&87654321&0&0001"
        };

        foreach (string id in acceptedUsb)
        {
            AssertTrue(PnpHardwareIdMatcher.MatchesSingleId(id), $"Expected USB ID to match: {id}");
            AssertTrue(PnpHardwareIdMatcher.IsVerifiedMagicTrackpad2(id, null), $"Expected IsVerifiedMagicTrackpad2 to match: {id}");
            AssertEqual("USB", PnpHardwareIdMatcher.InferTransport(id, null), $"Expected USB transport for: {id}");
        }
    }

    private static void TestSupportedBluetoothIds()
    {
        string[] acceptedBt =
        {
            @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0265&Col01",
            @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0265&REV_0804&COL01",
            @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0265&COL01\8&12345678&0&0000",
            @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0324&Col01",
            @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0324&REV_0901&COL01",
            @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0324&COL01\8&87654321&0&0000"
        };

        foreach (string id in acceptedBt)
        {
            AssertTrue(PnpHardwareIdMatcher.MatchesSingleId(id), $"Expected Bluetooth ID to match: {id}");
            AssertTrue(PnpHardwareIdMatcher.IsVerifiedMagicTrackpad2(id, null), $"Expected IsVerifiedMagicTrackpad2 to match: {id}");
            AssertEqual("Bluetooth", PnpHardwareIdMatcher.InferTransport(id, null), $"Expected Bluetooth transport for: {id}");
        }
    }

    private static void TestRejectsCompositeSiblings()
    {
        string[] rejectedComposite =
        {
            // USB composite parent (usbccgp) without MI_01
            @"USB\VID_05AC&PID_0265",
            @"USB\VID_05AC&PID_0265\5&12345678&0&1",
            @"USB\VID_05AC&PID_0324",
            @"USB\VID_05AC&PID_0324\5&87654321&0&1",
            // Other USB composite interfaces (MI_00, MI_02, MI_03)
            @"USB\VID_05AC&PID_0265&MI_00\6&12345678&0&0000",
            @"USB\VID_05AC&PID_0265&MI_02\6&12345678&0&0002",
            @"USB\VID_05AC&PID_0324&MI_00\6&87654321&0&0000",
            @"USB\VID_05AC&PID_0324&MI_02\6&87654321&0&0002",
            // Child HID nodes under USB MI_01
            @"HID\VID_05AC&PID_0265&MI_01&Col01\7&12345678&0&0000",
            @"HID\VID_05AC&PID_0324&MI_01&Col01\7&87654321&0&0000",
            // Bluetooth NullDevice (Col02) and other collections
            @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0265&Col02",
            @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0265&Col02\8&12345678&0&0001",
            @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0324&Col02",
            @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0324&Col02\8&87654321&0&0001",
            @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0265&Col03\8&12345678&0&0002",
            // Bluetooth parent BTHENUM node without Col01
            @"BTHENUM\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0265\7&12345678&0&AABBCCDDEEFF_C00000000",
            @"BTHENUM\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0324\7&87654321&0&AABBCCDDEEFF_C00000000"
        };

        foreach (string id in rejectedComposite)
        {
            AssertFalse(PnpHardwareIdMatcher.MatchesSingleId(id), $"Expected composite non-target node to be rejected: {id}");
            AssertFalse(PnpHardwareIdMatcher.IsVerifiedMagicTrackpad2(id, new[] { id }), $"Expected IsVerifiedMagicTrackpad2 to reject: {id}");
        }
    }

    private static void TestRejectsUnrelatedHidDevices()
    {
        string[] rejectedUnrelated =
        {
            // Unrelated USB HID mouse/keyboard
            @"HID\VID_046D&PID_C52B&MI_01&Col01\7&11112222&0&0000",
            @"USB\VID_046D&PID_C52B&MI_01\6&11112222&0&0001",
            // Unrelated Bluetooth HID device with same HID service GUID and Col01
            @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0002046D_PID&B023&Col01\8&11112222&0&0000",
            // Unrelated Apple devices (non-0265/0324 PIDs)
            @"USB\VID_05AC&PID_0264&MI_01\6&11112222&0&0001",
            @"USB\VID_05AC&PID_0266&MI_01\6&11112222&0&0001",
            @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0267&Col01\8&11112222&0&0000",
            // Malformed / empty
            "",
            "   "
        };

        foreach (string id in rejectedUnrelated)
        {
            AssertFalse(PnpHardwareIdMatcher.MatchesSingleId(id), $"Expected unrelated HID/USB device to be rejected: '{id}'");
            AssertFalse(PnpHardwareIdMatcher.IsVerifiedMagicTrackpad2(id, new[] { id }), $"Expected IsVerifiedMagicTrackpad2 to reject: '{id}'");
        }
    }

    private static async Task TestRestartOrchestrationWithoutHardware()
    {
        var usb0265 = new PnpDeviceInfo
        {
            InstanceId = @"USB\VID_05AC&PID_0265&MI_01\6&11111111&0&0001",
            FriendlyName = "Apple USB Precision Touchpad Device (User-mode)",
            Transport = "USB",
            Service = "WUDFRd",
            IsPresent = true,
            HardwareIds = new[] { @"USB\VID_05AC&PID_0265&REV_0804&MI_01", @"USB\VID_05AC&PID_0265&MI_01" }
        };

        var usb0324 = new PnpDeviceInfo
        {
            InstanceId = @"USB\VID_05AC&PID_0324&MI_01\6&22222222&0&0001",
            FriendlyName = "Apple USB Precision Touchpad Device (User-mode)",
            Transport = "USB",
            Service = "WUDFRd",
            IsPresent = true,
            HardwareIds = new[] { @"USB\VID_05AC&PID_0324&REV_0901&MI_01", @"USB\VID_05AC&PID_0324&MI_01" }
        };

        var bt0265 = new PnpDeviceInfo
        {
            InstanceId = @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0265&COL01\8&33333333&0&0000",
            FriendlyName = "Apple Multi-touch Trackpad HID Filter",
            Transport = "Bluetooth",
            Service = "AmtPtpHidFilter",
            IsPresent = true,
            HardwareIds = new[] { @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0265&Col01" }
        };

        var bt0324 = new PnpDeviceInfo
        {
            InstanceId = @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0324&COL01\8&44444444&0&0000",
            FriendlyName = "Apple Multi-touch Trackpad HID Filter",
            Transport = "Bluetooth",
            Service = "AmtPtpHidFilter",
            IsPresent = true,
            HardwareIds = new[] { @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0324&Col01" }
        };

        var compositeParent0265 = new PnpDeviceInfo
        {
            InstanceId = @"USB\VID_05AC&PID_0265\5&11111111&0&1",
            FriendlyName = "USB Composite Device",
            Transport = "USB",
            Service = "usbccgp",
            IsPresent = true,
            HardwareIds = new[] { @"USB\VID_05AC&PID_0265" }
        };

        var bt0324NullCol02 = new PnpDeviceInfo
        {
            InstanceId = @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0324&COL02\8&44444444&0&0001",
            FriendlyName = "Apple Multi-touch Auxiliary Services",
            Transport = "Bluetooth",
            Service = "",
            IsPresent = true,
            HardwareIds = new[] { @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0324&Col02" }
        };

        var phantom0265 = new PnpDeviceInfo
        {
            InstanceId = @"USB\VID_05AC&PID_0265&MI_01\6&99999999&0&0001",
            FriendlyName = "Apple USB Precision Touchpad Device (User-mode)",
            Transport = "USB",
            Service = "WUDFRd",
            IsPresent = false,
            HardwareIds = new[] { @"USB\VID_05AC&PID_0265&MI_01" }
        };

        var unrelatedHid = new PnpDeviceInfo
        {
            InstanceId = @"HID\VID_046D&PID_C52B&MI_01&COL01\7&55555555&0&0000",
            FriendlyName = "HID-compliant mouse",
            Transport = "Unknown",
            Service = "mouhid",
            IsPresent = true,
            HardwareIds = new[] { @"HID\VID_046D&PID_C52B&MI_01&Col01" }
        };

        var candidates = new[]
        {
            usb0265,
            usb0324,
            bt0265,
            bt0324,
            compositeParent0265,
            bt0324NullCol02,
            phantom0265,
            unrelatedHid,
            // Duplicate of usb0324 to verify deduplication
            usb0324
        };

        List<string> invokedInstanceIds = new List<string>();
        PnpRestartResult result = await PnpDeviceService.RestartTrackpadDriversAsync(
            candidates,
            TimeSpan.FromSeconds(5),
            restartExecutor: target =>
            {
                invokedInstanceIds.Add(target.InstanceId);
                return new PnpDeviceRestartOutcome
                {
                    InstanceId = target.InstanceId,
                    Transport = target.Transport,
                    Succeeded = true,
                    Message = "Simulated restart (no hardware touched)."
                };
            });

        AssertTrue(result.AllSucceeded, "Expected simulated restart result to succeed.");
        AssertEqual(4, result.MatchedCount, "Expected exactly 4 supported present targets (0265 USB/BT + 0324 USB/BT).");
        AssertEqual(4, invokedInstanceIds.Count, "Expected restart executor to be called exactly 4 times.");
        AssertTrue(invokedInstanceIds.Contains(usb0265.InstanceId), "Expected 0265 USB MI_01 to be restarted.");
        AssertTrue(invokedInstanceIds.Contains(usb0324.InstanceId), "Expected 0324 USB MI_01 to be restarted.");
        AssertTrue(invokedInstanceIds.Contains(bt0265.InstanceId), "Expected 0265 BT Col01 to be restarted.");
        AssertTrue(invokedInstanceIds.Contains(bt0324.InstanceId), "Expected 0324 BT Col01 to be restarted.");
        AssertFalse(invokedInstanceIds.Contains(compositeParent0265.InstanceId), "Composite parent must never be restarted.");
        AssertFalse(invokedInstanceIds.Contains(bt0324NullCol02.InstanceId), "Bluetooth Col02 null device must never be restarted.");
        AssertFalse(invokedInstanceIds.Contains(phantom0265.InstanceId), "Phantom device must never be restarted.");
        AssertFalse(invokedInstanceIds.Contains(unrelatedHid.InstanceId), "Unrelated HID device must never be restarted.");
    }

    private static void TestRestartTargetPreviewFormatting()
    {
        var targets = new[]
        {
            new PnpDeviceInfo
            {
                InstanceId = @"USB\VID_05AC&PID_0324&MI_01\6&22222222&0&0001",
                FriendlyName = "Apple USB Precision Touchpad Device (User-mode)",
                Transport = "USB",
                Service = "WUDFRd",
                IsPresent = true
            }
        };

        string preview = PnpHardwareIdMatcher.FormatRestartTargetsPreview(targets);
        AssertTrue(preview.Contains("[USB]"), "Preview must show transport.");
        AssertTrue(preview.Contains("Apple USB Precision Touchpad Device (User-mode)"), "Preview must show friendly name.");
        AssertTrue(preview.Contains(@"USB\VID_05AC&PID_0324&MI_01\6&22222222&0&0001"), "Preview must show exact instance ID.");
    }

    private static void TestSetupApiExtractor0265And0324()
    {
        string sampleLog = string.Join("\n", new[]
        {
            ">>>  [Device Install - HID\\VID_046D&PID_C52B\\1]",
            "     Unrelated Logitech HID mouse",
            "<<<  [Exit status: SUCCESS]",
            ">>>  [Device Install - USB\\VID_05AC&PID_0265&MI_01\\6&1111&0&0001]",
            "     Installing driver from C:\\Users\\Alice\\Desktop\\AmtPtpDevice.inf",
            "<<<  [Exit status: SUCCESS]",
            ">>>  [Device Install - USB\\VID_05AC&PID_0324&MI_01\\6&2222&0&0001]",
            "     Installing USB-C model driver",
            "<<<  [Exit status: SUCCESS]"
        });

        using StringReader reader = new StringReader(sampleLog);
        string excerpt = SetupApiLogExtractor.ExtractFromReader(reader);
        AssertTrue(excerpt.Contains("PID_0265"), "SetupAPI excerpt should include 0265 section.");
        AssertTrue(excerpt.Contains("PID_0324"), "SetupAPI excerpt should include 0324 section.");
        AssertFalse(excerpt.Contains("VID_046D"), "SetupAPI excerpt should exclude unrelated HID device.");
        AssertFalse(excerpt.Contains("Alice"), "SetupAPI excerpt should redact username path.");
    }

    private static void TestShippingInfAlignment()
    {
        string repoRoot = FindRepoRoot();
        string[] infPaths =
        {
            Path.Combine(repoRoot, "build", "AmtPtpDevice_AMD64.inf"),
            Path.Combine(repoRoot, "build", "AmtPtpDevice_ARM64.inf")
        };

        foreach (string infPath in infPaths)
        {
            AssertTrue(File.Exists(infPath), $"Expected shipping INF file at {infPath}");
            string[] lines = File.ReadAllLines(infPath);

            int matchedActiveCount = 0;
            int rejectedNullCount = 0;

            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.StartsWith(";") || !line.Contains("=", StringComparison.Ordinal))
                    continue;

                if (!line.Contains("0265", StringComparison.OrdinalIgnoreCase) &&
                    !line.Contains("0324", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int commaIdx = line.IndexOf(',');
                if (commaIdx < 0)
                    continue;

                string hwid = line.Substring(commaIdx + 1).Trim();
                if (line.Contains("AmtPtpHidFilter_NullDevice", StringComparison.OrdinalIgnoreCase))
                {
                    AssertFalse(PnpHardwareIdMatcher.MatchesSingleId(hwid), $"NullDevice in {Path.GetFileName(infPath)} must not be matched: {hwid}");
                    rejectedNullCount++;
                }
                else
                {
                    AssertTrue(PnpHardwareIdMatcher.MatchesSingleId(hwid), $"Active driver HWID in {Path.GetFileName(infPath)} must be matched: {hwid}");
                    matchedActiveCount++;
                }
            }

            AssertEqual(4, matchedActiveCount, $"Expected 4 active MT2 HWIDs (0265/0324 USB+BT) in {Path.GetFileName(infPath)}.");
            AssertEqual(2, rejectedNullCount, $"Expected 2 NullDevice HWIDs (0265/0324 Col02) in {Path.GetFileName(infPath)}.");
        }
    }

    private static void TestLocalizationParity()
    {
        string repoRoot = FindRepoRoot();
        string xmlPath = Path.Combine(repoRoot, "AmtPtpControlPanel.WinUI3", "AmtPtpControlPanel.Localization.xml");
        AssertTrue(File.Exists(xmlPath), $"Expected localization XML at {xmlPath}");

        XDocument doc = XDocument.Load(xmlPath);
        List<XElement> languages = doc.Root!.Elements("Language").ToList();
        AssertEqual(10, languages.Count, "Expected 10 languages in Localization XML.");

        XElement en = languages.First(l => (string?)l.Attribute("id") == "en");
        HashSet<string> enKeys = en.Elements("String").Select(s => (string)s.Attribute("id")!).ToHashSet();

        foreach (XElement lang in languages)
        {
            string code = (string)lang.Attribute("id")!;
            HashSet<string> keys = lang.Elements("String").Select(s => (string)s.Attribute("id")!).ToHashSet();
            AssertTrue(enKeys.SetEquals(keys), $"Key mismatch for language '{code}'. Missing: {string.Join(", ", enKeys.Except(keys))}");
        }
    }

    private static async Task TestFakePnpTransientEnableFailureRecovers()
    {
        var target = new PnpDeviceInfo
        {
            InstanceId = @"USB\VID_05AC&PID_0324&MI_01\6&22222222&0&0001",
            FriendlyName = "Apple USB Precision Touchpad Device (User-mode)",
            Transport = "USB",
            Service = "WUDFRd",
            IsPresent = true,
            HardwareIds = new[] { @"USB\VID_05AC&PID_0324&MI_01" }
        };

        var fake = new FakePnpBackend(
            locateResults: new[]
            {
                (PnpDeviceService.CR_SUCCESS, 100u),
                (PnpDeviceService.CR_SUCCESS, 101u)
            },
            disableResults: new[] { PnpDeviceService.CR_SUCCESS },
            enableResults: new[]
            {
                PnpDeviceService.CR_INVALID_DEVNODE,
                PnpDeviceService.CR_SUCCESS
            });

        var options = new PnpRestartOptions
        {
            MaxEnableRetries = 3,
            PostDisableDelayMs = 0,
            EnableRetryDelayMs = 0
        };

        PnpRestartResult result = await PnpDeviceService.RestartTrackpadDriversAsync(
            new[] { target },
            TimeSpan.FromSeconds(5),
            fake,
            options);

        AssertTrue(result.AllSucceeded, "Expected transient CM_Enable_DevNode failure to recover on retry.");
        AssertFalse(result.AnyRemainsDisabled, "Recovered device should not be flagged as RemainsDisabled.");
        AssertEqual(1, result.Outcomes.Count, "Expected single outcome.");
        PnpDeviceRestartOutcome outcome = result.Outcomes[0];
        AssertEqual(2, outcome.EnableAttempts, "Expected 2 enable attempts (initial failure + 1 retry).");
        AssertEqual(2, fake.LocatedInstanceIds.Count, "Expected LocateDevNode to be called initially and again on retry.");
        AssertEqual(target.InstanceId, fake.LocatedInstanceIds[0], "Initial LocateDevNode must target exact instance ID.");
        AssertEqual(target.InstanceId, fake.LocatedInstanceIds[1], "Retry LocateDevNode must re-locate exact instance ID.");
        AssertEqual(100u, fake.EnabledDevInsts[0], "Initial enable should use original devInst.");
        AssertEqual(101u, fake.EnabledDevInsts[1], "Retry enable must use re-located devInst.");
    }

    private static async Task TestFakePnpTransientLocateAndEnableRecovers()
    {
        var target = new PnpDeviceInfo
        {
            InstanceId = @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0265&COL01\8&33333333&0&0000",
            FriendlyName = "Apple Multi-touch Trackpad HID Filter",
            Transport = "Bluetooth",
            Service = "AmtPtpHidFilter",
            IsPresent = true,
            HardwareIds = new[] { @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0265&Col01" }
        };

        var fake = new FakePnpBackend(
            locateResults: new[]
            {
                (PnpDeviceService.CR_SUCCESS, 200u),
                (PnpDeviceService.CR_NO_SUCH_DEVNODE, 0u),
                (PnpDeviceService.CR_SUCCESS, 202u)
            },
            disableResults: new[] { PnpDeviceService.CR_SUCCESS },
            enableResults: new[]
            {
                PnpDeviceService.CR_NO_SUCH_DEVNODE,
                PnpDeviceService.CR_SUCCESS
            });

        var options = new PnpRestartOptions
        {
            MaxEnableRetries = 3,
            PostDisableDelayMs = 0,
            EnableRetryDelayMs = 0
        };

        PnpRestartResult result = await PnpDeviceService.RestartTrackpadDriversAsync(
            new[] { target },
            TimeSpan.FromSeconds(5),
            fake,
            options);

        AssertTrue(result.AllSucceeded, "Expected transient locate + enable failure to recover within bounded retries.");
        AssertFalse(result.AnyRemainsDisabled, "Recovered Bluetooth device should not be flagged as RemainsDisabled.");
        AssertEqual(3, result.Outcomes[0].EnableAttempts, "Expected 3 total attempts (initial enable fail + locate fail + locate/enable success).");
        AssertEqual(3, fake.LocatedInstanceIds.Count, "Expected exact instance to be located 3 times.");
        AssertTrue(fake.LocatedInstanceIds.All(id => id == target.InstanceId), "All locate calls must target the exact instance ID.");
        AssertEqual(202u, fake.EnabledDevInsts.Last(), "Final enable must use the newly re-located devInst.");
    }

    private static async Task TestFakePnpPersistentEnableFailureRemainsDisabledWithGuidance()
    {
        var target = new PnpDeviceInfo
        {
            InstanceId = @"USB\VID_05AC&PID_0265&MI_01\6&11111111&0&0001",
            FriendlyName = "Apple USB Precision Touchpad Device (User-mode)",
            Transport = "USB",
            Service = "WUDFRd",
            IsPresent = true,
            HardwareIds = new[] { @"USB\VID_05AC&PID_0265&MI_01" }
        };

        var fake = new FakePnpBackend(
            locateResults: new[]
            {
                (PnpDeviceService.CR_SUCCESS, 300u),
                (PnpDeviceService.CR_SUCCESS, 301u),
                (PnpDeviceService.CR_SUCCESS, 302u),
                (PnpDeviceService.CR_SUCCESS, 303u),
                (PnpDeviceService.CR_SUCCESS, 303u) // post-retry status check
            },
            disableResults: new[] { PnpDeviceService.CR_SUCCESS },
            enableResults: new[]
            {
                PnpDeviceService.CR_ACCESS_DENIED,
                PnpDeviceService.CR_ACCESS_DENIED,
                PnpDeviceService.CR_ACCESS_DENIED,
                PnpDeviceService.CR_ACCESS_DENIED
            },
            statusResult: (PnpDeviceService.CR_SUCCESS, PnpStatusFormatter.DN_HAS_PROBLEM, 22u));

        var options = new PnpRestartOptions
        {
            MaxEnableRetries = 3,
            PostDisableDelayMs = 0,
            EnableRetryDelayMs = 0
        };

        PnpRestartResult result = await PnpDeviceService.RestartTrackpadDriversAsync(
            new[] { target },
            TimeSpan.FromSeconds(5),
            fake,
            options);

        AssertFalse(result.AllSucceeded, "Persistent enable failure must not succeed.");
        AssertTrue(result.AnyRemainsDisabled, "Persistent enable failure after disable must set AnyRemainsDisabled.");
        PnpDeviceRestartOutcome outcome = result.Outcomes[0];
        AssertTrue(outcome.RemainsDisabled, "Outcome must report RemainsDisabled.");
        AssertEqual(4, outcome.EnableAttempts, "Retries must be strictly bounded to 1 initial + 3 retries = 4 attempts.");
        AssertEqual(4, fake.EnabledDevInsts.Count, "EnableDevNode must be called exactly 4 times.");
        AssertTrue(outcome.Message.Contains("Code 22", StringComparison.OrdinalIgnoreCase), "Message should include Code 22 status from GetDevNodeStatus.");
        AssertTrue(outcome.RecoveryGuidance.Contains("devmgmt.msc", StringComparison.OrdinalIgnoreCase), "Recovery guidance must reference Device Manager (devmgmt.msc).");
        AssertTrue(outcome.RecoveryGuidance.Contains("pnputil /enable-device", StringComparison.OrdinalIgnoreCase), "Recovery guidance must include pnputil /enable-device command.");
        AssertTrue(outcome.RecoveryGuidance.Contains(target.InstanceId, StringComparison.Ordinal), "Recovery guidance must include exact disabled instance ID.");
        AssertTrue(outcome.RecoveryGuidance.Contains("USB", StringComparison.OrdinalIgnoreCase), "Recovery guidance should include USB reconnect advice.");
    }

    private static async Task TestFakePnpDisableFailureDoesNotRetryEnable()
    {
        var target = new PnpDeviceInfo
        {
            InstanceId = @"USB\VID_05AC&PID_0265&MI_01\6&11111111&0&0001",
            FriendlyName = "Apple USB Precision Touchpad Device (User-mode)",
            Transport = "USB",
            Service = "WUDFRd",
            IsPresent = true,
            HardwareIds = new[] { @"USB\VID_05AC&PID_0265&MI_01" }
        };

        var fake = new FakePnpBackend(
            locateResults: new[] { (PnpDeviceService.CR_SUCCESS, 400u) },
            disableResults: new[] { PnpDeviceService.CR_NOT_DISABLEABLE },
            enableResults: Array.Empty<uint>());

        var options = new PnpRestartOptions
        {
            MaxEnableRetries = 3,
            PostDisableDelayMs = 0,
            EnableRetryDelayMs = 0
        };

        PnpRestartResult result = await PnpDeviceService.RestartTrackpadDriversAsync(
            new[] { target },
            TimeSpan.FromSeconds(5),
            fake,
            options);

        AssertFalse(result.AllSucceeded, "Disable failure must not succeed.");
        AssertFalse(result.AnyRemainsDisabled, "Device was never disabled, so AnyRemainsDisabled must be false.");
        PnpDeviceRestartOutcome outcome = result.Outcomes[0];
        AssertFalse(outcome.RemainsDisabled, "Outcome must not report RemainsDisabled when disable failed.");
        AssertEqual(0, outcome.EnableAttempts, "EnableDevNode must not be attempted when disable failed.");
        AssertEqual(0, fake.EnabledDevInsts.Count, "Fake backend should record 0 enable calls.");
    }

    private static async Task TestFakePnpDelayedDisableReportsUnknownAndHoldsGuardUntilExit()
    {
        var target = new PnpDeviceInfo
        {
            InstanceId = @"USB\VID_05AC&PID_0324&MI_01\6&22222222&0&0001",
            FriendlyName = "Apple USB Precision Touchpad Device (User-mode)",
            Transport = "USB",
            Service = "WUDFRd",
            IsPresent = true,
            HardwareIds = new[] { @"USB\VID_05AC&PID_0324&MI_01" }
        };

        using ManualResetEventSlim disableEntered = new ManualResetEventSlim(false);
        using ManualResetEventSlim releaseDisable = new ManualResetEventSlim(false);

        var fake = new FakePnpBackend(
            locateResults: new[] { (PnpDeviceService.CR_SUCCESS, 500u) },
            disableResults: new[] { PnpDeviceService.CR_SUCCESS },
            enableResults: new[] { PnpDeviceService.CR_SUCCESS },
            onDisable: () =>
            {
                disableEntered.Set();
                releaseDisable.Wait(TimeSpan.FromSeconds(5));
            });

        var coordinator = new PnpRestartCoordinator();
        var options = new PnpRestartOptions
        {
            MaxEnableRetries = 2,
            PostDisableDelayMs = 0,
            EnableRetryDelayMs = 0,
            TimeoutGracePeriod = TimeSpan.FromMilliseconds(40),
            RecoveryBudget = TimeSpan.FromSeconds(1)
        };

        PnpRestartResult result = await coordinator.RestartTrackpadDriversAsync(
            new[] { target },
            TimeSpan.FromMilliseconds(60),
            fake,
            options);

        AssertTrue(disableEntered.IsSet, "DisableDevNode should have been entered before timing out.");
        AssertTrue(result.TimedOut, "Delayed disable should time out.");
        AssertFalse(result.AllSucceeded, "Delayed disable must not report AllSucceeded.");
        AssertTrue(result.WorkerStillRunning, "Result must report WorkerStillRunning while DisableDevNode is still blocked.");
        AssertFalse(result.AnyRemainsDisabled, "Unconfirmed delayed disable must NOT report AnyRemainsDisabled.");
        AssertTrue(result.AnyDisabledStateUnknown, "Unconfirmed delayed disable must report AnyDisabledStateUnknown.");
        AssertEqual(1, result.Outcomes.Count, "Expected single outcome.");
        AssertEqual(PnpDeviceDisabledState.Unknown, result.Outcomes[0].DisabledState, "Outcome DisabledState must be Unknown before disable is confirmed.");
        AssertFalse(result.Outcomes[0].RemainsDisabled, "Outcome RemainsDisabled must be false when disable is not confirmed.");
        AssertTrue(result.Outcomes[0].WorkerStillRunning, "Outcome must report WorkerStillRunning.");
        AssertTrue(coordinator.IsRestartInProgress, "Single-flight guard must stay held while delayed disable worker is still running.");

        // Release the delayed disable and verify the worker still runs bounded re-enable recovery before releasing the guard.
        releaseDisable.Set();
        await coordinator.WaitForIdleAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

        AssertFalse(coordinator.IsRestartInProgress, "Single-flight guard must be released once the worker exits.");
        AssertEqual(1, fake.GetEnabledCount(), "Worker must still re-enable the device after a delayed disable eventually succeeds.");
    }

    private static async Task TestFakePnpTimeoutAfterDisableStillRunsBoundedRecovery()
    {
        var target = new PnpDeviceInfo
        {
            InstanceId = @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0324&COL01\8&44444444&0&0000",
            FriendlyName = "Apple Multi-touch Trackpad HID Filter",
            Transport = "Bluetooth",
            Service = "AmtPtpHidFilter",
            IsPresent = true,
            HardwareIds = new[] { @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0324&Col01" }
        };

        using CancellationTokenSource outerCts = new CancellationTokenSource();

        var fake = new FakePnpBackend(
            locateResults: new[]
            {
                (PnpDeviceService.CR_SUCCESS, 600u),
                (PnpDeviceService.CR_SUCCESS, 601u)
            },
            disableResults: new[] { PnpDeviceService.CR_SUCCESS },
            enableResults: new[]
            {
                PnpDeviceService.CR_INVALID_DEVNODE,
                PnpDeviceService.CR_SUCCESS
            },
            onDisable: () =>
            {
                // Cancel the outer token right as disable completes, before enable attempts run.
                outerCts.Cancel();
            });

        var coordinator = new PnpRestartCoordinator();
        var options = new PnpRestartOptions
        {
            MaxEnableRetries = 3,
            PostDisableDelayMs = 0,
            EnableRetryDelayMs = 0,
            TimeoutGracePeriod = TimeSpan.FromMilliseconds(40),
            RecoveryBudget = TimeSpan.FromSeconds(2)
        };

        PnpRestartResult result = await coordinator.RestartTrackpadDriversAsync(
            new[] { target },
            TimeSpan.FromSeconds(5),
            fake,
            options,
            outerCts.Token);

        AssertTrue(result.AllSucceeded, "Outer cancellation after confirmed disable must not stop bounded recovery from succeeding.");
        AssertFalse(result.AnyRemainsDisabled, "Recovered device must not remain disabled.");
        AssertEqual(2, result.Outcomes[0].EnableAttempts, "Recovery must still perform the retry enable attempt after outer cancellation.");
        AssertEqual(2, fake.GetEnabledCount(), "EnableDevNode must be called twice despite outer cancellation.");
        AssertFalse(coordinator.IsRestartInProgress, "Single-flight guard must be released once recovery finishes.");
    }

    private static async Task TestFakePnpTimeoutAfterDisableRespectsBoundedRecoveryBudgetAndConfirmedDisabled()
    {
        var target = new PnpDeviceInfo
        {
            InstanceId = @"USB\VID_05AC&PID_0265&MI_01\6&11111111&0&0001",
            FriendlyName = "Apple USB Precision Touchpad Device (User-mode)",
            Transport = "USB",
            Service = "WUDFRd",
            IsPresent = true,
            HardwareIds = new[] { @"USB\VID_05AC&PID_0265&MI_01" }
        };

        using CancellationTokenSource outerCts = new CancellationTokenSource();

        var fake = new FakePnpBackend(
            locateResults: Enumerable.Range(0, 15).Select(i => (PnpDeviceService.CR_SUCCESS, (uint)(700 + i))),
            disableResults: new[] { PnpDeviceService.CR_SUCCESS },
            enableResults: Enumerable.Repeat(PnpDeviceService.CR_ACCESS_DENIED, 15),
            statusResult: (PnpDeviceService.CR_SUCCESS, PnpStatusFormatter.DN_HAS_PROBLEM, 22u),
            onDisable: () => outerCts.Cancel(),
            respectSleepDelay: true);

        var coordinator = new PnpRestartCoordinator();
        var options = new PnpRestartOptions
        {
            MaxEnableRetries = 10,
            PostDisableDelayMs = 0,
            EnableRetryDelayMs = 60,
            TimeoutGracePeriod = TimeSpan.FromMilliseconds(40),
            RecoveryBudget = TimeSpan.FromMilliseconds(110)
        };

        PnpRestartResult result = await coordinator.RestartTrackpadDriversAsync(
            new[] { target },
            TimeSpan.FromSeconds(5),
            fake,
            options,
            outerCts.Token);

        AssertFalse(result.AllSucceeded, "Recovery exhausted by RecoveryBudget must not succeed.");
        AssertTrue(result.AnyRemainsDisabled, "Exhausted recovery after confirmed disable must report AnyRemainsDisabled.");
        PnpDeviceRestartOutcome outcome = result.Outcomes[0];
        AssertEqual(PnpDeviceDisabledState.ConfirmedDisabled, outcome.DisabledState, "Outcome must report ConfirmedDisabled.");
        AssertTrue(outcome.RemainsDisabled, "Outcome must report RemainsDisabled=true.");
        AssertTrue(outcome.TimedOut, "Outcome must report TimedOut when RecoveryBudget expires.");
        AssertTrue(outcome.EnableAttempts >= 1 && outcome.EnableAttempts < 11, $"RecoveryBudget must bound attempts before exhausting all 11 retries (actual: {outcome.EnableAttempts}).");
        AssertFalse(coordinator.IsRestartInProgress, "Single-flight guard must be released after bounded recovery exits.");
    }

    private static async Task TestFakePnpSecondClickRejectedWhileWorkerRunningAndAllowedAfterExit()
    {
        var target = new PnpDeviceInfo
        {
            InstanceId = @"USB\VID_05AC&PID_0324&MI_01\6&22222222&0&0001",
            FriendlyName = "Apple USB Precision Touchpad Device (User-mode)",
            Transport = "USB",
            Service = "WUDFRd",
            IsPresent = true,
            HardwareIds = new[] { @"USB\VID_05AC&PID_0324&MI_01" }
        };

        using ManualResetEventSlim enableEntered = new ManualResetEventSlim(false);
        using ManualResetEventSlim releaseEnable = new ManualResetEventSlim(false);
        int enableCallIndex = 0;

        var fake = new FakePnpBackend(
            locateResults: new[]
            {
                (PnpDeviceService.CR_SUCCESS, 800u),
                (PnpDeviceService.CR_SUCCESS, 801u)
            },
            disableResults: new[]
            {
                PnpDeviceService.CR_SUCCESS,
                PnpDeviceService.CR_SUCCESS
            },
            enableResults: new[]
            {
                PnpDeviceService.CR_SUCCESS,
                PnpDeviceService.CR_SUCCESS
            },
            onEnable: () =>
            {
                if (Interlocked.Increment(ref enableCallIndex) == 1)
                {
                    enableEntered.Set();
                    releaseEnable.Wait(TimeSpan.FromSeconds(5));
                }
            });

        var coordinator = new PnpRestartCoordinator();
        var options = new PnpRestartOptions
        {
            MaxEnableRetries = 1,
            PostDisableDelayMs = 0,
            EnableRetryDelayMs = 0,
            TimeoutGracePeriod = TimeSpan.FromMilliseconds(30),
            RecoveryBudget = TimeSpan.FromMilliseconds(60)
        };

        // First click: Disable succeeds, then Enable hangs past timeout + RecoveryBudget.
        PnpRestartResult firstResult = await coordinator.RestartTrackpadDriversAsync(
            new[] { target },
            TimeSpan.FromMilliseconds(40),
            fake,
            options);

        AssertTrue(enableEntered.IsSet, "First restart should have reached EnableDevNode.");
        AssertTrue(firstResult.TimedOut, "First restart should report TimedOut.");
        AssertTrue(firstResult.WorkerStillRunning, "First restart should report WorkerStillRunning.");
        AssertTrue(firstResult.AnyRemainsDisabled, "Timeout after confirmed disable must report AnyRemainsDisabled.");
        AssertEqual(PnpDeviceDisabledState.ConfirmedDisabled, firstResult.Outcomes[0].DisabledState, "Outcome must be ConfirmedDisabled after confirmed disable.");
        AssertTrue(coordinator.IsRestartInProgress, "Single-flight guard must stay held while EnableDevNode worker is still blocked.");

        // Second click while worker is still running must be rejected without touching PnP.
        PnpRestartResult secondResult = await coordinator.RestartTrackpadDriversAsync(
            new[] { target },
            TimeSpan.FromSeconds(5),
            fake,
            options);

        AssertTrue(secondResult.AlreadyInProgress, "Second click while worker is running must be rejected with AlreadyInProgress=true.");
        AssertTrue(secondResult.WorkerStillRunning, "Second click result should indicate worker is still running.");
        AssertFalse(secondResult.AllSucceeded, "Rejected second click must not succeed.");
        AssertEqual(0, secondResult.MatchedCount, "Rejected second click must not run any target outcomes.");
        AssertEqual(1, fake.GetDisabledCount(), "Second click must not invoke DisableDevNode while first worker is still running.");

        // Unblock the first worker and wait for it to exit.
        releaseEnable.Set();
        await coordinator.WaitForIdleAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
        AssertFalse(coordinator.IsRestartInProgress, "Single-flight guard must be released once the first worker exits.");

        // Third click after worker exit must proceed normally.
        PnpRestartResult thirdResult = await coordinator.RestartTrackpadDriversAsync(
            new[] { target },
            TimeSpan.FromSeconds(5),
            fake,
            options);

        AssertTrue(thirdResult.AllSucceeded, "Restart after previous worker exited should succeed.");
        AssertFalse(thirdResult.AlreadyInProgress, "Restart after worker exit must not be marked AlreadyInProgress.");
        AssertEqual(2, fake.GetDisabledCount(), "Third click should execute a fresh PnP disable/enable cycle.");
    }

    private sealed class FakePnpBackend : IPnpBackend
    {
        private readonly object _sync = new object();
        private readonly Queue<(uint Cr, uint DevInst)> _locateQueue;
        private readonly Queue<uint> _disableQueue;
        private readonly Queue<uint> _enableQueue;
        private readonly (uint Cr, uint StatusFlags, uint ProblemCode) _statusResult;
        private readonly Action? _onDisable;
        private readonly Action? _onEnable;
        private readonly bool _respectSleepDelay;

        public List<string> LocatedInstanceIds { get; } = new List<string>();
        public List<uint> DisabledDevInsts { get; } = new List<uint>();
        public List<uint> EnabledDevInsts { get; } = new List<uint>();
        public List<int> SleepDelaysMs { get; } = new List<int>();

        public FakePnpBackend(
            IEnumerable<(uint Cr, uint DevInst)> locateResults,
            IEnumerable<uint> disableResults,
            IEnumerable<uint> enableResults,
            (uint Cr, uint StatusFlags, uint ProblemCode)? statusResult = null,
            Action? onDisable = null,
            Action? onEnable = null,
            bool respectSleepDelay = false)
        {
            _locateQueue = new Queue<(uint, uint)>(locateResults);
            _disableQueue = new Queue<uint>(disableResults);
            _enableQueue = new Queue<uint>(enableResults);
            _statusResult = statusResult ?? (PnpDeviceService.CR_NO_SUCH_DEVNODE, 0u, 0u);
            _onDisable = onDisable;
            _onEnable = onEnable;
            _respectSleepDelay = respectSleepDelay;
        }

        public int GetDisabledCount()
        {
            lock (_sync)
            {
                return DisabledDevInsts.Count;
            }
        }

        public int GetEnabledCount()
        {
            lock (_sync)
            {
                return EnabledDevInsts.Count;
            }
        }

        public uint LocateDevNode(string instanceId, uint flags, out uint devInst)
        {
            lock (_sync)
            {
                LocatedInstanceIds.Add(instanceId);
                if (_locateQueue.Count > 0)
                {
                    (uint cr, uint inst) = _locateQueue.Dequeue();
                    devInst = inst;
                    return cr;
                }

                devInst = 0;
                return PnpDeviceService.CR_NO_SUCH_DEVNODE;
            }
        }

        public uint DisableDevNode(uint devInst, uint flags)
        {
            uint result;
            lock (_sync)
            {
                DisabledDevInsts.Add(devInst);
                result = _disableQueue.Count > 0 ? _disableQueue.Dequeue() : PnpDeviceService.CR_SUCCESS;
            }

            _onDisable?.Invoke();
            return result;
        }

        public uint EnableDevNode(uint devInst, uint flags)
        {
            uint result;
            lock (_sync)
            {
                EnabledDevInsts.Add(devInst);
                result = _enableQueue.Count > 0 ? _enableQueue.Dequeue() : PnpDeviceService.CR_ACCESS_DENIED;
            }

            _onEnable?.Invoke();
            return result;
        }

        public uint GetDevNodeStatus(uint devInst, out uint statusFlags, out uint problemCode)
        {
            statusFlags = _statusResult.StatusFlags;
            problemCode = _statusResult.ProblemCode;
            return _statusResult.Cr;
        }

        public void Sleep(int milliseconds, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                SleepDelaysMs.Add(milliseconds);
            }

            if (_respectSleepDelay && milliseconds > 0)
            {
                cancellationToken.WaitHandle.WaitOne(milliseconds);
            }
        }
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "build")) &&
                Directory.Exists(Path.Combine(dir.FullName, "AmtPtpControlPanel.WinUI3")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    private static async Task RunAsync(string name, Func<Task> test)
    {
        try
        {
            await test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void AssertFalse(bool condition, string message)
    {
        if (condition)
            throw new InvalidOperationException(message);
    }

    private static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{message} (expected: {expected}, actual: {actual})");
    }
}
