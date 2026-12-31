using System.Security.Cryptography;
using AlicePC.Firmware.Image;
using AlicePC.Firmware.Mock;
using AlicePC.Firmware.Rom;
using Xunit;
using Xunit.Abstractions;

namespace AlicePC.Firmware.Tests;

/// <summary>
/// End-to-end tests of the native flasher against the in-memory ESP32-S3 ROM emulator:
/// SLIP, commands, flash writes, MD5 verification, retries, faults, NVS preservation, cancel.
/// </summary>
public class FlasherMockTests
{
    private readonly ITestOutputHelper _output;

    public FlasherMockTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static FlasherTimings Fast => new()
    {
        SyncAttempts = 3,
        SyncPerAttemptMs = 60,
        FlashDataTimeoutMs = 80,
        FlashDataAttempts = 3,
        CommandTimeoutMs = 400,
        // v0.5.1: these tests cover the pre-0.5.1 flasher semantics; auto-catch has its own BootLoopTests timings.
        AutoResetAttempts = 0,
    };

    private sealed class Session : IDisposable
    {
        public required MockEsp32S3Rom Mock { get; init; }
        public required FirmwareImage Image { get; init; }
        public required Esp32S3RomFlasher Flasher { get; init; }
        public List<string> Log { get; init; } = new();

        public void Dispose()
        {
            try { Flasher.Dispose(); } catch { }
            Mock.Dispose();
        }
    }

    private Session NewSession(int appPayload = 120_000, string version = "0.3.0")
    {
        var (image, _, _) = SyntheticImage.Build(version, appPayload);
        var mock = new MockEsp32S3Rom();
        // Simulate an already-used board: NVS/pairing, phy_init, otadata, old bootloader gap and old app content.
        mock.Flash.AsSpan(FlashLayout.NvsOffset, FlashLayout.NvsSize).Fill(0xA5);
        mock.Flash.AsSpan(FlashLayout.PhyInitOffset, FlashLayout.PhyInitSize).Fill(0x5A);
        mock.Flash.AsSpan(FlashLayout.OtaDataOffset, FlashLayout.OtaDataSize).Fill(0xCC);
        mock.Flash.AsSpan(0x5160, 0x8000 - 0x5160).Fill(0x11); // gap after bootloader
        mock.Flash.AsSpan(FlashLayout.AppOffset, 0x10000).Fill(0x22); // old app bytes
        var log = new List<string>();
        var flasher = new Esp32S3RomFlasher(mock, msg => log.Add(msg), Fast);
        return new Session { Mock = mock, Image = image, Flasher = flasher, Log = log };
    }

    private static bool Untouched(Session s)
    {
        return s.Mock.Flash.AsSpan(FlashLayout.NvsOffset, FlashLayout.NvsSize).ToArray().All(b => b == 0xA5)
               && s.Mock.Flash.AsSpan(FlashLayout.PhyInitOffset, FlashLayout.PhyInitSize).ToArray().All(b => b == 0x5A)
               && s.Mock.Flash.AsSpan(FlashLayout.OtaDataOffset, FlashLayout.OtaDataSize).ToArray().All(b => b == 0xCC);
    }

    private static string Md5(byte[] b) => Convert.ToHexString(MD5.HashData(b)).ToLowerInvariant();

    [Fact]
    public void Connect_IdentifiesEsp32S3_ReadsMac_DisablesWatchdogs()
    {
        using var s = NewSession();
        s.Mock.SetRegister(0x6000812C, 0x1); // force-download-boot bit set (e.g. after a previous tool)
        var chip = s.Flasher.Connect();

        Assert.Equal("ESP32-S3", chip.ChipName);
        Assert.Equal(9u, chip.ChipId);
        Assert.Equal("02:AA:BB:CC:DD:EE", chip.Mac);
        Assert.Equal("mock-esp32s3", chip.Port);
        Assert.False(s.Flasher.StubDetected);

        // RTC WDT disabled (CONFIG0 = 0), protection locked again; SWD auto-feed bit enabled.
        Assert.Equal(0u, s.Mock.Registers[0x60008098]);
        Assert.Equal(0u, s.Mock.Registers[0x600080B0]);
        Assert.Equal(0u, s.Mock.Registers[0x600080B8]);
        Assert.True((s.Mock.Registers[0x600080B4] & 0x8000_0000u) != 0);
        // Force-download-boot bit cleared in RTC_CNTL_OPTION1 (0x6000812C, bit 0).
        Assert.Equal(0u, s.Mock.Registers[0x6000812C] & 0x1u);
        Assert.Contains(s.Mock.Commands, c => c.Op == (byte)RomOp.GetSecurityInfo);
        Assert.Contains(s.Mock.Commands, c => c.Op == (byte)RomOp.ReadReg);
    }

