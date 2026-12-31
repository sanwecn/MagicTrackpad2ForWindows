using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AmtPtpControlPanel.WinUI3
{
    internal static class WindowSizing
    {
        public const uint DefaultDpi = 96;
        public const double DefaultWindowWidthDip = 1121;
        public const double DefaultWindowHeightDip = 774;
        public const double MinWindowWidthDip = 640;
        public const double MinWindowHeightDip = 480;

        public static double DpiToScale(uint dpi) =>
            (dpi > 0 ? dpi : DefaultDpi) / (double)DefaultDpi;

        public static (int Width, int Height) CalculateClampedPixelSize(
            double widthDip,
            double heightDip,
            double dpiScale,
            int workAreaWidth,
            int workAreaHeight)
        {
            double scale = dpiScale > 0 ? dpiScale : 1.0;
            int width = (int)Math.Round(widthDip * scale);
            int height = (int)Math.Round(heightDip * scale);

            if (workAreaWidth > 0)
                width = Math.Min(width, workAreaWidth);
            if (workAreaHeight > 0)
                height = Math.Min(height, workAreaHeight);

            return (Math.Max(1, width), Math.Max(1, height));
        }

        public static (int Width, int Height) CalculateClampedPixelSizeForDpi(
            double widthDip,
            double heightDip,
            uint dpi,
            int workAreaWidth,
            int workAreaHeight)
        {
            return CalculateClampedPixelSize(
                widthDip,
                heightDip,
                DpiToScale(dpi),
                workAreaWidth,
                workAreaHeight);
        }
    }

    internal sealed partial class WindowMinSizeSubclass : IDisposable
    {
        private const uint WM_GETMINMAXINFO = 0x0024;
        private const uint WM_NCDESTROY = 0x0082;
        private static readonly UIntPtr SubclassId = new UIntPtr(2);

        private readonly Func<IntPtr, (int Width, int Height)> _getMinSizePx;
        private readonly IWindowSubclassApi? _interop;
        private readonly object _subclassLock = new object();
        private readonly Dictionary<IntPtr, GCHandle> _subclassHandles = new Dictionary<IntPtr, GCHandle>();
        private IntPtr _hwnd;
        private bool _disposed;

        public WindowMinSizeSubclass(Func<IntPtr, (int Width, int Height)> getMinSizePx)
            : this(getMinSizePx, null)
        {
        }

        internal WindowMinSizeSubclass(
            Func<IntPtr, (int Width, int Height)> getMinSizePx,
            IWindowSubclassApi? interop)
        {
            _getMinSizePx = getMinSizePx ?? throw new ArgumentNullException(nameof(getMinSizePx));
            _interop = interop;
        }

        public bool IsInstalled => _hwnd != IntPtr.Zero;

        internal int ActiveSubclassHandleCount
        {
            get
            {
                lock (_subclassLock)
                    return _subclassHandles.Count;
            }
        }

        internal bool HasActiveSubclassHandle(IntPtr hwnd)
        {
            lock (_subclassLock)
                return _subclassHandles.TryGetValue(hwnd, out GCHandle handle) && handle.IsAllocated;
        }

        public bool Install(IntPtr hwnd)
        {
            if (_disposed || hwnd == IntPtr.Zero)
                return false;

            if (_hwnd == hwnd)
                return true;

            if (_hwnd != IntPtr.Zero)
                Uninstall();

            GCHandle handle;
            bool reused;
            lock (_subclassLock)
            {
                if (_subclassHandles.TryGetValue(hwnd, out handle))
                {
                    reused = true;
                }
                else
                {
                    handle = GCHandle.Alloc(this);
                    _subclassHandles[hwnd] = handle;
                    reused = false;
                }
            }

            bool subclassed;
            unsafe
            {
                subclassed = InvokeSetWindowSubclass(
                    hwnd,
                    &SubclassWndProc,
                    SubclassId,
                    unchecked((nuint)GCHandle.ToIntPtr(handle)));
            }

            if (!subclassed)
            {
                if (!reused)
                    ReleaseSubclassHandle(hwnd, handle);
                return false;
            }

            lock (_subclassLock)
            {
                if (!_subclassHandles.ContainsKey(hwnd))
                    return false;

                _hwnd = hwnd;
            }

            return true;
        }

        public bool Uninstall()
        {
            IntPtr hwnd = _hwnd;
            if (hwnd == IntPtr.Zero)
                return false;

            _hwnd = IntPtr.Zero;

            // Keep the handle valid if RemoveWindowSubclass fails; WM_NCDESTROY or a later removal will free it.
            return TryRemoveWindowSubclass(hwnd);
        }

        public void Dispose()
        {
            _disposed = true;
            Uninstall();

            // Retry removal for any windows whose earlier RemoveWindowSubclass failed.
            // Handles whose removal still fails remain allocated until WM_NCDESTROY.
            IntPtr[] remainingHwnds;
            lock (_subclassLock)
            {
                remainingHwnds = _subclassHandles.Count > 0
                    ? new List<IntPtr>(_subclassHandles.Keys).ToArray()
                    : Array.Empty<IntPtr>();
            }

            foreach (IntPtr hwnd in remainingHwnds)
                TryRemoveWindowSubclass(hwnd);
        }

        private bool IsActiveWindow(IntPtr hwnd) => !_disposed && _hwnd == hwnd && hwnd != IntPtr.Zero;

        private unsafe bool InvokeSetWindowSubclass(
            IntPtr hwnd,
            delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass,
            UIntPtr uIdSubclass,
            UIntPtr dwRefData)
        {
            return _interop != null
                ? _interop.SetWindowSubclass(hwnd, pfnSubclass, uIdSubclass, dwRefData)
                : SetWindowSubclass(hwnd, pfnSubclass, uIdSubclass, dwRefData);
        }

        private unsafe bool InvokeRemoveWindowSubclass(
            IntPtr hwnd,
            delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass,
            UIntPtr uIdSubclass)
        {
            return _interop != null
                ? _interop.RemoveWindowSubclass(hwnd, pfnSubclass, uIdSubclass)
                : RemoveWindowSubclass(hwnd, pfnSubclass, uIdSubclass);
        }

        private static IntPtr InvokeDefSubclassProc(
            IWindowSubclassApi? interop,
            IntPtr hWnd,
            uint uMsg,
            IntPtr wParam,
            IntPtr lParam)
        {
            return interop != null
                ? interop.DefSubclassProc(hWnd, uMsg, wParam, lParam)
                : DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        private bool TryRemoveWindowSubclass(IntPtr hwnd)
        {
            bool removed;
            unsafe
            {
                removed = InvokeRemoveWindowSubclass(hwnd, &SubclassWndProc, SubclassId);
            }

            if (removed)
                ReleaseSubclassHandle(hwnd);

            return removed;
        }

        private void ReleaseSubclassHandle(IntPtr hwnd, GCHandle? expectedHandle = null)
        {
            GCHandle handleToFree = default;
            lock (_subclassLock)
            {
                if (_subclassHandles.TryGetValue(hwnd, out GCHandle existing) &&
                    (expectedHandle == null || GCHandle.ToIntPtr(existing) == GCHandle.ToIntPtr(expectedHandle.Value)))
                {
                    _subclassHandles.Remove(hwnd);
                    handleToFree = existing;
                }
            }

            if (handleToFree.IsAllocated)
                handleToFree.Free();
        }

        private unsafe void ApplyMinTrackSize(IntPtr hwnd, IntPtr lParam)
        {
            (int minWidth, int minHeight) = _getMinSizePx(hwnd);
            MINMAXINFO* mmi = (MINMAXINFO*)lParam;
            mmi->ptMinTrackSize.X = minWidth;
            mmi->ptMinTrackSize.Y = minHeight;
        }

        private void HandleWindowDestroyed(IntPtr hwnd, UIntPtr uIdSubclass, GCHandle handle)
        {
            if (_hwnd == hwnd)
                _hwnd = IntPtr.Zero;

            unsafe
            {
                InvokeRemoveWindowSubclass(hwnd, &SubclassWndProc, uIdSubclass);
            }

            ReleaseSubclassHandle(hwnd, handle);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
        private static IntPtr SubclassWndProc(
            IntPtr hWnd,
            uint uMsg,
            IntPtr wParam,
            IntPtr lParam,
            UIntPtr uIdSubclass,
            UIntPtr dwRefData)
        {
            IWindowSubclassApi? interop = null;

            if (dwRefData != UIntPtr.Zero && (uMsg == WM_GETMINMAXINFO || uMsg == WM_NCDESTROY))
            {
                try
                {
                    GCHandle handle = GCHandle.FromIntPtr(unchecked((nint)dwRefData));
                    if (handle.Target is WindowMinSizeSubclass subclass)
                    {
                        interop = subclass._interop;

                        if (uMsg == WM_GETMINMAXINFO && lParam != IntPtr.Zero && subclass.IsActiveWindow(hWnd))
                        {
                            IntPtr result = InvokeDefSubclassProc(interop, hWnd, uMsg, wParam, lParam);
                            try
                            {
                                subclass.ApplyMinTrackSize(hWnd, lParam);
                                return IntPtr.Zero;
                            }
                            catch
                            {
                                return result;
                            }
                        }

                        if (uMsg == WM_NCDESTROY)
                        {
                            subclass.HandleWindowDestroyed(hWnd, uIdSubclass, handle);
                        }
                    }
                }
                catch
                {
                    // Never let an unhandled exception escape an unmanaged window procedure callback.
                }
            }

            return InvokeDefSubclassProc(interop, hWnd, uMsg, wParam, lParam);
        }

        internal unsafe interface IWindowSubclassApi
        {
            bool SetWindowSubclass(
                IntPtr hWnd,
                delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass,
                UIntPtr uIdSubclass,
                UIntPtr dwRefData);
            bool RemoveWindowSubclass(
                IntPtr hWnd,
                delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass,
                UIntPtr uIdSubclass);
            IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [LibraryImport("comctl32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool SetWindowSubclass(
            IntPtr hWnd,
            delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass,
            UIntPtr uIdSubclass,
            UIntPtr dwRefData);

        [LibraryImport("comctl32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool RemoveWindowSubclass(
            IntPtr hWnd,
            delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass,
            UIntPtr uIdSubclass);

        [LibraryImport("comctl32.dll")]
        private static partial IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);
    }
}
