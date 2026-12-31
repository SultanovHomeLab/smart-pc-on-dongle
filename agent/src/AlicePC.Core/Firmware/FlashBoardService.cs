using AlicePC.Firmware.Image;
using AlicePC.Firmware.Ports;
using AlicePC.Firmware.Rom;

namespace AlicePC.Firmware;

public enum FlashMode
{
    /// <summary>Brand-new board (clean NVS): after flashing show the Matter pairing QR / code.</summary>
    NewBoard,
    /// <summary>Restore the current board through the bootloader: NVS/pairing are preserved, no QR needed.</summary>
    Recovery,
}

public enum FlashUiStage
{
    Preparing,
    Erasing,
    Writing,
    Verifying,
    Resetting,
    WaitingForBoard,
    CheckingVersion,
    Done,
    Failed,
    Cancelled,
}

/// <summary>Throttle-friendly progress snapshot for the wizard (Stage + optional percent/bytes/speed).</summary>
public sealed record FlashUiProgress(FlashUiStage Stage, int Percent, long BytesDone, long BytesTotal, double BytesPerSecond, string? Segment = null);

/// <summary>Timeout knobs of the post-flash phase (tests use short values).</summary>
public sealed class FlashBoardTimings
{
    public int WaitForDongleMs { get; set; } = 60_000;
    public int ProbeHelloMs { get; set; } = 15_000;
    public int PollMs { get; set; } = 250;
}

public sealed class FlashBoardResult
{
    public bool Ok { get; init; }
    public bool Cancelled { get; init; }
    public FlashMode Mode { get; init; }
    public string Version { get; init; } = string.Empty;

    /// <summary>Stable flasher error code (when the failure came from the flasher/transport/image).</summary>
    public FlasherErrorCode? ErrorCode { get; init; }
    public int? RomStatus { get; init; }
    /// <summary>Raw technical detail (log/"Details" box only).</summary>
    public string? Detail { get; init; }
    /// <summary>Which phase failed: prepare | flash | dongle | hello.</summary>
    public string? FailedStage { get; init; }
    public bool NoDongle { get; init; }
    public bool VersionMismatch { get; init; }
    public string? ActualFirmware { get; init; }

    public RomChipInfo? Chip { get; init; }
    public FlashResult? Flash { get; init; }
    public FwHelloResult? Hello { get; init; }
    public string? DonglePort { get; init; }
}

/// <summary>
/// v0.3.3: testable "flash a new board / restore my board" flow, independent of WinForms:
/// validate image (done by the caller/loader) → connect ROM → write exactly 3 segments (bootloader, partition
/// table, app; NVS/phy_init/otadata untouched, verified on the mock) → MD5 verify → RTS reset → wait for the
/// NEW 303A:82A0 dongle port → HELLO fw/ota check (direct probe, optional service-status fallback).
/// Cancel is honoured between write blocks; after the flash step cancellation is not observed anymore (the board
/// is already written and rebooting).
/// </summary>
public sealed class FlashBoardService
{
    private readonly IFlashEnvironment _env;
    private readonly FlashBoardTimings _timings;
    private readonly Action<string>? _log;
    private readonly Func<CancellationToken, Task<FwHelloResult?>>? _serviceHelloProbe;
    private readonly FlasherTimings? _flasherTimings;

    public FlashBoardService(
        IFlashEnvironment env,
        FlashBoardTimings? timings = null,
        Action<string>? log = null,
        Func<CancellationToken, Task<FwHelloResult?>>? serviceHelloProbe = null,
        FlasherTimings? flasherTimings = null)
    {
        _env = env;
        _timings = timings ?? new FlashBoardTimings();
        _log = log;
        _serviceHelloProbe = serviceHelloProbe;
        _flasherTimings = flasherTimings;
    }

    public Task<FlashBoardResult> RunAsync(FlashMode mode, FirmwareImage image, string romPort, Action<FlashUiProgress>? progress = null, CancellationToken ct = default)
    {
        return Task.Run(() => RunCoreAsync(mode, image, romPort, progress, ct), ct);
    }

