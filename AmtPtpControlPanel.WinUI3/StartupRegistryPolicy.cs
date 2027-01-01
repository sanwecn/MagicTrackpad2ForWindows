using System;
using System.Diagnostics;
using Microsoft.Win32;

namespace AmtPtpControlPanel.WinUI3
{
    public interface IStartupRegistryStore
    {
        string? ReadRunValue(string valueName);
        void WriteRunValue(string valueName, string command);
        void DeleteRunValue(string valueName);
    }

    public sealed class WindowsStartupRegistryStore : IStartupRegistryStore
    {
        public string? ReadRunValue(string valueName)
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(StartupRegistryPolicy.RunRegistryPath, writable: false);
            return key?.GetValue(valueName) as string;
        }

        public void WriteRunValue(string valueName, string command)
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(StartupRegistryPolicy.RunRegistryPath, writable: true);
            key.SetValue(valueName, command, RegistryValueKind.String);
        }

        public void DeleteRunValue(string valueName)
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(StartupRegistryPolicy.RunRegistryPath, writable: true);
            if (key == null)
                return;

            key.DeleteValue(valueName, throwOnMissingValue: false);
        }
    }

    public readonly record struct StartupRegistryResult(bool Succeeded, string? ErrorMessage)
    {
        public static StartupRegistryResult Success() => new StartupRegistryResult(true, null);

        public static StartupRegistryResult Failure(string errorMessage) =>
            new StartupRegistryResult(false, string.IsNullOrWhiteSpace(errorMessage) ? "Unknown registry error." : errorMessage);
    }

    /// <summary>
    /// Pure policy helpers for silent startup CLI parsing and HKCU Run command formatting.
    /// </summary>
    public static class StartupRegistryPolicy
    {
        public const string MinimizedArgument = "--minimized";
        public const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public const string RunValueName = "AmtPtpControlPanel";

        public static bool HasMinimizedArgument(string[]? args)
        {
            if (args == null || args.Length < 2)
                return false;

            // args[0] is the executable path from Environment.GetCommandLineArgs().
            for (int i = 1; i < args.Length; i++)
            {
                if (string.Equals(args[i], MinimizedArgument, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        public static string BuildRunCommand(string executablePath)
        {
            if (string.IsNullOrWhiteSpace(executablePath))
                throw new ArgumentException("Executable path cannot be empty.", nameof(executablePath));

            string trimmed = executablePath.Trim();
            if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
                trimmed = trimmed.Substring(1, trimmed.Length - 2).Trim();

            if (string.IsNullOrWhiteSpace(trimmed))
                throw new ArgumentException("Executable path cannot be empty.", nameof(executablePath));

            return $"\"{trimmed}\" {MinimizedArgument}";
        }
    }

    /// <summary>
    /// Manages the current-user Windows startup entry in HKCU\...\Run without requiring elevation.
    /// </summary>
    public sealed class StartupRegistryManager
    {
        private readonly IStartupRegistryStore _store;
        private readonly Func<string?> _resolveExecutablePath;

        public StartupRegistryManager()
            : this(new WindowsStartupRegistryStore(), ResolveDefaultExecutablePath)
        {
        }

        public StartupRegistryManager(
            IStartupRegistryStore store,
            Func<string?> resolveExecutablePath)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _resolveExecutablePath = resolveExecutablePath ?? throw new ArgumentNullException(nameof(resolveExecutablePath));
        }

        public bool IsEnabled()
        {
            try
            {
                string? value = _store.ReadRunValue(StartupRegistryPolicy.RunValueName);
                return !string.IsNullOrWhiteSpace(value);
            }
            catch
            {
                return false;
            }
        }

        public StartupRegistryResult SetEnabled(bool enabled)
        {
            if (!enabled)
            {
                try
                {
                    _store.DeleteRunValue(StartupRegistryPolicy.RunValueName);
                    return StartupRegistryResult.Success();
                }
                catch (Exception ex)
                {
                    return StartupRegistryResult.Failure(ex.Message);
                }
            }

            string? exePath;
            try
            {
                exePath = _resolveExecutablePath();
            }
            catch (Exception ex)
            {
                return StartupRegistryResult.Failure(ex.Message);
            }

            if (string.IsNullOrWhiteSpace(exePath))
                return StartupRegistryResult.Failure("Unable to determine the application executable path.");

            string command;
            try
            {
                command = StartupRegistryPolicy.BuildRunCommand(exePath);
            }
            catch (Exception ex)
            {
                return StartupRegistryResult.Failure(ex.Message);
            }

            try
            {
                _store.WriteRunValue(StartupRegistryPolicy.RunValueName, command);
                return StartupRegistryResult.Success();
            }
            catch (Exception ex)
            {
                return StartupRegistryResult.Failure(ex.Message);
            }
        }

        private static string? ResolveDefaultExecutablePath()
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                exePath = Process.GetCurrentProcess().MainModule?.FileName;
            return exePath;
        }
    }
}
