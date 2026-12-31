using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.Shared;
using AmtPtpControlPanel.WinUI3;

namespace AmtPtpControlPanel.WinUI3.Tests
{
    internal sealed class InMemoryRegistryNode
    {
        public string Path { get; }
        public Dictionary<string, int> Values { get; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, object> RawValues { get; } = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, InMemoryRegistryNode> Children { get; } = new Dictionary<string, InMemoryRegistryNode>(StringComparer.OrdinalIgnoreCase);

        public InMemoryRegistryNode(string path)
        {
            Path = path;
        }
    }

    internal sealed class InMemoryRegistry : ISettingsRegistry
    {
        private readonly InMemoryRegistryNode _root = new InMemoryRegistryNode("");

        public Func<string, bool, Exception?>? OnOpenSubKey { get; set; }
        public Func<string, string, Exception?>? OnGetValue { get; set; }
        public Func<string, string, int, Exception?>? OnSetValue { get; set; }

        public InMemoryRegistryNode EnsurePath(string path)
        {
            InMemoryRegistryNode current = _root;
            string acc = "";
            foreach (string segment in SplitPath(path))
            {
                acc = acc.Length == 0 ? segment : acc + @"\" + segment;
                if (!current.Children.TryGetValue(segment, out InMemoryRegistryNode? next))
                {
                    next = new InMemoryRegistryNode(acc);
                    current.Children[segment] = next;
                }
                current = next;
            }
            return current;
        }

        public InMemoryRegistryNode? FindPath(string path)
        {
            InMemoryRegistryNode current = _root;
            foreach (string segment in SplitPath(path))
            {
                if (!current.Children.TryGetValue(segment, out InMemoryRegistryNode? next))
                    return null;
                current = next;
            }
            return current;
        }

        public bool PathExists(string path) => FindPath(path) != null;

        public ISettingsRegistryKey? OpenSubKey(string name, bool writable)
        {
            Exception? ex = OnOpenSubKey?.Invoke(name, writable);
            if (ex != null)
                throw ex;

            InMemoryRegistryNode? node = FindPath(name);
            return node != null ? new InMemoryRegistryKey(this, node) : null;
        }

        internal static string[] SplitPath(string path) =>
            path.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);

        private sealed class InMemoryRegistryKey : ISettingsRegistryKey
        {
            private readonly InMemoryRegistry _registry;
            private readonly InMemoryRegistryNode _node;

            public InMemoryRegistryKey(InMemoryRegistry registry, InMemoryRegistryNode node)
            {
                _registry = registry;
                _node = node;
            }

            public int ValueCount => _node.Values.Count + _node.RawValues.Count;

            public int SubKeyCount => _node.Children.Count;

            public object? GetValue(string name)
            {
                Exception? ex = _registry.OnGetValue?.Invoke(_node.Path, name);
                if (ex != null)
                    throw ex;

                if (_node.RawValues.TryGetValue(name, out object? rawValue))
                    return rawValue;

                return _node.Values.TryGetValue(name, out int value) ? value : null;
            }

            public void SetValue(string name, int value)
            {
                Exception? ex = _registry.OnSetValue?.Invoke(_node.Path, name, value);
                if (ex != null)
                    throw ex;

                _node.RawValues.Remove(name);
                _node.Values[name] = value;
            }

            public void DeleteValue(string name)
            {
                _node.RawValues.Remove(name);
                _node.Values.Remove(name);
            }

            public ISettingsRegistryKey? OpenSubKey(string name, bool writable)
            {
                string fullPath = _node.Path.Length == 0 ? name : _node.Path + @"\" + name;
                Exception? ex = _registry.OnOpenSubKey?.Invoke(fullPath, writable);
                if (ex != null)
                    throw ex;

                InMemoryRegistryNode current = _node;
                foreach (string segment in SplitPath(name))
                {
                    if (!current.Children.TryGetValue(segment, out InMemoryRegistryNode? next))
                        return null;
                    current = next;
                }

                return new InMemoryRegistryKey(_registry, current);
            }

            public ISettingsRegistryKey CreateSubKey(string name, bool writable)
            {
                InMemoryRegistryNode current = _node;
                string acc = _node.Path;
                foreach (string segment in SplitPath(name))
                {
                    acc = acc.Length == 0 ? segment : acc + @"\" + segment;
                    if (!current.Children.TryGetValue(segment, out InMemoryRegistryNode? next))
                    {
                        next = new InMemoryRegistryNode(acc);
                        current.Children[segment] = next;
                    }
                    current = next;
                }

                return new InMemoryRegistryKey(_registry, current);
            }

            public void DeleteSubKey(string name)
            {
                _node.Children.Remove(name);
            }

            public void Dispose()
            {
            }
        }
    }

    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static async Task<int> Main()
        {
            Run("Load_ReadsUsbFallsBackToBtAndDefaults", Load_ReadsUsbFallsBackToBtAndDefaults);
            Run("Load_ReportsConflictingUsbAndBluetoothValues", Load_ReportsConflictingUsbAndBluetoothValues);
            Run("Load_ReportsKeyOpenAndValueReadErrors", Load_ReportsKeyOpenAndValueReadErrors);
            Run("SyncMissingValues_CopiesBothWaysAndReportsConflictsWithoutOverwriting", SyncMissingValues_CopiesBothWaysAndReportsConflictsWithoutOverwriting);
            Run("SyncMissingValues_SkipsWhenOnlyOneDriverInstalled", SyncMissingValues_SkipsWhenOnlyOneDriverInstalled);
            Run("SyncMissingValues_ReportsErrors", SyncMissingValues_ReportsErrors);
            Run(nameof(Save_PreservesUnsupportedValues), Save_PreservesUnsupportedValues);
            Run(nameof(Conflict_RequiresSuccessfulSave), Conflict_RequiresSuccessfulSave);
            Run("SyncMissingValues_DoesNotOverwriteOnReadErrorInEitherDirection", SyncMissingValues_DoesNotOverwriteOnReadErrorInEitherDirection);
            Run("SyncMissingValues_DoesNotOverwriteOnUnexpectedTypeInEitherDirection", SyncMissingValues_DoesNotOverwriteOnUnexpectedTypeInEitherDirection);
            Run("Save_UsbOnlyDoesNotCreateBluetoothServiceKey", Save_UsbOnlyDoesNotCreateBluetoothServiceKey);
            Run("Save_BluetoothOnlyDoesNotCreateUsbServiceKey", Save_BluetoothOnlyDoesNotCreateUsbServiceKey);
            Run("Save_NeitherDriverInstalledThrowsWithoutCreatingKeys", Save_NeitherDriverInstalledThrowsWithoutCreatingKeys);
            Run("Save_BothDriversWritesBothKeys", Save_BothDriversWritesBothKeys);
            Run("Save_SecondWriteFailureRollsBackExistingFirstDriverValues", Save_SecondWriteFailureRollsBackExistingFirstDriverValues);
            Run("Save_SecondWriteFailureRemovesNewlyCreatedParametersSubkey", Save_SecondWriteFailureRemovesNewlyCreatedParametersSubkey);
            Run("Save_FirstWritePartialFailureRollsBackFirstDriver", Save_FirstWritePartialFailureRollsBackFirstDriver);
            Run("Save_RollbackPreservesConcurrentWriterValuesAndNonEmptyKey", Save_RollbackPreservesConcurrentWriterValuesAndNonEmptyKey);
            Run("Save_PartialFailureRollbackPreservesUntouchedConcurrentWrite", Save_PartialFailureRollbackPreservesUntouchedConcurrentWrite);
            Run("ThreeFingerDragKeys_SyncConflictLoadAndTwoKeyOnlyEdit", ThreeFingerDragKeys_SyncConflictLoadAndTwoKeyOnlyEdit);
            Run("UsbDevice_ClassifiesAbsentVsFailureCorrectly", UsbDevice_ClassifiesAbsentVsFailureCorrectly);
            Run("BtDevice_ClassifiesAbsentVsFailureCorrectly", BtDevice_ClassifiesAbsentVsFailureCorrectly);

            Console.WriteLine();
            Console.WriteLine($"Total: {_passed + _failed}, Passed: {_passed}, Failed: {_failed}");

            Console.WriteLine();
            int diagnosticsExitCode = await DiagnosticsTests.RunAllAsync();
            int touchpadExitCode = TouchpadReaderTests.RunAll();
            return (_failed == 0 && diagnosticsExitCode == 0 && touchpadExitCode == 0) ? 0 : 1;
        }

