using System;
using System.Runtime.InteropServices;

namespace AmtPtpControlPanel.WinUI3
{
    /// <summary>
    /// Manages the Windows system tray icon (Shell_NotifyIconW), localized Win32 context menu,
    /// Explorer restart recovery (TaskbarCreated), and system resume notifications (WM_POWERBROADCAST).
    /// </summary>
    public sealed class TrayIconManager : IDisposable
    {
        private const uint WM_NULL = 0x0000;
        private const uint WM_APP = 0x8000;
        private const uint WM_TRAYICON = WM_APP + 1;
        private const uint WM_LBUTTONUP = 0x0202;
        private const uint WM_LBUTTONDBLCLK = 0x0203;
        private const uint WM_RBUTTONUP = 0x0205;
        private const uint WM_POWERBROADCAST = 0x0218;
        private const uint PBT_APMRESUMESUSPEND = 0x0007;
        private const uint PBT_APMRESUMEAUTOMATIC = 0x0012;

        private const uint NIM_ADD = 0x00000000;
        private const uint NIM_MODIFY = 0x00000001;
        private const uint NIM_DELETE = 0x00000002;

        private const uint NIF_MESSAGE = 0x00000001;
        private const uint NIF_ICON = 0x00000002;
        private const uint NIF_TIP = 0x00000004;

        private const uint IMAGE_ICON = 1;
        private const uint LR_LOADFROMFILE = 0x00000010;
        private const uint LR_DEFAULTSIZE = 0x00000040;

        private const uint MF_STRING = 0x00000000;
        private const uint MF_SEPARATOR = 0x00000800;
        private const uint TPM_RIGHTBUTTON = 0x0002;
        private const uint TPM_RETURNCMD = 0x0100;
        private const uint TPM_NONOTIFY = 0x0080;

        private const uint MenuIdOpen = 1001;
        private const uint MenuIdRefresh = 1002;
        private const uint MenuIdExit = 1003;

        private static readonly UIntPtr SubclassId = (UIntPtr)0x4D543254; // "MT2T"

        private readonly IntPtr _hwnd;
        private readonly uint _taskbarCreatedMsg;
        private SubclassProc? _subclassProc;
        private IntPtr _hIcon;
        private bool _iconAdded;
        private bool _disposed;
        private string _tooltip = "Magic Trackpad 2 Control Panel";

        public event Action? OpenRequested;
        public event Action? RefreshBatteryRequested;
        public event Action? ExitRequested;
        public event Action? SystemResumed;

        public TrayIconManager(IntPtr hwnd, string? iconPath)
        {
            _hwnd = hwnd;
            _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

            if (!string.IsNullOrEmpty(iconPath))
            {
                _hIcon = LoadImageW(IntPtr.Zero, iconPath, IMAGE_ICON, 0, 0, LR_LOADFROMFILE | LR_DEFAULTSIZE);
            }

            _subclassProc = WndProc;
            if (!SetWindowSubclass(_hwnd, _subclassProc, SubclassId, UIntPtr.Zero))
            {
                _subclassProc = null;
            }

            AddIcon();
        }

        public void UpdateTooltip(string tooltip)
        {
            if (_disposed)
                return;

            _tooltip = tooltip.Length > TrayTooltipFormatter.MaxLength
                ? tooltip.Substring(0, TrayTooltipFormatter.MaxLength - 1) + "\u2026"
                : tooltip;

            if (!_iconAdded)
            {
                AddIcon();
                return;
            }

            NOTIFYICONDATAW data = CreateNotifyIconData();
            data.uFlags = NIF_TIP;
            Shell_NotifyIconW(NIM_MODIFY, ref data);
        }

        private void AddIcon()
        {
            NOTIFYICONDATAW data = CreateNotifyIconData();
            data.uFlags = NIF_MESSAGE | NIF_TIP | (_hIcon != IntPtr.Zero ? NIF_ICON : 0);
            _iconAdded = Shell_NotifyIconW(NIM_ADD, ref data);
        }

        private NOTIFYICONDATAW CreateNotifyIconData()
        {
            return new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = 1,
                uCallbackMessage = WM_TRAYICON,
                hIcon = _hIcon,
                szTip = _tooltip,
                szInfo = string.Empty,
                szInfoTitle = string.Empty,
            };
        }

