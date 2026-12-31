using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using AmtPtpControlPanel.WinUI3;

namespace AmtPtpControlPanel.WinUI3.Tests
{
    internal static unsafe class SubclassLifecycleTests
    {
        private const uint WM_NCDESTROY = 0x0082;
        private const uint WM_INPUT = 0x00FF;
        private const uint RIDEV_REMOVE = 0x00000001;
        private const uint RIDEV_INPUTSINK = 0x00000100;
        private const uint RIDEV_DEVNOTIFY = 0x00002000;

        public static void RunAll(Action<string> pass)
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
                (nameof(TestSuccessfulStartThenFailedRetryThenActivationRecovery), TestSuccessfulStartThenFailedRetryThenActivationRecovery),
                (nameof(TestFailedStartThenSuccessfulRetryThenHideStopsReader), TestFailedStartThenSuccessfulRetryThenHideStopsReader),
            };

            foreach ((string name, Action test) in tests)
            {
                test();
                pass(name);
            }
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
            Assert(api.RegisterCalls == 5, $"Expected 5 RIDEV_INPUTSINK | RIDEV_DEVNOTIFY registrations, got {api.RegisterCalls}.");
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

        private static void TestSuccessfulStartThenFailedRetryThenActivationRecovery()
        {
            IntPtr hwnd = new IntPtr(0x7001);
            FakeWindowSubclassApi api = new FakeWindowSubclassApi();
            using LiveViewHarness liveView = new LiveViewHarness(api);

            // 1. Initial start succeeds.
            LiveViewLifecycle.SyncState(liveView, shouldRun: true, () => hwnd);
            Assert(liveView.IsRunning, "Initial Live View start should succeed.");
            Assert(api.RegisterCalls == 1, $"Expected 1 registration after initial start, got {api.RegisterCalls}.");
            Assert(liveView.ActiveSubclassHandleCount == 1, "Expected 1 active subclass handle after initial start.");

            // 2. Inline Retry stops the running reader and fails to restart it.
            api.RegisterResult = false;
            Assert(!liveView.Retry(), "Inline Retry should return false when RegisterRawInputDevices fails.");
            Assert(!liveView.IsRunning, "LiveView.IsRunning must be false after a failed Retry.");
            Assert(api.UnregisterCalls == 1, $"Expected 1 unregister during Retry, got {api.UnregisterCalls}.");
            Assert(api.RegisterCalls == 2, $"Expected 2 registrations after failed Retry, got {api.RegisterCalls}.");
            Assert(liveView.ActiveSubclassHandleCount == 0, "Failed Retry should clean up the subclass handle.");

            // 3. Deactivation must not trigger a retry.
            LiveViewLifecycle.HandleActivated(liveView, isActivated: false, () => true, () => hwnd);
            Assert(!liveView.IsRunning, "Deactivation should not restart Live View.");
            Assert(api.RegisterCalls == 2, "Deactivation should not call RegisterRawInputDevices.");

            // 4. Subsequent window activation sees !LiveView.IsRunning and recovers.
            api.RegisterResult = true;
            LiveViewLifecycle.HandleActivated(liveView, isActivated: true, () => true, () => hwnd);
            Assert(liveView.IsRunning, "Window activation after a failed Retry must restart Live View.");
            Assert(api.RegisterCalls == 3, $"Expected 3 registrations after activation recovery, got {api.RegisterCalls}.");
            Assert(liveView.ActiveSubclassHandleCount == 1, "Activation recovery should install 1 active subclass handle.");

            // 5. Further activation while already running is a no-op.
            bool shouldRunEvaluated = false;
            LiveViewLifecycle.HandleActivated(
                liveView,
                isActivated: true,
                () =>
                {
                    shouldRunEvaluated = true;
                    return true;
                },
                () => hwnd);
            Assert(!shouldRunEvaluated, "Activation while running should short-circuit before evaluating shouldRun.");
            Assert(api.RegisterCalls == 3, "Activation while running should not re-register Raw Input.");

            // 6. Hiding or leaving Live View stops the recovered reader cleanly.
            LiveViewLifecycle.SyncState(liveView, shouldRun: false, () => hwnd);
            Assert(!liveView.IsRunning, "Live View should stop when shouldRun becomes false.");
            Assert(liveView.ActiveSubclassHandleCount == 0, "Subclass handle should be freed on stop.");
        }

        private static void TestFailedStartThenSuccessfulRetryThenHideStopsReader()
        {
            IntPtr hwnd = new IntPtr(0x7002);
            FakeWindowSubclassApi api = new FakeWindowSubclassApi
            {
                RegisterResult = false,
            };
            using LiveViewHarness liveView = new LiveViewHarness(api);

            // 1. Initial start fails.
            LiveViewLifecycle.SyncState(liveView, shouldRun: true, () => hwnd);
            Assert(!liveView.IsRunning, "Initial Live View start should fail.");

            // 2. Inline Retry succeeds directly on the live view.
            api.RegisterResult = true;
            Assert(liveView.Retry(), "Inline Retry should succeed once registration succeeds.");
            Assert(liveView.IsRunning, "LiveView.IsRunning should be true after successful Retry.");

            // 3. Hiding/leaving Live View stops the reader restarted by inline Retry.
            LiveViewLifecycle.SyncState(liveView, shouldRun: false, () => hwnd);
            Assert(!liveView.IsRunning, "Hiding Live View must stop a reader restarted by inline Retry.");
            Assert(liveView.ActiveSubclassHandleCount == 0, "Subclass handle should be freed when stopping after Retry.");
        }

        private sealed class LiveViewHarness : ILiveViewController, IDisposable
        {
            private readonly TouchpadReader _reader;
            private IntPtr _hwnd;

            public LiveViewHarness(TouchpadReader.IWindowSubclassApi api)
            {
                _reader = new TouchpadReader(api);
            }

            public bool IsRunning => _reader.IsRunning;
            public int ActiveSubclassHandleCount => _reader.ActiveSubclassHandleCount;

            public bool Start(IntPtr hwnd)
            {
                _hwnd = hwnd;
                return _reader.Start(hwnd);
            }

            public bool Retry()
            {
                if (_hwnd == IntPtr.Zero)
                    return false;

                Stop();
                return Start(_hwnd);
            }

            public void Stop()
            {
                _reader.Stop();
            }

            public void Dispose()
            {
                _reader.Dispose();
            }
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