        private static void Save_PreservesUnsupportedValues()
        {
            foreach (bool onUsb in new[] { true, false })
            {
                var registry = new InMemoryRegistry();
                var usb = registry.EnsurePath(SettingsService.UmdfParametersPath);
                var bt = registry.EnsurePath(SettingsService.FilterParametersPath);
                var invalid = onUsb ? usb : bt;
                invalid.RawValues["PalmRejection"] = "keep-me";
                invalid.Values["Other"] = 15;
                (onUsb ? bt : usb).Values["PalmRejection"] = 1;
                bool rejected = false;
                try
                {
                    SettingsService.Save(new TrackpadSettings(), registry);
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("PalmRejection"))
                {
                    rejected = true;
                }
                Assert(rejected, "Expected unsupported value to prevent save.");
                AssertEqual("keep-me", invalid.RawValues["PalmRejection"], "Unexpected raw value change.");
                AssertEqual(15, invalid.Values["Other"], "Unrelated setting changed.");
                Assert(!usb.Values.ContainsKey("ButtonDisabled") && !bt.Values.ContainsKey("ButtonDisabled"),
                    "Failed save left partial changes.");
            }
        }

        private static void Conflict_RequiresSuccessfulSave()
        {
            var registry = new InMemoryRegistry();
            registry.EnsurePath(SettingsService.UmdfParametersPath).Values["PalmRejection"] = 0;
            registry.EnsurePath(SettingsService.FilterParametersPath).Values["PalmRejection"] = 1;
            var loaded = SettingsService.Load(registry);
            var state = new SettingsConflictState(loaded.HasConflicts);
            Assert(state.RequiresApply(false), "Apply must allow unchanged USB values.");
            registry.OnSetValue = (path, name, value) => path == SettingsService.FilterParametersPath
                ? new IOException("BT write failed") : null;
            try
            {
                SettingsService.Save(loaded.Settings, registry);
                state.MarkSaved();
            }
            catch (IOException) { }
            Assert(state.RequiresApply(false), "Failure must allow retry.");
            registry.OnSetValue = null;
            SettingsService.Save(loaded.Settings, registry);
            state.MarkSaved();
            Assert(!SettingsService.Load(registry).HasConflicts && !state.RequiresApply(false),
                "Successful save should reconcile both stores.");
            Assert(state.RequiresApply(true), "Subsequent edits should still enable Apply.");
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

        private static void Assert(bool condition, string message)
        {
            if (!condition)
                throw new Exception(message);
        }

        private static void AssertEqual<T>(T expected, T actual, string message)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new Exception($"{message} (expected: {expected}, actual: {actual})");
        }

        private static void Load_ReadsUsbFallsBackToBtAndDefaults()
        {
            InMemoryRegistry reg = new InMemoryRegistry();
            InMemoryRegistryNode usb = reg.EnsurePath(SettingsService.UmdfParametersPath);
            InMemoryRegistryNode bt = reg.EnsurePath(SettingsService.FilterParametersPath);

            usb.Values["PalmRejection"] = 1;
            bt.Values["InvertMovement"] = 1;

            SettingsLoadResult result = SettingsService.Load(reg);

            Assert(!result.HasErrors, "Expected no load errors.");
            Assert(!result.HasConflicts, "Expected no conflicts.");
            AssertEqual(1, result.Settings.PalmRejection, "Expected USB PalmRejection.");
            AssertEqual(1, result.Settings.InvertMovement, "Expected BT fallback InvertMovement.");
            AssertEqual(0x08081E, result.Settings.FeedbackClick, "Expected default FeedbackClick.");
        }

        private static void Load_ReportsConflictingUsbAndBluetoothValues()
        {
            InMemoryRegistry reg = new InMemoryRegistry();
            InMemoryRegistryNode usb = reg.EnsurePath(SettingsService.UmdfParametersPath);
            InMemoryRegistryNode bt = reg.EnsurePath(SettingsService.FilterParametersPath);

            usb.Values["FeedbackClick"] = 0x060617;
            bt.Values["FeedbackClick"] = 0x08081E;
            usb.Values["PalmRejection"] = 0;
            bt.Values["PalmRejection"] = 1;
            usb.Values["InvertMovement"] = 1;
            bt.Values["InvertMovement"] = 1;

            SettingsLoadResult result = SettingsService.Load(reg);

            Assert(!result.HasErrors, "Expected no load errors.");
            Assert(result.HasConflicts, "Expected conflicts.");
            AssertEqual(2, result.ConflictingKeys.Count, "Expected exactly 2 conflicting keys.");
            Assert(result.ConflictingKeys.Contains("FeedbackClick"), "Expected FeedbackClick conflict.");
            Assert(result.ConflictingKeys.Contains("PalmRejection"), "Expected PalmRejection conflict.");
            AssertEqual(0x060617, result.Settings.FeedbackClick, "Expected USB value to be loaded.");
            AssertEqual(0, result.Settings.PalmRejection, "Expected USB value to be loaded.");
        }

