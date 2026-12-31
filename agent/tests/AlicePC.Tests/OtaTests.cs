using System.Text;
using System.Reflection;
using AlicePC.Agent;
using AlicePC.Config;
using AlicePC.Protocol;
using AlicePC.Update;
using Xunit;

namespace AlicePC.Tests;

/// <summary>v0.3.0: OTA manifest/image/protocol helpers.</summary>
public class FirmwareUpdateTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static string ManifestJson(string version = "0.3.1", long appSize = 70000, string appSha = Sha, string appUrl = "smartpc-0.3.1.bin", string minVersion = "0.3.0", int schema = 1, int chunk = 128, int window = 8) =>
        $$"""
        {
          "schemaVersion": {{schema}},
          "product": "Smart PC On Dongle",
          "version": "{{version}}",
          "fwVersionNumber": 4,
          "minVersion": "{{minVersion}}",
          "channel": "stable",
          "releasedAt": "2026-12-29T14:57:04Z",
          "notes": "test release",
          "size": 1655440,
          "sha256": "{{Sha}}",
          "full_url": "smartpc-full-0.3.1.bin",
          "app_size": {{appSize}},
          "app_sha256": "{{appSha}}",
          "app_url": "{{appUrl}}",
          "ota": { "chunk": {{chunk}}, "window": {{window}}, "proto": 2, "capability": "ota=1", "firstOtaVersion": "0.3.0" }
        }
        """;

    [Fact]
    public void Manifest_ParsesCanonicalSchemaV1_AndUsesAppFieldsForOta()
    {
        var valid = FirmwareUpdate.TryParse(ManifestJson(), out var validError);
        Assert.NotNull(valid);
        Assert.Empty(validError);
        Assert.Equal("0.3.1", valid!.Version);
        Assert.Equal("0.3.0", valid.MinVersion);
        Assert.Equal(70000, valid.AppSize);
        Assert.Equal(Sha, valid.AppSha256);
        Assert.Equal("smartpc-0.3.1.bin", valid.AppUrl);
        Assert.Equal(128, valid.OtaChunk);
        Assert.Equal(8, valid.OtaWindow);
        Assert.Equal("test release", valid.Notes);
        Assert.Equal(4, valid.FwVersionNumber);
    }

    [Fact]
    public void Manifest_RejectsBadSchemaShaSizeVersionAndChunk()
    {
        Assert.Null(FirmwareUpdate.TryParse("{ not json", out var err1));
        Assert.NotEmpty(err1);
        Assert.Null(FirmwareUpdate.TryParse(ManifestJson(schema: 2), out _));
        Assert.Null(FirmwareUpdate.TryParse(ManifestJson(version: "bad"), out _));
        Assert.Null(FirmwareUpdate.TryParse(ManifestJson(version: "1.2"), out _));
        Assert.Null(FirmwareUpdate.TryParse(ManifestJson(appSize: 1000), out _));
        Assert.Null(FirmwareUpdate.TryParse(ManifestJson(appSize: 0x1E0001), out _));
        Assert.Null(FirmwareUpdate.TryParse(ManifestJson(appSha: "abc"), out _));
        Assert.Null(FirmwareUpdate.TryParse(ManifestJson(appUrl: ""), out _));
        Assert.Null(FirmwareUpdate.TryParse(ManifestJson(chunk: 129), out _));
        Assert.Null(FirmwareUpdate.TryParse(ManifestJson(chunk: 0), out _));
        Assert.Null(FirmwareUpdate.TryParse(ManifestJson(window: 0), out _));
        Assert.Null(FirmwareUpdate.TryParse(ManifestJson(window: 17), out _));
        Assert.Null(FirmwareUpdate.TryParse(ManifestJson(minVersion: "x"), out _));

        // 0.3.0-style manifest (chunk 120, no window) stays valid: window defaults to 1 (stop-and-wait).
        var old = FirmwareUpdate.TryParse(ManifestJson(chunk: 120, window: 1), out _);
        Assert.NotNull(old);
        Assert.Equal(120, old!.OtaChunk);
        Assert.Equal(1, old.OtaWindow);
    }

    [Fact]
    public void ResolveManifestAndAppLocations_LocalAndHttp()
    {
        var dir = Path.Combine(Path.GetTempPath(), "alicepc-manifest-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.Equal(Path.Combine(dir, "smartpc-manifest.json"), FirmwareUpdate.ResolveManifestLocation(dir));
            var manifestPath = Path.Combine(dir, "smartpc-manifest.json");
            Assert.Equal(manifestPath, FirmwareUpdate.ResolveManifestLocation(manifestPath));
            Assert.Equal(Path.Combine(dir, "smartpc-0.3.1.bin"), FirmwareUpdate.ResolveAppLocation(manifestPath, "smartpc-0.3.1.bin"));
            Assert.Equal(Path.Combine(dir, "sub", "app.bin"), FirmwareUpdate.ResolveAppLocation(manifestPath, "sub/app.bin"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }

        const string manifestUrl = "https://example.org/releases/smartpc-manifest.json";
        Assert.Equal(manifestUrl, FirmwareUpdate.ResolveManifestLocation(manifestUrl));
        Assert.Equal("https://example.org/releases/smartpc-0.3.1.bin", FirmwareUpdate.ResolveAppLocation(manifestUrl, "smartpc-0.3.1.bin"));
        Assert.Equal("https://cdn.example.org/x/app.bin", FirmwareUpdate.ResolveAppLocation(manifestUrl, "https://cdn.example.org/x/app.bin"));
    }

    [Fact]
    public void Versions_CompareSemantically()
    {
        Assert.True(FirmwareVersions.IsNewer("0.3.1", "0.3.0"));
        Assert.True(FirmwareVersions.IsNewer("0.4.0", "0.3.9"));
        Assert.True(FirmwareVersions.IsNewer("1.0.0", "0.99.99"));
        Assert.False(FirmwareVersions.IsNewer("0.3.0", "0.3.0"));
        Assert.False(FirmwareVersions.IsNewer("0.3.0", "0.3.1"));
        Assert.False(FirmwareVersions.IsNewer("0.2.9", "0.3.0"));
        Assert.Equal(0, FirmwareVersions.Compare("0.3.0", "0.3.0"));
        Assert.True(FirmwareVersions.IsNewer("0.10.0", "0.9.9"));
    }

    [Fact]
    public void EspAppImage_ReadsVersionAndProject_AndRejectsForeignImage()
    {
        var image = OtaTestData.BuildImage("0.3.1");
        Assert.True(EspAppImage.TryReadInfo(image, out var version, out var project));
        Assert.Equal("0.3.1", version);
        Assert.Equal("alice_matter", project);

        var zeros = new byte[image.Length];
        Assert.False(EspAppImage.TryReadInfo(zeros, out _, out _));

        var foreign = OtaTestData.BuildImage("0.3.1", project: "other_project");
        Assert.True(EspAppImage.TryReadInfo(foreign, out _, out var foreignProject));
        Assert.Equal("other_project", foreignProject);
        Assert.NotEqual(EspAppImage.ProjectName, foreignProject);

        var tiny = new byte[16];
        Assert.False(EspAppImage.TryReadInfo(tiny, out _, out _));
    }

    [Fact]
    public void RemoteUrl_Classification_HttpIsNotHttps()
    {
        // v0.3.1 (review 0.3.0 m1): remote sources are recognised as URLs; only https:// is accepted for fetching.
        Assert.True(FirmwareUpdate.IsRemoteUrl("https://example.org/releases/smartpc-manifest.json"));
        Assert.True(FirmwareUpdate.IsRemoteUrl("HTTP://example.org/x"));
        Assert.True(FirmwareUpdate.IsHttpsUrl("https://example.org/x"));
        Assert.False(FirmwareUpdate.IsHttpsUrl("http://example.org/x"));
        Assert.False(FirmwareUpdate.IsRemoteUrl(@"C:\updates\smartpc-manifest.json"));
        // A plain-http source is still a URL (so the UI/fetcher can refuse it) and is never treated as a local path.
        Assert.Equal("http://example.org/smartpc-manifest.json", FirmwareUpdate.ResolveManifestLocation("http://example.org/smartpc-manifest.json"));
        Assert.Equal("http://cdn.example.org/app.bin", FirmwareUpdate.ResolveAppLocation("http://example.org/smartpc-manifest.json", "http://cdn.example.org/app.bin"));
    }

    [Fact]
    public void Manifest_RejectsInsecureAppUrl_AndAcceptsHttps()
    {
        var insecure = FirmwareUpdate.TryParse(ManifestJson(appUrl: "http://cdn.example.org/smartpc-0.3.1.bin"), out var err);
        Assert.Null(insecure);
        Assert.Contains("https://", err, StringComparison.OrdinalIgnoreCase);

        Assert.Null(FirmwareUpdate.TryParse(ManifestJson(appUrl: "ftp://cdn.example.org/app.bin"), out _));

        var https = FirmwareUpdate.TryParse(ManifestJson(appUrl: "https://cdn.example.org/smartpc-0.3.1.bin"), out var okErr);
        Assert.NotNull(https);
        Assert.Empty(okErr);
        Assert.Equal("https://cdn.example.org/smartpc-0.3.1.bin", https!.AppUrl);
        Assert.Equal(
            "https://cdn.example.org/smartpc-0.3.1.bin",
            FirmwareUpdate.ResolveAppLocation("https://example.org/releases/smartpc-manifest.json", https.AppUrl));
    }

    [Fact]
    public void HumanNotes_HidesTechnicalNotes_AndKeepsHumanLines()
    {
        // v0.3.1 (review 0.3.0 N4): the Update tab must not show technical release notes raw.
        // Real 0.3.1 notes are internals (READY/chunk/window/RX/TX/LED/OTA) → nothing readable remains.
        const string real031 = "0.3.1: OTA speed (READY chunk=128 window=8, RX/TX queue 16), clear LED: OTA 3-color cycle (yellow>cyan>magenta 450ms), OTA error red pattern, OK/validated green flash, pairing 500ms, pending smooth pulse; rotation";
        Assert.Null(FirmwareUpdate.HumanNotes(real031));
        Assert.Null(FirmwareUpdate.HumanNotes("Demo/test image: 0.3.0 app with version field patched to 0.3.1 (mock OTA demo only, NOT for flashing)."));
        Assert.Null(FirmwareUpdate.HumanNotes("   \n  "));
        Assert.Null(FirmwareUpdate.HumanNotes("SHA-256 verified; chunk=128"));

        // Human lines survive; technical lines are dropped line by line.
        var mixed = "Ускорена запись прошивки.\nOTA speed (READY chunk=128 window=8, RX/TX queue 16)\nСветодиод стал понятнее: ровный янтарный свет.";
        Assert.Equal("Ускорена запись прошивки.\nСветодиод стал понятнее: ровный янтарный свет.", FirmwareUpdate.HumanNotes(mixed));
        Assert.Equal("Improved update reliability.", FirmwareUpdate.HumanNotes("Improved update reliability.\nLED: OTA 3-color cycle"));
        // CRLF is normalised; at most 5 lines are shown.
        Assert.Equal("Первая строка\nВторая строка", FirmwareUpdate.HumanNotes("Первая строка\r\nВторая строка\r\n"));
        var many = string.Join("\n", Enumerable.Range(1, 8).Select(i => $"Строка {i}"));
        Assert.Equal(string.Join("\n", Enumerable.Range(1, 5).Select(i => $"Строка {i}")), FirmwareUpdate.HumanNotes(many));
    }

    [Fact]
    public void VersionSemverSuffix_IsAccepted_AndOrderingUsesNumericCore()
    {
        // v0.3.2 (review 0.3.1 M2): x.y.z with an optional SemVer suffix (0.3.2-test-ui, +build).
        Assert.True(FirmwareUpdate.IsValidVersion("0.3.2"));
        Assert.True(FirmwareUpdate.IsValidVersion("0.3.2-test-ui"));
        Assert.True(FirmwareUpdate.IsValidVersion("0.3.3-rc.1+build.5"));
        Assert.False(FirmwareUpdate.IsValidVersion("0.3.2-"));
        Assert.False(FirmwareUpdate.IsValidVersion("0.3.2+"));
        Assert.False(FirmwareUpdate.IsValidVersion("0.3"));
        Assert.False(FirmwareUpdate.IsValidVersion("v0.3.2"));
        Assert.False(FirmwareUpdate.IsValidVersion("0.3.2 beta"));
        Assert.False(FirmwareUpdate.IsValidVersion("0.3.2-test_ui"));

        // Suffix is allowed in the manifest, the app descriptor and the requested target; it is compared literally.
        var manifest = FirmwareUpdate.TryParse(
            ManifestJson(version: "0.3.2-test-ui", minVersion: "0.3.0", appUrl: "smartpc-0.3.2-test-ui.bin"),
            out var error);
        Assert.NotNull(manifest);
        Assert.Empty(error);
        Assert.Equal("0.3.2-test-ui", manifest!.Version);

        var image = OtaTestData.BuildImage("0.3.2-test-ui");
        Assert.True(EspAppImage.TryReadInfo(image, out var imageVersion, out var imageProject));
        Assert.Equal("0.3.2-test-ui", imageVersion);
        Assert.Equal("alice_matter", imageProject);
        Assert.True(FirmwareUpdate.IsValidVersion(imageVersion));

        // Ordering uses the numeric core only: 0.3.2-test-ui is newer than 0.3.1, but equal to strict 0.3.2 —
        // so a final strict 0.3.2 installed after 0.3.2-test-ui is "not newer" (not offered; plan 0.3.3/otaForce).
        Assert.True(FirmwareVersions.IsNewer("0.3.2-test-ui", "0.3.1"));
        Assert.True(FirmwareVersions.IsNewer("0.3.2", "0.3.1"));
        Assert.Equal(0, FirmwareVersions.Compare("0.3.2-test-ui", "0.3.2"));
        Assert.False(FirmwareVersions.IsNewer("0.3.2", "0.3.2-test-ui"));
        Assert.True(FirmwareVersions.IsNewer("0.3.3", "0.3.2-test-ui"));
    }
}

/// <summary>v0.3.0: OTA engine + mock dongle E2E over the named pipe.</summary>
public class OtaTests
{
    private static async Task<EngineHarness> StartOtaAsync(Action<MockDongle>? configureMock = null, Action<AgentOptions>? configureOptions = null)
    {
        var h = await EngineHarness.StartAsync(
            configureMock: m =>
            {
                m.Mac = "02A1B2C3D4E5";
                m.FirmwareVersion = "0.3.0";
                m.Ota = true;
                m.Pc = true;
                m.OtaRebootDelayMs = 40;
                configureMock?.Invoke(m);
            },
            configureOptions: o =>
            {
                // The countdown loop sleeps TickInterval after each read (Task.Delay(1) is ~15 ms on Windows);
                // zero keeps the 547-chunk OTA tests fast (the loop still blocks on the channel read).
                o.TickInterval = TimeSpan.Zero;
                o.OtaBeginTimeout = TimeSpan.FromMilliseconds(700);
                o.OtaAckTimeout = TimeSpan.FromMilliseconds(250);
                o.OtaMaxRetries = 2;
                o.OtaEndTimeout = TimeSpan.FromMilliseconds(1000);
                o.OtaReconnectTimeout = TimeSpan.FromSeconds(6);
                o.OtaRollbackRetryDelay = TimeSpan.FromMilliseconds(60);
                o.OtaRollbackRetryWindow = TimeSpan.FromMilliseconds(900);
                configureOptions?.Invoke(o);
            },
            withPipe: true);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected && h.Engine.GetStatus().Agent.PcOn, 5000), h.Log.All);
        return h;
    }

    private static async Task<OtaStatus> WaitOtaFinishedAsync(EngineHarness h, PipeClient client, int timeoutMs = 20000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        OtaStatus? last = null;
        while (DateTime.UtcNow < deadline)
        {
            var response = await client.GetOtaStatusAsync();
            if (response?.Ota != null)
            {
                last = response.Ota;
                if (!last.InProgress)
                {
                    return last;
                }
            }

            await Task.Delay(40);
        }

        Assert.True(false, $"OTA did not finish within {timeoutMs} ms; last phase={last?.Phase} error={last?.Error} bytes={last?.BytesSent}/{last?.Size}\n{h.Log.All}");
        return last!;
    }

    private static async Task<(PipeResponse? Start, OtaStatus Final)> RunOtaAsync(EngineHarness h, PipeClient client, string path, string version, long size, string sha, int timeoutMs = 20000)
    {
        var start = await client.OtaStartAsync(path, version, size, sha);
        Assert.NotNull(start);
        Assert.True(start!.Ok, $"otaStart failed: {start.Error} {start.Detail}\n{h.Log.All}");
        var final = await WaitOtaFinishedAsync(h, client, timeoutMs);
        return (start, final);
    }

    [Fact]
    public async Task Ota_Success_StreamsImage_Reboots_ReconnectsWithNewVersion()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync();
        var client = h.CreatePipeClient();

        var start = await client.OtaStartAsync(path, "0.3.1", image.LongLength, sha);
        Assert.NotNull(start);
        Assert.True(start!.Ok, start.Error + " " + start.Detail);
        Assert.NotNull(start.Ota);
        Assert.True(start.Ota!.InProgress);

        var final = await WaitOtaFinishedAsync(h, client);
        Assert.True(final.Ok, $"phase={final.Phase} error={final.Error} detail={final.Detail}\n{h.Log.All}");
        Assert.Equal("done", final.Phase);
        Assert.Null(final.Error);
        Assert.Equal(100, final.Percent);
        Assert.Equal(image.LongLength, final.BytesSent);
        Assert.Equal("0.3.1", final.TargetVersion);
        Assert.Equal("0.3.0", final.CurrentVersion);
        Assert.Equal("ota_1", final.Slot);
        Assert.Equal((int)((image.LongLength + 119) / 120), final.ChunksSent);

        // The mock "rebooted": version changed and the agent reconnected.
        Assert.Equal("0.3.1", h.Mock.FirmwareVersion);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Dongle?.Firmware == "0.3.1" && h.Engine.GetStatus().Connection.Connected == true, 5000), h.Log.All);
        Assert.Equal("0.3.1", h.Engine.GetStatus().Dongle!.Firmware);
        Assert.True(h.Engine.GetStatus().Dongle!.Ota);
        Assert.True(h.Engine.GetStatus().Connection.Connected);
        Assert.True(h.Engine.GetStatus().Agent.PcOn);

        // Protocol facts: BEGIN with size/sha/version, DATA seq 0..N-1 (120-byte chunks), END; ACKs came back.
        Assert.Contains(h.Mock.Received, l => l == $"@A|OTA|BEGIN|size={image.LongLength}|sha256={sha}|version=0.3.1");
        Assert.Contains(h.Mock.Received, l => l.StartsWith("@A|OTA|DATA|0|", StringComparison.Ordinal));
        Assert.Contains(h.Mock.Received, l => l.StartsWith($"@A|OTA|DATA|{final.ChunksSent - 1}|", StringComparison.Ordinal));
        Assert.Contains(h.Mock.Received, l => l == "@A|OTA|END");
        Assert.Equal(final.ChunksSent, h.Mock.Received.Count(l => l.StartsWith("@A|OTA|DATA|", StringComparison.Ordinal)));
        Assert.DoesNotContain(h.Mock.Received, l => l.Contains("|OTA|ABORT", StringComparison.Ordinal));
        var lastData = h.Mock.Received.Last(l => l.StartsWith("@A|OTA|DATA|", StringComparison.Ordinal));
        Assert.True(lastData.Length <= 192, $"OTA DATA frame must fit the 192-byte protocol limit: {lastData.Length}");

        // Log: progress and completion; no power action was started.
        Assert.Contains("OTA begin target=0.3.1", h.Log.All);
        Assert.Contains("OTA ready chunk=120 window=1 slot=ota_1", h.Log.All);
        Assert.Contains("OTA progress ", h.Log.All);
        Assert.Contains("OTA ok slot=ota_1 version=0.3.1", h.Log.All);
        Assert.Contains("OTA done: dongle reconnected with fw=0.3.1", h.Log.All);
        Assert.Empty(h.Power.Actions);
    }

    [Fact]
    public async Task Ota_LostAcks_RetriesSameSeq_ThenSucceeds()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync(m => m.OtaDropAcks = 2);
        var client = h.CreatePipeClient();
        var (_, final) = await RunOtaAsync(h, client, path, "0.3.1", image.LongLength, sha);

        Assert.True(final.Ok, $"{final.Error} {final.Detail}\n{h.Log.All}");
        Assert.Equal("done", final.Phase);
        Assert.Equal("0.3.1", h.Mock.FirmwareVersion);
        // seq 0 and seq 1 lost their first ACK: each retried with the same seq; duplicates got an ACK, not a write.
        Assert.Contains("OTA ack timeout seq=0 attempt=1/3", h.Log.All);
        Assert.Contains("OTA ack timeout seq=1 attempt=1/3", h.Log.All);
        Assert.Equal(2, h.Mock.Received.Count(l => l.StartsWith("@A|OTA|DATA|0|", StringComparison.Ordinal)));
        Assert.Equal(2, h.Mock.Received.Count(l => l.StartsWith("@A|OTA|DATA|1|", StringComparison.Ordinal)));
        // Exactly one END and one OK-path; bytes delivered match the image.
        Assert.Equal(1, h.Mock.Received.Count(l => l == "@A|OTA|END"));
    }

    [Fact]
    public async Task Ota_EndErrorShaMismatch_Fails_KeepsCurrentFirmware_HeartbeatResumes()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync(m => m.OtaEndError = "sha_mismatch");
        var client = h.CreatePipeClient();
        var start = await client.OtaStartAsync(path, "0.3.1", image.LongLength, sha);
        Assert.NotNull(start);
        Assert.True(start!.Ok, start.Error + " " + start.Detail);
        var final = await WaitOtaFinishedAsync(h, client);

        Assert.False(final.Ok);
        Assert.Equal("failed", final.Phase);
        Assert.Equal("sha_mismatch", final.Error);
        Assert.Equal("0.3.0", h.Mock.FirmwareVersion);
        Assert.Equal("0.3.0", h.Engine.GetStatus().Dongle!.Firmware);
        Assert.True(h.Engine.GetStatus().Connection.Connected);
        Assert.Contains("OTA failed code=sha_mismatch", h.Log.All);
        Assert.DoesNotContain(h.Mock.Received, l => l.Contains("|OTA|ABORT", StringComparison.Ordinal)); // dongle closed the session itself
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("TX @A|STATE|ON (heartbeat)"), 3000), h.Log.All);
        Assert.True(h.Engine.GetStatus().Pc?.Pc == true);
    }

    [Fact]
    public async Task Ota_BeginError_NoSlot_FailsBeforeAnyData()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync(m => m.OtaBeginError = "no_slot");
        var client = h.CreatePipeClient();
        var (_, final) = await RunOtaAsync(h, client, path, "0.3.1", image.LongLength, sha);

        Assert.False(final.Ok);
        Assert.Equal("failed", final.Phase);
        Assert.Equal("no_slot", final.Error);
        Assert.DoesNotContain(h.Mock.Received, l => l.StartsWith("@A|OTA|DATA|", StringComparison.Ordinal));
        Assert.DoesNotContain(h.Mock.Received, l => l == "@A|OTA|END");
        Assert.Contains("OTA failed code=no_slot", h.Log.All);
        Assert.Equal("0.3.0", h.Mock.FirmwareVersion);
    }

    [Fact]
    public async Task Ota_RollbackPending_RetriesBegin_ThenSucceeds()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync(m => m.OtaBeginRollbackPending = 2);
        var client = h.CreatePipeClient();
        var (_, final) = await RunOtaAsync(h, client, path, "0.3.1", image.LongLength, sha);

        Assert.True(final.Ok, $"{final.Error} {final.Detail}\n{h.Log.All}");
        Assert.Equal("done", final.Phase);
        Assert.Equal(3, h.Mock.Received.Count(l => l.StartsWith("@A|OTA|BEGIN|", StringComparison.Ordinal)));
        Assert.Contains("rollback_pending", h.Log.All);
        Assert.Equal("0.3.1", h.Mock.FirmwareVersion);
    }

    [Fact]
    public async Task Ota_StalledData_RetriesThenAborts_FailsAckTimeout_AndRecovers()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync(m => m.OtaStallData = true);
        var client = h.CreatePipeClient();
        var (_, final) = await RunOtaAsync(h, client, path, "0.3.1", image.LongLength, sha, 10000);

        Assert.False(final.Ok);
        Assert.Equal("failed", final.Phase);
        Assert.Equal("ack_timeout", final.Error);
        Assert.Contains("OTA ack timeout seq=0 attempt=3/3", h.Log.All);
        Assert.Contains("OTA failed code=ack_timeout", h.Log.All);
        // Best-effort ABORT was sent so the dongle does not keep the session open.
        Assert.Contains(h.Mock.Received, l => l == "@A|OTA|ABORT");
        Assert.Equal("0.3.0", h.Mock.FirmwareVersion);
        // The engine is not stuck: connection stays and heartbeat resumes.
        Assert.True(h.Engine.GetStatus().Connection.Connected);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("TX @A|STATE|ON (heartbeat)"), 3000), h.Log.All);
        // A second attempt is accepted again (no stale session/busy flag).
        h.Mock.OtaStallData = false;
        var (_, second) = await RunOtaAsync(h, client, path, "0.3.1", image.LongLength, sha);
        Assert.True(second.Ok, $"{second.Error} {second.Detail}\n{h.Log.All}");
        Assert.Equal("0.3.1", h.Mock.FirmwareVersion);
    }

    [Fact]
    public async Task Ota_Abort_StopsTransfer_KeepsCurrentSlot_AndAllowsRetry()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync(m => m.OtaStallData = true);
        var client = h.CreatePipeClient();
        var start = await client.OtaStartAsync(path, "0.3.1", image.LongLength, sha);
        Assert.NotNull(start);
        Assert.True(start!.Ok, start.Error + " " + start.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetOtaStatus().Phase == "transfer", 3000), h.Log.All);

        var abort = await client.OtaAbortAsync();
        Assert.NotNull(abort);
        Assert.True(abort!.Ok, abort.Error + " " + abort.Detail);
        var final = await WaitOtaFinishedAsync(h, client, 5000);

        Assert.False(final.Ok);
        Assert.Equal("aborted", final.Phase);
        Assert.Equal("aborted", final.Error);
        Assert.Contains(h.Mock.Received, l => l == "@A|OTA|ABORT");
        Assert.Contains("OTA aborted by user", h.Log.All);
        Assert.Equal("0.3.0", h.Mock.FirmwareVersion);
        Assert.True(h.Engine.GetStatus().Connection.Connected);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("TX @A|STATE|ON (heartbeat)"), 3000), h.Log.All);

        // otaAbort when nothing runs -> ota_not_running.
        var again = await client.OtaAbortAsync();
        Assert.NotNull(again);
        Assert.False(again!.Ok);
        Assert.Equal("ota_not_running", again.Error);

        // Retry works after the abort.
        h.Mock.OtaStallData = false;
        var (_, second) = await RunOtaAsync(h, client, path, "0.3.1", image.LongLength, sha);
        Assert.True(second.Ok, $"{second.Error} {second.Detail}\n{h.Log.All}");
        Assert.Equal("0.3.1", h.Mock.FirmwareVersion);
    }

    [Fact]
    public async Task Ota_OverUsb_SameVersionReinstall_WaitsForNewConnection()
    {
        // v0.7.3: the same-version rule is transport-independent. Over USB/COM the dongle keeps the old
        // connection for a moment after OK and already reports fw == target; the run must stay "rebooting" until the
        // port re-enumerates and a NEW connection reports the target firmware.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1");
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);
        await using var h = await StartOtaAsync(m => { m.FirmwareVersion = "0.3.1"; m.OtaRebootDelayMs = 800; });
        var client = h.CreatePipeClient();
        var start = await client.OtaStartAsync(path, "0.3.1", image.LongLength, sha, force: true);
        Assert.NotNull(start);
        Assert.True(start!.Ok, $"{start.Error} {start.Detail}\n{h.Log.All}");
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetOtaStatus().Phase == "rebooting", 5000), h.Log.All);
        // While the pre-reboot connection is still alive (fw 0.3.1 == target) the OTA must NOT be done.
        await Task.Delay(300);
        var mid = h.Engine.GetOtaStatus();
        Assert.True(mid.InProgress, $"same-version reinstall must wait for the new connection; phase={mid.Phase}\n{h.Log.All}");
        Assert.Equal("rebooting", mid.Phase);
        Assert.DoesNotContain("OTA done: dongle reconnected", h.Log.All);
        Assert.Equal(1, h.Mock.ConnectionCount); // still the old connection

        var final = await WaitOtaFinishedAsync(h, client);
        Assert.True(final.Ok, $"phase={final.Phase} error={final.Error} detail={final.Detail}\n{h.Log.All}");
        Assert.Equal("done", final.Phase);
        Assert.Equal("0.3.1", final.TargetVersion);
        Assert.Equal("0.3.1", final.CurrentVersion);
        Assert.Equal("0.3.1", h.Mock.FirmwareVersion);
        Assert.True(h.Mock.ConnectionCount >= 2, $"the result must be confirmed by a new connection (ConnectionCount={h.Mock.ConnectionCount})");
        Assert.Contains("OTA done: dongle reconnected with fw=0.3.1", h.Log.All);
        Assert.DoesNotContain("OTA failed", h.Log.All);
    }

    [Fact]
    public async Task Ota_VersionNotChangedAfterReboot_FailsWithVersionMismatch()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync(m => m.OtaChangeVersion = false);
        var client = h.CreatePipeClient();
        var (_, final) = await RunOtaAsync(h, client, path, "0.3.1", image.LongLength, sha);

        Assert.False(final.Ok);
        Assert.Equal("failed", final.Phase);
        Assert.Equal("version_mismatch", final.Error);
        Assert.Contains("expected 0.3.1", final.Detail);
        Assert.Equal("0.3.0", h.Mock.FirmwareVersion);
        Assert.Contains("OTA failed code=version_mismatch", h.Log.All);
        Assert.True(h.Engine.GetStatus().Connection.Connected);
    }

    [Fact]
    public async Task Ota_StartRejectsOldFirmware_ImageProblems_AndPowerActionBusy()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        // Old firmware without ota=1: ota_unavailable / no_ota, nothing sent.
        await using (var old = await EngineHarness.StartAsync(
                         configureMock: m => { m.Mac = "02A1B2C3D4E5"; m.FirmwareVersion = "0.2.0"; m.Ota = false; m.Pc = true; },
                         withPipe: true))
        {
            Assert.True(await old.WaitUntilAsync(() => old.Engine.GetStatus().Connection.Connected, 5000), old.Log.All);
            var c = old.CreatePipeClient();
            var r = await c.OtaStartAsync(path, "0.3.1", image.LongLength, sha);
            Assert.NotNull(r);
            Assert.False(r!.Ok);
            Assert.Equal("ota_unavailable", r.Error);
            Assert.Equal("no_ota", r.Detail);
            Assert.DoesNotContain(old.Mock.Received, l => l.StartsWith("@A|OTA|", StringComparison.Ordinal));
        }

        await using var h = await StartOtaAsync();
        var client = h.CreatePipeClient();

        // Bad SHA requested by the caller -> ota_invalid / sha_mismatch (server recomputes).
        var badSha = await client.OtaStartAsync(path, "0.3.1", image.LongLength, new string('0', 64));
        Assert.NotNull(badSha);
        Assert.False(badSha!.Ok);
        Assert.Equal("ota_invalid", badSha.Error);
        Assert.Equal("sha_mismatch", badSha.Detail);

        // Wrong version -> version_mismatch (parsed from the app descriptor).
        var badVersion = await client.OtaStartAsync(path, "0.3.2", image.LongLength, sha);
        Assert.NotNull(badVersion);
        Assert.Equal("ota_invalid", badVersion!.Error);
        Assert.Equal("version_mismatch", badVersion.Detail);

        // Wrong size -> file_size; wrong directory/name -> path; tiny file -> size.
        var badSize = await client.OtaStartAsync(path, "0.3.1", image.LongLength + 1, sha);
        Assert.Equal("ota_invalid", badSize!.Error);
        Assert.Equal("file_size", badSize.Detail);
        var badPath = await client.OtaStartAsync(path + ".missing", "0.3.1", image.LongLength, sha);
        Assert.Equal("ota_invalid", badPath!.Error);
        Assert.Equal("path", badPath.Detail);
        var tiny = await client.OtaStartAsync(path, "0.3.1", 1000, sha);
        Assert.Equal("ota_invalid", tiny!.Error);
        Assert.Equal("size", tiny.Detail);

        // Not an AlicePC image (size and SHA valid, no app descriptor) -> image.
        var zeros = new byte[image.Length];
        var zeroPath = OtaTestData.WriteImage(dir, zeros, "zeros.bin");
        var badImage = await client.OtaStartAsync(zeroPath, "0.3.1", zeros.Length, EspAppImage.Sha256Hex(zeros));
        Assert.Equal("ota_invalid", badImage!.Error);
        Assert.Equal("image", badImage.Detail);

        // Foreign project -> project.
        var foreign = OtaTestData.BuildImage("0.3.1", project: "other_project");
        var foreignPath = OtaTestData.WriteImage(dir, foreign, "foreign.bin");
        var badProject = await client.OtaStartAsync(foreignPath, "0.3.1", foreign.Length, EspAppImage.Sha256Hex(foreign));
        Assert.Equal("ota_invalid", badProject!.Error);
        Assert.Equal("project", badProject.Detail);

        // No OTA was started by any of the rejected requests.
        Assert.DoesNotContain(h.Mock.Received, l => l.StartsWith("@A|OTA|", StringComparison.Ordinal));
        Assert.Equal("idle", h.Engine.GetOtaStatus().Phase);
        Assert.False(h.Engine.GetOtaStatus().InProgress);
    }

    [Fact]
    public async Task Ota_StartRejectedWhilePowerActionScheduled_ThenWorksAfterCancel()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync(configureOptions: o => o.ActionDelayOverride = TimeSpan.FromSeconds(3));
        var client = h.CreatePipeClient();
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4), h.Log.All);
        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.ScheduledAction == "hibernate"), h.Log.All);

        var refused = await client.OtaStartAsync(path, "0.3.1", image.LongLength, sha);
        Assert.NotNull(refused);
        Assert.False(refused!.Ok);
        Assert.Equal("ota_busy", refused.Error);
        Assert.Equal("power_action", refused.Detail);
        Assert.DoesNotContain(h.Mock.Received, l => l.StartsWith("@A|OTA|", StringComparison.Ordinal));

        var cancel = await client.CancelActionAsync();
        Assert.NotNull(cancel);
        Assert.True(cancel!.Ok, cancel.Error + " " + cancel.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.ScheduledAction == null && h.Engine.GetStatus().Agent.PcOn, 3000), h.Log.All);

        // MAIN_OFF while OTA is running is ignored (busy), and a second OTA start is rejected as in_progress.
        h.Mock.OtaStallData = true;
        var start = await client.OtaStartAsync(path, "0.3.1", image.LongLength, sha);
        Assert.NotNull(start);
        Assert.True(start!.Ok, start.Error + " " + start.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetOtaStatus().Phase == "transfer", 3000), h.Log.All);

        var second = await client.OtaStartAsync(path, "0.3.1", image.LongLength, sha);
        Assert.NotNull(second);
        Assert.False(second!.Ok);
        Assert.Equal("ota_busy", second.Error);
        Assert.Equal("in_progress", second.Detail);

        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION ignored: hibernate source=MAIN_OFF — firmware update (OTA) is in progress"), 3000), h.Log.All);
        Assert.Null(h.Engine.GetStatus().Agent.ScheduledAction);
        Assert.Empty(h.Power.Actions);

        var abort = await client.OtaAbortAsync();
        Assert.True(abort?.Ok == true, abort?.Error);
        var final = await WaitOtaFinishedAsync(h, client, 5000);
        Assert.Equal("aborted", final.Phase);
    }

    [Fact]
    public async Task Ota_Windowed128_TransfersInBatches_AndReassembles()
    {
        // 0.3.1 firmware: READY|chunk=128|slot=ota_1|window=8 → the agent takes chunk/window from READY, sends up to
        // 8 DATA frames (128 bytes each) before collecting ACKs, and reassembles the image by ACKed seq.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync(m =>
        {
            m.OtaChunk = 128;
            m.OtaWindow = 8;
        });
        var client = h.CreatePipeClient();
        var (_, final) = await RunOtaAsync(h, client, path, "0.3.1", image.LongLength, sha);

        Assert.True(final.Ok, $"{final.Error} {final.Detail}\n{h.Log.All}");
        Assert.Equal("done", final.Phase);
        Assert.Equal("0.3.1", h.Mock.FirmwareVersion);
        Assert.Equal(512, final.ChunksSent); // 65536 / 128
        Assert.Equal(image.LongLength, final.BytesSent);
        Assert.Contains("OTA ready chunk=128 window=8 slot=ota_1 chunks=512", h.Log.All);
        Assert.DoesNotContain("OTA ack timeout", h.Log.All);

        var data = h.Mock.Received.Where(l => l.StartsWith("@A|OTA|DATA|", StringComparison.Ordinal)).ToList();
        Assert.Equal(512, data.Count);
        Assert.All(data, l => Assert.True(l.Length <= 192, $"OTA DATA frame must fit 192 bytes: {l.Length}"));
        Assert.All(data, l =>
        {
            var b64 = l.Split('|')[4];
            Assert.True(Convert.FromBase64String(b64).Length <= 128);
            Assert.True(b64.Length <= 172);
        });
        // The first window of 8 frames is sent before waiting for ACKs (pipelining).
        var firstEight = data.Take(8).Select(l => int.Parse(l.Split('|')[3])).ToArray();
        Assert.Equal(Enumerable.Range(0, 8).ToArray(), firstEight);
        Assert.Equal(1, h.Mock.Received.Count(l => l == "@A|OTA|END"));
    }

    // ------------------------------------------------------------------ v0.3.1 (review 0.3.0 M1): cumulative ACKs

    private static void ConfigureWindowed(MockDongle m)
    {
        m.OtaChunk = 128;
        m.OtaWindow = 8;
    }

    private static int DataCount(EngineHarness h, int seq) =>
        h.Mock.Received.Count(l => l.StartsWith($"@A|OTA|DATA|{seq}|", StringComparison.Ordinal));

    private static void AssertWindowedDone(EngineHarness h, OtaStatus final, bool expectTimeout)
    {
        Assert.True(final.Ok, $"{final.Error} {final.Detail}\n{h.Log.All}");
        Assert.Equal("done", final.Phase);
        Assert.Equal("0.3.1", h.Mock.FirmwareVersion);
        Assert.Equal(512, final.ChunksSent); // 65536 / 128
        Assert.Equal(65536, final.BytesSent);
        Assert.DoesNotContain("bad_seq", h.Log.All);
        Assert.DoesNotContain("OTA failed", h.Log.All);
        Assert.Equal(expectTimeout, h.Log.Contains("OTA ack timeout"));
        Assert.Equal(1, h.Mock.Received.Count(l => l == "@A|OTA|END"));
        var data = h.Mock.Received.Where(l => l.StartsWith("@A|OTA|DATA|", StringComparison.Ordinal)).ToList();
        Assert.All(data, l => Assert.True(l.Length <= 192, $"OTA DATA frame must fit 192 bytes: {l.Length}"));
    }

    [Fact]
    public async Task Ota_Windowed_LostFirstAck_CumulativeAckCoversGap_NoResend_Completes()
    {
        // Review 0.3.0 M1 repro: dongle accepts seq 0..7, ACK 0 is lost, ACKs 1..7 arrive. ACK 7 confirms 0..7.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync(m => { ConfigureWindowed(m); m.OtaDropAcks = 1; });
        var client = h.CreatePipeClient();
        var (_, final) = await RunOtaAsync(h, client, path, "0.3.1", image.LongLength, sha);

        AssertWindowedDone(h, final, expectTimeout: false);
        // Nothing was retransmitted: exactly one DATA per seq; the old seq 0 was never sent again (no ERR bad_seq).
        Assert.Equal(512, h.Mock.Received.Count(l => l.StartsWith("@A|OTA|DATA|", StringComparison.Ordinal)));
        Assert.Equal(1, DataCount(h, 0));
        Assert.Equal(1, DataCount(h, 7));
    }

    [Fact]
    public async Task Ota_Windowed_LostTwoAcks_CumulativeAckCoversGap_NoResend_Completes()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync(m => { ConfigureWindowed(m); m.OtaDropAcks = 2; });
        var client = h.CreatePipeClient();
        var (_, final) = await RunOtaAsync(h, client, path, "0.3.1", image.LongLength, sha);

        AssertWindowedDone(h, final, expectTimeout: false);
        Assert.Equal(512, h.Mock.Received.Count(l => l.StartsWith("@A|OTA|DATA|", StringComparison.Ordinal)));
        Assert.Equal(1, DataCount(h, 0));
        Assert.Equal(1, DataCount(h, 1));
    }

    [Fact]
    public async Task Ota_Windowed_MiddleAckLost_CumulativeAckCoversGap_NoResend_Completes()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        // ACKs 3 and 4 of the first batch are lost; ACKs 5..7 (and the next batches) arrive.
        await using var h = await StartOtaAsync(m =>
        {
            ConfigureWindowed(m);
            m.OtaDropAckSeqs.Add(3);
            m.OtaDropAckSeqs.Add(4);
        });
        var client = h.CreatePipeClient();
        var (_, final) = await RunOtaAsync(h, client, path, "0.3.1", image.LongLength, sha);

        AssertWindowedDone(h, final, expectTimeout: false);
        Assert.Equal(512, h.Mock.Received.Count(l => l.StartsWith("@A|OTA|DATA|", StringComparison.Ordinal)));
        Assert.Equal(1, DataCount(h, 3));
        Assert.Equal(1, DataCount(h, 4));
    }

    [Fact]
    public async Task Ota_Windowed_LostLastAckOfBatch_NextBatchCumulativeAck_NoTimeout_Completes()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        // ACK 7 (last of the first batch) is lost; ACK 8 of the next batch cumulatively confirms seq 7.
        await using var h = await StartOtaAsync(m => { ConfigureWindowed(m); m.OtaDropAckSeqs.Add(7); });
        var client = h.CreatePipeClient();
        var (_, final) = await RunOtaAsync(h, client, path, "0.3.1", image.LongLength, sha);

        AssertWindowedDone(h, final, expectTimeout: false);
        Assert.Equal(512, h.Mock.Received.Count(l => l.StartsWith("@A|OTA|DATA|", StringComparison.Ordinal)));
        Assert.Equal(1, DataCount(h, 7));
        Assert.Equal(1, DataCount(h, 8));
    }

    [Fact]
    public async Task Ota_Windowed_AllAcksOfFirstBatchLost_RetransmitsOnlyHighestSeq_ThenCompletes()
    {
        // Every ACK of the first window (seq 0..7) is lost: the agent times out, retransmits ONLY seq 7 (the
        // highest sent / last accepted seq — firmware 0.3.1 re-ACKs exactly that), gets ACK 7 and continues.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync(m =>
        {
            ConfigureWindowed(m);
            for (var seq = 0; seq < 8; seq++)
            {
                m.OtaDropAckSeqs.Add(seq);
            }
        });
        var client = h.CreatePipeClient();
        var (_, final) = await RunOtaAsync(h, client, path, "0.3.1", image.LongLength, sha);

        AssertWindowedDone(h, final, expectTimeout: true);
        // The timeout was for the highest sent seq (7), and only seq 7 was sent twice — never an older seq.
        Assert.Contains("OTA ack timeout seq=7 attempt=1/3", h.Log.All);
        Assert.DoesNotContain("OTA ack timeout seq=0", h.Log.All);
        Assert.Equal(513, h.Mock.Received.Count(l => l.StartsWith("@A|OTA|DATA|", StringComparison.Ordinal)));
        Assert.Equal(2, DataCount(h, 7));
        Assert.Equal(1, DataCount(h, 0));
        Assert.Equal(1, DataCount(h, 6));
        Assert.Equal(1, DataCount(h, 8));
    }

    [Fact]
    public async Task Ota_Windowed_AllAcksOfLastBatchLost_RetransmitsLastSeq_ThenCompletes()
    {
        // ACKs of the final batch (seq 504..511) are lost: the only possible retransmission is the very last
        // seq 511, which firmware 0.3.1 re-ACKs (seq == next_seq-1); its cumulative ACK finishes the transfer.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync(m =>
        {
            ConfigureWindowed(m);
            for (var seq = 504; seq < 512; seq++)
            {
                m.OtaDropAckSeqs.Add(seq);
            }
        });
        var client = h.CreatePipeClient();
        var (_, final) = await RunOtaAsync(h, client, path, "0.3.1", image.LongLength, sha);

        AssertWindowedDone(h, final, expectTimeout: true);
        Assert.Contains("OTA ack timeout seq=511 attempt=1/3", h.Log.All);
        Assert.Equal(513, h.Mock.Received.Count(l => l.StartsWith("@A|OTA|DATA|", StringComparison.Ordinal)));
        Assert.Equal(2, DataCount(h, 511));
        Assert.Equal(1, DataCount(h, 504));
        Assert.Equal(1, DataCount(h, 503));
    }

    [Fact]
    public async Task Ota_Windowed_OutOfOrderAcks_AreHandledCumulatively()
    {
        // The mock delivers each window's ACKs in reverse order (ACK 7 first, then 6..0). ACK 7 cumulatively
        // confirms the whole batch; lower/duplicate ACKs are ignored without moving the base backwards.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync(m => { ConfigureWindowed(m); m.OtaReverseAcksInBatch = true; });
        var client = h.CreatePipeClient();
        var (_, final) = await RunOtaAsync(h, client, path, "0.3.1", image.LongLength, sha);

        AssertWindowedDone(h, final, expectTimeout: false);
        Assert.Equal(512, h.Mock.Received.Count(l => l.StartsWith("@A|OTA|DATA|", StringComparison.Ordinal)));
        Assert.Equal(512, h.Mock.OtaAckOrder.Count);
        Assert.Equal(Enumerable.Range(0, 8).Reverse().ToArray(), h.Mock.OtaAckOrder.Take(8).ToArray());
        Assert.Equal(Enumerable.Range(504, 8).Reverse().ToArray(), h.Mock.OtaAckOrder.Skip(504).Take(8).ToArray());
    }

    [Fact]
    public async Task Ota_Start_DefaultVersionGuards_AndForceBypass()
    {
        using var dir = new TempDir();
        var img031 = OtaTestData.BuildImage("0.3.1");
        var path031 = OtaTestData.WriteImage(dir, img031, "img031.bin");
        var sha031 = EspAppImage.Sha256Hex(img031);
        var img030 = OtaTestData.BuildImage("0.3.0");
        var path030 = OtaTestData.WriteImage(dir, img030, "img030.bin");
        var sha030 = EspAppImage.Sha256Hex(img030);
        var img029 = OtaTestData.BuildImage("0.2.9");
        var path029 = OtaTestData.WriteImage(dir, img029, "img029.bin");
        var sha029 = EspAppImage.Sha256Hex(img029);

        await using (var h = await StartOtaAsync())
        {
            var client = h.CreatePipeClient();

            // Without force the engine rejects a same-version or older target (review 0.3.0 m2).
            var same = await client.OtaStartAsync(path030, "0.3.0", img030.LongLength, sha030);
            Assert.NotNull(same);
            Assert.False(same!.Ok);
            Assert.Equal("ota_invalid", same.Error);
            Assert.Equal("not_newer", same.Detail);
            var older = await client.OtaStartAsync(path029, "0.2.9", img029.LongLength, sha029);
            Assert.NotNull(older);
            Assert.False(older!.Ok);
            Assert.Equal("ota_invalid", older.Error);
            Assert.Equal("not_newer", older.Detail);

            // Newer, but the manifest's minVersion is above the current firmware (0.3.0 < 0.3.1) → rejected.
            var belowMin = await client.OtaStartAsync(path031, "0.3.1", img031.LongLength, sha031, minVersion: "0.3.1");
            Assert.NotNull(belowMin);
            Assert.False(belowMin!.Ok);
            Assert.Equal("ota_invalid", belowMin.Error);
            Assert.Equal("min_version", belowMin.Detail);
            var badMin = await client.OtaStartAsync(path031, "0.3.1", img031.LongLength, sha031, minVersion: "not-a-version");
            Assert.NotNull(badMin);
            Assert.False(badMin!.Ok);
            Assert.Equal("ota_invalid", badMin.Error);
            Assert.Equal("min_version", badMin.Detail);
            Assert.DoesNotContain(h.Mock.Received, l => l.StartsWith("@A|OTA|", StringComparison.Ordinal));
            Assert.False(h.Engine.GetOtaStatus().InProgress);

            // Normal path: newer target and a satisfied minVersion → accepted and done.
            var ok = await client.OtaStartAsync(path031, "0.3.1", img031.LongLength, sha031, minVersion: "0.3.0");
            Assert.NotNull(ok);
            Assert.True(ok!.Ok, ok.Error + " " + ok.Detail);
            var done = await WaitOtaFinishedAsync(h, client);
            Assert.True(done.Ok, $"{done.Error} {done.Detail}\n{h.Log.All}");
            Assert.Equal("0.3.1", h.Mock.FirmwareVersion);
        }

        // Explicit force bypasses both guards (downgrade to 0.2.9 with an unsatisfiable minVersion); trusted callers only.
        await using (var h2 = await StartOtaAsync())
        {
            var client = h2.CreatePipeClient();
            var forced = await client.OtaStartAsync(path029, "0.2.9", img029.LongLength, sha029, minVersion: "9.9.9", force: true);
            Assert.NotNull(forced);
            Assert.True(forced!.Ok, forced.Error + " " + forced.Detail);
            var done = await WaitOtaFinishedAsync(h2, client);
            Assert.True(done.Ok, $"{done.Error} {done.Detail}\n{h2.Log.All}");
            Assert.Equal("0.2.9", h2.Mock.FirmwareVersion);
            Assert.Contains("OTA start: force requested by caller", h2.Log.All);
        }
    }

    [Fact]
    public async Task Ota_Start_NotConnected_ReturnsUnavailable()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        // No dongle at all: the engine starts, the pipe works, but there is no channel → ota_unavailable/not_connected.
        await using var h = await EngineHarness.StartAsync(withPipe: true, startMock: false);
        var client = h.CreatePipeClient();
        var r = await client.OtaStartAsync(path, "0.3.1", image.LongLength, sha);
        Assert.NotNull(r);
        Assert.False(r!.Ok);
        Assert.Equal("ota_unavailable", r.Error);
        Assert.Equal("not_connected", r.Detail);
        Assert.False(h.Engine.GetOtaStatus().InProgress);
    }

    [Fact]
    public async Task Ota_Start_WhenPcIsOff_ReturnsUnavailable_PcOff()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync();
        var client = h.CreatePipeClient();

        // Simulate a completed hibernate: the action was initiated (STATE OFF sent) and the OS suspend event arrived,
        // so the power action is finished (no scheduled/pending action) while the PC is off (_pcOn=false).
        var action = await client.RunActionAsync("hibernate");
        Assert.NotNull(action);
        Assert.True(action!.Ok, action.Error + " " + action.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok") && !h.Engine.GetStatus().Agent.PcOn, 5000), h.Log.All);
        h.Engine.NotifySystemSuspend();
        Assert.True(
            await h.WaitUntilAsync(
                () =>
                {
                    var a = h.Engine.GetStatus().Agent;
                    return !a.PcOn && a.ActionInProgress != true && a.ScheduledAction == null;
                },
                3000),
            h.Log.All);
        Assert.True(h.Engine.GetStatus().Connection.Connected); // dongle is connected: this is the pc_off branch

        var r = await client.OtaStartAsync(path, "0.3.1", image.LongLength, sha);
        Assert.NotNull(r);
        Assert.False(r!.Ok);
        Assert.Equal("ota_unavailable", r.Error);
        Assert.Equal("pc_off", r.Detail);
        Assert.DoesNotContain(h.Mock.Received, l => l.StartsWith("@A|OTA|", StringComparison.Ordinal));
        Assert.False(h.Engine.GetOtaStatus().InProgress);
        h.Engine.NotifySystemResume();
    }

    [Fact]
    public async Task Ota_AbortDuringReboot_RefusedAsNotAbortable_ThenCompletes()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        // Long reboot delay keeps the session in phase "rebooting" (after OK, dongle already rebooting).
        await using var h = await StartOtaAsync(m => { ConfigureWindowed(m); m.OtaRebootDelayMs = 900; });
        var client = h.CreatePipeClient();
        var start = await client.OtaStartAsync(path, "0.3.1", image.LongLength, sha);
        Assert.NotNull(start);
        Assert.True(start!.Ok, start.Error + " " + start.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetOtaStatus().Phase == "rebooting", 8000), h.Log.All);

        var abort = await client.OtaAbortAsync();
        Assert.NotNull(abort);
        Assert.False(abort!.Ok);
        Assert.Equal("ota_not_running", abort.Error);
        Assert.Equal("not_abortable", abort.Detail);
        Assert.Contains("OTA abort refused: phase=rebooting", h.Log.All);

        var final = await WaitOtaFinishedAsync(h, client);
        Assert.True(final.Ok, $"{final.Error} {final.Detail}\n{h.Log.All}");
        Assert.Equal("done", final.Phase);
        Assert.Equal("0.3.1", h.Mock.FirmwareVersion);
    }

    [Fact]
    public async Task Ota_StaleGeneration_FinishOta_IsIgnored()
    {
        // v0.3.1 (review 0.3.0 N1): a stale run finishing must not clear the busy flag or publish a terminal status.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync(m => m.OtaStallData = true);
        var client = h.CreatePipeClient();
        var start = await client.OtaStartAsync(path, "0.3.1", image.LongLength, sha);
        Assert.NotNull(start);
        Assert.True(start!.Ok, start.Error + " " + start.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetOtaStatus().Phase == "transfer", 3000), h.Log.All);

        var engine = h.Engine;
        var genField = typeof(AgentEngine).GetField("_otaGeneration", BindingFlags.Instance | BindingFlags.NonPublic);
        var finish = typeof(AgentEngine).GetMethod("FinishOta", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(genField);
        Assert.NotNull(finish);
        var currentGeneration = (long)genField!.GetValue(engine)!;
        finish!.Invoke(engine, new object[]
        {
            currentGeneration - 1,
            (Action<OtaStatus>)(s =>
            {
                s.Phase = "failed";
                s.Ok = false;
                s.Error = "stale";
            }),
        });

        var still = engine.GetOtaStatus();
        Assert.True(still.InProgress);
        Assert.Equal("transfer", still.Phase);
        Assert.Null(still.Error);

        // The live session is still abortable and finishes normally (a stale FinishOta did not clear _otaInProgress).
        var abort = await client.OtaAbortAsync();
        Assert.NotNull(abort);
        Assert.True(abort!.Ok, abort.Error + " " + abort.Detail);
        var final = await WaitOtaFinishedAsync(h, client, 5000);
        Assert.Equal("aborted", final.Phase);
    }

    [Fact]
    public async Task Ota_OkWithWrongShaOrSize_Fails()
    {
        // v0.3.1 (review 0.3.0 N6): the OK summary is verified against what was sent (defense in depth).
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using (var h = await StartOtaAsync(m => m.OtaOkShaOverride = new string('a', 64)))
        {
            var client = h.CreatePipeClient();
            var (_, final) = await RunOtaAsync(h, client, path, "0.3.1", image.LongLength, sha);
            Assert.False(final.Ok);
            Assert.Equal("failed", final.Phase);
            Assert.Equal("ok_sha_mismatch", final.Error);
            Assert.Contains("OTA failed code=ok_sha_mismatch", h.Log.All);
            Assert.DoesNotContain(h.Mock.Received, l => l.Contains("|OTA|ABORT", StringComparison.Ordinal));
        }

        await using (var h = await StartOtaAsync(m => { ConfigureWindowed(m); m.OtaOkSizeOverride = image.LongLength + 1; }))
        {
            var client = h.CreatePipeClient();
            var (_, final) = await RunOtaAsync(h, client, path, "0.3.1", image.LongLength, sha);
            Assert.False(final.Ok);
            Assert.Equal("failed", final.Phase);
            Assert.Equal("ok_size_mismatch", final.Error);
            Assert.Contains("OTA failed code=ok_size_mismatch", h.Log.All);
        }
    }

    [Fact]
    public async Task Ota_AbortDuringEnd_RefusedAsNotAbortable_ThenCompletes()
    {
        // v0.3.2 (review 0.3.1 N7): once END is sent (phase "end") the update is no longer abortable; an abort
        // attempt must not produce a false "aborted" while the dongle has already accepted END and is rebooting.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await StartOtaAsync(m =>
        {
            ConfigureWindowed(m);
            m.OtaEndDelayMs = 600; // keeps the agent waiting for OK in phase "end"
        });
        var client = h.CreatePipeClient();
        var start = await client.OtaStartAsync(path, "0.3.1", image.LongLength, sha);
        Assert.NotNull(start);
        Assert.True(start!.Ok, start.Error + " " + start.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetOtaStatus().Phase == "end", 8000), h.Log.All);
        var endStatus = h.Engine.GetOtaStatus();
        Assert.True(endStatus.InProgress);
        Assert.False(endStatus.CanAbort);

        var abort = await client.OtaAbortAsync();
        Assert.NotNull(abort);
        Assert.False(abort!.Ok);
        Assert.Equal("ota_not_running", abort.Error);
        Assert.Equal("not_abortable", abort.Detail);
        Assert.Contains("OTA abort refused: phase=end", h.Log.All);

        var final = await WaitOtaFinishedAsync(h, client);
        Assert.True(final.Ok, $"{final.Error} {final.Detail}\n{h.Log.All}");
        Assert.Equal("done", final.Phase);
        Assert.Equal("0.3.1", h.Mock.FirmwareVersion);
        Assert.DoesNotContain("OTA aborted by user", h.Log.All);
        Assert.DoesNotContain(h.Mock.Received, l => l.Contains("|OTA|ABORT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ota_Start_AcceptsSemverSuffixVersion_AndUpgradesFromItToNext()
    {
        // v0.3.2 (review 0.3.1 M2): 0.3.2-test-ui is accepted (manifest/descriptor/otaStart/reconnect compare the
        // exact string); ordering still uses the numeric core, so a strict 0.3.2 is NOT newer than 0.3.2-test-ui.
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.2-test-ui", 65536);
        var path = OtaTestData.WriteImage(dir, image, "image-0.3.2-test-ui.bin");
        var sha = EspAppImage.Sha256Hex(image);
        var next = OtaTestData.BuildImage("0.3.3", 65536);
        var nextPath = OtaTestData.WriteImage(dir, next, "image-0.3.3.bin");
        var nextSha = EspAppImage.Sha256Hex(next);

        await using var h = await StartOtaAsync(ConfigureWindowed);
        var client = h.CreatePipeClient();

        var (_, final) = await RunOtaAsync(h, client, path, "0.3.2-test-ui", image.LongLength, sha);
        Assert.True(final.Ok, $"{final.Error} {final.Detail}\n{h.Log.All}");
        Assert.Equal("done", final.Phase);
        Assert.Equal("0.3.2-test-ui", final.TargetVersion);
        Assert.Equal("0.3.2-test-ui", h.Mock.FirmwareVersion);
        Assert.Equal("0.3.2-test-ui", h.Engine.GetStatus().Dongle?.Firmware);
        Assert.Contains("OTA done: dongle reconnected with fw=0.3.2-test-ui", h.Log.All);
        Assert.Contains("OTA ok slot=ota_1 version=0.3.2-test-ui", h.Log.All);

        // The numeric core equals strict 0.3.2 → not "newer" without force.
        var strict = OtaTestData.BuildImage("0.3.2", 65536);
        var strictPath = OtaTestData.WriteImage(dir, strict, "image-0.3.2.bin");
        var strictSha = EspAppImage.Sha256Hex(strict);
        var notNewer = await client.OtaStartAsync(strictPath, "0.3.2", strict.LongLength, strictSha);
        Assert.NotNull(notNewer);
        Assert.False(notNewer!.Ok);
        Assert.Equal("ota_invalid", notNewer.Error);
        Assert.Equal("not_newer", notNewer.Detail);

        // The next release (0.3.3, minVersion 0.3.2-test-ui) is accepted from 0.3.2-test-ui (current >= minVersion).
        var start2 = await client.OtaStartAsync(nextPath, "0.3.3", next.LongLength, nextSha, minVersion: "0.3.2-test-ui");
        Assert.NotNull(start2);
        Assert.True(start2!.Ok, start2.Error + " " + start2.Detail);
        var second = await WaitOtaFinishedAsync(h, client);
        Assert.True(second.Ok, $"{second.Error} {second.Detail}\n{h.Log.All}");
        Assert.Equal("0.3.3", h.Mock.FirmwareVersion);
        Assert.Equal("0.3.3", h.Engine.GetStatus().Dongle?.Firmware);
    }
}

internal static class OtaTestData
{
    public const int DefaultSize = 65536;

    /// <summary>Builds a minimal syntactically valid ESP-IDF app image: 24-byte image header + 8-byte segment header + esp_app_desc_t at 0x20.</summary>
    public static byte[] BuildImage(string version, int size = DefaultSize, string project = "alice_matter")
    {
        var data = new byte[size];
        for (var i = 0x70; i < size; i++)
        {
            data[i] = (byte)((i * 31 + 7) % 251 + 1);
        }

        // esp_app_desc_t.magic_word = 0xABCD5432 (little-endian) at offset 0x20.
        data[0x20] = 0x32;
        data[0x21] = 0x54;
        data[0x22] = 0xCD;
        data[0x23] = 0xAB;
        Encoding.ASCII.GetBytes(version).CopyTo(data, 0x30);
        Encoding.ASCII.GetBytes(project).CopyTo(data, 0x50);
        return data;
    }

    public static string WriteImage(TempDir dir, byte[] image, string name = "alice_matter_test.bin")
    {
        var path = Path.Combine(dir.Path, name);
        File.WriteAllBytes(path, image);
        return path;
    }
}
