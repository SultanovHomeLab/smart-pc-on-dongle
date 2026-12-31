using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using AlicePC.Connectivity;
using Xunit;

namespace AlicePC.Tests;

/// <summary>v0.4.0: UDP discovery (port 3232) against the real reply format; no broadcasts in tests.</summary>
public class WifiDiscoveryTests
{
    private const string RealReply = "@A|DISC|v=1|name=AlicePC-C70C|ip=203.0.113.172|port=3232|fw=0.4.2|proto=2|net_ver=1|usb=0|auth=1";

    [Fact]
    public void TryParseReply_RealFirmwareReply_IsParsed()
    {
        Assert.True(WifiDiscovery.TryParseReply(RealReply, out var d));
        Assert.Equal("AlicePC-C70C", d.Name);
        Assert.Equal("203.0.113.172", d.Ip);
        Assert.Equal(3232, d.Port);
        Assert.Equal("0.4.2", d.Firmware);
        Assert.Equal(2, d.Protocol);
        Assert.False(d.Usb);
        Assert.True(d.AuthRequired);

        Assert.True(WifiDiscovery.TryParseReply("@A|DISC|v=1|ip=203.0.113.5|usb=1|auth=1", out var minimal));
        Assert.Equal("203.0.113.5", minimal.Ip);
        Assert.Equal(3232, minimal.Port);
        Assert.True(minimal.Usb);
        Assert.Equal("Smart PC", minimal.Name);
        Assert.Null(minimal.Firmware);
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("@A|DISC|v=2|name=X|ip=203.0.113.172|port=3232|fw=0.4.2|proto=2|net_ver=1|usb=0|auth=1")]
    [InlineData("@A|DISC|v=1|name=X|port=3232|fw=0.4.2|proto=2|net_ver=1|usb=0|auth=1")]
    [InlineData("@A|DISC|v=1|name=X|ip=127.0.0.1|port=3232|auth=1")]
    [InlineData("@A|DISC|v=1|name=X|ip=0.0.0.0|port=3232|auth=1")]
    [InlineData("@A|DISC|v=1|name=X|ip=255.255.255.255|port=3232|auth=1")]
    [InlineData("@A|DISC|v=1|name=X|ip=224.0.0.1|port=3232|auth=1")]
    [InlineData("@A|DISC|v=1|name=X|ip=203.0.113.172|port=0|auth=1")]
    [InlineData("@A|DISC|v=1|name=X|ip=203.0.113.172|port=70000|auth=1")]
    [InlineData("@A|DISC|v=1|name=X|ip=203.0.113.172|port=abc|auth=1")]
    [InlineData("@A|DISC|v=1|name=X|ip=203.0.113.172|port=3232|proto=1|auth=1")]
    [InlineData("@A|DISC|v=1|name=X|ip=203.0.113.172|port=3232|proto=2|auth=0")]
    [InlineData("@A|DISC|v=1|name=X|ip=203.0.113.172|port=3232|proto=2|net_ver=2|auth=1")]
    [InlineData("@A|DISC|v=1|name=X|ip=203.0.113.172|port=3232|proto=2")]
    public void TryParseReply_InvalidOrUnsafeReplies_AreRejected(string line)
    {
        Assert.False(WifiDiscovery.TryParseReply(line, out _));
    }

