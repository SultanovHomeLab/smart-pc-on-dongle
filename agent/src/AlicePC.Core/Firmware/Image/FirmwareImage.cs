using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AlicePC.Update;

namespace AlicePC.Firmware.Image;

public static class FlashLayout
{
    public const int FlashSize = 0x400000;
    public const int BootloaderOffset = 0x0;
    public const int PartitionTableOffset = 0x8000;
    public const int AppOffset = 0x20000;
    public const int AppSlotSize = 0x1E0000; // ota_0 / ota_1 size
    public const int Ota1Offset = 0x200000;
    public const int NvsOffset = 0x9000;
    public const int NvsSize = 0x10000;
    public const int PhyInitOffset = 0x19000;
    public const int PhyInitSize = 0x1000;
    public const int OtaDataOffset = 0x1A000;
    public const int OtaDataSize = 0x2000;
    public const int ScratchOffset = 0x3E0000;
    public const int ScratchSize = 0x20000; // 128 KiB, unused on both old (factory ends 0x3A0000) and OTA table (ota_1 ends 0x3E0000)

    /// <summary>Ranges the flasher must never write for the "new board / recovery preserving NVS" flow.</summary>
    public static readonly (int Start, int End, string Name)[] Protected =
    {
        (NvsOffset, NvsOffset + NvsSize, "nvs"),
        (PhyInitOffset, PhyInitOffset + PhyInitSize, "phy_init"),
        (OtaDataOffset, OtaDataOffset + OtaDataSize, "otadata"),
    };
}

/// <summary>Manifest schema v1 shared with the OTA client and the release builder (see ota_design.md §11).</summary>
public sealed class FirmwareManifest
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = 1;
    [JsonPropertyName("product")] public string? Product { get; set; }
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    [JsonPropertyName("fwVersionNumber")] public int? FwVersionNumber { get; set; }
    [JsonPropertyName("minVersion")] public string? MinVersion { get; set; }
    [JsonPropertyName("channel")] public string? Channel { get; set; }
    [JsonPropertyName("releasedAt")] public string? ReleasedAt { get; set; }
    [JsonPropertyName("notes")] public string? Notes { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = string.Empty;
    [JsonPropertyName("full_url")] public string? FullUrl { get; set; }
    [JsonPropertyName("app_size")] public long? AppSize { get; set; }
    [JsonPropertyName("app_sha256")] public string? AppSha256 { get; set; }
    [JsonPropertyName("app_url")] public string? AppUrl { get; set; }
    [JsonPropertyName("segments")] public List<ManifestSegment> Segments { get; set; } = new();
    [JsonPropertyName("ota")] public ManifestOta? Ota { get; set; }
    [JsonPropertyName("write")] public ManifestWrite? Write { get; set; }
    [JsonPropertyName("flash")] public ManifestFlash? Flash { get; set; }
    [JsonPropertyName("nvs")] public ManifestRegion? Nvs { get; set; }
    [JsonPropertyName("phy_init")] public ManifestRegion? PhyInit { get; set; }
    [JsonPropertyName("otadata")] public ManifestRegion? OtaData { get; set; }
}

public sealed class ManifestSegment
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("offset")] public int Offset { get; set; }
    [JsonPropertyName("size")] public int Size { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = string.Empty;
}

public sealed class ManifestOta
{
    [JsonPropertyName("chunk")] public int Chunk { get; set; } = 120;
    [JsonPropertyName("proto")] public int Proto { get; set; } = 2;
    [JsonPropertyName("capability")] public string? Capability { get; set; } = "ota=1";
    [JsonPropertyName("firstOtaVersion")] public string? FirstOtaVersion { get; set; }
}

public sealed class ManifestWrite
{
    [JsonPropertyName("mode")] public string? Mode { get; set; } = "segments";
    [JsonPropertyName("preserve")] public List<string>? Preserve { get; set; }
    [JsonPropertyName("full_range_flash_wipes_nvs")] public bool? FullRangeFlashWipesNvs { get; set; }
}

public sealed class ManifestFlash
{
    [JsonPropertyName("size")] public int Size { get; set; } = 4 * 1024 * 1024;
    [JsonPropertyName("mode")] public string? Mode { get; set; } = "dio";
    [JsonPropertyName("freq")] public string? Freq { get; set; } = "80m";
}

