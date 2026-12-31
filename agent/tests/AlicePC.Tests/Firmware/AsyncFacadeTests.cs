using System.Security.Cryptography;
using AlicePC.Firmware.Image;
using AlicePC.Firmware.Mock;
using AlicePC.Firmware.Rom;
using Xunit;

namespace AlicePC.Firmware.Tests;

/// <summary>
/// Tests for the async agent entry point (<see cref="FlasherAsync"/>) and the HELLO helper:
/// progress, cancellation, typed errors, recovery/retry, NVS preservation, embedded resources.
/// </summary>
public class AsyncFacadeTests
{
    private static readonly FlasherTimings Fast = new()
    {
        SyncAttempts = 3,
        SyncPerAttemptMs = 60,
        FlashDataTimeoutMs = 80,
        FlashDataAttempts = 3,
        CommandTimeoutMs = 400,
        AutoResetAttempts = 0,
    };

    private static MockEsp32S3Rom NewMock()
    {
        var mock = new MockEsp32S3Rom();
        mock.Flash.AsSpan(FlashLayout.NvsOffset, FlashLayout.NvsSize).Fill(0xA5);
        mock.Flash.AsSpan(FlashLayout.PhyInitOffset, FlashLayout.PhyInitSize).Fill(0x5A);
        mock.Flash.AsSpan(FlashLayout.OtaDataOffset, FlashLayout.OtaDataSize).Fill(0xCC);
        mock.Flash.AsSpan(0x20000, 0x10000).Fill(0x22);
        return mock;
    }

    private static bool NvsUntouched(MockEsp32S3Rom mock) =>
        mock.Flash.AsSpan(FlashLayout.NvsOffset, FlashLayout.NvsSize).ToArray().All(b => b == 0xA5)
        && mock.Flash.AsSpan(FlashLayout.PhyInitOffset, FlashLayout.PhyInitSize).ToArray().All(b => b == 0x5A)
        && mock.Flash.AsSpan(FlashLayout.OtaDataOffset, FlashLayout.OtaDataSize).ToArray().All(b => b == 0xCC);

    [Fact]
    public async Task InfoAsync_ReturnsChip_AndClosesPort()
    {
        var mock = NewMock();
        var log = new List<string>();
        var chip = await FlasherAsync.InfoAsync("ROM15", log.Add, timings: Fast, transportFactory: _ => mock);

        Assert.Equal("ESP32-S3", chip.ChipName);
        Assert.Equal(9u, chip.ChipId);
        Assert.Equal("02:AA:BB:CC:DD:EE", chip.Mac);
        Assert.Equal("mock-esp32s3", chip.Port); // transport name (for SerialByteTransport it is the COM port)
        Assert.False(mock.IsOpen); // disposed on exit
        Assert.Contains(log, l => l.Contains("SYNC ok"));
    }

