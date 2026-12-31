using System.Buffers.Binary;

namespace AlicePC.Firmware.Rom;

/// <summary>ROM bootloader command opcodes (ESP32-S2/S3 family; facts of the public wire protocol).</summary>
public enum RomOp : byte
{
    FlashBegin = 0x02,
    FlashData = 0x03,
    FlashEnd = 0x04,
    MemBegin = 0x05,
    MemEnd = 0x06,
    MemData = 0x07,
    Sync = 0x08,
    WriteReg = 0x09,
    ReadReg = 0x0A,
    SpiSetParams = 0x0B,
    SpiAttach = 0x0D,
    ReadFlashSlow = 0x0E,
    ChangeBaud = 0x0F,
    FlashDeflBegin = 0x10,
    FlashDeflData = 0x11,
    FlashDeflEnd = 0x12,
    SpiFlashMd5 = 0x13,
    GetSecurityInfo = 0x14,
}

/// <summary>Parsed device response frame: [0x01, op, len_u16, value_u32, data...].</summary>
public sealed class RomResponse
{
    public required byte Direction { get; init; }
    public required byte Op { get; init; }
    public required ushort Length { get; init; }
    public required uint Value { get; init; }
    public required byte[] Data { get; init; }

    /// <summary>Status bytes are the first two bytes of the payload; 0x0000 = success.</summary>
    public bool HasStatus => Data.Length >= 2;

    public int StatusCode => Data.Length >= 2 ? (Data[0] << 8) | Data[1] : -1;

    public bool IsOk => HasStatus && Data[0] == 0;

    public static bool TryParse(byte[] frame, out RomResponse response)
    {
        response = null!;
        if (frame.Length < 8 || frame[0] != 0x01)
        {
            return false;
        }

        var len = BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(2, 2));
        var value = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(4, 4));
        var dataLen = frame.Length - 8;
        // Some responses carry trailing garbage; the declared length is authoritative for the payload.
        if (len != dataLen && len > dataLen)
        {
            return false;
        }

        var data = new byte[len];
        Array.Copy(frame, 8, data, 0, len);
        response = new RomResponse
        {
            Direction = frame[0],
            Op = frame[1],
            Length = len,
            Value = value,
            Data = data,
        };
        return true;
    }
}

/// <summary>Request frame: [0x00, op, len_u16, checksum_u32, data...].</summary>
public static class RomFrames
{
    public const int HeaderSize = 8;
    public const uint ChecksumSeed = 0xEF;

    public static byte[] BuildRequest(RomOp op, ReadOnlySpan<byte> data, uint checksum)
    {
        var frame = new byte[HeaderSize + data.Length];
        frame[0] = 0x00;
        frame[1] = (byte)op;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2, 2), (ushort)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4, 4), checksum);
        data.CopyTo(frame.AsSpan(HeaderSize));
        return frame;
    }

    /// <summary>ESP ROM checksum: XOR of all data bytes starting from 0xEF.</summary>
    public static uint Checksum(ReadOnlySpan<byte> data, uint state = ChecksumSeed)
    {
        foreach (var b in data)
        {
            state ^= b;
        }
        return state;
    }

    /// <summary>Human-readable names for ROM/stub result codes (mirrors the documented protocol table).</summary>
    public static string DescribeStatus(int code) => code switch
    {
        0x0000 => "OK",
        0x0100 => "Undefined error",
        0x0101 => "The input parameter is invalid",
        0x0102 => "Failed to malloc memory from system",
        0x0103 => "Failed to send out message",
        0x0104 => "Failed to receive message",
        0x0105 => "The format of the received message is invalid",
        0x0106 => "Message is OK, but the running result is wrong",
        0x0107 => "Checksum error",
        0x0108 => "Flash write error",
        0x0109 => "Flash read error",
        0x010A => "Flash read length error",
        0x010B => "Deflate failed error",
        0x010C => "Deflate Adler32 error",
        0x010D => "Deflate parameter error",
        0x010E => "Invalid RAM binary size",
        0x010F => "Invalid RAM binary address",
        0x0164 => "Invalid parameter",
        0x0165 => "Invalid format",
        0xC000 => "Bad data length",
        0xC100 => "Bad data checksum",
        0xC200 => "Bad blocksize",
        0xC300 => "Invalid command",
        0xC400 => "Failed SPI operation",
        0xC600 => "Not in flash mode",
        0xFF00 => "Command not implemented",
        _ => $"Unknown result 0x{code:X4}",
    };
}

/// <summary>GET_SECURITY_INFO (0x14) payload for ESP32-S3 and later: 20 bytes.</summary>
public sealed class RomSecurityInfo
{
    public required uint Flags { get; init; }
    public required byte FlashCryptCount { get; init; }
    public required byte[] KeyPurposes { get; init; }
    public required uint ChipId { get; init; }
    public required uint ApiVersion { get; init; }

    public bool SecureBootEnabled => (Flags & (1u << 0)) != 0;
    public bool SecureDownloadEnabled => (Flags & (1u << 2)) != 0;
    public bool FlashEncryptionEnabled => (FlashCryptCount != 0) && ((System.Numerics.BitOperations.PopCount(FlashCryptCount) & 1) == 1);

    public static RomSecurityInfo Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 20)
        {
            throw new FlasherException(FlasherErrorCode.ProtocolError,
                $"GET_SECURITY_INFO: expected 20 bytes, got {data.Length}");
        }

        return new RomSecurityInfo
        {
            Flags = BinaryPrimitives.ReadUInt32LittleEndian(data[..4]),
            FlashCryptCount = data[4],
            KeyPurposes = data.Slice(5, 7).ToArray(),
            ChipId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4)),
            ApiVersion = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(16, 4)),
        };
    }
}
