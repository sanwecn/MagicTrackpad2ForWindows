using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using AmtPtpControlPanel.WinUI3;

namespace AmtPtpControlPanel.WinUI3.Tests
{
    internal static unsafe class Program
    {
        private const uint WM_NCDESTROY = 0x0082;
        private const uint WM_INPUT = 0x00FF;
        private const uint RIDEV_REMOVE = 0x00000001;
        private const uint RIDEV_INPUTSINK = 0x00000100;

        private static int Main()
        {
            (string Name, Action Test)[] tests =
            {
                (nameof(TestRepeatedStartStop), TestRepeatedStartStop),
                (nameof(TestFailedRemovalOnStopKeepsHandleValidUntilWindowDestroyed), TestFailedRemovalOnStopKeepsHandleValidUntilWindowDestroyed),
                (nameof(TestFailedRemovalThenRestartAndSuccessfulStop), TestFailedRemovalThenRestartAndSuccessfulStop),
                (nameof(TestFailedRegistrationWithFailedRemovalKeepsHandleValid), TestFailedRegistrationWithFailedRemovalKeepsHandleValid),
                (nameof(TestFailedRegistrationWithSuccessfulRemovalFreesHandle), TestFailedRegistrationWithSuccessfulRemovalFreesHandle),
                (nameof(TestDisposeRetriesRemovalAndKeepsHandleValidIfStillFailing), TestDisposeRetriesRemovalAndKeepsHandleValidIfStillFailing),
                (nameof(TestFailedRemovalOnFirstWindowDoesNotBreakSecondWindow), TestFailedRemovalOnFirstWindowDoesNotBreakSecondWindow),
                (nameof(TestWindowDestroyedWhileRunning), TestWindowDestroyedWhileRunning),
                (nameof(TestSetWindowSubclassFailureDoesNotFreeRetainedHandle), TestSetWindowSubclassFailureDoesNotFreeRetainedHandle),
                (nameof(TestInteropStructLayouts), TestInteropStructLayouts),
            };

            foreach ((string name, Action test) in tests)
            {
                test();
                Console.WriteLine($"PASS: {name}");
            }

            Console.WriteLine($"All {tests.Length} tests passed.");
            return 0;
        }

        private static void TestRepeatedStartStop()
        {
            IntPtr hwnd = new IntPtr(0x1001);
            FakeWindowSubclassApi api = new FakeWindowSubclassApi();
            using TouchpadReader reader = new TouchpadReader(api);

            // Unstarted Stop is a no-op.
            reader.Stop();
            Assert(!reader.IsRunning, "Reader should not be running before Start.");
            Assert(reader.ActiveSubclassHandleCount == 0, "No subclass handles should be allocated before Start.");

            for (int i = 0; i < 5; i++)
            {
                Assert(reader.Start(hwnd), $"Start iteration {i} should succeed.");
                Assert(reader.IsRunning, $"Reader should be running on iteration {i}.");
                Assert(reader.ActiveSubclassHandleCount == 1, $"Expected 1 active handle on iteration {i}.");
                Assert(reader.HasActiveSubclassHandle(hwnd), $"Expected active handle for hwnd on iteration {i}.");

                // Calling Start while already running is a no-op.
                int setCountBefore = api.SetCalls;
                Assert(reader.Start(hwnd), "Second Start while running should return true.");
                Assert(api.SetCalls == setCountBefore, "Second Start while running should not reinstall subclass.");
                Assert(reader.ActiveSubclassHandleCount == 1, "Second Start while running should not allocate another handle.");

                // Verify dwRefData points to this reader.
                SubclassRegistration reg = api.GetRegistration(hwnd);
                AssertHandleTargetsReader(reg.RefData, reader);

                reader.Stop();
                Assert(!reader.IsRunning, $"Reader should not be running after Stop on iteration {i}.");
                Assert(reader.ActiveSubclassHandleCount == 0, $"Handle should be freed after Stop on iteration {i}.");
                Assert(!reader.HasActiveSubclassHandle(hwnd), $"Handle for hwnd should be removed on iteration {i}.");
                Assert(!api.HasRegistration(hwnd), $"Subclass should be removed from fake window on iteration {i}.");

                // Second Stop is a no-op.
                reader.Stop();
                Assert(reader.ActiveSubclassHandleCount == 0, "Second Stop should remain at 0 handles.");
            }

            Assert(api.SetCalls == 5, $"Expected 5 SetWindowSubclass calls, got {api.SetCalls}.");
            Assert(api.RemoveCalls == 5, $"Expected 5 RemoveWindowSubclass calls, got {api.RemoveCalls}.");
            Assert(api.RegisterCalls == 5, $"Expected 5 RIDEV_INPUTSINK registrations, got {api.RegisterCalls}.");
            Assert(api.UnregisterCalls == 5, $"Expected 5 RIDEV_REMOVE registrations, got {api.UnregisterCalls}.");

            reader.Dispose();
            reader.Dispose();
            Assert(!reader.Start(hwnd), "Start after Dispose should return false.");
            Assert(reader.ActiveSubclassHandleCount == 0, "Disposed reader should not allocate handles.");
        }

