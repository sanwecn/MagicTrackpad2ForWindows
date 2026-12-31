using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.Shared;
using AmtPtpControlPanel.WinUI3;

static class ApplyOutcomeTests
{
    private static readonly Func<string, string, string> Fallback = (_, fallback) => fallback;

    public static int RunAll()
    {
        int passed = 0;

        VerifyRegistrySaveError();
        Pass("ApplyOutcome.RegistrySaveError", ref passed);

        VerifyAllReloadSuccessAndOfflineScenarios();
        Pass("ApplyOutcome.ReloadSuccessAndOffline", ref passed);

        VerifyPartialSuccessAndFailureScenarios();
        Pass("ApplyOutcome.PartialSuccessAndFailures", ref passed);

        VerifyAllowNonAdminReconnectWarnings();
        Pass("ApplyOutcome.AllowNonAdminReconnectWarnings", ref passed);

        VerifyPartialApplyRetryFlowWithSharedDeviceIpcClient().GetAwaiter().GetResult();
        Pass("ApplyOutcome.PartialApplyRetryFlowWithSharedClient", ref passed);

        return passed;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception("Assertion failed: " + message);
    }

    private static void AssertEqual<T>(T actual, T expected, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new Exception($"Assertion failed ({message}): expected '{expected}', got '{actual}'");
    }

    private static void Pass(string name, ref int passed)
    {
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }

    private static void VerifyRegistrySaveError()
    {
        ApplyFeedback regErr = ApplyOutcomeEvaluator.EvaluateRegistrySaveError("Access denied", Fallback);
        AssertEqual(regErr.Severity, ApplyStatusSeverity.Error, "Registry save error severity");
        AssertEqual(regErr.RetryAction, ApplyRetryAction.RetryApply, "Registry save error retry action");
        AssertEqual(regErr.Detail, "Access denied", "Registry save error detail");

        ApplyFeedback blankErr = ApplyOutcomeEvaluator.EvaluateRegistrySaveError("   ", Fallback);
        AssertEqual(blankErr.Severity, ApplyStatusSeverity.Error, "Blank registry error severity");
        AssertEqual(blankErr.RetryAction, ApplyRetryAction.RetryApply, "Blank registry error retry action");
        AssertEqual(blankErr.Detail, (string?)null, "Blank registry error detail should be null");
    }

    private static void VerifyAllReloadSuccessAndOfflineScenarios()
    {
        ApplyFeedback bothOk = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(usbSucceeded: true, bluetoothSucceeded: true),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(bothOk.Severity, ApplyStatusSeverity.Success, "USB+BT reload severity");
        AssertEqual(bothOk.RetryAction, ApplyRetryAction.None, "USB+BT reload retry action");
        AssertEqual(bothOk.Detail, (string?)null, "USB+BT reload detail");

        ApplyFeedback btOnly = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(usbSucceeded: false, bluetoothSucceeded: true),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(btOnly.Severity, ApplyStatusSeverity.Success, "BT-only reload severity");
        AssertEqual(btOnly.RetryAction, ApplyRetryAction.None, "BT-only reload retry action");
        Assert(btOnly.Message.Contains("Bluetooth"), "BT-only message mentions Bluetooth");

        ApplyFeedback usbOnly = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(usbSucceeded: true, bluetoothSucceeded: false),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(usbOnly.Severity, ApplyStatusSeverity.Success, "USB-only reload severity");
        AssertEqual(usbOnly.RetryAction, ApplyRetryAction.None, "USB-only reload retry action");
        Assert(usbOnly.Message.Contains("USB"), "USB-only message mentions USB");

        ApplyFeedback offline = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(usbSucceeded: false, bluetoothSucceeded: false),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(offline.Severity, ApplyStatusSeverity.Informational, "Offline reload severity");
        AssertEqual(offline.RetryAction, ApplyRetryAction.RetryReload, "Offline reload retry action");
        AssertEqual(offline.Detail, (string?)null, "Offline reload detail");
    }

