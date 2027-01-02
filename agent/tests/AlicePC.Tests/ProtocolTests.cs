using System.Text;
using AlicePC.Protocol;
using Xunit;

namespace AlicePC.Tests;

public class ProtocolTests
{
    [Fact]
    public void Constants_MatchProtocolV2Document()
    {
        Assert.Equal("@A|", ProtocolConstants.Prefix);
        Assert.Equal(192, ProtocolConstants.MaxFrameBytes);
        Assert.Equal(2, ProtocolConstants.ProtocolVersion);
        Assert.Equal(5, ProtocolConstants.HeartbeatSeconds);
        Assert.Equal(20, ProtocolConstants.HeartbeatTimeoutSeconds);
        Assert.Equal(120, ProtocolConstants.WakePendingSeconds);
        Assert.Equal(30, ProtocolConstants.HelloRepeatSeconds);
        Assert.Equal(new[] { "SPACE", "ESC", "RCLICK", "NONE" }, ProtocolConstants.HidKeys);
    }

    [Fact]
    public void LineAssembler_SplitsCrLfAndLf_HandlesPartialReads()
    {
        var assembler = new LineAssembler();
        var first = assembler.Feed(Encoding.UTF8.GetBytes("I (1) boot\r\n@A|HELLO|fw=0.2.0\npartial"));
        Assert.Equal(2, first.Count);
        Assert.Equal("I (1) boot", first[0].Text);
        Assert.Equal("@A|HELLO|fw=0.2.0", first[1].Text);
        Assert.All(first, l => Assert.False(l.Overflow));

        var second = assembler.Feed(Encoding.UTF8.GetBytes(" tail\n"));
        Assert.Single(second);
        Assert.Equal("partial tail", second[0].Text);
    }

    [Fact]
    public void LineAssembler_HandlesCjkAndGarbageWithoutThrowing()
    {
        var assembler = new LineAssembler();
        var bytes = Encoding.UTF8.GetBytes("中文 лог テスト\n\u0001\u0002garbage\n");
        var lines = assembler.Feed(bytes);
        Assert.Equal(2, lines.Count);
        Assert.Equal("中文 лог テスト", lines[0].Text);
        Assert.False(ProtocolParser.TryParse(lines[0].Text, out _));
        Assert.False(ProtocolParser.TryParse(lines[1].Text, out _));
    }

    [Fact]
    public void LineAssembler_TruncatesOverlongLines_AndRecoversOnNextLine()
    {
        var assembler = new LineAssembler(64);
        var payload = new string('a', 100) + "\n@A|HELLO|fw=0.2.0\n";
        var lines = assembler.Feed(Encoding.UTF8.GetBytes(payload));
        Assert.Equal(2, lines.Count);
        Assert.True(lines[0].Overflow);
        Assert.Equal(64, lines[0].Text.Length);
        Assert.False(lines[1].Overflow);
        Assert.Equal("@A|HELLO|fw=0.2.0", lines[1].Text);
        Assert.True(ProtocolParser.TryParse(lines[1].Text, out _));
    }

