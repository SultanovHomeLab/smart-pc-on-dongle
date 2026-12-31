using AlicePC.Agent;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.7.5 (; user decision 31.12 ~01:37): the Status and Update tabs show only the firmware version — no
/// "(proto N)" suffix. The protocol number stays in the status model (<see cref="DongleInfo.Protocol"/>), the logs and
/// the compatibility checks; a null/unknown protocol must not leak a "?" into the user-visible text (the old text was
/// "0.7.2 (proto ?)").
/// </summary>
public class FirmwareDisplayRulesTests
{
    private static DongleInfo Dongle(string? firmware, int? protocol) =>
        new() { Firmware = firmware, Protocol = protocol };

    [Fact]
    public void StatusTab_ShowsVersionOnly_NoProtoSuffix()
    {
        var text = FirmwareDisplayRules.ForStatusTab(Dongle("0.7.3", 2), connected: true);
        Assert.Equal("0.7.3", text);
        Assert.False(text.Contains("proto", StringComparison.OrdinalIgnoreCase), $"Status text still mentions proto: {text}");
        Assert.DoesNotContain("(", text);
        Assert.DoesNotContain("?", text);
    }

    [Fact]
    public void StatusTab_ProtocolNullOrUnknown_DoesNotAddQuestionMark()
    {
        // Previously "0.7.3 (proto ?)" when the dongle did not report proto; now the version alone, for any protocol.
        Assert.Equal("0.7.3", FirmwareDisplayRules.ForStatusTab(Dongle("0.7.3", null), connected: true));
        Assert.Equal("0.7.3", FirmwareDisplayRules.ForStatusTab(Dongle("0.7.3", 99), connected: true));
        Assert.Equal("0.7.3", FirmwareDisplayRules.ForStatusTab(Dongle("0.7.3", 2), connected: true));
    }

    [Fact]
    public void StatusTab_DisconnectedOrNoDongle_IsDash()
    {
        Assert.Equal("—", FirmwareDisplayRules.ForStatusTab(Dongle("0.7.3", 2), connected: false));
        Assert.Equal("—", FirmwareDisplayRules.ForStatusTab(null, connected: true));
    }

    [Fact]
    public void StatusTab_ConnectedDongleWithoutFirmware_IsQuestionMarkOnly()
    {
        var text = FirmwareDisplayRules.ForStatusTab(Dongle(null, 2), connected: true);
        Assert.Equal("?", text);
        Assert.False(text.Contains("proto", StringComparison.OrdinalIgnoreCase), $"Status text still mentions proto: {text}");
        Assert.DoesNotContain("(", text);
    }

    [Fact]
    public void UpdateTab_ShowsVersionOnly_NoProtoSuffix()
    {
        var text = FirmwareDisplayRules.ForUpdateTab(Dongle("0.7.3", 2), connected: true, unknownText: "неизвестно");
        Assert.Equal("0.7.3", text);
        Assert.False(text.Contains("proto", StringComparison.OrdinalIgnoreCase), $"Update text still mentions proto: {text}");
        Assert.DoesNotContain("(", text);
        Assert.DoesNotContain("?", text);
    }

    [Fact]
    public void UpdateTab_ProtocolNullOrUnknown_DoesNotAddQuestionMark()
    {
        Assert.Equal("0.7.3", FirmwareDisplayRules.ForUpdateTab(Dongle("0.7.3", null), connected: true, unknownText: "неизвестно"));
        Assert.Equal("0.7.3", FirmwareDisplayRules.ForUpdateTab(Dongle("0.7.3", 99), connected: true, unknownText: "неизвестно"));
    }

    [Fact]
    public void UpdateTab_UnknownFirmwareOrNotConnected_UsesCallerText()
    {
        Assert.Equal("неизвестно", FirmwareDisplayRules.ForUpdateTab(Dongle(null, 2), connected: true, unknownText: "неизвестно"));
        Assert.Equal("неизвестно", FirmwareDisplayRules.ForUpdateTab(Dongle("0.7.3", 2), connected: false, unknownText: "неизвестно"));
        Assert.Equal("неизвестно", FirmwareDisplayRules.ForUpdateTab(null, connected: true, unknownText: "неизвестно"));
        // v0.7.6 (N4 of the 0.7.5 review): an empty/blank version is "unknown" too — the caller's text, not "?".
        Assert.Equal("неизвестно", FirmwareDisplayRules.ForUpdateTab(Dongle("", 2), connected: true, unknownText: "неизвестно"));
        Assert.Equal("неизвестно", FirmwareDisplayRules.ForUpdateTab(Dongle("   ", 2), connected: true, unknownText: "неизвестно"));
        // The Status tab keeps its own "?" for a connected dongle without a version.
        Assert.Equal("?", FirmwareDisplayRules.ForStatusTab(Dongle("", 2), connected: true));
    }

    [Fact]
    public void Display_DoesNotDependOnProtocol_AndKeepsProtocolInTheModel()
    {
        var dongle = Dongle("0.7.3", null);
        var status = FirmwareDisplayRules.ForStatusTab(dongle, connected: true);
        var update = FirmwareDisplayRules.ForUpdateTab(dongle, connected: true, unknownText: "неизвестно");
        Assert.Equal("0.7.3", status);
        Assert.Equal("0.7.3", update);
        Assert.Null(dongle.Protocol);                 // the model keeps the (missing) protocol value intact
        Assert.Equal("0.7.3", dongle.Firmware);

        var withProto = Dongle("0.7.3", 2);
        Assert.Equal(status, FirmwareDisplayRules.ForStatusTab(withProto, connected: true));
        Assert.Equal(update, FirmwareDisplayRules.ForUpdateTab(withProto, connected: true, unknownText: "неизвестно"));
        Assert.Equal(2, withProto.Protocol);          // ... and the reported protocol is not touched either
    }
}
