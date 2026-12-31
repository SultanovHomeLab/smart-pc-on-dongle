using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using AlicePC.Firmware.Image;

namespace AlicePC.Firmware;

/// <summary>
/// v0.3.3 ("Flash a new board"): the firmware image, manifest and Matter pairing QR embedded into
/// AlicePC.Core (and therefore into SmartPC.exe) as resources, so a brand-new board can be provisioned fully
/// offline. Built-in image = the current full release; for the 0.7.7 agent it is the Smart PC On Dongle 0.7.5
/// (release files smartpc-*; fwVersionNumber=75, so Yandex shows "75"), bootloader + partition table + app;
/// NVS/otadata are NOT included and are never
/// written by the flasher.
/// </summary>
public static class EmbeddedFirmware
{
    // Full 0.7.5 release embedded from releases/firmware-0.7.5 (smartpc-full-0.7.5.bin 1678432 B, smartpc-manifest.json
    // 1933 B, fwVersionNumber=75; notes: Исправлено: перезагрузка донгла при первом добавлении в Яндекс — стек задачи Wi-Fi при остановке/логировании и потокобезопасность лог-хука.). 0.7.5 = 0.7.4 + the F2 fix: the wifi task stack +3072 B (6656->9728) and a thread-safe log hook (mutex, no shared buffer/memmove); CHIP stack 12288, USB stack 8192; RESET_REASON/HEAP_FREE_NOW reset= kept; coredump/watchpoint off, partition table as 0.7.4 (no coredump partition); test build 0.7.5-logfix2: 6/6 pairing cycles without a panic.
    // 0.7.4 and earlier changes included unchanged: SoftwareVersion report to the subscribed controller
    // (0.7.4: FW_REPORT attrs=SoftwareVersion); PAIR|OPEN/CLOSE in the CHIP task (0.7.3); Wi-Fi OTA robustness
    // (0.7.1/0.7.2); OTA over AUTH-TCP (0.7.0); @A|PAIR/@A|RESET + B1 (0.6.0); @A|SELECT/Home Lab branding/AUTH tag
    // (0.5.0). Pairing payload/code/QR unchanged.
    public const string BuiltInVersion = "0.7.5";
    public const string BuiltInFullFileName = "smartpc-full-0.7.5.bin";
    public const string ManifestFileName = "smartpc-manifest.json";
    public const string QrResourceFileName = "pairing-qr.png";

    /// <summary>Matter pairing payload shown as QR and the manual setup code (fixed for the current firmware).</summary>
    /// <summary>v0.5.0: unique Matter setup parameters of the Smart PC On Dongle (Home Lab): discriminator
    /// 1443 (0x5A3), passcode 59371482; QR payload and manual code below. The old AlicePC test payload
    /// (MT:-24J042C00KA0648G00 / 34970112332) is not used anymore.</summary>
    public const string PairingPayload = "MT:-24J0S0.038Y617P910";
    public const string PairingCode = "12863436235";
    public const int PairingWindowMinutes = 15;

    private static readonly Lazy<byte[]> ManifestBytes = new(() => ReadResource(ManifestFileName));
    private static readonly Lazy<byte[]> FullImage = new(() => ReadResource(BuiltInFullFileName));
    private static readonly Lazy<byte[]> QrPng = new(() => ReadResource(QrResourceFileName));

    public static string ManifestJson => Encoding.UTF8.GetString(ManifestBytes.Value);

    public static byte[] FullImageBytes => (byte[])FullImage.Value.Clone();

    public static byte[] PairingQrPng => (byte[])QrPng.Value.Clone();

    public static string BuiltInFullSha256 => Convert.ToHexString(SHA256.HashData(FullImage.Value)).ToLowerInvariant();

    /// <summary>Loads and fully validates the built-in full image (size/SHA-256/segments/headers/partition table).</summary>
    public static FirmwareImage LoadImage() =>
        FirmwareImage.LoadFromBytes(ManifestJson, FullImage.Value, requireOtaLayout: true, sourceName: "built-in " + BuiltInVersion);

    private static byte[] ReadResource(string fileName)
    {
        var assembly = typeof(EmbeddedFirmware).Assembly;
        var name = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("." + fileName, StringComparison.OrdinalIgnoreCase));
        if (name == null)
        {
            throw new InvalidOperationException($"Embedded firmware resource is missing: {fileName}");
        }

        using var stream = assembly.GetManifestResourceStream(name)
                           ?? throw new InvalidOperationException($"Cannot open embedded firmware resource: {name}");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