    [Fact]
    public void Parser_ParsesHelloStateEventsConfigAndErr()
    {
        Assert.True(ProtocolParser.TryParse("@A|HELLO|fw=0.2.0|proto=2|lamps=4,5,6|wol=1|mac=02A1B2C3D4E5|hid=SPACE|wol_enabled=1|hid_enabled=1", out var hello));
        Assert.Equal("HELLO", hello.Kind);
        Assert.Equal("0.2.0", hello.Get("fw"));
        Assert.Equal("02A1B2C3D4E5", hello.Get("mac"));

        Assert.True(ProtocolParser.TryParse("@A|STATE|pc=1|pending=0|sel=6|lamps=4:0,5:0,6:1", out var state));
        Assert.Equal("STATE", state.Kind);
        Assert.Equal(1, state.GetInt("pc"));
        Assert.Equal("4:0,5:0,6:1", state.Get("lamps"));

        Assert.True(ProtocolParser.TryParse("@A|EV|MAIN_OFF|sel=6", out var mainOff));
        Assert.Equal("EV", mainOff.Kind);
        Assert.Equal("MAIN_OFF", mainOff.Event);
        Assert.Equal(6, mainOff.GetInt("sel"));

        Assert.True(ProtocolParser.TryParse("@A|EV|WAKE|wol=1|hid=0|hid_mounted=1|reason=cmd", out var wake));
        Assert.Equal("WAKE", wake.Event);
        Assert.Equal("cmd", wake.Get("reason"));

        Assert.True(ProtocolParser.TryParse("@A|EV|FACTORY_RESET|reason=button", out var reset));
        Assert.Equal("FACTORY_RESET", reset.Event);
        Assert.Equal("button", reset.Get("reason"));

        Assert.True(ProtocolParser.TryParse("@A|CONFIG|ok|wol=1|mac=02A1B2C3D4E5|hid=SPACE|wol_enabled=1|hid_enabled=1", out var config));
        Assert.Equal("CONFIG", config.Kind);
        Assert.Equal("ok", config.Status);

        Assert.True(ProtocolParser.TryParse("@A|ERR|cmd=CONFIG|reason=bad_mac", out var err));
        Assert.Equal("ERR", err.Kind);
        Assert.Equal("CONFIG", err.Get("cmd"));
        Assert.Equal("bad_mac", err.Get("reason"));
    }

    [Fact]
    public void Parser_IgnoresUnknownFieldsAndMalformedTokens()
    {
        Assert.True(ProtocolParser.TryParse("@A|HELLO|fw=0.2.0|garbage|proto=2|future_field=x|bad=|", out var msg));
        Assert.Equal("0.2.0", msg.Get("fw"));
        Assert.Equal("2", msg.Get("proto"));
        Assert.Equal("x", msg.Get("future_field"));
        Assert.False(msg.Fields.ContainsKey("garbage"));
        Assert.False(msg.Fields.ContainsKey("bad"));
    }

    [Fact]
    public void Parser_ParsesUnknownEventForTolerantHandling()
    {
        Assert.True(ProtocolParser.TryParse("@A|EV|SOMETHING_NEW|x=1", out var msg));
        Assert.Equal("SOMETHING_NEW", msg.Event);
        Assert.Equal("1", msg.Get("x"));

        Assert.True(ProtocolParser.TryParse("@A|FUTURE_KIND|a=b", out var future));
        Assert.Equal("FUTURE_KIND", future.Kind);
        Assert.Equal("b", future.Get("a"));
    }

    [Fact]
    public void Parser_RejectsNonProtocolOversizeAndMalformedLines()
    {
        Assert.False(ProtocolParser.TryParse("I (1) dongle log", out _));
        Assert.False(ProtocolParser.TryParse("", out _));
        Assert.False(ProtocolParser.TryParse("@A|", out _));
        Assert.False(ProtocolParser.TryParse("@A|EV", out _));

        var oversize = "@A|HELLO|fw=0.2.0|" + new string('x', 200);
        Assert.True(ProtocolParser.IsProtocolLine(oversize));
        Assert.False(ProtocolParser.TryParse(oversize, out _));

        var exactly192 = "@A|HELLO|fw=" + new string('x', 192 - "@A|HELLO|fw=".Length);
        Assert.Equal(192, exactly192.Length);
        Assert.True(ProtocolParser.TryParse(exactly192, out _));

        Assert.False(ProtocolParser.TryParse("@A|HELLO|agent=тест", out _)); // non-ASCII protocol frame
        Assert.False(ProtocolParser.TryParse(" @A|HELLO", out _));
    }

