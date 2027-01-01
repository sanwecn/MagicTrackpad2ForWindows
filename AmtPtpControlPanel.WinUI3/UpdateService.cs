using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace AmtPtpControlPanel.WinUI3
{
    /// <summary>
    /// Minimal SemVer representation supporting tags like "v2.2", "v2.3.1",
    /// "2.3.1.0", and prerelease builds such as "0.0.0-dev".
    /// </summary>
    public readonly struct SemVer : IComparable<SemVer>, IEquatable<SemVer>
    {
        public int Major { get; }
        public int Minor { get; }
        public int Patch { get; }
        public int Revision { get; }
        public string? PreRelease { get; }

        public SemVer(int major, int minor, int patch, int revision = 0, string? preRelease = null)
        {
            Major = major;
            Minor = minor;
            Patch = patch;
            Revision = revision;
            PreRelease = string.IsNullOrWhiteSpace(preRelease) ? null : preRelease.Trim();
        }

        public bool IsDevBuild =>
            Major == 0 &&
            Minor == 0 &&
            Patch == 0 &&
            Revision == 0 &&
            string.Equals(PreRelease, "dev", StringComparison.OrdinalIgnoreCase);

        public static bool TryParse(string? input, out SemVer result)
        {
            result = default;
            if (string.IsNullOrWhiteSpace(input))
                return false;

            string text = input.Trim();
            if (text.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                text = text.Substring(1);

            // Strip +buildmetadata if present.
            int plusIndex = text.IndexOf('+');
            if (plusIndex >= 0)
            {
                string buildMeta = text.Substring(plusIndex + 1);
                if (string.IsNullOrWhiteSpace(buildMeta))
                    return false;

                text = text.Substring(0, plusIndex);
            }

            string? preRelease = null;
            int dashIndex = text.IndexOf('-');
            if (dashIndex >= 0)
            {
                preRelease = text.Substring(dashIndex + 1);
                text = text.Substring(0, dashIndex);
                if (!IsValidPreRelease(preRelease))
                    return false;
            }

            string[] parts = text.Split('.');
            if (parts.Length < 2 || parts.Length > 4)
                return false;

            if (!TryParseNonNegativeInt(parts[0], out int major) ||
                !TryParseNonNegativeInt(parts[1], out int minor))
                return false;

            int patch = 0;
            if (parts.Length >= 3 && !TryParseNonNegativeInt(parts[2], out patch))
                return false;

            int revision = 0;
            if (parts.Length == 4 && !TryParseNonNegativeInt(parts[3], out revision))
                return false;

            result = new SemVer(major, minor, patch, revision, preRelease);
            return true;
        }

        private static bool TryParseNonNegativeInt(string part, out int value)
        {
            return int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= 0;
        }

        private static bool IsValidPreRelease(string preRelease)
        {
            if (string.IsNullOrEmpty(preRelease))
                return false;

            string[] identifiers = preRelease.Split('.');
            foreach (string id in identifiers)
            {
                if (string.IsNullOrEmpty(id))
                    return false;

                foreach (char ch in id)
                {
                    bool isAsciiLetterOrDigit =
                        (ch >= '0' && ch <= '9') ||
                        (ch >= 'A' && ch <= 'Z') ||
                        (ch >= 'a' && ch <= 'z') ||
                        ch == '-';

                    if (!isAsciiLetterOrDigit)
                        return false;
                }
            }

            return true;
        }

        public int CompareTo(SemVer other)
        {
            int c = Major.CompareTo(other.Major);
            if (c != 0) return c;

            c = Minor.CompareTo(other.Minor);
            if (c != 0) return c;

            c = Patch.CompareTo(other.Patch);
            if (c != 0) return c;

            c = Revision.CompareTo(other.Revision);
            if (c != 0) return c;

            bool thisHasPre = !string.IsNullOrEmpty(PreRelease);
            bool otherHasPre = !string.IsNullOrEmpty(other.PreRelease);

            if (!thisHasPre && !otherHasPre) return 0;
            if (!thisHasPre) return 1;
            if (!otherHasPre) return -1;

            string[] a = PreRelease!.Split('.');
            string[] b = other.PreRelease!.Split('.');
            int count = Math.Min(a.Length, b.Length);

            for (int i = 0; i < count; i++)
            {
                bool aNum = TryParseNonNegativeInt(a[i], out int aVal);
                bool bNum = TryParseNonNegativeInt(b[i], out int bVal);

                if (aNum && bNum)
                {
                    c = aVal.CompareTo(bVal);
                    if (c != 0) return c;
                }
                else if (aNum != bNum)
                {
                    // SemVer 2.0.0: numeric identifiers have lower precedence than non-numeric.
                    return aNum ? -1 : 1;
                }
                else
                {
                    c = string.CompareOrdinal(a[i], b[i]);
                    if (c != 0) return c;
                }
            }

            return a.Length.CompareTo(b.Length);
        }

        public bool Equals(SemVer other) => CompareTo(other) == 0;

        public override bool Equals(object? obj) => obj is SemVer other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(Major, Minor, Patch, Revision, PreRelease?.ToLowerInvariant());

        public static bool operator >(SemVer left, SemVer right) => left.CompareTo(right) > 0;
        public static bool operator <(SemVer left, SemVer right) => left.CompareTo(right) < 0;
        public static bool operator >=(SemVer left, SemVer right) => left.CompareTo(right) >= 0;
        public static bool operator <=(SemVer left, SemVer right) => left.CompareTo(right) <= 0;
        public static bool operator ==(SemVer left, SemVer right) => left.Equals(right);
        public static bool operator !=(SemVer left, SemVer right) => !left.Equals(right);

        public override string ToString()
        {
            string core = Revision > 0
                ? $"{Major}.{Minor}.{Patch}.{Revision}"
                : $"{Major}.{Minor}.{Patch}";

            return string.IsNullOrEmpty(PreRelease) ? core : $"{core}-{PreRelease}";
        }
    }

    public interface IUpdatePreferences
    {
        bool CheckUpdatesOnStartup { get; set; }
        string? DismissedUpdateTag { get; set; }
    }

    /// <summary>
    /// Stores update checker preferences under HKCU\Software\AmtPtpControlPanel,
    /// next to the UI language and Live view settings.
    /// </summary>
    public sealed class RegistryUpdatePreferences : IUpdatePreferences
    {
        private const string RegistryPath = @"Software\AmtPtpControlPanel";
        private const string CheckOnStartupValueName = "CheckUpdatesOnStartup";
        private const string DismissedTagValueName = "DismissedUpdateTag";

        public bool CheckUpdatesOnStartup
        {
            get => ReadInt(CheckOnStartupValueName, 0) != 0;
            set => WriteInt(CheckOnStartupValueName, value ? 1 : 0);
        }

        public string? DismissedUpdateTag
        {
            get => ReadString(DismissedTagValueName);
            set => WriteString(DismissedTagValueName, value ?? string.Empty);
        }

        private static int ReadInt(string name, int fallback)
        {
            if (!OperatingSystem.IsWindows())
                return fallback;

            try
            {
                using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(RegistryPath))
                {
                    if (key?.GetValue(name) is int value)
                        return value;
                }
            }
            catch
            {
            }

            return fallback;
        }

        private static void WriteInt(string name, int value)
        {
            if (!OperatingSystem.IsWindows())
                return;

            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryPath, true))
                {
                    key.SetValue(name, value, RegistryValueKind.DWord);
                }
            }
            catch
            {
                // Best-effort preference persistence.
            }
        }

        private static string? ReadString(string name)
        {
            if (!OperatingSystem.IsWindows())
                return null;

            try
            {
                using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(RegistryPath))
                {
                    string? value = key?.GetValue(name) as string;
                    return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                }
            }
            catch
            {
                return null;
            }
        }

        private static void WriteString(string name, string value)
        {
            if (!OperatingSystem.IsWindows())
                return;

            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryPath, true))
                {
                    key.SetValue(name, value, RegistryValueKind.String);
                }
            }
            catch
            {
                // Best-effort preference persistence.
            }
        }
    }

    /// <summary>
    /// Identifies the GitHub repository (owner/repo) whose Releases feed is checked
    /// for updates and whose release links are accepted for a build.
    /// </summary>
    public sealed class UpdateChannel : IEquatable<UpdateChannel>
    {
        public const string DefaultRepositoryOwner = "sanwecn";
        public const string DefaultRepositoryName = "MagicTrackpad2ForWindows";
        public const string DefaultRepositorySlug = DefaultRepositoryOwner + "/" + DefaultRepositoryName;
        public const string MetadataKey = "UpdateChannelRepository";

        public static UpdateChannel Default { get; } =
            new UpdateChannel(DefaultRepositoryOwner, DefaultRepositoryName);

        public string Owner { get; }
        public string Repository { get; }
        public string RepositorySlug { get; }
        public string RepositoryUrl { get; }
        public string LatestReleaseApiUrl { get; }
        public string ReleasesUrl { get; }

        private readonly string _expectedReleasesPath;
        private readonly string _expectedReleasePathPrefix;

        public UpdateChannel(string owner, string repository)
        {
            if (!IsValidSlugSegment(owner))
                throw new ArgumentException("Invalid GitHub repository owner.", nameof(owner));

            if (!IsValidSlugSegment(repository))
                throw new ArgumentException("Invalid GitHub repository name.", nameof(repository));

            Owner = owner.Trim();
            Repository = repository.Trim();
            RepositorySlug = $"{Owner}/{Repository}";
            RepositoryUrl = $"https://github.com/{Owner}/{Repository}";
            LatestReleaseApiUrl = $"https://api.github.com/repos/{Owner}/{Repository}/releases/latest";
            ReleasesUrl = $"{RepositoryUrl}/releases";
            _expectedReleasesPath = $"/{Owner}/{Repository}/releases";
            _expectedReleasePathPrefix = _expectedReleasesPath + "/";
        }

        public static bool TryParse(string? repositorySlug, out UpdateChannel? channel)
        {
            channel = null;
            if (string.IsNullOrWhiteSpace(repositorySlug))
                return false;

            string[] parts = repositorySlug.Trim().Split('/');
            if (parts.Length != 2)
                return false;

            string owner = parts[0].Trim();
            string repo = parts[1].Trim();
            if (!IsValidSlugSegment(owner) || !IsValidSlugSegment(repo))
                return false;

            channel = new UpdateChannel(owner, repo);
            return true;
        }

        public bool IsSafeReleaseUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return false;

            string trimmed = url.Trim();
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
                return false;

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
                return false;

            if (!uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo))
                return false;

            string unescapedUrl = Uri.UnescapeDataString(trimmed);
            if (unescapedUrl.Contains("..", StringComparison.Ordinal) || unescapedUrl.Contains('\\'))
                return false;

            string path = uri.AbsolutePath;
            if (string.Equals(path, _expectedReleasesPath, StringComparison.OrdinalIgnoreCase))
                return true;

            if (!path.StartsWith(_expectedReleasePathPrefix, StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }

        private static bool IsValidSlugSegment(string? segment)
        {
            if (string.IsNullOrWhiteSpace(segment))
                return false;

            string trimmed = segment.Trim();
            if (trimmed == "." || trimmed == ".." || trimmed.Contains("..", StringComparison.Ordinal))
                return false;

            foreach (char ch in trimmed)
            {
                bool valid =
                    (ch >= '0' && ch <= '9') ||
                    (ch >= 'A' && ch <= 'Z') ||
                    (ch >= 'a' && ch <= 'z') ||
                    ch == '-' ||
                    ch == '_' ||
                    ch == '.';

                if (!valid)
                    return false;
            }

            return true;
        }

        public bool Equals(UpdateChannel? other)
        {
            if (other is null)
                return false;

            return string.Equals(Owner, other.Owner, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(Repository, other.Repository, StringComparison.OrdinalIgnoreCase);
        }

        public override bool Equals(object? obj) => obj is UpdateChannel other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(Owner.ToLowerInvariant(), Repository.ToLowerInvariant());

        public override string ToString() => RepositorySlug;
    }

    public sealed class ReleaseInfo
    {
        public string TagName { get; }
        public SemVer Version { get; }
        public string HtmlUrl { get; }

        public ReleaseInfo(string tagName, SemVer version, string htmlUrl)
        {
            TagName = tagName;
            Version = version;
            HtmlUrl = htmlUrl;
        }
    }

    public enum UpdateCheckStatus
    {
        UpToDate,
        UpdateAvailable,
        Dismissed,
        DevBuildSkipped,
        UnknownCurrentVersion,
        NoPublishedRelease,
        RateLimited,
        NetworkError,
        ParseError
    }

    public sealed class UpdateCheckResult
    {
        public UpdateCheckStatus Status { get; }
        public string CurrentVersion { get; }
        public UpdateChannel Channel { get; }
        public ReleaseInfo? LatestRelease { get; }
        public int? HttpStatusCode { get; }
        public string? ErrorMessage { get; }

        public UpdateCheckResult(
            UpdateCheckStatus status,
            string currentVersion,
            UpdateChannel? channel = null,
            ReleaseInfo? latestRelease = null,
            int? httpStatusCode = null,
            string? errorMessage = null)
        {
            Status = status;
            CurrentVersion = currentVersion;
            Channel = channel ?? UpdateChannel.Default;
            LatestRelease = latestRelease;
            HttpStatusCode = httpStatusCode;
            ErrorMessage = errorMessage;
        }
    }

    /// <summary>
    /// Resolves embedded Control Panel version, installed AmtPtpDevice driver version,
    /// and checks GitHub Releases for newer versions on the build's explicit release channel.
    /// </summary>
    public sealed class UpdateService
    {
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

        private static readonly HttpClient SharedHttpClient = new HttpClient
        {
            Timeout = DefaultTimeout
        };

        private readonly HttpClient _httpClient;
        private readonly IUpdatePreferences _preferences;
        private readonly string _currentVersion;
        private readonly UpdateChannel _channel;

        public UpdateService(
            HttpClient? httpClient = null,
            IUpdatePreferences? preferences = null,
            string? currentVersionOverride = null,
            UpdateChannel? channel = null)
        {
            _httpClient = httpClient ?? SharedHttpClient;
            _preferences = preferences ?? new RegistryUpdatePreferences();
            _currentVersion = string.IsNullOrWhiteSpace(currentVersionOverride)
                ? GetAppVersion()
                : NormalizeVersionString(currentVersionOverride);
            _channel = channel ?? GetBuildChannel();
        }

        public string CurrentVersion => _currentVersion;

        public UpdateChannel Channel => _channel;

        public string LatestReleaseApiUrl => _channel.LatestReleaseApiUrl;

        public bool CheckUpdatesOnStartup
        {
            get => _preferences.CheckUpdatesOnStartup;
            set => _preferences.CheckUpdatesOnStartup = value;
        }

        public string? DismissedUpdateTag => _preferences.DismissedUpdateTag;

        public void DismissUpdate(string? tagName)
        {
            if (string.IsNullOrWhiteSpace(tagName))
                return;

            _preferences.DismissedUpdateTag = tagName.Trim();
        }

        public bool IsSafeReleaseUrl(string? url) => _channel.IsSafeReleaseUrl(url);

        public static UpdateChannel GetBuildChannel(Assembly? assembly = null)
        {
            Assembly target = assembly ?? typeof(UpdateService).Assembly;

            foreach (AssemblyMetadataAttribute attr in target.GetCustomAttributes<AssemblyMetadataAttribute>())
            {
                if (string.Equals(attr.Key, UpdateChannel.MetadataKey, StringComparison.OrdinalIgnoreCase) &&
                    UpdateChannel.TryParse(attr.Value, out UpdateChannel? parsed) &&
                    parsed != null)
                {
                    return parsed;
                }
            }

            return UpdateChannel.Default;
        }

        public static string GetAppVersion(Assembly? assembly = null)
        {
            Assembly target = assembly ?? typeof(UpdateService).Assembly;

            string? infoVersion = target
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;

            if (!string.IsNullOrWhiteSpace(infoVersion))
                return NormalizeVersionString(infoVersion);

            Version? asmVersion = target.GetName().Version;
            if (asmVersion != null)
                return asmVersion.ToString();

            return "0.0.0-dev";
        }

        public static string NormalizeVersionString(string version)
        {
            string trimmed = version.Trim();
            int plusIndex = trimmed.IndexOf('+');
            if (plusIndex >= 0)
                trimmed = trimmed.Substring(0, plusIndex);

            return string.IsNullOrWhiteSpace(trimmed) ? "0.0.0-dev" : trimmed;
        }

        public async Task<UpdateCheckResult> CheckForUpdatesAsync(
            bool isStartupCheck,
            CancellationToken cancellationToken = default)
        {
            if (!SemVer.TryParse(_currentVersion, out SemVer currentSemVer))
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.UnknownCurrentVersion,
                    _currentVersion,
                    channel: _channel,
                    errorMessage: $"Current version '{_currentVersion}' could not be parsed.");
            }

            // Skip background update alerts for local 0.0.0-dev builds unless the user
            // explicitly clicks "Check for updates".
            if (isStartupCheck && currentSemVer.IsDevBuild)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.DevBuildSkipped,
                    _currentVersion,
                    channel: _channel);
            }

            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, _channel.LatestReleaseApiUrl);
            request.Headers.TryAddWithoutValidation("User-Agent", $"AmtPtpControlPanel/{_currentVersion}");
            request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(DefaultTimeout);

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.NetworkError,
                    _currentVersion,
                    channel: _channel,
                    errorMessage: ex.Message);
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.Forbidden ||
                    (int)response.StatusCode == 429)
                {
                    return new UpdateCheckResult(
                        UpdateCheckStatus.RateLimited,
                        _currentVersion,
                        channel: _channel,
                        httpStatusCode: (int)response.StatusCode,
                        errorMessage: response.ReasonPhrase);
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return new UpdateCheckResult(
                        UpdateCheckStatus.NoPublishedRelease,
                        _currentVersion,
                        channel: _channel,
                        httpStatusCode: (int)response.StatusCode,
                        errorMessage: $"No published release is available on {_channel.RepositorySlug}.");
                }

                if (!response.IsSuccessStatusCode)
                {
                    return new UpdateCheckResult(
                        UpdateCheckStatus.NetworkError,
                        _currentVersion,
                        channel: _channel,
                        httpStatusCode: (int)response.StatusCode,
                        errorMessage: response.ReasonPhrase);
                }

                string json;
                try
                {
                    json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return new UpdateCheckResult(
                        UpdateCheckStatus.NetworkError,
                        _currentVersion,
                        channel: _channel,
                        errorMessage: ex.Message);
                }

                if (!TryParseReleaseJson(json, _channel, out ReleaseInfo? latest) || latest == null)
                {
                    return new UpdateCheckResult(
                        UpdateCheckStatus.ParseError,
                        _currentVersion,
                        channel: _channel,
                        errorMessage: "Release payload is missing a valid tag_name or html_url.");
                }

                bool isNewer = latest.Version > currentSemVer;
                if (!isNewer)
                {
                    return new UpdateCheckResult(
                        UpdateCheckStatus.UpToDate,
                        _currentVersion,
                        channel: _channel,
                        latestRelease: latest);
                }

                if (isStartupCheck && IsTagDismissed(latest.TagName))
                {
                    return new UpdateCheckResult(
                        UpdateCheckStatus.Dismissed,
                        _currentVersion,
                        channel: _channel,
                        latestRelease: latest);
                }

                return new UpdateCheckResult(
                    UpdateCheckStatus.UpdateAvailable,
                    _currentVersion,
                    channel: _channel,
                    latestRelease: latest);
            }
        }

        private bool IsTagDismissed(string latestTag)
        {
            string? dismissed = _preferences.DismissedUpdateTag;
            if (string.IsNullOrWhiteSpace(dismissed))
                return false;

            if (string.Equals(dismissed.Trim(), latestTag.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;

            if (SemVer.TryParse(dismissed, out SemVer dismissedVer) &&
                SemVer.TryParse(latestTag, out SemVer latestVer))
            {
                return dismissedVer == latestVer;
            }

            return false;
        }

        public static bool TryParseReleaseJson(string json, out ReleaseInfo? release) =>
            TryParseReleaseJson(json, GetBuildChannel(), out release);

        public static bool TryParseReleaseJson(string json, UpdateChannel channel, out ReleaseInfo? release)
        {
            if (channel is null)
                throw new ArgumentNullException(nameof(channel));

            release = null;
            if (string.IsNullOrWhiteSpace(json))
                return false;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return false;

                if (!doc.RootElement.TryGetProperty("tag_name", out JsonElement tagEl) ||
                    tagEl.ValueKind != JsonValueKind.String)
                    return false;

                if (!doc.RootElement.TryGetProperty("html_url", out JsonElement urlEl) ||
                    urlEl.ValueKind != JsonValueKind.String)
                    return false;

                string? tagName = tagEl.GetString()?.Trim();
                string? htmlUrl = urlEl.GetString()?.Trim();

                if (string.IsNullOrWhiteSpace(tagName) || !channel.IsSafeReleaseUrl(htmlUrl))
                    return false;

                if (!SemVer.TryParse(tagName, out SemVer version))
                    return false;

                release = new ReleaseInfo(tagName, version, htmlUrl!);
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        public static bool IsSafeReleaseUrl(string? url, UpdateChannel channel)
        {
            if (channel is null)
                throw new ArgumentNullException(nameof(channel));

            return channel.IsSafeReleaseUrl(url);
        }

        /// <summary>
        /// Queries Windows PnP SetupAPI (DEVPKEY_Device_DriverVersion) for an installed
        /// AmtPtpDevice HID driver node. Returns null if no driver node is found.
        /// </summary>
        public static string? GetInstalledDriverVersion()
        {
            if (!OperatingSystem.IsWindows())
                return null;

            try
            {
                // Prefer currently present trackpad devices, then fall back to any installed
                // (non-present/disconnected) AmtPtpDevice node.
                return QueryDriverVersion(DIGCF_PRESENT) ?? QueryDriverVersion(0);
            }
            catch
            {
                return null;
            }
        }

        private static readonly Guid GUID_DEVCLASS_HIDCLASS =
            new Guid("745a17a0-74d3-11d0-b6fe-00a0c90f57da");

        private static readonly DEVPROPKEY DEVPKEY_Device_DriverVersion = new DEVPROPKEY
        {
            fmtid = new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"),
            pid = 3
        };

        private static readonly DEVPROPKEY DEVPKEY_Device_DriverInfSection = new DEVPROPKEY
        {
            fmtid = new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"),
            pid = 6
        };

        private static readonly DEVPROPKEY DEVPKEY_Device_Service = new DEVPROPKEY
        {
            fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
            pid = 6
        };

        private const uint DIGCF_PRESENT = 0x00000002;
        private const uint DEVPROP_TYPE_STRING = 0x00000012;
        private const int ERROR_INSUFFICIENT_BUFFER = 122;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevsW(
            ref Guid ClassGuid,
            string? Enumerator,
            IntPtr hwndParent,
            uint Flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(
            IntPtr DeviceInfoSet,
            uint MemberIndex,
            ref SP_DEVINFO_DATA DeviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDevicePropertyW(
            IntPtr DeviceInfoSet,
            ref SP_DEVINFO_DATA DeviceInfoData,
            ref DEVPROPKEY PropertyKey,
            out uint PropertyType,
            byte[]? PropertyBuffer,
            uint PropertyBufferSize,
            out uint RequiredSize,
            uint Flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

        private static string? QueryDriverVersion(uint flags)
        {
            Guid hidClass = GUID_DEVCLASS_HIDCLASS;
            IntPtr devInfoSet = SetupDiGetClassDevsW(ref hidClass, null, IntPtr.Zero, flags);
            if (devInfoSet == IntPtr.Zero || devInfoSet == INVALID_HANDLE_VALUE)
                return null;

            try
            {
                SP_DEVINFO_DATA devInfoData = new SP_DEVINFO_DATA
                {
                    cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>()
                };

                for (uint index = 0; SetupDiEnumDeviceInfo(devInfoSet, index, ref devInfoData); index++)
                {
                    string? infSection = GetDeviceStringProperty(devInfoSet, ref devInfoData, DEVPKEY_Device_DriverInfSection);
                    string? service = GetDeviceStringProperty(devInfoSet, ref devInfoData, DEVPKEY_Device_Service);

                    bool isAmtPtp =
                        (!string.IsNullOrEmpty(infSection) && infSection.StartsWith("AmtPtp", StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(service) && service.StartsWith("AmtPtp", StringComparison.OrdinalIgnoreCase));

                    if (!isAmtPtp)
                        continue;

                    string? driverVersion = GetDeviceStringProperty(devInfoSet, ref devInfoData, DEVPKEY_Device_DriverVersion);
                    if (!string.IsNullOrWhiteSpace(driverVersion))
                        return driverVersion.Trim();
                }

                return null;
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(devInfoSet);
            }
        }

        private static string? GetDeviceStringProperty(
            IntPtr devInfoSet,
            ref SP_DEVINFO_DATA devInfoData,
            DEVPROPKEY propertyKey)
        {
            SetupDiGetDevicePropertyW(
                devInfoSet,
                ref devInfoData,
                ref propertyKey,
                out _,
                null,
                0,
                out uint requiredSize,
                0);

            if (Marshal.GetLastWin32Error() != ERROR_INSUFFICIENT_BUFFER || requiredSize == 0)
                return null;

            byte[] buffer = new byte[requiredSize];
            if (!SetupDiGetDevicePropertyW(
                devInfoSet,
                ref devInfoData,
                ref propertyKey,
                out uint propertyType,
                buffer,
                requiredSize,
                out _,
                0))
            {
                return null;
            }

            if (propertyType != DEVPROP_TYPE_STRING)
                return null;

            return Encoding.Unicode.GetString(buffer).TrimEnd('\0');
        }
    }
}