    [Fact]
    public async Task FlashReleaseAsync_Success_ReportsProgress_Resets_AndPreservesNvs()
    {
        var (image, manifest, merged) = SyntheticImage.Build("0.3.2", 120_000);
        var dir = Path.Combine(Path.GetTempPath(), "alicepc-async-release-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, manifest.FullUrl!), merged);
            File.WriteAllBytes(Path.Combine(dir, manifest.AppUrl!), image.Segments[2].Data);
            File.WriteAllText(Path.Combine(dir, "smartpc-manifest.json"), FullImageBuilder.SerializeManifest(manifest));

            var mock = NewMock();
            var progress = new List<FlashProgress>();
            var outcome = await FlasherAsync.FlashReleaseAsync("ROM15", dir, progress.Add, null, default,
                resetAfter: true, waitForDongleMs: 0, requireOtaLayout: true, timings: Fast, transportFactory: _ => mock);

            Assert.Equal(image.Segments.Sum(s => (long)s.Data.Length), outcome.Result.BytesWritten);
            Assert.Equal("mock-esp32s3", outcome.RomPort);
            Assert.Equal(9u, outcome.Chip.ChipId);
            Assert.False(outcome.DongleAppeared); // waitForDongleMs=0: not waited for
            Assert.True(mock.Rebooted);            // RTS/EN reset was issued
            Assert.Equal(1, mock.ResetPulses);
            Assert.True(NvsUntouched(mock));       // NVS / phy_init / otadata untouched

            // Progress: stages erase → write → verify → done, final 100 %.
            Assert.Contains(progress, p => p.Stage == "erase");
            Assert.Contains(progress, p => p.Stage == "write");
            Assert.Contains(progress, p => p.Stage == "verify");
            Assert.Equal("done", progress[^1].Stage);
            Assert.Equal(100, progress[^1].Percent);
            Assert.True(progress.Any(p => p.BytesTotal == outcome.Result.BytesWritten));
            Assert.False(mock.IsOpen);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task FlashBytesAsync_EmbeddedResources_Success()
    {
        var (expected, manifest, merged) = SyntheticImage.Build("0.3.2", 80_000);
        var mock = NewMock();
        var outcome = await FlasherAsync.FlashBytesAsync("ROM15", FullImageBuilder.SerializeManifest(manifest), merged,
            timings: Fast, transportFactory: _ => mock);

        Assert.Equal(Convert.ToHexString(MD5.HashData(expected.Segments[2].Data)).ToLowerInvariant(), outcome.Result.Md5App);
        Assert.True(NvsUntouched(mock));
        Assert.True(mock.Rebooted);
        Assert.True(mock.Flash.AsSpan(FlashLayout.AppOffset, expected.Segments[2].Data.Length).SequenceEqual(expected.Segments[2].Data));
    }

    [Fact]
    public async Task FlashBytesAsync_BadImage_ThrowsBeforeTouchingPort()
    {
        var (_, manifest, merged) = SyntheticImage.Build("0.3.2", 80_000);
        merged[0x20000 + 1234] ^= 0xFF; // corrupt app byte → SHA-256 mismatch
        var factoryCalls = 0;

        var ex = await Assert.ThrowsAsync<FlasherException>(() => FlasherAsync.FlashBytesAsync("ROM15",
            FullImageBuilder.SerializeManifest(manifest), merged, timings: Fast,
            transportFactory: _ => { factoryCalls++; return NewMock(); }));

        Assert.Equal(FlasherErrorCode.ImageIntegrityMismatch, ex.Code);
        Assert.Equal(0, factoryCalls); // validation happens before any port is opened
    }

    [Fact]
    public async Task FlashAsync_WrongChip_ThrowsTypedError_AndClosesPort()
    {
        var (image, _, _) = SyntheticImage.Build("0.3.2", 40_000);
        var mock = NewMock();
        mock.ChipId = 2;

        var ex = await Assert.ThrowsAsync<FlasherException>(() => FlasherAsync.FlashAsync("ROM15", image,
            timings: Fast, transportFactory: _ => mock));

        Assert.Equal(FlasherErrorCode.WrongChip, ex.Code);
        Assert.False(mock.IsOpen);
        Assert.True(NvsUntouched(mock));
        Assert.Empty(mock.EraseRanges); // nothing was erased
    }

    [Fact]
    public async Task FlashAsync_CancelBeforeStart_DoesNotOpenPort()
    {
        var (image, _, _) = SyntheticImage.Build("0.3.2", 40_000);
        var factoryCalls = 0;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FlasherAsync.FlashAsync("ROM15", image,
            ct: cts.Token, timings: Fast, transportFactory: _ => { factoryCalls++; return NewMock(); }));

        Assert.Equal(0, factoryCalls);
    }

    [Fact]
    public async Task FlashAsync_CancelMidWrite_PreservesNvs_AndRetrySucceeds()
    {
        var (image, _, _) = SyntheticImage.Build("0.3.2", 200_000);
        var mock = NewMock();
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FlasherAsync.FlashAsync("ROM15", image,
            progress: p =>
            {
                if (p.Stage == "write" && p.BytesDone > 20_000)
                {
                    cts.Cancel();
                }
            },
            ct: cts.Token, resetAfter: true, timings: Fast, transportFactory: _ => mock));

        Assert.True(NvsUntouched(mock));
        Assert.False(mock.Rebooted);      // no reset after a cancelled flash
        Assert.Equal(0, mock.ResetPulses);
        Assert.False(mock.IsOpen);        // port released on cancel

        // Retry the same operation: the ROM stays available, flashing restarts from scratch and succeeds.
        var outcome = await FlasherAsync.FlashAsync("ROM15", image, timings: Fast, transportFactory: _ => mock);
        Assert.Equal(image.Segments.Sum(s => (long)s.Data.Length), outcome.Result.BytesWritten);
        Assert.True(mock.Rebooted);
        Assert.True(NvsUntouched(mock));
    }

