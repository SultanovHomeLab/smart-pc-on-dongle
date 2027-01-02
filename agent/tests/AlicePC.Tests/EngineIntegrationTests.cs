using System.Text;
using System.Text.Json;
using AlicePC.Config;
using AlicePC.Protocol;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// End-to-end tests of the real AgentEngine + real named pipe + mock dongle over TCP.
/// Real power actions are NEVER executed: power is always RecordingPowerActions (IsSimulated=true).
/// </summary>
public class EngineIntegrationTests
{
    private static string DefaultConfigWith(Action<AgentConfig>? change = null, string mac = "02A1B2C3D4E5")
    {
        var cfg = AgentConfig.CreateDefault(mac);
        change?.Invoke(cfg);
        return JsonSerializer.Serialize(cfg, ConfigJson.Options);
    }

    private static async Task WaitConnectedAsync(EngineHarness h, int timeoutMs = 5000)
    {
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected, timeoutMs), h.Log.All);
    }

    private static int CountOn(EngineHarness h) => h.Mock.Received.Count(l => l == "@A|STATE|ON");

    [Fact]
    public async Task Connect_Handshakes_AppliesConfig_AndSendsHeartbeats()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m =>
        {
            m.Mac = "-";
            m.HidKey = "NONE";
            m.WolEnabled = false;
            m.HidEnabled = false;
        });

        await WaitConnectedAsync(h);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Any(l =>
            l.StartsWith("@A|CONFIG|", StringComparison.Ordinal) &&
            l.Contains("WOL_MAC=02A1B2C3D4E5") &&
            l.Contains("HID_KEY=SPACE") &&
            l.Contains("WOL_ENABLED=1") &&
            l.Contains("HID_ENABLED=1")), 4000), string.Join("\n", h.Mock.Received));

        Assert.True(await h.WaitUntilAsync(() => h.Mock.Mac == "02A1B2C3D4E5" && h.Mock.HidKey == "SPACE" && h.Mock.WolEnabled && h.Mock.HidEnabled), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("RX @A|CONFIG|ok|")), h.Log.All);

        Assert.True(await h.WaitForHeartbeatsAsync(3), string.Join("\n", h.Mock.Received));

        var status = h.Engine.GetStatus();
        Assert.True(status.Connection.Connected);
        Assert.Equal("tcp(dev)", status.Connection.Transport);
        Assert.StartsWith("tcp://127.0.0.1:", status.Connection.Port);
        Assert.Null(status.Connection.LastError);
        Assert.NotNull(status.Dongle);
        Assert.Equal("0.2.0", status.Dongle!.Firmware);
        Assert.Equal(2, status.Dongle.Protocol);
        Assert.Equal(new[] { 4, 5, 6 }, status.Dongle.Lamps);
        Assert.Equal("SPACE", status.Dongle.HidKey);
        Assert.True(status.Dongle.WolEnabled);
        Assert.True(status.Dongle.HidEnabled);
        Assert.Equal("02A1B2C3D4E5", status.Dongle.Mac);
        Assert.Equal("0.1.0-test", status.ServiceVersion);
        Assert.Equal("auto", status.ConfigLanguage);
        // Harness runs the real engine with simulated power actions ("dev console" style).
        Assert.True(status.SimulatedPower);
        Assert.True(status.DevMode);
        Assert.True(status.Agent.PcOn);
        Assert.False(status.Agent.ActionInProgress);
        Assert.Null(status.Agent.PendingAction);
        Assert.Equal("02A1B2C3D4E5", status.DetectedMac);
        Assert.Single(status.Adapters);

        // Engine sends STATE|ON right after the handshake; the mock flips pc to 1 and reports STATE.
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Pc == true), h.Log.All);
        Assert.Equal("@A|HELLO|agent=0.1.0-test|journal=1", h.Mock.Received.First(l => l.StartsWith("@A|HELLO", StringComparison.Ordinal)));

        Assert.True(h.Log.Contains("DONGLE connected port=tcp://127.0.0.1:"), h.Log.All);
        Assert.True(h.Log.Contains("RX @A|HELLO|fw=0.2.0|proto=2|lamps=4,5,6"), h.Log.All);
        Assert.True(h.Log.Contains("CONFIG_TX @A|CONFIG|WOL_MAC=02A1B2C3D4E5|HID_KEY=SPACE|WOL_ENABLED=1|HID_ENABLED=1"), h.Log.All);
        Assert.True(h.Log.Contains("STATE_TX ON reason=connect"), h.Log.All);

        // The mock's second HELLO (after the watchdog GET) must not cause a duplicate CONFIG.
        Assert.Equal(1, h.Mock.Received.Count(l => l.StartsWith("@A|CONFIG|", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Connect_WhenConfigMatches_DoesNotSendConfig()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m =>
        {
            m.Mac = "02A1B2C3D4E5";
            m.HidKey = "SPACE";
            m.WolEnabled = true;
            m.HidEnabled = true;
        });

        await WaitConnectedAsync(h);
        Assert.True(await h.WaitForHeartbeatsAsync(2));
        Assert.DoesNotContain(h.Mock.Received, l => l.StartsWith("@A|CONFIG|", StringComparison.Ordinal));
        Assert.False(h.Log.Contains("CONFIG_TX"));
    }

    [Fact]
    public async Task MainOff_Shutdown_ExecutesActionOnce_AndResumeRestoresOn()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5");
        await WaitConnectedAsync(h);
        Assert.True(await h.WaitForHeartbeatsAsync(1));

        await h.Mock.SelectAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6), h.Log.All);
        Assert.True(h.Engine.GetStatus().Pc!.LampsOn[6]);

        await h.Mock.SendMainOffAsync(6);

        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "shutdown"), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|STATE|OFF")), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => !h.Engine.GetStatus().Agent.PcOn), h.Log.All);

        // STATE OFF must have been sent before the power action started.
        var offTxIndex = h.Log.All.IndexOf("STATE_TX OFF reason=power_action:shutdown", StringComparison.Ordinal);
        var actionIndex = h.Log.All.IndexOf("ACTION begin action=shutdown source=MAIN_OFF endpoint=6", StringComparison.Ordinal);
        Assert.True(offTxIndex >= 0 && actionIndex > offTxIndex, h.Log.All);
        Assert.True(h.Log.Contains("ACTION shutdown initiated ok"), h.Log.All);
        Assert.True(h.Log.Contains("EVENT MAIN_OFF sel=6 action=shutdown"), h.Log.All);

        // No heartbeats while the PC is off/suspending.
        await Task.Delay(400);
        var onsBefore = CountOn(h);
        await Task.Delay(450);
        Assert.Equal(onsBefore, CountOn(h));

        // A stale Suspend event (as the OS sends for our own hibernate/sleep) must not recurse or duplicate STATE OFF.
        var offBefore = h.Mock.Received.Count(l => l == "@A|STATE|OFF");
        h.Engine.NotifySystemSuspend();
        await Task.Delay(200);
        Assert.Single(h.Power.Actions);
        Assert.Equal(offBefore, h.Mock.Received.Count(l => l == "@A|STATE|OFF"));
        Assert.True(h.Log.Contains("SYSTEM suspend: STATE OFF not sent (already off/suspending)"), h.Log.All);

        // Resume: STATE ON immediately + heartbeat resumes.
        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn), h.Log.All);
        Assert.True(await h.Mock.WaitForCountAsync("@A|STATE|ON", onsBefore + 1, 3000), string.Join("\n", h.Mock.Received));
        Assert.True(h.Log.Contains("SYSTEM resume"), h.Log.All);
        Assert.True(await h.WaitForHeartbeatsAsync(onsBefore + 3), "heartbeats should resume after resume");
        Assert.Single(h.Power.Actions);
    }

    [Fact]
    public async Task MainOff_Hibernate_Mapping_AndResume()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5");
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4));
        var onsBefore = CountOn(h);

        await h.Mock.SendMainOffAsync(4);

        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "hibernate"), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|STATE|OFF")));
        Assert.True(h.Log.Contains("EVENT MAIN_OFF sel=4 action=hibernate"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok")));
        Assert.False(h.Engine.GetStatus().Agent.PcOn);

        // Hibernate is a fast "initiated" command: the state stays OFF until resume.
        await Task.Delay(300);
        Assert.Equal(onsBefore, CountOn(h));

        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn));
        Assert.True(await h.Mock.WaitForCountAsync("@A|STATE|ON", onsBefore + 1, 3000));
        Assert.Single(h.Power.Actions);
    }

    [Fact]
    public async Task MainOff_Sleep_Mapping_RestoresStateOnWhenSuspendCallReturns()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5");
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(5);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 5));
        var onsBefore = CountOn(h);

        await h.Mock.SendMainOffAsync(5);

        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "sleep"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION sleep call returned")), h.Log.All);
        // The fake sleep returns immediately (success), so the engine restores STATE ON and resumes heartbeats.
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn), h.Log.All);
        Assert.True(await h.Mock.WaitForCountAsync("@A|STATE|ON", onsBefore + 1, 3000), string.Join("\n", h.Mock.Received));
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|STATE|OFF")));
        Assert.True(h.Log.Contains("ACTION state restored to ON reason=sleep_resumed"), h.Log.All);
        Assert.True(await h.WaitForHeartbeatsAsync(onsBefore + 3));
        Assert.Single(h.Power.Actions);
    }

    [Fact]
    public async Task MainOff_LegacyConfigAction_IsIgnored_FixedMappingApplies()
    {
        // v0.2.0: the endpoint→action mapping is fixed (ep6 → shutdown). A legacy config that still says
        // "6": {"action":"none"} is normalized to shutdown on load and MAIN_OFF 6 executes shutdown.
        var json = DefaultConfigWith(c => c.Lamps["6"].Action = "none");
        await using var h = await EngineHarness.StartAsync(
            initialConfig: json,
            configureMock: m => m.Mac = "02A1B2C3D4E5");
        await WaitConnectedAsync(h);
        Assert.Equal("shutdown", h.Engine.GetConfig().Lamps["6"].Action);
        await h.Mock.SelectAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6), h.Log.All);

        await h.Mock.SendMainOffAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "shutdown", 3000), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|STATE|OFF")), string.Join("\n", h.Mock.Received));
        Assert.False(h.Log.Contains("action=none"));
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION shutdown initiated ok")), h.Log.All);

        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null), h.Log.All);
    }

    [Fact]
    public async Task MainOff_UnknownEndpoint_IsTreatedAsNone()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5");
        await WaitConnectedAsync(h);
        await Task.Delay(100);
        await h.Mock.SendMainOffAsync(9); // ep9 is not in config -> default none
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("EVENT MAIN_OFF sel=9 action=none")), h.Log.All);
        await Task.Delay(250);
        Assert.Empty(h.Power.Actions);
        Assert.True(h.Engine.GetStatus().Agent.PcOn);
    }

    [Fact]
    public async Task StateFromDongle_WithoutMainOff_IsNotACommand()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5");
        await WaitConnectedAsync(h);
        Assert.True(await h.WaitForHeartbeatsAsync(1));
        await Task.Delay(100);

        // Dongle reports pc=0 (e.g. its own timeout) without an EV MAIN_OFF command.
        await h.Mock.SendLineAsync("@A|STATE|pc=0|pending=0|sel=6|lamps=4:0,5:0,6:1");
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Pc == false), h.Log.All);
        await Task.Delay(300);

        Assert.Empty(h.Power.Actions);
        Assert.True(h.Engine.GetStatus().Agent.PcOn);
        Assert.DoesNotContain(h.Mock.Received, l => l == "@A|STATE|OFF");
    }

    [Fact]
    public async Task SuspendResumeShutdown_FromOs_DoNotTriggerActions()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5");
        await WaitConnectedAsync(h);
        Assert.True(await h.WaitForHeartbeatsAsync(1));
        await h.Mock.WaitForAsync(lines => lines.Any(l => l.StartsWith("@A|STATE|ON", StringComparison.Ordinal)));

        h.Engine.NotifySystemSuspend();
        Assert.True(await h.Mock.WaitForCountAsync("@A|STATE|OFF", 1));
        Assert.True(await h.WaitUntilAsync(() => !h.Engine.GetStatus().Agent.PcOn), h.Log.All);
        await Task.Delay(100);
        h.Engine.NotifySystemSuspend(); // duplicate Suspend
        await Task.Delay(100);
        Assert.Equal(1, h.Mock.Received.Count(l => l == "@A|STATE|OFF"));
        Assert.Empty(h.Power.Actions);

        var onsBefore = CountOn(h);
        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn), h.Log.All);
        Assert.True(await h.Mock.WaitForCountAsync("@A|STATE|ON", onsBefore + 1, 3000));

        h.Engine.NotifySystemShutdown();
        Assert.True(await h.Mock.WaitForCountAsync("@A|STATE|OFF", 2));
        await Task.Delay(450);
        Assert.Empty(h.Power.Actions);
        var onsAfterShutdown = CountOn(h);
        await Task.Delay(450);
        Assert.Equal(onsAfterShutdown, CountOn(h));
        Assert.False(h.Engine.GetStatus().Agent.PcOn);
    }

    [Fact]
    public async Task Reconnect_AfterDrop_RestoresConnectionAndSendsStateOn()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5");
        await WaitConnectedAsync(h);
        Assert.True(await h.WaitForHeartbeatsAsync(1));
        var hellosBefore = h.Mock.HelloCount;

        h.Mock.CloseConnection();

        Assert.True(await h.WaitUntilAsync(() => h.Mock.ConnectionCount >= 2, 5000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected && h.Mock.HelloCount > hellosBefore, 5000), h.Log.All);
        Assert.True(h.Log.Contains("DONGLE disconnected"), h.Log.All);
        Assert.True(await h.Mock.WaitForCountAsync("@A|STATE|ON", 2, 4000), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Pc == true), h.Log.All);
        Assert.True(h.Mock.ConnectionCount >= 2);
        Assert.True(await h.WaitUntilAsync(() => h.Mock.Received.Count(l => l.StartsWith("@A|CONFIG|", StringComparison.Ordinal)) <= 1), "config must not be re-sent when the dongle already has it");
    }

    [Fact]
    public async Task Engine_StartsWithoutDongle_AccumulatesState_AndConnectsWhenItAppears()
    {
        await using var h = await EngineHarness.StartAsync(
            startMock: false,
            configureMock: m => m.Mac = "02A1B2C3D4E5");

        await Task.Delay(400);
        var status = h.Engine.GetStatus();
        Assert.False(status.Connection.Connected);
        Assert.Null(status.Dongle);
        Assert.Null(status.Pc);
        Assert.NotNull(status.Connection.LastError);
        Assert.NotEmpty(status.Adapters);
        Assert.True(status.Agent.PcOn);
        Assert.Contains("DONGLE search:", h.Log.All);
        Assert.Empty(h.Power.Actions);

        h.Mock.Start();

        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected, 6000), h.Log.All);
        Assert.True(await h.Mock.WaitForCountAsync("@A|STATE|ON", 1, 4000));
        Assert.True(h.Log.Contains("DONGLE connected"), h.Log.All);
    }

    [Fact]
    public async Task Watchdog_SendsGet_ThenReconnects_WhenDongleGoesSilent()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5");
        await WaitConnectedAsync(h);
        await h.Mock.WaitForCountAsync("@A|STATE|ON", 1, 3000);

        // From now on the dongle answers nothing; heartbeats alone do not provoke a reply (pc doesn't change).
        h.Mock.RespondToHello = false;
        h.Mock.RespondToGet = false;

        Assert.True(await h.Mock.WaitForCountAsync("@A|GET", 1, 4000), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("watchdog: no data from dongle"), 5000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => !h.Engine.GetStatus().Connection.Connected, 3000), h.Log.All);
        Assert.True(await h.Mock.WaitForCountAsync("@A|HELLO", 2, 4000), string.Join("\n", h.Mock.Received));

        h.Mock.RespondToHello = true;
        h.Mock.RespondToGet = true;
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected, 8000), h.Log.All);
        Assert.True(await h.Mock.WaitForCountAsync("@A|STATE|ON", 2, 4000));
    }

    [Fact]
    public async Task MalformedAndGarbageInput_DoesNotCrash_HeartbeatContinues_DongleLogsFiltered()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5");
        await WaitConnectedAsync(h);
        Assert.True(await h.WaitForHeartbeatsAsync(1));
        await Task.Delay(80);

        await h.Mock.SendLineAsync("garbage without prefix");
        await h.Mock.SendLineAsync("中文 лог テスト");
        await h.Mock.SendLineAsync("@A|EV|");                       // malformed event (no name)
        await h.Mock.SendLineAsync("@A|HELLO|agent=тест");         // non-ASCII protocol frame
        await h.Mock.SendLineAsync("@A|STATE|pc=maybe|lamps=bad"); // tolerated invalid fields
        await h.Mock.SendLineAsync("@A|EV|SOMETHING|x=1");         // unknown event
        await h.Mock.SendLineAsync("@A|FUTURE|a=b");               // unknown kind
        await h.Mock.SendLineAsync("@A|HELLO|" + new string('x', 2500)); // oversize protocol frame
        await h.Mock.SendLineAsync(new string('z', 3000));         // oversize log line
        await Task.Delay(250);

        Assert.True(h.Engine.GetStatus().Connection.Connected);
        Assert.True(h.Log.Contains("RX malformed/oversize protocol line ignored"), h.Log.All);
        Assert.True(h.Log.Contains("protocol frame too long"), h.Log.All);
        Assert.True(h.Log.Contains("EVENT SOMETHING ignored"), h.Log.All);
        Assert.True(h.Log.Contains("RX unknown protocol kind 'FUTURE' ignored"), h.Log.All);

        // Heartbeats continue after the garbage.
        var onsBefore = CountOn(h);
        Assert.True(await h.Mock.WaitForCountAsync("@A|STATE|ON", onsBefore + 2, 3000), "heartbeat must continue after malformed input");

        // Valid protocol still works afterwards.
        await h.Mock.SelectAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6), h.Log.All);

        // Filtering: non-protocol lines go to dongle.log, protocol frames do not.
        Assert.Contains("中文 лог テスト", h.DongleLog.All);
        Assert.Contains("garbage without prefix", h.DongleLog.All);
        Assert.Contains("z", h.DongleLog.All);
        Assert.DoesNotContain("@A|EV|SOMETHING", h.DongleLog.All);
        Assert.DoesNotContain("@A|STATE|", h.DongleLog.All);
        Assert.DoesNotContain("@A|HELLO|", h.DongleLog.All);
    }

    [Fact]
    public async Task FactoryResetEvent_IsNotAnError_AndReconnectWorksAfterDongleReboot()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5");
        await WaitConnectedAsync(h);
        Assert.True(await h.WaitForHeartbeatsAsync(1));

        await h.Mock.SendFactoryResetAsync();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.LastFactoryResetUtc != null), h.Log.All);
        Assert.True(h.Log.Contains("EVENT FACTORY_RESET reason=button"), h.Log.All);
        Assert.Contains("not an error", h.Log.All);
        Assert.DoesNotContain("[ERROR]", h.Log.All);
        Assert.True(h.Engine.GetStatus().Connection.Connected);

        var resetAt = h.Engine.GetStatus().Agent.LastFactoryResetUtc;
        h.Mock.CloseConnection(); // dongle reboots after factory reset
        Assert.True(await h.WaitUntilAsync(() => h.Mock.ConnectionCount >= 2 && h.Engine.GetStatus().Connection.Connected, 6000), h.Log.All);
        Assert.Equal(resetAt, h.Engine.GetStatus().Agent.LastFactoryResetUtc);
        Assert.NotNull(h.Engine.GetStatus().Connection.Port);
        Assert.Empty(h.Power.Actions);
        Assert.True(await h.WaitForHeartbeatsAsync(2));
    }

    [Fact]
    public async Task WakeEvent_Recorded_AndTestWol_ReturnsResult()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5", withPipe: true);
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();

        var response = await client.TestWolAsync();
        Assert.NotNull(response);
        Assert.True(response!.Ok, response.Error + " " + response.Detail);
        Assert.NotNull(response.Test);
        Assert.True(response.Test!.WolSent);
        Assert.Equal("test", response.Test.Detail);
        Assert.Contains(h.Mock.Received, l => l == "@A|TEST|WOL");
        Assert.True(h.Log.Contains("WOL TEST_TX @A|TEST|WOL"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.LastWake?.Reason == "test" && h.Engine.GetStatus().Agent.LastWake?.WolSent == true), h.Log.All);
        Assert.True(h.Log.Contains("EVENT WAKE wol=1 hid=0 hid_mounted=1 reason=test"), h.Log.All);

        // Dongle reports that WOL was not sent (e.g. no network) -> the pipe response reflects that.
        h.Mock.WolSentOnTest = false;
        var response2 = await client.TestWolAsync();
        Assert.NotNull(response2);
        Assert.False(response2!.Ok);
        Assert.Equal("wol_not_sent", response2.Error);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.LastWake?.WolSent == false), h.Log.All);
    }

    [Fact]
    public async Task TestWol_WithoutMac_ReturnsNoMac_AndDoesNotSendTest()
    {
        await using var h = await EngineHarness.StartAsync(
            withPipe: true,
            configureOptions: o =>
            {
                o.DetectMac = () => null;
                o.DetectAdapters = () => Array.Empty<AlicePC.SystemIntegration.AdapterInfo>();
            },
            configureMock: m => m.Mac = "-");

        await WaitConnectedAsync(h);
        Assert.Null(h.Engine.GetStatus().DetectedMac);
        var client = h.CreatePipeClient();
        var response = await client.TestWolAsync();
        Assert.NotNull(response);
        Assert.False(response!.Ok);
        Assert.Equal("no_mac", response.Error);
        Assert.DoesNotContain(h.Mock.Received, l => l == "@A|TEST|WOL");
        Assert.False(h.Log.Contains("WOL TEST_TX"));
    }

    [Fact]
    public async Task LampEndpointReportedByHello_IsAddedToConfigWithDefaultAction()
    {
        await using var h = await EngineHarness.StartAsync(
            withPipe: true,
            configureMock: m =>
            {
                m.Mac = "02A1B2C3D4E5";
                m.Lamps = new[] { 4, 5, 6, 7 };
                m.LampStates = new Dictionary<int, bool> { [4] = true, [5] = false, [6] = false, [7] = false };
            });

        await WaitConnectedAsync(h);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetConfig().Lamps.ContainsKey("7")), h.Log.All);
        Assert.Equal("none", h.Engine.GetConfig().Lamps["7"].Action);
        Assert.Equal(new[] { 4, 5, 6, 7 }, h.Engine.GetStatus().Dongle!.Lamps);
        Assert.True(h.Log.Contains("CONFIG lamp endpoint(s) added from dongle: 7"), h.Log.All);

        var file = JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(Path.Combine(h.DataDir, "config.json")), ConfigJson.Options)!;
        Assert.True(file.Lamps.ContainsKey("7"));
        Assert.Equal("none", file.Lamps["7"].Action);
        Assert.Equal("hibernate", file.Lamps["4"].Action);
    }

    [Fact]
    public async Task ConfigRejectedByDongle_IsLogged_AndRetriedAfterBackoff()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m =>
        {
            m.Mac = "-";
            m.RejectConfigReason = "bad_mac";
        });
        await WaitConnectedAsync(h);

        Assert.True(await h.WaitUntilAsync(() => h.Mock.Received.Count(l => l.StartsWith("@A|CONFIG|", StringComparison.Ordinal)) >= 2, 6000), h.Log.All);
        Assert.True(h.Log.Contains("RX ERR cmd=CONFIG reason=bad_mac"), h.Log.All);
        Assert.True(h.Log.Contains("CONFIG rejected by dongle (reason=bad_mac)"), h.Log.All);
        Assert.False(h.Log.Contains("RX @A|CONFIG|ok|")); // no ack yet
        Assert.Equal("-", h.Mock.Mac);

        h.Mock.RejectConfigReason = null;
        Assert.True(await h.WaitForAsyncCondition(() => h.Log.Contains("RX @A|CONFIG|ok|") && h.Engine.GetStatus().Dongle?.Mac == "02A1B2C3D4E5", 5000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Mock.Mac == "02A1B2C3D4E5"), h.Log.All);

        // Once acknowledged, the agent stops re-sending CONFIG on subsequent HELLOs.
        await Task.Delay(300);
        var configCountAfterAck = h.Mock.Received.Count(l => l.StartsWith("@A|CONFIG|", StringComparison.Ordinal));
        await Task.Delay(1600); // > watchdog GET interval, so at least one extra HELLO happens
        Assert.Equal(configCountAfterAck, h.Mock.Received.Count(l => l.StartsWith("@A|CONFIG|", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task MainOff_IgnoredWhileActionInProgress_AndTrayActionBusyIsReported()
    {
        await using var h = await EngineHarness.StartAsync(configureMock: m => m.Mac = "02A1B2C3D4E5", withPipe: true);
        await WaitConnectedAsync(h);
        await h.Mock.WaitForCountAsync("@A|STATE|ON", 1, 3000);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Power.Gate = gate.Task;

        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4));
        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1));

        // A second MAIN_OFF (different lamp) while the first action is running is ignored.
        await h.Mock.SendMainOffAsync(5);
        await Task.Delay(300);
        Assert.Single(h.Power.Actions);
        Assert.True(h.Log.Contains("ACTION ignored: sleep source=MAIN_OFF"), h.Log.All);

        // A tray-initiated power action while busy is rejected with 'busy'.
        var client = h.CreatePipeClient();
        var busy = await client.RunActionAsync("sleep");
        Assert.NotNull(busy);
        Assert.False(busy!.Ok);
        Assert.Equal("busy", busy.Error);

        gate.TrySetResult();
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok")), h.Log.All);
        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn), h.Log.All);
        Assert.Single(h.Power.Actions);
    }
}

internal static class HarnessExtensions
{
    public static async Task<bool> WaitForAsyncCondition(this EngineHarness h, Func<bool> condition, int timeoutMs = 5000) =>
        await h.WaitUntilAsync(condition, timeoutMs);

    public static async Task<bool> WaitForHeartbeatsAsync(this EngineHarness h, int count, int timeoutMs = 4000) =>
        await h.Mock.WaitForCountAsync("@A|STATE|ON", count, timeoutMs);
}
