using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using AlicePC.Firmware.Rom;

namespace AlicePC.Firmware.Mock;

/// <summary>Record of one command the emulator received (for assertions/diagnostics).</summary>
public sealed class MockCommandRecord
{
    public required byte Op { get; init; }
    public required int Length { get; init; }
    public required uint Checksum { get; init; }
    public int DataLength { get; init; }
}

/// <summary>
/// In-memory ESP32-S3 ROM bootloader emulator (4 MB flash array). It decodes SLIP requests written
/// by the client, executes SYNC/GET_SECURITY_INFO/READ_REG/WRITE_REG/SPI_ATTACH/SPI_SET_PARAMS/
/// FLASH_BEGIN/FLASH_DATA/SPI_FLASH_MD5/READ_FLASH_SLOW/FLASH_END, and can inject faults
/// (lost responses, bad checksums, erase errors, corrupted MD5, wrong chip id, ...).
/// Used for end-to-end tests of the native flasher without hardware.
/// </summary>
public sealed class MockEsp32S3Rom : IByteTransport
{
    public const int FlashLength = 4 * 1024 * 1024;

    private readonly SlipDecoder _decoder = new();
    private readonly Queue<byte> _output = new();
    private readonly Dictionary<uint, uint> _regs = new();
    private bool _opened;
    private bool _attached;
    private bool _flashMode;
    private long _flashOffset;
    private int _flashBlockSize;
    private int _nextSeq;

    public byte[] Flash { get; } = new byte[FlashLength];

    public string Name => "mock-esp32s3";

    public bool IsOpen => _opened && !Rebooted;

    // ---- device identity / config
    public uint ChipId { get; set; } = 9;
    public uint Flags { get; set; }
    public byte FlashCryptCount { get; set; }
    public byte[] MacBytes { get; set; } = { 0x02, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE };
    public int SyncResponsesPerRequest { get; set; } = 8;
    public uint SyncValue { get; set; } = 0x5A5A5A5A;
    public int EraseDelayMs { get; set; }
    public int FlashWriteDelayMs { get; set; }

    // ---- fault injection
    public int DropSyncCount { get; set; }
    /// <summary>Drops the response of the next N FLASH_DATA commands (the write still happens, so the client must retry the same seq).</summary>
    public int DropFlashDataResponses { get; set; }
    public int FailFlashBeginStatus { get; set; }
    public int CorruptMd5Count { get; set; }
    public int CorruptNextFlashDataChecksum { get; set; }

    // v0.5.1: blank board that cycles in a boot loop instead of sitting in ROM.
    /// <summary>While true the ROM does not answer SYNC (the blank board reboots instead of staying in download
    /// mode) until <see cref="EnterDownloadMode"/> is called.</summary>
    public bool BootLoop { get; set; }
    /// <summary>Simulate the port being lost on SYNC (TransportLost) while the board is in the boot loop.</summary>
    public bool BootLoopTransportLost { get; set; }
    /// <summary>For the failure test: the board ignores EnterDownloadMode and keeps not answering SYNC.</summary>
    public bool BootLoopIgnoreReset { get; set; }
    /// <summary>v0.5.2: the next N live DTR/RTS pulses are interrupted by the device disappearing
    /// (TransportLost, the handle becomes dead and the board stays in the boot loop) — the flasher must reopen
    /// the port and repeat the pulse from the start. Tests the esptool ResetStrategy retry path.</summary>
    public int BootLoopPulseInterrupts { get; set; }

    private bool BootLoopActive => BootLoop && (BootLoopIgnoreReset || DownloadModeEntries == 0);

    // ---- observations
    public bool Rebooted { get; private set; }
    public int ResetPulses { get; private set; }
    /// <summary>Number of SUCCESSFUL download-mode pulses on a LIVE (open) port (the boot loop is caught).</summary>
    public int DownloadModeEntries { get; private set; }
    /// <summary>v0.5.2: all EnterDownloadMode() calls, including rejected (dead handle) and interrupted ones.</summary>
    public int PulseCalls { get; private set; }
    /// <summary>v0.5.2: pulses attempted on a closed/dead handle — they must NOT catch the boot-loop board
    /// (the 0.5.1 defect: the pulse was sent to a dead handle).</summary>
    public int RejectedPulseCalls { get; private set; }
    /// <summary>v0.5.2: live pulses interrupted by the device vanishing (TransportLost, handle dead).</summary>
    public int InterruptedPulses { get; private set; }
    public List<(int Offset, int Size)> EraseRanges { get; } = new();
    public List<MockCommandRecord> Commands { get; } = new();
    public int Md5Commands { get; private set; }
    public IReadOnlyDictionary<uint, uint> Registers => _regs;

