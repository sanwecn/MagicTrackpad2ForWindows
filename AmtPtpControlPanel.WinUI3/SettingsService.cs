using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
#if !SETTINGS_SERVICE_NO_WIN32_REGISTRY
using Microsoft.Win32;
#endif

namespace AmtPtpControlPanel.WinUI3
{
    public sealed class DriverSettingsSnapshot
    {
        public bool UsbParametersKeyPresent { get; init; }
        public bool BluetoothParametersKeyPresent { get; init; }
        public Dictionary<string, int?> UsbValues { get; init; } = new Dictionary<string, int?>();
        public Dictionary<string, int?> BluetoothValues { get; init; } = new Dictionary<string, int?>();
        public TrackpadSettings Effective { get; init; } = new TrackpadSettings();
    }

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

    internal sealed class SettingsConflictState
    {
        private bool _pending;
        public SettingsConflictState(bool pending) => _pending = pending;
        public bool RequiresApply(bool edited) => _pending || edited;
        public void MarkSaved() => _pending = false;
    }

    public static class SettingsService
    {
        internal const string UmdfServiceName = "AmtPtpDeviceUsbUm";
        internal const string FilterServiceName = "AmtPtpHidFilter";

        internal const string WudfServicesBase =
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services";

        internal const string SystemServicesBase =
            @"SYSTEM\CurrentControlSet\Services";

        public const int MinThreeFingerDragDelayMs = 0;
        public const int MaxThreeFingerDragDelayMs = 5000;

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

        internal static TrackpadSettings ReadValues(Func<string, int?> readUsb, Func<string, int?> readBt)
        {
            return ReadValues((name, fallback) => readUsb(name) ?? readBt(name) ?? fallback);
        }
#endif

        private static TrackpadSettings ReadValues(Func<string, int, int> get)
        {
            TrackpadSettings s = new TrackpadSettings();

            s.ButtonDisabled = get("ButtonDisabled", s.ButtonDisabled);
            s.FeedbackClick = get("FeedbackClick", s.FeedbackClick);
            s.FeedbackRelease = get("FeedbackRelease", s.FeedbackRelease);
            s.StopPressure = get("StopPressure", s.StopPressure);
            s.StopSize = get("StopSize", s.StopSize);
            s.IgnoreButtonFinger = get("IgnoreButtonFinger", s.IgnoreButtonFinger);
            s.IgnoreNearFingers = get("IgnoreNearFingers", s.IgnoreNearFingers);
            s.PalmRejection = get("PalmRejection", s.PalmRejection);
            s.InvertMovement = get("InvertMovement", s.InvertMovement);
            s.AllowNonAdminAccess = get("AllowNonAdminAccess", s.AllowNonAdminAccess);
            s.ThreeFingerDrag = get("ThreeFingerDrag", s.ThreeFingerDrag);
            s.ThreeFingerDragReleaseDelayMs = get("ThreeFingerDragReleaseDelayMs", s.ThreeFingerDragReleaseDelayMs);

            return s;
        }

#if !SETTINGS_SERVICE_NO_WIN32_REGISTRY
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
            TrackpadSettings s;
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

                s = ReadValues(Get);
            }

