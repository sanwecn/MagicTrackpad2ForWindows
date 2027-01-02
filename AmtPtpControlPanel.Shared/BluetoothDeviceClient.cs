using System;
using System.Threading;
using System.Threading.Tasks;

namespace AmtPtpControlPanel.Shared
{
    /// <summary>
    /// Talks to the Bluetooth driver control device through overlapped DeviceIoControl with a cancellable deadline.
    /// </summary>
    public sealed partial class BluetoothDeviceClient : IBluetoothDeviceTransport
    {
        private const uint FILE_DEVICE_UNKNOWN = 0x00000022;
        private const uint METHOD_BUFFERED = 0;
        private const uint FILE_ANY_ACCESS = 0;
        private const uint FILE_WRITE_ACCESS = 0x0002;

        private static uint CTL_CODE(uint deviceType, uint function, uint method, uint access)
        {
            return (deviceType << 16) | (access << 14) | (function << 2) | method;
        }

        public static readonly uint IOCTL_RELOAD_SETTINGS =
            CTL_CODE(FILE_DEVICE_UNKNOWN, 0x800, METHOD_BUFFERED, FILE_ANY_ACCESS);

        public static readonly uint IOCTL_GET_BATTERY =
            CTL_CODE(FILE_DEVICE_UNKNOWN, 0x801, METHOD_BUFFERED, FILE_ANY_ACCESS);

        public static readonly uint IOCTL_PTPFILTER_ACTUATE =
            CTL_CODE(FILE_DEVICE_UNKNOWN, 0x802, METHOD_BUFFERED, FILE_WRITE_ACCESS);

        private readonly string _devicePath;
        private readonly string _batteryDevicePath;
        private readonly string _hapticDevicePath;
        private readonly TimeSpan _timeout;
        private readonly IBluetoothIoctlExecutor _executor;

        public BluetoothDeviceClient()
            : this(new DeviceIpcOptions(), Win32BluetoothIoctlExecutor.Instance)
        {
        }

        public BluetoothDeviceClient(DeviceIpcOptions options)
            : this(options, Win32BluetoothIoctlExecutor.Instance)
        {
        }

        public BluetoothDeviceClient(DeviceIpcOptions options, IBluetoothIoctlExecutor executor)
        {
            if (options == null)
                throw new ArgumentNullException(nameof(options));
            if (executor == null)
                throw new ArgumentNullException(nameof(executor));

            _devicePath = string.IsNullOrEmpty(options.BluetoothDevicePath)
                ? DeviceIpcOptions.DefaultBluetoothDevicePath
                : options.BluetoothDevicePath;
            if (!string.IsNullOrEmpty(options.BluetoothBatteryDevicePath))
            {
                _batteryDevicePath = options.BluetoothBatteryDevicePath;
            }
            else if (string.Equals(_devicePath, DeviceIpcOptions.DefaultBluetoothDevicePath, StringComparison.OrdinalIgnoreCase))
            {
                _batteryDevicePath = DeviceIpcOptions.DefaultBluetoothBatteryDevicePath;
            }
            else
            {
                _batteryDevicePath = _devicePath;
            }
            if (!string.IsNullOrEmpty(options.BluetoothHapticDevicePath))
            {
                _hapticDevicePath = options.BluetoothHapticDevicePath;
            }
            else if (string.Equals(_devicePath, DeviceIpcOptions.DefaultBluetoothDevicePath, StringComparison.OrdinalIgnoreCase))
            {
                _hapticDevicePath = DeviceIpcOptions.DefaultBluetoothHapticDevicePath;
            }
            else
            {
                _hapticDevicePath = _devicePath;
            }
            _timeout = options.BluetoothTimeout > TimeSpan.Zero
                ? options.BluetoothTimeout
                : DeviceIpcOptions.DefaultBluetoothTimeout;
            _executor = executor;
        }

        public Task<IoctlResult> ReloadSettingsAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            return SendIoctlAsync(_devicePath, IOCTL_RELOAD_SETTINGS, false, cancellationToken);
        }

