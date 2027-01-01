using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using AmtPtpControlPanel.Shared;
using AmtPtpControlPanel.WinUI3;
using AmtPtpControlPanel.WinUI3.Tests;
using Xunit;

[Collection("TempPath")]
public sealed class DiagnosticsTests
{
    [Fact]
    public void TestSupportedUsbIds()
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

    [Fact]
    public void TestSupportedBluetoothIds()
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

    [Fact]
    public void TestRejectsCompositeSiblings()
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

    [Fact]
    public void TestRejectsUnrelatedHidDevices()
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

    [Fact]
    public async Task TestRestartOrchestrationWithoutHardware()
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

    [Fact]
    public void TestRestartTargetPreviewFormatting()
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

    [Fact]
    public void TestSettingsSnapshot()
    {
        var registry = new InMemoryRegistry();
        var usb = registry.EnsurePath(SettingsService.UmdfParametersPath);
        var bt = registry.EnsurePath(SettingsService.FilterParametersPath);
        usb.Values["PalmRejection"] = 0;
        bt.Values["PalmRejection"] = 1;
        usb.Values["ThreeFingerDragReleaseDelayMs"] = 120;
        bt.Values["ThreeFingerDragReleaseDelayMs"] = 725;
        registry.OnGetValue = (path, name) =>
            path == usb.Path && name == "ThreeFingerDragReleaseDelayMs" ? new IOException("Read failed") : null;
        bool writable = false;
        registry.OnOpenSubKey = (path, write) => { writable |= write; return null; };
        var snapshot = SettingsService.LoadDiagnosticSnapshot(registry);
        AssertFalse(writable, "Diagnostics requested write access.");
        AssertTrue(snapshot.UsbParametersKeyPresent && snapshot.BluetoothParametersKeyPresent, "Expected both stores.");
        AssertEqual(0, snapshot.Effective.PalmRejection, "USB value must take precedence.");
        AssertEqual(1, snapshot.BluetoothValues["PalmRejection"], "Conflicting BT value must remain visible.");
        AssertTrue(snapshot.UsbValues["ThreeFingerDragReleaseDelayMs"] == null, "Failed read must remain unknown.");
        AssertEqual(725, snapshot.Effective.ThreeFingerDragReleaseDelayMs, "Expected Bluetooth fallback.");
        AssertEqual(120, usb.Values["ThreeFingerDragReleaseDelayMs"], "Read failure must not trigger sync.");
    }

    [Fact]
    public void TestSetupApiExtractor0265And0324()
    {
        string sampleLog = string.Join("\n", new[]
        {
            ">>>  [Device Install - HID\\VID_046D&PID_C52B\\1]",
            "     Unrelated Logitech HID mouse",
            "<<<  [Exit status: SUCCESS]",
            @">>>  [Device Install - USB\VID_1234&PID_0324\PRINTER9999]",
            "     Same PID, different vendor",
            "<<<  [Exit status: SUCCESS]",
            @">>>  [Device Install - USB\VID_05AC&PID_FFFF\OTHER]",
            "     Same vendor, different PID",
            "<<<  [Exit status: SUCCESS]",
            @">>>  [Device Install - HID\VID&0001004C_PID&0265&Col01\BTTARGET]",
            "<<<  [Exit status: SUCCESS]",
            ">>>  [Device Install - USB\\VID_05AC&PID_0265&MI_01\\6&1111&0&0001]",
            "     Installing driver from C:\\Users\\Example User\\Desktop\\AmtPtpDevice.inf",
            "<<<  [Exit status: SUCCESS]",
            ">>>  [Device Install - USB\\VID_05AC&PID_0324&MI_01\\DEMO123456]",
            "     dvi: Device Interface: \\\\?\\USB#VID_05AC&PID_0324&MI_01#DEMO123456#{a5dcbf10-6530-11d2-901f-00c04fb951ed}",
            "     Installing USB-C model driver",
            "<<<  [Exit status: SUCCESS]"
        });

        using StringReader reader = new StringReader(sampleLog);
        string excerpt = SetupApiLogExtractor.ExtractFromReader(reader);
        AssertTrue(excerpt.Contains("PID_0265"), "SetupAPI excerpt should include 0265 section.");
        AssertTrue(excerpt.Contains("PID_0324"), "SetupAPI excerpt should include 0324 section.");
        AssertFalse(excerpt.Contains("VID_1234"), "SetupAPI must not match a product ID alone.");
        AssertFalse(excerpt.Contains("PID_FFFF"), "SetupAPI must not match an Apple vendor ID alone.");
        AssertTrue(excerpt.Contains("VID&0001004C_PID&0265"), "SetupAPI must retain the Bluetooth trackpad.");
        AssertFalse(excerpt.Contains("VID_046D"), "SetupAPI excerpt should exclude unrelated HID device.");
        AssertFalse(excerpt.Contains("Example", StringComparison.OrdinalIgnoreCase), "SetupAPI excerpt should redact spaced username prefix.");
        AssertFalse(excerpt.Contains("User", StringComparison.Ordinal) && excerpt.Contains(@"Users\<REDACTED> User", StringComparison.Ordinal), "SetupAPI excerpt must not retain trailing words of spaced profile segment.");
        AssertTrue(excerpt.Contains(@"C:\Users\<REDACTED>\Desktop\AmtPtpDevice.inf", StringComparison.Ordinal), "SetupAPI excerpt should redact full profile segment including spaces.");
        AssertFalse(excerpt.Contains("DEMO123456", StringComparison.OrdinalIgnoreCase), "SetupAPI excerpt should redact USB device-specific instance suffix.");
        AssertFalse(excerpt.Contains("6&1111&0&0001", StringComparison.OrdinalIgnoreCase), "SetupAPI excerpt should redact PnP instance suffix.");
        AssertTrue(excerpt.Contains(@"USB\VID_05AC&PID_0324&MI_01\<REDACTED>", StringComparison.Ordinal), "SetupAPI excerpt should preserve USB VID/PID/MI_01 prefix.");
        AssertTrue(excerpt.Contains(@"USB#VID_05AC&PID_0324&MI_01#<REDACTED>#", StringComparison.Ordinal), "SetupAPI excerpt should redact # interface path suffix.");
    }

    [Fact]
    public void TestShippingInfAlignment()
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

    [Fact]
    public void TestLocalizationParity()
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

    [Fact]
    public async Task TestFakePnpTransientEnableFailureRecovers()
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

    [Fact]
    public async Task TestFakePnpTransientLocateAndEnableRecovers()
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

    [Fact]
    public async Task TestFakePnpPersistentEnableFailureRemainsDisabledWithGuidance()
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

    [Fact]
    public void TestConfigRetConstantsAndFormatterMatchWindowsSdk()
    {
        // Independent literals from Windows SDK cfgmgr32.h / cfg.h.
        const uint sdkCrNeedRestart = 0x00000022u;
        const uint sdkCrNoSuchRegistryKey = 0x0000002Eu;
        const uint sdkCmProbNeedRestart = 14u;

        AssertEqual(sdkCrNeedRestart, PnpDeviceService.CR_NEED_RESTART, "CR_NEED_RESTART must match Windows SDK cfgmgr32.h (0x00000022).");
        AssertEqual(sdkCrNoSuchRegistryKey, PnpDeviceService.CR_NO_SUCH_REGISTRY_KEY, "CR_NO_SUCH_REGISTRY_KEY must match Windows SDK cfgmgr32.h (0x0000002E).");
        AssertEqual(sdkCmProbNeedRestart, PnpDeviceService.CM_PROB_NEED_RESTART, "CM_PROB_NEED_RESTART must match Windows SDK cfg.h (14).");

        AssertEqual("CR_NEED_RESTART", PnpStatusFormatter.FormatConfigRet(sdkCrNeedRestart), "FormatConfigRet(0x22) must return CR_NEED_RESTART.");
        AssertEqual("CR_NO_SUCH_REGISTRY_KEY", PnpStatusFormatter.FormatConfigRet(sdkCrNoSuchRegistryKey), "FormatConfigRet(0x2E) must return CR_NO_SUCH_REGISTRY_KEY.");
        AssertTrue(PnpStatusFormatter.FormatProblemCode(sdkCmProbNeedRestart).Contains("Code 14", StringComparison.Ordinal), "FormatProblemCode(14) must describe Code 14.");
    }