public sealed class ManifestRegion
{
    [JsonPropertyName("included")] public bool Included { get; set; }
    [JsonPropertyName("offset")] public int Offset { get; set; }
    [JsonPropertyName("size")] public int Size { get; set; }
}

/// <summary>Parsed partition-table entry.</summary>
public sealed class PartitionEntry
{
    public required ushort Magic { get; init; }
    public required byte Type { get; init; }
    public required byte Subtype { get; init; }
    public required int Offset { get; init; }
    public required int Size { get; init; }
    public required string Label { get; init; }
    public required uint Flags { get; init; }
}

/// <summary>Merged full image + its segment plan + manifest, validated before any byte is written.</summary>
public sealed class FirmwareImage
{
    public required FirmwareManifest Manifest { get; init; }
    public required byte[] MergedBytes { get; init; }
    public required IReadOnlyList<FlashSegment> Segments { get; init; }
    public string? SourcePath { get; init; }
    public string Version => Manifest.Version;

    /// <summary>v0.5.0: the release manifest is <c>smartpc-manifest.json</c>; a release directory of an older
    /// firmware (0.4.x, <c>alicepc-manifest.json</c>) is still accepted when no explicit file name is given.</summary>
    public static FirmwareImage LoadFromRelease(string releaseDir, string? manifestFileName = null, bool requireOtaLayout = true)
    {
        if (string.IsNullOrWhiteSpace(manifestFileName))
        {
            manifestFileName = File.Exists(Path.Combine(releaseDir, FirmwareUpdate.ManifestFileName))
                ? FirmwareUpdate.ManifestFileName
                : File.Exists(Path.Combine(releaseDir, FirmwareUpdate.LegacyManifestFileName))
                    ? FirmwareUpdate.LegacyManifestFileName
                    : FirmwareUpdate.ManifestFileName;
        }

        var manifestPath = Path.Combine(releaseDir, manifestFileName);
        if (!File.Exists(manifestPath))
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, $"Манифест не найден: {manifestPath}");
        }

        FirmwareManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<FirmwareManifest>(File.ReadAllText(manifestPath), JsonOptions)
                       ?? throw new FlasherException(FlasherErrorCode.ImageInvalid, "Пустой манифест.");
        }
        catch (JsonException ex)
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, $"Манифест повреждён: {ex.Message}", ex);
        }

        if (string.IsNullOrWhiteSpace(manifest.FullUrl) || Uri.TryCreate(manifest.FullUrl, UriKind.Absolute, out _))
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid,
                $"full_url должен быть именем файла в каталоге релиза (относительным); абсолютные URL скачивает агент: '{manifest.FullUrl}'.");
        }
        var fullPath = Path.Combine(releaseDir, manifest.FullUrl);
        if (File.Exists(fullPath))
        {
            var bytes = File.ReadAllBytes(fullPath);
            return FromMerged(manifest, bytes, requireOtaLayout, fullPath);
        }

        // Fallback: full image absent, but the three separate parts are present in the release dir
        // (smartpc-<ver>_bootloader.bin / smartpc-<ver>_partition_table.bin / smartpc-<ver>.bin; new since v0.5.0;
        // alice_matter_<ver>_*.bin for older releases). Reassemble the merged image exactly as the release builder
        // does and verify it against manifest.size/sha256.
        var parts = TryLoadFromParts(releaseDir, manifest);
        if (parts != null)
        {
            return FromMerged(manifest, parts, requireOtaLayout, releaseDir + " (from parts)");
        }

        throw new FlasherException(FlasherErrorCode.ImageInvalid, $"Полный образ не найден: {fullPath}");
    }

    private static byte[]? TryLoadFromParts(string releaseDir, FirmwareManifest manifest)
    {
        try
        {
            var bootPath = FirstExisting(releaseDir,
                $"smartpc-{manifest.Version}_bootloader.bin", $"alice_matter_{manifest.Version}_bootloader.bin");
            var ptPath = FirstExisting(releaseDir,
                $"smartpc-{manifest.Version}_partition_table.bin", $"alice_matter_{manifest.Version}_partition_table.bin");
            var appPath = manifest.AppUrl ?? FirstExisting(releaseDir,
                $"smartpc-{manifest.Version}.bin", $"alice_matter_{manifest.Version}.bin");
            if (appPath != null && !Path.IsPathRooted(appPath))
            {
                appPath = Path.Combine(releaseDir, appPath);
            }
            if (bootPath == null || ptPath == null || appPath == null ||
                !File.Exists(bootPath) || !File.Exists(ptPath) || !File.Exists(appPath))
            {
                return null;
            }
            var boot = File.ReadAllBytes(bootPath);
            var pt = File.ReadAllBytes(ptPath);
            var app = File.ReadAllBytes(appPath);
            var merged = new byte[FlashLayout.AppOffset + app.Length];
            Array.Fill(merged, (byte)0xFF);
            Array.Copy(boot, 0, merged, FlashLayout.BootloaderOffset, boot.Length);
            Array.Copy(pt, 0, merged, FlashLayout.PartitionTableOffset, pt.Length);
            Array.Copy(app, 0, merged, FlashLayout.AppOffset, app.Length);
            if (manifest.Size != merged.Length || !string.Equals(NormalizeHex(manifest.Sha256), Convert.ToHexString(SHA256.HashData(merged)).ToLowerInvariant(), StringComparison.Ordinal))
            {
                return null; // assembled bytes do not match the manifest: refuse rather than guess
            }
            return merged;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static string? FirstExisting(string dir, params string[] names)
    {
        foreach (var name in names)
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>Loads an image from an in-memory manifest + full image bytes (embedded resources in the agent).</summary>
    public static FirmwareImage LoadFromBytes(string manifestJson, byte[] fullImage, bool requireOtaLayout = true, string? sourceName = null)
    {
        FirmwareManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<FirmwareManifest>(manifestJson, JsonOptions)
                       ?? throw new FlasherException(FlasherErrorCode.ImageInvalid, "Пустой манифест.");
        }
        catch (JsonException ex)
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, $"Манифест повреждён: {ex.Message}", ex);
        }
        return FromMerged(manifest, fullImage, requireOtaLayout, sourceName);
    }

    public static FirmwareImage FromMerged(FirmwareManifest manifest, byte[] merged, bool requireOtaLayout = true, string? sourcePath = null)
    {
        if (manifest.SchemaVersion != 1)
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, $"Неподдерживаемая версия схемы манифеста: {manifest.SchemaVersion} (ожидается 1).");
        }
        if (string.IsNullOrWhiteSpace(manifest.Version))
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, "В манифесте не указана version.");
        }

        // 1) Whole-file size and SHA-256.
        if (manifest.Size != merged.Length)
        {
            throw new FlasherException(FlasherErrorCode.ImageIntegrityMismatch,
                $"Размер полного образа {merged.Length} не совпадает с манифестом ({manifest.Size}).");
        }
        var actualSha = Convert.ToHexString(SHA256.HashData(merged)).ToLowerInvariant();
        if (!string.Equals(actualSha, NormalizeHex(manifest.Sha256), StringComparison.OrdinalIgnoreCase))
        {
            throw new FlasherException(FlasherErrorCode.ImageIntegrityMismatch,
                $"SHA-256 полного образа не совпадает с манифестом (файл {actualSha[..16]}…, манифест {NormalizeHex(manifest.Sha256)[..Math.Min(16, NormalizeHex(manifest.Sha256).Length)]}…).");
        }

        // 2) Segment plan must be exactly the three safe ranges; never NVS/phy/otadata.
        ValidateSegmentPlan(manifest);

        var segments = new List<FlashSegment>();
        foreach (var s in manifest.Segments)
        {
            var data = new byte[s.Size];
            Array.Copy(merged, s.Offset, data, 0, s.Size);
            var segSha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            if (!string.Equals(segSha, NormalizeHex(s.Sha256), StringComparison.OrdinalIgnoreCase))
            {
                throw new FlasherException(FlasherErrorCode.ImageIntegrityMismatch,
                    $"SHA-256 сегмента '{s.Name}' не совпадает с манифестом (файл {segSha[..16]}…).");
            }
            segments.Add(new FlashSegment { Name = s.Name, Offset = s.Offset, Data = data, Sha256 = segSha });
        }

        var image = new FirmwareImage { Manifest = manifest, MergedBytes = merged, Segments = segments, SourcePath = sourcePath };
        ImageValidator.ValidateContent(image, requireOtaLayout);
        return image;
    }

    internal static void ValidateSegmentPlan(FirmwareManifest manifest)
    {
        var expected = new (string Name, int Offset, int MaxSize)[]
        {
            ("bootloader", FlashLayout.BootloaderOffset, 0x8000),
            ("partition_table", FlashLayout.PartitionTableOffset, 0x1000),
            ("app", FlashLayout.AppOffset, FlashLayout.AppSlotSize),
        };
        if (manifest.Segments.Count != expected.Length)
        {
            throw new FlasherException(FlasherErrorCode.SegmentValidationFailed,
                $"Ожидаются ровно 3 сегмента (bootloader/partition_table/app), в манифесте {manifest.Segments.Count}.");
        }

        foreach (var exp in expected)
        {
            var seg = manifest.Segments.FirstOrDefault(s => string.Equals(s.Name, exp.Name, StringComparison.Ordinal));
            if (seg == null)
            {
                throw new FlasherException(FlasherErrorCode.SegmentValidationFailed, $"В манифесте нет сегмента '{exp.Name}'.");
            }
            if (seg.Offset != exp.Offset)
            {
                throw new FlasherException(FlasherErrorCode.SegmentValidationFailed,
                    $"Сегмент '{exp.Name}' должен быть по смещению 0x{exp.Offset:X}, а не 0x{seg.Offset:X}.");
            }
            if (seg.Size <= 0 || seg.Size > exp.MaxSize)
            {
                throw new FlasherException(FlasherErrorCode.SegmentValidationFailed,
                    $"Сегмент '{exp.Name}': недопустимый размер {seg.Size} (максимум 0x{exp.MaxSize:X}).");
            }
            if (seg.Offset + seg.Size > FlashLayout.FlashSize)
            {
                throw new FlasherException(FlasherErrorCode.SegmentValidationFailed, $"Сегмент '{exp.Name}' выходит за пределы flash 4 МБ.");
            }
            if (!string.Equals(NormalizeHex(seg.Sha256), seg.Sha256.ToLowerInvariant(), StringComparison.Ordinal) || seg.Sha256.Length != 64)
            {
                throw new FlasherException(FlasherErrorCode.SegmentValidationFailed, $"Сегмент '{exp.Name}': sha256 должен быть 64 hex-символа.");
            }
        }

        // Extra manifest segments must not exist (already enforced by count), and no segment may overlap protected regions.
        foreach (var seg in manifest.Segments)
        {
            foreach (var (start, end, name) in FlashLayout.Protected)
            {
                if (seg.Offset < end && seg.Offset + seg.Size > start)
                {
                    throw new FlasherException(FlasherErrorCode.SegmentValidationFailed,
                        $"Сегмент '{seg.Name}' пересекает защищённую область {name} [0x{start:X}, 0x{end:X}) — так нельзя: это уничтожит NVS/pairing/otadata.");
                }
            }
        }
    }

    internal static string NormalizeHex(string? hex) => (hex ?? string.Empty).Trim().ToLowerInvariant();

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

