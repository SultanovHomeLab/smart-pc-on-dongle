using System.Text;
using AlicePC.Firmware;
using AlicePC.Firmware.Image;
using AlicePC.Firmware.Mock;
using AlicePC.Firmware.Ports;
using AlicePC.Firmware.Rom;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.3.3/v0.3.4 ("Flash a new board"): agent-level tests of the native flasher integration — embedded
/// image (0.7.7; 0.7.2/0.7.1/0.6.0 before) and QR, port selection policy (ROM 303A:1001 vs active dongle 303A:82A0), mock-EMU
/// end-to-end provisioning (new board → HELLO 0.7.7 + pairing; recovery preserves NVS), service-HELLO port binding
/// (review 0.3.3 m1), errors, cancel + retry. No real COM port is opened; the 65 transferred flasher tests cover
/// SLIP/protocol/image validation in depth.
/// </summary>
public class FlashBoardTests
{
    private static readonly FlashBoardTimings FastTimings = new() { WaitForDongleMs = 400, ProbeHelloMs = 300, PollMs = 15 };

    private static readonly FlasherTimings FastFlasher = new()
    {
        SyncAttempts = 3,
        SyncPerAttemptMs = 60,
        FlashDataTimeoutMs = 80,
        FlashDataAttempts = 3,
        CommandTimeoutMs = 400,
        // v0.5.1: existing 0.5.0 regressions keep the old semantics; boot-loop auto-catch is covered in BootLoopTests.
        AutoResetAttempts = 0,
    };

    private static FlashBoardService Service(MockFlashEnvironment env, Action<string>? log = null, Func<CancellationToken, Task<FwHelloResult?>>? serviceProbe = null) =>
        new(env, FastTimings, log, serviceProbe, FastFlasher);

    private static MockFlashEnvironment NewEnv(params EspPortInfo[] ports)
    {
        var env = new MockFlashEnvironment(ports);
        return env;
    }

    private static MockFlashEnvironment RomOnly() => NewEnv(MockFlashEnvironment.RomPort("COM15"));

    private static void AssertAllByte(byte[] data, byte expected, string what)
    {
        for (var i = 0; i < data.Length; i++)
        {
            if (data[i] != expected)
            {
                Assert.Fail($"{what}: byte at offset 0x{i:X} is 0x{data[i]:X2}, expected 0x{expected:X2}");
            }
        }
    }

    private static void AssertProtectedUntouched(MockFlashEnvironment env, byte expectedNvs = 0xFF, byte expectedPhy = 0xFF, byte expectedOtaData = 0xFF)
    {
        AssertAllByte(env.Rom.Flash.AsSpan(FlashLayout.NvsOffset, FlashLayout.NvsSize).ToArray(), expectedNvs, "NVS");
        AssertAllByte(env.Rom.Flash.AsSpan(FlashLayout.PhyInitOffset, FlashLayout.PhyInitSize).ToArray(), expectedPhy, "phy_init");
        AssertAllByte(env.Rom.Flash.AsSpan(FlashLayout.OtaDataOffset, FlashLayout.OtaDataSize).ToArray(), expectedOtaData, "otadata");
    }

    private static void AssertNoEraseOverlapsProtected(MockFlashEnvironment env)
    {
        var protectedRanges = new (int Start, int End, string Name)[]
        {
            (FlashLayout.NvsOffset, FlashLayout.NvsOffset + FlashLayout.NvsSize, "nvs"),
            (FlashLayout.PhyInitOffset, FlashLayout.PhyInitOffset + FlashLayout.PhyInitSize, "phy_init"),
            (FlashLayout.OtaDataOffset, FlashLayout.OtaDataOffset + FlashLayout.OtaDataSize, "otadata"),
            (FlashLayout.Ota1Offset, FlashLayout.Ota1Offset + FlashLayout.AppSlotSize, "ota_1"),
        };
        Assert.NotEmpty(env.Rom.EraseRanges);
        foreach (var (offset, size) in env.Rom.EraseRanges)
        {
            foreach (var (start, end, name) in protectedRanges)
            {
                Assert.False(offset < end && offset + size > start, $"erase range 0x{offset:X}+0x{size:X} overlaps protected {name}");
            }
        }
    }

