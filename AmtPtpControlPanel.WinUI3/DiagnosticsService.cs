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
    public sealed class PrecisionTouchPadDiagnostics
    {
        public string Status { get; init; } = "NotCollected";
        public Dictionary<string, int?> Values { get; init; } = new Dictionary<string, int?>();
    }

    public sealed class DiagnosticsBundle
    {
        public DateTime CollectedAtUtc { get; init; } = DateTime.UtcNow;
        public string OsVersion { get; init; } = "";
        public string Architecture { get; init; } = "";
        public string ControlPanelVersion { get; init; } = "";
        public bool IsProcessElevated { get; init; }
        public string SecureBootState { get; init; } = "NotCollected";
        public string TestSigningState { get; init; } = "NotCollected";
        public PrecisionTouchPadDiagnostics PrecisionTouchPad { get; init; } = new PrecisionTouchPadDiagnostics();
        public DriverStoreScanResult ConflictingDrivers { get; init; } = new DriverStoreScanResult();
        public BatteryProbeResult? ConnectionProbe { get; init; }
        public IReadOnlyList<PnpDeviceInfo> Devices { get; init; } = Array.Empty<PnpDeviceInfo>();
        public DriverSettingsSnapshot Settings { get; init; } = new DriverSettingsSnapshot();
        public string SystemEventsExcerpt { get; init; } = "";
        public string SetupApiExcerpt { get; init; } = "";
        public string RecoveryLog { get; init; } = "";
    }

    /// <summary>
    /// Redacts user-identifying paths (including profile names with spaces and valid
    /// punctuation such as apostrophes, commas, and parentheses), usernames (including
    /// 1-2 character usernames at safe boundaries), machine names, Bluetooth MAC addresses,
    /// device-specific PnP instance suffixes, and personalized Bluetooth device names
    /// from diagnostic text.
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

        private static readonly Regex BluetoothDeviceMacRegex = new Regex(
            @"(?<prefix>\bBluetoothDevice_)[0-9A-Fa-f]{12}(?![0-9A-Fa-f])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ColonMacAddressRegex = new Regex(
            @"(?<![0-9A-Fa-f:])(?:[0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}(?![0-9A-Fa-f:])",
            RegexOptions.Compiled);

        private static readonly Regex HyphenMacAddressRegex = new Regex(
            @"(?<![0-9A-Fa-f-])(?:[0-9A-Fa-f]{2}-){5}[0-9A-Fa-f]{2}(?![0-9A-Fa-f-])",
            RegexOptions.Compiled);

        private static readonly Regex WindowsSidRegex = new Regex(
            @"\bS-1-\d+(?:-\d+){2,}\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex AccountFieldValueRegex = new Regex(
            @"(?<prefix>\b(?:User(?:\s+Name)?|UserId|Account(?:\s+Name|\s+Domain)?|Logon\s+Account|Security\s+ID)\s*:\s*)(?!<REDACTED>)[^\r\n]+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Common 2-letter English and technical words that should not be blindly replaced
        // as bare prose tokens when the local username happens to be 2 characters long.
        private static readonly HashSet<string> ShortUserNameProseStopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "am", "an", "as", "at", "be", "bt", "by", "do", "ex", "go",
            "he", "id", "if", "in", "io", "is", "it", "me", "mi", "my",
            "na", "no", "nt", "of", "ok", "on", "or", "os", "pm", "so",
            "to", "ui", "up", "us", "we"
        };

        private static readonly HashSet<string> KnownGenericDeviceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Apple Magic Trackpad",
            "Apple Magic Trackpad 2",
            "Apple Magic Trackpad (USB-C)",
            "Magic Trackpad",
            "Magic Trackpad 2",
            "Magic Trackpad (USB-C)",
            "Magic Trackpad 2 Precision Touchpad",
            "Apple USB Precision Touchpad Device",
            "Apple USB Precision Touchpad Device (User-mode)",
            "Apple Multi-touch Trackpad HID Filter",
            "Apple Multi-touch Auxiliary Services",
            "Apple Precision Touchpad",
            "HID-compliant touch pad",
            "HID-compliant touchpad",
            "HID-compliant mouse",
            "HID-compliant device",
            "HID-compliant vendor-defined device",
            "USB Input Device",
            "USB Composite Device",
            "Bluetooth HID Device",
            "Microsoft Bluetooth Enumerator"
        };

        private static readonly Regex EnglishPossessiveTrackpadRegex = new Regex(
            @"^.+?(?:'s|’s|s'|s’)\s+(?<product>(?:Apple\s+)?Magic\s+Trackpad(?:\s+2)?(?:\s*\(USB-C\))?)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CjkPossessiveTrackpadRegex = new Regex(
            @"^.+?[的の]\s*(?<product>(?:Apple\s+)?Magic\s+Trackpad(?:\s+2)?(?:\s*\(USB-C\))?|妙控板(?:\s*2)?)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SuffixPossessiveTrackpadRegex = new Regex(
            @"^(?<product>(?:Apple\s+)?Magic\s+Trackpad(?:\s+2)?(?:\s*\(USB-C\))?)\s+(?:de|von|di|du|of)\s+.+$",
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
            text = BluetoothDeviceMacRegex.Replace(text, "${prefix}<REDACTED_MAC>");
            text = ColonMacAddressRegex.Replace(text, "<REDACTED_MAC>");
            text = HyphenMacAddressRegex.Replace(text, "<REDACTED_MAC>");
            text = WindowsSidRegex.Replace(text, "<REDACTED_SID>");
            text = AccountFieldValueRegex.Replace(text, "${prefix}<REDACTED>");

            string? effectiveUser = userName ?? SafeGetUserName();
            if (!string.IsNullOrWhiteSpace(effectiveUser))
            {
                string trimmedUser = effectiveUser.Trim();
                if (trimmedUser.Length >= 3)
                {
                    text = Regex.Replace(
                        text,
                        $@"(?<![A-Za-z0-9_]){Regex.Escape(trimmedUser)}(?![A-Za-z0-9_])",
                        "<REDACTED>",
                        RegexOptions.IgnoreCase);
                }
                else if (trimmedUser.Length >= 1)
                {
                    text = RedactShortUserName(text, trimmedUser);
                }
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

        /// <summary>
        /// Redacts personalized Bluetooth or PnP device friendly names (e.g. "Alice's Magic Trackpad",
        /// "李华的 Magic Trackpad", or custom user names) while preserving known generic hardware product names.
        /// </summary>
        public static string RedactDeviceFriendlyName(string? friendlyName, string? userName = null, string? machineName = null)
        {
            if (string.IsNullOrWhiteSpace(friendlyName))
                return "";

            string trimmed = friendlyName.Trim();
            if (trimmed.Equals("<REDACTED_DEVICE_NAME>", StringComparison.Ordinal))
                return trimmed;

            if (KnownGenericDeviceNames.Contains(trimmed))
                return Redact(trimmed, userName, machineName);

            Match enMatch = EnglishPossessiveTrackpadRegex.Match(trimmed);
            if (enMatch.Success)
                return $"<REDACTED>'s {enMatch.Groups["product"].Value.Trim()}";

            Match cjkMatch = CjkPossessiveTrackpadRegex.Match(trimmed);
            if (cjkMatch.Success)
                return $"<REDACTED>'s {cjkMatch.Groups["product"].Value.Trim()}";

            Match suffixMatch = SuffixPossessiveTrackpadRegex.Match(trimmed);
            if (suffixMatch.Success)
                return $"<REDACTED>'s {suffixMatch.Groups["product"].Value.Trim()}";

            return "<REDACTED_DEVICE_NAME>";
        }

        private static string RedactShortUserName(string text, string shortUser)
        {
            string escaped = Regex.Escape(shortUser);

            // 1. Directory path segments: \u\ or /u/ or trailing \u / /u in a filesystem path.
            text = Regex.Replace(
                text,
                $@"(?<prefix>[\\/]){escaped}(?=[\\/])",
                "${prefix}<REDACTED>",
                RegexOptions.IgnoreCase);

            text = Regex.Replace(
                text,
                $@"(?<prefix>(?:[A-Za-z]:|[\\/][^\\/\s""'\[\]()<>]+)[\\/]){escaped}(?=[\s""'\]\),;]|$)",
                "${prefix}<REDACTED>",
                RegexOptions.IgnoreCase);

            // 2. Domain\User format (excluding known PnP bus prefixes).
            text = Regex.Replace(
                text,
                $@"(?<prefix>(?<![A-Za-z0-9_:\\])(?!USB\\|HID\\|BTHENUM\\|BTH\\|BTHLE\\|BTHLEDEVICE\\|SWD\\|PCI\\|ACPI\\|USBSTOR\\|UMB\\|ROOT\\)[A-Za-z0-9._-]{{2,}}\\){escaped}(?![A-Za-z0-9_])",
                "${prefix}<REDACTED>",
                RegexOptions.IgnoreCase);

            // 3. Key=Value account fields (e.g. user=Li, owner=a).
            text = Regex.Replace(
                text,
                $@"(?<prefix>\b(?:user(?:name)?|account|owner)\s*=\s*){escaped}(?![A-Za-z0-9_])",
                "${prefix}<REDACTED>",
                RegexOptions.IgnoreCase);

            // 4. UPN / email local part (e.g. a@contoso.com).
            text = Regex.Replace(
                text,
                $@"(?<![A-Za-z0-9._-]){escaped}(?=@[A-Za-z0-9.-]+)",
                "<REDACTED>",
                RegexOptions.IgnoreCase);

            // 5. Possessive form (e.g. a's, Li's).
            text = Regex.Replace(
                text,
                $@"(?<![A-Za-z0-9_]){escaped}(?=(?:'s|’s)\b)",
                "<REDACTED>",
                RegexOptions.IgnoreCase);

            // 6. Explicitly delimited standalone token: (u), [u], {u}, "u", 'u'.
            text = Regex.Replace(
                text,
                $@"(?<=[\(\[\{{""']){escaped}(?=[\)\]}}""'])",
                "<REDACTED>",
                RegexOptions.IgnoreCase);

            // 7. Standalone 2-character token outside technical/hex identifiers and English stopwords.
            if (shortUser.Length == 2 && !ShortUserNameProseStopWords.Contains(shortUser))
            {
                text = Regex.Replace(
                    text,
                    $@"(?<![A-Za-z0-9_\\/-]){escaped}(?![A-Za-z0-9_\\/-])",
                    "<REDACTED>",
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

        private static readonly HashSet<string> KnownConflictingDriverServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "MagicUtilities",
            "MagicTrackpad",
            "MagicMouse",
            "MagicKeyboard",
            "TrackpadPlusPlus",
            "TrackpadPP",
            "PowerPlan7",
            "AppleTrackpad",
            "AppleBtTrackpad",
            "AppleMtp",
            "AmtPtpDevice"
        };

        private static readonly HashSet<string> AllowedDiagnosticServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AmtPtpHidFilter",
            "AmtPtpDeviceUsbUm",
            "AmtPtpDevice",
            "WUDFRd",
            "HidUsb",
            "HidBth",
            "HidClass",
            "mshidkmdf",
            "mshidumdf",
            "mouhid",
            "mouclass",
            "kbdhid",
            "kbdclass",
            "usbccgp",
            "BTHUSB",
            "BthEnum",
            "Wdf01000",
            "MagicUtilities",
            "MagicTrackpad",
            "MagicMouse",
            "MagicKeyboard",
            "TrackpadPlusPlus",
            "TrackpadPP",
            "PowerPlan7",
            "AppleTrackpad",
            "AppleBtTrackpad",
            "AppleMtp"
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
            @"^(?:oem\d+\.inf|AmtPtpDevice(?:_AMD64|_ARM64)?\.inf|input\.inf|hidbth\.inf|msmouse\.inf|bth\.inf|usb\.inf|magicutilities[^\\/\s""']{0,32}\.inf|trackpad[^\\/\s""']{0,32}\.inf|apple[^\\/\s""']{0,32}\.inf)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SafeInfFileNameRegex = new Regex(
            @"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\.inf$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SafeServiceIdentifierRegex = new Regex(
            @"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$",
            RegexOptions.Compiled);

        private sealed class ParsedEventRecord
        {
            public string Source { get; set; } = "";
            public string Date { get; set; } = "";
            public string EventId { get; set; } = "";
            public string Level { get; set; } = "";
            public string DriverName { get; set; } = "";
            public string CandidateDriverName { get; set; } = "";
            public string Service { get; set; } = "";
            public string CandidateService { get; set; } = "";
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
                if (string.IsNullOrEmpty(record.DriverName))
                {
                    if (SafeDriverNameRegex.IsMatch(driverName))
                        record.DriverName = driverName;
                    else if (string.IsNullOrEmpty(record.CandidateDriverName) && SafeInfFileNameRegex.IsMatch(driverName))
                        record.CandidateDriverName = driverName;
                }
                return true;
            }

            if (TryMatchField(line, "Service", out string service))
            {
                if (string.IsNullOrEmpty(record.Service))
                {
                    if (AllowedDiagnosticServices.Contains(service))
                        record.Service = service;
                    else if (string.IsNullOrEmpty(record.CandidateService) && SafeServiceIdentifierRegex.IsMatch(service))
                        record.CandidateService = service;
                }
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

                string effectiveDriverName = !string.IsNullOrWhiteSpace(record.DriverName)
                    ? record.DriverName
                    : (record.Devices.Count > 0 ? record.CandidateDriverName : "");
                if (!string.IsNullOrWhiteSpace(effectiveDriverName))
                    entry.AppendLine($"  Driver Name: {DiagnosticRedactor.Redact(effectiveDriverName)}");

                string effectiveService = !string.IsNullOrWhiteSpace(record.Service)
                    ? record.Service
                    : (record.Devices.Count > 0 ? record.CandidateService : "");
                if (!string.IsNullOrWhiteSpace(effectiveService))
                    entry.AppendLine($"  Service: {DiagnosticRedactor.Redact(effectiveService)}");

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
            if (IsDedicatedTrackpadProvider(record.Source) || IsKnownConflictingDriver(record.Source))
                return true;

            if (IsDedicatedTrackpadProvider(record.Service) || IsKnownConflictingDriver(record.Service))
                return true;

            if (record.MentionsDedicatedProvider)
                return true;

            return record.Devices.Count > 0;
        }

        private static bool IsKnownConflictingDriver(string? name) =>
            !string.IsNullOrWhiteSpace(name) && KnownConflictingDriverServices.Contains(name);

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

    /// <summary>
    /// Read-only system environment collector for Precision TouchPad settings,
    /// UEFI Secure Boot state, and Windows Code Integrity Test Signing state.
    /// </summary>
    public static class SystemEnvironmentDiagnostics
    {
        public const string PrecisionTouchPadKeyPath = @"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad";
        public const string SecureBootStateKeyPath = @"SYSTEM\CurrentControlSet\Control\SecureBoot\State";
        public const string SecureBootValueName = "UEFISecureBootEnabled";

        public static readonly IReadOnlyList<string> PrecisionTouchPadAllowlistedKeys = new[]
        {
            "AAPThreshold",
            "Enable",
            "Enabled",
            "LeaveOnWithMouse",
            "PanEnabled",
            "RightClickZoneEnabled",
            "ScrollDirection",
            "TapAndDrag",
            "TapsEnabled",
            "TwoFingerTapEnabled",
            "ThreeFingerSlideEnabled",
            "ThreeFingerTapEnabled",
            "FourFingerSlideEnabled",
            "FourFingerTapEnabled",
            "ZoomEnabled"
        };

        private const int SystemCodeIntegrityInformationClass = 0x67;
        private const uint CodeIntegrityOptionTestSign = 0x00000002;
        private const int StatusSuccess = 0;
        private const int StatusAccessDenied = unchecked((int)0xC0000022);

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_CODEINTEGRITY_INFORMATION
        {
            public uint Length;
            public uint CodeIntegrityOptions;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQuerySystemInformation(
            int systemInformationClass,
            ref SYSTEM_CODEINTEGRITY_INFORMATION systemInformation,
            uint systemInformationLength,
            out uint returnLength);

        public static PrecisionTouchPadDiagnostics ReadPrecisionTouchPadSettings()
        {
            if (!OperatingSystem.IsWindows())
            {
                return new PrecisionTouchPadDiagnostics
                {
                    Status = "Unavailable (NonWindows)"
                };
            }

            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PrecisionTouchPadKeyPath, writable: false);
                if (key == null)
                {
                    return new PrecisionTouchPadDiagnostics
                    {
                        Status = "NotConfigured"
                    };
                }

                Dictionary<string, int?> values = new Dictionary<string, int?>(StringComparer.Ordinal);
                foreach (string name in PrecisionTouchPadAllowlistedKeys)
                {
                    object? raw = key.GetValue(name);
                    if (raw == null)
                        continue;

                    if (TryConvertToInt(raw, out int intVal))
                        values[name] = intVal;
                    else
                        values[name] = null;
                }

                return new PrecisionTouchPadDiagnostics
                {
                    Status = values.Count > 0 ? "Configured" : "NotConfigured",
                    Values = values
                };
            }
            catch (UnauthorizedAccessException)
            {
                return new PrecisionTouchPadDiagnostics
                {
                    Status = "Unavailable (AccessDenied)"
                };
            }
            catch (System.Security.SecurityException)
            {
                return new PrecisionTouchPadDiagnostics
                {
                    Status = "Unavailable (AccessDenied)"
                };
            }
            catch
            {
                return new PrecisionTouchPadDiagnostics
                {
                    Status = "Unavailable"
                };
            }
        }

        internal static PrecisionTouchPadDiagnostics ReadPrecisionTouchPadSettings(ISettingsRegistry registry)
        {
            try
            {
                using ISettingsRegistryKey? key = registry.OpenSubKey(PrecisionTouchPadKeyPath, writable: false);
                if (key == null)
                {
                    return new PrecisionTouchPadDiagnostics
                    {
                        Status = "NotConfigured"
                    };
                }

                Dictionary<string, int?> values = new Dictionary<string, int?>(StringComparer.Ordinal);
                foreach (string name in PrecisionTouchPadAllowlistedKeys)
                {
                    object? raw = key.GetValue(name);
                    if (raw == null)
                        continue;

                    if (TryConvertToInt(raw, out int intVal))
                        values[name] = intVal;
                    else
                        values[name] = null;
                }

                return new PrecisionTouchPadDiagnostics
                {
                    Status = values.Count > 0 ? "Configured" : "NotConfigured",
                    Values = values
                };
            }
            catch (UnauthorizedAccessException)
            {
                return new PrecisionTouchPadDiagnostics
                {
                    Status = "Unavailable (AccessDenied)"
                };
            }
            catch (System.Security.SecurityException)
            {
                return new PrecisionTouchPadDiagnostics
                {
                    Status = "Unavailable (AccessDenied)"
                };
            }
            catch
            {
                return new PrecisionTouchPadDiagnostics
                {
                    Status = "Unavailable"
                };
            }
        }

        public static string ReadSecureBootState()
        {
            if (!OperatingSystem.IsWindows())
                return "Unavailable (NonWindows)";

            try
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(SecureBootStateKeyPath, writable: false);
                if (key == null)
                    return "NotConfigured";

                return InterpretSecureBootRegistryValue(key.GetValue(SecureBootValueName));
            }
            catch (UnauthorizedAccessException)
            {
                return "Unavailable (AccessDenied)";
            }
            catch (System.Security.SecurityException)
            {
                return "Unavailable (AccessDenied)";
            }
            catch
            {
                return "Unavailable";
            }
        }

        internal static string ReadSecureBootState(ISettingsRegistry registry)
        {
            try
            {
                using ISettingsRegistryKey? key = registry.OpenSubKey(SecureBootStateKeyPath, writable: false);
                if (key == null)
                    return "NotConfigured";

                return InterpretSecureBootRegistryValue(key.GetValue(SecureBootValueName));
            }
            catch (UnauthorizedAccessException)
            {
                return "Unavailable (AccessDenied)";
            }
            catch (System.Security.SecurityException)
            {
                return "Unavailable (AccessDenied)";
            }
            catch
            {
                return "Unavailable";
            }
        }

        public static string InterpretSecureBootRegistryValue(object? value)
        {
            if (value == null)
                return "NotConfigured";

            if (TryConvertToInt(value, out int intVal))
            {
                return intVal switch
                {
                    1 => "Enabled",
                    0 => "Disabled",
                    _ => $"Unknown ({intVal})"
                };
            }

            return "Unknown";
        }

        public static string ReadTestSigningState()
        {
            if (!OperatingSystem.IsWindows())
                return "Unavailable (NonWindows)";

            try
            {
                SYSTEM_CODEINTEGRITY_INFORMATION info = new SYSTEM_CODEINTEGRITY_INFORMATION
                {
                    Length = (uint)Marshal.SizeOf<SYSTEM_CODEINTEGRITY_INFORMATION>()
                };

                int status = NtQuerySystemInformation(
                    SystemCodeIntegrityInformationClass,
                    ref info,
                    info.Length,
                    out _);

                return InterpretCodeIntegrityOptions(status, info.CodeIntegrityOptions);
            }
            catch (UnauthorizedAccessException)
            {
                return "Unavailable (AccessDenied)";
            }
            catch
            {
                return "Unavailable";
            }
        }

        public static string InterpretCodeIntegrityOptions(int ntStatus, uint codeIntegrityOptions)
        {
            if (ntStatus == StatusSuccess)
                return (codeIntegrityOptions & CodeIntegrityOptionTestSign) != 0 ? "Enabled" : "Disabled";

            if (ntStatus == StatusAccessDenied)
                return "Unavailable (AccessDenied)";

            return $"Unavailable (NTSTATUS 0x{(uint)ntStatus:X8})";
        }

        private static bool TryConvertToInt(object raw, out int value)
        {
            switch (raw)
            {
                case int i:
                    value = i;
                    return true;
                case uint u when u <= int.MaxValue:
                    value = (int)u;
                    return true;
                case long l when l >= int.MinValue && l <= int.MaxValue:
                    value = (int)l;
                    return true;
                default:
                    value = 0;
                    return false;
            }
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
                IReadOnlyList<PnpDeviceInfo> pnpDevices = devices ?? await PnpDeviceService.EnumerateDiagnosticTrackpadDevicesAsync(cancellationToken);
                DriverSettingsSnapshot settings = SettingsService.LoadDiagnosticSnapshot();
                PrecisionTouchPadDiagnostics ptpSettings = SystemEnvironmentDiagnostics.ReadPrecisionTouchPadSettings();
                bool isElevated = ElevationHelper.IsRunningAsAdministrator();
                string secureBoot = SystemEnvironmentDiagnostics.ReadSecureBootState();
                string testSigning = SystemEnvironmentDiagnostics.ReadTestSigningState();
                DriverStoreScanResult conflictingDrivers = ConflictingDriverStoreScanner.Scan(cancellationToken);
                string systemEvents = CollectRelevantSystemEvents(cancellationToken);
                string setupApi = SetupApiLogExtractor.ExtractFromFile();

                return new DiagnosticsBundle
                {
                    CollectedAtUtc = DateTime.UtcNow,
                    OsVersion = GetSanitizedOsVersion(),
                    Architecture = $"OS={RuntimeInformation.OSArchitecture}, Process={RuntimeInformation.ProcessArchitecture}",
                    ControlPanelVersion = GetControlPanelVersion(),
                    IsProcessElevated = isElevated,
                    SecureBootState = secureBoot,
                    TestSigningState = testSigning,
                    PrecisionTouchPad = ptpSettings,
                    ConflictingDrivers = conflictingDrivers,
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
            sb.AppendLine($"Process Elevated (Admin): {bundle.IsProcessElevated}");
            sb.AppendLine($"UEFI Secure Boot: {bundle.SecureBootState}");
            sb.AppendLine($"Test Signing: {bundle.TestSigningState}");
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
                    string roleSuffix = !string.IsNullOrWhiteSpace(dev.DiagnosticRole) &&
                                        !dev.DiagnosticRole.Equals("Primary", StringComparison.OrdinalIgnoreCase)
                        ? $" ({dev.DiagnosticRole})"
                        : "";
                    string redactedFriendlyName = DiagnosticRedactor.RedactDeviceFriendlyName(dev.FriendlyName);
                    sb.AppendLine($"* [{dev.Transport}]{roleSuffix} {redactedFriendlyName}");
                    sb.AppendLine($"  Instance ID: {DiagnosticRedactor.Redact(dev.InstanceId)}");
                    if (!string.IsNullOrWhiteSpace(dev.ParentInstanceId))
                        sb.AppendLine($"  Parent Instance ID: {DiagnosticRedactor.Redact(dev.ParentInstanceId)}");
                    sb.AppendLine($"  Status: {dev.StatusSummary} | Problem: {dev.ProblemDescription}");
                    sb.AppendLine($"  Service: {(string.IsNullOrEmpty(dev.Service) ? "(none)" : dev.Service)} | Driver: {(string.IsNullOrEmpty(dev.DriverVersion) ? "(unknown)" : dev.DriverVersion)} ({(string.IsNullOrEmpty(dev.DriverProvider) ? "unknown provider" : dev.DriverProvider)})");
                    if (!string.IsNullOrEmpty(dev.DriverInfPath))
                        sb.AppendLine($"  INF: {dev.DriverInfPath}");
                    if (dev.LowerFilters.Count > 0)
                        sb.AppendLine($"  LowerFilters: {string.Join(", ", dev.LowerFilters.Select(f => DiagnosticRedactor.Redact(f)))}");
                    if (dev.UpperFilters.Count > 0)
                        sb.AppendLine($"  UpperFilters: {string.Join(", ", dev.UpperFilters.Select(f => DiagnosticRedactor.Redact(f)))}");
                }
            }
            sb.AppendLine();

            sb.AppendLine("--- DriverStore Related / Conflicting OEM INFs ---");
            sb.AppendLine($"Scan Status: {bundle.ConflictingDrivers.Status}");
            if (bundle.ConflictingDrivers.Drivers.Count == 0)
            {
                sb.AppendLine("None matched.");
            }
            else
            {
                foreach (DriverStoreDriverInfo drv in bundle.ConflictingDrivers.Drivers)
                {
                    string orig = string.IsNullOrWhiteSpace(drv.OriginalName) ? "" : $" ({drv.OriginalName})";
                    string signer = string.IsNullOrWhiteSpace(drv.SignerName) ? "unknown signer" : drv.SignerName;
                    sb.AppendLine($"* [{drv.MatchCategory}] {drv.PublishedName}{orig} | Provider: {drv.Provider} | Version: {drv.DriverVersion} | Signer: {signer}");
                }
            }
            sb.AppendLine();

            sb.AppendLine("--- Windows Precision TouchPad Settings (HKCU) ---");
            sb.AppendLine($"Status: {bundle.PrecisionTouchPad.Status}");
            if (bundle.PrecisionTouchPad.Values.Count > 0)
            {
                string formattedValues = string.Join(
                    ", ",
                    bundle.PrecisionTouchPad.Values
                        .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                        .Select(kv => $"{kv.Key}={(kv.Value.HasValue ? kv.Value.Value.ToString(CultureInfo.InvariantCulture) : "non-int")}"));
                sb.AppendLine($"Values: {formattedValues}");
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

                WriteTextEntry(archive, "environment.json", FormatEnvironmentJson(bundle));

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

        public static string FormatEnvironmentJson(DiagnosticsBundle bundle)
        {
            return JsonSerializer.Serialize(new
            {
                bundle.CollectedAtUtc,
                OsVersion = DiagnosticRedactor.Redact(bundle.OsVersion),
                bundle.Architecture,
                bundle.ControlPanelVersion,
                bundle.IsProcessElevated,
                bundle.SecureBootState,
                bundle.TestSigningState,
                PrecisionTouchPad = new
                {
                    bundle.PrecisionTouchPad.Status,
                    bundle.PrecisionTouchPad.Values
                },
                ConflictingDrivers = new
                {
                    bundle.ConflictingDrivers.Status,
                    Drivers = bundle.ConflictingDrivers.Drivers.Select(d => new
                    {
                        d.PublishedName,
                        d.OriginalName,
                        Provider = DiagnosticRedactor.Redact(d.Provider),
                        DriverVersion = DiagnosticRedactor.Redact(d.DriverVersion),
                        SignerName = DiagnosticRedactor.Redact(d.SignerName),
                        d.MatchCategory
                    }).ToArray()
                }
            }, JsonOptions);
        }

        public static string FormatDevicesJson(DiagnosticsBundle bundle)
        {
            return JsonSerializer.Serialize(new
            {
                bundle.CollectedAtUtc,
                OsVersion = DiagnosticRedactor.Redact(bundle.OsVersion),
                bundle.Architecture,
                bundle.ControlPanelVersion,
                bundle.IsProcessElevated,
                bundle.SecureBootState,
                bundle.TestSigningState,
                PrecisionTouchPad = new
                {
                    bundle.PrecisionTouchPad.Status,
                    bundle.PrecisionTouchPad.Values
                },
                ConflictingDrivers = new
                {
                    bundle.ConflictingDrivers.Status,
                    Drivers = bundle.ConflictingDrivers.Drivers.Select(d => new
                    {
                        d.PublishedName,
                        d.OriginalName,
                        Provider = DiagnosticRedactor.Redact(d.Provider),
                        DriverVersion = DiagnosticRedactor.Redact(d.DriverVersion),
                        SignerName = DiagnosticRedactor.Redact(d.SignerName),
                        d.MatchCategory
                    }).ToArray()
                },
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
                    ParentInstanceId = DiagnosticRedactor.Redact(d.ParentInstanceId),
                    FriendlyName = DiagnosticRedactor.RedactDeviceFriendlyName(d.FriendlyName),
                    d.Transport,
                    d.DiagnosticRole,
                    d.Service,
                    d.DriverVersion,
                    d.DriverProvider,
                    DriverInfPath = DiagnosticRedactor.Redact(d.DriverInfPath),
                    LowerFilters = d.LowerFilters.Select(f => DiagnosticRedactor.Redact(f)).ToArray(),
                    UpperFilters = d.UpperFilters.Select(f => DiagnosticRedactor.Redact(f)).ToArray(),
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
                    Arguments = $"qe System /c:100 /rd:true /f:text /q:\"{xpath}\"",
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