public static class ImageValidator
{
    private const ushort EspImageChipIdEsp32S3 = 9;
    private const uint AppDescMagic = 0xABCD5432;
    private const ushort PartitionMagic = 0x50AA;

    /// <summary>
    /// Validates image contents against the Smart PC OTA layout (the same layout as AlicePC 0.3.x–0.4.x; the
    /// partition scheme did not change with the rebranding): bootloader/app magic + chip id,
    /// app descriptor (project/version), partition table (nvs, otadata, ota_0, ota_1; no factory).
    /// </summary>
    public static void ValidateContent(FirmwareImage image, bool requireOtaLayout)
    {
        var manifest = image.Manifest;
        var boot = image.Segments.First(s => s.Name == "bootloader").Data;
        var pt = image.Segments.First(s => s.Name == "partition_table").Data;
        var app = image.Segments.First(s => s.Name == "app").Data;

        ValidateEspImageHeader(boot, "bootloader", requireAppDesc: false, expectedVersion: null, manifest.Version);
        ValidateEspImageHeader(app, "app", requireAppDesc: true, expectedVersion: manifest.Version, manifest.Version);

        var entries = ParsePartitionTable(pt);
        if (entries.Count == 0)
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, "Таблица разделов: не найдено ни одной записи (ожидается магия 0xAA50).");
        }

        // A factory app partition at 0x20000 means the image cannot be OTA-updated with the 0.3.0 layout.
        var hasFactory = entries.Any(e => e.Type == 0 && e.Subtype == 0x00);
        if (requireOtaLayout)
        {
            if (hasFactory)
            {
                throw new FlasherException(FlasherErrorCode.ImageInvalid,
                    "Таблица разделов содержит factory-раздел: это НЕ OTA-таблица 0.3.0 (нужны ota_0/ota_1 + otadata). Полный образ не подходит для перехода на OTA.");
            }
            Expect(entries, "nvs", 1, 0x02, FlashLayout.NvsOffset, FlashLayout.NvsSize);
            Expect(entries, "otadata", 1, 0x00, FlashLayout.OtaDataOffset, FlashLayout.OtaDataSize);
            Expect(entries, "ota_0", 0, 0x10, FlashLayout.AppOffset, FlashLayout.AppSlotSize);
            Expect(entries, "ota_1", 0, 0x11, FlashLayout.Ota1Offset, FlashLayout.AppSlotSize);
        }

        if (manifest.AppSize.HasValue && manifest.AppSize.Value != app.Length)
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, $"app_size в манифесте ({manifest.AppSize}) не совпадает с сегментом app ({app.Length}).");
        }
        if (!string.IsNullOrEmpty(manifest.AppSha256) &&
            !string.Equals(FirmwareImage.NormalizeHex(manifest.AppSha256), Convert.ToHexString(SHA256.HashData(app)).ToLowerInvariant(), StringComparison.Ordinal))
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, "app_sha256 в манифесте не совпадает с сегментом app.");
        }
    }

    private static void Expect(List<PartitionEntry> entries, string label, byte type, byte subtype, int offset, int size)
    {
        var e = entries.FirstOrDefault(x => x.Label == label);
        if (e == null)
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, $"Таблица разделов: нет раздела '{label}'.");
        }
        if (e.Type != type || e.Subtype != subtype || e.Offset != offset || e.Size != size)
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid,
                $"Таблица разделов: раздел '{label}' имеет type={e.Type} subtype=0x{e.Subtype:X2} offset=0x{e.Offset:X} size=0x{e.Size:X}; " +
                $"ожидается type={type} subtype=0x{subtype:X2} offset=0x{offset:X} size=0x{size:X}.");
        }
    }

    private static void ValidateEspImageHeader(byte[] image, string name, bool requireAppDesc, string? expectedVersion, string manifestVersion)
    {
        if (image.Length < 0x100)
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, $"Сегмент '{name}' слишком мал ({image.Length} байт).");
        }
        if (image[0] != 0xE9)
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, $"Сегмент '{name}': неверная магия образа ESP (0x{image[0]:X2}, ожидается 0xE9).");
        }
        var chipId = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(12, 2));
        if (chipId != EspImageChipIdEsp32S3)
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, $"Сегмент '{name}': chip_id={chipId} в заголовке, ожидается {EspImageChipIdEsp32S3} (ESP32-S3).");
        }
        if (!requireAppDesc)
        {
            return;
        }

        var descMagic = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(0x20, 4));
        if (descMagic != AppDescMagic)
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, $"App-образ: нет esp_app_desc (магия 0x{descMagic:X8}, ожидается 0x{AppDescMagic:X8}).");
        }
        var version = ReadCString(image, 0x30, 32);
        var project = ReadCString(image, 0x50, 32);
        if (!EspAppImage.IsSupportedProject(project))
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, $"App-образ: project_name='{project}', ожидается 'alice_matter' или 'smartpc'. Это не прошивка Smart PC On Dongle.");
        }
        if (expectedVersion != null && !string.Equals(version, expectedVersion, StringComparison.Ordinal))
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, $"App-образ: version='{version}' не совпадает с version манифеста '{expectedVersion}'.");
        }
        if (!string.Equals(version, manifestVersion, StringComparison.Ordinal))
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, $"App-образ: version='{version}' не совпадает с '{manifestVersion}'.");
        }
    }

    public static List<PartitionEntry> ParsePartitionTable(byte[] pt)
    {
        var entries = new List<PartitionEntry>();
        for (var off = 0; off + 32 <= pt.Length; off += 32)
        {
            var magic = BinaryPrimitives.ReadUInt16LittleEndian(pt.AsSpan(off, 2));
            if (magic != PartitionMagic)
            {
                break;
            }
            entries.Add(new PartitionEntry
            {
                Magic = magic,
                Type = pt[off + 2],
                Subtype = pt[off + 3],
                Offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(pt.AsSpan(off + 4, 4)),
                Size = (int)BinaryPrimitives.ReadUInt32LittleEndian(pt.AsSpan(off + 8, 4)),
                Label = ReadCString(pt, off + 12, 16),
                Flags = BinaryPrimitives.ReadUInt32LittleEndian(pt.AsSpan(off + 28, 4)),
            });
        }
        return entries;
    }

    private static string ReadCString(byte[] data, int offset, int maxLen)
    {
        var span = data.AsSpan(offset, Math.Min(maxLen, data.Length - offset));
        var zero = span.IndexOf((byte)0);
        var slice = zero >= 0 ? span[..zero] : span;
        return Encoding.UTF8.GetString(slice);
    }
}