    private async Task<FlashBoardResult> RunCoreAsync(FlashMode mode, FirmwareImage image, string romPort, Action<FlashUiProgress>? progress, CancellationToken ct)
    {
        var version = image.Version;
        var existingDongles = new HashSet<string>(
            _env.FindEspPorts().Where(p => p.IsDongle).Select(p => p.ComPort),
            StringComparer.OrdinalIgnoreCase);
        _log?.Invoke($"FLASH start mode={mode} port={romPort} version={version} size={image.MergedBytes.LongLength} existingDongles={(existingDongles.Count == 0 ? "-" : string.Join(",", existingDongles))}");
        progress?.Invoke(new FlashUiProgress(FlashUiStage.Preparing, -1, 0, image.Segments.Sum(s => (long)s.Data.Length), 0));

        FlashOutcome outcome;
        try
        {
            outcome = await FlasherAsync.FlashAsync(
                romPort,
                image,
                p => progress?.Invoke(MapProgress(p)),
                msg => _log?.Invoke("FLASH " + msg),
                ct,
                resetAfter: true,
                waitForDongleMs: 0,
                timings: _flasherTimings,
                transportFactory: _env.TransportFactory,
                resolvePort: _env.ResolveRomPort).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _log?.Invoke("FLASH cancelled by user (board may stay in bootloader mode; NVS/otadata untouched)");
            progress?.Invoke(new FlashUiProgress(FlashUiStage.Cancelled, -1, 0, 0, 0));
            return new FlashBoardResult { Ok = false, Cancelled = true, Mode = mode, Version = version, FailedStage = "flash", Detail = "cancelled by user" };
        }
        catch (FlasherException ex)
        {
            _log?.Invoke($"FLASH failed stage=flash code={ex.Code} romStatus={(ex.RomStatus.HasValue ? "0x" + ex.RomStatus.Value.ToString("X4") : "-")}: {ex.Message}");
            progress?.Invoke(new FlashUiProgress(FlashUiStage.Failed, -1, 0, 0, 0));
            return new FlashBoardResult
            {
                Ok = false,
                Mode = mode,
                Version = version,
                ErrorCode = ex.Code,
                RomStatus = ex.RomStatus,
                Detail = ex.Message,
                FailedStage = "flash",
            };
        }
        catch (Exception ex)
        {
            _log?.Invoke($"FLASH internal error: {ex.GetType().Name}: {ex.Message}");
            progress?.Invoke(new FlashUiProgress(FlashUiStage.Failed, -1, 0, 0, 0));
            return new FlashBoardResult { Ok = false, Mode = mode, Version = version, FailedStage = "flash", Detail = $"{ex.GetType().Name}: {ex.Message}", ErrorCode = FlasherErrorCode.Unknown };
        }

        _log?.Invoke($"FLASH written ok: {outcome.Result.BytesWritten} bytes, {outcome.Result.Duration.TotalSeconds:F1}s, {outcome.Result.BytesPerSecond / 1024:F1} KiB/s, mac={outcome.Chip.Mac}");

        // The transport's Name is an internal label (the mock ROM reports "mock-esp32s3"); the authoritative
        // port of the operation is the ROM port we opened. Normalize so results always carry the COM port shown
        // to the user (identical to the transport name for the real SerialByteTransport).
        if (!string.Equals(outcome.Chip.Port, romPort, StringComparison.OrdinalIgnoreCase))
        {
            outcome = new FlashOutcome
            {
                Chip = new RomChipInfo
                {
                    ChipName = outcome.Chip.ChipName,
                    ChipId = outcome.Chip.ChipId,
                    ApiVersion = outcome.Chip.ApiVersion,
                    Flags = outcome.Chip.Flags,
                    FlashCryptCount = outcome.Chip.FlashCryptCount,
                    Mac = outcome.Chip.Mac,
                    Port = romPort,
                },
                Result = outcome.Result,
                DongleComPort = outcome.DongleComPort,
            };
        }

        // From here on the board is written and rebooting: cancellation is no longer observed (a cancelled
        // "flash" after a successful write would be misleading). The UI disables Cancel on these stages.
        progress?.Invoke(new FlashUiProgress(FlashUiStage.Resetting, 100, outcome.Result.BytesWritten, outcome.Result.BytesWritten, outcome.Result.BytesPerSecond));
        progress?.Invoke(new FlashUiProgress(FlashUiStage.WaitingForBoard, -1, 0, 0, 0));

        EspPortInfo? dongle;
        try
        {
            dongle = _env.WaitForNewDongle(existingDongles, _timings.WaitForDongleMs, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"FLASH dongle wait error: {ex.GetType().Name}: {ex.Message}");
            dongle = null;
        }

        if (dongle == null)
        {
            _log?.Invoke($"FLASH post-reset: no new dongle port within {_timings.WaitForDongleMs} ms");
            progress?.Invoke(new FlashUiProgress(FlashUiStage.Failed, -1, 0, 0, 0));
            return new FlashBoardResult
            {
                Ok = false,
                Mode = mode,
                Version = version,
                Chip = outcome.Chip,
                Flash = outcome.Result,
                FailedStage = "dongle",
                NoDongle = true,
                Detail = $"no new 303A:82A0 dongle port within {_timings.WaitForDongleMs} ms after reset",
            };
        }

        _log?.Invoke($"FLASH post-reset: dongle port appeared: {dongle.ComPort}");
        progress?.Invoke(new FlashUiProgress(FlashUiStage.CheckingVersion, -1, 0, 0, 0));

        FwHelloResult? last = null;
        var deadline = Environment.TickCount64 + Math.Max(0, _timings.ProbeHelloMs);
        while (true)
        {
            FwHelloResult? hello = null;
            try
            {
                hello = await _env.ProbeHelloAsync(dongle.ComPort, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"FLASH direct HELLO probe failed: {ex.GetType().Name}: {ex.Message}");
            }

            if (hello == null && _serviceHelloProbe != null)
            {
                try
                {
                    hello = await _serviceHelloProbe(CancellationToken.None).ConfigureAwait(false);
                    if (hello != null)
                    {
                        _log?.Invoke($"FLASH service status: fw={hello.Firmware} ota={(hello.Ota ? 1 : 0)} port={hello.Port ?? "?"}");
                    }
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"FLASH service HELLO probe failed: {ex.GetType().Name}: {ex.Message}");
                }
            }

            // Review 0.3.3 (m1): a HELLO is only about the board we just flashed if it comes from the NEW dongle
            // port (or carries no port at all). The service fallback reports whatever dongle it is connected to,
            // e.g. the old COM16 that stayed connected while the new board appeared on COM17. A foreign-port
            // HELLO must not be accepted (it would give a false "Done" or a wrong version mismatch): ignore it and
            // keep probing directly / waiting until the deadline.
            if (hello != null && !HelloIsForDongle(hello, dongle.ComPort))
            {
                _log?.Invoke($"FLASH HELLO ignored: port={hello.Port ?? "?"} fromService={hello.FromService} does not match the new DonglePort={dongle.ComPort} (fw={hello.Firmware} ota={(hello.Ota ? 1 : 0)})");
                hello = null;
            }

            if (hello != null)
            {
                last = hello;
                if (string.Equals(hello.Firmware, version, StringComparison.Ordinal) && hello.Ota)
                {
                    _log?.Invoke($"FLASH hello ok: fw={hello.Firmware} ota=1 port={hello.Port ?? dongle.ComPort} fromService={hello.FromService}");
                    progress?.Invoke(new FlashUiProgress(FlashUiStage.Done, 100, outcome.Result.BytesWritten, outcome.Result.BytesWritten, outcome.Result.BytesPerSecond));
                    return new FlashBoardResult
                    {
                        Ok = true,
                        Mode = mode,
                        Version = version,
                        Chip = outcome.Chip,
                        Flash = outcome.Result,
                        Hello = hello,
                        DonglePort = dongle.ComPort,
                    };
                }
            }

            if (Environment.TickCount64 >= deadline)
            {
                break;
            }

            await Task.Delay(_timings.PollMs).ConfigureAwait(false);
        }

