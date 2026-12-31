using System.Buffers.Binary;
using System.Diagnostics;

namespace AlicePC.Firmware.Rom;

/// <summary>Timeouts/retries of the native flasher (defaults are production values; tests shrink them).</summary>
public sealed class FlasherTimings
{
    public int SyncAttempts { get; init; } = 8;
    public int SyncPerAttemptMs { get; init; } = 150;
    public int FlashDataTimeoutMs { get; init; } = 3000;
    public int FlashDataAttempts { get; init; } = 3;
    public int CommandTimeoutMs { get; init; } = 3000;

    // v0.5.1: auto-catch of a blank board that cycles in a boot loop instead of staying in ROM.
    /// <summary>How many DTR/RTS download-mode resets to try when SYNC fails (blank board cycling).</summary>
    public int AutoResetAttempts { get; init; } = 5;
    /// <summary>Overall time window for the auto-catch phase, ms (v0.5.2: ~20 s; includes waiting for the boot-loop port).</summary>
    public int AutoResetWindowMs { get; init; } = 20000;
    /// <summary>v0.5.2: DTR/RTS pulses per catch cycle when the device vanishes during the pulse
    /// (esptool ResetStrategy: reset, sync, up to 3 attempts); the total number of pulses is AutoResetAttempts.</summary>
    public int ResetPulseAttempts { get; init; } = 3;
    /// <summary>How long to wait for the ROM port to (re)appear after a reset pulse, ms.</summary>
    public int ResetEnumerationTimeoutMs { get; init; } = 3000;
    /// <summary>Poll interval while waiting for the ROM port, ms.</summary>
    public int ResetPollMs { get; init; } = 150;
    /// <summary>Pause after the DTR/RTS pulse before reopening the port, ms.</summary>
    public int ResetSettleMs { get; init; } = 100;
}

/// <summary>
/// ESP32-S3 ROM bootloader client over USB Serial/JTAG (CDC ACM), spoken natively:
/// SLIP framing + ROM commands only (no flasher stub). Synchronous by design: the UI/service
/// should call it from a worker thread; every wait is bounded and cancellation is checked
/// between flash blocks and during response waiting.
/// </summary>
public sealed class EspRomClient : IDisposable
{
    public const int FlashBlockSize = 0x400;
    private const int SectorSize = 0x1000;

    private readonly IByteTransport _transport;
    private readonly SlipDecoder _decoder = new();
    private readonly Queue<byte[]> _frames = new();
    private readonly Action<string>? _log;
    private readonly FlasherTimings _timings;

    public EspRomClient(IByteTransport transport, Action<string>? log = null, FlasherTimings? timings = null)
    {
        _transport = transport;
        _log = log;
        _timings = timings ?? new FlasherTimings();
    }

    public bool IsOpen => _transport.IsOpen;
    public string PortName => _transport.Name;
    public RomSecurityInfo? Security { get; private set; }
    public bool StubDetected { get; private set; }

    /// <summary>Opens the port (does not toggle DTR/RTS: the board may already be in ROM download mode).</summary>
    public void Open()
    {
        _transport.Open();
        _decoder.Reset();
        _frames.Clear();
    }

    public void Close() => _transport.Close();

    public void Dispose() => _transport.Dispose();

    // ------------------------------------------------------------------ SYNC / identity

    /// <summary>Sends SYNC and waits for the ROM answer. Tolerates up to 8 attempts.</summary>
    public uint Sync(int? attempts = null, int? perAttemptMs = null, CancellationToken ct = default)
    {
        var syncAttempts = attempts ?? _timings.SyncAttempts;
        var syncAttemptMs = perAttemptMs ?? _timings.SyncPerAttemptMs;
        var syncPayload = new byte[36];
        syncPayload[0] = 0x07;
        syncPayload[1] = 0x07;
        syncPayload[2] = 0x12;
        syncPayload[3] = 0x20;
        for (var i = 4; i < syncPayload.Length; i++)
        {
            syncPayload[i] = 0x55;
        }

        // SYNC uses checksum 0 in the request header (documented protocol quirk).
        var request = Slip.Encode(RomFrames.BuildRequest(RomOp.Sync, syncPayload, 0));
        for (var attempt = 1; attempt <= syncAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            _transport.DiscardInput();
            _decoder.Reset();
            _frames.Clear();
            _transport.Write(request);

            var deadline = Environment.TickCount64 + syncAttemptMs;
            while (true)
            {
                var frame = ReadFrame(Math.Max(1, (int)(deadline - Environment.TickCount64)), ct);
                if (frame == null)
                {
                    break;
                }

                if (RomResponse.TryParse(frame, out var response) && response.Op == (byte)RomOp.Sync)
                {
                    StubDetected = response.Value == 0;
                    // Drain the remaining SYNC answers (ROM usually answers 8 times) without blocking long.
                    DrainSyncResponses(80, ct);
                    _log?.Invoke($"SYNC ok (attempt {attempt}, value=0x{response.Value:X8}{(StubDetected ? ", STUB detected" : ", ROM")})");
                    return response.Value;
                }
            }
        }

        throw new FlasherException(FlasherErrorCode.SyncFailed,
            $"Не удалось синхронизироваться с ROM-загрузчиком ESP32-S3 на {_transport.Name}. " +
            "Проверьте, что плата в режиме загрузки (новая/пустая плата определяется сама; для прошитой — зажать BOOT, нажать RESET, отпустить BOOT) и что порт не занят.");
    }

