using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using AlicePC.Firmware.Image;

namespace AlicePC.Firmware;

/// <summary>
/// v0.3.3 ("Flash a new board"): the firmware image, manifest and Matter pairing QR embedded into
/// AlicePC.Core (and therefore into SmartPC.exe) as resources, so a brand-new board can be provisioned fully
/// offline. Built-in image = the current full release; for the 0.7.14 agent it is the Smart PC On Dongle 0.7.7
/// (release files smartpc-*; fwVersionNumber=77, so Yandex shows "77"), bootloader + partition table + app;
/// NVS/otadata are NOT included and are never
/// written by the flasher.
/// </summary>
public static class EmbeddedFirmware
{
    // Full 0.7.7 release embedded from releases/firmware-0.7.7 (smartpc-full-0.7.7.bin 1683952 B, smartpc-manifest.json
    // 2134 B, fwVersionNumber=77; notes: Пробуждение из гибернации: повтор WOL каждые ~10 с до подтверждения (HID/пробел — один раз). Кольцевой журнал событий донгла (последние 64) с выдачей агенту 0.7.14 по @A|JOURNAL и очисткой после ACK; доступен после сна/отсутствия связи. Прочие функции без изменений.).
    // v0.7.14: 0.7.7 = 0.7.6 + WOL is repeated every ~10 s during a hibernation wake until the PC confirms
    // (the first packet as before: WOL + HID/space once + EV|WAKE; the retries are WOL only: retry=1, try=N, no HID and
    // no EV|WAKE) + the dongle ring event journal (protocol v2 frames @A|JOURNAL|…; the journal is sent only to an
    // agent whose HELLO carried journal=1; the dongle HELLO now carries journal=1; EV|…, pairing, QR and OTA are
    // otherwise unchanged).
    // Full 0.7.6 release embedded from releases/firmware-0.7.6 (smartpc-full-0.7.6.bin 1678112 B, smartpc-manifest.json
    // 1931 B, fwVersionNumber=76; notes: Тестовые опции Matter отключены: test setup params, Test Event Trigger с ключом по умолчанию и тестовый серийный номер. Сопряжение, QR и функции ПК не менялись.).
    // v0.7.13: 0.7.6 = 0.7.5 + the Matter test options disabled (CONFIG_ENABLE_TEST_SETUP_PARAMS,
    // CONFIG_TEST_EVENT_TRIGGER_ENABLED, CONFIG_USE_TEST_SERIAL_NUMBER=""): the test setup parameters, the Test Event
    // Trigger with its default key and the test serial number are gone; the application code, the protocol, the
    // pairing QR and the PC functions are unchanged. The bootloader and the partition table are byte-identical to
    // 0.7.5; the app is 1547040 B, the full image 1678112 B. Pairing payload/code/QR unchanged.
    // 0.7.5 = 0.7.4 + the F2 fix: the wifi task stack +3072 B (6656->9728) and a thread-safe log hook (mutex, no shared buffer/memmove); CHIP stack 12288, USB stack 8192; RESET_REASON/HEAP_FREE_NOW reset= kept; coredump/watchpoint off, partition table as 0.7.4 (no coredump partition); test build 0.7.5-logfix2: 6/6 pairing cycles without a panic.
    // 0.7.4 and earlier changes included unchanged: SoftwareVersion report to the subscribed controller
    // (0.7.4: FW_REPORT attrs=SoftwareVersion); PAIR|OPEN/CLOSE in the CHIP task (0.7.3); Wi-Fi OTA robustness
    // (0.7.1/0.7.2); OTA over AUTH-TCP (0.7.0); @A|PAIR/@A|RESET + B1 (0.6.0); @A|SELECT/Home Lab branding/AUTH tag
    // (0.5.0). Pairing payload/code/QR unchanged.
    public const string BuiltInVersion = "0.7.7";
    public const string BuiltInFullFileName = "smartpc-full-0.7.7.bin";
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
