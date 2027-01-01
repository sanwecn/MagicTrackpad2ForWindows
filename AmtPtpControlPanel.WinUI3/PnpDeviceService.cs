using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        public string DiagnosticRole { get; init; } = "Primary";
        public string Service { get; init; } = "";
        public string DriverVersion { get; init; } = "";
        public string DriverProvider { get; init; } = "";
        public string DriverInfPath { get; init; } = "";
        public string ParentInstanceId { get; init; } = "";
        public IReadOnlyList<string> LowerFilters { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> UpperFilters { get; init; } = Array.Empty<string>();
        public bool IsPresent { get; init; }
        public uint StatusFlags { get; init; }
        public uint ProblemCode { get; init; }
        public string StatusSummary { get; init; } = "";
        public string ProblemDescription { get; init; } = "";
        public IReadOnlyList<string> HardwareIds { get; init; } = Array.Empty<string>();
    }

    public sealed class DriverStoreDriverInfo
    {
        public string PublishedName { get; init; } = "";
        public string OriginalName { get; init; } = "";
        public string Provider { get; init; } = "";
        public string DriverVersion { get; init; } = "";
        public string SignerName { get; init; } = "";
        public string MatchCategory { get; init; } = "";
    }

    public sealed class DriverStoreScanResult
    {
        public string Status { get; init; } = "NotCollected";
        public IReadOnlyList<DriverStoreDriverInfo> Drivers { get; init; } = Array.Empty<DriverStoreDriverInfo>();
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

    public interface IPnpBackend
    {
        uint LocateDevNode(string instanceId, uint flags, out uint devInst);
        uint DisableDevNode(uint devInst, uint flags);
        uint EnableDevNode(uint devInst, uint flags);
        uint GetDevNodeStatus(uint devInst, out uint statusFlags, out uint problemCode);
        void Sleep(int milliseconds, CancellationToken cancellationToken);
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

        // Diagnostic-only matchers for secondary Bluetooth Col02 (AmtPtpHidFilter_NullDevice) and
        // associated BTHENUM parent nodes under supported Apple Magic Trackpad 2 VID/PIDs.
        // Never used by IsVerifiedMagicTrackpad2 or SelectRestartTargets.
        private static readonly Regex DiagnosticBtSecondaryCollectionRegex = new Regex(
            @"^HID\\\{00001124-0000-1000-8000-00805F9B34FB\}_VID&000[12]004C_PID&(?:0265|0324)(?:&REV_[0-9A-F]{4})?&COL02(?:\\[^\\]+)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex DiagnosticBtParentRegex = new Regex(
            @"^BTHENUM\\\{00001124-0000-1000-8000-00805F9B34FB\}_VID&000[12]004C_PID&(?:0265|0324)(?:&REV_[0-9A-F]{4})?(?:\\[^\\]+)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        internal static bool IsBluetoothTrackpad(string instanceId) =>
            SupportedBtCollectionRegex.IsMatch(instanceId);

        public static bool IsDiagnosticTrackpadNode(string? instanceId, IEnumerable<string>? hardwareIds)
        {
            if (IsVerifiedMagicTrackpad2(instanceId, hardwareIds))
                return true;

            if (MatchesDiagnosticSingleId(instanceId))
                return true;

            if (hardwareIds != null)
            {
                foreach (string id in hardwareIds)
                {
                    if (MatchesDiagnosticSingleId(id))
                        return true;
                }
            }

            return false;
        }

        public static bool MatchesDiagnosticSingleId(string? id)
        {
            if (MatchesSingleId(id))
                return true;

            if (string.IsNullOrWhiteSpace(id))
                return false;

            string trimmed = id.Trim();
            return DiagnosticBtSecondaryCollectionRegex.IsMatch(trimmed) ||
                   DiagnosticBtParentRegex.IsMatch(trimmed);
        }

        public static string ClassifyDiagnosticNodeRole(string? instanceId, IEnumerable<string>? hardwareIds)
        {
            if (IsVerifiedMagicTrackpad2(instanceId, hardwareIds))
                return "Primary";

            IEnumerable<string> candidates = hardwareIds == null
                ? new[] { instanceId ?? "" }
                : new[] { instanceId ?? "" }.Concat(hardwareIds);

            foreach (string id in candidates)
            {
                if (string.IsNullOrWhiteSpace(id))
                    continue;

                string trimmed = id.Trim();
                if (DiagnosticBtSecondaryCollectionRegex.IsMatch(trimmed))
                    return "BluetoothCol02";

                if (DiagnosticBtParentRegex.IsMatch(trimmed) ||
                    trimmed.StartsWith(@"BTHENUM\", StringComparison.OrdinalIgnoreCase))
                {
                    return "BluetoothParent";
                }
            }

            return "Diagnostic";
        }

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
        private const uint CM_GETIDLIST_FILTER_PRESENT = 0x00000100;
        private const uint DEVPROP_TYPE_BYTE = 0x00000003;
        public const uint CM_LOCATE_DEVNODE_NORMAL = 0x00000000;
        private const uint CM_LOCATE_DEVNODE_PHANTOM = 0x00000001;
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
        private static readonly Guid DeviceRelationPropertyGuid = new Guid("4340A6C5-93FA-4706-972C-7B648008A5A7");

        private static readonly DEVPROPKEY BluetoothBatteryLevel = new DEVPROPKEY(
            new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), 2);
        private static readonly DEVPROPKEY DEVPKEY_Device_DeviceDesc = new DEVPROPKEY(DevicePropertyGuid, 2);
        private static readonly DEVPROPKEY DEVPKEY_Device_HardwareIds = new DEVPROPKEY(DevicePropertyGuid, 3);
        private static readonly DEVPROPKEY DEVPKEY_Device_Service = new DEVPROPKEY(DevicePropertyGuid, 6);
        private static readonly DEVPROPKEY DEVPKEY_Device_FriendlyName = new DEVPROPKEY(DevicePropertyGuid, 14);
        private static readonly DEVPROPKEY DEVPKEY_Device_UpperFilters = new DEVPROPKEY(DevicePropertyGuid, 19);
        private static readonly DEVPROPKEY DEVPKEY_Device_LowerFilters = new DEVPROPKEY(DevicePropertyGuid, 20);
        private static readonly DEVPROPKEY DEVPKEY_Device_Parent = new DEVPROPKEY(DeviceRelationPropertyGuid, 8);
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

                return EnumerateTrackpadDevices(includeDiagnosticNodes: false, cancellationToken);
            }, cancellationToken);
        }

        /// <summary>
        /// Read-only diagnostic enumeration that includes verified MI_01/Col01 nodes plus
        /// secondary Bluetooth Col02 and associated BTHENUM parent nodes along with filter chains.
        /// Never used as the target list for driver restart operations.
        /// </summary>
        public static Task<IReadOnlyList<PnpDeviceInfo>> EnumerateDiagnosticTrackpadDevicesAsync(
            CancellationToken cancellationToken = default)
        {
            return Task.Run<IReadOnlyList<PnpDeviceInfo>>(() =>
            {
                if (!OperatingSystem.IsWindows())
                    return Array.Empty<PnpDeviceInfo>();

                return EnumerateTrackpadDevices(includeDiagnosticNodes: true, cancellationToken);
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

        private static IReadOnlyList<PnpDeviceInfo> EnumerateTrackpadDevices(
            bool includeDiagnosticNodes,
            CancellationToken cancellationToken)
        {
            List<string> allDeviceIds = GetDeviceIds(null, CM_GETIDLIST_FILTER_NONE);
            List<PnpDeviceInfo> matched = new List<PnpDeviceInfo>();
            HashSet<string> seenInstanceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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

                if (!TryLocateDevNode(instanceId, out uint devInst, out bool isPresent))
                    continue;

                IReadOnlyList<string> hardwareIds = GetMultiStringProperty(devInst, DEVPKEY_Device_HardwareIds);
                bool isMatch = includeDiagnosticNodes
                    ? PnpHardwareIdMatcher.IsDiagnosticTrackpadNode(instanceId, hardwareIds)
                    : PnpHardwareIdMatcher.IsVerifiedMagicTrackpad2(instanceId, hardwareIds);
                if (!isMatch)
                    continue;

                if (seenInstanceIds.Add(instanceId))
                {
                    matched.Add(ReadPnpDeviceInfo(instanceId, devInst, isPresent, hardwareIds));
                }
            }

            // For diagnostic enumeration, also include immediate BTHENUM parent devnodes of matched
            // Bluetooth nodes (e.g., BTHENUM\DEV_<MAC>\...) if not already enumerated.
            if (includeDiagnosticNodes)
            {
                List<string> parentCandidates = matched
                    .Select(d => d.ParentInstanceId)
                    .Where(p => !string.IsNullOrWhiteSpace(p) &&
                                p.StartsWith(@"BTHENUM\", StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                foreach (string parentId in parentCandidates)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!seenInstanceIds.Add(parentId))
                        continue;

                    if (!TryLocateDevNode(parentId, out uint parentDevInst, out bool parentPresent))
                        continue;

                    IReadOnlyList<string> parentHwIds = GetMultiStringProperty(parentDevInst, DEVPKEY_Device_HardwareIds);
                    matched.Add(ReadPnpDeviceInfo(parentId, parentDevInst, parentPresent, parentHwIds));
                }
            }

            return matched
                .OrderByDescending(d => d.IsPresent)
                .ThenBy(d => string.Equals(d.DiagnosticRole, "Primary", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(d => d.Transport, StringComparer.OrdinalIgnoreCase)
                .ThenBy(d => d.InstanceId, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static bool TryLocateDevNode(string instanceId, out uint devInst, out bool isPresent)
        {
            isPresent = CM_Locate_DevNodeW(out devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS;
            if (isPresent)
                return true;

            return CM_Locate_DevNodeW(out devInst, instanceId, CM_LOCATE_DEVNODE_PHANTOM) == CR_SUCCESS;
        }

        private static PnpDeviceInfo ReadPnpDeviceInfo(
            string instanceId,
            uint devInst,
            bool isPresent,
            IReadOnlyList<string> hardwareIds)
        {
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
            string parentInstanceId = GetStringProperty(devInst, DEVPKEY_Device_Parent);
            IReadOnlyList<string> lowerFilters = GetMultiStringProperty(devInst, DEVPKEY_Device_LowerFilters);
            IReadOnlyList<string> upperFilters = GetMultiStringProperty(devInst, DEVPKEY_Device_UpperFilters);
            string transport = PnpHardwareIdMatcher.InferTransport(instanceId, hardwareIds);
            string role = PnpHardwareIdMatcher.ClassifyDiagnosticNodeRole(instanceId, hardwareIds);

            return new PnpDeviceInfo
            {
                InstanceId = instanceId,
                FriendlyName = friendlyName,
                Transport = transport,
                DiagnosticRole = role,
                Service = service,
                DriverVersion = driverVersion,
                DriverProvider = driverProvider,
                DriverInfPath = driverInfPath,
                ParentInstanceId = parentInstanceId,
                LowerFilters = lowerFilters,
                UpperFilters = upperFilters,
                IsPresent = isPresent,
                StatusFlags = statusFlags,
                ProblemCode = problemCode,
                StatusSummary = PnpStatusFormatter.FormatStatus(isPresent, statusFlags, problemCode),
                ProblemDescription = PnpStatusFormatter.FormatProblemCode(problemCode),
                HardwareIds = hardwareIds
            };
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

    /// <summary>
    /// Read-only DriverStore OEM INF scanner that detects known conflicting third-party
    /// trackpad drivers (Magic Utilities, Trackpad++, legacy AmtPtp / Apple Precision Touchpad packages)
    /// without exporting local filesystem paths.
    /// </summary>
    public static class ConflictingDriverStoreScanner
    {
        private static readonly Regex OemInfFileNameRegex = new Regex(
            @"^oem\d+\.inf$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SafeInfFileNameRegex = new Regex(
            @"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\.inf$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex DriverVersionValueRegex = new Regex(
            @"^\d{1,2}/\d{1,2}/\d{4}\s+\d+(?:\.\d+){1,3}$",
            RegexOptions.Compiled);

        private static readonly Regex ClassGuidValueRegex = new Regex(
            @"^\{[0-9A-Fa-f\-]{36}\}$",
            RegexOptions.Compiled);

        private static readonly (string Category, string[] Tokens)[] KnownConflictRules =
        {
            ("Magic Utilities", new[] { "magic utilities", "magicutilities", "magictp", "magictrackpadutil", "mutils" }),
            ("Trackpad++", new[] { "trackpad++", "trackpadpp", "powerplan7" }),
            ("AmtPtp / Apple Touchpad", new[] { "amtptp", "imbushuo", "appleprecision", "appletrackpad", "applebttrackpad", "applemtp", "vito plantamura", "mac-precision-touchpad" })
        };

        public static DriverStoreScanResult Scan(CancellationToken cancellationToken = default)
        {
            if (!OperatingSystem.IsWindows())
            {
                return new DriverStoreScanResult
                {
                    Status = "Unavailable (NonWindows)"
                };
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = "pnputil.exe",
                    Arguments = "/enum-drivers",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                };

                using Process? process = Process.Start(psi);
                if (process == null)
                {
                    return new DriverStoreScanResult
                    {
                        Status = "Unavailable (StartFailed)"
                    };
                }

                Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
                Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

                if (!process.WaitForExit(5000))
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    return new DriverStoreScanResult
                    {
                        Status = "Unavailable (TimedOut)"
                    };
                }

                string stdout = stdoutTask.GetAwaiter().GetResult();
                string stderr = stderrTask.GetAwaiter().GetResult();

                if (process.ExitCode != 0 && string.IsNullOrWhiteSpace(stdout))
                {
                    bool accessDenied = stderr.Contains("access is denied", StringComparison.OrdinalIgnoreCase) ||
                                        process.ExitCode == 5;
                    return new DriverStoreScanResult
                    {
                        Status = accessDenied ? "Unavailable (AccessDenied)" : $"Unavailable (ExitCode {process.ExitCode})"
                    };
                }

                IReadOnlyList<DriverStoreDriverInfo> matches = ParsePnpUtilOutput(stdout);
                return new DriverStoreScanResult
                {
                    Status = "OK",
                    Drivers = matches
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (UnauthorizedAccessException)
            {
                return new DriverStoreScanResult
                {
                    Status = "Unavailable (AccessDenied)"
                };
            }
            catch
            {
                return new DriverStoreScanResult
                {
                    Status = "Unavailable"
                };
            }
        }

        public static IReadOnlyList<DriverStoreDriverInfo> ParsePnpUtilOutput(string? rawOutput)
        {
            if (string.IsNullOrWhiteSpace(rawOutput))
                return Array.Empty<DriverStoreDriverInfo>();

            string[] lines = rawOutput.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            List<DriverStoreDriverInfo> results = new List<DriverStoreDriverInfo>();
            List<(string Label, string Value)> block = new List<(string, string)>();

            void FlushBlock()
            {
                if (block.Count == 0)
                    return;

                DriverStoreDriverInfo? parsed = TryParseDriverBlock(block);
                if (parsed != null)
                    results.Add(parsed);

                block.Clear();
            }

            foreach (string rawLine in lines)
            {
                string trimmed = rawLine.Trim();
                if (string.IsNullOrEmpty(trimmed))
                {
                    FlushBlock();
                    continue;
                }

                int colonIndex = trimmed.IndexOf(':');
                if (colonIndex <= 0)
                    continue;

                string label = trimmed.Substring(0, colonIndex).Trim();
                string value = trimmed.Substring(colonIndex + 1).Trim();
                if (string.IsNullOrEmpty(value))
                    continue;

                // Start a new block if we see another oemXX.inf Published Name without an intervening blank line.
                if (block.Count > 0 && OemInfFileNameRegex.IsMatch(ExtractBareFileName(value)))
                {
                    FlushBlock();
                }

                block.Add((label, value));
            }

            FlushBlock();

            return results
                .OrderBy(d => d.PublishedName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static DriverStoreDriverInfo? TryParseDriverBlock(List<(string Label, string Value)> entries)
        {
            string publishedName = "";
            string originalName = "";
            string provider = "";
            string driverVersion = "";
            string signerName = "";

            // First pass: match standard English pnputil labels and unambiguous value formats.
            List<(int Index, string Value)> unclassified = new List<(int, string)>();
            for (int i = 0; i < entries.Count; i++)
            {
                (string label, string value) = entries[i];

                if (label.Equals("Published Name", StringComparison.OrdinalIgnoreCase) ||
                    (string.IsNullOrEmpty(publishedName) && OemInfFileNameRegex.IsMatch(ExtractBareFileName(value))))
                {
                    publishedName = SanitizeInfFileName(value);
                }
                else if (label.Equals("Original Name", StringComparison.OrdinalIgnoreCase) ||
                         (string.IsNullOrEmpty(originalName) && !string.IsNullOrEmpty(publishedName) &&
                          SafeInfFileNameRegex.IsMatch(ExtractBareFileName(value))))
                {
                    originalName = SanitizeInfFileName(value);
                }
                else if (label.Equals("Provider Name", StringComparison.OrdinalIgnoreCase))
                {
                    provider = value;
                }
                else if (label.Equals("Driver Version", StringComparison.OrdinalIgnoreCase) ||
                         (string.IsNullOrEmpty(driverVersion) && DriverVersionValueRegex.IsMatch(value)))
                {
                    driverVersion = value;
                }
                else if (label.Equals("Signer Name", StringComparison.OrdinalIgnoreCase))
                {
                    signerName = value;
                }
                else if (label.Equals("Class Name", StringComparison.OrdinalIgnoreCase) ||
                         label.Equals("Class GUID", StringComparison.OrdinalIgnoreCase) ||
                         ClassGuidValueRegex.IsMatch(value))
                {
                    // Ignore class metadata.
                }
                else
                {
                    unclassified.Add((i, value));
                }
            }

            // Positional fallback for localized Windows pnputil output:
            // Standard order is PublishedName, OriginalName, ProviderName, ClassName, ClassGUID, DriverVersion, SignerName.
            if (string.IsNullOrEmpty(provider) && unclassified.Count >= 1)
            {
                provider = unclassified[0].Value;
            }
            if (string.IsNullOrEmpty(signerName) && unclassified.Count >= 2)
            {
                signerName = unclassified[unclassified.Count - 1].Value;
            }

            if (string.IsNullOrEmpty(publishedName))
                return null;

            string? category = MatchConflictCategory(originalName, provider, signerName);
            if (category == null)
                return null;

            return new DriverStoreDriverInfo
            {
                PublishedName = publishedName,
                OriginalName = originalName,
                Provider = DiagnosticRedactor.Redact(provider),
                DriverVersion = DiagnosticRedactor.Redact(driverVersion),
                SignerName = DiagnosticRedactor.Redact(signerName),
                MatchCategory = category
            };
        }

        private static string? MatchConflictCategory(string originalName, string provider, string signerName)
        {
            string combined = $"{originalName} {provider} {signerName}";
            foreach ((string category, string[] tokens) in KnownConflictRules)
            {
                foreach (string token in tokens)
                {
                    if (combined.Contains(token, StringComparison.OrdinalIgnoreCase))
                        return category;
                }
            }

            return null;
        }

        private static string ExtractBareFileName(string raw)
        {
            string trimmed = raw.Trim().Trim('"', '\'');
            int lastSep = Math.Max(trimmed.LastIndexOf('\\'), trimmed.LastIndexOf('/'));
            return lastSep >= 0 ? trimmed.Substring(lastSep + 1) : trimmed;
        }

        private static string SanitizeInfFileName(string raw)
        {
            string fileName = ExtractBareFileName(raw);
            return SafeInfFileNameRegex.IsMatch(fileName) ? fileName : "";
        }
    }
}