    [Fact]
    public void Flash_WritesExactlyThreeSegments_AndPreservesNvsPhyOtadataAndGap()
    {
        using var s = NewSession();
        s.Flasher.Connect();
        var result = s.Flasher.Flash(s.Image);
        s.Flasher.VerifyOnly(s.Image); // ROM MD5 equals the image for all three segments

        // Segments match the image bytes.
        foreach (var seg in s.Image.Segments)
        {
            Assert.True(s.Mock.Flash.AsSpan(seg.Offset, seg.Data.Length).SequenceEqual(seg.Data), $"segment {seg.Name} mismatch");
        }

        // NVS / phy_init / otadata are untouched. The bootloader erase rounds up to a 4 KB sector,
        // so the harmless gap 0x5160..0x6000 becomes 0xFF; 0x6000..0x8000 keeps its old bytes
        // (the sector containing the partition table starts at 0x8000 and is not erased by the bootloader write).
        Assert.True(Untouched(s));
        Assert.All(s.Mock.Flash.AsSpan(0x5160, 0x6000 - 0x5160).ToArray(), b => Assert.Equal(0xFF, b));
        Assert.All(s.Mock.Flash.AsSpan(0x6000, 0x8000 - 0x6000).ToArray(), b => Assert.Equal(0x11, b));

        // Three erases only, each strictly inside bootloader/table/app ranges.
        Assert.Equal(3, s.Mock.EraseRanges.Count);
        Assert.Equal((0, 0x6000), s.Mock.EraseRanges[0]);
        Assert.Equal((0x8000, 0x1000), s.Mock.EraseRanges[1]);
        Assert.Equal((0x20000, ((0x20000 + s.Image.Segments[2].Data.Length + 0xFFF) & ~0xFFF) - 0x20000), s.Mock.EraseRanges[2]);
        foreach (var (off, size) in s.Mock.EraseRanges)
        {
            foreach (var (start, end, name) in FlashLayout.Protected)
            {
                Assert.False(off < end && off + size > start, $"erase range 0x{off:X}+0x{size:X} overlaps {name}");
            }
        }

        // No FLASH_END between segments and none before Reset.
        Assert.DoesNotContain(s.Mock.Commands, c => c.Op == (byte)RomOp.FlashEnd);

        // Result: bytes/MD5/timings.
        var expectedBytes = s.Image.Segments.Sum(x => (long)x.Data.Length);
        Assert.Equal(expectedBytes, result.BytesWritten);
        Assert.Equal(Md5(s.Image.Segments[0].Data), result.Md5Bootloader);
        Assert.Equal(Md5(s.Image.Segments[1].Data), result.Md5PartitionTable);
        Assert.Equal(Md5(s.Image.Segments[2].Data), result.Md5App);
        Assert.Equal(new[] { "bootloader", "partition_table", "app" }, result.SegmentsWritten.ToArray());
        Assert.True(result.Duration >= TimeSpan.Zero);
        _output.WriteLine($"Flash time {result.Duration.TotalMilliseconds:F0} ms, commands={s.Mock.Commands.Count}");
    }

    [Fact]
    public void VerifyOnly_BeforeFlash_FailsWithMd5Mismatch_AndDoesNotWrite()
    {
        using var s = NewSession();
        s.Flasher.Connect();
        var ex = Assert.Throws<FlasherException>(() => s.Flasher.VerifyOnly(s.Image));
        Assert.Equal(FlasherErrorCode.Md5Mismatch, ex.Code);
        Assert.Empty(s.Mock.EraseRanges);
        Assert.True(Untouched(s));
        Assert.All(s.Mock.Flash.AsSpan(FlashLayout.AppOffset, 0x10000).ToArray(), b => Assert.Equal(0x22, b));
    }

    [Fact]
    public void Flash_RetriesLostFlashDataResponse_WithSameSequence()
    {
        using var s = NewSession(appPayload: 40_000);
        s.Mock.DropFlashDataResponses = 1;
        s.Flasher.Connect();
        var result = s.Flasher.Flash(s.Image);
        s.Flasher.VerifyOnly(s.Image);

        var blocks = s.Image.Segments.Sum(x => (x.Data.Length + 0x3FF) / 0x400);
        var dataCommands = s.Mock.Commands.Count(c => c.Op == (byte)RomOp.FlashData);
        Assert.Equal(blocks + 1, dataCommands); // one retry of the same block
        Assert.Equal(s.Image.Segments.Sum(x => (long)x.Data.Length), result.BytesWritten);
    }

