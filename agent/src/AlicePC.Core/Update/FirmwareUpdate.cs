using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AlicePC.Update;

/// <summary>
/// Release manifest schema v1 of the Smart PC On Dongle (smartpc-manifest.json since v0.5.0; alicepc-manifest.json
/// for 0.4.x and older; see docs/protocol.md §11.3 and releases/firmware-&lt;ver&gt;/smartpc-manifest.json).
/// For OTA the updater uses: version, minVersion, notes,
/// app_size, app_sha256, app_url, ota.chunk. size/sha256/full_url/segments describe the full image (flasher), not OTA.
/// </summary>
public sealed class FirmwareManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string Version { get; set; } = string.Empty;
    public string MinVersion { get; set; } = string.Empty;
    public string? Channel { get; set; }
    public string? Notes { get; set; }
    public string? ReleasedAt { get; set; }
    public long AppSize { get; set; }
    public string AppSha256 { get; set; } = string.Empty;
    public string AppUrl { get; set; } = string.Empty;
    public int OtaChunk { get; set; } = 128;
    /// <summary>Optional pipeline window from ota.window (1..16); 1/absent = stop-and-wait.</summary>
    public int OtaWindow { get; set; } = 1;
    public int? FwVersionNumber { get; set; }
}

public static class FirmwareUpdate
{
    /// <summary>v0.5.0: firmware release files are smartpc-* (was alicepc-* / alice_matter_*). The old
    /// manifest name is still accepted when a local release directory of an older firmware is selected.</summary>
    public const string ManifestFileName = "smartpc-manifest.json";
    public const string LegacyManifestFileName = "alicepc-manifest.json";
    public const int MaxVersionLength = 23;
    public const int MaxSourceLength = 500;
    public const int MinAppSize = 0x10000;
    public const int MaxAppSize = 0x1E0000;

