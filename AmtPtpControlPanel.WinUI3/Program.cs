using System;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using WinRT;

namespace AmtPtpControlPanel.WinUI3
{
    public static class Program
    {
        private const string SingleInstanceMutexName = @"Local\AmtPtpControlPanel.WinUI3.SingleInstance";
        private const string ActivateEventName = @"Local\AmtPtpControlPanel.WinUI3.ActivateEvent";

        [STAThread]
        public static int Main(string[] args)
        {
            AppLaunchOptions options = AppLaunchOptions.Parse(args);

            // Short-lived elevated worker modes run synchronously without initializing
            // WinUI 3 or contending with the user's single-instance tray companion.
            if (options.Mode == AppLaunchMode.ElevatedApply)
                return ElevationHelper.RunElevatedApplyWorker(options.PayloadPath);

            if (options.Mode == AppLaunchMode.ElevatedSync)
                return ElevationHelper.RunElevatedSyncWorker();

            using Mutex singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
            using EventWaitHandle activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);

            if (!createdNew)
            {
                // Another instance is already running in this user session.
                // Bring it to the foreground unless this launch asked to stay minimized.
                if (!options.StartMinimized)
                {
                    try
                    {
                        activateEvent.Set();
                    }
                    catch
                    {
                    }
                }

                return 0;
            }

            ComWrappersSupport.InitializeComWrappers();

            Application.Start(_ =>
            {
                DispatcherQueueSynchronizationContext context =
                    new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                _ = new App(options.StartMinimized, activateEvent);
            });

            return 0;
        }
    }
}