        private IntPtr WndProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData)
        {
            if (uMsg == WM_TRAYICON)
            {
                uint mouseMsg = (uint)((long)lParam & 0xFFFF);
                if (mouseMsg == WM_LBUTTONUP || mouseMsg == WM_LBUTTONDBLCLK)
                {
                    OpenRequested?.Invoke();
                    return IntPtr.Zero;
                }
                if (mouseMsg == WM_RBUTTONUP)
                {
                    ShowContextMenu();
                    return IntPtr.Zero;
                }
            }
            else if (_taskbarCreatedMsg != 0 && uMsg == _taskbarCreatedMsg)
            {
                // Explorer restarted; re-register the tray icon.
                _iconAdded = false;
                AddIcon();
            }
            else if (uMsg == WM_POWERBROADCAST)
            {
                uint powerEvent = (uint)((long)wParam & 0xFFFF);
                if (powerEvent == PBT_APMRESUMEAUTOMATIC || powerEvent == PBT_APMRESUMESUSPEND)
                {
                    SystemResumed?.Invoke();
                }
            }

            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        private void ShowContextMenu()
        {
            IntPtr hMenu = CreatePopupMenu();
            if (hMenu == IntPtr.Zero)
                return;

            try
            {
                string openText = LocalizationManager.GetString("Tray.Open", "Open");
                string refreshText = LocalizationManager.GetString("Tray.RefreshBattery", "Refresh Battery");
                string exitText = LocalizationManager.GetString("Tray.Exit", "Exit");

                AppendMenuW(hMenu, MF_STRING, (UIntPtr)MenuIdOpen, openText);
                AppendMenuW(hMenu, MF_STRING, (UIntPtr)MenuIdRefresh, refreshText);
                AppendMenuW(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
                AppendMenuW(hMenu, MF_STRING, (UIntPtr)MenuIdExit, exitText);

                GetCursorPos(out POINT pt);
                SetForegroundWindow(_hwnd);

                uint cmd = TrackPopupMenuEx(
                    hMenu,
                    TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY,
                    pt.X,
                    pt.Y,
                    _hwnd,
                    IntPtr.Zero);

                PostMessageW(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);

                switch (cmd)
                {
                    case MenuIdOpen:
                        OpenRequested?.Invoke();
                        break;
                    case MenuIdRefresh:
                        RefreshBatteryRequested?.Invoke();
                        break;
                    case MenuIdExit:
                        ExitRequested?.Invoke();
                        break;
                }
            }
            finally
            {
                DestroyMenu(hMenu);
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            if (_iconAdded)
            {
                NOTIFYICONDATAW data = CreateNotifyIconData();
                Shell_NotifyIconW(NIM_DELETE, ref data);
                _iconAdded = false;
            }

            if (_subclassProc != null)
            {
                RemoveWindowSubclass(_hwnd, _subclassProc, SubclassId);
                _subclassProc = null;
            }

            if (_hIcon != IntPtr.Zero)
            {
                DestroyIcon(_hIcon);
                _hIcon = IntPtr.Zero;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATAW
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szInfo;
            public uint uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        private delegate IntPtr SubclassProc(
            IntPtr hWnd,
            uint uMsg,
            IntPtr wParam,
            IntPtr lParam,
            UIntPtr uIdSubclass,
            UIntPtr dwRefData);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessageW(string lpString);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadImageW(
            IntPtr hInst,
            string lpszName,
            uint uType,
            int cxDesired,
            int cyDesired,
            uint fuLoad);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll")]
        private static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

        [DllImport("user32.dll")]
        private static extern uint TrackPopupMenuEx(
            IntPtr hMenu,
            uint uFlags,
            int x,
            int y,
            IntPtr hwnd,
            IntPtr lptpm);

        [DllImport("user32.dll")]
        private static extern bool DestroyMenu(IntPtr hMenu);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("comctl32.dll")]
        private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData);

        [DllImport("comctl32.dll")]
        private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

        [DllImport("comctl32.dll")]
        private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);
    }
}
