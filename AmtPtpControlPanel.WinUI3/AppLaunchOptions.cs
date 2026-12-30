using System;

namespace AmtPtpControlPanel.WinUI3
{
    public enum AppLaunchMode
    {
        Normal,
        ElevatedApply,
        ElevatedSync,
    }

    public sealed class AppLaunchOptions
    {
        public AppLaunchMode Mode { get; init; } = AppLaunchMode.Normal;
        public bool StartMinimized { get; init; }
        public string? PayloadPath { get; init; }

        public static AppLaunchOptions Parse(string[]? args)
        {
            if (args == null || args.Length == 0)
                return new AppLaunchOptions();

            bool startMinimized = false;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--elevated-apply", StringComparison.OrdinalIgnoreCase))
                {
                    string? path = i + 1 < args.Length ? args[i + 1] : null;
                    return new AppLaunchOptions
                    {
                        Mode = AppLaunchMode.ElevatedApply,
                        PayloadPath = path,
                    };
                }

                if (string.Equals(arg, "--elevated-sync", StringComparison.OrdinalIgnoreCase))
                {
                    return new AppLaunchOptions
                    {
                        Mode = AppLaunchMode.ElevatedSync,
                    };
                }

                if (string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(arg, "/minimized", StringComparison.OrdinalIgnoreCase))
                {
                    startMinimized = true;
                }
            }

            return new AppLaunchOptions
            {
                Mode = AppLaunchMode.Normal,
                StartMinimized = startMinimized,
            };
        }
    }
}