        private static void TestFailedRemovalOnStopKeepsHandleValidUntilWindowDestroyed()
        {
            IntPtr hwnd = new IntPtr(0x2001);
            FakeWindowSubclassApi api = new FakeWindowSubclassApi();
            TouchpadReader reader = new TouchpadReader(api);

            Assert(reader.Start(hwnd), "Start should succeed.");
            SubclassRegistration reg = api.GetRegistration(hwnd);
            AssertHandleTargetsReader(reg.RefData, reader);

            api.RemoveResult = false;
            reader.Stop();

            Assert(!reader.IsRunning, "Reader should not be running after Stop.");
            Assert(reader.ActiveSubclassHandleCount == 1, "Handle must remain allocated when RemoveWindowSubclass fails.");
            Assert(reader.HasActiveSubclassHandle(hwnd), "Handle for hwnd must remain tracked when RemoveWindowSubclass fails.");

            // Churn GCHandles and GC to ensure the handle slot is NOT freed or reused.
            ChurnGcHandles();
            AssertHandleTargetsReader(reg.RefData, reader);

            // Delivering WM_INPUT after Stop with failed removal must safely resolve reader,
            // ignore raw input (not running), and forward to DefSubclassProc.
            int defCallsBefore = api.DefProcCalls;
            reg.Proc(hwnd, WM_INPUT, IntPtr.Zero, IntPtr.Zero, reg.SubclassId, reg.RefData);
            Assert(api.DefProcCalls == defCallsBefore + 1, "WM_INPUT should still forward to DefSubclassProc.");
            Assert(reader.ActiveSubclassHandleCount == 1, "WM_INPUT must not free the retained handle.");

            // Delivering WM_NCDESTROY must remove the subclass and free the handle.
            int removeCallsBefore = api.RemoveCalls;
            reg.Proc(hwnd, WM_NCDESTROY, IntPtr.Zero, IntPtr.Zero, reg.SubclassId, reg.RefData);
            Assert(api.RemoveCalls == removeCallsBefore + 1, "WM_NCDESTROY should attempt RemoveWindowSubclass.");
            Assert(api.DefProcCalls == defCallsBefore + 2, "WM_NCDESTROY should forward to DefSubclassProc.");
            Assert(reader.ActiveSubclassHandleCount == 0, "WM_NCDESTROY must free the retained handle.");
            Assert(!reader.HasActiveSubclassHandle(hwnd), "Handle for hwnd must be cleared after WM_NCDESTROY.");

            reader.Dispose();
        }

