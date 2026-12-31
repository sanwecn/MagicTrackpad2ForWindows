using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
