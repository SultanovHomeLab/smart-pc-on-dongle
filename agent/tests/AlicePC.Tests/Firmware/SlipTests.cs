using Xunit;

namespace AlicePC.Firmware.Tests;

public class SlipTests
{
    [Fact]
    public void Encode_EscapesDelimiters_AndFramesWithC0()
    {
        var payload = new byte[] { 0x00, 0xC0, 0xDB, 0xDC, 0xDD, 0xFF, 0xC0, 0xDB };
        var encoded = Slip.Encode(payload);

        Assert.Equal(0xC0, encoded[0]);
        Assert.Equal(0xC0, encoded[^1]);
        // No raw 0xC0 or 0xDB inside the frame body: every delimiter/escape byte is escaped.
        for (var i = 1; i < encoded.Length - 1; i++)
        {
            Assert.NotEqual(0xC0, encoded[i]);
        }
        // Round-trip through TryDecode of the body.
        var decoded = Slip.TryDecode(encoded.AsSpan(1, encoded.Length - 2));
        Assert.Equal(payload, decoded);
    }

    [Fact]
    public void Encode_Decode_RoundTrips_ArbitraryBytes()
    {
        var rng = new Random(12345);
        for (var round = 0; round < 50; round++)
        {
            var payload = new byte[rng.Next(0, 300)];
            rng.NextBytes(payload);
            var encoded = Slip.Encode(payload);
            var decoded = Slip.TryDecode(encoded.AsSpan(1, encoded.Length - 2));
            Assert.Equal(payload, decoded);
        }
    }

    [Fact]
    public void Decoder_SkipsBootLogNoise_AndSplitsFramesAcrossReads()
    {
        var decoder = new SlipDecoder();
        var frame1 = new byte[] { 1, 2, 3, 4 };
        var frame2 = new byte[] { 5, 6, 7 };
        var stream = new List<byte>();
        stream.AddRange("ESP-ROM:esp32s3-20210327\r\nboot:0x21 (DOWNLOAD(USB/UART0))"u8.ToArray());
        stream.AddRange(Slip.Encode(frame1));
        stream.AddRange(Slip.Encode(frame2));

        var collected = new List<byte[]>();
        foreach (var b in stream)
        {
            collected.AddRange(decoder.Feed(new[] { b }));
        }

        Assert.Equal(2, collected.Count);
        Assert.Equal(frame1, collected[0]);
        Assert.Equal(frame2, collected[1]);
    }

    [Fact]
    public void Decoder_IgnoresEmptyFrames()
    {
        var decoder = new SlipDecoder();
        var stream = new byte[] { 0xC0, 0xC0, 0xC0, 0xC0, 0xC0, 0xC0, 0xC0 };
        Assert.Empty(decoder.Feed(stream));
    }

    [Fact]
    public void Decoder_ResynchronisesAfterMalformedEscape()
    {
        var decoder = new SlipDecoder();
        var good = new byte[] { 0x01, 0x08, 0x00, 0x00 };
        var stream = new List<byte> { 0xC0, 0x01, 0x02, 0xDB, 0x00, 0xC0 };
        stream.AddRange(Slip.Encode(good));

        var frames = decoder.Feed(stream.ToArray());
        var frame = Assert.Single(frames);
        Assert.Equal(good, frame);
    }

    [Fact]
    public void Decoder_HandlesAdjacentFrames_WithSharedDelimiter()
    {
        var decoder = new SlipDecoder();
        var a = new byte[] { 0xAA, 0xBB };
        var b = new byte[] { 0xCC };
        var stream = Slip.Encode(a).Concat(Slip.Encode(b)).ToArray();
        var frames = decoder.Feed(stream);
        Assert.Equal(2, frames.Count);
        Assert.Equal(a, frames[0]);
        Assert.Equal(b, frames[1]);
    }

    [Fact]
    public void TryDecode_ReturnsNullForMalformedEscape()
    {
        Assert.Null(Slip.TryDecode(new byte[] { 0x01, 0xDB, 0x00 }));
        Assert.Null(Slip.TryDecode(new byte[] { 0x01, 0xDB }));
    }
}