        private static void TestFailedRemovalThenRestartAndSuccessfulStop()
        {
            IntPtr hwnd = new IntPtr(0x2002);
            FakeWindowSubclassApi api = new FakeWindowSubclassApi();
            using TouchpadReader reader = new TouchpadReader(api);

            Assert(reader.Start(hwnd), "First Start should succeed.");
            UIntPtr firstRefData = api.GetRegistration(hwnd).RefData;

            // First Stop fails RemoveWindowSubclass; handle stays valid.
            api.RemoveResult = false;
            reader.Stop();
            Assert(!reader.IsRunning, "Reader should be stopped.");
            Assert(reader.ActiveSubclassHandleCount == 1, "Handle must stay allocated after failed removal.");
            AssertHandleTargetsReader(firstRefData, reader);

            // Restarting on the same hwnd reuses the retained handle rather than leaking a new one.
            Assert(reader.Start(hwnd), "Restart on same hwnd should succeed.");
            UIntPtr secondRefData = api.GetRegistration(hwnd).RefData;
            Assert(secondRefData == firstRefData, "Restart on same hwnd should reuse the retained GCHandle.");
            Assert(reader.ActiveSubclassHandleCount == 1, "Should still have exactly 1 handle.");

            // Now RemoveWindowSubclass succeeds on Stop; handle is freed.
            api.RemoveResult = true;
            reader.Stop();
            Assert(!reader.IsRunning, "Reader should be stopped.");
            Assert(reader.ActiveSubclassHandleCount == 0, "Handle should be freed once removal succeeds.");
        }

        private static void TestFailedRegistrationWithFailedRemovalKeepsHandleValid()
        {
            IntPtr hwnd = new IntPtr(0x3001);
            FakeWindowSubclassApi api = new FakeWindowSubclassApi
            {
                RegisterResult = false,
                RemoveResult = false,
            };
            using TouchpadReader reader = new TouchpadReader(api);

            Assert(!reader.Start(hwnd), "Start should fail when RegisterRawInputDevices fails.");
            Assert(!reader.IsRunning, "Reader should not be running after failed registration.");
            Assert(api.RemoveCalls == 1, "Failed registration should attempt RemoveWindowSubclass.");
            Assert(reader.ActiveSubclassHandleCount == 1, "Handle must stay valid when failed-registration cleanup cannot remove subclass.");

            SubclassRegistration reg = api.GetRegistration(hwnd);
            ChurnGcHandles();
            AssertHandleTargetsReader(reg.RefData, reader);

            // WM_INPUT must be safely ignored and forwarded.
            int defCallsBefore = api.DefProcCalls;
            reg.Proc(hwnd, WM_INPUT, IntPtr.Zero, IntPtr.Zero, reg.SubclassId, reg.RefData);
            Assert(api.DefProcCalls == defCallsBefore + 1, "WM_INPUT should forward to DefSubclassProc.");

            // WM_NCDESTROY cleans up and frees the handle.
            reg.Proc(hwnd, WM_NCDESTROY, IntPtr.Zero, IntPtr.Zero, reg.SubclassId, reg.RefData);
            Assert(reader.ActiveSubclassHandleCount == 0, "WM_NCDESTROY must free the retained handle.");
        }

        private static void TestFailedRegistrationWithSuccessfulRemovalFreesHandle()
        {
            IntPtr hwnd = new IntPtr(0x3002);
            FakeWindowSubclassApi api = new FakeWindowSubclassApi
            {
                RegisterResult = false,
                RemoveResult = true,
            };
            using TouchpadReader reader = new TouchpadReader(api);

            Assert(!reader.Start(hwnd), "Start should fail when RegisterRawInputDevices fails.");
            Assert(!reader.IsRunning, "Reader should not be running.");
            Assert(api.RemoveCalls == 1, "Failed registration should call RemoveWindowSubclass.");
            Assert(reader.ActiveSubclassHandleCount == 0, "Handle should be freed immediately when RemoveWindowSubclass succeeds.");
        }

