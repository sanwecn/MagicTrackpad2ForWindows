using System;
using System.Collections.Generic;
using AmtPtpControlPanel.WinUI3;
using Xunit;

namespace AmtPtpControlPanel.WinUI3.Tests
{
    public sealed class StartupRegistryPolicyTests
    {
        private sealed class FakeStartupRegistryStore : IStartupRegistryStore
        {
            public Dictionary<string, string> Values { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Exception? WriteException { get; set; }
            public Exception? DeleteException { get; set; }

            public string? ReadRunValue(string valueName) =>
                Values.TryGetValue(valueName, out string? value) ? value : null;

            public void WriteRunValue(string valueName, string command)
            {
                if (WriteException != null)
                    throw WriteException;

                Values[valueName] = command;
            }

            public void DeleteRunValue(string valueName)
            {
                if (DeleteException != null)
                    throw DeleteException;

                Values.Remove(valueName);
            }
        }

        private sealed class FakeAppPreferencesStore : IAppPreferencesStore
        {
            public Dictionary<string, int> Values { get; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            public bool ThrowOnRead { get; set; }
            public bool ThrowOnWrite { get; set; }

            public int? ReadInt32(string name)
            {
                if (ThrowOnRead)
                    throw new UnauthorizedAccessException("Read denied");

                return Values.TryGetValue(name, out int value) ? value : null;
            }

            public void WriteInt32(string name, int value)
            {
                if (ThrowOnWrite)
                    throw new UnauthorizedAccessException("Write denied");

                Values[name] = value;
            }
        }

        [Fact]
        public void BuildRunCommandQuotesPathsWithSpacesAndAppendsMinimizedFlag()
        {
            string command = StartupRegistryPolicy.BuildRunCommand(@"C:\Program Files\Magic Trackpad 2\AmtPtpControlPanel.WinUI3.exe");
            Assert.Equal("\"C:\\Program Files\\Magic Trackpad 2\\AmtPtpControlPanel.WinUI3.exe\" --minimized", command);

            string alreadyQuoted = StartupRegistryPolicy.BuildRunCommand("\"C:\\My Apps\\ControlPanel.exe\"");
            Assert.Equal("\"C:\\My Apps\\ControlPanel.exe\" --minimized", alreadyQuoted);

            Assert.Throws<ArgumentException>(() => StartupRegistryPolicy.BuildRunCommand(""));
            Assert.Throws<ArgumentException>(() => StartupRegistryPolicy.BuildRunCommand("   "));
        }

        [Fact]
        public void HasMinimizedArgumentParsesCaseInsensitivelyAndSkipsExecutableArg()
        {
            Assert.False(StartupRegistryPolicy.HasMinimizedArgument(null));
            Assert.False(StartupRegistryPolicy.HasMinimizedArgument(Array.Empty<string>()));
            Assert.False(StartupRegistryPolicy.HasMinimizedArgument(new[] { "--minimized" }));
            Assert.False(StartupRegistryPolicy.HasMinimizedArgument(new[] { "app.exe", "--reload-settings" }));

            Assert.True(StartupRegistryPolicy.HasMinimizedArgument(new[] { "app.exe", "--minimized" }));
            Assert.True(StartupRegistryPolicy.HasMinimizedArgument(new[] { "app.exe", "--MINIMIZED" }));
            Assert.True(StartupRegistryPolicy.HasMinimizedArgument(new[] { "app.exe", "--other", "--Minimized" }));
        }

        [Fact]
        public void StartupRegistryManagerEnableDisableIsIdempotentAndHandlesErrorsWithoutThrowing()
        {
            FakeStartupRegistryStore store = new FakeStartupRegistryStore();
            StartupRegistryManager manager = new StartupRegistryManager(
                store,
                () => @"C:\Users\Test User\Apps\AmtPtpControlPanel.WinUI3.exe");

            Assert.False(manager.IsEnabled());

            // Idempotent disable when not present
            StartupRegistryResult disableEmpty = manager.SetEnabled(false);
            Assert.True(disableEmpty.Succeeded);
            Assert.Null(disableEmpty.ErrorMessage);

            // Enable writes quoted path + --minimized
            StartupRegistryResult enableOk = manager.SetEnabled(true);
            Assert.True(enableOk.Succeeded);
            Assert.True(manager.IsEnabled());
            Assert.Equal(
                "\"C:\\Users\\Test User\\Apps\\AmtPtpControlPanel.WinUI3.exe\" --minimized",
                store.Values[StartupRegistryPolicy.RunValueName]);

            // Disable removes value
            StartupRegistryResult disableOk = manager.SetEnabled(false);
            Assert.True(disableOk.Succeeded);
            Assert.False(manager.IsEnabled());

            // Registry write failure returns readable error without throwing
            store.WriteException = new UnauthorizedAccessException("Access to HKCU Run denied.");
            StartupRegistryResult writeFail = manager.SetEnabled(true);
            Assert.False(writeFail.Succeeded);
            Assert.Contains("Access to HKCU Run denied.", writeFail.ErrorMessage);

            // Registry delete failure returns readable error without throwing
            store.DeleteException = new UnauthorizedAccessException("Delete denied.");
            StartupRegistryResult deleteFail = manager.SetEnabled(false);
            Assert.False(deleteFail.Succeeded);
            Assert.Contains("Delete denied.", deleteFail.ErrorMessage);
        }

        [Fact]
        public void AppPreferencesServiceLoadsDefaultsPersistsChangesAndHandlesErrors()
        {
            FakeAppPreferencesStore store = new FakeAppPreferencesStore();
            AppPreferencesService service = new AppPreferencesService(store);

            AppPreferencesSnapshot defaults = service.Load();
            Assert.True(defaults.MinimizeToTrayOnClose);
            Assert.True(defaults.LowBatteryAlertEnabled);
            Assert.Equal(20, defaults.LowBatteryAlertThresholdPercent);

            service.SaveMinimizeToTrayOnClose(false);
            service.SaveLowBatteryAlertEnabled(false);
            service.SaveLowBatteryAlertThreshold(15);

            AppPreferencesSnapshot reloaded = service.Load();
            Assert.False(reloaded.MinimizeToTrayOnClose);
            Assert.False(reloaded.LowBatteryAlertEnabled);
            Assert.Equal(15, reloaded.LowBatteryAlertThresholdPercent);

            // Invalid stored threshold falls back to default 20%
            store.Values[AppPreferencesService.LowBatteryAlertThresholdValueName] = 42;
            Assert.Equal(20, service.Load().LowBatteryAlertThresholdPercent);

            // Read/write errors degrade safely to defaults without throwing
            store.ThrowOnRead = true;
            store.ThrowOnWrite = true;
            service.SaveMinimizeToTrayOnClose(true);
            AppPreferencesSnapshot fallback = service.Load();
            Assert.Equal(AppPreferencesSnapshot.Defaults, fallback);
        }
    }
}
