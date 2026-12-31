using AlicePC.Firmware;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.5.2 (review 0.5.1 m2): the wizard's "Details" box is not persisted; the key flash diagnostics must
/// also reach the tray log (tray.log). These tests pin which lines are persisted and how they are classified, so a
/// field boot-loop failure leaves the auto-catch/failure trail in the log without per-block spam.
/// </summary>
public class FlashLogPolicyTests
{
    [Fact]
    public void KeyFlashLines_ArePersisted_WithExpectedSeverity()
    {
        var keyInfo = new[]
        {
            "FLASH ROM auto-reset 1/5: TransportLost — Порт отключён при записи: … ; closing the port, waiting for the ROM port (by VID/PID) and pulsing DTR/RTS on the live port",
            "FLASH ROM auto-reset 1/5: DTR/RTS pulse sent on the live port COM15 (esptool usb_jtag_bootloader_reset)",
            "FLASH ROM auto-reset: download mode caught after 1 reset(s); SYNC ok (attempt 2)",
            "FLASH written ok: 1563856 bytes, 12.3s, 110.0 KiB/s, mac=02:AA:BB:CC:DD:EE",
            "FLASH wizard start mode=NewBoard port=COM15 image=0.5.0 size=1670944 mock=False",
            "FLASH wizard finished ok=True cancelled=False mode=NewBoard version=0.5.0 stage=- code=- detail=-",
        };
        foreach (var line in keyInfo)
        {
            Assert.True(FlashLogPolicy.ShouldPersist(line), $"must be persisted: {line}");
            Assert.False(FlashLogPolicy.IsWarning(line), $"expected Info severity: {line}");
        }

        var keyWarn = new[]
        {
            "FLASH ROM auto-reset 2/3: the port vanished during the DTR/RTS pulse (TransportLost); reopening and repeating the pulse",
            "FLASH ROM auto-reset: giving up after 3/3 pulse(s): TransportLost — …; the board was not caught in download mode, nothing was erased or written (BOOT+RESET fallback)",
            "FLASH ROM auto-reset 1/3: the ROM port did not come back after the pulse; retrying SYNC when it appears",
            "FLASH failed stage=flash code=SyncFailed romStatus=-: Не удалось перевести плату в режим загрузки…",
            "FLASH cancelled by user (board may stay in bootloader mode; NVS/otadata untouched)",
            "FLASH post-reset: no new dongle port within 60000 ms",
            "FLASH hello mismatch: got fw=0.4.2 ota=1, expected fw=0.5.0 ota=1",
            "FLASH no HELLO within 15000 ms after the dongle port appeared",
            "FLASH result ok=false stage=flash code=SyncFailed romStatus=- detail=…",
        };
        foreach (var line in keyWarn)
        {
            Assert.True(FlashLogPolicy.ShouldPersist(line), $"must be persisted: {line}");
        }

        // Severity: the explicit failure/retry lines are Warn; "FLASH result"/"FLASH written ok"/"caught" stay Info
        // (the form logs the failed "FLASH result" line with Warn directly).
        Assert.True(FlashLogPolicy.IsWarning("FLASH failed stage=flash code=SyncFailed romStatus=-: …"));
        Assert.True(FlashLogPolicy.IsWarning("FLASH ROM auto-reset: giving up after 3/3 pulse(s): TransportLost …"));
        Assert.True(FlashLogPolicy.IsWarning("FLASH ROM auto-reset 2/3: the port vanished during the DTR/RTS pulse (TransportLost); …"));
        Assert.True(FlashLogPolicy.IsWarning("FLASH post-reset: no new dongle port within 60000 ms"));
        Assert.False(FlashLogPolicy.IsWarning("FLASH written ok: 1563856 bytes, 12.3s"));
        Assert.False(FlashLogPolicy.IsWarning("FLASH ROM auto-reset: download mode caught after 1 reset(s); SYNC ok (attempt 2)"));
    }

    [Fact]
    public void PerBlockAndVerboseFlasherLines_AreNotPersisted()
    {
        // Moderate logging: no per-block/per-command spam in tray.log — these stay in the wizard's "Details" only.
        var verbose = new[]
        {
            "FLASH SYNC ok (attempt 1, value=0x20120707, ROM)",
            "FLASH Connected: ESP32-S3 (chip_id=9, api=0x103) MAC 02:AA:BB:CC:DD:EE on COM15",
            "FLASH SPI flash attached (4 MB, DIO defaults, 64K block / 4K sector / 256B page)",
            "FLASH Wrote app: 1539872 bytes @0x20000 in 10.2s",
            "FLASH MD5 ok: app 0123456789abcdef0123456789abcdef",
            "FLASH start mode=NewBoard port=COM15 version=0.5.0 size=1670944 existingDongles=-",
            "FLASH service lock: request ok",
            "FLASH hardware reset",
        };
        foreach (var line in verbose)
        {
            Assert.False(FlashLogPolicy.ShouldPersist(line), $"must NOT be persisted (Details only): {line}");
        }

        Assert.False(FlashLogPolicy.ShouldPersist(string.Empty));
        Assert.False(FlashLogPolicy.IsWarning(string.Empty));
    }
}