        private static void TestDisposeRetriesRemovalAndKeepsHandleValidIfStillFailing()
        {
            // Case A: RemoveWindowSubclass fails in both Stop() and Dispose(); handle stays valid until WM_NCDESTROY.
            {
                IntPtr hwnd = new IntPtr(0x4001);
                FakeWindowSubclassApi api = new FakeWindowSubclassApi();
                TouchpadReader reader = new TouchpadReader(api);

                Assert(reader.Start(hwnd), "Start should succeed.");
                SubclassRegistration reg = api.GetRegistration(hwnd);

                api.RemoveResult = false;
                reader.Stop();
                Assert(reader.ActiveSubclassHandleCount == 1, "Handle must remain allocated after failed Stop removal.");

                int removeCallsBeforeDispose = api.RemoveCalls;
                reader.Dispose();
                Assert(api.RemoveCalls == removeCallsBeforeDispose + 1, "Dispose should retry RemoveWindowSubclass for retained windows.");
                Assert(reader.ActiveSubclassHandleCount == 1, "Dispose must NOT free handle if RemoveWindowSubclass still fails.");

                ChurnGcHandles();
                AssertHandleTargetsReader(reg.RefData, reader);

                // Late WM_INPUT after Dispose must be safely ignored.
                int defCallsBefore = api.DefProcCalls;
                reg.Proc(hwnd, WM_INPUT, IntPtr.Zero, IntPtr.Zero, reg.SubclassId, reg.RefData);
                Assert(api.DefProcCalls == defCallsBefore + 1, "Late WM_INPUT after Dispose should forward to DefSubclassProc.");

                // WM_NCDESTROY finally frees the handle.
                reg.Proc(hwnd, WM_NCDESTROY, IntPtr.Zero, IntPtr.Zero, reg.SubclassId, reg.RefData);
                Assert(reader.ActiveSubclassHandleCount == 0, "WM_NCDESTROY must free the handle after Dispose.");
            }

            // Case B: RemoveWindowSubclass fails in Stop(), then succeeds on retry in Dispose().
            {
                IntPtr hwnd = new IntPtr(0x4002);
                FakeWindowSubclassApi api = new FakeWindowSubclassApi();
                TouchpadReader reader = new TouchpadReader(api);

                Assert(reader.Start(hwnd), "Start should succeed.");
                api.RemoveResult = false;
                reader.Stop();
                Assert(reader.ActiveSubclassHandleCount == 1, "Handle must remain allocated after failed Stop removal.");

                api.RemoveResult = true;
                reader.Dispose();
                Assert(reader.ActiveSubclassHandleCount == 0, "Dispose should free the handle once retry RemoveWindowSubclass succeeds.");
            }
        }

        private static void TestFailedRemovalOnFirstWindowDoesNotBreakSecondWindow()
        {
            IntPtr hwnd1 = new IntPtr(0x5001);
            IntPtr hwnd2 = new IntPtr(0x5002);
            FakeWindowSubclassApi api = new FakeWindowSubclassApi();
            using TouchpadReader reader = new TouchpadReader(api);

            Assert(reader.Start(hwnd1), "Start on hwnd1 should succeed.");
            SubclassRegistration reg1 = api.GetRegistration(hwnd1);

            api.RemoveResult = false;
            reader.Stop();
            Assert(reader.ActiveSubclassHandleCount == 1, "hwnd1 handle should remain allocated.");

            api.RemoveResult = true;
            Assert(reader.Start(hwnd2), "Start on hwnd2 should succeed.");
            SubclassRegistration reg2 = api.GetRegistration(hwnd2);
            Assert(reg2.RefData != reg1.RefData, "hwnd2 should receive its own distinct GCHandle.");
            Assert(reader.ActiveSubclassHandleCount == 2, "Both hwnd1 and hwnd2 handles should be tracked.");

            reader.Stop();
            Assert(reader.ActiveSubclassHandleCount == 1, "Stopping hwnd2 should free only hwnd2's handle.");
            Assert(!reader.HasActiveSubclassHandle(hwnd2), "hwnd2 handle should be freed.");
            Assert(reader.HasActiveSubclassHandle(hwnd1), "hwnd1 handle should still be valid.");
            AssertHandleTargetsReader(reg1.RefData, reader);

            // Destroy hwnd1 so cleanup completes cleanly.
            reg1.Proc(hwnd1, WM_NCDESTROY, IntPtr.Zero, IntPtr.Zero, reg1.SubclassId, reg1.RefData);
            Assert(reader.ActiveSubclassHandleCount == 0, "hwnd1 handle should be freed on WM_NCDESTROY.");
        }