    public MockEsp32S3Rom()
    {
        Array.Fill(Flash, (byte)0xFF);
    }

    /// <summary>Copies initial content into the emulated flash (e.g. an old firmware and NVS).</summary>
    public void LoadFlash(int offset, byte[] data) => Array.Copy(data, 0, Flash, offset, data.Length);

    /// <summary>Pre-sets an emulated peripheral register.</summary>
    public void SetRegister(uint address, uint value) => _regs[address] = value;

    public byte[] ReadFlash(int offset, int size) => Flash.AsSpan(offset, size).ToArray();

    public void Open()
    {
        _opened = true;
        _decoder.Reset();
        _output.Clear();
    }

    public void Close() => _opened = false;

    public void DiscardInput()
    {
        _decoder.Reset();
        _output.Clear();
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        if (Rebooted)
        {
            throw new FlasherException(FlasherErrorCode.TransportLost, "mock: device rebooted, port gone");
        }
        if (BootLoopActive && BootLoopTransportLost)
        {
            // The chip reset: the USB port disappeared and the handle is dead (like a real SerialPort after device removal).
            _opened = false;
            throw new FlasherException(FlasherErrorCode.TransportLost, "mock: boot-loop board, SYNC not answered (port lost)");
        }
        if (!_opened)
        {
            throw new FlasherException(FlasherErrorCode.TransportLost, "mock: port not open");
        }

        foreach (var frame in _decoder.Feed(data))
        {
            Handle(frame);
        }
    }

    public int Read(byte[] buffer, int offset, int count, int timeoutMs)
    {
        if (_output.Count == 0)
        {
            if (Rebooted)
            {
                throw new FlasherException(FlasherErrorCode.TransportLost, "mock: device rebooted, port gone");
            }
            // Behave like a blocking serial read: wait a little before reporting a timeout.
            var wait = Math.Min(timeoutMs, 20);
            if (wait > 0) Thread.Sleep(wait);
            return 0;
        }

        var n = Math.Min(count, _output.Count);
        for (var i = 0; i < n; i++) buffer[offset + i] = _output.Dequeue();
        return n;
    }

    public void PulseReset()
    {
        ResetPulses++;
        Rebooted = true; // the chip leaves ROM download and boots the application
        _flashMode = false;
    }

    public void EnterDownloadMode()
    {
        PulseCalls++;
        if (!_opened)
        {
            // v0.5.2: a DTR/RTS pulse on a dead/closed handle does not reach the chip — it must NOT catch
            // the boot loop. This is the exact 0.5.1 defect: the flasher pulsed the handle that had just died.
            RejectedPulseCalls++;
            throw new FlasherException(FlasherErrorCode.TransportLost, "mock: DTR/RTS pulse on a closed/dead port");
        }

        if (BootLoopActive && !BootLoopIgnoreReset && BootLoopPulseInterrupts > 0)
        {
            // The device vanishes while the pulse is being sent: handle dead, no catch, still in the boot loop.
            BootLoopPulseInterrupts--;
            InterruptedPulses++;
            _opened = false;
            throw new FlasherException(FlasherErrorCode.TransportLost, "mock: the port vanished during the DTR/RTS pulse");
        }

        // A live pulse on the boot-loop board latches download mode: the boot loop ends (DownloadModeEntries >= 1).
        DownloadModeEntries++;
        Rebooted = false;
    }

    public void Dispose() => Close();

    // ------------------------------------------------------------------ request handling

