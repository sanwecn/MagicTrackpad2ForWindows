using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace AmtPtpControlPanel.WinUI3
{
    /// <summary>
    /// Coordinates single-instance enforcement for non-elevated Control Panel launches
    /// via a per-session named Mutex and wakes the existing instance via a registered
    /// Win32 window message.
    /// </summary>
    internal sealed class SingleInstanceCoordinator : IDisposable
    {
        public const string MutexName = @"Local\AmtPtpControlPanel.WinUI3.SingleInstance";
        public const string ActivateMessageName = "AmtPtpControlPanel.WinUI3.ActivateWindow";

        private static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);

        private Mutex? _mutex;
        private bool _ownsMutex;

        public bool IsPrimaryInstance => _ownsMutex;

        public static SingleInstanceCoordinator TryAcquire()
        {
            SingleInstanceCoordinator coordinator = new SingleInstanceCoordinator();
            try
            {
                Mutex mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
                coordinator._mutex = mutex;
                coordinator._ownsMutex = createdNew;
                if (!createdNew)
                {
                    mutex.Dispose();
                    coordinator._mutex = null;
                }
            }
            catch
            {
                // If mutex creation fails unexpectedly, allow the app to launch normally.
                coordinator._ownsMutex = true;
            }

            return coordinator;
        }

        public static void SignalExistingInstanceToActivate()
        {
            try
            {
                uint activateMsg = RegisterWindowMessageW(ActivateMessageName);
                if (activateMsg != 0)
                {
                    PostMessageW(HWND_BROADCAST, activateMsg, IntPtr.Zero, IntPtr.Zero);
                }
            }
            catch
            {
                // Best-effort activation signal.
            }
        }

        public void Dispose()
        {
            Mutex? mutex = _mutex;
            _mutex = null;
            if (mutex == null)
                return;

            try
            {
                if (_ownsMutex)
                    mutex.ReleaseMutex();
            }
            catch
            {
                // Ignore release errors during shutdown.
            }
            finally
            {
                _ownsMutex = false;
                mutex.Dispose();
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern uint RegisterWindowMessageW(string lpString);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    }
}
