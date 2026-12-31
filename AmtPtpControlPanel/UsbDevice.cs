using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace AmtPtpControlPanel
{
    internal enum TransportReloadStatus
    {
        NotAttempted = 0,
        Succeeded = 1,
        NotPresent = 2,
        Failed = 3
    }

    internal readonly struct TransportReloadResult
    {
        public TransportReloadStatus Status { get; }
        public int? ErrorCode { get; }
        public string Detail { get; }

        public TransportReloadResult(TransportReloadStatus status, int? errorCode = null, string detail = null)
        {
            Status = status;
            ErrorCode = errorCode;
            Detail = detail;
        }

        public static TransportReloadResult NotAttempted()
        {
            return new TransportReloadResult(TransportReloadStatus.NotAttempted);
        }

        public static TransportReloadResult Succeeded()
        {
            return new TransportReloadResult(TransportReloadStatus.Succeeded);
        }

        public static TransportReloadResult NotPresent(string detail = null, int? errorCode = null)
        {
            return new TransportReloadResult(TransportReloadStatus.NotPresent, errorCode, detail);
        }

        public static TransportReloadResult Failed(string detail = null, int? errorCode = null)
        {
            return new TransportReloadResult(TransportReloadStatus.Failed, errorCode, detail);
        }
    }

    public class UsbDevice
    {
        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int ErrorAccessDenied = 5;
        internal const int ErrorTimeout = 1460;
        private const int ConnectTimeoutMs = 250;

        internal static readonly TimeSpan DefaultReloadTimeout = TimeSpan.FromSeconds(3);

        public static bool ReloadSettings()
        {
            return ReloadSettingsWithResult().Status == TransportReloadStatus.Succeeded;
        }

        internal static TransportReloadResult ReloadSettingsWithResult()
        {
            return ReloadSettingsWithResult(DefaultReloadTimeout);
        }

        internal static TransportReloadResult ReloadSettingsWithResult(TimeSpan timeout)
        {
            try
            {
                // Identification allows the UMDF server to verify Admin/SYSTEM group membership
                // via ImpersonateNamedPipeClient + CheckTokenMembership while preventing any
                // server from using the client token to access securable objects.
                using (var pipe = new NamedPipeClientStream(
                    ".",
                    PipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous,
                    TokenImpersonationLevel.Identification))
                {
                    try
                    {
                        pipe.Connect(ConnectTimeoutMs);
                    }
                    catch (Exception ex)
                    {
                        return ClassifyConnectException(ex);
                    }

                    if (!IsTrustedPipeServer(pipe.SafePipeHandle))
                        return TransportReloadResult.Failed("Untrusted pipe server.");

                    return ReloadSettingsFromStream(pipe, timeout);
                }
            }
            catch (Exception ex)
            {
                return TransportReloadResult.Failed($"Error: {ex.Message}");
            }
        }

        internal static TransportReloadResult ReloadSettingsFromStream(Stream stream, TimeSpan timeout)
        {
            if (timeout <= TimeSpan.Zero)
                return TransportReloadResult.Failed("Timed out waiting for USB driver reload response.", ErrorTimeout);

            try
            {
                byte[] response = ExchangeCommandWithTimeout(stream, CmdReloadSettings, timeout);
                return ClassifyReloadResponse(response[0]);
            }
            catch (TimeoutException)
            {
                return TransportReloadResult.Failed("Timed out waiting for USB driver reload response.", ErrorTimeout);
            }
            catch (Exception ex)
            {
                return TransportReloadResult.Failed($"Error: {ex.Message}");
            }
        }

        internal static TransportReloadResult ClassifyConnectException(Exception ex)
        {
            if (ex is TimeoutException)
                return TransportReloadResult.NotPresent("USB driver pipe not present.");

            if (ex is FileNotFoundException)
                return TransportReloadResult.NotPresent("USB driver pipe not present.", ErrorFileNotFound);

            if (ex is UnauthorizedAccessException)
                return TransportReloadResult.Failed("Access denied to USB driver pipe.", ErrorAccessDenied);

            IOException ioEx = ex as IOException;
            if (ioEx != null)
            {
                int win32Code = ioEx.HResult & 0xFFFF;
                if (win32Code == ErrorFileNotFound || win32Code == ErrorPathNotFound)
                    return TransportReloadResult.NotPresent("USB driver pipe not present.", win32Code);

                return TransportReloadResult.Failed($"Error connecting to USB driver pipe: {ioEx.Message}", win32Code);
            }

            return TransportReloadResult.Failed($"Error connecting to USB driver pipe: {ex.Message}");
        }

        internal static TransportReloadResult ClassifyReloadResponse(byte status)
        {
            switch (status)
            {
                case StatusOk:
                    return TransportReloadResult.Succeeded();
                case StatusFail:
                    return TransportReloadResult.Failed("Driver reported failure.");
                case StatusUnknown:
                    return TransportReloadResult.Failed("Driver reported unknown command.");
                default:
                    return TransportReloadResult.Failed($"Unexpected status 0x{status:X2}.");
            }
        }

        public static bool GetBattery(out uint result)
        {
            object r = Send(CmdGetBattery);
            if (r is uint)
            {
                result = (uint)r;
                return true;
            }
            else
            {
                result = 0;
                return false;
            }
        }

        // named pipe client

        private const string PipeName = "AmtPtpControlPanelUsbUmInterface";

        private const byte CmdReloadSettings = 0x00;
        private const byte CmdGetBattery = 0x01;

        private const byte StatusOk = 0x00;
        private const byte StatusFail = 0xFF;
        private const byte StatusUnknown = 0xFE;

        private const uint SE_KERNEL_OBJECT = 6;
        private const uint OWNER_SECURITY_INFORMATION = 0x00000001;
        private const uint ERROR_SUCCESS = 0;

        [DllImport("advapi32.dll", SetLastError = false)]
        private static extern uint GetSecurityInfo(
            SafeHandle handle,
            uint ObjectType,
            uint SecurityInfo,
            out IntPtr ppsidOwner,
            IntPtr ppsidGroup,
            IntPtr ppDacl,
            IntPtr ppSacl,
            out IntPtr ppSecurityDescriptor);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private static bool IsTrustedPipeServer(SafePipeHandle pipeHandle)
        {
            if (pipeHandle == null || pipeHandle.IsInvalid || pipeHandle.IsClosed)
                return false;

            IntPtr pSecurityDescriptor = IntPtr.Zero;
            try
            {
                uint err = GetSecurityInfo(
                    pipeHandle,
                    SE_KERNEL_OBJECT,
                    OWNER_SECURITY_INFORMATION,
                    out IntPtr pSidOwner,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    out pSecurityDescriptor);

                if (err != ERROR_SUCCESS || pSidOwner == IntPtr.Zero)
                    return false;

                var ownerSid = new SecurityIdentifier(pSidOwner);
                return ownerSid.IsWellKnown(WellKnownSidType.LocalServiceSid)
                    || ownerSid.IsWellKnown(WellKnownSidType.LocalSystemSid)
                    || ownerSid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
            }
            finally
            {
                if (pSecurityDescriptor != IntPtr.Zero)
                    LocalFree(pSecurityDescriptor);
            }
        }

        private static object Send(byte cmd)
        {
            try
            {
                // Identification allows the UMDF server to verify Admin/SYSTEM group membership
                // via ImpersonateNamedPipeClient + CheckTokenMembership while preventing any
                // server from using the client token to access securable objects.
                using (var pipe = new NamedPipeClientStream(
                    ".",
                    PipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous,
                    TokenImpersonationLevel.Identification))
                {
                    pipe.Connect(ConnectTimeoutMs);

                    if (!IsTrustedPipeServer(pipe.SafePipeHandle))
                        return "Untrusted pipe server.";

                    byte[] response = ExchangeCommandWithTimeout(pipe, cmd, DefaultReloadTimeout);
                    byte status = response[0];
                    byte payload = response[1];

                    switch (status)
                    {
                        case StatusOk:
                            return cmd == CmdGetBattery ? (object)(uint)payload : null;
                        case StatusFail:
                            return "Driver reported failure.";
                        case StatusUnknown:
                            return "Driver reported unknown command.";
                        default:
                            return $"Unexpected status 0x{status:X2}.";
                    }
                }
            }
            catch (TimeoutException)
            {
                return "Timed out waiting for driver pipe.";
            }
            catch (Exception ex)
            {
                return $"Error: {ex.Message}";
            }
        }

        private static byte[] ExchangeCommandWithTimeout(Stream stream, byte cmd, TimeSpan timeout)
        {
            using (var cts = new CancellationTokenSource(timeout))
            using (cts.Token.Register(() =>
            {
                try
                {
                    stream.Dispose();
                }
                catch
                {
                }
            }))
            {
                Task<byte[]> ioTask = ExchangeCommandAsync(stream, cmd, cts.Token);
                try
                {
                    if (!ioTask.Wait(timeout))
                    {
                        cts.Cancel();
                        TryDisposeStream(stream);
                        ObserveFaultedTask(ioTask);
                        throw new TimeoutException("Timed out waiting for driver pipe.");
                    }

                    return ioTask.Result;
                }
                catch (AggregateException ex)
                {
                    Exception inner = ex.InnerException ?? ex;
                    if (cts.IsCancellationRequested &&
                        (inner is OperationCanceledException || inner is ObjectDisposedException || inner is IOException))
                    {
                        TryDisposeStream(stream);
                        throw new TimeoutException("Timed out waiting for driver pipe.", inner);
                    }

                    throw inner;
                }
            }
        }

        private static void TryDisposeStream(Stream stream)
        {
            try
            {
                stream.Dispose();
            }
            catch
            {
            }
        }

        private static async Task<byte[]> ExchangeCommandAsync(Stream stream, byte cmd, CancellationToken cancellationToken)
        {
            byte[] command = new[] { cmd };
            await stream.WriteAsync(command, 0, 1, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

            var response = new byte[2];
            int read = 0;
            while (read < response.Length)
            {
                int n = await stream.ReadAsync(response, read, response.Length - read, cancellationToken).ConfigureAwait(false);
                if (n <= 0)
                    throw new IOException("Pipe closed before full response.");
                read += n;
            }

            if (read != 2)
                throw new IOException("Invalid size of response.");

            return response;
        }

        private static void ObserveFaultedTask(Task task)
        {
            task.ContinueWith(
                t => { var _ = t.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