    [Fact]
    public void Out_FormatsExactWireFormat()
    {
        // v0.7.14: the HELLO advertises the dongle ring journal (firmware 0.7.7+); older firmware ignores
        // the extra field. Protocol v2 is otherwise unchanged.
        Assert.Equal("@A|HELLO|agent=0.1.0|journal=1", ProtocolOut.Hello("0.1.0"));
        Assert.Equal("@A|HELLO|agent=0.1.0-test-evil|journal=1", ProtocolOut.Hello("0.1.0 test|evil"));
        Assert.Equal("@A|HELLO|agent=0.1.0|journal=1", ProtocolOut.Hello("|0.1.0|"));
        Assert.Equal("@A|HELLO|agent=0|journal=1", ProtocolOut.Hello("|||"));
        Assert.Equal(24, ProtocolOut.SanitizeVersion(new string('9', 40)).Length);
        Assert.Equal("@A|GET", ProtocolOut.Get);
        Assert.Equal("@A|STATE|ON", ProtocolOut.State(true));
        Assert.Equal("@A|STATE|OFF", ProtocolOut.State(false));
        Assert.Equal("@A|TEST|WOL", ProtocolOut.TestWol);
        Assert.Equal("@A|TEST|HID", ProtocolOut.TestHid);
        Assert.Equal(
            "@A|CONFIG|WOL_MAC=02A1B2C3D4E5|HID_KEY=SPACE|WOL_ENABLED=1|HID_ENABLED=1",
            ProtocolOut.Config("02A1B2C3D4E5", "SPACE", true, true));
        Assert.Equal(
            "@A|CONFIG|HID_KEY=NONE|WOL_ENABLED=0|HID_ENABLED=0",
            ProtocolOut.Config("", "NONE", false, false));
        Assert.Equal(
            "@A|CONFIG|WOL_MAC=02A1B2C3D4E5|HID_KEY=RCLICK|WOL_ENABLED=0|HID_ENABLED=1",
            ProtocolOut.Config("02A1B2C3D4E5", "RCLICK", false, true));
    }

