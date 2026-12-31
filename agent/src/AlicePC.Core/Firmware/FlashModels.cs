using System.Security.Cryptography;

namespace AlicePC.Firmware;

/// <summary>One contiguous flash range to program, with its expected SHA-256 (verified before writing).</summary>
public sealed class FlashSegment
{
    public required string Name { get; init; }
    public required int Offset { get; init; }
    public required byte[] Data { get; init; }
    public string Sha256 { get; init; } = string.Empty;

    public int End => Offset + Data.Length;

    public string ComputeSha256() => Convert.ToHexString(SHA256.HashData(Data)).ToLowerInvariant();
}

/// <summary>Progress snapshot reported by the flasher (percent is over all bytes to write).</summary>
public sealed class FlashProgress
{
    public required string Stage { get; init; }
    public string? Segment { get; init; }
    public long BytesDone { get; init; }
    public long BytesTotal { get; init; }
    public int Percent => BytesTotal <= 0 ? 0 : (int)Math.Clamp(BytesDone * 100 / BytesTotal, 0, 100);
    public TimeSpan Elapsed { get; init; }
    public double BytesPerSecond => Elapsed.TotalSeconds > 0 ? BytesDone / Elapsed.TotalSeconds : 0;
}

/// <summary>Result of a completed flash: how long it took, what was verified.</summary>
public sealed class FlashResult
{
    public required IReadOnlyList<string> SegmentsWritten { get; init; }
    public required long BytesWritten { get; init; }
    public required TimeSpan Duration { get; init; }
    public required TimeSpan EraseDuration { get; init; }
    public required TimeSpan WriteDuration { get; init; }
    public required TimeSpan VerifyDuration { get; init; }
    public required string Md5Bootloader { get; init; }
    public required string Md5PartitionTable { get; init; }
    public required string Md5App { get; init; }
    public double BytesPerSecond => Duration.TotalSeconds > 0 ? BytesWritten / Duration.TotalSeconds : 0;
}

/// <summary>Identity of the chip found behind the ROM port.</summary>
public sealed class RomChipInfo
{
    public required string ChipName { get; init; }
    public required uint ChipId { get; init; }
    public required uint ApiVersion { get; init; }
    public required uint Flags { get; init; }
    public required byte FlashCryptCount { get; init; }
    public required string Mac { get; init; }
    public required string Port { get; init; }
}