    private static void VerifyPartialSuccessAndFailureScenarios()
    {
        ApplyFeedback usbOkBtErr = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(
                usbSucceeded: true,
                bluetoothSucceeded: false,
                usbFailureKind: DeviceIpcFailureKind.None,
                bluetoothFailureKind: DeviceIpcFailureKind.DeviceError),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(usbOkBtErr.Severity, ApplyStatusSeverity.Error, "USB ok + BT DeviceError severity");
        AssertEqual(usbOkBtErr.RetryAction, ApplyRetryAction.RetryReload, "USB ok + BT DeviceError retry action");
        Assert(usbOkBtErr.Message.Contains("USB") && usbOkBtErr.Message.Contains("Bluetooth"), "USB ok + BT error summary");
        Assert(usbOkBtErr.Detail != null && usbOkBtErr.Detail.Contains("Bluetooth: Driver error"), "USB ok + BT error detail");

        ApplyFeedback btOkUsbTimeout = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(
                usbSucceeded: false,
                bluetoothSucceeded: true,
                usbFailureKind: DeviceIpcFailureKind.TimedOut,
                bluetoothFailureKind: DeviceIpcFailureKind.None),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(btOkUsbTimeout.Severity, ApplyStatusSeverity.Error, "BT ok + USB TimedOut severity");
        AssertEqual(btOkUsbTimeout.RetryAction, ApplyRetryAction.RetryReload, "BT ok + USB TimedOut retry action");
        Assert(btOkUsbTimeout.Message.Contains("Bluetooth") && btOkUsbTimeout.Message.Contains("USB"), "BT ok + USB timeout summary");
        Assert(btOkUsbTimeout.Detail != null && btOkUsbTimeout.Detail.Contains("USB: Timed out"), "BT ok + USB timeout detail");

        ApplyFeedback bothFailed = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(
                usbSucceeded: false,
                bluetoothSucceeded: false,
                usbFailureKind: DeviceIpcFailureKind.TimedOut,
                bluetoothFailureKind: DeviceIpcFailureKind.DeviceError),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(bothFailed.Severity, ApplyStatusSeverity.Error, "Both failed severity");
        AssertEqual(bothFailed.RetryAction, ApplyRetryAction.RetryReload, "Both failed retry action");
        Assert(
            bothFailed.Detail != null
            && bothFailed.Detail.Contains("USB: Timed out")
            && bothFailed.Detail.Contains("Bluetooth: Driver error"),
            "Both failed detail includes both transports");

        ApplyFeedback oneFailedOneDisconnected = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(
                usbSucceeded: false,
                bluetoothSucceeded: false,
                usbFailureKind: DeviceIpcFailureKind.Disconnected,
                bluetoothFailureKind: DeviceIpcFailureKind.TimedOut),
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(oneFailedOneDisconnected.Severity, ApplyStatusSeverity.Error, "Disconnected + BT timeout severity");
        AssertEqual(oneFailedOneDisconnected.RetryAction, ApplyRetryAction.RetryReload, "Disconnected + BT timeout retry action");
        Assert(
            oneFailedOneDisconnected.Detail != null
            && oneFailedOneDisconnected.Detail.Contains("Bluetooth: Timed out")
            && !oneFailedOneDisconnected.Detail.Contains("USB:"),
            "Disconnected transport is omitted from error detail");
    }

    private static void VerifyAllowNonAdminReconnectWarnings()
    {
        ApplyFeedback usbWarn = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(usbSucceeded: true, bluetoothSucceeded: false),
            allowNonAdminChanged: true,
            Fallback);
        AssertEqual(usbWarn.Severity, ApplyStatusSeverity.Warning, "USB allowNonAdmin warning severity");
        AssertEqual(usbWarn.RetryAction, ApplyRetryAction.RetryReload, "USB allowNonAdmin warning retry action");
        Assert(usbWarn.Message.Contains("Reconnect"), "USB warning includes reconnect reminder");

