using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
#if !SETTINGS_SERVICE_NO_WIN32_REGISTRY
using Microsoft.Win32;
#endif

namespace AmtPtpControlPanel.WinUI3
{
    public sealed class TrackpadSettings
    {
        // These defaults are only used when a value is missing from the registry, so they
        // must match the fallbacks in the drivers (PtpFilterReadSettings in
        // AmtPtpHidFilter/Driver.c and AmtPtpServiceTouchInputInterruptType5 in
        // AmtPtpDeviceUsbUm/InputInterrupt.c). Otherwise the UI shows settings that the
        // trackpad is not actually using.
        public int ButtonDisabled;
        public int FeedbackClick = 0x08081E;
        public int FeedbackRelease = 0x020218;
        public int StopPressure = -1;
        public int StopSize = -1;
        public int IgnoreButtonFinger;
        public int IgnoreNearFingers = 1;
        public int PalmRejection = 0;
        public int InvertMovement = 0;
        public int AllowNonAdminAccess = 0;
        public int ThreeFingerDrag = 0;
        public int ThreeFingerDragReleaseDelayMs = 300;

        public TrackpadSettings Clone()
        {
            return new TrackpadSettings
            {
                ButtonDisabled = ButtonDisabled,
                FeedbackClick = FeedbackClick,
                FeedbackRelease = FeedbackRelease,
                StopPressure = StopPressure,
                StopSize = StopSize,
                IgnoreButtonFinger = IgnoreButtonFinger,
                IgnoreNearFingers = IgnoreNearFingers,
                PalmRejection = PalmRejection,
                InvertMovement = InvertMovement,
                AllowNonAdminAccess = AllowNonAdminAccess,
                ThreeFingerDrag = ThreeFingerDrag,
                ThreeFingerDragReleaseDelayMs = ThreeFingerDragReleaseDelayMs,
            };
        }

        public bool ValueEquals(TrackpadSettings? other)
        {
            if (other is null)
                return false;

            return ButtonDisabled == other.ButtonDisabled
                && FeedbackClick == other.FeedbackClick
                && FeedbackRelease == other.FeedbackRelease
                && StopPressure == other.StopPressure
                && StopSize == other.StopSize
                && IgnoreButtonFinger == other.IgnoreButtonFinger
                && IgnoreNearFingers == other.IgnoreNearFingers
                && PalmRejection == other.PalmRejection
                && InvertMovement == other.InvertMovement
                && AllowNonAdminAccess == other.AllowNonAdminAccess
                && ThreeFingerDrag == other.ThreeFingerDrag
                && ThreeFingerDragReleaseDelayMs == other.ThreeFingerDragReleaseDelayMs;
        }

        public TrackpadSettings CreateNormalizedSnapshot()
        {
            TrackpadSettings normalized = Clone();
            normalized.ButtonDisabled = normalized.ButtonDisabled != 0 ? 1 : 0;

            if (normalized.StopPressure == -1 && normalized.StopSize == -1)
            {
                normalized.StopPressure = -1;
                normalized.StopSize = -1;
            }
            else if (normalized.StopPressure != -1)
            {
                normalized.StopPressure = SettingsUiLogic.ClampThreshold(normalized.StopPressure);
                normalized.StopSize = -1;
            }
            else
            {
                normalized.StopPressure = -1;
                normalized.StopSize = SettingsUiLogic.ClampThreshold(normalized.StopSize);
            }

            normalized.IgnoreButtonFinger = normalized.IgnoreButtonFinger != 0 ? 1 : 0;
            normalized.IgnoreNearFingers = normalized.IgnoreNearFingers != 0 ? 1 : 0;
            normalized.PalmRejection = normalized.PalmRejection != 0 ? 1 : 0;
            normalized.InvertMovement = normalized.InvertMovement != 0 ? 1 : 0;
            normalized.AllowNonAdminAccess = normalized.AllowNonAdminAccess != 0 ? 1 : 0;
            normalized.ThreeFingerDrag = normalized.ThreeFingerDrag != 0 ? 1 : 0;
            normalized.ThreeFingerDragReleaseDelayMs =
                SettingsUiLogic.ClampThreeFingerDragDelay(normalized.ThreeFingerDragReleaseDelayMs);

            return normalized;
        }
    }

    public sealed class SettingsLoadResult
    {
        public TrackpadSettings Settings { get; }
        public IReadOnlyList<string> ConflictingKeys { get; }
        public IReadOnlyList<string> Errors { get; }

