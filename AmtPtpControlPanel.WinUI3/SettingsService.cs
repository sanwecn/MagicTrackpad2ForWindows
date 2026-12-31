using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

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

    public static class SettingsService
    {
        private const string UmdfParametersPath =
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services\AmtPtpDeviceUsbUm\Parameters";

        private const string FilterParametersPath =
            @"SYSTEM\CurrentControlSet\Services\AmtPtpHidFilter\Parameters";

        private const string WudfServicesBase =
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services";

        private const string SystemServicesBase =
            @"SYSTEM\CurrentControlSet\Services";

        public const int MinThreeFingerDragDelayMs = 0;
        public const int MaxThreeFingerDragDelayMs = 5000;

        private static readonly string[] ValueNames =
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

        public static TrackpadSettings Load()
        {
            TrackpadSettings s = new TrackpadSettings();
            if (!OperatingSystem.IsWindows())
                return s;

            try
            {
                // The USB driver's key is read first, as before. Installing or updating the
                // driver package recreates that key empty while the Bluetooth filter's key
                // survives, so a value missing from it is taken from the Bluetooth key.
                using (RegistryKey? usb = Registry.LocalMachine.OpenSubKey(UmdfParametersPath))
                using (RegistryKey? bt = Registry.LocalMachine.OpenSubKey(FilterParametersPath))
                {
                    s = ReadValues(name => GetInt32(usb, name), name => GetInt32(bt, name));
                }
            }
            catch
            {
                // Fall back to defaults if the driver parameters cannot be read.
            }

            return s;
        }

        internal static TrackpadSettings ReadValues(Func<string, int?> readUsb, Func<string, int?> readBt)
        {
            TrackpadSettings s = new TrackpadSettings();
            int Get(string name, int fallback) => readUsb(name) ?? readBt(name) ?? fallback;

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

            return s;
        }

        public static Task<TrackpadSettings> LoadAsync(CancellationToken cancellationToken = default)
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
            if (!TryValidate(s, out string? error))
                throw new ArgumentException(error ?? "Invalid trackpad settings.", nameof(s));

            Save(WudfServicesBase, "AmtPtpDeviceUsbUm", s);
            Save(SystemServicesBase, "AmtPtpHidFilter", s);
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

        public static Task<bool> SyncMissingValuesAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return SyncMissingValues();
            }, cancellationToken);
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
            Dictionary<string, int?> usbValues = new Dictionary<string, int?>();
            Dictionary<string, int?> btValues = new Dictionary<string, int?>();
            bool usbPresent = false;
            bool btPresent = false;

            if (System.OperatingSystem.IsWindows())
            {
                try
                {
                    using (RegistryKey? usb = Registry.LocalMachine.OpenSubKey(UmdfParametersPath))
                    {
                        usbPresent = usb != null;
                        foreach (string name in ValueNames)
                            usbValues[name] = GetInt32(usb, name);
                    }
                }
                catch
                {
                }

                try
                {
                    using (RegistryKey? bt = Registry.LocalMachine.OpenSubKey(FilterParametersPath))
                    {
                        btPresent = bt != null;
                        foreach (string name in ValueNames)
                            btValues[name] = GetInt32(bt, name);
                    }
                }
                catch
                {
                }
            }

            return new DriverSettingsSnapshot
            {
                UsbParametersKeyPresent = usbPresent,
                BluetoothParametersKeyPresent = btPresent,
                UsbValues = usbValues,
                BluetoothValues = btValues,
                Effective = Load()
            };
        }

        /// <summary>
        /// Copies every value that exists in only one of the two drivers' Parameters keys
        /// into the other one, so that USB and Bluetooth use the same settings again after
        /// a driver install has emptied the USB key. Values present in both keys are left
        /// alone. Returns true if anything was written, so the caller can ask the drivers
        /// to reload their settings.
        /// </summary>
        public static bool SyncMissingValues()
        {
            if (!OperatingSystem.IsWindows())
                return false;

            bool changed = false;

            try
            {
                using (RegistryKey? usb = OpenParametersForWriting(WudfServicesBase + @"\AmtPtpDeviceUsbUm"))
                using (RegistryKey? bt = OpenParametersForWriting(SystemServicesBase + @"\AmtPtpHidFilter"))
                {
                    // Nothing to sync unless both drivers are installed.
                    if (usb == null || bt == null)
                        return false;

                    foreach (string name in ValueNames)
                    {
                        int? usbValue = GetInt32(usb, name);
                        int? btValue = GetInt32(bt, name);

                        if (usbValue == null && btValue != null)
                        {
                            usb.SetValue(name, btValue.Value);
                            changed = true;
                        }
                        else if (btValue == null && usbValue != null)
                        {
                            bt.SetValue(name, usbValue.Value);
                            changed = true;
                        }
                    }
                }
            }
            catch
            {
                // Best effort: pressing Apply writes both keys anyway.
            }

            return changed;
        }

        private static RegistryKey? OpenParametersForWriting(string serviceKeyPath)
        {
            if (!OperatingSystem.IsWindows())
                return null;

            using (RegistryKey? service = Registry.LocalMachine.OpenSubKey(serviceKeyPath, true))
            {
                return service?.CreateSubKey("Parameters", true);
            }
        }

        private static int? GetInt32(RegistryKey? key, string name)
        {
            if (!OperatingSystem.IsWindows())
                return null;

            try
            {
                if (key?.GetValue(name) is int i)
                    return i;
            }
            catch
            {
            }

            return null;
        }

        private static void Save(string baseKeyPath, string serviceName, TrackpadSettings s)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Windows Registry is only supported on Windows.");

            using (RegistryKey? services = Registry.LocalMachine.OpenSubKey(baseKeyPath, true))
            {
                if (services == null)
                    throw new System.Exception($"Unable to open registry key '{baseKeyPath}' for writing.");

                using (RegistryKey device = services.CreateSubKey(serviceName, true))
                using (RegistryKey parameters = device.CreateSubKey("Parameters", true))
                {
                    WriteValues((name, value) => parameters.SetValue(name, value), s);
                }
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
