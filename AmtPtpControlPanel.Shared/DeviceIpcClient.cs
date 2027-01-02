using System;
using System.Threading;
using System.Threading.Tasks;

namespace AmtPtpControlPanel.Shared
{
    /// <summary>
    /// Coordinates asynchronous USB and Bluetooth driver IPC operations.
    /// </summary>
    public sealed class DeviceIpcClient
    {
        public static DeviceIpcClient Default { get; } = new DeviceIpcClient();

        private readonly IUsbDeviceTransport _usb;
        private readonly IBluetoothDeviceTransport _bluetooth;

        public DeviceIpcClient()
            : this(new DeviceIpcOptions())
        {
        }

        public DeviceIpcClient(DeviceIpcOptions options)
            : this(new UsbPipeClient(options), new BluetoothDeviceClient(options))
        {
        }

        public DeviceIpcClient(IUsbDeviceTransport usb, IBluetoothDeviceTransport bluetooth)
        {
            if (usb == null)
                throw new ArgumentNullException(nameof(usb));
            if (bluetooth == null)
                throw new ArgumentNullException(nameof(bluetooth));

            _usb = usb;
            _bluetooth = bluetooth;
        }

        /// <summary>
        /// Notifies both USB and Bluetooth drivers to reload settings in parallel.
        /// </summary>
        public async Task<DeviceReloadResult> ReloadSettingsAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            Task<UsbPipeResult> usbTask = _usb.ReloadSettingsAsync(cancellationToken);
            Task<IoctlResult> btTask = _bluetooth.ReloadSettingsAsync(cancellationToken);

            await Task.WhenAll(usbTask, btTask).ConfigureAwait(false);

            UsbPipeResult usbResult = usbTask.Result;
            IoctlResult btResult = btTask.Result;

            bool btNotPresent = !btResult.Success &&
                EndpointFallbackPolicy.IsMissingEndpointOpen(btResult.OpenFailed, btResult.Win32Error);

            return new DeviceReloadResult(
                usbResult.Success,
                btResult.Success,
                usbResult.FailureKind,
                btResult.FailureKind,
                btResult.Win32Error,
                btNotPresent,
                usbResult.ErrorMessage,
                btResult.GetErrorMessage());
        }

        /// <summary>
        /// Queries battery level off the UI thread, preferring Bluetooth over USB when both respond.
        /// </summary>
        public async Task<BatteryQueryResult> GetBatteryAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            IoctlResult btResult = await _bluetooth.GetBatteryAsync(cancellationToken).ConfigureAwait(false);
            if (btResult.Success)
            {
                return new BatteryQueryResult(
                    true,
                    DeviceBatterySource.Bluetooth,
                    btResult.Value,
                    DeviceIpcFailureKind.None,
                    DeviceIpcFailureKind.None,
                    DeviceIpcFailureKind.None);
            }

            bool btAccessDenied = !btResult.Success && btResult.Win32Error == IoctlResult.ErrorAccessDenied;

            cancellationToken.ThrowIfCancellationRequested();

            UsbPipeResult usbResult = await _usb.GetBatteryAsync(cancellationToken).ConfigureAwait(false);
            if (usbResult.Success)
            {
                return new BatteryQueryResult(
                    true,
                    DeviceBatterySource.Usb,
                    usbResult.Payload,
                    DeviceIpcFailureKind.None,
                    btResult.FailureKind,
                    DeviceIpcFailureKind.None,
                    btAccessDenied);
            }

            DeviceIpcFailureKind combinedFailure;
            if (btResult.TimedOut || usbResult.TimedOut)
            {
                combinedFailure = DeviceIpcFailureKind.TimedOut;
            }
            else if (btResult.FailureKind == DeviceIpcFailureKind.DeviceError ||
                     usbResult.FailureKind == DeviceIpcFailureKind.DeviceError)
            {
                combinedFailure = DeviceIpcFailureKind.DeviceError;
            }
            else
            {
                combinedFailure = DeviceIpcFailureKind.Disconnected;
            }

            return new BatteryQueryResult(
                false,
                DeviceBatterySource.None,
                0u,
                combinedFailure,
                btResult.FailureKind,
                usbResult.FailureKind,
                btAccessDenied);
        }

        /// <summary>
        /// Fires a one-shot haptic preview click without persisting settings or reloading drivers.
        /// Tries Bluetooth first; if Bluetooth reports busy (from the kernel burst/in-progress guard),
        /// returns Busy immediately as a bounded outcome; otherwise falls back to USB.
        /// </summary>
        public async Task<HapticActuationStatus> ActuateAsync(uint feedbackClick, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            IoctlResult btResult = await _bluetooth.ActuateAsync(feedbackClick, cancellationToken).ConfigureAwait(false);
            HapticActuationStatus btStatus = ClassifyBluetoothActuationResult(btResult);
            if (btStatus == HapticActuationStatus.Succeeded || btStatus == HapticActuationStatus.Busy)
                return btStatus;

            cancellationToken.ThrowIfCancellationRequested();

            UsbPipeResult usbResult = await _usb.ActuateAsync(feedbackClick, cancellationToken).ConfigureAwait(false);
            HapticActuationStatus usbStatus = ClassifyUsbActuationResult(usbResult);
            return CombineActuationStatuses(btStatus, usbStatus);
        }

        public static HapticActuationStatus ClassifyBluetoothActuationResult(IoctlResult result)
        {
            if (result.Success)
                return HapticActuationStatus.Succeeded;

            if (result.IsAccessDenied)
                return HapticActuationStatus.AccessDenied;

            if (result.IsBusy)
                return HapticActuationStatus.Busy;

            if (result.IsDisconnected)
                return HapticActuationStatus.NoDevice;

            return HapticActuationStatus.Failed;
        }

        public static HapticActuationStatus ClassifyUsbActuationResult(UsbPipeResult result)
        {
            if (result.Success)
                return HapticActuationStatus.Succeeded;

            if (result.IsAccessDenied)
                return HapticActuationStatus.AccessDenied;

            if (result.IsBusy)
                return HapticActuationStatus.Busy;

            if (result.IsDisconnected)
                return HapticActuationStatus.NoDevice;

            return HapticActuationStatus.Failed;
        }

        public static HapticActuationStatus CombineActuationStatuses(HapticActuationStatus btStatus, HapticActuationStatus usbStatus)
        {
            if (btStatus == HapticActuationStatus.Succeeded || usbStatus == HapticActuationStatus.Succeeded)
                return HapticActuationStatus.Succeeded;

            if (btStatus == HapticActuationStatus.AccessDenied || usbStatus == HapticActuationStatus.AccessDenied)
                return HapticActuationStatus.AccessDenied;

            if (btStatus == HapticActuationStatus.Busy || usbStatus == HapticActuationStatus.Busy)
                return HapticActuationStatus.Busy;

            if (btStatus == HapticActuationStatus.Failed || usbStatus == HapticActuationStatus.Failed)
                return HapticActuationStatus.Failed;

            return HapticActuationStatus.NoDevice;
        }
    }
}
