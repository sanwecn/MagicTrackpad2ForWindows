using System;

namespace AmtPtpControlPanel.WinUI3
{
    public enum AppLaunchMode
    {
        Normal,
        ElevatedApply,
    }

    public sealed class AppLaunchOptions
    {
        public const string ApplySettingsFlag = "--apply-settings";
        public const string LegacyApplySettingsFlag = "--elevated-apply";

        public AppLaunchMode Mode { get; init; } = AppLaunchMode.Normal;
        public string? PayloadPath { get; init; }

        public static AppLaunchOptions Parse(string[]? args)
        {
            if (args == null || args.Length == 0)
                return new AppLaunchOptions();

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, ApplySettingsFlag, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(arg, LegacyApplySettingsFlag, StringComparison.OrdinalIgnoreCase))
                {
                    string? path = i + 1 < args.Length ? args[i + 1] : null;
                    return new AppLaunchOptions
                    {
                        Mode = AppLaunchMode.ElevatedApply,
                        PayloadPath = path,
                    };
                }
            }

            return new AppLaunchOptions
            {
                Mode = AppLaunchMode.Normal,
            };
        }
    }
}
