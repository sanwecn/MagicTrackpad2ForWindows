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
using System.Xml;
using System.Xml.Linq;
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

            if (TryParseXmlRecords(trimmed, out List<ParsedEventRecord> xmlRecords))
            {
                return FormatRelevantRecords(xmlRecords);
            }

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

                string deviceScanLine = line.Contains("&amp;", StringComparison.OrdinalIgnoreCase)
                    ? line.Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase)
                    : line;

                foreach (string device in ExtractSupportedAppleDevices(deviceScanLine))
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

        private static bool TryParseXmlRecords(string text, out List<ParsedEventRecord> records)
        {
            records = new List<ParsedEventRecord>();

            string candidate = text.TrimStart('\uFEFF').TrimStart();
            if (!candidate.StartsWith("<", StringComparison.Ordinal))
                return false;

            XmlReaderSettings settings = new XmlReaderSettings
            {
                ConformanceLevel = ConformanceLevel.Fragment,
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                IgnoreWhitespace = true
            };

            try
            {
                using StringReader stringReader = new StringReader(candidate);
                using XmlReader reader = XmlReader.Create(stringReader, settings);

                reader.MoveToContent();
                while (!reader.EOF)
                {
                    if (reader.NodeType == XmlNodeType.Element &&
                        string.Equals(reader.LocalName, "Event", StringComparison.Ordinal))
                    {
                        if (XNode.ReadFrom(reader) is XElement eventElement)
                        {
                            records.Add(ParseXmlEventElement(eventElement));
                        }
                    }
                    else
                    {
                        reader.Read();
                    }
                }
            }
            catch (XmlException)
            {
                records.Clear();
                return false;
            }
            catch (InvalidOperationException)
            {
                records.Clear();
                return false;
            }

            return records.Count > 0;
        }

        private static ParsedEventRecord ParseXmlEventElement(XElement eventElement)
        {
            ParsedEventRecord record = new ParsedEventRecord();

            XElement? systemElement = eventElement.Elements()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "System", StringComparison.Ordinal));
            if (systemElement != null)
            {
                XElement? providerElement = systemElement.Elements()
                    .FirstOrDefault(e => string.Equals(e.Name.LocalName, "Provider", StringComparison.Ordinal));
                string? source = providerElement?.Attribute("Name")?.Value.Trim();
                if (!string.IsNullOrEmpty(source) && SafeSourceRegex.IsMatch(source))
                    record.Source = source;

                XElement? timeCreatedElement = systemElement.Elements()
                    .FirstOrDefault(e => string.Equals(e.Name.LocalName, "TimeCreated", StringComparison.Ordinal));
                string? date = timeCreatedElement?.Attribute("SystemTime")?.Value.Trim();
                if (!string.IsNullOrEmpty(date) && SafeDateRegex.IsMatch(date))
                    record.Date = date;

                XElement? eventIdElement = systemElement.Elements()
                    .FirstOrDefault(e => string.Equals(e.Name.LocalName, "EventID", StringComparison.Ordinal));
                string? eventId = eventIdElement?.Value.Trim();
                if (!string.IsNullOrEmpty(eventId) && SafeEventIdRegex.IsMatch(eventId))
                    record.EventId = eventId;

                XElement? levelElement = systemElement.Elements()
                    .FirstOrDefault(e => string.Equals(e.Name.LocalName, "Level", StringComparison.Ordinal));
                string? rawLevel = levelElement?.Value.Trim();
                if (!string.IsNullOrEmpty(rawLevel))
                {
                    string normalizedLevel = NormalizeXmlLevel(rawLevel);
                    if (SafeLevelRegex.IsMatch(normalizedLevel))
                        record.Level = normalizedLevel;
                }
            }

            // Intentionally ignore <Computer>, <Security UserID="...">, <RenderingInfo>, and any free-text sections.
            foreach (XElement eventDataElement in eventElement.Elements()
                .Where(e => string.Equals(e.Name.LocalName, "EventData", StringComparison.Ordinal)))
            {
                foreach (XElement dataElement in eventDataElement.Elements()
                    .Where(e => string.Equals(e.Name.LocalName, "Data", StringComparison.Ordinal)))
                {
                    string value = dataElement.Value.Trim();
                    if (string.IsNullOrEmpty(value))
                        continue;

                    CollectStructuredSignals(record, value);

                    string? name = dataElement.Attribute("Name")?.Value.Trim();
                    if (string.IsNullOrEmpty(name))
                        continue;

                    if (string.Equals(name, "DriverName", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "Driver Name", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.IsNullOrEmpty(record.DriverName) && SafeDriverNameRegex.IsMatch(value))
                            record.DriverName = value;
                    }
                    else if (string.Equals(name, "ServiceName", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(name, "Service", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.IsNullOrEmpty(record.Service) && AllowedDiagnosticServices.Contains(value))
                            record.Service = value;
                    }
                    else if (string.Equals(name, "ProblemStatus", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(name, "Problem Status", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.IsNullOrEmpty(record.ProblemStatus) && SafeCodeRegex.IsMatch(value))
                            record.ProblemStatus = value;
                    }
                    else if (string.Equals(name, "Problem", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.IsNullOrEmpty(record.Problem) && SafeCodeRegex.IsMatch(value))
                            record.Problem = value;
                    }
                    else if (string.Equals(name, "Status", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.IsNullOrEmpty(record.Status) && SafeCodeRegex.IsMatch(value))
                            record.Status = value;
                    }
                }
            }

            return record;
        }

        private static string NormalizeXmlLevel(string rawLevel) => rawLevel switch
        {
            "0" => "LogAlways",
            "1" => "Critical",
            "2" => "Error",
            "3" => "Warning",
            "4" => "Information",
            "5" => "Verbose",
            _ => rawLevel
        };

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
                "*[System[Provider[@Name='Microsoft-Windows-Kernel-PnP' or @Name='BTHUSB' or @Name='HidBth' or @Name='Microsoft-Windows-DriverFrameworks-UserMode' or @Name='AmtPtpHidFilter' or @Name='AmtPtpDeviceUsbUm']]]";

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = "wevtutil.exe",
                    Arguments = $"qe System /c:100 /rd:true /f:xml /q:\"{xpath}\"",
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

                return SystemEventLogSanitizer.Sanitize(stdout);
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
