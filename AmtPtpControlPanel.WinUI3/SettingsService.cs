using System;
using System.Collections.Generic;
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
                    int Get(string name, int fallback) => GetInt32(usb, name) ?? GetInt32(bt, name) ?? fallback;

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
            }
            catch
            {
                // Fall back to defaults if the driver parameters cannot be read.
            }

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
                    parameters.SetValue("ButtonDisabled", s.ButtonDisabled);
                    parameters.SetValue("FeedbackClick", s.FeedbackClick);
                    parameters.SetValue("FeedbackRelease", s.FeedbackRelease);
                    parameters.SetValue("StopPressure", s.StopPressure);
                    parameters.SetValue("StopSize", s.StopSize);
                    parameters.SetValue("IgnoreButtonFinger", s.IgnoreButtonFinger);
                    parameters.SetValue("IgnoreNearFingers", s.IgnoreNearFingers);
                    parameters.SetValue("PalmRejection", s.PalmRejection);
                    parameters.SetValue("InvertMovement", s.InvertMovement);
                    parameters.SetValue("AllowNonAdminAccess", s.AllowNonAdminAccess);
                    parameters.SetValue("ThreeFingerDrag", s.ThreeFingerDrag);
                    parameters.SetValue("ThreeFingerDragReleaseDelayMs", s.ThreeFingerDragReleaseDelayMs);
                }
            }
        }
    }
}
