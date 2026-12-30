using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using AmtPtpControlPanel.WinUI3;
using Xunit;

namespace AmtPtpControlPanel.WinUI3.Tests
{
    public sealed class UpdateServiceTests
    {
        private sealed class InMemoryPreferences : IUpdatePreferences
        {
            public bool CheckUpdatesOnStartup { get; set; }
            public string? DismissedUpdateTag { get; set; }
        }

        private sealed class StubHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

            public HttpRequestMessage? LastRequest { get; private set; }
            public int CallCount { get; private set; }

            public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            {
                _handler = handler;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                CallCount++;
                LastRequest = request;
                return _handler(request, cancellationToken);
            }
        }

        private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json)
        {
            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }

        [Theory]
        [InlineData("v2.2", 2, 2, 0, 0, null)]
        [InlineData("V2.2", 2, 2, 0, 0, null)]
        [InlineData("v2.3.1", 2, 3, 1, 0, null)]
        [InlineData("2.3.1", 2, 3, 1, 0, null)]
        [InlineData("2.3.1.4", 2, 3, 1, 4, null)]
        [InlineData("0.0.0-dev", 0, 0, 0, 0, "dev")]
        [InlineData("v2.3.1-beta.1+abc123", 2, 3, 1, 0, "beta.1")]
        public void SemVer_TryParse_NormalizesValidTags(
            string input,
            int major,
            int minor,
            int patch,
            int revision,
            string? preRelease)
        {
            Assert.True(SemVer.TryParse(input, out SemVer parsed));
            Assert.Equal(major, parsed.Major);
            Assert.Equal(minor, parsed.Minor);
            Assert.Equal(patch, parsed.Patch);
            Assert.Equal(revision, parsed.Revision);
            Assert.Equal(preRelease, parsed.PreRelease);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("v2")]
        [InlineData("vv2.3.0")]
        [InlineData("not-a-version")]
        [InlineData("1.2.3-")]
        [InlineData("1.2.3+")]
        [InlineData("1.2.3-beta..1")]
        [InlineData("1.2.3-beta 1")]
        [InlineData("1.2.3.4.5")]
        public void SemVer_TryParse_RejectsInvalidTags(string input)
        {
            Assert.False(SemVer.TryParse(input, out _));
        }

        [Fact]
        public void SemVer_Comparison_FollowsSemVerPrecedence()
        {
            Assert.True(SemVer.TryParse("v2.2", out SemVer v22));
            Assert.True(SemVer.TryParse("2.2.0", out SemVer v220));
            Assert.True(SemVer.TryParse("v2.3.0-beta.1", out SemVer v23Beta1));
            Assert.True(SemVer.TryParse("v2.3.0-beta.2", out SemVer v23Beta2));
            Assert.True(SemVer.TryParse("v2.3.0", out SemVer v230));
            Assert.True(SemVer.TryParse("v2.3.1", out SemVer v231));
            Assert.True(SemVer.TryParse("0.0.0-dev", out SemVer dev));

            Assert.Equal(v22, v220);
            Assert.True(v22 < v23Beta1);
            Assert.True(v23Beta1 < v23Beta2);
            Assert.True(v23Beta2 < v230);
            Assert.True(v230 < v231);
            Assert.True(dev.IsDevBuild);
            Assert.False(v22.IsDevBuild);
            Assert.True(dev < v22);
        }

        [Fact]
        public void TryParseReleaseJson_ParsesValidGitHubReleasePayload()
        {
            const string payload = """
                {
                  "tag_name": "v2.3.1",
                  "html_url": "https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.3.1"
                }
                """;

            Assert.True(UpdateService.TryParseReleaseJson(payload, out ReleaseInfo? release));
            Assert.NotNull(release);
            Assert.Equal("v2.3.1", release!.TagName);
            Assert.Equal(new SemVer(2, 3, 1), release.Version);
            Assert.Equal("https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.3.1", release.HtmlUrl);
        }

        [Theory]
        [InlineData("""{"tag_name":"v2.3.1","html_url":"javascript:alert(1)"}""")]
        [InlineData("""{"tag_name":"v2.3.1","html_url":"http://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.3.1"}""")]
        [InlineData("""{"tag_name":"v2.3.1","html_url":"https://evil.example.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.3.1"}""")]
        [InlineData("""{"tag_name":"v2.3.1","html_url":"https://github.com/other-owner/MagicTrackpad2ForWindows/releases/tag/v2.3.1"}""")]
        [InlineData("""{"tag_name":"v2.3.1","html_url":"https://github.com/vitoplantamura/OtherRepo/releases/tag/v2.3.1"}""")]
        [InlineData("""{"tag_name":"v2.3.1","html_url":"https://github.com/vitoplantamura/MagicTrackpad2ForWindows/issues/1"}""")]
        [InlineData("""{"tag_name":"invalid","html_url":"https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.3.1"}""")]
        [InlineData("""{"tag_name":"v2.3.1"}""")]
        [InlineData("{not valid json")]
        public void TryParseReleaseJson_RejectsMalformedOrUnsafePayloads(string payload)
        {
            Assert.False(UpdateService.TryParseReleaseJson(payload, out ReleaseInfo? release));
            Assert.Null(release);
        }

        [Theory]
        [InlineData("https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.3.1")]
        [InlineData("https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/latest")]
        [InlineData("https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases")]
        public void IsSafeReleaseUrl_AcceptsExpectedGitHubRepositoryReleaseLinks(string url)
        {
            Assert.True(UpdateService.IsSafeReleaseUrl(url));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("http://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.3.1")]
        [InlineData("https://evil.example.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.3.1")]
        [InlineData("https://github.com.evil.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.3.1")]
        [InlineData("https://github.com/other/MagicTrackpad2ForWindows/releases/tag/v2.3.1")]
        [InlineData("https://github.com/vitoplantamura/OtherRepo/releases/tag/v2.3.1")]
        [InlineData("https://github.com/vitoplantamura/MagicTrackpad2ForWindows-fork/releases/tag/v2.3.1")]
        [InlineData("https://github.com/vitoplantamura/MagicTrackpad2ForWindows/issues/1")]
        [InlineData("https://github.com:8443/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.3.1")]
        [InlineData("https://user:pass@github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.3.1")]
        [InlineData("https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/../../../other/repo")]
        [InlineData("https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/%2e%2e/other")]
        public void IsSafeReleaseUrl_RejectsOffRepositoryAndUnsafeLinks(string? url)
        {
            Assert.False(UpdateService.IsSafeReleaseUrl(url));
        }

        [Theory]
        [InlineData("not-a-version", true)]
        [InlineData("not-a-version", false)]
        [InlineData("1.2.3-beta..1", false)]
        [InlineData("v2", true)]
        public async Task CheckForUpdatesAsync_MalformedCurrentVersion_ReportsUnknownCurrentVersion(
            string malformedCurrentVersion,
            bool isStartupCheck)
        {
            StubHttpMessageHandler handler = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(JsonResponse(
                    HttpStatusCode.OK,
                    """{"tag_name":"v2.3.1","html_url":"https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.3.1"}""")));

            using HttpClient client = new HttpClient(handler);
            UpdateService service = new UpdateService(client, new InMemoryPreferences(), currentVersionOverride: malformedCurrentVersion);

            UpdateCheckResult result = await service.CheckForUpdatesAsync(isStartupCheck);
            Assert.Equal(UpdateCheckStatus.UnknownCurrentVersion, result.Status);
            Assert.Equal(malformedCurrentVersion, result.CurrentVersion);
            Assert.Null(result.LatestRelease);
            Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
            Assert.Equal(0, handler.CallCount);
        }

        [Fact]
        public async Task CheckForUpdatesAsync_OffRepositoryReleaseUrl_ReturnsParseError()
        {
            StubHttpMessageHandler handler = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(JsonResponse(
                    HttpStatusCode.OK,
                    """{"tag_name":"v2.3.1","html_url":"https://evil.example.com/releases/tag/v2.3.1"}""")));

            using HttpClient client = new HttpClient(handler);
            UpdateService service = new UpdateService(client, new InMemoryPreferences(), currentVersionOverride: "2.2.0");

            UpdateCheckResult result = await service.CheckForUpdatesAsync(isStartupCheck: false);
            Assert.Equal(UpdateCheckStatus.ParseError, result.Status);
            Assert.Null(result.LatestRelease);
        }

        [Fact]
        public async Task CheckForUpdatesAsync_DevBuild_SkippedOnStartupButRunsOnManualCheck()
        {
            StubHttpMessageHandler handler = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(JsonResponse(
                    HttpStatusCode.OK,
                    """{"tag_name":"v2.3.1","html_url":"https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.3.1"}""")));

            using HttpClient client = new HttpClient(handler);
            InMemoryPreferences prefs = new InMemoryPreferences { CheckUpdatesOnStartup = true };
            UpdateService service = new UpdateService(client, prefs, currentVersionOverride: "0.0.0-dev");

            UpdateCheckResult startupResult = await service.CheckForUpdatesAsync(isStartupCheck: true);
            Assert.Equal(UpdateCheckStatus.DevBuildSkipped, startupResult.Status);
            Assert.Equal(0, handler.CallCount);

            UpdateCheckResult manualResult = await service.CheckForUpdatesAsync(isStartupCheck: false);
            Assert.Equal(UpdateCheckStatus.UpdateAvailable, manualResult.Status);
            Assert.Equal(1, handler.CallCount);
            Assert.NotNull(manualResult.LatestRelease);
            Assert.Equal("v2.3.1", manualResult.LatestRelease!.TagName);
            Assert.NotNull(handler.LastRequest);
            Assert.True(handler.LastRequest!.Headers.Contains("User-Agent"));
        }

        [Fact]
        public async Task CheckForUpdatesAsync_DismissedTag_SuppressedOnStartupButShownOnManualOrNewerTag()
        {
            string currentTag = "v2.3.1";
            StubHttpMessageHandler handler = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(JsonResponse(
                    HttpStatusCode.OK,
                    $$"""{"tag_name":"{{currentTag}}","html_url":"https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/{{currentTag}}"}""")));

            using HttpClient client = new HttpClient(handler);
            InMemoryPreferences prefs = new InMemoryPreferences();
            UpdateService service = new UpdateService(client, prefs, currentVersionOverride: "2.2.0");

            service.DismissUpdate("v2.3.1");

            UpdateCheckResult startupDismissed = await service.CheckForUpdatesAsync(isStartupCheck: true);
            Assert.Equal(UpdateCheckStatus.Dismissed, startupDismissed.Status);

            UpdateCheckResult manualCheck = await service.CheckForUpdatesAsync(isStartupCheck: false);
            Assert.Equal(UpdateCheckStatus.UpdateAvailable, manualCheck.Status);

            currentTag = "v2.4.0";
            UpdateCheckResult newerStartupCheck = await service.CheckForUpdatesAsync(isStartupCheck: true);
            Assert.Equal(UpdateCheckStatus.UpdateAvailable, newerStartupCheck.Status);
            Assert.Equal("v2.4.0", newerStartupCheck.LatestRelease!.TagName);
        }

        [Fact]
        public async Task CheckForUpdatesAsync_UpToDate_WhenCurrentMatchesNormalizedTag()
        {
            StubHttpMessageHandler handler = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(JsonResponse(
                    HttpStatusCode.OK,
                    """{"tag_name":"v2.2","html_url":"https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.2"}""")));

            using HttpClient client = new HttpClient(handler);
            UpdateService service = new UpdateService(client, new InMemoryPreferences(), currentVersionOverride: "2.2.0");

            UpdateCheckResult result = await service.CheckForUpdatesAsync(isStartupCheck: false);
            Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
        }

        [Fact]
        public async Task CheckForUpdatesAsync_Http403_ReturnsRateLimited()
        {
            StubHttpMessageHandler handler = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(JsonResponse(
                    HttpStatusCode.Forbidden,
                    """{"message":"API rate limit exceeded"}""")));

            using HttpClient client = new HttpClient(handler);
            UpdateService service = new UpdateService(client, new InMemoryPreferences(), currentVersionOverride: "2.2.0");

            UpdateCheckResult result = await service.CheckForUpdatesAsync(isStartupCheck: false);
            Assert.Equal(UpdateCheckStatus.RateLimited, result.Status);
            Assert.Equal(403, result.HttpStatusCode);
        }

        [Fact]
        public async Task CheckForUpdatesAsync_OfflineException_ReturnsNetworkError()
        {
            StubHttpMessageHandler handler = new StubHttpMessageHandler((_, _) =>
                Task.FromException<HttpResponseMessage>(new HttpRequestException("No such host is known.")));

            using HttpClient client = new HttpClient(handler);
            UpdateService service = new UpdateService(client, new InMemoryPreferences(), currentVersionOverride: "2.2.0");

            UpdateCheckResult result = await service.CheckForUpdatesAsync(isStartupCheck: false);
            Assert.Equal(UpdateCheckStatus.NetworkError, result.Status);
            Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
        }

        [Fact]
        public void LocalizationXml_ContainsAllAboutAndUpdateKeysForEveryLanguage()
        {
            string xmlPath = Path.GetFullPath(
                Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "AmtPtpControlPanel.WinUI3", "AmtPtpControlPanel.Localization.xml"));

            Assert.True(File.Exists(xmlPath), $"Expected localization file at {xmlPath}");

            XDocument doc = XDocument.Load(xmlPath);
            XElement[] languages = doc.Root!.Elements("Language").ToArray();
            Assert.Equal(10, languages.Length);

            string[] requiredKeys =
            {
                "Section.About",
                "About.AppVersion",
                "About.DriverVersion",
                "About.DriverNotInstalled",
                "About.CheckUpdates",
                "About.CheckOnStartup",
                "About.Checking",
                "About.UpToDate",
                "About.UpdateAvailable",
                "About.UpdateBannerTitle",
                "About.UpdateBannerMessage",
                "About.DownloadUpdate",
                "About.ErrorOffline",
                "About.ErrorRateLimited",
                "About.UnknownCurrentVersion"
            };

            foreach (XElement lang in languages)
            {
                string? langId = (string?)lang.Attribute("id");
                var keys = lang.Elements("String")
                    .Select(e => (string?)e.Attribute("id"))
                    .Where(id => !string.IsNullOrEmpty(id))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (string key in requiredKeys)
                {
                    Assert.True(keys.Contains(key), $"Language '{langId}' is missing key '{key}'.");
                }
            }
        }
    }
}
