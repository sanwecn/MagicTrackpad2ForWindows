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
    public sealed class DiagnosticsCollectionWarning
    {
        public string Component { get; init; } = "";
        public string ErrorCode { get; init; } = "";
        public string Message { get; init; } = "";
    }

    public sealed class DiagnosticsCollectionDependencies
    {
        public static DiagnosticsCollectionDependencies Default { get; } = new DiagnosticsCollectionDependencies();

        public Func<CancellationToken, Task<BatteryProbeResult>>? ProbeConnectionAsync { get; init; }
        public Func<CancellationToken, Task<IReadOnlyList<PnpDeviceInfo>>>? EnumerateDevicesAsync { get; init; }
        public Func<DriverSettingsSnapshot>? LoadSettingsSnapshot { get; init; }
        public Func<CancellationToken, string>? CollectSystemEvents { get; init; }
        public Func<string>? ExtractSetupApiLog { get; init; }
        public Func<string>? GetOsVersion { get; init; }
        public Func<DateTime>? UtcNow { get; init; }
    }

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
        public IReadOnlyList<DiagnosticsCollectionWarning> Warnings { get; init; } = Array.Empty<DiagnosticsCollectionWarning>();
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
            @"(?<prefix>\bDEV_)[0-9A-Fa-f]{12}(?![0-9A-Fa-f])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex WindowsSidRegex = new Regex(
            @"\bS-1-\d+(?:-\d+){2,}\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex AccountFieldValueRegex = new Regex(
            @"(?<prefix>\b(?:User(?:\s+Name)?|UserId|Account(?:\s+Name|\s+Domain)?|Logon\s+Account|Security\s+ID)\s*:\s*)(?!<REDACTED>)[^\r\n]+",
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
            text = WindowsSidRegex.Replace(text, "<REDACTED_SID>");
            text = AccountFieldValueRegex.Replace(text, "${prefix}<REDACTED>");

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
            try
            {
                return Environment.UserName;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[DiagnosticRedactor] Failed to read Environment.UserName ({ex.GetType().Name}).");
                return null;
            }
        }

        private static string? SafeGetMachineName()
        {
            try
            {
                return Environment.MachineName;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[DiagnosticRedactor] Failed to read Environment.MachineName ({ex.GetType().Name}).");
                return null;
            }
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

        public static string ExtractFromFile(string path = DefaultSetupApiLogPath)
        {
            return ExtractFromFile(path, onWarning: null);
        }

        public static string ExtractFromFile(
            string path,
            Action<DiagnosticsCollectionWarning>? onWarning)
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
                string redacted = DiagnosticRedactor.Redact($"Unable to read setupapi.dev.log: {ex.Message}");
                onWarning?.Invoke(new DiagnosticsCollectionWarning
                {
                    Component = "SetupApiLog",
                    ErrorCode = ex.GetType().Name,
                    Message = redacted
                });
                return redacted;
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

        private static bool ContainsRelevantToken(string line) =>
            line.Contains("AmtPtp", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Magic Trackpad", StringComparison.OrdinalIgnoreCase) ||
            SystemEventLogSanitizer.ContainsSupportedHardwareId(line);
    }

    /// <summary>
    /// Filters Windows System event log text to Magic Trackpad 2 / AmtPtp records only
    /// (matching full supported Apple vendor/product pairs or dedicated driver providers)
    /// and projects only validated structured diagnostic fields, omitting arbitrary free-text
    /// descriptions, unrelated system records, and account/machine identifiers.
    /// </summary>
    public static class SystemEventLogSanitizer
    {
        public const string DefaultEmptyMessage = "No relevant System event log entries collected.";
        public const string NoMatchingEventsMessage = "No relevant Magic Trackpad 2 System event log entries found.";
        private const int MaxExportedEvents = 25;
        private const int MaxTotalChars = 128 * 1024;

        private static readonly string[] DedicatedTrackpadProviders =
        {
            "AmtPtpHidFilter",
            "AmtPtpDeviceUsbUm"
        };

        private static readonly HashSet<string> AllowedDiagnosticServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AmtPtpHidFilter",
            "AmtPtpDeviceUsbUm",
            "WUDFRd",
            "HidUsb",
            "HidBth",
            "mshidkmdf",
            "mouhid",
            "usbccgp"
        };

        private static readonly string[] StatusMessagePrefixes =
        {
            "No relevant ",
            "No recent ",
            "Windows System event log is only available",
            "Failed to start wevtutil.exe",
            "Timed out reading Windows System event log",
            "Unable to query Windows System event log:",
            "Event log query returned no entries:"
        };

        // Matches full supported Apple Magic Trackpad 2 vendor/product pairs only:
        // - USB: VID_05AC with PID_0265 (Lightning) or PID_0324 (USB-C)
        // - Bluetooth: VID&0001004C / VID&0002004C / VID_004C with PID 0265 or 0324
        private static readonly Regex SupportedAppleVidPidRegex = new Regex(
            @"(?:VID_05AC&PID_(?:0265|0324)|VID&000[12]004C_PID&(?:0265|0324)|VID_004C&PID_(?:0265|0324))(?![0-9A-Fa-f])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        internal static bool ContainsSupportedHardwareId(string text) =>
            SupportedAppleVidPidRegex.IsMatch(text);

        private static readonly Regex SupportedAppleDeviceTokenRegex = new Regex(
            @"\b(?:USB|HID|BTHENUM|BTH|BTHLE|BTHLEDEVICE)(?:\\|#)[^\s""'\[\]()<>,;]*(?:VID_05AC&PID_(?:0265|0324)|VID&000[12]004C_PID&(?:0265|0324)|VID_004C&PID_(?:0265|0324))(?![0-9A-Fa-f])(?:[^\s""'\[\]()<>,;]+|<REDACTED>)*",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex DedicatedProviderWordRegex = new Regex(
            @"\b(?:AmtPtpHidFilter|AmtPtpDeviceUsbUm)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex EventHeaderRegex = new Regex(
            @"^\s*Event\[\d+\]\s*:",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SafeSourceRegex = new Regex(
            @"^[A-Za-z0-9._ -]{1,128}$",
            RegexOptions.Compiled);

        private static readonly Regex SafeDateRegex = new Regex(
            @"^[0-9T:\-\.Z\+ /]{4,64}$",
            RegexOptions.Compiled);

        private static readonly Regex SafeEventIdRegex = new Regex(
            @"^\d{1,10}$",
            RegexOptions.Compiled);

        private static readonly Regex SafeLevelRegex = new Regex(
            @"^[A-Za-z0-9 ]{1,32}$",
            RegexOptions.Compiled);

        private static readonly Regex SafeCodeRegex = new Regex(
            @"^(?:0x[0-9A-Fa-f]{1,16}|\d{1,10})$",
            RegexOptions.Compiled);

        private static readonly Regex SafeDriverNameRegex = new Regex(
            @"^(?:oem\d+\.inf|AmtPtpDevice(?:_AMD64|_ARM64)?\.inf|input\.inf|hidbth\.inf)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private sealed class ParsedEventRecord
        {
            public string Source { get; set; } = "";
            public string Date { get; set; } = "";
            public string EventId { get; set; } = "";
            public string Level { get; set; } = "";
            public string DriverName { get; set; } = "";
            public string Service { get; set; } = "";
            public string Problem { get; set; } = "";
            public string ProblemStatus { get; set; } = "";
            public string Status { get; set; } = "";
            public bool MentionsDedicatedProvider { get; set; }
            public List<string> Devices { get; } = new List<string>();
        }

        public static string Sanitize(string? rawEvents)
        {
            if (string.IsNullOrWhiteSpace(rawEvents))
                return DefaultEmptyMessage;

            string trimmed = rawEvents.Trim();
            if (IsKnownStatusMessage(trimmed))
                return DiagnosticRedactor.Redact(trimmed);

            string[] lines = trimmed.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            if (TryParseStructuredRecords(lines, out List<ParsedEventRecord> records))
            {
                return FormatRelevantRecords(records);
            }

            // Fallback for unstructured text: never echo arbitrary free-text lines.
            // Project only matched Apple Magic Trackpad 2 device tokens (redacted) or dedicated driver providers.
            List<string> projected = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line))
                    continue;

                foreach (string device in ExtractSupportedAppleDevices(line))
                {
                    string projectedLine = $"Device: {device}";
                    if (seen.Add(projectedLine))
                        projected.Add(projectedLine);
                }

                foreach (Match providerMatch in DedicatedProviderWordRegex.Matches(line))
                {
                    string projectedLine = $"Provider: {providerMatch.Value}";
                    if (seen.Add(projectedLine))
                        projected.Add(projectedLine);
                }
            }

            if (projected.Count == 0)
                return NoMatchingEventsMessage;

            return string.Join(Environment.NewLine, projected);
        }

        private static bool IsKnownStatusMessage(string text)
        {
            if (text.Contains('\n'))
                return false;

            foreach (string prefix in StatusMessagePrefixes)
            {
                if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static bool TryParseStructuredRecords(string[] lines, out List<ParsedEventRecord> records)
        {
            records = new List<ParsedEventRecord>();

            bool hasEventHeaders = lines.Any(l => EventHeaderRegex.IsMatch(l));
            bool hasFieldHeaders = lines.Any(l =>
                TryMatchField(l, "Source", out _) ||
                TryMatchField(l, "Provider", out _) ||
                TryMatchField(l, "Log Name", out _) ||
                TryMatchField(l, "Event ID", out _));

            if (!hasEventHeaders && !hasFieldHeaders)
                return false;

            ParsedEventRecord? current = null;
            bool inDescription = false;
            bool prevLineBlank = true;

            foreach (string rawLine in lines)
            {
                string trimmed = rawLine.Trim();

                if (EventHeaderRegex.IsMatch(rawLine))
                {
                    if (current != null)
                        records.Add(current);
                    current = new ParsedEventRecord();
                    inDescription = false;
                    prevLineBlank = false;
                    continue;
                }

                if (!hasEventHeaders && prevLineBlank &&
                    (TryMatchField(rawLine, "Log Name", out _) ||
                     TryMatchField(rawLine, "Source", out _) ||
                     TryMatchField(rawLine, "Provider", out _)))
                {
                    if (current != null)
                        records.Add(current);
                    current = new ParsedEventRecord();
                    inDescription = false;
                }

                if (string.IsNullOrEmpty(trimmed))
                {
                    prevLineBlank = true;
                    continue;
                }

                prevLineBlank = false;
                current ??= new ParsedEventRecord();

                if (!inDescription)
                {
                    if (TryMatchField(rawLine, "Source", out string source) ||
                        TryMatchField(rawLine, "Provider", out source))
                    {
                        if (SafeSourceRegex.IsMatch(source))
                            current.Source = source;
                        continue;
                    }

                    if (TryMatchField(rawLine, "Date", out string date) ||
                        TryMatchField(rawLine, "TimeCreated", out date))
                    {
                        if (SafeDateRegex.IsMatch(date))
                            current.Date = date;
                        continue;
                    }

                    if (TryMatchField(rawLine, "Event ID", out string eventId) ||
                        TryMatchField(rawLine, "Id", out eventId))
                    {
                        if (SafeEventIdRegex.IsMatch(eventId))
                            current.EventId = eventId;
                        continue;
                    }

                    if (TryMatchField(rawLine, "Level", out string level))
                    {
                        if (SafeLevelRegex.IsMatch(level))
                            current.Level = level;
                        continue;
                    }

                    if (TryMatchField(rawLine, "Device", out string device))
                    {
                        CollectStructuredSignals(current, device);
                        continue;
                    }

                    if (TryCaptureSafeDiagnosticField(current, rawLine))
                        continue;

                    if (TryMatchField(rawLine, "Description", out string inlineDescription) ||
                        TryMatchField(rawLine, "Message", out inlineDescription))
                    {
                        inDescription = true;
                        if (!string.IsNullOrWhiteSpace(inlineDescription))
                            CollectStructuredSignals(current, inlineDescription);
                        continue;
                    }

                    // All other header fields (Log Name, Task, Opcode, Keyword, User,
                    // User Name, UserId, Account Name, Computer, etc.) are intentionally omitted.
                    continue;
                }

                // Inside Description: extract only structured diagnostic signals (supported Apple
                // device IDs, dedicated driver provider references, and safe allowlisted status/driver fields).
                // Arbitrary free-text description prose is intentionally never retained.
                TryCaptureSafeDiagnosticField(current, trimmed);
                CollectStructuredSignals(current, trimmed);
            }

            if (current != null)
                records.Add(current);

            return records.Count > 0;
        }

        private static bool TryCaptureSafeDiagnosticField(ParsedEventRecord record, string line)
        {
            if (TryMatchField(line, "Driver Name", out string driverName))
            {
                if (string.IsNullOrEmpty(record.DriverName) && SafeDriverNameRegex.IsMatch(driverName))
                    record.DriverName = driverName;
                return true;
            }

            if (TryMatchField(line, "Service", out string service))
            {
                if (string.IsNullOrEmpty(record.Service) && AllowedDiagnosticServices.Contains(service))
                    record.Service = service;
                return true;
            }

            if (TryMatchField(line, "Problem Status", out string problemStatus))
            {
                if (string.IsNullOrEmpty(record.ProblemStatus) && SafeCodeRegex.IsMatch(problemStatus))
                    record.ProblemStatus = problemStatus;
                return true;
            }

            if (TryMatchField(line, "Problem", out string problem))
            {
                if (string.IsNullOrEmpty(record.Problem) && SafeCodeRegex.IsMatch(problem))
                    record.Problem = problem;
                return true;
            }

            if (TryMatchField(line, "Status", out string status))
            {
                if (string.IsNullOrEmpty(record.Status) && SafeCodeRegex.IsMatch(status))
                    record.Status = status;
                return true;
            }

            return false;
        }

        private static void CollectStructuredSignals(ParsedEventRecord record, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;

            foreach (string device in ExtractSupportedAppleDevices(text))
            {
                if (!record.Devices.Contains(device, StringComparer.OrdinalIgnoreCase))
                    record.Devices.Add(device);
            }

            if (DedicatedProviderWordRegex.IsMatch(text))
                record.MentionsDedicatedProvider = true;
        }

        private static IEnumerable<string> ExtractSupportedAppleDevices(string text)
        {
            bool foundFullToken = false;
            foreach (Match match in SupportedAppleDeviceTokenRegex.Matches(text))
            {
                string token = match.Value.TrimEnd('.', ':', ';', ',');
                if (string.IsNullOrEmpty(token))
                    continue;

                foundFullToken = true;
                yield return DiagnosticRedactor.Redact(token);
            }

            if (!foundFullToken)
            {
                foreach (Match match in SupportedAppleVidPidRegex.Matches(text))
                {
                    yield return match.Value;
                }
            }
        }

        private static string FormatRelevantRecords(List<ParsedEventRecord> records)
        {
            StringBuilder output = new StringBuilder();
            int exportedCount = 0;

            foreach (ParsedEventRecord record in records)
            {
                if (!IsRelevantRecord(record))
                    continue;

                if (exportedCount >= MaxExportedEvents)
                    break;

                StringBuilder entry = new StringBuilder();
                entry.AppendLine($"Event[{exportedCount}]:");
                if (!string.IsNullOrWhiteSpace(record.Source))
                    entry.AppendLine($"  Source: {DiagnosticRedactor.Redact(record.Source)}");
                if (!string.IsNullOrWhiteSpace(record.Date))
                    entry.AppendLine($"  Date: {record.Date}");
                if (!string.IsNullOrWhiteSpace(record.EventId))
                    entry.AppendLine($"  Event ID: {record.EventId}");
                if (!string.IsNullOrWhiteSpace(record.Level))
                    entry.AppendLine($"  Level: {record.Level}");
                foreach (string device in record.Devices)
                    entry.AppendLine($"  Device: {device}");
                if (!string.IsNullOrWhiteSpace(record.DriverName))
                    entry.AppendLine($"  Driver Name: {record.DriverName}");
                if (!string.IsNullOrWhiteSpace(record.Service))
                    entry.AppendLine($"  Service: {record.Service}");
                if (!string.IsNullOrWhiteSpace(record.Problem))
                    entry.AppendLine($"  Problem: {record.Problem}");
                if (!string.IsNullOrWhiteSpace(record.ProblemStatus))
                    entry.AppendLine($"  Problem Status: {record.ProblemStatus}");
                if (!string.IsNullOrWhiteSpace(record.Status))
                    entry.AppendLine($"  Status: {record.Status}");

                if (output.Length + entry.Length > MaxTotalChars)
                    break;

                if (output.Length > 0)
                    output.AppendLine();
                output.Append(entry.ToString().TrimEnd());
                exportedCount++;
            }

            return exportedCount == 0
                ? NoMatchingEventsMessage
                : output.ToString();
        }

        private static bool IsRelevantRecord(ParsedEventRecord record)
        {
            if (IsDedicatedTrackpadProvider(record.Source))
                return true;

            if (IsDedicatedTrackpadProvider(record.Service))
                return true;

            if (record.MentionsDedicatedProvider)
                return true;

            return record.Devices.Count > 0;
        }

        private static bool IsDedicatedTrackpadProvider(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;

            foreach (string provider in DedicatedTrackpadProviders)
            {
                if (string.Equals(name, provider, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static bool TryMatchField(string rawLine, string fieldName, out string value)
        {
            string trimmed = rawLine.TrimStart();
            if (trimmed.StartsWith(fieldName, StringComparison.OrdinalIgnoreCase))
            {
                int colonIndex = fieldName.Length;
                if (colonIndex < trimmed.Length && trimmed[colonIndex] == ':')
                {
                    value = trimmed.Substring(colonIndex + 1).Trim();
                    return true;
                }
            }

            value = "";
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
            return CollectAsync(
                lastProbe,
                devices,
                recoveryLog,
                DiagnosticsCollectionDependencies.Default,
                cancellationToken);
        }

        public static Task<DiagnosticsBundle> CollectAsync(
            BatteryProbeResult? lastProbe,
            IReadOnlyList<PnpDeviceInfo>? devices,
            string? recoveryLog,
            DiagnosticsCollectionDependencies? dependencies,
            CancellationToken cancellationToken = default)
        {
            DiagnosticsCollectionDependencies deps = dependencies ?? DiagnosticsCollectionDependencies.Default;

            return Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                List<DiagnosticsCollectionWarning> warnings = new List<DiagnosticsCollectionWarning>();

                BatteryProbeResult? probe = lastProbe;
                if (probe == null)
                {
                    try
                    {
                        probe = deps.ProbeConnectionAsync != null
                            ? await deps.ProbeConnectionAsync(cancellationToken)
                            : await TrackpadDeviceProbe.ProbeConnectionAsync(cancellationToken);
                    }
                    catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
                    {
                        warnings.Add(CreateWarning("ConnectionProbe", ex));
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();

                IReadOnlyList<PnpDeviceInfo> pnpDevices = devices ?? Array.Empty<PnpDeviceInfo>();
                if (devices == null)
                {
                    try
                    {
                        pnpDevices = deps.EnumerateDevicesAsync != null
                            ? await deps.EnumerateDevicesAsync(cancellationToken)
                            : await PnpDeviceService.EnumerateTrackpadDevicesAsync(cancellationToken);
                    }
                    catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
                    {
                        warnings.Add(CreateWarning("PnpDevices", ex));
                        pnpDevices = Array.Empty<PnpDeviceInfo>();
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();

                DriverSettingsSnapshot settings;
                try
                {
                    settings = deps.LoadSettingsSnapshot != null
                        ? deps.LoadSettingsSnapshot()
                        : SettingsService.LoadDiagnosticSnapshot();
                }
                catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
                {
                    warnings.Add(CreateWarning("SettingsSnapshot", ex));
                    settings = new DriverSettingsSnapshot();
                }

                cancellationToken.ThrowIfCancellationRequested();

                string systemEvents;
                try
                {
                    systemEvents = deps.CollectSystemEvents != null
                        ? deps.CollectSystemEvents(cancellationToken)
                        : CollectRelevantSystemEvents(warnings, cancellationToken);
                }
                catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
                {
                    DiagnosticsCollectionWarning warning = CreateWarning("SystemEvents", ex);
                    warnings.Add(warning);
                    systemEvents = $"Unable to query Windows System event log: {warning.Message}";
                }

                cancellationToken.ThrowIfCancellationRequested();

                string setupApi;
                try
                {
                    setupApi = deps.ExtractSetupApiLog != null
                        ? deps.ExtractSetupApiLog()
                        : SetupApiLogExtractor.ExtractFromFile(SetupApiLogExtractor.DefaultSetupApiLogPath, warnings.Add);
                }
                catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
                {
                    DiagnosticsCollectionWarning warning = CreateWarning("SetupApiLog", ex);
                    warnings.Add(warning);
                    setupApi = $"Unable to read setupapi.dev.log: {warning.Message}";
                }

                cancellationToken.ThrowIfCancellationRequested();

                string osVersion;
                try
                {
                    osVersion = deps.GetOsVersion != null
                        ? deps.GetOsVersion()
                        : GetSanitizedOsVersion(warnings);
                }
                catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
                {
                    warnings.Add(CreateWarning("OsVersion", ex));
                    osVersion = RuntimeInformation.OSDescription;
                }

                DateTime collectedAtUtc = deps.UtcNow != null ? deps.UtcNow() : DateTime.UtcNow;

                return new DiagnosticsBundle
                {
                    CollectedAtUtc = collectedAtUtc,
                    OsVersion = osVersion,
                    Architecture = $"OS={RuntimeInformation.OSArchitecture}, Process={RuntimeInformation.ProcessArchitecture}",
                    ControlPanelVersion = GetControlPanelVersion(),
                    ConnectionProbe = probe,
                    Devices = pnpDevices,
                    Settings = settings,
                    SystemEventsExcerpt = systemEvents,
                    SetupApiExcerpt = setupApi,
                    RecoveryLog = DiagnosticRedactor.Redact(recoveryLog),
                    Warnings = warnings
                };
            }, cancellationToken);
        }

        private static bool IsCallerCancellation(Exception ex, CancellationToken cancellationToken) =>
            ex is OperationCanceledException && cancellationToken.IsCancellationRequested;

        private static DiagnosticsCollectionWarning CreateWarning(string component, Exception ex)
        {
            return new DiagnosticsCollectionWarning
            {
                Component = component,
                ErrorCode = ex.GetType().Name,
                Message = DiagnosticRedactor.Redact(ex.Message)
            };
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
                "Effective: ButtonDisabled={0}, FeedbackClick=0x{1:X6}, FeedbackRelease=0x{2:X6}, StopPressure={3}, StopSize={4}, IgnoreButtonFinger={5}, IgnoreNearFingers={6}, PalmRejection={7}, InvertMovement={8}, AllowNonAdminAccess={9}, ThreeFingerDrag={10}, ThreeFingerDragReleaseDelayMs={11}",
                eff.ButtonDisabled,
                eff.FeedbackClick,
                eff.FeedbackRelease,
                eff.StopPressure,
                eff.StopSize,
                eff.IgnoreButtonFinger,
                eff.IgnoreNearFingers,
                eff.PalmRejection,
                eff.InvertMovement,
                eff.AllowNonAdminAccess,
                eff.ThreeFingerDrag,
                eff.ThreeFingerDragReleaseDelayMs));

            if (!string.IsNullOrWhiteSpace(bundle.RecoveryLog))
            {
                sb.AppendLine();
                sb.AppendLine("--- Recent Recovery Log ---");
                sb.AppendLine(bundle.RecoveryLog.TrimEnd());
            }

            if (bundle.Warnings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"--- Collection Warnings ({bundle.Warnings.Count}) ---");
                foreach (DiagnosticsCollectionWarning warning in bundle.Warnings)
                {
                    sb.AppendLine($"* [{warning.Component}] ({warning.ErrorCode}): {DiagnosticRedactor.Redact(warning.Message)}");
                }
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
                        bundle.Settings.Effective.AllowNonAdminAccess,
                        bundle.Settings.Effective.ThreeFingerDrag,
                        bundle.Settings.Effective.ThreeFingerDragReleaseDelayMs
                    }
                }, JsonOptions);
                WriteTextEntry(archive, "settings.json", settingsJson);

                WriteTextEntry(
                    archive,
                    "system-events.txt",
                    SystemEventLogSanitizer.Sanitize(bundle.SystemEventsExcerpt));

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
                }),
                Warnings = bundle.Warnings.Select(w => new
                {
                    w.Component,
                    w.ErrorCode,
                    Message = DiagnosticRedactor.Redact(w.Message)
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

        private static string GetSanitizedOsVersion(ICollection<DiagnosticsCollectionWarning>? warnings)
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
                catch (Exception ex)
                {
                    warnings?.Add(CreateWarning("OsVersion", ex));
                }
            }

            return RuntimeInformation.OSDescription;
        }

        private static string CollectRelevantSystemEvents(
            ICollection<DiagnosticsCollectionWarning>? warnings,
            CancellationToken cancellationToken)
        {
            if (!OperatingSystem.IsWindows())
                return "Windows System event log is only available on Windows.";

            const string xpath =
                "*[System[Provider[@Name='Microsoft-Windows-Kernel-PnP' or @Name='BTHUSB' or @Name='HidBth' or @Name='Microsoft-Windows-DriverFrameworks-UserMode' or @Name='AmtPtpHidFilter' or @Name='AmtPtpDeviceUsbUm']]]";

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = "wevtutil.exe",
                    Arguments = $"qe System /c:100 /rd:true /f:text /q:\"{xpath}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                };

                using Process? process = Process.Start(psi);
                if (process == null)
                {
                    const string startError = "Failed to start wevtutil.exe.";
                    warnings?.Add(new DiagnosticsCollectionWarning
                    {
                        Component = "SystemEvents",
                        ErrorCode = "ProcessStartFailed",
                        Message = startError
                    });
                    return startError;
                }

                Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
                Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

                if (!process.WaitForExit(5000))
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (Exception killEx)
                    {
                        warnings?.Add(new DiagnosticsCollectionWarning
                        {
                            Component = "SystemEvents",
                            ErrorCode = killEx.GetType().Name,
                            Message = DiagnosticRedactor.Redact($"Failed to terminate timed-out wevtutil.exe: {killEx.Message}")
                        });
                    }

                    const string timeoutMessage = "Timed out reading Windows System event log.";
                    warnings?.Add(new DiagnosticsCollectionWarning
                    {
                        Component = "SystemEvents",
                        ErrorCode = "Timeout",
                        Message = timeoutMessage
                    });
                    return timeoutMessage;
                }

                string stdout = stdoutTask.GetAwaiter().GetResult();
                string stderr = stderrTask.GetAwaiter().GetResult();

                if (string.IsNullOrWhiteSpace(stdout))
                {
                    return string.IsNullOrWhiteSpace(stderr)
                        ? "No recent matching System event log entries found."
                        : DiagnosticRedactor.Redact($"Event log query returned no entries: {stderr.Trim()}");
                }

                return SystemEventLogSanitizer.Sanitize(stdout);
            }
            catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
            {
                string redacted = DiagnosticRedactor.Redact($"Unable to query Windows System event log: {ex.Message}");
                warnings?.Add(new DiagnosticsCollectionWarning
                {
                    Component = "SystemEvents",
                    ErrorCode = ex.GetType().Name,
                    Message = redacted
                });
                return redacted;
            }
        }
    }
}
