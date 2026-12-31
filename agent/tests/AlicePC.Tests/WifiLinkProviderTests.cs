using System.Net;
using System.Net.Sockets;
using AlicePC.Config;
using AlicePC.Connectivity;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.4.0: WifiLinkProvider (manual host first, discovery fallback, AUTH, cooldowns) and
/// FailoverLinkProvider (USB first, exactly one active transport), using the AUTH-capable mock dongle.
/// </summary>
public class WifiLinkProviderTests
{
    private const string Token = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    private const string OtherToken = "ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100";

    private static AgentConfig Config(bool enabled, string host, int port, string token) => new()
    {
        Version = 3,
        Wifi = new WifiConfig { Enabled = enabled, Host = host, Port = port, Token = token },
    };

    private static WifiLinkProvider Provider(WifiLinkProvider.DiscoverDelegate? discover = null) =>
        new(discoveryTimeoutMs: 250, connectTimeoutMs: 400, authStepTimeoutMs: 900, discover: discover);

    private static int FreeTcpPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    [Fact]
    public void TryOpen_Disabled_ReturnsNull_AndDoesNotDiscover()
    {
        var discoveries = 0;
        var provider = Provider((_, _, _) =>
        {
            discoveries++;
            return Task.FromResult<IReadOnlyList<DiscoveredDongle>>(Array.Empty<DiscoveredDongle>());
        });

        var channel = provider.TryOpen(Config(false, "127.0.0.1", 3232, Token), CancellationToken.None);

        Assert.Null(channel);
        Assert.Equal(0, discoveries);
        Assert.Equal("disabled", provider.WifiSnapshot.State);
        Assert.True(provider.WifiSnapshot.TokenConfigured);
    }

    [Fact]
    public void TryOpen_NoToken_ReturnsNull_StateTokenMissing_NoNetwork()
    {
        var discoveries = 0;
        var provider = Provider((_, _, _) =>
        {
            discoveries++;
            return Task.FromResult<IReadOnlyList<DiscoveredDongle>>(Array.Empty<DiscoveredDongle>());
        });

        var channel = provider.TryOpen(Config(true, "127.0.0.1", 3232, ""), CancellationToken.None);

        Assert.Null(channel);
        Assert.Equal(0, discoveries);
        Assert.Equal("token_missing", provider.WifiSnapshot.State);
        Assert.False(provider.WifiSnapshot.TokenConfigured);
    }

    [Fact]
    public async Task TryOpen_ManualHost_CorrectToken_Connects_WithoutDiscovery()
    {
        await using var mock = new MockDongle();
        mock.WifiToken = Token;
        mock.Net = true;
        mock.Start();
        var discoveries = 0;
        var provider = Provider((_, _, _) =>
        {
            discoveries++;
            return Task.FromResult<IReadOnlyList<DiscoveredDongle>>(Array.Empty<DiscoveredDongle>());
        });

        var channel = provider.TryOpen(Config(true, "127.0.0.1", mock.Port, Token), CancellationToken.None);

        Assert.NotNull(channel);
        channel!.Dispose();
        Assert.Equal(1, mock.AuthOkCount);
        Assert.Equal(1, mock.ProofReceivedCount);
        Assert.Equal(0, discoveries);
        var snapshot = provider.WifiSnapshot;
        Assert.Equal("connected", snapshot.State);
        Assert.Equal("manual", snapshot.Mode);
        Assert.Equal($"127.0.0.1:{mock.Port}", snapshot.Address);
        Assert.True(snapshot.TokenConfigured);
        Assert.DoesNotContain(Token, provider.LastAttemptDetail ?? string.Empty);
        Assert.DoesNotContain(Token, snapshot.Detail ?? string.Empty);
    }