        private static void TestWindowDestroyedWhileRunning()
        {
            IntPtr hwnd = new IntPtr(0x6001);
            FakeWindowSubclassApi api = new FakeWindowSubclassApi();
            using TouchpadReader reader = new TouchpadReader(api);

            Assert(reader.Start(hwnd), "Start should succeed.");
            SubclassRegistration reg = api.GetRegistration(hwnd);

            reg.Proc(hwnd, WM_NCDESTROY, IntPtr.Zero, IntPtr.Zero, reg.SubclassId, reg.RefData);
            Assert(!reader.IsRunning, "WM_NCDESTROY should mark reader as not running.");
            Assert(reader.ActiveSubclassHandleCount == 0, "WM_NCDESTROY should free the handle.");

            // Subsequent Stop and Dispose must be safe no-ops.
            reader.Stop();
            reader.Dispose();
            Assert(reader.ActiveSubclassHandleCount == 0, "Handle count should remain 0.");
        }

        private static void TestSetWindowSubclassFailureDoesNotFreeRetainedHandle()
        {
            IntPtr hwnd = new IntPtr(0x7001);
            FakeWindowSubclassApi api = new FakeWindowSubclassApi();
            using TouchpadReader reader = new TouchpadReader(api);

            // First, verify a fresh SetWindowSubclass failure frees its newly allocated handle.
            api.SetResult = false;
            Assert(!reader.Start(hwnd), "Start should fail when SetWindowSubclass fails.");
            Assert(reader.ActiveSubclassHandleCount == 0, "Fresh failed SetWindowSubclass should free its handle.");

            // Next, install successfully, fail removal, then fail SetWindowSubclass on restart:
            // the previously retained handle must remain valid!
            api.SetResult = true;
            Assert(reader.Start(hwnd), "Start should succeed.");
            SubclassRegistration reg = api.GetRegistration(hwnd);

            api.RemoveResult = false;
            reader.Stop();
            Assert(reader.ActiveSubclassHandleCount == 1, "Handle must remain allocated after failed removal.");

            api.SetResult = false;
            Assert(!reader.Start(hwnd), "Restart should fail when SetWindowSubclass fails.");
            Assert(reader.ActiveSubclassHandleCount == 1, "Failed restart must not free previously retained handle.");
            AssertHandleTargetsReader(reg.RefData, reader);

            reg.Proc(hwnd, WM_NCDESTROY, IntPtr.Zero, IntPtr.Zero, reg.SubclassId, reg.RefData);
            Assert(reader.ActiveSubclassHandleCount == 0, "WM_NCDESTROY should free retained handle.");
        }

