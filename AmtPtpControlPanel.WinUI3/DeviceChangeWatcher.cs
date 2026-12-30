using System;
using System.Runtime.InteropServices;

namespace AmtPtpControlPanel.WinUI3
{
    /// <summary>
    /// Subclasses a window to listen for WM_DEVICECHANGE arrival/removal notifications
    /// so the Control Panel can refresh device status immediately on USB or Bluetooth changes.
    /// </summary>
    public sealed class DeviceChangeWatcher : IDisposable
    {
        public event Action? DeviceChanged;

        private const uint WM_DEVICECHANGE = 0x0219;
        private const int DBT_DEVNODES_CHANGED = 0x0007;
        private const int DBT_DEVICEARRIVAL = 0x8000;
        private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;

        private const uint DBT_DEVTYP_DEVICEINTERFACE = 0x00000005;
        private const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;
        private const uint DEVICE_NOTIFY_ALL_INTERFACE_CLASSES = 0x00000004;

        // Distinct from TouchpadReader's SubclassId (0x4D543250 "MT2P").
        private static readonly UIntPtr SubclassId = (UIntPtr)0x4D543244; // "MT2D"

        private SubclassProc? _subclassProc;
        private IntPtr _hwnd;
        private IntPtr _notificationHandle;

        public bool IsRunning => _hwnd != IntPtr.Zero;

        public bool Start(IntPtr hwnd)
        {
            if (IsRunning || hwnd == IntPtr.Zero)
                return IsRunning;

            _subclassProc = WndProc;
            if (!SetWindowSubclass(hwnd, _subclassProc, SubclassId, UIntPtr.Zero))
            {
                _subclassProc = null;
                return false;
            }

            _hwnd = hwnd;

            DEV_BROADCAST_DEVICEINTERFACE filter = new DEV_BROADCAST_DEVICEINTERFACE
            {
                dbcc_size = Marshal.SizeOf<DEV_BROADCAST_DEVICEINTERFACE>(),
                dbcc_devicetype = DBT_DEVTYP_DEVICEINTERFACE
            };

            IntPtr buffer = Marshal.AllocHGlobal(filter.dbcc_size);
            try
            {
                Marshal.StructureToPtr(filter, buffer, false);
                _notificationHandle = RegisterDeviceNotification(
                    hwnd,
                    buffer,
                    DEVICE_NOTIFY_WINDOW_HANDLE | DEVICE_NOTIFY_ALL_INTERFACE_CLASSES);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            return true;
        }

        public void Stop()
        {
            if (!IsRunning)
                return;

            if (_notificationHandle != IntPtr.Zero)
            {
                UnregisterDeviceNotification(_notificationHandle);
                _notificationHandle = IntPtr.Zero;
            }

            if (_subclassProc != null)
            {
                RemoveWindowSubclass(_hwnd, _subclassProc, SubclassId);
                _subclassProc = null;
            }

            _hwnd = IntPtr.Zero;
        }

        public void Dispose()
        {
            Stop();
        }

        private IntPtr WndProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData)
        {
            if (uMsg == WM_DEVICECHANGE)
            {
                int eventType = wParam.ToInt32();
                if (eventType == DBT_DEVICEARRIVAL ||
                    eventType == DBT_DEVICEREMOVECOMPLETE ||
                    eventType == DBT_DEVNODES_CHANGED)
                {
                    try
                    {
                        DeviceChanged?.Invoke();
                    }
                    catch
                    {
                        // Never let listener errors break the window procedure.
                    }
                }
            }

            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEV_BROADCAST_DEVICEINTERFACE
        {
            public int dbcc_size;
            public uint dbcc_devicetype;
            public int dbcc_reserved;
            public Guid dbcc_classguid;
            public short dbcc_name;
        }

        private delegate IntPtr SubclassProc(
            IntPtr hWnd,
            uint uMsg,
            IntPtr wParam,
            IntPtr lParam,
            UIntPtr uIdSubclass,
            UIntPtr dwRefData);

        [DllImport("comctl32.dll", SetLastError = true)]
        private static extern bool SetWindowSubclass(
            IntPtr hWnd,
            SubclassProc pfnSubclass,
            UIntPtr uIdSubclass,
            UIntPtr dwRefData);

        [DllImport("comctl32.dll", SetLastError = true)]
        private static extern bool RemoveWindowSubclass(
            IntPtr hWnd,
            SubclassProc pfnSubclass,
            UIntPtr uIdSubclass);

        [DllImport("comctl32.dll")]
        private static extern IntPtr DefSubclassProc(
            IntPtr hWnd,
            uint uMsg,
            IntPtr wParam,
            IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr RegisterDeviceNotification(
            IntPtr hRecipient,
            IntPtr NotificationFilter,
            uint Flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterDeviceNotification(IntPtr Handle);
    }
}