            return new SettingsLoadResult(s, conflictingKeys, errors);
        }

        public static void Save(TrackpadSettings s, ISettingsRegistry registry)
        {
            if (!TryValidate(s, out string? error))
                throw new ArgumentException(error ?? "Invalid trackpad settings.", nameof(s));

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

        public static bool TryValidate(TrackpadSettings? s, out string? error)
        {
            if (s == null)
            {
                error = "Settings cannot be null.";
                return false;
            }

            if (!IsBinaryFlag(s.ButtonDisabled))
            {
                error = "ButtonDisabled must be 0 or 1.";
                return false;
            }

            if (!IsValidFeedbackPair(s.ButtonDisabled, s.FeedbackClick, s.FeedbackRelease))
            {
                error = "Invalid haptic feedback configuration.";
                return false;
            }

            if (s.StopPressure != -1 && !SettingsUiLogic.IsValidThreshold(s.StopPressure))
            {
                error = "StopPressure must be -1 or between 0 and 255.";
                return false;
            }

            if (s.StopSize != -1 && !SettingsUiLogic.IsValidThreshold(s.StopSize))
            {
                error = "StopSize must be -1 or between 0 and 255.";
                return false;
            }

            if (s.StopPressure >= 0 && s.StopSize >= 0)
            {
                error = "StopPressure and StopSize cannot both be enabled.";
                return false;
            }

            if (!IsBinaryFlag(s.IgnoreButtonFinger) ||
                !IsBinaryFlag(s.IgnoreNearFingers) ||
                !IsBinaryFlag(s.PalmRejection) ||
                !IsBinaryFlag(s.InvertMovement) ||
                !IsBinaryFlag(s.AllowNonAdminAccess) ||
                !IsBinaryFlag(s.ThreeFingerDrag))
            {
                error = "Boolean settings must be 0 or 1.";
                return false;
            }

            if (s.ThreeFingerDragReleaseDelayMs < MinThreeFingerDragDelayMs ||
                s.ThreeFingerDragReleaseDelayMs > MaxThreeFingerDragDelayMs)
            {
                error = $"ThreeFingerDragReleaseDelayMs must be between {MinThreeFingerDragDelayMs} and {MaxThreeFingerDragDelayMs}.";
                return false;
            }

            error = null;
            return true;
        }

        public static string Serialize(TrackpadSettings s)
        {
            if (!TryValidate(s, out string? error))
                throw new ArgumentException(error ?? "Invalid trackpad settings.", nameof(s));

            StringBuilder sb = new StringBuilder();
            sb.Append("ButtonDisabled=").Append(s.ButtonDisabled.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("FeedbackClick=").Append(s.FeedbackClick.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("FeedbackRelease=").Append(s.FeedbackRelease.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("StopPressure=").Append(s.StopPressure.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("StopSize=").Append(s.StopSize.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("IgnoreButtonFinger=").Append(s.IgnoreButtonFinger.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("IgnoreNearFingers=").Append(s.IgnoreNearFingers.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("PalmRejection=").Append(s.PalmRejection.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("InvertMovement=").Append(s.InvertMovement.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("AllowNonAdminAccess=").Append(s.AllowNonAdminAccess.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("ThreeFingerDrag=").Append(s.ThreeFingerDrag.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("ThreeFingerDragReleaseDelayMs=").Append(s.ThreeFingerDragReleaseDelayMs.ToString(CultureInfo.InvariantCulture)).Append('\n');
            return sb.ToString();
        }

        public static bool TryDeserialize(string? content, out TrackpadSettings? settings, out string? error)
        {
            settings = null;
            error = null;

            if (string.IsNullOrWhiteSpace(content))
            {
                error = "Settings payload is empty.";
                return false;
            }

            Dictionary<string, int> values = new Dictionary<string, int>(StringComparer.Ordinal);
            string[] lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.Length == 0)
                    continue;

                int sep = line.IndexOf('=');
                if (sep <= 0 || sep >= line.Length - 1)
                {
                    error = "Malformed settings line.";
                    return false;
                }

                string key = line.Substring(0, sep).Trim();
                string rawValue = line.Substring(sep + 1).Trim();

                if (!int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                {
                    error = $"Invalid integer value for '{key}'.";
                    return false;
                }

                if (values.ContainsKey(key))
                {
                    error = $"Duplicate key '{key}'.";
                    return false;
                }

                values[key] = parsed;
            }

            if (values.Count != ValueNames.Length)
            {
                error = "Unexpected number of settings keys.";
                return false;
            }

            foreach (string expectedKey in ValueNames)
            {
                if (!values.ContainsKey(expectedKey))
                {
                    error = $"Missing required key '{expectedKey}'.";
                    return false;
                }
            }

            TrackpadSettings parsedSettings = new TrackpadSettings
            {
                ButtonDisabled = values["ButtonDisabled"],
                FeedbackClick = values["FeedbackClick"],
                FeedbackRelease = values["FeedbackRelease"],
                StopPressure = values["StopPressure"],
                StopSize = values["StopSize"],
                IgnoreButtonFinger = values["IgnoreButtonFinger"],
                IgnoreNearFingers = values["IgnoreNearFingers"],
                PalmRejection = values["PalmRejection"],
                InvertMovement = values["InvertMovement"],
                AllowNonAdminAccess = values["AllowNonAdminAccess"],
                ThreeFingerDrag = values["ThreeFingerDrag"],
                ThreeFingerDragReleaseDelayMs = values["ThreeFingerDragReleaseDelayMs"]
            };

            if (!TryValidate(parsedSettings, out error))
                return false;

            settings = parsedSettings;
            return true;
        }

        private static bool IsBinaryFlag(int value) => value == 0 || value == 1;

        private static bool IsValidFeedbackPair(int buttonDisabled, int click, int release)
        {
            if (buttonDisabled == 1)
                return click == 0 && release == 0;

            if (click == 0xFFFFFF && release == 0xFFFFFF)
                return true;

            return (click == 0x040415 && release == 0x000010)
                || (click == 0x000015 && release == 0x000010)
                || (click == 0x060617 && release == 0x000014)
                || (click == 0x000017 && release == 0x000014)
                || (click == 0x08081E && release == 0x020218)
                || (click == 0x00001E && release == 0x000018);
        }

        /// <summary>
        /// Reads only the known Magic Trackpad 2 driver parameters from both USB and Bluetooth
        /// registry keys for diagnostic export, excluding any unrelated registry data.
        /// </summary>
        public static DriverSettingsSnapshot LoadDiagnosticSnapshot()
        {
            if (!OperatingSystem.IsWindows())
                return new DriverSettingsSnapshot();

            return LoadDiagnosticSnapshot(WindowsSettingsRegistry.LocalMachine);
        }

        internal static DriverSettingsSnapshot LoadDiagnosticSnapshot(ISettingsRegistry registry)
        {
            var usbValues = new Dictionary<string, int?>();
            var btValues = new Dictionary<string, int?>();
            var errors = new List<string>();
            using var usb = TryOpenSubKey(registry, UmdfParametersPath, false, "USB", errors);
            using var bt = TryOpenSubKey(registry, FilterParametersPath, false, "Bluetooth", errors);
            foreach (string name in ValueNames)
            {
                var usbRead = TryGetInt32(usb, name, "USB", errors);
                var btRead = TryGetInt32(bt, name, "Bluetooth", errors);
                usbValues[name] = usbRead.Status == RegistryReadStatus.Success ? usbRead.Value : null;
                btValues[name] = btRead.Status == RegistryReadStatus.Success ? btRead.Value : null;
            }

            return new DriverSettingsSnapshot
            {
                UsbParametersKeyPresent = usb != null,
                BluetoothParametersKeyPresent = bt != null,
                UsbValues = usbValues,
                BluetoothValues = btValues,
                Effective = ReadValues(name => usbValues[name], name => btValues[name])
            };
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
                WriteValues((name, value) => WriteSettingValue(parameters, name, value, transaction), s);
            }
        }

        private static void WriteSettingValue(
            ISettingsRegistryKey parameters,
            string name,
            int value,
            ParametersWriteTransaction transaction)
        {
            object? raw = parameters.GetValue(name);
            if (raw != null && raw is not int)
                throw new InvalidOperationException($"Cannot overwrite {name}. Expected a DWORD value.");
            int? prior = (int?)raw;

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

        internal static void WriteValues(Action<string, int> setValue, TrackpadSettings s)
        {
            setValue("ButtonDisabled", s.ButtonDisabled);
            setValue("FeedbackClick", s.FeedbackClick);
            setValue("FeedbackRelease", s.FeedbackRelease);
            setValue("StopPressure", s.StopPressure);
            setValue("StopSize", s.StopSize);
            setValue("IgnoreButtonFinger", s.IgnoreButtonFinger);
            setValue("IgnoreNearFingers", s.IgnoreNearFingers);
            setValue("PalmRejection", s.PalmRejection);
            setValue("InvertMovement", s.InvertMovement);
            setValue("AllowNonAdminAccess", s.AllowNonAdminAccess);
            setValue("ThreeFingerDrag", s.ThreeFingerDrag);
            setValue("ThreeFingerDragReleaseDelayMs", s.ThreeFingerDragReleaseDelayMs);
        }
    }
}
