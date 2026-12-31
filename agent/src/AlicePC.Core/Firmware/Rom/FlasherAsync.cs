using AlicePC.Firmware.Image;
using AlicePC.Firmware.Ports;

namespace AlicePC.Firmware.Rom;

/// <summary>Result of a full "flash + reset (+ optional wait for the dongle port)" operation.</summary>
public sealed class FlashOutcome
{
    /// <summary>Chip that was flashed (ESP32-S3, chip_id=9, MAC).</summary>
    public required RomChipInfo Chip { get; init; }

    /// <summary>Write/verify timings and MD5 values returned by the ROM.</summary>
    public required FlashResult Result { get; init; }

    /// <summary>COM port of the 303A:82A0 dongle that appeared after the reset, if waitForDongleMs &gt; 0 and it appeared.</summary>
    public string? DongleComPort { get; init; }

    public bool DongleAppeared => !string.IsNullOrEmpty(DongleComPort);
    public string RomPort => Chip.Port;
}

/// <summary>
/// Async entry point for the agent UI/service. All methods are thin Task.Run wrappers around the synchronous
/// <see cref="Esp32S3RomFlasher"/>: safe to call from the tray/UI thread; progress/log callbacks arrive on the
/// worker thread (marshal to the UI with <c>Control.BeginInvoke</c> or pass <c>new Progress&lt;FlashProgress&gt;(...).Report</c>).
///
/// Contract:
///  • success  → result object (FlashOutcome / RomChipInfo / dictionary);
///  • bad image / bad port / flash error → <see cref="FlasherException"/> with stable <see cref="FlasherErrorCode"/>
///    (and <see cref="FlasherException.RomStatus"/> where the ROM returned a status code);
///  • cancellation → standard <see cref="OperationCanceledException"/> (checked between FLASH_DATA blocks and
///    while waiting for a response). The port is always closed on exit (success, error or cancel).
///
/// Failure semantics: after an error/cancel the board may be left in ROM download mode with a partially written
/// region; NVS/otadata are never touched. Simply call the same method again (the ROM port stays available, or the
/// user presses BOOT+RESET / reconnects a blank board). Flashing is idempotent (all three segments are rewritten).
/// </summary>
public static class FlasherAsync
{
    private static Func<string, IByteTransport> TransportFactory(Func<string, IByteTransport>? factory) =>
        factory ?? (static port => new SerialByteTransport(port));

    /// <summary>Read-only identification of the ROM port: SYNC → GET_SECURITY_INFO → MAC → watchdogs → clear force-download.</summary>
    public static Task<RomChipInfo> InfoAsync(string port, Action<string>? log = null, CancellationToken ct = default,
        FlasherTimings? timings = null, Func<string, IByteTransport>? transportFactory = null,
        Func<string, string?>? resolvePort = null)
    {
        return Task.Run(() =>
        {
            using var transport = TransportFactory(transportFactory)(port);
            using var flasher = new Esp32S3RomFlasher(transport, log, timings, resolvePort ?? DefaultPortResolver(transportFactory));
            return flasher.Connect(ct: ct);
        }, ct);
    }

    /// <summary>Flashes a validated image: Connect → 3 segments (erase+write) → MD5 verify → optional RTS/EN reset → optional wait for 303A:82A0.</summary>
    public static Task<FlashOutcome> FlashAsync(string port, FirmwareImage image, Action<FlashProgress>? progress = null,
        Action<string>? log = null, CancellationToken ct = default, bool resetAfter = true, int waitForDongleMs = 0,
        FlasherTimings? timings = null, Func<string, IByteTransport>? transportFactory = null,
        Func<string, string?>? resolvePort = null)
    {
        return Task.Run(() => FlashCore(port, image, progress, log, ct, resetAfter, waitForDongleMs, timings, transportFactory, resolvePort), ct);
    }

    /// <summary>Loads <c>alicepc-manifest.json</c> + full image from a release directory, validates them, then flashes.</summary>
    public static Task<FlashOutcome> FlashReleaseAsync(string port, string releaseDir, Action<FlashProgress>? progress = null,
        Action<string>? log = null, CancellationToken ct = default, bool resetAfter = true, int waitForDongleMs = 0,
        bool requireOtaLayout = true, FlasherTimings? timings = null, Func<string, IByteTransport>? transportFactory = null,
        Func<string, string?>? resolvePort = null)
    {
        return Task.Run(() =>
        {
            var image = FirmwareImage.LoadFromRelease(releaseDir, requireOtaLayout: requireOtaLayout);
            return FlashCore(port, image, progress, log, ct, resetAfter, waitForDongleMs, timings, transportFactory, resolvePort);
        }, ct);
    }