    [Fact]
    public void Flash_RetriesChecksumErrorResponse()
    {
        using var s = NewSession(appPayload: 40_000);
        s.Mock.CorruptNextFlashDataChecksum = 1;
        s.Flasher.Connect();
        s.Flasher.Flash(s.Image);
        s.Flasher.VerifyOnly(s.Image);

        var blocks = s.Image.Segments.Sum(x => (x.Data.Length + 0x3FF) / 0x400);
        Assert.Equal(blocks + 1, s.Mock.Commands.Count(c => c.Op == (byte)RomOp.FlashData));
        Assert.True(Untouched(s));
    }

    [Fact]
    public void Flash_FailsAfterRepeatedTimeouts_WithoutTouchingNvs()
    {
        using var s = NewSession(appPayload: 40_000);
        s.Mock.DropFlashDataResponses = 1000;
        s.Flasher.Connect();
        var ex = Assert.Throws<FlasherException>(() => s.Flasher.Flash(s.Image));
        Assert.Equal(FlasherErrorCode.FlashDataFailed, ex.Code);
        Assert.True(Untouched(s));

        // Retry after reconnecting works.
        s.Mock.DropFlashDataResponses = 0;
        using var flasher2 = new Esp32S3RomFlasher(s.Mock, null, Fast);
        flasher2.Connect();
        flasher2.Flash(s.Image);
        flasher2.VerifyOnly(s.Image);
    }

    [Fact]
    public void Flash_FailsOnEraseError_WithRomStatus()
    {
        using var s = NewSession(appPayload: 40_000);
        s.Mock.FailFlashBeginStatus = 0x0108; // Flash write error
        s.Flasher.Connect();
        var ex = Assert.Throws<FlasherException>(() => s.Flasher.Flash(s.Image));
        Assert.Equal(FlasherErrorCode.CommandFailed, ex.Code);
        Assert.Equal(0x0108, ex.RomStatus);
        Assert.Contains("Flash write error", ex.Message);
        Assert.Empty(s.Mock.EraseRanges);
        Assert.True(Untouched(s));
    }

    [Fact]
    public void Flash_DetectsPostWriteMd5Mismatch()
    {
        using var s = NewSession(appPayload: 40_000);
        s.Mock.CorruptMd5Count = 1; // corrupt the verification of the first segment
        s.Flasher.Connect();
        var ex = Assert.Throws<FlasherException>(() => s.Flasher.Flash(s.Image));
        Assert.Equal(FlasherErrorCode.Md5Mismatch, ex.Code);
        Assert.Contains("Проверка после записи не прошла", ex.Message);
        Assert.True(Untouched(s));
    }

    [Fact]
    public void Connect_RejectsWrongChip()
    {
        using var s = NewSession();
        s.Mock.ChipId = 5;
        var ex = Assert.Throws<FlasherException>(() => s.Flasher.Connect());
        Assert.Equal(FlasherErrorCode.WrongChip, ex.Code);
    }

    [Fact]
    public void Connect_RejectsSecurityFeatures()
    {
        using var s = NewSession();
        s.Mock.Flags = 1u << 2; // SECURE_DOWNLOAD_ENABLE
        var ex = Assert.Throws<FlasherException>(() => s.Flasher.Connect());
        Assert.Equal(FlasherErrorCode.SecurityUnsupported, ex.Code);

        using var s2 = NewSession();
        s2.Mock.FlashCryptCount = 0x01; // flash encryption enabled
        var ex2 = Assert.Throws<FlasherException>(() => s2.Flasher.Connect());
        Assert.Equal(FlasherErrorCode.SecurityUnsupported, ex2.Code);
    }

    [Fact]
    public void Connect_RejectsStubLoader()
    {
        using var s = NewSession();
        s.Mock.SyncValue = 0; // flasher stub answers SYNC with value 0
        var ex = Assert.Throws<FlasherException>(() => s.Flasher.Connect());
        Assert.Equal(FlasherErrorCode.StubDetected, ex.Code);
    }

    [Fact]
    public void Sync_RetriesAfterLostSyncResponse()
    {
        using var s = NewSession();
        s.Mock.DropSyncCount = 1;
        var chip = s.Flasher.Connect();
        Assert.Equal(9u, chip.ChipId);
        Assert.True(s.Mock.Commands.Count(c => c.Op == (byte)RomOp.Sync) >= 2);
    }

