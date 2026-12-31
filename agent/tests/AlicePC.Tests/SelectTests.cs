using System.Diagnostics;
using AlicePC.Agent;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.5.0: the agent-side client of <c>@A|SELECT|sel=4|5|6</c> (firmware 0.5.0). A selection only changes
/// the stored shutdown mode: it is confirmed by <c>SELECT|ok|sel=N</c> (STATE|sel=N may arrive before or after it and
/// moves the Status radios), failures (ERR|cmd=SELECT, timeout, link loss, foreign ok) keep the previous selection,
/// it never produces MAIN_OFF/PC_ACTION and never changes pc, and dev/read-only/no-link requests are refused before
/// any frame is sent.
/// </summary>
public class SelectTests
{
    private static async Task<EngineHarness> StartAsync(
        Action<MockDongle>? configureMock = null,
        Action<AgentOptions>? configureOptions = null,
        bool withPipe = true,
        bool startMock = true,
        bool devMode = false)
    {
        return await EngineHarness.StartAsync(
            configureMock: configureMock,
            configureOptions: o =>
            {
                o.DevMode = devMode;
                o.SelectTimeout = TimeSpan.FromMilliseconds(400);
                configureOptions?.Invoke(o);
            },
            withPipe: withPipe,
            startMock: startMock);
    }

