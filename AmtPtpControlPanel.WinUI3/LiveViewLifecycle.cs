using System;

namespace AmtPtpControlPanel.WinUI3
{
    internal interface ILiveViewController
    {
        bool IsRunning { get; }
        bool Start(IntPtr hwnd);
        void Stop();
    }

    internal static class LiveViewLifecycle
    {
        public static void SyncState(
            ILiveViewController liveView,
            bool shouldRun,
            Func<IntPtr> getWindowHandle)
        {
            if (shouldRun)
            {
                if (!liveView.IsRunning)
                    liveView.Start(getWindowHandle());
            }
            else if (liveView.IsRunning)
            {
                liveView.Stop();
            }
        }

        public static void HandleActivated(
            ILiveViewController liveView,
            bool isActivated,
            Func<bool> shouldRun,
            Func<IntPtr> getWindowHandle)
        {
            if (isActivated && !liveView.IsRunning)
                SyncState(liveView, shouldRun(), getWindowHandle);
        }
    }
}
