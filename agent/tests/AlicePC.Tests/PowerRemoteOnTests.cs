using AlicePC.Agent;
using AlicePC.Power;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.2.0 (review 0.1.3 M1): pressing On/"Включить" in Yandex during a delay countdown must cancel the scheduled
/// action. EV|WAKE|reason=cmd and/or STATE pc=1 (after STATE OFF was sent) are treated as a remote On:
/// hibernate/sleep are dropped synchronously; shutdown aborts the OS /t timer with shutdown.exe /a (the schedule
/// stays if /a fails); STATE ON is restored or skipped when the dongle already reports pc=1; the action never
/// starts at the deadline. The manual tray cancel (0.1.3) must keep working. Real power actions are never run.
/// </summary>
public class PowerRemoteOnTests
{
    private static async Task WaitConnectedAsync(EngineHarness h) =>
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected, 5000), h.Log.All);

    private static void ShortWatchdogs(AgentOptions options, int milliseconds)
    {
        options.ActionWatchdogHibernate = TimeSpan.FromMilliseconds(milliseconds);
        options.ActionWatchdogSleep = TimeSpan.FromMilliseconds(milliseconds);
        options.ActionWatchdogShutdown = TimeSpan.FromMilliseconds(milliseconds);
    }

    private static async Task SimulateRemoteOnAsync(EngineHarness h, bool withState = true)
    {
        h.Mock.Pc = true;
        await h.Mock.SendWakeAsync(wol: true, hid: false, hidMounted: false, reason: "cmd");
        if (withState)
        {
            await h.Mock.SendStateAsync();
        }
    }

    [Fact]
    public async Task RemoteOn_WakeCmd_CancelsScheduledHibernate_AndAllowsRetry()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => o.ActionDelayOverride = TimeSpan.FromMilliseconds(800));
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4), h.Log.All);
        var onsBefore = h.Mock.Received.Count(l => l == "@A|STATE|ON");

        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.ScheduledAction == "hibernate"), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|STATE|OFF")), string.Join("\n", h.Mock.Received));

        // Yandex "On" during the countdown: dongle sends EV|WAKE|reason=cmd and STATE pc=1.
        await SimulateRemoteOnAsync(h);

        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION cancelled reason=remote_on action=hibernate")), h.Log.All);
        Assert.Contains("STATE ON sent", h.Log.All);
        Assert.True(h.Log.Contains("STATE_TX ON reason=action_cancelled:hibernate"), h.Log.All);
        var status = h.Engine.GetStatus();
        Assert.True(status.Agent.PcOn);
        Assert.Null(status.Agent.ScheduledAction);
        Assert.Null(status.Agent.PendingAction);
        Assert.False(status.Agent.ActionInProgress);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Pc == true), h.Log.All);
        // heartbeat resumes immediately (after STATE ON)
        Assert.True(await h.Mock.WaitForCountAsync("@A|STATE|ON", onsBefore + 2, 2500), string.Join("\n", h.Mock.Received));

        // Past the original deadline: the hibernate action must not run and no watchdog event may appear.
        await Task.Delay(1200);
        Assert.Empty(h.Power.Actions);
        Assert.False(h.Log.Contains("ACTION begin action=hibernate"));
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));

        // Repeat MAIN_OFF after the remote-on cancel: the delay works again and the action executes.
        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.ScheduledAction == "hibernate"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "hibernate", 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok")), h.Log.All);
        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null), h.Log.All);
    }

    [Fact]
    public async Task RemoteOn_StatePc1Only_CancelsScheduledSleep_WithoutDuplicateStateOn()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => o.ActionDelayOverride = TimeSpan.FromMilliseconds(700));
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(5);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 5), h.Log.All);

        await h.Mock.SendMainOffAsync(5);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.ScheduledAction == "sleep"), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|STATE|OFF")), string.Join("\n", h.Mock.Received));
        var stateOnTxBefore = h.Log.Count("STATE_TX ON");

        // Only STATE pc=1 (no WAKE): the dongle already reports the PC as on, so no duplicate STATE ON is sent.
        h.Mock.Pc = true;
        await h.Mock.SendStateAsync();
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION cancelled reason=remote_on action=sleep")), h.Log.All);
        Assert.Contains("STATE ON not needed (dongle reported pc=1)", h.Log.All);
        Assert.Equal(stateOnTxBefore, h.Log.Count("STATE_TX ON"));
        var status = h.Engine.GetStatus();
        Assert.True(status.Agent.PcOn);
        Assert.Null(status.Agent.ScheduledAction);
        Assert.Null(status.Agent.PendingAction);
        Assert.False(status.Agent.ActionInProgress);

        await Task.Delay(1100); // past the 700 ms deadline
        Assert.Empty(h.Power.Actions);
        Assert.False(h.Log.Contains("ACTION begin action=sleep"));
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
        Assert.True(await h.Mock.WaitForCountAsync("@A|STATE|ON", 2, 2500), "heartbeat must resume after the remote-on cancel");

        // Repeat works: sleep is scheduled again, executes and (fake) restores ON.
        await h.Mock.SendMainOffAsync(5);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "sleep", 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null && h.Engine.GetStatus().Agent.ScheduledAction == null && !h.Engine.GetStatus().Agent.ActionInProgress, 3000), h.Log.All);
    }

    [Fact]
    public async Task RemoteOn_Shutdown_AbortsWithA_AndCancels_NoWatchdogOrSecondLaunch()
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
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "shutdown" && h.Engine.GetStatus().Agent.ScheduledAction == "shutdown" && h.Engine.GetStatus().Agent.PendingAction == "shutdown"), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|STATE|OFF")), string.Join("\n", h.Mock.Received));

        // On during the /t countdown: the agent must abort the OS timer with shutdown.exe /a.
        await SimulateRemoteOnAsync(h);

        Assert.True(await h.WaitUntilAsync(() => h.Power.Aborts.Count == 1 && h.Power.Aborts[0] == "shutdown", 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION cancelled reason=remote_on action=shutdown")), h.Log.All);
        Assert.True(h.Log.Contains("shutdown.exe /a ok (fake abort shutdown)"), h.Log.All);
        // STATE ON is sent for EV WAKE, or skipped when the dongle already reported pc=1 — both are accepted.
        Assert.True(h.Log.Contains("STATE ON sent") || h.Log.Contains("STATE ON not needed (dongle reported pc=1)"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.ScheduledAction == null && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress, 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Pc == true), h.Log.All);

        // Past the original /t + grace period: no shutdown countdown completion, no watchdog, no second launch.
        await Task.Delay(1800);
        Assert.Single(h.Power.Actions);
        Assert.Single(h.Power.Aborts);
        Assert.False(h.Log.Contains("ACTION shutdown /t countdown elapsed"));
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
        Assert.False(h.Log.Contains("ACTION state restored to ON"));

        // Repeat MAIN_OFF after the remote-on cancel is allowed again.
        await h.Mock.SendMainOffAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 2 && h.Power.Actions[1] == "shutdown", 3000), h.Log.All);
        h.Engine.NotifySystemShutdown();
        await Task.Delay(250);
        Assert.False(h.Engine.GetStatus().Agent.PcOn);
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
    }

    [Fact]
    public async Task RemoteOn_Shutdown_AbortFailure_KeepsSchedule_AndOnShutdownResolves()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o =>
            {
                o.ActionDelayOverride = TimeSpan.FromSeconds(1);
                ShortWatchdogs(o, 400);
            });
        h.Power.AbortFactory = _ => new PowerActionResult(false, "shutdown.exe /a exit=1190: shutdown already in progress");
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6), h.Log.All);
        await h.Mock.SendMainOffAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Engine.GetStatus().Agent.ScheduledAction == "shutdown" && h.Engine.GetStatus().Agent.PendingAction == "shutdown"), h.Log.All);

        await SimulateRemoteOnAsync(h, withState: false); // one signal → one /a attempt
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION remote_on cancel FAILED action=shutdown")), h.Log.All);
        Assert.Contains("shutdown", h.Power.Aborts);
        Assert.False(h.Log.Contains("ACTION cancelled reason=remote_on"));

        // /a failed: the OS still shuts down, so the schedule/pending stays and no STATE ON is sent.
        var still = h.Engine.GetStatus();
        Assert.False(still.Agent.PcOn);
        Assert.Equal("shutdown", still.Agent.ScheduledAction);
        Assert.Equal("shutdown", still.Agent.PendingAction);
        Assert.True(still.Agent.ActionInProgress);
        Assert.False(h.Log.Contains("STATE_TX ON reason=action_cancelled:shutdown"));
        Assert.False(h.Log.Contains("ACTION state restored to ON"));

        // OnShutdown resolves the pending action; no watchdog event afterwards.
        h.Engine.NotifySystemShutdown();
        await Task.Delay(700);
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
        var final = h.Engine.GetStatus();
        Assert.False(final.Agent.PcOn);
        Assert.Null(final.Agent.ScheduledAction);
        Assert.Null(final.Agent.PendingAction);
        Assert.False(final.Agent.ActionInProgress);
        Assert.Single(h.Power.Actions);
    }

    [Fact]
    public async Task RemoteOn_AfterCountdownElapsed_DuringShutdownTail_AbortsAndCancels()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o =>
            {
                o.ActionDelayOverride = TimeSpan.FromSeconds(1);
                ShortWatchdogs(o, 1500);
            });
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6), h.Log.All);
        await h.Mock.SendMainOffAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "shutdown"), h.Log.All);

        // N2 tail: the agent countdown has ended (scheduled gone), but the OS /t timer is still pending. On now
        // must still abort the shutdown with /a and restore ON instead of leaving the PC to shut down.
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION shutdown /t countdown elapsed"), 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.ScheduledAction == null && h.Engine.GetStatus().Agent.PendingAction == "shutdown"), h.Log.All);

        await SimulateRemoteOnAsync(h, withState: false);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION cancelled reason=remote_on action=shutdown source=remote_on remaining=0s")), h.Log.All);
        Assert.True(h.Log.Contains("shutdown.exe /a ok (fake abort shutdown)"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.ScheduledAction == null && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress, 3000), h.Log.All);
        Assert.Single(h.Power.Aborts);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Pc == true), h.Log.All);

        await Task.Delay(800);
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
        Assert.False(h.Log.Contains("ACTION state restored to ON"));
        Assert.Single(h.Power.Actions);
    }

    [Fact]
    public async Task RemoteOn_AfterReconnectPc1_CancelsScheduledHibernate_NoActionAtDeadline()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => o.ActionDelayOverride = TimeSpan.FromMilliseconds(900));
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4), h.Log.All);
        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.ScheduledAction == "hibernate"), h.Log.All);
        Assert.True(await h.Mock.WaitForAsync(lines => lines.Contains("@A|STATE|OFF")), string.Join("\n", h.Mock.Received));

        // The dongle disappears during the countdown and comes back reporting pc=1 (the PC is actually on, e.g. it
        // was woken while the USB link was down). That STATE in the handshake must cancel the scheduled action too.
        h.Mock.StopListening();
        h.Mock.CloseConnection();
        Assert.True(await h.WaitUntilAsync(() => !h.Engine.GetStatus().Connection.Connected, 3000), h.Log.All);
        h.Mock.Pc = true;
        h.Mock.Start();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected, 6000), h.Log.All);

        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION cancelled reason=remote_on action=hibernate")), h.Log.All);
        Assert.Contains("STATE ON not needed (dongle reported pc=1)", h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.ScheduledAction == null && h.Engine.GetStatus().Agent.PendingAction == null && !h.Engine.GetStatus().Agent.ActionInProgress, 3000), h.Log.All);
        // The reconnect STATE may be captured in the handshake ("STATE pc=1 on reconnect") or arrive right after it
        // ("STATE pc=1"); both cancel the schedule.
        Assert.True(h.Log.Contains("STATE pc=1 on reconnect") || h.Log.Contains("(STATE pc=1)"), h.Log.All);

        await Task.Delay(1300); // past the 900 ms deadline
        Assert.Empty(h.Power.Actions);
        Assert.False(h.Log.Contains("ACTION begin action=hibernate"));
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"));
        Assert.True(await h.Mock.WaitForCountAsync("@A|STATE|ON", 2, 3000), "heartbeat must resume after the reconnect cancel");
    }

    [Fact]
    public async Task WakeWithReasonTest_DoesNotCancelScheduledAction_ManualCancelStillWorks()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => o.ActionDelayOverride = TimeSpan.FromMilliseconds(900),
            withPipe: true);
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4), h.Log.All);
        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.ScheduledAction == "hibernate"), h.Log.All);

        // TEST WOL / a non-cmd WAKE must not be mistaken for Yandex "On".
        await h.Mock.SendWakeAsync(wol: true, hid: false, hidMounted: false, reason: "test");
        await Task.Delay(200);
        Assert.Equal("hibernate", h.Engine.GetStatus().Agent.ScheduledAction);
        Assert.False(h.Log.Contains("ACTION cancelled reason=remote_on"));

        // The manual tray cancel (0.1.3) is unchanged and still cancels the schedule.
        var client = h.CreatePipeClient();
        var cancel = await client.CancelActionAsync();
        Assert.NotNull(cancel);
        Assert.True(cancel!.Ok, cancel.Error + " " + cancel.Detail);
        Assert.True(h.Log.Contains("ACTION cancelled action=hibernate source=MAIN_OFF endpoint=4"), h.Log.All);
        Assert.False(h.Log.Contains("ACTION cancelled reason=remote_on"));
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.ScheduledAction == null), h.Log.All);
        await Task.Delay(1100);
        Assert.Empty(h.Power.Actions);
    }

    [Fact]
    public async Task StaleStatePc1_BeforeOffAcknowledged_DoesNotCancelScheduledHibernate()
    {
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => o.ActionDelayOverride = TimeSpan.FromMilliseconds(700));
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4), h.Log.All);

        // Reproduce a late acknowledgement of a heartbeat STATE ON sent before the countdown: the dongle reports
        // pc=1 BEFORE its pc=0 acknowledgement of our STATE OFF. This is not a remote On — the PC is not being
        // turned on; a real On sends EV WAKE reason=cmd. The scheduled hibernate must still run.
        h.Mock.Pc = true;
        await h.Mock.SendLineAsync("@A|EV|MAIN_OFF|sel=4");
        await h.Mock.SendLineAsync("@A|STATE|pc=1|pending=0|sel=4|lamps=4:1,5:0,6:0");
        await h.Mock.SendLineAsync("@A|STATE|pc=0|pending=0|sel=4|lamps=4:1,5:0,6:0");

        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.ScheduledAction == "hibernate"), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("STATE pc=1 before the STATE OFF was acknowledged")), h.Log.All);
        await Task.Delay(200);
        Assert.Equal("hibernate", h.Engine.GetStatus().Agent.ScheduledAction);
        Assert.False(h.Log.Contains("ACTION cancelled reason=remote_on"));

        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "hibernate", 3000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok")), h.Log.All);
        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.PendingAction == null), h.Log.All);
    }

    [Fact]
    public async Task RemoteOn_Shutdown_DeadlinePassesWhileAbortInFlight_ClearsPending_NoWatchdog()
    {
        // v0.2.1 (review 0.2.0 N1, second race): On is pinned to the schedule, but /a completes only after the
        // deadline moved the action to the pending tail. The pending shutdown (same id) must still be cleared.
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o =>
            {
                o.ActionDelayOverride = TimeSpan.FromSeconds(1);
                ShortWatchdogs(o, 700);
            });
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6), h.Log.All);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Power.AbortGate = gate.Task;
        await h.Mock.SendMainOffAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "shutdown"), h.Log.All);

        await SimulateRemoteOnAsync(h, withState: false);
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION shutdown /t countdown elapsed"), 8000), h.Log.All);
        Assert.Null(h.Engine.GetStatus().Agent.ScheduledAction);
        Assert.Equal("shutdown", h.Engine.GetStatus().Agent.PendingAction);

        gate.SetResult();
        Assert.True(await h.WaitUntilAsync(() => h.Power.Aborts.Count == 1 && h.Log.Contains("ACTION cancelled reason=remote_on action=shutdown"), 4000), h.Log.All);
        Assert.True(
            await h.WaitUntilAsync(
                () => h.Engine.GetStatus().Agent.PcOn
                    && h.Engine.GetStatus().Agent.PendingAction == null
                    && h.Engine.GetStatus().Agent.ScheduledAction == null
                    && !h.Engine.GetStatus().Agent.ActionInProgress,
                3000),
            h.Log.All);
        await Task.Delay(1000); // longer than the 0.7 s grace watchdog
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"), h.Log.All);
        Assert.False(h.Log.Contains("ACTION state restored to ON"));
        Assert.Single(h.Power.Actions);
    }

    [Fact]
    public async Task RemoteOn_Shutdown_PinnedToScheduleButTaskStartsAfterDeadline_FallsThroughToPending()
    {
        // v0.2.1 (review 0.2.0 N1, first race): the On signal was pinned with expectedScheduled=true while the
        // schedule still existed, but the cancel task takes the lock only after Tick cleared the schedule at the
        // deadline (pending shutdown with the same id remains). It must fall through to the pending branch and
        // still call /a, not drop the On.
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o =>
            {
                o.ActionDelayOverride = TimeSpan.FromSeconds(1);
                ShortWatchdogs(o, 800);
            });
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 6), h.Log.All);
        await h.Mock.SendMainOffAsync(6);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "shutdown"), h.Log.All);
        Assert.True(
            await h.WaitUntilAsync(
                () => h.Log.Contains("ACTION shutdown /t countdown elapsed")
                    && h.Engine.GetStatus().Agent.ScheduledAction == null
                    && h.Engine.GetStatus().Agent.PendingAction == "shutdown",
                8000),
            h.Log.All);

        // Simulate the exact race: the cancel task starts after the schedule is gone, still pinned expectedScheduled=true.
        var idField = typeof(AgentEngine).GetField("_pendingActionId", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(idField);
        var pendingId = Assert.IsType<long>(idField!.GetValue(h.Engine));
        var cancel = typeof(AgentEngine).GetMethod("CancelShutdownOnRemoteOnAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(cancel);
        var task = Assert.IsAssignableFrom<Task>(cancel!.Invoke(h.Engine, new object[] { true, "race-test", pendingId, true }));
        await task;

        Assert.Equal(new[] { "shutdown" }, h.Power.Aborts.ToArray());
        Assert.True(h.Log.Contains("ACTION cancelled reason=remote_on action=shutdown source=remote_on remaining=0s (race-test)"), h.Log.All);
        var final = h.Engine.GetStatus();
        Assert.True(final.Agent.PcOn);
        Assert.Null(final.Agent.PendingAction);
        Assert.Null(final.Agent.ScheduledAction);
        await Task.Delay(1100); // longer than the 0.8 s grace watchdog
        Assert.False(h.Log.Contains("POWER_ACTION_NOT_COMPLETED"), h.Log.All);
    }

    [Fact]
    public async Task HeartbeatEcho_StatePc1AfterOffAck_DoesNotCancelScheduledSleep()
    {
        // v0.2.1: a heartbeat STATE ON sent just before MAIN_OFF can be processed by the dongle after it already
        // reported pc=0 for our STATE OFF (as the mock did in a loaded run). Its echo (pc=1, pending=0) is our own
        // heartbeat, not a remote On: the scheduled action must still run.
        await using var h = await EngineHarness.StartAsync(
            configureMock: m => m.Mac = "02A1B2C3D4E5",
            configureOptions: o => o.ActionDelayOverride = TimeSpan.FromMilliseconds(900));
        await WaitConnectedAsync(h);
        await h.Mock.SelectAsync(5);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 5), h.Log.All);

        // Simulate a heartbeat STATE ON that was just put on the wire before the user pressed Off.
        var echoField = typeof(AgentEngine).GetField("_heartbeatEchoPending", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var sentField = typeof(AgentEngine).GetField("_lastHeartbeatSentUtc", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(echoField);
        Assert.NotNull(sentField);
        echoField!.SetValue(h.Engine, true);
        sentField!.SetValue(h.Engine, DateTime.UtcNow);
        // The dongle already considers the PC on (as after the preceding On): heartbeats then produce no echo of
        // their own, so the only pc=1 after MAIN_OFF is the one injected below.
        h.Mock.Pc = true;

        await h.Mock.SendMainOffAsync(5);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.ScheduledAction == "sleep"), h.Log.All);

        await h.Mock.SendLineAsync("@A|STATE|pc=0|pending=0|sel=5|lamps=4:0,5:1,6:0");
        await h.Mock.SendLineAsync("@A|STATE|pc=1|pending=0|sel=5|lamps=4:0,5:1,6:0");
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("echo of our own heartbeat STATE ON")), h.Log.All);
        Assert.False(h.Log.Contains("ACTION cancelled reason=remote_on"), h.Log.All);
        Assert.Equal("sleep", h.Engine.GetStatus().Agent.ScheduledAction);

        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1 && h.Power.Actions[0] == "sleep", 5000), h.Log.All);
        Assert.True(h.Log.Contains("ACTION begin action=sleep"), h.Log.All);
        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn && h.Engine.GetStatus().Agent.ScheduledAction == null), h.Log.All);
    }
}