        public bool HasConflicts => ConflictingKeys.Count > 0;
        public bool HasErrors => Errors.Count > 0;

        public SettingsLoadResult(
            TrackpadSettings settings,
            IReadOnlyList<string> conflictingKeys,
            IReadOnlyList<string> errors)
        {
            Settings = settings;
            ConflictingKeys = conflictingKeys;
            Errors = errors;
        }
    }

    public sealed class SettingsSyncResult
    {
        public bool Changed { get; }
        public IReadOnlyList<string> ConflictingKeys { get; }
        public IReadOnlyList<string> Errors { get; }

        public bool HasConflicts => ConflictingKeys.Count > 0;
        public bool HasErrors => Errors.Count > 0;

        public SettingsSyncResult(
            bool changed,
            IReadOnlyList<string> conflictingKeys,
            IReadOnlyList<string> errors)
        {
            Changed = changed;
            ConflictingKeys = conflictingKeys;
            Errors = errors;
        }
    }

    public interface ISettingsRegistryKey : IDisposable
    {
        int ValueCount { get; }
        int SubKeyCount { get; }
        object? GetValue(string name);
        void SetValue(string name, int value);
        void DeleteValue(string name);
        ISettingsRegistryKey? OpenSubKey(string name, bool writable);
        ISettingsRegistryKey CreateSubKey(string name, bool writable);
        void DeleteSubKey(string name);
    }

    public interface ISettingsRegistry
    {
        ISettingsRegistryKey? OpenSubKey(string name, bool writable);
    }

#if !SETTINGS_SERVICE_NO_WIN32_REGISTRY
    internal sealed class WindowsSettingsRegistryKey : ISettingsRegistryKey
    {
        private readonly RegistryKey _key;

        public WindowsSettingsRegistryKey(RegistryKey key)
        {
            _key = key;
        }

        public int ValueCount => _key.ValueCount;

        public int SubKeyCount => _key.SubKeyCount;

        public object? GetValue(string name) => _key.GetValue(name);

        public void SetValue(string name, int value) => _key.SetValue(name, value);

        public void DeleteValue(string name) => _key.DeleteValue(name, throwOnMissingValue: false);

        public ISettingsRegistryKey? OpenSubKey(string name, bool writable)
        {
            RegistryKey? subKey = _key.OpenSubKey(name, writable);
            return subKey != null ? new WindowsSettingsRegistryKey(subKey) : null;
        }

        public ISettingsRegistryKey CreateSubKey(string name, bool writable)
        {
            return new WindowsSettingsRegistryKey(_key.CreateSubKey(name, writable));
        }

        public void DeleteSubKey(string name) => _key.DeleteSubKey(name, throwOnMissingSubKey: false);

        public void Dispose() => _key.Dispose();
    }

    internal sealed class WindowsSettingsRegistry : ISettingsRegistry
    {
        public static readonly WindowsSettingsRegistry LocalMachine = new WindowsSettingsRegistry();

        public ISettingsRegistryKey? OpenSubKey(string name, bool writable)
        {
            if (!OperatingSystem.IsWindows())
                return null;

            RegistryKey? key = Registry.LocalMachine.OpenSubKey(name, writable);
            return key != null ? new WindowsSettingsRegistryKey(key) : null;
        }
    }
#endif

    public static class SettingsService
    {
        internal const string UmdfServiceName = "AmtPtpDeviceUsbUm";
        internal const string FilterServiceName = "AmtPtpHidFilter";

        internal const string WudfServicesBase =
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services";

        internal const string SystemServicesBase =
            @"SYSTEM\CurrentControlSet\Services";

        internal const string UmdfParametersPath =
            WudfServicesBase + @"\" + UmdfServiceName + @"\Parameters";

        internal const string FilterParametersPath =
            SystemServicesBase + @"\" + FilterServiceName + @"\Parameters";

        internal static readonly string[] ValueNames =
        {
            "ButtonDisabled",
            "FeedbackClick",
            "FeedbackRelease",
            "StopPressure",
            "StopSize",
            "IgnoreButtonFinger",
            "IgnoreNearFingers",
            "PalmRejection",
            "InvertMovement",
            "AllowNonAdminAccess",
            "ThreeFingerDrag",
            "ThreeFingerDragReleaseDelayMs",
        };

#if !SETTINGS_SERVICE_NO_WIN32_REGISTRY
        public static SettingsLoadResult Load() => Load(WindowsSettingsRegistry.LocalMachine);