    private static async Task WaitConnectedAsync(EngineHarness h) =>
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected, 5000), h.Log.All);

    private static async Task<PipeResponse> SelectAsync(EngineHarness h, int endpoint)
    {
        var response = await h.CreatePipeClient().SelectModeAsync(endpoint);
        Assert.NotNull(response);
        return response!;
    }

    [Fact]
    public async Task SelectMode_StateThenOk_Succeeds_UpdatesSelection_NoPowerAction()
    {
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.Selected = 4;
        });
        await WaitConnectedAsync(h);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4));

        var response = await SelectAsync(h, 5);
        Assert.True(response.Ok, response.Error + " " + response.Detail);

        var status = h.Engine.GetStatus();
        Assert.Equal(5, status.Pc!.Selected);
        Assert.Equal(5, h.Mock.Selected);
        Assert.True(status.Pc.Pc);
        Assert.True(status.Agent.PcOn);
        Assert.Contains("@A|SELECT|sel=5", h.Mock.Received);
        Assert.DoesNotContain("@A|STATE|OFF", h.Mock.Received);
        Assert.Contains(h.Log.Lines, l => l.Contains("SELECT_TX sel=5", StringComparison.Ordinal));
        Assert.Contains(h.Log.Lines, l => l.Contains("SELECT_TX sel=5 ok", StringComparison.Ordinal));

        // SELECT is not a power action: nothing is executed or scheduled, also after the answer.
        await Task.Delay(250);
        Assert.Empty(h.Power.Actions);
        Assert.Null(h.Engine.GetStatus().Agent.ScheduledAction);
        Assert.True(h.Engine.GetStatus().Pc!.Pc);
    }

    [Fact]
    public async Task SelectMode_OkBeforeState_Succeeds()
    {
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.Selected = 4;
            m.SelectOkBeforeState = true;
        });
        await WaitConnectedAsync(h);

        var response = await SelectAsync(h, 6);
        Assert.True(response.Ok, response.Error + " " + response.Detail);

        Assert.Equal(6, h.Engine.GetStatus().Pc!.Selected);
        Assert.Equal(6, h.Mock.Selected);
        Assert.Contains("@A|SELECT|sel=6", h.Mock.Received);
        Assert.Empty(h.Power.Actions);
        Assert.True(h.Engine.GetStatus().Pc!.Pc);
    }

    [Theory]
    [InlineData("bad_arg")]
    [InlineData("internal")]
    [InlineData("not_ready")]
    public async Task SelectMode_DongleRejects_ReturnsSelectFailed_KeepsSelection(string reason)
    {
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.Selected = 4;
            m.RejectSelectReason = reason;
        });
        await WaitConnectedAsync(h);

        var response = await SelectAsync(h, 5);
        Assert.False(response.Ok);
        Assert.Equal(PipeProtocol.ErrSelectFailed, response.Error);
        Assert.Equal(reason, response.Detail);

        // The previous selection is still in effect; the dongle got the SELECT but no power action happened.
        Assert.Equal(4, h.Engine.GetStatus().Pc!.Selected);
        Assert.Equal(4, h.Mock.Selected);
        Assert.Contains("@A|SELECT|sel=5", h.Mock.Received);
        Assert.DoesNotContain("@A|STATE|OFF", h.Mock.Received);
        Assert.Contains(h.Log.Lines, l => l.Contains($"SELECT rejected by dongle reason={reason}", StringComparison.Ordinal));
        Assert.Empty(h.Power.Actions);
    }

    [Fact]
    public async Task SelectMode_Timeout_ReturnsSelectFailed_KeepsSelection()
    {
        await using var h = await StartAsync(
            configureMock: m =>
            {
                m.Pc = true;
                m.Selected = 4;
                m.SelectNoReply = true;
            },
            configureOptions: o => o.SelectTimeout = TimeSpan.FromMilliseconds(300));
        await WaitConnectedAsync(h);

        var sw = Stopwatch.StartNew();
        var response = await SelectAsync(h, 5);
        sw.Stop();

        Assert.False(response.Ok);
        Assert.Equal(PipeProtocol.ErrSelectFailed, response.Error);
        Assert.Equal("timeout", response.Detail);
        Assert.True(sw.ElapsedMilliseconds >= 250, $"the request must wait for the SELECT timeout (waited {sw.ElapsedMilliseconds} ms)");
        Assert.Equal(4, h.Engine.GetStatus().Pc!.Selected);
        Assert.Equal(4, h.Mock.Selected);
        Assert.Contains("@A|SELECT|sel=5", h.Mock.Received);
        Assert.Contains(h.Log.Lines, l => l.Contains("SELECT_TX sel=5 failed reason=timeout", StringComparison.Ordinal));
        Assert.Empty(h.Power.Actions);
    }

    [Fact]
    public async Task SelectMode_LinkDropped_ReturnsSelectFailed_KeepsSelection()
    {
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.Selected = 4;
            m.SelectDropConnection = true;
        });
        await WaitConnectedAsync(h);

        var response = await SelectAsync(h, 5);
        Assert.False(response.Ok);
        Assert.Equal(PipeProtocol.ErrSelectFailed, response.Error);
        Assert.Equal("disconnected", response.Detail);
        Assert.Contains("@A|SELECT|sel=5", h.Mock.Received);
        Assert.Empty(h.Power.Actions);

        // The engine reconnects; the dongle still reports the old selection (no STATE was sent before the drop).
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected, 4000));
        Assert.Equal(4, h.Engine.GetStatus().Pc!.Selected);
        Assert.Equal(4, h.Mock.Selected);
    }

    [Fact]
    public async Task SelectMode_CurrentSelection_IsIdempotent()
    {
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.Selected = 4;
        });
        await WaitConnectedAsync(h);

        var response = await SelectAsync(h, 4);
        Assert.True(response.Ok, response.Error + " " + response.Detail);
        Assert.Equal(4, h.Engine.GetStatus().Pc!.Selected);
        Assert.Equal(4, h.Mock.Selected);
        Assert.Contains("@A|SELECT|sel=4", h.Mock.Received);
        Assert.Empty(h.Power.Actions);

        // A second identical request is also accepted.
        var again = await SelectAsync(h, 4);
        Assert.True(again.Ok, again.Error + " " + again.Detail);
        Assert.Equal(4, h.Mock.Selected);
    }

    [Fact]
    public async Task SelectMode_OkWithForeignSel_Fails_KeepsSelection()
    {
        await using var h = await StartAsync(
            configureMock: m =>
            {
                m.Pc = true;
                m.Selected = 4;
                m.SelectSkipState = true;
                m.SelectAckSelOverride = 6; // the dongle confirms a different mode than requested
            },
            configureOptions: o =>
            {
                // No watchdog GET during the test: the mock's in-memory selection must not be re-read.
                o.WatchdogGetAfter = TimeSpan.FromSeconds(10);
                o.GetMinInterval = TimeSpan.FromSeconds(10);
            });
        await WaitConnectedAsync(h);

        var response = await SelectAsync(h, 5);
        Assert.False(response.Ok);
        Assert.Equal(PipeProtocol.ErrSelectFailed, response.Error);
        Assert.Equal("sel_mismatch", response.Detail);
        Assert.Equal(4, h.Engine.GetStatus().Pc!.Selected);
        Assert.Contains(h.Log.Lines, l => l.Contains("SELECT ok with unexpected sel=6", StringComparison.Ordinal));
        Assert.Empty(h.Power.Actions);
    }

    [Fact]
    public async Task SelectMode_NoDongle_ReturnsNotConnected_NoFrameSent()
    {
        await using var h = await StartAsync(startMock: false);
        // Wait until the pipe is up (no dongle is running: the engine keeps trying to connect).
        Assert.True(await h.WaitUntilAsync(() => h.CreatePipeClient().PingAsync().GetAwaiter().GetResult()?.Ok == true, 4000));

        var response = await SelectAsync(h, 5);
        Assert.False(response.Ok);
        Assert.Equal(PipeProtocol.ErrNotConnected, response.Error);
        Assert.Equal("not_connected", response.Detail);
        Assert.DoesNotContain(h.Mock.Received, l => l.StartsWith("@A|SELECT", StringComparison.Ordinal));
        Assert.Equal(4, h.Engine.GetStatus().Pc?.Selected ?? 4);
        Assert.Contains(h.Log.Lines, l => l.Contains("SELECT refused", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SelectMode_DevMode_ReturnsReadOnly_NoFrameSent()
    {
        await using var h = await StartAsync(
            configureMock: m =>
            {
                m.Pc = true;
                m.Selected = 4;
            },
            devMode: true);
        await WaitConnectedAsync(h);

        var response = await SelectAsync(h, 5);
        Assert.False(response.Ok);
        Assert.Equal(PipeProtocol.ErrReadOnly, response.Error);
        Assert.Equal("dev_mode", response.Detail);
        Assert.DoesNotContain(h.Mock.Received, l => l.StartsWith("@A|SELECT", StringComparison.Ordinal));
        Assert.Equal(4, h.Engine.GetStatus().Pc!.Selected);
        Assert.Empty(h.Power.Actions);
    }

    [Fact]
    public async Task SelectMode_ReadOnlySystemSettings_ReturnsReadOnly_NoFrameSent()
    {
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.Selected = 4;
        });
        await WaitConnectedAsync(h);
        h.System.IsReadOnly = true;

        var response = await SelectAsync(h, 5);
        Assert.False(response.Ok);
        Assert.Equal(PipeProtocol.ErrReadOnly, response.Error);
        Assert.DoesNotContain(h.Mock.Received, l => l.StartsWith("@A|SELECT", StringComparison.Ordinal));
        Assert.Equal(4, h.Engine.GetStatus().Pc!.Selected);
        Assert.Empty(h.Power.Actions);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(10)]
    [InlineData(-1)]
    public async Task SelectMode_InvalidEndpoint_Rejected_NoFrameSent(int endpoint)
    {
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.Selected = 4;
        });
        await WaitConnectedAsync(h);

        var response = await SelectAsync(h, endpoint);
        Assert.False(response.Ok);
        Assert.Equal(PipeProtocol.ErrInvalidConfig, response.Error);
        Assert.Equal("invalid_mode", response.Detail);
        Assert.DoesNotContain(h.Mock.Received, l => l.StartsWith("@A|SELECT", StringComparison.Ordinal));
        Assert.Equal(4, h.Engine.GetStatus().Pc!.Selected);
    }

    [Fact]
    public async Task SelectMode_ExternalChangeFromYandex_UpdatesSelection_NoSelectSent()
    {
        await using var h = await StartAsync(configureMock: m =>
        {
            m.Pc = true;
            m.Selected = 4;
        });
        await WaitConnectedAsync(h);
        await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4);

        // The user picks another switch in Yandex Home: the dongle reports STATE|…|sel=6 on its own.
        await h.Mock.SelectAsync(6);

        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6, 3000), "STATE sel=6 must move the selected mode");
        Assert.Equal(6, h.Mock.Selected);
        Assert.DoesNotContain(h.Mock.Received, l => l.StartsWith("@A|SELECT", StringComparison.Ordinal));
        Assert.True(h.Engine.GetStatus().Pc!.Pc);
        Assert.True(h.Engine.GetStatus().Agent.PcOn);
        Assert.Empty(h.Power.Actions);
        Assert.Null(h.Engine.GetStatus().Agent.ScheduledAction);
    }
}
