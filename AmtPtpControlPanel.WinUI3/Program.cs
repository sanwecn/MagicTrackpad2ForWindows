using System;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using WinRT;

namespace AmtPtpControlPanel.WinUI3
{
    public static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            AppLaunchOptions options = AppLaunchOptions.Parse(args);

            // Short-lived elevated worker modes run synchronously without initializing WinUI 3.
            if (options.Mode == AppLaunchMode.ElevatedApply)
                return ElevationHelper.RunElevatedApplyWorker(options.PayloadPath);

            if (options.Mode == AppLaunchMode.ElevatedSync)
                return ElevationHelper.RunElevatedSyncWorker();

            ComWrappersSupport.InitializeComWrappers();

            Application.Start(p =>
            {
                DispatcherQueueSynchronizationContext context =
                    new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                _ = new App();
            });

            return 0;
        }
    }
}
