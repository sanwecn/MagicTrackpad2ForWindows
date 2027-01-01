using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AmtPtpControlPanel.WinUI3
{
    /// <summary>
    /// Subclasses a window to listen for WM_DEVICECHANGE arrival/removal notifications
    /// and WM_POWERBROADCAST system wake notifications so the Control Panel can refresh
    /// device status immediately on USB, Bluetooth, or sleep/resume transitions.
    /// </summary>
    public sealed partial class DeviceChangeWatcher : IDisposable
    {
        public event Action? DeviceChanged;

        internal const uint WM_NCDESTROY = 0x0082;
        internal const uint WM_POWERBROADCAST = 0x0218;
        internal const uint WM_DEVICECHANGE = 0x0219;
        internal const int DBT_DEVNODES_CHANGED = 0x0007;
        internal const int DBT_DEVICEARRIVAL = 0x8000;
        internal const int DBT_DEVICEREMOVECOMPLETE = 0x8004;
        internal const int PBT_APMRESUMESUSPEND = 0x0007;
        internal const int PBT_APMRESUMEAUTOMATIC = 0x0012;

        private const uint DBT_DEVTYP_DEVICEINTERFACE = 0x00000005;
        private const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;
        private const uint DEVICE_NOTIFY_ALL_INTERFACE_CLASSES = 0x00000004;

        // Distinct from TouchpadReader's SubclassId (0x4D543250 "MT2P").
        private static readonly UIntPtr SubclassId = (UIntPtr)0x4D543244; // "MT2D"

        private readonly object _subclassLock = new object();
        private readonly Dictionary<IntPtr, GCHandle> _subclassHandles = new Dictionary<IntPtr, GCHandle>();
        private IntPtr _hwnd;
        private IntPtr _notificationHandle;
        private bool _disposed;

        public bool IsRunning => _hwnd != IntPtr.Zero;

        public bool Start(IntPtr hwnd)
        {
            if (_disposed || hwnd == IntPtr.Zero)
                return false;

            if (IsRunning)
                return true;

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
                subclassed = SetWindowSubclass(hwnd, &SubclassWndProc, SubclassId, unchecked((nuint)GCHandle.ToIntPtr(handle)));
            }

            if (!subclassed)
            {
                if (!reused)
                    ReleaseSubclassHandle(hwnd, handle);
                return false;
            }

            _hwnd = hwnd;

            DEV_BROADCAST_DEVICEINTERFACE filter = new DEV_BROADCAST_DEVICEINTERFACE
            {
                dbcc_size = Marshal.SizeOf<DEV_BROADCAST_DEVICEINTERFACE>(),
                dbcc_devicetype = DBT_DEVTYP_DEVICEINTERFACE
            };

            unsafe
            {
                _notificationHandle = RegisterDeviceNotification(
                    hwnd,
                    (IntPtr)(&filter),
                    DEVICE_NOTIFY_WINDOW_HANDLE | DEVICE_NOTIFY_ALL_INTERFACE_CLASSES);
            }

            return true;
        }

        public void Stop()
        {
            IntPtr hwnd = _hwnd;
            if (hwnd == IntPtr.Zero)
                return;

            if (_notificationHandle != IntPtr.Zero)
            {
                UnregisterDeviceNotification(_notificationHandle);
                _notificationHandle = IntPtr.Zero;
            }

            _hwnd = IntPtr.Zero;

            // Keep the handle valid if RemoveWindowSubclass fails; WM_NCDESTROY or a later removal will free it.
            TryRemoveWindowSubclass(hwnd);
        }

        public void Dispose()
        {
            _disposed = true;
            Stop();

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

        private bool TryRemoveWindowSubclass(IntPtr hwnd)
        {
            bool removed;
            unsafe
            {
                removed = RemoveWindowSubclass(hwnd, &SubclassWndProc, SubclassId);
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

        private void HandleWindowDestroyed(IntPtr hwnd, UIntPtr uIdSubclass, GCHandle handle)
        {
            if (_hwnd == hwnd)
            {
                if (_notificationHandle != IntPtr.Zero)
                {
                    UnregisterDeviceNotification(_notificationHandle);
                    _notificationHandle = IntPtr.Zero;
                }

                _hwnd = IntPtr.Zero;
            }

            unsafe
            {
                RemoveWindowSubclass(hwnd, &SubclassWndProc, uIdSubclass);
            }

            ReleaseSubclassHandle(hwnd, handle);
        }

        internal static bool IsPowerResumeEvent(IntPtr wParam)
        {
            nuint eventType = unchecked((nuint)wParam);
            return eventType == (nuint)PBT_APMRESUMESUSPEND ||
                   eventType == (nuint)PBT_APMRESUMEAUTOMATIC;
        }

        internal static bool ShouldTriggerDeviceChanged(uint uMsg, IntPtr wParam)
        {
            if (uMsg == WM_DEVICECHANGE)
            {
                nuint eventType = unchecked((nuint)wParam);
                return eventType == (nuint)DBT_DEVICEARRIVAL ||
                       eventType == (nuint)DBT_DEVICEREMOVECOMPLETE ||
                       eventType == (nuint)DBT_DEVNODES_CHANGED;
            }

            if (uMsg == WM_POWERBROADCAST)
                return IsPowerResumeEvent(wParam);

            return false;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
        private static IntPtr SubclassWndProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData)
        {
            if (dwRefData != UIntPtr.Zero &&
                (uMsg == WM_DEVICECHANGE || uMsg == WM_POWERBROADCAST || uMsg == WM_NCDESTROY))
            {
                try
                {
                    GCHandle handle = GCHandle.FromIntPtr(unchecked((nint)dwRefData));
                    if (handle.Target is DeviceChangeWatcher watcher)
                    {
                        if (uMsg == WM_NCDESTROY)
                        {
                            watcher.HandleWindowDestroyed(hWnd, uIdSubclass, handle);
                        }
                        else if (watcher.IsActiveWindow(hWnd) && ShouldTriggerDeviceChanged(uMsg, wParam))
                        {
                            watcher.DeviceChanged?.Invoke();
                        }
                    }
                }
                catch
                {
                    // Never let listener or teardown errors break the window procedure.
                }
            }

            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DEV_BROADCAST_DEVICEINTERFACE
        {
            public int dbcc_size;
            public uint dbcc_devicetype;
            public int dbcc_reserved;
            public Guid dbcc_classguid;
            public ushort dbcc_name;
        }

        [LibraryImport("comctl32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool SetWindowSubclass(
            IntPtr hWnd,
            delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass,
            UIntPtr uIdSubclass,
            UIntPtr dwRefData);

        [LibraryImport("comctl32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool RemoveWindowSubclass(
            IntPtr hWnd,
            delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, UIntPtr, UIntPtr, IntPtr> pfnSubclass,
            UIntPtr uIdSubclass);

        [LibraryImport("comctl32.dll")]
        private static partial IntPtr DefSubclassProc(
            IntPtr hWnd,
            uint uMsg,
            IntPtr wParam,
            IntPtr lParam);

        [LibraryImport("user32.dll", EntryPoint = "RegisterDeviceNotificationW", SetLastError = true)]
        private static partial IntPtr RegisterDeviceNotification(
            IntPtr hRecipient,
            IntPtr NotificationFilter,
            uint Flags);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool UnregisterDeviceNotification(IntPtr Handle);
    }
}
