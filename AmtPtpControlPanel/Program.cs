using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AmtPtpControlPanel
{
    static class Program
    {
        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        static int Main(string[] args)
        {
            int exitCode;
            if (ElevatedApplyHelper.TryRunFromArgs(args, out exitCode))
                return exitCode;

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            LocalizationManager.Initialize();
            Application.Run(new Main());
            return 0;
        }
    }
}
