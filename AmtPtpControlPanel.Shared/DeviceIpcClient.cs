using System;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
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

    public enum BatteryChargingState
    {
        Unknown = 0,
        Discharging = 1,
        Charging = 2,
        Charged = 3
    }

    internal static class BatteryProtocolHelper
    {
        public static BatteryChargingState NormalizeChargingState(byte rawState)
        {
            switch (rawState)
            {
                case (byte)BatteryChargingState.Discharging:
                    return BatteryChargingState.Discharging;
                case (byte)BatteryChargingState.Charging:
                    return BatteryChargingState.Charging;
                case (byte)BatteryChargingState.Charged:
                    return BatteryChargingState.Charged;
                default:
                    return BatteryChargingState.Unknown;
            }
        }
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
            : this(
                success,
                source,
                level,
                success ? DeviceIpcFailureKind.None : DeviceIpcFailureKind.Disconnected,
                DeviceIpcFailureKind.None,
                DeviceIpcFailureKind.None)
        {
        }

        public BatteryQueryResult(
            bool success,
            DeviceBatterySource source,
            uint level,
            DeviceIpcFailureKind failureKind,
            DeviceIpcFailureKind bluetoothFailureKind,
            DeviceIpcFailureKind usbFailureKind)
            : this(success, source, level, failureKind, bluetoothFailureKind, usbFailureKind, false)
        {
        }

        public BatteryQueryResult(
            bool success,
            DeviceBatterySource source,
            uint level,
            DeviceIpcFailureKind failureKind,
            DeviceIpcFailureKind bluetoothFailureKind,
            DeviceIpcFailureKind usbFailureKind,
            bool bluetoothAccessDenied,
            BatteryChargingState chargingState = BatteryChargingState.Unknown,
            byte? rawChargingFlags = null)
        {
            Success = success;
            Source = source;
            Level = level;
            FailureKind = success ? DeviceIpcFailureKind.None : failureKind;
            BluetoothFailureKind = bluetoothFailureKind;
            UsbFailureKind = usbFailureKind;
            BluetoothAccessDenied = bluetoothAccessDenied;
            ChargingState = success ? chargingState : BatteryChargingState.Unknown;
            RawChargingFlags = success ? rawChargingFlags : (byte?)null;
        }

        public bool Success { get; }
        public DeviceBatterySource Source { get; }
        public uint Level { get; }
        public BatteryChargingState ChargingState { get; }
        public byte? RawChargingFlags { get; }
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

        public static TransportReloadResult NotAttempted()
        {
            return new TransportReloadResult(TransportReloadStatus.NotAttempted);
        }

        public static TransportReloadResult Succeeded()
        {
            return new TransportReloadResult(TransportReloadStatus.Succeeded);
        }

        public static TransportReloadResult NotPresent(int errorCode = 0, string detail = "")
        {
            return new TransportReloadResult(TransportReloadStatus.NotPresent, errorCode, detail);
        }

        public static TransportReloadResult Failed(string detail = "", int errorCode = 0)
        {
            return new TransportReloadResult(TransportReloadStatus.Failed, errorCode, detail);
        }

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
            bool usbSucceeded,
            bool bluetoothSucceeded,
            DeviceIpcFailureKind usbFailureKind,
            DeviceIpcFailureKind bluetoothFailureKind)
            : this(
                usbSucceeded,
                bluetoothSucceeded,
                usbFailureKind,
                bluetoothFailureKind,
                0,
                !bluetoothSucceeded && bluetoothFailureKind == DeviceIpcFailureKind.Disconnected)
        {
        }

        public DeviceReloadResult(
            bool usbSucceeded,
            bool bluetoothSucceeded,
            DeviceIpcFailureKind usbFailureKind,
            DeviceIpcFailureKind bluetoothFailureKind,
            int bluetoothErrorCode,
            bool bluetoothDeviceNotPresent,
            string usbErrorMessage = "",
            string bluetoothErrorMessage = "")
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
        public bool AnyTimedOut
        {
            get
            {
                return UsbFailureKind == DeviceIpcFailureKind.TimedOut ||
                       BluetoothFailureKind == DeviceIpcFailureKind.TimedOut;
            }
        }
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

        public UsbPipeResult(
            bool success,
            uint payload,
            string errorMessage,
            DeviceIpcFailureKind failureKind,
            bool isAccessDenied,
            BatteryChargingState chargingState = BatteryChargingState.Unknown,
            byte? rawChargingFlags = null)
        {
            Success = success;
            Payload = payload;
            ErrorMessage = errorMessage ?? string.Empty;
            FailureKind = success ? DeviceIpcFailureKind.None : failureKind;
            IsAccessDenied = !success && isAccessDenied;
            ChargingState = success ? chargingState : BatteryChargingState.Unknown;
            RawChargingFlags = success ? rawChargingFlags : (byte?)null;
        }

        public bool Success { get; }
        public uint Payload { get; }
        public BatteryChargingState ChargingState { get; }
        public byte? RawChargingFlags { get; }
        public string ErrorMessage { get; }
        public DeviceIpcFailureKind FailureKind { get; }
        public bool IsAccessDenied { get; }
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

        public IoctlResult(bool success, uint value, int win32Error, bool openFailed)
            : this(success, value, win32Error, openFailed, ClassifyWin32Failure(success, win32Error, openFailed))
        {
        }

        public IoctlResult(
            bool success,
            uint value,
            int win32Error,
            bool openFailed,
            DeviceIpcFailureKind failureKind,
            BatteryChargingState chargingState = BatteryChargingState.Unknown,
            byte? rawChargingFlags = null)
        {
            Success = success;
            Value = value;
            Win32Error = win32Error;
            OpenFailed = openFailed;
            FailureKind = success ? DeviceIpcFailureKind.None : failureKind;
            ChargingState = success ? chargingState : BatteryChargingState.Unknown;
            RawChargingFlags = success ? rawChargingFlags : (byte?)null;
        }

        public bool Success { get; }
        public uint Value { get; }
        public BatteryChargingState ChargingState { get; }
        public byte? RawChargingFlags { get; }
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

    internal static class BoundedTaskHelper
    {
        public static async Task AwaitBoundedAsync(Task task, CancellationToken cancellationToken)
        {
            if (task.IsCompleted)
            {
                await task.ConfigureAwait(false);
                return;
            }

            TaskCompletionSource<bool> cancelTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => cancelTcs.TrySetResult(true)))
            {
                Task completed = await Task.WhenAny(task, cancelTcs.Task).ConfigureAwait(false);
                if (completed == task)
                {
                    await task.ConfigureAwait(false);
                    return;
                }
            }

            ObserveFault(task);
            throw new OperationCanceledException(cancellationToken);
        }

        public static Task<T> AwaitBoundedAsync<T>(Task<T> task, CancellationToken cancellationToken)
        {
            return AwaitBoundedAsync(task, cancellationToken, NoOp<T>, false);
        }

        public static Task<T> AwaitBoundedAsync<T>(Task<T> task, CancellationToken cancellationToken, Action<T> onLateResult)
        {
            return AwaitBoundedAsync(task, cancellationToken, onLateResult, true);
        }

        private static void NoOp<T>(T value)
        {
        }

        private static async Task<T> AwaitBoundedAsync<T>(Task<T> task, CancellationToken cancellationToken, Action<T> onLateResult, bool hasCleanup)
        {
            if (task.IsCompleted)
                return await task.ConfigureAwait(false);

            TaskCompletionSource<bool> cancelTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => cancelTcs.TrySetResult(true)))
            {
                Task completed = await Task.WhenAny(task, cancelTcs.Task).ConfigureAwait(false);
                if (completed == task)
                    return await task.ConfigureAwait(false);
            }

            ObserveFaultAndCleanup(task, onLateResult, hasCleanup);
            throw new OperationCanceledException(cancellationToken);
        }

        private static void ObserveFault(Task task)
        {
            task.ContinueWith(
                t =>
                {
                    if (t.Exception != null)
                        GC.KeepAlive(t.Exception);
                },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private static void ObserveFaultAndCleanup<T>(Task<T> task, Action<T> onLateResult, bool hasCleanup)
        {
            task.ContinueWith(
                t =>
                {
                    if (t.IsFaulted)
                    {
                        if (t.Exception != null)
                            GC.KeepAlive(t.Exception);
                    }
                    else if (t.Status == TaskStatus.RanToCompletion && hasCleanup && onLateResult != null)
                    {
                        try
                        {
                            onLateResult(t.Result);
                        }
                        catch
                        {
                        }
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Talks to the USB UMDF driver asynchronously through a named pipe with bounded connect and read timeouts.
    /// </summary>
    public sealed class UsbPipeClient : IUsbDeviceTransport
    {
        public const byte CmdReloadSettings = 0x00;
        public const byte CmdGetBattery = 0x01;
        public const byte CmdActuate = 0x02;
        public const byte BatteryProtocolVersion1 = 0x01;

        public const byte StatusOk = 0x00;
        public const byte StatusFail = 0xFF;
        public const byte StatusUnknown = 0xFE;

        internal sealed class NamedPipeConnector : IUsbPipeConnector
        {
            public static readonly NamedPipeConnector Instance = new NamedPipeConnector();

            private readonly Func<SafePipeHandle, bool> _isTrustedPipeServer;
            private readonly bool _enforceTrustPolicy;

            private NamedPipeConnector()
                : this(IsTrustedPipeServer, Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
            }

            internal NamedPipeConnector(Func<SafePipeHandle, bool> isTrustedPipeServer, bool enforceTrustPolicy)
            {
                if (isTrustedPipeServer == null)
                    throw new ArgumentNullException(nameof(isTrustedPipeServer));

                _isTrustedPipeServer = isTrustedPipeServer;
                _enforceTrustPolicy = enforceTrustPolicy;
            }

            private const uint SE_KERNEL_OBJECT = 6;
            private const uint OWNER_SECURITY_INFORMATION = 0x00000001;
            private const uint ERROR_SUCCESS = 0;

            // WELL_KNOWN_SID_TYPE values from winnt.h
            private const int WinLocalSystemSid = 22;
            private const int WinLocalServiceSid = 23;
            private const int WinBuiltinAdministratorsSid = 26;

            [DllImport("advapi32.dll", SetLastError = false)]
            private static extern uint GetSecurityInfo(
                SafeHandle handle,
                uint objectType,
                uint securityInfo,
                out IntPtr ppsidOwner,
                IntPtr ppsidGroup,
                IntPtr ppDacl,
                IntPtr ppSacl,
                out IntPtr ppSecurityDescriptor);

            [DllImport("advapi32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool IsWellKnownSid(IntPtr pSid, int wellKnownSidType);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern IntPtr LocalFree(IntPtr hMem);

            internal static bool IsTrustedPipeServer(SafePipeHandle pipeHandle)
            {
                if (pipeHandle == null || pipeHandle.IsInvalid || pipeHandle.IsClosed)
                    return false;

                IntPtr pSecurityDescriptor = IntPtr.Zero;
                try
                {
                    IntPtr pSidOwner;
                    uint err = GetSecurityInfo(
                        pipeHandle,
                        SE_KERNEL_OBJECT,
                        OWNER_SECURITY_INFORMATION,
                        out pSidOwner,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        out pSecurityDescriptor);

                    if (err != ERROR_SUCCESS || pSidOwner == IntPtr.Zero)
                        return false;

                    return IsWellKnownSid(pSidOwner, WinLocalServiceSid)
                        || IsWellKnownSid(pSidOwner, WinLocalSystemSid)
                        || IsWellKnownSid(pSidOwner, WinBuiltinAdministratorsSid);
                }
                finally
                {
                    if (pSecurityDescriptor != IntPtr.Zero)
                        LocalFree(pSecurityDescriptor);
                }
            }

            public async Task<Stream> ConnectAsync(string pipeName, TimeSpan connectTimeout, CancellationToken cancellationToken)
            {
                int connectTimeoutMs = Math.Max(1, (int)Math.Ceiling(connectTimeout.TotalMilliseconds));
                // Identification allows the UMDF server to verify Admin/SYSTEM group membership
                // via ImpersonateNamedPipeClient + CheckTokenMembership while preventing any
                // server from using the client token to access securable objects.
                NamedPipeClientStream pipe = new NamedPipeClientStream(
                    ".",
                    pipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous,
                    TokenImpersonationLevel.Identification);

                try
                {
                    await pipe.ConnectAsync(connectTimeoutMs, cancellationToken).ConfigureAwait(false);

                    if (_enforceTrustPolicy && !_isTrustedPipeServer(pipe.SafePipeHandle))
                        throw new UnauthorizedAccessException("Untrusted pipe server.");

                    // Switch to message read mode on Windows when supported by the server (real UMDF
                    // pipe uses PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE) so variable-length
                    // battery responses (2-byte legacy vs 4-byte v1) complete without waiting for EOF.
                    if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    {
                        try
                        {
                            pipe.ReadMode = PipeTransmissionMode.Message;
                        }
                        catch (PlatformNotSupportedException)
                        {
                        }
                        catch (NotSupportedException)
                        {
                        }
                        catch (IOException)
                        {
                        }
                    }

                    return pipe;
                }
                catch
                {
                    pipe.Dispose();
                    throw;
                }
            }
        }

        private readonly string _pipeName;
        private readonly string _batteryPipeName;
        private readonly TimeSpan _connectTimeout;
        private readonly TimeSpan _readTimeout;
        private readonly IUsbPipeConnector _connector;

        public UsbPipeClient()
            : this(new DeviceIpcOptions(), NamedPipeConnector.Instance)
        {
        }

        public UsbPipeClient(DeviceIpcOptions options)
            : this(options, NamedPipeConnector.Instance)
        {
        }

        public UsbPipeClient(DeviceIpcOptions options, IUsbPipeConnector connector)
        {
            if (options == null)
                throw new ArgumentNullException(nameof(options));
            if (connector == null)
                throw new ArgumentNullException(nameof(connector));

            _pipeName = string.IsNullOrEmpty(options.PipeName)
                ? DeviceIpcOptions.DefaultPipeName
                : options.PipeName;
            if (!string.IsNullOrEmpty(options.BatteryPipeName))
            {
                _batteryPipeName = options.BatteryPipeName;
            }
            else if (string.Equals(_pipeName, DeviceIpcOptions.DefaultPipeName, StringComparison.OrdinalIgnoreCase))
            {
                _batteryPipeName = DeviceIpcOptions.DefaultBatteryPipeName;
            }
            else
            {
                _batteryPipeName = _pipeName;
            }
            _connectTimeout = options.ConnectTimeout > TimeSpan.Zero
                ? options.ConnectTimeout
                : DeviceIpcOptions.DefaultConnectTimeout;
            _readTimeout = options.ReadTimeout > TimeSpan.Zero
                ? options.ReadTimeout
                : DeviceIpcOptions.DefaultReadTimeout;
            _connector = connector;
        }

        public Task<UsbPipeResult> ReloadSettingsAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            return SendCommandAsync(_pipeName, CmdReloadSettings, cancellationToken);
        }

        public async Task<UsbPipeResult> GetBatteryAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            byte[] batteryRequest = new byte[] { CmdGetBattery, BatteryProtocolVersion1 };

            // Prefer the dedicated read-only interactive-user battery pipe so standard
            // users can read battery without elevation or AllowNonAdminAccess. Fall back
            // to the control pipe only when the battery pipe is disconnected (for example,
            // on older driver versions without the dedicated battery pipe).
            UsbPipeResult primary = await SendRequestAsync(_batteryPipeName, batteryRequest, cancellationToken).ConfigureAwait(false);
            if (!primary.IsDisconnected || string.Equals(_batteryPipeName, _pipeName, StringComparison.OrdinalIgnoreCase))
                return primary;

            UsbPipeResult fallback = await SendRequestAsync(_pipeName, batteryRequest, cancellationToken).ConfigureAwait(false);
            if (fallback.Success)
                return fallback;

            if (fallback.TimedOut)
                return fallback;
            if (fallback.FailureKind == DeviceIpcFailureKind.DeviceError)
                return fallback;

            return primary;
        }

        public Task<UsbPipeResult> ActuateAsync(uint feedbackClick, CancellationToken cancellationToken = default(CancellationToken))
        {
            return SendRequestAsync(_pipeName, BuildActuateRequest(feedbackClick), cancellationToken);
        }

        public static byte[] BuildActuateRequest(uint feedbackClick)
        {
            return new byte[]
            {
                CmdActuate,
                (byte)(feedbackClick & 0xFF),
                (byte)((feedbackClick >> 8) & 0xFF),
                (byte)((feedbackClick >> 16) & 0xFF)
            };
        }

        public Task<UsbPipeResult> SendCommandAsync(byte cmd, CancellationToken cancellationToken = default(CancellationToken))
        {
            return SendCommandAsync(_pipeName, cmd, cancellationToken);
        }

        private Task<UsbPipeResult> SendCommandAsync(string pipeName, byte cmd, CancellationToken cancellationToken)
        {
            return SendRequestAsync(pipeName, new byte[] { cmd }, cancellationToken);
        }

        public Task<UsbPipeResult> SendRequestAsync(byte[] request, CancellationToken cancellationToken = default(CancellationToken))
        {
            return SendRequestAsync(_pipeName, request, cancellationToken);
        }

        private async Task<UsbPipeResult> SendRequestAsync(string pipeName, byte[] request, CancellationToken cancellationToken)
        {
            if (request == null || request.Length == 0)
                throw new ArgumentException("Request payload must not be empty.", nameof(request));

            cancellationToken.ThrowIfCancellationRequested();

            bool connected = false;
            bool ioTimedOut = false;

            try
            {
                Stream pipe;
                using (CancellationTokenSource connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    connectCts.CancelAfter(_connectTimeout);
                    Task<Stream> connectTask = _connector.ConnectAsync(pipeName, _connectTimeout, connectCts.Token);
                    pipe = await BoundedTaskHelper.AwaitBoundedAsync(
                        connectTask,
                        connectCts.Token,
                        lateStream =>
                        {
                            if (lateStream != null)
                                lateStream.Dispose();
                        }).ConfigureAwait(false);
                }

                connected = true;

                using (pipe)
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
                        // Send the request in a single write (1 byte for legacy commands,
                        // 4 bytes for CmdActuate with explicit little-endian 3-byte strength).
                        await BoundedTaskHelper.AwaitBoundedAsync(
                            pipe.WriteAsync(request, 0, request.Length, ioCts.Token),
                            ioCts.Token).ConfigureAwait(false);
                        await BoundedTaskHelper.AwaitBoundedAsync(
                            pipe.FlushAsync(ioCts.Token),
                            ioCts.Token).ConfigureAwait(false);

                        bool isExtendedBatteryRequest =
                            request[0] == CmdGetBattery &&
                            request.Length >= 2 &&
                            request[1] >= BatteryProtocolVersion1;

                        bool isMessageMode = false;
                        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                            pipe is PipeStream pipeStreamForMode)
                        {
                            try
                            {
                                isMessageMode = pipeStreamForMode.ReadMode == PipeTransmissionMode.Message;
                            }
                            catch
                            {
                                isMessageMode = false;
                            }
                        }

                        byte[] response = new byte[isExtendedBatteryRequest ? 4 : 2];
                        int read = 0;
                        while (read < response.Length)
                        {
                            int n;
                            try
                            {
                                n = await BoundedTaskHelper.AwaitBoundedAsync(
                                    pipe.ReadAsync(response, read, response.Length - read, ioCts.Token),
                                    ioCts.Token).ConfigureAwait(false);
                            }
                            catch (IOException) when (isExtendedBatteryRequest && read >= 2 && !ioTimedOut && !cancellationToken.IsCancellationRequested)
                            {
                                break;
                            }

                            if (n <= 0)
                            {
                                if (isExtendedBatteryRequest && read >= 2)
                                    break;
                                throw new IOException("Pipe closed before full response.");
                            }

                            read += n;

                            if (isExtendedBatteryRequest &&
                                isMessageMode &&
                                read >= 2 &&
                                pipe is PipeStream msgPipe &&
                                msgPipe.IsMessageComplete)
                            {
                                break;
                            }
                        }

                        byte status = response[0];
                        byte payload = response[1];
                        BatteryChargingState chargingState = BatteryChargingState.Unknown;
                        byte? rawChargingFlags = null;
                        if (isExtendedBatteryRequest && status == StatusOk && read >= 4)
                        {
                            chargingState = BatteryProtocolHelper.NormalizeChargingState(response[2]);
                            rawChargingFlags = response[3];
                        }

                        switch (status)
                        {
                            case StatusOk:
                                return new UsbPipeResult(
                                    true,
                                    request[0] == CmdGetBattery ? (uint)payload : 0u,
                                    string.Empty,
                                    DeviceIpcFailureKind.None,
                                    false,
                                    request[0] == CmdGetBattery ? chargingState : BatteryChargingState.Unknown,
                                    request[0] == CmdGetBattery ? rawChargingFlags : (byte?)null);
                            case StatusFail:
                                return new UsbPipeResult(false, 0u, "Driver reported failure.", DeviceIpcFailureKind.DeviceError);
                            case StatusUnknown:
                                return new UsbPipeResult(false, 0u, "Driver reported unknown command.", DeviceIpcFailureKind.DeviceError);
                            default:
                                return new UsbPipeResult(false, 0u, string.Format("Unexpected status 0x{0:X2}.", status), DeviceIpcFailureKind.DeviceError);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw;

                if (connected || ioTimedOut)
                    return new UsbPipeResult(false, 0u, "Timed out waiting for driver pipe response.", DeviceIpcFailureKind.TimedOut);

                return new UsbPipeResult(false, 0u, "Timed out waiting for driver pipe.", DeviceIpcFailureKind.Disconnected);
            }
            catch (TimeoutException)
            {
                if (connected || ioTimedOut)
                    return new UsbPipeResult(false, 0u, "Timed out waiting for driver pipe response.", DeviceIpcFailureKind.TimedOut);

                return new UsbPipeResult(false, 0u, "Timed out waiting for driver pipe.", DeviceIpcFailureKind.Disconnected);
            }
            catch (FileNotFoundException)
            {
                return new UsbPipeResult(false, 0u, "Driver pipe not found.", DeviceIpcFailureKind.Disconnected);
            }
            catch (DirectoryNotFoundException)
            {
                return new UsbPipeResult(false, 0u, "Driver pipe not found.", DeviceIpcFailureKind.Disconnected);
            }
            catch (ObjectDisposedException)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);

                if (ioTimedOut)
                    return new UsbPipeResult(false, 0u, "Timed out waiting for driver pipe response.", DeviceIpcFailureKind.TimedOut);

                return new UsbPipeResult(false, 0u, "Driver pipe was closed unexpectedly.", DeviceIpcFailureKind.Disconnected);
            }
            catch (IOException ex)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);

                if (ioTimedOut)
                    return new UsbPipeResult(false, 0u, "Timed out waiting for driver pipe response.", DeviceIpcFailureKind.TimedOut);

                if ((ex.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000) &&
                    (ex.HResult & 0xFFFF) == IoctlResult.ErrorAccessDenied)
                {
                    return new UsbPipeResult(false, 0u, ex.Message, DeviceIpcFailureKind.DeviceError, true);
                }

                return new UsbPipeResult(false, 0u, "Error: " + ex.Message, DeviceIpcFailureKind.Disconnected);
            }
            catch (UnauthorizedAccessException ex)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);

                return new UsbPipeResult(false, 0u, ex.Message, DeviceIpcFailureKind.DeviceError, true);
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);

                return new UsbPipeResult(false, 0u, "Error: " + ex.Message, DeviceIpcFailureKind.DeviceError);
            }
        }
    }

    /// <summary>
    /// Talks to the Bluetooth driver control device through overlapped DeviceIoControl with a cancellable deadline.
    /// </summary>
    public sealed class BluetoothDeviceClient : IBluetoothDeviceTransport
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

        public const byte BatteryIoctlVersion1 = 0x01;
        public const uint BatteryIoctlV1ResponseSize = 8;

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        private const int ERROR_IO_PENDING = 997;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeOverlappedData
        {
            public IntPtr Internal;
            public IntPtr InternalHigh;
            public uint Offset;
            public uint OffsetHigh;
            public IntPtr EventHandle;
        }

        internal interface INativeOverlappedIoctlApi
        {
            SafeFileHandle CreateFile(
                string lpFileName,
                uint dwDesiredAccess,
                uint dwShareMode,
                IntPtr lpSecurityAttributes,
                uint dwCreationDisposition,
                uint dwFlagsAndAttributes,
                IntPtr hTemplateFile,
                out int win32Error);

            ManualResetEvent CreateWaitEvent();

            bool DeviceIoControl(
                SafeFileHandle hDevice,
                uint dwIoControlCode,
                IntPtr lpInBuffer,
                uint nInBufferSize,
                IntPtr lpOutBuffer,
                uint nOutBufferSize,
                out uint lpBytesReturned,
                IntPtr lpOverlapped,
                out int win32Error);

            bool GetOverlappedResult(
                SafeFileHandle hFile,
                IntPtr lpOverlapped,
                out uint lpNumberOfBytesTransferred,
                bool bWait,
                out int win32Error);

            bool CancelIoEx(
                SafeFileHandle hFile,
                IntPtr lpOverlapped);
        }

        private sealed class Win32NativeOverlappedIoctlApi : INativeOverlappedIoctlApi
        {
            public static readonly Win32NativeOverlappedIoctlApi Instance = new Win32NativeOverlappedIoctlApi();

            public SafeFileHandle CreateFile(
                string lpFileName,
                uint dwDesiredAccess,
                uint dwShareMode,
                IntPtr lpSecurityAttributes,
                uint dwCreationDisposition,
                uint dwFlagsAndAttributes,
                IntPtr hTemplateFile,
                out int win32Error)
            {
                SafeFileHandle handle = BluetoothDeviceClient.CreateFile(
                    lpFileName,
                    dwDesiredAccess,
                    dwShareMode,
                    lpSecurityAttributes,
                    dwCreationDisposition,
                    dwFlagsAndAttributes,
                    hTemplateFile);
                win32Error = handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
                return handle;
            }

            public ManualResetEvent CreateWaitEvent()
            {
                return new ManualResetEvent(false);
            }

            public bool DeviceIoControl(
                SafeFileHandle hDevice,
                uint dwIoControlCode,
                IntPtr lpInBuffer,
                uint nInBufferSize,
                IntPtr lpOutBuffer,
                uint nOutBufferSize,
                out uint lpBytesReturned,
                IntPtr lpOverlapped,
                out int win32Error)
            {
                bool success = BluetoothDeviceClient.DeviceIoControl(
                    hDevice,
                    dwIoControlCode,
                    lpInBuffer,
                    nInBufferSize,
                    lpOutBuffer,
                    nOutBufferSize,
                    out lpBytesReturned,
                    lpOverlapped);
                win32Error = success ? 0 : Marshal.GetLastWin32Error();
                return success;
            }

            public bool GetOverlappedResult(
                SafeFileHandle hFile,
                IntPtr lpOverlapped,
                out uint lpNumberOfBytesTransferred,
                bool bWait,
                out int win32Error)
            {
                bool success = BluetoothDeviceClient.GetOverlappedResult(
                    hFile,
                    lpOverlapped,
                    out lpNumberOfBytesTransferred,
                    bWait);
                win32Error = success ? 0 : Marshal.GetLastWin32Error();
                return success;
            }

            public bool CancelIoEx(SafeFileHandle hFile, IntPtr lpOverlapped)
            {
                return BluetoothDeviceClient.CancelIoEx(hFile, lpOverlapped);
            }
        }

        internal static IoctlResult CreateSuccessResult(bool expectData, IntPtr pOutBuffer, uint bytesReturned)
        {
            return CreateSuccessResult(0u, expectData, pOutBuffer, bytesReturned);
        }

        internal static IoctlResult CreateSuccessResult(uint controlCode, bool expectData, IntPtr pOutBuffer, uint bytesReturned)
        {
            if (!expectData)
                return new IoctlResult(true, 0u, 0, false, DeviceIpcFailureKind.None);

            if (bytesReturned < sizeof(uint) || pOutBuffer == IntPtr.Zero)
                return new IoctlResult(false, 0u, IoctlResult.ErrorInvalidData, false, DeviceIpcFailureKind.DeviceError);

            uint value = (uint)Marshal.ReadInt32(pOutBuffer);
            if (controlCode == IOCTL_GET_BATTERY && bytesReturned >= BatteryIoctlV1ResponseSize)
            {
                byte rawState = Marshal.ReadByte(pOutBuffer, 4);
                byte rawFlags = Marshal.ReadByte(pOutBuffer, 5);
                byte version = Marshal.ReadByte(pOutBuffer, 6);
                if (version >= BatteryIoctlVersion1)
                {
                    return new IoctlResult(
                        true,
                        value,
                        0,
                        false,
                        DeviceIpcFailureKind.None,
                        BatteryProtocolHelper.NormalizeChargingState(rawState),
                        rawFlags);
                }
            }

            return new IoctlResult(true, value, 0, false, DeviceIpcFailureKind.None);
        }

        internal static IBluetoothIoctlExecutor CreateOverlappedExecutor(INativeOverlappedIoctlApi nativeApi)
        {
            if (nativeApi == null)
                throw new ArgumentNullException(nameof(nativeApi));

            return new Win32BluetoothIoctlExecutor(nativeApi);
        }

        private sealed class PendingOverlappedIoctl
        {
            private readonly object _sync = new object();
            private readonly INativeOverlappedIoctlApi _nativeApi;
            private readonly SafeFileHandle _hDevice;
            private readonly ManualResetEvent _waitEvent;
            private readonly IntPtr _pOverlapped;
            private readonly IntPtr _pInBuffer;
            private readonly IntPtr _pOutBuffer;
            private readonly uint _controlCode;
            private readonly bool _expectData;
            private readonly CancellationToken _cancellationToken;
            private readonly TaskCompletionSource<IoctlResult> _tcs;
            private readonly RegisteredWaitHandle _waitHandle;
            private readonly CancellationTokenRegistration _cancelRegistration;
            private bool _cleanedUp;

            public PendingOverlappedIoctl(
                INativeOverlappedIoctlApi nativeApi,
                SafeFileHandle hDevice,
                ManualResetEvent waitEvent,
                IntPtr pOverlapped,
                IntPtr pInBuffer,
                IntPtr pOutBuffer,
                uint controlCode,
                bool expectData,
                CancellationToken cancellationToken)
            {
                _nativeApi = nativeApi;
                _hDevice = hDevice;
                _waitEvent = waitEvent;
                _pOverlapped = pOverlapped;
                _pInBuffer = pInBuffer;
                _pOutBuffer = pOutBuffer;
                _controlCode = controlCode;
                _expectData = expectData;
                _cancellationToken = cancellationToken;
                _tcs = new TaskCompletionSource<IoctlResult>(TaskCreationOptions.RunContinuationsAsynchronously);

                lock (_sync)
                {
                    _waitHandle = ThreadPool.RegisterWaitForSingleObject(
                        _waitEvent,
                        (state, timedOut) => OnWaitCompleted(),
                        null,
                        Timeout.Infinite,
                        true);
                }

                _cancelRegistration = _cancellationToken.Register(OnCancelled);
            }

            public Task<IoctlResult> Task { get { return _tcs.Task; } }

            private void OnCancelled()
            {
                lock (_sync)
                {
                    if (!_cleanedUp && !_hDevice.IsClosed && !_hDevice.IsInvalid)
                    {
                        try
                        {
                            _nativeApi.CancelIoEx(_hDevice, _pOverlapped);
                        }
                        catch
                        {
                        }
                    }
                }

                _tcs.TrySetCanceled(_cancellationToken);
            }

            private void OnWaitCompleted()
            {
                IoctlResult? result = null;
                bool shouldSetCanceled = false;

                lock (_sync)
                {
                    if (_cleanedUp)
                        return;

                    _cleanedUp = true;

                    try
                    {
                        uint bytesReturned;
                        int win32Error;
                        if (_nativeApi.GetOverlappedResult(_hDevice, _pOverlapped, out bytesReturned, false, out win32Error))
                        {
                            result = CreateSuccessResult(_controlCode, _expectData, _pOutBuffer, bytesReturned);
                        }
                        else
                        {
                            if (win32Error == IoctlResult.ErrorOperationAborted && _cancellationToken.IsCancellationRequested)
                                shouldSetCanceled = true;
                            else
                                result = new IoctlResult(false, 0u, win32Error, false);
                        }
                    }
                    catch
                    {
                        result = new IoctlResult(false, 0u, 0, false, DeviceIpcFailureKind.DeviceError);
                    }
                    finally
                    {
                        CleanupKernelResourcesLocked();
                    }
                }

                // Dispose registration outside _sync to avoid lock-order deadlocks with OnCancelled.
                try
                {
                    _cancelRegistration.Dispose();
                }
                catch
                {
                }

                if (shouldSetCanceled)
                    _tcs.TrySetCanceled(_cancellationToken);
                else if (result.HasValue)
                    _tcs.TrySetResult(result.Value);
            }

            private void CleanupKernelResourcesLocked()
            {
                try
                {
                    _waitHandle.Unregister(null);
                }
                catch
                {
                }

                if (_pOutBuffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(_pOutBuffer);

                if (_pInBuffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(_pInBuffer);

                if (_pOverlapped != IntPtr.Zero)
                    Marshal.FreeHGlobal(_pOverlapped);

                _waitEvent.Dispose();
                _hDevice.Dispose();
            }
        }

        private sealed class Win32BluetoothIoctlExecutor : IBluetoothIoctlExecutor
        {
            public static readonly Win32BluetoothIoctlExecutor Instance =
                new Win32BluetoothIoctlExecutor(Win32NativeOverlappedIoctlApi.Instance);

            private readonly INativeOverlappedIoctlApi _nativeApi;

            public Win32BluetoothIoctlExecutor(INativeOverlappedIoctlApi nativeApi)
            {
                _nativeApi = nativeApi;
            }

            public Task<IoctlResult> ExecuteAsync(string devicePath, uint controlCode, bool expectData, CancellationToken cancellationToken)
            {
                return ExecuteAsync(devicePath, controlCode, 0u, false, expectData, cancellationToken);
            }

            public Task<IoctlResult> ExecuteAsync(string devicePath, uint controlCode, uint input, bool hasInput, bool expectData, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.Run(() => StartOverlappedIoctlAsync(devicePath, controlCode, input, hasInput, expectData, cancellationToken), cancellationToken);
            }

            private Task<IoctlResult> StartOverlappedIoctlAsync(
                string devicePath,
                uint controlCode,
                uint input,
                bool hasInput,
                bool expectData,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();

                uint desiredAccess =
                    controlCode == IOCTL_GET_BATTERY &&
                    string.Equals(devicePath, DeviceIpcOptions.DefaultBluetoothBatteryDevicePath, StringComparison.OrdinalIgnoreCase)
                        ? GENERIC_READ
                        : (GENERIC_READ | GENERIC_WRITE);

                int openError;
                SafeFileHandle hDevice = _nativeApi.CreateFile(
                    devicePath,
                    desiredAccess,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_OVERLAPPED,
                    IntPtr.Zero,
                    out openError);

                if (hDevice.IsInvalid)
                {
                    hDevice.Dispose();
                    return Task.FromResult(new IoctlResult(false, 0u, openError, true));
                }

                ManualResetEvent waitEvent = _nativeApi.CreateWaitEvent();
                IntPtr pOverlapped = IntPtr.Zero;
                IntPtr pInBuffer = IntPtr.Zero;
                IntPtr pOutBuffer = IntPtr.Zero;
                bool ownershipTransferred = false;

                try
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    pOverlapped = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlappedData)));
                    NativeOverlappedData overlapped = new NativeOverlappedData
                    {
                        Internal = IntPtr.Zero,
                        InternalHigh = IntPtr.Zero,
                        Offset = 0u,
                        OffsetHigh = 0u,
                        EventHandle = waitEvent.SafeWaitHandle.DangerousGetHandle()
                    };
                    Marshal.StructureToPtr(overlapped, pOverlapped, false);

                    uint inBufferSize = 0;
                    if (hasInput)
                    {
                        inBufferSize = sizeof(uint);
                        pInBuffer = Marshal.AllocHGlobal((int)inBufferSize);
                        Marshal.WriteInt32(pInBuffer, unchecked((int)input));
                    }

                    uint outBufferSize = 0;
                    if (expectData)
                    {
                        outBufferSize = controlCode == IOCTL_GET_BATTERY
                            ? BatteryIoctlV1ResponseSize
                            : (uint)sizeof(uint);
                        pOutBuffer = Marshal.AllocHGlobal((int)outBufferSize);
                        for (int offset = 0; offset < (int)outBufferSize; offset += sizeof(int))
                        {
                            Marshal.WriteInt32(pOutBuffer, offset, 0);
                        }
                    }

                    uint bytesReturned;
                    int win32Error;
                    bool success = _nativeApi.DeviceIoControl(
                        hDevice,
                        controlCode,
                        pInBuffer,
                        inBufferSize,
                        pOutBuffer,
                        outBufferSize,
                        out bytesReturned,
                        pOverlapped,
                        out win32Error);

                    if (success)
                        return Task.FromResult(CreateSuccessResult(controlCode, expectData, pOutBuffer, bytesReturned));

                    if (win32Error == ERROR_IO_PENDING)
                    {
                        PendingOverlappedIoctl pending = new PendingOverlappedIoctl(
                            _nativeApi,
                            hDevice,
                            waitEvent,
                            pOverlapped,
                            pInBuffer,
                            pOutBuffer,
                            controlCode,
                            expectData,
                            cancellationToken);
                        ownershipTransferred = true;
                        return pending.Task;
                    }

                    return Task.FromResult(new IoctlResult(false, 0u, win32Error, false));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    return Task.FromResult(new IoctlResult(false, 0u, 0, true, DeviceIpcFailureKind.Disconnected));
                }
                finally
                {
                    if (!ownershipTransferred)
                    {
                        if (pOutBuffer != IntPtr.Zero)
                            Marshal.FreeHGlobal(pOutBuffer);
                        if (pInBuffer != IntPtr.Zero)
                            Marshal.FreeHGlobal(pInBuffer);
                        if (pOverlapped != IntPtr.Zero)
                            Marshal.FreeHGlobal(pOverlapped);
                        waitEvent.Dispose();
                        hDevice.Dispose();
                    }
                }
            }
        }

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

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetOverlappedResult(
            SafeFileHandle hFile,
            IntPtr lpOverlapped,
            out uint lpNumberOfBytesTransferred,
            bool bWait);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(
            SafeFileHandle hFile,
            IntPtr lpOverlapped);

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
            if (primary.Success ||
                primary.TimedOut ||
                string.Equals(_batteryDevicePath, _devicePath, StringComparison.OrdinalIgnoreCase))
            {
                return primary;
            }

            IoctlResult fallback = await SendIoctlAsync(_devicePath, IOCTL_GET_BATTERY, true, cancellationToken).ConfigureAwait(false);
            if (fallback.Success)
                return fallback;

            if (primary.OpenFailed &&
                (primary.Win32Error == IoctlResult.ErrorFileNotFound || primary.Win32Error == IoctlResult.ErrorPathNotFound))
            {
                return fallback;
            }

            return primary;
        }

        public async Task<IoctlResult> ActuateAsync(uint feedbackClick, CancellationToken cancellationToken = default(CancellationToken))
        {
            uint strength = feedbackClick & 0xFFFFFFu;

            // Prefer the actuation-only haptic device (\\.\AmtPtpHapticDeviceUm) so
            // standard users can preview clicks when AllowNonAdminAccess is enabled.
            // Fall back to the admin control device only if the haptic symlink is absent.
            IoctlResult primary = await SendIoctlAsync(_hapticDevicePath, IOCTL_PTPFILTER_ACTUATE, strength, true, false, cancellationToken).ConfigureAwait(false);
            if (primary.Success ||
                primary.TimedOut ||
                primary.IsBusy ||
                primary.IsAccessDenied ||
                string.Equals(_hapticDevicePath, _devicePath, StringComparison.OrdinalIgnoreCase))
            {
                return primary;
            }

            if (!primary.OpenFailed ||
                (primary.Win32Error != IoctlResult.ErrorFileNotFound && primary.Win32Error != IoctlResult.ErrorPathNotFound))
            {
                return primary;
            }

            IoctlResult fallback = await SendIoctlAsync(_devicePath, IOCTL_PTPFILTER_ACTUATE, strength, true, false, cancellationToken).ConfigureAwait(false);
            if (fallback.Success || fallback.IsBusy || fallback.TimedOut)
                return fallback;

            // If the haptic device does not exist (e.g. no Bluetooth trackpad connected) and the
            // admin-only control device denies an unelevated open, preserve the primary not-found
            // result so the UI reports NoDevice instead of a misleading AccessDenied.
            if (fallback.OpenFailed && fallback.IsAccessDenied)
                return primary;

            return fallback;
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
                catch (Exception)
                {
                    if (cancellationToken.IsCancellationRequested)
                        throw new OperationCanceledException(cancellationToken);

                    return new IoctlResult(false, 0u, 0, true, DeviceIpcFailureKind.Disconnected);
                }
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

            Task<UsbPipeResult> usbTask = _usb.ReloadSettingsAsync(cancellationToken);
            Task<IoctlResult> btTask = _bluetooth.ReloadSettingsAsync(cancellationToken);

            await Task.WhenAll(usbTask, btTask).ConfigureAwait(false);

            UsbPipeResult usbResult = usbTask.Result;
            IoctlResult btResult = btTask.Result;

            bool btNotPresent = !btResult.Success &&
                btResult.OpenFailed &&
                (btResult.Win32Error == IoctlResult.ErrorFileNotFound ||
                 btResult.Win32Error == IoctlResult.ErrorPathNotFound);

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
                    DeviceIpcFailureKind.None,
                    false,
                    btResult.ChargingState,
                    btResult.RawChargingFlags);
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
                    btAccessDenied,
                    usbResult.ChargingState,
                    usbResult.RawChargingFlags);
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