    [Fact]
    public void Sync_FailsWhenPortIsNotRom()
    {
        using var s = NewSession();
        s.Mock.DropSyncCount = 1000;
        var ex = Assert.Throws<FlasherException>(() => s.Flasher.Connect());
        Assert.Equal(FlasherErrorCode.SyncFailed, ex.Code);
        Assert.Contains("BOOT", ex.Message);
    }

    [Fact]
    public void Cancel_BetweenBlocks_LeavesNvsIntact_AndRetrySucceeds()
    {
        using var s = NewSession(appPayload: 200_000);
        s.Flasher.Connect();
        using var cts = new CancellationTokenSource();
        // Cancellation surfaces as the standard OperationCanceledException (checked between blocks).
        Assert.ThrowsAny<OperationCanceledException>(() => s.Flasher.Flash(s.Image, p =>
        {
            if (p.Stage == "write" && p.BytesDone > 20_000)
            {
                cts.Cancel();
            }
        }, cts.Token));
        Assert.True(Untouched(s));
        s.Flasher.Dispose(); // close the port (no reset); the chip stays in ROM flash mode

        using var flasher2 = new Esp32S3RomFlasher(s.Mock, null, Fast);
        flasher2.Connect();
        flasher2.Flash(s.Image);
        flasher2.VerifyOnly(s.Image);
        Assert.True(Untouched(s));
    }

    [Fact]
    public void Reset_PulsesRts_AndMarksDeviceBooted()
    {
        using var s = NewSession();
        s.Flasher.Connect();
        s.Flasher.Reset();
        Assert.Equal(1, s.Mock.ResetPulses);
        Assert.True(s.Mock.Rebooted);
        Assert.DoesNotContain(s.Mock.Commands, c => c.Op == (byte)RomOp.FlashEnd);
    }

    [Fact]
    public void Reset_ViaFlashEnd_RebootsThroughRomCommand()
    {
        using var s = NewSession();
        s.Flasher.Connect();
        s.Flasher.Reset(useFlashEnd: true);
        Assert.True(s.Mock.Rebooted);
        Assert.Equal(0, s.Mock.ResetPulses);
        Assert.Contains(s.Mock.Commands, c => c.Op == (byte)RomOp.FlashEnd);
    }

    [Fact]
    public void ReadOnlyProbe_DoesNotModifyFlash()
    {
        using var s = NewSession();
        s.Flasher.Connect();
        s.Flasher.PrepareFlash();
        var pattern = Enumerable.Range(0, 4096).Select(i => (byte)(i * 13 + 1)).ToArray();
        s.Mock.LoadFlash(FlashLayout.ScratchOffset, pattern);

        var data = s.Flasher.ReadFlash(FlashLayout.ScratchOffset, pattern.Length);
        Assert.Equal(pattern, data);
        Assert.Equal(Convert.ToHexString(MD5.HashData(pattern)).ToLowerInvariant(), s.Flasher.ReadFlashMd5(FlashLayout.ScratchOffset, pattern.Length));
        Assert.Empty(s.Mock.EraseRanges);
        Assert.Equal(0, s.Mock.ResetPulses);
        Assert.True(Untouched(s));
    }

    [Fact]
    public void LoadFromRelease_FlashEndToEnd()
    {
        var (image, manifest, merged) = SyntheticImage.Build("0.3.0", 80_000);
        var dir = Path.Combine(Path.GetTempPath(), "alicepc-flasher-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, manifest.FullUrl!), merged);
            File.WriteAllBytes(Path.Combine(dir, manifest.AppUrl!), image.Segments[2].Data);
            File.WriteAllText(Path.Combine(dir, "smartpc-manifest.json"), FullImageBuilder.SerializeManifest(manifest));

            var loaded = FirmwareImage.LoadFromRelease(dir);
            var mock = new MockEsp32S3Rom();
            mock.Flash.AsSpan(FlashLayout.NvsOffset, FlashLayout.NvsSize).Fill(0x77);
            using var flasher = new Esp32S3RomFlasher(mock, null, Fast);
            flasher.Connect();
            var result = flasher.Flash(loaded);
            flasher.VerifyOnly(loaded);
            flasher.Reset();

            Assert.Equal(manifest.AppSize, result.BytesWritten - 20832 - 3072);
            Assert.All(mock.Flash.AsSpan(FlashLayout.NvsOffset, FlashLayout.NvsSize).ToArray(), b => Assert.Equal(0x77, b));
            Assert.True(mock.Rebooted);
            Assert.True(mock.Flash.AsSpan(FlashLayout.AppOffset, image.Segments[2].Data.Length).SequenceEqual(image.Segments[2].Data));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