    /// <summary>Flashes the image embedded in the agent (manifest JSON + full image bytes as resources) — no files on disk needed.</summary>
    public static Task<FlashOutcome> FlashBytesAsync(string port, string manifestJson, byte[] fullImage,
        Action<FlashProgress>? progress = null, Action<string>? log = null, CancellationToken ct = default,
        bool resetAfter = true, int waitForDongleMs = 0, bool requireOtaLayout = true,
        FlasherTimings? timings = null, Func<string, IByteTransport>? transportFactory = null,
        Func<string, string?>? resolvePort = null)
    {
        return Task.Run(() =>
        {
            var image = FirmwareImage.LoadFromBytes(manifestJson, fullImage, requireOtaLayout, "embedded");
            return FlashCore(port, image, progress, log, ct, resetAfter, waitForDongleMs, timings, transportFactory, resolvePort);
        }, ct);
    }

    /// <summary>Non-destructive check: compares the current flash contents with the image by ROM MD5 (no writes).</summary>
    public static Task<IReadOnlyDictionary<string, string>> VerifyOnlyAsync(string port, FirmwareImage image,
        Action<string>? log = null, CancellationToken ct = default, FlasherTimings? timings = null,
        Func<string, IByteTransport>? transportFactory = null, Func<string, string?>? resolvePort = null)
    {
        return Task.Run(() =>
        {
            using var transport = TransportFactory(transportFactory)(port);
            using var flasher = new Esp32S3RomFlasher(transport, log, timings, resolvePort ?? DefaultPortResolver(transportFactory));
            flasher.Connect(ct: ct);
            flasher.PrepareFlash(ct);
            return flasher.VerifyOnly(image, ct);
        }, ct);
    }

    /// <summary>Polls Windows PnP until a 303A:82A0 (TinyUSB CDC) port appears; returns its COM name or null on timeout.</summary>
    public static Task<string?> WaitForDongleAsync(int timeoutMs, CancellationToken ct = default)
    {
        return Task.Run(() => EspPortLocator.WaitForDongle(timeoutMs, ct: ct)?.ComPort, ct);
    }

    /// <summary>
    /// Best-effort HELLO over the dongle CDC port (303A:82A0): sends <c>@A|HELLO|agent=&lt;ver&gt;</c> and returns the
    /// first <c>@A|HELLO|...</c> line. Returns null if the port is busy (e.g. the installed service holds it) or
    /// nothing arrives. Prefer the service status when the agent service is running; this is a fallback.
    /// </summary>
    public static Task<string?> ReadHelloAsync(string port, int timeoutMs = 5000, string agentVersion = "agent", CancellationToken ct = default)
    {
        return Task.Run(() => DongleHello.TryRead(port, timeoutMs, agentVersion, ct), ct);
    }

    private static FlashOutcome FlashCore(string port, FirmwareImage image, Action<FlashProgress>? progress, Action<string>? log,
        CancellationToken ct, bool resetAfter, int waitForDongleMs, FlasherTimings? timings, Func<string, IByteTransport>? transportFactory,
        Func<string, string?>? resolvePort = null)
    {
        using var transport = TransportFactory(transportFactory)(port);
        using var flasher = new Esp32S3RomFlasher(transport, log, timings, resolvePort ?? DefaultPortResolver(transportFactory));
        var chip = flasher.Connect(ct: ct);
        var result = flasher.Flash(image, progress, ct);
        if (resetAfter)
        {
            flasher.Reset();
        }

        string? dongleCom = null;
        if (resetAfter && waitForDongleMs > 0)
        {
            EspPortLocator.WaitForPortGone(port, 5000, ct: ct);
            dongleCom = EspPortLocator.WaitForDongle(waitForDongleMs, ct: ct)?.ComPort;
        }

        return new FlashOutcome { Chip = chip, Result = result, DongleComPort = dongleCom };
    }

    /// <summary>
    /// v0.5.1: the production serial transport (no custom factory) resolves the ROM port by VID/PID after
    /// an auto-reset; a custom/mock transport keeps the same transport/port unless the caller passes a resolver.
    /// </summary>
    private static Func<string, string?>? DefaultPortResolver(Func<string, IByteTransport>? transportFactory) =>
        transportFactory == null ? static port => EspPortLocator.ResolveRomPortAfterReset(port) : null;
}