        ApplyFeedback btWarn = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(usbSucceeded: false, bluetoothSucceeded: true),
            allowNonAdminChanged: true,
            Fallback);
        AssertEqual(btWarn.Severity, ApplyStatusSeverity.Warning, "BT allowNonAdmin warning severity");
        AssertEqual(btWarn.RetryAction, ApplyRetryAction.RetryReload, "BT allowNonAdmin warning retry action");

        ApplyFeedback bothWarn = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(usbSucceeded: true, bluetoothSucceeded: true),
            allowNonAdminChanged: true,
            Fallback);
        AssertEqual(bothWarn.Severity, ApplyStatusSeverity.Warning, "Both allowNonAdmin warning severity");
        AssertEqual(bothWarn.RetryAction, ApplyRetryAction.RetryReload, "Both allowNonAdmin warning retry action");

        ApplyFeedback offlineWarn = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(usbSucceeded: false, bluetoothSucceeded: false),
            allowNonAdminChanged: true,
            Fallback);
        AssertEqual(offlineWarn.Severity, ApplyStatusSeverity.Warning, "Offline allowNonAdmin warning severity");
        AssertEqual(offlineWarn.RetryAction, ApplyRetryAction.RetryReload, "Offline allowNonAdmin warning retry action");

        ApplyFeedback failWarn = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            new DeviceReloadResult(
                usbSucceeded: true,
                bluetoothSucceeded: false,
                usbFailureKind: DeviceIpcFailureKind.None,
                bluetoothFailureKind: DeviceIpcFailureKind.DeviceError),
            allowNonAdminChanged: true,
            Fallback);
        AssertEqual(failWarn.Severity, ApplyStatusSeverity.Error, "Failure + allowNonAdmin keeps Error severity");
        Assert(failWarn.Message.Contains("Reconnect"), "Failure + allowNonAdmin appends reconnect reminder");
    }

    private sealed class FakeUsbTransport : IUsbDeviceTransport
    {
        private readonly Func<CancellationToken, Task<UsbPipeResult>> _reload;

        public FakeUsbTransport(Func<CancellationToken, Task<UsbPipeResult>> reload) => _reload = reload;

        public Task<UsbPipeResult> ReloadSettingsAsync(CancellationToken cancellationToken = default) => _reload(cancellationToken);

        public Task<UsbPipeResult> GetBatteryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new UsbPipeResult(false, 0u, string.Empty, DeviceIpcFailureKind.Disconnected));
    }

    private sealed class FakeBluetoothTransport : IBluetoothDeviceTransport
    {
        private readonly Func<CancellationToken, Task<IoctlResult>> _reload;

        public FakeBluetoothTransport(Func<CancellationToken, Task<IoctlResult>> reload) => _reload = reload;

        public Task<IoctlResult> ReloadSettingsAsync(CancellationToken cancellationToken = default) => _reload(cancellationToken);

        public Task<IoctlResult> GetBatteryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(IoctlResult.CreateDisconnected());
    }

    private static async Task VerifyPartialApplyRetryFlowWithSharedDeviceIpcClient()
    {
        int btAttempt = 0;
        DeviceIpcClient client = new DeviceIpcClient(
            new FakeUsbTransport(_ => Task.FromResult(new UsbPipeResult(true, 0u, string.Empty))),
            new FakeBluetoothTransport(_ =>
            {
                btAttempt++;
                return btAttempt == 1
                    ? Task.FromResult(new IoctlResult(false, 0u, IoctlResult.ErrorAccessDenied, openFailed: true))
                    : Task.FromResult(new IoctlResult(true, 0u, 0, openFailed: false));
            }));

        DeviceReloadResult first = await client.ReloadSettingsAsync();
        Assert(first.UsbSucceeded && !first.BluetoothSucceeded, "First reload must be partial success");
        AssertEqual(first.BluetoothFailureKind, DeviceIpcFailureKind.DeviceError, "First BT reload failure kind");

        ApplyFeedback firstFeedback = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            first,
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(firstFeedback.Severity, ApplyStatusSeverity.Error, "Partial apply failure must report Error");
        AssertEqual(firstFeedback.RetryAction, ApplyRetryAction.RetryReload, "Partial apply failure must offer RetryReload");
        Assert(firstFeedback.Detail != null && firstFeedback.Detail.Contains("Bluetooth: Driver error"), "Partial apply failure detail");

        DeviceReloadResult retry = await client.ReloadSettingsAsync();
        Assert(retry.UsbSucceeded && retry.BluetoothSucceeded, "Retry reload must succeed on both transports");

        ApplyFeedback retryFeedback = ApplyOutcomeEvaluator.EvaluateReloadOutcome(
            retry,
            allowNonAdminChanged: false,
            Fallback);
        AssertEqual(retryFeedback.Severity, ApplyStatusSeverity.Success, "Retry after partial apply must report Success");
        AssertEqual(retryFeedback.RetryAction, ApplyRetryAction.None, "Retry success must clear RetryAction");
    }
}
