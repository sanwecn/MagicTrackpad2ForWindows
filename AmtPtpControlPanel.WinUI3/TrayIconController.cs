using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AmtPtpControlPanel.WinUI3
{
    internal readonly record struct TrayMenuContent(
        string StatusHeader,
        string OpenText,
        string RefreshText,
        string ExitText);

    /// <summary>
    /// Lightweight native Win32 system tray controller using Shell_NotifyIconW,
    /// TrackPopupMenuEx, and SetWindowSubclass (zero WinForms or third-party dependencies).
    /// Supports automatic icon restoration on Explorer restarts (TaskbarCreated) and
    /// single-instance activation messages.
    /// </summary>
    internal sealed partial class TrayIconController : IDisposable
    {
        public event Action? OpenRequested;
        public event Action? RefreshRequested;
        public event Action? ExitRequested;

        private const uint WM_NULL = 0x0000;
        private const uint WM_CONTEXTMENU = 0x007B;
        private const uint WM_NCDESTROY = 0x0082;
        private const uint WM_LBUTTONDBLCLK = 0x0203;
        private const uint WM_RBUTTONUP = 0x0205;
        private const uint WM_TRAYICON = 0x8101; // WM_APP + 0x101

        private const uint TrayIconId = 1;
        private const uint NIF_MESSAGE = 0x00000001;
        private const uint NIF_ICON = 0x00000002;
        private const uint NIF_TIP = 0x00000004;

        private const uint NIM_ADD = 0x00000000;
        private const uint NIM_MODIFY = 0x00000001;
        private const uint NIM_DELETE = 0x00000002;

        private const uint MF_STRING = 0x00000000;
        private const uint MF_GRAYED = 0x00000001;
        private const uint MF_DISABLED = 0x00000002;
        private const uint MF_SEPARATOR = 0x00000800;

        private const uint TPM_RIGHTBUTTON = 0x0002;
        private const uint TPM_RETURNCMD = 0x0100;

        private const uint IMAGE_ICON = 1;
        private const uint LR_DEFAULTSIZE = 0x00000040;
        private const uint LR_SHARED = 0x00008000;
        private static readonly IntPtr IDI_APPLICATION = new IntPtr(32512);

        private const uint CmdOpen = 1001;
        private const uint CmdRefresh = 1002;
        private const uint CmdExit = 1003;

        // Distinct from TouchpadReader ("MT2P"), DeviceChangeWatcher ("MT2D"), and WindowMinSizeSubclass (2).
        private static readonly UIntPtr SubclassId = (UIntPtr)0x4D543254; // "MT2T"

        private readonly object _subclassLock = new object();
        private readonly Dictionary<IntPtr, GCHandle> _subclassHandles = new Dictionary<IntPtr, GCHandle>();

        private IntPtr _hwnd;
        private IntPtr _hIcon;
        private uint _taskbarCreatedMsg;
        private uint _activateWindowMsg;
        private bool _iconAdded;
        private bool _disposed;
        private bool _menuOpen;
        private string _tooltip = "Magic Trackpad 2";
        private Func<TrayMenuContent>? _menuContentProvider;
        private Action<Action>? _dispatchToUi;

        public bool IsActive => !_disposed && _hwnd != IntPtr.Zero && _iconAdded;

        public bool Install(
            IntPtr hwnd,
            string initialTooltip,
            Func<TrayMenuContent> menuContentProvider,
            Action<Action> dispatchToUi)
        {
            if (_disposed || hwnd == IntPtr.Zero)
                return false;

            if (_hwnd == hwnd)
            {
                UpdateTooltip(initialTooltip);
                return _iconAdded;
            }

            if (_hwnd != IntPtr.Zero)
                Uninstall();

            _menuContentProvider = menuContentProvider ?? throw new ArgumentNullException(nameof(menuContentProvider));
            _dispatchToUi = dispatchToUi ?? throw new ArgumentNullException(nameof(dispatchToUi));
            _tooltip = TrayTooltipFormatter.TruncateForNotifyIcon(initialTooltip);
            _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
            _activateWindowMsg = RegisterWindowMessageW(SingleInstanceCoordinator.ActivateMessageName);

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
                subclassed = SetWindowSubclass(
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

            _hwnd = hwnd;
            _hIcon = LoadAppIcon();
            return TryAddIcon();
        }

        public void UpdateTooltip(string tooltip)
        {
            _tooltip = TrayTooltipFormatter.TruncateForNotifyIcon(tooltip);
            if (_disposed || _hwnd == IntPtr.Zero)
                return;

            if (!_iconAdded)
            {
                TryAddIcon();
                return;
            }

            TryModifyTooltip();
        }

        public void Uninstall()
        {
            IntPtr hwnd = _hwnd;
            if (hwnd == IntPtr.Zero)
                return;

            RemoveIcon(hwnd);
            _hwnd = IntPtr.Zero;
            TryRemoveWindowSubclass(hwnd);
        }

        public void Dispose()
        {
            _disposed = true;
            Uninstall();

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

        private static IntPtr LoadAppIcon()
        {
            try
            {
                IntPtr hModule = GetModuleHandleW(null);
                if (hModule != IntPtr.Zero)
                {
                    IntPtr hIcon = LoadImageW(
                        hModule,
                        IDI_APPLICATION,
                        IMAGE_ICON,
                        0,
                        0,
                        LR_DEFAULTSIZE | LR_SHARED);
                    if (hIcon != IntPtr.Zero)
                        return hIcon;
                }
            }
            catch
            {
                // Fall back to default OS application icon below.
            }

            return LoadImageW(
                IntPtr.Zero,
                IDI_APPLICATION,
                IMAGE_ICON,
                0,
                0,
                LR_DEFAULTSIZE | LR_SHARED);
        }

        private unsafe bool TryAddIcon()
        {
            if (_disposed || _hwnd == IntPtr.Zero)
                return false;

            NOTIFYICONDATAW data = CreateNotifyIconData(_hwnd, NIF_MESSAGE | NIF_ICON | NIF_TIP);
            _iconAdded = Shell_NotifyIconW(NIM_ADD, ref data);
            return _iconAdded;
        }

        private unsafe void TryModifyTooltip()
        {
            if (_disposed || _hwnd == IntPtr.Zero || !_iconAdded)
                return;

            NOTIFYICONDATAW data = CreateNotifyIconData(_hwnd, NIF_TIP);
            if (!Shell_NotifyIconW(NIM_MODIFY, ref data))
            {
                // Icon may have been dropped if Explorer restarted before TaskbarCreated arrived.
                _iconAdded = false;
                TryAddIcon();
            }
        }

        private unsafe void RemoveIcon(IntPtr hwnd)
        {
            if (!_iconAdded || hwnd == IntPtr.Zero)
                return;

            NOTIFYICONDATAW data = new NOTIFYICONDATAW
            {
                cbSize = (uint)sizeof(NOTIFYICONDATAW),
                hWnd = hwnd,
                uID = TrayIconId
            };
            Shell_NotifyIconW(NIM_DELETE, ref data);
            _iconAdded = false;
        }

        private unsafe NOTIFYICONDATAW CreateNotifyIconData(IntPtr hwnd, uint flags)
        {
            NOTIFYICONDATAW data = new NOTIFYICONDATAW
            {
                cbSize = (uint)sizeof(NOTIFYICONDATAW),
                hWnd = hwnd,
                uID = TrayIconId,
                uFlags = flags,
                uCallbackMessage = WM_TRAYICON,
                hIcon = _hIcon
            };

            if ((flags & NIF_TIP) != 0)
            {
                string tip = TrayTooltipFormatter.TruncateForNotifyIcon(_tooltip);
                int len = Math.Min(tip.Length, TrayTooltipFormatter.MaxTooltipLength);
                for (int i = 0; i < len; i++)
                    data.szTip[i] = tip[i];
                data.szTip[len] = '\0';
            }

            return data;
        }

        private void ShowContextMenu()
        {
            if (_disposed || _hwnd == IntPtr.Zero || _menuOpen)
                return;

            Func<TrayMenuContent>? provider = _menuContentProvider;
            if (provider == null)
                return;

            _menuOpen = true;
            IntPtr hMenu = IntPtr.Zero;
            try
            {
                TrayMenuContent content = provider();
                hMenu = CreatePopupMenu();
                if (hMenu == IntPtr.Zero)
                    return;

                AppendMenuW(hMenu, MF_STRING | MF_GRAYED | MF_DISABLED, UIntPtr.Zero, content.StatusHeader);
                AppendMenuW(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
                AppendMenuW(hMenu, MF_STRING, (UIntPtr)CmdOpen, content.OpenText);
                AppendMenuW(hMenu, MF_STRING, (UIntPtr)CmdRefresh, content.RefreshText);
                AppendMenuW(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
                AppendMenuW(hMenu, MF_STRING, (UIntPtr)CmdExit, content.ExitText);

                GetCursorPos(out POINT pt);
                SetForegroundWindow(_hwnd);

                uint selected = TrackPopupMenuEx(
                    hMenu,
                    TPM_RIGHTBUTTON | TPM_RETURNCMD,
                    pt.X,
                    pt.Y,
                    _hwnd,
                    IntPtr.Zero);

                // Per Win32 shell tray icon guidelines, post WM_NULL after TrackPopupMenuEx
                // so the menu dismisses cleanly on subsequent clicks.
                PostMessageW(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);

                switch (selected)
                {
                    case CmdOpen:
                        OpenRequested?.Invoke();
                        break;
                    case CmdRefresh:
                        RefreshRequested?.Invoke();
                        break;
                    case CmdExit:
                        ExitRequested?.Invoke();
                        break;
                }
            }
            finally
            {
                if (hMenu != IntPtr.Zero)
                    DestroyMenu(hMenu);
                _menuOpen = false;
            }
        }

        private void DispatchUi(Action action)
        {
            Action<Action>? dispatcher = _dispatchToUi;
            if (dispatcher != null)
            {
                dispatcher(action);
            }
            else
            {
                action();
            }
        }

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
                RemoveIcon(hwnd);
                _hwnd = IntPtr.Zero;
            }

            unsafe
            {
                RemoveWindowSubclass(hwnd, &SubclassWndProc, uIdSubclass);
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
            if (dwRefData != UIntPtr.Zero)
            {
                try
                {
                    GCHandle handle = GCHandle.FromIntPtr(unchecked((nint)dwRefData));
                    if (handle.Target is TrayIconController controller)
                    {
                        if (uMsg == WM_NCDESTROY)
                        {
                            controller.HandleWindowDestroyed(hWnd, uIdSubclass, handle);
                        }
                        else if (controller.IsActiveWindow(hWnd))
                        {
                            if (uMsg == WM_TRAYICON)
                            {
                                uint mouseMsg = unchecked((uint)(lParam.ToInt64() & 0xFFFF));
                                if (mouseMsg == WM_LBUTTONDBLCLK)
                                {
                                    controller.DispatchUi(() => controller.OpenRequested?.Invoke());
                                    return IntPtr.Zero;
                                }

                                if (mouseMsg == WM_RBUTTONUP || mouseMsg == WM_CONTEXTMENU)
                                {
                                    controller.DispatchUi(controller.ShowContextMenu);
                                    return IntPtr.Zero;
                                }
                            }
                            else if (controller._taskbarCreatedMsg != 0 && uMsg == controller._taskbarCreatedMsg)
                            {
                                controller._iconAdded = false;
                                controller.TryAddIcon();
                            }
                            else if (controller._activateWindowMsg != 0 && uMsg == controller._activateWindowMsg)
                            {
                                controller.DispatchUi(() => controller.OpenRequested?.Invoke());
                                return IntPtr.Zero;
                            }
                        }
                    }
                }
                catch
                {
                    // Never allow managed exceptions to escape an unmanaged window procedure.
                }
            }

            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private unsafe struct NOTIFYICONDATAW
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            public fixed char szTip[128];
            public uint dwState;
            public uint dwStateMask;
            public fixed char szInfo[256];
            public uint uTimeoutOrVersion;
            public fixed char szInfoTitle[64];
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetModuleHandleW(string? lpModuleName);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr LoadImageW(
            IntPtr hInst,
            IntPtr lpszName,
            uint uType,
            int cxDesired,
            int cyDesired,
            uint fuLoad);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern uint RegisterWindowMessageW(string lpString);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern uint TrackPopupMenuEx(
            IntPtr hMenu,
            uint uFlags,
            int x,
            int y,
            IntPtr hwnd,
            IntPtr lptpm);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyMenu(IntPtr hMenu);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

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
    }
}