        public static Task<SettingsLoadResult> LoadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Load();
            }, cancellationToken);
        }

        public static void Save(TrackpadSettings s)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Windows Registry is only supported on Windows.");

            Save(s, WindowsSettingsRegistry.LocalMachine);
        }

        public static Task SaveAsync(TrackpadSettings s, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                Save(s);
            }, cancellationToken);
        }

        public static SettingsSyncResult SyncMissingValues() => SyncMissingValues(WindowsSettingsRegistry.LocalMachine);

        public static Task<SettingsSyncResult> SyncMissingValuesAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return SyncMissingValues();
            }, cancellationToken);
        }
#endif

        public static SettingsLoadResult Load(ISettingsRegistry registry)
        {
            TrackpadSettings s = new TrackpadSettings();
            List<string> conflictingKeys = new List<string>();
            List<string> errors = new List<string>();

            ISettingsRegistryKey? usb = TryOpenSubKey(registry, UmdfParametersPath, false, "USB", errors);
            ISettingsRegistryKey? bt = TryOpenSubKey(registry, FilterParametersPath, false, "Bluetooth", errors);

            using (usb)
            using (bt)
            {
                int Get(string name, int fallback)
                {
                    RegistryIntReadResult usbRead = TryGetInt32(usb, name, "USB", errors);
                    RegistryIntReadResult btRead = TryGetInt32(bt, name, "Bluetooth", errors);

                    if (usbRead.Status == RegistryReadStatus.Success &&
                        btRead.Status == RegistryReadStatus.Success &&
                        usbRead.Value != btRead.Value)
                    {
                        conflictingKeys.Add(name);
                    }

                    // The USB driver's key is preferred when both exist, while any value
                    // missing from it is taken from the Bluetooth key.
                    if (usbRead.Status == RegistryReadStatus.Success)
                        return usbRead.Value;
                    if (btRead.Status == RegistryReadStatus.Success)
                        return btRead.Value;
                    return fallback;
                }

                s.ButtonDisabled = Get("ButtonDisabled", s.ButtonDisabled);
                s.FeedbackClick = Get("FeedbackClick", s.FeedbackClick);
                s.FeedbackRelease = Get("FeedbackRelease", s.FeedbackRelease);
                s.StopPressure = Get("StopPressure", s.StopPressure);
                s.StopSize = Get("StopSize", s.StopSize);
                s.IgnoreButtonFinger = Get("IgnoreButtonFinger", s.IgnoreButtonFinger);
                s.IgnoreNearFingers = Get("IgnoreNearFingers", s.IgnoreNearFingers);
                s.PalmRejection = Get("PalmRejection", s.PalmRejection);
                s.InvertMovement = Get("InvertMovement", s.InvertMovement);
                s.AllowNonAdminAccess = Get("AllowNonAdminAccess", s.AllowNonAdminAccess);
                s.ThreeFingerDrag = Get("ThreeFingerDrag", s.ThreeFingerDrag);
                s.ThreeFingerDragReleaseDelayMs = Get("ThreeFingerDragReleaseDelayMs", s.ThreeFingerDragReleaseDelayMs);
            }

            return new SettingsLoadResult(s, conflictingKeys, errors);
        }

        public static void Save(TrackpadSettings s, ISettingsRegistry registry)
        {
            using ISettingsRegistryKey? wudfServices = registry.OpenSubKey(WudfServicesBase, true);
            using ISettingsRegistryKey? usbService = wudfServices?.OpenSubKey(UmdfServiceName, true);

            using ISettingsRegistryKey? systemServices = registry.OpenSubKey(SystemServicesBase, true);
            using ISettingsRegistryKey? btService = systemServices?.OpenSubKey(FilterServiceName, true);

            if (usbService == null && btService == null)
            {
                throw new InvalidOperationException(
                    "Neither the USB nor the Bluetooth trackpad driver service is installed.");
            }

            if (usbService != null && btService != null)
            {
                ParametersWriteTransaction usbTransaction = new ParametersWriteTransaction();
                try
                {
                    WriteSettings(usbService, s, usbTransaction);
                }
                catch
                {
                    RollbackTransaction(usbService, usbTransaction);
                    throw;
                }

                ParametersWriteTransaction btTransaction = new ParametersWriteTransaction();
                try
                {
                    WriteSettings(btService, s, btTransaction);
                }
                catch
                {
                    RollbackTransaction(btService, btTransaction);
                    RollbackTransaction(usbService, usbTransaction);
                    throw;
                }
            }
            else
            {
                ISettingsRegistryKey target = usbService ?? btService!;
                ParametersWriteTransaction transaction = new ParametersWriteTransaction();
                try
                {
                    WriteSettings(target, s, transaction);
                }
                catch
                {
                    RollbackTransaction(target, transaction);
                    throw;
                }
            }
        }

        /// <summary>
        /// Copies every value that exists in only one of the two drivers' Parameters keys
        /// into the other one, so that USB and Bluetooth use the same settings again after
        /// a driver install has emptied the USB key. Values present in both keys are left
        /// alone and any differing values are reported in <see cref="SettingsSyncResult.ConflictingKeys"/>.
        /// </summary>
        public static SettingsSyncResult SyncMissingValues(ISettingsRegistry registry)
        {
            bool changed = false;
            List<string> conflictingKeys = new List<string>();
            List<string> errors = new List<string>();

            ISettingsRegistryKey? usb = TryOpenParametersForWriting(
                registry, WudfServicesBase + @"\" + UmdfServiceName, "USB", errors);
            ISettingsRegistryKey? bt = TryOpenParametersForWriting(
                registry, SystemServicesBase + @"\" + FilterServiceName, "Bluetooth", errors);

            using (usb)
            using (bt)
            {
                // Nothing to sync unless both drivers are installed.
                if (usb == null || bt == null)
                    return new SettingsSyncResult(false, conflictingKeys, errors);

                foreach (string name in ValueNames)
                {
                    RegistryIntReadResult usbRead = TryGetInt32(usb, name, "USB", errors);
                    RegistryIntReadResult btRead = TryGetInt32(bt, name, "Bluetooth", errors);

                    // Never overwrite either store when a read failed or returned an unexpected type.
                    if (usbRead.Status == RegistryReadStatus.Error || btRead.Status == RegistryReadStatus.Error)
                        continue;

                    if (usbRead.Status == RegistryReadStatus.Missing && btRead.Status == RegistryReadStatus.Success)
                    {
                        if (TrySetInt32(usb, name, btRead.Value, "USB", errors))
                            changed = true;
                    }
                    else if (btRead.Status == RegistryReadStatus.Missing && usbRead.Status == RegistryReadStatus.Success)
                    {
                        if (TrySetInt32(bt, name, usbRead.Value, "Bluetooth", errors))
                            changed = true;
                    }
                    else if (usbRead.Status == RegistryReadStatus.Success &&
                             btRead.Status == RegistryReadStatus.Success &&
                             usbRead.Value != btRead.Value)
                    {
                        conflictingKeys.Add(name);
                    }
                }
            }

            return new SettingsSyncResult(changed, conflictingKeys, errors);
        }

        private enum RegistryReadStatus
        {
            Missing,
            Success,
            Error
        }

        private readonly struct RegistryIntReadResult
        {
            public RegistryReadStatus Status { get; }
            public int Value { get; }

            private RegistryIntReadResult(RegistryReadStatus status, int value)
            {
                Status = status;
                Value = value;
            }

            public static RegistryIntReadResult Missing => new RegistryIntReadResult(RegistryReadStatus.Missing, 0);
            public static RegistryIntReadResult Success(int value) => new RegistryIntReadResult(RegistryReadStatus.Success, value);
            public static RegistryIntReadResult Error => new RegistryIntReadResult(RegistryReadStatus.Error, 0);
        }

        private static ISettingsRegistryKey? TryOpenSubKey(
            ISettingsRegistry registry,
            string path,
            bool writable,
            string driverLabel,
            List<string> errors)
        {
            try
            {
                return registry.OpenSubKey(path, writable);
            }
            catch (Exception ex)
            {
                errors.Add($"{driverLabel} ({path}): {ex.Message}");
                return null;
            }
        }

        private static ISettingsRegistryKey? TryOpenParametersForWriting(
            ISettingsRegistry registry,
            string serviceKeyPath,
            string driverLabel,
            List<string> errors)
        {
            try
            {
                using ISettingsRegistryKey? service = registry.OpenSubKey(serviceKeyPath, true);
                return service?.CreateSubKey("Parameters", true);
            }
            catch (Exception ex)
            {
                errors.Add($"{driverLabel} ({serviceKeyPath}): {ex.Message}");
                return null;
            }
        }

        private static RegistryIntReadResult TryGetInt32(
            ISettingsRegistryKey? key,
            string name,
            string driverLabel,
            List<string> errors)
        {
            if (key == null)
                return RegistryIntReadResult.Missing;

            try
            {
                object? raw = key.GetValue(name);
                if (raw == null)
                    return RegistryIntReadResult.Missing;

                if (raw is int i)
                    return RegistryIntReadResult.Success(i);

                errors.Add($"{driverLabel}\\{name}: Unexpected registry value type ({raw.GetType().Name}).");
                return RegistryIntReadResult.Error;
            }
            catch (Exception ex)
            {
                errors.Add($"{driverLabel}\\{name}: {ex.Message}");
                return RegistryIntReadResult.Error;
            }
        }

        private static bool TrySetInt32(
            ISettingsRegistryKey key,
            string name,
            int value,
            string driverLabel,
            List<string> errors)
        {
            try
            {
                key.SetValue(name, value);
                return true;
            }
            catch (Exception ex)
            {
                errors.Add($"{driverLabel}\\{name}: {ex.Message}");
                return false;
            }
        }

        private sealed class ParametersWriteTransaction
        {
            public bool CreatedKey { get; set; }
            public List<KeyValuePair<string, int?>> ChangedValues { get; } = new List<KeyValuePair<string, int?>>(ValueNames.Length);
        }

        private static void WriteSettings(
            ISettingsRegistryKey serviceKey,
            TrackpadSettings s,
            ParametersWriteTransaction transaction)
        {
            ISettingsRegistryKey? parameters = serviceKey.OpenSubKey("Parameters", true);
            if (parameters == null)
            {
                parameters = serviceKey.CreateSubKey("Parameters", true);
                transaction.CreatedKey = true;
            }

            using (parameters)
            {
                WriteSettingValue(parameters, "ButtonDisabled", s.ButtonDisabled, transaction);
                WriteSettingValue(parameters, "FeedbackClick", s.FeedbackClick, transaction);
                WriteSettingValue(parameters, "FeedbackRelease", s.FeedbackRelease, transaction);
                WriteSettingValue(parameters, "StopPressure", s.StopPressure, transaction);
                WriteSettingValue(parameters, "StopSize", s.StopSize, transaction);
                WriteSettingValue(parameters, "IgnoreButtonFinger", s.IgnoreButtonFinger, transaction);
                WriteSettingValue(parameters, "IgnoreNearFingers", s.IgnoreNearFingers, transaction);
                WriteSettingValue(parameters, "PalmRejection", s.PalmRejection, transaction);
                WriteSettingValue(parameters, "InvertMovement", s.InvertMovement, transaction);
                WriteSettingValue(parameters, "AllowNonAdminAccess", s.AllowNonAdminAccess, transaction);
                WriteSettingValue(parameters, "ThreeFingerDrag", s.ThreeFingerDrag, transaction);
                WriteSettingValue(parameters, "ThreeFingerDragReleaseDelayMs", s.ThreeFingerDragReleaseDelayMs, transaction);
            }
        }

        private static void WriteSettingValue(
            ISettingsRegistryKey parameters,
            string name,
            int value,
            ParametersWriteTransaction transaction)
        {
            object? raw = parameters.GetValue(name);
            int? prior = raw is int i ? i : null;

            parameters.SetValue(name, value);

            if (!prior.HasValue || prior.Value != value)
                transaction.ChangedValues.Add(new KeyValuePair<string, int?>(name, prior));
        }

        private static void RollbackTransaction(
            ISettingsRegistryKey serviceKey,
            ParametersWriteTransaction transaction)
        {
            try
            {
                if (!transaction.CreatedKey && transaction.ChangedValues.Count == 0)
                    return;

                bool shouldDeleteKey = false;
                using (ISettingsRegistryKey? parameters = serviceKey.OpenSubKey("Parameters", true))
                {
                    if (parameters == null)
                        return;

                    for (int i = transaction.ChangedValues.Count - 1; i >= 0; i--)
                    {
                        KeyValuePair<string, int?> entry = transaction.ChangedValues[i];
                        if (entry.Value.HasValue)
                            parameters.SetValue(entry.Key, entry.Value.Value);
                        else
                            parameters.DeleteValue(entry.Key);
                    }

                    shouldDeleteKey = transaction.CreatedKey &&
                                      parameters.ValueCount == 0 &&
                                      parameters.SubKeyCount == 0;
                }

                if (shouldDeleteKey)
                    serviceKey.DeleteSubKey("Parameters");
            }
            catch
            {
                // Best-effort rollback: never mask the original write exception.
            }
        }
    }
}
