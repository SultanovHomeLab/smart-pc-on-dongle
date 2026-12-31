using System.Diagnostics;
using System.Security.Cryptography;
using AlicePC.Firmware.Image;

namespace AlicePC.Firmware.Rom;

/// <summary>
/// High-level ESP32-S3 native flasher: connect (SYNC + identity + watchdogs off), program the
/// three safe segments (bootloader / partition table / app), verify each by ROM MD5, reboot.
/// No flasher stub, no esptool, no Python.
/// </summary>
public sealed class Esp32S3RomFlasher : IDisposable
{
    public const uint Esp32S3ChipId = 9;
    public const uint FlashSizeBytes = FlashLayout.FlashSize;

    private readonly EspRomClient _client;
    private readonly IByteTransport _transport;
    private readonly FlasherTimings _timings;
    private readonly Func<string, string?>? _resolvePort;
    private readonly Action<string>? _log;
    private RomChipInfo? _chip;

    /// <param name="resolvePort">v0.5.1/v0.5.2: optional port resolver used by the auto-catch —
    /// receives the current COM name and returns the ROM port to use (the same COM if still present as 303A:1001,
    /// or the chip's new COM after re-enumeration), or null while no unique ROM port is present. Null delegate =
    /// keep the same transport/port (mock or fixed port).</param>
    public Esp32S3RomFlasher(IByteTransport transport, Action<string>? log = null, FlasherTimings? timings = null,
        Func<string, string?>? resolvePort = null)
    {
        _log = log;
        _transport = transport;
        _timings = timings ?? new FlasherTimings();
        _resolvePort = resolvePort;
        _client = new EspRomClient(transport, log, timings);
    }

    public string PortName => _client.PortName;
    public RomChipInfo? Chip => _chip;
    public bool StubDetected => _client.StubDetected;

    /// <summary>
    /// Opens the ROM port, synchronizes, verifies ESP32-S3, rejects protected/unsupported chips,
    /// reads the MAC and disables the watchdogs. Safe: read-only except watchdog registers.
    /// </summary>
    public RomChipInfo Connect(bool clearForceDownloadBoot = true, CancellationToken ct = default)
    {
        OpenAndSyncWithAutoReset(ct);
        if (_client.StubDetected)
        {
            throw new FlasherException(FlasherErrorCode.StubDetected,
                "На плате работает flasher stub (остался от другой программы). Нажмите RESET на плате (или передёрните питание) и повторите: этот флешер работает только с ROM-загрузчиком.");
        }

        var security = _client.ReadSecurityInfo(ct);
        if (security.ChipId != Esp32S3ChipId)
        {
            throw new FlasherException(FlasherErrorCode.WrongChip,
            $"Обнаружен чип с id={security.ChipId}, а не ESP32-S3 (id=9). Прошивка Smart PC On Dongle предназначена только для ESP32-S3 Super Mini.");
        }
        if (security.SecureDownloadEnabled || security.SecureBootEnabled || security.FlashEncryptionEnabled)
        {
            throw new FlasherException(FlasherErrorCode.SecurityUnsupported,
                $"На плате включены средства защиты (flags=0x{security.Flags:X8}, flash_crypt_cnt=0x{security.FlashCryptCount:X2}); " +
            "прошивка Smart PC On Dongle без подписи/шифрования такую плату прошить нельзя. Используйте обычную плату (не Secure Boot / шифрование flash).");
        }

        var mac = _client.ReadMacAddress(ct);
        if (clearForceDownloadBoot)
        {
            _client.ClearForceDownloadBoot(ct);
        }
        _client.DisableWatchdogs(ct);

        _chip = new RomChipInfo
        {
            ChipName = "ESP32-S3",
            ChipId = security.ChipId,
            ApiVersion = security.ApiVersion,
            Flags = security.Flags,
            FlashCryptCount = security.FlashCryptCount,
            Mac = string.Join(':', mac.Select(b => b.ToString("X2"))),
            Port = PortName,
        };
        _log?.Invoke($"Connected: {_chip.ChipName} (chip_id={_chip.ChipId}, api={_chip.ApiVersion}) MAC {_chip.Mac} on {_chip.Port}");
        return _chip;
    }

