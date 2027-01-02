using System;
using System.ComponentModel;
using System.IO;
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

    public enum DeviceIpcFailureKind
    {
        None = 0,
        Disconnected = 1,
        TimedOut = 2,
        DeviceError = 3
    }

    public enum HapticActuationStatus
    {
        Succeeded = 0,
        NoDevice = 1,
        AccessDenied = 2,
        Busy = 3,
        Failed = 4
    }

    public readonly struct BatteryQueryResult
    {
        public BatteryQueryResult(bool success, DeviceBatterySource source, uint level)
            : this(success, source, level, success ? DeviceIpcFailureKind.None : DeviceIpcFailureKind.Disconnected, DeviceIpcFailureKind.None, DeviceIpcFailureKind.None, false)
        {
        }

        public BatteryQueryResult(
            bool success, DeviceBatterySource source, uint level,
            DeviceIpcFailureKind failureKind, DeviceIpcFailureKind bluetoothFailureKind, DeviceIpcFailureKind usbFailureKind)
            : this(success, source, level, failureKind, bluetoothFailureKind, usbFailureKind, false)
        {
        }

        public BatteryQueryResult(
            bool success, DeviceBatterySource source, uint level,
            DeviceIpcFailureKind failureKind, DeviceIpcFailureKind bluetoothFailureKind, DeviceIpcFailureKind usbFailureKind,
            bool bluetoothAccessDenied)
        {
            Success = success;
            Source = source;
            Level = level;
            FailureKind = success ? DeviceIpcFailureKind.None : failureKind;
            BluetoothFailureKind = bluetoothFailureKind;
            UsbFailureKind = usbFailureKind;
            BluetoothAccessDenied = bluetoothAccessDenied;
        }

        public bool Success { get; }
        public DeviceBatterySource Source { get; }
        public uint Level { get; }
        public DeviceIpcFailureKind FailureKind { get; }
        public DeviceIpcFailureKind BluetoothFailureKind { get; }
        public DeviceIpcFailureKind UsbFailureKind { get; }
        public bool BluetoothAccessDenied { get; }
        public bool TimedOut { get { return !Success && FailureKind == DeviceIpcFailureKind.TimedOut; } }
        public bool IsDisconnected { get { return !Success && FailureKind == DeviceIpcFailureKind.Disconnected; } }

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

    public enum TransportReloadStatus
    {
        NotAttempted = 0,
        Succeeded = 1,
        NotPresent = 2,
        Failed = 3
    }

    public readonly struct TransportReloadResult
    {
        public TransportReloadStatus Status { get; }
        public int ErrorCode { get; }
        public string Detail { get; }

        public TransportReloadResult(TransportReloadStatus status, int errorCode = 0, string detail = "")
        {
            Status = status;
            ErrorCode = errorCode;
            Detail = detail ?? string.Empty;
        }

        public static TransportReloadResult NotAttempted() { return new TransportReloadResult(TransportReloadStatus.NotAttempted); }
        public static TransportReloadResult Succeeded() { return new TransportReloadResult(TransportReloadStatus.Succeeded); }
        public static TransportReloadResult NotPresent(int errorCode = 0, string detail = "") { return new TransportReloadResult(TransportReloadStatus.NotPresent, errorCode, detail); }
        public static TransportReloadResult Failed(string detail = "", int errorCode = 0) { return new TransportReloadResult(TransportReloadStatus.Failed, errorCode, detail); }

        public static TransportReloadResult FromIpc(bool succeeded, DeviceIpcFailureKind failureKind)
        {
            if (succeeded)
                return Succeeded();
            if (failureKind == DeviceIpcFailureKind.Disconnected)
                return NotPresent();
            if (failureKind == DeviceIpcFailureKind.TimedOut)
                return Failed("Timed out waiting for driver reload.", 1460);
            return Failed("Driver reload failed.");
        }
    }

    public readonly struct DeviceReloadResult
    {
        public DeviceReloadResult(bool usbSucceeded, bool bluetoothSucceeded)
            : this(
                usbSucceeded,
                bluetoothSucceeded,
                usbSucceeded ? DeviceIpcFailureKind.None : DeviceIpcFailureKind.Disconnected,
                bluetoothSucceeded ? DeviceIpcFailureKind.None : DeviceIpcFailureKind.Disconnected)
        {
        }

        public DeviceReloadResult(
            bool usbSucceeded, bool bluetoothSucceeded,
            DeviceIpcFailureKind usbFailureKind, DeviceIpcFailureKind bluetoothFailureKind)
            : this(
                usbSucceeded, bluetoothSucceeded, usbFailureKind, bluetoothFailureKind,
                0, !bluetoothSucceeded && bluetoothFailureKind == DeviceIpcFailureKind.Disconnected)
        {
        }

        public DeviceReloadResult(
            bool usbSucceeded, bool bluetoothSucceeded,
            DeviceIpcFailureKind usbFailureKind, DeviceIpcFailureKind bluetoothFailureKind,
            int bluetoothErrorCode, bool bluetoothDeviceNotPresent,
            string usbErrorMessage = "", string bluetoothErrorMessage = "")
        {
            UsbSucceeded = usbSucceeded;
            BluetoothSucceeded = bluetoothSucceeded;
            UsbFailureKind = usbSucceeded ? DeviceIpcFailureKind.None : usbFailureKind;
            BluetoothFailureKind = bluetoothSucceeded ? DeviceIpcFailureKind.None : bluetoothFailureKind;
            BluetoothErrorCode = bluetoothSucceeded ? 0 : bluetoothErrorCode;
            BluetoothDeviceNotPresent = !bluetoothSucceeded && bluetoothDeviceNotPresent;
            UsbErrorMessage = usbSucceeded ? string.Empty : (usbErrorMessage ?? string.Empty);
            BluetoothErrorMessage = bluetoothSucceeded ? string.Empty : (bluetoothErrorMessage ?? string.Empty);
        }

        public bool UsbSucceeded { get; }
        public bool BluetoothSucceeded { get; }
        public bool AnySucceeded { get { return UsbSucceeded || BluetoothSucceeded; } }
        public DeviceIpcFailureKind UsbFailureKind { get; }
        public DeviceIpcFailureKind BluetoothFailureKind { get; }
        public int BluetoothErrorCode { get; }
        public bool BluetoothDeviceNotPresent { get; }
        public bool BluetoothFailed { get { return !BluetoothSucceeded && !BluetoothDeviceNotPresent; } }
        public string UsbErrorMessage { get; }
        public string BluetoothErrorMessage { get; }
        public bool UsbFailed { get { return !UsbSucceeded && UsbFailureKind != DeviceIpcFailureKind.Disconnected; } }
        public bool AnyFailed { get { return UsbFailed || BluetoothFailed; } }
        public bool AnyTimedOut { get { return UsbFailureKind == DeviceIpcFailureKind.TimedOut || BluetoothFailureKind == DeviceIpcFailureKind.TimedOut; } }
    }

    public readonly struct UsbPipeResult
    {
        public UsbPipeResult(bool success, uint payload, string errorMessage)
            : this(success, payload, errorMessage, success ? DeviceIpcFailureKind.None : DeviceIpcFailureKind.DeviceError)
        {
        }

        public UsbPipeResult(bool success, uint payload, string errorMessage, DeviceIpcFailureKind failureKind)
            : this(success, payload, errorMessage, failureKind, false)
        {
        }

        public UsbPipeResult(bool success, uint payload, string errorMessage, DeviceIpcFailureKind failureKind, bool isAccessDenied)
            : this(success, payload, errorMessage, failureKind, isAccessDenied, 0, false, false)
        {
        }

        public UsbPipeResult(
            bool success, uint payload, string errorMessage,
            DeviceIpcFailureKind failureKind, bool isAccessDenied,
            int win32Error, bool isBusy = false, bool openFailed = false)
        {
            Success = success;
            Payload = payload;
            ErrorMessage = errorMessage ?? string.Empty;
            FailureKind = success ? DeviceIpcFailureKind.None : failureKind;
            Win32Error = success ? 0 : win32Error;
            IsAccessDenied = !success && (isAccessDenied || win32Error == IoctlResult.ErrorAccessDenied);
            IsBusy = !success && (isBusy || win32Error == IoctlResult.ErrorBusy);
            OpenFailed = !success && openFailed;
        }

        public bool Success { get; }
        public uint Payload { get; }
        public string ErrorMessage { get; }
        public DeviceIpcFailureKind FailureKind { get; }
        public int Win32Error { get; }
        public bool IsAccessDenied { get; }
        public bool IsBusy { get; }
        public bool OpenFailed { get; }
        public bool TimedOut { get { return !Success && FailureKind == DeviceIpcFailureKind.TimedOut; } }
        public bool IsDisconnected { get { return !Success && FailureKind == DeviceIpcFailureKind.Disconnected; } }
    }

    public readonly struct IoctlResult
    {
        public const int ErrorFileNotFound = 2;
        public const int ErrorPathNotFound = 3;
        public const int ErrorAccessDenied = 5;
        public const int ErrorInvalidHandle = 6;
        public const int ErrorInvalidData = 13;
        public const int ErrorNotReady = 21;
        public const int ErrorGenFailure = 31;
        public const int ErrorBrokenPipe = 109;
        public const int ErrorSemTimeout = 121;
        public const int ErrorBusy = 170;
        public const int WaitTimeout = 258;
        public const int ErrorNoSuchDevice = 433;
        public const int ErrorOperationAborted = 995;
        public const int ErrorDeviceNotConnected = 1167;

        private readonly string _errorMessage;

        public IoctlResult(bool success, uint value, int win32Error, bool openFailed)
            : this(success, value, win32Error, openFailed, ClassifyWin32Failure(success, win32Error, openFailed), string.Empty)
        {
        }

        public IoctlResult(bool success, uint value, int win32Error, bool openFailed, DeviceIpcFailureKind failureKind)
            : this(success, value, win32Error, openFailed, failureKind, string.Empty)
        {
        }

        public IoctlResult(
            bool success, uint value, int win32Error, bool openFailed,
            DeviceIpcFailureKind failureKind, string errorMessage)
        {
            Success = success;
            Value = value;
            Win32Error = win32Error;
            OpenFailed = openFailed;
            FailureKind = success ? DeviceIpcFailureKind.None : failureKind;
            _errorMessage = success ? string.Empty : (errorMessage ?? string.Empty);
        }

        public bool Success { get; }
        public uint Value { get; }
        public int Win32Error { get; }
        public bool OpenFailed { get; }
        public DeviceIpcFailureKind FailureKind { get; }
        public bool TimedOut { get { return !Success && FailureKind == DeviceIpcFailureKind.TimedOut; } }
        public bool IsDisconnected { get { return !Success && FailureKind == DeviceIpcFailureKind.Disconnected; } }
        public bool IsAccessDenied { get { return !Success && Win32Error == ErrorAccessDenied; } }
        public bool IsBusy { get { return !Success && Win32Error == ErrorBusy; } }

        public string GetErrorMessage()
        {
            if (Success)
                return string.Empty;
            if (!string.IsNullOrEmpty(_errorMessage))
                return _errorMessage;
            if (TimedOut)
                return "Timed out waiting for Bluetooth driver response.";
            if (Win32Error != 0)
                return new Win32Exception(Win32Error).Message;
            return "Bluetooth driver reported failure.";
        }

        public static IoctlResult CreateTimeout()
        {
            return new IoctlResult(false, 0u, ErrorSemTimeout, false, DeviceIpcFailureKind.TimedOut);
        }

        public static IoctlResult CreateDisconnected(int win32Error = ErrorDeviceNotConnected, bool openFailed = false)
        {
            return new IoctlResult(false, 0u, win32Error, openFailed, DeviceIpcFailureKind.Disconnected);
        }

        public static IoctlResult CreateDeviceError(string errorMessage = "", int win32Error = 0)
        {
            return new IoctlResult(false, 0u, win32Error, false, DeviceIpcFailureKind.DeviceError, errorMessage);
        }

        public static DeviceIpcFailureKind ClassifyWin32Failure(bool success, int win32Error, bool openFailed)
        {
            if (success)
                return DeviceIpcFailureKind.None;

            if (win32Error == ErrorSemTimeout || win32Error == WaitTimeout)
                return DeviceIpcFailureKind.TimedOut;

            if (openFailed)
                return win32Error == ErrorAccessDenied
                    ? DeviceIpcFailureKind.DeviceError
                    : DeviceIpcFailureKind.Disconnected;

            switch (win32Error)
            {
                case ErrorFileNotFound:
                case ErrorPathNotFound:
                case ErrorInvalidHandle:
                case ErrorNotReady:
                case ErrorBrokenPipe:
                case ErrorNoSuchDevice:
                case ErrorDeviceNotConnected:
                    return DeviceIpcFailureKind.Disconnected;
                default:
                    return DeviceIpcFailureKind.DeviceError;
            }
        }
    }

    public sealed class DeviceIpcOptions
    {
        public const string DefaultPipeName = "AmtPtpControlPanelUsbUmInterface";
        public const string DefaultBatteryPipeName = "AmtPtpBatteryUsbUmInterface";
        public const string DefaultBluetoothDevicePath = @"\\.\AmtPtpControlDeviceUm";
        public const string DefaultBluetoothBatteryDevicePath = @"\\.\AmtPtpBatteryDeviceUm";
        public const string DefaultBluetoothHapticDevicePath = @"\\.\AmtPtpHapticDeviceUm";

        public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromMilliseconds(250);
        public static readonly TimeSpan DefaultReadTimeout = TimeSpan.FromMilliseconds(1000);
        public static readonly TimeSpan DefaultBluetoothTimeout = TimeSpan.FromMilliseconds(1000);

        public string PipeName { get; set; } = DefaultPipeName;
        public string BatteryPipeName { get; set; } = string.Empty;
        public string BluetoothDevicePath { get; set; } = DefaultBluetoothDevicePath;
        public string BluetoothBatteryDevicePath { get; set; } = string.Empty;
        public string BluetoothHapticDevicePath { get; set; } = string.Empty;
        public TimeSpan ConnectTimeout { get; set; } = DefaultConnectTimeout;
        public TimeSpan ReadTimeout { get; set; } = DefaultReadTimeout;
        public TimeSpan BluetoothTimeout { get; set; } = DefaultBluetoothTimeout;
    }

    public interface IUsbPipeConnector
    {
        Task<Stream> ConnectAsync(string pipeName, TimeSpan connectTimeout, CancellationToken cancellationToken);
    }

    public interface IBluetoothIoctlExecutor
    {
        Task<IoctlResult> ExecuteAsync(string devicePath, uint controlCode, bool expectData, CancellationToken cancellationToken);
        Task<IoctlResult> ExecuteAsync(string devicePath, uint controlCode, uint input, bool hasInput, bool expectData, CancellationToken cancellationToken);
    }

    public interface IUsbDeviceTransport
    {
        Task<UsbPipeResult> ReloadSettingsAsync(CancellationToken cancellationToken = default(CancellationToken));
        Task<UsbPipeResult> GetBatteryAsync(CancellationToken cancellationToken = default(CancellationToken));
        Task<UsbPipeResult> ActuateAsync(uint feedbackClick, CancellationToken cancellationToken = default(CancellationToken));
    }

    public interface IBluetoothDeviceTransport
    {
        Task<IoctlResult> ReloadSettingsAsync(CancellationToken cancellationToken = default(CancellationToken));
        Task<IoctlResult> GetBatteryAsync(CancellationToken cancellationToken = default(CancellationToken));
        Task<IoctlResult> ActuateAsync(uint feedbackClick, CancellationToken cancellationToken = default(CancellationToken));
    }

    public sealed partial class BluetoothDeviceClient
    {
        internal interface INativeOverlappedIoctlApi
        {
            SafeFileHandle CreateFile(
                string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
                uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile, out int win32Error);

            ManualResetEvent CreateWaitEvent();

            bool DeviceIoControl(
                SafeFileHandle hDevice, uint dwIoControlCode, IntPtr lpInBuffer, uint nInBufferSize,
                IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped, out int win32Error);

            bool GetOverlappedResult(
                SafeFileHandle hFile, IntPtr lpOverlapped, out uint lpNumberOfBytesTransferred,
                bool bWait, out int win32Error);

            bool CancelIoEx(SafeFileHandle hFile, IntPtr lpOverlapped);
        }
    }
}
