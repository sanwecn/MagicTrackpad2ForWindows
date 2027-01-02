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

    public enum PnpDeviceDisabledState
    {
        NotDisabled = 0,
        Unknown = 1,
        ConfirmedDisabled = 2
    }

    public sealed class PnpDeviceRestartOutcome
    {
        public string InstanceId { get; init; } = "";
        public string Transport { get; init; } = "";
        public bool Succeeded { get; init; }
        public bool TimedOut { get; init; }
        public PnpDeviceDisabledState DisabledState { get; init; } = PnpDeviceDisabledState.NotDisabled;
        public bool RemainsDisabled => DisabledState == PnpDeviceDisabledState.ConfirmedDisabled;
        public bool DisabledStateUnknown => DisabledState == PnpDeviceDisabledState.Unknown;
        public bool RequiresReboot { get; init; }
        public bool WorkerStillRunning { get; init; }
        public int EnableAttempts { get; init; }
        public string Message { get; init; } = "";
        public string RecoveryGuidance { get; init; } = "";
    }

    public sealed class PnpRestartResult
    {
        public IReadOnlyList<PnpDeviceRestartOutcome> Outcomes { get; init; } = Array.Empty<PnpDeviceRestartOutcome>();
        public bool TimedOut { get; init; }
        public bool AlreadyInProgress { get; init; }
        public bool WorkerStillRunning { get; init; }
        public bool RequiresElevation { get; init; }
        public int MatchedCount => Outcomes.Count;
        public int SucceededCount => Outcomes.Count(o => o.Succeeded);
        public bool AnyRemainsDisabled => Outcomes.Any(o => o.RemainsDisabled);
        public bool AnyDisabledStateUnknown => Outcomes.Any(o => o.DisabledStateUnknown);
        public bool AnyRequiresReboot => Outcomes.Any(o => o.RequiresReboot);
        public bool AllSucceeded =>
            !RequiresElevation &&
            !AlreadyInProgress &&
            !WorkerStillRunning &&
            Outcomes.Count > 0 &&
            Outcomes.All(o => o.Succeeded) &&
            !TimedOut &&
            !AnyRemainsDisabled &&
            !AnyDisabledStateUnknown;
    }

    public enum PnpDeviceProperty
    {
        Service,
        DriverVersion,
        DriverInfSection,
        DriverInfPath,
        DriverProvider,
        FriendlyName,
        DeviceDesc
    }

    public sealed class PnpDriverVersionQueryResult
    {
        public string? DriverVersion { get; init; }
        public bool MatchedPresentDevice { get; init; }
        public string? ErrorCode { get; init; }
        public string? ErrorMessage { get; init; }
        public bool HasError => !string.IsNullOrEmpty(ErrorCode) || !string.IsNullOrEmpty(ErrorMessage);
    }

    public interface IPnpBackend
    {
        uint LocateDevNode(string instanceId, uint flags, out uint devInst);
        uint DisableDevNode(uint devInst, uint flags);
        uint EnableDevNode(uint devInst, uint flags);
        uint GetDevNodeStatus(uint devInst, out uint statusFlags, out uint problemCode);
        void Sleep(int milliseconds, CancellationToken cancellationToken);
        IReadOnlyList<string> GetDeviceIds(string? filter, uint flags);
        string GetDeviceStringProperty(uint devInst, PnpDeviceProperty property);
    }

    public sealed class PnpRestartOptions
    {
        public static PnpRestartOptions Default { get; } = new PnpRestartOptions();

        public int MaxEnableRetries { get; init; } = 3;
        public int PostDisableDelayMs { get; init; } = 500;
        public int EnableRetryDelayMs { get; init; } = 500;
        public TimeSpan RecoveryBudget { get; init; } = TimeSpan.FromSeconds(5);
        public TimeSpan TimeoutGracePeriod { get; init; } = TimeSpan.FromMilliseconds(250);
        public Func<bool>? IsElevatedCheck { get; init; }
    }

    internal sealed class TargetRestartProgress
    {
        private int _phase; // 0 = NotStarted, 1 = DisableInFlight, 2 = DisableConfirmed, 3 = FinishedNotDisabled

        public void MarkDisableInFlight() => Volatile.Write(ref _phase, 1);
        public void MarkDisableConfirmed() => Volatile.Write(ref _phase, 2);
        public void MarkFinishedNotDisabled() => Volatile.Write(ref _phase, 3);

        public bool IsDisableConfirmed => Volatile.Read(ref _phase) == 2;
    }

    /// <summary>
    /// Coordinates single-flight PnP driver restarts so a second restart cannot begin while
    /// a previous PnP worker thread is still running (even after the caller's timeout elapses).
    /// </summary>
    public sealed class PnpRestartCoordinator
    {
        private readonly object _gate = new object();
        private readonly Func<bool>? _isElevatedCheck;
        private bool _isRunning;
        private TaskCompletionSource<bool>? _idleTcs;

        public PnpRestartCoordinator(Func<bool>? isElevatedCheck = null)
        {
            _isElevatedCheck = isElevatedCheck;
        }

        public bool IsRestartInProgress
        {
            get
            {
                lock (_gate)
                {
                    return _isRunning;
                }
            }
        }

        public Task WaitForIdleAsync(CancellationToken cancellationToken = default)
        {
            Task? waitTask;
            lock (_gate)
            {
                if (!_isRunning || _idleTcs == null)
                    return Task.CompletedTask;

                waitTask = _idleTcs.Task;
            }

            return cancellationToken.CanBeCanceled
                ? waitTask.WaitAsync(cancellationToken)
                : waitTask;
        }

        public Task<PnpRestartResult> RestartTrackpadDriversAsync(
            IReadOnlyList<PnpDeviceInfo> candidateDevices,
            TimeSpan timeout,
            IPnpBackend pnpBackend,
            PnpRestartOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (pnpBackend == null)
                throw new ArgumentNullException(nameof(pnpBackend));

            PnpRestartOptions effectiveOptions = options ?? PnpRestartOptions.Default;
            return RestartTrackpadDriversCoreAsync(
                candidateDevices,
                timeout,
                effectiveOptions,
                (target, progress, token) => PnpDeviceService.RestartSingleDevice(target, pnpBackend, effectiveOptions, progress, token),
                cancellationToken);
        }

        public Task<PnpRestartResult> RestartTrackpadDriversAsync(
            IReadOnlyList<PnpDeviceInfo> candidateDevices,
            TimeSpan timeout,
            Func<PnpDeviceInfo, PnpDeviceRestartOutcome> restartExecutor,
            PnpRestartOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (restartExecutor == null)
                throw new ArgumentNullException(nameof(restartExecutor));

            PnpRestartOptions effectiveOptions = options ?? PnpRestartOptions.Default;
            return RestartTrackpadDriversCoreAsync(
                candidateDevices,
                timeout,
                effectiveOptions,
                (target, _, _) => restartExecutor(target),
                cancellationToken);
        }

        private bool TryEnterGuard()
        {
            lock (_gate)
            {
                if (_isRunning)
                    return false;

                _isRunning = true;
                _idleTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                return true;
            }
        }

        private void ReleaseGuard()
        {
            TaskCompletionSource<bool>? idleTcs;
            lock (_gate)
            {
                _isRunning = false;
                idleTcs = _idleTcs;
                _idleTcs = null;
            }

            idleTcs?.TrySetResult(true);
        }

        internal async Task<PnpRestartResult> RestartTrackpadDriversCoreAsync(
            IReadOnlyList<PnpDeviceInfo> candidateDevices,
            TimeSpan timeout,
            PnpRestartOptions options,
            Func<PnpDeviceInfo, TargetRestartProgress, CancellationToken, PnpDeviceRestartOutcome> executor,
            CancellationToken cancellationToken)
        {
            Func<bool>? elevationCheck = options.IsElevatedCheck ?? _isElevatedCheck;
            if (elevationCheck != null && !elevationCheck())
            {
                return new PnpRestartResult
                {
                    RequiresElevation = true
                };
            }

            if (!TryEnterGuard())
            {
                return new PnpRestartResult
                {
                    AlreadyInProgress = true,
                    WorkerStillRunning = true
                };
            }

            Task? lingeringWorkerTask = null;
            try
            {
                IReadOnlyList<PnpDeviceInfo> targets = PnpHardwareIdMatcher.SelectRestartTargets(candidateDevices);

                if (targets.Count == 0)
                {
                    return new PnpRestartResult();
                }

                using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(timeout);

                List<PnpDeviceRestartOutcome> outcomes = new List<PnpDeviceRestartOutcome>();
                bool timedOut = false;
                bool workerStillRunning = false;

                foreach (PnpDeviceInfo target in targets)
                {
                    if (timeoutCts.IsCancellationRequested)
                    {
                        bool targetTimedOut = !cancellationToken.IsCancellationRequested;
                        if (targetTimedOut)
                            timedOut = true;

                        outcomes.Add(new PnpDeviceRestartOutcome
                        {
                            InstanceId = target.InstanceId,
                            Transport = target.Transport,
                            Succeeded = false,
                            TimedOut = targetTimedOut,
                            DisabledState = PnpDeviceDisabledState.NotDisabled,
                            Message = targetTimedOut ? "Timed out before restart could begin." : "Cancelled."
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
                            DisabledState = PnpDeviceDisabledState.NotDisabled,
                            Message = "Skipped: device did not match verified Magic Trackpad 2 hardware IDs."
                        });
                        continue;
                    }

                    TargetRestartProgress progress = new TargetRestartProgress();
                    Task<PnpDeviceRestartOutcome> restartTask = Task.Run(() => executor(target, progress, timeoutCts.Token));
                    Task delayTask = Task.Delay(Timeout.Infinite, timeoutCts.Token);
                    Task completed = await Task.WhenAny(restartTask, delayTask);

                    if (completed == restartTask)
                    {
                        PnpDeviceRestartOutcome outcome = await restartTask;
                        if (outcome.TimedOut)
                            timedOut = true;
                        outcomes.Add(outcome);
                    }
                    else
                    {
                        bool outerTimedOut = !cancellationToken.IsCancellationRequested;
                        TimeSpan grace = options.TimeoutGracePeriod > TimeSpan.Zero
                            ? options.TimeoutGracePeriod
                            : TimeSpan.FromMilliseconds(250);
                        TimeSpan recoveryBudget = options.RecoveryBudget > TimeSpan.Zero
                            ? options.RecoveryBudget
                            : TimeSpan.Zero;

                        bool disableAlreadyConfirmed = progress.IsDisableConfirmed;
                        TimeSpan initialWait = disableAlreadyConfirmed && recoveryBudget > TimeSpan.Zero
                            ? recoveryBudget + grace
                            : grace;

                        if (await Task.WhenAny(restartTask, Task.Delay(initialWait)) == restartTask)
                        {
                            PnpDeviceRestartOutcome finishedOutcome = await restartTask;
                            if (finishedOutcome.TimedOut)
                                timedOut = true;
                            outcomes.Add(finishedOutcome);
                            continue;
                        }

                        // If disable became confirmed during the initial grace window, give recovery its own bounded budget to finish.
                        if (!disableAlreadyConfirmed && progress.IsDisableConfirmed && recoveryBudget > TimeSpan.Zero &&
                            await Task.WhenAny(restartTask, Task.Delay(recoveryBudget)) == restartTask)
                        {
                            PnpDeviceRestartOutcome finishedOutcome = await restartTask;
                            if (finishedOutcome.TimedOut)
                                timedOut = true;
                            outcomes.Add(finishedOutcome);
                            continue;
                        }

                        lingeringWorkerTask = restartTask;
                        workerStillRunning = true;
                        if (outerTimedOut)
                            timedOut = true;

                        bool confirmedDisabled = progress.IsDisableConfirmed;
                        PnpDeviceDisabledState disabledState = confirmedDisabled
                            ? PnpDeviceDisabledState.ConfirmedDisabled
                            : PnpDeviceDisabledState.Unknown;

                        outcomes.Add(new PnpDeviceRestartOutcome
                        {
                            InstanceId = target.InstanceId,
                            Transport = target.Transport,
                            Succeeded = false,
                            TimedOut = outerTimedOut,
                            DisabledState = disabledState,
                            WorkerStillRunning = true,
                            Message = confirmedDisabled
                                ? (outerTimedOut
                                    ? $"Device was disabled, then timed out after {(int)timeout.TotalSeconds}s waiting for PnP re-enable recovery (worker is still finishing in the background)."
                                    : "Device was disabled, then cancelled while waiting for PnP re-enable recovery (worker is still finishing in the background).")
                                : (outerTimedOut
                                    ? $"Timed out after {(int)timeout.TotalSeconds}s before disable was confirmed (device state is unknown; worker is still finishing in the background)."
                                    : "Cancelled before disable was confirmed (device state is unknown; worker is still finishing in the background)."),
                            RecoveryGuidance = confirmedDisabled
                                ? PnpDeviceService.BuildDisabledRecoveryGuidance(target)
                                : PnpDeviceService.BuildUnknownStateRecoveryGuidance(target)
                        });
                        break;
                    }
                }

                return new PnpRestartResult
                {
                    Outcomes = outcomes,
                    TimedOut = timedOut,
                    WorkerStillRunning = workerStillRunning
                };
            }
            finally
            {
                if (lingeringWorkerTask == null || lingeringWorkerTask.IsCompleted)
                {
                    ReleaseGuard();
                }
                else
                {
                    _ = lingeringWorkerTask.ContinueWith(
                        _ => ReleaseGuard(),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        }
    }

    /// <summary>
    /// Strictly validates hardware IDs and instance IDs against the exact supported Apple Magic Trackpad 2
    /// interface and HID collection IDs from AmtPtpDevice_AMD64.inf / AmtPtpDevice_ARM64.inf
    /// (Lightning PID 0265 and USB-C PID 0324) so composite siblings and unrelated devices are never touched.
    /// </summary>
    public static class PnpHardwareIdMatcher
    {
        public static readonly IReadOnlyList<string> SupportedHardwareIds = new[]
        {
            @"USB\VID_05AC&PID_0265&MI_01",
            @"USB\VID_05AC&PID_0324&MI_01",
            @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0265&COL01",
            @"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&0324&COL01"
        };

        // Exact supported USB Precision Touchpad interface (MI_01) for Lightning (0265) and USB-C (0324).
        // Accepts optional &REV_xxxx revision segment and optional \<instance> suffix on PnP instance IDs.
        private static readonly Regex SupportedUsbInterfaceRegex = new Regex(
            @"^USB\\VID_05AC&PID_(?:0265|0324)(?:&REV_[0-9A-F]{4})?&MI_01(?:\\[^\\]+)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Exact supported Bluetooth HID filter collection (Col01) for Lightning (0265) and USB-C (0324).
        // Excludes Col02 (AmtPtpHidFilter_NullDevice), BTHENUM parent nodes, and unrelated HID devices.
        private static readonly Regex SupportedBtCollectionRegex = new Regex(
            @"^HID\\\{00001124-0000-1000-8000-00805F9B34FB\}_VID&0001004C_PID&(?:0265|0324)(?:&REV_[0-9A-F]{4})?&COL01(?:\\[^\\]+)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        internal static bool IsBluetoothTrackpad(string instanceId) =>
            SupportedBtCollectionRegex.IsMatch(instanceId);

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

            string trimmed = id.Trim();
            return SupportedUsbInterfaceRegex.IsMatch(trimmed) ||
                   SupportedBtCollectionRegex.IsMatch(trimmed);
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

                string trimmed = id.Trim();
                if (SupportedBtCollectionRegex.IsMatch(trimmed))
                    return "Bluetooth";

                if (SupportedUsbInterfaceRegex.IsMatch(trimmed))
                    return "USB";

                if (trimmed.Contains("004C", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("BTHENUM\\", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Contains("{00001124-0000-1000-8000-00805F9B34FB}", StringComparison.OrdinalIgnoreCase))
                {
                    return "Bluetooth";
                }

                if (trimmed.Contains("05AC", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase))
                {
                    return "USB";
                }
            }

            return "Unknown";
        }

        /// <summary>
        /// Selects the deduplicated set of present, exact-function Magic Trackpad 2 device instances
        /// (USB MI_01 and Bluetooth Col01 for PID 0265 and PID 0324) eligible for restart.
        /// </summary>
        public static IReadOnlyList<PnpDeviceInfo> SelectRestartTargets(IEnumerable<PnpDeviceInfo> devices)
        {
            List<PnpDeviceInfo> targets = new List<PnpDeviceInfo>();
            HashSet<string> seenInstanceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (PnpDeviceInfo device in devices)
            {
                if (!device.IsPresent)
                    continue;

                if (!IsVerifiedMagicTrackpad2(device.InstanceId, device.HardwareIds))
                    continue;

                if (!string.IsNullOrWhiteSpace(device.InstanceId) && !seenInstanceIds.Add(device.InstanceId))
                    continue;

                targets.Add(device);
            }

            return targets;
        }

        public static string FormatRestartTargetLine(PnpDeviceInfo target)
        {
            string name = string.IsNullOrWhiteSpace(target.FriendlyName)
                ? "Apple Magic Trackpad 2"
                : target.FriendlyName;
            string serviceSuffix = string.IsNullOrWhiteSpace(target.Service)
                ? ""
                : $" ({target.Service})";
            return $"• [{target.Transport}] {name}{serviceSuffix}\n  {target.InstanceId}";
        }

        public static string FormatRestartTargetsPreview(IReadOnlyList<PnpDeviceInfo> targets)
        {
            if (targets.Count == 0)
                return "";

            return string.Join("\n", targets.Select(FormatRestartTargetLine));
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
                0x00000022 => "CR_NEED_RESTART",
                0x00000025 => "CR_NO_SUCH_VALUE",
                0x00000028 => "CR_NOT_DISABLEABLE",
                0x0000002E => "CR_NO_SUCH_REGISTRY_KEY",
                0x00000033 => "CR_ACCESS_DENIED",
                _ => $"0x{cr:X8}"
            };
        }
    }

    public static class PnpDeviceService
    {
        public const uint CR_SUCCESS = 0x00000000;
        public const uint CR_INVALID_DEVNODE = 0x00000005;
        public const uint CR_NO_SUCH_DEVNODE = 0x0000000D;
        private const uint CR_BUFFER_SMALL = 0x0000001A;
        public const uint CR_NEED_RESTART = 0x00000022;
        public const uint CR_NOT_DISABLEABLE = 0x00000028;
        public const uint CR_NO_SUCH_REGISTRY_KEY = 0x0000002E;
        public const uint CR_ACCESS_DENIED = 0x00000033;
        public const uint CM_PROB_NEED_RESTART = 14;

        private const uint CM_GETIDLIST_FILTER_NONE = 0x00000000;
        private const uint CM_GETIDLIST_FILTER_ENUMERATOR = 0x00000001;
        public const uint CM_GETIDLIST_FILTER_PRESENT = 0x00000100;
        public const uint CM_GETIDLIST_FILTER_CLASS = 0x00000200;
        public const string HidClassGuidString = "{745a17a0-74d3-11d0-b6fe-00a0c90f57da}";
        private const uint DEVPROP_TYPE_BYTE = 0x00000003;
        public const uint CM_LOCATE_DEVNODE_NORMAL = 0x00000000;
        public const uint CM_LOCATE_DEVNODE_PHANTOM = 0x00000001;
        public const uint CM_DISABLE_POLITE = 0x00000000;
        public const uint CM_DISABLE_UI_NOT_OK = 0x00000004;

        private sealed class NativePnpBackend : IPnpBackend
        {
            public static readonly NativePnpBackend Instance = new NativePnpBackend();

            public uint LocateDevNode(string instanceId, uint flags, out uint devInst)
            {
                return CM_Locate_DevNodeW(out devInst, instanceId, flags);
            }

            public uint DisableDevNode(uint devInst, uint flags)
            {
                return CM_Disable_DevNode(devInst, flags);
            }

            public uint EnableDevNode(uint devInst, uint flags)
            {
                return CM_Enable_DevNode(devInst, flags);
            }

            public uint GetDevNodeStatus(uint devInst, out uint statusFlags, out uint problemCode)
            {
                return CM_Get_DevNode_Status(out statusFlags, out problemCode, devInst, 0);
            }

            public void Sleep(int milliseconds, CancellationToken cancellationToken)
            {
                if (milliseconds <= 0)
                    return;

                cancellationToken.WaitHandle.WaitOne(milliseconds);
            }

            public IReadOnlyList<string> GetDeviceIds(string? filter, uint flags)
            {
                return PnpDeviceService.GetDeviceIds(filter, flags);
            }

            public string GetDeviceStringProperty(uint devInst, PnpDeviceProperty property)
            {
                return GetStringProperty(devInst, MapPropertyKey(property));
            }
        }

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

        private static readonly DEVPROPKEY BluetoothBatteryLevel = new DEVPROPKEY(
            new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), 2);
        private static readonly DEVPROPKEY DEVPKEY_Device_DeviceDesc = new DEVPROPKEY(DevicePropertyGuid, 2);
        private static readonly DEVPROPKEY DEVPKEY_Device_HardwareIds = new DEVPROPKEY(DevicePropertyGuid, 3);
        private static readonly DEVPROPKEY DEVPKEY_Device_Service = new DEVPROPKEY(DevicePropertyGuid, 6);
        private static readonly DEVPROPKEY DEVPKEY_Device_FriendlyName = new DEVPROPKEY(DevicePropertyGuid, 14);
        private static readonly DEVPROPKEY DEVPKEY_Device_DriverVersion = new DEVPROPKEY(DriverPropertyGuid, 3);
        private static readonly DEVPROPKEY DEVPKEY_Device_DriverInfPath = new DEVPROPKEY(DriverPropertyGuid, 5);
        private static readonly DEVPROPKEY DEVPKEY_Device_DriverInfSection = new DEVPROPKEY(DriverPropertyGuid, 6);
        private static readonly DEVPROPKEY DEVPKEY_Device_DriverProvider = new DEVPROPKEY(DriverPropertyGuid, 9);

        private static DEVPROPKEY MapPropertyKey(PnpDeviceProperty property) => property switch
        {
            PnpDeviceProperty.Service => DEVPKEY_Device_Service,
            PnpDeviceProperty.DriverVersion => DEVPKEY_Device_DriverVersion,
            PnpDeviceProperty.DriverInfSection => DEVPKEY_Device_DriverInfSection,
            PnpDeviceProperty.DriverInfPath => DEVPKEY_Device_DriverInfPath,
            PnpDeviceProperty.DriverProvider => DEVPKEY_Device_DriverProvider,
            PnpDeviceProperty.FriendlyName => DEVPKEY_Device_FriendlyName,
            PnpDeviceProperty.DeviceDesc => DEVPKEY_Device_DeviceDesc,
            _ => throw new ArgumentOutOfRangeException(nameof(property), property, "Unsupported PnP device property.")
        };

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

        private static readonly PnpRestartCoordinator DefaultCoordinator = new PnpRestartCoordinator();

        public static bool IsRestartInProgress => DefaultCoordinator.IsRestartInProgress;

        public static Task WaitForActiveRestartToExitAsync(CancellationToken cancellationToken = default)
        {
            return DefaultCoordinator.WaitForIdleAsync(cancellationToken);
        }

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

        /// <summary>
        /// Queries PnP (via <see cref="IPnpBackend"/>) for an installed AmtPtp HIDClass driver node,
        /// preferring currently present devices and falling back to non-present (disconnected) nodes.
        /// </summary>
        public static PnpDriverVersionQueryResult QueryInstalledDriverVersion(
            IPnpBackend? pnpBackend = null,
            Action<string, Exception>? onError = null)
        {
            if (pnpBackend == null && !OperatingSystem.IsWindows())
            {
                return new PnpDriverVersionQueryResult();
            }

            IPnpBackend backend = pnpBackend ?? NativePnpBackend.Instance;
            try
            {
                string? presentVersion = QueryDriverVersionFromBackend(
                    backend,
                    CM_GETIDLIST_FILTER_CLASS | CM_GETIDLIST_FILTER_PRESENT,
                    CM_LOCATE_DEVNODE_NORMAL);
                if (!string.IsNullOrWhiteSpace(presentVersion))
                {
                    return new PnpDriverVersionQueryResult
                    {
                        DriverVersion = presentVersion,
                        MatchedPresentDevice = true
                    };
                }

                string? installedVersion = QueryDriverVersionFromBackend(
                    backend,
                    CM_GETIDLIST_FILTER_CLASS,
                    CM_LOCATE_DEVNODE_PHANTOM);
                if (!string.IsNullOrWhiteSpace(installedVersion))
                {
                    return new PnpDriverVersionQueryResult
                    {
                        DriverVersion = installedVersion,
                        MatchedPresentDevice = false
                    };
                }

                return new PnpDriverVersionQueryResult();
            }
            catch (Exception ex)
            {
                onError?.Invoke("QueryInstalledDriverVersion", ex);
                return new PnpDriverVersionQueryResult
                {
                    ErrorCode = ex.GetType().Name,
                    ErrorMessage = DiagnosticRedactor.Redact(ex.Message)
                };
            }
        }

        private static string? QueryDriverVersionFromBackend(
            IPnpBackend backend,
            uint idListFlags,
            uint locateFlags)
        {
            IReadOnlyList<string> deviceIds = backend.GetDeviceIds(HidClassGuidString, idListFlags);
            foreach (string instanceId in deviceIds)
            {
                if (string.IsNullOrWhiteSpace(instanceId))
                    continue;

                if (backend.LocateDevNode(instanceId, locateFlags, out uint devInst) != CR_SUCCESS)
                    continue;

                string infSection = backend.GetDeviceStringProperty(devInst, PnpDeviceProperty.DriverInfSection);
                string service = backend.GetDeviceStringProperty(devInst, PnpDeviceProperty.Service);

                bool isAmtPtp =
                    (!string.IsNullOrEmpty(infSection) && infSection.StartsWith("AmtPtp", StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(service) && service.StartsWith("AmtPtp", StringComparison.OrdinalIgnoreCase));

                if (!isAmtPtp)
                    continue;

                string driverVersion = backend.GetDeviceStringProperty(devInst, PnpDeviceProperty.DriverVersion);
                if (!string.IsNullOrWhiteSpace(driverVersion))
                    return driverVersion.Trim();
            }

            return null;
        }

        public static async Task<PnpRestartResult> RestartTrackpadDriversAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            if (!OperatingSystem.IsWindows())
            {
                return new PnpRestartResult();
            }

            if (!ElevationHelper.IsRunningAsAdministrator())
            {
                return new PnpRestartResult
                {
                    RequiresElevation = true
                };
            }

            if (DefaultCoordinator.IsRestartInProgress)
            {
                return new PnpRestartResult
                {
                    AlreadyInProgress = true,
                    WorkerStillRunning = true
                };
            }

            IReadOnlyList<PnpDeviceInfo> devices = await EnumerateTrackpadDevicesAsync(cancellationToken);
            return await RestartTrackpadDriversAsync(devices, timeout, restartExecutor: null, cancellationToken);
        }

        public static async Task<PnpRestartResult> RestartTrackpadDriversAsync(
            IReadOnlyList<PnpDeviceInfo> candidateDevices,
            TimeSpan timeout,
            Func<PnpDeviceInfo, PnpDeviceRestartOutcome>? restartExecutor = null,
            CancellationToken cancellationToken = default)
        {
            if (restartExecutor == null)
            {
                if (!OperatingSystem.IsWindows())
                {
                    return new PnpRestartResult();
                }

                if (!ElevationHelper.IsRunningAsAdministrator())
                {
                    return new PnpRestartResult
                    {
                        RequiresElevation = true
                    };
                }

                return await DefaultCoordinator.RestartTrackpadDriversAsync(
                    candidateDevices,
                    timeout,
                    NativePnpBackend.Instance,
                    new PnpRestartOptions
                    {
                        IsElevatedCheck = ElevationHelper.IsRunningAsAdministrator
                    },
                    cancellationToken);
            }

            return await DefaultCoordinator.RestartTrackpadDriversAsync(
                candidateDevices,
                timeout,
                restartExecutor,
                PnpRestartOptions.Default,
                cancellationToken);
        }

        public static Task<PnpRestartResult> RestartTrackpadDriversAsync(
            IReadOnlyList<PnpDeviceInfo> candidateDevices,
            TimeSpan timeout,
            IPnpBackend pnpBackend,
            PnpRestartOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return DefaultCoordinator.RestartTrackpadDriversAsync(
                candidateDevices,
                timeout,
                pnpBackend,
                options,
                cancellationToken);
        }

        internal static PnpDeviceRestartOutcome RestartSingleDevice(
            PnpDeviceInfo target,
            IPnpBackend backend,
            PnpRestartOptions options,
            TargetRestartProgress? progress,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new PnpDeviceRestartOutcome
                {
                    InstanceId = target.InstanceId,
                    Transport = target.Transport,
                    Succeeded = false,
                    TimedOut = true,
                    DisabledState = PnpDeviceDisabledState.NotDisabled,
                    EnableAttempts = 0,
                    Message = "Cancelled or timed out before locating device node."
                };
            }

            uint locateCr = backend.LocateDevNode(target.InstanceId, CM_LOCATE_DEVNODE_NORMAL, out uint devInst);
            if (locateCr != CR_SUCCESS)
            {
                return new PnpDeviceRestartOutcome
                {
                    InstanceId = target.InstanceId,
                    Transport = target.Transport,
                    Succeeded = false,
                    DisabledState = PnpDeviceDisabledState.NotDisabled,
                    EnableAttempts = 0,
                    Message = $"Could not locate present device node ({PnpStatusFormatter.FormatConfigRet(locateCr)})."
                };
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return new PnpDeviceRestartOutcome
                {
                    InstanceId = target.InstanceId,
                    Transport = target.Transport,
                    Succeeded = false,
                    TimedOut = true,
                    DisabledState = PnpDeviceDisabledState.NotDisabled,
                    EnableAttempts = 0,
                    Message = "Cancelled or timed out before disabling device node."
                };
            }

            progress?.MarkDisableInFlight();
            uint disableCr = backend.DisableDevNode(devInst, CM_DISABLE_POLITE | CM_DISABLE_UI_NOT_OK);
            if (disableCr != CR_SUCCESS && disableCr != CR_NEED_RESTART)
            {
                progress?.MarkFinishedNotDisabled();
                return new PnpDeviceRestartOutcome
                {
                    InstanceId = target.InstanceId,
                    Transport = target.Transport,
                    Succeeded = false,
                    DisabledState = PnpDeviceDisabledState.NotDisabled,
                    EnableAttempts = 0,
                    Message = $"CM_Disable_DevNode failed ({PnpStatusFormatter.FormatConfigRet(disableCr)})."
                };
            }

            // Disable is confirmed. Give re-enable recovery its own bounded budget so outer cancellation
            // cannot abandon a disabled trackpad before bounded re-enable retries run.
            progress?.MarkDisableConfirmed();

            using CancellationTokenSource recoveryCts = new CancellationTokenSource();
            if (options.RecoveryBudget > TimeSpan.Zero)
            {
                recoveryCts.CancelAfter(options.RecoveryBudget);
            }
            else
            {
                recoveryCts.Cancel();
            }

            if (options.PostDisableDelayMs > 0 && !recoveryCts.IsCancellationRequested)
            {
                backend.Sleep(options.PostDisableDelayMs, recoveryCts.Token);
            }

            int maxRetries = Math.Max(0, options.MaxEnableRetries);
            int totalAttempts = 1 + maxRetries;
            int enableAttempts = 0;
            bool relocatedDuringRetry = false;
            string lastFailureDetail = "unknown error";

            for (int attempt = 1; attempt <= totalAttempts; attempt++)
            {
                if (attempt > 1)
                {
                    if (recoveryCts.IsCancellationRequested)
                        break;

                    int retryDelayMs = options.EnableRetryDelayMs * (attempt - 1);
                    if (retryDelayMs > 0)
                    {
                        backend.Sleep(retryDelayMs, recoveryCts.Token);
                    }

                    if (recoveryCts.IsCancellationRequested)
                        break;

                    uint relocateCr = backend.LocateDevNode(target.InstanceId, CM_LOCATE_DEVNODE_NORMAL, out uint relocatedDevInst);
                    if (relocateCr != CR_SUCCESS)
                    {
                        enableAttempts++;
                        lastFailureDetail = $"CM_Locate_DevNodeW returned {PnpStatusFormatter.FormatConfigRet(relocateCr)}";
                        continue;
                    }

                    devInst = relocatedDevInst;
                    relocatedDuringRetry = true;
                }

                enableAttempts++;
                uint enableCr = backend.EnableDevNode(devInst, 0);
                if (enableCr == CR_SUCCESS || enableCr == CR_NEED_RESTART)
                {
                    progress?.MarkFinishedNotDisabled();
                    bool requiresReboot = disableCr == CR_NEED_RESTART || enableCr == CR_NEED_RESTART;
                    string msg;
                    if (relocatedDuringRetry)
                    {
                        msg = requiresReboot
                            ? $"Restart completed after re-locating device and retrying enable (attempt {enableAttempts}/{totalAttempts}); Windows requires a reboot to finish applying the change ({PnpStatusFormatter.FormatConfigRet(enableCr == CR_NEED_RESTART ? enableCr : disableCr)})."
                            : $"Restarted successfully after re-locating device and retrying enable (attempt {enableAttempts}/{totalAttempts}).";
                    }
                    else
                    {
                        msg = requiresReboot
                            ? $"Restart completed; Windows requires a reboot to finish applying the change ({PnpStatusFormatter.FormatConfigRet(enableCr == CR_NEED_RESTART ? enableCr : disableCr)})."
                            : "Restarted successfully.";
                    }

                    return new PnpDeviceRestartOutcome
                    {
                        InstanceId = target.InstanceId,
                        Transport = target.Transport,
                        Succeeded = true,
                        DisabledState = PnpDeviceDisabledState.NotDisabled,
                        RequiresReboot = requiresReboot,
                        EnableAttempts = enableAttempts,
                        Message = msg,
                        RecoveryGuidance = requiresReboot ? BuildRebootRequiredGuidance(target) : ""
                    };
                }

                lastFailureDetail = $"CM_Enable_DevNode returned {PnpStatusFormatter.FormatConfigRet(enableCr)}";
            }

            // Re-check the exact instance's PnP status after bounded retries fail or recovery budget expires.
            string statusNote = "";
            if (backend.LocateDevNode(target.InstanceId, CM_LOCATE_DEVNODE_NORMAL, out uint checkDevInst) == CR_SUCCESS &&
                backend.GetDevNodeStatus(checkDevInst, out uint statusFlags, out uint problemCode) == CR_SUCCESS)
            {
                if ((statusFlags & PnpStatusFormatter.DN_STARTED) != 0 &&
                    (statusFlags & PnpStatusFormatter.DN_HAS_PROBLEM) == 0 &&
                    problemCode == 0)
                {
                    progress?.MarkFinishedNotDisabled();
                    bool requiresReboot = disableCr == CR_NEED_RESTART;
                    return new PnpDeviceRestartOutcome
                    {
                        InstanceId = target.InstanceId,
                        Transport = target.Transport,
                        Succeeded = true,
                        DisabledState = PnpDeviceDisabledState.NotDisabled,
                        RequiresReboot = requiresReboot,
                        EnableAttempts = enableAttempts,
                        Message = requiresReboot
                            ? $"Device is running after re-enable retry ({enableAttempts}/{totalAttempts}); Windows indicated a reboot is required."
                            : $"Device is running after re-enable retry ({enableAttempts}/{totalAttempts}).",
                        RecoveryGuidance = requiresReboot ? BuildRebootRequiredGuidance(target) : ""
                    };
                }

                if (problemCode == CM_PROB_NEED_RESTART)
                {
                    progress?.MarkFinishedNotDisabled();
                    return new PnpDeviceRestartOutcome
                    {
                        InstanceId = target.InstanceId,
                        Transport = target.Transport,
                        Succeeded = true,
                        DisabledState = PnpDeviceDisabledState.NotDisabled,
                        RequiresReboot = true,
                        EnableAttempts = enableAttempts,
                        Message = $"Windows requires a reboot to finish restarting the device ({PnpStatusFormatter.FormatProblemCode(problemCode)}).",
                        RecoveryGuidance = BuildRebootRequiredGuidance(target)
                    };
                }

                statusNote = $" Current PnP status: {PnpStatusFormatter.FormatStatus(true, statusFlags, problemCode)} ({PnpStatusFormatter.FormatProblemCode(problemCode)}).";
            }

            string guidance = BuildDisabledRecoveryGuidance(target);
            return new PnpDeviceRestartOutcome
            {
                InstanceId = target.InstanceId,
                Transport = target.Transport,
                Succeeded = false,
                TimedOut = recoveryCts.IsCancellationRequested,
                DisabledState = PnpDeviceDisabledState.ConfirmedDisabled,
                EnableAttempts = enableAttempts,
                Message = $"Device was disabled, but re-enabling failed after {enableAttempts} attempt(s) ({lastFailureDetail}).{statusNote}",
                RecoveryGuidance = guidance
            };
        }

        public static string BuildDisabledRecoveryGuidance(PnpDeviceInfo target)
        {
            string reconnectStep = target.Transport.Equals("USB", StringComparison.OrdinalIgnoreCase)
                ? "Unplug and reconnect the USB cable."
                : target.Transport.Equals("Bluetooth", StringComparison.OrdinalIgnoreCase)
                    ? "Turn the Magic Trackpad 2 power switch off and back on, or reconnect it in Windows Bluetooth settings."
                    : "Disconnect and reconnect the Magic Trackpad 2.";

            return $"Recovery steps for {target.InstanceId}: " +
                   $"1) Open Device Manager (devmgmt.msc) and re-enable the disabled device, or run `pnputil /enable-device \"{target.InstanceId}\"` in an elevated terminal. " +
                   $"2) {reconnectStep} " +
                   "3) If Windows still reports Code 22 (Disabled), restart Windows.";
        }

        public static string BuildUnknownStateRecoveryGuidance(PnpDeviceInfo target)
        {
            return $"The PnP restart for {target.InstanceId} timed out before Windows confirmed whether the device was disabled. " +
                   "Wait for the background PnP operation to finish, then click Refresh or check the device status in Device Manager (devmgmt.msc).";
        }

        public static string BuildRebootRequiredGuidance(PnpDeviceInfo target)
        {
            return $"Windows reported that {target.InstanceId} requires a system restart (Code 14 / CR_NEED_RESTART) to finish applying the driver restart. " +
                   "Save your work and restart Windows. The trackpad driver is not disabled.";
        }

        private static IReadOnlyList<PnpDeviceInfo> EnumerateTrackpadDevices(CancellationToken cancellationToken)
        {
            List<string> allDeviceIds = GetDeviceIds(null, CM_GETIDLIST_FILTER_NONE);
            List<PnpDeviceInfo> matched = new List<PnpDeviceInfo>();

            foreach (string instanceId in allDeviceIds)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Fast pre-filter: only inspect devices whose instance ID mentions supported PIDs (0265/0324) or Apple VID.
                if (!instanceId.Contains("0265", StringComparison.OrdinalIgnoreCase) &&
                    !instanceId.Contains("0324", StringComparison.OrdinalIgnoreCase) &&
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

        // Older drivers restrict battery IOCTLs to administrators. Windows also exposes
        // the percentage on the present Bluetooth HID collection, without elevation.
        internal static uint? ReadBluetoothBattery(CancellationToken cancellationToken)
        {
            if (!OperatingSystem.IsWindows())
                return null;

            cancellationToken.ThrowIfCancellationRequested();
            var ids = GetDeviceIds("HID", CM_GETIDLIST_FILTER_ENUMERATOR | CM_GETIDLIST_FILTER_PRESENT);
            uint? target = null;
            foreach (string id in ids)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!PnpHardwareIdMatcher.IsBluetoothTrackpad(id) ||
                    CM_Locate_DevNodeW(out uint devInst, id, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS ||
                    CM_Get_DevNode_Status(out uint flags, out uint problem, devInst, 0) != CR_SUCCESS ||
                    (flags & PnpStatusFormatter.DN_STARTED) == 0 ||
                    (flags & PnpStatusFormatter.DN_HAS_PROBLEM) != 0 || problem != 0)
                    continue;

                // The control panel has no device selector. Never guess between two trackpads.
                if (target.HasValue)
                    return null;
                target = devInst;
            }

            if (!target.HasValue)
                return null;

            cancellationToken.ThrowIfCancellationRequested();
            DEVPROPKEY key = BluetoothBatteryLevel;
            byte[] buffer = new byte[1];
            uint size = (uint)buffer.Length;
            uint result = CM_Get_DevNode_PropertyW(target.Value, ref key, out uint type, buffer, ref size, 0);
            return result == CR_SUCCESS && type == DEVPROP_TYPE_BYTE && size == 1 && buffer[0] <= 100
                ? buffer[0] : null;
        }

        private static List<string> GetDeviceIds(string? filter, uint flags)
        {
            List<string> results = new List<string>();

            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (CM_Get_Device_ID_List_SizeW(out uint length, filter, flags) != CR_SUCCESS || length == 0)
                    return results;

                char[] buffer = new char[length + 2];
                uint cr = CM_Get_Device_ID_ListW(filter, buffer, (uint)buffer.Length, flags);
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