    [Fact]
    public async Task TryOpen_WrongToken_AuthFailed_NoProofSent_ThenCooldown()
    {
        await using var mock = new MockDongle();
        mock.WifiToken = Token;
        mock.Net = true;
        mock.Start();
        var provider = Provider((_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredDongle>>(Array.Empty<DiscoveredDongle>()));

        var channel = provider.TryOpen(Config(true, "127.0.0.1", mock.Port, OtherToken), CancellationToken.None);

        Assert.Null(channel);
        // Wrong token is detected on server_proof: the dongle never receives a proof and its rate-limit counter stays 0.
        Assert.Equal(1, mock.AuthConnectCount);
        Assert.Equal(0, mock.ProofReceivedCount);
        Assert.Equal(0, mock.AuthFailCount);
        var snapshot = provider.WifiSnapshot;
        Assert.Equal("auth_failed", snapshot.State);
        Assert.NotNull(snapshot.RetryAfterUtc);
        Assert.True(snapshot.RetryAfterUtc > DateTime.UtcNow.AddSeconds(8), "auth_failed cooldown should be ~15 s");
        Assert.DoesNotContain(OtherToken, provider.LastAttemptDetail ?? string.Empty);
        Assert.DoesNotContain(OtherToken, snapshot.Detail ?? string.Empty);

        // Within the cooldown the provider must not touch the network again (no AUTH storm / IP block).
        var second = provider.TryOpen(Config(true, "127.0.0.1", mock.Port, OtherToken), CancellationToken.None);
        Assert.Null(second);
        Assert.Equal(1, mock.AuthConnectCount);
        // v0.6.0 (B1): during the cooldown the last REAL attempt detail is kept (the old "Wi‑Fi cooldown" overwrite made
        // the detail alternate and the engine log "DONGLE search …" on every attempt); the attempt itself was skipped.
        Assert.DoesNotContain("cooldown", provider.LastAttemptDetail, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("wifi auth_failed:", provider.LastAttemptDetail);
    }

    [Fact]
    public async Task TryOpen_ManualHostFails_FallsBackToDiscovery()
    {
        await using var mock = new MockDongle();
        mock.WifiToken = Token;
        mock.Net = true;
        mock.Start();
        var closedPort = FreeTcpPort();
        var discoverPorts = new List<int>();
        var provider = Provider((port, _, _) =>
        {
            discoverPorts.Add(port);
            return Task.FromResult<IReadOnlyList<DiscoveredDongle>>(new[]
            {
                new DiscoveredDongle("AlicePC-TEST", "127.0.0.1", mock.Port, "0.4.2", 2, false, true),
            });
        });

        var channel = provider.TryOpen(Config(true, "127.0.0.1", closedPort, Token), CancellationToken.None);

        Assert.NotNull(channel);
        channel!.Dispose();
        Assert.Equal(1, mock.AuthOkCount);
        Assert.Single(discoverPorts);
        Assert.Equal(closedPort, discoverPorts[0]);
        Assert.Equal($"127.0.0.1:{mock.Port}", provider.WifiSnapshot.Address);
        Assert.Equal("AlicePC-TEST", provider.WifiSnapshot.Name);
        Assert.Equal("connected", provider.WifiSnapshot.State);
    }

    [Fact]
    public async Task TryOpen_AutoDiscovery_ConnectsToFoundDongle()
    {
        await using var mock = new MockDongle();
        mock.WifiToken = Token;
        mock.Net = true;
        mock.Start();
        var provider = Provider((_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredDongle>>(new[]
        {
            new DiscoveredDongle("AlicePC-AUTO", "127.0.0.1", mock.Port, "0.4.2", 2, false, true),
        }));

        var channel = provider.TryOpen(Config(true, string.Empty, 3232, Token), CancellationToken.None);

        Assert.NotNull(channel);
        channel!.Dispose();
        Assert.Equal(1, mock.AuthOkCount);
        Assert.Equal("auto", provider.WifiSnapshot.Mode);
        Assert.Equal("connected", provider.WifiSnapshot.State);
        Assert.Equal($"127.0.0.1:{mock.Port}", provider.WifiSnapshot.Address);
    }

    [Fact]
    public void TryOpen_NoDevice_StateNoDevice_CooldownSkipsSecondAttempt()
    {
        var closedPort = FreeTcpPort();
        var discoveries = 0;
        var provider = Provider((_, _, _) =>
        {
            discoveries++;
            return Task.FromResult<IReadOnlyList<DiscoveredDongle>>(Array.Empty<DiscoveredDongle>());
        });

        var channel = provider.TryOpen(Config(true, "127.0.0.1", closedPort, Token), CancellationToken.None);
        Assert.Null(channel);
        Assert.Equal(1, discoveries);
        var snapshot = provider.WifiSnapshot;
        Assert.Equal("no_device", snapshot.State);
        Assert.NotNull(snapshot.RetryAfterUtc);
        Assert.Equal("manual", snapshot.Mode);

        Assert.Null(provider.TryOpen(Config(true, "127.0.0.1", closedPort, Token), CancellationToken.None));
        Assert.Equal(1, discoveries);
        // v0.6.0 (B1): skipped by the cooldown; the last real detail is kept (no "Wi‑Fi cooldown" overwrite → the engine
        // log stays quiet while the same failure repeats).
        Assert.DoesNotContain("cooldown", provider.LastAttemptDetail, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("wifi no_device:", provider.LastAttemptDetail);
    }

    [Fact]
    public async Task TryOpen_UsbPriority_StateUsbPriority_NoDiscovery_Cooldown5s()
    {
        await using var mock = new MockDongle();
        mock.WifiToken = Token;
        mock.Net = true;
        mock.UsbMounted = true;
        mock.Start();
        var discoveries = 0;
        var provider = Provider((_, _, _) =>
        {
            discoveries++;
            return Task.FromResult<IReadOnlyList<DiscoveredDongle>>(Array.Empty<DiscoveredDongle>());
        });
        var before = DateTime.UtcNow;

        var channel = provider.TryOpen(Config(true, "127.0.0.1", mock.Port, Token), CancellationToken.None);

        Assert.Null(channel);
        Assert.Equal(0, discoveries); // USB mounted: do not run discovery
        var snapshot = provider.WifiSnapshot;
        Assert.Equal("usb_priority", snapshot.State);
        Assert.True(snapshot.RetryAfterUtc >= before.AddSeconds(4), "usb_priority cooldown should be ~5 s");
        Assert.True(snapshot.RetryAfterUtc <= before.AddSeconds(8), "usb_priority cooldown should be ~5 s");
        Assert.Equal(1, mock.AuthConnectCount);
    }

    [Fact]
    public async Task TryOpen_DongleWithoutToken_StateTokenMissing_Cooldown()
    {
        await using var mock = new MockDongle();
        mock.WifiToken = "";
        mock.Net = true;
        mock.Start();
        var provider = Provider((_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredDongle>>(Array.Empty<DiscoveredDongle>()));

        var channel = provider.TryOpen(Config(true, "127.0.0.1", mock.Port, Token), CancellationToken.None);

        Assert.Null(channel);
        Assert.Equal("token_missing", provider.WifiSnapshot.State);
        Assert.NotNull(provider.WifiSnapshot.RetryAfterUtc);
        Assert.True(provider.WifiSnapshot.RetryAfterUtc > DateTime.UtcNow.AddSeconds(10));
    }

    [Fact]
    public async Task TryOpen_DongleBusy_StateBusy_Cooldown8s()
    {
        await using var mock = new MockDongle();
        mock.WifiToken = Token;
        mock.RejectAuthReason = "busy";
        mock.Start();
        var provider = Provider((_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredDongle>>(Array.Empty<DiscoveredDongle>()));
        var before = DateTime.UtcNow;

        var channel = provider.TryOpen(Config(true, "127.0.0.1", mock.Port, Token), CancellationToken.None);

        Assert.Null(channel);
        Assert.Equal("busy", provider.WifiSnapshot.State);
        Assert.True(provider.WifiSnapshot.RetryAfterUtc >= before.AddSeconds(6), "busy cooldown should be ~8 s");
        Assert.True(provider.WifiSnapshot.RetryAfterUtc <= before.AddSeconds(11), "busy cooldown should be ~8 s");
    }

    [Fact]
    public async Task TryOpen_DiscoveryIgnoresCandidateWhenManualCandidateAlreadyTried()
    {
        // Discovery may return the same endpoint as the manual host; the candidate must not be tried twice.
        await using var mock = new MockDongle();
        mock.WifiToken = Token;
        mock.Net = true;
        mock.Start();
        var provider = Provider((_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredDongle>>(new[]
        {
            new DiscoveredDongle("AlicePC-DUP", "127.0.0.1", mock.Port, "0.4.2", 2, false, true),
        }));

        var channel = provider.TryOpen(Config(true, "127.0.0.1", mock.Port, Token), CancellationToken.None);

        Assert.NotNull(channel);
        channel!.Dispose();
        Assert.Equal(1, mock.AuthConnectCount);
        Assert.Equal(1, mock.AuthOkCount);
    }

    // ------------------------------------------------------------------ FailoverLinkProvider

    private sealed class FakeUsbProvider : IDongleLinkProvider
    {
        public Func<CancellationToken, IByteChannel?>? Open { get; set; }
        public string? LastAttemptDetail { get; set; } = "no USB dongle";
        public string TransportName => "usb";
        public IByteChannel? TryOpen(AgentConfig config, CancellationToken ct) => Open?.Invoke(ct);
    }

    [Fact]
    public async Task Failover_UsbAvailable_Wins_AndWifiIsNotTouched()
    {
        // USB side: a plain (non-AUTH) mock; Wi‑Fi side: an AUTH mock that must not be contacted at all.
        await using var usbMock = new MockDongle();
        usbMock.Start();
        await using var wifiMock = new MockDongle();
        wifiMock.WifiToken = Token;
        wifiMock.Net = true;
        wifiMock.Start();
        var usb = new FakeUsbProvider { Open = _ => TcpChannel.TryOpen("127.0.0.1", usbMock.Port, 400, CancellationToken.None) };
        var wifi = Provider((_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredDongle>>(new[]
        {
            new DiscoveredDongle("AlicePC-WIFI", "127.0.0.1", wifiMock.Port, "0.4.2", 2, false, true),
        }));
        var failover = new FailoverLinkProvider(usb, wifi);

        var channel = failover.TryOpen(Config(true, "127.0.0.1", wifiMock.Port, Token), CancellationToken.None);

        Assert.NotNull(channel);
        Assert.Equal("usb", failover.TransportName);
        channel!.Dispose();
        Assert.Equal(0, wifiMock.AuthConnectCount);
        Assert.Equal(0, wifiMock.ConnectionCount);
    }

    [Fact]
    public async Task Failover_UsbUnavailable_UsesWifi()
    {
        await using var wifiMock = new MockDongle();
        wifiMock.WifiToken = Token;
        wifiMock.Net = true;
        wifiMock.Start();
        var usb = new FakeUsbProvider { Open = _ => null, LastAttemptDetail = "no VID_303A&PID_82A0 dongle found" };
        var wifi = Provider((_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredDongle>>(new[]
        {
            new DiscoveredDongle("AlicePC-WIFI", "127.0.0.1", wifiMock.Port, "0.4.2", 2, false, true),
        }));
        var failover = new FailoverLinkProvider(usb, wifi);

        var channel = failover.TryOpen(Config(true, "127.0.0.1", wifiMock.Port, Token), CancellationToken.None);

        Assert.NotNull(channel);
        channel!.Dispose();
        Assert.Equal("wifi", failover.TransportName);
        Assert.Equal(1, wifiMock.AuthOkCount);
        Assert.StartsWith("Wi-Fi:", failover.LastAttemptDetail);
        Assert.DoesNotContain(Token, failover.LastAttemptDetail ?? string.Empty);
        Assert.Equal("connected", failover.WifiSnapshot.State);
    }

    [Fact]
    public void Failover_BothUnavailable_ReturnsNull_WithCombinedDetail()
    {
        var closedPort = FreeTcpPort();
        var usb = new FakeUsbProvider { Open = _ => null };
        var wifi = Provider((_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredDongle>>(Array.Empty<DiscoveredDongle>()));
        var failover = new FailoverLinkProvider(usb, wifi);

        var channel = failover.TryOpen(Config(true, "127.0.0.1", closedPort, Token), CancellationToken.None);

        Assert.Null(channel);
        Assert.Equal("none", failover.TransportName);
        Assert.StartsWith("USB: no USB dongle; Wi-Fi:", failover.LastAttemptDetail);
        Assert.Equal("no_device", failover.WifiSnapshot.State);
    }

    [Fact]
    public void Failover_WifiDisabled_OnlyUsb()
    {
        var usb = new FakeUsbProvider { Open = _ => null };
        var wifi = Provider((_, _, _) =>
        {
            throw new InvalidOperationException("Wi-Fi must not be tried when disabled");
        });
        var failover = new FailoverLinkProvider(usb, wifi);

        var channel = failover.TryOpen(Config(false, string.Empty, 3232, Token), CancellationToken.None);

        Assert.Null(channel);
        Assert.Equal("none", failover.TransportName);
        Assert.Equal("USB: no USB dongle; Wi-Fi: disabled", failover.LastAttemptDetail);
        Assert.False(failover.WifiSnapshot.Enabled);
    }

    [Fact]
    public void TransportNames_AreStable()
    {
        Assert.Equal("usb", new SerialLinkProvider("0.4.0-test").TransportName);
        Assert.Equal("tcp(dev)", new TcpLinkProvider("127.0.0.1", 1).TransportName);
        var wifi = new WifiLinkProvider();
        Assert.Equal("wifi", wifi.TransportName);
        var failover = new FailoverLinkProvider(new SerialLinkProvider("0.4.0-test"), wifi);
        Assert.Equal("none", failover.TransportName);
    }
}