        private static void TestInteropStructLayouts()
        {
            Type readerType = typeof(TouchpadReader);
            Type hidpCaps = readerType.GetNestedType("HIDP_CAPS", BindingFlags.NonPublic)!;
            Type hidpValueCaps = readerType.GetNestedType("HIDP_VALUE_CAPS", BindingFlags.NonPublic)!;
            Type rawInputDevice = readerType.GetNestedType("RAWINPUTDEVICE", BindingFlags.NonPublic)!;
            Type rawInputHeader = readerType.GetNestedType("RAWINPUTHEADER", BindingFlags.NonPublic)!;

            Assert(Marshal.SizeOf(hidpCaps) == 64, $"Expected HIDP_CAPS size 64, got {Marshal.SizeOf(hidpCaps)}.");
            Assert(Marshal.OffsetOf(hidpCaps, "Reserved").ToInt32() == 10, "HIDP_CAPS.Reserved offset mismatch.");
            Assert(Marshal.OffsetOf(hidpCaps, "NumberLinkCollectionNodes").ToInt32() == 44, "HIDP_CAPS.NumberLinkCollectionNodes offset mismatch.");
            Assert(Marshal.OffsetOf(hidpCaps, "NumberFeatureDataIndices").ToInt32() == 62, "HIDP_CAPS.NumberFeatureDataIndices offset mismatch.");
            Assert(Marshal.SizeOf(hidpValueCaps) == 72, $"Expected HIDP_VALUE_CAPS size 72, got {Marshal.SizeOf(hidpValueCaps)}.");
            Assert(Marshal.SizeOf(rawInputDevice) == 8 + IntPtr.Size, "RAWINPUTDEVICE size mismatch.");
            Assert(Marshal.SizeOf(rawInputHeader) == 8 + 2 * IntPtr.Size, "RAWINPUTHEADER size mismatch.");
        }

        private static void AssertHandleTargetsReader(UIntPtr refData, TouchpadReader expected)
        {
            Assert(refData != UIntPtr.Zero, "dwRefData must not be zero.");
            GCHandle handle = GCHandle.FromIntPtr(unchecked((nint)refData));
            Assert(handle.IsAllocated, "GCHandle must be allocated.");
            Assert(ReferenceEquals(handle.Target, expected), "GCHandle target must be the expected TouchpadReader instance.");
        }

        private static void ChurnGcHandles()
        {
            GCHandle[] handles = new GCHandle[64];
            for (int i = 0; i < handles.Length; i++)
                handles[i] = GCHandle.Alloc(new object());

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            for (int i = 0; i < handles.Length; i++)
                handles[i].Free();
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("Assertion failed: " + message);
        }

        private readonly struct SubclassRegistration
        {
            public readonly delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> Proc;
            public readonly UIntPtr SubclassId;
            public readonly UIntPtr RefData;

            public SubclassRegistration(
                delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> proc,
                UIntPtr subclassId,
                UIntPtr refData)
            {
                Proc = proc;
                SubclassId = subclassId;
                RefData = refData;
            }
        }

        private sealed class FakeWindowSubclassApi : TouchpadReader.IWindowSubclassApi
        {
            private readonly Dictionary<IntPtr, SubclassRegistration> _registrations = new Dictionary<IntPtr, SubclassRegistration>();

            public bool SetResult { get; set; } = true;
            public bool RemoveResult { get; set; } = true;
            public bool RegisterResult { get; set; } = true;

            public int SetCalls { get; private set; }
            public int RemoveCalls { get; private set; }
            public int DefProcCalls { get; private set; }
            public int RegisterCalls { get; private set; }
            public int UnregisterCalls { get; private set; }

            public bool HasRegistration(IntPtr hwnd) => _registrations.ContainsKey(hwnd);
            public SubclassRegistration GetRegistration(IntPtr hwnd) => _registrations[hwnd];

            public bool SetWindowSubclass(IntPtr hWnd, delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData)
            {
                SetCalls++;
                if (!SetResult)
                    return false;

                _registrations[hWnd] = new SubclassRegistration(pfnSubclass, uIdSubclass, dwRefData);
                return true;
            }

            public bool RemoveWindowSubclass(IntPtr hWnd, delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass, UIntPtr uIdSubclass)
            {
                RemoveCalls++;
                if (!RemoveResult)
                    return false;

                return _registrations.Remove(hWnd);
            }

            public IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam)
            {
                DefProcCalls++;
                return IntPtr.Zero;
            }

            public bool RegisterRawInputDevices(IntPtr hwndTarget, uint dwFlags)
            {
                if (dwFlags == RIDEV_REMOVE)
                {
                    UnregisterCalls++;
                    return true;
                }

                if (dwFlags == RIDEV_INPUTSINK)
                {
                    RegisterCalls++;
                    return RegisterResult;
                }

                return false;
            }
        }
    }
}