    private void Handle(byte[] frame)
    {
        if (frame.Length < 8 || frame[0] != 0x00)
        {
            return;
        }
        var op = frame[1];
        var len = BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(2, 2));
        var checksum = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(4, 4));
        var data = frame.AsSpan(8, Math.Min(len, frame.Length - 8)).ToArray();
        Commands.Add(new MockCommandRecord { Op = op, Length = len, Checksum = checksum, DataLength = data.Length });

        switch ((RomOp)op)
        {
            case RomOp.Sync:
                if (BootLoopActive)
                {
                    return; // blank board cycling: no ROM answer until EnterDownloadMode() catches it
                }
                if (DropSyncCount > 0)
                {
                    DropSyncCount--;
                    return;
                }
                for (var i = 0; i < SyncResponsesPerRequest; i++)
                {
                    Respond(op, SyncValue, new byte[4]);
                }
                break;

            case RomOp.GetSecurityInfo:
                Respond(op, 0, BuildSecurityInfo());
                break;

            case RomOp.ReadReg:
                if (data.Length < 4) { RespondError(op, 0x0101); break; }
                Respond(op, ReadRegValue(BinaryPrimitives.ReadUInt32LittleEndian(data)), new byte[4]);
                break;

            case RomOp.WriteReg:
                if (data.Length < 16) { RespondError(op, 0x0101); break; }
                ApplyWriteReg(data);
                Respond(op, 0, new byte[4]);
                break;

            case RomOp.SpiAttach:
                _attached = true;
                Respond(op, 0, new byte[4]);
                break;

            case RomOp.SpiSetParams:
                Respond(op, 0, new byte[4]);
                break;

            case RomOp.FlashBegin:
                HandleFlashBegin(op, data);
                break;

            case RomOp.FlashData:
                HandleFlashData(op, data, checksum);
                break;

            case RomOp.SpiFlashMd5:
                HandleMd5(op, data);
                break;

            case RomOp.ReadFlashSlow:
                HandleReadFlashSlow(op, data);
                break;

            case RomOp.FlashEnd:
                // 0 = reboot, 1 = run user code: both leave the bootloader.
                Respond(op, 0, new byte[4]);
                Rebooted = true;
                _flashMode = false;
                break;

            default:
                // Unsupported command: ROM answers "invalid message" repeatedly.
                for (var i = 0; i < 8; i++)
                {
                    Respond(op, 0, new byte[] { 0x01, 0x05, 0x00, 0x00 });
                }
                break;
        }
    }

    private byte[] BuildSecurityInfo()
    {
        var payload = new byte[24]; // 20 data + 2 status + 2 reserved
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), Flags);
        payload[4] = FlashCryptCount;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(12, 4), ChipId);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(16, 4), 0x00000103); // api version (plausible)
        return payload;
    }

    private uint ReadRegValue(uint addr)
    {
        switch (addr)
        {
            case 0x60007044:
                return BinaryPrimitives.ReadUInt32BigEndian(MacBytes.AsSpan(2, 4));
            case 0x60007048:
                return ((uint)MacBytes[0] << 8) | MacBytes[1];
            default:
                return _regs.TryGetValue(addr, out var v) ? v : 0;
        }
    }

    private void ApplyWriteReg(byte[] data)
    {
        var addr = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4));
        var value = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4));
        var mask = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8, 4));
        var old = _regs.TryGetValue(addr, out var v) ? v : 0;
        _regs[addr] = (old & ~mask) | (value & mask);
    }

    private void HandleFlashBegin(byte op, byte[] data)
    {
        if (data.Length < 16)
        {
            RespondError(op, 0x0101);
            return;
        }
        var eraseSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4));
        var numBlocks = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4));
        var blockSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8, 4));
        var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12, 4));

        if (FailFlashBeginStatus != 0)
        {
            RespondError(op, FailFlashBeginStatus);
            return;
        }
        if (!_attached)
        {
            RespondError(op, 0x0108); // flash write error: SPI not attached
            return;
        }
        if (blockSize != EspRomClient.FlashBlockSize || offset % 0x1000 != 0 || eraseSize <= 0 || offset + eraseSize > FlashLength)
        {
            RespondError(op, 0x0101);
            return;
        }

        // ROM erases up front; it rounds the range to 4 KB sectors.
        var eraseEnd = Math.Min(FlashLength, (offset + eraseSize + 0xFFF) & ~0xFFF);
        Array.Fill(Flash, (byte)0xFF, offset, eraseEnd - offset);
        EraseRanges.Add((offset, eraseEnd - offset));
        _flashMode = true;
        _flashOffset = offset;
        _flashBlockSize = blockSize;
        _nextSeq = 0;
        if (EraseDelayMs > 0) Thread.Sleep(EraseDelayMs);
        Respond(op, 0, new byte[4]);
    }

    private void HandleFlashData(byte op, byte[] data, uint checksum)
    {
        if (data.Length < 16 || !_flashMode)
        {
            RespondError(op, 0x0106);
            return;
        }
        var len = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4));
        var seq = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4));
        if (len != _flashBlockSize || data.Length < 16 + len)
        {
            RespondError(op, 0x0101);
            return;
        }
        var block = data.AsSpan(16, len);
        var expected = RomFrames.Checksum(block);
        var actualChecksum = checksum;
        if (CorruptNextFlashDataChecksum > 0)
        {
            CorruptNextFlashDataChecksum--;
            actualChecksum ^= 0xFF;
        }
        if (actualChecksum != expected)
        {
            RespondError(op, 0x0107);
            return;
        }
        // Accept the current seq, and also a re-sent previous seq (lost ACK): the write is idempotent.
        if (seq != _nextSeq && seq != _nextSeq - 1)
        {
            RespondError(op, 0x0101);
            return;
        }

        var target = (int)_flashOffset + seq * _flashBlockSize;
        if (target < 0 || target + len > FlashLength)
        {
            RespondError(op, 0x0108);
            return;
        }
        block.CopyTo(Flash.AsSpan(target, len));
        if (seq == _nextSeq) _nextSeq++;
        if (FlashWriteDelayMs > 0) Thread.Sleep(FlashWriteDelayMs);

        if (DropFlashDataResponses > 0)
        {
            DropFlashDataResponses--;
            return; // response lost on the wire
        }
        Respond(op, 0, new byte[4]);
    }

    private void HandleMd5(byte op, byte[] data)
    {
        if (data.Length < 8)
        {
            RespondError(op, 0x0101);
            return;
        }
        var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4));
        var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4));
        if (offset < 0 || size < 0 || offset + size > FlashLength)
        {
            RespondError(op, 0x0109);
            return;
        }
        Md5Commands++;
        var hash = Convert.ToHexString(MD5.HashData(Flash.AsSpan(offset, size))).ToLowerInvariant();
        if (CorruptMd5Count > 0)
        {
            CorruptMd5Count--;
            hash = new string('0', 32);
        }
        var payload = new byte[32 + 4];
        Encoding.ASCII.GetBytes(hash, 0, 32, payload, 0);
        Respond(op, 0, payload); // 32 ASCII hex + 2 status + 2 reserved
    }

    private void HandleReadFlashSlow(byte op, byte[] data)
    {
        if (data.Length < 8)
        {
            RespondError(op, 0x0101);
            return;
        }
        var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4));
        var len = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4));
        if (offset < 0 || len < 0 || len > 64 || offset + len > FlashLength)
        {
            RespondError(op, 0x0109);
            return;
        }
        var payload = new byte[64 + 4];
        Array.Copy(Flash, offset, payload, 0, len);
        Respond(op, 0, payload);
    }

    // ------------------------------------------------------------------ responses

    private void Respond(byte op, uint value, byte[] payload)
    {
        var frame = new byte[8 + payload.Length];
        frame[0] = 0x01;
        frame[1] = op;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2, 2), (ushort)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4, 4), value);
        payload.CopyTo(frame.AsSpan(8));
        Enqueue(frame);
    }

    private void RespondError(byte op, int status)
    {
        // Status is big-endian in the payload: [hi, lo, 0, 0].
        Respond(op, 0, new byte[] { (byte)((status >> 8) & 0xFF), (byte)(status & 0xFF), 0, 0 });
    }

    private void Enqueue(byte[] frame)
    {
        foreach (var b in Slip.Encode(frame))
        {
            _output.Enqueue(b);
        }
    }
}
