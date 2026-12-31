using AlicePC.Agent;
using AlicePC.Power;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// Regression tests for the Major review finding: an accepted power action (exit code 0) does not guarantee that
/// the PC actually went down. The watchdog must restore the factual state (pcOn=true + STATE ON), clear busy and
/// allow a retry; Resume/Suspend/OnShutdown cancel it; failures restore ON immediately; sleep keeps its behavior.
/// Real power actions are never executed (RecordingPowerActions).
/// </summary>
public class PowerWatchdogTests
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
    public async Task ShutdownAcceptedButNotCompleted_WatchdogRestoresStateOn_ClearsBusy_AndAllowsRepeat()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => ShortWatchdogs(o, 400),
            withPipe: true);
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6));
        var client = h.CreatePipeClient();

        await h.Mock.SendMainOffAsync(6);

        // The fake executor returns success immediately but the "PC" stays up (no Resume): accepted != done.
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION shutdown initiated ok")), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|STATE|OFF")), string.Join("\n", h.Mock.Received));
        var pending = h.Engine.GetStatus();
        Assert.False(pending.Agent.PcOn);
        Assert.True(pending.Agent.ActionInProgress);
        Assert.Equal("shutdown", pending.Agent.PendingAction);
        Assert.Single(h.Power.Actions);

        // While awaiting the OS the action is busy: a tray action and another MAIN_OFF are refused.
        var busy = await client.RunActionAsync("sleep");
        Assert.NotNull(busy);
        Assert.False(busy!.Ok);
        Assert.Equal("busy", busy.Error);
        await h.Mock.SendMainOffAsync(5);
        await Task.Delay(120);
        Assert.Single(h.Power.Actions);
        Assert.True(h.Log.Contains("ACTION ignored: sleep source=MAIN_OFF — previous action 'shutdown' is still pending"), h.Log.All);

        // Watchdog fires: STATE ON restored, pending/busy cleared, factual state back to ON.
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("POWER_ACTION_NOT_COMPLETED action=shutdown timeout=0.4s"), 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Count(l => l == "@A|STATE|ON") >= 2), string.Join("\n", h.Mock.Received));
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Pc == true && h.Engine.GetStatus().Connection.Connected), h.Log.All);
        var restored = h.Engine.GetStatus();
        Assert.False(restored.Agent.ActionInProgress);
        Assert.Null(restored.Agent.PendingAction);
        Assert.True(restored.Agent.PcOn);
        Assert.True(h.Log.Contains("ACTION state restored to ON reason=watchdog:shutdown"), h.Log.All);
        Assert.Contains("power action not completed: shutdown", restored.LastError);

        // Repeat is possible from the tray: a new action is accepted (the fake "PC" stays up again).
        var again = await client.RunActionAsync("hibernate");
        Assert.NotNull(again);
        Assert.True(again!.Ok, again.Error + " " + again.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 2 && h.Power.Actions[1] == "hibernate"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok")), h.Log.All);
        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null, 3000), h.Log.All);
    }

    [Fact]
    public async Task HibernateWatchdog_IsCancelledByResume_NoNotCompletedEvent()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => ShortWatchdogs(o, 400));
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4));
        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PendingAction == "hibernate"), h.Log.All);

        // Resume arrives before the watchdog: it cancels the pending action and restores STATE ON.
        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null), h.Log.All);
        Assert.True(h.Log.Contains("SYSTEM resume: cancelling watchdog for pending action=hibernate"), h.Log.All);

        await Task.Delay(700); // well past the 400 ms watchdog
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"), h.Log.All);
        Assert.Single(h.Power.Actions);
        var status = h.Engine.GetStatus();
        Assert.True(status.Agent.PcOn);
        Assert.False(status.Agent.ActionInProgress);
        Assert.Null(status.Agent.PendingAction);
        Assert.True(await h.WaitForHeartbeatsAsync(3), "heartbeats must continue after resume");
    }

    [Fact]
    public async Task HibernateWatchdog_IsCancelledBySuspend_AndShutdownWatchdog_IsCancelledByOnShutdown()
    {
        // Hibernate: the OS Suspend event confirms that the system is really going down; the watchdog is cancelled.
        await using (var h = await EngineHarness.StartAsync(
                         configureMock: m => m.Mac = "02A1B2C3D4E5",
                         configureOptions: o => ShortWatchdogs(o, 350)))
        {
            await WaitConnectedAsync(h);
            await h.Mock.SelectAsync(4);
            Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4));
            await h.Mock.SendMainOffAsync(4);
            Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok")), h.Log.All);

            h.Engine.NotifySystemSuspend();
            Assert.True(h.Log.Contains("SYSTEM suspend: cancelling watchdog for pending action=hibernate"), h.Log.All);
            await Task.Delay(650);
            Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"), h.Log.All);
            Assert.False(h.Engine.GetStatus().Agent.PcOn);
            Assert.Null(h.Engine.GetStatus().Agent.PendingAction);

            h.Engine.NotifySystemResume();
            Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null), h.Log.All);
            await Task.Delay(200);
            Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"), h.Log.All);
            Assert.Single(h.Power.Actions);
        }

        // Shutdown: OnShutdown confirms the shutdown; the watchdog must not restore STATE ON afterwards.
        await using (var h = await EngineHarness.StartAsync(
                         configureMock: m => m.Mac = "02A1B2C3D4E5",
                         configureOptions: o => ShortWatchdogs(o, 350)))
        {
            await WaitConnectedAsync(h);
            await h.Mock.SelectAsync(6);
            Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6));
            await h.Mock.SendMainOffAsync(6);
            Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION shutdown initiated ok")), h.Log.All);

            h.Engine.NotifySystemShutdown();
            Assert.True(h.Log.Contains("SYSTEM shutdown: cancelling watchdog for pending action=shutdown"), h.Log.All);
            await Task.Delay(650);
            Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"), h.Log.All);
            var status = h.Engine.GetStatus();
            Assert.False(status.Agent.PcOn);
            Assert.Null(status.Agent.PendingAction);
            Assert.False(status.Agent.ActionInProgress);
            Assert.Single(h.Power.Actions);
            // No STATE ON was sent by a bogus watchdog; heartbeats stopped because the PC is "off".
            await Task.Delay(350);
            Assert.False(status.Agent.PcOn);
            Assert.True(h.Log.Contains("SYSTEM shutdown"), h.Log.All);
        }
    }

    [Fact]
    public async Task PowerActionFailure_RestoresStateOnImmediately_AndAllowsRetry()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => ShortWatchdogs(o, 400),
            withPipe: true);
        h.Power.ResultFactory = _ => new PowerActionResult(false, "boom (simulated start failure / non-zero exit)");
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6));
        var client = h.CreatePipeClient();

        var response = await client.RunActionAsync("shutdown");
        Assert.NotNull(response);
        Assert.True(response!.Ok, response.Error + " " + response.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION shutdown FAILED: boom (simulated start failure / non-zero exit)")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && !h.Engine.GetStatus().Agent.ActionInProgress && h.Engine.GetStatus().Agent.PendingAction == null), h.Log.All);
        Assert.True(h.Log.Contains("ACTION state restored to ON reason=action_failed:shutdown"), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Count(l => l == "@A|STATE|ON") >= 2), string.Join("\n", h.Mock.Received));

        await Task.Delay(650); // past the watchdog: a failed action must not trigger a bogus watchdog event
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"), h.Log.All);
        Assert.Single(h.Power.Actions);

        // Retry from the tray is accepted immediately (busy cleared).
        h.Power.ResultFactory = null;
        var retry = await client.RunActionAsync("sleep");
        Assert.NotNull(retry);
        Assert.True(retry!.Ok, retry.Error + " " + retry.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 2 && h.Power.Actions[1] == "sleep"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null), h.Log.All);
    }

    [Fact]
    public async Task SleepWatchdog_FiresWhileSuspendCallIsBlocked_ThenCompletionDoesNotDuplicateStateOn()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => ShortWatchdogs(o, 350));
        h.Power.Gate = gate.Task;
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(5);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 5));
        await h.Mock.SendMainOffAsync(5);

        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "sleep"), h.Log.All);
        // SetSuspendState "hangs" (PC did not sleep): the watchdog restores STATE ON while the call is still blocked.
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("POWER_ACTION_NOT_COMPLETED action=sleep timeout=0.4s"), 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress), h.Log.All);
        Assert.True(h.Log.Contains("ACTION state restored to ON reason=watchdog:sleep"), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|STATE|OFF") && lines.Count(l => l == "@A|STATE|ON") >= 2), string.Join("\n", h.Mock.Received));

        // The blocked call finally returns success: it must not send a duplicate restore or re-arm anything.
        gate.TrySetResult();
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION sleep call returned (fake sleep); already restored (resume/watchdog)")), h.Log.All);
        await Task.Delay(250);
        Assert.Single(h.Power.Actions);
        var status = h.Engine.GetStatus();
        Assert.True(status.Agent.PcOn);
        Assert.Null(status.Agent.PendingAction);
        Assert.False(status.Agent.ActionInProgress);
        Assert.True(h.Engine.GetStatus().Agent.PcOn);

        // Heartbeats resume after the watchdog restored ON.
        var ons = h.Mock.Received.Count(l => l == "@A|STATE|ON");
        Assert.True(await h.Mock.WaitForCountAsync("@A|STATE|ON", ons + 2, 3000), "heartbeats must resume after the watchdog restore");
    }

    [Fact]
    public void DefaultWatchdogs_AreWithinReviewedRanges_AndDevModeIsOffForServiceDefaults()
    {
        var options = new AgentOptions();
        Assert.Equal(TimeSpan.FromSeconds(35), options.ActionWatchdogHibernate);
        Assert.Equal(TimeSpan.FromSeconds(40), options.ActionWatchdogSleep);
        Assert.Equal(TimeSpan.FromSeconds(75), options.ActionWatchdogShutdown);
        Assert.InRange(options.ActionWatchdogHibernate.TotalSeconds, 30, 45);
        Assert.InRange(options.ActionWatchdogSleep.TotalSeconds, 30, 45);
        Assert.InRange(options.ActionWatchdogShutdown.TotalSeconds, 60, 90);
        Assert.False(options.DevMode);
        // v0.1.2: ACL hardening is opt-in; only the installed service enables it (for %ProgramData%\AlicePC).
        Assert.False(options.HardenDataAcl);
        Assert.False(options.AllowNonCanonicalDataAcl);
        Assert.False(options.PowerActions.IsSimulated);
    }

    [Fact]
    public async Task Watchdog_FiresWithoutDongle_RestoresStateOn_ClearsBusy_AndAllowsRetry()
    {
        // Residual review Major §3.1a: the watchdog must run while NO dongle is connected. A tray-initiated
        // action is allowed without a dongle; previously MainLoopAsync skipped Tick() in the disconnected branch,
        // so pendingAction stayed forever and every retry returned "busy".
        await using var h = await EngineHarness.StartAsync(
            startMock: false,
            configureOptions: o => ShortWatchdogs(o, 350),
            withPipe: true);
        Assert.True(await h.WaitUntilAsync(() => !h.Engine.GetStatus().Connection.Connected && h.Engine.GetStatus().Connection.LastError != null, 3000), h.Log.All);
        var client = h.CreatePipeClient();

        var response = await client.RunActionAsync("hibernate");
        Assert.NotNull(response);
        Assert.True(response!.Ok, response.Error + " " + response.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PendingAction == "hibernate"), h.Log.All);
        var pending = h.Engine.GetStatus();
        Assert.False(pending.Agent.PcOn);
        Assert.True(pending.Agent.ActionInProgress);
        Assert.False(pending.Connection.Connected);
        Assert.Contains("STATE OFF was not sent before action=hibernate", h.Log.All);
        Assert.Single(h.Power.Actions);

        // Watchdog fires in the disconnected branch: POWER_ACTION_NOT_COMPLETED, pcOn restored, busy cleared.
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("POWER_ACTION_NOT_COMPLETED action=hibernate timeout=0.4s"), 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress, 1500), h.Log.All);
        Assert.True(h.Log.Contains("ACTION state restored to ON reason=watchdog:hibernate sent=False"), h.Log.All);
        Assert.False(h.Log.Contains("STATE_TX ON")); // no channel: STATE ON is not sent; it will be sent after reconnect
        Assert.Single(h.Power.Actions);
        Assert.False(h.Engine.GetStatus().Connection.Connected);

        // Retry from the tray is accepted immediately (busy cleared); the fake sleep returns and restores ON.
        var retry = await client.RunActionAsync("sleep");
        Assert.NotNull(retry);
        Assert.True(retry!.Ok, retry.Error + " " + retry.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 2 && h.Power.Actions[1] == "sleep"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress, 2000), h.Log.All);
        Assert.True(h.Log.Contains("ACTION state restored to ON reason=sleep_resumed sent=False"), h.Log.All);
        Assert.Equal(2, h.Power.Actions.Count);
    }

    [Fact]
    public async Task Watchdog_FiresWhenDongleDisappearsDuringPendingAction_AndReconnectRestoresState()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => ShortWatchdogs(o, 700));
        await WaitConnectedAsync(h);
        var offsBefore = h.Mock.Received.Count(l => l == "@A|STATE|OFF");
        await h.Mock.SelectAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6));
        await h.Mock.SendMainOffAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION shutdown initiated ok")), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PendingAction == "shutdown"), h.Log.All);
        Assert.Equal(offsBefore + 1, h.Mock.Received.Count(l => l == "@A|STATE|OFF"));

        // The dongle vanishes while the action is pending (unplug/COM failure) and does not come back yet.
        h.Mock.StopListening();
        h.Mock.CloseConnection();
        Assert.True(await h.WaitUntilAsync(() => !h.Engine.GetStatus().Connection.Connected, 3000), h.Log.All);
        Assert.Contains("DONGLE disconnected", h.Log.All);

        // The watchdog still fires without a channel: factual state restored, pending cleared, no STATE ON sent.
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("POWER_ACTION_NOT_COMPLETED action=shutdown timeout=0.7s"), 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress, 1500), h.Log.All);
        Assert.True(h.Log.Contains("ACTION state restored to ON reason=watchdog:shutdown sent=False"), h.Log.All);
        Assert.Single(h.Power.Actions);
        Assert.False(h.Engine.GetStatus().Connection.Connected);

        // The dongle returns: the agent reconnects, sends the restored STATE ON, the dongle reports pc=1.
        h.Mock.Start();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected, 6000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Pc == true, 3000), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Count(l => l == "@A|STATE|ON") >= 2, 3000), string.Join("\n", h.Mock.Received));
        Assert.True(h.Log.Contains("STATE_TX ON reason=connect"), h.Log.All);

        // Repeat is possible: select lamp 6 and send MAIN_OFF again -> a second action executes.
        await h.Mock.SelectAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6), h.Log.All);
        await h.Mock.SendMainOffAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 2 && h.Power.Actions[1] == "shutdown"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION shutdown initiated ok") && h.Engine.GetStatus().Agent.PendingAction == "shutdown"), h.Log.All);
        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null, 3000), h.Log.All);
    }
}
