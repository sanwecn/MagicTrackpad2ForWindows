using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace AmtPtpControlPanel.Shared
{
    /// <summary>
    /// Talks to the USB UMDF driver asynchronously through a named pipe with bounded connect and read timeouts.
    /// </summary>
    public sealed class UsbPipeClient : IUsbDeviceTransport
    {
        public const byte CmdReloadSettings = 0x00;
        public const byte CmdGetBattery = 0x01;
        public const byte CmdActuate = 0x02;

        public const byte StatusOk = 0x00;
        public const byte StatusFail = 0xFF;
        public const byte StatusUnknown = 0xFE;

        private enum PipeRequestStage
        {
            Connecting = 0,
            ExecutingIo = 1,
            IoTimedOut = 2
        }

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
            // Prefer the dedicated read-only interactive-user battery pipe so standard
            // users can read battery without elevation or AllowNonAdminAccess. Fall back
            // to the control pipe only when the battery pipe is disconnected (for example,
            // on older driver versions without the dedicated battery pipe).
            UsbPipeResult primary = await SendCommandAsync(_batteryPipeName, CmdGetBattery, cancellationToken).ConfigureAwait(false);
            if (!EndpointFallbackPolicy.ShouldFallback(_batteryPipeName, _pipeName, primary))
                return primary;

            UsbPipeResult fallback = await SendCommandAsync(_pipeName, CmdGetBattery, cancellationToken).ConfigureAwait(false);
            return EndpointFallbackPolicy.SelectUsbFallbackResult(primary, fallback);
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

            int stage = (int)PipeRequestStage.Connecting;

            try
            {
                using (Stream pipe = await ConnectPipeAsync(pipeName, cancellationToken).ConfigureAwait(false))
                {
                    Interlocked.Exchange(ref stage, (int)PipeRequestStage.ExecutingIo);
                    return await ExchangePipeFramesAsync(
                        pipe,
                        request,
                        () => Interlocked.Exchange(ref stage, (int)PipeRequestStage.IoTimedOut),
                        cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                PipeRequestStage currentStage = (PipeRequestStage)Interlocked.CompareExchange(ref stage, 0, 0);
                return MapPipeException(ex, currentStage, cancellationToken);
            }
        }

        private async Task<Stream> ConnectPipeAsync(string pipeName, CancellationToken cancellationToken)
        {
            using (CancellationTokenSource connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connectCts.CancelAfter(_connectTimeout);
                Task<Stream> connectTask = _connector.ConnectAsync(pipeName, _connectTimeout, connectCts.Token);
                return await BoundedTaskHelper.AwaitBoundedAsync(
                    connectTask,
                    connectCts.Token,
                    lateStream =>
                    {
                        if (lateStream != null)
                            lateStream.Dispose();
                    }).ConfigureAwait(false);
            }
        }

        private async Task<UsbPipeResult> ExchangePipeFramesAsync(
            Stream pipe,
            byte[] request,
            Action onIoTimeout,
            CancellationToken cancellationToken)
        {
            using (CancellationTokenSource ioCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                ioCts.CancelAfter(_readTimeout);

                // Disposing the pipe on timeout/cancellation ensures an already-pending ReadAsync
                // unblocks promptly on both .NET Framework 4.7.2 and .NET 8.
                using (ioCts.Token.Register(() =>
                {
                    if (!cancellationToken.IsCancellationRequested)
                        onIoTimeout();

                    DisposePipeQuietly(pipe);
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

                    byte[] response = await ReadResponseFrameAsync(pipe, ioCts.Token).ConfigureAwait(false);
                    return ParseResponseFrame(request[0], response);
                }
            }
        }

        private static async Task<byte[]> ReadResponseFrameAsync(Stream pipe, CancellationToken ioToken)
        {
            byte[] response = new byte[2];
            int read = 0;
            while (read < response.Length)
            {
                int n = await BoundedTaskHelper.AwaitBoundedAsync(
                    pipe.ReadAsync(response, read, response.Length - read, ioToken),
                    ioToken).ConfigureAwait(false);
                if (n <= 0)
                    throw new IOException("Pipe closed before full response.");
                read += n;
            }

            return response;
        }

        private static UsbPipeResult ParseResponseFrame(byte command, byte[] response)
        {
            byte status = response[0];
            byte payload = response[1];

            switch (status)
            {
                case StatusOk:
                    return new UsbPipeResult(true, command == CmdGetBattery ? (uint)payload : 0u, string.Empty, DeviceIpcFailureKind.None);
                case StatusFail:
                    return new UsbPipeResult(false, 0u, "Driver reported failure.", DeviceIpcFailureKind.DeviceError);
                case StatusUnknown:
                    return new UsbPipeResult(false, 0u, "Driver reported unknown command.", DeviceIpcFailureKind.DeviceError);
                default:
                    return new UsbPipeResult(false, 0u, string.Format("Unexpected status 0x{0:X2}.", status), DeviceIpcFailureKind.DeviceError);
            }
        }

        private static UsbPipeResult MapPipeException(Exception ex, PipeRequestStage stage, CancellationToken cancellationToken)
        {
            if (ex is FileNotFoundException || ex is DirectoryNotFoundException)
            {
                int win32Err = ex is DirectoryNotFoundException ? IoctlResult.ErrorPathNotFound : IoctlResult.ErrorFileNotFound;
                return new UsbPipeResult(false, 0u, "Driver pipe not found.", DeviceIpcFailureKind.Disconnected, false, win32Err, false, true);
            }

            if (cancellationToken.IsCancellationRequested)
                throw ex is OperationCanceledException ? ex : new OperationCanceledException(cancellationToken);

            if (ex is OperationCanceledException || ex is TimeoutException)
                return MapTimeoutResult(stage);

            if (ex is ObjectDisposedException)
                return stage == PipeRequestStage.IoTimedOut
                    ? CreateIoTimeoutResult()
                    : new UsbPipeResult(false, 0u, "Driver pipe was closed unexpectedly.", DeviceIpcFailureKind.Disconnected);

            if (ex is IOException ioEx)
                return MapIoException(ioEx, stage);

            if (ex is UnauthorizedAccessException)
                return new UsbPipeResult(false, 0u, ex.Message, DeviceIpcFailureKind.DeviceError, true, IoctlResult.ErrorAccessDenied, false, stage == PipeRequestStage.Connecting);

            return new UsbPipeResult(false, 0u, "Error: " + ex.Message, DeviceIpcFailureKind.DeviceError);
        }

        private static UsbPipeResult MapTimeoutResult(PipeRequestStage stage)
        {
            if (stage == PipeRequestStage.Connecting)
                return new UsbPipeResult(false, 0u, "Timed out waiting for driver pipe.", DeviceIpcFailureKind.Disconnected, false, IoctlResult.WaitTimeout, false, true);

            return CreateIoTimeoutResult();
        }

        private static UsbPipeResult CreateIoTimeoutResult()
        {
            return new UsbPipeResult(false, 0u, "Timed out waiting for driver pipe response.", DeviceIpcFailureKind.TimedOut, false, IoctlResult.ErrorSemTimeout);
        }

        private static UsbPipeResult MapIoException(IOException ioEx, PipeRequestStage stage)
        {
            if (stage == PipeRequestStage.IoTimedOut)
                return CreateIoTimeoutResult();

            if ((ioEx.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000) &&
                (ioEx.HResult & 0xFFFF) == IoctlResult.ErrorAccessDenied)
            {
                return new UsbPipeResult(false, 0u, ioEx.Message, DeviceIpcFailureKind.DeviceError, true, IoctlResult.ErrorAccessDenied, false, stage == PipeRequestStage.Connecting);
            }

            return new UsbPipeResult(false, 0u, "Error: " + ioEx.Message, DeviceIpcFailureKind.Disconnected);
        }

        private static void DisposePipeQuietly(Stream pipe)
        {
            try
            {
                pipe.Dispose();
            }
            catch
            {
            }
        }
    }
}