        private static void Load_ReportsKeyOpenAndValueReadErrors()
        {
            InMemoryRegistry reg = new InMemoryRegistry();
            InMemoryRegistryNode bt = reg.EnsurePath(SettingsService.FilterParametersPath);
            bt.Values["PalmRejection"] = 1;

            reg.OnOpenSubKey = (path, writable) =>
                string.Equals(path, SettingsService.UmdfParametersPath, StringComparison.OrdinalIgnoreCase)
                    ? new UnauthorizedAccessException("USB key denied")
                    : null;

            reg.OnGetValue = (path, name) =>
                string.Equals(name, "InvertMovement", StringComparison.OrdinalIgnoreCase)
                    ? new IOException("Corrupt value")
                    : null;

            SettingsLoadResult result = SettingsService.Load(reg);

            Assert(result.HasErrors, "Expected load errors.");
            AssertEqual(2, result.Errors.Count, "Expected 2 errors (USB open + BT value read).");
            Assert(result.Errors.Any(e => e.Contains("USB key denied")), "Expected USB open error.");
            Assert(result.Errors.Any(e => e.Contains("Corrupt value")), "Expected value read error.");
            AssertEqual(1, result.Settings.PalmRejection, "Expected readable BT value to still load.");
        }

        private static void SyncMissingValues_CopiesBothWaysAndReportsConflictsWithoutOverwriting()
        {
            InMemoryRegistry reg = new InMemoryRegistry();
            InMemoryRegistryNode usb = reg.EnsurePath(SettingsService.UmdfParametersPath);
            InMemoryRegistryNode bt = reg.EnsurePath(SettingsService.FilterParametersPath);

            usb.Values["InvertMovement"] = 1;
            bt.Values["AllowNonAdminAccess"] = 1;
            usb.Values["PalmRejection"] = 0;
            bt.Values["PalmRejection"] = 1;

            SettingsSyncResult result = SettingsService.SyncMissingValues(reg);

            Assert(result.Changed, "Expected sync to report changes.");
            Assert(!result.HasErrors, "Expected no sync errors.");
            Assert(result.HasConflicts, "Expected conflict on PalmRejection.");
            AssertEqual(1, result.ConflictingKeys.Count, "Expected 1 conflicting key.");
            AssertEqual("PalmRejection", result.ConflictingKeys[0], "Expected PalmRejection conflict.");
            AssertEqual(1, bt.Values["InvertMovement"], "Expected InvertMovement copied to BT.");
            AssertEqual(1, usb.Values["AllowNonAdminAccess"], "Expected AllowNonAdminAccess copied to USB.");
            AssertEqual(0, usb.Values["PalmRejection"], "Expected USB PalmRejection untouched.");
            AssertEqual(1, bt.Values["PalmRejection"], "Expected BT PalmRejection untouched.");
        }

