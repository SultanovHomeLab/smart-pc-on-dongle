using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AlicePC.Agent;
using AlicePC.Config;
using Xunit;

namespace AlicePC.Tests;

/// <summary>Named pipe (tray ↔ service) protocol and command tests, using the real PipeServer + PipeClient.</summary>
public class PipeTests
{
    private static async Task WaitConnectedAsync(EngineHarness h) =>
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected, 5000), h.Log.All);

    private static async Task<string?> RawPipeAsync(string pipeName, string requestLine)
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var connectCts = new CancellationTokenSource(3000);
        await client.ConnectAsync(connectCts.Token);
        using var writer = new StreamWriter(client, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        using var reader = new StreamReader(client, Encoding.UTF8, false, 4096, leaveOpen: true);
        await writer.WriteLineAsync(requestLine);
        await writer.FlushAsync();
        using var ioCts = new CancellationTokenSource(4000);
        return await reader.ReadLineAsync(ioCts.Token);
    }

    [Fact]
    public async Task Pipe_PingStatusGetConfig_Work()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5", withPipe: true);
        var client = h.CreatePipeClient();

        var ping = await client.PingAsync();
        Assert.NotNull(ping);
        Assert.True(ping!.Ok);
        Assert.Equal("0.1.0-test", ping.Version);

        await WaitConnectedAsync(h);
        Assert.True(await h.WaitForHeartbeatsAsync(1));

        var statusResponse = await client.GetStatusAsync();
        Assert.NotNull(statusResponse);
        Assert.True(statusResponse!.Ok);
        var status = statusResponse.Status!;
        Assert.Equal("0.1.0-test", status.ServiceVersion);
        Assert.True(status.Connection.Connected);
        Assert.Equal("tcp(dev)", status.Connection.Transport);
        Assert.NotNull(status.Dongle);
        Assert.Equal("0.2.0", status.Dongle!.Firmware);
        Assert.Equal(2, status.Dongle.Protocol);
        Assert.Equal(new[] { 4, 5, 6 }, status.Dongle.Lamps);
        Assert.NotNull(status.Pc);
        Assert.Equal("02A1B2C3D4E5", status.DetectedMac);
        Assert.Single(status.Adapters);
        Assert.Equal("auto", status.ConfigLanguage);
        Assert.True(status.Agent.PcOn);
        Assert.NotNull(status.Agent.LastHeartbeatUtc);
        Assert.Null(status.LastError);
        Assert.True(status.Agent.LastWake == null);
        Assert.Null(status.Agent.LastFactoryResetUtc);

        var configResponse = await client.GetConfigAsync();
        Assert.NotNull(configResponse);
        Assert.True(configResponse!.Ok);
        var config = configResponse.Config!;
        Assert.Equal(3, config.Version);
        Assert.Equal("auto", config.Language);
        Assert.Equal("hibernate", config.Lamps["4"].Action);
        Assert.Equal("sleep", config.Lamps["5"].Action);
        Assert.Equal("shutdown", config.Lamps["6"].Action);
        Assert.Equal("02A1B2C3D4E5", config.Wol.Mac);
        Assert.Equal("SPACE", config.Hid.Key);
        Assert.Equal("auto", config.Port.Mode);
        Assert.True(File.Exists(Path.Combine(h.DataDir, "config.json")));
    }

    [Fact]
    public async Task Pipe_SetConfig_Valid_PersistsAppliesToDongle_AndIsReturnedByGetConfig()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5", withPipe: true);
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();
        var cfg = h.Engine.GetConfig();
        cfg.Language = "en";
        cfg.Lamps["4"].Name = "My hibernate";
        cfg.Lamps["4"].Action = "none";
        cfg.Lamps["5"].Action = "shutdown";
        cfg.Wol.Enabled = false;
        cfg.Wol.Mac = "AA-BB-CC-DD-EE-FF";
        cfg.Hid.Enabled = false;
        cfg.Hid.Key = "RCLICK";
        cfg.Port.Mode = "manual";
        cfg.Port.Name = "com7";

        var response = await client.SetConfigAsync(cfg);
        Assert.NotNull(response);
        Assert.True(response!.Ok, response.Error + " " + response.Detail);
        Assert.Equal("AABBCCDDEEFF", response.Config!.Wol.Mac);
        Assert.Equal("RCLICK", response.Config.Hid.Key);
        // v0.2.0: the endpoint→action mapping is fixed (4 hibernate, 5 sleep, 6 shutdown); the legacy action
        // values sent by an old tray/config are ignored and normalized to the fixed mapping.
        Assert.Equal("hibernate", response.Config.Lamps["4"].Action);
        Assert.Equal("sleep", response.Config.Lamps["5"].Action);
        Assert.Equal("shutdown", response.Config.Lamps["6"].Action);
        Assert.Equal("My hibernate", response.Config.Lamps["4"].Name);
        Assert.Equal("en", response.Config.Language);
        Assert.Equal("manual", response.Config.Port.Mode);
        Assert.Equal("COM7", response.Config.Port.Name);
        Assert.False(response.Config.Wol.Enabled);
        Assert.False(response.Config.Hid.Enabled);

        var written = JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(Path.Combine(h.DataDir, "config.json")), ConfigJson.Options)!;
        Assert.Equal("en", written.Language);
        Assert.Equal("My hibernate", written.Lamps["4"].Name);
        Assert.Equal("hibernate", written.Lamps["4"].Action);
        Assert.Equal("sleep", written.Lamps["5"].Action);
        Assert.Equal("shutdown", written.Lamps["6"].Action);
        Assert.Equal("AABBCCDDEEFF", written.Wol.Mac);
        Assert.Equal("COM7", written.Port.Name);
        Assert.Equal("manual", written.Port.Mode);

        Assert.True(await h.Mock.WaitForAsync(lines => lines.Any(l =>
            l.StartsWith("@A|CONFIG|", StringComparison.Ordinal) &&
            l.Contains("WOL_MAC=AABBCCDDEEFF") &&
            l.Contains("HID_KEY=RCLICK") &&
            l.Contains("WOL_ENABLED=0") &&
            l.Contains("HID_ENABLED=0")), 3000), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => h.Mock.Mac == "AABBCCDDEEFF" && h.Mock.HidKey == "RCLICK" && !h.Mock.WolEnabled && !h.Mock.HidEnabled), h.Log.All);

        var status = await client.GetStatusAsync();
        Assert.Equal("en", status!.Status!.ConfigLanguage);
        Assert.True(status.Status.Connection.Connected);

        var got = await client.GetConfigAsync();
        Assert.Equal("My hibernate", got!.Config!.Lamps["4"].Name);
        Assert.Equal("COM7", got.Config.Port.Name);
    }

    [Fact]
    public async Task Pipe_SetConfig_Invalid_ReturnsDetailedErrors_AndChangesNothing()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5", withPipe: true);
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();
        var configPath = Path.Combine(h.DataDir, "config.json");
        var beforeText = File.ReadAllText(configPath);
        var before = h.Engine.GetConfig();

        var cases = new (Action<AgentConfig> Mutate, string Expected)[]
        {
            (c => c.Wol.Mac = "ZZ", "invalid_mac"),
            (c => c.Hid.Key = "ENTER", "invalid_hid_key"),
            (c => c.Language = "de", "invalid_language"),
            (c => c.Lamps["4"].Name = new string('x', 65), "name_too_long"),
            (c => c.Lamps["abc"] = new LampConfig { Action = "none" }, "invalid_endpoint"),
            (c => { c.Port.Mode = "manual"; c.Port.Name = ""; }, "invalid_port"),
        };

        foreach (var (mutate, expected) in cases)
        {
            var cfg = before.Clone();
            mutate(cfg);
            var response = await client.SetConfigAsync(cfg);
            Assert.NotNull(response);
            Assert.False(response!.Ok);
            Assert.Equal("invalid_config", response.Error);
            Assert.Contains(expected, response.Detail);
        }

        Assert.Equal(beforeText, File.ReadAllText(configPath));
        var current = h.Engine.GetConfig();
        Assert.Equal(before.Wol.Mac, current.Wol.Mac);
        Assert.Equal(before.Hid.Key, current.Hid.Key);
        Assert.Equal(before.Lamps["4"].Action, current.Lamps["4"].Action);
        Assert.Equal(before.Language, current.Language);
        Assert.Equal(before.Port.Mode, current.Port.Mode);

        var missingConfig = await client.SetConfigAsync(null!);
        Assert.NotNull(missingConfig);
        Assert.False(missingConfig!.Ok);
        Assert.Equal("invalid_config", missingConfig.Error);
        // A missing config object in an otherwise valid raw request must be rejected as invalid_config.
        var raw = await RawPipeAsync(h.PipeName, "{\"cmd\":\"setconfig\"}");
        Assert.NotNull(raw);
        using var doc = JsonDocument.Parse(raw!);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("invalid_config", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Pipe_UnknownCommand_AndBadJson_AreRejectedWithoutCrashing()
    {
        await using var h = await EngineHarness.StartAsync(withPipe: true);
        var client = h.CreatePipeClient();

        var unknown = await client.SendAsync(new PipeRequest { Cmd = "noSuchCommand" });
        Assert.NotNull(unknown);
        Assert.False(unknown!.Ok);
        Assert.Equal("unknown_cmd", unknown.Error);
        Assert.Equal("noSuchCommand", unknown.Detail);

        var badJson = await RawPipeAsync(h.PipeName, "this is not json at all");
        Assert.NotNull(badJson);
        using (var doc = JsonDocument.Parse(badJson!))
        {
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("bad_request", doc.RootElement.GetProperty("error").GetString());
        }

        var missingCmd = await RawPipeAsync(h.PipeName, "{\"config\":{}}");
        Assert.NotNull(missingCmd);
        using (var doc = JsonDocument.Parse(missingCmd!))
        {
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("bad_request", doc.RootElement.GetProperty("error").GetString());
        }

        var valid = await RawPipeAsync(h.PipeName, "{\"cmd\":\"ping\"}");
        Assert.NotNull(valid);
        using (var doc = JsonDocument.Parse(valid!))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        }

        // Server is still healthy.
        Assert.True((await client.PingAsync())!.Ok);
    }

    [Fact]
    public async Task Pipe_ConcurrentStatusRequests_AllSucceed()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5", withPipe: true);
        await WaitConnectedAsync(h);
        var errors = new System.Collections.Concurrent.ConcurrentBag<string>();
        var client = h.CreatePipeClient();
        client.ErrorSink = errors.Add;

        var tasks = Enumerable.Range(0, 12).Select(_ => client.GetStatusAsync()).ToArray();
        var responses = await Task.WhenAll(tasks);
        Assert.True(errors.IsEmpty, "pipe errors: " + string.Join(" | ", errors.Take(6)));
        // Regression: the pipe ACL must allow the creating account to create further instances for concurrent
        // tray requests (previously only ReadWrite was granted -> second instance creation failed).
        Assert.False(h.Log.Contains("PIPE ACL setup failed"), h.Log.All);
        Assert.False(h.Log.Contains("PIPE accept failed"), h.Log.All);
        Assert.All(responses, r =>
        {
            Assert.NotNull(r);
            Assert.True(r!.Ok);
            Assert.NotNull(r.Status);
        });
        Assert.True((await client.PingAsync())!.Ok);
    }

    [Fact]
    public async Task Pipe_RunAction_ExecutesThroughSameSafePath_AndRejectsInvalidActions()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5", withPipe: true);
        await WaitConnectedAsync(h);
        Assert.True(await h.WaitForHeartbeatsAsync(1));
        var client = h.CreatePipeClient();

        var invalid = await client.RunActionAsync("explode");
        Assert.NotNull(invalid);
        Assert.False(invalid!.Ok);
        Assert.Equal("invalid_config", invalid.Error);
        Assert.Contains("invalid_action", invalid.Detail);

        var none = await client.RunActionAsync("none");
        Assert.NotNull(none);
        Assert.False(none!.Ok);

        var sleep = await client.RunActionAsync("sleep");
        Assert.NotNull(sleep);
        Assert.True(sleep!.Ok, sleep.Error + " " + sleep.Detail);
        Assert.Equal("sleep", sleep.Action);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "sleep"), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|STATE|OFF")), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn), h.Log.All);
        Assert.True(h.Log.Contains("ACTION begin action=sleep source=tray simulated=True"), h.Log.All);

        var hibernate = await client.RunActionAsync("hibernate");
        Assert.NotNull(hibernate);
        Assert.True(hibernate!.Ok, hibernate.Error + " " + hibernate.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 2 && h.Power.Actions[1] == "hibernate"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok")), h.Log.All);
        Assert.False(h.Engine.GetStatus().Agent.PcOn);

        // No recursion: the OS Suspend event after our own hibernate does not trigger another action.
        h.Engine.NotifySystemSuspend();
        await Task.Delay(200);
        Assert.Equal(2, h.Power.Actions.Count);

        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn), h.Log.All);
        Assert.Equal(2, h.Power.Actions.Count);
    }

    [Fact]
    public async Task Pipe_Status_AndTestWol_WithoutDongle()
    {
        await using var h = await EngineHarness.StartAsync(startMock: false, withPipe: true);
        await Task.Delay(350);
        var client = h.CreatePipeClient();

        var statusResponse = await client.GetStatusAsync();
        Assert.NotNull(statusResponse);
        Assert.True(statusResponse!.Ok);
        var status = statusResponse.Status!;
        Assert.False(status.Connection.Connected);
        Assert.Null(status.Dongle);
        Assert.Null(status.Pc);
        Assert.NotNull(status.Connection.LastError);
        Assert.NotEmpty(status.Adapters);
        Assert.True(status.Agent.PcOn);

        var config = await client.GetConfigAsync();
        Assert.True(config!.Ok);
        Assert.Equal(3, config.Config!.Lamps.Count);

        var test = await client.TestWolAsync();
        Assert.NotNull(test);
        Assert.False(test!.Ok);
        Assert.Equal("not_connected", test.Error);
        Assert.Equal("not_connected", test.Test!.Error);
        Assert.True((await client.PingAsync())!.Ok);
    }

    [Fact]
    public async Task TestWol_NoResponse_ReturnsServerVerdict_BeforeClientTimeout()
    {
        // Server waits TestWolTimeout (2.0 s here); the client must wait longer (TestWolIoTimeoutMs = 5 s) so it
        // receives the structured no_response instead of timing out itself (the old 2500/2500 collision turned
        // this into a generic "internal service error" in the UI).
        await using var h = await EngineHarness.StartAsync(
            configureMock: m =>
            {
                m.Mac = "02A1B2C3D4E5";
                m.IgnoreTestWol = true; // dongle never answers TEST WOL
            },
            configureOptions: o => o.TestWolTimeout = TimeSpan.FromMilliseconds(2000),
            withPipe: true);
        await WaitConnectedAsync(h);
        var errors = new List<string>();
        // Client with the production default I/O timeout (2.5 s); the TEST WOL exchange itself uses 5 s.
        var client = new PipeClient(h.PipeName, connectTimeoutMs: 2000, ioTimeoutMs: 2500, verifyServerProcess: false) { ErrorSink = e => errors.Add(e) };

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var response = await client.TestWolAsync();
        stopwatch.Stop();

        Assert.NotNull(response);
        Assert.Empty(errors);
        Assert.False(response!.Ok);
        Assert.Equal("no_response", response.Error);
        Assert.NotNull(response.Test);
        Assert.Equal("no_response", response.Test!.Error);
        Assert.InRange(stopwatch.ElapsedMilliseconds, 1800, 4500);
        Assert.Contains("WOL TEST_TX @A|TEST|WOL", h.Log.All);
        Assert.Equal(1, h.Mock.Received.Count(l => l == "@A|TEST|WOL"));

        // Ordering invariants that prevent the regression.
        Assert.True(PipeClient.TestWolIoTimeoutMs > (int)new AgentOptions().TestWolTimeout.TotalMilliseconds + 1000);
        Assert.True(PipeClient.TestWolIoTimeoutMs > PipeClient.DefaultIoTimeoutMs);
    }

    [Fact]
    public async Task Pipe_SetConfig_PreservesNewEndpointReportedByHello()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m =>
            {
                m.Mac = "02A1B2C3D4E5";
                m.Lamps = new[] { 4, 5, 6, 7 };
                m.LampStates = new Dictionary<int, bool> { [4] = true, [5] = false, [6] = false, [7] = false };
            },
            withPipe: true);
        await WaitConnectedAsync(h);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetConfig().Lamps.ContainsKey("7")), h.Log.All);
        var client = h.CreatePipeClient();

        // A stale copy (as if the tray had loaded the config before the dongle reported ep7) — no "7".
        var stale = AgentConfig.CreateDefault("02A1B2C3D4E5");
        Assert.False(stale.Lamps.ContainsKey("7"));
        stale.Language = "en";
        stale.Lamps["5"].Action = "none";
        stale.Lamps["5"].Name = "No sleep";

        var response = await client.SetConfigAsync(stale);
        Assert.NotNull(response);
        Assert.True(response!.Ok, response.Error + " " + response.Detail);
        Assert.True(response.Config!.Lamps.ContainsKey("7"), "ep7 reported by the dongle must not be lost by setconfig");
        Assert.Equal("none", response.Config.Lamps["7"].Action);
        Assert.Equal("en", response.Config.Language);
        Assert.Equal("sleep", response.Config.Lamps["5"].Action); // v0.2.0: fixed mapping (ep5 → sleep)
        Assert.Equal("No sleep", response.Config.Lamps["5"].Name);

        var onDisk = System.Text.Json.JsonSerializer.Deserialize<AgentConfig>(
            File.ReadAllText(Path.Combine(h.DataDir, "config.json")), ConfigJson.Options)!;
        Assert.True(onDisk.Lamps.ContainsKey("7"));
        Assert.Equal("sleep", onDisk.Lamps["5"].Action);
        var engineConfig = h.Engine.GetConfig();
        Assert.True(engineConfig.Lamps.ContainsKey("7"));
        Assert.Equal("en", engineConfig.Language);
    }
}