                if (dwFlags == (RIDEV_INPUTSINK | RIDEV_DEVNOTIFY))
                {
                    RegisterCalls++;
                    return RegisterResult;
                }

                return false;
            }
        }
    }
}

static class TouchpadReaderTests
{
    private const BindingFlags NonPublicStatic = BindingFlags.NonPublic | BindingFlags.Static;
    private const BindingFlags NonPublicInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    private static int _passed;

    internal static int RunAll()
    {
        try
        {
            VerifyStructLayouts();
            VerifySingleAndFiveFingerDecoding();
            VerifyButtonAndFlagsResetAndStaleUpperBytes();
            VerifyAbsentVendorOrientationDefaultsTo4();
            VerifyGenericTouchpadWithoutExtras();
            VerifyHybridMultiReportFrame();
            VerifyInterleavedMultiDeviceHybridReports();
            VerifyRawHidPayloadBoundsChecks();
            VerifyFrameReuseAndZeroAllocations();
            VerifyOutOfBoundsDataIndexIgnored();
            AmtPtpControlPanel.WinUI3.Tests.SubclassLifecycleTests.RunAll(Pass);
            AmtPtpControlPanel.WinUI3.Tests.WindowMinSizeSubclassTests.RunAll(Pass);

            _passed += SettingsUiLogicTests.RunAll();
            _passed += ElevationAndReloadTests.RunAll();
            _passed += DeviceStatusPollingTests.RunAll();
            _passed += ApplyOutcomeTests.RunAll();
            _passed += HapticPreviewTests.RunAll();

            Console.WriteLine($"ALL {_passed} TESTS PASSED.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"TEST FAILED: {ex}");
            return 1;
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception("Assertion failed: " + message);
    }

    private static void AssertApprox(double actual, double expected, string message)
    {
        if (Math.Abs(actual - expected) > 1e-6)
            throw new Exception($"Assertion failed ({message}): expected {expected}, got {actual}");
    }

    private static void Pass(string name)
    {
        _passed++;
        Console.WriteLine($"[PASS] {name}");
    }

    private static void VerifyStructLayouts()
    {
        Type readerType = typeof(TouchpadReader);
        Type rawHeaderType = readerType.GetNestedType("RAWINPUTHEADER", BindingFlags.NonPublic)!;
        Type hidpCapsType = readerType.GetNestedType("HIDP_CAPS", BindingFlags.NonPublic)!;
        Type valueCapsType = readerType.GetNestedType("HIDP_VALUE_CAPS", BindingFlags.NonPublic)!;
        Type buttonCapsType = readerType.GetNestedType("HIDP_BUTTON_CAPS", BindingFlags.NonPublic)!;
        Type hidpDataType = readerType.GetNestedType("HIDP_DATA", BindingFlags.NonPublic)!;

        // On 64-bit: RAWINPUTHEADER = 4 + 4 + 8 + 8 = 24 bytes (on 32-bit: 16 bytes)
        int expectedHeaderSize = IntPtr.Size == 8 ? 24 : 16;
        Assert(Marshal.SizeOf(rawHeaderType) == expectedHeaderSize, $"RAWINPUTHEADER size: {Marshal.SizeOf(rawHeaderType)}");
        Assert((int)Marshal.OffsetOf(rawHeaderType, "dwType") == 0, "RAWINPUTHEADER.dwType offset");
        Assert((int)Marshal.OffsetOf(rawHeaderType, "hDevice") == 8, "RAWINPUTHEADER.hDevice offset");

        uint cachedHeaderSize = (uint)readerType.GetField("RawInputHeaderSize", NonPublicStatic)!.GetValue(null)!;
        int cachedTypeOffset = (int)readerType.GetField("RawInputHeaderTypeOffset", NonPublicStatic)!.GetValue(null)!;
        int cachedDeviceOffset = (int)readerType.GetField("RawInputHeaderDeviceOffset", NonPublicStatic)!.GetValue(null)!;
        Assert(cachedHeaderSize == (uint)expectedHeaderSize, "Cached RawInputHeaderSize");
        Assert(cachedTypeOffset == 0, "Cached RawInputHeaderTypeOffset");
        Assert(cachedDeviceOffset == 8, "Cached RawInputHeaderDeviceOffset");

        // HIDP_VALUE_CAPS = 72 bytes on x86, x64, ARM64
        Assert(Marshal.SizeOf(valueCapsType) == 72, $"HIDP_VALUE_CAPS size: {Marshal.SizeOf(valueCapsType)}");
        Assert((int)Marshal.OffsetOf(valueCapsType, "UsageMin") == 56, "HIDP_VALUE_CAPS.UsageMin offset");
        Assert((int)Marshal.OffsetOf(valueCapsType, "DataIndexMin") == 68, "HIDP_VALUE_CAPS.DataIndexMin offset");

        // HIDP_BUTTON_CAPS = 72 bytes on x86, x64, ARM64
        Assert(Marshal.SizeOf(buttonCapsType) == 72, $"HIDP_BUTTON_CAPS size: {Marshal.SizeOf(buttonCapsType)}");
        Assert((int)Marshal.OffsetOf(buttonCapsType, "IsRange") == 12, "HIDP_BUTTON_CAPS.IsRange offset");
        Assert((int)Marshal.OffsetOf(buttonCapsType, "ReportCount") == 16, "HIDP_BUTTON_CAPS.ReportCount offset");
        Assert((int)Marshal.OffsetOf(buttonCapsType, "UsageMin") == 56, "HIDP_BUTTON_CAPS.UsageMin offset");
        Assert((int)Marshal.OffsetOf(buttonCapsType, "DataIndexMin") == 68, "HIDP_BUTTON_CAPS.DataIndexMin offset");
        Assert((int)Marshal.OffsetOf(buttonCapsType, "DataIndexMax") == 70, "HIDP_BUTTON_CAPS.DataIndexMax offset");

        // HIDP_DATA = 8 bytes on x86, x64, ARM64
        Assert(Marshal.SizeOf(hidpDataType) == 8, $"HIDP_DATA size: {Marshal.SizeOf(hidpDataType)}");
        Assert((int)Marshal.OffsetOf(hidpDataType, "DataIndex") == 0, "HIDP_DATA.DataIndex offset");
        Assert((int)Marshal.OffsetOf(hidpDataType, "Reserved") == 2, "HIDP_DATA.Reserved offset");
        Assert((int)Marshal.OffsetOf(hidpDataType, "RawValue") == 4, "HIDP_DATA.RawValue offset");

        // HIDP_CAPS = 64 bytes
        Assert(Marshal.SizeOf(hidpCapsType) == 64, $"HIDP_CAPS size: {Marshal.SizeOf(hidpCapsType)}");
        Assert((int)Marshal.OffsetOf(hidpCapsType, "Reserved") == 10, "HIDP_CAPS.Reserved offset");
        Assert((int)Marshal.OffsetOf(hidpCapsType, "NumberLinkCollectionNodes") == 44, "HIDP_CAPS.NumberLinkCollectionNodes offset");
        Assert((int)Marshal.OffsetOf(hidpCapsType, "NumberFeatureDataIndices") == 62, "HIDP_CAPS.NumberFeatureDataIndices offset");

        // RAWINPUTDEVICE = 8 + IntPtr.Size
        Type rawInputDeviceType = readerType.GetNestedType("RAWINPUTDEVICE", BindingFlags.NonPublic)!;
        Assert(Marshal.SizeOf(rawInputDeviceType) == 8 + IntPtr.Size, $"RAWINPUTDEVICE size: {Marshal.SizeOf(rawInputDeviceType)}");

        Pass(nameof(VerifyStructLayouts));
    }

    private sealed class SyntheticDevice
    {
        public object DeviceInfo = null!;
        public int ContactCountIndex;
        public int ButtonDownIndex;
        public int[] XIndex = Array.Empty<int>();
        public int[] YIndex = Array.Empty<int>();
        public int[] ContactIdIndex = Array.Empty<int>();
        public int[] TipIndex = Array.Empty<int>();
        public int[] ConfidenceIndex = Array.Empty<int>();
        public int[] PressureIndex = Array.Empty<int>();
        public int[] VendorMajorIndex = Array.Empty<int>();
        public int[] VendorMinorIndex = Array.Empty<int>();
        public int[] VendorOrientationIndex = Array.Empty<int>();
        public int[] VendorFingerTypeIndex = Array.Empty<int>();
    }

    private static SyntheticDevice CreateMagicTrackpad2Device(
        int fingerCount = 5,
        bool hasPressure = true,
        bool hasVendorExtras = true,
        double surfaceWidthMm = 160.0,
        double surfaceHeightMm = 114.9)
    {
        Type readerType = typeof(TouchpadReader);
        Type valueCapsType = readerType.GetNestedType("HIDP_VALUE_CAPS", BindingFlags.NonPublic)!;
        Type buttonCapsType = readerType.GetNestedType("HIDP_BUTTON_CAPS", BindingFlags.NonPublic)!;
        Type deviceInfoType = readerType.GetNestedType("DeviceInfo", BindingFlags.NonPublic)!;
        Type axisType = readerType.GetNestedType("Axis", BindingFlags.NonPublic)!;
        Type contactSlotType = readerType.GetNestedType("ContactSlot", BindingFlags.NonPublic)!;
        Type hidpDataType = readerType.GetNestedType("HIDP_DATA", BindingFlags.NonPublic)!;

        var valueCapsList = new List<object>();
        var buttonCapsList = new List<object>();
        var fingerCollections = new List<ushort>();
        var syn = new SyntheticDevice
        {
            XIndex = new int[fingerCount],
            YIndex = new int[fingerCount],
            ContactIdIndex = new int[fingerCount],
            TipIndex = new int[fingerCount],
            ConfidenceIndex = new int[fingerCount],
            PressureIndex = new int[fingerCount],
            VendorMajorIndex = new int[fingerCount],
            VendorMinorIndex = new int[fingerCount],
            VendorOrientationIndex = new int[fingerCount],
            VendorFingerTypeIndex = new int[fingerCount],
        };

        ushort nextDataIndex = 0;

        object MakeValueCap(ushort page, ushort link, ushort usageMin, ushort usageMax, bool isRange, int logicalMin, int logicalMax, int physMin, int physMax, uint units, uint unitsExp)
        {
            object cap = Activator.CreateInstance(valueCapsType)!;
            valueCapsType.GetField("UsagePage")!.SetValue(cap, page);
            valueCapsType.GetField("LinkCollection")!.SetValue(cap, link);
            valueCapsType.GetField("IsRange")!.SetValue(cap, (byte)(isRange ? 1 : 0));
            valueCapsType.GetField("LogicalMin")!.SetValue(cap, logicalMin);
            valueCapsType.GetField("LogicalMax")!.SetValue(cap, logicalMax);
            valueCapsType.GetField("PhysicalMin")!.SetValue(cap, physMin);
            valueCapsType.GetField("PhysicalMax")!.SetValue(cap, physMax);
            valueCapsType.GetField("Units")!.SetValue(cap, units);
            valueCapsType.GetField("UnitsExp")!.SetValue(cap, unitsExp);
            valueCapsType.GetField("UsageMin")!.SetValue(cap, usageMin);
            valueCapsType.GetField("UsageMax")!.SetValue(cap, usageMax);
            ushort dMin = nextDataIndex;
            ushort span = isRange ? (ushort)(usageMax - usageMin) : (ushort)0;
            ushort dMax = (ushort)(dMin + span);
            nextDataIndex = (ushort)(dMax + 1);
            valueCapsType.GetField("DataIndexMin")!.SetValue(cap, dMin);
            valueCapsType.GetField("DataIndexMax")!.SetValue(cap, dMax);
            return cap;
        }

        object MakeButtonCap(ushort page, ushort link, ushort usageMin, ushort usageMax, bool isRange)
        {
            object cap = Activator.CreateInstance(buttonCapsType)!;
            buttonCapsType.GetField("UsagePage")!.SetValue(cap, page);
            buttonCapsType.GetField("LinkCollection")!.SetValue(cap, link);
            buttonCapsType.GetField("IsRange")!.SetValue(cap, (byte)(isRange ? 1 : 0));
            buttonCapsType.GetField("UsageMin")!.SetValue(cap, usageMin);
            buttonCapsType.GetField("UsageMax")!.SetValue(cap, usageMax);
            ushort dMin = nextDataIndex;
            ushort span = isRange ? (ushort)(usageMax - usageMin) : (ushort)0;
            ushort dMax = (ushort)(dMin + span);
            nextDataIndex = (ushort)(dMax + 1);
            buttonCapsType.GetField("DataIndexMin")!.SetValue(cap, dMin);
            buttonCapsType.GetField("DataIndexMax")!.SetValue(cap, dMax);
            return cap;
        }

        object? xCap = null;
        object? yCap = null;
        object? widthCap = null;

        for (int i = 0; i < fingerCount; i++)
        {
            ushort link = (ushort)(i + 1);
            fingerCollections.Add(link);

            // Buttons: Confidence (0x47), Tip (0x42)
            syn.ConfidenceIndex[i] = nextDataIndex;
            buttonCapsList.Add(MakeButtonCap(0x0D, link, 0x47, 0x47, false));
            syn.TipIndex[i] = nextDataIndex;
            buttonCapsList.Add(MakeButtonCap(0x0D, link, 0x42, 0x42, false));

            // Contact ID (0x51)
            syn.ContactIdIndex[i] = nextDataIndex;
            valueCapsList.Add(MakeValueCap(0x0D, link, 0x51, 0x51, false, 0, int.MaxValue, 0, 0, 0, 0));

            // X (0x30) and Y (0x31) matching WellspringMt2.h (7612x5065, 160x114.9mm)
            syn.XIndex[i] = nextDataIndex;
            xCap = MakeValueCap(0x01, link, 0x30, 0x30, false, 0, 7612, 0, 1600, 0x11, 0x0E);
            valueCapsList.Add(xCap);

            syn.YIndex[i] = nextDataIndex;
            yCap = MakeValueCap(0x01, link, 0x31, 0x31, false, 0, 5065, 0, 1149, 0x11, 0x0E);
            valueCapsList.Add(yCap);

            // Width/Height ranged cap (0x48..0x49)
            widthCap = MakeValueCap(0x0D, link, 0x48, 0x49, true, 0, 1020, 0, 214, 0x11, 0x0E);
            valueCapsList.Add(widthCap);

            if (hasPressure)
            {
                syn.PressureIndex[i] = nextDataIndex;
                valueCapsList.Add(MakeValueCap(0x0D, link, 0x30, 0x30, false, 0, 1275, 0, 0, 0, 0));
            }

            if (hasVendorExtras)
            {
                // Single ranged cap for vendor 0x02..0x07 (matches WellspringMt2.h)
                int baseIdx = nextDataIndex;
                valueCapsList.Add(MakeValueCap(0xFF00, link, 0x02, 0x07, true, 0, 255, 0, 0, 0, 0));
                syn.VendorMajorIndex[i] = baseIdx + (0x03 - 0x02);
                syn.VendorMinorIndex[i] = baseIdx + (0x04 - 0x02);
                syn.VendorOrientationIndex[i] = baseIdx + (0x05 - 0x02);
                syn.VendorFingerTypeIndex[i] = baseIdx + (0x06 - 0x02);
            }
        }

        // Top-level ContactCount (0x54) and Button 1 (Page 0x09, Usage 1)
        syn.ContactCountIndex = nextDataIndex;
        valueCapsList.Add(MakeValueCap(0x0D, 0, 0x54, 0x54, false, 0, 127, 0, 0, 0, 0));

        syn.ButtonDownIndex = nextDataIndex;
        buttonCapsList.Add(MakeButtonCap(0x09, 0, 1, 1, false));

        Array valueCapsArr = Array.CreateInstance(valueCapsType, valueCapsList.Count);
        for (int i = 0; i < valueCapsList.Count; i++) valueCapsArr.SetValue(valueCapsList[i], i);

        Array buttonCapsArr = Array.CreateInstance(buttonCapsType, buttonCapsList.Count);
        for (int i = 0; i < buttonCapsList.Count; i++) buttonCapsArr.SetValue(buttonCapsList[i], i);

        MethodInfo buildDataMap = readerType.GetMethod("BuildDataMap", NonPublicStatic)!;
        object dataMap = buildDataMap.Invoke(null, new object[]
        {
            (int)nextDataIndex,
            valueCapsArr,
            valueCapsList.Count,
            buttonCapsArr,
            buttonCapsList.Count,
            fingerCollections
        })!;

        object device = Activator.CreateInstance(deviceInfoType)!;
        object axisX = Activator.CreateInstance(axisType, new object[] { xCap! })!;
        object axisY = Activator.CreateInstance(axisType, new object[] { yCap! })!;
        object contactAxis = Activator.CreateInstance(axisType, new object[] { widthCap! })!;

        deviceInfoType.GetField("FingerCollections")!.SetValue(device, fingerCollections);
        deviceInfoType.GetField("DataMap")!.SetValue(device, dataMap);
        deviceInfoType.GetField("DataBuffer")!.SetValue(device, Array.CreateInstance(hidpDataType, nextDataIndex));
        deviceInfoType.GetField("Slots")!.SetValue(device, Array.CreateInstance(contactSlotType, fingerCount));
        deviceInfoType.GetField("X")!.SetValue(device, axisX);
        deviceInfoType.GetField("Y")!.SetValue(device, axisY);
        deviceInfoType.GetField("HasPressure")!.SetValue(device, hasPressure);
        deviceInfoType.GetField("HasVendorExtras")!.SetValue(device, hasVendorExtras);
        deviceInfoType.GetField("SurfaceWidthMm")!.SetValue(device, surfaceWidthMm);
        deviceInfoType.GetField("SurfaceHeightMm")!.SetValue(device, surfaceHeightMm);
        double mmPerUnit = (double)axisType.GetField("MmPerUnit")!.GetValue(contactAxis)!;
        deviceInfoType.GetField("ContactMmPerUnit")!.SetValue(device, mmPerUnit);

        syn.DeviceInfo = device;
        return syn;
    }

    private static Array MakeDataArray(params (int dataIndex, uint rawValue)[] entries)
    {
        Type hidpDataType = typeof(TouchpadReader).GetNestedType("HIDP_DATA", BindingFlags.NonPublic)!;
        Array arr = Array.CreateInstance(hidpDataType, entries.Length);
        FieldInfo idxField = hidpDataType.GetField("DataIndex")!;
        FieldInfo valField = hidpDataType.GetField("RawValue")!;
        for (int i = 0; i < entries.Length; i++)
        {
            object d = Activator.CreateInstance(hidpDataType)!;
            idxField.SetValue(d, (ushort)entries[i].dataIndex);
            valField.SetValue(d, entries[i].rawValue);
            arr.SetValue(d, i);
        }
        return arr;
    }

    private static void InvokeProcessReportData(TouchpadReader reader, object device, Array dataList, uint length)
    {
        MethodInfo method = typeof(TouchpadReader).GetMethod("ProcessReportData", NonPublicInstance)!;
        method.Invoke(reader, new object[] { device, dataList, length });
    }

    private static bool InvokeTryGetRawHidPayload(IntPtr buffer, uint copied, out IntPtr reports, out uint sizeHid, out uint count)
    {
        MethodInfo method = typeof(TouchpadReader).GetMethod("TryGetRawHidPayload", NonPublicStatic)!;
        object?[] args = { buffer, copied, IntPtr.Zero, 0u, 0u };
        bool ok = (bool)method.Invoke(null, args)!;
        reports = (IntPtr)args[2]!;
        sizeHid = (uint)args[3]!;
        count = (uint)args[4]!;
        return ok;
    }

    private static void VerifySingleAndFiveFingerDecoding()
    {
        var syn = CreateMagicTrackpad2Device();
        using var reader = new TouchpadReader();
        var received = new List<(bool buttonDown, List<TouchContact> contacts)>();
        reader.FrameReceived += f => received.Add((f.ButtonDown, new List<TouchContact>(f.Contacts)));

        var entries = new List<(int, uint)>
        {
            (syn.ContactCountIndex, 5),
            (syn.ButtonDownIndex, 1),
            // Slot 0
            (syn.ContactIdIndex[0], 10), (syn.XIndex[0], 3806), (syn.YIndex[0], 2532),
            (syn.TipIndex[0], 1), (syn.ConfidenceIndex[0], 1), (syn.PressureIndex[0], 120),
            (syn.VendorMajorIndex[0], 30), (syn.VendorMinorIndex[0], 20), (syn.VendorOrientationIndex[0], 4), (syn.VendorFingerTypeIndex[0], 2),
            // Slot 1 (hovering: Tip omitted)
            (syn.ContactIdIndex[1], 11), (syn.XIndex[1], 0), (syn.YIndex[1], 5065),
            (syn.ConfidenceIndex[1], 1), (syn.PressureIndex[1], 0),
            (syn.VendorMajorIndex[1], 10), (syn.VendorMinorIndex[1], 10), (syn.VendorOrientationIndex[1], 2), (syn.VendorFingerTypeIndex[1], 1),
            // Slot 2 (palm: Confidence omitted)
            (syn.ContactIdIndex[2], 12), (syn.XIndex[2], 7612), (syn.YIndex[2], 0),
            (syn.TipIndex[2], 1), (syn.PressureIndex[2], 200),
            (syn.VendorMajorIndex[2], 60), (syn.VendorMinorIndex[2], 40), (syn.VendorOrientationIndex[2], 6), (syn.VendorFingerTypeIndex[2], 2),
            // Slot 3 (palm: FingerType = 6)
            (syn.ContactIdIndex[3], 13), (syn.XIndex[3], 1000), (syn.YIndex[3], 1000),
            (syn.TipIndex[3], 1), (syn.ConfidenceIndex[3], 1), (syn.PressureIndex[3], 180),
            (syn.VendorMajorIndex[3], 50), (syn.VendorMinorIndex[3], 35), (syn.VendorOrientationIndex[3], 0), (syn.VendorFingerTypeIndex[3], 6),
            // Slot 4
            (syn.ContactIdIndex[4], 14), (syn.XIndex[4], 5000), (syn.YIndex[4], 3000),
            (syn.TipIndex[4], 1), (syn.ConfidenceIndex[4], 1), (syn.PressureIndex[4], 90),
            (syn.VendorMajorIndex[4], 25), (syn.VendorMinorIndex[4], 18), (syn.VendorOrientationIndex[4], 7), (syn.VendorFingerTypeIndex[4], 3),
        };

        Array data = MakeDataArray(entries.ToArray());
        InvokeProcessReportData(reader, syn.DeviceInfo, data, (uint)entries.Count);

        Assert(received.Count == 1, "Expected 1 frame");
        Assert(received[0].buttonDown, "Expected ButtonDown == true");
        Assert(received[0].contacts.Count == 5, "Expected 5 contacts");

        TouchContact c0 = received[0].contacts[0];
        Assert(c0.Id == 10 && c0.Tip && c0.Confidence && !c0.IsPalm && c0.Pressure == 120 && c0.FingerType == 2, "Slot 0 fields");
        AssertApprox(c0.X, 3806.0 / 7612.0, "Slot 0 X");
        AssertApprox(c0.Y, 2532.0 / 5065.0, "Slot 0 Y");
        AssertApprox(c0.AngleDeg, 0.0, "Slot 0 AngleDeg");
        Assert(c0.MajorMm > 0 && c0.MinorMm > 0 && c0.MajorMm > c0.MinorMm, "Slot 0 Major/Minor");

        TouchContact c1 = received[0].contacts[1];
        Assert(c1.Id == 11 && !c1.Tip && c1.Confidence && !c1.IsPalm, "Slot 1 hovering");
        AssertApprox(c1.AngleDeg, (4 - 2) * 22.5, "Slot 1 AngleDeg");

        TouchContact c2 = received[0].contacts[2];
        Assert(c2.Id == 12 && c2.Tip && !c2.Confidence && c2.IsPalm, "Slot 2 palm via Confidence=false");
        AssertApprox(c2.AngleDeg, (4 - 6) * 22.5, "Slot 2 AngleDeg");

        TouchContact c3 = received[0].contacts[3];
        Assert(c3.Id == 13 && c3.Confidence && c3.FingerType == 6 && c3.IsPalm, "Slot 3 palm via FingerType=6");
        AssertApprox(c3.AngleDeg, (4 - 0) * 22.5, "Slot 3 AngleDeg");

        TouchContact c4 = received[0].contacts[4];
        Assert(c4.Id == 14 && c4.Pressure == 90 && c4.FingerType == 3, "Slot 4 fields");
        AssertApprox(c4.AngleDeg, (4 - 7) * 22.5, "Slot 4 AngleDeg");

        Pass(nameof(VerifySingleAndFiveFingerDecoding));
    }

    private static void VerifyButtonAndFlagsResetAndStaleUpperBytes()
    {
        var syn = CreateMagicTrackpad2Device();
        using var reader = new TouchpadReader();
        bool lastButton = false;
        TouchContact lastContact = default;
        reader.FrameReceived += f =>
        {
            lastButton = f.ButtonDown;
            if (f.Contacts.Count > 0) lastContact = f.Contacts[0];
        };

        var f1 = MakeDataArray(
            (syn.ContactCountIndex, 1),
            (syn.ButtonDownIndex, 1),
            (syn.ContactIdIndex[0], 1),
            (syn.TipIndex[0], 1),
            (syn.ConfidenceIndex[0], 1));
        InvokeProcessReportData(reader, syn.DeviceInfo, f1, 5);
        Assert(lastButton && lastContact.Tip && lastContact.Confidence, "Frame 1 flags true");

        var f2 = MakeDataArray(
            (syn.ContactCountIndex, 1),
            (syn.ContactIdIndex[0], 1),
            (syn.TipIndex[0], 0x12340000u));
        InvokeProcessReportData(reader, syn.DeviceInfo, f2, 3);
        Assert(!lastButton && !lastContact.Tip && !lastContact.Confidence, "Frame 2 flags reset to false");

        Pass(nameof(VerifyButtonAndFlagsResetAndStaleUpperBytes));
    }

    private static void VerifyAbsentVendorOrientationDefaultsTo4()
    {
        var syn = CreateMagicTrackpad2Device();
        using var reader = new TouchpadReader();
        double angle = -999;
        reader.FrameReceived += f => angle = f.Contacts[0].AngleDeg;

        var data = MakeDataArray(
            (syn.ContactCountIndex, 1),
            (syn.ContactIdIndex[0], 1),
            (syn.VendorMajorIndex[0], 20),
            (syn.VendorMinorIndex[0], 15));
        InvokeProcessReportData(reader, syn.DeviceInfo, data, 4);
        AssertApprox(angle, 0.0, "Absent VendorOrientation should default to 4 (0 deg)");

        Pass(nameof(VerifyAbsentVendorOrientationDefaultsTo4));
    }

    private static void VerifyGenericTouchpadWithoutExtras()
    {
        var syn = CreateMagicTrackpad2Device(fingerCount: 2, hasPressure: false, hasVendorExtras: false);
        using var reader = new TouchpadReader();
        TouchContact contact = default;
        reader.FrameReceived += f => contact = f.Contacts[0];

        var data = MakeDataArray(
            (syn.ContactCountIndex, 1),
            (syn.ContactIdIndex[0], 7),
            (syn.XIndex[0], 3806),
            (syn.YIndex[0], 2532),
            (syn.TipIndex[0], 1),
            (syn.ConfidenceIndex[0], 1));
        InvokeProcessReportData(reader, syn.DeviceInfo, data, 6);
        Assert(contact.Id == 7 && contact.Pressure == -1 && contact.FingerType == -1, "No pressure/vendor extras => -1");
        AssertApprox(contact.MajorMm, 0.0, "MajorMm == 0");
        AssertApprox(contact.MinorMm, 0.0, "MinorMm == 0");
        AssertApprox(contact.AngleDeg, 0.0, "AngleDeg == 0");

        Pass(nameof(VerifyGenericTouchpadWithoutExtras));
    }

    private static void VerifyHybridMultiReportFrame()
    {
        var syn = CreateMagicTrackpad2Device(fingerCount: 3);
        using var reader = new TouchpadReader();
        int frameCount = 0;
        bool button = false;
        var ids = new List<int>();
        reader.FrameReceived += f =>
        {
            frameCount++;
            button = f.ButtonDown;
            ids.Clear();
            foreach (var c in f.Contacts) ids.Add(c.Id);
        };

        var r1 = MakeDataArray(
            (syn.ContactCountIndex, 5),
            (syn.ButtonDownIndex, 1),
            (syn.ContactIdIndex[0], 101), (syn.TipIndex[0], 1), (syn.ConfidenceIndex[0], 1),
            (syn.ContactIdIndex[1], 102), (syn.TipIndex[1], 1), (syn.ConfidenceIndex[1], 1),
            (syn.ContactIdIndex[2], 103), (syn.TipIndex[2], 1), (syn.ConfidenceIndex[2], 1));
        InvokeProcessReportData(reader, syn.DeviceInfo, r1, 11);
        Assert(frameCount == 0, "Should not emit frame after partial report 1");

        var r2 = MakeDataArray(
            (syn.ContactCountIndex, 0),
            (syn.ContactIdIndex[0], 104), (syn.TipIndex[0], 1), (syn.ConfidenceIndex[0], 1),
            (syn.ContactIdIndex[1], 105), (syn.TipIndex[1], 1), (syn.ConfidenceIndex[1], 1));
        InvokeProcessReportData(reader, syn.DeviceInfo, r2, 7);
        Assert(frameCount == 1, "Should emit combined frame after report 2");
        Assert(button, "Should preserve ButtonDown from report 1");
        Assert(ids.Count == 5 && ids[0] == 101 && ids[1] == 102 && ids[2] == 103 && ids[3] == 104 && ids[4] == 105, "All 5 contacts accumulated in order");

        var r3 = MakeDataArray((syn.ContactCountIndex, 0));
        InvokeProcessReportData(reader, syn.DeviceInfo, r3, 1);
        Assert(frameCount == 2 && !button && ids.Count == 0, "Lift frame emits empty contacts and ButtonDown=false");

        Pass(nameof(VerifyHybridMultiReportFrame));
    }

    private static void VerifyInterleavedMultiDeviceHybridReports()
    {
        var devA = CreateMagicTrackpad2Device(fingerCount: 3, surfaceWidthMm: 160.0, surfaceHeightMm: 114.9);
        var devB = CreateMagicTrackpad2Device(fingerCount: 2, surfaceWidthMm: 120.0, surfaceHeightMm: 80.0);

        using var reader = new TouchpadReader();
        var emitted = new List<(TouchFrame frameRef, double widthMm, double heightMm, bool buttonDown, int[] ids)>();
        reader.FrameReceived += f =>
        {
            int[] ids = new int[f.Contacts.Count];
            for (int i = 0; i < f.Contacts.Count; i++)
                ids[i] = f.Contacts[i].Id;
            emitted.Add((f, f.SurfaceWidthMm, f.SurfaceHeightMm, f.ButtonDown, ids));
        };

        // 1. Device A starts a 5-contact hybrid frame (3 contacts in report 1, ButtonDown = true).
        var aReport1 = MakeDataArray(
            (devA.ContactCountIndex, 5),
            (devA.ButtonDownIndex, 1),
            (devA.ContactIdIndex[0], 101), (devA.TipIndex[0], 1), (devA.ConfidenceIndex[0], 1),
            (devA.ContactIdIndex[1], 102), (devA.TipIndex[1], 1), (devA.ConfidenceIndex[1], 1),
            (devA.ContactIdIndex[2], 103), (devA.TipIndex[2], 1), (devA.ConfidenceIndex[2], 1));
        InvokeProcessReportData(reader, devA.DeviceInfo, aReport1, (uint)aReport1.Length);
        Assert(emitted.Count == 0, "Device A partial report 1 must not emit yet");

        // 2. Device B sends a complete 2-contact frame while Device A is mid-frame.
        var bSingle = MakeDataArray(
            (devB.ContactCountIndex, 2),
            (devB.ContactIdIndex[0], 201), (devB.TipIndex[0], 1), (devB.ConfidenceIndex[0], 1),
            (devB.ContactIdIndex[1], 202), (devB.TipIndex[1], 1), (devB.ConfidenceIndex[1], 1));
        InvokeProcessReportData(reader, devB.DeviceInfo, bSingle, (uint)bSingle.Length);
        Assert(emitted.Count == 1, "Device B complete frame should emit immediately");
        AssertApprox(emitted[0].widthMm, 120.0, "Device B width");
        AssertApprox(emitted[0].heightMm, 80.0, "Device B height");
        Assert(!emitted[0].buttonDown, "Device B ButtonDown should be false");
        Assert(emitted[0].ids.Length == 2 && emitted[0].ids[0] == 201 && emitted[0].ids[1] == 202, "Device B contacts");

        // 3. Device B starts its own 3-contact hybrid frame (2 contacts in report 1, ButtonDown = true).
        var bReport1 = MakeDataArray(
            (devB.ContactCountIndex, 3),
            (devB.ButtonDownIndex, 1),
            (devB.ContactIdIndex[0], 203), (devB.TipIndex[0], 1), (devB.ConfidenceIndex[0], 1),
            (devB.ContactIdIndex[1], 204), (devB.TipIndex[1], 1), (devB.ConfidenceIndex[1], 1));
        InvokeProcessReportData(reader, devB.DeviceInfo, bReport1, (uint)bReport1.Length);
        Assert(emitted.Count == 1, "Device B partial report 1 must not emit yet");

        // 4. Device A finishes its 5-contact hybrid frame (2 remaining contacts).
        var aReport2 = MakeDataArray(
            (devA.ContactCountIndex, 0),
            (devA.ContactIdIndex[0], 104), (devA.TipIndex[0], 1), (devA.ConfidenceIndex[0], 1),
            (devA.ContactIdIndex[1], 105), (devA.TipIndex[1], 1), (devA.ConfidenceIndex[1], 1));
        InvokeProcessReportData(reader, devA.DeviceInfo, aReport2, (uint)aReport2.Length);
        Assert(emitted.Count == 2, "Device A should emit complete frame after report 2");
        AssertApprox(emitted[1].widthMm, 160.0, "Device A width preserved");
        AssertApprox(emitted[1].heightMm, 114.9, "Device A height preserved");
        Assert(emitted[1].buttonDown, "Device A ButtonDown preserved despite Device B interleaving");
        Assert(
            emitted[1].ids.Length == 5 &&
            emitted[1].ids[0] == 101 && emitted[1].ids[1] == 102 && emitted[1].ids[2] == 103 &&
            emitted[1].ids[3] == 104 && emitted[1].ids[4] == 105,
            "Device A contacts preserved across interleaved Device B reports");

        // 5. Device B finishes its 3-contact hybrid frame (1 remaining contact).
        var bReport2 = MakeDataArray(
            (devB.ContactCountIndex, 0),
            (devB.ContactIdIndex[0], 205), (devB.TipIndex[0], 1), (devB.ConfidenceIndex[0], 1));
        InvokeProcessReportData(reader, devB.DeviceInfo, bReport2, (uint)bReport2.Length);
        Assert(emitted.Count == 3, "Device B should emit complete frame after report 2");
        AssertApprox(emitted[2].widthMm, 120.0, "Device B width preserved");
        AssertApprox(emitted[2].heightMm, 80.0, "Device B height preserved");
        Assert(emitted[2].buttonDown, "Device B ButtonDown preserved");
        Assert(
            emitted[2].ids.Length == 3 &&
            emitted[2].ids[0] == 203 && emitted[2].ids[1] == 204 && emitted[2].ids[2] == 205,
            "Device B contacts preserved across interleaved Device A report");

        // Verify per-device frame reuse and distinct instances between devices.
        Assert(ReferenceEquals(emitted[0].frameRef, emitted[2].frameRef), "Device B should reuse its own TouchFrame");
        Assert(!ReferenceEquals(emitted[0].frameRef, emitted[1].frameRef), "Device A and Device B must have separate TouchFrame instances");

        Pass(nameof(VerifyInterleavedMultiDeviceHybridReports));
    }

    private static void VerifyRawHidPayloadBoundsChecks()
    {
        uint headerSize = (uint)typeof(TouchpadReader).GetField("RawInputHeaderSize", NonPublicStatic)!.GetValue(null)!;
        uint payloadOffset = headerSize + 8;
        int allocSize = (int)payloadOffset + 128;
        IntPtr buffer = Marshal.AllocHGlobal(allocSize);

        try
        {
            void WriteRawHidHeader(uint dwSizeHid, uint dwCount)
            {
                Marshal.WriteInt32(buffer, (int)headerSize, unchecked((int)dwSizeHid));
                Marshal.WriteInt32(buffer, (int)headerSize + 4, unchecked((int)dwCount));
            }

            // 1. Buffer too small to contain RAWINPUTHEADER + RAWHID header
            WriteRawHidHeader(32, 1);
            Assert(!InvokeTryGetRawHidPayload(buffer, 0, out _, out _, out _), "copied == 0 should fail");
            Assert(!InvokeTryGetRawHidPayload(buffer, headerSize, out _, out _, out _), "copied == headerSize should fail");
            Assert(!InvokeTryGetRawHidPayload(buffer, payloadOffset - 1, out _, out _, out _), "copied == payloadOffset - 1 should fail");

            // 2. Zero sizeHid or zero count
            WriteRawHidHeader(0, 1);
            Assert(!InvokeTryGetRawHidPayload(buffer, payloadOffset + 32, out _, out _, out _), "sizeHid == 0 should fail");
            WriteRawHidHeader(32, 0);
            Assert(!InvokeTryGetRawHidPayload(buffer, payloadOffset + 32, out _, out _, out _), "count == 0 should fail");

            // 3. Exact fit and trailing bytes
            WriteRawHidHeader(48, 2);
            Assert(InvokeTryGetRawHidPayload(buffer, payloadOffset + 96, out IntPtr reports, out uint sizeHid, out uint count), "Exact fit should succeed");
            Assert(reports == buffer + (int)payloadOffset && sizeHid == 48 && count == 2, "Exact fit outputs");
            Assert(InvokeTryGetRawHidPayload(buffer, payloadOffset + 100, out _, out _, out _), "Extra trailing bytes should succeed");

            // 4. Truncated payloads
            WriteRawHidHeader(48, 2);
            Assert(!InvokeTryGetRawHidPayload(buffer, payloadOffset + 95, out _, out _, out _), "Truncated by 1 byte should fail");
            Assert(!InvokeTryGetRawHidPayload(buffer, payloadOffset + 48, out _, out _, out _), "Only 1 of 2 reports present should fail");
            Assert(!InvokeTryGetRawHidPayload(buffer, payloadOffset, out _, out _, out _), "Zero payload bytes should fail");

            WriteRawHidHeader(48, 1);
            Assert(!InvokeTryGetRawHidPayload(buffer, payloadOffset + 47, out _, out _, out _), "Single report truncated by 1 byte should fail");

            // 5. 32-bit multiplication overflow trap: 0x10000 * 0x10001 wraps to 0x10000 (65536) in uint32
            WriteRawHidHeader(0x10000u, 0x10001u);
            Assert(!InvokeTryGetRawHidPayload(buffer, payloadOffset + 65536, out _, out _, out _), "32-bit overflow count * sizeHid must fail");

            // 6. Huge unsigned values (negative if interpreted as signed int)
            WriteRawHidHeader(uint.MaxValue, 1);
            Assert(!InvokeTryGetRawHidPayload(buffer, payloadOffset + 64, out _, out _, out _), "sizeHid == uint.MaxValue must fail");
            WriteRawHidHeader(1, uint.MaxValue);
            Assert(!InvokeTryGetRawHidPayload(buffer, payloadOffset + 64, out _, out _, out _), "count == uint.MaxValue must fail");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        Pass(nameof(VerifyRawHidPayloadBoundsChecks));
    }

    private static void VerifyFrameReuseAndZeroAllocations()
    {
        var syn = CreateMagicTrackpad2Device();
        using var reader = new TouchpadReader();
        TouchFrame? firstFrame = null;
        List<TouchContact>? firstList = null;
        int count = 0;

        reader.FrameReceived += f =>
        {
            if (firstFrame == null)
            {
                firstFrame = f;
                firstList = f.Contacts;
            }
            else
            {
                Assert(ReferenceEquals(f, firstFrame), "TouchFrame instance must be reused");
                Assert(ReferenceEquals(f.Contacts, firstList), "Contacts List instance must be reused");
            }
            count++;
        };

        var data = MakeDataArray(
            (syn.ContactCountIndex, 5),
            (syn.ContactIdIndex[0], 1), (syn.XIndex[0], 1000), (syn.YIndex[0], 1000), (syn.TipIndex[0], 1), (syn.ConfidenceIndex[0], 1),
            (syn.ContactIdIndex[1], 2), (syn.XIndex[1], 2000), (syn.YIndex[1], 2000), (syn.TipIndex[1], 1), (syn.ConfidenceIndex[1], 1),
            (syn.ContactIdIndex[2], 3), (syn.XIndex[2], 3000), (syn.YIndex[2], 3000), (syn.TipIndex[2], 1), (syn.ConfidenceIndex[2], 1),
            (syn.ContactIdIndex[3], 4), (syn.XIndex[3], 4000), (syn.YIndex[3], 4000), (syn.TipIndex[3], 1), (syn.ConfidenceIndex[3], 1),
            (syn.ContactIdIndex[4], 5), (syn.XIndex[4], 5000), (syn.YIndex[4], 5000), (syn.TipIndex[4], 1), (syn.ConfidenceIndex[4], 1));

        MethodInfo method = typeof(TouchpadReader).GetMethod("ProcessReportData", NonPublicInstance)!;
        Type deviceInfoType = typeof(TouchpadReader).GetNestedType("DeviceInfo", BindingFlags.NonPublic)!;
        Type hidpDataArrayType = typeof(TouchpadReader).GetNestedType("HIDP_DATA", BindingFlags.NonPublic)!.MakeArrayType();

        for (int i = 0; i < 10; i++)
            method.Invoke(reader, new object[] { syn.DeviceInfo, data, (uint)data.Length });

        var pReader = Expression.Parameter(typeof(TouchpadReader));
        var pDev = Expression.Parameter(typeof(object));
        var pData = Expression.Parameter(typeof(Array));
        var pLen = Expression.Parameter(typeof(uint));
        var call = Expression.Call(
            pReader,
            method,
            Expression.Convert(pDev, deviceInfoType),
            Expression.Convert(pData, hidpDataArrayType),
            pLen);
        var invoker = Expression.Lambda<Action<TouchpadReader, object, Array, uint>>(call, pReader, pDev, pData, pLen).Compile();

        invoker(reader, syn.DeviceInfo, data, (uint)data.Length);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
            invoker(reader, syn.DeviceInfo, data, (uint)data.Length);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert(allocated == 0, $"Expected 0 bytes allocated across 1000 5-finger frames, got {allocated} bytes");
        Assert(count == 1011, $"Expected 1011 frames, got {count}");

        Pass(nameof(VerifyFrameReuseAndZeroAllocations));
    }

    private static void VerifyOutOfBoundsDataIndexIgnored()
    {
        var syn = CreateMagicTrackpad2Device();
        using var reader = new TouchpadReader();
        int receivedCount = 0;
        reader.FrameReceived += f => receivedCount = f.Contacts.Count;

        var data = MakeDataArray(
            (9999, 42),
            (syn.ContactCountIndex, 1),
            (syn.ContactIdIndex[0], 5));
        InvokeProcessReportData(reader, syn.DeviceInfo, data, 3);
        Assert(receivedCount == 1, "Out-of-bounds DataIndex should be ignored safely");

        Pass(nameof(VerifyOutOfBoundsDataIndexIgnored));
    }
}
