using System.Buffers.Binary;
using AlicePC.Firmware.Ports;
using AlicePC.Firmware.Rom;
using Xunit;

namespace AlicePC.Firmware.Tests;

public class ProtocolTests
{
    [Fact]
    public void Request_Layout_IsLittleEndianHeaderPlusData()
    {
        var data = new byte[] { 0x10, 0x20, 0x30 };
        var frame = RomFrames.BuildRequest(RomOp.FlashData, data, 0xEF123456);

        Assert.Equal(0x00, frame[0]);
        Assert.Equal((byte)RomOp.FlashData, frame[1]);
        Assert.Equal(3, BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(2, 2)));
        Assert.Equal(0xEF123456u, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(4, 4)));
        Assert.Equal(data, frame[8..]);
        Assert.Equal(8 + data.Length, frame.Length);
    }

    [Fact]
    public void Checksum_IsXorFromSeed0xEF()
    {
        Assert.Equal(0xEFu, RomFrames.Checksum(ReadOnlySpan<byte>.Empty));
        Assert.Equal(0xEFu, RomFrames.Checksum(new byte[] { 0x01, 0x02, 0x03 })); // 1^2^3 == 0
        Assert.Equal(0xEFu ^ 0xC0u, RomFrames.Checksum(new byte[] { 0xC0 }));
        Assert.Equal(0xEFu ^ 0xFFu ^ 0x00u ^ 0x5Au, RomFrames.Checksum(new byte[] { 0xFF, 0x00, 0x5A }));
    }

    [Fact]
    public void Response_ParsesHeaderValueAndPayload()
    {
        var frame = new byte[8 + 4];
        frame[0] = 0x01;
        frame[1] = (byte)RomOp.FlashData;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2, 2), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4, 4), 0);
        frame[8] = 0x00;
        frame[9] = 0x00;

        Assert.True(RomResponse.TryParse(frame, out var response));
        Assert.Equal((byte)RomOp.FlashData, response.Op);
        Assert.Equal(4, response.Length);
        Assert.True(response.IsOk);
        Assert.Equal(0, response.StatusCode);

        // Error status 0x0107 (checksum) is big-endian in the first two payload bytes.
        frame[8] = 0x01;
        frame[9] = 0x07;
        Assert.True(RomResponse.TryParse(frame, out var error));
        Assert.False(error.IsOk);
        Assert.Equal(0x0107, error.StatusCode);
        Assert.Equal("Checksum error", RomFrames.DescribeStatus(error.StatusCode));
    }

    [Fact]
    public void Response_ParsesMd5StylePayload_WithStatusAfter32Bytes()
    {
        var payload = new byte[36];
        "D41D8CD98F00B204E9800998ECF8427E"u8.CopyTo(payload);
        var frame = new byte[8 + payload.Length];
        frame[0] = 0x01;
        frame[1] = (byte)RomOp.SpiFlashMd5;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2, 2), (ushort)payload.Length);
        payload.CopyTo(frame.AsSpan(8));

        Assert.True(RomResponse.TryParse(frame, out var response));
        Assert.Equal(36, response.Data.Length);
        // The first payload byte here is ASCII 'D' (0x44): status must be read at payload[32], not payload[0].
        Assert.Equal(0, response.Data[32]);
        Assert.Equal(0x44, response.Data[0]);
    }

    [Fact]
    public void Response_RejectsWrongDirectionAndShortFrames()
    {
        Assert.False(RomResponse.TryParse(new byte[] { 0x00, 0x08, 0x00, 0x00, 0, 0, 0, 0 }, out _));
        Assert.False(RomResponse.TryParse(new byte[] { 0x01, 0x08, 0x00, 0x00 }, out _));
    }

    [Fact]
    public void SecurityInfo_ParsesEsp32S3Layout()
    {
        var data = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), 0x0000_0000);
        data[4] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12, 4), 9);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16, 4), 0x0000_0103);

        var info = RomSecurityInfo.Parse(data);
        Assert.Equal(9u, info.ChipId);
        Assert.Equal(0x103u, info.ApiVersion);
        Assert.False(info.SecureBootEnabled);
        Assert.False(info.SecureDownloadEnabled);
        Assert.False(info.FlashEncryptionEnabled);

        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), 1u << 2);
        Assert.True(RomSecurityInfo.Parse(data).SecureDownloadEnabled);

        data[4] = 0x01;
        Assert.True(RomSecurityInfo.Parse(data).FlashEncryptionEnabled);
        data[4] = 0x03; // even number of bits set => encryption disabled
        Assert.False(RomSecurityInfo.Parse(data).FlashEncryptionEnabled);
    }

    [Theory]
    [InlineData("USB Serial Device (COM15)", @"USB\VID_303A&PID_1001&MI_00\7&1A2B3C4D&0&0000", true, false)]
    [InlineData("USB Serial Device (COM16)", @"USB\VID_303A&PID_82A0&MI_00\8&34CE7EA8&0&0000", false, true)]
    [InlineData("USB JTAG/serial debug unit", @"USB\VID_303A&PID_1001\7&1A2B3C4D&0&1", false, false)]
    [InlineData("USB-SERIAL CH340 (COM5)", @"USB\VID_1A86&PID_7523\5&2B3C4D5E&0&1", false, false)]
    [InlineData("Стандартный последовательный порт по соединению Bluetooth (COM13)", @"BTHENUM\{00001101-0000-1000-8000-00805F9B34FB}_LOCALMFG&005D\8&16B96B2C&0&DC0D30108059_C00000000", false, false)]
    [InlineData("COM7", @"USB\VID_303A&PID_1001&MI_00\x", false, false)]
    public void PortLocator_ParsesOnlyEspComPorts(string name, string pnpId, bool isRom, bool isDongle)
    {
        var info = EspPortLocator.Parse(name, pnpId);
        if (!isRom && !isDongle)
        {
            // Either not parsed at all, or parsed but neither ROM nor dongle.
            if (info != null)
            {
                Assert.False(info.IsRom);
                Assert.False(info.IsDongle);
            }
            return;
        }

        Assert.NotNull(info);
        Assert.Equal(isRom, info!.IsRom);
        Assert.Equal(isDongle, info.IsDongle);
        if (isRom) Assert.Equal("COM15", info.ComPort);
        if (isDongle) Assert.Equal("COM16", info.ComPort);
    }

    [Fact]
    public void PortLocator_ExtractsComFromWindowsNames()
    {
        var info = EspPortLocator.Parse("USB Serial Device (COM21)", @"USB\VID_303A&PID_1001&MI_00\abc");
        Assert.NotNull(info);
        Assert.Equal("COM21", info!.ComPort);
        Assert.Equal(0x303A, info.Vid);
        Assert.Equal(0x1001, info.Pid);
    }
}
