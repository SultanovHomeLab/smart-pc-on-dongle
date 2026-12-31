using AlicePC.Firmware.Rom;
using AlicePC.Protocol;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.4.0 (review 0.3.4 N2): DongleHello.ParseFields/HasOta against the real 0.4.2 HELLO line that now carries
/// net/net_ver, against net=0, and against an old (pre-0.4) HELLO without net fields. Extra fields must not break
/// the parser; DongleMessages.ParseHello must extract Net/NetVersion.
/// </summary>
public class DongleHelloTests
{
    private const string Hello042 = "@A|HELLO|fw=0.4.2|proto=2|lamps=4,5,6|wol=1|mac=02A1B2C3D4E5|hid=SPACE|wol_enabled=1|hid_enabled=1|ota=1|net=1|net_ver=1";
    private const string Hello042Net0 = "@A|HELLO|fw=0.4.2|proto=2|lamps=4,5,6|wol=1|mac=02A1B2C3D4E5|hid=SPACE|wol_enabled=1|hid_enabled=1|ota=1|net=0|net_ver=0";
    private const string HelloOld = "@A|HELLO|fw=0.3.4|proto=2|lamps=4,5,6|wol=1|mac=02A1B2C3D4E5|hid=SPACE|wol_enabled=1|hid_enabled=1|ota=1";

    [Fact]
    public void ParseFields_Real042Hello_Net1_ExtractsFwOtaNet()
    {
        var fields = DongleHello.ParseFields(Hello042);
        Assert.Equal("0.4.2", fields["fw"]);
        Assert.Equal("2", fields["proto"]);
        Assert.Equal("1", fields["ota"]);
        Assert.Equal("1", fields["net"]);
        Assert.Equal("1", fields["net_ver"]);
        Assert.Equal("02A1B2C3D4E5", fields["mac"]);
        Assert.True(DongleHello.HasOta(Hello042));
    }

    [Fact]
    public void ParseFields_Real042Hello_Net0_StillExtractsFwOta()
    {
        var fields = DongleHello.ParseFields(Hello042Net0);
        Assert.Equal("0.4.2", fields["fw"]);
        Assert.Equal("1", fields["ota"]);
        Assert.Equal("0", fields["net"]);
        Assert.Equal("0", fields["net_ver"]);
        Assert.True(DongleHello.HasOta(Hello042Net0));
    }

    [Fact]
    public void ParseFields_OldHelloWithoutNet_Works_NoNetKeys()
    {
        var fields = DongleHello.ParseFields(HelloOld);
        Assert.Equal("0.3.4", fields["fw"]);
        Assert.Equal("1", fields["ota"]);
        Assert.False(fields.ContainsKey("net"));
        Assert.False(fields.ContainsKey("net_ver"));
        Assert.True(DongleHello.HasOta(HelloOld));
        Assert.False(DongleHello.HasOta("@A|HELLO|fw=0.2.0|proto=2|lamps=4"));
        Assert.False(DongleHello.HasOta(null));
        Assert.False(DongleHello.HasOta(""));
    }

    [Fact]
    public void ParseFields_ExtraUnknownFields_AreIgnored()
    {
        var line = Hello042 + "|future_field=abc|another=1";
        var fields = DongleHello.ParseFields(line);
        Assert.Equal("0.4.2", fields["fw"]);
        Assert.Equal("1", fields["ota"]);
        Assert.Equal("1", fields["net"]);
        Assert.Equal("abc", fields["future_field"]);
        Assert.True(DongleHello.HasOta(line));
    }

    [Fact]
    public void DongleMessages_ParseHello_ExtractsNetAndNetVersion()
    {
        Assert.True(ProtocolParser.TryParse(Hello042, out var m1));
        var h1 = DongleMessages.ParseHello(m1)!;
        Assert.Equal("0.4.2", h1.FirmwareVersion);
        Assert.True(h1.Ota);
        Assert.True(h1.Net);
        Assert.Equal(1, h1.NetVersion);

        Assert.True(ProtocolParser.TryParse(Hello042Net0, out var m2));
        var h2 = DongleMessages.ParseHello(m2)!;
        Assert.Equal("0.4.2", h2.FirmwareVersion);
        Assert.True(h2.Ota);
        Assert.False(h2.Net);
        Assert.Equal(0, h2.NetVersion);

        Assert.True(ProtocolParser.TryParse(HelloOld, out var m3));
        var h3 = DongleMessages.ParseHello(m3)!;
        Assert.True(h3.Ota);
        Assert.Null(h3.Net);
        Assert.Null(h3.NetVersion);

        // ApplyHello carries net/net_ver into the snapshot (N17: the engine re-checks net=0 and provisions on net=1).
        var snapshot = new DongleSnapshot();
        snapshot.ApplyHello(h2, DateTime.UtcNow);
        Assert.False(snapshot.NetAvailable);
        Assert.Equal(0, snapshot.NetVersion);
        var clone = snapshot.Clone();
        Assert.False(clone.NetAvailable);
        snapshot.ApplyHello(h1, DateTime.UtcNow);
        Assert.True(clone.NetAvailable == false); // Clone is a snapshot, not a live view
        Assert.True(snapshot.NetAvailable);
        Assert.Equal(1, snapshot.NetVersion);
    }
}