    [Fact]
    public async Task VerifyOnlyAsync_IsReadOnly_ThenPassesAfterFlash()
    {
        var (image, _, _) = SyntheticImage.Build("0.3.2", 60_000);
        var mock = NewMock();

        // Before flashing the flash does not match the image → Md5Mismatch, nothing written.
        var ex = await Assert.ThrowsAsync<FlasherException>(() => FlasherAsync.VerifyOnlyAsync("ROM15", image,
            timings: Fast, transportFactory: _ => mock));
        Assert.Equal(FlasherErrorCode.Md5Mismatch, ex.Code);
        Assert.Empty(mock.EraseRanges);
        Assert.True(NvsUntouched(mock));

        // Flash without reset (port closes, chip stays in ROM), then verify read-only.
        await FlasherAsync.FlashAsync("ROM15", image, resetAfter: false, timings: Fast, transportFactory: _ => mock);
        var md5 = await FlasherAsync.VerifyOnlyAsync("ROM15", image, timings: Fast, transportFactory: _ => mock);
        Assert.Equal(3, md5.Count);
        Assert.True(md5.ContainsKey("bootloader") && md5.ContainsKey("partition_table") && md5.ContainsKey("app"));
        Assert.False(mock.Rebooted);
        Assert.Equal(0, mock.ResetPulses);
        Assert.True(NvsUntouched(mock));
    }

    [Fact]
    public async Task FlashAsync_FailureMidWrite_CanBeRetried()
    {
        var (image, _, _) = SyntheticImage.Build("0.3.2", 60_000);
        var mock = NewMock();
        mock.DropFlashDataResponses = 1000; // all blocks time out → FlashDataFailed

        var ex = await Assert.ThrowsAsync<FlasherException>(() => FlasherAsync.FlashAsync("ROM15", image,
            timings: Fast, transportFactory: _ => mock));
        Assert.Equal(FlasherErrorCode.FlashDataFailed, ex.Code);
        Assert.False(mock.IsOpen);
        Assert.True(NvsUntouched(mock));
        Assert.False(mock.Rebooted);

        mock.DropFlashDataResponses = 0;
        var outcome = await FlasherAsync.FlashAsync("ROM15", image, timings: Fast, transportFactory: _ => mock);
        Assert.True(outcome.Result.BytesWritten > 0);
        Assert.True(mock.Rebooted);
        Assert.True(NvsUntouched(mock));
    }

    [Fact]
    public void DongleHello_ParsesFields_AndOtaCapability()
    {
        const string hello = "@A|HELLO|fw=0.3.2|proto=2|lamps=4,5,6|wol=1|mac=02A1B2C3D4E5|hid=SPACE|wol_enabled=1|hid_enabled=1|ota=1";
        var f = DongleHello.ParseFields(hello);
        Assert.Equal("0.3.2", f["fw"]);
        Assert.Equal("2", f["proto"]);
        Assert.Equal("4,5,6", f["lamps"]);
        Assert.Equal("1", f["ota"]);
        Assert.True(DongleHello.HasOta(hello));

        Assert.False(DongleHello.HasOta("@A|HELLO|fw=0.2.0|proto=2"));
        Assert.False(DongleHello.HasOta(null));
        Assert.False(DongleHello.HasOta("@A|STATE|pc=1|pending=0|sel=4"));
        Assert.Empty(DongleHello.ParseFields(""));
        Assert.Equal("0.3.0", DongleHello.ParseFields("@A|HELLO|fw=0.3.0|ota=1")["fw"]);
    }
}