        private static void SyncMissingValues_SkipsWhenOnlyOneDriverInstalled()
        {
            InMemoryRegistry reg = new InMemoryRegistry();
            InMemoryRegistryNode usb = reg.EnsurePath(SettingsService.UmdfParametersPath);
            usb.Values["PalmRejection"] = 1;

            SettingsSyncResult result = SettingsService.SyncMissingValues(reg);

            Assert(!result.Changed, "Expected no sync changes when BT driver is absent.");
            Assert(!result.HasConflicts, "Expected no conflicts.");
            Assert(!result.HasErrors, "Expected no errors.");
            Assert(!reg.PathExists(SettingsService.SystemServicesBase + @"\" + SettingsService.FilterServiceName),
                "Expected BT service key not to be created.");
        }

        private static void SyncMissingValues_ReportsErrors()
        {
            InMemoryRegistry reg = new InMemoryRegistry();
            reg.EnsurePath(SettingsService.UmdfParametersPath);
            reg.EnsurePath(SettingsService.FilterParametersPath).Values["PalmRejection"] = 1;

            reg.OnSetValue = (path, name, value) =>
                string.Equals(path, SettingsService.UmdfParametersPath, StringComparison.OrdinalIgnoreCase)
                    ? new UnauthorizedAccessException("Write denied")
                    : null;

            SettingsSyncResult result = SettingsService.SyncMissingValues(reg);

            Assert(!result.Changed, "Expected Changed=false when write fails.");
            Assert(result.HasErrors, "Expected sync error.");
            Assert(result.Errors.Any(e => e.Contains("Write denied")), "Expected write denied error.");
        }

        private static void SyncMissingValues_DoesNotOverwriteOnReadErrorInEitherDirection()
        {
            // Direction 1: USB read throws IOException while BT has a different value;
            // USB must NOT be overwritten, while genuinely missing keys still sync both ways.
            InMemoryRegistry usbFailReg = new InMemoryRegistry();
            InMemoryRegistryNode usb1 = usbFailReg.EnsurePath(SettingsService.UmdfParametersPath);
            InMemoryRegistryNode bt1 = usbFailReg.EnsurePath(SettingsService.FilterParametersPath);
            usb1.Values["PalmRejection"] = 0;
            bt1.Values["PalmRejection"] = 1;
            bt1.Values["AllowNonAdminAccess"] = 1; // genuinely missing on USB
            usb1.Values["InvertMovement"] = 1;     // genuinely missing on BT

            usbFailReg.OnGetValue = (path, name) =>
                string.Equals(path, SettingsService.UmdfParametersPath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(name, "PalmRejection", StringComparison.OrdinalIgnoreCase)
                    ? new IOException("Simulated USB read failure")
                    : null;

            SettingsSyncResult usbFailResult = SettingsService.SyncMissingValues(usbFailReg);
            Assert(usbFailResult.HasErrors, "Expected HasErrors=true when USB read throws.");
            Assert(usbFailResult.Errors.Any(e => e.Contains("Simulated USB read failure")), "Expected USB read failure message.");
            Assert(usbFailResult.Changed, "Expected genuinely missing keys to still sync.");
            AssertEqual(0, usb1.Values["PalmRejection"], "Expected USB PalmRejection NOT to be overwritten on read error.");
            AssertEqual(1, bt1.Values["PalmRejection"], "Expected BT PalmRejection untouched.");
            AssertEqual(1, usb1.Values["AllowNonAdminAccess"], "Expected missing USB key AllowNonAdminAccess synced from BT.");
            AssertEqual(1, bt1.Values["InvertMovement"], "Expected missing BT key InvertMovement synced from USB.");

            // Verify Changed=false when ONLY the failing key differs and no keys are genuinely missing.
            InMemoryRegistry usbFailOnlyReg = new InMemoryRegistry();
            InMemoryRegistryNode usb1Only = usbFailOnlyReg.EnsurePath(SettingsService.UmdfParametersPath);
            InMemoryRegistryNode bt1Only = usbFailOnlyReg.EnsurePath(SettingsService.FilterParametersPath);
            usb1Only.Values["PalmRejection"] = 0;
            bt1Only.Values["PalmRejection"] = 1;
            usbFailOnlyReg.OnGetValue = usbFailReg.OnGetValue;

            SettingsSyncResult usbFailOnlyResult = SettingsService.SyncMissingValues(usbFailOnlyReg);
            Assert(usbFailOnlyResult.HasErrors, "Expected HasErrors=true when USB read throws.");
            Assert(!usbFailOnlyResult.Changed, "Expected Changed=false when USB read fails and no other keys are missing.");
            AssertEqual(0, usb1Only.Values["PalmRejection"], "Expected USB PalmRejection NOT to be overwritten.");

            // Direction 2: BT read throws IOException while USB has a different value;
            // BT must NOT be overwritten, while genuinely missing keys still sync both ways.
            InMemoryRegistry btFailReg = new InMemoryRegistry();
            InMemoryRegistryNode usb2 = btFailReg.EnsurePath(SettingsService.UmdfParametersPath);
            InMemoryRegistryNode bt2 = btFailReg.EnsurePath(SettingsService.FilterParametersPath);
            usb2.Values["PalmRejection"] = 0;
            bt2.Values["PalmRejection"] = 1;
            usb2.Values["InvertMovement"] = 1;     // genuinely missing on BT
            bt2.Values["AllowNonAdminAccess"] = 1; // genuinely missing on USB

            btFailReg.OnGetValue = (path, name) =>
                string.Equals(path, SettingsService.FilterParametersPath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(name, "PalmRejection", StringComparison.OrdinalIgnoreCase)
                    ? new IOException("Simulated BT read failure")
                    : null;

            SettingsSyncResult btFailResult = SettingsService.SyncMissingValues(btFailReg);
            Assert(btFailResult.HasErrors, "Expected HasErrors=true when BT read throws.");
            Assert(btFailResult.Errors.Any(e => e.Contains("Simulated BT read failure")), "Expected BT read failure message.");
            Assert(btFailResult.Changed, "Expected genuinely missing keys to still sync.");
            AssertEqual(1, bt2.Values["PalmRejection"], "Expected BT PalmRejection NOT to be overwritten on read error.");
            AssertEqual(0, usb2.Values["PalmRejection"], "Expected USB PalmRejection untouched.");
            AssertEqual(1, bt2.Values["InvertMovement"], "Expected missing BT key InvertMovement synced from USB.");
            AssertEqual(1, usb2.Values["AllowNonAdminAccess"], "Expected missing USB key AllowNonAdminAccess synced from BT.");
        }

        private static void SyncMissingValues_DoesNotOverwriteOnUnexpectedTypeInEitherDirection()
        {
            // Unexpected non-int type on USB (string) and on BT (byte[]) must not be overwritten,
            // must record errors, and genuinely missing keys must still sync both ways.
            InMemoryRegistry reg = new InMemoryRegistry();
            InMemoryRegistryNode usb = reg.EnsurePath(SettingsService.UmdfParametersPath);
            InMemoryRegistryNode bt = reg.EnsurePath(SettingsService.FilterParametersPath);

            usb.RawValues["PalmRejection"] = "unexpected-string";
            bt.Values["PalmRejection"] = 1;

            usb.Values["StopPressure"] = 10;
            bt.RawValues["StopPressure"] = new byte[] { 1, 2, 3, 4 };

            usb.Values["InvertMovement"] = 1;      // genuinely missing on BT
            bt.Values["AllowNonAdminAccess"] = 1;  // genuinely missing on USB

            SettingsSyncResult result = SettingsService.SyncMissingValues(reg);
            Assert(result.HasErrors, "Expected HasErrors=true for unexpected registry value types.");
            AssertEqual(2, result.Errors.Count, "Expected 2 errors for unexpected types on USB and BT.");
            Assert(result.Changed, "Expected genuinely missing keys to still sync.");
            Assert(!usb.Values.ContainsKey("PalmRejection"), "Expected USB PalmRejection not overwritten with int.");
            AssertEqual("unexpected-string", (string)usb.RawValues["PalmRejection"], "Expected USB unexpected-type value preserved.");
            Assert(!bt.Values.ContainsKey("StopPressure"), "Expected BT StopPressure not overwritten with int.");
            Assert(bt.RawValues.ContainsKey("StopPressure"), "Expected BT unexpected-type value preserved.");
            AssertEqual(1, bt.Values["InvertMovement"], "Expected missing BT key InvertMovement synced.");
            AssertEqual(1, usb.Values["AllowNonAdminAccess"], "Expected missing USB key AllowNonAdminAccess synced.");
        }

        private static void Save_UsbOnlyDoesNotCreateBluetoothServiceKey()
        {
            InMemoryRegistry reg = new InMemoryRegistry();
            reg.EnsurePath(SettingsService.WudfServicesBase + @"\" + SettingsService.UmdfServiceName);
            reg.EnsurePath(SettingsService.SystemServicesBase);

            TrackpadSettings settings = new TrackpadSettings { PalmRejection = 1, InvertMovement = 1 };
            SettingsService.Save(settings, reg);

            InMemoryRegistryNode? usbParams = reg.FindPath(SettingsService.UmdfParametersPath);
            Assert(usbParams != null, "Expected USB Parameters key to be created.");
            AssertEqual(1, usbParams!.Values["PalmRejection"], "Expected USB PalmRejection saved.");
            AssertEqual(1, usbParams.Values["InvertMovement"], "Expected USB InvertMovement saved.");
            Assert(!reg.PathExists(SettingsService.SystemServicesBase + @"\" + SettingsService.FilterServiceName),
                "Expected Bluetooth service key NOT to be created.");
        }

        private static void Save_BluetoothOnlyDoesNotCreateUsbServiceKey()
        {
            InMemoryRegistry reg = new InMemoryRegistry();
            reg.EnsurePath(SettingsService.WudfServicesBase);
            reg.EnsurePath(SettingsService.SystemServicesBase + @"\" + SettingsService.FilterServiceName);

            TrackpadSettings settings = new TrackpadSettings { ButtonDisabled = 1, FeedbackClick = 0, FeedbackRelease = 0 };
            SettingsService.Save(settings, reg);

            InMemoryRegistryNode? btParams = reg.FindPath(SettingsService.FilterParametersPath);
            Assert(btParams != null, "Expected BT Parameters key to be created.");
            AssertEqual(1, btParams!.Values["ButtonDisabled"], "Expected BT ButtonDisabled saved.");
            Assert(!reg.PathExists(SettingsService.WudfServicesBase + @"\" + SettingsService.UmdfServiceName),
                "Expected USB service key NOT to be created.");
        }

        private static void Save_NeitherDriverInstalledThrowsWithoutCreatingKeys()
        {
            InMemoryRegistry reg = new InMemoryRegistry();
            reg.EnsurePath(SettingsService.WudfServicesBase);
            reg.EnsurePath(SettingsService.SystemServicesBase);

            bool threw = false;
            try
            {
                SettingsService.Save(new TrackpadSettings(), reg);
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }

            Assert(threw, "Expected InvalidOperationException when neither driver is installed.");
            Assert(!reg.PathExists(SettingsService.WudfServicesBase + @"\" + SettingsService.UmdfServiceName),
                "Expected no USB service key created.");
            Assert(!reg.PathExists(SettingsService.SystemServicesBase + @"\" + SettingsService.FilterServiceName),
                "Expected no BT service key created.");
        }

        private static void Save_BothDriversWritesBothKeys()
        {
            InMemoryRegistry reg = new InMemoryRegistry();
            reg.EnsurePath(SettingsService.WudfServicesBase + @"\" + SettingsService.UmdfServiceName);
            reg.EnsurePath(SettingsService.SystemServicesBase + @"\" + SettingsService.FilterServiceName);

            TrackpadSettings settings = new TrackpadSettings
            {
                FeedbackClick = 0x040415,
                FeedbackRelease = 0x000010,
                PalmRejection = 1,
                AllowNonAdminAccess = 1
            };
            SettingsService.Save(settings, reg);

            InMemoryRegistryNode? usbParams = reg.FindPath(SettingsService.UmdfParametersPath);
            InMemoryRegistryNode? btParams = reg.FindPath(SettingsService.FilterParametersPath);
            Assert(usbParams != null && btParams != null, "Expected both Parameters keys created.");
            AssertEqual(0x040415, usbParams!.Values["FeedbackClick"], "USB FeedbackClick mismatch.");
            AssertEqual(0x040415, btParams!.Values["FeedbackClick"], "BT FeedbackClick mismatch.");
            AssertEqual(1, usbParams.Values["AllowNonAdminAccess"], "USB AllowNonAdminAccess mismatch.");
            AssertEqual(1, btParams.Values["AllowNonAdminAccess"], "BT AllowNonAdminAccess mismatch.");
        }

        private static void Save_SecondWriteFailureRollsBackExistingFirstDriverValues()
        {
            InMemoryRegistry reg = new InMemoryRegistry();
            InMemoryRegistryNode usbParams = reg.EnsurePath(SettingsService.UmdfParametersPath);
            InMemoryRegistryNode btParams = reg.EnsurePath(SettingsService.FilterParametersPath);

            usbParams.Values["PalmRejection"] = 1;
            usbParams.Values["FeedbackClick"] = 0x060617;
            // InvertMovement intentionally absent before Save.
            btParams.Values["PalmRejection"] = 1;

            reg.OnSetValue = (path, name, value) =>
                string.Equals(path, SettingsService.FilterParametersPath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(name, "PalmRejection", StringComparison.OrdinalIgnoreCase)
                    ? new IOException("Simulated BT write failure")
                    : null;

            TrackpadSettings updated = new TrackpadSettings
            {
                PalmRejection = 0,
                FeedbackRelease = 0x000010,
                FeedbackClick = 0x040415,
                InvertMovement = 1
            };

            bool threw = false;
            try
            {
                SettingsService.Save(updated, reg);
            }
            catch (IOException ex) when (ex.Message.Contains("Simulated BT write failure"))
            {
                threw = true;
            }

            Assert(threw, "Expected IOException from second driver write.");
            AssertEqual(1, usbParams.Values["PalmRejection"], "Expected USB PalmRejection rolled back.");
            AssertEqual(0x060617, usbParams.Values["FeedbackClick"], "Expected USB FeedbackClick rolled back.");
            Assert(!usbParams.Values.ContainsKey("InvertMovement"), "Expected newly added USB InvertMovement removed on rollback.");
            AssertEqual(1, btParams.Values["PalmRejection"], "Expected BT PalmRejection rolled back.");
            Assert(!btParams.Values.ContainsKey("ButtonDisabled"), "Expected partial BT ButtonDisabled removed on rollback.");
        }

        private static void Save_SecondWriteFailureRemovesNewlyCreatedParametersSubkey()
        {
            InMemoryRegistry reg = new InMemoryRegistry();
            reg.EnsurePath(SettingsService.WudfServicesBase + @"\" + SettingsService.UmdfServiceName);
            reg.EnsurePath(SettingsService.SystemServicesBase + @"\" + SettingsService.FilterServiceName);

            reg.OnSetValue = (path, name, value) =>
                string.Equals(path, SettingsService.FilterParametersPath, StringComparison.OrdinalIgnoreCase)
                    ? new UnauthorizedAccessException("BT denied")
                    : null;

            bool threw = false;
            try
            {
                SettingsService.Save(new TrackpadSettings { PalmRejection = 1 }, reg);
            }
            catch (UnauthorizedAccessException)
            {
                threw = true;
            }

            Assert(threw, "Expected UnauthorizedAccessException from BT write.");
            Assert(!reg.PathExists(SettingsService.UmdfParametersPath),
                "Expected newly created USB Parameters subkey to be deleted on rollback.");
            Assert(!reg.PathExists(SettingsService.FilterParametersPath),
                "Expected newly created BT Parameters subkey to be deleted on rollback.");
        }

        private static void Save_FirstWritePartialFailureRollsBackFirstDriver()
        {
            InMemoryRegistry reg = new InMemoryRegistry();
            InMemoryRegistryNode usbParams = reg.EnsurePath(SettingsService.UmdfParametersPath);
            usbParams.Values["ButtonDisabled"] = 1;

            reg.OnSetValue = (path, name, value) =>
                string.Equals(name, "PalmRejection", StringComparison.OrdinalIgnoreCase)
                    ? new IOException("Mid-write failure")
                    : null;

            bool threw = false;
            try
            {
                SettingsService.Save(new TrackpadSettings { ButtonDisabled = 0, PalmRejection = 1 }, reg);
            }
            catch (IOException)
            {
                threw = true;
            }

            Assert(threw, "Expected IOException on mid-write failure.");
            AssertEqual(1, usbParams.Values["ButtonDisabled"], "Expected USB ButtonDisabled restored.");
            Assert(!usbParams.Values.ContainsKey("FeedbackClick"), "Expected newly written USB FeedbackClick removed.");
        }

        private static void Save_RollbackPreservesConcurrentWriterValuesAndNonEmptyKey()
        {
            InMemoryRegistry reg = new InMemoryRegistry();
            reg.EnsurePath(SettingsService.WudfServicesBase + @"\" + SettingsService.UmdfServiceName);
            reg.EnsurePath(SettingsService.SystemServicesBase + @"\" + SettingsService.FilterServiceName);

            reg.OnSetValue = (path, name, value) =>
            {
                if (string.Equals(path, SettingsService.FilterParametersPath, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(name, "FeedbackClick", StringComparison.OrdinalIgnoreCase))
                {
                    // Simulate a concurrent writer creating unrelated values in both newly created Parameters keys
                    // before the second driver's write fails.
                    reg.FindPath(SettingsService.UmdfParametersPath)!.Values["ConcurrentUsbValue"] = 123;
                    reg.FindPath(SettingsService.FilterParametersPath)!.Values["ConcurrentBtValue"] = 456;
                    return new IOException("Simulated BT failure after concurrent write");
                }

                return null;
            };

            bool threw = false;
            try
            {
                SettingsService.Save(new TrackpadSettings { ButtonDisabled = 1, FeedbackClick = 0, FeedbackRelease = 0, PalmRejection = 1 }, reg);
            }
            catch (IOException ex) when (ex.Message.Contains("Simulated BT failure after concurrent write"))
            {
                threw = true;
            }

            Assert(threw, "Expected IOException from BT write.");

            InMemoryRegistryNode? usbParams = reg.FindPath(SettingsService.UmdfParametersPath);
            InMemoryRegistryNode? btParams = reg.FindPath(SettingsService.FilterParametersPath);
            Assert(usbParams != null, "Expected non-empty USB Parameters key to be preserved.");
            Assert(btParams != null, "Expected non-empty BT Parameters key to be preserved.");
            AssertEqual(1, usbParams!.Values.Count, "Expected only the concurrent USB value to remain.");
            AssertEqual(123, usbParams.Values["ConcurrentUsbValue"], "Expected concurrent USB value preserved.");
            AssertEqual(1, btParams!.Values.Count, "Expected only the concurrent BT value to remain.");
            AssertEqual(456, btParams.Values["ConcurrentBtValue"], "Expected concurrent BT value preserved.");
        }

        private static void Save_PartialFailureRollbackPreservesUntouchedConcurrentWrite()
        {
            InMemoryRegistry reg = new InMemoryRegistry();
            InMemoryRegistryNode usbParams = reg.EnsurePath(SettingsService.UmdfParametersPath);
            usbParams.Values["ButtonDisabled"] = 1;
            usbParams.Values["UnrelatedSetting"] = 99;

            reg.OnSetValue = (path, name, value) =>
            {
                if (string.Equals(name, "FeedbackRelease", StringComparison.OrdinalIgnoreCase))
                {
                    // Simulate a concurrent writer updating PalmRejection (which this transaction has not written yet)
                    // right before this transaction fails on FeedbackRelease.
                    usbParams.Values["PalmRejection"] = 1;
                    return new IOException("Mid-write failure");
                }

                return null;
            };

            bool threw = false;
            try
            {
                SettingsService.Save(new TrackpadSettings { ButtonDisabled = 0, FeedbackClick = 0x040415, FeedbackRelease = 0x000010, PalmRejection = 0 }, reg);
            }
            catch (IOException)
            {
                threw = true;
            }

            Assert(threw, "Expected IOException on mid-write failure.");
            AssertEqual(1, usbParams.Values["ButtonDisabled"], "Expected USB ButtonDisabled restored.");
            Assert(!usbParams.Values.ContainsKey("FeedbackClick"), "Expected newly written FeedbackClick removed.");
            AssertEqual(1, usbParams.Values["PalmRejection"], "Expected untouched concurrent PalmRejection write preserved.");
            AssertEqual(99, usbParams.Values["UnrelatedSetting"], "Expected unrelated setting preserved.");
        }

        private static void ThreeFingerDragKeys_SyncConflictLoadAndTwoKeyOnlyEdit()
        {
            // 1. Missing-value sync both ways for ThreeFingerDrag (USB -> BT) and
            //    ThreeFingerDragReleaseDelayMs (BT -> USB).
            InMemoryRegistry syncReg = new InMemoryRegistry();
            InMemoryRegistryNode syncUsb = syncReg.EnsurePath(SettingsService.UmdfParametersPath);
            InMemoryRegistryNode syncBt = syncReg.EnsurePath(SettingsService.FilterParametersPath);
            syncUsb.Values["ThreeFingerDrag"] = 1;
            syncBt.Values["ThreeFingerDragReleaseDelayMs"] = 650;

            SettingsSyncResult syncResult = SettingsService.SyncMissingValues(syncReg);
            Assert(syncResult.Changed, "Expected sync to copy missing three-finger drag keys.");
            Assert(!syncResult.HasConflicts && !syncResult.HasErrors, "Expected clean sync for missing drag keys.");
            AssertEqual(1, syncBt.Values["ThreeFingerDrag"], "Expected ThreeFingerDrag synced to BT.");
            AssertEqual(650, syncUsb.Values["ThreeFingerDragReleaseDelayMs"], "Expected ThreeFingerDragReleaseDelayMs synced to USB.");

            // 2. Conflict detection in both SyncMissingValues and Load for the two new keys.
            InMemoryRegistry conflictReg = new InMemoryRegistry();
            InMemoryRegistryNode conflictUsb = conflictReg.EnsurePath(SettingsService.UmdfParametersPath);
            InMemoryRegistryNode conflictBt = conflictReg.EnsurePath(SettingsService.FilterParametersPath);
            conflictUsb.Values["ThreeFingerDrag"] = 1;
            conflictBt.Values["ThreeFingerDrag"] = 0;
            conflictUsb.Values["ThreeFingerDragReleaseDelayMs"] = 450;
            conflictBt.Values["ThreeFingerDragReleaseDelayMs"] = 900;

            SettingsSyncResult conflictSync = SettingsService.SyncMissingValues(conflictReg);
            Assert(!conflictSync.Changed, "Expected no overwrites when both drag keys conflict.");
            AssertEqual(2, conflictSync.ConflictingKeys.Count, "Expected 2 conflicting drag keys in SyncMissingValues.");
            Assert(conflictSync.ConflictingKeys.Contains("ThreeFingerDrag"), "Expected ThreeFingerDrag conflict in sync.");
            Assert(conflictSync.ConflictingKeys.Contains("ThreeFingerDragReleaseDelayMs"), "Expected ThreeFingerDragReleaseDelayMs conflict in sync.");
            AssertEqual(1, conflictUsb.Values["ThreeFingerDrag"], "Expected USB ThreeFingerDrag untouched.");
            AssertEqual(0, conflictBt.Values["ThreeFingerDrag"], "Expected BT ThreeFingerDrag untouched.");
            AssertEqual(450, conflictUsb.Values["ThreeFingerDragReleaseDelayMs"], "Expected USB delay untouched.");
            AssertEqual(900, conflictBt.Values["ThreeFingerDragReleaseDelayMs"], "Expected BT delay untouched.");

            SettingsLoadResult conflictLoad = SettingsService.Load(conflictReg);
            Assert(!conflictLoad.HasErrors, "Expected no load errors on drag key conflict.");
            AssertEqual(2, conflictLoad.ConflictingKeys.Count, "Expected 2 conflicting drag keys in Load.");
            Assert(conflictLoad.ConflictingKeys.Contains("ThreeFingerDrag"), "Expected ThreeFingerDrag conflict in Load.");
            Assert(conflictLoad.ConflictingKeys.Contains("ThreeFingerDragReleaseDelayMs"), "Expected ThreeFingerDragReleaseDelayMs conflict in Load.");
            AssertEqual(1, conflictLoad.Settings.ThreeFingerDrag, "Expected USB ThreeFingerDrag loaded.");
            AssertEqual(450, conflictLoad.Settings.ThreeFingerDragReleaseDelayMs, "Expected USB delay loaded.");

            // 3. Edit involving ONLY ThreeFingerDrag and ThreeFingerDragReleaseDelayMs:
            //    save updates both stores, leaves all other keys unchanged, and rolls back
            //    cleanly if the second store fails while writing one of the two new keys.
            InMemoryRegistry editReg = new InMemoryRegistry();
            editReg.EnsurePath(SettingsService.WudfServicesBase + @"\" + SettingsService.UmdfServiceName);
            editReg.EnsurePath(SettingsService.SystemServicesBase + @"\" + SettingsService.FilterServiceName);

            TrackpadSettings baseline = new TrackpadSettings
            {
                ButtonDisabled = 0,
                FeedbackClick = 0x060617,
                FeedbackRelease = 0x000014,
                StopPressure = 12,
                StopSize = -1,
                IgnoreButtonFinger = 1,
                IgnoreNearFingers = 0,
                PalmRejection = 1,
                InvertMovement = 1,
                AllowNonAdminAccess = 1,
                ThreeFingerDrag = 0,
                ThreeFingerDragReleaseDelayMs = 300
            };
            SettingsService.Save(baseline, editReg);

            SettingsLoadResult loaded = SettingsService.Load(editReg);
            Assert(!loaded.HasErrors && !loaded.HasConflicts, "Expected clean baseline load.");
            loaded.Settings.ThreeFingerDrag = 1;
            loaded.Settings.ThreeFingerDragReleaseDelayMs = 750;
            SettingsService.Save(loaded.Settings, editReg);

            InMemoryRegistryNode usbParams = editReg.FindPath(SettingsService.UmdfParametersPath)!;
            InMemoryRegistryNode btParams = editReg.FindPath(SettingsService.FilterParametersPath)!;
            AssertEqual(1, usbParams.Values["ThreeFingerDrag"], "Expected USB ThreeFingerDrag updated.");
            AssertEqual(1, btParams.Values["ThreeFingerDrag"], "Expected BT ThreeFingerDrag updated.");
            AssertEqual(750, usbParams.Values["ThreeFingerDragReleaseDelayMs"], "Expected USB delay updated.");
            AssertEqual(750, btParams.Values["ThreeFingerDragReleaseDelayMs"], "Expected BT delay updated.");
            AssertEqual(0x060617, usbParams.Values["FeedbackClick"], "Expected USB FeedbackClick unchanged.");
            AssertEqual(0x060617, btParams.Values["FeedbackClick"], "Expected BT FeedbackClick unchanged.");
            AssertEqual(1, usbParams.Values["PalmRejection"], "Expected USB PalmRejection unchanged.");
            AssertEqual(1, btParams.Values["PalmRejection"], "Expected BT PalmRejection unchanged.");

            // Simulate second-store failure on ThreeFingerDragReleaseDelayMs during a two-key-only edit.
            editReg.OnSetValue = (path, name, value) =>
                string.Equals(path, SettingsService.FilterParametersPath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(name, "ThreeFingerDragReleaseDelayMs", StringComparison.OrdinalIgnoreCase)
                    ? new IOException("Simulated BT drag delay write failure")
                    : null;

            loaded.Settings.ThreeFingerDrag = 0;
            loaded.Settings.ThreeFingerDragReleaseDelayMs = 1200;

            bool threw = false;
            try
            {
                SettingsService.Save(loaded.Settings, editReg);
            }
            catch (IOException ex) when (ex.Message.Contains("Simulated BT drag delay write failure"))
            {
                threw = true;
            }

            Assert(threw, "Expected IOException on simulated BT drag delay write failure.");
            AssertEqual(1, usbParams.Values["ThreeFingerDrag"], "Expected USB ThreeFingerDrag rolled back.");
            AssertEqual(1, btParams.Values["ThreeFingerDrag"], "Expected BT ThreeFingerDrag rolled back.");
            AssertEqual(750, usbParams.Values["ThreeFingerDragReleaseDelayMs"], "Expected USB delay rolled back.");
            AssertEqual(750, btParams.Values["ThreeFingerDragReleaseDelayMs"], "Expected BT delay rolled back.");
            AssertEqual(0x060617, usbParams.Values["FeedbackClick"], "Expected USB FeedbackClick preserved on rollback.");
            AssertEqual(0x060617, btParams.Values["FeedbackClick"], "Expected BT FeedbackClick preserved on rollback.");
        }

        private sealed class StubUsbTransport : IUsbDeviceTransport
        {
            private readonly UsbPipeResult _reloadResult;

            public StubUsbTransport(UsbPipeResult reloadResult)
            {
                _reloadResult = reloadResult;
            }

            public Task<UsbPipeResult> ReloadSettingsAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult(_reloadResult);

            public Task<UsbPipeResult> GetBatteryAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult(new UsbPipeResult(false, 0u, string.Empty, DeviceIpcFailureKind.Disconnected));

            public Task<UsbPipeResult> ActuateAsync(uint feedbackClick, CancellationToken cancellationToken = default) =>
                Task.FromResult(new UsbPipeResult(false, 0u, string.Empty, DeviceIpcFailureKind.Disconnected));
        }

        private sealed class StubBluetoothTransport : IBluetoothDeviceTransport
        {
            private readonly IoctlResult _reloadResult;

            public StubBluetoothTransport(IoctlResult reloadResult)
            {
                _reloadResult = reloadResult;
            }

            public Task<IoctlResult> ReloadSettingsAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult(_reloadResult);

            public Task<IoctlResult> GetBatteryAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult(IoctlResult.CreateDisconnected());

            public Task<IoctlResult> ActuateAsync(uint feedbackClick, CancellationToken cancellationToken = default) =>
                Task.FromResult(IoctlResult.CreateDisconnected());
        }

        private sealed class SingleResponseConnector : IUsbPipeConnector
        {
            private readonly Func<CancellationToken, Task<Stream>> _factory;

            public SingleResponseConnector(Func<CancellationToken, Task<Stream>> factory)
            {
                _factory = factory;
            }

            public Task<Stream> ConnectAsync(string pipeName, TimeSpan connectTimeout, CancellationToken cancellationToken) =>
                _factory(cancellationToken);
        }

        private sealed class FixedResponseStream : Stream
        {
            private readonly byte[] _response;
            private int _offset;

            public FixedResponseStream(byte[] response)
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
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.CompletedTask;
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                int remaining = _response.Length - _offset;
                if (remaining <= 0)
                    return Task.FromResult(0);
                int toCopy = Math.Min(count, remaining);
                Array.Copy(_response, _offset, buffer, offset, toCopy);
                _offset += toCopy;
                return Task.FromResult(toCopy);
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private static void UsbDevice_ClassifiesAbsentVsFailureCorrectly()
        {
            DeviceIpcOptions options = new DeviceIpcOptions
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(150),
                ReadTimeout = TimeSpan.FromMilliseconds(150)
            };

            UsbPipeResult connectTimeout = new UsbPipeClient(
                options,
                new SingleResponseConnector(_ => Task.FromException<Stream>(new TimeoutException())))
                .ReloadSettingsAsync().GetAwaiter().GetResult();
            Assert(connectTimeout.IsDisconnected,
                "Timeout connecting to USB pipe should be Disconnected.");

            UsbPipeResult missingPipe = new UsbPipeClient(
                options,
                new SingleResponseConnector(_ => Task.FromException<Stream>(new FileNotFoundException())))
                .ReloadSettingsAsync().GetAwaiter().GetResult();
            Assert(missingPipe.IsDisconnected,
                "Missing USB pipe should be Disconnected.");

            UsbPipeResult accessDenied = new UsbPipeClient(
                options,
                new SingleResponseConnector(_ => Task.FromException<Stream>(new UnauthorizedAccessException("Denied"))))
                .ReloadSettingsAsync().GetAwaiter().GetResult();
            Assert(!accessDenied.IsDisconnected && accessDenied.FailureKind == DeviceIpcFailureKind.DeviceError,
                "Access denied on USB pipe should be DeviceError.");

            UsbPipeResult statusOk = new UsbPipeClient(
                options,
                new SingleResponseConnector(_ => Task.FromResult<Stream>(new FixedResponseStream(new byte[] { UsbPipeClient.StatusOk, 0 }))))
                .ReloadSettingsAsync().GetAwaiter().GetResult();
            Assert(statusOk.Success, "StatusOk should succeed.");

            UsbPipeResult statusFail = new UsbPipeClient(
                options,
                new SingleResponseConnector(_ => Task.FromResult<Stream>(new FixedResponseStream(new byte[] { UsbPipeClient.StatusFail, 0 }))))
                .ReloadSettingsAsync().GetAwaiter().GetResult();
            Assert(!statusFail.Success && statusFail.FailureKind == DeviceIpcFailureKind.DeviceError,
                "StatusFail should be DeviceError.");

            UsbPipeResult statusUnknown = new UsbPipeClient(
                options,
                new SingleResponseConnector(_ => Task.FromResult<Stream>(new FixedResponseStream(new byte[] { UsbPipeClient.StatusUnknown, 0 }))))
                .ReloadSettingsAsync().GetAwaiter().GetResult();
            Assert(!statusUnknown.Success && statusUnknown.FailureKind == DeviceIpcFailureKind.DeviceError,
                "StatusUnknown should be DeviceError.");

            UsbPipeResult statusUnexpected = new UsbPipeClient(
                options,
                new SingleResponseConnector(_ => Task.FromResult<Stream>(new FixedResponseStream(new byte[] { 0x7F, 0 }))))
                .ReloadSettingsAsync().GetAwaiter().GetResult();
            Assert(!statusUnexpected.Success && statusUnexpected.FailureKind == DeviceIpcFailureKind.DeviceError,
                "Unexpected status byte should be DeviceError.");

            DeviceReloadResult combined = new DeviceIpcClient(
                new StubUsbTransport(statusFail),
                new StubBluetoothTransport(IoctlResult.CreateDisconnected(IoctlResult.ErrorFileNotFound, openFailed: true)))
                .ReloadSettingsAsync().GetAwaiter().GetResult();
            Assert(combined.UsbFailed && !combined.BluetoothFailed && combined.AnyFailed,
                "Expected USB failure and absent Bluetooth in combined reload diagnostics.");
            Assert(combined.UsbErrorMessage.Contains("Driver reported failure"),
                $"Expected USB error detail to be preserved, got '{combined.UsbErrorMessage}'.");
        }

        private static void BtDevice_ClassifiesAbsentVsFailureCorrectly()
        {
            AssertEqual(DeviceIpcFailureKind.Disconnected,
                IoctlResult.ClassifyWin32Failure(false, IoctlResult.ErrorFileNotFound, openFailed: true),
                "ERROR_FILE_NOT_FOUND should be Disconnected.");
            AssertEqual(DeviceIpcFailureKind.Disconnected,
                IoctlResult.ClassifyWin32Failure(false, IoctlResult.ErrorPathNotFound, openFailed: true),
                "ERROR_PATH_NOT_FOUND should be Disconnected.");
            AssertEqual(DeviceIpcFailureKind.Disconnected,
                IoctlResult.ClassifyWin32Failure(false, 55 /* ERROR_DEV_NOT_EXIST */, openFailed: true),
                "ERROR_DEV_NOT_EXIST should be Disconnected.");
            AssertEqual(DeviceIpcFailureKind.Disconnected,
                IoctlResult.ClassifyWin32Failure(false, IoctlResult.ErrorDeviceNotConnected, openFailed: true),
                "ERROR_DEVICE_NOT_CONNECTED on open should be Disconnected.");
            AssertEqual(DeviceIpcFailureKind.DeviceError,
                IoctlResult.ClassifyWin32Failure(false, IoctlResult.ErrorAccessDenied, openFailed: true),
                "ERROR_ACCESS_DENIED on open should be DeviceError.");

            AssertEqual(DeviceIpcFailureKind.Disconnected,
                IoctlResult.ClassifyWin32Failure(false, IoctlResult.ErrorDeviceNotConnected, openFailed: false),
                "ERROR_DEVICE_NOT_CONNECTED on IOCTL should be Disconnected.");
            AssertEqual(DeviceIpcFailureKind.DeviceError,
                IoctlResult.ClassifyWin32Failure(false, IoctlResult.ErrorGenFailure, openFailed: false),
                "ERROR_GEN_FAILURE on IOCTL should be DeviceError.");
            AssertEqual(DeviceIpcFailureKind.TimedOut,
                IoctlResult.ClassifyWin32Failure(false, IoctlResult.ErrorSemTimeout, openFailed: false),
                "ERROR_SEM_TIMEOUT on IOCTL should be TimedOut.");

            DeviceReloadResult combined = new DeviceIpcClient(
                new StubUsbTransport(new UsbPipeResult(false, 0u, "Driver pipe not found.", DeviceIpcFailureKind.Disconnected)),
                new StubBluetoothTransport(new IoctlResult(false, 0u, IoctlResult.ErrorGenFailure, false)))
                .ReloadSettingsAsync().GetAwaiter().GetResult();
            Assert(!combined.UsbFailed && combined.BluetoothFailed && combined.AnyFailed,
                "Expected Bluetooth DeviceError and absent USB in combined reload diagnostics.");
            AssertEqual(IoctlResult.ErrorGenFailure, combined.BluetoothErrorCode,
                "Expected BluetoothErrorCode to be preserved.");
            Assert(!string.IsNullOrWhiteSpace(combined.BluetoothErrorMessage),
                "Expected non-empty BluetoothErrorMessage on failure.");
        }
    }
}
