using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AlicePC.Firmware.Image;
using Xunit;

namespace AlicePC.Firmware.Tests;

public class ImageTests : IDisposable
{
    private readonly string _tempDir;

    public ImageTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "alicepc-flasher-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { /* ignore */ }
    }

    private static string Hex(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    [Fact]
    public void Build_MergedImage_HasExpectedLayoutAndHashes()
    {
        var boot = SyntheticImage.Bootloader();
        var pt = SyntheticImage.PartitionTableOta();
        var app = SyntheticImage.App("0.3.0", 900_000);
        var (image, manifest, merged) = FullImageBuilder.Build(boot, pt, app, "0.3.0");

        // bootloader @0x0, partition table @0x8000, app @0x20000
        Assert.Equal(0x20000 + app.Length, merged.Length);
        Assert.Equal(boot, merged.AsSpan(0, boot.Length).ToArray());
        Assert.Equal(pt, merged.AsSpan(0x8000, pt.Length).ToArray());
        Assert.Equal(app, merged.AsSpan(0x20000, app.Length).ToArray());

        // Gaps are 0xFF (never contain NVS data).
        Assert.All(merged.AsSpan(boot.Length, 0x8000 - boot.Length).ToArray(), b => Assert.Equal(0xFF, b));
        Assert.All(merged.AsSpan(0x8000 + pt.Length, 0x20000 - 0x8000 - pt.Length).ToArray(), b => Assert.Equal(0xFF, b));
        Assert.All(merged.AsSpan(FlashLayout.NvsOffset, FlashLayout.NvsSize).ToArray(), b => Assert.Equal(0xFF, b));

        // Manifest: full + app + three segments, SHA-256 of every part.
        Assert.Equal(1, manifest.SchemaVersion);
        Assert.Equal("0.3.0", manifest.Version);
        Assert.Equal("smartpc-full-0.3.0.bin", manifest.FullUrl);
        Assert.Equal("smartpc-0.3.0.bin", manifest.AppUrl);
        Assert.Equal(merged.Length, manifest.Size);
        Assert.Equal(Hex(merged), manifest.Sha256);
        Assert.Equal(app.Length, manifest.AppSize);
        Assert.Equal(Hex(app), manifest.AppSha256);
        Assert.Equal(3, manifest.Segments.Count);
        Assert.Equal(("bootloader", 0, boot.Length), (manifest.Segments[0].Name, manifest.Segments[0].Offset, manifest.Segments[0].Size));
        Assert.Equal(("partition_table", 0x8000, pt.Length), (manifest.Segments[1].Name, manifest.Segments[1].Offset, manifest.Segments[1].Size));
        Assert.Equal(("app", 0x20000, app.Length), (manifest.Segments[2].Name, manifest.Segments[2].Offset, manifest.Segments[2].Size));
        Assert.Equal(Hex(boot), manifest.Segments[0].Sha256);
        Assert.Equal(Hex(pt), manifest.Segments[1].Sha256);
        Assert.Equal(Hex(app), manifest.Segments[2].Sha256);
        Assert.Equal("segments", manifest.Write!.Mode);
        Assert.True(manifest.Write.FullRangeFlashWipesNvs);
        Assert.Equal(new[] { "nvs", "phy_init", "otadata" }, manifest.Write.Preserve!.ToArray());
        Assert.False(manifest.Nvs!.Included);
        Assert.Equal(0x9000, manifest.Nvs.Offset);
        Assert.Equal(0x10000, manifest.Nvs.Size);
        Assert.Equal(0x1A000, manifest.OtaData!.Offset);
        Assert.Equal(120, manifest.Ota!.Chunk);
        Assert.Equal("ota=1", manifest.Ota.Capability);
        Assert.Equal("0.3.0", manifest.MinVersion);

        // Segments exactly cover the three writable ranges and never the protected ones.
        foreach (var seg in image.Segments)
        {
            foreach (var (start, end, name) in FlashLayout.Protected)
            {
                Assert.False(seg.Offset < end && seg.End > start, $"segment {seg.Name} overlaps {name}");
            }
        }
    }

    [Fact]
    public void Manifest_SerializesWithSnakeCaseFieldNames_AndRoundTrips()
    {
        var (image, manifest, _) = SyntheticImage.Build("0.3.0", 300_000);
        var json = FullImageBuilder.SerializeManifest(manifest);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("0.3.0", root.GetProperty("version").GetString());
        Assert.Equal(manifest.Size, root.GetProperty("size").GetInt64());
        Assert.Equal(manifest.Sha256, root.GetProperty("sha256").GetString());
        Assert.Equal("smartpc-full-0.3.0.bin", root.GetProperty("full_url").GetString());
        Assert.Equal(manifest.AppSha256, root.GetProperty("app_sha256").GetString());
        var segs = root.GetProperty("segments");
        Assert.Equal(3, segs.GetArrayLength());
        Assert.Equal("partition_table", segs[1].GetProperty("name").GetString());
        Assert.Equal(0x8000, segs[1].GetProperty("offset").GetInt32());
        Assert.Equal(120, root.GetProperty("ota").GetProperty("chunk").GetInt32());
        Assert.Equal("segments", root.GetProperty("write").GetProperty("mode").GetString());
        Assert.False(root.GetProperty("nvs").GetProperty("included").GetBoolean());

        // Deserialize back and validate.
        var restored = JsonSerializer.Deserialize<FirmwareManifest>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(restored);
        Assert.Equal(manifest.Version, restored!.Version);
        Assert.Equal(3, restored.Segments.Count);
        Assert.Equal(0x20000, restored.Segments[2].Offset);
        Assert.Equal(manifest.Sha256, restored.Sha256);
    }

    [Fact]
    public void LoadFromRelease_ReadsManifestAndVerifiesEverything()
    {
        var (expected, manifest, merged) = SyntheticImage.Build("0.3.0", 350_000);
        var dir = Path.Combine(_tempDir, "release");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, manifest.FullUrl!), merged);
        File.WriteAllBytes(Path.Combine(dir, manifest.AppUrl!), expected.Segments[2].Data);
        File.WriteAllText(Path.Combine(dir, "smartpc-manifest.json"), FullImageBuilder.SerializeManifest(manifest));

        var loaded = FirmwareImage.LoadFromRelease(dir);
        Assert.Equal("0.3.0", loaded.Version);
        Assert.Equal(merged.Length, loaded.MergedBytes.Length);
        Assert.Equal(3, loaded.Segments.Count);
        Assert.Equal(expected.Segments[2].Data, loaded.Segments[2].Data);
        Assert.Equal(expected.Manifest.Sha256, loaded.Manifest.Sha256);
    }

    [Fact]
    public void LoadFromBytes_Works_ForEmbeddedResources()
    {
        var (expected, manifest, merged) = SyntheticImage.Build("0.3.0", 120_000);
        var loaded = FirmwareImage.LoadFromBytes(FullImageBuilder.SerializeManifest(manifest), merged, true, "embedded");
        Assert.Equal("0.3.0", loaded.Version);
        Assert.Equal(3, loaded.Segments.Count);
        Assert.Equal(expected.Segments[2].Data, loaded.Segments[2].Data);
    }

    [Fact]
    public void LoadFromRelease_FallsBackToSeparateParts_WhenFullFileIsAbsent()
    {
        var (expected, manifest, _) = SyntheticImage.Build("0.3.0", 120_000);
        var dir = Path.Combine(_tempDir, "release-parts");
        Directory.CreateDirectory(dir);
        // No full file: only the three separate parts named as in the canonical release layout.
        File.WriteAllBytes(Path.Combine(dir, $"smartpc-{manifest.Version}_bootloader.bin"), expected.Segments[0].Data);
        File.WriteAllBytes(Path.Combine(dir, $"smartpc-{manifest.Version}_partition_table.bin"), expected.Segments[1].Data);
        File.WriteAllBytes(Path.Combine(dir, manifest.AppUrl!), expected.Segments[2].Data);
        File.WriteAllText(Path.Combine(dir, "smartpc-manifest.json"), FullImageBuilder.SerializeManifest(manifest));

        var loaded = FirmwareImage.LoadFromRelease(dir);
        Assert.Equal("0.3.0", loaded.Version);
        Assert.Equal(manifest.Size, loaded.MergedBytes.Length);
        Assert.Equal(manifest.Sha256, Convert.ToHexString(SHA256.HashData(loaded.MergedBytes)).ToLowerInvariant());
        Assert.Equal(expected.Segments[2].Data, loaded.Segments[2].Data);

        // A tampered part must make the reassembled image fail the full SHA-256 check.
        var appPath = Path.Combine(dir, manifest.AppUrl!);
        var tampered = File.ReadAllBytes(appPath);
        tampered[1000] ^= 0x55;
        File.WriteAllBytes(appPath, tampered);
        var ex = Assert.Throws<FlasherException>(() => FirmwareImage.LoadFromRelease(dir));
        Assert.Equal(FlasherErrorCode.ImageInvalid, ex.Code);
    }

    [Fact]
    public void LoadFromRelease_RejectsAbsoluteFullUrl_Offline()
    {
        var (_, manifest, merged) = SyntheticImage.Build("0.3.0", 100_000);
        var dir = Path.Combine(_tempDir, "release-abs");
        Directory.CreateDirectory(dir);
        manifest.FullUrl = "https://example.invalid/smartpc-full-0.3.0.bin";
        File.WriteAllText(Path.Combine(dir, "smartpc-manifest.json"), FullImageBuilder.SerializeManifest(manifest));

        var ex = Assert.Throws<FlasherException>(() => FirmwareImage.LoadFromRelease(dir));
        Assert.Equal(FlasherErrorCode.ImageInvalid, ex.Code);
    }

    [Fact]
    public void LoadFromRelease_DetectsTamperedFullFile()
    {
        var (_, manifest, merged) = SyntheticImage.Build("0.3.0", 200_000);
        var dir = Path.Combine(_tempDir, "release-tampered");
        Directory.CreateDirectory(dir);
        var corrupted = (byte[])merged.Clone();
        corrupted[0x20000 + 0x1234] ^= 0xFF;
        File.WriteAllBytes(Path.Combine(dir, manifest.FullUrl!), corrupted);
        File.WriteAllText(Path.Combine(dir, "smartpc-manifest.json"), FullImageBuilder.SerializeManifest(manifest));

        var ex = Assert.Throws<FlasherException>(() => FirmwareImage.LoadFromRelease(dir));
        Assert.Equal(FlasherErrorCode.ImageIntegrityMismatch, ex.Code);
        Assert.Contains("SHA-256", ex.Message);
    }

    [Fact]
    public void LoadFromRelease_DetectsTruncatedFile()
    {
        var (_, manifest, merged) = SyntheticImage.Build("0.3.0", 200_000);
        var dir = Path.Combine(_tempDir, "release-truncated");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, manifest.FullUrl!), merged[..(merged.Length - 4096)]);
        File.WriteAllText(Path.Combine(dir, "smartpc-manifest.json"), FullImageBuilder.SerializeManifest(manifest));

        var ex = Assert.Throws<FlasherException>(() => FirmwareImage.LoadFromRelease(dir));
        Assert.Equal(FlasherErrorCode.ImageIntegrityMismatch, ex.Code);
        Assert.Contains("Размер", ex.Message);
    }

    [Fact]
    public void FromMerged_DetectsSegmentHashMismatch()
    {
        var (_, manifest, merged) = SyntheticImage.Build("0.3.0", 100_000);
        manifest.Segments[2].Sha256 = new string('0', 64);
        var ex = Assert.Throws<FlasherException>(() => FirmwareImage.FromMerged(manifest, merged));
        Assert.Equal(FlasherErrorCode.ImageIntegrityMismatch, ex.Code);
        Assert.Contains("app", ex.Message);
    }

    [Fact]
    public void FromMerged_RejectsSegmentThatOverlapsNvs()
    {
        var (_, manifest, merged) = SyntheticImage.Build("0.3.0", 100_000);
        manifest.Segments[2].Offset = 0x9000; // pretend "app" starts inside NVS
        var ex = Assert.Throws<FlasherException>(() => FirmwareImage.FromMerged(manifest, merged));
        Assert.Equal(FlasherErrorCode.SegmentValidationFailed, ex.Code);
    }

    [Fact]
    public void FromMerged_RejectsMissingAppSegmentOrExtraSegments()
    {
        var (_, manifest, merged) = SyntheticImage.Build("0.3.0", 100_000);
        var m2 = JsonSerializer.Deserialize<FirmwareManifest>(FullImageBuilder.SerializeManifest(manifest))!;
        m2.Segments.RemoveAt(2);
        var ex = Assert.Throws<FlasherException>(() => FirmwareImage.FromMerged(m2, merged));
        Assert.Equal(FlasherErrorCode.SegmentValidationFailed, ex.Code);

        var m3 = JsonSerializer.Deserialize<FirmwareManifest>(FullImageBuilder.SerializeManifest(manifest))!;
        m3.Segments.Add(new ManifestSegment { Name = "nvs", Offset = 0x9000, Size = 0x1000, Sha256 = new string('0', 64) });
        var ex2 = Assert.Throws<FlasherException>(() => FirmwareImage.FromMerged(m3, merged));
        Assert.Equal(FlasherErrorCode.SegmentValidationFailed, ex2.Code);
    }

    [Fact]
    public void Build_RejectsAppNotFittingOtaSlot()
    {
        var tooBig = SyntheticImage.App("0.3.0", FlashLayout.AppSlotSize + 1);
        var ex = Assert.Throws<FlasherException>(() => FullImageBuilder.Build(SyntheticImage.Bootloader(), SyntheticImage.PartitionTableOta(), tooBig, "0.3.0"));
        Assert.Equal(FlasherErrorCode.ImageInvalid, ex.Code);
        Assert.Contains("OTA-слот", ex.Message);
    }

    [Fact]
    public void Build_RejectsBootloaderTooBig()
    {
        var ex = Assert.Throws<FlasherException>(() => FullImageBuilder.Build(SyntheticImage.Bootloader(0x8001), SyntheticImage.PartitionTableOta(), SyntheticImage.App("0.3.0", 100_000), "0.3.0"));
        Assert.Equal(FlasherErrorCode.ImageInvalid, ex.Code);
    }

    [Fact]
    public void Build_RejectsLegacyFactoryPartitionTable_UnlessAllowed()
    {
        // Legacy table: nvs, phy_init, factory @0x20000 (no otadata / ota_0 / ota_1).
        var pt = new byte[0xC00];
        Array.Fill(pt, (byte)0xFF);
        void Entry(int pos, byte type, byte sub, int off, int size, string label)
        {
            pt[pos] = 0xAA; pt[pos + 1] = 0x50;
            pt[pos + 2] = type; pt[pos + 3] = sub;
            BitConverter.GetBytes((uint)off).CopyTo(pt, pos + 4);
            BitConverter.GetBytes((uint)size).CopyTo(pt, pos + 8);
            Array.Clear(pt, pos + 12, 16);
            Encoding.ASCII.GetBytes(label).CopyTo(pt, pos + 12);
        }
        Entry(0, 1, 0x02, 0x9000, 0x10000, "nvs");
        Entry(32, 1, 0x01, 0x19000, 0x1000, "phy_init");
        Entry(64, 0, 0x00, 0x20000, 0x380000, "factory");

        var app = SyntheticImage.App("0.3.0", 100_000);
        var ex = Assert.Throws<FlasherException>(() => FullImageBuilder.Build(SyntheticImage.Bootloader(), pt, app, "0.3.0", requireOtaLayout: true));
        Assert.Equal(FlasherErrorCode.ImageInvalid, ex.Code);
        Assert.Contains("factory", ex.Message);

        var (image, _, _) = FullImageBuilder.Build(SyntheticImage.Bootloader(), pt, app, "0.3.0", requireOtaLayout: false);
        Assert.Equal(3, image.Segments.Count);
    }

    [Fact]
    public void Build_RejectsAppWithWrongVersionOrProjectOrChip()
    {
        var wrongVersion = SyntheticImage.App("0.2.0", 100_000);
        var ex = Assert.Throws<FlasherException>(() => FullImageBuilder.Build(SyntheticImage.Bootloader(), SyntheticImage.PartitionTableOta(), wrongVersion, "0.3.0"));
        Assert.Equal(FlasherErrorCode.ImageInvalid, ex.Code);
        Assert.Contains("version", ex.Message);

        var wrongProject = SyntheticImage.App("0.3.0", 100_000, project: "not_alice");
        var ex2 = Assert.Throws<FlasherException>(() => FullImageBuilder.Build(SyntheticImage.Bootloader(), SyntheticImage.PartitionTableOta(), wrongProject, "0.3.0"));
        Assert.Equal(FlasherErrorCode.ImageInvalid, ex2.Code);
        Assert.Contains("alice_matter", ex2.Message);

        var wrongChip = SyntheticImage.App("0.3.0", 100_000, chipId: 5);
        var ex3 = Assert.Throws<FlasherException>(() => FullImageBuilder.Build(SyntheticImage.Bootloader(), SyntheticImage.PartitionTableOta(), wrongChip, "0.3.0"));
        Assert.Equal(FlasherErrorCode.ImageInvalid, ex3.Code);
        Assert.Contains("chip_id", ex3.Message);

        var (_, manifest, merged) = SyntheticImage.Build("0.3.0", 100_000);
        manifest.Version = "0.3.1"; // merged bytes are unchanged (SHA still matches), app desc says 0.3.0
        var ex4 = Assert.Throws<FlasherException>(() => FirmwareImage.FromMerged(manifest, merged));
        Assert.Equal(FlasherErrorCode.ImageInvalid, ex4.Code);
    }

    [Fact]
    public void PartitionTable_ParsesOtaLayout()
    {
        var entries = ImageValidator.ParsePartitionTable(SyntheticImage.PartitionTableOta());
        Assert.Equal(5, entries.Count);
        Assert.Equal(new[] { "nvs", "phy_init", "otadata", "ota_0", "ota_1" }, entries.Select(e => e.Label).ToArray());
        Assert.Equal(0x9000, entries[0].Offset);
        Assert.Equal(0x10000, entries[0].Size);
        Assert.Equal(0x1A000, entries[2].Offset);
        Assert.Equal(0x2000, entries[2].Size);
        Assert.Equal((byte)0x10, entries[3].Subtype);
        Assert.Equal(0x20000, entries[3].Offset);
        Assert.Equal(0x1E0000, entries[3].Size);
        Assert.Equal((byte)0x11, entries[4].Subtype);
        Assert.Equal(0x200000, entries[4].Offset);
    }

    [Fact]
    public void SyntheticImage_AppDescriptorIsReadable()
    {
        var app = SyntheticImage.App("0.3.0", 100_000);
        Assert.Equal("0.3.0", Encoding.ASCII.GetString(app, 0x30, 5));
        Assert.Equal("alice_matter", Encoding.ASCII.GetString(app, 0x50, 12));
        Assert.Equal(0xE9, app[0]);
    }
}