    [Fact]
    public async Task TestFakePnpEnableNeedRestartSucceedsWithoutRetries()
    {
        // Independent Windows SDK cfgmgr32.h literal for CR_NEED_RESTART.
        const uint sdkCrNeedRestart = 0x00000022u;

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
                (PnpDeviceService.CR_SUCCESS, 310u),
                (PnpDeviceService.CR_SUCCESS, 311u),
                (PnpDeviceService.CR_SUCCESS, 312u),
                (PnpDeviceService.CR_SUCCESS, 313u),
                (PnpDeviceService.CR_SUCCESS, 313u)
            },
            disableResults: new[] { PnpDeviceService.CR_SUCCESS },
            enableResults: new[]
            {
                sdkCrNeedRestart,
                sdkCrNeedRestart,
                sdkCrNeedRestart,
                sdkCrNeedRestart
            },
            statusResult: (PnpDeviceService.CR_SUCCESS, PnpStatusFormatter.DN_HAS_PROBLEM, 14u));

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

        AssertTrue(result.AllSucceeded, "CR_NEED_RESTART (0x22) result must report AllSucceeded = true.");
        AssertTrue(result.AnyRequiresReboot, "CR_NEED_RESTART (0x22) result must set AnyRequiresReboot = true.");
        AssertFalse(result.AnyRemainsDisabled, "CR_NEED_RESTART (0x22) result must not set AnyRemainsDisabled.");
        AssertEqual(1, result.Outcomes.Count, "Expected single outcome.");
        PnpDeviceRestartOutcome outcome = result.Outcomes[0];
        AssertEqual(1, outcome.EnableAttempts, "CR_NEED_RESTART (0x22) must stop immediately on attempt 1 without extra retries.");
        AssertEqual(1, fake.EnabledDevInsts.Count, "EnableDevNode must be called only once on CR_NEED_RESTART (0x22).");
        AssertTrue(outcome.Succeeded, "CR_NEED_RESTART (0x22) outcome must report Succeeded = true.");
        AssertTrue(outcome.RequiresReboot, "CR_NEED_RESTART (0x22) outcome must report RequiresReboot = true.");
        AssertFalse(outcome.RemainsDisabled, "CR_NEED_RESTART (0x22) outcome must not report RemainsDisabled.");
        AssertEqual(PnpDeviceDisabledState.NotDisabled, outcome.DisabledState, "CR_NEED_RESTART (0x22) outcome must report DisabledState.NotDisabled.");
        AssertTrue(outcome.Message.Contains("CR_NEED_RESTART", StringComparison.Ordinal), "Outcome message must format 0x22 as CR_NEED_RESTART.");
        AssertFalse(outcome.RecoveryGuidance.Contains("pnputil /enable-device", StringComparison.OrdinalIgnoreCase), "Reboot-required guidance must not suggest pnputil /enable-device.");
        AssertTrue(outcome.RecoveryGuidance.Contains("restart", StringComparison.OrdinalIgnoreCase), "Reboot-required guidance must instruct restarting Windows.");
    }

    [Fact]
    public async Task TestFakePnpNoSuchRegistryKeyIsNotTreatedAsNeedRestart()
    {
        // Independent Windows SDK cfgmgr32.h literal for CR_NO_SUCH_REGISTRY_KEY.
        const uint sdkCrNoSuchRegistryKey = 0x0000002Eu;

        var target = new PnpDeviceInfo
        {
            InstanceId = @"USB\VID_05AC&PID_0324&MI_01\6&22222222&0&0001",
            FriendlyName = "Apple USB Precision Touchpad Device (User-mode)",
            Transport = "USB",
            Service = "WUDFRd",
            IsPresent = true,
            HardwareIds = new[] { @"USB\VID_05AC&PID_0324&MI_01" }
        };

        // 1) CM_Enable_DevNode returning 0x2E must retry and fail as ConfirmedDisabled, never Succeeded/RequiresReboot.
        var enableFailFake = new FakePnpBackend(
            locateResults: new[]
            {
                (PnpDeviceService.CR_SUCCESS, 315u),
                (PnpDeviceService.CR_SUCCESS, 316u),
                (PnpDeviceService.CR_SUCCESS, 317u),
                (PnpDeviceService.CR_SUCCESS, 318u),
                (PnpDeviceService.CR_SUCCESS, 318u)
            },
            disableResults: new[] { PnpDeviceService.CR_SUCCESS },
            enableResults: new[]
            {
                sdkCrNoSuchRegistryKey,
                sdkCrNoSuchRegistryKey,
                sdkCrNoSuchRegistryKey,
                sdkCrNoSuchRegistryKey
            },
            statusResult: (PnpDeviceService.CR_SUCCESS, PnpStatusFormatter.DN_HAS_PROBLEM, 22u));

        var options = new PnpRestartOptions
        {
            MaxEnableRetries = 3,
            PostDisableDelayMs = 0,
            EnableRetryDelayMs = 0
        };

        PnpRestartResult enableFailResult = await PnpDeviceService.RestartTrackpadDriversAsync(
            new[] { target },
            TimeSpan.FromSeconds(5),
            enableFailFake,
            options);

        AssertFalse(enableFailResult.AllSucceeded, "CR_NO_SUCH_REGISTRY_KEY (0x2E) on enable must not succeed.");
        AssertFalse(enableFailResult.AnyRequiresReboot, "CR_NO_SUCH_REGISTRY_KEY (0x2E) on enable must not report AnyRequiresReboot.");
        AssertTrue(enableFailResult.AnyRemainsDisabled, "CR_NO_SUCH_REGISTRY_KEY (0x2E) on enable with Code 22 must report AnyRemainsDisabled.");
        PnpDeviceRestartOutcome enableFailOutcome = enableFailResult.Outcomes[0];
        AssertFalse(enableFailOutcome.Succeeded, "CR_NO_SUCH_REGISTRY_KEY (0x2E) outcome must report Succeeded = false.");
        AssertFalse(enableFailOutcome.RequiresReboot, "CR_NO_SUCH_REGISTRY_KEY (0x2E) outcome must report RequiresReboot = false.");
        AssertTrue(enableFailOutcome.RemainsDisabled, "CR_NO_SUCH_REGISTRY_KEY (0x2E) outcome must report RemainsDisabled = true.");
        AssertEqual(PnpDeviceDisabledState.ConfirmedDisabled, enableFailOutcome.DisabledState, "CR_NO_SUCH_REGISTRY_KEY (0x2E) outcome must report ConfirmedDisabled.");
        AssertEqual(4, enableFailOutcome.EnableAttempts, "CR_NO_SUCH_REGISTRY_KEY (0x2E) must exhaust all 4 enable attempts.");
        AssertEqual(4, enableFailFake.EnabledDevInsts.Count, "EnableDevNode must be called 4 times on CR_NO_SUCH_REGISTRY_KEY (0x2E).");
        AssertTrue(enableFailOutcome.Message.Contains("CR_NO_SUCH_REGISTRY_KEY", StringComparison.Ordinal), "Outcome message must format 0x2E as CR_NO_SUCH_REGISTRY_KEY.");
        AssertTrue(enableFailOutcome.RecoveryGuidance.Contains("pnputil /enable-device", StringComparison.OrdinalIgnoreCase), "ConfirmedDisabled guidance must include pnputil /enable-device.");

        // 2) CM_Disable_DevNode returning 0x2E must fail disable immediately without attempting enable.
        var disableFailFake = new FakePnpBackend(
            locateResults: new[] { (PnpDeviceService.CR_SUCCESS, 319u) },
            disableResults: new[] { sdkCrNoSuchRegistryKey },
            enableResults: Array.Empty<uint>());

        PnpRestartResult disableFailResult = await PnpDeviceService.RestartTrackpadDriversAsync(
            new[] { target },
            TimeSpan.FromSeconds(5),
            disableFailFake,
            options);

        AssertFalse(disableFailResult.AllSucceeded, "CR_NO_SUCH_REGISTRY_KEY (0x2E) on disable must not succeed.");
        AssertFalse(disableFailResult.AnyRequiresReboot, "CR_NO_SUCH_REGISTRY_KEY (0x2E) on disable must not report AnyRequiresReboot.");
        AssertFalse(disableFailResult.AnyRemainsDisabled, "Failed disable with 0x2E must not report AnyRemainsDisabled.");
        PnpDeviceRestartOutcome disableFailOutcome = disableFailResult.Outcomes[0];
        AssertEqual(0, disableFailOutcome.EnableAttempts, "EnableDevNode must not run when CM_Disable_DevNode fails with 0x2E.");
        AssertEqual(0, disableFailFake.EnabledDevInsts.Count, "Fake backend must record 0 enable calls when disable returns 0x2E.");
        AssertTrue(disableFailOutcome.Message.Contains("CR_NO_SUCH_REGISTRY_KEY", StringComparison.Ordinal), "Disable failure message must format 0x2E as CR_NO_SUCH_REGISTRY_KEY.");
    }

    [Fact]
    public async Task TestFakePnpPostRetryCode14ReportsRebootRequired()
    {
        // Independent Windows SDK cfg.h literal for CM_PROB_NEED_RESTART.
        const uint sdkCmProbNeedRestart = 14u;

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
                (PnpDeviceService.CR_SUCCESS, 320u),
                (PnpDeviceService.CR_SUCCESS, 321u),
                (PnpDeviceService.CR_SUCCESS, 322u),
                (PnpDeviceService.CR_SUCCESS, 323u),
                (PnpDeviceService.CR_SUCCESS, 323u)
            },
            disableResults: new[] { PnpDeviceService.CR_SUCCESS },
            enableResults: new[]
            {
                PnpDeviceService.CR_INVALID_DEVNODE,
                PnpDeviceService.CR_INVALID_DEVNODE,
                PnpDeviceService.CR_INVALID_DEVNODE,
                PnpDeviceService.CR_INVALID_DEVNODE
            },
            statusResult: (PnpDeviceService.CR_SUCCESS, PnpStatusFormatter.DN_HAS_PROBLEM, sdkCmProbNeedRestart));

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

        AssertTrue(result.AllSucceeded, "Post-retry Code 14 result must report AllSucceeded = true.");
        AssertTrue(result.AnyRequiresReboot, "Post-retry Code 14 result must set AnyRequiresReboot = true.");
        AssertFalse(result.AnyRemainsDisabled, "Post-retry Code 14 result must not set AnyRemainsDisabled.");
        AssertEqual(1, result.Outcomes.Count, "Expected single outcome.");
        PnpDeviceRestartOutcome outcome = result.Outcomes[0];
        AssertTrue(outcome.Succeeded, "Post-retry Code 14 status must report Succeeded = true.");
        AssertTrue(outcome.RequiresReboot, "Post-retry Code 14 status must report RequiresReboot = true.");
        AssertFalse(outcome.RemainsDisabled, "Post-retry Code 14 status must not report RemainsDisabled.");
        AssertEqual(PnpDeviceDisabledState.NotDisabled, outcome.DisabledState, "Post-retry Code 14 status must report DisabledState.NotDisabled.");
        AssertFalse(outcome.RecoveryGuidance.Contains("pnputil /enable-device", StringComparison.OrdinalIgnoreCase), "Code 14 guidance must not suggest pnputil /enable-device.");
        AssertTrue(outcome.RecoveryGuidance.Contains("restart", StringComparison.OrdinalIgnoreCase), "Code 14 guidance must instruct restarting Windows.");
    }

    [Fact]
    public async Task TestFakePnpDisableNeedRestartThenEnableAccessDeniedRemainsDisabled()
    {
        // Independent Windows SDK cfgmgr32.h literal for CR_NEED_RESTART.
        const uint sdkCrNeedRestart = 0x00000022u;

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
                (PnpDeviceService.CR_SUCCESS, 330u),
                (PnpDeviceService.CR_SUCCESS, 331u),
                (PnpDeviceService.CR_SUCCESS, 332u),
                (PnpDeviceService.CR_SUCCESS, 333u),
                (PnpDeviceService.CR_SUCCESS, 333u)
            },
            disableResults: new[] { sdkCrNeedRestart },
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

        AssertFalse(result.AllSucceeded, "Real enable failure after CR_NEED_RESTART (0x22) disable must not succeed.");
        AssertTrue(result.AnyRemainsDisabled, "Real enable failure with Code 22 must set AnyRemainsDisabled.");
        AssertFalse(result.AnyRequiresReboot, "ConfirmedDisabled outcome must not set AnyRequiresReboot.");
        PnpDeviceRestartOutcome outcome = result.Outcomes[0];
        AssertTrue(outcome.RemainsDisabled, "Outcome must report RemainsDisabled.");
        AssertFalse(outcome.RequiresReboot, "Outcome must not report RequiresReboot when ConfirmedDisabled.");
        AssertEqual(PnpDeviceDisabledState.ConfirmedDisabled, outcome.DisabledState, "Outcome must report ConfirmedDisabled.");
        AssertEqual(4, outcome.EnableAttempts, "Expected 4 enable attempts before confirming disabled.");
        AssertTrue(outcome.RecoveryGuidance.Contains("pnputil /enable-device", StringComparison.OrdinalIgnoreCase), "ConfirmedDisabled guidance must retain pnputil /enable-device.");
    }

    [Fact]
    public async Task TestFakePnpDisableFailureDoesNotRetryEnable()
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

    [Fact]
    public async Task TestFakePnpDelayedDisableReportsUnknownAndHoldsGuardUntilExit()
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

    [Fact]
    public async Task TestFakePnpTimeoutAfterDisableStillRunsBoundedRecovery()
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

    [Fact]
    public async Task TestFakePnpTimeoutAfterDisableRespectsBoundedRecoveryBudgetAndConfirmedDisabled()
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

    [Fact]
    public async Task TestFakePnpSecondClickRejectedWhileWorkerRunningAndAllowedAfterExit()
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

    [Fact]
    public void TestDiagnosticRedactorSyntheticData()
    {
        string usbId = @"USB\VID_05AC&PID_0324&MI_01\DEMO123456";
        string redactedUsb = DiagnosticRedactor.Redact(usbId, userName: "Example User", machineName: "DEMO-HOST");
        AssertEqual(@"USB\VID_05AC&PID_0324&MI_01\<REDACTED>", redactedUsb, "USB instance suffix must be redacted while preserving VID/PID/MI_01.");
        AssertFalse(redactedUsb.Contains("DEMO123456", StringComparison.OrdinalIgnoreCase), "Synthetic USB suffix must not remain.");

        string btId = @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0324&COL01\8&FAKEBT9988&0&0000";
        string redactedBt = DiagnosticRedactor.Redact(btId, userName: "Example User", machineName: "DEMO-HOST");
        AssertEqual(@"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0324&COL01\<REDACTED>", redactedBt, "BT instance suffix must be redacted while preserving Col01 prefix.");
        AssertFalse(redactedBt.Contains("FAKEBT9988", StringComparison.OrdinalIgnoreCase), "Synthetic BT suffix must not remain.");

        string bthenumId = @"BTHENUM\DEV_AABBCCDDEEFF\7&12345678&0&AABBCCDDEEFF_C00000000";
        string redactedBthenum = DiagnosticRedactor.Redact(bthenumId, userName: "Example User", machineName: "DEMO-HOST");
        AssertFalse(redactedBthenum.Contains("AABBCCDDEEFF", StringComparison.OrdinalIgnoreCase), "Bluetooth MAC must be redacted.");
        AssertEqual(@"BTHENUM\DEV_<REDACTED>\<REDACTED>", redactedBthenum, "BTHENUM MAC and suffix must both be redacted.");

        string spacedProfilePath = @"C:\Users\Example User\Documents";
        string redactedProfile = DiagnosticRedactor.Redact(spacedProfilePath, userName: "OtherAccount", machineName: "DEMO-HOST");
        AssertEqual(@"C:\Users\<REDACTED>\Documents", redactedProfile, "Full profile segment including spaces must be redacted.");
        AssertFalse(redactedProfile.Contains("Example", StringComparison.OrdinalIgnoreCase), "Profile first token must not remain.");
        AssertFalse(redactedProfile.Contains(" User", StringComparison.OrdinalIgnoreCase), "Profile trailing token after space must not remain.");

        // Profile names with valid Windows filename punctuation (apostrophes, commas, parentheses)
        // for accounts other than the current user must be fully consumed up to the next separator.
        string apostropheProfilePath = @"C:\Users\O'Connor\Downloads\driver.zip";
        string redactedApostrophe = DiagnosticRedactor.Redact(apostropheProfilePath, userName: "DifferentCurrentUser", machineName: "DEMO-HOST");
        AssertEqual(@"C:\Users\<REDACTED>\Downloads\driver.zip", redactedApostrophe, "Profile with apostrophe must be fully redacted.");
        AssertFalse(redactedApostrophe.Contains("Connor", StringComparison.OrdinalIgnoreCase), "Remainder after apostrophe must not leak.");

        string commaProfilePath = @"C:\Users\Doe, Jane\Downloads\driver.zip";
        string redactedComma = DiagnosticRedactor.Redact(commaProfilePath, userName: "DifferentCurrentUser", machineName: "DEMO-HOST");
        AssertEqual(@"C:\Users\<REDACTED>\Downloads\driver.zip", redactedComma, "Profile with comma must be fully redacted.");
        AssertFalse(redactedComma.Contains("Jane", StringComparison.OrdinalIgnoreCase), "Remainder after comma must not leak.");

        string parenProfilePath = @"C:\Users\Jane (Work)\Downloads\driver.zip";
        string redactedParen = DiagnosticRedactor.Redact(parenProfilePath, userName: "DifferentCurrentUser", machineName: "DEMO-HOST");
        AssertEqual(@"C:\Users\<REDACTED>\Downloads\driver.zip", redactedParen, "Profile with parentheses must be fully redacted.");
        AssertFalse(redactedParen.Contains("Work", StringComparison.OrdinalIgnoreCase), "Parenthesized profile suffix must not leak.");

        string combinedPunctuationPath = @"C:\Users\O'Connor, Jane (Work)\AppData\Local\driver.zip";
        string redactedCombined = DiagnosticRedactor.Redact(combinedPunctuationPath, userName: "DifferentCurrentUser", machineName: "DEMO-HOST");
        AssertEqual(@"C:\Users\<REDACTED>\AppData\Local\driver.zip", redactedCombined, "Profile combining apostrophe, comma, and parentheses must be fully redacted.");

        string forwardSlashPunctuationPath = @"C:/Users/O'Connor, Jane (Work)/Downloads/driver.zip";
        AssertEqual(@"C:/Users/<REDACTED>/Downloads/driver.zip", DiagnosticRedactor.Redact(forwardSlashPunctuationPath, userName: "DifferentCurrentUser", machineName: "DEMO-HOST"), "Forward-slash profile path with punctuation must be fully redacted.");

        string ntDevicePunctuationPath = @"\Device\HarddiskVolume3\Users\O'Connor\Downloads\driver.zip";
        AssertEqual(@"\Device\HarddiskVolume3\Users\<REDACTED>\Downloads\driver.zip", DiagnosticRedactor.Redact(ntDevicePunctuationPath, userName: "DifferentCurrentUser", machineName: "DEMO-HOST"), "NT device profile path with apostrophe must be fully redacted.");

        string uncSpacedProfilePath = @"\\WORKSTATION-01\Users\Example User\Desktop\AmtPtp.inf";
        string redactedUnc = DiagnosticRedactor.Redact(uncSpacedProfilePath, userName: "OtherAccount", machineName: "DEMO-HOST");
        AssertEqual(@"\\<REDACTED>\Users\<REDACTED>\Desktop\AmtPtp.inf", redactedUnc, "UNC host and full spaced profile segment must be redacted.");

        string uncPunctuationProfilePath = @"\\WORKSTATION-01\Users\O'Connor, Jane (Work)\Downloads\driver.zip";
        AssertEqual(@"\\<REDACTED>\Users\<REDACTED>\Downloads\driver.zip", DiagnosticRedactor.Redact(uncPunctuationProfilePath, userName: "DifferentCurrentUser", machineName: "DEMO-HOST"), "UNC path with apostrophe, comma, and parentheses in profile must be fully redacted.");

        string quotedProfilePath = "\"C:\\Users\\Example User\"";
        AssertEqual("\"C:\\Users\\<REDACTED>\"", DiagnosticRedactor.Redact(quotedProfilePath, userName: "OtherAccount", machineName: "DEMO-HOST"), "Quoted profile path with spaces must be redacted.");

        string quotedApostrophePath = "\"C:\\Users\\O'Connor\"";
        AssertEqual("\"C:\\Users\\<REDACTED>\"", DiagnosticRedactor.Redact(quotedApostrophePath, userName: "DifferentCurrentUser", machineName: "DEMO-HOST"), "Quoted profile path with apostrophe must be redacted.");

        // 2-segment hardware IDs (no instance suffix) must remain intact.
        string hwidOnly = @"USB\VID_05AC&PID_0324&MI_01";
        AssertEqual(hwidOnly, DiagnosticRedactor.Redact(hwidOnly, userName: "OtherAccount", machineName: "DEMO-HOST"), "2-segment hardware ID must remain intact.");

        // Redaction must be idempotent.
        AssertEqual(redactedUsb, DiagnosticRedactor.Redact(redactedUsb, userName: "Example User", machineName: "DEMO-HOST"), "Redaction must be idempotent for PnP IDs.");
        AssertEqual(redactedProfile, DiagnosticRedactor.Redact(redactedProfile, userName: "OtherAccount", machineName: "DEMO-HOST"), "Redaction must be idempotent for profile paths.");
        AssertEqual(redactedApostrophe, DiagnosticRedactor.Redact(redactedApostrophe, userName: "DifferentCurrentUser", machineName: "DEMO-HOST"), "Redaction must be idempotent for punctuation profile paths.");
    }

    [Fact]
    public async Task TestDiagnosticsExportsRedactFakeIdentifiers()
    {
        const string fakeUsbSuffix = "DEMO123456";
        const string fakeBtSuffix = "8&FAKEBT9988&0&0000";
        const string fakeBtMac = "AABBCCDDEEFF";
        const string fakeProfile = "Example User";
        // Profiles distinct from the current OS account containing valid Windows filename punctuation.
        const string otherApostropheProfile = "O'Connor";
        const string otherCommaProfile = "Doe, Jane";
        const string otherParenProfile = "Jane (Work)";

        AssertFalse(string.Equals(Environment.UserName, otherApostropheProfile, StringComparison.OrdinalIgnoreCase), "Synthetic apostrophe profile must differ from current account.");
        AssertFalse(string.Equals(Environment.UserName, otherCommaProfile, StringComparison.OrdinalIgnoreCase), "Synthetic comma profile must differ from current account.");
        AssertFalse(string.Equals(Environment.UserName, otherParenProfile, StringComparison.OrdinalIgnoreCase), "Synthetic parenthesized profile must differ from current account.");

        var usbDevice = new PnpDeviceInfo
        {
            InstanceId = $@"USB\VID_05AC&PID_0324&MI_01\{fakeUsbSuffix}",
            FriendlyName = "Apple USB Precision Touchpad Device (User-mode)",
            Transport = "USB",
            Service = "WUDFRd",
            DriverVersion = "4.0.0.1",
            DriverProvider = "Apple",
            DriverInfPath = $@"C:\Users\{otherApostropheProfile}\Downloads\AmtPtpDevice.inf",
            IsPresent = true,
            StatusSummary = "Started",
            ProblemDescription = "None",
            HardwareIds = new[] { @"USB\VID_05AC&PID_0324&MI_01" }
        };

        var btDevice = new PnpDeviceInfo
        {
            InstanceId = $@"HID\{{00001124-0000-1000-8000-00805F9B34FB}}_VID&0001004C_PID&0324&COL01\{fakeBtSuffix}",
            FriendlyName = "Apple Multi-touch Trackpad HID Filter",
            Transport = "Bluetooth",
            Service = "AmtPtpHidFilter",
            DriverVersion = "4.0.0.1",
            DriverProvider = "Apple",
            DriverInfPath = $@"C:\Users\{otherCommaProfile}\Downloads\oem12.inf",
            IsPresent = true,
            StatusSummary = "Started",
            ProblemDescription = "None",
            HardwareIds = new[] { @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0324&Col01" }
        };

        // Verify local PnP device matching still retains and matches the full InstanceId.
        IReadOnlyList<PnpDeviceInfo> localTargets = PnpHardwareIdMatcher.SelectRestartTargets(new[] { usbDevice, btDevice });
        AssertEqual(2, localTargets.Count, "Local device matching must still match both devices.");
        AssertEqual(usbDevice.InstanceId, localTargets[0].InstanceId, "Local target must keep full USB InstanceId.");
        AssertEqual(btDevice.InstanceId, localTargets[1].InstanceId, "Local target must keep full BT InstanceId.");

        string rawSetupApi = string.Join("\n", new[]
        {
            $@">>>  [Device Install - USB\VID_05AC&PID_0324&MI_01\{fakeUsbSuffix}]",
            $@"     Installing from C:\Users\{fakeProfile}\Documents\AmtPtpDevice.inf",
            $@"     Package staged at C:\Users\{otherApostropheProfile}\Downloads\driver.zip",
            $@"     Backup archive at C:\Users\{otherParenProfile}\Downloads\driver.zip",
            $@"     Interface \\?\USB#VID_05AC&PID_0324&MI_01#{fakeUsbSuffix}#{{a5dcbf10-6530-11d2-901f-00c04fb951ed}}",
            "<<<  [Exit status: SUCCESS]"
        });
        string setupApiExcerpt;
        using (StringReader sr = new StringReader(rawSetupApi))
            setupApiExcerpt = SetupApiLogExtractor.ExtractFromReader(sr);

        var bundle = new DiagnosticsBundle
        {
            CollectedAtUtc = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc),
            OsVersion = "Windows 11 (Build 26100)",
            Architecture = "OS=X64, Process=X64",
            ControlPanelVersion = "1.0.0-test",
            ConnectionProbe = new BatteryProbeResult
            {
                State = ConnectionState.Error,
                Transport = "USB",
                ErrorDetail = $@"Failed reading C:\Users\{fakeProfile}\Documents\state.txt and C:\Users\{otherApostropheProfile}\Downloads\driver.zip for USB\VID_05AC&PID_0324&MI_01\{fakeUsbSuffix}"
            },
            Devices = new[] { usbDevice, btDevice },
            Settings = new DriverSettingsSnapshot
            {
                Effective = new TrackpadSettings
                {
                    ThreeFingerDrag = 1,
                    ThreeFingerDragReleaseDelayMs = 450
                }
            },
            SystemEventsExcerpt = string.Join("\r\n", new[]
            {
                "Event[0]:",
                "  Source: Microsoft-Windows-Kernel-PnP",
                "  Date: 2026-12-30T12:00:00.0000000Z",
                "  Event ID: 410",
                "  Level: Information",
                "  Description:",
                $@"Device USB\VID_05AC&PID_0324&MI_01\{fakeUsbSuffix} started from C:\Users\{fakeProfile}\Documents and C:\Users\{otherCommaProfile}\Downloads\driver.zip and C:\Users\{otherParenProfile}\Downloads\driver.zip (BTHENUM\DEV_{fakeBtMac}\7&1111&0&{fakeBtMac}_C00000000)."
            }),
            SetupApiExcerpt = setupApiExcerpt,
            RecoveryLog = $@"[12:00:00] Target: [USB] USB\VID_05AC&PID_0324&MI_01\{fakeUsbSuffix} (installer: C:\Users\{otherParenProfile}\Downloads\driver.zip)"
        };

        void AssertNoLeaks(string label, string content)
        {
            AssertFalse(content.Contains(fakeUsbSuffix, StringComparison.OrdinalIgnoreCase), $"{label} must not leak USB instance suffix.");
            AssertFalse(content.Contains(fakeBtSuffix, StringComparison.OrdinalIgnoreCase), $"{label} must not leak BT instance suffix.");
            AssertFalse(content.Contains("FAKEBT9988", StringComparison.OrdinalIgnoreCase), $"{label} must not leak BT suffix token.");
            AssertFalse(content.Contains(fakeBtMac, StringComparison.OrdinalIgnoreCase), $"{label} must not leak BT MAC.");
            AssertFalse(content.Contains(fakeProfile, StringComparison.OrdinalIgnoreCase), $"{label} must not leak full spaced profile name.");
            AssertFalse(content.Contains("Example", StringComparison.OrdinalIgnoreCase), $"{label} must not leak profile first word.");
            AssertFalse(content.Contains(@"Users\<REDACTED> User", StringComparison.OrdinalIgnoreCase), $"{label} must not retain trailing space+word of profile name.");
            AssertFalse(content.Contains(otherApostropheProfile, StringComparison.OrdinalIgnoreCase), $"{label} must not leak apostrophe profile name.");
            AssertFalse(content.Contains("Connor", StringComparison.OrdinalIgnoreCase), $"{label} must not leak trailing portion of apostrophe profile name.");
            AssertFalse(content.Contains(otherCommaProfile, StringComparison.OrdinalIgnoreCase), $"{label} must not leak comma profile name.");
            AssertFalse(content.Contains("Doe", StringComparison.OrdinalIgnoreCase), $"{label} must not leak leading portion of comma profile name.");
            AssertFalse(content.Contains("Jane", StringComparison.OrdinalIgnoreCase), $"{label} must not leak comma/parenthesized profile token.");
            AssertFalse(content.Contains("(Work)", StringComparison.OrdinalIgnoreCase), $"{label} must not leak parenthesized profile token.");
        }

        // 1. TXT export assertions
        string txtSummary = DiagnosticsService.FormatPlainTextSummary(bundle);
        AssertNoLeaks("TXT summary", txtSummary);
        AssertTrue(txtSummary.Contains(@"USB\VID_05AC&PID_0324&MI_01\<REDACTED>", StringComparison.Ordinal), "TXT summary should retain redacted USB VID/PID/MI_01.");
        AssertTrue(txtSummary.Contains(@"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0324&COL01\<REDACTED>", StringComparison.Ordinal), "TXT summary should retain redacted BT Col01.");
        AssertTrue(txtSummary.Contains(@"C:\Users\<REDACTED>\Documents\state.txt", StringComparison.Ordinal), "TXT summary should redact spaced profile path.");
        AssertTrue(txtSummary.Contains(@"C:\Users\<REDACTED>\Downloads\driver.zip", StringComparison.Ordinal), "TXT summary should redact punctuated profile path for other account.");
        AssertTrue(txtSummary.Contains(@"C:\Users\<REDACTED>\Downloads\AmtPtpDevice.inf", StringComparison.Ordinal), "TXT summary should redact apostrophe profile in INF path.");
        AssertTrue(txtSummary.Contains(@"C:\Users\<REDACTED>\Downloads\oem12.inf", StringComparison.Ordinal), "TXT summary should redact comma profile in INF path.");

        // 2. JSON export assertions
        string devicesJson = DiagnosticsService.FormatDevicesJson(bundle);
        AssertNoLeaks("JSON devices", devicesJson);
        using (JsonDocument doc = JsonDocument.Parse(devicesJson))
        {
            JsonElement devicesElem = doc.RootElement.GetProperty("Devices");
            AssertEqual(2, devicesElem.GetArrayLength(), "JSON export should contain 2 devices.");
            AssertEqual(@"USB\VID_05AC&PID_0324&MI_01\<REDACTED>", devicesElem[0].GetProperty("InstanceId").GetString(), "JSON USB InstanceId must be redacted.");
            AssertEqual(@"C:\Users\<REDACTED>\Downloads\AmtPtpDevice.inf", devicesElem[0].GetProperty("DriverInfPath").GetString(), "JSON DriverInfPath must redact apostrophe profile path.");
            AssertEqual(@"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0324&COL01\<REDACTED>", devicesElem[1].GetProperty("InstanceId").GetString(), "JSON BT InstanceId must be redacted.");
            AssertEqual(@"C:\Users\<REDACTED>\Downloads\oem12.inf", devicesElem[1].GetProperty("DriverInfPath").GetString(), "JSON BT DriverInfPath must redact comma profile path.");
        }

        // 3. ZIP export assertions
        string zipPath = Path.Combine(Path.GetTempPath(), $"mt2-diag-test-{Guid.NewGuid():N}.zip");
        try
        {
            await DiagnosticsService.ExportZipAsync(bundle, zipPath);
            AssertTrue(File.Exists(zipPath), "ExportZipAsync should create ZIP file.");

            using ZipArchive archive = ZipFile.OpenRead(zipPath);
            string[] expectedEntries = { "summary.txt", "devices.json", "settings.json", "system-events.txt", "setupapi-excerpt.log" };
            var entryContents = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string entryName in expectedEntries)
            {
                ZipArchiveEntry? entry = archive.GetEntry(entryName);
                AssertTrue(entry != null, $"ZIP archive must contain '{entryName}'.");
                using StreamReader entryReader = new StreamReader(entry!.Open());
                string entryText = entryReader.ReadToEnd();
                AssertNoLeaks($"ZIP/{entryName}", entryText);
                entryContents[entryName] = entryText;
            }

            AssertTrue(entryContents["summary.txt"].Contains(@"C:\Users\<REDACTED>\Downloads\driver.zip", StringComparison.Ordinal), "ZIP summary.txt must contain redacted path for non-current punctuated profile.");
            AssertTrue(entryContents["summary.txt"].Contains("ThreeFingerDrag=1, ThreeFingerDragReleaseDelayMs=450", StringComparison.Ordinal), "ZIP summary.txt must include both #46 three-finger drag effective settings.");
            AssertTrue(entryContents["system-events.txt"].Contains(@"Device: USB\VID_05AC&PID_0324&MI_01\<REDACTED>", StringComparison.Ordinal), "ZIP system-events.txt must project the redacted Apple trackpad device ID.");
            AssertFalse(entryContents["system-events.txt"].Contains("Description:", StringComparison.Ordinal), "ZIP system-events.txt must omit arbitrary free-text descriptions.");
            AssertTrue(entryContents["setupapi-excerpt.log"].Contains(@"C:\Users\<REDACTED>\Downloads\driver.zip", StringComparison.Ordinal), "ZIP setupapi-excerpt.log must contain redacted path for non-current punctuated profiles.");

            using (JsonDocument settingsDoc = JsonDocument.Parse(entryContents["settings.json"]))
            {
                JsonElement effectiveElem = settingsDoc.RootElement.GetProperty("Effective");
                AssertEqual(1, effectiveElem.GetProperty("ThreeFingerDrag").GetInt32(), "settings.json Effective must include ThreeFingerDrag.");
                AssertEqual(450, effectiveElem.GetProperty("ThreeFingerDragReleaseDelayMs").GetInt32(), "settings.json Effective must include ThreeFingerDragReleaseDelayMs.");
            }
        }
        finally
        {
            if (File.Exists(zipPath))
                File.Delete(zipPath);
        }
    }

    [Fact]
    public async Task TestMixedSystemEventRecordsZipExport()
    {
        string mixedEvents = string.Join("\r\n", new[]
        {
            // 1. Positive Kernel-PnP target record with structured fields + profile path/SID in free text
            "Event[0]:",
            "  Log Name: System",
            "  Source: Microsoft-Windows-Kernel-PnP",
            "  Date: 2026-12-31T01:00:00.0000000Z",
            "  Event ID: 410",
            "  Task: N/A",
            "  Level: Information",
            "  Opcode: Info",
            "  Keyword: N/A",
            @"  User: DEMODOMAIN\OtherProfile",
            @"  User Name: DEMODOMAIN\OtherProfile",
            "  Computer: WORKSTATION-99",
            "  Description:",
            @"Device USB\VID_05AC&PID_0265&MI_01\DEMO123456 was started.",
            @"Package staged from C:\Users\O'Connor\Downloads\driver.zip by S-1-5-21-1234567890-123456789-987654321-1001.",
            "Driver Name: oem12.inf",
            "Service: WUDFRd",
            "Problem: 0x0",
            "Problem Status: 0x0",
            "",
            // 2. Real target ID followed by free-text account name ("failed to start for DEMODOMAIN\OtherProfile.")
            "Event[1]:",
            "  Log Name: System",
            "  Source: Microsoft-Windows-Kernel-PnP",
            "  Date: 2026-12-31T01:00:30.0000000Z",
            "  Event ID: 411",
            "  Level: Error",
            @"  User: DEMODOMAIN\OtherProfile",
            "  Computer: WORKSTATION-99",
            "  Description:",
            @"Device USB\VID_05AC&PID_0324&MI_01\DEMO654321 failed to start for DEMODOMAIN\OtherProfile.",
            "Problem: 0x1C",
            "Problem Status: 0xC00000E5",
            "",
            // 3. Unrelated printer with colliding PID_0324 but non-Apple vendor (VID_1234) -> MUST be excluded
            "Event[2]:",
            "  Log Name: System",
            "  Source: Microsoft-Windows-Kernel-PnP",
            "  Date: 2026-12-31T01:01:00.0000000Z",
            "  Event ID: 410",
            "  Task: N/A",
            "  Level: Information",
            @"  User: DEMODOMAIN\OtherProfile",
            "  Computer: WORKSTATION-99",
            "  Description:",
            @"Device USB\VID_1234&PID_0324\PRINTER9999 was started.",
            "",
            // 4. Unrelated printer with USBPRINT -> MUST be excluded
            "Event[3]:",
            "  Log Name: System",
            "  Source: Microsoft-Windows-Kernel-PnP",
            "  Date: 2026-12-31T01:01:30.0000000Z",
            "  Event ID: 410",
            "  Level: Information",
            @"  User: DEMODOMAIN\OtherProfile",
            "  Computer: WORKSTATION-99",
            "  Description:",
            @"Device USBPRINT\HP_LaserJet_Pro\PRN99999 was started.",
            "",
            // 5. Unrelated Power-Troubleshooter -> MUST be excluded
            "Event[4]:",
            "  Log Name: System",
            "  Source: Microsoft-Windows-Power-Troubleshooter",
            "  Date: 2026-12-31T01:02:00.0000000Z",
            "  Event ID: 1",
            "  Level: Information",
            @"  User: DEMODOMAIN\OtherProfile",
            "  Computer: WORKSTATION-99",
            "  Description:",
            "The system has returned from a low power state.",
            "",
            // 6. Positive dedicated driver provider record -> MUST be preserved (structured fields only)
            "Event[5]:",
            "  Log Name: System",
            "  Source: AmtPtpHidFilter",
            "  Date: 2026-12-31T01:03:00.0000000Z",
            "  Event ID: 100",
            "  Level: Warning",
            @"  User: DEMODOMAIN\OtherProfile",
            "  Computer: WORKSTATION-99",
            "  Description:",
            @"Bluetooth filter reinitialized for DEMODOMAIN\OtherProfile after link reset."
        });

        var bundle = new DiagnosticsBundle
        {
            CollectedAtUtc = new DateTime(2026, 12, 31, 1, 5, 0, DateTimeKind.Utc),
            OsVersion = "Windows 11 (Build 26100)",
            Architecture = "OS=X64, Process=X64",
            ControlPanelVersion = "1.0.0-test",
            Settings = new DriverSettingsSnapshot(),
            SystemEventsExcerpt = mixedEvents
        };

        string zipPath = Path.Combine(Path.GetTempPath(), $"mt2-mixed-events-{Guid.NewGuid():N}.zip");
        try
        {
            await DiagnosticsService.ExportZipAsync(bundle, zipPath);
            AssertTrue(File.Exists(zipPath), "Mixed-record ZIP export should create ZIP file.");

            using ZipArchive archive = ZipFile.OpenRead(zipPath);
            ZipArchiveEntry? eventsEntry = archive.GetEntry("system-events.txt");
            AssertTrue(eventsEntry != null, "ZIP must contain system-events.txt.");

            string exportedEvents;
            using (StreamReader reader = new StreamReader(eventsEntry!.Open()))
                exportedEvents = reader.ReadToEnd();

            // Positive target records are preserved via structured diagnostic fields only.
            AssertTrue(exportedEvents.Contains("Event[0]:", StringComparison.Ordinal), "First relevant Kernel-PnP trackpad event must be exported as Event[0].");
            AssertTrue(exportedEvents.Contains("Source: Microsoft-Windows-Kernel-PnP", StringComparison.Ordinal), "Relevant event Source must be preserved.");
            AssertTrue(exportedEvents.Contains("Date: 2026-12-31T01:00:00.0000000Z", StringComparison.Ordinal), "Relevant event Date must be preserved.");
            AssertTrue(exportedEvents.Contains("Event ID: 410", StringComparison.Ordinal), "Relevant event ID must be preserved.");
            AssertTrue(exportedEvents.Contains("Level: Information", StringComparison.Ordinal), "Relevant event Level must be preserved.");
            AssertTrue(exportedEvents.Contains(@"Device: USB\VID_05AC&PID_0265&MI_01\<REDACTED>", StringComparison.Ordinal), "Positive USB 0265 target device ID must be projected with redacted suffix.");
            AssertTrue(exportedEvents.Contains("Driver Name: oem12.inf", StringComparison.Ordinal), "Safe Driver Name structured field must be projected.");
            AssertTrue(exportedEvents.Contains("Service: WUDFRd", StringComparison.Ordinal), "Safe Service structured field must be projected.");
            AssertTrue(exportedEvents.Contains("Problem: 0x0", StringComparison.Ordinal), "Numeric/hex Problem field must be projected.");
            AssertTrue(exportedEvents.Contains("Problem Status: 0x0", StringComparison.Ordinal), "Numeric/hex Problem Status field must be projected.");

            AssertTrue(exportedEvents.Contains("Event[1]:", StringComparison.Ordinal), "Second relevant Kernel-PnP target event (0324) must be exported as Event[1].");
            AssertTrue(exportedEvents.Contains("Event ID: 411", StringComparison.Ordinal), "Second relevant event ID must be preserved.");
            AssertTrue(exportedEvents.Contains(@"Device: USB\VID_05AC&PID_0324&MI_01\<REDACTED>", StringComparison.Ordinal), "Positive USB 0324 target device ID must be projected with redacted suffix.");
            AssertTrue(exportedEvents.Contains("Problem: 0x1C", StringComparison.Ordinal), "Error event Problem code must be projected.");
            AssertTrue(exportedEvents.Contains("Problem Status: 0xC00000E5", StringComparison.Ordinal), "Error event Problem Status code must be projected.");

            AssertTrue(exportedEvents.Contains("Event[2]:", StringComparison.Ordinal), "Dedicated AmtPtpHidFilter provider event must be exported as Event[2].");
            AssertTrue(exportedEvents.Contains("Source: AmtPtpHidFilter", StringComparison.Ordinal), "AmtPtpHidFilter provider event must be preserved.");
            AssertTrue(exportedEvents.Contains("Event ID: 100", StringComparison.Ordinal), "AmtPtpHidFilter Event ID must be preserved.");
            AssertTrue(exportedEvents.Contains("Level: Warning", StringComparison.Ordinal), "AmtPtpHidFilter Level must be preserved.");
            AssertFalse(exportedEvents.Contains("Event[3]:", StringComparison.Ordinal), "Only the 3 relevant records should be exported.");

            // Unrelated printer with colliding PID_0324 (non-Apple VID_1234) and other unrelated records must be dropped.
            AssertFalse(exportedEvents.Contains("VID_1234", StringComparison.OrdinalIgnoreCase), "Non-Apple VID_1234 device sharing PID_0324 must not be exported.");
            AssertFalse(exportedEvents.Contains("PRINTER9999", StringComparison.OrdinalIgnoreCase), "Colliding-PID printer serial must not be exported.");
            AssertFalse(exportedEvents.Contains("USBPRINT", StringComparison.OrdinalIgnoreCase), "Unrelated printer record must not be exported.");
            AssertFalse(exportedEvents.Contains("HP_LaserJet_Pro", StringComparison.OrdinalIgnoreCase), "Unrelated printer model must not be exported.");
            AssertFalse(exportedEvents.Contains("PRN99999", StringComparison.OrdinalIgnoreCase), "Unrelated printer serial must not be exported.");
            AssertFalse(exportedEvents.Contains("Power-Troubleshooter", StringComparison.OrdinalIgnoreCase), "Unrelated Power-Troubleshooter record must not be exported.");
            AssertFalse(exportedEvents.Contains("low power state", StringComparison.OrdinalIgnoreCase), "Unrelated Power-Troubleshooter description must not be exported.");

            // Arbitrary free-text descriptions, account names (in headers or free text), profiles, hosts, SIDs, and suffixes must not appear.
            AssertFalse(exportedEvents.Contains("Description:", StringComparison.OrdinalIgnoreCase), "Arbitrary Description section must be omitted.");
            AssertFalse(exportedEvents.Contains("failed to start", StringComparison.OrdinalIgnoreCase), "Arbitrary free-text description prose must be omitted.");
            AssertFalse(exportedEvents.Contains("DEMODOMAIN", StringComparison.OrdinalIgnoreCase), "Account domain in header or free text must not be exported.");
            AssertFalse(exportedEvents.Contains("OtherProfile", StringComparison.OrdinalIgnoreCase), "Account name in header or free text must not be exported.");
            AssertFalse(exportedEvents.Contains("User:", StringComparison.OrdinalIgnoreCase), "User field header must be excluded.");
            AssertFalse(exportedEvents.Contains("User Name:", StringComparison.OrdinalIgnoreCase), "User Name field header must be excluded.");
            AssertFalse(exportedEvents.Contains("Computer:", StringComparison.OrdinalIgnoreCase), "Computer field header must be excluded.");
            AssertFalse(exportedEvents.Contains("WORKSTATION-99", StringComparison.OrdinalIgnoreCase), "Machine name must be excluded.");
            AssertFalse(exportedEvents.Contains("O'Connor", StringComparison.OrdinalIgnoreCase), "Apostrophe profile name must not leak.");
            AssertFalse(exportedEvents.Contains("DEMO123456", StringComparison.OrdinalIgnoreCase), "USB 0265 device serial suffix must not leak.");
            AssertFalse(exportedEvents.Contains("DEMO654321", StringComparison.OrdinalIgnoreCase), "USB 0324 device serial suffix must not leak.");
            AssertFalse(exportedEvents.Contains("S-1-5-21-", StringComparison.OrdinalIgnoreCase), "Windows SID must not leak.");
            AssertFalse(exportedEvents.Contains("Log Name:", StringComparison.OrdinalIgnoreCase), "Unnecessary Log Name header should be omitted.");

            // Sanitizer must be idempotent.
            AssertEqual(exportedEvents, SystemEventLogSanitizer.Sanitize(exportedEvents), "SystemEventLogSanitizer.Sanitize must be idempotent.");
        }
        finally
        {
            if (File.Exists(zipPath))
                File.Delete(zipPath);
        }
    }

    [Fact]
    public void TestReloadWarningRetainsPartialFailure()
    {
        // USB succeeded but Bluetooth timed out -> warning MUST stay open.
        var usbOkBtTimeout = new DeviceReloadResult(
            usbSucceeded: true,
            bluetoothSucceeded: false,
            usbFailureKind: DeviceIpcFailureKind.None,
            bluetoothFailureKind: DeviceIpcFailureKind.TimedOut);
        AssertTrue(TrackpadDeviceProbe.ShouldShowReloadWarning(usbOkBtTimeout), "Warning must not be cleared when USB succeeds but Bluetooth times out.");

        // Bluetooth succeeded but USB timed out -> warning MUST stay open.
        var btOkUsbTimeout = new DeviceReloadResult(
            usbSucceeded: false,
            bluetoothSucceeded: true,
            usbFailureKind: DeviceIpcFailureKind.TimedOut,
            bluetoothFailureKind: DeviceIpcFailureKind.None);
        AssertTrue(TrackpadDeviceProbe.ShouldShowReloadWarning(btOkUsbTimeout), "Warning must not be cleared when Bluetooth succeeds but USB times out.");

        // USB succeeded but Bluetooth reported a driver error -> warning MUST stay open.
        var usbOkBtError = new DeviceReloadResult(
            usbSucceeded: true,
            bluetoothSucceeded: false,
            usbFailureKind: DeviceIpcFailureKind.None,
            bluetoothFailureKind: DeviceIpcFailureKind.DeviceError);
        AssertTrue(TrackpadDeviceProbe.ShouldShowReloadWarning(usbOkBtError), "Warning must not be cleared when Bluetooth fails with DeviceError.");

        // Neither connected -> warning MUST stay open.
        var neitherConnected = new DeviceReloadResult(
            usbSucceeded: false,
            bluetoothSucceeded: false,
            usbFailureKind: DeviceIpcFailureKind.Disconnected,
            bluetoothFailureKind: DeviceIpcFailureKind.Disconnected);
        AssertTrue(TrackpadDeviceProbe.ShouldShowReloadWarning(neitherConnected), "Warning must be shown when neither driver responded.");

        // Clean single-transport or dual-transport reload -> warning clears.
        var usbOnlyClean = new DeviceReloadResult(
            usbSucceeded: true,
            bluetoothSucceeded: false,
            usbFailureKind: DeviceIpcFailureKind.None,
            bluetoothFailureKind: DeviceIpcFailureKind.Disconnected);
        AssertFalse(TrackpadDeviceProbe.ShouldShowReloadWarning(usbOnlyClean), "Warning should clear when USB succeeds and Bluetooth is simply disconnected.");

        var bothClean = new DeviceReloadResult(
            usbSucceeded: true,
            bluetoothSucceeded: true,
            usbFailureKind: DeviceIpcFailureKind.None,
            bluetoothFailureKind: DeviceIpcFailureKind.None);
        AssertFalse(TrackpadDeviceProbe.ShouldShowReloadWarning(bothClean), "Warning should clear when both transports succeed.");
    }

    [Fact]
    public async Task TestTrackpadDeviceProbeUsesSharedIpcClient()
    {
        // 1. Bluetooth connected (preferred over USB)
        var btConnectedClient = new DeviceIpcClient(
            new FakeUsbTransport(
                battery: new UsbPipeResult(true, 42u, "", DeviceIpcFailureKind.None),
                reload: new UsbPipeResult(true, 0u, "", DeviceIpcFailureKind.None)),
            new FakeBluetoothTransport(
                battery: new IoctlResult(true, 88u, 0, false, DeviceIpcFailureKind.None),
                reload: new IoctlResult(false, 0u, IoctlResult.ErrorFileNotFound, true, DeviceIpcFailureKind.Disconnected)));

        BatteryProbeResult btProbe = await TrackpadDeviceProbe.ProbeConnectionAsync(CancellationToken.None, btConnectedClient);
        AssertEqual(ConnectionState.Connected, btProbe.State, "BT probe should report Connected.");
        AssertEqual("Bluetooth", btProbe.Transport, "BT probe should prefer Bluetooth transport.");
        AssertEqual(88u, btProbe.BatteryLevel, "BT probe should return Bluetooth battery level.");

        DriverReloadResult reloadResult = await TrackpadDeviceProbe.ReloadDriversAsync(CancellationToken.None, btConnectedClient);
        AssertTrue(reloadResult.UsbReloaded, "ReloadDriversAsync should surface USB reload success.");
        AssertFalse(reloadResult.BluetoothReloaded, "ReloadDriversAsync should surface BT reload failure.");
        AssertTrue(reloadResult.AnyReloaded, "AnyReloaded should be true when USB succeeded.");

        // 2. USB fallback when Bluetooth disconnected
        var usbFallbackClient = new DeviceIpcClient(
            new FakeUsbTransport(
                battery: new UsbPipeResult(true, 65u, "", DeviceIpcFailureKind.None),
                reload: new UsbPipeResult(false, 0u, "Not found", DeviceIpcFailureKind.Disconnected)),
            new FakeBluetoothTransport(
                battery: IoctlResult.CreateDisconnected(),
                reload: IoctlResult.CreateDisconnected()));

        BatteryProbeResult usbProbe = await TrackpadDeviceProbe.ProbeConnectionAsync(CancellationToken.None, usbFallbackClient);
        AssertEqual(ConnectionState.Connected, usbProbe.State, "USB fallback should report Connected.");
        AssertEqual("USB", usbProbe.Transport, "USB fallback should report USB transport.");
        AssertEqual(65u, usbProbe.BatteryLevel, "USB fallback should return USB battery level.");

        // 3. Disconnected when both transports report Disconnected
        var disconnectedClient = new DeviceIpcClient(
            new FakeUsbTransport(
                battery: new UsbPipeResult(false, 0u, "Driver pipe not found.", DeviceIpcFailureKind.Disconnected),
                reload: new UsbPipeResult(false, 0u, "Driver pipe not found.", DeviceIpcFailureKind.Disconnected)),
            new FakeBluetoothTransport(
                battery: IoctlResult.CreateDisconnected(),
                reload: IoctlResult.CreateDisconnected()));

        BatteryProbeResult disconnectedProbe = await TrackpadDeviceProbe.ProbeConnectionAsync(CancellationToken.None, disconnectedClient);
        AssertEqual(ConnectionState.Disconnected, disconnectedProbe.State, "Both disconnected should report Disconnected.");
        AssertFalse(disconnectedProbe.TimedOut, "Disconnected should not report TimedOut.");

        // 4. Timeout reported as Error with TimedOut=true
        var timeoutClient = new DeviceIpcClient(
            new FakeUsbTransport(
                battery: new UsbPipeResult(false, 0u, "Timed out.", DeviceIpcFailureKind.TimedOut),
                reload: new UsbPipeResult(false, 0u, "Timed out.", DeviceIpcFailureKind.TimedOut)),
            new FakeBluetoothTransport(
                battery: IoctlResult.CreateDisconnected(),
                reload: IoctlResult.CreateDisconnected()));

        BatteryProbeResult timeoutProbe = await TrackpadDeviceProbe.ProbeConnectionAsync(CancellationToken.None, timeoutClient);
        AssertEqual(ConnectionState.Error, timeoutProbe.State, "Timeout should report Error state.");
        AssertTrue(timeoutProbe.TimedOut, "Timeout probe should set TimedOut=true.");
        AssertEqual(DeviceIpcFailureKind.TimedOut, timeoutProbe.FailureKind, "Timeout probe should preserve FailureKind.");

        // 5. DeviceError reported as Error
        var errorClient = new DeviceIpcClient(
            new FakeUsbTransport(
                battery: new UsbPipeResult(false, 0u, "Untrusted pipe server.", DeviceIpcFailureKind.DeviceError),
                reload: new UsbPipeResult(false, 0u, "Untrusted pipe server.", DeviceIpcFailureKind.DeviceError)),
            new FakeBluetoothTransport(
                battery: IoctlResult.CreateDisconnected(),
                reload: IoctlResult.CreateDisconnected()));

        BatteryProbeResult errorProbe = await TrackpadDeviceProbe.ProbeConnectionAsync(CancellationToken.None, errorClient);
        AssertEqual(ConnectionState.Error, errorProbe.State, "DeviceError should report Error state.");
        AssertFalse(errorProbe.TimedOut, "DeviceError should not report TimedOut.");
    }

    private sealed class FakeUsbTransport : IUsbDeviceTransport
    {
        private readonly UsbPipeResult _battery;
        private readonly UsbPipeResult _reload;

        public FakeUsbTransport(UsbPipeResult battery, UsbPipeResult reload)
        {
            _battery = battery;
            _reload = reload;
        }

        public Task<UsbPipeResult> GetBatteryAsync(CancellationToken cancellationToken = default) => Task.FromResult(_battery);
        public Task<UsbPipeResult> ReloadSettingsAsync(CancellationToken cancellationToken = default) => Task.FromResult(_reload);
        public Task<UsbPipeResult> ActuateAsync(uint feedbackClick, CancellationToken cancellationToken = default) => Task.FromResult(new UsbPipeResult(false, 0, string.Empty, DeviceIpcFailureKind.Disconnected));
    }

    private sealed class FakeBluetoothTransport : IBluetoothDeviceTransport
    {
        private readonly IoctlResult _battery;
        private readonly IoctlResult _reload;

        public FakeBluetoothTransport(IoctlResult battery, IoctlResult reload)
        {
            _battery = battery;
            _reload = reload;
        }

        public Task<IoctlResult> GetBatteryAsync(CancellationToken cancellationToken = default) => Task.FromResult(_battery);
        public Task<IoctlResult> ReloadSettingsAsync(CancellationToken cancellationToken = default) => Task.FromResult(_reload);
        public Task<IoctlResult> ActuateAsync(uint feedbackClick, CancellationToken cancellationToken = default) => Task.FromResult(IoctlResult.CreateDisconnected());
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

    [Fact]
    public async Task TestUnelevatedRestartNeverDisablesDevice()
    {
        var usbTarget = new PnpDeviceInfo
        {
            InstanceId = @"USB\VID_05AC&PID_0265&MI_01\6&12345678&0&0001",
            FriendlyName = "Apple Magic Trackpad 2",
            Transport = "USB",
            Service = "AmtPtpDeviceUsbUm",
            IsPresent = true,
            HardwareIds = new[] { @"USB\VID_05AC&PID_0265&MI_01" }
        };
        var fastOptions = new PnpRestartOptions
        {
            MaxEnableRetries = 1,
            PostDisableDelayMs = 0,
            EnableRetryDelayMs = 0
        };
        var fakeBackend = new FakePnpBackend(
            locateResults: new[] { (PnpDeviceService.CR_SUCCESS, 100u) },
            disableResults: new[] { PnpDeviceService.CR_SUCCESS },
            enableResults: new[] { PnpDeviceService.CR_SUCCESS });

        var unelevatedCoordinator = new PnpRestartCoordinator(isElevatedCheck: () => false);
        PnpRestartResult coordinatorResult = await unelevatedCoordinator.RestartTrackpadDriversAsync(
            new[] { usbTarget },
            TimeSpan.FromSeconds(5),
            fakeBackend,
            fastOptions);

        AssertTrue(coordinatorResult.RequiresElevation, "Expected unelevated coordinator restart to set RequiresElevation.");
        AssertFalse(coordinatorResult.AllSucceeded, "Expected unelevated coordinator restart not to report AllSucceeded.");
        AssertFalse(coordinatorResult.AlreadyInProgress, "Expected unelevated coordinator restart not to report AlreadyInProgress.");
        AssertFalse(coordinatorResult.AnyRemainsDisabled, "Expected unelevated coordinator restart not to report AnyRemainsDisabled.");
        AssertEqual(0, coordinatorResult.MatchedCount, "Expected unelevated restart not to produce device outcomes.");
        AssertFalse(unelevatedCoordinator.IsRestartInProgress, "Expected unelevated restart not to leave single-flight guard held.");
        AssertEqual(0, fakeBackend.LocatedInstanceIds.Count, "Expected unelevated restart never to locate a PnP devnode.");
        AssertEqual(0, fakeBackend.GetDisabledCount(), "Expected unelevated restart never to disable a device.");
        AssertEqual(0, fakeBackend.GetEnabledCount(), "Expected unelevated restart never to enable a device.");

        PnpRestartResult optionsResult = await PnpDeviceService.RestartTrackpadDriversAsync(
            new[] { usbTarget },
            TimeSpan.FromSeconds(5),
            fakeBackend,
            new PnpRestartOptions
            {
                MaxEnableRetries = 1,
                PostDisableDelayMs = 0,
                EnableRetryDelayMs = 0,
                IsElevatedCheck = () => false
            });

        AssertTrue(optionsResult.RequiresElevation, "Expected unelevated options check to set RequiresElevation.");
        AssertFalse(optionsResult.AllSucceeded, "Expected unelevated options check not to report AllSucceeded.");
        AssertEqual(0, fakeBackend.LocatedInstanceIds.Count, "Expected unelevated options check never to locate a PnP devnode.");
        AssertEqual(0, fakeBackend.GetDisabledCount(), "Expected unelevated options check never to disable a device.");
        AssertEqual(0, fakeBackend.GetEnabledCount(), "Expected unelevated options check never to enable a device.");

        var elevatedCoordinator = new PnpRestartCoordinator(isElevatedCheck: () => true);
        PnpRestartResult elevatedResult = await elevatedCoordinator.RestartTrackpadDriversAsync(
            new[] { usbTarget },
            TimeSpan.FromSeconds(5),
            fakeBackend,
            fastOptions);

        AssertFalse(elevatedResult.RequiresElevation, "Expected elevated coordinator restart to clear RequiresElevation.");
        AssertTrue(elevatedResult.AllSucceeded, "Expected elevated coordinator restart to succeed.");
        AssertEqual(1, fakeBackend.GetDisabledCount(), "Expected elevated restart to disable the target once.");
        AssertEqual(1, fakeBackend.GetEnabledCount(), "Expected elevated restart to re-enable the target once.");
    }

    [Fact]
    public void TestAppManifestRemainsAsInvoker()
    {
        string repoRoot = FindRepoRoot();
        string manifestPath = Path.Combine(repoRoot, "AmtPtpControlPanel.WinUI3", "app.manifest");
        AssertTrue(File.Exists(manifestPath), $"Missing WinUI3 manifest at {manifestPath}");

        XDocument doc = XDocument.Load(manifestPath);
        XElement? levelElement = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "requestedExecutionLevel");
        AssertTrue(levelElement != null, "Expected requestedExecutionLevel element in app.manifest.");
        AssertEqual("asInvoker", levelElement!.Attribute("level")?.Value, "WinUI3 app.manifest must remain asInvoker.");
    }

    [Fact]
    public void TestDiagnosticRedactorMacAddressMatrix()
    {
        string input = string.Join(" | ", new[]
        {
            @"BTHENUM\DEV_AABBCCDDEEFF\7&12345678&0&AABBCCDDEEFF_C00000000",
            "ColonUpper=AA:BB:CC:DD:EE:FF",
            "ColonLower=01:23:45:67:89:ab",
            "HyphenUpper=11-22-33-44-55-66",
            "HyphenLower=de-ad-be-ef-00-ff",
            "BtDev=BluetoothDevice_A1B2C3D4E5F6",
            "Guid={00001124-0000-1000-8000-00805F9B34FB}",
            "Time=2026-12-30T12:34:56Z"
        });

        string redacted = DiagnosticRedactor.Redact(input, userName: "ExampleUser", machineName: "DEMO-HOST");

        AssertFalse(redacted.Contains("AABBCCDDEEFF", StringComparison.OrdinalIgnoreCase), "DEV_ MAC must be redacted.");
        AssertFalse(redacted.Contains("AA:BB:CC:DD:EE:FF", StringComparison.OrdinalIgnoreCase), "Uppercase colon MAC must be redacted.");
        AssertFalse(redacted.Contains("01:23:45:67:89:ab", StringComparison.OrdinalIgnoreCase), "Lowercase colon MAC must be redacted.");
        AssertFalse(redacted.Contains("11-22-33-44-55-66", StringComparison.OrdinalIgnoreCase), "Uppercase hyphen MAC must be redacted.");
        AssertFalse(redacted.Contains("de-ad-be-ef-00-ff", StringComparison.OrdinalIgnoreCase), "Lowercase hyphen MAC must be redacted.");
        AssertFalse(redacted.Contains("A1B2C3D4E5F6", StringComparison.OrdinalIgnoreCase), "BluetoothDevice_ MAC must be redacted.");

        AssertTrue(redacted.Contains(@"BTHENUM\DEV_<REDACTED>\<REDACTED>", StringComparison.Ordinal), "DEV_ format should use <REDACTED>.");
        AssertTrue(redacted.Contains("ColonUpper=<REDACTED_MAC>", StringComparison.Ordinal), "Uppercase colon MAC must become <REDACTED_MAC>.");
        AssertTrue(redacted.Contains("ColonLower=<REDACTED_MAC>", StringComparison.Ordinal), "Lowercase colon MAC must become <REDACTED_MAC>.");
        AssertTrue(redacted.Contains("HyphenUpper=<REDACTED_MAC>", StringComparison.Ordinal), "Uppercase hyphen MAC must become <REDACTED_MAC>.");
        AssertTrue(redacted.Contains("HyphenLower=<REDACTED_MAC>", StringComparison.Ordinal), "Lowercase hyphen MAC must become <REDACTED_MAC>.");
        AssertTrue(redacted.Contains("BtDev=BluetoothDevice_<REDACTED_MAC>", StringComparison.Ordinal), "BluetoothDevice_ MAC must become BluetoothDevice_<REDACTED_MAC>.");

        // Non-MAC GUIDs and timestamps must remain intact.
        AssertTrue(redacted.Contains("Guid={00001124-0000-1000-8000-00805F9B34FB}", StringComparison.Ordinal), "HID service GUID must not be corrupted.");
        AssertTrue(redacted.Contains("Time=2026-12-30T12:34:56Z", StringComparison.Ordinal), "ISO timestamp must not be corrupted.");

        // Idempotency check.
        AssertEqual(redacted, DiagnosticRedactor.Redact(redacted, userName: "ExampleUser", machineName: "DEMO-HOST"), "MAC redaction must be idempotent.");
    }

    [Fact]
    public void TestDiagnosticRedactorShortUserNames()
    {
        // 1-character username ("a")
        string sampleOneChar = string.Join("\n", new[]
        {
            @"Path1: C:\Users\a\Desktop\AmtPtpDevice.inf",
            @"Path2: C:\Temp\a\diag.log",
            @"Domain: CORP\a",
            "User: a",
            "owner=a",
            "Mail: a@example.com",
            "Tag: [a] (a) a's trackpad",
            @"Technical: a valid HID device USB\VID_05AC&PID_0265&MI_01 INF 0x0a"
        });

        string redactedOneChar = DiagnosticRedactor.Redact(sampleOneChar, userName: "a", machineName: "DEMO-HOST");
        AssertTrue(redactedOneChar.Contains(@"Path1: C:\Users\<REDACTED>\Desktop\AmtPtpDevice.inf", StringComparison.Ordinal), "1-char profile path must be redacted.");
        AssertTrue(redactedOneChar.Contains(@"Path2: C:\Temp\<REDACTED>\diag.log", StringComparison.Ordinal), "1-char directory segment must be redacted.");
        AssertTrue(redactedOneChar.Contains(@"Domain: CORP\<REDACTED>", StringComparison.Ordinal), "1-char DOMAIN\\u must be redacted.");
        AssertTrue(redactedOneChar.Contains("User: <REDACTED>", StringComparison.Ordinal), "1-char User field must be redacted.");
        AssertTrue(redactedOneChar.Contains("owner=<REDACTED>", StringComparison.Ordinal), "1-char key=value must be redacted.");
        AssertTrue(redactedOneChar.Contains("Mail: <REDACTED>@example.com", StringComparison.Ordinal), "1-char UPN must be redacted.");
        AssertTrue(redactedOneChar.Contains("Tag: [<REDACTED>] (<REDACTED>) <REDACTED>'s trackpad", StringComparison.Ordinal), "1-char delimited and possessive tokens must be redacted.");
        AssertTrue(redactedOneChar.Contains(@"Technical: a valid HID device USB\VID_05AC&PID_0265&MI_01 INF 0x0a", StringComparison.Ordinal), "1-char redaction must not corrupt English articles, HID, MI_01, INF, or hex 0x0a.");

        // 2-character username ("Li")
        string sampleTwoChar = string.Join("\n", new[]
        {
            @"Path1: C:\Users\Li\Downloads\driver.zip",
            @"Path2: D:\Work\Li\notes.txt",
            @"Domain: WORKGROUP\Li",
            "Account Name: Li",
            "Session opened for Li on HID MI_01 INF 0x0A (Alice unaffected)."
        });

        string redactedTwoChar = DiagnosticRedactor.Redact(sampleTwoChar, userName: "Li", machineName: "DEMO-HOST");
        AssertTrue(redactedTwoChar.Contains(@"Path1: C:\Users\<REDACTED>\Downloads\driver.zip", StringComparison.Ordinal), "2-char profile path must be redacted.");
        AssertTrue(redactedTwoChar.Contains(@"Path2: D:\Work\<REDACTED>\notes.txt", StringComparison.Ordinal), "2-char directory segment must be redacted.");
        AssertTrue(redactedTwoChar.Contains(@"Domain: WORKGROUP\<REDACTED>", StringComparison.Ordinal), "2-char DOMAIN\\u must be redacted.");
        AssertTrue(redactedTwoChar.Contains("Account Name: <REDACTED>", StringComparison.Ordinal), "2-char Account Name field must be redacted.");
        AssertTrue(redactedTwoChar.Contains("Session opened for <REDACTED> on HID MI_01 INF 0x0A (Alice unaffected).", StringComparison.Ordinal), "2-char standalone username must be redacted without corrupting HID, MI_01, INF, hex, or substrings.");
    }

    [Fact]
    public void TestDiagnosticRedactorDeviceFriendlyNames()
    {
        // Standard system / generic hardware names are preserved.
        AssertEqual("Apple Magic Trackpad 2", DiagnosticRedactor.RedactDeviceFriendlyName("Apple Magic Trackpad 2"), "Standard Apple Magic Trackpad 2 name must be preserved.");
        AssertEqual("Magic Trackpad", DiagnosticRedactor.RedactDeviceFriendlyName("Magic Trackpad"), "Generic Magic Trackpad name must be preserved.");
        AssertEqual("Apple USB Precision Touchpad Device (User-mode)", DiagnosticRedactor.RedactDeviceFriendlyName("Apple USB Precision Touchpad Device (User-mode)"), "Standard UMDF USB name must be preserved.");
        AssertEqual("Apple Multi-touch Trackpad HID Filter", DiagnosticRedactor.RedactDeviceFriendlyName("Apple Multi-touch Trackpad HID Filter"), "Standard BT HID Filter name must be preserved.");

        // English possessives normalize to redacted label + product suffix.
        AssertEqual("<REDACTED>'s Magic Trackpad", DiagnosticRedactor.RedactDeviceFriendlyName("Alice's Magic Trackpad"), "English possessive must redact owner name.");
        AssertEqual("<REDACTED>'s Magic Trackpad 2", DiagnosticRedactor.RedactDeviceFriendlyName("Zhang San's Magic Trackpad 2"), "Multi-word English possessive must redact owner name.");
        AssertEqual("<REDACTED>'s Magic Trackpad", DiagnosticRedactor.RedactDeviceFriendlyName("Chris' Magic Trackpad"), "Trailing apostrophe possessive must redact owner name.");

        // Chinese possessives normalize to redacted label + product suffix.
        AssertEqual("<REDACTED>'s Magic Trackpad", DiagnosticRedactor.RedactDeviceFriendlyName("李华的 Magic Trackpad"), "Chinese possessive must redact owner name.");
        AssertEqual("<REDACTED>'s Magic Trackpad 2", DiagnosticRedactor.RedactDeviceFriendlyName("张三的Magic Trackpad 2"), "Chinese possessive without space must redact owner name.");

        // Pure custom names and arbitrary non-standard names collapse to <REDACTED_DEVICE_NAME>.
        AssertEqual("<REDACTED_DEVICE_NAME>", DiagnosticRedactor.RedactDeviceFriendlyName("Zhang San"), "Pure custom personal name must become <REDACTED_DEVICE_NAME>.");
        AssertEqual("<REDACTED_DEVICE_NAME>", DiagnosticRedactor.RedactDeviceFriendlyName("Alice's Desk Pad"), "Non-standard possessive name must become <REDACTED_DEVICE_NAME>.");
        AssertEqual("<REDACTED_DEVICE_NAME>", DiagnosticRedactor.RedactDeviceFriendlyName("<REDACTED_DEVICE_NAME>"), "FriendlyName redaction must be idempotent.");
    }

    [Fact]
    public void TestDiagnosticPnpTopologyAndFilterChainsSerialization()
    {
        var btCol01 = new PnpDeviceInfo
        {
            InstanceId = @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0265&COL01\8&11112222&0&0000",
            ParentInstanceId = @"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0265\7&11112222&0&AABBCCDDEEFF_C00000000",
            FriendlyName = "Alice's Magic Trackpad",
            Transport = "Bluetooth",
            DiagnosticRole = "Primary",
            Service = "mshidkmdf",
            LowerFilters = new[] { "AmtPtpHidFilter" },
            UpperFilters = new[] { "MagicUtilitiesFilter" },
            IsPresent = true,
            StatusSummary = "Started (OK)",
            ProblemDescription = "None (0)",
            HardwareIds = new[] { @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0265&Col01" }
        };

        var btCol02 = new PnpDeviceInfo
        {
            InstanceId = @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0265&COL02\8&11112222&0&0001",
            ParentInstanceId = @"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0265\7&11112222&0&AABBCCDDEEFF_C00000000",
            FriendlyName = "HID-compliant mouse",
            Transport = "Bluetooth",
            DiagnosticRole = PnpHardwareIdMatcher.ClassifyDiagnosticNodeRole(
                @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0265&COL02\8&11112222&0&0001",
                null),
            Service = "mouhid",
            LowerFilters = Array.Empty<string>(),
            UpperFilters = new[] { "mouclass" },
            IsPresent = true,
            StatusSummary = "Started (OK)",
            ProblemDescription = "None (0)",
            HardwareIds = new[] { @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0265&Col02" }
        };

        var btParent = new PnpDeviceInfo
        {
            InstanceId = @"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0265\7&11112222&0&AABBCCDDEEFF_C00000000",
            ParentInstanceId = @"BTHENUM\DEV_AABBCCDDEEFF\7&11112222&0&BluetoothDevice_AABBCCDDEEFF",
            FriendlyName = "李华的 Magic Trackpad",
            Transport = "Bluetooth",
            DiagnosticRole = PnpHardwareIdMatcher.ClassifyDiagnosticNodeRole(
                @"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0265\7&11112222&0&AABBCCDDEEFF_C00000000",
                null),
            Service = "HidBth",
            IsPresent = true,
            StatusSummary = "Started (OK)",
            ProblemDescription = "None (0)",
            HardwareIds = new[] { @"BTHENUM\{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&0265" }
        };

        // 1. Diagnostic matcher accepts Col01, Col02, and BTHENUM parent.
        AssertTrue(PnpHardwareIdMatcher.IsDiagnosticTrackpadNode(btCol01.InstanceId, btCol01.HardwareIds), "Diagnostic matcher must include Col01.");
        AssertTrue(PnpHardwareIdMatcher.IsDiagnosticTrackpadNode(btCol02.InstanceId, btCol02.HardwareIds), "Diagnostic matcher must include Col02.");
        AssertTrue(PnpHardwareIdMatcher.IsDiagnosticTrackpadNode(btParent.InstanceId, btParent.HardwareIds), "Diagnostic matcher must include BTHENUM parent.");
        AssertEqual("BluetoothCol02", btCol02.DiagnosticRole, "Col02 must classify as BluetoothCol02.");
        AssertEqual("BluetoothParent", btParent.DiagnosticRole, "BTHENUM parent must classify as BluetoothParent.");

        // 2. Restart target guardrail strictly excludes Col02 and BTHENUM parent.
        AssertFalse(PnpHardwareIdMatcher.IsVerifiedMagicTrackpad2(btCol02.InstanceId, btCol02.HardwareIds), "Restart guardrail must reject Col02.");
        AssertFalse(PnpHardwareIdMatcher.IsVerifiedMagicTrackpad2(btParent.InstanceId, btParent.HardwareIds), "Restart guardrail must reject BTHENUM parent.");
        IReadOnlyList<PnpDeviceInfo> restartTargets = PnpHardwareIdMatcher.SelectRestartTargets(new[] { btCol01, btCol02, btParent });
        AssertEqual(1, restartTargets.Count, "Only Col01 may be selected as a restart target.");
        AssertEqual(btCol01.InstanceId, restartTargets[0].InstanceId, "Restart target must be Col01 only.");

        // 3. Serialization includes filters, roles, redacted parent IDs, and redacted FriendlyNames.
        var bundle = new DiagnosticsBundle
        {
            CollectedAtUtc = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc),
            OsVersion = "Windows 11 (Build 26100)",
            Architecture = "OS=X64, Process=X64",
            ControlPanelVersion = "2.4.0-test",
            Devices = new[] { btCol01, btCol02, btParent }
        };

        string summary = DiagnosticsService.FormatPlainTextSummary(bundle);
        AssertTrue(summary.Contains("<REDACTED>'s Magic Trackpad", StringComparison.Ordinal), "Summary must redact personalized FriendlyName.");
        AssertFalse(summary.Contains("Alice", StringComparison.OrdinalIgnoreCase), "Summary must not leak Alice.");
        AssertFalse(summary.Contains("李华", StringComparison.Ordinal), "Summary must not leak 李华.");
        AssertFalse(summary.Contains("AABBCCDDEEFF", StringComparison.OrdinalIgnoreCase), "Summary must not leak BT MAC in ParentInstanceId.");
        AssertTrue(summary.Contains("(BluetoothCol02)", StringComparison.Ordinal), "Summary must label Col02 role.");
        AssertTrue(summary.Contains("(BluetoothParent)", StringComparison.Ordinal), "Summary must label BTHENUM parent role.");
        AssertTrue(summary.Contains("LowerFilters: AmtPtpHidFilter", StringComparison.Ordinal), "Summary must output LowerFilters.");
        AssertTrue(summary.Contains("UpperFilters: MagicUtilitiesFilter", StringComparison.Ordinal), "Summary must output UpperFilters.");
        AssertTrue(summary.Contains("Service: mouhid", StringComparison.Ordinal), "Summary must expose mouhid grabbing Col02.");

        string json = DiagnosticsService.FormatDevicesJson(bundle);
        AssertFalse(json.Contains("Alice", StringComparison.OrdinalIgnoreCase), "JSON must not leak Alice.");
        AssertFalse(json.Contains("李华", StringComparison.Ordinal), "JSON must not leak 李华.");
        AssertFalse(json.Contains("AABBCCDDEEFF", StringComparison.OrdinalIgnoreCase), "JSON must not leak BT MAC.");
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement devices = doc.RootElement.GetProperty("Devices");
        AssertEqual(3, devices.GetArrayLength(), "JSON must serialize all 3 diagnostic nodes.");
        AssertEqual("<REDACTED>'s Magic Trackpad", devices[0].GetProperty("FriendlyName").GetString(), "JSON Col01 FriendlyName must be redacted.");
        AssertEqual("AmtPtpHidFilter", devices[0].GetProperty("LowerFilters")[0].GetString(), "JSON must include LowerFilters.");
        AssertEqual("MagicUtilitiesFilter", devices[0].GetProperty("UpperFilters")[0].GetString(), "JSON must include UpperFilters.");
        AssertEqual("BluetoothCol02", devices[1].GetProperty("DiagnosticRole").GetString(), "JSON must include Col02 DiagnosticRole.");
        AssertEqual("BluetoothParent", devices[2].GetProperty("DiagnosticRole").GetString(), "JSON must include BluetoothParent DiagnosticRole.");
        AssertEqual("<REDACTED>'s Magic Trackpad", devices[2].GetProperty("FriendlyName").GetString(), "JSON parent Chinese possessive FriendlyName must be redacted.");
    }

    [Fact]
    public void TestConflictingDriverStoreScanner()
    {
        string samplePnpUtil = string.Join("\r\n", new[]
        {
            "Microsoft PnP Utility",
            "",
            "Published Name:     oem14.inf",
            "Original Name:      C:\\Users\\Alice\\Downloads\\magicutilities_tp.inf",
            "Provider Name:      Magic Utilities Pty Ltd",
            "Class Name:         HIDClass",
            "Class GUID:         {745a17a0-74d3-11d0-b6fe-00a0c90f57da}",
            "Driver Version:     03/10/2025 3.1.2.0",
            "Signer Name:        Magic Utilities Code Signing",
            "",
            "Published Name:     oem21.inf",
            "Original Name:      nv_dispig.inf",
            "Provider Name:      NVIDIA",
            "Class Name:         Display",
            "Class GUID:         {4d36e968-e325-11ce-bfc1-08002be10318}",
            "Driver Version:     01/05/2026 32.0.15.7216",
            "Signer Name:        Microsoft Windows Hardware Compatibility Publisher",
            "",
            "发布名称:           oem33.inf",
            "原始名称:           trackpadpp.inf",
            "提供程序名称:       Trackpad++ Team",
            "类名:               HIDClass",
            "类 GUID:            {745a17a0-74d3-11d0-b6fe-00a0c90f57da}",
            "驱动程序版本:       06/01/2024 4.1.0.0",
            "签名者名称:         Trackpad++ Signer"
        });

        IReadOnlyList<DriverStoreDriverInfo> parsed = ConflictingDriverStoreScanner.ParsePnpUtilOutput(samplePnpUtil);
        AssertEqual(2, parsed.Count, "Expected exactly 2 conflicting/related OEM INF packages (Magic Utilities + Trackpad++).");
        AssertEqual("oem14.inf", parsed[0].PublishedName, "Expected oem14.inf.");
        AssertEqual("magicutilities_tp.inf", parsed[0].OriginalName, "OriginalName must strip any local directory path.");
        AssertFalse(parsed[0].OriginalName.Contains("Alice", StringComparison.OrdinalIgnoreCase), "OriginalName must not leak user path.");
        AssertEqual("Magic Utilities", parsed[0].MatchCategory, "Expected Magic Utilities category.");

        AssertEqual("oem33.inf", parsed[1].PublishedName, "Expected localized oem33.inf to be parsed.");
        AssertEqual("trackpadpp.inf", parsed[1].OriginalName, "Expected localized OriginalName.");
        AssertEqual("Trackpad++", parsed[1].MatchCategory, "Expected Trackpad++ category.");
        AssertEqual("Trackpad++ Team", parsed[1].Provider, "Expected localized ProviderName.");
        AssertEqual("06/01/2024 4.1.0.0", parsed[1].DriverVersion, "Expected localized DriverVersion.");
    }

    [Fact]
    public void TestSystemEnvironmentDiagnosticsAndGracefulDegradation()
    {
        // Test Signing interpretation from NtQuerySystemInformation(SystemCodeIntegrityInformation)
        AssertEqual("Enabled", SystemEnvironmentDiagnostics.InterpretCodeIntegrityOptions(0, 0x03u), "CODEINTEGRITY_OPTION_TESTSIGN (0x02) must report Enabled.");
        AssertEqual("Disabled", SystemEnvironmentDiagnostics.InterpretCodeIntegrityOptions(0, 0x01u), "Without TESTSIGN bit must report Disabled.");
        AssertEqual("Unavailable (AccessDenied)", SystemEnvironmentDiagnostics.InterpretCodeIntegrityOptions(unchecked((int)0xC0000022), 0u), "STATUS_ACCESS_DENIED must degrade gracefully.");
        AssertEqual("Unavailable (NTSTATUS 0xC0000001)", SystemEnvironmentDiagnostics.InterpretCodeIntegrityOptions(unchecked((int)0xC0000001), 0u), "Other NTSTATUS must format deterministically.");

        // Secure Boot registry reading & graceful degradation
        var reg = new InMemoryRegistry();
        AssertEqual("NotConfigured", SystemEnvironmentDiagnostics.ReadSecureBootState(reg), "Missing SecureBoot key must report NotConfigured.");
        var sbNode = reg.EnsurePath(SystemEnvironmentDiagnostics.SecureBootStateKeyPath);
        sbNode.Values[SystemEnvironmentDiagnostics.SecureBootValueName] = 1;
        AssertEqual("Enabled", SystemEnvironmentDiagnostics.ReadSecureBootState(reg), "UEFISecureBootEnabled=1 must report Enabled.");
        sbNode.Values[SystemEnvironmentDiagnostics.SecureBootValueName] = 0;
        AssertEqual("Disabled", SystemEnvironmentDiagnostics.ReadSecureBootState(reg), "UEFISecureBootEnabled=0 must report Disabled.");
        reg.OnOpenSubKey = (_, _) => new UnauthorizedAccessException("denied");
        AssertEqual("Unavailable (AccessDenied)", SystemEnvironmentDiagnostics.ReadSecureBootState(reg), "AccessDenied must degrade without throwing.");

        // Precision TouchPad registry reading (allowlisted keys only, read-only, graceful degradation)
        var ptpReg = new InMemoryRegistry();
        bool requestedWrite = false;
        ptpReg.OnOpenSubKey = (_, writable) => { requestedWrite |= writable; return null; };
        AssertEqual("NotConfigured", SystemEnvironmentDiagnostics.ReadPrecisionTouchPadSettings(ptpReg).Status, "Missing PrecisionTouchPad key must report NotConfigured.");

        var ptpNode = ptpReg.EnsurePath(SystemEnvironmentDiagnostics.PrecisionTouchPadKeyPath);
        ptpNode.Values["TapsEnabled"] = 1;
        ptpNode.Values["ThreeFingerSlideEnabled"] = 1;
        ptpNode.Values["AAPThreshold"] = 2;
        ptpNode.RawValues["ArbitraryPrivateKey"] = "AliceSecretValue";

        PrecisionTouchPadDiagnostics ptpDiag = SystemEnvironmentDiagnostics.ReadPrecisionTouchPadSettings(ptpReg);
        AssertFalse(requestedWrite, "PrecisionTouchPad diagnostics must never request write access.");
        AssertEqual("Configured", ptpDiag.Status, "Expected Configured status.");
        AssertEqual(1, ptpDiag.Values["TapsEnabled"], "Expected TapsEnabled=1.");
        AssertEqual(1, ptpDiag.Values["ThreeFingerSlideEnabled"], "Expected ThreeFingerSlideEnabled=1.");
        AssertEqual(2, ptpDiag.Values["AAPThreshold"], "Expected AAPThreshold=2.");
        AssertFalse(ptpDiag.Values.ContainsKey("ArbitraryPrivateKey"), "Non-allowlisted PrecisionTouchPad keys must not be collected.");

        ptpReg.OnOpenSubKey = (_, _) => new UnauthorizedAccessException("denied");
        AssertEqual("Unavailable (AccessDenied)", SystemEnvironmentDiagnostics.ReadPrecisionTouchPadSettings(ptpReg).Status, "AccessDenied must degrade gracefully.");
    }

    [Fact]
    public void TestSystemEventLogSanitizerRetainsConflictDriversWithoutFreeText()
    {
        string rawEvents = string.Join("\r\n", new[]
        {
            // 1. Supported Apple VID/PID Col02 event with third-party conflict driver + free-text PII
            "Event[0]:",
            "  Source: Microsoft-Windows-Kernel-PnP",
            "  Date: 2026-12-31T02:00:00.0000000Z",
            "  Event ID: 411",
            "  Level: Error",
            @"  User: CORP\Li",
            "  Description:",
            @"Device HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0265&COL02\8&FAKEBT01&0&0001 (Alice's Magic Trackpad AA:BB:CC:DD:EE:FF) failed.",
            "Driver Name: customconflict.inf",
            "Service: ThirdPartyTpFilter",
            "Problem: 0x20",
            "Problem Status: 0xC0000034",
            "",
            // 2. Known conflicting driver provider event without device token
            "Event[1]:",
            "  Source: MagicUtilities",
            "  Date: 2026-12-31T02:01:00.0000000Z",
            "  Event ID: 500",
            "  Level: Warning",
            "  Description:",
            "Magic Utilities hijacked Bluetooth HID for Alice on 11-22-33-44-55-66.",
            "Driver Name: magicutilities_tp.inf",
            "Service: MagicUtilities",
            "Problem: 0x0",
            "",
            // 3. Unrelated non-Apple device with third-party driver -> MUST be excluded
            "Event[2]:",
            "  Source: Microsoft-Windows-Kernel-PnP",
            "  Date: 2026-12-31T02:02:00.0000000Z",
            "  Event ID: 410",
            "  Level: Information",
            "  Description:",
            @"Device USB\VID_046D&PID_C52B&MI_01\6&9999&0&0001 started.",
            "Driver Name: logitech_custom.inf",
            "Service: ThirdPartyMouse"
        });

        string sanitized = SystemEventLogSanitizer.Sanitize(rawEvents);

        AssertTrue(sanitized.Contains("Event[0]:", StringComparison.Ordinal), "Apple VID/PID conflict event must be retained.");
        AssertTrue(sanitized.Contains(@"Device: HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0265&COL02\<REDACTED>", StringComparison.Ordinal), "Apple Col02 device token must be projected and redacted.");
        AssertTrue(sanitized.Contains("Driver Name: customconflict.inf", StringComparison.Ordinal), "Third-party INF on supported Apple VID/PID event must be retained.");
        AssertTrue(sanitized.Contains("Service: ThirdPartyTpFilter", StringComparison.Ordinal), "Third-party Service on supported Apple VID/PID event must be retained.");
        AssertTrue(sanitized.Contains("Problem: 0x20", StringComparison.Ordinal), "Problem code must be retained.");
        AssertTrue(sanitized.Contains("Problem Status: 0xC0000034", StringComparison.Ordinal), "Problem Status must be retained.");

        AssertTrue(sanitized.Contains("Event[1]:", StringComparison.Ordinal), "Known conflicting provider event must be retained.");
        AssertTrue(sanitized.Contains("Source: MagicUtilities", StringComparison.Ordinal), "MagicUtilities source must be retained.");
        AssertTrue(sanitized.Contains("Driver Name: magicutilities_tp.inf", StringComparison.Ordinal), "MagicUtilities INF must be retained.");
        AssertTrue(sanitized.Contains("Service: MagicUtilities", StringComparison.Ordinal), "MagicUtilities service must be retained.");

        AssertFalse(sanitized.Contains("Event[2]:", StringComparison.Ordinal), "Unrelated non-Apple device event must be dropped.");
        AssertFalse(sanitized.Contains("ThirdPartyMouse", StringComparison.Ordinal), "Unrelated third-party service must not appear.");
        AssertFalse(sanitized.Contains("Description:", StringComparison.Ordinal), "Free-text Description must never appear.");
        AssertFalse(sanitized.Contains("Alice", StringComparison.OrdinalIgnoreCase), "Free-text personal name must not leak.");
        AssertFalse(sanitized.Contains("hijacked", StringComparison.OrdinalIgnoreCase), "Free-text prose must not leak.");
        AssertFalse(sanitized.Contains("AA:BB:CC:DD:EE:FF", StringComparison.OrdinalIgnoreCase), "Colon MAC in free text must not leak.");
        AssertFalse(sanitized.Contains("11-22-33-44-55-66", StringComparison.OrdinalIgnoreCase), "Hyphen MAC in free text must not leak.");
    }

    [Fact]
    public async Task TestExportZipAsyncExpandedStructureAndZeroPiiAudit()
    {
        var bundle = new DiagnosticsBundle
        {
            CollectedAtUtc = new DateTime(2026, 12, 31, 15, 30, 0, DateTimeKind.Utc),
            OsVersion = "Windows 11 Pro 24H2 (Build 26100.2033)",
            Architecture = "OS=X64, Process=X64",
            ControlPanelVersion = "2.4.0-test",
            IsProcessElevated = false,
            SecureBootState = "Enabled",
            TestSigningState = "Disabled",
            PrecisionTouchPad = new PrecisionTouchPadDiagnostics
            {
                Status = "Configured",
                Values = new Dictionary<string, int?>
                {
                    ["TapsEnabled"] = 1,
                    ["ThreeFingerSlideEnabled"] = 1,
                    ["AAPThreshold"] = 2
                }
            },
            ConflictingDrivers = new DriverStoreScanResult
            {
                Status = "OK",
                Drivers = new[]
                {
                    new DriverStoreDriverInfo
                    {
                        PublishedName = "oem14.inf",
                        OriginalName = "magicutilities_tp.inf",
                        Provider = "Magic Utilities",
                        DriverVersion = "03/10/2025 3.1.2.0",
                        SignerName = "Magic Utilities Code Signing",
                        MatchCategory = "Magic Utilities"
                    }
                }
            },
            Devices = new[]
            {
                new PnpDeviceInfo
                {
                    InstanceId = @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0324&COL01\8&SECRET99&0&0000",
                    ParentInstanceId = @"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0324\7&SECRET99&0&AABBCCDDEEFF_C00000000",
                    FriendlyName = "Alice's Magic Trackpad",
                    Transport = "Bluetooth",
                    DiagnosticRole = "Primary",
                    Service = "mshidkmdf",
                    LowerFilters = new[] { "AmtPtpHidFilter" },
                    UpperFilters = Array.Empty<string>(),
                    IsPresent = true,
                    StatusSummary = "Started (OK)",
                    ProblemDescription = "None (0)",
                    HardwareIds = new[] { @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0324&COL01" }
                },
                new PnpDeviceInfo
                {
                    InstanceId = @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0324&COL02\8&SECRET99&0&0001",
                    ParentInstanceId = @"BTHENUM\DEV_AABBCCDDEEFF\7&SECRET99&0&BluetoothDevice_AABBCCDDEEFF",
                    FriendlyName = "李华的 Magic Trackpad",
                    Transport = "Bluetooth",
                    DiagnosticRole = "BluetoothCol02",
                    Service = "mouhid",
                    IsPresent = true,
                    StatusSummary = "Started (OK)",
                    ProblemDescription = "None (0)",
                    HardwareIds = new[] { @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0324&COL02" }
                }
            },
            Settings = new DriverSettingsSnapshot(),
            SystemEventsExcerpt = string.Join("\r\n", new[]
            {
                "Event[0]:",
                "  Source: Microsoft-Windows-Kernel-PnP",
                "  Date: 2026-12-31T15:00:00.0000000Z",
                "  Event ID: 411",
                "  Level: Error",
                "  Description:",
                @"Device HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0324&COL02\8&SECRET99&0&0001 with MAC AA:BB:CC:DD:EE:FF failed.",
                "Driver Name: magicutilities_tp.inf",
                "Service: MagicUtilities",
                "Problem: 0x20"
            }),
            SetupApiExcerpt = @"Stage C:\Users\Li\Downloads\driver.zip for BluetoothDevice_112233445566 (AA-BB-CC-DD-EE-FF).",
            RecoveryLog = "[15:29:00] Checked AA:BB:CC:DD:EE:FF and 11-22-33-44-55-66 for BluetoothDevice_AABBCCDDEEFF"
        };

        string zipPath = Path.Combine(Path.GetTempPath(), $"mt2-expanded-diag-{Guid.NewGuid():N}.zip");
        try
        {
            await DiagnosticsService.ExportZipAsync(bundle, zipPath);
            AssertTrue(File.Exists(zipPath), "Expected ZIP archive to be created.");

            using ZipArchive archive = ZipFile.OpenRead(zipPath);
            string[] expectedEntries =
            {
                "summary.txt",
                "devices.json",
                "environment.json",
                "settings.json",
                "system-events.txt",
                "setupapi-excerpt.log"
            };

            Regex colonMacRegex = new Regex(@"(?<![0-9A-Fa-f:])(?:[0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}(?![0-9A-Fa-f:])");
            Regex hyphenMacRegex = new Regex(@"(?<![0-9A-Fa-f-])(?:[0-9A-Fa-f]{2}-){5}[0-9A-Fa-f]{2}(?![0-9A-Fa-f-])");
            Regex devMacRegex = new Regex(@"\b(?:DEV_|BluetoothDevice_)[0-9A-Fa-f]{12}\b", RegexOptions.IgnoreCase);
            Regex sidRegex = new Regex(@"\bS-1-\d+(?:-\d+){2,}\b", RegexOptions.IgnoreCase);

            var contents = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string entryName in expectedEntries)
            {
                ZipArchiveEntry? entry = archive.GetEntry(entryName);
                AssertTrue(entry != null, $"ZIP archive must contain '{entryName}'.");
                using StreamReader reader = new StreamReader(entry!.Open());
                string text = reader.ReadToEnd();
                contents[entryName] = text;

                // Zero-PII regex audit across every entry in the archive.
                AssertFalse(colonMacRegex.IsMatch(text), $"ZIP/{entryName} must not contain colon-separated MAC.");
                AssertFalse(hyphenMacRegex.IsMatch(text), $"ZIP/{entryName} must not contain hyphen-separated MAC.");
                AssertFalse(devMacRegex.IsMatch(text), $"ZIP/{entryName} must not contain DEV_/BluetoothDevice_ MAC.");
                AssertFalse(sidRegex.IsMatch(text), $"ZIP/{entryName} must not contain Windows SID.");
                AssertFalse(text.Contains("Alice", StringComparison.OrdinalIgnoreCase), $"ZIP/{entryName} must not leak Alice.");
                AssertFalse(text.Contains("李华", StringComparison.Ordinal), $"ZIP/{entryName} must not leak 李华.");
                AssertFalse(text.Contains("SECRET99", StringComparison.OrdinalIgnoreCase), $"ZIP/{entryName} must not leak PnP instance suffix.");
                AssertFalse(text.Contains(@"C:\Users\Li\", StringComparison.OrdinalIgnoreCase), $"ZIP/{entryName} must not leak short-username profile path.");
            }

            // Verify expanded environment & conflict fields in summary.txt
            string summaryText = contents["summary.txt"];
            AssertTrue(summaryText.Contains("Process Elevated (Admin): False", StringComparison.Ordinal), "summary.txt must include IsProcessElevated.");
            AssertTrue(summaryText.Contains("UEFI Secure Boot: Enabled", StringComparison.Ordinal), "summary.txt must include SecureBootState.");
            AssertTrue(summaryText.Contains("Test Signing: Disabled", StringComparison.Ordinal), "summary.txt must include TestSigningState.");
            AssertTrue(summaryText.Contains("TapsEnabled=1", StringComparison.Ordinal), "summary.txt must include PrecisionTouchPad values.");
            AssertTrue(summaryText.Contains("oem14.inf (magicutilities_tp.inf)", StringComparison.Ordinal), "summary.txt must include DriverStore conflicting INF.");

            // Verify environment.json structure
            using JsonDocument envDoc = JsonDocument.Parse(contents["environment.json"]);
            AssertFalse(envDoc.RootElement.GetProperty("IsProcessElevated").GetBoolean(), "environment.json IsProcessElevated mismatch.");
            AssertEqual("Enabled", envDoc.RootElement.GetProperty("SecureBootState").GetString(), "environment.json SecureBootState mismatch.");
            AssertEqual("Disabled", envDoc.RootElement.GetProperty("TestSigningState").GetString(), "environment.json TestSigningState mismatch.");
            AssertEqual("Configured", envDoc.RootElement.GetProperty("PrecisionTouchPad").GetProperty("Status").GetString(), "environment.json PrecisionTouchPad status mismatch.");
            AssertEqual(1, envDoc.RootElement.GetProperty("PrecisionTouchPad").GetProperty("Values").GetProperty("TapsEnabled").GetInt32(), "environment.json TapsEnabled mismatch.");
            AssertEqual("oem14.inf", envDoc.RootElement.GetProperty("ConflictingDrivers").GetProperty("Drivers")[0].GetProperty("PublishedName").GetString(), "environment.json ConflictingDrivers mismatch.");
        }
        finally
        {
            if (File.Exists(zipPath))
                File.Delete(zipPath);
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
