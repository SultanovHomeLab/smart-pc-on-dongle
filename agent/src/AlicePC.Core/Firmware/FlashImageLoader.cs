using System.Text;
using System.Text.Json;
using AlicePC.Firmware.Image;
using AlicePC.Update;

namespace AlicePC.Firmware;

/// <summary>
/// v0.3.3: loads and validates a FULL board image for the "flash a new board" wizard BEFORE any port
/// is opened. Sources: the embedded current full image (0.7.0 from v0.7.0; 0.6.0/0.5.0/0.4.x before — see
/// <c>EmbeddedFirmware.BuiltInVersion</c>), a manifest source (same `update.source` as OTA: HTTPS URL or a
/// local release folder/manifest; a newer full image may be downloaded over HTTPS-only with the same limits as
/// the OTA updater), or a manually picked full `.bin` (manifest next to it, otherwise the embedded manifest is
/// used for validation). A bad/mismatched image is rejected without touching the board.
/// </summary>
public static class FlashImageLoader
{
    public static FirmwareImage LoadBuiltIn() => EmbeddedFirmware.LoadImage();

    /// <summary>Loads a local release directory (manifest + full image, or the three separate parts).</summary>
    public static FirmwareImage LoadFromDirectory(string directory) =>
        FirmwareImage.LoadFromRelease(directory);

    /// <summary>Loads a full `.bin` picked by the user; the manifest is looked up next to it, else the embedded one.</summary>
    public static FirmwareImage LoadFromFile(string filePath)
    {
        if (!File.Exists(filePath))
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, $"Файл не найден: {filePath}");
        }

        var bytes = File.ReadAllBytes(filePath);
        var dir = Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? ".";
        var manifestPath = Path.Combine(dir, EmbeddedFirmware.ManifestFileName);
        var manifestJson = File.Exists(manifestPath) ? File.ReadAllText(manifestPath) : EmbeddedFirmware.ManifestJson;
        return FirmwareImage.LoadFromBytes(manifestJson, bytes, requireOtaLayout: true, sourceName: filePath);
    }

    /// <summary>
    /// Loads the full image from an update source: an HTTPS URL of alicepc-manifest.json (the full image is
    /// resolved against the FINAL manifest URL after redirects and downloaded over HTTPS only, with a hard size
    /// limit and timeouts; a newer release than the built-in one is allowed), or a local release folder/manifest
    /// file/full .bin path.
    /// </summary>
    public static async Task<FirmwareImage> LoadFromSourceAsync(string source, string agentVersion, CancellationToken ct = default, Action<string>? log = null)
    {
        var trimmed = (source ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, "Источник обновления не указан (поле «Откуда брать обновления»).");
        }

        if (FirmwareUpdate.IsRemoteUrl(trimmed))
        {
            return await LoadFromHttpsAsync(trimmed, agentVersion, log, ct).ConfigureAwait(false);
        }

        if (Directory.Exists(trimmed))
        {
            return FirmwareImage.LoadFromRelease(trimmed);
        }

        if (File.Exists(trimmed))
        {
            if (trimmed.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                return FirmwareImage.LoadFromRelease(Path.GetDirectoryName(Path.GetFullPath(trimmed))!, Path.GetFileName(trimmed));
            }

            return LoadFromFile(trimmed);
        }

        throw new FlasherException(FlasherErrorCode.ImageInvalid, $"Источник не найден: {trimmed}");
    }

    private static async Task<FirmwareImage> LoadFromHttpsAsync(string manifestUrl, string agentVersion, Action<string>? log, CancellationToken ct)
    {
        if (!FirmwareUpdate.IsHttpsUrl(manifestUrl))
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, "Ссылка должна начинаться с https:// — незащищённое соединение не используется.");
        }

        var userAgent = "SmartPC/" + agentVersion;
        try
        {
            var fetched = await FirmwareHttp.GetBytesAsync(manifestUrl, FirmwareHttp.MaxManifestBytes, TimeSpan.FromSeconds(20), userAgent, ct).ConfigureAwait(false);
            var manifestJson = Encoding.UTF8.GetString(fetched.Bytes);
            FullManifest manifest;
            try
            {
                manifest = JsonSerializer.Deserialize<FullManifest>(manifestJson)
                           ?? throw new FlasherException(FlasherErrorCode.ImageInvalid, "Пустой манифест.");
            }
            catch (JsonException ex)
            {
                throw new FlasherException(FlasherErrorCode.ImageInvalid, $"Манифест повреждён: {ex.Message}", ex);
            }

            if (string.IsNullOrWhiteSpace(manifest.FullUrl))
            {
                throw new FlasherException(FlasherErrorCode.ImageInvalid, "В манифесте не указан полный образ (full_url).");
            }

            string fullUrl;
            if (FirmwareUpdate.IsRemoteUrl(manifest.FullUrl))
            {
                if (!FirmwareUpdate.IsHttpsUrl(manifest.FullUrl))
                {
                    throw new FlasherException(FlasherErrorCode.ImageInvalid, "Ссылка на полный образ должна начинаться с https://.");
                }

                fullUrl = manifest.FullUrl;
            }
            else
            {
                fullUrl = FirmwareUpdate.ResolveAppLocation(fetched.FinalUrl, manifest.FullUrl);
            }

            if (!FirmwareUpdate.IsHttpsUrl(fullUrl))
            {
                throw new FlasherException(FlasherErrorCode.ImageInvalid, "Ссылка на полный образ должна начинаться с https://.");
            }

            log?.Invoke($"FLASH image: manifest={fetched.FinalUrl} full={fullUrl}");
            var cap = Math.Min((long)FlashLayout.FlashSize, manifest.Size > 0 ? manifest.Size + 4096 : FlashLayout.FlashSize);
            using var buffer = new MemoryStream();
            await FirmwareHttp.DownloadAsync(fullUrl, buffer, cap, TimeSpan.FromSeconds(90), userAgent, ct).ConfigureAwait(false);
            return FirmwareImage.LoadFromBytes(manifestJson, buffer.ToArray(), requireOtaLayout: true, sourceName: fullUrl);
        }
        catch (HttpFetchException ex)
        {
            throw new FlasherException(FlasherErrorCode.ImageInvalid, $"Не удалось получить образ по ссылке: {ex.Message}", ex);
        }
    }

    /// <summary>Minimal manifest view needed to resolve/download the full image (the full validation is done by FirmwareImage).</summary>
    private sealed class FullManifest
    {
        [System.Text.Json.Serialization.JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
        [System.Text.Json.Serialization.JsonPropertyName("size")] public long Size { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("full_url")] public string? FullUrl { get; set; }
    }
}
