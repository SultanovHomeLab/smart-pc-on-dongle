using System.Diagnostics;
using AlicePC.Firmware;
using AlicePC.Firmware.Image;
using AlicePC.Firmware.Mock;
using AlicePC.Firmware.Rom;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.5.1, rebuilt in v0.5.2: a blank ESP32-S3 does not sit in ROM after erase_flash — it
/// cycles in a boot loop (port 303A:1001 appears ~2.2 s, disappears ~0.5 s; Windows chimes); SYNC is not answered
/// and the SYNC write usually fails with TransportLost (the chip reset, the USB port disappeared and the handle is
/// dead). 0.5.1 sent the DTR/RTS pulse to that dead handle with a wrong line train; 0.5.2:
///   - closes the dead handle, waits for the ROM port by PnP/VID-PID (same or a new COM, never a hard-coded COM),
///     opens the LIVE port and immediately runs the exact esptool 5.7.0 usb_jtag_bootloader_reset pulse
///     (RTS=false, DTR=false, 100 ms; DTR=true, RTS=false, 100 ms; RTS=true, DTR=false, RTS=true, 100 ms;
///     DTR=false, RTS=false — verified in UsbJtagResetTests, line re-writes included);
///   - if the device vanishes during the pulse (TransportLost), closes, waits for the port, reopens and repeats
///     the pulse from the start (up to 3 per cycle, esptool ResetStrategy; total pulses <= AutoResetAttempts);
///   - after a successful pulse closes, waits for the port to come back (download mode), reopens and retries SYNC;
///   - when the budget is exhausted reports SyncFailed (UI: BOOT+RESET hint, nothing was written), never the
///     "write interrupted" text (review 0.5.1 N1).
/// The mock only catches the boot loop on a LIVE (open) port pulse; a pulse on a closed/dead handle throws
/// TransportLost and leaves the board looping (the 0.5.1 defect). A board already stable in ROM (BOOT+RESET) is
/// connected on the first attempt without any reset, as before. All tests use the in-memory emulator; no real
/// COM port is opened.
/// </summary>
public class BootLoopTests
{
    private static FlasherTimings FastAuto => new()
    {
        SyncAttempts = 2,
        SyncPerAttemptMs = 30,
        FlashDataTimeoutMs = 80,
        FlashDataAttempts = 3,
        CommandTimeoutMs = 400,
        AutoResetAttempts = 3,
        AutoResetWindowMs = 2000,
        ResetPulseAttempts = 3,
        ResetEnumerationTimeoutMs = 200,
        ResetPollMs = 10,
        ResetSettleMs = 0,
    };

    private static readonly FlashBoardTimings FastBoard = new() { WaitForDongleMs = 400, ProbeHelloMs = 300, PollMs = 15 };

    private static List<string> Logs(Action<Action<string>> attach)
    {
        var log = new List<string>();
        attach(m => { lock (log) { log.Add(m); } });
        return log;
    }

    private static bool Contains(List<string> log, string fragment)
    {
        lock (log)
        {
            return log.Any(l => l.Contains(fragment, StringComparison.Ordinal));
        }
    }

    private static void AssertPulsedOnLivePortOnly(MockEsp32S3Rom mock)
    {
        // v0.5.2: the DTR/RTS pulse must be issued on a live (open) port — never on a dead handle.
        Assert.Equal(0, mock.RejectedPulseCalls);
        Assert.Equal(mock.DownloadModeEntries + mock.InterruptedPulses, mock.PulseCalls);
    }

    // ------------------------------------------------------------------ flasher core (Connect)

