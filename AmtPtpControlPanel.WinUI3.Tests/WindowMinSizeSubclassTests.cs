using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace AmtPtpControlPanel.WinUI3.Tests
{
    internal static unsafe class WindowMinSizeSubclassTests
    {
        private const uint WM_GETMINMAXINFO = 0x0024;
        private const uint WM_NCDESTROY = 0x0082;

        public static void RunAll(Action<string> pass)
        {
            (string Name, Action Test)[] tests =
            {
                (nameof(TestMinMaxInfoStructLayout), TestMinMaxInfoStructLayout),
                (nameof(TestDpiSizing96_144_192), TestDpiSizing96_144_192),
                (nameof(TestDpiSizingWorkAreaClampingAndFallbacks), TestDpiSizingWorkAreaClampingAndFallbacks),
                (nameof(TestMinSizeDispatchAt96_144_192Dpi), TestMinSizeDispatchAt96_144_192Dpi),
                (nameof(TestRepeatedInstallUninstall), TestRepeatedInstallUninstall),
                (nameof(TestSetWindowSubclassFailureFreesFreshHandle), TestSetWindowSubclassFailureFreesFreshHandle),
                (nameof(TestFailedRemovalOnUninstallKeepsHandleAliveUntilNcDestroy), TestFailedRemovalOnUninstallKeepsHandleAliveUntilNcDestroy),
                (nameof(TestFailedRemovalOnDisposeRetriesAndKeepsHandleAliveIfStillFailing), TestFailedRemovalOnDisposeRetriesAndKeepsHandleAliveIfStillFailing),
                (nameof(TestFailedRemovalThenReinstallAndFailureDoesNotFreeRetainedHandle), TestFailedRemovalThenReinstallAndFailureDoesNotFreeRetainedHandle),
                (nameof(TestWindowDestroyedWhileInstalledCleansUp), TestWindowDestroyedWhileInstalledCleansUp),
                (nameof(TestGetMinMaxInfoNullLParamAndProviderExceptionSafety), TestGetMinMaxInfoNullLParamAndProviderExceptionSafety),
            };

            foreach ((string name, Action test) in tests)
            {
                test();
                pass(name);
            }
        }

        private static void TestMinMaxInfoStructLayout()
        {
            Assert(Marshal.SizeOf<WindowMinSizeSubclass.POINT>() == 8, "POINT should be 8 bytes.");
            Assert(Marshal.SizeOf<WindowMinSizeSubclass.MINMAXINFO>() == 40, "MINMAXINFO should be 40 bytes.");
            Assert(
                (int)Marshal.OffsetOf<WindowMinSizeSubclass.MINMAXINFO>(nameof(WindowMinSizeSubclass.MINMAXINFO.ptMinTrackSize)) == 24,
                "MINMAXINFO.ptMinTrackSize should be at offset 24.");
        }

        private static void TestDpiSizing96_144_192()
        {
            Assert(WindowSizing.DpiToScale(96) == 1.0, "96 DPI should map to 1.0x.");
            Assert(WindowSizing.DpiToScale(144) == 1.5, "144 DPI should map to 1.5x.");
            Assert(WindowSizing.DpiToScale(192) == 2.0, "192 DPI should map to 2.0x.");

            // Unclamped default window size (1121 x 774 DIPs) at 96 / 144 / 192 DPI
            AssertSize(
                WindowSizing.CalculateClampedPixelSizeForDpi(
                    WindowSizing.DefaultWindowWidthDip,
                    WindowSizing.DefaultWindowHeightDip,
                    96,
                    1920,
                    1040),
                1121,
                774,
                "Default 96 DPI on 1080p");

            AssertSize(
                WindowSizing.CalculateClampedPixelSizeForDpi(
                    WindowSizing.DefaultWindowWidthDip,
                    WindowSizing.DefaultWindowHeightDip,
                    144,
                    2560,
                    1400),
                1682,
                1161,
                "Default 144 DPI on 1440p");

            AssertSize(
                WindowSizing.CalculateClampedPixelSizeForDpi(
                    WindowSizing.DefaultWindowWidthDip,
                    WindowSizing.DefaultWindowHeightDip,
                    192,
                    3840,
                    2100),
                2242,
                1548,
                "Default 192 DPI on 4K");

            // Unclamped minimum window size (640 x 480 DIPs) at 96 / 144 / 192 DPI
            AssertSize(
                WindowSizing.CalculateClampedPixelSizeForDpi(
                    WindowSizing.MinWindowWidthDip,
                    WindowSizing.MinWindowHeightDip,
                    96,
                    1920,
                    1040),
                640,
                480,
                "Min 96 DPI on 1080p");

            AssertSize(
                WindowSizing.CalculateClampedPixelSizeForDpi(
                    WindowSizing.MinWindowWidthDip,
                    WindowSizing.MinWindowHeightDip,
                    144,
                    2560,
                    1400),
                960,
                720,
                "Min 144 DPI on 1440p");

            AssertSize(
                WindowSizing.CalculateClampedPixelSizeForDpi(
                    WindowSizing.MinWindowWidthDip,
                    WindowSizing.MinWindowHeightDip,
                    192,
                    3840,
                    2100),
                1280,
                960,
                "Min 192 DPI on 4K");
        }

        private static void TestDpiSizingWorkAreaClampingAndFallbacks()
        {
            // Clamped default window size on smaller work areas at 96 / 144 / 192 DPI
            AssertSize(
                WindowSizing.CalculateClampedPixelSizeForDpi(
                    WindowSizing.DefaultWindowWidthDip,
                    WindowSizing.DefaultWindowHeightDip,
                    96,
                    1366,
                    728),
                1121,
                728,
                "Default 96 DPI clamped height on 1366x728");

            AssertSize(
                WindowSizing.CalculateClampedPixelSizeForDpi(
                    WindowSizing.DefaultWindowWidthDip,
                    WindowSizing.DefaultWindowHeightDip,
                    144,
                    1920,
                    1040),
                1682,
                1040,
                "Default 144 DPI clamped height on 1080p");

            AssertSize(
                WindowSizing.CalculateClampedPixelSizeForDpi(
                    WindowSizing.DefaultWindowWidthDip,
                    WindowSizing.DefaultWindowHeightDip,
                    192,
                    1920,
                    1040),
                1920,
                1040,
                "Default 192 DPI clamped width and height on 1080p");

            // Clamped minimum size on a very small work area
            AssertSize(
                WindowSizing.CalculateClampedPixelSizeForDpi(
                    WindowSizing.MinWindowWidthDip,
                    WindowSizing.MinWindowHeightDip,
                    192,
                    1024,
                    720),
                1024,
                720,
                "Min 192 DPI clamped to 1024x720 work area");

            // Fallback cases: invalid/zero DPI -> 96 DPI (1.0x), zero work area -> unclamped
            Assert(WindowSizing.DpiToScale(0) == 1.0, "0 DPI should fall back to 1.0x.");
            AssertSize(
                WindowSizing.CalculateClampedPixelSizeForDpi(
                    WindowSizing.MinWindowWidthDip,
                    WindowSizing.MinWindowHeightDip,
                    0,
                    0,
                    0),
                640,
                480,
                "0 DPI and 0 work area should fall back to unclamped 1.0x");
            AssertSize(
                WindowSizing.CalculateClampedPixelSize(640, 480, -1.0, 0, 0),
                640,
                480,
                "Negative DPI scale should fall back to 1.0x");
        }

        private static void TestMinSizeDispatchAt96_144_192Dpi()
        {
            (uint Dpi, int WorkW, int WorkH, int ExpectedW, int ExpectedH)[] cases =
            {
                (96, 1920, 1040, 640, 480),
                (144, 2560, 1400, 960, 720),
                (192, 3840, 2100, 1280, 960),
                (192, 1024, 720, 1024, 720),
            };

            uint currentDpi = 96;
            int currentWorkW = 0;
            int currentWorkH = 0;

            IntPtr hwnd = new IntPtr(0x1001);
            FakeWindowSubclassApi api = new FakeWindowSubclassApi();
            using WindowMinSizeSubclass subclass = new WindowMinSizeSubclass(
                _ => WindowSizing.CalculateClampedPixelSizeForDpi(
                    WindowSizing.MinWindowWidthDip,
                    WindowSizing.MinWindowHeightDip,
                    currentDpi,
                    currentWorkW,
                    currentWorkH),
                api);

            Assert(subclass.Install(hwnd), "Install should succeed.");
            SubclassRegistration reg = api.GetRegistration(hwnd);

            foreach ((uint dpi, int workW, int workH, int expectedW, int expectedH) in cases)
            {
                currentDpi = dpi;
                currentWorkW = workW;
                currentWorkH = workH;

                WindowMinSizeSubclass.MINMAXINFO mmi = default;
                int defCallsBefore = api.DefProcCalls;
                IntPtr res = reg.Proc(hwnd, WM_GETMINMAXINFO, IntPtr.Zero, (IntPtr)(&mmi), reg.SubclassId, reg.RefData);

                Assert(res == IntPtr.Zero, $"WM_GETMINMAXINFO at {dpi} DPI should return 0.");
                Assert(api.DefProcCalls == defCallsBefore + 1, $"WM_GETMINMAXINFO at {dpi} DPI should forward to DefSubclassProc once.");
                Assert(mmi.ptMinTrackSize.X == expectedW, $"Expected min width {expectedW} at {dpi} DPI, got {mmi.ptMinTrackSize.X}.");
                Assert(mmi.ptMinTrackSize.Y == expectedH, $"Expected min height {expectedH} at {dpi} DPI, got {mmi.ptMinTrackSize.Y}.");
            }
        }

        private static void TestRepeatedInstallUninstall()
        {
            IntPtr hwnd = new IntPtr(0x1101);
            FakeWindowSubclassApi api = new FakeWindowSubclassApi();
            using WindowMinSizeSubclass subclass = new WindowMinSizeSubclass(_ => (640, 480), api);

            Assert(!subclass.Uninstall(), "Uninstall before Install should return false.");
            Assert(!subclass.Install(IntPtr.Zero), "Install with IntPtr.Zero should return false.");
            Assert(subclass.ActiveSubclassHandleCount == 0, "No handles should be allocated.");

            for (int i = 0; i < 4; i++)
            {
                Assert(subclass.Install(hwnd), $"Install iteration {i} should succeed.");
                Assert(subclass.IsInstalled, $"Should be installed on iteration {i}.");
                Assert(subclass.ActiveSubclassHandleCount == 1, $"Expected 1 handle on iteration {i}.");
                Assert(subclass.HasActiveSubclassHandle(hwnd), $"Expected active handle for hwnd on iteration {i}.");

                // Re-installing on same hwnd while installed is a no-op.
                int setCallsBefore = api.SetCalls;
                Assert(subclass.Install(hwnd), "Second Install on same hwnd should return true.");
                Assert(api.SetCalls == setCallsBefore, "Second Install on same hwnd should not reinstall.");

                Assert(subclass.Uninstall(), $"Uninstall iteration {i} should succeed.");
                Assert(!subclass.IsInstalled, $"Should not be installed after Uninstall on iteration {i}.");
                Assert(subclass.ActiveSubclassHandleCount == 0, $"Handle should be freed on iteration {i}.");
                Assert(!api.HasRegistration(hwnd), $"Registration should be removed on iteration {i}.");
            }

            subclass.Dispose();
            subclass.Dispose();
            Assert(!subclass.Install(hwnd), "Install after Dispose should return false.");
            Assert(subclass.ActiveSubclassHandleCount == 0, "Disposed subclass should not allocate handles.");
        }

        private static void TestSetWindowSubclassFailureFreesFreshHandle()
        {
            IntPtr hwnd = new IntPtr(0x2001);
            FakeWindowSubclassApi api = new FakeWindowSubclassApi { SetResult = false };
            using WindowMinSizeSubclass subclass = new WindowMinSizeSubclass(_ => (640, 480), api);

            Assert(!subclass.Install(hwnd), "Install should return false when SetWindowSubclass fails.");
            Assert(!subclass.IsInstalled, "Subclass should not be installed after failed SetWindowSubclass.");
            Assert(subclass.ActiveSubclassHandleCount == 0, "Fresh failed SetWindowSubclass should free its GCHandle.");
        }

        private static void TestFailedRemovalOnUninstallKeepsHandleAliveUntilNcDestroy()
        {
            IntPtr hwnd = new IntPtr(0x3001);
            FakeWindowSubclassApi api = new FakeWindowSubclassApi();
            bool providerCalled = false;
            WindowMinSizeSubclass subclass = new WindowMinSizeSubclass(
                _ =>
                {
                    providerCalled = true;
                    return (960, 720);
                },
                api);

            Assert(subclass.Install(hwnd), "Install should succeed.");
            SubclassRegistration reg = api.GetRegistration(hwnd);
            AssertHandleTargetsSubclass(reg.RefData, subclass);

            api.RemoveResult = false;
            Assert(!subclass.Uninstall(), "Uninstall should return false when RemoveWindowSubclass fails.");
            Assert(!subclass.IsInstalled, "Subclass should be marked uninstalled.");
            Assert(subclass.ActiveSubclassHandleCount == 1, "Handle must stay allocated when RemoveWindowSubclass fails.");
            Assert(subclass.HasActiveSubclassHandle(hwnd), "Handle for hwnd must remain tracked.");

            ChurnGcHandles();
            AssertHandleTargetsSubclass(reg.RefData, subclass);

            // Late WM_GETMINMAXINFO after failed Uninstall must NOT invoke provider or modify MINMAXINFO.
            WindowMinSizeSubclass.MINMAXINFO mmi = default;
            mmi.ptMinTrackSize.X = 111;
            mmi.ptMinTrackSize.Y = 222;
            int defCallsBefore = api.DefProcCalls;
            reg.Proc(hwnd, WM_GETMINMAXINFO, IntPtr.Zero, (IntPtr)(&mmi), reg.SubclassId, reg.RefData);
            Assert(!providerCalled, "Late WM_GETMINMAXINFO after Uninstall must not invoke size provider.");
            Assert(mmi.ptMinTrackSize.X == 111 && mmi.ptMinTrackSize.Y == 222, "Late WM_GETMINMAXINFO must not overwrite MINMAXINFO.");
            Assert(api.DefProcCalls == defCallsBefore + 1, "Late WM_GETMINMAXINFO should forward to DefSubclassProc.");
            Assert(subclass.ActiveSubclassHandleCount == 1, "Late WM_GETMINMAXINFO must not free retained handle.");

            // WM_NCDESTROY must remove the subclass and free the retained handle.
            int removeCallsBefore = api.RemoveCalls;
            reg.Proc(hwnd, WM_NCDESTROY, IntPtr.Zero, IntPtr.Zero, reg.SubclassId, reg.RefData);
            Assert(api.RemoveCalls == removeCallsBefore + 1, "WM_NCDESTROY should attempt RemoveWindowSubclass.");
            Assert(api.DefProcCalls == defCallsBefore + 2, "WM_NCDESTROY should forward to DefSubclassProc.");
            Assert(subclass.ActiveSubclassHandleCount == 0, "WM_NCDESTROY must free the retained handle.");
            Assert(!subclass.HasActiveSubclassHandle(hwnd), "Handle for hwnd must be cleared after WM_NCDESTROY.");

            subclass.Dispose();
        }

        private static void TestFailedRemovalOnDisposeRetriesAndKeepsHandleAliveIfStillFailing()
        {
            // Case A: RemoveWindowSubclass fails in both Uninstall and Dispose -> kept alive until WM_NCDESTROY.
            {
                IntPtr hwnd = new IntPtr(0x4001);
                FakeWindowSubclassApi api = new FakeWindowSubclassApi();
                WindowMinSizeSubclass subclass = new WindowMinSizeSubclass(_ => (640, 480), api);

                Assert(subclass.Install(hwnd), "Install should succeed.");
                SubclassRegistration reg = api.GetRegistration(hwnd);

                api.RemoveResult = false;
                Assert(!subclass.Uninstall(), "Uninstall should report failed removal.");
                Assert(subclass.ActiveSubclassHandleCount == 1, "Handle must stay allocated after failed Uninstall.");

                int removeCallsBeforeDispose = api.RemoveCalls;
                subclass.Dispose();
                Assert(api.RemoveCalls == removeCallsBeforeDispose + 1, "Dispose should retry RemoveWindowSubclass.");
                Assert(subclass.ActiveSubclassHandleCount == 1, "Dispose must NOT free handle if RemoveWindowSubclass still fails.");

                ChurnGcHandles();
                AssertHandleTargetsSubclass(reg.RefData, subclass);

                // WM_NCDESTROY finally frees the handle.
                reg.Proc(hwnd, WM_NCDESTROY, IntPtr.Zero, IntPtr.Zero, reg.SubclassId, reg.RefData);
                Assert(subclass.ActiveSubclassHandleCount == 0, "WM_NCDESTROY must free handle after Dispose.");
            }

            // Case B: RemoveWindowSubclass fails in Uninstall, then succeeds on Dispose retry.
            {
                IntPtr hwnd = new IntPtr(0x4002);
                FakeWindowSubclassApi api = new FakeWindowSubclassApi();
                WindowMinSizeSubclass subclass = new WindowMinSizeSubclass(_ => (640, 480), api);

                Assert(subclass.Install(hwnd), "Install should succeed.");
                api.RemoveResult = false;
                Assert(!subclass.Uninstall(), "Uninstall should report failed removal.");
                Assert(subclass.ActiveSubclassHandleCount == 1, "Handle must stay allocated.");

                api.RemoveResult = true;
                subclass.Dispose();
                Assert(subclass.ActiveSubclassHandleCount == 0, "Dispose should free handle once retry succeeds.");
            }
        }

        private static void TestFailedRemovalThenReinstallAndFailureDoesNotFreeRetainedHandle()
        {
            IntPtr hwnd = new IntPtr(0x5001);
            FakeWindowSubclassApi api = new FakeWindowSubclassApi();
            using WindowMinSizeSubclass subclass = new WindowMinSizeSubclass(_ => (640, 480), api);

            Assert(subclass.Install(hwnd), "First Install should succeed.");
            SubclassRegistration reg1 = api.GetRegistration(hwnd);

            // Fail removal so handle is retained.
            api.RemoveResult = false;
            Assert(!subclass.Uninstall(), "Uninstall should fail removal.");
            Assert(subclass.ActiveSubclassHandleCount == 1, "Handle must remain retained.");

            // Fail SetWindowSubclass on re-install: must NOT free the previously retained handle.
            api.SetResult = false;
            Assert(!subclass.Install(hwnd), "Re-install should fail when SetWindowSubclass returns false.");
            Assert(subclass.ActiveSubclassHandleCount == 1, "Failed re-install must not free retained handle.");
            AssertHandleTargetsSubclass(reg1.RefData, subclass);

            // Succeed SetWindowSubclass on re-install: reuses the exact same GCHandle.
            api.SetResult = true;
            Assert(subclass.Install(hwnd), "Re-install should succeed.");
            SubclassRegistration reg2 = api.GetRegistration(hwnd);
            Assert(reg2.RefData == reg1.RefData, "Re-install on same hwnd should reuse retained GCHandle.");
            Assert(subclass.ActiveSubclassHandleCount == 1, "Should still have exactly 1 handle.");

            // Succeed removal on Uninstall: frees handle.
            api.RemoveResult = true;
            Assert(subclass.Uninstall(), "Uninstall should now succeed.");
            Assert(subclass.ActiveSubclassHandleCount == 0, "Handle should be freed.");
        }

        private static void TestWindowDestroyedWhileInstalledCleansUp()
        {
            IntPtr hwnd = new IntPtr(0x6001);
            FakeWindowSubclassApi api = new FakeWindowSubclassApi();
            using WindowMinSizeSubclass subclass = new WindowMinSizeSubclass(_ => (640, 480), api);

            Assert(subclass.Install(hwnd), "Install should succeed.");
            SubclassRegistration reg = api.GetRegistration(hwnd);

            reg.Proc(hwnd, WM_NCDESTROY, IntPtr.Zero, IntPtr.Zero, reg.SubclassId, reg.RefData);
            Assert(!subclass.IsInstalled, "WM_NCDESTROY should mark subclass uninstalled.");
            Assert(subclass.ActiveSubclassHandleCount == 0, "WM_NCDESTROY should free the handle.");

            // Subsequent Uninstall and Dispose are safe no-ops.
            Assert(!subclass.Uninstall(), "Uninstall after WM_NCDESTROY should return false.");
            subclass.Dispose();
            Assert(subclass.ActiveSubclassHandleCount == 0, "Handle count should remain 0.");
        }

        private static void TestGetMinMaxInfoNullLParamAndProviderExceptionSafety()
        {
            IntPtr hwnd = new IntPtr(0x7001);
            FakeWindowSubclassApi api = new FakeWindowSubclassApi { DefProcReturn = new IntPtr(42) };
            using WindowMinSizeSubclass subclass = new WindowMinSizeSubclass(
                _ => throw new InvalidOperationException("Simulated DisplayArea failure"),
                api);

            Assert(subclass.Install(hwnd), "Install should succeed.");
            SubclassRegistration reg = api.GetRegistration(hwnd);

            // Null lParam forwards cleanly without dereferencing.
            int defCallsBefore = api.DefProcCalls;
            IntPtr nullRes = reg.Proc(hwnd, WM_GETMINMAXINFO, IntPtr.Zero, IntPtr.Zero, reg.SubclassId, reg.RefData);
            Assert(nullRes == new IntPtr(42), "Null lParam should return DefSubclassProc result.");
            Assert(api.DefProcCalls == defCallsBefore + 1, "Null lParam should call DefSubclassProc once.");

            // Provider throwing an exception must NOT escape WndProc or double-call DefSubclassProc.
            WindowMinSizeSubclass.MINMAXINFO mmi = default;
            mmi.ptMinTrackSize.X = 333;
            mmi.ptMinTrackSize.Y = 444;
            IntPtr exRes = reg.Proc(hwnd, WM_GETMINMAXINFO, IntPtr.Zero, (IntPtr)(&mmi), reg.SubclassId, reg.RefData);
            Assert(exRes == new IntPtr(42), "Provider exception should fall back to DefSubclassProc result.");
            Assert(api.DefProcCalls == defCallsBefore + 2, "Provider exception must not invoke DefSubclassProc twice.");
            Assert(mmi.ptMinTrackSize.X == 333 && mmi.ptMinTrackSize.Y == 444, "Provider exception must leave MINMAXINFO untouched.");
        }

        private static void AssertSize((int Width, int Height) actual, int expectedWidth, int expectedHeight, string label)
        {
            Assert(
                actual.Width == expectedWidth && actual.Height == expectedHeight,
                $"{label}: expected ({expectedWidth}, {expectedHeight}), got ({actual.Width}, {actual.Height}).");
        }

        private static void AssertHandleTargetsSubclass(UIntPtr refData, WindowMinSizeSubclass expected)
        {
            Assert(refData != UIntPtr.Zero, "dwRefData must not be zero.");
            GCHandle handle = GCHandle.FromIntPtr(unchecked((nint)refData));
            Assert(handle.IsAllocated, "GCHandle must be allocated.");
            Assert(ReferenceEquals(handle.Target, expected), "GCHandle target must be the expected WindowMinSizeSubclass instance.");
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

        private sealed class FakeWindowSubclassApi : WindowMinSizeSubclass.IWindowSubclassApi
        {
            private readonly Dictionary<IntPtr, SubclassRegistration> _registrations = new Dictionary<IntPtr, SubclassRegistration>();

            public bool SetResult { get; set; } = true;
            public bool RemoveResult { get; set; } = true;
            public IntPtr DefProcReturn { get; set; } = IntPtr.Zero;

            public int SetCalls { get; private set; }
            public int RemoveCalls { get; private set; }
            public int DefProcCalls { get; private set; }

            public bool HasRegistration(IntPtr hwnd) => _registrations.ContainsKey(hwnd);
            public SubclassRegistration GetRegistration(IntPtr hwnd) => _registrations[hwnd];

            public bool SetWindowSubclass(
                IntPtr hWnd,
                delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass,
                UIntPtr uIdSubclass,
                UIntPtr dwRefData)
            {
                SetCalls++;
                if (!SetResult)
                    return false;

                _registrations[hWnd] = new SubclassRegistration(pfnSubclass, uIdSubclass, dwRefData);
                return true;
            }

            public bool RemoveWindowSubclass(
                IntPtr hWnd,
                delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass,
                UIntPtr uIdSubclass)
            {
                RemoveCalls++;
                if (!RemoveResult)
                    return false;

                return _registrations.Remove(hWnd);
            }

            public IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam)
            {
                DefProcCalls++;
                return DefProcReturn;
            }
        }
    }
}
