using System;
using System.Collections.Generic;
using AmtPtpControlPanel.Shared;
using AmtPtpControlPanel.WinUI3;
using Xunit;

namespace AmtPtpControlPanel.WinUI3.Tests
{
    public sealed class DriverRestartEvaluatorTests
    {
        private static readonly Func<string, string, string> Fallback = (_, fallback) => fallback;
        private static readonly Func<string> FixedClock = static () => "12:34:56";

        [Fact]
        public void EvaluatePrecheck_NonAdmin_BlocksAndRequestsElevation()
        {
            DriverRestartPrecheckResult result = DriverRestartEvaluator.EvaluatePrecheck(
                isAdmin: false,
                isRestartingInUi: false,
                isServiceRestartInProgress: false,
                Fallback);

            Assert.Equal(DriverRestartPrecheckStatus.RequiresAdmin, result.Status);
            Assert.True(result.DisableRestartButton);
            Assert.True(result.OpenAdminInfoBar);
            Assert.Contains("administrator", result.StatusMessage);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void EvaluatePrecheck_RestartAlreadyInProgress_ReturnsAlreadyInProgress(bool uiBusy, bool serviceBusy)
        {
            DriverRestartPrecheckResult result = DriverRestartEvaluator.EvaluatePrecheck(
                isAdmin: true,
                isRestartingInUi: uiBusy,
                isServiceRestartInProgress: serviceBusy,
                Fallback);

            Assert.Equal(DriverRestartPrecheckStatus.AlreadyInProgress, result.Status);
            Assert.False(result.DisableRestartButton);
            Assert.False(result.OpenAdminInfoBar);
            Assert.Contains("still finishing", result.StatusMessage);
        }

        [Fact]
        public void EvaluatePrecheck_AdminAndIdle_ReturnsReady()
        {
            DriverRestartPrecheckResult result = DriverRestartEvaluator.EvaluatePrecheck(
                isAdmin: true,
                isRestartingInUi: false,
                isServiceRestartInProgress: false,
                Fallback);

            Assert.Equal(DriverRestartPrecheckStatus.Ready, result.Status);
            Assert.Null(result.StatusMessage);
        }

        [Fact]
        public void ClassifyOutcomePrefix_FollowsExactPrecedence()
        {
            Assert.Equal("REBOOT", DriverRestartEvaluator.ClassifyOutcomePrefix(new PnpDeviceRestartOutcome
            {
                RequiresReboot = true,
                Succeeded = true,
                DisabledState = PnpDeviceDisabledState.ConfirmedDisabled
            }));

            Assert.Equal("OK", DriverRestartEvaluator.ClassifyOutcomePrefix(new PnpDeviceRestartOutcome
            {
                Succeeded = true
            }));

            Assert.Equal("DISABLED", DriverRestartEvaluator.ClassifyOutcomePrefix(new PnpDeviceRestartOutcome
            {
                DisabledState = PnpDeviceDisabledState.ConfirmedDisabled,
                TimedOut = true
            }));

            Assert.Equal("UNKNOWN", DriverRestartEvaluator.ClassifyOutcomePrefix(new PnpDeviceRestartOutcome
            {
                DisabledState = PnpDeviceDisabledState.Unknown,
                TimedOut = true
            }));

            Assert.Equal("TIMEOUT", DriverRestartEvaluator.ClassifyOutcomePrefix(new PnpDeviceRestartOutcome
            {
                TimedOut = true
            }));

            Assert.Equal("FAILED", DriverRestartEvaluator.ClassifyOutcomePrefix(new PnpDeviceRestartOutcome()));
        }

        [Fact]
        public void EvaluateResult_GuardBranches_SkipDiagnosticsRefresh()
        {
            DriverRestartEvaluation elevation = DriverRestartEvaluator.EvaluateResult(
                new PnpRestartResult { RequiresElevation = true },
                Fallback,
                FixedClock);
            Assert.True(elevation.OpenAdminInfoBar);
            Assert.False(elevation.ShouldRefreshDiagnostics);
            Assert.False(elevation.RecoveryBanner.IsOpen);
            Assert.Single(elevation.LogEntries);

            DriverRestartEvaluation inProgress = DriverRestartEvaluator.EvaluateResult(
                new PnpRestartResult { AlreadyInProgress = true },
                Fallback,
                FixedClock);
            Assert.False(inProgress.OpenAdminInfoBar);
            Assert.False(inProgress.ShouldRefreshDiagnostics);
            Assert.Single(inProgress.LogEntries);

            DriverRestartEvaluation noTargets = DriverRestartEvaluator.EvaluateResult(
                new PnpRestartResult(),
                Fallback,
                FixedClock);
            Assert.False(noTargets.ShouldRefreshDiagnostics);
            Assert.Contains("No present Apple Magic Trackpad 2", noTargets.StatusMessage);
        }

        [Fact]
        public void EvaluateResult_DisabledOutcome_TakesErrorBannerPrecedenceOverUnknownAndReboot()
        {
            PnpRestartResult result = new PnpRestartResult
            {
                Outcomes = new[]
                {
                    new PnpDeviceRestartOutcome
                    {
                        InstanceId = "USB\\MT2\\1",
                        Transport = "USB",
                        DisabledState = PnpDeviceDisabledState.ConfirmedDisabled,
                        Message = "Enable failed",
                        RecoveryGuidance = "Re-enable in Device Manager."
                    },
                    new PnpDeviceRestartOutcome
                    {
                        InstanceId = "BTHENUM\\MT2\\2",
                        Transport = "Bluetooth",
                        DisabledState = PnpDeviceDisabledState.Unknown,
                        Message = "Timed out"
                    },
                    new PnpDeviceRestartOutcome
                    {
                        InstanceId = "HID\\MT2\\3",
                        Transport = "USB",
                        RequiresReboot = true,
                        Message = "Reboot needed",
                        RecoveryGuidance = "Restart Windows."
                    }
                }
            };

            DriverRestartEvaluation eval = DriverRestartEvaluator.EvaluateResult(result, Fallback, FixedClock);

            Assert.True(eval.ShouldRefreshDiagnostics);
            Assert.Equal(DriverRestartBannerSeverity.Error, eval.RecoveryBanner.Severity);
            Assert.Equal("Trackpad driver remains disabled", eval.RecoveryBanner.Title);
            Assert.Contains("Enable failed\nRe-enable in Device Manager.", eval.RecoveryBanner.Message);
            Assert.Contains(eval.LogEntries, l => l.Contains("[DISABLED]") && l.Contains("USB\\MT2\\1"));
            Assert.Contains(eval.LogEntries, l => l.Contains("[RECOVERY] Re-enable in Device Manager."));
            Assert.Contains(eval.LogEntries, l => l.Contains("[REBOOT] Restart Windows."));
        }

        [Fact]
        public void EvaluateResult_UnknownOutcome_ShowsWarningBanner()
        {
            PnpRestartResult result = new PnpRestartResult
            {
                TimedOut = true,
                Outcomes = new[]
                {
                    new PnpDeviceRestartOutcome
                    {
                        InstanceId = "USB\\MT2\\1",
                        Transport = "USB",
                        DisabledState = PnpDeviceDisabledState.Unknown,
                        TimedOut = true,
                        Message = "Worker still running"
                    }
                }
            };

            DriverRestartEvaluation eval = DriverRestartEvaluator.EvaluateResult(result, Fallback, FixedClock);

            Assert.Equal(DriverRestartBannerSeverity.Warning, eval.RecoveryBanner.Severity);
            Assert.Equal("Trackpad driver restart timed out", eval.RecoveryBanner.Title);
            Assert.Equal("USB\\MT2\\1: Worker still running", eval.RecoveryBanner.Message);
        }

        [Fact]
        public void EvaluateResult_RebootRequired_ShowsWarningBanner()
        {
            PnpRestartResult result = new PnpRestartResult
            {
                Outcomes = new[]
                {
                    new PnpDeviceRestartOutcome
                    {
                        InstanceId = "USB\\MT2\\1",
                        Transport = "USB",
                        RequiresReboot = true,
                        Message = "CR_NEED_RESTART",
                        RecoveryGuidance = "Save work and reboot."
                    }
                }
            };

            DriverRestartEvaluation eval = DriverRestartEvaluator.EvaluateResult(result, Fallback, FixedClock);

            Assert.Equal(DriverRestartBannerSeverity.Warning, eval.RecoveryBanner.Severity);
            Assert.Equal("Windows restart required", eval.RecoveryBanner.Title);
            Assert.Contains("Save work and reboot.", eval.RecoveryBanner.Message);
        }

        [Fact]
        public void EvaluateResult_AllSucceededPartialAndPlainTimeout_CloseRecoveryBanner()
        {
            DriverRestartEvaluation allOk = DriverRestartEvaluator.EvaluateResult(
                new PnpRestartResult
                {
                    Outcomes = new[]
                    {
                        new PnpDeviceRestartOutcome { InstanceId = "USB\\1", Transport = "USB", Succeeded = true, Message = "Restarted" }
                    }
                },
                Fallback,
                FixedClock);
            Assert.False(allOk.RecoveryBanner.IsOpen);
            Assert.Contains("Restarted 1 trackpad driver instance(s)", allOk.StatusMessage);

            DriverRestartEvaluation partial = DriverRestartEvaluator.EvaluateResult(
                new PnpRestartResult
                {
                    Outcomes = new[]
                    {
                        new PnpDeviceRestartOutcome { InstanceId = "USB\\1", Transport = "USB", Succeeded = true, Message = "Restarted" },
                        new PnpDeviceRestartOutcome { InstanceId = "BT\\2", Transport = "Bluetooth", Succeeded = false, Message = "Error" }
                    }
                },
                Fallback,
                FixedClock);
            Assert.False(partial.RecoveryBanner.IsOpen);
            Assert.Contains("Restarted 1 of 2", partial.StatusMessage);

            DriverRestartEvaluation timedOut = DriverRestartEvaluator.EvaluateResult(
                new PnpRestartResult
                {
                    TimedOut = true,
                    Outcomes = new[]
                    {
                        new PnpDeviceRestartOutcome { InstanceId = "USB\\1", Transport = "USB", TimedOut = true, Message = "Timeout" }
                    }
                },
                Fallback,
                FixedClock);
            Assert.False(timedOut.RecoveryBanner.IsOpen);
            Assert.Contains("Driver restart timed out", timedOut.StatusMessage);
        }

        [Fact]
        public void FormatStartAndPostRestartLogs_ProduceStructuredEntries()
        {
            IReadOnlyList<string> startLogs = DriverRestartEvaluator.FormatStartLogEntries(
                new[] { new PnpDeviceInfo { Transport = "USB", InstanceId = "USB\\VID_05AC&PID_0265\\1" } },
                FixedClock);

            Assert.Equal(2, startLogs.Count);
            Assert.Equal("[12:34:56] Starting PnP driver restart for 1 target(s)...", startLogs[0]);
            Assert.Equal("[12:34:56] Target: [USB] USB\\VID_05AC&PID_0265\\1", startLogs[1]);

            DeviceStatusSnapshot connected = new DeviceStatusSnapshot(
                DeviceConnectionState.Connected,
                DeviceBatterySource.Bluetooth,
                BatteryLevel: 85,
                LastChecked: DateTime.UtcNow);
            Assert.Equal(
                "[12:34:56] Post-restart probe: Connected (Bluetooth, 85%)",
                DriverRestartEvaluator.FormatPostRestartProbeLog(connected, "12:34:56"));

            DeviceStatusSnapshot disconnected = new DeviceStatusSnapshot(
                DeviceConnectionState.Disconnected,
                DeviceBatterySource.None,
                BatteryLevel: null,
                LastChecked: DateTime.UtcNow);
            Assert.Equal(
                "[12:34:56] Post-restart probe: Disconnected",
                DriverRestartEvaluator.FormatPostRestartProbeLog(disconnected, "12:34:56"));
        }

        [Fact]
        public void ToBatteryProbeResult_AndFormatDiagnosticsConnectionSummary_MapAllStates()
        {
            DeviceStatusSnapshot winBt = new DeviceStatusSnapshot(
                DeviceConnectionState.Connected,
                DeviceBatterySource.Bluetooth,
                BatteryLevel: 72,
                LastChecked: DateTime.UtcNow)
            {
                UsesWindowsBattery = true
            };
            BatteryProbeResult? btProbe = DriverRestartEvaluator.ToBatteryProbeResult(winBt);
            Assert.NotNull(btProbe);
            Assert.Equal("Bluetooth (Windows)", btProbe!.Transport);
            Assert.Equal(72u, btProbe.BatteryLevel);
            Assert.Equal("Windows · Bluetooth · 72%", DriverRestartEvaluator.FormatDiagnosticsConnectionSummary(winBt, Fallback));

            DeviceStatusSnapshot denied = new DeviceStatusSnapshot(
                DeviceConnectionState.Unavailable,
                DeviceBatterySource.Bluetooth,
                BatteryLevel: null,
                LastChecked: DateTime.UtcNow)
            {
                BluetoothAccessDenied = true
            };
            BatteryProbeResult? deniedProbe = DriverRestartEvaluator.ToBatteryProbeResult(denied);
            Assert.Equal(ConnectionState.Error, deniedProbe!.State);
            Assert.Contains("administrator", deniedProbe.ErrorDetail);
            Assert.Contains("Windows Settings", DriverRestartEvaluator.FormatDiagnosticsConnectionSummary(denied, Fallback));

            Assert.Null(DriverRestartEvaluator.ToBatteryProbeResult(DeviceStatusSnapshot.Checking));
            Assert.Equal("Unknown", DriverRestartEvaluator.FormatDeviceDriverInfo(new PnpDeviceInfo(), "Unknown"));
            Assert.Equal(
                "1.2.3.4 (Apple) — AmtPtpHidFilter",
                DriverRestartEvaluator.FormatDeviceDriverInfo(
                    new PnpDeviceInfo { DriverVersion = "1.2.3.4", DriverProvider = "Apple", Service = "AmtPtpHidFilter" },
                    "Unknown"));
        }
    }
}
