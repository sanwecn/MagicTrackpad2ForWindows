using System;
using System.Collections.Generic;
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
            Assert.Equal(
                $"https://api.github.com/repos/{expectedOwner}/{expectedRepo}/releases/latest",
                channel.LatestReleaseApiUrl);
            Assert.Equal(
                $"https://github.com/{expectedOwner}/{expectedRepo}/releases",
                channel.ReleasesUrl);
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

        private sealed class FakeDriverVersionPnpBackend : IPnpBackend
        {
            private readonly Dictionary<uint, IReadOnlyList<string>> _deviceIdsByFlags;
            private readonly Dictionary<(string InstanceId, uint Flags), uint> _locateMap;
            private readonly Dictionary<(uint DevInst, PnpDeviceProperty Property), string> _properties;
            private readonly Exception? _exceptionToThrow;

            public List<(string? Filter, uint Flags)> GetDeviceIdsCalls { get; } = new List<(string?, uint)>();

            public FakeDriverVersionPnpBackend(
                Dictionary<uint, IReadOnlyList<string>>? deviceIdsByFlags = null,
                Dictionary<(string InstanceId, uint Flags), uint>? locateMap = null,
                Dictionary<(uint DevInst, PnpDeviceProperty Property), string>? properties = null,
                Exception? exceptionToThrow = null)
            {
                _deviceIdsByFlags = deviceIdsByFlags ?? new Dictionary<uint, IReadOnlyList<string>>();
                _locateMap = locateMap ?? new Dictionary<(string, uint), uint>();
                _properties = properties ?? new Dictionary<(uint, PnpDeviceProperty), string>();
                _exceptionToThrow = exceptionToThrow;
            }

            public IReadOnlyList<string> GetDeviceIds(string? filter, uint flags)
            {
                GetDeviceIdsCalls.Add((filter, flags));
                if (_exceptionToThrow != null)
                    throw _exceptionToThrow;

                return _deviceIdsByFlags.TryGetValue(flags, out IReadOnlyList<string>? ids)
                    ? ids
                    : Array.Empty<string>();
            }

            public uint LocateDevNode(string instanceId, uint flags, out uint devInst)
            {
                if (_locateMap.TryGetValue((instanceId, flags), out devInst))
                    return PnpDeviceService.CR_SUCCESS;

                devInst = 0;
                return PnpDeviceService.CR_NO_SUCH_DEVNODE;
            }

            public string GetDeviceStringProperty(uint devInst, PnpDeviceProperty property)
            {
                return _properties.TryGetValue((devInst, property), out string? value) ? value : "";
            }

            public uint DisableDevNode(uint devInst, uint flags) => PnpDeviceService.CR_SUCCESS;
            public uint EnableDevNode(uint devInst, uint flags) => PnpDeviceService.CR_SUCCESS;
            public uint GetDevNodeStatus(uint devInst, out uint statusFlags, out uint problemCode)
            {
                statusFlags = 0;
                problemCode = 0;
                return PnpDeviceService.CR_SUCCESS;
            }
            public void Sleep(int milliseconds, CancellationToken cancellationToken) { }
        }

        private sealed class FakePreferencesStore : IUpdatePreferencesStore
        {
            private readonly Dictionary<string, int> _ints = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, string> _strings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public Exception? OnReadInt { get; set; }
            public Exception? OnWriteInt { get; set; }
            public Exception? OnReadString { get; set; }
            public Exception? OnWriteString { get; set; }

            public int? ReadInt(string registryPath, string name)
            {
                if (OnReadInt != null) throw OnReadInt;
                return _ints.TryGetValue(name, out int v) ? v : null;
            }

            public void WriteInt(string registryPath, string name, int value)
            {
                if (OnWriteInt != null) throw OnWriteInt;
                _ints[name] = value;
            }

            public string? ReadString(string registryPath, string name)
            {
                if (OnReadString != null) throw OnReadString;
                return _strings.TryGetValue(name, out string? v) ? v : null;
            }

            public void WriteString(string registryPath, string name, string value)
            {
                if (OnWriteString != null) throw OnWriteString;
                _strings[name] = value;
            }
        }

        [Fact]
        public void QueryInstalledDriverVersion_PrefersPresentAmtPtpDevice()
        {
            const uint presentFlags = PnpDeviceService.CM_GETIDLIST_FILTER_CLASS | PnpDeviceService.CM_GETIDLIST_FILTER_PRESENT;
            const uint allFlags = PnpDeviceService.CM_GETIDLIST_FILTER_CLASS;

            var backend = new FakeDriverVersionPnpBackend(
                deviceIdsByFlags: new Dictionary<uint, IReadOnlyList<string>>
                {
                    [presentFlags] = new[] { @"HID\OTHER\1", @"HID\AMTP_PRESENT\1" },
                    [allFlags] = new[] { @"HID\AMTP_OFFLINE\1" }
                },
                locateMap: new Dictionary<(string, uint), uint>
                {
                    [(@"HID\OTHER\1", PnpDeviceService.CM_LOCATE_DEVNODE_NORMAL)] = 10u,
                    [(@"HID\AMTP_PRESENT\1", PnpDeviceService.CM_LOCATE_DEVNODE_NORMAL)] = 20u,
                    [(@"HID\AMTP_OFFLINE\1", PnpDeviceService.CM_LOCATE_DEVNODE_PHANTOM)] = 30u
                },
                properties: new Dictionary<(uint, PnpDeviceProperty), string>
                {
                    [(10u, PnpDeviceProperty.Service)] = "HidUsb",
                    [(10u, PnpDeviceProperty.DriverVersion)] = "10.0.0.1",
                    [(20u, PnpDeviceProperty.DriverInfSection)] = "AmtPtpDevice.NT",
                    [(20u, PnpDeviceProperty.DriverVersion)] = " 2.4.1.0 ",
                    [(30u, PnpDeviceProperty.Service)] = "AmtPtpHidFilter",
                    [(30u, PnpDeviceProperty.DriverVersion)] = "2.3.0.0"
                });

            PnpDriverVersionQueryResult result = UpdateService.QueryInstalledDriverVersion(backend);

            Assert.False(result.HasError);
            Assert.True(result.MatchedPresentDevice);
            Assert.Equal("2.4.1.0", result.DriverVersion);
            Assert.Single(backend.GetDeviceIdsCalls);
            Assert.Equal(PnpDeviceService.HidClassGuidString, backend.GetDeviceIdsCalls[0].Filter);
            Assert.Equal(presentFlags, backend.GetDeviceIdsCalls[0].Flags);
        }

        [Fact]
        public void QueryInstalledDriverVersion_FallsBackToOfflineInstalledAmtPtpDevice()
        {
            const uint presentFlags = PnpDeviceService.CM_GETIDLIST_FILTER_CLASS | PnpDeviceService.CM_GETIDLIST_FILTER_PRESENT;
            const uint allFlags = PnpDeviceService.CM_GETIDLIST_FILTER_CLASS;

            var backend = new FakeDriverVersionPnpBackend(
                deviceIdsByFlags: new Dictionary<uint, IReadOnlyList<string>>
                {
                    [presentFlags] = new[] { @"HID\OTHER_MOUSE\1" },
                    [allFlags] = new[] { @"HID\OTHER_MOUSE\1", @"HID\AMTP_OFFLINE\1" }
                },
                locateMap: new Dictionary<(string, uint), uint>
                {
                    [(@"HID\OTHER_MOUSE\1", PnpDeviceService.CM_LOCATE_DEVNODE_NORMAL)] = 10u,
                    [(@"HID\OTHER_MOUSE\1", PnpDeviceService.CM_LOCATE_DEVNODE_PHANTOM)] = 10u,
                    [(@"HID\AMTP_OFFLINE\1", PnpDeviceService.CM_LOCATE_DEVNODE_PHANTOM)] = 30u
                },
                properties: new Dictionary<(uint, PnpDeviceProperty), string>
                {
                    [(10u, PnpDeviceProperty.Service)] = "mouhid",
                    [(10u, PnpDeviceProperty.DriverVersion)] = "10.0.19041.1",
                    [(30u, PnpDeviceProperty.Service)] = "AmtPtpHidFilter",
                    [(30u, PnpDeviceProperty.DriverVersion)] = "2.3.5.0"
                });

            PnpDriverVersionQueryResult result = UpdateService.QueryInstalledDriverVersion(backend);

            Assert.False(result.HasError);
            Assert.False(result.MatchedPresentDevice);
            Assert.Equal("2.3.5.0", result.DriverVersion);
            Assert.Equal(2, backend.GetDeviceIdsCalls.Count);
            Assert.Equal(presentFlags, backend.GetDeviceIdsCalls[0].Flags);
            Assert.Equal(allFlags, backend.GetDeviceIdsCalls[1].Flags);
        }

        [Fact]
        public void QueryInstalledDriverVersion_ReturnsNullWhenNoAmtPtpDeviceMatches()
        {
            const uint presentFlags = PnpDeviceService.CM_GETIDLIST_FILTER_CLASS | PnpDeviceService.CM_GETIDLIST_FILTER_PRESENT;
            const uint allFlags = PnpDeviceService.CM_GETIDLIST_FILTER_CLASS;

            var backend = new FakeDriverVersionPnpBackend(
                deviceIdsByFlags: new Dictionary<uint, IReadOnlyList<string>>
                {
                    [presentFlags] = new[] { @"HID\OTHER_MOUSE\1" },
                    [allFlags] = new[] { @"HID\OTHER_MOUSE\1" }
                },
                locateMap: new Dictionary<(string, uint), uint>
                {
                    [(@"HID\OTHER_MOUSE\1", PnpDeviceService.CM_LOCATE_DEVNODE_NORMAL)] = 10u,
                    [(@"HID\OTHER_MOUSE\1", PnpDeviceService.CM_LOCATE_DEVNODE_PHANTOM)] = 10u
                },
                properties: new Dictionary<(uint, PnpDeviceProperty), string>
                {
                    [(10u, PnpDeviceProperty.Service)] = "mouhid",
                    [(10u, PnpDeviceProperty.DriverInfSection)] = "HID_Mouse_Inst.NT",
                    [(10u, PnpDeviceProperty.DriverVersion)] = "10.0.19041.1"
                });

            PnpDriverVersionQueryResult result = UpdateService.QueryInstalledDriverVersion(backend);

            Assert.False(result.HasError);
            Assert.Null(result.DriverVersion);
            Assert.False(result.MatchedPresentDevice);
        }

        [Fact]
        public void QueryInstalledDriverVersion_CapturesAndRedactsBackendFailure()
        {
            var backend = new FakeDriverVersionPnpBackend(
                exceptionToThrow: new UnauthorizedAccessException(@"CfgMgr denied for C:\Users\BobSmith\pnp.dat"));

            var reportedErrors = new List<UpdateDiagnosticError>();
            PnpDriverVersionQueryResult result = UpdateService.QueryInstalledDriverVersion(backend, reportedErrors.Add);

            Assert.True(result.HasError);
            Assert.Null(result.DriverVersion);
            Assert.Equal(nameof(UnauthorizedAccessException), result.ErrorCode);
            Assert.DoesNotContain("BobSmith", result.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);

            Assert.Single(reportedErrors);
            Assert.Equal("UpdateService.QueryInstalledDriverVersion", reportedErrors[0].Operation);
            Assert.Equal(nameof(UnauthorizedAccessException), reportedErrors[0].ErrorCode);
            Assert.DoesNotContain("BobSmith", reportedErrors[0].Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void UpdateService_DoesNotDeclareDuplicateSetupApiPInvoke()
        {
            string updateServicePath = Path.GetFullPath(
                Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "AmtPtpControlPanel.WinUI3", "UpdateService.cs"));

            Assert.True(File.Exists(updateServicePath), $"Expected UpdateService.cs at {updateServicePath}");
            string source = File.ReadAllText(updateServicePath);
            Assert.DoesNotContain("setupapi.dll", source, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SetupDiGetClassDevsW", source, StringComparison.Ordinal);
        }

        [Fact]
        public void RegistryUpdatePreferences_RoundTripsAndReportsRedactedErrors()
        {
            var store = new FakePreferencesStore();
            var errors = new List<UpdateDiagnosticError>();
            var prefs = new RegistryUpdatePreferences(errors.Add, store);

            Assert.False(prefs.CheckUpdatesOnStartup);
            Assert.Null(prefs.DismissedUpdateTag);

            prefs.CheckUpdatesOnStartup = true;
            prefs.DismissedUpdateTag = "  v2.4.0  ";
            Assert.True(prefs.CheckUpdatesOnStartup);
            Assert.Equal("v2.4.0", prefs.DismissedUpdateTag);
            Assert.Empty(errors);
            Assert.Null(prefs.LastError);

            store.OnReadInt = new UnauthorizedAccessException(@"Denied reading C:\Users\AliceUser\HKCU");
            Assert.False(prefs.CheckUpdatesOnStartup);

            store.OnWriteInt = new IOException(@"Denied writing C:\Users\AliceUser\HKCU");
            prefs.CheckUpdatesOnStartup = true;

            store.OnReadString = new UnauthorizedAccessException(@"Denied string read S-1-5-21-1-2-3-1000");
            Assert.Null(prefs.DismissedUpdateTag);

            store.OnWriteString = new IOException(@"Denied string write DEV_112233445566");
            prefs.DismissedUpdateTag = "v2.5.0";

            Assert.Equal(4, errors.Count);
            Assert.Equal("RegistryUpdatePreferences.ReadInt", errors[0].Operation);
            Assert.Equal("RegistryUpdatePreferences.WriteInt", errors[1].Operation);
            Assert.Equal("RegistryUpdatePreferences.ReadString", errors[2].Operation);
            Assert.Equal("RegistryUpdatePreferences.WriteString", errors[3].Operation);
            Assert.Same(errors[3], prefs.LastError);

            foreach (UpdateDiagnosticError err in errors)
            {
                Assert.DoesNotContain("AliceUser", err.Message, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("S-1-5-21-1-2-3-1000", err.Message, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("112233445566", err.Message, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