    private void DrainSyncResponses(int drainMs, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + drainMs;
        while (Environment.TickCount64 < deadline)
        {
            var frame = ReadFrame(Math.Max(1, (int)(deadline - Environment.TickCount64)), ct);
            if (frame == null)
            {
                break;
            }
            // Discard any leftover frames (SYNC answers or boot log noise).
        }
        _decoder.Reset();
        _frames.Clear();
    }

    /// <summary>Reads chip security info (GET_SECURITY_INFO 0x14); also yields the chip id (9 = ESP32-S3).</summary>
    public RomSecurityInfo ReadSecurityInfo(CancellationToken ct = default)
    {
        var response = SendChecked(RomOp.GetSecurityInfo, Array.Empty<byte>(), 0, 3000, 20, "GET_SECURITY_INFO", ct);
        var info = RomSecurityInfo.Parse(response.Data);
        Security = info;
        return info;
    }

    /// <summary>Reads the base MAC address from eFuse (READ_REG of EFUSE_MAC registers).</summary>
    public byte[] ReadMacAddress(CancellationToken ct = default)
    {
        var mac0 = ReadReg(0x60007044, ct);
        var mac1 = ReadReg(0x60007048, ct);
        // Big-endian(mac1) || big-endian(mac0), then drop the first two bytes (CRC).
        var be = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(be.AsSpan(0, 4), mac1);
        BinaryPrimitives.WriteUInt32BigEndian(be.AsSpan(4, 4), mac0);
        return be[2..8];
    }

    /// <summary>
    /// ESP32-S3 USB-Serial/JTAG quirk: RTC WDT and SWD watchdog are not reset when the internal
    /// USB-JTAG is the transport and can reset the chip in the middle of flashing. Disable RTC WDT and
    /// enable SWD auto-feed right after SYNC (same register writes esptool performs for this transport).
    /// </summary>
    public void DisableWatchdogs(CancellationToken ct = default)
    {
        // RTC_CNTL_WDTWPROTECT_REG = 0x60008000 + 0xB0, WKEY = 0x50D83AA1
        WriteReg(0x600080B0, 0x50D83AA1, ct: ct);
        // RTC_CNTL_WDTCONFIG0_REG = 0x60008000 + 0x98
        WriteReg(0x60008098, 0, ct: ct);
        WriteReg(0x600080B0, 0, ct: ct);

        // RTC_CNTL_SWD_WPROTECT_REG = 0x600080B8, WKEY = 0x8F1D312A
        WriteReg(0x600080B8, 0x8F1D312A, ct: ct);
        // RTC_CNTL_SWD_CONF_REG = 0x600080B4, auto-feed bit = 1 << 31
        var swdConf = ReadReg(0x600080B4, ct);
        WriteReg(0x600080B4, swdConf | 0x80000000u, ct: ct);
        WriteReg(0x600080B8, 0, ct: ct);
        _log?.Invoke("Watchdogs disabled (RTC WDT off, SWD auto-feed on)");
    }

