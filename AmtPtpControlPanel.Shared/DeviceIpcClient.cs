using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace AmtPtpControlPanel.Shared
{
    public enum DeviceBatterySource
    {
        None = 0,
        Bluetooth = 1,
        Usb = 2
    }

    public readonly struct BatteryQueryResult
    {
        public BatteryQueryResult(bool success, DeviceBatterySource source, uint level)
        {
            Success = success;
            Source = source;
            Level = level;
        }

        public bool Success { get; }
        public DeviceBatterySource Source { get; }
        public uint Level { get; }

        public string SourceName
        {
            get
            {
                switch (Source)
                {
                    case DeviceBatterySource.Bluetooth:
                        return "Bluetooth";
                    case DeviceBatterySource.Usb:
                        return "USB";
                    default:
                        return string.Empty;
                }
            }
        }
    }

    public readonly struct DeviceReloadResult
    {
        public DeviceReloadResult(bool usbSucceeded, bool bluetoothSucceeded)
        {
            UsbSucceeded = usbSucceeded;
            BluetoothSucceeded = bluetoothSucceeded;
        }

        public bool UsbSucceeded { get; }
        public bool BluetoothSucceeded { get; }
        public bool AnySucceeded { get { return UsbSucceeded || BluetoothSucceeded; } }
    }

    public readonly struct UsbPipeResult
    {
        public UsbPipeResult(bool success, uint payload, string errorMessage)
        {
            Success = success;
            Payload = payload;
            ErrorMessage = errorMessage ?? string.Empty;
        }

        public bool Success { get; }
        public uint Payload { get; }
        public string ErrorMessage { get; }
    }

    public readonly struct IoctlResult
    {
        public IoctlResult(bool success, uint value, int win32Error, bool openFailed)
        {
            Success = success;
            Value = value;
            Win32Error = win32Error;
            OpenFailed = openFailed;
        }

        public bool Success { get; }
        public uint Value { get; }
        public int Win32Error { get; }
        public bool OpenFailed { get; }
    }

    public sealed class DeviceIpcOptions
    {
        public const string DefaultPipeName = "AmtPtpControlPanelUsbUmInterface";
        public const string DefaultBluetoothDevicePath = @"\\.\AmtPtpControlDeviceUm";

        public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromMilliseconds(250);
        public static readonly TimeSpan DefaultReadTimeout = TimeSpan.FromMilliseconds(1000);

        public string PipeName { get; set; } = DefaultPipeName;
        public string BluetoothDevicePath { get; set; } = DefaultBluetoothDevicePath;
        public TimeSpan ConnectTimeout { get; set; } = DefaultConnectTimeout;
        public TimeSpan ReadTimeout { get; set; } = DefaultReadTimeout;
    }

    public interface IUsbDeviceTransport
    {
        Task<bool> ReloadSettingsAsync(CancellationToken cancellationToken = default(CancellationToken));
        Task<UsbPipeResult> GetBatteryAsync(CancellationToken cancellationToken = default(CancellationToken));
    }

    public interface IBluetoothDeviceTransport
    {
        Task<bool> ReloadSettingsAsync(CancellationToken cancellationToken = default(CancellationToken));
        Task<IoctlResult> GetBatteryAsync(CancellationToken cancellationToken = default(CancellationToken));
    }

    /// <summary>
    /// Talks to the USB UMDF driver asynchronously through a named pipe with bounded connect and read timeouts.
    /// </summary>
    public sealed class UsbPipeClient : IUsbDeviceTransport
    {
        public const byte CmdReloadSettings = 0x00;
        public const byte CmdGetBattery = 0x01;

        public const byte StatusOk = 0x00;
        public const byte StatusFail = 0xFF;
        public const byte StatusUnknown = 0xFE;

        private readonly string _pipeName;
        private readonly TimeSpan _connectTimeout;
        private readonly TimeSpan _readTimeout;

        public UsbPipeClient()
            : this(new DeviceIpcOptions())
        {
        }

        public UsbPipeClient(DeviceIpcOptions options)
        {
            if (options == null)
                throw new ArgumentNullException(nameof(options));

            _pipeName = string.IsNullOrEmpty(options.PipeName)
                ? DeviceIpcOptions.DefaultPipeName
                : options.PipeName;
            _connectTimeout = options.ConnectTimeout > TimeSpan.Zero
                ? options.ConnectTimeout
                : DeviceIpcOptions.DefaultConnectTimeout;
            _readTimeout = options.ReadTimeout > TimeSpan.Zero
                ? options.ReadTimeout
                : DeviceIpcOptions.DefaultReadTimeout;
        }

        public async Task<bool> ReloadSettingsAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            UsbPipeResult result = await SendCommandAsync(CmdReloadSettings, cancellationToken).ConfigureAwait(false);
            return result.Success;
        }

        public Task<UsbPipeResult> GetBatteryAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            return SendCommandAsync(CmdGetBattery, cancellationToken);
        }

        public async Task<UsbPipeResult> SendCommandAsync(byte cmd, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            bool ioTimedOut = false;

            try
            {
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(
                    ".",
                    _pipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous))
                {
                    int connectTimeoutMs = Math.Max(1, (int)Math.Ceiling(_connectTimeout.TotalMilliseconds));

                    using (CancellationTokenSource connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        connectCts.CancelAfter(_connectTimeout);
                        await pipe.ConnectAsync(connectTimeoutMs, connectCts.Token).ConfigureAwait(false);
                    }

                    using (CancellationTokenSource ioCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        ioCts.CancelAfter(_readTimeout);

                        // Disposing the pipe on timeout/cancellation ensures an already-pending ReadAsync
                        // unblocks promptly on both .NET Framework 4.7.2 and .NET 8.
                        using (ioCts.Token.Register(() =>
                        {
                            if (!cancellationToken.IsCancellationRequested)
                                ioTimedOut = true;

                            try
                            {
                                pipe.Dispose();
                            }
                            catch
                            {
                            }
                        }))
                        {
                            byte[] commandBuffer = new byte[] { cmd };
                            await pipe.WriteAsync(commandBuffer, 0, 1, ioCts.Token).ConfigureAwait(false);
                            await pipe.FlushAsync(ioCts.Token).ConfigureAwait(false);

                            byte[] response = new byte[2];
                            int read = 0;
                            while (read < response.Length)
                            {
                                int n = await pipe.ReadAsync(response, read, response.Length - read, ioCts.Token).ConfigureAwait(false);
                                if (n <= 0)
                                    throw new IOException("Pipe closed before full response.");
                                read += n;
                            }

                            byte status = response[0];
                            byte payload = response[1];

                            switch (status)
                            {
                                case StatusOk:
                                    return new UsbPipeResult(true, cmd == CmdGetBattery ? (uint)payload : 0u, string.Empty);
                                case StatusFail:
                                    return new UsbPipeResult(false, 0u, "Driver reported failure.");
                                case StatusUnknown:
                                    return new UsbPipeResult(false, 0u, "Driver reported unknown command.");
                                default:
                                    return new UsbPipeResult(false, 0u, string.Format("Unexpected status 0x{0:X2}.", status));
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw;

                return new UsbPipeResult(
                    false,
                    0u,
                    ioTimedOut ? "Timed out waiting for driver pipe response." : "Timed out waiting for driver pipe.");
            }
            catch (TimeoutException)
            {
                return new UsbPipeResult(false, 0u, "Timed out waiting for driver pipe.");
            }
            catch (ObjectDisposedException)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);

                if (ioTimedOut)
                    return new UsbPipeResult(false, 0u, "Timed out waiting for driver pipe response.");

                return new UsbPipeResult(false, 0u, "Driver pipe was closed unexpectedly.");
            }
            catch (IOException ex)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);

                if (ioTimedOut)
                    return new UsbPipeResult(false, 0u, "Timed out waiting for driver pipe response.");

                return new UsbPipeResult(false, 0u, "Error: " + ex.Message);
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);

                return new UsbPipeResult(false, 0u, "Error: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// Talks to the Bluetooth driver control device through DeviceIoControl off the UI thread.
    /// </summary>
    public sealed class BluetoothDeviceClient : IBluetoothDeviceTransport
    {
        private const uint FILE_DEVICE_UNKNOWN = 0x00000022;
        private const uint METHOD_BUFFERED = 0;
        private const uint FILE_ANY_ACCESS = 0;

        private static uint CTL_CODE(uint deviceType, uint function, uint method, uint access)
        {
            return (deviceType << 16) | (access << 14) | (function << 2) | method;
        }

        public static readonly uint IOCTL_RELOAD_SETTINGS =
            CTL_CODE(FILE_DEVICE_UNKNOWN, 0x800, METHOD_BUFFERED, FILE_ANY_ACCESS);

        public static readonly uint IOCTL_GET_BATTERY =
            CTL_CODE(FILE_DEVICE_UNKNOWN, 0x801, METHOD_BUFFERED, FILE_ANY_ACCESS);

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;

        private readonly string _devicePath;

        public BluetoothDeviceClient()
            : this(new DeviceIpcOptions())
        {
        }

        public BluetoothDeviceClient(DeviceIpcOptions options)
        {
            if (options == null)
                throw new ArgumentNullException(nameof(options));

            _devicePath = string.IsNullOrEmpty(options.BluetoothDevicePath)
                ? DeviceIpcOptions.DefaultBluetoothDevicePath
                : options.BluetoothDevicePath;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern SafeFileHandle CreateFile(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            IntPtr lpInBuffer,
            uint nInBufferSize,
            IntPtr lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        public async Task<bool> ReloadSettingsAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            IoctlResult result = await SendIoctlAsync(IOCTL_RELOAD_SETTINGS, false, cancellationToken).ConfigureAwait(false);
            return result.Success;
        }

        public Task<IoctlResult> GetBatteryAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            return SendIoctlAsync(IOCTL_GET_BATTERY, true, cancellationToken);
        }

        public Task<IoctlResult> SendIoctlAsync(uint code, bool expectData, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.Run(() => ExecuteIoctl(code, expectData, cancellationToken), cancellationToken);
        }

        private IoctlResult ExecuteIoctl(uint code, bool expectData, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            IntPtr pOutBuffer = IntPtr.Zero;

            try
            {
                using (SafeFileHandle hDevice = CreateFile(
                    _devicePath,
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    0,
                    IntPtr.Zero))
                {
                    if (hDevice.IsInvalid)
                        return new IoctlResult(false, 0u, Marshal.GetLastWin32Error(), true);

                    cancellationToken.ThrowIfCancellationRequested();

                    uint outBufferSize = 0;
                    if (expectData)
                    {
                        outBufferSize = sizeof(uint);
                        pOutBuffer = Marshal.AllocHGlobal((int)outBufferSize);
                    }

                    uint bytesReturned;
                    bool success = DeviceIoControl(
                        hDevice,
                        code,
                        IntPtr.Zero,
                        0,
                        pOutBuffer,
                        outBufferSize,
                        out bytesReturned,
                        IntPtr.Zero);

                    if (success)
                    {
                        uint value = expectData ? (uint)Marshal.ReadInt32(pOutBuffer) : 0u;
                        return new IoctlResult(true, value, 0, false);
                    }

                    return new IoctlResult(false, 0u, Marshal.GetLastWin32Error(), false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return new IoctlResult(false, 0u, 0, true);
            }
            finally
            {
                if (pOutBuffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(pOutBuffer);
            }
        }
    }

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

            Task<bool> usbTask = _usb.ReloadSettingsAsync(cancellationToken);
            Task<bool> btTask = _bluetooth.ReloadSettingsAsync(cancellationToken);

            await Task.WhenAll(usbTask, btTask).ConfigureAwait(false);

            return new DeviceReloadResult(usbTask.Result, btTask.Result);
        }

        /// <summary>
        /// Queries battery level off the UI thread, preferring Bluetooth over USB when both respond.
        /// </summary>
        public async Task<BatteryQueryResult> GetBatteryAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            IoctlResult btResult = await _bluetooth.GetBatteryAsync(cancellationToken).ConfigureAwait(false);
            if (btResult.Success)
                return new BatteryQueryResult(true, DeviceBatterySource.Bluetooth, btResult.Value);

            cancellationToken.ThrowIfCancellationRequested();

            UsbPipeResult usbResult = await _usb.GetBatteryAsync(cancellationToken).ConfigureAwait(false);
            if (usbResult.Success)
                return new BatteryQueryResult(true, DeviceBatterySource.Usb, usbResult.Payload);

            return new BatteryQueryResult(false, DeviceBatterySource.None, 0u);
        }
    }
}