/// <summary>Builds a merged full image (bootloader 0x0, partition table 0x8000, app 0x20000, gaps 0xFF) and its manifest.</summary>
public static class FullImageBuilder
{
    public static (FirmwareImage Image, FirmwareManifest Manifest, byte[] Merged) Build(
        byte[] bootloader, byte[] partitionTable, byte[] app, string version, DateTimeOffset? releasedAt = null,
        string? notes = null, bool requireOtaLayout = true, string? product = "Smart PC On Dongle", int? fwVersionNumber = null)
    {
        if (bootloader.Length > 0x8000)
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, $"bootloader слишком велик: {bootloader.Length} (максимум 32768).");
        }
        if (partitionTable.Length > 0x1000)
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, $"partition table слишком велика: {partitionTable.Length} (максимум 4096).");
        }
        if (app.Length <= 0 || app.Length > FlashLayout.AppSlotSize)
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid,
                $"App {app.Length} байт не помещается в OTA-слот (0x{FlashLayout.AppSlotSize:X} = {FlashLayout.AppSlotSize} байт).");
        }

        var merged = new byte[FlashLayout.AppOffset + app.Length];
        Array.Fill(merged, (byte)0xFF);
        Array.Copy(bootloader, 0, merged, FlashLayout.BootloaderOffset, bootloader.Length);
        Array.Copy(partitionTable, 0, merged, FlashLayout.PartitionTableOffset, partitionTable.Length);
        Array.Copy(app, 0, merged, FlashLayout.AppOffset, app.Length);

        string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
        string ShaSlice(int offset, int size) => Sha(merged.AsSpan(offset, size).ToArray());

        var manifest = new FirmwareManifest
        {
            SchemaVersion = 1,
            Product = product,
            Version = version,
            FwVersionNumber = fwVersionNumber,
            MinVersion = "0.3.0",
            Channel = "stable",
            ReleasedAt = (releasedAt ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
            Notes = notes ?? string.Empty,
            Size = merged.Length,
            Sha256 = Sha(merged),
            FullUrl = $"smartpc-full-{version}.bin",
            AppSize = app.Length,
            AppSha256 = Sha(app),
            AppUrl = $"smartpc-{version}.bin",
            Segments =
            {
                new ManifestSegment { Name = "bootloader", Offset = FlashLayout.BootloaderOffset, Size = bootloader.Length, Sha256 = ShaSlice(FlashLayout.BootloaderOffset, bootloader.Length) },
                new ManifestSegment { Name = "partition_table", Offset = FlashLayout.PartitionTableOffset, Size = partitionTable.Length, Sha256 = ShaSlice(FlashLayout.PartitionTableOffset, partitionTable.Length) },
                new ManifestSegment { Name = "app", Offset = FlashLayout.AppOffset, Size = app.Length, Sha256 = ShaSlice(FlashLayout.AppOffset, app.Length) },
            },
            Ota = new ManifestOta { Chunk = 120, Proto = 2, Capability = "ota=1", FirstOtaVersion = "0.3.0" },
            Write = new ManifestWrite { Mode = "segments", Preserve = new List<string> { "nvs", "phy_init", "otadata" }, FullRangeFlashWipesNvs = true },
            Flash = new ManifestFlash { Size = FlashLayout.FlashSize, Mode = "dio", Freq = "80m" },
            Nvs = new ManifestRegion { Included = false, Offset = FlashLayout.NvsOffset, Size = FlashLayout.NvsSize },
            PhyInit = new ManifestRegion { Included = false, Offset = FlashLayout.PhyInitOffset, Size = FlashLayout.PhyInitSize },
            OtaData = new ManifestRegion { Included = false, Offset = FlashLayout.OtaDataOffset, Size = FlashLayout.OtaDataSize },
        };

        var image = FirmwareImage.FromMerged(manifest, merged, requireOtaLayout);
        return (image, manifest, merged);
    }

    public static string SerializeManifest(FirmwareManifest manifest) =>
        JsonSerializer.Serialize(manifest, FirmwareImage.JsonOptions) + "\n";
}
