using System;
using System.Threading;
using System.Threading.Tasks;
using AmtPtpControlPanel.Shared;

namespace AmtPtpControlPanel.WinUI3
{
    public enum ConnectionState
    {
        Probing,
        Connected,
        Disconnected,
        Error
    }

    public sealed class BatteryProbeResult
    {
        public ConnectionState State { get; init; }
        public string? Transport { get; init; }
        public uint? BatteryLevel { get; init; }
        public BatteryChargingState ChargingState { get; init; } = BatteryChargingState.Unknown;
        public byte? RawChargingFlags { get; init; }
        public string? ErrorDetail { get; init; }
        public DeviceIpcFailureKind FailureKind { get; init; }
        public bool TimedOut => FailureKind == DeviceIpcFailureKind.TimedOut;
        public DateTime Timestamp { get; init; } = DateTime.Now;
    }

    public sealed class DriverReloadResult
    {
        public bool UsbReloaded { get; init; }
        public bool BluetoothReloaded { get; init; }
        public DeviceIpcFailureKind UsbFailureKind { get; init; }
        public DeviceIpcFailureKind BluetoothFailureKind { get; init; }
        public bool AnyReloaded => UsbReloaded || BluetoothReloaded;
        public bool AnyTimedOut =>
            UsbFailureKind == DeviceIpcFailureKind.TimedOut ||
            BluetoothFailureKind == DeviceIpcFailureKind.TimedOut;
        public bool UsbFailed =>
            !UsbReloaded &&
            UsbFailureKind != DeviceIpcFailureKind.None &&
            UsbFailureKind != DeviceIpcFailureKind.Disconnected;
        public bool BluetoothFailed =>
            !BluetoothReloaded &&
            BluetoothFailureKind != DeviceIpcFailureKind.None &&
            BluetoothFailureKind != DeviceIpcFailureKind.Disconnected;
        public bool AnyFailed => UsbFailed || BluetoothFailed;
        public bool NeedsAttention => !AnyReloaded || AnyFailed;
    }

    /// <summary>
    /// Diagnostic and connection-state probe facade backed by the shared <see cref="DeviceIpcClient"/>.
    /// </summary>
    public static class TrackpadDeviceProbe
    {
        public static bool ShouldShowReloadWarning(DeviceReloadResult reload)
        {
            bool usbFailed = !reload.UsbSucceeded
                && reload.UsbFailureKind != DeviceIpcFailureKind.None
                && reload.UsbFailureKind != DeviceIpcFailureKind.Disconnected;
            bool btFailed = reload.BluetoothFailed || (!reload.BluetoothSucceeded
                && reload.BluetoothFailureKind != DeviceIpcFailureKind.None
                && reload.BluetoothFailureKind != DeviceIpcFailureKind.Disconnected);
            bool anyReloaded = reload.UsbSucceeded || reload.BluetoothSucceeded;

            return !anyReloaded || usbFailed || btFailed;
        }
        public static async Task<BatteryProbeResult> ProbeConnectionAsync(
            CancellationToken cancellationToken = default,
            DeviceIpcClient? client = null)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                DeviceIpcClient ipcClient = client ?? DeviceIpcClient.Default;
                BatteryQueryResult result = await ipcClient.GetBatteryAsync(cancellationToken).ConfigureAwait(false);

                if (result.Success)
                {
                    if (result.Level <= 100)
                    {
                        return new BatteryProbeResult
                        {
                            State = ConnectionState.Connected,
                            Transport = result.SourceName,
                            BatteryLevel = result.Level,
                            ChargingState = result.ChargingState,
                            RawChargingFlags = result.RawChargingFlags,
                            FailureKind = DeviceIpcFailureKind.None,
                            Timestamp = DateTime.Now
                        };
                    }

                    return new BatteryProbeResult
                    {
                        State = ConnectionState.Error,
                        Transport = result.SourceName,
                        ErrorDetail = $"{result.SourceName} driver returned invalid battery level ({result.Level}%).",
                        FailureKind = DeviceIpcFailureKind.DeviceError,
                        Timestamp = DateTime.Now
                    };
                }

                if (result.FailureKind == DeviceIpcFailureKind.TimedOut)
                {
                    string timedOutTransport =
                        result.BluetoothFailureKind == DeviceIpcFailureKind.TimedOut &&
                        result.UsbFailureKind == DeviceIpcFailureKind.TimedOut
                            ? "Bluetooth and USB"
                            : result.BluetoothFailureKind == DeviceIpcFailureKind.TimedOut
                                ? "Bluetooth"
                                : "USB";

                    return new BatteryProbeResult
                    {
                        State = ConnectionState.Error,
                        ErrorDetail = $"Timed out waiting for a response from the {timedOutTransport} Magic Trackpad 2 driver.",
                        FailureKind = DeviceIpcFailureKind.TimedOut,
                        Timestamp = DateTime.Now
                    };
                }

                if (result.FailureKind == DeviceIpcFailureKind.DeviceError)
                {
                    string errorTransport =
                        result.BluetoothFailureKind == DeviceIpcFailureKind.DeviceError &&
                        result.UsbFailureKind == DeviceIpcFailureKind.DeviceError
                            ? "Bluetooth and USB"
                            : result.BluetoothFailureKind == DeviceIpcFailureKind.DeviceError
                                ? "Bluetooth"
                                : "USB";

                    return new BatteryProbeResult
                    {
                        State = ConnectionState.Error,
                        ErrorDetail = $"{errorTransport} driver reported a communication error.",
                        FailureKind = DeviceIpcFailureKind.DeviceError,
                        Timestamp = DateTime.Now
                    };
                }

                return new BatteryProbeResult
                {
                    State = ConnectionState.Disconnected,
                    FailureKind = DeviceIpcFailureKind.Disconnected,
                    Timestamp = DateTime.Now
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new BatteryProbeResult
                {
                    State = ConnectionState.Error,
                    ErrorDetail = ex.Message,
                    FailureKind = DeviceIpcFailureKind.DeviceError,
                    Timestamp = DateTime.Now
                };
            }
        }

        public static async Task<DriverReloadResult> ReloadDriversAsync(
            CancellationToken cancellationToken = default,
            DeviceIpcClient? client = null)
        {
            cancellationToken.ThrowIfCancellationRequested();

            DeviceIpcClient ipcClient = client ?? DeviceIpcClient.Default;
            DeviceReloadResult result = await ipcClient.ReloadSettingsAsync(cancellationToken).ConfigureAwait(false);

            return new DriverReloadResult
            {
                UsbReloaded = result.UsbSucceeded,
                BluetoothReloaded = result.BluetoothSucceeded,
                UsbFailureKind = result.UsbFailureKind,
                BluetoothFailureKind = result.BluetoothFailureKind
            };
        }
    }
}
