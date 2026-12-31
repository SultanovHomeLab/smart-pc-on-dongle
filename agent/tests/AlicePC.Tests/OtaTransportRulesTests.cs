using AlicePC.Agent;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.7.0: OTA transport rules. OTA over the Wi‑Fi link (AUTH-TCP) is sent only when the HELLO firmware is
/// 0.7.0 or newer (0.5.0–0.6.0 reject OTA over TCP with @A|ERR|cmd=OTA|reason=usb_only); older/unknown firmware keeps
/// the USB-only path (ota_unavailable/usb_required + the UI hint). USB (priority by failover) and the dev tcp(dev)
/// mock are never gated by firmware. Pure rules — no WinForms, no dongle.
/// </summary>
public class OtaTransportRulesTests
{
    [Theory]
    [InlineData("0.7.0", true)]
    [InlineData("0.7.1", true)]
    [InlineData("0.8.0", true)]
    [InlineData("1.0.0", true)]
    [InlineData("0.7.0-rc.1", true)]
    [InlineData("0.7.0-test", true)]
    [InlineData("0.6.0", false)]
    [InlineData("0.6.9", false)]
    [InlineData("0.5.0", false)]
    [InlineData("0.4.2", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("unknown", false)]
    public void OtaOverWifi_RequiresFirmware070OrNewer(string? fw, bool expected) =>
        Assert.Equal(expected, OtaTransportRules.IsOtaOverWifiSupported(fw));

    [Fact]
    public void WifiTransport_IsBlockedOnlyOnOldFirmware()
    {
        Assert.True(OtaTransportRules.IsOtaBlockedOnWifi("wifi", "0.6.0"));
        Assert.True(OtaTransportRules.IsOtaBlockedOnWifi("wifi", "0.5.0"));
        Assert.True(OtaTransportRules.IsOtaBlockedOnWifi("WiFi", "0.6.0"));
        Assert.True(OtaTransportRules.IsOtaBlockedOnWifi("wifi", null));
        Assert.False(OtaTransportRules.IsOtaBlockedOnWifi("wifi", "0.7.0"));
        Assert.False(OtaTransportRules.IsOtaBlockedOnWifi("wifi", "0.7.1"));
        // USB (priority by failover) and the dev mock are never gated by firmware.
        Assert.False(OtaTransportRules.IsOtaBlockedOnWifi("usb", "0.5.0"));
        Assert.False(OtaTransportRules.IsOtaBlockedOnWifi("tcp(dev)", "0.3.1"));
        Assert.False(OtaTransportRules.IsOtaBlockedOnWifi(null, "0.6.0"));
        Assert.False(OtaTransportRules.IsOtaBlockedOnWifi("none", null));
        Assert.Equal("0.7.0", OtaTransportRules.WifiOtaFirmware);
        Assert.Equal("0.5.0", OtaTransportRules.FirstOtaFirmware);
    }

    [Fact]
    public void IsWifiTransport_IsCaseInsensitive()
    {
        Assert.True(OtaTransportRules.IsWifiTransport("wifi"));
        Assert.True(OtaTransportRules.IsWifiTransport("WiFi"));
        Assert.False(OtaTransportRules.IsWifiTransport("usb"));
        Assert.False(OtaTransportRules.IsWifiTransport("tcp(dev)"));
        Assert.False(OtaTransportRules.IsWifiTransport(null));
    }
}