    [Fact]
    public void Connect_BootLoop_SyncNotAnswered_AutoResetCatches_AndSyncOk()
    {
        // Blank board cycling: SYNC is written but not answered. The flasher closes the port, reopens it and
        // sends the DTR/RTS pulse on the live port; the board latches download mode and answers SYNC.
        var mock = new MockEsp32S3Rom { BootLoop = true };
        var log = new List<string>();
        using var flasher = new Esp32S3RomFlasher(mock, m => { lock (log) { log.Add(m); } }, FastAuto);

        var chip = flasher.Connect();

        Assert.Equal(9u, chip.ChipId);
        Assert.Equal("ESP32-S3", chip.ChipName);
        Assert.Equal(1, mock.DownloadModeEntries);
        Assert.Equal(1, mock.PulseCalls);
        AssertPulsedOnLivePortOnly(mock);
        Assert.Contains(log, l => l.Contains("ROM auto-reset 1/", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("DTR/RTS pulse sent on the live port", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("ROM auto-reset: download mode caught after 1 reset(s); SYNC ok", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("SYNC ok", StringComparison.Ordinal));
        // SYNC was attempted again after the reset (2 attempts in the first round + the successful one).
        Assert.True(mock.Commands.Count(c => c.Op == (byte)RomOp.Sync) >= 3);
    }

    [Fact]
    public void Connect_BootLoop_TransportLostOnSync_AutoResetCatchesOnTheLivePort_NotOnTheDeadHandle()
    {
        // The hardware-like failure of 0.5.1: the SYNC write fails with TransportLost (chip reset → USB port gone
        // → the handle is dead). 0.5.1 tried EnterDownloadMode() on that dead handle; the mock now throws
        // TransportLost for a pulse on a closed/dead port and does NOT catch the boot loop — so a flasher that
        // pulsed the dead handle would fail here. 0.5.2 closes, waits/reopens the live port and pulses that.
        var mock = new MockEsp32S3Rom { BootLoop = true, BootLoopTransportLost = true };
        var log = new List<string>();
        using var flasher = new Esp32S3RomFlasher(mock, m => { lock (log) { log.Add(m); } }, FastAuto);

        var chip = flasher.Connect();

        Assert.Equal(9u, chip.ChipId);
        Assert.Equal(1, mock.DownloadModeEntries);
        Assert.Equal(1, mock.PulseCalls);
        Assert.Equal(0, mock.RejectedPulseCalls); // no pulse was sent to the dead handle
        AssertPulsedOnLivePortOnly(mock);
        Assert.Contains(log, l => l.Contains("ROM auto-reset 1/", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("TransportLost", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("closing the port, waiting for the ROM port (by VID/PID) and pulsing DTR/RTS on the live port", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("DTR/RTS pulse sent on the live port", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("ROM auto-reset: download mode caught after 1 reset(s); SYNC ok", StringComparison.Ordinal));
    }

    [Fact]
    public void Connect_StableRom_DoesNotToggleDtrRts_AndAnswersOnFirstSync()
    {
        // Regression: a board already in ROM (BOOT+RESET) must work exactly as before — no reset, one SYNC exchange.
        var mock = new MockEsp32S3Rom();
        var log = new List<string>();
        using var flasher = new Esp32S3RomFlasher(mock, m => { lock (log) { log.Add(m); } }, FastAuto);

        var chip = flasher.Connect();

        Assert.Equal(9u, chip.ChipId);
        Assert.Equal(0, mock.DownloadModeEntries);
        Assert.Equal(0, mock.PulseCalls);
        Assert.Equal(0, mock.RejectedPulseCalls);
        Assert.DoesNotContain(log, l => l.Contains("ROM auto-reset", StringComparison.Ordinal));
        Assert.Equal(1, mock.Commands.Count(c => c.Op == (byte)RomOp.Sync));
        Assert.Equal(0, mock.ResetPulses);
    }

    [Fact]
    public void Connect_BootLoop_Stuck_FailsWithSyncFailed_AfterLimitedPulses_AndKeepsBootHint()
    {
        var mock = new MockEsp32S3Rom { BootLoop = true, BootLoopIgnoreReset = true };
        var log = new List<string>();
        using var flasher = new Esp32S3RomFlasher(mock, m => { lock (log) { log.Add(m); } }, FastAuto);

        var sw = Stopwatch.StartNew();
        var ex = Assert.Throws<FlasherException>(() => flasher.Connect());
        sw.Stop();

        Assert.Equal(FlasherErrorCode.SyncFailed, ex.Code);
        Assert.Contains("BOOT", ex.Message);
        Assert.Contains("RESET", ex.Message);
        Assert.Contains("Запись не начиналась", ex.Message);
        Assert.Equal(3, mock.DownloadModeEntries); // bounded by AutoResetAttempts (3)
        Assert.Equal(3, mock.PulseCalls);
        AssertPulsedOnLivePortOnly(mock);
        Assert.Contains(log, l => l.Contains("ROM auto-reset 3/3", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("giving up after 3/3 pulse(s)", StringComparison.Ordinal));
        Assert.DoesNotContain(log, l => l.Contains("download mode caught", StringComparison.Ordinal));
        Assert.True(sw.ElapsedMilliseconds < 5000, $"auto-catch must be bounded (took {sw.ElapsedMilliseconds} ms)");
    }

    [Fact]
    public void Connect_BootLoop_TransportLostStuck_NormalizesFinalErrorToSyncFailed_NotTransportLost()
    {
        // v0.5.2 (review 0.5.1 N1): the last error before giving up is TransportLost, but this is a
        // connect-phase failure ("board not caught in download mode") — the result must be SyncFailed so the UI
        // shows the BOOT+RESET hint (flash.err.no_board), not "connection lost while writing" (flash.err.write).
        var mock = new MockEsp32S3Rom { BootLoop = true, BootLoopTransportLost = true, BootLoopIgnoreReset = true };
        var log = new List<string>();
        using var flasher = new Esp32S3RomFlasher(mock, m => { lock (log) { log.Add(m); } }, FastAuto);

        var ex = Assert.Throws<FlasherException>(() => flasher.Connect());

        Assert.Equal(FlasherErrorCode.SyncFailed, ex.Code);
        Assert.Contains("BOOT", ex.Message);
        Assert.Contains("RESET", ex.Message);
        Assert.Contains("Запись не начиналась", ex.Message);
        Assert.Equal(3, mock.DownloadModeEntries);
        Assert.Equal(3, mock.PulseCalls);
        AssertPulsedOnLivePortOnly(mock);
        Assert.Contains(log, l => l.Contains("giving up after 3/3 pulse(s): TransportLost", StringComparison.Ordinal));
    }

    [Fact]
    public void Connect_BootLoop_WindowExpires_StopsRetryingBeforeAttemptsExhausted()
    {
        // AutoResetWindowMs caps the whole auto-catch phase: attempts=10, window=40 ms, stuck board.
        var mock = new MockEsp32S3Rom { BootLoop = true, BootLoopIgnoreReset = true };
        var timings = new FlasherTimings
        {
            SyncAttempts = 1,
            SyncPerAttemptMs = 10,
            FlashDataTimeoutMs = 80,
            FlashDataAttempts = 3,
            CommandTimeoutMs = 400,
            AutoResetAttempts = 10,
            AutoResetWindowMs = 40,
            ResetPulseAttempts = 3,
            ResetEnumerationTimeoutMs = 20,
            ResetPollMs = 5,
            ResetSettleMs = 0,
        };
        using var flasher = new Esp32S3RomFlasher(mock, null, timings);

        var sw = Stopwatch.StartNew();
        var ex = Assert.Throws<FlasherException>(() => flasher.Connect());
        sw.Stop();

        Assert.Equal(FlasherErrorCode.SyncFailed, ex.Code);
        Assert.True(mock.DownloadModeEntries >= 1, "at least one live pulse must have been attempted inside the window");
        Assert.True(mock.DownloadModeEntries < 10, $"the window must cut the retries short (pulses={mock.DownloadModeEntries})");
        AssertPulsedOnLivePortOnly(mock);
        Assert.True(sw.ElapsedMilliseconds < 3000, $"bounded by the window (took {sw.ElapsedMilliseconds} ms)");
    }

    [Fact]
    public void Connect_BootLoop_PortVanishesDuringPulse_ReopensAndRepeatsThePulse_ThenCatches()
    {
        // esptool ResetStrategy: the device disappears while the pulse is being sent (line write throws
        // TransportLost, handle dead). The flasher must close, wait for the port, reopen it and repeat the pulse
        // from the start — and only then SYNC. The interrupted pulse does not catch the board.
        var mock = new MockEsp32S3Rom { BootLoop = true, BootLoopTransportLost = true, BootLoopPulseInterrupts = 1 };
        var log = new List<string>();
        using var flasher = new Esp32S3RomFlasher(mock, m => { lock (log) { log.Add(m); } }, FastAuto);

        var chip = flasher.Connect();

        Assert.Equal(9u, chip.ChipId);
        Assert.Equal(1, mock.InterruptedPulses);
        Assert.Equal(1, mock.DownloadModeEntries);
        Assert.Equal(2, mock.PulseCalls); // 1 interrupted + 1 successful
        AssertPulsedOnLivePortOnly(mock);
        Assert.Contains(log, l => l.Contains("the port vanished during the DTR/RTS pulse (TransportLost); reopening and repeating the pulse", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("DTR/RTS pulse sent on the live port", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("download mode caught after 2 reset(s); SYNC ok", StringComparison.Ordinal));
    }

    [Fact]
    public void Connect_BootLoop_PulseInterruptedByEveryAttempt_FailsCleanlyAfterPerCyclePulseAttempts()
    {
        // ResetPulseAttempts bounds the pulse retries inside one cycle: a board whose port vanishes on every pulse
        // gets at most 3 pulses per cycle (AutoResetAttempts=3 total here), then a clear SyncFailed.
        var mock = new MockEsp32S3Rom { BootLoop = true, BootLoopTransportLost = true, BootLoopPulseInterrupts = 100 };
        var log = new List<string>();
        using var flasher = new Esp32S3RomFlasher(mock, m => { lock (log) { log.Add(m); } }, FastAuto);

        var ex = Assert.Throws<FlasherException>(() => flasher.Connect());

        Assert.Equal(FlasherErrorCode.SyncFailed, ex.Code);
        Assert.Equal(3, mock.InterruptedPulses);
        Assert.Equal(0, mock.DownloadModeEntries);
        Assert.Equal(3, mock.PulseCalls);
        AssertPulsedOnLivePortOnly(mock);
        Assert.Contains(log, l => l.Contains("the port vanished during the DTR/RTS pulse", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("giving up after 3/3 pulse(s)", StringComparison.Ordinal));
        Assert.DoesNotContain(log, l => l.Contains("download mode caught", StringComparison.Ordinal));
    }

    [Fact]
    public void FlasherTimings_AutoCatchDefaults_AreBoundedAndProductionSized()
    {
        var t = new FlasherTimings();
        Assert.Equal(5, t.AutoResetAttempts);
        Assert.Equal(20000, t.AutoResetWindowMs);
        Assert.Equal(3, t.ResetPulseAttempts);
        Assert.Equal(3000, t.ResetEnumerationTimeoutMs);
        Assert.InRange(t.ResetPollMs, 10, 1000);
        Assert.InRange(t.ResetSettleMs, 0, 2000);
    }

    [Fact]
    public void Connect_BootLoop_CancelledDuringAutoCatch_ThrowsCancelled_AndDoesNotPulse()
    {
        // Cancellation is honoured in the auto-catch phase: the token is cancelled while the flasher closes the
        // failed handle (before any pulse), so no pulse is sent and the standard OperationCanceledException surfaces.
        var mock = new MockEsp32S3Rom { BootLoop = true, BootLoopTransportLost = true };
        using var cts = new CancellationTokenSource();
        using var transport = new CancelOnCloseTransport(mock, cts);
        using var flasher = new Esp32S3RomFlasher(transport, null, FastAuto);

        Assert.ThrowsAny<OperationCanceledException>(() => flasher.Connect(ct: cts.Token));

        Assert.Equal(0, mock.PulseCalls);
        Assert.Equal(0, mock.DownloadModeEntries);
        Assert.Equal(0, mock.RejectedPulseCalls);
    }

    // ------------------------------------------------------------------ mock: pulse on a live port only

    [Fact]
    public void Mock_PulseOnDeadHandle_DoesNotCatchBootLoop_AndThrowsTransportLost()
    {
        // v0.5.2: test on the 0.5.1 defect itself. The chip resets during the SYNC write → the USB port
        // is gone and the handle is dead. A pulse on that dead handle must throw TransportLost and must NOT catch
        // the boot loop; only reopening the port and pulsing the live handle catches it.
        var mock = new MockEsp32S3Rom { BootLoop = true, BootLoopTransportLost = true };
        mock.Open();
        var syncFrame = Slip.Encode(RomFrames.BuildRequest(RomOp.Sync, new byte[36], 0));

        var lost = Assert.Throws<FlasherException>(() => mock.Write(syncFrame));
        Assert.Equal(FlasherErrorCode.TransportLost, lost.Code);
        Assert.False(mock.IsOpen); // the device disappeared: the handle is dead

        var deadPulse = Assert.Throws<FlasherException>(() => mock.EnterDownloadMode());
        Assert.Equal(FlasherErrorCode.TransportLost, deadPulse.Code);
        Assert.Equal(1, mock.RejectedPulseCalls);
        Assert.Equal(1, mock.PulseCalls);
        Assert.Equal(0, mock.DownloadModeEntries); // the dead-handle pulse did not catch the board

        // The boot loop is still active: opening the port alone does not catch it — a live pulse is required.
        mock.BootLoopTransportLost = false; // the port is back; SYNC is still unanswered until a live pulse
        mock.Open();
        using (var noPulse = new Esp32S3RomFlasher(mock, null, new FlasherTimings { SyncAttempts = 1, SyncPerAttemptMs = 20, AutoResetAttempts = 0 }))
        {
            var stillLooping = Assert.Throws<FlasherException>(() => noPulse.Connect());
            Assert.Equal(FlasherErrorCode.SyncFailed, stillLooping.Code);
        }
        Assert.Equal(0, mock.DownloadModeEntries);

        // Now the real catch: the live port + pulse (exactly what the 0.5.2 flasher does), then SYNC answers.
        mock.Open();
        mock.EnterDownloadMode();
        Assert.Equal(2, mock.PulseCalls);
        Assert.Equal(1, mock.RejectedPulseCalls);
        Assert.Equal(1, mock.DownloadModeEntries);
        using var flasher = new Esp32S3RomFlasher(mock, null, new FlasherTimings { SyncAttempts = 2, SyncPerAttemptMs = 20, AutoResetAttempts = 0 });
        var chip = flasher.Connect();
        Assert.Equal(9u, chip.ChipId);
    }

    // ------------------------------------------------------------------ end-to-end wizard flow (NewBoard)

    private static MockFlashEnvironment RomOnly()
    {
        var env = new MockFlashEnvironment(new[] { MockFlashEnvironment.RomPort("COM15") });
        return env;
    }

    private static void AssertSegmentsWritten(MockEsp32S3Rom rom, FirmwareImage image)
    {
        Assert.True(rom.Flash.AsSpan(0, image.Segments[0].Data.Length).SequenceEqual(image.Segments[0].Data), "bootloader bytes");
        Assert.True(rom.Flash.AsSpan(0x8000, image.Segments[1].Data.Length).SequenceEqual(image.Segments[1].Data), "partition table bytes");
        Assert.True(rom.Flash.AsSpan(0x20000, image.Segments[2].Data.Length).SequenceEqual(image.Segments[2].Data), "app bytes");
        Assert.All(rom.Flash.AsSpan(FlashLayout.NvsOffset, FlashLayout.NvsSize).ToArray(), b => Assert.Equal(0xFF, b));
        Assert.All(rom.Flash.AsSpan(FlashLayout.PhyInitOffset, FlashLayout.PhyInitSize).ToArray(), b => Assert.Equal(0xFF, b));
        Assert.All(rom.Flash.AsSpan(FlashLayout.OtaDataOffset, FlashLayout.OtaDataSize).ToArray(), b => Assert.Equal(0xFF, b));
    }

    [Fact]
    public async Task FlashBoard_BootLoop_NewBoard_AutoCatches_AndWritesThreeSegments_ThenHello()
    {
        var env = RomOnly();
        env.Rom.BootLoop = true; // blank board cycles: SYNC is not answered until the live-port DTR/RTS pulse
        env.BootLoopPort = true; // its port also comes and goes before download mode is entered
        var image = EmbeddedFirmware.LoadImage();
        var log = new List<string>();
        var svc = new FlashBoardService(env, FastBoard, m => { lock (log) { log.Add(m); } }, serviceHelloProbe: null, flasherTimings: FastAuto);

        var result = await svc.RunAsync(FlashMode.NewBoard, image, "COM15");

        Assert.True(result.Ok, $"{result.ErrorCode} {result.Detail}");
        Assert.Equal(FlashMode.NewBoard, result.Mode);
        Assert.Equal("0.7.6", result.Version);
        Assert.Equal(1, env.Rom.DownloadModeEntries);
        Assert.Equal(1, env.Rom.PulseCalls);
        AssertPulsedOnLivePortOnly(env.Rom);
        Assert.Equal(1, env.Rom.ResetPulses);
        Assert.True(env.Rom.Rebooted);
        Assert.Equal("02:AA:BB:CC:DD:EE", result.Chip!.Mac);
        Assert.Equal(1_571_024, result.Flash!.BytesWritten);
        Assert.Equal(new[] { "bootloader", "partition_table", "app" }, result.Flash.SegmentsWritten.ToArray());
        Assert.NotNull(result.Hello);
        Assert.Equal("0.7.6", result.Hello!.Firmware);
        Assert.True(result.Hello.Ota);
        Assert.Equal("COM16", result.DonglePort);
        AssertSegmentsWritten(env.Rom, image);
        // The auto-catch is visible in the agent-style log (service prefixes flasher messages with "FLASH ").
        Assert.Contains(log, l => l.Contains("FLASH ROM auto-reset 1/", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("FLASH ROM auto-reset 1/3: DTR/RTS pulse sent on the live port", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("(esptool usb_jtag_bootloader_reset)", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("FLASH ROM auto-reset: download mode caught after 1 reset(s); SYNC ok", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("FLASH SYNC ok", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("FLASH hello ok: fw=0.7.6 ota=1", StringComparison.Ordinal));
        Assert.Equal(1, env.TransportOpened); // one transport, reopened across the reset/pulse inside the flasher
    }

    [Fact]
    public async Task FlashBoard_BootLoop_TransportLost_NewBoard_PulsesOnLivePort_AndSucceeds()
    {
        // The real-hardware-like failure: SYNC write → TransportLost (port gone, dead handle). The flasher must
        // not pulse the dead handle; it reopens the live port, pulses and flashes.
        var env = RomOnly();
        env.Rom.BootLoop = true;
        env.Rom.BootLoopTransportLost = true;
        env.BootLoopPort = true;
        var image = EmbeddedFirmware.LoadImage();
        var log = new List<string>();
        var svc = new FlashBoardService(env, FastBoard, m => { lock (log) { log.Add(m); } }, serviceHelloProbe: null, flasherTimings: FastAuto);

        var result = await svc.RunAsync(FlashMode.NewBoard, image, "COM15");

        Assert.True(result.Ok, $"{result.ErrorCode} {result.Detail}");
        Assert.Equal(1, env.Rom.DownloadModeEntries);
        Assert.Equal(1, env.Rom.PulseCalls);
        AssertPulsedOnLivePortOnly(env.Rom);
        Assert.Equal("0.7.6", result.Hello!.Firmware);
        Assert.Equal(1_571_024, result.Flash!.BytesWritten);
        AssertSegmentsWritten(env.Rom, image);
        Assert.Contains(log, l => l.Contains("FLASH ROM auto-reset 1/", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("closing the port, waiting for the ROM port (by VID/PID) and pulsing DTR/RTS on the live port", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("DTR/RTS pulse sent on the live port", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("FLASH ROM auto-reset: download mode caught after 1 reset(s); SYNC ok", StringComparison.Ordinal));
        Assert.Equal(1, env.TransportOpened);
    }

    [Fact]
    public async Task FlashBoard_BootLoop_PulseInterrupted_NewBoard_RepeatsPulseOnReopenedPort_AndFlashes()
    {
        // The device vanishes during the first live pulse (TransportLost): close → wait for the port → reopen →
        // repeat the pulse from the start → the board is caught and the whole flash succeeds.
        var env = RomOnly();
        env.Rom.BootLoop = true;
        env.Rom.BootLoopTransportLost = true;
        env.BootLoopPort = true;
        env.Rom.BootLoopPulseInterrupts = 1;
        var image = EmbeddedFirmware.LoadImage();
        var log = new List<string>();
        var svc = new FlashBoardService(env, FastBoard, m => { lock (log) { log.Add(m); } }, serviceHelloProbe: null, flasherTimings: FastAuto);

        var result = await svc.RunAsync(FlashMode.NewBoard, image, "COM15");

        Assert.True(result.Ok, $"{result.ErrorCode} {result.Detail}");
        Assert.Equal(1, env.Rom.InterruptedPulses);
        Assert.Equal(1, env.Rom.DownloadModeEntries);
        Assert.Equal(2, env.Rom.PulseCalls);
        AssertPulsedOnLivePortOnly(env.Rom);
        Assert.Equal(1_571_024, result.Flash!.BytesWritten);
        Assert.Equal("0.7.6", result.Hello!.Firmware);
        Assert.True(result.Hello.Ota);
        AssertSegmentsWritten(env.Rom, image);
        Assert.Contains(log, l => l.Contains("FLASH ROM auto-reset 1/3: the port vanished during the DTR/RTS pulse (TransportLost); reopening and repeating the pulse", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("FLASH ROM auto-reset 2/3: DTR/RTS pulse sent on the live port", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("FLASH ROM auto-reset: download mode caught after 2 reset(s); SYNC ok", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("FLASH hello ok: fw=0.7.6 ota=1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FlashBoard_BootLoop_Stuck_FailsCleanly_NoWrites_AndReportsSyncFailed()
    {
        var env = RomOnly();
        env.Rom.BootLoop = true;
        env.Rom.BootLoopIgnoreReset = true;
        env.BootLoopPort = true;
        var image = EmbeddedFirmware.LoadImage();
        var log = new List<string>();
        var svc = new FlashBoardService(env, FastBoard, m => { lock (log) { log.Add(m); } }, serviceHelloProbe: null, flasherTimings: FastAuto);

        var result = await svc.RunAsync(FlashMode.NewBoard, image, "COM15");

        Assert.False(result.Ok);
        Assert.False(result.Cancelled);
        // v0.5.2 (review N1): the result is SyncFailed (UI: BOOT+RESET hint), not TransportLost.
        Assert.Equal(FlasherErrorCode.SyncFailed, result.ErrorCode);
        Assert.Equal("flash", result.FailedStage);
        Assert.Contains("Запись не начиналась", result.Detail ?? string.Empty);
        Assert.Equal(3, env.Rom.DownloadModeEntries);
        Assert.Equal(3, env.Rom.PulseCalls);
        AssertPulsedOnLivePortOnly(env.Rom);
        Assert.Empty(env.Rom.EraseRanges); // nothing was erased or written
        Assert.All(env.Rom.Flash.AsSpan(FlashLayout.NvsOffset, FlashLayout.NvsSize).ToArray(), b => Assert.Equal(0xFF, b));
        Assert.Contains(log, l => l.Contains("FLASH ROM auto-reset 3/3", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("FLASH ROM auto-reset: giving up after 3/3 pulse(s)", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("FLASH failed stage=flash code=SyncFailed", StringComparison.Ordinal));
        Assert.Contains("BOOT", result.Detail!);
        Assert.Contains("RESET", result.Detail!);
    }

    [Fact]
    public async Task FlashBoard_BootLoop_TransportLostStuck_NormalizesFinalErrorToSyncFailed_NoWrites()
    {
        // Last error TransportLost (the port keeps disappearing), board ignores the pulse: the result must still be
        // SyncFailed (not "connection lost while writing"), and the flash memory must be untouched.
        var env = RomOnly();
        env.Rom.BootLoop = true;
        env.Rom.BootLoopTransportLost = true;
        env.Rom.BootLoopIgnoreReset = true;
        env.BootLoopPort = true;
        var image = EmbeddedFirmware.LoadImage();
        var log = new List<string>();
        var svc = new FlashBoardService(env, FastBoard, m => { lock (log) { log.Add(m); } }, serviceHelloProbe: null, flasherTimings: FastAuto);

        var result = await svc.RunAsync(FlashMode.NewBoard, image, "COM15");

        Assert.False(result.Ok);
        Assert.Equal(FlasherErrorCode.SyncFailed, result.ErrorCode);
        Assert.Equal("flash", result.FailedStage);
        Assert.Contains("Запись не начиналась", result.Detail ?? string.Empty);
        Assert.Equal(3, env.Rom.DownloadModeEntries);
        AssertPulsedOnLivePortOnly(env.Rom);
        Assert.Empty(env.Rom.EraseRanges);
        Assert.Equal(0, env.Rom.ResetPulses);
        Assert.Contains(log, l => l.Contains("FLASH ROM auto-reset: giving up after 3/3 pulse(s): TransportLost", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("FLASH failed stage=flash code=SyncFailed", StringComparison.Ordinal));
    }

    [Fact]
    public void BootLoopPort_CyclesUntilDownloadMode_ThenStaysPresent()
    {
        // The blank board's 303A:1001 port appears ~2.2 s and disappears ~0.5 s; the mock toggles it on every scan
        // until EnterDownloadMode() is called, after which it stays present (stable bootloader).
        var env = RomOnly();
        env.Rom.BootLoop = true;
        env.BootLoopPort = true;

        var scan1 = FlashPortSelector.Select(env.FindEspPorts());
        var scan2 = FlashPortSelector.Select(env.FindEspPorts());
        var scan3 = FlashPortSelector.Select(env.FindEspPorts());
        Assert.Equal(FlashPortStatus.OneRom, scan1.Status);
        Assert.Equal("COM15", scan1.Selected!.ComPort);
        Assert.Equal(FlashPortStatus.NoBoard, scan2.Status); // the port was momentarily gone
        Assert.Equal(FlashPortStatus.OneRom, scan3.Status);

        env.Rom.Open();
        env.Rom.EnterDownloadMode(); // the flasher caught it (live pulse)
        for (var i = 0; i < 5; i++)
        {
            var sel = FlashPortSelector.Select(env.FindEspPorts());
            Assert.Equal(FlashPortStatus.OneRom, sel.Status);
            Assert.Equal("COM15", sel.Selected!.ComPort);
        }
    }

    [Fact]
    public void MockFlashEnvironment_ResolveRomPort_BlipsWhileLooping_ThenStableAfterLivePulse()
    {
        // v0.5.2: the resolver reports "no ROM port yet" (null) every other poll while the board cycles in
        // the boot loop; the flasher must keep waiting (not open a dead port / not pulse) until the port is present;
        // after the live pulse the port is stable.
        var env = RomOnly();
        env.Rom.BootLoop = true;
        env.BootLoopPort = true;

        var first = env.ResolveRomPort("COM15");
        var second = env.ResolveRomPort("COM15");
        var third = env.ResolveRomPort("COM15");
        Assert.Equal("COM15", first);
        Assert.Null(second); // the port disappeared (boot loop)
        Assert.Equal("COM15", third);

        env.Rom.Open();
        env.Rom.EnterDownloadMode(); // live pulse → boot loop ends
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal("COM15", env.ResolveRomPort("COM15"));
        }
    }

    [Fact]
    public async Task FlashBoard_StableRom_NewBoard_StillWorksWithoutAnyReset()
    {
        // v0.5.0 regression with the 0.5.2 auto-catch timings: a board already in ROM (BOOT+RESET) must connect on
        // the first SYNC and never toggle DTR/RTS.
        var env = RomOnly();
        var image = EmbeddedFirmware.LoadImage();
        var svc = new FlashBoardService(env, FastBoard, flasherTimings: FastAuto);

        var result = await svc.RunAsync(FlashMode.NewBoard, image, "COM15");

        Assert.True(result.Ok, $"{result.ErrorCode} {result.Detail}");
        Assert.Equal(0, env.Rom.DownloadModeEntries);
        Assert.Equal(0, env.Rom.PulseCalls);
        Assert.Equal(0, env.Rom.RejectedPulseCalls);
        Assert.Equal(1, env.Rom.ResetPulses); // the post-flash RTS/EN reboot only
        Assert.Equal(1_571_024, result.Flash!.BytesWritten);
        Assert.Equal("0.7.6", result.Hello!.Firmware);
        AssertSegmentsWritten(env.Rom, image);
    }

    /// <summary>Test transport: cancels the token when the flasher closes the failed handle (cancellation check).</summary>
    private sealed class CancelOnCloseTransport : IByteTransport
    {
        private readonly MockEsp32S3Rom _inner;
        private readonly CancellationTokenSource _cts;

        public CancelOnCloseTransport(MockEsp32S3Rom inner, CancellationTokenSource cts)
        {
            _inner = inner;
            _cts = cts;
        }

        public bool IsOpen => _inner.IsOpen;
        public string Name => _inner.Name;

        public void Open() => _inner.Open();

        public void Close()
        {
            _inner.Close();
            _cts.Cancel();
        }

        public void DiscardInput() => _inner.DiscardInput();
        public void Write(ReadOnlySpan<byte> data) => _inner.Write(data);
        public int Read(byte[] buffer, int offset, int count, int timeoutMs) => _inner.Read(buffer, offset, count, timeoutMs);
        public void PulseReset() => _inner.PulseReset();
        public void EnterDownloadMode() => _inner.EnterDownloadMode();
        public void Dispose() => _inner.Dispose();
    }
}
