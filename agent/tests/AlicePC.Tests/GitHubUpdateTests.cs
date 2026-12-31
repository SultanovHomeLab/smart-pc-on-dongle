using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using AlicePC.Update;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.7.7 (; user decisions 31.12 11:04–11:30): the GitHub repository (SultanovHomeLab/smart-pc-on-dongle) is
/// the single source of updates — updates/firmware.json (manifest schema v1) and updates/agent.json (agent feed).
/// Covered here: the feed constants/URLs, the agent feed parser, the light checker (newer/same/older, both feeds in
/// parallel, per-feed timeout, HTTPS-only, local override), the agent Setup downloader (size, SHA-256, cache, partial
/// cleanup, timeout) and the silent UAC launcher (runas + the exact installer arguments, cancelled prompt / launch
/// failure mapping), the pure "Update agent" enable/start rules and the auto-check schedule. Plus static checks of
/// the UI/tray wiring: no update-source row/Browse/log box in the Update tab, no silent installs, background check off
/// the UI thread. All HTTP is mocked; nothing is installed, launched or fetched from the network.
/// </summary>
public class GitHubUpdateTests
{
    private const string SetupUrl = "https://raw.githubusercontent.com/SultanovHomeLab/smart-pc-on-dongle/main/releases/agent-0.7.8/SmartPC-Setup-0.7.8.exe";
    private const string ExeUrl = "https://raw.githubusercontent.com/SultanovHomeLab/smart-pc-on-dongle/main/releases/agent-0.7.8/SmartPC.exe";
    private const string AppUrl075 = "https://raw.githubusercontent.com/SultanovHomeLab/smart-pc-on-dongle/main/releases/firmware-0.7.5/smartpc-0.7.5.bin";
    private const string FullUrl075 = "https://raw.githubusercontent.com/SultanovHomeLab/smart-pc-on-dongle/main/releases/firmware-0.7.5/smartpc-full-0.7.5.bin";
    private const string SetupShaPlaceholder = "0000000000000000000000000000000000000000000000000000000000000000";

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
            : this((request, _) => Task.FromResult(respond(request)))
        {
        }

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) => _respond = respond;

        public List<string> Requests { get; } = new();

        public List<string> UserAgents { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
            {
                Requests.Add(request.RequestUri!.ToString());
                UserAgents.Add(request.Headers.UserAgent.ToString());
            }

            return _respond(request, cancellationToken);
        }
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Bytes(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static byte[] SetupBytes(int size = 1024 * 1024, byte seed = 7)
    {
        var bytes = new byte[size];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)((i * 31 + seed) & 0xFF);
        }

        return bytes;
    }

    private static string AgentJson(string version, long setupSize, string setupSha, string extra = "")
    {
        var size = setupSize.ToString(CultureInfo.InvariantCulture);
        return "{\"schemaVersion\":1,\"version\":\"" + version + "\",\"notes\":\"Agent update\",\"setup_url\":\"" + SetupUrl +
               "\",\"setup_size\":" + size + ",\"setup_sha256\":\"" + setupSha + "\"" + extra + "}";
    }

    private static string FirmwareJson(string version, string appUrl = AppUrl075, string fullUrl = FullUrl075)
    {
        // The firmware feed is the existing smartpc-manifest.json schema v1: the OTA image fields (app_size/app_sha256/
        // app_url/ota) that FirmwareUpdate.TryParse uses, plus the full-image fields (full_url/size/sha256/segments)
        // that the board flasher uses — with absolute https:// URLs into the same repository.
        return "{\"schemaVersion\":1,\"version\":\"" + version + "\",\"minVersion\":\"0.3.0\",\"channel\":\"stable\",\"notes\":\"Firmware update\"," +
               "\"releasedAt\":\"2026-12-31T12:00:00Z\",\"full_url\":\"" + fullUrl + "\",\"size\":1677648,\"sha256\":\"" + new string('b', 64) + "\"," +
               "\"app_size\":1546576,\"app_sha256\":\"" + new string('c', 64) + "\",\"app_url\":\"" + appUrl + "\"," +
               "\"segments\":[{\"offset\":0,\"size\":20912,\"sha256\":\"" + new string('d', 64) + "\"}]," +
               "\"ota\":{\"chunk\":128,\"window\":8},\"fwVersionNumber\":75}";
    }

    private static StubHandler Routing(string? agentJson = null, string? firmwareJson = null, byte[]? setup = null)
    {
        return new StubHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url == GitHubUpdateFeed.AgentFeedUrl)
            {
                return agentJson == null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(agentJson);
            }

            if (url == GitHubUpdateFeed.FirmwareFeedUrl)
            {
                return firmwareJson == null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(firmwareJson);
            }

            if (url == SetupUrl)
            {
                return setup == null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Bytes(setup);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
    }

    // ------------------------------------------------------------------ feed constants

    [Fact]
    public void Feed_IsOneRepository_AndTheFirmwareSourceIsTheFeedUnlessOverridden()
    {
        Assert.Equal("SultanovHomeLab", GitHubUpdateFeed.Owner);
        Assert.Equal("smart-pc-on-dongle", GitHubUpdateFeed.Repository);
        Assert.Equal("main", GitHubUpdateFeed.Branch);
        Assert.Equal("https://raw.githubusercontent.com/SultanovHomeLab/smart-pc-on-dongle/main/", GitHubUpdateFeed.RawBaseUrl);
        Assert.Equal(GitHubUpdateFeed.RawBaseUrl + "updates/firmware.json", GitHubUpdateFeed.FirmwareFeedUrl);
        Assert.Equal(GitHubUpdateFeed.RawBaseUrl + "updates/agent.json", GitHubUpdateFeed.AgentFeedUrl);
        Assert.StartsWith("SmartPC/", GitHubUpdateFeed.UserAgent);
        Assert.Equal(64 * 1024, GitHubUpdateFeed.MaxAgentFeedBytes);
        Assert.Equal(TimeSpan.FromSeconds(8), GitHubUpdateFeed.FeedTimeout);

        // Empty = GitHub firmware feed; a configured value is an override (https URL or local manifest/folder).
        Assert.Equal(GitHubUpdateFeed.FirmwareFeedUrl, GitHubUpdateFeed.ResolveFirmwareSource(null));
        Assert.Equal(GitHubUpdateFeed.FirmwareFeedUrl, GitHubUpdateFeed.ResolveFirmwareSource(string.Empty));
        Assert.Equal(GitHubUpdateFeed.FirmwareFeedUrl, GitHubUpdateFeed.ResolveFirmwareSource("   "));
        Assert.Equal("https://example.org/updates/firmware.json", GitHubUpdateFeed.ResolveFirmwareSource("  https://example.org/updates/firmware.json  "));
        Assert.Equal(@"C:\releases\0.7.5", GitHubUpdateFeed.ResolveFirmwareSource(@"C:\releases\0.7.5"));
        // A non-HTTPS override is returned as-is; the callers must refuse it (FirmwareUpdate.IsRemoteUrl && !IsHttpsUrl).
        Assert.Equal("http://example.org/firmware.json", GitHubUpdateFeed.ResolveFirmwareSource("http://example.org/firmware.json"));
    }

    // ------------------------------------------------------------------ agent feed parser

    [Fact]
    public void AgentFeed_ParsesValidFeed_WithAndWithoutTheOptionalExe()
    {
        var sha = new string('a', 64);
        var info = AgentUpdateFeed.TryParse(AgentJson("0.7.8", 63_000_000, sha), out var error);
        Assert.NotNull(info);
        Assert.Equal(string.Empty, error);
        Assert.Equal(1, info!.SchemaVersion);
        Assert.Equal("0.7.8", info.Version);
        Assert.Equal("Agent update", info.Notes);
        Assert.Equal(SetupUrl, info.SetupUrl);
        Assert.Null(info.SetupFallbackUrl); // v0.7.9: the optional fallback mirror is absent in the 0.7.7/0.7.8-shaped feed
        Assert.Equal(63_000_000, info.SetupSize);
        Assert.Equal(sha, info.SetupSha256);
        Assert.Null(info.ExeUrl);
        Assert.Null(info.ExeSize);
        Assert.Null(info.ExeSha256);

        // Upper-case SHA is normalised; unknown fields are ignored; the optional exe trio is accepted when complete.
        var exeSha = new string('B', 64);
        var withExe = AgentJson("0.7.8", 63_000_000, sha.ToUpperInvariant(),
            ",\"exe_url\":\"" + ExeUrl + "\",\"exe_size\":67526684,\"exe_sha256\":\"" + exeSha + "\",\"unknown_future_field\":{\"x\":1}");
        var parsed = AgentUpdateFeed.TryParse(withExe, out error);
        Assert.NotNull(parsed);
        Assert.Equal(sha, parsed!.SetupSha256);
        Assert.Equal(ExeUrl, parsed.ExeUrl);
        Assert.Equal(67_526_684, parsed.ExeSize);
        Assert.Equal(exeSha.ToLowerInvariant(), parsed.ExeSha256);
    }

    [Fact]
    public void AgentFeed_ParsesTheOptionalSetupFallbackUrl_AndRejectsAnInvalidOne()
    {
        // v0.7.9: setup_fallback_url is optional; a valid absolute https:// URL is kept, and the primary
        // setup_url is untouched (the downloader tries setup_url first, then the fallback).
        var sha = new string('a', 64);
        var feed = AgentJson("0.7.9", 62_830_959, sha, ",\"setup_fallback_url\":\"" + SetupUrl + "\"");
        var info = AgentUpdateFeed.TryParse(feed, out var error);
        Assert.NotNull(info);
        Assert.Equal(string.Empty, error);
        Assert.Equal(SetupUrl, info!.SetupFallbackUrl);
        Assert.Equal(SetupUrl, info.SetupUrl);

        // An empty fallback = no fallback (accepted), a non-https / garbage one → the whole feed is invalid.
        var empty = AgentUpdateFeed.TryParse(AgentJson("0.7.9", 62_830_959, sha, ",\"setup_fallback_url\":\"\""), out _);
        Assert.NotNull(empty);
        Assert.Null(empty!.SetupFallbackUrl);
        foreach (var bad in new[] { "http://example.org/setup.exe", "not a url", "ftp://example.org/setup.exe", "https://" })
        {
            var rejected = AgentUpdateFeed.TryParse(AgentJson("0.7.9", 62_830_959, sha, ",\"setup_fallback_url\":\"" + bad + "\""), out var badError);
            Assert.Null(rejected);
            Assert.Contains("setup_fallback_url", badError);
        }

        // v0.7.9 (M1 of the 0.7.9 review): the feed field itself keeps its 500-char limit (the relaxed rule is for signed
        // redirect targets only, never for the feed) — a longer https setup_fallback_url invalidates the feed.
        var longFallback = "https://raw.githubusercontent.com/SultanovHomeLab/smart-pc-on-dongle/main/releases/agent-0.7.9/" + new string('a', 520) + ".exe";
        Assert.True(longFallback.Length > AgentUpdateFeed.MaxUrlLength);
        var rejectedLong = AgentUpdateFeed.TryParse(AgentJson("0.7.9", 62_830_959, sha, ",\"setup_fallback_url\":\"" + longFallback + "\""), out var longError);
        Assert.Null(rejectedLong);
        Assert.Contains("setup_fallback_url", longError);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"schemaVersion\":2,\"version\":\"0.7.8\",\"setup_url\":\"" + SetupUrl + "\",\"setup_size\":63000000,\"setup_sha256\":\"" + SetupShaPlaceholder + "\"}")]
    [InlineData("{\"version\":\"0.7.8\",\"setup_url\":\"" + SetupUrl + "\",\"setup_size\":63000000,\"setup_sha256\":\"" + SetupShaPlaceholder + "\"}")]
    [InlineData("{\"schemaVersion\":1,\"setup_url\":\"" + SetupUrl + "\",\"setup_size\":63000000,\"setup_sha256\":\"" + SetupShaPlaceholder + "\"}")]
    [InlineData("{\"schemaVersion\":1,\"version\":\"0.7\",\"setup_url\":\"" + SetupUrl + "\",\"setup_size\":63000000,\"setup_sha256\":\"" + SetupShaPlaceholder + "\"}")]
    [InlineData("{\"schemaVersion\":1,\"version\":\"0.7.8\",\"setup_url\":\"http://example.org/setup.exe\",\"setup_size\":63000000,\"setup_sha256\":\"" + SetupShaPlaceholder + "\"}")]
    [InlineData("{\"schemaVersion\":1,\"version\":\"0.7.8\",\"setup_url\":\"https://\",\"setup_size\":63000000,\"setup_sha256\":\"" + SetupShaPlaceholder + "\"}")]
    [InlineData("{\"schemaVersion\":1,\"version\":\"0.7.8\",\"setup_url\":\"" + SetupUrl + "\",\"setup_size\":1000,\"setup_sha256\":\"" + SetupShaPlaceholder + "\"}")]
    [InlineData("{\"schemaVersion\":1,\"version\":\"0.7.8\",\"setup_url\":\"" + SetupUrl + "\",\"setup_size\":999999999,\"setup_sha256\":\"" + SetupShaPlaceholder + "\"}")]
    [InlineData("{\"schemaVersion\":1,\"version\":\"0.7.8\",\"setup_url\":\"" + SetupUrl + "\",\"setup_size\":63000000,\"setup_sha256\":\"abc\"}")]
    [InlineData("{\"schemaVersion\":1,\"version\":\"0.7.8\",\"setup_url\":\"" + SetupUrl + "\",\"setup_size\":63000000,\"setup_sha256\":\"" + SetupShaPlaceholder + "\",\"exe_url\":\"" + ExeUrl + "\"}")]
    [InlineData("{\"schemaVersion\":1,\"version\":\"0.7.8\",\"setup_url\":\"" + SetupUrl + "\",\"setup_size\":63000000,\"setup_sha256\":\"" + SetupShaPlaceholder + "\",\"exe_size\":67526684}")]
    // v0.7.8 (N4 of the 0.7.7 review): a SHA with a trailing newline must be rejected by the parser itself (\A...\z).
    [InlineData("{\"schemaVersion\":1,\"version\":\"0.7.8\",\"setup_url\":\"" + SetupUrl + "\",\"setup_size\":63000000,\"setup_sha256\":\"" + SetupShaPlaceholder + "\\n\"}")]
    [InlineData("{\"schemaVersion\":1,\"version\":\"0.7.8\",\"setup_url\":\"" + SetupUrl + "\",\"setup_size\":63000000,\"setup_sha256\":\"" + SetupShaPlaceholder + "\",\"exe_url\":\"" + ExeUrl + "\",\"exe_size\":67526684,\"exe_sha256\":\"" + SetupShaPlaceholder + "\\n\"}")]
    // v0.7.9: a non-https / malformed setup_fallback_url invalidates the feed.
    [InlineData("{\"schemaVersion\":1,\"version\":\"0.7.9\",\"setup_url\":\"" + SetupUrl + "\",\"setup_fallback_url\":\"http://example.org/setup.exe\",\"setup_size\":63000000,\"setup_sha256\":\"" + SetupShaPlaceholder + "\"}")]
    [InlineData("{\"schemaVersion\":1,\"version\":\"0.7.9\",\"setup_url\":\"" + SetupUrl + "\",\"setup_fallback_url\":\"nope\",\"setup_size\":63000000,\"setup_sha256\":\"" + SetupShaPlaceholder + "\"}")]
    public void AgentFeed_RejectsInvalidFeeds(string json)
    {
        var info = AgentUpdateFeed.TryParse(json, out var error);
        Assert.Null(info);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Sha256_IsAnchoredAtBothEnds_NoTrailingWhitespace()
    {
        // v0.7.8 (N4 of the 0.7.7 review): ^...$ in .NET also matches before a trailing "\n"; \A...\z does not. A SHA with
        // a trailing newline/space must be rejected by the parser (before, it passed parsing and only failed later as a
        // mismatch at download time).
        var sha = new string('a', 64);
        Assert.True(AgentUpdateFeed.IsValidSha256(sha));
        Assert.True(AgentUpdateFeed.IsValidSha256(sha.ToUpperInvariant()));
        Assert.False(AgentUpdateFeed.IsValidSha256(sha + "\n"));
        Assert.False(AgentUpdateFeed.IsValidSha256(sha + "\r\n"));
        Assert.False(AgentUpdateFeed.IsValidSha256(sha + " "));
        Assert.False(AgentUpdateFeed.IsValidSha256("\n" + sha));
        Assert.False(AgentUpdateFeed.IsValidSha256(sha[..63]));
        Assert.False(AgentUpdateFeed.IsValidSha256(sha + "a"));
        Assert.False(AgentUpdateFeed.IsValidSha256(null));
        Assert.False(AgentUpdateFeed.IsValidSha256(string.Empty));
    }

    [Fact]
    public void AgentFeed_AcceptsOnlyUsableHttpsUrls()
    {
        Assert.True(AgentUpdateFeed.IsUsableHttpsUrl(SetupUrl));
        Assert.False(AgentUpdateFeed.IsUsableHttpsUrl(null));
        Assert.False(AgentUpdateFeed.IsUsableHttpsUrl(""));
        Assert.False(AgentUpdateFeed.IsUsableHttpsUrl("http://example.org/setup.exe"));
        Assert.False(AgentUpdateFeed.IsUsableHttpsUrl("https://"));
        Assert.False(AgentUpdateFeed.IsUsableHttpsUrl("https://example.org/a b.exe"));
        Assert.False(AgentUpdateFeed.IsUsableHttpsUrl("https://example.org/setup.exe\nX"));
        Assert.False(AgentUpdateFeed.IsUsableHttpsUrl("https://example.org/" + new string('a', AgentUpdateFeed.MaxUrlLength)));
        Assert.False(AgentUpdateFeed.IsUsableHttpsUrl("ftp://example.org/setup.exe"));
    }

    [Fact]
    public async Task AgentFeedCheck_CarriesTheLatestEntry_EvenWhenItIsNotNewer_AndCheckAsyncExposesIt()
    {
        // v0.7.9: Latest is the parsed feed entry whether or not it is newer — "Update agent from file…"
        // compares the picked Setup with the published entry even when the installed agent is up to date. A failed
        // check has no Latest: the file then cannot be verified and the user is warned.
        var bytes = SetupBytes(1024 * 1024);
        var feed = AgentJson("0.7.9", bytes.Length, Sha256Hex(bytes));
        var handler = new StubHandler(request => request.RequestUri!.ToString() == GitHubUpdateFeed.AgentFeedUrl
            ? Json(feed)
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        var newer = await GitHubUpdateChecker.CheckAgentAsync("0.7.8", handler);
        Assert.True(newer.Checked);
        Assert.Null(newer.Error);
        Assert.Equal("0.7.9", newer.Agent!.Version);
        Assert.Equal("0.7.9", newer.Latest!.Version);
        Assert.Equal(Sha256Hex(bytes), newer.Latest.SetupSha256);

        var same = await GitHubUpdateChecker.CheckAgentAsync("0.7.9", handler);
        Assert.True(same.Checked);
        Assert.Null(same.Agent);
        Assert.Equal("0.7.9", same.Latest!.Version);

        var failed = await GitHubUpdateChecker.CheckAgentAsync("0.7.9", new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        Assert.False(failed.Checked);
        Assert.Null(failed.Agent);
        Assert.Null(failed.Latest);
        Assert.NotNull(failed.Error);

        // CheckAsync exposes the same Latest entry in the availability snapshot (the firmware feed is 404 here — the
        // agent part is independent of it).
        var check = await GitHubUpdateChecker.CheckAsync("0.7.9", "0.7.5", handler: handler);
        Assert.True(check.AgentChecked);
        Assert.Null(check.Agent);
        Assert.Equal("0.7.9", check.AgentLatest!.Version);
        Assert.Equal(Sha256Hex(bytes), check.AgentLatest.SetupSha256);
    }

    // ------------------------------------------------------------------ firmware feed shape

    [Fact]
    public void FirmwareFeed_IsTheExistingManifest_WithAbsoluteHttpsUrls()
    {
        var manifest = FirmwareUpdate.TryParse(FirmwareJson("0.7.5"), out var error);
        Assert.NotNull(manifest);
        Assert.Equal(string.Empty, error);
        Assert.Equal("0.7.5", manifest!.Version);
        Assert.Equal(AppUrl075, manifest.AppUrl);
        Assert.Equal(128, manifest.OtaChunk);
        Assert.Equal(8, manifest.OtaWindow);
        Assert.Equal(75, manifest.FwVersionNumber);
        Assert.Equal(1_546_576, manifest.AppSize);

        // Absolute https URLs stay absolute when resolved against the feed URL (the OTA download and the board
        // flasher use ResolveAppLocation/FullUrl the same way as before — only the source moved to GitHub).
        Assert.Equal(AppUrl075, FirmwareUpdate.ResolveAppLocation(GitHubUpdateFeed.FirmwareFeedUrl, manifest.AppUrl));
        Assert.True(FirmwareUpdate.IsHttpsUrl(manifest.AppUrl));
        Assert.Contains("\"full_url\":\"" + FullUrl075 + "\"", FirmwareJson("0.7.5"));
    }

    // ------------------------------------------------------------------ checker

    [Fact]
    public async Task Checker_FindsNewerAgentAndFirmware_AndAsksBothFeedsOverHttps()
    {
        var setup = SetupBytes();
        var handler = Routing(
            AgentJson("0.7.8", setup.Length, Sha256Hex(setup)),
            FirmwareJson("0.7.5"));
        var result = await GitHubUpdateChecker.CheckAsync("0.7.7", "0.7.4", handler: handler);

        Assert.NotNull(result.Agent);
        Assert.Equal("0.7.8", result.Agent!.Version);
        Assert.True(result.AgentChecked);
        Assert.Null(result.AgentError);
        Assert.NotNull(result.Firmware);
        Assert.Equal("0.7.5", result.Firmware!.Version);
        Assert.True(result.FirmwareChecked);
        Assert.Null(result.FirmwareError);
        Assert.True(result.AnyAvailable);
        Assert.Contains(GitHubUpdateFeed.AgentFeedUrl, handler.Requests);
        Assert.Contains(GitHubUpdateFeed.FirmwareFeedUrl, handler.Requests);
        Assert.All(handler.Requests, url => Assert.StartsWith("https://", url, StringComparison.Ordinal));
        Assert.All(handler.UserAgents, ua => Assert.Contains("SmartPC/", ua));
    }

    [Fact]
    public async Task Checker_FetchesBothFeedsInParallel()
    {
        // The handler answers only once BOTH feed requests are in flight. A sequential checker would wait for the first
        // response that never comes (bounded by the short timeout below) and end with errors.
        var seen = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var setupSha = new string('a', 64);
        var handler = new StubHandler(async (request, ct) =>
        {
            if (Interlocked.Increment(ref seen) == 2)
            {
                both.TrySetResult();
            }

            await both.Task.WaitAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            return request.RequestUri!.ToString() == GitHubUpdateFeed.AgentFeedUrl
                ? Json(AgentJson("0.7.8", 63_000_000, setupSha))
                : Json(FirmwareJson("0.7.5"));
        });

        var started = Stopwatch.StartNew();
        var result = await GitHubUpdateChecker.CheckAsync("0.7.7", "0.7.4", handler: handler, feedTimeout: TimeSpan.FromSeconds(5));
        started.Stop();

        Assert.NotNull(result.Agent);
        Assert.NotNull(result.Firmware);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(3), $"both feeds must be in flight together (took {started.Elapsed.TotalSeconds:0.##} s)");
    }

    [Fact]
    public async Task Checker_SameOrOlderVersion_IsCheckedButNotOffered()
    {
        var setupSha = new string('a', 64);
        var same = await GitHubUpdateChecker.CheckAsync("0.7.8", "0.7.5", handler: Routing(AgentJson("0.7.8", 63_000_000, setupSha), FirmwareJson("0.7.5")));
        Assert.True(same.AgentChecked);
        Assert.Null(same.AgentError);
        Assert.Null(same.Agent);
        Assert.True(same.FirmwareChecked);
        Assert.Null(same.FirmwareError);
        Assert.Null(same.Firmware);
        Assert.False(same.AnyAvailable);

        var older = await GitHubUpdateChecker.CheckAsync("0.7.9", "0.7.6", handler: Routing(AgentJson("0.7.7", 63_000_000, setupSha), FirmwareJson("0.7.4")));
        Assert.True(older.AgentChecked && older.FirmwareChecked);
        Assert.Null(older.Agent);
        Assert.Null(older.Firmware);
    }

    [Fact]
    public async Task Checker_CapturesFeedFailures_WithoutThrowing()
    {
        // HTTP 404 for both feeds: errors are captured, the check is not "checked", nothing throws.
        var missing = await GitHubUpdateChecker.CheckAsync("0.7.7", "0.7.4", handler: Routing());
        Assert.False(missing.AgentChecked);
        Assert.StartsWith("fetch: http_status", missing.AgentError);
        Assert.False(missing.FirmwareChecked);
        Assert.StartsWith("fetch: http_status", missing.FirmwareError);
        Assert.False(missing.AnyAvailable);

        // Broken JSON: a parse error for the agent feed; the firmware feed is still checked independently.
        var badAgent = await GitHubUpdateChecker.CheckAsync("0.7.7", "0.7.4", handler: Routing("not json", FirmwareJson("0.7.5")));
        Assert.False(badAgent.AgentChecked);
        Assert.StartsWith("parse: ", badAgent.AgentError);
        Assert.NotNull(badAgent.Firmware);
        Assert.True(badAgent.FirmwareChecked);

        // Broken firmware feed (invalid manifest: app_size out of range) — the agent result still stands.
        var setupSha = new string('a', 64);
        var brokenFirmware = await GitHubUpdateChecker.CheckAsync("0.7.7", "0.7.4", handler: Routing(AgentJson("0.7.8", 63_000_000, setupSha), FirmwareJson("0.7.5").Replace("\"app_size\":1546576", "\"app_size\":10")));
        Assert.NotNull(brokenFirmware.Agent);
        Assert.False(brokenFirmware.FirmwareChecked);
        Assert.StartsWith("parse: ", brokenFirmware.FirmwareError);

        // No connected dongle (no current firmware): the firmware feed is not fetched and is not "checked"; the
        // agent feed is still checked.
        var handler = Routing(AgentJson("0.7.8", 63_000_000, setupSha), FirmwareJson("0.7.5"));
        var noDongle = await GitHubUpdateChecker.CheckAsync("0.7.7", null, handler: handler);
        Assert.NotNull(noDongle.Agent);
        Assert.Null(noDongle.Firmware);
        Assert.False(noDongle.FirmwareChecked);
        Assert.Equal("no_firmware", noDongle.FirmwareError);
        Assert.DoesNotContain(GitHubUpdateFeed.FirmwareFeedUrl, handler.Requests);
        Assert.Contains(GitHubUpdateFeed.AgentFeedUrl, handler.Requests);
    }

    [Fact]
    public async Task Checker_Timeout_IsBoundedPerFeed_AndDoesNotThrow()
    {
        var handler = new StubHandler(async (request, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var started = Stopwatch.StartNew();
        var result = await GitHubUpdateChecker.CheckAsync("0.7.7", "0.7.4", handler: handler, feedTimeout: TimeSpan.FromMilliseconds(150));
        started.Stop();

        Assert.False(result.AgentChecked);
        Assert.StartsWith("fetch: timeout", result.AgentError);
        Assert.False(result.FirmwareChecked);
        Assert.StartsWith("fetch: timeout", result.FirmwareError);
        Assert.False(result.AnyAvailable);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), $"the check must respect the feed timeout (took {started.Elapsed.TotalSeconds:0.##} s)");
    }

    [Fact]
    public async Task Checker_FirmwareSourceOverride_LocalManifest_IsUsed_AndNonHttpsRemoteIsRefused()
    {
        using var dir = new TempDir();
        var manifestPath = Path.Combine(dir.Path, "smartpc-manifest.json");
        File.WriteAllText(manifestPath, FirmwareJson("0.7.9", appUrl: "smartpc-0.7.9.bin", fullUrl: "smartpc-full-0.7.9.bin"));

        // Local override (a manifest file or its release folder): parsed from disk, no HTTP at all.
        var byFile = await GitHubUpdateChecker.CheckFirmwareAsync("0.7.4", manifestPath, handler: new StubHandler(_ => throw new InvalidOperationException("must not be called")));
        Assert.True(byFile.Checked);
        Assert.Equal("0.7.9", byFile.Firmware!.Version);
        var byDir = await GitHubUpdateChecker.CheckFirmwareAsync("0.7.4", dir.Path, handler: new StubHandler(_ => throw new InvalidOperationException("must not be called")));
        Assert.True(byDir.Checked);
        Assert.Equal("0.7.9", byDir.Firmware!.Version);

        // A missing local manifest is an error (not an exception).
        var missing = await GitHubUpdateChecker.CheckFirmwareAsync("0.7.4", Path.Combine(dir.Path, "nope.json"));
        Assert.False(missing.Checked);
        Assert.Equal("missing", missing.Error);

        // A plain http:// override is refused before any request (HTTPS-only).
        var never = new StubHandler(_ => throw new InvalidOperationException("must not be called"));
        var insecure = await GitHubUpdateChecker.CheckFirmwareAsync("0.7.4", "http://example.org/updates/firmware.json", handler: never);
        Assert.False(insecure.Checked);
        Assert.Equal("insecure_source", insecure.Error);
        Assert.Empty(never.Requests);

        // An https override IS used instead of the GitHub feed.
        var handler = new StubHandler(_ => Json(FirmwareJson("0.7.9")));
        var remote = await GitHubUpdateChecker.CheckFirmwareAsync("0.7.4", "https://example.org/updates/firmware.json", handler: handler);
        Assert.True(remote.Checked);
        Assert.Equal("0.7.9", remote.Firmware!.Version);
        Assert.Equal(new[] { "https://example.org/updates/firmware.json" }, handler.Requests);
    }

    // ------------------------------------------------------------------ installer: download + verify

    [Fact]
    public async Task Installer_DownloadsVerifiesAndCachesTheSetup()
    {
        var bytes = SetupBytes();
        var sha = Sha256Hex(bytes);
        var info = AgentUpdateFeed.TryParse(AgentJson("0.7.8", bytes.Length, sha), out _)!;
        var log = new RecordingLogger();
        using var dir = new TempDir();
        var handler = Routing(setup: bytes);

        // v0.7.9: the multi-part downloader probes Range first: GET bytes=0-0 (200 here — the stub ignores
        // Range → single stream), then one plain GET. Both go to the same SetupUrl.
        var path = await AgentUpdateInstaller.DownloadVerifiedSetupAsync(info, log, dir.Path, handler);
        Assert.Equal(Path.Combine(dir.Path, "SmartPC-Setup-0.7.8.exe"), path);
        Assert.True(File.Exists(path));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.False(File.Exists(path + ".part"));
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal(SetupUrl, r));
        Assert.Contains("AGENT_UPDATE download start", log.All);
        Assert.Contains("AGENT_UPDATE download done", log.All);

        // A verified file is reused: a second call does not touch the network.
        var never = new StubHandler(_ => throw new InvalidOperationException("must not be called"));
        var again = await AgentUpdateInstaller.DownloadVerifiedSetupAsync(info, log, dir.Path, never);
        Assert.Equal(path, again);
        Assert.Empty(never.Requests);
        Assert.Contains("AGENT_UPDATE cached", log.All);
    }

    [Fact]
    public async Task Installer_RejectsWrongSizeOrSha_AndLeavesNoPartialFile()
    {
        var bytes = SetupBytes();
        var sha = Sha256Hex(bytes);
        using var dir = new TempDir();

        // Served file is shorter than the feed says → size_mismatch, nothing left behind.
        var info = AgentUpdateFeed.TryParse(AgentJson("0.7.8", bytes.Length, sha), out _)!;
        var log = new RecordingLogger();
        var shorter = bytes[..(bytes.Length - 1)];
        var sizeEx = await Assert.ThrowsAsync<AgentUpdateException>(() =>
            AgentUpdateInstaller.DownloadVerifiedSetupAsync(info, log, dir.Path, Routing(setup: shorter)));
        Assert.Equal("size_mismatch", sizeEx.Code);
        Assert.False(File.Exists(Path.Combine(dir.Path, "SmartPC-Setup-0.7.8.exe")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "SmartPC-Setup-0.7.8.exe.part")));
        Assert.Contains("AGENT_UPDATE download failed code=size_mismatch", log.All);
        Assert.Contains("code=size_mismatch", log.All);

        // Same size, different bytes → sha_mismatch (the feed's SHA-256 is the authority), nothing left behind.
        var wrongBytes = SetupBytes(seed: 9);
        var shaEx = await Assert.ThrowsAsync<AgentUpdateException>(() =>
            AgentUpdateInstaller.DownloadVerifiedSetupAsync(info, log, dir.Path, Routing(setup: wrongBytes)));
        Assert.Equal("sha_mismatch", shaEx.Code);
        Assert.False(File.Exists(Path.Combine(dir.Path, "SmartPC-Setup-0.7.8.exe")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "SmartPC-Setup-0.7.8.exe.part")));
        Assert.Contains("AGENT_UPDATE download failed code=sha_mismatch", log.All);

        // The server sends more than the feed's setup_size → Content-Length / the streamed cap disagree with the feed →
        // "size_mismatch" (the downloader verifies the exact size; nothing is moved into place).
        var longer = SetupBytes(bytes.Length + 16);
        var bigEx = await Assert.ThrowsAsync<AgentUpdateException>(() =>
            AgentUpdateInstaller.DownloadVerifiedSetupAsync(info, log, dir.Path, Routing(setup: longer)));
        Assert.Equal("size_mismatch", bigEx.Code);
        Assert.False(File.Exists(Path.Combine(dir.Path, "SmartPC-Setup-0.7.8.exe")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "SmartPC-Setup-0.7.8.exe.part")));
    }

    [Fact]
    public async Task Installer_RejectsInsecureUrlAndBadInfo_WithoutAnyRequest()
    {
        var bytes = SetupBytes();
        var sha = Sha256Hex(bytes);
        using var dir = new TempDir();
        var log = new RecordingLogger();
        var never = new StubHandler(_ => throw new InvalidOperationException("must not be called"));

        // Plain http:// Setup URL → "insecure" before any request. (The feed parser already refuses such a feed; here
        // the installer's own guard is exercised with an info object built directly.)
        var info = new AgentUpdateInfo { Version = "0.7.8", SetupUrl = "http://example.org/setup.exe", SetupSize = bytes.Length, SetupSha256 = sha };
        var insecure = await Assert.ThrowsAsync<AgentUpdateException>(() =>
            AgentUpdateInstaller.DownloadVerifiedSetupAsync(info, log, dir.Path, never));
        Assert.Equal("insecure", insecure.Code);

        // Invalid info (bad SHA / size out of range / bad version) → "bad_info".
        var badSha = new AgentUpdateInfo { Version = "0.7.8", SetupUrl = SetupUrl, SetupSize = bytes.Length, SetupSha256 = "abc" };
        Assert.Equal("bad_info", (await Assert.ThrowsAsync<AgentUpdateException>(() =>
            AgentUpdateInstaller.DownloadVerifiedSetupAsync(badSha, log, dir.Path, never))).Code);
        var badSize = new AgentUpdateInfo { Version = "0.7.8", SetupUrl = SetupUrl, SetupSize = 100, SetupSha256 = sha };
        Assert.Equal("bad_info", (await Assert.ThrowsAsync<AgentUpdateException>(() =>
            AgentUpdateInstaller.DownloadVerifiedSetupAsync(badSize, log, dir.Path, never))).Code);
        var badVersion = new AgentUpdateInfo { Version = "next", SetupUrl = SetupUrl, SetupSize = bytes.Length, SetupSha256 = sha };
        Assert.Equal("bad_info", (await Assert.ThrowsAsync<AgentUpdateException>(() =>
            AgentUpdateInstaller.DownloadVerifiedSetupAsync(badVersion, log, dir.Path, never))).Code);
        Assert.Empty(never.Requests);
    }

    [Fact]
    public async Task Installer_Timeout_IsMappedToTimeout_AndLeavesNoFile()
    {
        var bytes = SetupBytes();
        var info = AgentUpdateFeed.TryParse(AgentJson("0.7.8", bytes.Length, Sha256Hex(bytes)), out _)!;
        using var dir = new TempDir();
        var log = new RecordingLogger();
        var handler = new StubHandler(async (request, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        // v0.7.9: the timeout is the per-request IDLE timeout (no byte for that long → the request is
        // retried; 3 attempts, then the mirror fails). The old whole-download 300 s timeout is gone; the overall
        // deadline is 15 min. retryDelay keeps the 3 attempts fast in the test.
        var started = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<AgentUpdateException>(() =>
            AgentUpdateInstaller.DownloadVerifiedSetupAsync(info, log, dir.Path, handler, timeout: TimeSpan.FromMilliseconds(150), retryDelay: TimeSpan.FromMilliseconds(1)));
        started.Stop();
        Assert.Equal("timeout", ex.Code);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), $"the download must respect its timeout (took {started.Elapsed.TotalSeconds:0.##} s)");
        Assert.False(File.Exists(Path.Combine(dir.Path, "SmartPC-Setup-0.7.8.exe")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "SmartPC-Setup-0.7.8.exe.part")));
        Assert.Empty(Directory.GetFiles(dir.Path));
        Assert.Contains("AGENT_UPDATE download failed code=timeout", log.All);
        Assert.Equal(3, handler.Requests.Count); // 3 probe attempts of the same Range: bytes=0-0, all to the primary URL
        Assert.All(handler.Requests, r => Assert.Equal(SetupUrl, r));
    }

    // ------------------------------------------------------------------ installer: launch

    [Fact]
    public void Installer_SilentStartInfo_UsesTheRequiredArgumentsAndRunAs()
    {
        using var dir = new TempDir();
        var setupPath = Path.Combine(dir.Path, "SmartPC-Setup-0.7.8.exe");
        File.WriteAllBytes(setupPath, new byte[] { 1 });

        var psi = AgentUpdateInstaller.CreateSetupStartInfo(setupPath);
        Assert.Equal(setupPath, psi.FileName);
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", psi.Arguments);
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", AgentUpdateInstaller.SilentArguments);
        Assert.True(psi.UseShellExecute);
        Assert.Equal("runas", psi.Verb);
        Assert.Equal(dir.Path, psi.WorkingDirectory);
        Assert.Equal("SmartPC-Setup-0.7.8.exe", AgentUpdateInstaller.SetupFileName("0.7.8"));
    }

    [Fact]
    public void Installer_TryLaunch_MapsSuccessAndFailures_WithoutStartingAnything()
    {
        using var dir = new TempDir();
        var setupPath = Path.Combine(dir.Path, "SmartPC-Setup-0.7.8.exe");
        File.WriteAllBytes(setupPath, new byte[] { 1 });

        // Success: the injectable starter receives the silent runas start info; the returned process is disposed.
        ProcessStartInfo? seen = null;
        var ok = AgentUpdateInstaller.TryLaunch(setupPath, psi =>
        {
            seen = psi;
            return Process.GetCurrentProcess();
        }, out var error);
        Assert.True(ok);
        Assert.Equal(string.Empty, error);
        Assert.NotNull(seen);
        Assert.Equal("runas", seen!.Verb);
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", seen.Arguments);

        // The user declined the UAC prompt (Win32 error 1223) → "uac_cancelled"; the old version stays installed.
        var cancelled = AgentUpdateInstaller.TryLaunch(setupPath, _ => throw new Win32Exception(1223), out error);
        Assert.False(cancelled);
        Assert.Equal("uac_cancelled", error);

        // Any other launch failure → "launch_failed".
        var failed = AgentUpdateInstaller.TryLaunch(setupPath, _ => throw new Win32Exception(2), out error);
        Assert.False(failed);
        Assert.Equal("launch_failed", error);
        Assert.Equal("launch_failed", AgentUpdateInstaller.TryLaunch(setupPath, _ => null, out error) == false ? error : "unexpected");

        // A missing file is never launched.
        var never = false;
        var missing = AgentUpdateInstaller.TryLaunch(Path.Combine(dir.Path, "absent.exe"), _ => { never = true; return null; }, out error);
        Assert.False(missing);
        Assert.Equal("missing_setup", error);
        Assert.False(never);
    }

    // ------------------------------------------------------------------ pure rules + schedule

    [Fact]
    public void AgentUpdateRules_RequireANewerAgent_Service_AndNoBusyWork()
    {
        Assert.True(AgentUpdateRules.ButtonEnabled(serviceReady: true, busy: false, otaPolling: false, otaRunning: false, agentBusy: false, hasUpdate: true));
        Assert.False(AgentUpdateRules.ButtonEnabled(serviceReady: false, false, false, false, false, true));
        Assert.False(AgentUpdateRules.ButtonEnabled(true, busy: true, false, false, false, true));
        Assert.False(AgentUpdateRules.ButtonEnabled(true, false, otaPolling: true, false, false, true));
        Assert.False(AgentUpdateRules.ButtonEnabled(true, false, false, otaRunning: true, false, true));
        Assert.False(AgentUpdateRules.ButtonEnabled(true, false, false, false, agentBusy: true, true));
        Assert.False(AgentUpdateRules.ButtonEnabled(true, false, false, false, false, hasUpdate: false));

        Assert.True(AgentUpdateRules.CanStart(built: true, serviceReady: true, busy: false, otaPolling: false, otaRunning: false, agentBusy: false, hasUpdate: true));
        Assert.False(AgentUpdateRules.CanStart(false, true, false, false, false, false, true));
        Assert.False(AgentUpdateRules.CanStart(true, false, false, false, false, false, true));
        Assert.False(AgentUpdateRules.CanStart(true, true, true, false, false, false, true));
        Assert.False(AgentUpdateRules.CanStart(true, true, false, true, false, false, true));
        Assert.False(AgentUpdateRules.CanStart(true, true, false, false, true, false, true));
        Assert.False(AgentUpdateRules.CanStart(true, true, false, false, false, true, true));
        Assert.False(AgentUpdateRules.CanStart(true, true, false, false, false, false, false));

        // Firmware OTA being blocked over Wi‑Fi (old firmware) is deliberately NOT a parameter: the agent installer is
        // independent of the dongle, so the rule has no "otaBlocked" term (a regression here would disable the button).
        var src = ReadSource("agent", "src", "AlicePC.Core", "Update", "GitHubUpdate.cs");
        var rules = src[src.IndexOf("public static class AgentUpdateRules", StringComparison.Ordinal)..];
        Assert.DoesNotContain("otaBlocked", rules[..rules.IndexOf("AutoUpdateSchedule", StringComparison.Ordinal)]);
    }

    [Fact]
    public void AutoUpdateSchedule_FirstCheckAfter15s_ThenEvery6h_AndNeverWhileBusyOrExiting()
    {
        Assert.Equal(15_000, AutoUpdateSchedule.FirstCheckDelayMs);
        Assert.Equal(6 * 60 * 60 * 1000, AutoUpdateSchedule.IntervalMs);
        Assert.True(AutoUpdateSchedule.ShouldStart(busy: false, exiting: false));
        Assert.False(AutoUpdateSchedule.ShouldStart(busy: true, exiting: false));
        Assert.False(AutoUpdateSchedule.ShouldStart(busy: false, exiting: true));
        Assert.False(AutoUpdateSchedule.ShouldStart(busy: true, exiting: true));
    }

    // ------------------------------------------------------------------ static wiring checks (UI / tray)

    [Fact]
    public void SettingsForm_UpdateTab_HasNoSourceRowOrLogBox_ChecksGitHubFeeds_AndNeverInstallsTheAgentWithoutConfirmation()
    {
        var form = ReadSource("agent", "src", "AlicePC.App", "Tray", "SettingsForm.cs");

        // The "Update location" row, its text box and the "Browse…" button are gone; the config override is only
        // preserved when saving and used for the check and the flash wizard's manifest option.
        Assert.DoesNotContain("_txtUpdateSource", form);
        Assert.DoesNotContain("_btnUpdateBrowse", form);
        Assert.DoesNotContain("BrowseUpdateSource", form);
        Assert.DoesNotContain("T(\"update.source\")", form);
        Assert.DoesNotContain("T(\"update.browse\")", form);
        Assert.DoesNotContain("update.sourceNote", form);
        Assert.DoesNotContain("update.sourceMissing", form);
        Assert.Contains("Update = new UpdateConfig { Source = (_config.Update?.Source ?? string.Empty).Trim() }", form);
        Assert.True(CountOf(form, "GitHubUpdateFeed.ResolveFirmwareSource(_config.Update?.Source)") >= 2,
            "the Check for updates flow AND the flash wizard's manifest option must use the effective source (config override or the GitHub feed)");

        // The log text box (user decision 31.12 ~11:30) is removed completely — not moved, not hidden: no control, no
        // SetUpdateInfo helper, no placeholder. Results go to the status line / OTA progress caption / dialogs / log.
        Assert.DoesNotContain("_txtUpdateInfo", form);
        Assert.DoesNotContain("SetUpdateInfo", form);
        Assert.Contains("_lblUpdateAvailable = AddWrappedLabel(", form);
        Assert.Contains("T(\"update.allUpToDate\")", form);
        Assert.Contains("T(\"update.available\", string.Join(\" · \", parts))", form);
        Assert.Contains("T(\"update.checking\")", form);
        Assert.Contains("private void UpdateStatusLine()", form);
        // v0.7.8 (m3 of the 0.7.7 review): FinishUpdateCheck gained noticeText/noticeColor (short status-line notices).
        Assert.Contains("private void FinishUpdateCheck(StringBuilder info, bool userInitiated, bool error, string? errorText = null, string? noticeText = null, Color? noticeColor = null)", form);

        // "Check for updates" checks the GitHub agent feed first, then the GitHub firmware feed; the button passes
        // userInitiated: true (details dialog), the automatic calls do not.
        var checkStart = form.IndexOf("private async Task CheckUpdatesAsync(bool userInitiated = false)", StringComparison.Ordinal);
        var agentCheck = form.IndexOf("GitHubUpdateChecker.CheckAgentAsync(", checkStart, StringComparison.Ordinal);
        var firmwareFetch = form.IndexOf("FirmwareHttp.GetBytesAsync(", checkStart, StringComparison.Ordinal);
        Assert.True(checkStart > 0 && agentCheck > checkStart && firmwareFetch > agentCheck, "the agent feed is checked first and independently of the firmware feed");
        Assert.Contains("CheckUpdatesAsync(userInitiated: true)", form);
        Assert.Contains("GitHubUpdateChecker.CheckAgentAsync(currentAgent)", form);

        // "Update agent": enabled only via AgentUpdateRules; the confirmation (DialogForm.Ask) comes BEFORE the
        // download, the size/SHA verification (DownloadVerifiedSetupAsync) comes BEFORE the silent launch — no silent
        // install and nothing is started before it is verified.
        var updateAgentStart = form.IndexOf("private async Task UpdateAgentAsync()", StringComparison.Ordinal);
        Assert.True(updateAgentStart > 0);
        var ask = form.IndexOf("DialogForm.Ask(", updateAgentStart, StringComparison.Ordinal);
        // v0.7.9: the call now passes the progress callback (the status line shows "Downloading: NN% (X / Y)").
        var download = form.IndexOf("AgentUpdateInstaller.DownloadVerifiedSetupAsync(info, _log, progress: progress)", updateAgentStart, StringComparison.Ordinal);
        var launch = form.IndexOf("AgentUpdateInstaller.TryLaunch(path", updateAgentStart, StringComparison.Ordinal);
        Assert.True(ask > updateAgentStart && download > ask && launch > download, "confirm → download+verify → launch");
        Assert.Contains("AgentUpdateRules.CanStart(", form);
        Assert.Contains("AgentUpdateRules.ButtonEnabled(serviceReady, _busy, _otaPolling, otaRunning, agentBusy, _agentUpdate != null)", form);
        Assert.Contains("T(\"update.agentApply\")", form);
        Assert.Contains("T(\"update.agentConfirm\", info.Version, info.SetupSize)", form);
        Assert.Contains("SetUpdateMessage(T(\"update.agentDownloading\", info.Version), UiTheme.Muted)", form);
        // Every installer/launcher failure code maps to its own plain-language message.
        foreach (var code in new[] { "download", "timeout", "sha_mismatch", "size_mismatch", "io", "insecure", "bad_info", "cancelled", "uac_cancelled", "launch_failed", "missing_setup" })
        {
            Assert.Contains("\"" + code + "\" => \"update.agentErr." + code + "\",", form);
        }

        // The status line is updated by the tray's background result; a newer firmware known from the background check
        // triggers the full check when the Update tab opens (to prepare the verified image for "Update firmware").
        Assert.Contains("public void ApplyUpdateAvailability(UpdateAvailability result)", form);
        Assert.Contains("_firmwareAvailable != null && _updateCandidate == null", form);

        // The old info-box texts are not silently dropped: removed only where the status line / dialog / progress now
        // carry them — the firmware result still uses the dialog texts (found/notes/ready/readyReinstall) and the
        // OTA result keeps its dialog (update.done / update.aborted / update.failed) and the progress caption.
        Assert.Contains("T(reinstall ? \"update.readyReinstall\" : \"update.ready\", manifest.Version)", form);
        Assert.Contains("T(\"update.found\", manifest.Version, manifest.AppSize, manifest.AppSha256)", form);
        Assert.Contains("T(\"update.notes\", humanNotes)", form);
        Assert.Contains("T(\"update.done\", last.TargetVersion ?? \"?\", last.CurrentVersion ?? \"?\")", form);
        Assert.Contains("T(\"update.fileInfo\", Path.GetFileName(path), version, bytes.LongLength, sha)", form);
    }

    [Fact]
    public void Tray_BackgroundAutoCheck_IsNonBlockingSilent_AndHandsTheSnapshotToTheWindow()
    {
        var tray = ReadSource("agent", "src", "AlicePC.App", "Tray", "TrayAppContext.cs");

        // Schedule: first check 15 s after the tray starts, then every 6 h — from the shared pure schedule constants.
        Assert.Contains("new System.Windows.Forms.Timer { Interval = AutoUpdateSchedule.FirstCheckDelayMs }", tray);
        Assert.Contains("new System.Windows.Forms.Timer { Interval = AutoUpdateSchedule.IntervalMs }", tray);
        Assert.Contains("if (!AutoUpdateSchedule.ShouldStart(_autoUpdateBusy, _exiting))", tray);

        // Non-blocking: the check runs on a thread-pool thread (Task.Run) and the result is posted back to the UI
        // context (_ui.Post). The status polling timer (_timer, 1200 ms) is untouched.
        var start = tray.IndexOf("private void StartAutoUpdateCheck()", StringComparison.Ordinal);
        Assert.True(start > 0);
        var body = tray[start..];
        var taskRun = body.IndexOf("_ = Task.Run(async () =>", StringComparison.Ordinal);
        var check = body.IndexOf("await GitHubUpdateChecker.CheckAsync(currentAgent, currentFirmware, firmwareSourceOverride)", StringComparison.Ordinal);
        var post = body.IndexOf("_ui.Post(_ =>", StringComparison.Ordinal);
        Assert.True(taskRun > 0 && check > taskRun && post > check, "the network check runs in Task.Run and posts the result back");
        Assert.Contains("_autoUpdateBusy = false;", body);
        Assert.Contains("_updateAvailability = result;", body);
        Assert.Contains("_settingsForm.ApplyUpdateAvailability(result);", body);
        Assert.Contains("new SettingsForm(_pipe, _dataDir, _log, () => _ = RefreshAsync(), tab, _mockFlash, _mockFlashScenario, _updateAvailability)", tray);

        // Silent: the auto-check never shows a dialog and NEVER installs anything — no installer / launch call in the
        // tray, and the whole file has no UpdateAgentAsync / DownloadVerifiedSetupAsync / TryLaunch / DialogForm call
        // in the auto-check body.
        Assert.DoesNotContain("AgentUpdateInstaller", tray);
        Assert.DoesNotContain("DownloadVerifiedSetupAsync", tray);
        Assert.DoesNotContain("TryLaunch", tray);
        var end = body.IndexOf("private string CurrentLanguage", StringComparison.Ordinal);
        Assert.True(end > 0);
        var autoCheckBody = body[..end];
        Assert.DoesNotContain("DialogForm", autoCheckBody);
        Assert.DoesNotContain("VERYSILENT", autoCheckBody);
        Assert.DoesNotContain("ShowMessage", autoCheckBody);
        Assert.Contains("UPDATE auto-check:", tray);
        Assert.Contains("UPDATE auto-check failed:", tray);

        // update.source in config.json is read fresh as the override; empty = GitHub feed (handled by the checker).
        Assert.Contains("firmwareSourceOverride = cfg.Update?.Source;", tray);
        Assert.DoesNotContain("cfg.Update.Source", tray);
        Assert.Contains("_updateStartTimer?.Stop();", tray);
        Assert.Contains("_updateTimer?.Stop();", tray);
    }

    // ------------------------------------------------------------------ helpers

    private static int CountOf(string text, string fragment)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(fragment, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += fragment.Length;
        }

        return count;
    }

    /// <summary>Reads a repository source file (searched upward from the test binary, like WindowChromeRulesTests).</summary>
    private static string ReadSource(params string[] relativeParts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(relativeParts).ToArray());
            if (File.Exists(candidate))
            {
                // Normalised line endings: the source files may be CRLF on Windows and the checks below use "\n".
                return File.ReadAllText(candidate).Replace("\r\n", "\n").Replace("\r", "\n");
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Source file not found: {string.Join("/", relativeParts)} (searched up from {AppContext.BaseDirectory})");
    }
}
