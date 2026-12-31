using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace AmtPtpControlPanel.WinUI3
{
    public sealed class DiagnosticsBundle
    {
        public DateTime CollectedAtUtc { get; init; } = DateTime.UtcNow;
        public string OsVersion { get; init; } = "";
        public string Architecture { get; init; } = "";
        public string ControlPanelVersion { get; init; } = "";
        public BatteryProbeResult? ConnectionProbe { get; init; }
        public IReadOnlyList<PnpDeviceInfo> Devices { get; init; } = Array.Empty<PnpDeviceInfo>();
        public DriverSettingsSnapshot Settings { get; init; } = new DriverSettingsSnapshot();
        public string SystemEventsExcerpt { get; init; } = "";
        public string SetupApiExcerpt { get; init; } = "";
        public string RecoveryLog { get; init; } = "";
    }

    /// <summary>
    /// Redacts user-identifying paths (including profile names with spaces and valid
    /// punctuation such as apostrophes, commas, and parentheses), usernames,
    /// machine names, and device-specific PnP instance suffixes from diagnostic text.
    /// </summary>
    public static class DiagnosticRedactor
    {
        private static readonly Regex WindowsUserPathRegex = new Regex(
            @"(?<prefix>(?:[A-Za-z]:|\\Device\\[^\\/\x00-\x1F""'\s<>|]+)[\\/]Users[\\/])(?!<REDACTED>)[^\\/\x00-\x1F""<>|:*?]+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex UncUserPathRegex = new Regex(
            @"(?<prefix>\\\\[^\\/\x00-\x1F""'\s<>|]+[\\/]Users[\\/])(?!<REDACTED>)[^\\/\x00-\x1F""<>|:*?]+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex PnpInstanceSuffixRegex = new Regex(
            @"(?<prefix>\b(?:USB|HID|BTHENUM|BTH|BTHLE|BTHLEDEVICE|SWD|PCI|ACPI|USBSTOR|UMB|ROOT)\\[^\\/\s""'\[\]()<>]+\\)(?!<REDACTED>)[^\\/\s""'\[\]()<>,;]+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex PnpInterfacePathSuffixRegex = new Regex(
            @"(?<prefix>\b(?:USB|HID|BTHENUM|BTH|BTHLE|BTHLEDEVICE|SWD|PCI|ACPI|USBSTOR|UMB|ROOT)#[^#\\/\s""'\[\]()<>]+#)(?!<REDACTED>)[^#\\/\s""'\[\]()<>,;]+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex BluetoothMacDeviceIdRegex = new Regex(
            @"(?<prefix>\bDEV_)[0-9A-Fa-f]{12}\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string Redact(string? input, string? userName = null, string? machineName = null)
        {
            if (string.IsNullOrEmpty(input))
                return "";

            string text = WindowsUserPathRegex.Replace(input, "${prefix}<REDACTED>");
            text = UncUserPathRegex.Replace(text, "\\\\<REDACTED>\\Users\\<REDACTED>");
            text = PnpInstanceSuffixRegex.Replace(text, "${prefix}<REDACTED>");
            text = PnpInterfacePathSuffixRegex.Replace(text, "${prefix}<REDACTED>");
            text = BluetoothMacDeviceIdRegex.Replace(text, "${prefix}<REDACTED>");

            string? effectiveUser = userName ?? SafeGetUserName();
            if (!string.IsNullOrWhiteSpace(effectiveUser) && effectiveUser.Length >= 3)
            {
                text = Regex.Replace(
                    text,
                    $@"(?<![A-Za-z0-9_]){Regex.Escape(effectiveUser)}(?![A-Za-z0-9_])",
                    "<REDACTED>",
                    RegexOptions.IgnoreCase);
            }

            string? effectiveMachine = machineName ?? SafeGetMachineName();
            if (!string.IsNullOrWhiteSpace(effectiveMachine) && effectiveMachine.Length >= 3)
            {
                text = Regex.Replace(
                    text,
                    $@"(?<![A-Za-z0-9_-]){Regex.Escape(effectiveMachine)}(?![A-Za-z0-9_-])",
                    "<REDACTED_HOST>",
                    RegexOptions.IgnoreCase);
            }

            return text;
        }

        private static string? SafeGetUserName()
        {
            try { return Environment.UserName; }
            catch { return null; }
        }

        private static string? SafeGetMachineName()
        {
            try { return Environment.MachineName; }
            catch { return null; }
        }
    }

    /// <summary>
    /// Extracts recent Magic Trackpad 2 / AmtPtp sections from setupapi.dev.log.
    /// </summary>
    public static class SetupApiLogExtractor
    {
        public const string DefaultSetupApiLogPath = @"C:\Windows\INF\setupapi.dev.log";
        private const int MaxSections = 20;
        private const int MaxTotalChars = 256 * 1024;

        private static readonly string[] RelevantTokens =
        {
            "AmtPtp",
            "Magic Trackpad",
            "VID_05AC",
            "VID&0001004C",
            "VID&0002004C",
            "VID_004C",
            "PID_0265",
            "PID&0265",
            "PID_0324",
            "PID&0324"
        };

        public static string ExtractFromFile(string path = DefaultSetupApiLogPath)
        {
            try
            {
                if (!File.Exists(path))
                    return $"setupapi.dev.log was not found at '{path}'.";

                using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using StreamReader reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return ExtractFromReader(reader);
            }
            catch (Exception ex)
            {
                return DiagnosticRedactor.Redact($"Unable to read setupapi.dev.log: {ex.Message}");
            }
        }

        public static string ExtractFromReader(TextReader reader)
        {
            Queue<string> recentSections = new Queue<string>(MaxSections + 1);
            StringBuilder current = new StringBuilder();
            bool inSection = false;
            bool currentIsRelevant = false;

            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.StartsWith(">>>  [", StringComparison.Ordinal))
                {
                    FlushIfRelevant(recentSections, current, currentIsRelevant);
                    current.Clear();
                    inSection = true;
                    currentIsRelevant = ContainsRelevantToken(line);
                    current.AppendLine(line);
                }
                else if (inSection)
                {
                    if (!currentIsRelevant && ContainsRelevantToken(line))
                        currentIsRelevant = true;

                    // Prevent a single malformed huge section from exhausting memory.
                    if (current.Length < 64 * 1024)
                        current.AppendLine(line);

                    if (line.StartsWith("<<<  [", StringComparison.Ordinal))
                    {
                        FlushIfRelevant(recentSections, current, currentIsRelevant);
                        current.Clear();
                        inSection = false;
                        currentIsRelevant = false;
                    }
                }
            }

            FlushIfRelevant(recentSections, current, currentIsRelevant);

            if (recentSections.Count == 0)
                return "No Magic Trackpad 2 / AmtPtp sections found in setupapi.dev.log.";

            StringBuilder output = new StringBuilder();
            foreach (string section in recentSections)
            {
                if (output.Length + section.Length > MaxTotalChars)
                    break;
                output.AppendLine(section.TrimEnd());
                output.AppendLine();
            }

            return DiagnosticRedactor.Redact(output.ToString().TrimEnd());
        }

        private static void FlushIfRelevant(Queue<string> queue, StringBuilder section, bool isRelevant)
        {
            if (!isRelevant || section.Length == 0)
                return;

            if (queue.Count >= MaxSections)
                queue.Dequeue();

            queue.Enqueue(section.ToString());
        }

        private static bool ContainsRelevantToken(string line)
        {
            foreach (string token in RelevantTokens)
            {
                if (line.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }

    public static class DiagnosticsService
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        public static Task<DiagnosticsBundle> CollectAsync(
            BatteryProbeResult? lastProbe,
            IReadOnlyList<PnpDeviceInfo>? devices,
            string? recoveryLog,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(async () =>
            {
                BatteryProbeResult probe = lastProbe ?? await TrackpadDeviceProbe.ProbeConnectionAsync(cancellationToken);
                IReadOnlyList<PnpDeviceInfo> pnpDevices = devices ?? await PnpDeviceService.EnumerateTrackpadDevicesAsync(cancellationToken);
                DriverSettingsSnapshot settings = SettingsService.LoadDiagnosticSnapshot();
                string systemEvents = CollectRelevantSystemEvents(cancellationToken);
                string setupApi = SetupApiLogExtractor.ExtractFromFile();

                return new DiagnosticsBundle
                {
                    CollectedAtUtc = DateTime.UtcNow,
                    OsVersion = GetSanitizedOsVersion(),
                    Architecture = $"OS={RuntimeInformation.OSArchitecture}, Process={RuntimeInformation.ProcessArchitecture}",
                    ControlPanelVersion = GetControlPanelVersion(),
                    ConnectionProbe = probe,
                    Devices = pnpDevices,
                    Settings = settings,
                    SystemEventsExcerpt = systemEvents,
                    SetupApiExcerpt = setupApi,
                    RecoveryLog = DiagnosticRedactor.Redact(recoveryLog)
                };
            }, cancellationToken);
        }

        public static string FormatPlainTextSummary(DiagnosticsBundle bundle)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("=== Magic Trackpad 2 Control Panel Diagnostics ===");
            sb.AppendLine($"Collected (UTC): {bundle.CollectedAtUtc:yyyy-MM-dd HH:mm:ss}Z");
            sb.AppendLine($"Control Panel Version: {bundle.ControlPanelVersion}");
            sb.AppendLine($"OS: {bundle.OsVersion} ({bundle.Architecture})");
            sb.AppendLine();

            sb.AppendLine("--- Live Connection Probe ---");
            if (bundle.ConnectionProbe == null)
            {
                sb.AppendLine("State: Not probed");
            }
            else
            {
                sb.AppendLine($"State: {bundle.ConnectionProbe.State}");
                if (!string.IsNullOrEmpty(bundle.ConnectionProbe.Transport))
                    sb.AppendLine($"Transport: {bundle.ConnectionProbe.Transport}");
                if (bundle.ConnectionProbe.BatteryLevel is uint level)
                    sb.AppendLine($"Battery: {level}%");
                if (!string.IsNullOrEmpty(bundle.ConnectionProbe.ErrorDetail))
                    sb.AppendLine($"Error: {DiagnosticRedactor.Redact(bundle.ConnectionProbe.ErrorDetail)}");
            }
            sb.AppendLine();

            sb.AppendLine($"--- Detected Magic Trackpad 2 PnP Devices ({bundle.Devices.Count}) ---");
            if (bundle.Devices.Count == 0)
            {
                sb.AppendLine("None detected.");
            }
            else
            {
                foreach (PnpDeviceInfo dev in bundle.Devices)
                {
                    sb.AppendLine($"* [{dev.Transport}] {dev.FriendlyName}");
                    sb.AppendLine($"  Instance ID: {DiagnosticRedactor.Redact(dev.InstanceId)}");
                    sb.AppendLine($"  Status: {dev.StatusSummary} | Problem: {dev.ProblemDescription}");
                    sb.AppendLine($"  Service: {(string.IsNullOrEmpty(dev.Service) ? "(none)" : dev.Service)} | Driver: {(string.IsNullOrEmpty(dev.DriverVersion) ? "(unknown)" : dev.DriverVersion)} ({(string.IsNullOrEmpty(dev.DriverProvider) ? "unknown provider" : dev.DriverProvider)})");
                    if (!string.IsNullOrEmpty(dev.DriverInfPath))
                        sb.AppendLine($"  INF: {dev.DriverInfPath}");
                }
            }
            sb.AppendLine();

            sb.AppendLine("--- Driver Registry Settings (Sanitized) ---");
            sb.AppendLine($"USB Parameters Key Present: {bundle.Settings.UsbParametersKeyPresent}");
            sb.AppendLine($"Bluetooth Parameters Key Present: {bundle.Settings.BluetoothParametersKeyPresent}");
            TrackpadSettings eff = bundle.Settings.Effective;
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "Effective: ButtonDisabled={0}, FeedbackClick=0x{1:X6}, FeedbackRelease=0x{2:X6}, StopPressure={3}, StopSize={4}, IgnoreButtonFinger={5}, IgnoreNearFingers={6}, PalmRejection={7}, InvertMovement={8}, AllowNonAdminAccess={9}",
                eff.ButtonDisabled,
                eff.FeedbackClick,
                eff.FeedbackRelease,
                eff.StopPressure,
                eff.StopSize,
                eff.IgnoreButtonFinger,
                eff.IgnoreNearFingers,
                eff.PalmRejection,
                eff.InvertMovement,
                eff.AllowNonAdminAccess));

            if (!string.IsNullOrWhiteSpace(bundle.RecoveryLog))
            {
                sb.AppendLine();
                sb.AppendLine("--- Recent Recovery Log ---");
                sb.AppendLine(bundle.RecoveryLog.TrimEnd());
            }

            return DiagnosticRedactor.Redact(sb.ToString());
        }

        public static Task ExportZipAsync(
            DiagnosticsBundle bundle,
            string destinationPath,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                string? parentDir = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrEmpty(parentDir))
                    Directory.CreateDirectory(parentDir);

                using FileStream fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                using ZipArchive archive = new ZipArchive(fileStream, ZipArchiveMode.Create, leaveOpen: false);

                WriteTextEntry(archive, "summary.txt", FormatPlainTextSummary(bundle));

                WriteTextEntry(archive, "devices.json", FormatDevicesJson(bundle));

                string settingsJson = JsonSerializer.Serialize(new
                {
                    bundle.Settings.UsbParametersKeyPresent,
                    bundle.Settings.BluetoothParametersKeyPresent,
                    bundle.Settings.UsbValues,
                    bundle.Settings.BluetoothValues,
                    Effective = new
                    {
                        bundle.Settings.Effective.ButtonDisabled,
                        FeedbackClick = $"0x{bundle.Settings.Effective.FeedbackClick:X6}",
                        FeedbackRelease = $"0x{bundle.Settings.Effective.FeedbackRelease:X6}",
                        bundle.Settings.Effective.StopPressure,
                        bundle.Settings.Effective.StopSize,
                        bundle.Settings.Effective.IgnoreButtonFinger,
                        bundle.Settings.Effective.IgnoreNearFingers,
                        bundle.Settings.Effective.PalmRejection,
                        bundle.Settings.Effective.InvertMovement,
                        bundle.Settings.Effective.AllowNonAdminAccess
                    }
                }, JsonOptions);
                WriteTextEntry(archive, "settings.json", settingsJson);

                WriteTextEntry(
                    archive,
                    "system-events.txt",
                    string.IsNullOrWhiteSpace(bundle.SystemEventsExcerpt)
                        ? "No relevant System event log entries collected."
                        : DiagnosticRedactor.Redact(bundle.SystemEventsExcerpt));

                WriteTextEntry(
                    archive,
                    "setupapi-excerpt.log",
                    string.IsNullOrWhiteSpace(bundle.SetupApiExcerpt)
                        ? "No setupapi.dev.log excerpt available."
                        : DiagnosticRedactor.Redact(bundle.SetupApiExcerpt));
            }, cancellationToken);
        }

        public static string FormatDevicesJson(DiagnosticsBundle bundle)
        {
            return JsonSerializer.Serialize(new
            {
                bundle.CollectedAtUtc,
                OsVersion = DiagnosticRedactor.Redact(bundle.OsVersion),
                bundle.Architecture,
                bundle.ControlPanelVersion,
                ConnectionProbe = bundle.ConnectionProbe == null ? null : new
                {
                    State = bundle.ConnectionProbe.State.ToString(),
                    bundle.ConnectionProbe.Transport,
                    bundle.ConnectionProbe.BatteryLevel,
                    ErrorDetail = DiagnosticRedactor.Redact(bundle.ConnectionProbe.ErrorDetail)
                },
                Devices = bundle.Devices.Select(d => new
                {
                    InstanceId = DiagnosticRedactor.Redact(d.InstanceId),
                    FriendlyName = DiagnosticRedactor.Redact(d.FriendlyName),
                    d.Transport,
                    d.Service,
                    d.DriverVersion,
                    d.DriverProvider,
                    DriverInfPath = DiagnosticRedactor.Redact(d.DriverInfPath),
                    d.IsPresent,
                    d.StatusFlags,
                    d.ProblemCode,
                    d.StatusSummary,
                    d.ProblemDescription,
                    HardwareIds = d.HardwareIds.Select(id => DiagnosticRedactor.Redact(id)).ToArray()
                })
            }, JsonOptions);
        }

        private static void WriteTextEntry(ZipArchive archive, string entryName, string content)
        {
            ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
            using StreamWriter writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            writer.Write(content);
        }

        private static string GetControlPanelVersion()
        {
            Assembly asm = typeof(DiagnosticsService).Assembly;
            string? infoVersion = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(infoVersion))
                return infoVersion;

            return asm.GetName().Version?.ToString() ?? "unknown";
        }

        private static string GetSanitizedOsVersion()
        {
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                    if (key != null)
                    {
                        string product = key.GetValue("ProductName") as string ?? "Windows";
                        string display = key.GetValue("DisplayVersion") as string ?? key.GetValue("ReleaseId") as string ?? "";
                        string build = key.GetValue("CurrentBuildNumber") as string ?? key.GetValue("CurrentBuild") as string ?? "";
                        object? ubrObj = key.GetValue("UBR");
                        string ubr = ubrObj != null ? $".{ubrObj}" : "";
                        return $"{product} {display} (Build {build}{ubr})".Replace("  ", " ").Trim();
                    }
                }
                catch
                {
                    // Fall back to RuntimeInformation below.
                }
            }

            return RuntimeInformation.OSDescription;
        }

        private static string CollectRelevantSystemEvents(CancellationToken cancellationToken)
        {
            if (!OperatingSystem.IsWindows())
                return "Windows System event log is only available on Windows.";

            const string xpath =
                "*[System[Provider[@Name='Microsoft-Windows-Kernel-PnP' or @Name='BTHUSB' or @Name='HidBth' or @Name='Microsoft-Windows-DriverFrameworks-UserMode' or @Name='Microsoft-Windows-Power-Troubleshooter' or @Name='AmtPtpHidFilter' or @Name='AmtPtpDeviceUsbUm']]]";

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = "wevtutil.exe",
                    Arguments = $"qe System /c:40 /rd:true /f:text /q:\"{xpath}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                };

                using Process? process = Process.Start(psi);
                if (process == null)
                    return "Failed to start wevtutil.exe.";

                Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
                Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

                if (!process.WaitForExit(5000))
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    return "Timed out reading Windows System event log.";
                }

                string stdout = stdoutTask.GetAwaiter().GetResult();
                string stderr = stderrTask.GetAwaiter().GetResult();

                if (string.IsNullOrWhiteSpace(stdout))
                {
                    return string.IsNullOrWhiteSpace(stderr)
                        ? "No recent matching System event log entries found."
                        : DiagnosticRedactor.Redact($"Event log query returned no entries: {stderr.Trim()}");
                }

                return DiagnosticRedactor.Redact(stdout.Trim());
            }
            catch (Exception ex)
            {
                return DiagnosticRedactor.Redact($"Unable to query Windows System event log: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Win32 Save File dialog wrapper that works reliably in elevated (requireAdministrator)
    /// unpackaged WinUI 3 desktop applications without WinRT COM broker restrictions.
    /// </summary>
    internal static class NativeFileSaveDialog
    {
        private const int OFN_OVERWRITEPROMPT = 0x00000002;
        private const int OFN_NOCHANGEDIR = 0x00000008;
        private const int OFN_PATHMUSTEXIST = 0x00000800;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OPENFILENAME
        {
            public int lStructSize;
            public IntPtr hwndOwner;
            public IntPtr hInstance;
            public string? lpstrFilter;
            public IntPtr lpstrCustomFilter;
            public int nMaxCustFilter;
            public int nFilterIndex;
            public IntPtr lpstrFile;
            public int nMaxFile;
            public IntPtr lpstrFileTitle;
            public int nMaxFileTitle;
            public string? lpstrInitialDir;
            public string? lpstrTitle;
            public int Flags;
            public short nFileOffset;
            public short nFileExtension;
            public string? lpstrDefExt;
            public IntPtr lCustData;
            public IntPtr lpfnHook;
            public string? lpTemplateName;
            public IntPtr pvReserved;
            public int dwReserved;
            public int FlagsEx;
        }

        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetSaveFileNameW(ref OPENFILENAME ofn);

        public static string? ShowZipSaveDialog(IntPtr ownerHwnd, string defaultFileName, string dialogTitle)
        {
            const int maxChars = 4096;
            IntPtr fileBuffer = Marshal.AllocHGlobal(maxChars * sizeof(char));
            try
            {
                byte[] zero = new byte[maxChars * sizeof(char)];
                Marshal.Copy(zero, 0, fileBuffer, zero.Length);

                char[] initialChars = defaultFileName.ToCharArray();
                int copyLen = Math.Min(initialChars.Length, maxChars - 1);
                Marshal.Copy(initialChars, 0, fileBuffer, copyLen);

                OPENFILENAME ofn = new OPENFILENAME
                {
                    lStructSize = Marshal.SizeOf<OPENFILENAME>(),
                    hwndOwner = ownerHwnd,
                    lpstrFilter = "ZIP Archive (*.zip)\0*.zip\0All Files (*.*)\0*.*\0\0",
                    nFilterIndex = 1,
                    lpstrFile = fileBuffer,
                    nMaxFile = maxChars,
                    lpstrTitle = dialogTitle,
                    lpstrDefExt = "zip",
                    Flags = OFN_OVERWRITEPROMPT | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR
                };

                if (!GetSaveFileNameW(ref ofn))
                    return null;

                return Marshal.PtrToStringUni(fileBuffer);
            }
            finally
            {
                Marshal.FreeHGlobal(fileBuffer);
            }
        }
    }
}