    /// <summary>
    /// v0.5.1, rebuilt in v0.5.2: opens the port and SYNCs. A board that is stable in ROM
    /// (BOOT+RESET) connects on the first attempt without any reset, exactly as before. A blank ESP32-S3 that
    /// cycles in a boot loop does not answer SYNC (the SYNC write usually fails with TransportLost because the
    /// chip resets and the USB port disappears — the handle is then dead). The auto-catch then:
    ///   1) closes the possibly dead handle (a DTR/RTS pulse on a dead handle never reaches the chip — defect of
    ///      0.5.1);
    ///   2) waits for the ROM port by PnP/VID-PID (the same COM or a new one after re-enumeration; never a
    ///      hard-coded COM), opens the live port and IMMEDIATELY runs the exact esptool 5.7.0
    ///      <c>usb_jtag_bootloader_reset</c> pulse on it (see <see cref="UsbJtagResetSequence"/>);
    ///   3) if the device vanishes while the pulse is being sent (line write throws TransportLost), closes,
    ///      waits for the port, reopens and repeats the pulse from the start — up to
    ///      <see cref="FlasherTimings.ResetPulseAttempts"/> times per cycle (esptool ResetStrategy);
    ///   4) after a successful pulse closes the port, lets the chip re-enumerate in download mode, waits for the
    ///      port (settle + enumeration), reopens it and retries SYNC.
    /// Bounded by <see cref="FlasherTimings.AutoResetAttempts"/> (pulses in total) and
    /// <see cref="FlasherTimings.AutoResetWindowMs"/> (~20 s). When the auto-catch is exhausted the connect phase
    /// reports <see cref="FlasherErrorCode.SyncFailed"/> (UI: "board not found / BOOT+RESET" hint) — never the
    /// write-interrupted text — and nothing was erased or written.
    /// </summary>
    private void OpenAndSyncWithAutoReset(CancellationToken ct)
    {
        var maxPulses = Math.Max(0, _timings.AutoResetAttempts);
        var pulseAttemptsPerCycle = Math.Clamp(_timings.ResetPulseAttempts, 1, 10);
        var deadline = Environment.TickCount64 + Math.Max(0, _timings.AutoResetWindowMs);
        var pulses = 0;
        var syncRounds = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            syncRounds++;
            try
            {
                _client.Open();
                _client.Sync(ct: ct);
                if (pulses > 0)
                {
                    _log?.Invoke($"ROM auto-reset: download mode caught after {pulses} reset(s); SYNC ok (attempt {syncRounds})");
                }

                return;
            }
            catch (FlasherException ex) when (IsAutoResetRecoverable(ex))
            {
                if (pulses >= maxPulses || Environment.TickCount64 >= deadline)
                {
                    WriteCatchFailedLog(ex, pulses, maxPulses);
                    throw CatchExhausted(ex, pulses);
                }

                // Always close the (possibly dead) handle first and reopen a fresh one for the pulse:
                // a DTR/RTS pulse only works on a live port opened inside the ROM window.
                CloseQuietly();
                _log?.Invoke($"ROM auto-reset {pulses + 1}/{maxPulses}: {ex.Code} — {FirstLine(ex.Message)}; closing the port, waiting for the ROM port (by VID/PID) and pulsing DTR/RTS on the live port");

                var pulsed = false;
                FlasherException? lastPulseError = null;
                for (var cycleAttempt = 0; cycleAttempt < pulseAttemptsPerCycle && pulses < maxPulses; cycleAttempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Environment.TickCount64 >= deadline)
                    {
                        break;
                    }

                    var waitDeadline = Math.Min(deadline, Environment.TickCount64 + Math.Max(50, _timings.ResetEnumerationTimeoutMs));
                    if (!WaitForPortAndOpen(waitDeadline, ct, "pulse"))
                    {
                        _log?.Invoke($"ROM auto-reset {pulses + 1}/{maxPulses}: the ROM port did not appear for the DTR/RTS pulse");
                        break;
                    }

                    pulses++;
                    try
                    {
                        // v0.5.2: the pulse goes to the LIVE, just-opened port (esptool usb_jtag_bootloader_reset).
                        _transport.EnterDownloadMode();
                        pulsed = true;
                        _log?.Invoke($"ROM auto-reset {pulses}/{maxPulses}: DTR/RTS pulse sent on the live port {_client.PortName} (esptool usb_jtag_bootloader_reset)");
                        break;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (FlasherException pulseEx) when (IsAutoResetRecoverable(pulseEx))
                    {
                        // The device vanished while the pulse was being sent (the boot-loop port can disappear at
                        // any moment): close, wait for the port, reopen and repeat the pulse from the start.
                        lastPulseError = pulseEx;
                        CloseQuietly();
                        _log?.Invoke($"ROM auto-reset {pulses}/{maxPulses}: the port vanished during the DTR/RTS pulse ({pulseEx.Code}); reopening and repeating the pulse");
                    }
                }

                if (!pulsed)
                {
                    if (lastPulseError != null && (pulses >= maxPulses || Environment.TickCount64 >= deadline))
                    {
                        WriteCatchFailedLog(lastPulseError, pulses, maxPulses);
                        throw CatchExhausted(lastPulseError, pulses);
                    }

                    if (pulses >= maxPulses || Environment.TickCount64 >= deadline)
                    {
                        WriteCatchFailedLog(ex, pulses, maxPulses);
                        throw CatchExhausted(ex, pulses);
                    }

                    CloseQuietly();
                    continue; // budget/window left: the outer loop opens/syncs again and the next cycle tries a pulse
                }

                // The pulse was accepted on a live port: the chip resets into download mode and re-enumerates.
                CloseQuietly();
                var settle = Math.Clamp(_timings.ResetSettleMs, 0, 2000);
                if (settle > 0)
                {
                    SleepCancellable(settle, ct);
                }

                var reopenDeadline = Math.Min(deadline, Environment.TickCount64 + Math.Max(50, _timings.ResetEnumerationTimeoutMs));
                if (!WaitForPortAndOpen(reopenDeadline, ct, "reopen"))
                {
                    _log?.Invoke($"ROM auto-reset {pulses}/{maxPulses}: the ROM port did not come back after the pulse; retrying SYNC when it appears");
                }
            }
        }
    }

    private static bool IsAutoResetRecoverable(FlasherException ex) =>
        ex.Code is FlasherErrorCode.SyncFailed or FlasherErrorCode.TransportLost or FlasherErrorCode.PortNotFound
            or FlasherErrorCode.PortOpenFailed or FlasherErrorCode.Timeout;

    private static string FirstLine(string text)
    {
        var idx = text.IndexOfAny(new[] { '\r', '\n' });
        return idx > 0 ? text[..idx] : text;
    }

    /// <summary>
    /// v0.5.2 (review N1): a connect-phase failure after the auto-catch budget is always reported as
    /// <see cref="FlasherErrorCode.SyncFailed"/> — "the board was not caught in download mode", not
    /// "write interrupted". The message keeps the BOOT+RESET hint and states that nothing was erased or written.
    /// </summary>
    private static FlasherException CatchExhausted(FlasherException last, int pulses)
    {
        if (last.Code == FlasherErrorCode.SyncFailed && pulses == 0 &&
            last.Message.Contains("BOOT", StringComparison.Ordinal) && last.Message.Contains("RESET", StringComparison.Ordinal))
        {
            return last;
        }

        return new FlasherException(FlasherErrorCode.SyncFailed,
            $"Не удалось перевести плату в режим загрузки и синхронизироваться с ROM-загрузчиком ESP32-S3 (попыток импульса: {pulses}). " +
            $"Последняя ошибка: {last.Code} — {FirstLine(last.Message)}. " +
            "Если плата не найдена или прошивка не началась — зажмите BOOT, нажмите RESET, отпустите BOOT и нажмите «Прошить» ещё раз. " +
            "Запись не начиналась: флеш-память не изменена.",
            last);
    }

    private void WriteCatchFailedLog(FlasherException last, int pulses, int maxPulses)
    {
        _log?.Invoke($"ROM auto-reset: giving up after {pulses}/{maxPulses} pulse(s): {last.Code} — {FirstLine(last.Message)}; the board was not caught in download mode, nothing was erased or written (BOOT+RESET fallback)");
    }

    private void CloseQuietly()
    {
        try
        {
            _client.Close();
        }
        catch
        {
            // the device may already be gone / re-enumerating
        }
    }

    /// <summary>
    /// v0.5.2: waits until a usable ROM port is present, re-targets a repositionable transport when the
    /// chip re-enumerated on another COM and opens the port. With a resolver (production / mock environment),
    /// a null answer means "no unique ROM port present right now" — keep waiting (the boot-loop port comes and
    /// goes). Without a resolver the fixed transport/port is used (mock core tests). Returns false at the deadline.
    /// </summary>
    private bool WaitForPortAndOpen(long deadlineUtc, CancellationToken ct, string phase)
    {
        var poll = Math.Clamp(_timings.ResetPollMs, 5, 1000);
        var tries = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            tries++;
            var current = _client.PortName;
            var target = _resolvePort != null ? _resolvePort(current) : current;
            if (!string.IsNullOrWhiteSpace(target))
            {
                if (!string.Equals(target, current, StringComparison.OrdinalIgnoreCase) && _transport is IRepositionableTransport repositionable)
                {
                    repositionable.SetPortName(target);
                    _log?.Invoke($"ROM auto-reset: port re-enumerated as {target}");
                }

                try
                {
                    _client.Open();
                    if (tries > 1)
                    {
                        _log?.Invoke($"ROM auto-reset: port {_client.PortName} is back ({phase})");
                    }

                    return true;
                }
                catch (FlasherException ex) when (IsAutoResetRecoverable(ex))
                {
                    // not ready yet (driver/re-enumeration) or the boot-loop port is momentarily gone; keep polling
                }
            }

            if (Environment.TickCount64 >= deadlineUtc)
            {
                return false;
            }

            SleepCancellable(poll, ct);
        }
    }

    private static void SleepCancellable(int ms, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + Math.Max(0, ms);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                return;
            }

            Thread.Sleep((int)Math.Min(remaining, 25));
        }
    }

    /// <summary>Configures SPI flash parameters (safe, idempotent). Required before read/MD5/write.</summary>
    public void PrepareFlash(CancellationToken ct = default)
    {
        _client.SpiAttach(ct);
        _client.SpiSetParams(FlashSizeBytes, ct);
        _log?.Invoke("SPI flash attached (4 MB, DIO defaults, 64K block / 4K sector / 256B page)");
    }

    /// <summary>Non-destructive: compares flash contents with the image using ROM MD5 for each segment.</summary>
    public IReadOnlyDictionary<string, string> VerifyOnly(FirmwareImage image, CancellationToken ct = default)
    {
        var results = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var seg in image.Segments)
        {
            ct.ThrowIfCancellationRequested();
            var actual = _client.ReadFlashMd5(seg.Offset, seg.Data.Length, ct);
            var expected = Convert.ToHexString(MD5.HashData(seg.Data)).ToLowerInvariant();
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new FlasherException(FlasherErrorCode.Md5Mismatch,
                    $"Содержимое flash не совпадает с образом: сегмент '{seg.Name}' @0x{seg.Offset:X} (flash {actual[..12]}…, образ {expected[..12]}…).");
            }
            results[seg.Name] = actual;
            _log?.Invoke($"MD5 ok: {seg.Name} @0x{seg.Offset:X} size={seg.Data.Length} {actual}");
        }
        return results;
    }

    /// <summary>
    /// Programs every segment (three independent FLASH_BEGIN erases; NVS/phy/otadata untouched),
    /// then verifies each segment by ROM MD5. Does not reboot; call <see cref="Reset"/> afterwards.
    /// </summary>
    public FlashResult Flash(FirmwareImage image, Action<FlashProgress>? progress = null, CancellationToken ct = default)
    {
        if (_chip == null)
        {
            throw new FlasherException(FlasherErrorCode.ProtocolError, "Сначала выполните Connect().");
        }

        var total = image.Segments.Sum(s => (long)s.Data.Length);
        var done = 0L;
        var session = Stopwatch.StartNew();
        double eraseMs = 0, writeMs = 0, verifyMs = 0;

        void Report(string stage, string? segment = null) => progress?.Invoke(new FlashProgress
        {
            Stage = stage,
            Segment = segment,
            BytesDone = stage == "verify" ? total : done,
            BytesTotal = total,
            Elapsed = session.Elapsed,
        });

        PrepareFlash(ct);

        foreach (var seg in image.Segments)
        {
            Report("erase", seg.Name);
            var sw = Stopwatch.StartNew();
            var blocks = _client.FlashBegin(seg.Offset, seg.Data.Length, ct);
            eraseMs += sw.Elapsed.TotalMilliseconds;

            sw.Restart();
            for (var seq = 0; seq < blocks; seq++)
            {
                ct.ThrowIfCancellationRequested();
                var block = new byte[EspRomClient.FlashBlockSize];
                var from = seq * EspRomClient.FlashBlockSize;
                var len = Math.Min(EspRomClient.FlashBlockSize, seg.Data.Length - from);
                Array.Copy(seg.Data, from, block, 0, len);
                if (len < block.Length)
                {
                    Array.Fill(block, (byte)0xFF, len, block.Length - len);
                }
                _client.WriteFlashBlock(block, seq, ct);
                done += len;
                Report("write", seg.Name);
            }
            writeMs += sw.Elapsed.TotalMilliseconds;
            _log?.Invoke($"Wrote {seg.Name}: {seg.Data.Length} bytes @0x{seg.Offset:X} in {sw.Elapsed.TotalSeconds:F1}s");
        }

        // Verify: MD5 over exactly the segment bytes as they now sit in flash.
        Report("verify");
        var swVerify = Stopwatch.StartNew();
        var md5 = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var seg in image.Segments)
        {
            var actual = _client.ReadFlashMd5(seg.Offset, seg.Data.Length, ct);
            var expected = Convert.ToHexString(MD5.HashData(seg.Data)).ToLowerInvariant();
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new FlasherException(FlasherErrorCode.Md5Mismatch,
                    $"Проверка после записи не прошла: сегмент '{seg.Name}' @0x{seg.Offset:X} (flash {actual}, образ {expected}). " +
                    "Плата осталась в ROM-режиме; повторите прошивку (ROM всегда доступен по BOOT+RESET, для пустой платы — сразу).");
            }
            md5[seg.Name] = actual;
            _log?.Invoke($"MD5 ok: {seg.Name} {actual}");
        }
        verifyMs += swVerify.Elapsed.TotalMilliseconds;
        Report("done");

        return new FlashResult
        {
            SegmentsWritten = image.Segments.Select(s => s.Name).ToList(),
            BytesWritten = total,
            Duration = session.Elapsed,
            EraseDuration = TimeSpan.FromMilliseconds(eraseMs),
            WriteDuration = TimeSpan.FromMilliseconds(writeMs),
            VerifyDuration = TimeSpan.FromMilliseconds(verifyMs),
            Md5Bootloader = md5["bootloader"],
            Md5PartitionTable = md5["partition_table"],
            Md5App = md5["app"],
        };
    }

    /// <summary>Writes an arbitrary (already aligned) range: FLASH_BEGIN + FLASH_DATA blocks. No MD5 check.</summary>
    public TimeSpan WriteRaw(int offset, byte[] data, Action<int>? progress = null, CancellationToken ct = default)
    {
        if (_chip == null)
        {
            throw new FlasherException(FlasherErrorCode.ProtocolError, "Сначала выполните Connect().");
        }
        PrepareFlash(ct);
        var sw = Stopwatch.StartNew();
        _client.WriteSegment(offset, data, progress, ct);
        sw.Stop();
        return sw.Elapsed;
    }

    /// <summary>Verifies that flash at offset contains exactly <paramref name="data"/> (ROM MD5 comparison).</summary>
    public bool VerifyRawMd5(int offset, byte[] data, CancellationToken ct = default)
    {
        var actual = _client.ReadFlashMd5(offset, data.Length, ct);
        var expected = Convert.ToHexString(MD5.HashData(data)).ToLowerInvariant();
        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Reads flash through the ROM slow-read command (64 B per command). Probe/diagnostics only.</summary>
    public byte[] ReadFlash(int offset, int length, Action<int, int>? progress = null, CancellationToken ct = default)
        => _client.ReadFlashSlow(offset, length, progress, ct);

    public string ReadFlashMd5(int offset, int length, CancellationToken ct = default)
        => _client.ReadFlashMd5(offset, length, ct);

    public byte[] ReadMacAddress(CancellationToken ct = default) => _client.ReadMacAddress(ct);

    /// <summary>
    /// Reboots the chip out of the bootloader. Default strategy = RTS/EN pulse (what esptool uses
    /// after a ROM write over USB-Serial/JTAG). If <paramref name="useFlashEnd"/> is set, sends
    /// FLASH_END(0 = reboot) instead; both exit the ROM download mode and start the app from flash.
    /// </summary>
    public void Reset(bool useFlashEnd = false)
    {
        try
        {
            if (useFlashEnd)
            {
                _client.Reboot();
            }
            else
            {
                _client.ClearForceDownloadBoot();
                _client.PulseReset();
            }
        }
        finally
        {
            try
            {
                _client.Close();
            }
            catch
            {
                // ignore: the device may already be re-enumerating
            }
        }
    }

    public void Dispose()
    {
        try
        {
            _client.Close();
        }
        catch
        {
            // ignore
        }
    }
}