        progress?.Invoke(new FlashUiProgress(FlashUiStage.Failed, -1, 0, 0, 0));
        if (last != null)
        {
            _log?.Invoke($"FLASH hello mismatch: got fw={last.Firmware} ota={(last.Ota ? 1 : 0)}, expected fw={version} ota=1");
            return new FlashBoardResult
            {
                Ok = false,
                Mode = mode,
                Version = version,
                Chip = outcome.Chip,
                Flash = outcome.Result,
                Hello = last,
                DonglePort = dongle.ComPort,
                FailedStage = "hello",
                VersionMismatch = true,
                ActualFirmware = last.Firmware,
                Detail = $"dongle reports fw={last.Firmware} ota={(last.Ota ? 1 : 0)}, expected fw={version} ota=1",
            };
        }

        _log?.Invoke($"FLASH no HELLO within {_timings.ProbeHelloMs} ms after the dongle port appeared");
        return new FlashBoardResult
        {
            Ok = false,
            Mode = mode,
            Version = version,
            Chip = outcome.Chip,
            Flash = outcome.Result,
            DonglePort = dongle.ComPort,
            FailedStage = "hello",
            NoDongle = true,
            Detail = $"no HELLO from {dongle.ComPort} within {_timings.ProbeHelloMs} ms",
        };
    }

    /// <summary>
    /// Review 0.3.3 (m1): true when a HELLO belongs to the freshly flashed dongle port — no port reported (minimal /
    /// older probe) or the port equals the new dongle port. A HELLO from any other port (e.g. the agent service
    /// still sitting on the old dongle) is about a different device and must be ignored.
    /// </summary>
    private static bool HelloIsForDongle(FwHelloResult hello, string donglePort) =>
        string.IsNullOrEmpty(hello.Port) || string.Equals(hello.Port, donglePort, StringComparison.OrdinalIgnoreCase);

    private static FlashUiProgress MapProgress(FlashProgress p)
    {
        var stage = p.Stage switch
        {
            "erase" => FlashUiStage.Erasing,
            "write" => FlashUiStage.Writing,
            "verify" => FlashUiStage.Verifying,
            _ => FlashUiStage.Writing,
        };
        // Erase is one FLASH_BEGIN per segment without progress: mark percent as -1 (indeterminate).
        var percent = stage == FlashUiStage.Erasing ? -1 : p.Percent;
        return new FlashUiProgress(stage, percent, p.BytesDone, p.BytesTotal, p.BytesPerSecond, p.Segment);
    }
}
