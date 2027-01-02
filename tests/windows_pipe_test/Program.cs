using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using AmtPtpControlPanel.Shared;

namespace WindowsPipeContractTests
{
    internal static class Program
    {
        private const string PipeName = "AmtPtpControlPanelUsbUmInterface";
        private const byte CmdReloadSettings = 0x00;
        private const byte CmdGetBatteryLevel = 0x01;
        private const byte CmdActuate = 0x02;
        private const byte StatusOk = 0x00;
        private const byte StatusFail = 0xFF;
        private const byte ExpectedBatteryLevel = 77;
        private const uint WdfRequestSendOptionTimeout = 0x00000001u;
        private const long ExpectedUsbControlTimeout = -30_000_000L; // WDF_REL_TIMEOUT_IN_SEC(3)

        [DllImport("control_panel_pipe_server.dll", CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PipeTest_StartServer(uint allowNonAdminAccess, byte batteryLevel);

        [DllImport("control_panel_pipe_server.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void PipeTest_StopServer();

        [DllImport("control_panel_pipe_server.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void PipeTest_GetStats(
            out uint reloadCount,
            out uint batteryCount,
            out uint actuateCount,
            out uint lastActuateFeedback);

        [DllImport("control_panel_pipe_server.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void PipeTest_GetLastBatteryTransferOptions(
            out uint flags,
            out long timeout);

        [DllImport("control_panel_pipe_server.dll", CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PipeTest_IsCurrentProcessPrivileged();

        private static int Main()
        {
            if (!OperatingSystem.IsWindows())
            {
                Console.Error.WriteLine("WindowsPipeContractTests must be run on Windows.");
                return 1;
            }

            try
            {
                bool isPrivileged = PipeTest_IsCurrentProcessPrivileged();
                Console.WriteLine($"Running Windows user-mode pipe contract tests (process privileged={isPrivileged})...");

                Assert(
                    PipeTest_StartServer(allowNonAdminAccess: 1, batteryLevel: ExpectedBatteryLevel),
                    "PipeTest_StartServer failed (is the real AmtPtpDeviceUsbUm driver currently running?)");

                try
                {
                    TestActualIdentificationClients(isPrivileged);
                    TestAnonymousClientContract();
                    TestStalledClientRecovery(isPrivileged);
                }
                finally
                {
                    PipeTest_StopServer();
                }

                Console.WriteLine("ALL WINDOWS USER-MODE PIPE CONTRACT TESTS PASSED!");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"::error::{ex.GetType().Name}: {ex.Message}");
                Console.Error.WriteLine(ex);
                return 1;
            }
        }

        private static void TestActualIdentificationClients(bool isPrivileged)
        {
            var client = new UsbPipeClient();

            if (isPrivileged)
            {
                // Elevated process: the shared Identification client (used by both WinUI 3 and
                // WinForms) must pass IsTrustedPipeServer (owner is Administrators/SYSTEM) and
                // pass the server's real ImpersonateNamedPipeClient + CheckTokenMembership check.
                UsbPipeResult reloadResult = client.ReloadSettingsAsync().GetAwaiter().GetResult();
                Assert(reloadResult.Success, $"Shared UsbPipeClient.ReloadSettingsAsync() should succeed when elevated (error: {reloadResult.ErrorMessage})");

                UsbPipeResult batteryResult = client.GetBatteryAsync().GetAwaiter().GetResult();
                Assert(batteryResult.Success, $"Shared UsbPipeClient.GetBatteryAsync() should succeed when elevated (error: {batteryResult.ErrorMessage})");
                Assert(batteryResult.Payload == ExpectedBatteryLevel, $"Expected battery {ExpectedBatteryLevel}, got {batteryResult.Payload}");
                Assert(batteryResult.ChargingState == BatteryChargingState.Charging, $"Expected ChargingState=Charging, got {batteryResult.ChargingState}");
                Assert(batteryResult.RawChargingFlags == 0x01, $"Expected RawChargingFlags=0x01, got {batteryResult.RawChargingFlags}");

                // Legacy 1-byte [0x01] request must still return the 2-byte [StatusOk, level] response.
                byte[] legacyBatteryResp = SendRaw(TokenImpersonationLevel.Identification, new[] { CmdGetBatteryLevel });
                Assert(legacyBatteryResp[0] == StatusOk && legacyBatteryResp[1] == ExpectedBatteryLevel,
                    $"Expected legacy 2-byte GET_BATTERY response [0x00, {ExpectedBatteryLevel}], got [0x{legacyBatteryResp[0]:X2}, {legacyBatteryResp[1]}]");

                PipeTest_GetStats(out uint reloadCount, out uint batteryCount, out _, out _);
                Assert(reloadCount == 1, $"Expected reloadCount=1, got {reloadCount}");
                Assert(batteryCount == 2, $"Expected batteryCount=2, got {batteryCount}");

                PipeTest_GetLastBatteryTransferOptions(out uint batteryFlags, out long batteryTimeout);
                Assert(
                    (batteryFlags & WdfRequestSendOptionTimeout) != 0,
                    $"Expected WDF_REQUEST_SEND_OPTION_TIMEOUT flag, got 0x{batteryFlags:X8}");
                Assert(
                    batteryTimeout == ExpectedUsbControlTimeout,
                    $"Expected battery control transfer timeout {ExpectedUsbControlTimeout}, got {batteryTimeout}");

                Console.WriteLine("PASS: actual shared Identification client authorized by real server token check");
            }
            else
            {
                // Standard-user process:
                // 1) The shared Identification client must reject the user-owned pipe via IsTrustedPipeServer.
                UsbPipeResult reloadResult = client.ReloadSettingsAsync().GetAwaiter().GetResult();
                Assert(!reloadResult.Success, "Shared UsbPipeClient.ReloadSettingsAsync() must reject user-owned pipe");
                Assert(reloadResult.FailureKind == DeviceIpcFailureKind.DeviceError, $"Expected DeviceError for untrusted pipe server, got {reloadResult.FailureKind}");

                UsbPipeResult batteryResult = client.GetBatteryAsync().GetAwaiter().GetResult();
                Assert(!batteryResult.Success, "Shared UsbPipeClient.GetBatteryAsync() must reject user-owned pipe");
                Assert(batteryResult.FailureKind == DeviceIpcFailureKind.DeviceError, $"Expected DeviceError for untrusted pipe server, got {batteryResult.FailureKind}");

                // 2) Direct Identification client bypassing client-side owner check must still be
                //    rejected by the server's real ImpersonateNamedPipeClient + CheckTokenMembership check.
                byte[] reloadResp = SendRaw(TokenImpersonationLevel.Identification, new[] { CmdReloadSettings });
                Assert(reloadResp[0] == StatusFail, $"Expected StatusFail for non-admin Identification RELOAD, got 0x{reloadResp[0]:X2}");

                byte[] batteryResp = SendRaw(TokenImpersonationLevel.Identification, new[] { CmdGetBatteryLevel });
                Assert(batteryResp[0] == StatusFail, $"Expected StatusFail for non-admin Identification GET_BATTERY, got 0x{batteryResp[0]:X2}");

                PipeTest_GetStats(out uint reloadCount, out uint batteryCount, out _, out _);
                Assert(reloadCount == 0, $"Expected reloadCount=0 for non-admin process, got {reloadCount}");
                Assert(batteryCount == 0, $"Expected batteryCount=0 for non-admin process, got {batteryCount}");

                Console.WriteLine("PASS: non-admin Identification client rejected by IsTrustedPipeServer and real server token check");
            }
        }

        private static void TestAnonymousClientContract()
        {
            PipeTest_GetStats(out uint reloadsBefore, out uint batteriesBefore, out uint actuatesBefore, out _);

            // Even when running in an elevated process, an Anonymous client (like haptic_test.py's
            // SECURITY_SQOS_PRESENT | SECURITY_ANONYMOUS) cannot pass real ImpersonateNamedPipeClient +
            // CheckTokenMembership for privileged commands.
            byte[] reloadResp = SendRaw(TokenImpersonationLevel.Anonymous, new[] { CmdReloadSettings });
            Assert(reloadResp[0] == StatusFail, $"Expected StatusFail for Anonymous RELOAD_SETTINGS, got 0x{reloadResp[0]:X2}");

            byte[] batteryResp = SendRaw(TokenImpersonationLevel.Anonymous, new[] { CmdGetBatteryLevel });
            Assert(batteryResp[0] == StatusFail, $"Expected StatusFail for Anonymous GET_BATTERY_LEVEL, got 0x{batteryResp[0]:X2}");

            // ACTUATE does not impersonate, so Anonymous 1-byte and 4-byte haptic requests succeed.
            byte[] actuate1Resp = SendRaw(TokenImpersonationLevel.Anonymous, new[] { CmdActuate });
            Assert(actuate1Resp[0] == StatusOk, $"Expected StatusOk for Anonymous 1-byte ACTUATE, got 0x{actuate1Resp[0]:X2}");

            byte[] actuate4Resp = SendRaw(TokenImpersonationLevel.Anonymous, new byte[] { CmdActuate, 0x17, 0x06, 0x06 });
            Assert(actuate4Resp[0] == StatusOk, $"Expected StatusOk for Anonymous 4-byte ACTUATE, got 0x{actuate4Resp[0]:X2}");

            PipeTest_GetStats(out uint reloadsAfter, out uint batteriesAfter, out uint actuatesAfter, out uint lastFeedback);
            Assert(reloadsAfter == reloadsBefore, "Anonymous RELOAD_SETTINGS must not execute handler");
            Assert(batteriesAfter == batteriesBefore, "Anonymous GET_BATTERY_LEVEL must not execute handler");
            Assert(actuatesAfter == actuatesBefore + 2, $"Expected 2 actuations, got {actuatesAfter - actuatesBefore}");
            Assert(lastFeedback == 0x060617u, $"Expected lastActuateFeedback=0x060617, got 0x{lastFeedback:X6}");

            Console.WriteLine("PASS: Anonymous client denied privileged commands and allowed 1-byte/4-byte ACTUATE");
        }

        private static void TestStalledClientRecovery(bool isPrivileged)
        {
            // Connect and hold the pipe without writing; server must time out (~1000 ms)
            // and disconnect so a subsequent legitimate client succeeds.
            using (var stalled = new NamedPipeClientStream(
                ".",
                PipeName,
                PipeDirection.InOut,
                PipeOptions.None,
                TokenImpersonationLevel.Anonymous))
            {
                stalled.Connect(1000);
                Thread.Sleep(1300);
            }

            if (isPrivileged)
            {
                var client = new UsbPipeClient();
                UsbPipeResult recoveryResult = client.ReloadSettingsAsync().GetAwaiter().GetResult();
                Assert(recoveryResult.Success, $"Shared UsbPipeClient.ReloadSettingsAsync() should recover after stalled client timeout (error: {recoveryResult.ErrorMessage})");
            }
            else
            {
                byte[] resp = SendRaw(TokenImpersonationLevel.Anonymous, new[] { CmdActuate });
                Assert(resp[0] == StatusOk, "Anonymous ACTUATE should recover after stalled client timeout");
            }

            Console.WriteLine("PASS: stalled client timed out and real pipe server recovered");
        }

        private static byte[] SendRaw(TokenImpersonationLevel impersonationLevel, byte[] payload)
        {
            using var pipe = new NamedPipeClientStream(
                ".",
                PipeName,
                PipeDirection.InOut,
                PipeOptions.None,
                impersonationLevel);

            pipe.Connect(1000);
            pipe.Write(payload, 0, payload.Length);
            pipe.Flush();

            byte[] response = new byte[2];
            int totalRead = 0;
            while (totalRead < response.Length)
            {
                int n = pipe.Read(response, totalRead, response.Length - totalRead);
                if (n <= 0)
                {
                    throw new IOException("Pipe closed before 2-byte response was received.");
                }
                totalRead += n;
            }

            return response;
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException($"ASSERTION FAILED: {message}");
            }
        }
    }
}
