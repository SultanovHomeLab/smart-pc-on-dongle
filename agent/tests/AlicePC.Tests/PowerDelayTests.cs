using System.Text.Json;
using AlicePC.Agent;
using AlicePC.Config;
using AlicePC.Power;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.1.3: power actions are delayed (config powerDelaySeconds, default 10 s, 0..60 s, one value for
/// hibernate/sleep/shutdown, MAIN_OFF and the tray). STATE OFF is sent when the action is scheduled; the delay
/// can be cancelled from the tray/settings (cancelAction): no action is executed, STATE ON is restored.
/// shutdown uses the OS countdown shutdown.exe /s /f /t N and cancels with shutdown.exe /a; hibernate and sleep
/// use the agent's own timer (no /t). All power actions here are fake (RecordingPowerActions) — never real.
/// </summary>
public class PowerDelayTests
{
    private static async Task WaitConnectedAsync(EngineHarness h) =>
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected, 5000), h.Log.All);

    private static void ShortWatchdogs(AgentOptions options, int milliseconds)
    {
        options.ActionWatchdogHibernate = TimeSpan.FromMilliseconds(milliseconds);
        options.ActionWatchdogSleep = TimeSpan.FromMilliseconds(milliseconds);
        options.ActionWatchdogShutdown = TimeSpan.FromMilliseconds(milliseconds);
    }

    private static string ConfigJsonWithDelay(int delaySeconds)
    {
        var cfg = AgentConfig.CreateDefault("02A1B2C3D4E5");
        cfg.PowerDelaySeconds = delaySeconds;
        return JsonSerializer.Serialize(cfg, ConfigJson.Options);
    }

    [Fact]
    public async Task Delay_Hibernate_SchedulesSendsStateOff_ThenExecutesOnce()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => o.ActionDelayOverride = TimeSpan.FromMilliseconds(800),
            withPipe: true);
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4), h.Log.All);
        var offsBefore = h.Mock.Received.Count(l => l == "@A|STATE|OFF");

        await h.Mock.SendMainOffAsync(4);

        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION scheduled action=hibernate source=MAIN_OFF endpoint=4 delay=0.8s")), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Count(l => l == "@A|STATE|OFF") == offsBefore + 1), string.Join("\n", h.Mock.Received));

        // During the countdown: state is already OFF, the action is scheduled (not pending), nothing executed yet.
        var scheduled = h.Engine.GetStatus();
        Assert.False(scheduled.Agent.PcOn);
        Assert.True(scheduled.Agent.ActionInProgress);
        Assert.Equal("hibernate", scheduled.Agent.ScheduledAction);
        Assert.Null(scheduled.Agent.PendingAction);
        Assert.Equal(1, scheduled.Agent.RemainingSeconds);
        Assert.NotNull(scheduled.Agent.ExecuteAtUtc);
        Assert.NotNull(scheduled.Agent.ScheduledAtUtc);
        Assert.Empty(h.Power.Actions);
        await Task.Delay(250);
        Assert.Empty(h.Power.Actions);
        Assert.False(h.Log.Contains("ACTION begin action=hibernate"));

        // The agent timer fires: hibernate is launched once, with no /t and no repeated STATE OFF.
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "hibernate", 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok")), h.Log.All);
        Assert.Equal(0, h.Power.Delays[0]);
        Assert.Equal(offsBefore + 1, h.Mock.Received.Count(l => l == "@A|STATE|OFF"));
        Assert.True(h.Log.Contains("ACTION delay elapsed action=hibernate source=MAIN_OFF; starting"), h.Log.All);

        var pending = h.Engine.GetStatus();
        Assert.False(pending.Agent.PcOn);
        Assert.Null(pending.Agent.ScheduledAction);
        Assert.Equal("hibernate", pending.Agent.PendingAction);
        Assert.True(pending.Agent.ActionInProgress);

        // Resume ends the pending state and restores ON; the action is not re-run.
        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress), h.Log.All);
        await Task.Delay(250);
        Assert.Single(h.Power.Actions);
    }

    [Fact]
    public async Task Delay_CancelHibernate_RestoresOn_DoesNotExecute_AndAllowsRetry()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => o.ActionDelayOverride = TimeSpan.FromMilliseconds(700),
            withPipe: true);
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4), h.Log.All);
        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION scheduled action=hibernate source=MAIN_OFF endpoint=4")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.ScheduledAction == "hibernate"), h.Log.All);

        var client = h.CreatePipeClient();
        var cancel = await client.CancelActionAsync();
        Assert.NotNull(cancel);
        Assert.True(cancel!.Ok, cancel.Error + " " + cancel.Detail);
        Assert.Equal("hibernate", cancel.Action);
        Assert.Equal("cancelled", cancel.Detail);

        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION cancelled action=hibernate source=MAIN_OFF endpoint=4")), h.Log.All);
        Assert.True(h.Log.Contains("STATE_TX ON reason=action_cancelled:hibernate"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.ScheduledAction == null && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Pc == true), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|STATE|ON")), string.Join("\n", h.Mock.Received));

        // Past the original deadline: the action must not run, nothing may be pending, no watchdog event.
        await Task.Delay(950);
        Assert.Empty(h.Power.Actions);
        Assert.False(h.Log.Contains("ACTION begin action=hibernate"));
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));

        // The busy flag and the schedule were cleared: a repeat action works.
        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "hibernate", 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok")), h.Log.All);
        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null), h.Log.All);
    }

    [Fact]
    public async Task Delay_CancelSleep_DoesNotExecute()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => o.ActionDelayOverride = TimeSpan.FromMilliseconds(500),
            withPipe: true);
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(5);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 5), h.Log.All);
        await h.Mock.SendMainOffAsync(5);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.ScheduledAction == "sleep"), h.Log.All);

        var client = h.CreatePipeClient();
        var cancel = await client.CancelActionAsync();
        Assert.NotNull(cancel);
        Assert.True(cancel!.Ok, cancel.Error + " " + cancel.Detail);
        Assert.Equal("sleep", cancel.Action);
        Assert.True(h.Log.Contains("ACTION cancelled action=sleep source=MAIN_OFF endpoint=5"), h.Log.All);
        Assert.True(h.Log.Contains("STATE_TX ON reason=action_cancelled:sleep"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.ScheduledAction == null && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress), h.Log.All);

        await Task.Delay(800);
        Assert.Empty(h.Power.Actions);
        Assert.False(h.Log.Contains("ACTION begin action=sleep"));
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
        Assert.True(h.Engine.GetStatus().Agent.PcOn);
    }

    [Fact]
    public async Task Delay_Shutdown_UsesShutdownExeDelay_AndCancelAbortsWithA()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => o.ActionDelayOverride = TimeSpan.FromSeconds(1),
            withPipe: true);
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6), h.Log.All);
        var offsBefore = h.Mock.Received.Count(l => l == "@A|STATE|OFF");

        await h.Mock.SendMainOffAsync(6);

        // The OS owns the countdown: shutdown.exe /s /f /t 1 is launched at once; /t N is passed as the delay and
        // there is no second, agent-side wait before it.
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "shutdown", 800), h.Log.All);
        Assert.Equal(1, h.Power.Delays[0]);
        Assert.True(h.Log.Contains("ACTION scheduled action=shutdown source=MAIN_OFF endpoint=6 delay=1s"), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Count(l => l == "@A|STATE|OFF") == offsBefore + 1), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.ScheduledAction == "shutdown" && h.Engine.GetStatus().Agent.PendingAction == "shutdown"), h.Log.All);
        var scheduled = h.Engine.GetStatus();
        Assert.False(scheduled.Agent.PcOn);
        Assert.True(scheduled.Agent.ActionInProgress);
        Assert.Equal(1, scheduled.Agent.RemainingSeconds);

        var client = h.CreatePipeClient();
        var cancel = await client.CancelActionAsync();
        Assert.NotNull(cancel);
        Assert.True(cancel!.Ok, cancel.Error + " " + cancel.Detail);
        Assert.Equal("shutdown", cancel.Action);
        Assert.Equal("cancelled", cancel.Detail);

        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION cancelled action=shutdown source=MAIN_OFF endpoint=6 remaining=")), h.Log.All);
        Assert.True(h.Log.Contains("shutdown.exe /a ok"), h.Log.All);
        Assert.Equal(new[] { "shutdown" }, h.Power.Aborts.ToArray());
        Assert.Equal(new[] { "shutdown" }, h.Power.Actions.ToArray()); // /a only: no second launch
        Assert.True(h.Log.Contains("STATE_TX ON reason=action_cancelled:shutdown"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.ScheduledAction == null && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|STATE|ON")), string.Join("\n", h.Mock.Received));

        // Past the original /t period: the aborted shutdown must not start and no watchdog/ON transition may follow.
        await Task.Delay(1300);
        Assert.Single(h.Power.Actions);
        Assert.Single(h.Power.Aborts);
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
        Assert.False(h.Log.Contains("ACTION shutdown /t countdown elapsed"));
        Assert.True(h.Engine.GetStatus().Agent.PcOn);

        // Repeat works: a new /t shutdown is launched, and OnShutdown ends it without a watchdog.
        await h.Mock.SendMainOffAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 2 && h.Power.Actions[1] == "shutdown", 3000), h.Log.All);
        Assert.Equal(new[] { 1, 1 }, h.Power.Delays.ToArray());
        h.Engine.NotifySystemShutdown();
        await Task.Delay(250);
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
        Assert.False(h.Engine.GetStatus().Agent.PcOn);
    }

    [Fact]
    public async Task Delay_Shutdown_OnShutdownDuringCountdown_CancelsWatchdog_NoNotCompleted()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o =>
            {
                o.ActionDelayOverride = TimeSpan.FromSeconds(1);
                ShortWatchdogs(o, 400);
            });
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6), h.Log.All);
        await h.Mock.SendMainOffAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "shutdown"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION shutdown initiated ok")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PendingAction == "shutdown" && h.Engine.GetStatus().Agent.ScheduledAction == "shutdown"), h.Log.All);

        // The OS /t countdown expires and the system really shuts down (OnShutdown) before the grace watchdog.
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION shutdown /t countdown elapsed"), 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.ScheduledAction == null), h.Log.All);
        h.Engine.NotifySystemShutdown();

        Assert.True(h.Log.Contains("SYSTEM shutdown: cancelling watchdog for pending action=shutdown"), h.Log.All);
        await Task.Delay(800); // well past the 400 ms grace watchdog
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"), h.Log.All);
        var status = h.Engine.GetStatus();
        Assert.False(status.Agent.PcOn);
        Assert.Null(status.Agent.PendingAction);
        Assert.Null(status.Agent.ScheduledAction);
        Assert.False(status.Agent.ActionInProgress);
        Assert.Single(h.Power.Actions);
        Assert.Empty(h.Power.Aborts); // nothing aborted: /t was allowed to expire
        Assert.Equal(1, h.Log.Count("STATE_TX ON")); // only the initial reason=connect; no bogus ON after shutdown
        Assert.False(h.Log.Contains("ACTION state restored to ON"));
    }

    [Fact]
    public async Task Delay_Shutdown_WatchdogRestoresOn_WhenShutdownDoesNotStart()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o =>
            {
                o.ActionDelayOverride = TimeSpan.FromSeconds(1);
                ShortWatchdogs(o, 400);
            },
            withPipe: true);
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6), h.Log.All);
        var startedAt = DateTime.UtcNow;
        await h.Mock.SendMainOffAsync(6);

        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "shutdown"), h.Log.All);
        Assert.Equal(1, h.Power.Delays[0]);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PendingAction == "shutdown" && h.Engine.GetStatus().Agent.ScheduledAction == "shutdown"), h.Log.All);
        // v0.2.1 (review 0.2.0 M4): 8 s instead of 3 s — the main loop Tick can be delayed under external CPU load;
        // this is a test timing window, not a product timeout (the action delay and watchdogs are unchanged).
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION shutdown /t countdown elapsed"), 8000), h.Log.All);

        // /t expired but the PC did not shut down: only after the grace watchdog does the agent restore ON.
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("POWER_ACTION_NOT_COMPLETED action=shutdown timeout=0.4s"), 6000), h.Log.All);
        var elapsed = DateTime.UtcNow - startedAt;
        Assert.True(elapsed >= TimeSpan.FromMilliseconds(1200), $"watchdog fired too early ({elapsed.TotalMilliseconds:0} ms); it must wait for the /t countdown plus the grace period");
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.ScheduledAction == null && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress), h.Log.All);
        Assert.True(h.Log.Contains("ACTION state restored to ON reason=watchdog:shutdown"), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|STATE|ON")), string.Join("\n", h.Mock.Received));
        await Task.Delay(300);
        Assert.Single(h.Power.Actions); // no second shutdown launch, ever
        Assert.Empty(h.Power.Aborts); // the watchdog path never calls shutdown.exe /a
    }

    [Fact]
    public async Task Delay_Shutdown_CancelFailure_KeepsSchedule_AndOnShutdownEndsIt()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o =>
            {
                o.ActionDelayOverride = TimeSpan.FromSeconds(1);
                ShortWatchdogs(o, 400);
            },
            withPipe: true);
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6), h.Log.All);
        h.Power.AbortFactory = _ => new PowerActionResult(false, "shutdown.exe /a exit=1190: shutdown already in progress");
        await h.Mock.SendMainOffAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "shutdown" && h.Engine.GetStatus().Agent.ScheduledAction == "shutdown" && h.Engine.GetStatus().Agent.PendingAction == "shutdown"), h.Log.All);

        var client = h.CreatePipeClient();
        var cancel = await client.CancelActionAsync();
        Assert.NotNull(cancel);
        Assert.False(cancel!.Ok);
        Assert.Equal("cancel_failed", cancel.Error);
        Assert.Contains("1190", cancel.Detail);
        Assert.True(h.Log.Contains("ACTION cancel FAILED action=shutdown"), h.Log.All);

        // The OS refused to abort: the schedule stays, no STATE ON is sent, the action is still pending.
        var still = h.Engine.GetStatus();
        Assert.False(still.Agent.PcOn);
        Assert.Equal("shutdown", still.Agent.ScheduledAction);
        Assert.Equal("shutdown", still.Agent.PendingAction);
        Assert.True(still.Agent.ActionInProgress);
        Assert.Equal(1, h.Log.Count("STATE_TX ON")); // only reason=connect; a failed cancel must not send STATE ON
        Assert.False(h.Log.Contains("STATE_TX ON reason=action_cancelled:shutdown"));
        Assert.False(h.Log.Contains("ACTION cancelled action=shutdown"));

        // OnShutdown resolves everything; no watchdog event afterwards.
        h.Engine.NotifySystemShutdown();
        await Task.Delay(700);
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
        var status = h.Engine.GetStatus();
        Assert.False(status.Agent.PcOn);
        Assert.Null(status.Agent.ScheduledAction);
        Assert.Null(status.Agent.PendingAction);
        Assert.False(status.Agent.ActionInProgress);
        Assert.Single(h.Power.Actions);
    }

    [Fact]
    public async Task Delay_Sleep_SchedulesThenExecutes_AndRestoresOnWhenNoSuspendEvent()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => o.ActionDelayOverride = TimeSpan.FromMilliseconds(500));
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(5);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 5), h.Log.All);
        await h.Mock.SendMainOffAsync(5);

        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.ScheduledAction == "sleep"), h.Log.All);
        Assert.Empty(h.Power.Actions);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "sleep", 3000), h.Log.All);
        Assert.Equal(0, h.Power.Delays[0]);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION delay elapsed action=sleep source=MAIN_OFF; starting")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION sleep call returned (fake sleep); no suspend/resume event; restoring STATE ON")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION state restored to ON reason=sleep_resumed")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.ScheduledAction == null && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress), h.Log.All);
        await Task.Delay(300);
        Assert.Single(h.Power.Actions);
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
    }

    [Fact]
    public async Task Delay_SleepFailure_RestoresOn_AndAllowsRetry()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o =>
            {
                o.ActionDelayOverride = TimeSpan.FromMilliseconds(300);
                ShortWatchdogs(o, 400);
            },
            withPipe: true);
        h.Power.ResultFactory = _ => new PowerActionResult(false, "boom (simulated sleep failure)");
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(5);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 5), h.Log.All);
        await h.Mock.SendMainOffAsync(5);

        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION sleep FAILED: boom (simulated sleep failure)")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION state restored to ON reason=action_failed:sleep")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.ScheduledAction == null && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress), h.Log.All);

        await Task.Delay(600); // past the watchdog: a failed action must not produce a bogus watchdog event
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
        Assert.Single(h.Power.Actions);

        // Busy was cleared: retry works and the fake success restores ON.
        h.Power.ResultFactory = null;
        var client = h.CreatePipeClient();
        var retry = await client.RunActionAsync("sleep");
        Assert.NotNull(retry);
        Assert.True(retry!.Ok, retry.Error + " " + retry.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 2 && h.Power.Actions[1] == "sleep", 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress), h.Log.All);
        Assert.True(h.Log.Contains("ACTION state restored to ON reason=sleep_resumed"));
    }

    [Fact]
    public async Task Delay_SecondActionDuringCountdown_IsBusy_AndOnlyOneActionExecutes()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => o.ActionDelayOverride = TimeSpan.FromMilliseconds(700),
            withPipe: true);
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4), h.Log.All);
        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.ScheduledAction == "hibernate"), h.Log.All);

        var client = h.CreatePipeClient();
        var busy = await client.RunActionAsync("shutdown");
        Assert.NotNull(busy);
        Assert.False(busy!.Ok);
        Assert.Equal("busy", busy.Error);
        Assert.True(h.Log.Contains("ACTION ignored: shutdown source=tray — 'hibernate' is already scheduled in"), h.Log.All);

        // A repeated MAIN_OFF (e.g. the dongle/Yandex retry) must not create a parallel action either.
        await h.Mock.SendMainOffAsync(5);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION ignored: sleep source=MAIN_OFF — 'hibernate' is already scheduled in")), h.Log.All);

        // Only the original hibernate is executed, once, after its delay.
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "hibernate", 3000), h.Log.All);
        Assert.Equal(new[] { "hibernate" }, h.Power.Actions.ToArray());
        Assert.Equal(new[] { 0 }, h.Power.Delays.ToArray());
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok")), h.Log.All);
        await Task.Delay(300);
        Assert.Single(h.Power.Actions);

        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null), h.Log.All);
    }

    [Fact]
    public async Task Delay_WithoutDongle_CancelAndExpiryBothWork()
    {
        await using var h = await EngineHarness.StartAsync(
            startMock: false,
            configureOptions: o =>
            {
                o.ActionDelayOverride = TimeSpan.FromMilliseconds(600);
                ShortWatchdogs(o, 350);
            },
            withPipe: true);
        Assert.True(await h.WaitUntilAsync(() => !h.Engine.GetStatus().Connection.Connected && h.Engine.GetStatus().Connection.LastError != null, 3000), h.Log.All);
        var client = h.CreatePipeClient();

        // Schedule and cancel without a dongle: the action never runs, STATE ON is restored locally and sent
        // after reconnect (no channel now); the "no dongle" warnings are logged.
        var first = await client.RunActionAsync("hibernate");
        Assert.NotNull(first);
        Assert.True(first!.Ok, first.Error + " " + first.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.ScheduledAction == "hibernate"), h.Log.All);
        Assert.True(h.Log.Contains("STATE OFF was not sent when scheduling action=hibernate"));
        Assert.False(h.Log.Contains("STATE_TX OFF"));

        var cancel = await client.CancelActionAsync();
        Assert.NotNull(cancel);
        Assert.True(cancel!.Ok, cancel.Error + " " + cancel.Detail);
        Assert.True(h.Log.Contains("ACTION cancelled action=hibernate source=tray"));
        Assert.True(h.Log.Contains("STATE ON not sent (no dongle)"));
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.ScheduledAction == null && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress), h.Log.All);
        Assert.False(h.Log.Contains("STATE_TX ON"));
        await Task.Delay(900);
        Assert.Empty(h.Power.Actions);
        Assert.False(h.Log.Contains("ACTION begin action=hibernate"));

        // Timer expiry works without a dongle too: sleep is launched by the agent timer (Tick runs disconnected),
        // the fake call returns without a Suspend/Resume event and the engine restores ON (sent=False).
        var second = await client.RunActionAsync("sleep");
        Assert.NotNull(second);
        Assert.True(second!.Ok, second.Error + " " + second.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "sleep", 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION sleep call returned (fake sleep); no suspend/resume event; restoring STATE ON")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION state restored to ON reason=sleep_resumed sent=False")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.ScheduledAction == null && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress, 1500), h.Log.All);
        await Task.Delay(500);
        Assert.Single(h.Power.Actions);
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
        Assert.False(h.Log.Contains("STATE_TX ON"));
    }

    [Fact]
    public async Task Delay_WithoutDongle_HibernateWatchdogRestoresOn_AndAllowsRetry()
    {
        await using var h = await EngineHarness.StartAsync(
            startMock: false,
            configureOptions: o =>
            {
                o.ActionDelayOverride = TimeSpan.FromMilliseconds(300);
                ShortWatchdogs(o, 400);
            },
            withPipe: true);
        Assert.True(await h.WaitUntilAsync(() => !h.Engine.GetStatus().Connection.Connected && h.Engine.GetStatus().Connection.LastError != null, 3000), h.Log.All);
        var client = h.CreatePipeClient();

        var response = await client.RunActionAsync("hibernate");
        Assert.NotNull(response);
        Assert.True(response!.Ok, response.Error + " " + response.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "hibernate", 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PendingAction == "hibernate" && h.Engine.GetStatus().Agent.ScheduledAction == null), h.Log.All);
        Assert.False(h.Engine.GetStatus().Agent.PcOn);
        Assert.False(h.Engine.GetStatus().Connection.Connected);

        // Watchdog after the launch (no dongle): pending cleared, ON restored locally, STATE ON not sent.
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("POWER_ACTION_NOT_COMPLETED action=hibernate timeout=0.4s"), 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null && h.Engine.GetStatus().Agent.ScheduledAction == null && !h.Engine.GetStatus().Agent.ActionInProgress, 1500), h.Log.All);
        Assert.True(h.Log.Contains("ACTION state restored to ON reason=watchdog:hibernate sent=False"), h.Log.All);
        Assert.False(h.Log.Contains("STATE_TX ON"));
        Assert.Single(h.Power.Actions);

        // Retry is accepted immediately: sleep is scheduled, launched by the timer and restores ON.
        var retry = await client.RunActionAsync("sleep");
        Assert.NotNull(retry);
        Assert.True(retry!.Ok, retry.Error + " " + retry.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 2 && h.Power.Actions[1] == "sleep", 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null && h.Engine.GetStatus().Agent.ScheduledAction == null && !h.Engine.GetStatus().Agent.ActionInProgress, 2000), h.Log.All);
        Assert.True(h.Log.Contains("ACTION state restored to ON reason=sleep_resumed sent=False"), h.Log.All);
        Assert.Equal(2, h.Power.Actions.Count);
    }

    [Fact]
    public async Task Delay_ConfiguredPowerDelaySeconds_IsUsedWhenNoOverride()
    {
        await using var h = await EngineHarness.StartAsync(
            initialConfig: ConfigJsonWithDelay(1),
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o =>
            {
                o.ActionDelayOverride = null;
                ShortWatchdogs(o, 2000);
            });
        await WaitConnectedAsync(h);
        Assert.Equal(1, h.Engine.GetConfig().PowerDelaySeconds);
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4), h.Log.All);
        var startedAt = DateTime.UtcNow;
        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION scheduled action=hibernate source=MAIN_OFF endpoint=4 delay=1s")), h.Log.All);

        await Task.Delay(500);
        Assert.Empty(h.Power.Actions);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "hibernate", 4000), h.Log.All);
        var elapsed = DateTime.UtcNow - startedAt;
        Assert.True(elapsed >= TimeSpan.FromMilliseconds(900), $"hibernate ran after {elapsed.TotalMilliseconds:0} ms; delay=1 s from config powerDelaySeconds was not honoured");
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok")), h.Log.All);

        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null), h.Log.All);
    }

    [Fact]
    public async Task Cancel_NoScheduledAction_ReturnsNotScheduled()
    {
        await using var h = await EngineHarness.StartAsync(
            configureOptions: o => o.ActionDelayOverride = TimeSpan.FromMilliseconds(400),
            withPipe: true);
        await WaitConnectedAsync(h);
        var client = h.CreatePipeClient();
        var cancel = await client.CancelActionAsync();
        Assert.NotNull(cancel);
        Assert.False(cancel!.Ok);
        Assert.Equal("not_scheduled", cancel.Error);
        Assert.Equal(PipeProtocol.ErrNotScheduled, cancel.Error);
        Assert.True(h.Log.Contains("CANCEL ignored: no scheduled action"));
        Assert.Empty(h.Power.Actions);
        Assert.Empty(h.Power.Aborts);
    }

    [Fact]
    public async Task Cancel_AfterDelayElapsed_IsNotScheduled_AndDoesNotStopPendingAction()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o =>
            {
                o.ActionDelayOverride = TimeSpan.FromMilliseconds(250);
                ShortWatchdogs(o, 500);
            },
            withPipe: true);
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4), h.Log.All);
        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok") && h.Engine.GetStatus().Agent.PendingAction == "hibernate"), h.Log.All);
        Assert.Null(h.Engine.GetStatus().Agent.ScheduledAction);

        // The launch already happened (hibernate.exe is running / hibernate initiated): there is nothing to cancel.
        var client = h.CreatePipeClient();
        var cancel = await client.CancelActionAsync();
        Assert.NotNull(cancel);
        Assert.False(cancel!.Ok);
        Assert.Equal("not_scheduled", cancel.Error);
        Assert.True(h.Log.Contains("CANCEL ignored: no scheduled action"));
        Assert.Empty(h.Power.Aborts);
        var pending = h.Engine.GetStatus();
        Assert.Equal("hibernate", pending.Agent.PendingAction);
        Assert.False(pending.Agent.PcOn);
        Assert.True(pending.Agent.ActionInProgress);

        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null), h.Log.All);
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
    }

    [Fact]
    public async Task DelayZero_ShutdownPassesT0_AndHibernateUsesNoOsDelay()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => ShortWatchdogs(o, 2000),
            withPipe: true);
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6), h.Log.All);
        await h.Mock.SendMainOffAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "shutdown"), h.Log.All);
        Assert.Equal(new[] { 0 }, h.Power.Delays.ToArray()); // shutdown.exe /s /f /t 0: no agent-side countdown
        Assert.Null(h.Engine.GetStatus().Agent.ScheduledAction);
        Assert.True(h.Log.Contains("ACTION shutdown initiated ok"));
        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null), h.Log.All);

        var client = h.CreatePipeClient();
        var hib = await client.RunActionAsync("hibernate");
        Assert.NotNull(hib);
        Assert.True(hib!.Ok, hib.Error + " " + hib.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 2 && h.Power.Actions[1] == "hibernate", 3000), h.Log.All);
        Assert.Equal(new[] { 0, 0 }, h.Power.Delays.ToArray()); // hibernate has no /t; delay 0 → immediate
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok")), h.Log.All);
        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null), h.Log.All);
    }
}