    /// <summary>v0.3.2 (review 0.3.1 M2): x.y.z plus an optional SemVer pre-release/build suffix
    /// (e.g. 0.3.2-test-ui, 0.3.3+build.5). Ordering still uses the numeric x.y.z core only — the suffix is
    /// ignored by FirmwareVersions.Compare, so 0.3.2 and 0.3.2-test-ui compare equal (a final 0.3.2 is not
    /// "newer" than 0.3.2-test-ui — plan the final release as 0.3.3 or use otaForce).</summary>
    private static readonly Regex VersionRegex = new(@"^[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant);
    private static readonly Regex ShaRegex = new("^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant);

    public static bool IsValidVersion(string? version) =>
        !string.IsNullOrEmpty(version) && version.Length <= MaxVersionLength && VersionRegex.IsMatch(version);

    public static bool IsValidSource(string? source)
    {
        if (source == null || source.Length > MaxSourceLength)
        {
            return false;
        }

        foreach (var ch in source)
        {
            if (ch < 0x20 || ch == 0x7F)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>True for any http(s) URL (remote source). Plain http:// is recognised so it can be rejected explicitly
    /// (v0.3.1, review 0.3.0 m1: remote sources must use HTTPS; see FirmwareHttp).</summary>
    public static bool IsRemoteUrl(string? value) =>
        !string.IsNullOrEmpty(value) && (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    /// <summary>True only for https:// URLs. Remote manifests/images are fetched over HTTPS only.</summary>
    public static bool IsHttpsUrl(string? value) =>
        !string.IsNullOrEmpty(value) && value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static readonly Regex TechnicalNotesRegex = new(
        @"(?i)(?:\b(?:chunk|window|ready|ack|nak|rx|tx|queue|slot|sha-?256|sha256|proto|cjson|nvs|spiffs|partitions?|bootloader|led|gpio|ota|mock|descriptor|uart|usb|cdc|hid|esp-idf|esp32|sdkconfig|rollback|url|json|flashing|flasher|erase|ms)\b|[=<>])",
        RegexOptions.CultureInvariant);

    /// <summary>v0.3.1 (review 0.3.0 N4): release notes from the manifest are free-form and may contain technical
    /// internals (chunk/window/LED/RX/TX/...). The Update tab shows only human-readable lines; lines with technical
    /// tokens are dropped. Returns null when nothing readable remains (e.g. the technical 0.3.1 notes).</summary>
    public static string? HumanNotes(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes))
        {
            return null;
        }

        var lines = new List<string>();
        foreach (var raw in notes.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || TechnicalNotesRegex.IsMatch(line))
            {
                continue;
            }

            if (line.Length > 240)
            {
                line = line[..240].TrimEnd() + "…";
            }

            lines.Add(line);
            if (lines.Count >= 5)
            {
                break;
            }
        }

        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    /// <summary>Source in config/UI: an https URL of smartpc-manifest.json, a local manifest file or a release directory.</summary>
    public static string ResolveManifestLocation(string source)
    {
        var trimmed = (source ?? string.Empty).Trim();
        if (IsRemoteUrl(trimmed))
        {
            return trimmed;
        }

        if (Directory.Exists(trimmed))
        {
            // Older local release folders (0.4.x and before) only have alicepc-manifest.json: keep them usable.
            if (!File.Exists(Path.Combine(trimmed, ManifestFileName)) &&
                File.Exists(Path.Combine(trimmed, LegacyManifestFileName)))
            {
                return Path.GetFullPath(Path.Combine(trimmed, LegacyManifestFileName));
            }

            return Path.GetFullPath(Path.Combine(trimmed, ManifestFileName));
        }

        return Path.GetFullPath(trimmed);
    }

    /// <summary>Relative app_url is resolved against the manifest directory (local) or manifest URL (https).</summary>
    public static string ResolveAppLocation(string manifestLocation, string appUrl)
    {
        if (IsRemoteUrl(appUrl))
        {
            return appUrl;
        }

        if (IsRemoteUrl(manifestLocation))
        {
            return new Uri(new Uri(manifestLocation), appUrl).ToString();
        }

        var dir = Directory.Exists(manifestLocation)
            ? manifestLocation
            : Path.GetDirectoryName(Path.GetFullPath(manifestLocation)) ?? ".";
        return Path.GetFullPath(Path.Combine(dir, appUrl));
    }

    public static FirmwareManifest? TryParse(string json, out string error)
    {
        error = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "manifest is not a JSON object";
                return null;
            }

            var schema = root.TryGetProperty("schemaVersion", out var schemaEl) && schemaEl.TryGetInt32(out var s) ? s : 0;
            if (schema != 1)
            {
                error = $"unsupported manifest schemaVersion={schema}";
                return null;
            }

            var manifest = new FirmwareManifest
            {
                SchemaVersion = schema,
                Version = GetString(root, "version"),
                MinVersion = GetString(root, "minVersion"),
                Channel = GetNullableString(root, "channel"),
                Notes = GetNullableString(root, "notes"),
                ReleasedAt = GetNullableString(root, "releasedAt"),
                AppSize = root.TryGetProperty("app_size", out var sizeEl) && sizeEl.TryGetInt64(out var size) ? size : 0,
                AppSha256 = GetString(root, "app_sha256"),
                AppUrl = GetString(root, "app_url"),
                OtaChunk = 128,
                OtaWindow = 1,
                FwVersionNumber = root.TryGetProperty("fwVersionNumber", out var fwNum) && fwNum.TryGetInt32(out var n) ? n : null,
            };

            if (root.TryGetProperty("ota", out var otaEl) && otaEl.ValueKind == JsonValueKind.Object &&
                otaEl.TryGetProperty("chunk", out var chunkEl) && chunkEl.TryGetInt32(out var chunk))
            {
                manifest.OtaChunk = chunk;
            }

            if (root.TryGetProperty("ota", out var otaWinEl) && otaWinEl.ValueKind == JsonValueKind.Object &&
                otaWinEl.TryGetProperty("window", out var winEl) && winEl.TryGetInt32(out var window))
            {
                manifest.OtaWindow = window;
            }

            if (!IsValidVersion(manifest.Version))
            {
                error = "invalid or missing version";
                return null;
            }

            if (manifest.MinVersion.Length > 0 && !IsValidVersion(manifest.MinVersion))
            {
                error = "invalid minVersion";
                return null;
            }

            if (manifest.AppSize < MinAppSize || manifest.AppSize > MaxAppSize)
            {
                error = $"app_size {manifest.AppSize} is out of range {MinAppSize}..{MaxAppSize}";
                return null;
            }

            if (!ShaRegex.IsMatch(manifest.AppSha256))
            {
                error = "invalid or missing app_sha256";
                return null;
            }

            if (manifest.AppUrl.Length == 0 || manifest.AppUrl.Length > 300 || manifest.AppUrl.Any(ch => ch < 0x20 || ch == 0x7F))
            {
                error = "invalid or missing app_url";
                return null;
            }

            // v0.3.1 (review 0.3.0 m1): a remote image URL must be HTTPS. Plain http:// (or any other absolute
            // scheme) is rejected; a relative app_url is resolved against the (HTTPS or local) manifest.
            if (manifest.AppUrl.Contains("://", StringComparison.Ordinal) && !IsHttpsUrl(manifest.AppUrl))
            {
                error = "app_url must use https://";
                return null;
            }

            if (manifest.OtaChunk < 1 || manifest.OtaChunk > 128)
            {
                error = $"ota.chunk {manifest.OtaChunk} is out of range 1..128";
                return null;
            }

            if (manifest.OtaWindow < 1 || manifest.OtaWindow > 16)
            {
                error = $"ota.window {manifest.OtaWindow} is out of range 1..16";
                return null;
            }

            manifest.AppSha256 = manifest.AppSha256.ToLowerInvariant();
            return manifest;
        }
        catch (JsonException ex)
        {
            error = $"invalid JSON: {ex.Message}";
            return null;
        }
    }

    private static string GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? string.Empty : string.Empty;

    private static string? GetNullableString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = el.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}

/// <summary>Semantic comparison of x.y.z firmware/agent versions (numeric parts; suffix not used by PROJECT_VER).</summary>
public static class FirmwareVersions
{
    public static bool TryParse(string? value, out int major, out int minor, out int patch)
    {
        major = minor = patch = 0;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        var match = Regex.Match(value.Trim(), @"^(\d+)\.(\d+)\.(\d+)", RegexOptions.CultureInvariant);
        return match.Success
            && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out major)
            && int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out minor)
            && int.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out patch);
    }

    public static int Compare(string? a, string? b)
    {
        var aOk = TryParse(a, out var aMajor, out var aMinor, out var aPatch);
        var bOk = TryParse(b, out var bMajor, out var bMinor, out var bPatch);
        if (!aOk || !bOk)
        {
            return aOk == bOk ? 0 : aOk ? 1 : -1;
        }

        var byMajor = aMajor.CompareTo(bMajor);
        if (byMajor != 0)
        {
            return byMajor;
        }

        var byMinor = aMinor.CompareTo(bMinor);
        return byMinor != 0 ? byMinor : aPatch.CompareTo(bPatch);
    }

    public static bool IsNewer(string? candidate, string? current) => Compare(candidate, current) > 0;
}