    [Fact]
    public void BuildBroadcastEndpoints_HasLimitedBroadcast_NoLoopback_NoDuplicates()
    {
        var eps = WifiDiscovery.BuildBroadcastEndpoints(3232);
        Assert.NotEmpty(eps);
        Assert.Contains(eps, e => e.Address.Equals(IPAddress.Broadcast) && e.Port == 3232);
        Assert.DoesNotContain(eps, e => IPAddress.IsLoopback(e.Address));
        Assert.DoesNotContain(eps, e => e.Address.Equals(IPAddress.Any));
        Assert.Equal(eps.Count, eps.Select(e => e.Address.ToString()).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var extra = new IPEndPoint(IPAddress.Loopback, 3232);
        var withExtra = WifiDiscovery.BuildBroadcastEndpoints(3232, new[] { extra });
        Assert.Contains(withExtra, e => e.Address.Equals(IPAddress.Loopback));
        Assert.Equal(withExtra.Count, withExtra.Select(e => e.Address.ToString()).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task DiscoverAsync_LoopbackResponder_ReceivesDiscRequestAndReturnsDongle()
    {
        await using var responder = new UdpResponder((_, _) => new[] { RealReply });
        var found = await WifiDiscovery.DiscoverAsync(responder.Port, TimeSpan.FromMilliseconds(400), CancellationToken.None, new[] { new IPEndPoint(IPAddress.Loopback, responder.Port) });

        Assert.Single(found);
        Assert.Equal("AlicePC-C70C", found[0].Name);
        Assert.Equal("203.0.113.172", found[0].Ip);
        Assert.Equal(3232, found[0].Port);
        Assert.Equal("0.4.2", found[0].Firmware);
        Assert.True(found[0].AuthRequired);
        Assert.NotEmpty(responder.Requests);
        Assert.All(responder.Requests, r => Assert.Equal("@A|DISC|v=1", r.Trim()));
    }

    [Fact]
    public async Task DiscoverAsync_DuplicateRepliesFromOneIp_AreDeduplicated()
    {
        await using var responder = new UdpResponder((_, _) => new[]
        {
            RealReply,
            "@A|DISC|v=1|name=AlicePC-OTHER|ip=203.0.113.172|port=3233|fw=0.4.2|proto=2|net_ver=1|usb=0|auth=1",
        });
        var found = await WifiDiscovery.DiscoverAsync(responder.Port, TimeSpan.FromMilliseconds(400), CancellationToken.None, new[] { new IPEndPoint(IPAddress.Loopback, responder.Port) });

        Assert.Single(found);
        Assert.Equal("AlicePC-C70C", found[0].Name);
    }

    [Fact]
    public async Task DiscoverAsync_MultipleDistinctIps_AreCappedAtMaxCandidates()
    {
        var replies = Enumerable.Range(0, 6)
            .Select(i => $"@A|DISC|v=1|name=AlicePC-{i}|ip=203.0.113.{10 + i}|port=3232|fw=0.4.2|proto=2|net_ver=1|usb=0|auth=1")
            .ToArray();
        await using var responder = new UdpResponder((_, _) => replies);
        var found = await WifiDiscovery.DiscoverAsync(responder.Port, TimeSpan.FromMilliseconds(400), CancellationToken.None, new[] { new IPEndPoint(IPAddress.Loopback, responder.Port) });

        Assert.Equal(WifiDiscovery.MaxCandidates, found.Count);
        Assert.Equal(found.Count, found.Select(d => d.Ip).Distinct().Count());
    }

    [Fact]
    public async Task DiscoverAsync_MalformedReplies_AreIgnored_ValidOnesKept()
    {
        await using var responder = new UdpResponder((_, _) => new[]
        {
            "garbage",
            "@A|DISC|v=1|name=X|ip=127.0.0.1|port=3232|auth=1",
            RealReply,
        });
        var found = await WifiDiscovery.DiscoverAsync(responder.Port, TimeSpan.FromMilliseconds(400), CancellationToken.None, new[] { new IPEndPoint(IPAddress.Loopback, responder.Port) });

        Assert.Single(found);
        Assert.Equal("203.0.113.172", found[0].Ip);
    }

    [Fact]
    public async Task DiscoverAsync_NoResponder_ReturnsEmptyWithinBoundedTime()
    {
        // Pick a free UDP port with no responder on it.
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        probe.Close();

        var sw = Stopwatch.StartNew();
        var found = await WifiDiscovery.DiscoverAsync(port, TimeSpan.FromMilliseconds(250), CancellationToken.None, new[] { new IPEndPoint(IPAddress.Loopback, port) });
        sw.Stop();

        Assert.Empty(found);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"discovery took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task DiscoverAsync_Cancelled_ThrowsOrReturnsEmptyQuickly()
    {
        await using var responder = new UdpResponder((_, _) => Array.Empty<string>());
        using var cts = new CancellationTokenSource(80);
        var sw = Stopwatch.StartNew();
        try
        {
            var found = await WifiDiscovery.DiscoverAsync(responder.Port, TimeSpan.FromMilliseconds(900), cts.Token, new[] { new IPEndPoint(IPAddress.Loopback, responder.Port) });
            Assert.Empty(found);
        }
        catch (OperationCanceledException)
        {
            // also acceptable
        }

        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 1500, $"cancelled discovery took {sw.ElapsedMilliseconds} ms");
    }

    // ------------------------------------------------------------------ m1 (review 0.4.0): "our own IP" filter

    [Fact]
    public void TryParseReply_OwnIp_IsRejectedOnlyWhenListedAsOwn()
    {
        const string reply = "@A|DISC|v=1|name=AlicePC-SELF|ip=203.0.113.50|port=3232|fw=0.4.2|proto=2|net_ver=1|usb=0|auth=1";
        var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "203.0.113.50" };

        // The reply names this PC's own IPv4 address → ignored (design §3.2, review 0.4.0 m1).
        Assert.False(WifiDiscovery.TryParseReply(reply, out _, own));
        // Without the own-IP list the format-only parser still accepts it...
        Assert.True(WifiDiscovery.TryParseReply(reply, out var parsed));
        Assert.Equal("203.0.113.50", parsed.Ip);
        // ...and a different own-IP set does not hide a foreign dongle.
        Assert.True(WifiDiscovery.TryParseReply(reply, out _, new HashSet<string> { "192.168.1.10" }));
        Assert.True(WifiDiscovery.TryParseReply(RealReply, out _, own));
    }

    [Fact]
    public void CollectLocalIPv4Addresses_MatchesUpNonLoopbackInterfaces_AndExcludesLoopbackAndReserved()
    {
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address))
                {
                    continue;
                }

                var first = ua.Address.GetAddressBytes()[0];
                if (first < 224)
                {
                    expected.Add(ua.Address.ToString());
                }
            }
        }

        var actual = WifiDiscovery.CollectLocalIPv4Addresses();

        Assert.Equal(expected.OrderBy(x => x, StringComparer.Ordinal), actual.OrderBy(x => x, StringComparer.Ordinal));
        Assert.DoesNotContain(actual, ip => ip.StartsWith("127.", StringComparison.Ordinal) || ip == "0.0.0.0" || ip.StartsWith("224.", StringComparison.Ordinal));
        Assert.All(actual, ip => Assert.True(IPAddress.TryParse(ip, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork));
    }

    [Fact]
    public void GetLocalIPv4Addresses_IsCached_AndConsistent()
    {
        var a = WifiDiscovery.GetLocalIPv4Addresses();
        var b = WifiDiscovery.GetLocalIPv4Addresses();
        var c = WifiDiscovery.CollectLocalIPv4Addresses();

        // Cached snapshot (same set instance within the TTL) equals a fresh collection on an unchanged network.
        Assert.Same(a, b);
        Assert.Equal(c.OrderBy(x => x, StringComparer.Ordinal), a.OrderBy(x => x, StringComparer.Ordinal));
        // This PC has at least one non-loopback IPv4 address (Ethernet/WSL/etc.); the set must then be non-empty.
        if (c.Count > 0)
        {
            Assert.NotEmpty(a);
        }
    }

    [Fact]
    public async Task DiscoverAsync_ReplyWithOwnIp_IsIgnored_ForeignReplyAccepted()
    {
        // Deterministic: an explicit own-IP set stands in for "this PC" (no dependence on the test machine's network).
        const string ownReply = "@A|DISC|v=1|name=AlicePC-SELF|ip=203.0.113.50|port=3232|fw=0.4.2|proto=2|net_ver=1|usb=0|auth=1";
        const string otherReply = "@A|DISC|v=1|name=AlicePC-OTHER|ip=203.0.113.60|port=3232|fw=0.4.2|proto=2|net_ver=1|usb=0|auth=1";
        await using var responder = new UdpResponder((_, _) => new[] { ownReply, otherReply });
        var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "203.0.113.50" };

        var found = await WifiDiscovery.DiscoverAsync(
            responder.Port,
            TimeSpan.FromMilliseconds(400),
            CancellationToken.None,
            new[] { new IPEndPoint(IPAddress.Loopback, responder.Port) },
            own);

        var d = Assert.Single(found);
        Assert.Equal("203.0.113.60", d.Ip);
        Assert.Equal("AlicePC-OTHER", d.Name);
    }

    [Fact]
    public async Task DiscoverAsync_RealLocalAddressReply_IsIgnored()
    {
        var local = WifiDiscovery.CollectLocalIPv4Addresses();
        if (local.Count == 0)
        {
            return; // no local IPv4 interfaces in this environment: covered by the deterministic test above
        }

        var selfIp = local.OrderBy(x => x, StringComparer.Ordinal).First();
        var selfReply = $"@A|DISC|v=1|name=AlicePC-SELF|ip={selfIp}|port=3232|fw=0.4.2|proto=2|net_ver=1|usb=0|auth=1";
        const string otherReply = "@A|DISC|v=1|name=AlicePC-OTHER|ip=203.0.113.60|port=3232|fw=0.4.2|proto=2|net_ver=1|usb=0|auth=1";
        await using var responder = new UdpResponder((_, _) => new[] { selfReply, otherReply });

        // Default own-IP set = this PC's local IPv4 addresses (cached 5 s inside WifiDiscovery).
        var found = await WifiDiscovery.DiscoverAsync(
            responder.Port,
            TimeSpan.FromMilliseconds(400),
            CancellationToken.None,
            new[] { new IPEndPoint(IPAddress.Loopback, responder.Port) });

        var d = Assert.Single(found);
        Assert.Equal("203.0.113.60", d.Ip);
        Assert.DoesNotContain(found, x => string.Equals(x.Ip, selfIp, StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ v0.4.2 hotfix: request bytes / target order

    [Fact]
    public async Task DiscoverAsync_SendsExactly11Bytes_WithoutNewline_FirmwareStrictResponderFindsDongle()
    {
        // The mock responder is firmware-0.4.2-strict: it answers ONLY an exact "@A|DISC|v=1" (11 bytes) or the
        // prefix + '|fields'/NUL and rejects "\n"/"\r\n". If the agent ever appends a newline again, discovery
        // would find nothing here (the real-window bug of 0.4.0/0.4.1).
        await using var responder = new UdpResponder((_, _) => new[] { RealReply });
        var found = await WifiDiscovery.DiscoverAsync(
            responder.Port,
            TimeSpan.FromMilliseconds(400),
            CancellationToken.None,
            new[] { new IPEndPoint(IPAddress.Loopback, responder.Port) });

        var d = Assert.Single(found);
        Assert.Equal("203.0.113.172", d.Ip);
        Assert.Equal(3232, d.Port);
        Assert.False(d.Usb); // usb=0: dongle on charger power, no USB data
        Assert.True(d.AuthRequired);
        Assert.Empty(responder.Rejected);
        Assert.NotEmpty(responder.RawRequests);
        var expected = Encoding.ASCII.GetBytes("@A|DISC|v=1");
        Assert.Equal(11, expected.Length);
        Assert.Equal("@A|DISC|v=1", WifiDiscovery.DiscoveryRequest);
        Assert.Equal(expected, WifiDiscovery.DiscoveryRequestBytes.ToArray());
        Assert.All(responder.RawRequests, raw =>
        {
            Assert.Equal(11, raw.Length);                 // exactly "@A|DISC|v=1"
            Assert.Equal(expected, raw);
            Assert.DoesNotContain((byte)0x0A, raw);       // no '\n'
            Assert.DoesNotContain((byte)0x0D, raw);       // no '\r'
        });
        Assert.All(responder.Requests, r => Assert.Equal("@A|DISC|v=1", r));
    }

    [Fact]
    public async Task MockResponder_FirmwareStrict_RejectsNewlineAndCrLf_AcceptsExactAndFields()
    {
        // Mirrors alice_net.c (0.4.2): "@A|DISC|v=1" alone, or the prefix + '|' (fields) / one NUL, <= 64 bytes;
        // "\n"/"\r\n" and v=2 are rejected. The real dongle's behaviour is captured by this mock rule.
        await using var responder = new UdpResponder((_, _) => new[] { RealReply });
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        udp.Client.ReceiveTimeout = 300;
        var target = new IPEndPoint(IPAddress.Loopback, responder.Port);
        var from = new IPEndPoint(IPAddress.Any, 0);

        byte[]? TrySend(string payload)
        {
            var bytes = Encoding.ASCII.GetBytes(payload);
            udp.Send(bytes, bytes.Length, target);
            try
            {
                return udp.Receive(ref from);
            }
            catch (SocketException)
            {
                return null; // timeout: rejected (no reply), exactly like the firmware
            }
        }

        Assert.Null(TrySend("@A|DISC|v=1\n"));          // the 0.4.0/0.4.1 agent bug
        Assert.Null(TrySend("@A|DISC|v=1\r\n"));
        Assert.Null(TrySend("@A|DISC|v=2"));
        Assert.Null(TrySend("garbage"));
        Assert.NotNull(TrySend("@A|DISC|v=1"));        // 11 bytes, no terminator
        Assert.NotNull(TrySend("@A|DISC|v=1|extra=1")); // fields after '|' are allowed
        Assert.Contains("@A|DISC|v=1\n", responder.Rejected);
        Assert.Contains("@A|DISC|v=1\r\n", responder.Rejected);
    }

    [Fact]
    public void BuildBroadcastEndpoints_SubnetBroadcastsFirst_LimitedBroadcastFallback()
    {
        // v0.4.2 hotfix: on a PC with several adapters (Ethernet + WSL/Hyper-V) the limited broadcast
        // may leave through another interface; the dongle's LAN subnet broadcast must be tried first.
        var eps = WifiDiscovery.BuildBroadcastEndpoints(3232).ToList();
        var broadcastIndex = eps.FindIndex(e => e.Address.Equals(IPAddress.Broadcast));
        Assert.True(broadcastIndex >= 0, "255.255.255.255 must remain as a fallback");
        Assert.Equal(eps.Count - 1, broadcastIndex); // the limited broadcast is the LAST default target
        for (var i = 0; i < broadcastIndex; i++)
        {
            Assert.NotEqual(IPAddress.Broadcast, eps[i].Address);
            Assert.False(IPAddress.IsLoopback(eps[i].Address));
            Assert.True(eps[i].Port == 3232);
        }

        // Explicit (test/unicast) endpoints are appended after the fallback.
        var loopback = new IPEndPoint(IPAddress.Loopback, 3232);
        var withExtra = WifiDiscovery.BuildBroadcastEndpoints(3232, new[] { loopback }).ToList();
        Assert.Equal(loopback, withExtra[^1]);
        Assert.Equal(IPAddress.Broadcast, withExtra[^2].Address); // the fallback comes right before explicit extras
    }

    private sealed class UdpResponder : IAsyncDisposable
    {
        private readonly UdpClient _udp;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _task;

        public UdpResponder(Func<string, IPEndPoint, IEnumerable<string>> respond)
        {
            _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
            _task = Task.Run(async () =>
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        var result = await _udp.ReceiveAsync(_cts.Token).ConfigureAwait(false);
                        var raw = result.Buffer;
                        RawRequests.Add(raw);
                        var text = Encoding.ASCII.GetString(raw);
                        // Firmware 0.4.2 strictness (alice_net.c): "@A|DISC|v=1" exactly, or the prefix followed by
                        // '|' (fields) or one NUL, <= 64 bytes. "\n"/"\r\n" are rejected.
                        var accepted = raw.Length is >= 11 and <= 64 &&
                                       text.StartsWith("@A|DISC|v=1", StringComparison.Ordinal) &&
                                       (raw.Length == 11 || raw[11] == (byte)'|' || raw[11] == 0);
                        if (!accepted)
                        {
                            Rejected.Add(text);
                            continue;
                        }

                        Requests.Add(text);
                        foreach (var reply in respond(text, result.RemoteEndPoint))
                        {
                            var bytes = Encoding.ASCII.GetBytes(reply + "\n");
                            await _udp.SendAsync(bytes, bytes.Length, result.RemoteEndPoint).ConfigureAwait(false);
                        }
                    }
                }
                catch
                {
                    // test responder: shutdown
                }
            });
        }

        public int Port { get; }

        public List<string> Requests { get; } = new();

        /// <summary>Raw datagrams received, byte-for-byte (to assert the exact 11-byte request).</summary>
        public List<byte[]> RawRequests { get; } = new();

        /// <summary>Datagrams rejected by the firmware-0.4.2 rule (e.g. a trailing "\n").</summary>
        public List<string> Rejected { get; } = new();

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try
            {
                _udp.Close();
            }
            catch
            {
                // ignore
            }

            try
            {
                await _task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }

            _cts.Dispose();
        }
    }
}
