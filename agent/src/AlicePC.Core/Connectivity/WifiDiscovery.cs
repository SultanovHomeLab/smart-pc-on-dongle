using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace AlicePC.Connectivity;

/// <summary>One AlicePC dongle answered to the UDP discovery request (untrusted input: parse fields only).</summary>
public sealed record DiscoveredDongle(string Name, string Ip, int Port, string? Firmware, int Protocol, bool Usb, bool AuthRequired);

/// <summary>
/// v0.4.0 (Wi-Fi fallback) / v0.4.2 hotfix: UDP discovery client (port 3232). The request is
/// exactly 11 ASCII bytes "@A|DISC|v=1" — **no trailing newline** firmware 0.4.2 (alice_net.c) accepts only
/// "@A|DISC|v=1" followed by '\0' or '|fields' and rejects "\n" (older agents 0.4.0/0.4.1 sent "\n" and were
/// silently ignored). It is sent to every up IPv4 subnet broadcast FIRST (e.g. 192.168.1.255) and then to the
/// limited broadcast 255.255.255.255 as a fallback (on a multi-adapter PC the limited broadcast may leave through
/// another interface and never reach the dongle's LAN). The dongle answers unicast (≤10 replies/s):
///   @A|DISC|v=1|name=AlicePC-C70C|ip=192.168.1.50|port=3232|fw=0.4.2|proto=2|net_ver=1|usb=0|auth=1
/// Replies are untrusted hints: only parsed fields (validated IPv4/port/proto/auth), deduplicated by IP, at most
/// 4 candidates. The discovery answer carries no token; AUTH is what proves the dongle. Never broadcasts in tests:
/// callers may pass explicit endpoints (loopback/unicast) instead of the default broadcast list.
/// </summary>
public static class WifiDiscovery
{
    public const string DiscoveryRequest = "@A|DISC|v=1";
    /// <summary>Exact datagram bytes sent by the agent: 11 ASCII bytes, no "\n" (firmware 0.4.2 rejects a newline
    /// after the prefix; v0.4.2 hotfix ).</summary>
    public static ReadOnlySpan<byte> DiscoveryRequestBytes => Encoding.ASCII.GetBytes(DiscoveryRequest);
    public const int DefaultPort = 3232;
    public const int DefaultTimeoutMs = 800;
    public const int MaxCandidates = 4;

    // v0.4.1 (review 0.4.0 m1): "our own IP" filter — a discovery reply that names one of this PC's own IPv4
    // addresses is ignored (design §3.2). The local set is cached for 5 s; every DiscoverAsync call obtains a
    // snapshot at its start, so a network change (DHCP lease, adapter up/down) is picked up on the next call
    // after the TTL without rescanning interfaces for every incoming datagram.
    private static readonly object LocalIpsLock = new();
    private static readonly TimeSpan LocalIpsTtl = TimeSpan.FromSeconds(5);
    private static IReadOnlySet<string> _cachedLocalIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private static DateTime _cachedLocalIpsAtUtc = DateTime.MinValue;

    /// <summary>Local IPv4 addresses of this PC (Up, non-loopback interfaces; excludes loopback, 0.0.0.0, broadcast and
    /// multicast/reserved ranges). Cached for 5 s (see the comment above).</summary>
    public static IReadOnlySet<string> GetLocalIPv4Addresses()
    {
        lock (LocalIpsLock)
        {
            var now = DateTime.UtcNow;
            if (now - _cachedLocalIpsAtUtc < LocalIpsTtl)
            {
                return _cachedLocalIps;
            }

            _cachedLocalIps = CollectLocalIPv4Addresses();
            _cachedLocalIpsAtUtc = now;
            return _cachedLocalIps;
        }
    }

