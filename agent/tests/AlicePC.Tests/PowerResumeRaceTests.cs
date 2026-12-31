using AlicePC.Agent;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.1.3: regression tests for the real-hibernate race found on 0.1.2. On the real PC shutdown.exe /h
/// returned only AFTER Resume; the action thread then re-armed the watchdog and stopped the heartbeat, so the
/// dongle reported HEARTBEAT_TIMEOUT/OFF and 35 s later a false POWER_ACTION_NOT_COMPLETED was logged.
/// Fix under test: the watchdog is armed BEFORE launch, Suspend/Resume/OnShutdown cancel it and bump the power
/// event generation; a launching call that returns after a power event must not re-arm the watchdog, must not
/// repeat STATE ON and must not stop the heartbeat. Real power actions are never executed (fake + gate).
/// </summary>
public class PowerResumeRaceTests
{
    private static async Task WaitConnectedAsync(EngineHarness h) =>
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected, 5000), h.Log.All);

    private static void ShortWatchdogs(AgentOptions options, int milliseconds)
    {
        options.ActionWatchdogHibernate = TimeSpan.FromMilliseconds(milliseconds);
        options.ActionWatchdogSleep = TimeSpan.FromMilliseconds(milliseconds);
        options.ActionWatchdogShutdown = TimeSpan.FromMilliseconds(milliseconds);
    }

    [Fact]
    public async Task Hibernate_ResumeWhileLaunchCallIsBlocked_DoesNotRearmWatchdogOrStopHeartbeat()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => ShortWatchdogs(o, 400));
        h.Power.Gate = gate.Task;
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4), h.Log.All);
        var onsBefore = h.Mock.Received.Count(l => l == "@A|STATE|ON");

        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION begin action=hibernate source=MAIN_OFF endpoint=4")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PendingAction == "hibernate"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "hibernate", 3000), h.Log.All); // blocked inside ExecuteAsync
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|STATE|OFF")), string.Join("\n", h.Mock.Received));

        // The real 0.1.2 timeline: the OS suspends, then resumes, while shutdown.exe /h is still blocked in its
        // call (it returned only after Resume on the real PC).
        h.Engine.NotifySystemSuspend();
        Assert.True(h.Log.Contains("SYSTEM suspend: cancelling watchdog for pending action=hibernate"), h.Log.All);
        Assert.False(h.Engine.GetStatus().Agent.PcOn);
        Assert.Null(h.Engine.GetStatus().Agent.PendingAction);

        h.Engine.NotifySystemResume();
        // Suspend already cancelled the watchdog, so Resume has no pending action left to cancel; it must restore
        // ON, immediately send STATE ON and resume the heartbeat.
        Assert.True(h.Log.Contains("SYSTEM resume"), h.Log.All);
        Assert.True(h.Log.Contains("STATE_TX ON reason=system_resume"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress), h.Log.All);

        // Heartbeats must resume IMMEDIATELY after Resume, even while the old launch call is still blocked.
        Assert.True(await h.Mock.WaitForCountAsync("@A|STATE|ON", onsBefore + 2, 2500), "heartbeat must resume immediately after Resume (no ~20 s gap)");

        // The blocked call finally returns success. It must be recognized as post-power-event completion.
        gate.TrySetResult();
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate completed after power events")), h.Log.All);
        Assert.Contains("pcOn=True; watchdog not armed", h.Log.All);
        Assert.False(h.Log.Contains("ACTION hibernate initiated ok"), "a completion after Resume must not arm the watchdog");
        Assert.False(h.Log.Contains("ACTION state restored to ON"), "Resume already restored ON; no duplicate restore");

        await Task.Delay(900); // well past the 400 ms watchdog
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"), "no false watchdog event after Resume");
        Assert.Single(h.Power.Actions);
        var status = h.Engine.GetStatus();
        Assert.True(status.Agent.PcOn);
        Assert.Null(status.Agent.PendingAction);
        Assert.Null(status.Agent.ScheduledAction);
        Assert.False(status.Agent.ActionInProgress);
        Assert.True(await h.Mock.WaitForCountAsync("@A|STATE|ON", onsBefore + 4, 3000), "heartbeats must keep flowing after the old call returns");
    }

    [Fact]
    public async Task Hibernate_ResumeOnlyWhileLaunchCallIsBlocked_DoesNotRearmWatchdog()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => ShortWatchdogs(o, 400));
        h.Power.Gate = gate.Task;
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4), h.Log.All);

        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION begin action=hibernate source=MAIN_OFF endpoint=4")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PendingAction == "hibernate"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "hibernate", 3000), h.Log.All); // blocked inside ExecuteAsync

        // Resume alone (no Suspend event observed) also cancels the pending watchdog and restores ON.
        h.Engine.NotifySystemResume();
        Assert.True(h.Log.Contains("SYSTEM resume: cancelling watchdog for pending action=hibernate"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress), h.Log.All);

        gate.TrySetResult();
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate completed after power events (generation 0->1); pcOn=True; watchdog not armed")), h.Log.All);
        Assert.False(h.Log.Contains("ACTION hibernate initiated ok"));
        Assert.False(h.Log.Contains("ACTION state restored to ON"));
        await Task.Delay(900);
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
        Assert.Single(h.Power.Actions);
        Assert.True(h.Engine.GetStatus().Agent.PcOn);
    }

    [Fact]
    public async Task Hibernate_SuspendWhileBlocked_ThenCallReturnsDuringSuspend_NoRearmUntilResume()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => ShortWatchdogs(o, 400));
        h.Power.Gate = gate.Task;
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4), h.Log.All);

        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION begin action=hibernate source=MAIN_OFF endpoint=4")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PendingAction == "hibernate"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "hibernate", 3000), h.Log.All); // blocked inside ExecuteAsync
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|STATE|OFF")), string.Join("\n", h.Mock.Received));

        // Suspend confirms that the PC is really going down: the watchdog is cancelled even if /h stays blocked
        // longer than its timeout. While the PC is suspended nothing may be restored or logged as "not completed".
        h.Engine.NotifySystemSuspend();
        Assert.True(h.Log.Contains("SYSTEM suspend: cancelling watchdog for pending action=hibernate"), h.Log.All);
        await Task.Delay(700); // past the 400 ms watchdog
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"), "a confirmed Suspend must not let the watchdog fire");
        var suspended = h.Engine.GetStatus();
        Assert.False(suspended.Agent.PcOn);
        Assert.Null(suspended.Agent.PendingAction);
        Assert.Null(suspended.Agent.ScheduledAction);
        Assert.False(suspended.Agent.ActionInProgress);

        // /h returns while the PC is still suspended (no Resume yet): no re-arm, no STATE ON, no heartbeat.
        gate.TrySetResult();
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate completed after power events (generation 0->1); pcOn=False; watchdog not armed")), h.Log.All);
        Assert.False(h.Log.Contains("ACTION hibernate initiated ok"));
        Assert.False(h.Log.Contains("ACTION state restored to ON"));
        Assert.False(h.Log.Contains("STATE_TX ON reason=system_resume"));
        await Task.Delay(500);
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
        Assert.Equal(1, h.Log.Count("STATE_TX ON")); // only the initial reason=connect; no STATE ON while suspended
        Assert.False(h.Engine.GetStatus().Agent.PcOn);
        Assert.Single(h.Power.Actions);

        // Resume then restores ON and the heartbeat immediately; the old call's completion is already history.
        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress), h.Log.All);
        Assert.True(h.Log.Contains("STATE_TX ON reason=system_resume"), h.Log.All);
        await Task.Delay(600);
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
        Assert.Single(h.Power.Actions);
    }

    [Fact]
    public async Task Shutdown_OnShutdownWhileLaunchCallIsBlocked_DoesNotRearmOrSendStateOn()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => ShortWatchdogs(o, 400));
        h.Power.Gate = gate.Task;
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6), h.Log.All);

        await h.Mock.SendMainOffAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION begin action=shutdown source=MAIN_OFF endpoint=6")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PendingAction == "shutdown"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "shutdown", 3000), h.Log.All); // blocked inside ExecuteAsync
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|STATE|OFF")), string.Join("\n", h.Mock.Received));
        var onsWhilePending = h.Mock.Received.Count(l => l == "@A|STATE|ON");

        // OnShutdown confirms that the system is really going down; the launching call is still blocked.
        h.Engine.NotifySystemShutdown();
        Assert.True(h.Log.Contains("SYSTEM shutdown: cancelling watchdog for pending action=shutdown"), h.Log.All);
        var off = h.Engine.GetStatus();
        Assert.False(off.Agent.PcOn);
        Assert.Null(off.Agent.PendingAction);
        Assert.Null(off.Agent.ScheduledAction);
        Assert.False(off.Agent.ActionInProgress);

        gate.TrySetResult();
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION shutdown completed after power events (generation 0->1); pcOn=False; watchdog not armed")), h.Log.All);
        Assert.False(h.Log.Contains("ACTION shutdown initiated ok"));
        Assert.False(h.Log.Contains("ACTION state restored to ON"));
        await Task.Delay(900); // past the 400 ms watchdog
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
        Assert.Single(h.Power.Actions);
        Assert.Equal(onsWhilePending, h.Mock.Received.Count(l => l == "@A|STATE|ON")); // no bogus STATE ON after OnShutdown
        Assert.False(h.Log.Contains("STATE_TX ON reason=watchdog:shutdown"));
    }

    [Fact]
    public async Task ResumeWhileBlocked_ThenTrayActionAccepted_OldCompletionDoesNotBreakTheNewAction()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => ShortWatchdogs(o, 500),
            withPipe: true);
        h.Power.Gate = gate.Task;
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4), h.Log.All);
        var onsBefore = h.Mock.Received.Count(l => l == "@A|STATE|ON");

        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION begin action=hibernate source=MAIN_OFF endpoint=4")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PendingAction == "hibernate"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "hibernate", 3000), h.Log.All); // blocked inside ExecuteAsync

        // Suspend + Resume while /h is still blocked, then the user requests a new action from the tray. Resume
        // cleared "busy", so the new action is accepted and queued behind the stuck worker.
        h.Engine.NotifySystemSuspend();
        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress), h.Log.All);
        Assert.True(await h.Mock.WaitForCountAsync("@A|STATE|ON", onsBefore + 2, 2500), "heartbeats must resume after Resume");

        var client = h.CreatePipeClient();
        var next = await client.RunActionAsync("shutdown");
        Assert.NotNull(next);
        Assert.True(next!.Ok, next.Error + " " + next.Detail);

        // The old call returns: it belongs to an older action id and must be ignored completely (no restore, no
        // re-arm, no touching the busy flag of the new action). The new shutdown then starts normally.
        gate.TrySetResult();
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 2 && h.Power.Actions[1] == "shutdown", 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION shutdown initiated ok")), h.Log.All);
        Assert.True(h.Log.Contains("ACTION hibernate completion ignored: action id"), h.Log.All);
        Assert.False(h.Log.Contains("ACTION hibernate initiated ok"));
        Assert.False(h.Log.Contains("ACTION state restored to ON"));
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));

        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress, 3000), h.Log.All);
        await Task.Delay(700);
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
        Assert.Equal(new[] { "hibernate", "shutdown" }, h.Power.Actions.ToArray());
    }
}