    private static void AssertSegmentsWritten(MockFlashEnvironment env, FirmwareImage image)
    {
        foreach (var seg in image.Segments)
        {
            Assert.True(env.Rom.Flash.AsSpan(seg.Offset, seg.Data.Length).SequenceEqual(seg.Data), $"segment {seg.Name} differs from the image");
        }
    }

    // ------------------------------------------------------------------ embedded resources

    [Fact]
    public void EmbeddedFirmware_IsTheReal077Release_WithManifestQrAndPairingConstants()
    {
        Assert.Equal("0.7.7", EmbeddedFirmware.BuiltInVersion);
        Assert.Equal("smartpc-full-0.7.7.bin", EmbeddedFirmware.BuiltInFullFileName);
        // v0.7.14: the embedded image is the 0.7.7 release (SHA-256 == manifest.sha256 == releases/firmware-0.7.7).
        Assert.Equal("7c32f2b7a4d8907219a075de8ffe287ffb49ebcc854e149117a0881e73863334", EmbeddedFirmware.BuiltInFullSha256);
        Assert.Equal(1683952, EmbeddedFirmware.FullImageBytes.LongLength);
        Assert.Contains("\"version\": \"0.7.7\"", EmbeddedFirmware.ManifestJson);
        Assert.Contains("\"fwVersionNumber\": 77", EmbeddedFirmware.ManifestJson);
        Assert.Contains("\"sha256\": \"7c32f2b7a4d8907219a075de8ffe287ffb49ebcc854e149117a0881e73863334\"", EmbeddedFirmware.ManifestJson);
        // v0.7.14: the 0.7.7 release notes — WOL is repeated every ~10 s during hibernation wake until
        // confirmed (HID/space once) + the ring event journal (last 64; served to agent 0.7.14 via @A|JOURNAL, cleared
        // after the ACK; available after sleep / a link loss); the other functions are unchanged.
        Assert.Contains("Пробуждение из гибернации: повтор WOL каждые ~10 с до подтверждения (HID/пробел — один раз). Кольцевой журнал событий донгла (последние 64) с выдачей агенту 0.7.14 по @A|JOURNAL и очисткой после ACK; доступен после сна/отсутствия связи. Прочие функции без изменений.", EmbeddedFirmware.ManifestJson);
        // v0.5.0: unique Smart PC On Dongle pairing parameters (discriminator 1443 / passcode 59371482).
        Assert.Equal("MT:-24J0S0.038Y617P910", EmbeddedFirmware.PairingPayload);
        Assert.Equal("12863436235", EmbeddedFirmware.PairingCode);
        Assert.Equal(15, EmbeddedFirmware.PairingWindowMinutes);

        var image = EmbeddedFirmware.LoadImage();
        Assert.Equal("0.7.7", image.Version);
        Assert.Equal(3, image.Segments.Count);
        Assert.Equal(1683952, image.MergedBytes.LongLength);
        Assert.Equal(("bootloader", 0, 20912), (image.Segments[0].Name, image.Segments[0].Offset, image.Segments[0].Data.Length));
        Assert.Equal(("partition_table", 0x8000, 3072), (image.Segments[1].Name, image.Segments[1].Offset, image.Segments[1].Data.Length));
        Assert.Equal(("app", 0x20000, 1552880), (image.Segments[2].Name, image.Segments[2].Offset, image.Segments[2].Data.Length));
        Assert.Equal("f7abbed37b3d6f6d9d6543fe34a21884a749b865e00f91b87a973307af5840f3", image.Segments[2].Sha256);
        // The built-in manifest and image are the 0.7.7 release: full SHA == manifest.sha256, app SHA == app_sha256.
        Assert.Equal(EmbeddedFirmware.BuiltInFullSha256, image.Manifest.Sha256);
        Assert.Equal(image.Segments[2].Sha256, image.Manifest.AppSha256);
        // v0.7.14: the built-in manifest is the 0.7.7 release — app size/SHA, full size/SHA, 0.7.7/77.
        Assert.Contains("\"app_size\": 1552880", EmbeddedFirmware.ManifestJson);
        Assert.Contains("\"app_sha256\": \"f7abbed37b3d6f6d9d6543fe34a21884a749b865e00f91b87a973307af5840f3\"", EmbeddedFirmware.ManifestJson);
        Assert.Contains("\"size\": 1683952", EmbeddedFirmware.ManifestJson);

        var qr = EmbeddedFirmware.PairingQrPng;
        Assert.True(qr.Length > 100);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, qr.Take(8).ToArray());
    }

    [Fact]
    public async Task FlashImageLoader_BuiltInFileAndSource_Validation()
    {
        using var dir = new TempDir();
        var image = FlashImageLoader.LoadBuiltIn();
        Assert.Equal("0.7.7", image.Version);

        // Picked full .bin with no manifest next to it: validated against the embedded manifest.
        var fullPath = Path.Combine(dir.Path, "smartpc-full-0.7.7.bin");
        File.WriteAllBytes(fullPath, EmbeddedFirmware.FullImageBytes);
        var fromFile = FlashImageLoader.LoadFromFile(fullPath);
        Assert.Equal("0.7.7", fromFile.Version);

        // A flipped byte is rejected before any port is opened.
        var bad = EmbeddedFirmware.FullImageBytes;
        bad[100_000] ^= 0x01;
        var badPath = Path.Combine(dir.Path, "bad-full.bin");
        File.WriteAllBytes(badPath, bad);
        var ex = Assert.Throws<FlasherException>(() => FlashImageLoader.LoadFromFile(badPath));
        Assert.Equal(FlasherErrorCode.ImageIntegrityMismatch, ex.Code);

        // Local release folder source (real manifest + full image).
        var releaseDir = Path.Combine(dir.Path, "release");
        Directory.CreateDirectory(releaseDir);
        File.WriteAllText(Path.Combine(releaseDir, "smartpc-manifest.json"), EmbeddedFirmware.ManifestJson);
        File.WriteAllBytes(Path.Combine(releaseDir, "smartpc-full-0.7.7.bin"), EmbeddedFirmware.FullImageBytes);
        var fromSource = await FlashImageLoader.LoadFromSourceAsync(releaseDir, "0.3.4-test");
        Assert.Equal("0.7.7", fromSource.Version);
        var fromManifestPath = await FlashImageLoader.LoadFromSourceAsync(Path.Combine(releaseDir, "smartpc-manifest.json"), "0.3.4-test");
        Assert.Equal("0.7.7", fromManifestPath.Version);

        // Plain http URL is refused before any network request; empty/missing sources are invalid.
        var httpEx = await Assert.ThrowsAsync<FlasherException>(() => FlashImageLoader.LoadFromSourceAsync("http://example.org/smartpc-manifest.json", "0.3.4-test"));
        Assert.Equal(FlasherErrorCode.ImageInvalid, httpEx.Code);
        var emptyEx = await Assert.ThrowsAsync<FlasherException>(() => FlashImageLoader.LoadFromSourceAsync("  ", "0.3.4-test"));
        Assert.Equal(FlasherErrorCode.ImageInvalid, emptyEx.Code);
        var missingEx = await Assert.ThrowsAsync<FlasherException>(() => FlashImageLoader.LoadFromSourceAsync(Path.Combine(dir.Path, "no-such-dir"), "0.3.4-test"));
        Assert.Equal(FlasherErrorCode.ImageInvalid, missingEx.Code);
    }

    // ------------------------------------------------------------------ port selection policy

    [Fact]
    public void PortSelector_NeverTargetsTheActiveDongle_AndNeverGuessesBetweenRoms()
    {
        var rom = MockFlashEnvironment.RomPort("COM15");
        var rom2 = MockFlashEnvironment.RomPort("COM18");
        var dongle = MockFlashEnvironment.DonglePort("COM16");

        var none = FlashPortSelector.Select(Array.Empty<EspPortInfo>());
        Assert.Equal(FlashPortStatus.NoBoard, none.Status);
        Assert.Null(none.Selected);
        Assert.False(none.CanFlash);

        var onlyDongle = FlashPortSelector.Select(new[] { dongle });
        Assert.Equal(FlashPortStatus.OnlyDongle, onlyDongle.Status);
        Assert.Null(onlyDongle.Selected);
        Assert.False(onlyDongle.CanFlash);

        var one = FlashPortSelector.Select(new[] { rom });
        Assert.Equal(FlashPortStatus.OneRom, one.Status);
        Assert.Equal("COM15", one.Selected!.ComPort);
        Assert.True(one.CanFlash);

        var withDongle = FlashPortSelector.Select(new[] { dongle, rom });
        Assert.Equal(FlashPortStatus.RomWithDongle, withDongle.Status);
        Assert.Equal("COM15", withDongle.Selected!.ComPort);
        Assert.Equal("COM16", withDongle.DonglePorts[0].ComPort);

        var many = FlashPortSelector.Select(new[] { rom2, rom, dongle });
        Assert.Equal(FlashPortStatus.MultipleRoms, many.Status);
        Assert.Null(many.Selected);
        Assert.Equal(new[] { "COM15", "COM18" }, many.RomPorts.Select(p => p.ComPort).ToArray());

        // The active dongle (303A:82A0) is never a valid target; a ROM port is.
        Assert.True(FlashPortSelector.IsActiveDongle(new[] { rom, dongle }, "COM16"));
        Assert.False(FlashPortSelector.IsActiveDongle(new[] { rom, dongle }, "COM15"));
        Assert.False(FlashPortSelector.IsActiveDongle(new[] { rom, dongle }, null));
    }

    // ------------------------------------------------------------------ mock-EMU end-to-end

    [Fact]
    public async Task NewBoard_FlashBuiltInImage_WritesThreeSegments_KeepsProtectedRegionsClean_AndPairs()
    {
        var env = RomOnly();
        var stages = new List<FlashUiStage>();
        var image = EmbeddedFirmware.LoadImage();

        var result = await Service(env).RunAsync(FlashMode.NewBoard, image, "COM15", p => { lock (stages) { stages.Add(p.Stage); } });

        Assert.True(result.Ok, $"{result.ErrorCode} {result.Detail}");
        Assert.False(result.Cancelled);
        Assert.Equal(FlashMode.NewBoard, result.Mode);
        Assert.Equal("0.7.7", result.Version);
        Assert.NotNull(result.Chip);
        Assert.Equal("ESP32-S3", result.Chip!.ChipName);
        Assert.Equal(9u, result.Chip.ChipId);
        Assert.Equal("02:AA:BB:CC:DD:EE", result.Chip.Mac);
        Assert.Equal("COM15", result.Chip.Port);
        Assert.NotNull(result.Flash);
        // BytesWritten is the sum of the three programmed segment lengths (20 912 + 3 072 + 1 552 880 =
        // 1 576 864), not the merged-file size (1 683 952): the gaps (incl. NVS/phy_init/otadata) are never written.
        Assert.Equal(image.Segments.Sum(s => (long)s.Data.Length), result.Flash!.BytesWritten);
        Assert.Equal(1_576_864, result.Flash.BytesWritten);
        Assert.Equal(new[] { "bootloader", "partition_table", "app" }, result.Flash.SegmentsWritten.ToArray());
        Assert.True(result.Flash.Duration > TimeSpan.Zero);
        Assert.NotNull(result.Hello);
        Assert.Equal("0.7.7", result.Hello!.Firmware);
        Assert.True(result.Hello.Ota);
        Assert.Equal("COM16", result.DonglePort);

        // The flasher wrote the image to the mock flash and reset the board (RTS pulse → dongle port appears).
        AssertSegmentsWritten(env, image);
        Assert.Equal(1, env.Rom.ResetPulses);
        Assert.True(env.Rom.Rebooted);
        Assert.Equal("COM15", env.LastOpenedPort);
        Assert.Equal(1, env.TransportOpened);
        Assert.Contains(env.Ports, p => p.IsDongle && p.ComPort == "COM16");
        Assert.DoesNotContain(env.Ports, p => p.IsRom);

        // A brand-new board: NVS / phy_init / otadata stay clean (0xFF) and are never erased.
        AssertProtectedUntouched(env);
        AssertNoEraseOverlapsProtected(env);
        AssertAllByte(env.Rom.Flash.AsSpan(FlashLayout.Ota1Offset, FlashLayout.AppSlotSize).ToArray(), 0xFF, "ota_1 slot");

        // Progress: preparing → erase → write → verify → reset → wait → check → done.
        var order = new[] { FlashUiStage.Preparing, FlashUiStage.Erasing, FlashUiStage.Writing, FlashUiStage.Verifying, FlashUiStage.Resetting, FlashUiStage.WaitingForBoard, FlashUiStage.CheckingVersion, FlashUiStage.Done };
        var lastIndex = -1;
        foreach (var expected in order)
        {
            var index = stages.IndexOf(expected);
            Assert.True(index > lastIndex, $"stage {expected} missing or out of order: {string.Join(",", stages)}");
            lastIndex = index;
        }
    }

    [Fact]
    public async Task Recovery_FlashBuiltInImage_PreservesNvsPhyOtadata_AndPairingData()
    {
        var env = RomOnly();
        // Simulate an already commissioned board: NVS (pairing/settings), phy_init and otadata carry data;
        // ota_1 holds the old second slot; an old app is present.
        env.Rom.Flash.AsSpan(FlashLayout.NvsOffset, FlashLayout.NvsSize).Fill(0xA5);
        env.Rom.Flash.AsSpan(FlashLayout.PhyInitOffset, FlashLayout.PhyInitSize).Fill(0x5A);
        env.Rom.Flash.AsSpan(FlashLayout.OtaDataOffset, FlashLayout.OtaDataSize).Fill(0xCC);
        env.Rom.Flash.AsSpan(FlashLayout.Ota1Offset, 0x20000).Fill(0x33);
        env.Rom.Flash.AsSpan(FlashLayout.AppOffset, 0x10000).Fill(0x22);
        var image = EmbeddedFirmware.LoadImage();

        var result = await Service(env).RunAsync(FlashMode.Recovery, image, "COM15");

        Assert.True(result.Ok, $"{result.ErrorCode} {result.Detail}");
        Assert.Equal(FlashMode.Recovery, result.Mode);
        Assert.Equal("0.7.7", result.Version);
        Assert.Equal("COM16", result.DonglePort);
        Assert.True(result.Hello is { Firmware: "0.7.7", Ota: true });
        AssertSegmentsWritten(env, image);
        AssertProtectedUntouched(env, expectedNvs: 0xA5, expectedPhy: 0x5A, expectedOtaData: 0xCC);
        AssertNoEraseOverlapsProtected(env);
        // ota_1 (the other OTA slot) is not part of the recovery write either.
        AssertAllByte(env.Rom.Flash.AsSpan(FlashLayout.Ota1Offset, 0x20000).ToArray(), 0x33, "ota_1 slot");
        Assert.Equal(1, env.Rom.ResetPulses);
    }

    [Fact]
    public async Task NewBoard_WithOldDongleConnected_WaitsForTheNewDonglePort_AndNeverOpensTheOldDongle()
    {
        var env = NewEnv(MockFlashEnvironment.RomPort("COM15"), MockFlashEnvironment.DonglePort("COM16"));

        var result = await Service(env).RunAsync(FlashMode.NewBoard, EmbeddedFirmware.LoadImage(), "COM15");

        Assert.True(result.Ok, $"{result.ErrorCode} {result.Detail}");
        Assert.Equal("COM17", result.DonglePort); // a NEW 82A0 port, not the old COM16 that stayed connected
        Assert.Equal("COM15", env.LastOpenedPort);
        Assert.Equal(1, env.TransportOpened);
        Assert.Contains(env.Ports, p => p.IsDongle && p.ComPort == "COM16");
        Assert.Contains(env.Ports, p => p.IsDongle && p.ComPort == "COM17");
    }

    [Fact]
    public async Task PortBusy_IsReportedAsPortBusy_WithoutWritingAnything()
    {
        var env = RomOnly();
        env.Scenario = "port_busy";

        var result = await Service(env).RunAsync(FlashMode.NewBoard, EmbeddedFirmware.LoadImage(), "COM15");

        Assert.False(result.Ok);
        Assert.Equal(FlasherErrorCode.PortBusy, result.ErrorCode);
        Assert.Equal("flash", result.FailedStage);
        Assert.Equal(1, env.TransportOpened);
        Assert.False(env.Rom.Rebooted);
        Assert.Equal(0, env.Rom.ResetPulses);
        Assert.Empty(env.Rom.EraseRanges);
        AssertProtectedUntouched(env);
    }

    [Fact]
    public async Task WrongChip_And_Md5Mismatch_And_FailedWrite_AreReported_WithStableCodes()
    {
        // Not an ESP32-S3.
        var wrongChip = RomOnly();
        wrongChip.Scenario = "wrong_chip";
        var r1 = await Service(wrongChip).RunAsync(FlashMode.NewBoard, EmbeddedFirmware.LoadImage(), "COM15");
        Assert.False(r1.Ok);
        Assert.Equal(FlasherErrorCode.WrongChip, r1.ErrorCode);
        Assert.Equal("flash", r1.FailedStage);
        Assert.False(wrongChip.Rom.Rebooted);
        AssertProtectedUntouched(wrongChip);

        // MD5 verification after writing fails.
        var md5 = RomOnly();
        md5.Scenario = "md5";
        var r2 = await Service(md5).RunAsync(FlashMode.Recovery, EmbeddedFirmware.LoadImage(), "COM15");
        Assert.False(r2.Ok);
        Assert.Equal(FlasherErrorCode.Md5Mismatch, r2.ErrorCode);
        Assert.Equal("flash", r2.FailedStage);
        Assert.False(md5.Rom.Rebooted);
        AssertProtectedUntouched(md5);

        // The board stops answering during the write (retries exhausted).
        var drop = RomOnly();
        drop.Scenario = "drop_data";
        var r3 = await Service(drop).RunAsync(FlashMode.NewBoard, EmbeddedFirmware.LoadImage(), "COM15");
        Assert.False(r3.Ok);
        Assert.NotNull(r3.ErrorCode);
        Assert.Equal("flash", r3.FailedStage);
        Assert.False(drop.Rom.Rebooted);
        AssertProtectedUntouched(drop);
    }

    [Fact]
    public async Task PostFlash_NoDongle_Mismatch_And_NoOta_AreReportedAsSimpleOutcomes()
    {
        // The board was written and reset, but no dongle port appears.
        var noHello = RomOnly();
        noHello.Scenario = "no_hello";
        var r1 = await Service(noHello).RunAsync(FlashMode.NewBoard, EmbeddedFirmware.LoadImage(), "COM15");
        Assert.False(r1.Ok);
        Assert.Null(r1.ErrorCode);
        Assert.True(r1.NoDongle);
        Assert.Equal("dongle", r1.FailedStage);
        Assert.Null(r1.DonglePort);
        Assert.NotNull(r1.Flash); // the image itself was written & verified
        Assert.True(noHello.Rom.Rebooted);
        AssertProtectedUntouched(noHello);

        // The dongle came back with an old firmware version.
        var mismatch = RomOnly();
        mismatch.Scenario = "hello_mismatch";
        var r2 = await Service(mismatch).RunAsync(FlashMode.NewBoard, EmbeddedFirmware.LoadImage(), "COM15");
        Assert.False(r2.Ok);
        Assert.True(r2.VersionMismatch);
        Assert.Equal("0.3.1", r2.ActualFirmware);
        Assert.Equal("hello", r2.FailedStage);
        Assert.Equal("COM16", r2.DonglePort);
        Assert.NotNull(r2.Flash);

        // The dongle came back with the right version but without OTA support (ota=0).
        var noOta = RomOnly();
        noOta.Scenario = "hello_no_ota";
        var r3 = await Service(noOta).RunAsync(FlashMode.NewBoard, EmbeddedFirmware.LoadImage(), "COM15");
        Assert.False(r3.Ok);
        Assert.True(r3.VersionMismatch);
        Assert.NotNull(r3.Hello);
        Assert.False(r3.Hello!.Ota);
    }

    [Fact]
    public async Task ServiceStatusProbe_IsUsedAsFallback_WhenTheDirectHelloProbeReturnsNothing()
    {
        // e.g. the installed service already owns the new dongle port, so a direct HELLO cannot be read.
        var env2 = RomOnly();
        env2.Scenario = "no_hello"; // direct probe returns null and no dongle port appears
        var calls = 0;
        Func<CancellationToken, Task<FwHelloResult?>> serviceProbe = _ =>
        {
            calls++;
            return Task.FromResult<FwHelloResult?>(new FwHelloResult("0.7.7", true, "COM16", FromService: true));
        };

        var result = await Service(env2, serviceProbe: serviceProbe).RunAsync(FlashMode.NewBoard, EmbeddedFirmware.LoadImage(), "COM15");

        // Note: no_hello also suppresses the dongle port in the mock, so the service probe is not reached there;
        // the fallback is exercised with a dongle port present but a null direct HELLO: scenario "hello_mismatch"
        // returns a non-null direct result, so use the env-level override below.
        Assert.False(result.Ok);
        Assert.Equal("dongle", result.FailedStage);
        Assert.Equal(0, calls);

        var env3 = RomOnly();
        var fallbackEnv = new NullDirectHelloEnvironment(env3);
        var result3 = await ServiceWith(env3, fallbackEnv, serviceProbe).RunAsync(FlashMode.NewBoard, EmbeddedFirmware.LoadImage(), "COM15");
        Assert.True(result3.Ok, $"{result3.ErrorCode} {result3.Detail}");
        Assert.Equal(1, calls);
        Assert.True(result3.Hello!.FromService);
        Assert.Equal("0.7.7", result3.Hello.Firmware);
    }

    // ------------------------------------------------------------------ service-HELLO port binding (review 0.3.3 m1)

    [Fact]
    public async Task ServiceHello_FromTheOldDonglePort_IsIgnored_WhenTheNewBoardIsOnAnotherPort()
    {
        // New board + old dongle still connected: the old dongle stays on COM16, the freshly flashed board appears
        // on COM17. Direct HELLO returns null (the service owns the new port for a moment), and the service status
        // still reports the OLD dongle on COM16 with the same firmware/ota=1. That must NOT be accepted as the
        // newly flashed board (review 0.3.3 m1: would give a false "Done" or a wrong version mismatch).
        var env = NewEnv(MockFlashEnvironment.RomPort("COM15"), MockFlashEnvironment.DonglePort("COM16"));
        var wrapped = new NullDirectHelloEnvironment(env);
        var log = new List<string>();
        Func<CancellationToken, Task<FwHelloResult?>> serviceProbe = _ =>
            Task.FromResult<FwHelloResult?>(new FwHelloResult("0.7.7", true, "COM16", FromService: true));

        var result = await ServiceWith(env, wrapped, serviceProbe, log.Add).RunAsync(FlashMode.NewBoard, EmbeddedFirmware.LoadImage(), "COM15");

        Assert.False(result.Ok);
        Assert.Null(result.Hello);
        Assert.Equal("COM17", result.DonglePort); // the new board's port, not the old dongle
        Assert.Equal("hello", result.FailedStage);
        Assert.True(result.NoDongle);
        Assert.False(result.VersionMismatch);
        Assert.NotNull(result.Flash); // the image itself was written & MD5-verified
        Assert.Contains(log, l => l.Contains("FLASH HELLO ignored", StringComparison.Ordinal) &&
                                  l.Contains("port=COM16", StringComparison.Ordinal) &&
                                  l.Contains("fromService=True", StringComparison.Ordinal) &&
                                  l.Contains("DonglePort=COM17", StringComparison.Ordinal));
        // The old dongle is still connected and untouched; the new one is present.
        Assert.Contains(env.Ports, p => p.IsDongle && p.ComPort == "COM16");
        Assert.Contains(env.Ports, p => p.IsDongle && p.ComPort == "COM17");
    }

    [Fact]
    public async Task ServiceHello_FromTheNewDonglePort_IsAccepted()
    {
        var env = NewEnv(MockFlashEnvironment.RomPort("COM15"), MockFlashEnvironment.DonglePort("COM16"));
        var wrapped = new NullDirectHelloEnvironment(env);
        Func<CancellationToken, Task<FwHelloResult?>> serviceProbe = _ =>
            Task.FromResult<FwHelloResult?>(new FwHelloResult("0.7.7", true, "COM17", FromService: true));

        var result = await ServiceWith(env, wrapped, serviceProbe).RunAsync(FlashMode.NewBoard, EmbeddedFirmware.LoadImage(), "COM15");

        Assert.True(result.Ok, $"{result.ErrorCode} {result.Detail}");
        Assert.Equal("COM17", result.DonglePort);
        Assert.Equal("COM17", result.Hello!.Port);
        Assert.True(result.Hello.FromService);
        Assert.Equal("0.7.7", result.Hello.Firmware);
    }

    [Fact]
    public async Task ServiceHello_WithoutAPort_IsAccepted()
    {
        // A minimal/older status probe may not report the port at all: an empty port is accepted (the only board
        // the service could report right after OUR reset is the one that just booted; the port check is the
        // guard for the explicit "old dongle" case).
        var env = RomOnly();
        var wrapped = new NullDirectHelloEnvironment(env);
        Func<CancellationToken, Task<FwHelloResult?>> serviceProbe = _ =>
            Task.FromResult<FwHelloResult?>(new FwHelloResult("0.7.7", true, null, FromService: true));

        var result = await ServiceWith(env, wrapped, serviceProbe).RunAsync(FlashMode.NewBoard, EmbeddedFirmware.LoadImage(), "COM15");

        Assert.True(result.Ok, $"{result.ErrorCode} {result.Detail}");
        Assert.Equal("COM16", result.DonglePort);
        Assert.Null(result.Hello!.Port);
        Assert.True(result.Hello.FromService);
        Assert.Equal("0.7.7", result.Hello.Firmware);
    }

    private static FlashBoardService ServiceWith(MockFlashEnvironment inner, IFlashEnvironment env, Func<CancellationToken, Task<FwHelloResult?>>? serviceProbe = null, Action<string>? log = null) =>
        new(env, FastTimings, log, serviceProbe, FastFlasher);

    /// <summary>Wraps the mock environment but makes the direct HELLO probe return null (the service owns the port).</summary>
    private sealed class NullDirectHelloEnvironment : IFlashEnvironment
    {
        private readonly MockFlashEnvironment _inner;

        public NullDirectHelloEnvironment(MockFlashEnvironment inner) => _inner = inner;

        public IReadOnlyList<EspPortInfo> FindEspPorts() => _inner.FindEspPorts();

        public Func<string, IByteTransport> TransportFactory => _inner.TransportFactory;

        public EspPortInfo? WaitForNewDongle(IReadOnlySet<string> existingDonglePorts, int timeoutMs, CancellationToken ct) =>
            _inner.WaitForNewDongle(existingDonglePorts, timeoutMs, ct);

        public Task<FwHelloResult?> ProbeHelloAsync(string comPort, CancellationToken ct) => Task.FromResult<FwHelloResult?>(null);
    }

    [Fact]
    public async Task Cancel_DuringWrite_LeavesBoardInBootloader_KeepsProtectedRegions_AndAllowsRetry()
    {
        var env = RomOnly();
        var image = EmbeddedFirmware.LoadImage();
        var service = Service(env);
        using var cts = new CancellationTokenSource();
        var cancelled = false;

        var result = await service.RunAsync(FlashMode.NewBoard, image, "COM15", p =>
        {
            if (!cancelled && p.Stage == FlashUiStage.Writing && p.BytesDone > 0)
            {
                cancelled = true;
                cts.Cancel();
            }
        }, cts.Token);

        Assert.False(result.Ok);
        Assert.True(result.Cancelled);
        Assert.Null(result.ErrorCode);
        Assert.Equal("flash", result.FailedStage);
        Assert.False(env.Rom.Rebooted); // no reset after cancel
        Assert.Equal(0, env.Rom.ResetPulses);
        AssertProtectedUntouched(env);
        AssertNoEraseOverlapsProtected(env);

        // Retry with the same environment: flashing is idempotent and starts from scratch.
        var retry = await service.RunAsync(FlashMode.NewBoard, image, "COM15");
        Assert.True(retry.Ok, $"{retry.ErrorCode} {retry.Detail}");
        Assert.Equal("0.7.7", retry.Hello!.Firmware);
        AssertSegmentsWritten(env, image);
        AssertProtectedUntouched(env);
        Assert.Equal(1, env.Rom.ResetPulses);
    }
}