        public async Task<IoctlResult> GetBatteryAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            // Prefer the read-only interactive-user battery device so standard users can
            // query Bluetooth battery without elevation; fall back to the admin control
            // device for compatibility with older driver versions.
            IoctlResult primary = await SendIoctlAsync(_batteryDevicePath, IOCTL_GET_BATTERY, true, cancellationToken).ConfigureAwait(false);
            if (!EndpointFallbackPolicy.ShouldFallback(_batteryDevicePath, _devicePath, primary))
                return primary;

            IoctlResult fallback = await SendIoctlAsync(_devicePath, IOCTL_GET_BATTERY, true, cancellationToken).ConfigureAwait(false);
            return EndpointFallbackPolicy.SelectBluetoothFallbackResult(primary, fallback, false);
        }

        public async Task<IoctlResult> ActuateAsync(uint feedbackClick, CancellationToken cancellationToken = default(CancellationToken))
        {
            uint strength = feedbackClick & 0xFFFFFFu;

            // Prefer the actuation-only haptic device (\\.\AmtPtpHapticDeviceUm) so
            // standard users can preview clicks when AllowNonAdminAccess is enabled.
            // Fall back to the admin control device only if the haptic symlink is absent.
            IoctlResult primary = await SendIoctlAsync(_hapticDevicePath, IOCTL_PTPFILTER_ACTUATE, strength, true, false, cancellationToken).ConfigureAwait(false);
            if (!EndpointFallbackPolicy.ShouldFallback(_hapticDevicePath, _devicePath, primary, requireMissingOpen: true))
                return primary;

            IoctlResult fallback = await SendIoctlAsync(_devicePath, IOCTL_PTPFILTER_ACTUATE, strength, true, false, cancellationToken).ConfigureAwait(false);
            // If the haptic device does not exist (e.g. no Bluetooth trackpad connected) and the
            // admin-only control device denies an unelevated open, preserve the primary not-found
            // result so the UI reports NoDevice instead of a misleading AccessDenied.
            return EndpointFallbackPolicy.SelectBluetoothFallbackResult(primary, fallback, true);
        }

        public Task<IoctlResult> SendIoctlAsync(uint code, bool expectData, CancellationToken cancellationToken = default(CancellationToken))
        {
            return SendIoctlAsync(_devicePath, code, 0u, false, expectData, cancellationToken);
        }

        public Task<IoctlResult> SendIoctlAsync(
            uint code,
            uint input,
            bool hasInput,
            bool expectData,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return SendIoctlAsync(_devicePath, code, input, hasInput, expectData, cancellationToken);
        }

        private Task<IoctlResult> SendIoctlAsync(string devicePath, uint code, bool expectData, CancellationToken cancellationToken)
        {
            return SendIoctlAsync(devicePath, code, 0u, false, expectData, cancellationToken);
        }

        private async Task<IoctlResult> SendIoctlAsync(
            string devicePath,
            uint code,
            uint input,
            bool hasInput,
            bool expectData,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using (CancellationTokenSource deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                deadlineCts.CancelAfter(_timeout);

                try
                {
                    Task<IoctlResult> ioctlTask = hasInput
                        ? _executor.ExecuteAsync(devicePath, code, input, true, expectData, deadlineCts.Token)
                        : _executor.ExecuteAsync(devicePath, code, expectData, deadlineCts.Token);
                    IoctlResult result = await BoundedTaskHelper.AwaitBoundedAsync(ioctlTask, deadlineCts.Token).ConfigureAwait(false);

                    if (!result.Success &&
                        result.Win32Error == IoctlResult.ErrorOperationAborted &&
                        deadlineCts.IsCancellationRequested)
                    {
                        if (cancellationToken.IsCancellationRequested)
                            throw new OperationCanceledException(cancellationToken);

                        return IoctlResult.CreateTimeout();
                    }

                    return result;
                }
                catch (OperationCanceledException)
                {
                    if (cancellationToken.IsCancellationRequested)
                        throw;

                    return IoctlResult.CreateTimeout();
                }
                catch (TimeoutException)
                {
                    return IoctlResult.CreateTimeout();
                }
                catch (Exception ex)
                {
                    if (cancellationToken.IsCancellationRequested)
                        throw new OperationCanceledException(cancellationToken);

                    return IoctlResult.CreateDeviceError("Error: " + ex.Message);
                }
            }
        }
    }
}
