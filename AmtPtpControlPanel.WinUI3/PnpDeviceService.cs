using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AmtPtpControlPanel.WinUI3
{
    public sealed class PnpDeviceInfo
    {
        public string InstanceId { get; init; } = "";
        public string FriendlyName { get; init; } = "";
        public string Transport { get; init; } = "Unknown";
        public string Service { get; init; } = "";
        public string DriverVersion { get; init; } = "";
        public string DriverProvider { get; init; } = "";
        public string DriverInfPath { get; init; } = "";
        public bool IsPresent { get; init; }
        public uint StatusFlags { get; init; }
        public uint ProblemCode { get; init; }
        public string StatusSummary { get; init; } = "";
        public string ProblemDescription { get; init; } = "";
        public IReadOnlyList<string> HardwareIds { get; init; } = Array.Empty<string>();
    }

    public sealed class PnpDeviceRestartOutcome
    {
        public string InstanceId { get; init; } = "";
        public string Transport { get; init; } = "";
        public bool Succeeded { get; init; }
        public bool TimedOut { get; init; }
        public string Message { get; init; } = "";
    }

    public sealed class PnpRestartResult
    {
        public IReadOnlyList<PnpDeviceRestartOutcome> Outcomes { get; init; } = Array.Empty<PnpDeviceRestartOutcome>();
        public bool TimedOut { get; init; }
        public int MatchedCount => Outcomes.Count;
        public int SucceededCount => Outcomes.Count(o => o.Succeeded);
        public bool AllSucceeded => Outcomes.Count > 0 && Outcomes.All(o => o.Succeeded) && !TimedOut;
    }

    /// <summary>
    /// Strictly validates hardware IDs and instance IDs against Apple Magic Trackpad 2
    /// identifiers (VID_05AC or VID_004C with PID_0265) so unrelated devices are never touched.
    /// </summary>
    public static class PnpHardwareIdMatcher
    {
        // Matches USB format (VID_05AC, VID_004C) and Bluetooth HID format (VID&0001004C, VID&0002004C).
        private static readonly Regex AppleVidRegex = new Regex(
            @"VID(?:_|&(?:[0-9A-F]{4})?)(?:05AC|004C)(?![0-9A-F])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Strictly matches Magic Trackpad 2 PID 0265 (PID_0265 or PID&0265).
        private static readonly Regex MagicTrackpad2PidRegex = new Regex(
            @"PID(?:_|&)0265(?![0-9A-F])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool IsVerifiedMagicTrackpad2(string? instanceId, IEnumerable<string>? hardwareIds)
        {
            if (MatchesSingleId(instanceId))
                return true;

            if (hardwareIds != null)
            {
                foreach (string id in hardwareIds)
                {
                    if (MatchesSingleId(id))
                        return true;
                }
            }

            return false;
        }

        public static bool MatchesSingleId(string? id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return false;

            return AppleVidRegex.IsMatch(id) && MagicTrackpad2PidRegex.IsMatch(id);
        }

        public static string InferTransport(string? instanceId, IEnumerable<string>? hardwareIds)
        {
            IEnumerable<string> candidates = hardwareIds == null
                ? new[] { instanceId ?? "" }
                : new[] { instanceId ?? "" }.Concat(hardwareIds);

            foreach (string id in candidates)
            {
                if (string.IsNullOrWhiteSpace(id))
                    continue;

                if (id.Contains("004C", StringComparison.OrdinalIgnoreCase) ||
                    id.StartsWith("BTHENUM\\", StringComparison.OrdinalIgnoreCase) ||
                    id.Contains("{00001124-0000-1000-8000-00805F9B34FB}", StringComparison.OrdinalIgnoreCase))
                {
                    return "Bluetooth";
                }

                if (id.Contains("05AC", StringComparison.OrdinalIgnoreCase) ||
                    id.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase))
                {
                    return "USB";
                }
            }

            return "Unknown";
        }

        /// <summary>
        /// Selects the minimal set of present, verified Magic Trackpad 2 device instances to restart
        /// (preferring USB parent nodes over child HID nodes and skipping Col02 null devices when Col01 is present).
        /// </summary>
        public static IReadOnlyList<PnpDeviceInfo> SelectRestartTargets(IEnumerable<PnpDeviceInfo> devices)
        {
            List<PnpDeviceInfo> verifiedPresent = devices
                .Where(d => d.IsPresent && IsVerifiedMagicTrackpad2(d.InstanceId, d.HardwareIds))
                .ToList();

            bool hasUsbParent = verifiedPresent.Any(d =>
                d.InstanceId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase));

            bool hasBtCol01 = verifiedPresent.Any(d =>
                string.Equals(d.Transport, "Bluetooth", StringComparison.OrdinalIgnoreCase) &&
                d.InstanceId.Contains("COL01", StringComparison.OrdinalIgnoreCase));

            List<PnpDeviceInfo> targets = new List<PnpDeviceInfo>();
            foreach (PnpDeviceInfo device in verifiedPresent)
            {
                if (hasUsbParent &&
                    string.Equals(device.Transport, "USB", StringComparison.OrdinalIgnoreCase) &&
                    device.InstanceId.StartsWith("HID\\", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (hasBtCol01 &&
                    string.Equals(device.Transport, "Bluetooth", StringComparison.OrdinalIgnoreCase) &&
                    device.InstanceId.Contains("COL02", StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrEmpty(device.Service))
                {
                    continue;
                }

                targets.Add(device);
            }

            return targets;
        }
    }

    public static class PnpStatusFormatter
    {
        public const uint DN_STARTED = 0x00000008;
        public const uint DN_HAS_PROBLEM = 0x00000400;
        public const uint DN_DISABLEABLE = 0x00002000;

        public static string FormatStatus(bool isPresent, uint statusFlags, uint problemCode)
        {
            if (!isPresent)
                return "Not connected (phantom)";

            if ((statusFlags & DN_HAS_PROBLEM) != 0 || problemCode != 0)
                return $"Problem (Code {problemCode})";

            if ((statusFlags & DN_STARTED) != 0)
                return "Started (OK)";

            return "Stopped";
        }

        public static string FormatProblemCode(uint problemCode)
        {
            return problemCode switch
            {
                0 => "None (0)",
                1 => "Not configured (Code 1)",
                10 => "Device cannot start (Code 10)",
                12 => "Not enough resources (Code 12)",
                14 => "Restart required (Code 14)",
                18 => "Reinstall drivers (Code 18)",
                19 => "Registry configuration error (Code 19)",
                21 => "Device being removed (Code 21)",
                22 => "Disabled (Code 22)",
                24 => "Device not present (Code 24)",
                28 => "Drivers not installed (Code 28)",
                31 => "Device not working properly (Code 31)",
                32 => "Driver service disabled (Code 32)",
                37 => "Driver initialization failed (Code 37)",
                38 => "Previous driver instance still in memory (Code 38)",
                39 => "Cannot load driver (Code 39)",
                43 => "Device stopped due to reported problems (Code 43)",
                45 => "Device not currently connected (Code 45)",
                48 => "Software blocked (Code 48)",
                52 => "Driver signature verification failed (Code 52)",
                _ => $"Code {problemCode}"
            };
        }

        public static string FormatConfigRet(uint cr)
        {
            return cr switch
            {
                0x00000000 => "CR_SUCCESS",
                0x00000005 => "CR_INVALID_DEVNODE",
                0x0000000D => "CR_NO_SUCH_DEVNODE",
                0x0000001A => "CR_BUFFER_SMALL",
                0x00000025 => "CR_NO_SUCH_VALUE",
                0x00000028 => "CR_NOT_DISABLEABLE",
                0x0000002E => "CR_NEED_RESTART",
                0x00000033 => "CR_ACCESS_DENIED",
                _ => $"0x{cr:X8}"
            };
        }
    }

    public static class PnpDeviceService
    {
        private const uint CR_SUCCESS = 0x00000000;
        private const uint CR_BUFFER_SMALL = 0x0000001A;
        private const uint CR_NEED_RESTART = 0x0000002E;

        private const uint CM_GETIDLIST_FILTER_NONE = 0x00000000;
        private const uint CM_LOCATE_DEVNODE_NORMAL = 0x00000000;
        private const uint CM_LOCATE_DEVNODE_PHANTOM = 0x00000001;
        private const uint CM_DISABLE_POLITE = 0x00000000;
        private const uint CM_DISABLE_UI_NOT_OK = 0x00000004;

        [StructLayout(LayoutKind.Sequential)]
        private struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;

            public DEVPROPKEY(Guid fmtid, uint pid)
            {
                this.fmtid = fmtid;
                this.pid = pid;
            }
        }

        private static readonly Guid DevicePropertyGuid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0");
        private static readonly Guid DriverPropertyGuid = new Guid("A8B865DD-2E3D-4094-AD97-E593A70C75D6");

        private static readonly DEVPROPKEY DEVPKEY_Device_DeviceDesc = new DEVPROPKEY(DevicePropertyGuid, 2);
        private static readonly DEVPROPKEY DEVPKEY_Device_HardwareIds = new DEVPROPKEY(DevicePropertyGuid, 3);
        private static readonly DEVPROPKEY DEVPKEY_Device_Service = new DEVPROPKEY(DevicePropertyGuid, 6);
        private static readonly DEVPROPKEY DEVPKEY_Device_FriendlyName = new DEVPROPKEY(DevicePropertyGuid, 14);
        private static readonly DEVPROPKEY DEVPKEY_Device_DriverVersion = new DEVPROPKEY(DriverPropertyGuid, 3);
        private static readonly DEVPROPKEY DEVPKEY_Device_DriverInfPath = new DEVPROPKEY(DriverPropertyGuid, 5);
        private static readonly DEVPROPKEY DEVPKEY_Device_DriverProvider = new DEVPROPKEY(DriverPropertyGuid, 9);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_ID_List_SizeW(
            out uint pulLen,
            string? pszFilter,
            uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_ID_ListW(
            string? pszFilter,
            [Out] char[] buffer,
            uint bufferLen,
            uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Locate_DevNodeW(
            out uint pdnDevInst,
            string pDeviceID,
            uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Get_DevNode_Status(
            out uint pulStatus,
            out uint pulProblemNumber,
            uint dnDevInst,
            uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_DevNode_PropertyW(
            uint dnDevInst,
            ref DEVPROPKEY propertyKey,
            out uint propertyType,
            [Out] byte[]? propertyBuffer,
            ref uint propertyBufferSize,
            uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Disable_DevNode(uint dnDevInst, uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Enable_DevNode(uint dnDevInst, uint ulFlags);

        public static Task<IReadOnlyList<PnpDeviceInfo>> EnumerateTrackpadDevicesAsync(
            CancellationToken cancellationToken = default)
        {
            return Task.Run<IReadOnlyList<PnpDeviceInfo>>(() =>
            {
                if (!OperatingSystem.IsWindows())
                    return Array.Empty<PnpDeviceInfo>();

                return EnumerateTrackpadDevices(cancellationToken);
            }, cancellationToken);
        }

        public static async Task<PnpRestartResult> RestartTrackpadDriversAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            if (!OperatingSystem.IsWindows())
            {
                return new PnpRestartResult();
            }

            IReadOnlyList<PnpDeviceInfo> devices = await EnumerateTrackpadDevicesAsync(cancellationToken);
            IReadOnlyList<PnpDeviceInfo> targets = PnpHardwareIdMatcher.SelectRestartTargets(devices);

            if (targets.Count == 0)
            {
                return new PnpRestartResult();
            }

            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            List<PnpDeviceRestartOutcome> outcomes = new List<PnpDeviceRestartOutcome>();
            bool timedOut = false;

            foreach (PnpDeviceInfo target in targets)
            {
                if (timeoutCts.IsCancellationRequested)
                {
                    timedOut = !cancellationToken.IsCancellationRequested;
                    outcomes.Add(new PnpDeviceRestartOutcome
                    {
                        InstanceId = target.InstanceId,
                        Transport = target.Transport,
                        Succeeded = false,
                        TimedOut = timedOut,
                        Message = timedOut ? "Timed out before restart could begin." : "Cancelled."
                    });
                    continue;
                }

                // Double-check strict hardware ID guardrail right before touching the PnP node.
                if (!PnpHardwareIdMatcher.IsVerifiedMagicTrackpad2(target.InstanceId, target.HardwareIds))
                {
                    outcomes.Add(new PnpDeviceRestartOutcome
                    {
                        InstanceId = target.InstanceId,
                        Transport = target.Transport,
                        Succeeded = false,
                        Message = "Skipped: device did not match verified Magic Trackpad 2 hardware IDs."
                    });
                    continue;
                }

                Task<PnpDeviceRestartOutcome> restartTask = Task.Run(() => RestartSingleDevice(target));
                Task delayTask = Task.Delay(Timeout.Infinite, timeoutCts.Token);
                Task completed = await Task.WhenAny(restartTask, delayTask);

                if (completed == restartTask)
                {
                    outcomes.Add(await restartTask);
                }
                else
                {
                    timedOut = !cancellationToken.IsCancellationRequested;
                    outcomes.Add(new PnpDeviceRestartOutcome
                    {
                        InstanceId = target.InstanceId,
                        Transport = target.Transport,
                        Succeeded = false,
                        TimedOut = timedOut,
                        Message = timedOut
                            ? $"Timed out after {(int)timeout.TotalSeconds}s waiting for PnP restart."
                            : "Cancelled."
                    });
                    break;
                }
            }

            return new PnpRestartResult
            {
                Outcomes = outcomes,
                TimedOut = timedOut
            };
        }

        private static PnpDeviceRestartOutcome RestartSingleDevice(PnpDeviceInfo target)
        {
            uint locateCr = CM_Locate_DevNodeW(out uint devInst, target.InstanceId, CM_LOCATE_DEVNODE_NORMAL);
            if (locateCr != CR_SUCCESS)
            {
                return new PnpDeviceRestartOutcome
                {
                    InstanceId = target.InstanceId,
                    Transport = target.Transport,
                    Succeeded = false,
                    Message = $"Could not locate present device node ({PnpStatusFormatter.FormatConfigRet(locateCr)})."
                };
            }

            uint disableCr = CM_Disable_DevNode(devInst, CM_DISABLE_POLITE | CM_DISABLE_UI_NOT_OK);
            if (disableCr != CR_SUCCESS && disableCr != CR_NEED_RESTART)
            {
                return new PnpDeviceRestartOutcome
                {
                    InstanceId = target.InstanceId,
                    Transport = target.Transport,
                    Succeeded = false,
                    Message = $"CM_Disable_DevNode failed ({PnpStatusFormatter.FormatConfigRet(disableCr)})."
                };
            }

            Thread.Sleep(500);

            uint enableCr = CM_Enable_DevNode(devInst, 0);
            if (enableCr != CR_SUCCESS)
            {
                return new PnpDeviceRestartOutcome
                {
                    InstanceId = target.InstanceId,
                    Transport = target.Transport,
                    Succeeded = false,
                    Message = $"CM_Enable_DevNode failed ({PnpStatusFormatter.FormatConfigRet(enableCr)})."
                };
            }

            string msg = disableCr == CR_NEED_RESTART
                ? "Restarted (Windows indicated a reboot may still be required)."
                : "Restarted successfully.";

            return new PnpDeviceRestartOutcome
            {
                InstanceId = target.InstanceId,
                Transport = target.Transport,
                Succeeded = true,
                Message = msg
            };
        }

        private static IReadOnlyList<PnpDeviceInfo> EnumerateTrackpadDevices(CancellationToken cancellationToken)
        {
            List<string> allDeviceIds = GetAllDeviceIds();
            List<PnpDeviceInfo> matched = new List<PnpDeviceInfo>();

            foreach (string instanceId in allDeviceIds)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Fast pre-filter: only inspect devices whose instance ID mentions PID 0265 or Apple VID.
                if (!instanceId.Contains("0265", StringComparison.OrdinalIgnoreCase) &&
                    !instanceId.Contains("05AC", StringComparison.OrdinalIgnoreCase) &&
                    !instanceId.Contains("004C", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool isPresent = CM_Locate_DevNodeW(out uint devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS;
                if (!isPresent)
                {
                    if (CM_Locate_DevNodeW(out devInst, instanceId, CM_LOCATE_DEVNODE_PHANTOM) != CR_SUCCESS)
                        continue;
                }

                IReadOnlyList<string> hardwareIds = GetMultiStringProperty(devInst, DEVPKEY_Device_HardwareIds);
                if (!PnpHardwareIdMatcher.IsVerifiedMagicTrackpad2(instanceId, hardwareIds))
                    continue;

                uint statusFlags = 0;
                uint problemCode = 0;
                if (isPresent)
                {
                    CM_Get_DevNode_Status(out statusFlags, out problemCode, devInst, 0);
                }

                string friendlyName = GetStringProperty(devInst, DEVPKEY_Device_FriendlyName);
                if (string.IsNullOrWhiteSpace(friendlyName))
                    friendlyName = GetStringProperty(devInst, DEVPKEY_Device_DeviceDesc);
                if (string.IsNullOrWhiteSpace(friendlyName))
                    friendlyName = "Apple Magic Trackpad 2";

                string service = GetStringProperty(devInst, DEVPKEY_Device_Service);
                string driverVersion = GetStringProperty(devInst, DEVPKEY_Device_DriverVersion);
                string driverProvider = GetStringProperty(devInst, DEVPKEY_Device_DriverProvider);
                string driverInfPath = GetStringProperty(devInst, DEVPKEY_Device_DriverInfPath);
                string transport = PnpHardwareIdMatcher.InferTransport(instanceId, hardwareIds);

                matched.Add(new PnpDeviceInfo
                {
                    InstanceId = instanceId,
                    FriendlyName = friendlyName,
                    Transport = transport,
                    Service = service,
                    DriverVersion = driverVersion,
                    DriverProvider = driverProvider,
                    DriverInfPath = driverInfPath,
                    IsPresent = isPresent,
                    StatusFlags = statusFlags,
                    ProblemCode = problemCode,
                    StatusSummary = PnpStatusFormatter.FormatStatus(isPresent, statusFlags, problemCode),
                    ProblemDescription = PnpStatusFormatter.FormatProblemCode(problemCode),
                    HardwareIds = hardwareIds
                });
            }

            return matched
                .OrderByDescending(d => d.IsPresent)
                .ThenBy(d => d.Transport, StringComparer.OrdinalIgnoreCase)
                .ThenBy(d => d.InstanceId, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static List<string> GetAllDeviceIds()
        {
            List<string> results = new List<string>();

            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (CM_Get_Device_ID_List_SizeW(out uint length, null, CM_GETIDLIST_FILTER_NONE) != CR_SUCCESS || length == 0)
                    return results;

                char[] buffer = new char[length + 2];
                uint cr = CM_Get_Device_ID_ListW(null, buffer, (uint)buffer.Length, CM_GETIDLIST_FILTER_NONE);
                if (cr == CR_BUFFER_SMALL)
                    continue;

                if (cr != CR_SUCCESS)
                    return results;

                int start = 0;
                for (int i = 0; i < buffer.Length; i++)
                {
                    if (buffer[i] == '\0')
                    {
                        if (i == start)
                            break;

                        results.Add(new string(buffer, start, i - start));
                        start = i + 1;
                    }
                }

                break;
            }

            return results;
        }

        private static string GetStringProperty(uint devInst, DEVPROPKEY key)
        {
            uint size = 0;
            uint cr = CM_Get_DevNode_PropertyW(devInst, ref key, out _, null, ref size, 0);
            if (cr != CR_BUFFER_SMALL || size == 0)
                return "";

            byte[] buffer = new byte[size];
            cr = CM_Get_DevNode_PropertyW(devInst, ref key, out _, buffer, ref size, 0);
            if (cr != CR_SUCCESS)
                return "";

            return Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0');
        }

        private static IReadOnlyList<string> GetMultiStringProperty(uint devInst, DEVPROPKEY key)
        {
            uint size = 0;
            uint cr = CM_Get_DevNode_PropertyW(devInst, ref key, out _, null, ref size, 0);
            if (cr != CR_BUFFER_SMALL || size == 0)
                return Array.Empty<string>();

            byte[] buffer = new byte[size];
            cr = CM_Get_DevNode_PropertyW(devInst, ref key, out _, buffer, ref size, 0);
            if (cr != CR_SUCCESS)
                return Array.Empty<string>();

            string raw = Encoding.Unicode.GetString(buffer, 0, (int)size);
            return raw.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }
    }
}