/// <summary>
/// Reads the esp_app_desc_t embedded at offset 0x20 of an ESP-IDF app image (24-byte image header + 8-byte first
/// segment header; the first segment is the app descriptor). Used to verify that a picked .bin really is the
/// Smart PC On Dongle firmware and to learn its version for OTA BEGIN. The ESP-IDF project name of the 0.4.x
/// firmware is "alice_matter"; 0.5.0 keeps it (or may use "smartpc"), so both are accepted.
/// </summary>
public static class EspAppImage
{
    public const int AppDescOffset = 0x20;
    public const uint AppDescMagic = 0xABCD5432;
    public const string ProjectName = "alice_matter";

    /// <summary>Accepted ESP-IDF project_name values in esp_app_desc: "alice_matter" (0.4.x and the 0.5.0 project)
    /// and "smartpc"/"smart_pc" (in case the 0.5.0 firmware renames its project). Anything else is rejected.</summary>
    public static bool IsSupportedProject(string? project) =>
        string.Equals(project, "alice_matter", StringComparison.Ordinal) ||
        string.Equals(project, "smartpc", StringComparison.Ordinal) ||
        string.Equals(project, "smart_pc", StringComparison.Ordinal);

    public static bool TryReadInfo(ReadOnlySpan<byte> data, out string version, out string project)
    {
        version = string.Empty;
        project = string.Empty;
        if (data.Length < AppDescOffset + 16 + 32 + 32)
        {
            return false;
        }

        var magic = (uint)(data[AppDescOffset] | (data[AppDescOffset + 1] << 8) | (data[AppDescOffset + 2] << 16) | (data[AppDescOffset + 3] << 24));
        if (magic != AppDescMagic)
        {
            return false;
        }

        version = ReadCString(data.Slice(AppDescOffset + 16, 32));
        project = ReadCString(data.Slice(AppDescOffset + 16 + 32, 32));
        return version.Length > 0 && project.Length > 0;
    }

    public static string Sha256Hex(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static string Sha256File(string path) => Sha256Hex(File.ReadAllBytes(path));

    private static string ReadCString(ReadOnlySpan<byte> bytes)
    {
        var end = 0;
        while (end < bytes.Length && bytes[end] != 0)
        {
            end++;
        }

        return Encoding.ASCII.GetString(bytes[..end]);
    }
}
