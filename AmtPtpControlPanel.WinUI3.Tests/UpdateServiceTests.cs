using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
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

        private sealed class StubMetadataAssembly : Assembly
        {
            private readonly Attribute[] _attributes;

            public StubMetadataAssembly(params Attribute[] attributes)
            {
                _attributes = attributes;
            }

            public override object[] GetCustomAttributes(Type attributeType, bool inherit)
            {
                Attribute[] matched = _attributes.Where(a => attributeType.IsInstanceOfType(a)).ToArray();
                Array typed = Array.CreateInstance(attributeType, matched.Length);
                Array.Copy(matched, typed, matched.Length);
                return (object[])typed;
            }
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
        [InlineData("sanwecn/MagicTrackpad2ForWindows", "sanwecn", "MagicTrackpad2ForWindows")]
        [InlineData("vitoplantamura/MagicTrackpad2ForWindows", "vitoplantamura", "MagicTrackpad2ForWindows")]
        [InlineData("my-fork.org/MT2_Win", "my-fork.org", "MT2_Win")]
        public void UpdateChannel_TryParse_AcceptsValidSlugs(string slug, string expectedOwner, string expectedRepo)
        {
            Assert.True(UpdateChannel.TryParse(slug, out UpdateChannel? channel));
            Assert.NotNull(channel);
            Assert.Equal(expectedOwner, channel!.Owner);
            Assert.Equal(expectedRepo, channel.Repository);
            Assert.Equal($"{expectedOwner}/{expectedRepo}", channel.RepositorySlug);
            Assert.Equal($"https://github.com/{expectedOwner}/{expectedRepo}", channel.RepositoryUrl);
            Assert.Equal(
                $"https://api.github.com/repos/{expectedOwner}/{expectedRepo}/releases/latest",
                channel.LatestReleaseApiUrl);
            Assert.Equal(
                $"https://github.com/{expectedOwner}/{expectedRepo}/releases",
                channel.ReleasesUrl);
        }

        [Fact]
        public void UpdateChannel_RepositoryUrl_MatchesDefaultAndCustomChannels()
        {
            Assert.Equal(
                "https://github.com/sanwecn/MagicTrackpad2ForWindows",
                UpdateChannel.Default.RepositoryUrl);

            UpdateChannel customFork = new UpdateChannel("custom-fork", "MagicTrackpad2ForWindows");
            Assert.Equal(
                "https://github.com/custom-fork/MagicTrackpad2ForWindows",
                customFork.RepositoryUrl);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("sanwecn")]
        [InlineData("sanwecn/")]
        [InlineData("/MagicTrackpad2ForWindows")]
        [InlineData("a/b/c")]
        [InlineData("../MagicTrackpad2ForWindows")]
        [InlineData("sanwecn/..")]
        [InlineData("sanwecn/repo?foo=bar")]
        [InlineData("sanwecn/repo#frag")]
        [InlineData("sanwecn/repo name")]
        public void UpdateChannel_TryParse_RejectsInvalidSlugs(string? slug)
        {
            Assert.False(UpdateChannel.TryParse(slug, out UpdateChannel? channel));
            Assert.Null(channel);
        }

        [Fact]
        public void GetBuildChannel_ReadsAssemblyMetadataAndFallsBackToForkDefault()
        {
            Assembly forkAssembly = new StubMetadataAssembly(
                new AssemblyMetadataAttribute(UpdateChannel.MetadataKey, "custom-fork/MagicTrackpad2ForWindows"));
            UpdateChannel resolved = UpdateService.GetBuildChannel(forkAssembly);
            Assert.Equal("custom-fork/MagicTrackpad2ForWindows", resolved.RepositorySlug);

            Assembly invalidAssembly = new StubMetadataAssembly(
                new AssemblyMetadataAttribute(UpdateChannel.MetadataKey, "invalid/slug/extra"));
            Assert.Equal(UpdateChannel.Default, UpdateService.GetBuildChannel(invalidAssembly));

            Assembly emptyAssembly = new StubMetadataAssembly();
            Assert.Equal(UpdateChannel.Default, UpdateService.GetBuildChannel(emptyAssembly));
            Assert.Equal("sanwecn/MagicTrackpad2ForWindows", UpdateChannel.Default.RepositorySlug);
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
        public void TryParseReleaseJson_ParsesValidGitHubReleasePayloadForChannel()
        {
            const string payload = """
                {
                  "tag_name": "v2.3.1",
                  "html_url": "https://github.com/sanwecn/MagicTrackpad2ForWindows/releases/tag/v2.3.1"
                }
                """;

            Assert.True(UpdateService.TryParseReleaseJson(payload, UpdateChannel.Default, out ReleaseInfo? release));
            Assert.NotNull(release);
            Assert.Equal("v2.3.1", release!.TagName);
            Assert.Equal(new SemVer(2, 3, 1), release.Version);
            Assert.Equal("https://github.com/sanwecn/MagicTrackpad2ForWindows/releases/tag/v2.3.1", release.HtmlUrl);
        }

        [Theory]
        [InlineData("""{"tag_name":"v2.3.1","html_url":"javascript:alert(1)"}""")]
        [InlineData("""{"tag_name":"v2.3.1","html_url":"http://github.com/sanwecn/MagicTrackpad2ForWindows/releases/tag/v2.3.1"}""")]
        [InlineData("""{"tag_name":"v2.3.1","html_url":"https://evil.example.com/sanwecn/MagicTrackpad2ForWindows/releases/tag/v2.3.1"}""")]
        [InlineData("""{"tag_name":"v2.3.1","html_url":"https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.3.1"}""")]
        [InlineData("""{"tag_name":"v2.3.1","html_url":"https://github.com/sanwecn/OtherRepo/releases/tag/v2.3.1"}""")]
        [InlineData("""{"tag_name":"v2.3.1","html_url":"https://github.com/sanwecn/MagicTrackpad2ForWindows/issues/1"}""")]
        [InlineData("""{"tag_name":"invalid","html_url":"https://github.com/sanwecn/MagicTrackpad2ForWindows/releases/tag/v2.3.1"}""")]
        [InlineData("""{"tag_name":"v2.3.1"}""")]
        [InlineData("{not valid json")]
        public void TryParseReleaseJson_RejectsMalformedOrOffChannelPayloads(string payload)
        {
            Assert.False(UpdateService.TryParseReleaseJson(payload, UpdateChannel.Default, out ReleaseInfo? release));
            Assert.Null(release);
        }

        [Theory]
        [InlineData("https://github.com/sanwecn/MagicTrackpad2ForWindows/releases/tag/v2.3.1")]
        [InlineData("https://github.com/sanwecn/MagicTrackpad2ForWindows/releases/latest")]
        [InlineData("https://github.com/sanwecn/MagicTrackpad2ForWindows/releases")]
        public void IsSafeReleaseUrl_AcceptsExpectedChannelReleaseLinks(string url)
        {
            Assert.True(UpdateService.IsSafeReleaseUrl(url, UpdateChannel.Default));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("http://github.com/sanwecn/MagicTrackpad2ForWindows/releases/tag/v2.3.1")]
        [InlineData("https://evil.example.com/sanwecn/MagicTrackpad2ForWindows/releases/tag/v2.3.1")]
        [InlineData("https://github.com.evil.com/sanwecn/MagicTrackpad2ForWindows/releases/tag/v2.3.1")]
        [InlineData("https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.3.1")]
        [InlineData("https://github.com/other/MagicTrackpad2ForWindows/releases/tag/v2.3.1")]
        [InlineData("https://github.com/sanwecn/OtherRepo/releases/tag/v2.3.1")]
        [InlineData("https://github.com/sanwecn/MagicTrackpad2ForWindows-fork/releases/tag/v2.3.1")]
        [InlineData("https://github.com/sanwecn/MagicTrackpad2ForWindows/issues/1")]
        [InlineData("https://github.com:8443/sanwecn/MagicTrackpad2ForWindows/releases/tag/v2.3.1")]
        [InlineData("https://user:pass@github.com/sanwecn/MagicTrackpad2ForWindows/releases/tag/v2.3.1")]
        [InlineData("https://github.com/sanwecn/MagicTrackpad2ForWindows/releases/../../../other/repo")]
        [InlineData("https://github.com/sanwecn/MagicTrackpad2ForWindows/releases/tag/%2e%2e/other")]
        public void IsSafeReleaseUrl_RejectsOffChannelAndUnsafeLinks(string? url)
        {
            Assert.False(UpdateService.IsSafeReleaseUrl(url, UpdateChannel.Default));
        }

        [Fact]
        public async Task CheckForUpdatesAsync_ForkChannel_QueriesForkEndpointAndRejectsUpstreamLinks()
        {
            UpdateChannel forkChannel = new UpdateChannel("sanwecn", "MagicTrackpad2ForWindows");
            string responsePayload =
                """{"tag_name":"v2.3.1","html_url":"https://github.com/sanwecn/MagicTrackpad2ForWindows/releases/tag/v2.3.1"}""";

            StubHttpMessageHandler handler = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(JsonResponse(HttpStatusCode.OK, responsePayload)));

            using HttpClient client = new HttpClient(handler);
            UpdateService service = new UpdateService(
                client,
                new InMemoryPreferences(),
                currentVersionOverride: "2.2.0",
                channel: forkChannel);

            UpdateCheckResult forkResult = await service.CheckForUpdatesAsync(isStartupCheck: false);
            Assert.Equal(UpdateCheckStatus.UpdateAvailable, forkResult.Status);
            Assert.Equal(forkChannel, forkResult.Channel);
            Assert.NotNull(handler.LastRequest);
            Assert.Equal(
                "https://api.github.com/repos/sanwecn/MagicTrackpad2ForWindows/releases/latest",
                handler.LastRequest!.RequestUri!.ToString());
            Assert.True(service.IsSafeReleaseUrl(forkResult.LatestRelease!.HtmlUrl));

            // A fork build must reject an upstream vitoplantamura release URL rather than
            // silently presenting upstream releases as updates for the fork build.
            responsePayload =
                """{"tag_name":"v2.4.0","html_url":"https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.4.0"}""";

            UpdateCheckResult upstreamLinkResult = await service.CheckForUpdatesAsync(isStartupCheck: false);
            Assert.Equal(UpdateCheckStatus.ParseError, upstreamLinkResult.Status);
            Assert.Equal(forkChannel, upstreamLinkResult.Channel);
            Assert.Null(upstreamLinkResult.LatestRelease);
            Assert.False(service.IsSafeReleaseUrl(
                "https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.4.0"));
        }

        [Fact]
        public async Task CheckForUpdatesAsync_UpstreamChannel_QueriesUpstreamEndpointAndRejectsForkLinks()
        {
            UpdateChannel upstreamChannel = new UpdateChannel("vitoplantamura", "MagicTrackpad2ForWindows");
            string responsePayload =
                """{"tag_name":"v2.3.1","html_url":"https://github.com/vitoplantamura/MagicTrackpad2ForWindows/releases/tag/v2.3.1"}""";

            StubHttpMessageHandler handler = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(JsonResponse(HttpStatusCode.OK, responsePayload)));

            using HttpClient client = new HttpClient(handler);
            UpdateService service = new UpdateService(
                client,
                new InMemoryPreferences(),
                currentVersionOverride: "2.2.0",
                channel: upstreamChannel);

            UpdateCheckResult upstreamResult = await service.CheckForUpdatesAsync(isStartupCheck: false);
            Assert.Equal(UpdateCheckStatus.UpdateAvailable, upstreamResult.Status);
            Assert.Equal(upstreamChannel, upstreamResult.Channel);
            Assert.Equal(
                "https://api.github.com/repos/vitoplantamura/MagicTrackpad2ForWindows/releases/latest",
                handler.LastRequest!.RequestUri!.ToString());

            // An upstream build must reject fork release URLs.
            responsePayload =
                """{"tag_name":"v2.4.0","html_url":"https://github.com/sanwecn/MagicTrackpad2ForWindows/releases/tag/v2.4.0"}""";

            UpdateCheckResult forkLinkResult = await service.CheckForUpdatesAsync(isStartupCheck: false);
            Assert.Equal(UpdateCheckStatus.ParseError, forkLinkResult.Status);
            Assert.Null(forkLinkResult.LatestRelease);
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
                    """{"tag_name":"v2.3.1","html_url":"https://github.com/sanwecn/MagicTrackpad2ForWindows/releases/tag/v2.3.1"}""")));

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
                    """{"tag_name":"v2.3.1","html_url":"https://github.com/sanwecn/MagicTrackpad2ForWindows/releases/tag/v2.3.1"}""")));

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
                    $$"""{"tag_name":"{{currentTag}}","html_url":"https://github.com/sanwecn/MagicTrackpad2ForWindows/releases/tag/{{currentTag}}"}""")));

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
                    """{"tag_name":"v2.2","html_url":"https://github.com/sanwecn/MagicTrackpad2ForWindows/releases/tag/v2.2"}""")));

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

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CheckForUpdatesAsync_Http404_ReturnsNoPublishedReleaseWithoutUpstreamFallbackOrUpToDate(
            bool isStartupCheck)
        {
            StubHttpMessageHandler handler = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(JsonResponse(
                    HttpStatusCode.NotFound,
                    """{"message":"Not Found"}""")));

            using HttpClient client = new HttpClient(handler);
            UpdateService service = new UpdateService(
                client,
                new InMemoryPreferences(),
                currentVersionOverride: "2.2.0",
                channel: UpdateChannel.Default);

            UpdateCheckResult result = await service.CheckForUpdatesAsync(isStartupCheck);
            Assert.Equal(UpdateCheckStatus.NoPublishedRelease, result.Status);
            Assert.NotEqual(UpdateCheckStatus.UpToDate, result.Status);
            Assert.NotEqual(UpdateCheckStatus.NetworkError, result.Status);
            Assert.Equal(404, result.HttpStatusCode);
            Assert.Equal(UpdateChannel.Default, result.Channel);
            Assert.Null(result.LatestRelease);
            Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
            Assert.Equal(1, handler.CallCount);
            Assert.NotNull(handler.LastRequest);
            Assert.Equal(
                "https://api.github.com/repos/sanwecn/MagicTrackpad2ForWindows/releases/latest",
                handler.LastRequest!.RequestUri!.ToString());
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
                "About.UpdateChannel",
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
                "About.UnknownCurrentVersion",
                "About.NoPublishedRelease"
            };

            foreach (XElement lang in languages)
            {
                string? langId = (string?)lang.Attribute("id");
                var strings = lang.Elements("String")
                    .Where(e => !string.IsNullOrEmpty((string?)e.Attribute("id")))
                    .ToDictionary(
                        e => (string)e.Attribute("id")!,
                        e => e.Value,
                        StringComparer.OrdinalIgnoreCase);

                foreach (string key in requiredKeys)
                {
                    Assert.True(strings.ContainsKey(key), $"Language '{langId}' is missing key '{key}'.");
                }

                string bannerMessage = strings["About.UpdateBannerMessage"];
                Assert.Contains("{0}", bannerMessage);
                Assert.Contains("{1}", bannerMessage);
                Assert.Contains("{0}", strings["About.NoPublishedRelease"]);
            }
        }
    }
}