    /// <summary>Uncached collection of this PC's usable local IPv4 addresses.</summary>
    public static IReadOnlySet<string> CollectLocalIPv4Addresses()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                try
                {
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address))
                        {
                            continue;
                        }

                        if (ua.Address.Equals(IPAddress.Any) || ua.Address.Equals(IPAddress.Broadcast))
                        {
                            continue;
                        }

                        var first = ua.Address.GetAddressBytes()[0];
                        if (first >= 224)
                        {
                            continue; // multicast / reserved
                        }

                        set.Add(ua.Address.ToString());
                    }
                }
                catch
                {
                    // a broken adapter must not abort the local-IP collection
                }
            }
        }
        catch
        {
            // NetworkInterface unavailable: no local IPs known; discovery still works
        }

        return set;
    }

    public static async Task<IReadOnlyList<DiscoveredDongle>> DiscoverAsync(
        int port,
        TimeSpan timeout,
        CancellationToken ct = default,
        IReadOnlyList<IPEndPoint>? endpoints = null,
        IReadOnlySet<string>? ownIps = null)
    {
        if (port is < 1 or > 65535)
        {
            port = DefaultPort;
        }

        var targets = endpoints ?? BuildBroadcastEndpoints(port);
        var found = new Dictionary<string, DiscoveredDongle>(StringComparer.OrdinalIgnoreCase);
        var localIps = ownIps ?? GetLocalIPv4Addresses();
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.EnableBroadcast = true;
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        // v0.4.2 hotfix: exactly "@A|DISC|v=1" (11 bytes), NO newline. Firmware 0.4.2 only accepts the
        // prefix followed by '\0' (end of datagram) or '|'; "\n" made every real dongle ignore the request.
        var request = DiscoveryRequestBytes.ToArray();
        foreach (var ep in targets)
        {
            try
            {
                await udp.SendAsync(request, request.Length, ep).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                // one unreachable interface must not abort discovery
            }
        }

        var timeoutMs = Math.Clamp((int)timeout.TotalMilliseconds, 100, 3000);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var receive = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var result = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                    var text = Encoding.ASCII.GetString(result.Buffer).Trim();
                    if (TryParseReply(text, out var dongle, localIps))
                    {
                        lock (found)
                        {
                            if (!found.ContainsKey(dongle.Ip))
                            {
                                found[dongle.Ip] = dongle;
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // normal end of the collection window
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException or InvalidOperationException)
            {
                // socket closed by the caller / transient network error: keep what we have
            }
        }, cts.Token);

        try
        {
            await Task.WhenAny(receive, Task.Delay(timeoutMs + 150, ct)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // caller cancelled
        }

        cts.Cancel();
        try
        {
            udp.Close();
        }
        catch
        {
            // ignore
        }

        try
        {
            await receive.ConfigureAwait(false);
        }
        catch
        {
            // ignore the cancelled receive
        }

        lock (found)
        {
            return found.Values
                .OrderBy(d => d.Ip, StringComparer.Ordinal)
                .Take(MaxCandidates)
                .ToList();
        }
    }

    /// <summary>
    /// Broadcast targets in send order (v0.4.2): the subnet broadcast of every up IPv4 interface FIRST
    /// (e.g. 192.168.1.255 — the only target that reliably reaches the dongle's LAN on a PC with several adapters),
    /// then the limited broadcast 255.255.255.255 as a fallback (no loopback, no duplicates).
    /// <paramref name="extra"/> is appended (used by tests with explicit unicast endpoints).
    /// </summary>
    public static IReadOnlyList<IPEndPoint> BuildBroadcastEndpoints(int port, IReadOnlyList<IPEndPoint>? extra = null)
    {
        var list = new List<IPEndPoint>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(IPAddress address)
        {
            var key = address.ToString();
            if (seen.Add(key))
            {
                list.Add(new IPEndPoint(address, port));
            }
        }

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                try
                {
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address))
                        {
                            continue;
                        }

                        var mask = ua.IPv4Mask;
                        if (mask is null)
                        {
                            continue;
                        }

                        var ip = ua.Address.GetAddressBytes();
                        var m = mask.GetAddressBytes();
                        if (ip.Length != 4 || m.Length != 4)
                        {
                            continue;
                        }

                        var b = new byte[4];
                        for (var i = 0; i < 4; i++)
                        {
                            b[i] = (byte)((ip[i] & m[i]) | ~m[i]);
                        }

                        Add(new IPAddress(b));
                    }
                }
                catch
                {
                    // a broken adapter must not abort endpoint discovery
                }
            }
        }
        catch
        {
            // NetworkInterface unavailable: the limited broadcast is still useful
        }

        // Fallback LAST: on this PC the limited broadcast may leave through a virtual adapter and never reach the
        // dongle's LAN (the subnet broadcast above is the primary target; v0.4.2 hotfix).
        Add(IPAddress.Broadcast);

        if (extra is not null)
        {
            foreach (var ep in extra)
            {
                if (ep.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                var key = $"{ep.Address}:{ep.Port}";
                if (seen.Add(key))
                {
                    list.Add(ep);
                }
            }
        }

        return list;
    }

    /// <summary>Parses one discovery reply; anything that is not a valid @A|DISC|v=1 dongle answer is rejected.
    /// <paramref name="ownIps"/> (optional) are this PC's local IPv4 addresses: a reply naming one of them is
    /// rejected (m1, review 0.4.0/design §3.2). DiscoverAsync passes the cached local set; parser unit tests can
    /// pass a synthetic set (or none to keep the pure format check).</summary>
    public static bool TryParseReply(string? line, out DiscoveredDongle dongle, IReadOnlySet<string>? ownIps = null)
    {
        dongle = null!;
        if (string.IsNullOrEmpty(line) || line.Length > 192 || line.Contains('\n') || line.Contains('\r'))
        {
            return false;
        }

        if (!line.StartsWith("@A|DISC|v=1|", StringComparison.Ordinal))
        {
            return false;
        }

        var tokens = line.Split('|');
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 3; i < tokens.Length; i++)
        {
            var token = tokens[i];
            var eq = token.IndexOf('=');
            if (eq <= 0 || eq == token.Length - 1)
            {
                continue;
            }

            fields[token[..eq]] = token[(eq + 1)..];
        }

        if (!fields.TryGetValue("ip", out var ipText) || !IsUsableIpv4(ipText))
        {
            return false;
        }

        if (ownIps != null && ownIps.Contains(ipText))
        {
            return false;
        }

        var port = DefaultPort;
        if (fields.TryGetValue("port", out var portText) &&
            (!int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
        {
            return false;
        }

        if (!fields.TryGetValue("auth", out var auth) || auth != "1")
        {
            return false;
        }

        if (fields.TryGetValue("proto", out var protoText) &&
            (!int.TryParse(protoText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var proto) || proto != 2))
        {
            return false;
        }

        if (fields.TryGetValue("net_ver", out var netVerText) &&
            (!int.TryParse(netVerText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var netVer) || netVer != 1))
        {
            return false;
        }

        var name = fields.TryGetValue("name", out var rawName) && !string.IsNullOrWhiteSpace(rawName)
            ? SanitizeName(rawName)
            : "Smart PC";
        var firmware = fields.TryGetValue("fw", out var rawFw) ? SanitizeFirmware(rawFw) : null;
        var usb = fields.TryGetValue("usb", out var usbText) && usbText == "1";
        dongle = new DiscoveredDongle(name, ipText, port, firmware, 2, usb, true);
        return true;
    }

    private static bool IsUsableIpv4(string text)
    {
        if (!IPAddress.TryParse(text, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.Broadcast))
        {
            return false;
        }

        var first = ip.GetAddressBytes()[0];
        return first is not (>= 224 and <= 239); // multicast
    }

    private static string SanitizeName(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (ch >= 0x20 && ch != 0x7F && sb.Length < 64)
            {
                sb.Append(ch);
            }
        }

        var name = sb.ToString().Trim();
        return name.Length == 0 ? "Smart PC" : name;
    }

    private static string? SanitizeFirmware(string raw)
    {
        var t = raw.Trim();
        if (t.Length is 0 or > 32)
        {
            return null;
        }

        foreach (var ch in t)
        {
            var ok = char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' or '+';
            if (!ok)
            {
                return null;
            }
        }

        return t;
    }
}
