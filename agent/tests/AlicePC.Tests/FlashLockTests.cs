using AlicePC.Agent;
using AlicePC.Update;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.3.3 ("Flash a new board"): the service-side flash lock. While the tray's wizard holds the board's
/// ROM port, a scheduled PC action (MAIN_OFF from Yandex or runAction over the pipe) and an OTA start must not
/// interrupt the flash; the lock is refused during an action/OTA and released (or auto-expires) afterwards.
/// </summary>
public class FlashLockTests
{
    [Fact]
    public async Task FlashLock_BlocksMainOff_RunAction_AndOtaStart_UntilReleased()
    {
        using var dir = new TempDir();
        var image = OtaTestData.BuildImage("0.3.1", 65536);
        var path = OtaTestData.WriteImage(dir, image);
        var sha = EspAppImage.Sha256Hex(image);

        await using var h = await EngineHarness.StartAsync(
            configureMock: m =>
            {
                m.Mac = "02A1B2C3D4E5";
                m.FirmwareVersion = "0.3.0";
                m.Ota = true;
                m.Pc = true;
            },
            configureOptions: o => o.TickInterval = TimeSpan.Zero,
            withPipe: true);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected && h.Engine.GetStatus().Agent.PcOn, 5000), h.Log.All);
        var client = h.CreatePipeClient();
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4));

        // The tray acquires the lock before opening the ROM port.
        var lockResp = await client.SetFlashBusyAsync(true);
        Assert.NotNull(lockResp);
        Assert.True(lockResp!.Ok, lockResp.Error + " " + lockResp.Detail);
        Assert.True(h.Engine.GetStatus().Agent.FlashBusy);
        Assert.True(h.Log.Contains("FLASH_LOCK held"), h.Log.All);

        // MAIN_OFF from the dongle (Yandex) is ignored while the board is being flashed: no hibernate starts.
        await h.Mock.SendMainOffAsync(4);
        await Task.Delay(350);
        Assert.Empty(h.Power.Actions);
        Assert.True(h.Log.Contains("ACTION ignored: hibernate source=MAIN_OFF"), h.Log.All);
        Assert.True(h.Log.Contains("flash lock"), h.Log.All);

        // A tray-initiated power action is refused with 'busy' (detail flash_in_progress).
        var action = await client.RunActionAsync("hibernate");
        Assert.NotNull(action);
        Assert.False(action!.Ok);
        Assert.Equal("busy", action.Error);
        Assert.Equal("flash_in_progress", action.Detail);

        // OTA cannot start while the flash lock is held (no OTA frames, firmware untouched).
        var ota = await client.OtaStartAsync(path, "0.3.1", image.LongLength, sha);
        Assert.NotNull(ota);
        Assert.False(ota!.Ok);
        Assert.Equal("ota_busy", ota.Error);
        Assert.Equal("flash_in_progress", ota.Detail);
        Assert.False(h.Engine.GetOtaStatus().InProgress);
        Assert.Equal("0.3.0", h.Mock.FirmwareVersion);
        Assert.DoesNotContain("@A|OTA|BEGIN", h.Mock.Received);

        // Release (finally of the wizard): power actions are accepted again (the wizard's success/error/cancel
        // paths all release; a vanished tray is covered by the 10-minute safety TTL).
        var rel = await client.SetFlashBusyAsync(false);
        Assert.NotNull(rel);
        Assert.True(rel!.Ok, rel.Error + " " + rel.Detail);
        Assert.False(h.Engine.GetStatus().Agent.FlashBusy);
        Assert.True(h.Log.Contains("FLASH_LOCK released"), h.Log.All);

        var run = await client.RunActionAsync("hibernate");
        Assert.NotNull(run);
        Assert.True(run!.Ok, run.Error + " " + run.Detail);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1, 5000), h.Log.All);
    }

    [Fact]
    public async Task FlashLock_IsRefusedWhilePcActionIsInFlight_AndAfterwardsCanBeAcquired()
    {
        await using var h = await EngineHarness.StartAsync(withPipe: true);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Connection.Connected && h.Engine.GetStatus().Agent.PcOn, 5000), h.Log.All);
        var client = h.CreatePipeClient();

        // Hold a hibernate action inside the fake power runner: the lock must be refused (the flash must not
        // start while the PC is on its way down).
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Power.Gate = gate.Task;
        await h.Mock.SelectAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Pc?.Selected == 4));
        await h.Mock.SendMainOffAsync(4);
        Assert.True(await h.WaitUntilAsync(() => h.Power.Actions.Count == 1));

        var refused = await client.SetFlashBusyAsync(true);
        Assert.NotNull(refused);
        Assert.False(refused!.Ok);
        Assert.Equal("busy", refused.Error);
        Assert.Equal("power_action", refused.Detail);
        Assert.False(h.Engine.GetStatus().Agent.FlashBusy);
        Assert.True(h.Log.Contains("FLASH_LOCK refused"), h.Log.All);

        // Let the action finish and the PC come back: the lock can now be taken and released.
        gate.TrySetResult();
        Assert.True(await h.WaitUntilAsync(() => h.Log.Contains("ACTION hibernate initiated ok"), 5000), h.Log.All);
        h.Engine.NotifySystemResume();
        Assert.True(await h.WaitUntilAsync(() => h.Engine.GetStatus().Agent.PcOn, 5000), h.Log.All);
        Assert.True(await h.WaitUntilAsync(() => !h.Engine.GetStatus().Agent.ActionInProgress, 5000), h.Log.All);

        var ok = await client.SetFlashBusyAsync(true);
        Assert.NotNull(ok);
        Assert.True(ok!.Ok, ok.Error + " " + ok.Detail);
        Assert.True(h.Engine.GetStatus().Agent.FlashBusy);

        var rel = await client.SetFlashBusyAsync(false);
        Assert.NotNull(rel);
        Assert.True(rel!.Ok, rel.Error + " " + rel.Detail);
        Assert.False(h.Engine.GetStatus().Agent.FlashBusy);
    }
}