    [Theory]
    [InlineData("02A1B2C3D4E5", "02A1B2C3D4E5")]
    [InlineData("02-a1-b2-c3-d4-e5", "02A1B2C3D4E5")]
    [InlineData("02:A1:B2:C3:D4:E5", "02A1B2C3D4E5")]
    [InlineData(" 02-A1-B2-C3-D4-E5 ", "02A1B2C3D4E5")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    public void Mac_NormalizesValidFormats(string input, string expected)
    {
        Assert.True(ProtocolValues.TryNormalizeMac(input, out var mac));
        Assert.Equal(expected, mac);
    }

    [Theory]
    [InlineData("02A1B2C3D4E")]
    [InlineData("02A1B2C3D4E5FF")]
    [InlineData("02A1B2C3D4EZ")]
    [InlineData("02-A1-B2-C3-D4-E5-00")]
    [InlineData("04-D4-C4-4B-2F")]
    public void Mac_RejectsInvalidFormats(string input)
    {
        Assert.False(ProtocolValues.TryNormalizeMac(input, out _));
    }

    [Theory]
    [InlineData("space", "SPACE")]
    [InlineData("Esc", "ESC")]
    [InlineData("rclick", "RCLICK")]
    [InlineData("NONE", "NONE")]
    public void HidKey_NormalizesKnownKeys(string input, string expected)
    {
        Assert.True(ProtocolValues.TryNormalizeHidKey(input, out var key));
        Assert.Equal(expected, key);
    }

    [Theory]
    [InlineData("ENTER")]
    [InlineData("RIGHT_CLICK")]
    [InlineData("")]
    public void HidKey_RejectsUnknownKeys(string input)
    {
        Assert.False(ProtocolValues.TryNormalizeHidKey(input, out _));
    }

    [Theory]
    [InlineData("Hibernate", "hibernate")]
    [InlineData("sleep", "sleep")]
    [InlineData("SHUTDOWN", "shutdown")]
    [InlineData("none", "none")]
    public void Action_NormalizesKnownActions(string input, string expected)
    {
        Assert.True(ProtocolValues.TryNormalizeAction(input, out var action));
        Assert.Equal(expected, action);
    }

    [Theory]
    [InlineData("COM5", "COM5")]
    [InlineData("com12", "COM12")]
    [InlineData("\\\\.\\COM7", "COM7")]
    [InlineData("", "")]
    public void ComPort_NormalizesValidNames(string input, string expected)
    {
        Assert.True(ProtocolValues.TryNormalizeComPort(input, out var port));
        Assert.Equal(expected, port);
    }

    [Theory]
    [InlineData("COM0")]
    [InlineData("COM257")]
    [InlineData("COM")]
    [InlineData("LPT1")]
    [InlineData("COM5;evil")]
    public void ComPort_RejectsInvalidNames(string input)
    {
        Assert.False(ProtocolValues.TryNormalizeComPort(input, out _));
    }

    [Fact]
    public void MacDisplayFormatting_Works()
    {
        Assert.Equal("02-A1-B2-C3-D4-E5", ProtocolValues.FormatMacForDisplay("02A1B2C3D4E5"));
        Assert.Equal("02-A1-B2-C3-D4-E5", ProtocolValues.FormatMacForDisplay("02-a1-b2-c3-d4-e5"));
        Assert.Equal("02-A1-B2-C3-D4-E5", ProtocolValues.FormatMacForDisplay("02:A1:B2:C3:D4:E5"));
        Assert.Equal(string.Empty, ProtocolValues.FormatMacForDisplay(""));
        Assert.Equal("garbage", ProtocolValues.FormatMacForDisplay("garbage"));
    }

    [Fact]
    public void DongleMessages_ParseHelloAndState()
    {
        Assert.True(ProtocolParser.TryParse("@A|HELLO|fw=0.2.0|proto=2|lamps=4,5,6|wol=1|mac=-|hid=SPACE|wol_enabled=1|hid_enabled=0", out var helloMsg));
        var hello = DongleMessages.ParseHello(helloMsg);
        Assert.NotNull(hello);
        Assert.Equal("0.2.0", hello!.FirmwareVersion);
        Assert.Equal(2, hello.Protocol);
        Assert.Equal(new[] { 4, 5, 6 }, hello.Lamps);
        Assert.True(hello.WolAvailable);
        Assert.Equal(string.Empty, hello.Mac);
        Assert.Equal("SPACE", hello.HidKey);
        Assert.True(hello.WolEnabled);
        Assert.False(hello.HidEnabled);
        Assert.Equal(helloMsg.Raw, hello.Raw);

        Assert.True(ProtocolParser.TryParse("@A|STATE|pc=1|pending=0|sel=6|lamps=4:0,5:1,6:1", out var stateMsg));
        var state = DongleMessages.ParseState(stateMsg);
        Assert.NotNull(state);
        Assert.True(state!.Pc);
        Assert.False(state.Pending);
        Assert.Equal(6, state.Selected);
        Assert.False(state.LampsOn[4]);
        Assert.True(state.LampsOn[5]);
        Assert.True(state.LampsOn[6]);
    }

    [Fact]
    public void DongleMessages_ToleratesInvalidAndUnknownFields()
    {
        Assert.True(ProtocolParser.TryParse("@A|HELLO|fw=0.2.0|proto=abc|lamps=4,5,5,x,99999,0|wol=2|mac=ZZ|hid=ENTER|wol_enabled=|hid_enabled=1", out var msg));
        var hello = DongleMessages.ParseHello(msg);
        Assert.NotNull(hello);
        Assert.Null(hello!.Protocol);
        Assert.Equal(new[] { 4, 5 }, hello.Lamps);
        Assert.Null(hello.WolAvailable);
        Assert.Null(hello.Mac);
        Assert.Null(hello.HidKey);
        Assert.Null(hello.WolEnabled);
        Assert.True(hello.HidEnabled);

        Assert.True(ProtocolParser.TryParse("@A|STATE|pc=x|pending=1|sel=abc|lamps=4:1,5:2,6:,bad,7:0", out var stateMsg));
        var state = DongleMessages.ParseState(stateMsg);
        Assert.NotNull(state);
        Assert.Null(state!.Pc);
        Assert.True(state.Pending);
        Assert.Null(state.Selected);
        Assert.True(state.LampsOn[4]);
        Assert.False(state.LampsOn[7]);
        Assert.False(state.LampsOn.ContainsKey(5));
        Assert.False(state.LampsOn.ContainsKey(6));
    }

    [Fact]
    public void DongleMessages_ParseWakeConfigAndConfigAck()
    {
        Assert.True(ProtocolParser.TryParse("@A|EV|WAKE|wol=1|hid=1|hid_mounted=1|reason=test", out var wakeMsg));
        var wake = DongleMessages.ParseWake(wakeMsg);
        Assert.NotNull(wake);
        Assert.True(wake!.WolSent);
        Assert.True(wake.HidSent);
        Assert.True(wake.HidMounted);
        Assert.Equal("test", wake.Reason);

        Assert.True(ProtocolParser.TryParse("@A|CONFIG|ok|wol=1|mac=02A1B2C3D4E5|hid=ESC|wol_enabled=0|hid_enabled=1", out var ackMsg));
        var ack = DongleMessages.ParseConfigAck(ackMsg);
        Assert.NotNull(ack);
        Assert.Equal("02A1B2C3D4E5", ack!.Mac);
        Assert.Equal("ESC", ack.HidKey);
        Assert.False(ack.WolEnabled);
        Assert.True(ack.HidEnabled);

        Assert.True(ProtocolParser.TryParse("@A|CONFIG|ok|mac=-", out var ackMsg2));
        Assert.Equal(string.Empty, DongleMessages.ParseConfigAck(ackMsg2)!.Mac);
        Assert.True(ProtocolParser.TryParse("@A|CONFIG|err|x=1", out var notOk));
        Assert.Null(DongleMessages.ParseConfigAck(notOk));
    }

    [Fact]
    public void Snapshot_AppliesHelloStateAndConfigAck_AndClonesIndependently()
    {
        var snapshot = new DongleSnapshot();
        var now = DateTime.UtcNow;
        snapshot.ApplyHello(new HelloInfo
        {
            FirmwareVersion = "0.2.0",
            Protocol = 2,
            Lamps = new[] { 4, 5, 6 },
            WolAvailable = true,
            Mac = "02A1B2C3D4E5",
            HidKey = "SPACE",
            WolEnabled = true,
            HidEnabled = true,
        }, now);
        snapshot.ApplyState(new StateInfo
        {
            Pc = true,
            Pending = false,
            Selected = 6,
            LampsOn = new Dictionary<int, bool> { [4] = false, [5] = false, [6] = true },
        }, now);

        Assert.True(snapshot.HasHello);
        Assert.Equal(now, snapshot.HelloAtUtc);
        Assert.Equal(now, snapshot.StateAtUtc);
        Assert.Equal(6, snapshot.Selected);

        var clone = snapshot.Clone();
        clone.Lamps.Add(7);
        clone.LampsOn[4] = true;
        clone.Selected = 4;
        Assert.Equal(new[] { 4, 5, 6 }, snapshot.Lamps);
        Assert.False(snapshot.LampsOn[4]);
        Assert.Equal(6, snapshot.Selected);

        snapshot.ApplyConfigAck(new ConfigAckInfo { Mac = "AABBCCDDEEFF", HidKey = "ESC", WolEnabled = false, HidEnabled = false, WolAvailable = true });
        Assert.Equal("AABBCCDDEEFF", snapshot.Mac);
        Assert.Equal("ESC", snapshot.HidKey);
        Assert.False(snapshot.WolEnabled);
        Assert.False(snapshot.HidEnabled);
    }

    [Fact]
    public void Snapshot_ApplyState_ReplacesLampStatesWhenEmptyDictionaryReported()
    {
        var snapshot = new DongleSnapshot();
        snapshot.ApplyState(new StateInfo { Pc = true, Selected = 4, LampsOn = new Dictionary<int, bool> { [4] = true, [5] = false } }, DateTime.UtcNow);
        snapshot.ApplyState(new StateInfo { Pc = false, Selected = 4, LampsOn = new Dictionary<int, bool>() }, DateTime.UtcNow);
        Assert.Empty(snapshot.LampsOn);
        Assert.False(snapshot.Pc);
    }
}