    /// <summary>Clear the "force download boot" bit so a watchdog/reset does not leave the chip stuck in download mode.</summary>
    public void ClearForceDownloadBoot(CancellationToken ct = default)
    {
        // RTC_CNTL_OPTION1_REG = 0x6000812C, FORCE_DOWNLOAD_BOOT = bit 0.
        try
        {
            var reg = ReadReg(0x6000812C, ct);
            WriteReg(0x6000812C, reg & ~0x1u, ct: ct);
        }
        catch (FlasherException ex) when (ex.Code is FlasherErrorCode.CommandFailed or FlasherErrorCode.Timeout)
        {
            // Best effort, mirrors esptool's hard_reset behaviour.
            _log?.Invoke($"clear force-download boot skipped: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ register access

    public uint ReadReg(uint address, CancellationToken ct = default)
    {
        var data = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(data, address);
        var response = SendChecked(RomOp.ReadReg, data, 0, 3000, 0, $"READ_REG 0x{address:X8}", ct);
        return response.Value;
    }

    public void WriteReg(uint address, uint value, uint mask = 0xFFFFFFFF, uint delayUs = 0, CancellationToken ct = default)
    {
        var data = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), address);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), value);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), mask);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12, 4), delayUs);
        SendChecked(RomOp.WriteReg, data, 0, 3000, 0, $"WRITE_REG 0x{address:X8}", ct);
    }

    // ------------------------------------------------------------------ flash setup / write / verify

    /// <summary>SPI_ATTACH with the default (in-package) flash pins.</summary>
    public void SpiAttach(CancellationToken ct = default)
    {
        var data = new byte[8]; // 4-byte zero + legacy flag/reserved
        SendChecked(RomOp.SpiAttach, data, 0, 3000, 0, "SPI_ATTACH", ct);
    }

    /// <summary>SPI_SET_PARAMS: total flash size 4 MB, block 64 KB, sector 4 KB, page 256 B.</summary>
    public void SpiSetParams(uint flashSizeBytes, CancellationToken ct = default)
    {
        var data = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), 0);                  // fl_id
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), flashSizeBytes);     // total_size
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), 64 * 1024);          // block_size
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12, 4), 4096);              // sector_size
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16, 4), 256);               // page_size
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(20, 4), 0xFFFF);            // status_mask
        SendChecked(RomOp.SpiSetParams, data, 0, 3000, 0, "SPI_SET_PARAMS", ct);
    }

    /// <summary>
    /// FLASH_BEGIN: enters flash download mode and erases the range up front (ROM behaviour).
    /// Returns the number of 0x400-byte data blocks the caller must send.
    /// </summary>
    public int FlashBegin(int offset, int size, CancellationToken ct = default)
    {
        if (offset < 0 || offset % SectorSize != 0)
        {
            throw new FlasherException(FlasherErrorCode.Argument, $"Смещение {offset:X} не выровнено на сектор {SectorSize:X}");
        }
        if (size <= 0)
        {
            throw new FlasherException(FlasherErrorCode.Argument, "Пустой диапазон для записи.");
        }

        var blocks = (size + FlashBlockSize - 1) / FlashBlockSize;
        var data = new byte[20]; // extended parameter format: + encrypted flag (0)
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), (uint)size);          // erase_size
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), (uint)blocks);        // num_blocks
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), FlashBlockSize);      // block_size
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12, 4), (uint)offset);       // offset
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16, 4), 0);                  // encrypted flag

        // ROM erases the whole region before answering; scale the timeout with the size.
        var timeout = Math.Max(10_000, (int)(45.0 * size / 1_000_000.0 * 1000.0));
        SendChecked(RomOp.FlashBegin, data, 0, timeout, 0, $"FLASH_BEGIN @0x{offset:X} size={size}", ct);
        _log?.Invoke($"FLASH_BEGIN @0x{offset:X} size={size} blocks={blocks} (erase complete)");
        return blocks;
    }

    /// <summary>
    /// Writes one segment: FLASH_BEGIN (erase) + FLASH_DATA blocks of 0x400 bytes padded with 0xFF.
    /// Does not send FLASH_END: the bootloader stays in flash mode so further segments can follow.
    /// </summary>
    public void WriteSegment(int offset, byte[] data, Action<int>? progress = null, CancellationToken ct = default)
    {
        var blocks = FlashBegin(offset, data.Length, ct);
        for (var seq = 0; seq < blocks; seq++)
        {
            ct.ThrowIfCancellationRequested();
            var block = new byte[FlashBlockSize];
            var from = seq * FlashBlockSize;
            var len = Math.Min(FlashBlockSize, data.Length - from);
            Array.Copy(data, from, block, 0, len);
            if (len < FlashBlockSize)
            {
                Array.Fill(block, (byte)0xFF, len, FlashBlockSize - len);
            }

            WriteFlashBlock(block, seq, ct);
            progress?.Invoke(Math.Min(data.Length, (seq + 1) * FlashBlockSize));
        }
    }

    /// <summary>Writes one 0x400-byte FLASH_DATA block (padded with 0xFF by the caller when it is the last one).</summary>
    public void WriteFlashBlock(byte[] block, int seq, CancellationToken ct = default)
    {
        if (block.Length != FlashBlockSize)
        {
            throw new FlasherException(FlasherErrorCode.Argument, $"FLASH_DATA: блок должен быть {FlashBlockSize} байт, передан {block.Length}.");
        }

        var data = new byte[16 + block.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), (uint)block.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), (uint)seq);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12, 4), 0);
        Array.Copy(block, 0, data, 16, block.Length);
        var checksum = RomFrames.Checksum(block);

        var attempts = _timings.FlashDataAttempts;
        FlasherException? last = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                SendChecked(RomOp.FlashData, data, checksum, _timings.FlashDataTimeoutMs, 0, $"FLASH_DATA seq={seq}", ct);
                return;
            }
            catch (FlasherException ex) when (ex.Code is FlasherErrorCode.Timeout or FlasherErrorCode.CommandFailed)
            {
                last = ex;
                _log?.Invoke($"FLASH_DATA seq={seq}: {ex.Message}; retry {attempt}/{attempts}");
            }
        }

        throw new FlasherException(FlasherErrorCode.FlashDataFailed,
            $"Не удалось записать блок {seq}: {last?.Message}", last, last?.RomStatus);
    }

    /// <summary>SPI_FLASH_MD5 over flash contents (ROM answers 32 ASCII hex characters).</summary>
    public string ReadFlashMd5(int offset, int size, CancellationToken ct = default)
    {
        var data = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), (uint)offset);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), (uint)size);
        var timeout = Math.Max(6000, (int)(10.0 * size / 1_000_000.0 * 1000.0));
        var response = SendChecked(RomOp.SpiFlashMd5, data, 0, timeout, 32, $"SPI_FLASH_MD5 @0x{offset:X} size={size}", ct);
        try
        {
            var text = System.Text.Encoding.ASCII.GetString(response.Data, 0, 32).Trim('\0', ' ');
            if (text.Length != 32 || !text.All(Uri.IsHexDigit))
            {
                throw new FormatException($"unexpected MD5 payload '{text}'");
            }
            return text.ToLowerInvariant();
        }
        catch (FormatException ex)
        {
            throw new FlasherException(FlasherErrorCode.ProtocolError, $"SPI_FLASH_MD5: неожиданный ответ ROM ({ex.Message})", ex);
        }
    }

    /// <summary>Reads flash through the ROM-only slow command (64 bytes per command).</summary>
    public byte[] ReadFlashSlow(int offset, int length, Action<int, int>? progress = null, CancellationToken ct = default)
    {
        if (length <= 0)
        {
            throw new FlasherException(FlasherErrorCode.Argument, "Длина чтения должна быть > 0.");
        }
        var result = new byte[length];
        var done = 0;
        while (done < length)
        {
            ct.ThrowIfCancellationRequested();
            var blockLen = Math.Min(64, length - done);
            var data = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), (uint)(offset + done));
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), (uint)blockLen);
            var response = SendChecked(RomOp.ReadFlashSlow, data, 0, 3000, 64, $"READ_FLASH_SLOW @0x{offset + done:X}", ct);
            Array.Copy(response.Data, 0, result, done, blockLen);
            done += blockLen;
            progress?.Invoke(done, length);
        }
        return result;
    }

    /// <summary>
    /// Exits the bootloader and reboots into the application: FLASH_END with parameter 0
    /// (0 = reboot, 1 = run user code). The USB device usually disappears before a response
    /// arrives, so transport loss / timeout here means "reboot likely happened" and is ignored.
    /// </summary>
    public void Reboot(CancellationToken ct = default)
    {
        var data = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0);
        try
        {
            SendChecked(RomOp.FlashEnd, data, 0, 1500, 0, "FLASH_END(reboot)", ct, allowMissingResponse: true);
            _log?.Invoke("FLASH_END(reboot) acknowledged");
        }
        catch (FlasherException ex) when (ex.Code is FlasherErrorCode.TransportLost or FlasherErrorCode.Timeout or FlasherErrorCode.Cancelled)
        {
            _log?.Invoke($"FLASH_END(reboot): {ex.Code} — считаем, что плата перезагружается");
        }
    }

    /// <summary>Pulses RTS/EN to hard-reset the board out of the bootloader.</summary>
    public void PulseReset()
    {
        try
        {
            _transport.PulseReset();
            _log?.Invoke("Hard reset via RTS/EN pulse");
        }
        catch (FlasherException ex)
        {
            _log?.Invoke($"RTS reset skipped: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ low-level exchange

    private RomResponse SendChecked(RomOp op, byte[] data, uint checksum, int timeoutMs, int respDataLen, string what,
        CancellationToken ct, bool allowMissingResponse = false)
    {
        var response = Exchange(op, data, checksum, timeoutMs, ct, respDataLen);
        if (response == null)
        {
            if (allowMissingResponse)
            {
                throw new FlasherException(FlasherErrorCode.Timeout, $"{what}: no response (device may have reset).");
            }
            throw new FlasherException(FlasherErrorCode.Timeout, $"{what}: нет ответа от ROM за {timeoutMs} мс.");
        }

        var payload = response.Data;
        if (allowMissingResponse && payload.Length < respDataLen + 2)
        {
            // After FLASH_END(reboot) the payload may be truncated while the USB device drops off.
            return response;
        }

        if (payload.Length < respDataLen + 2)
        {
            // Short answer: the first two bytes can still carry an error status.
            if (payload.Length >= 2 && payload[0] != 0)
            {
                var shortCode = (payload[0] << 8) | payload[1];
                throw new FlasherException(FlasherErrorCode.CommandFailed,
                    $"{what}: ROM вернул ошибку 0x{shortCode:X4} ({RomFrames.DescribeStatus(shortCode)}).", romStatus: shortCode);
            }
            throw new FlasherException(FlasherErrorCode.ProtocolError,
                $"{what}: ожидалось {respDataLen} байт данных + 2 байта статуса, получено {payload.Length}.");
        }

        // Status bytes follow the expected payload (for MD5 the 32 ASCII hex chars come first;
        // for GET_SECURITY_INFO the 20 info bytes come first).
        var statusHi = payload[respDataLen];
        var statusLo = payload[respDataLen + 1];
        var code = (statusHi << 8) | statusLo;
        if (statusHi != 0)
        {
            throw new FlasherException(FlasherErrorCode.CommandFailed,
                $"{what}: ROM вернул ошибку 0x{code:X4} ({RomFrames.DescribeStatus(code)}).", romStatus: code);
        }
        return response;
    }

    /// <summary>Sends one request and waits for the response with the same opcode (other frames are skipped).</summary>
    private RomResponse? Exchange(RomOp op, byte[] data, uint checksum, int timeoutMs, CancellationToken ct, int respDataLen = 0)
    {
        ct.ThrowIfCancellationRequested();
        var request = Slip.Encode(RomFrames.BuildRequest(op, data, checksum));
        _transport.Write(request);

        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = (int)(deadline - Environment.TickCount64);
            if (remaining <= 0)
            {
                return null;
            }
            var frame = ReadFrame(remaining, ct);
            if (frame == null)
            {
                return null;
            }
            if (!RomResponse.TryParse(frame, out var response))
            {
                continue; // boot log text / partial garbage
            }
            if (response.Op == (byte)op)
            {
                return response;
            }
            if (response.Data.Length >= 2 && response.Data[0] != 0 && response.Data[1] == 0x05)
            {
                // ROM_INVALID_RECV_MSG: the ROM repeats this several times; drop the rest and fail fast.
                _log?.Invoke($"ROM: invalid message for op 0x{(byte)op:X2}");
                DrainShort(150, ct);
                throw new FlasherException(FlasherErrorCode.ProtocolError, $"ROM не принял команду 0x{(byte)op:X2} (invalid message).", romStatus: 0x0005);
            }
            // Response to a previous/other command: ignore and keep waiting for ours.
        }
    }

    private void DrainShort(int ms, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < deadline)
        {
            if (ReadFrame(Math.Max(1, (int)(deadline - Environment.TickCount64)), ct) == null)
            {
                break;
            }
        }
        _decoder.Reset();
        _frames.Clear();
    }

    private byte[]? ReadFrame(int timeoutMs, CancellationToken ct)
    {
        if (_frames.Count > 0)
        {
            return _frames.Dequeue();
        }

        var deadline = Environment.TickCount64 + timeoutMs;
        var buffer = new byte[4096];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = (int)(deadline - Environment.TickCount64);
            if (remaining <= 0)
            {
                return null;
            }
            var slice = Math.Min(remaining, 100);
            int n;
            try
            {
                n = _transport.Read(buffer, 0, buffer.Length, slice);
            }
            catch (FlasherException ex) when (ex.Code == FlasherErrorCode.TransportLost)
            {
                throw;
            }
            if (n > 0)
            {
                foreach (var f in _decoder.Feed(buffer.AsSpan(0, n)))
                {
                    _frames.Enqueue(f);
                }
                if (_frames.Count > 0)
                {
                    return _frames.Dequeue();
                }
            }
        }
    }
}
