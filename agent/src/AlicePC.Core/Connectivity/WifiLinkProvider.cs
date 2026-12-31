using System.Net;
using System.Net.Sockets;
using AlicePC.Config;

namespace AlicePC.Connectivity;

/// <summary>Wi‑Fi link state as seen by the UI/status (no secrets; token presence is a bool).</summary>
public sealed class WifiLinkSnapshot
{
    public bool Enabled { get; init; }
    /// <summary>auto = UDP discovery; manual = wifi.host is set (tried first, discovery is the fallback).</summary>
    public string Mode { get; init; } = "auto";
    /// <summary>disabled | token_missing | searching | no_device | auth_failed | usb_priority | busy | connected | error</summary>
    public string State { get; init; } = "disabled";
    public string? Address { get; init; }
    public string? Name { get; init; }
    public bool TokenConfigured { get; init; }
    public string? Detail { get; init; }
    public DateTime? RetryAfterUtc { get; init; }
    public IReadOnlyList<DiscoveredDongle> Found { get; init; } = Array.Empty<DiscoveredDongle>();
}

/// <summary>Implemented by providers that can report Wi‑Fi state (WifiLinkProvider / FailoverLinkProvider).</summary>
public interface IWifiLinkInfo
{
    WifiLinkSnapshot WifiSnapshot { get; }
}

/// <summary>
/// v0.4.0: production Wi‑Fi link provider. TCP 3232 + AUTH (WifiAuth) before the engine handshake.
/// Candidate order (Q11): the manual wifi.host (if set) is tried first; if it does not work out, discovery is used
/// as a fallback (a manual address never blocks auto-discovery forever). Errors are mapped to a simple state +
/// cooldown (never hammering the dongle): usb_priority → 5 s (USB has priority; not an error), no_token → 15 s,
/// bad_auth/bad_server_proof → 15 s, busy → 8 s, no_device/connect failures → 5 s. A wrong token is detected on
/// server_proof (the client proof is never sent), so it does not consume the dongle's 5-failures/60 s AUTH block.
/// The token is never logged and never sent over TCP (only nonces/proofs are).
/// </summary>
public sealed class WifiLinkProvider : IDongleLinkProvider, IWifiLinkInfo
{
    public delegate Task<IReadOnlyList<DiscoveredDongle>> DiscoverDelegate(int port, TimeSpan timeout, CancellationToken ct);

    private readonly int _discoveryTimeoutMs;
    private readonly int _connectTimeoutMs;
    private readonly int _authStepTimeoutMs;
    private readonly DiscoverDelegate _discover;
    private readonly Func<string, int, int, CancellationToken, IByteChannel?> _openTcp;
    private readonly object _lock = new();
    private WifiLinkSnapshot _snapshot = new();
    private DateTime _retryAfterUtc = DateTime.MinValue;
    // v0.6.0 (B1): after a system resume the network may still be coming up. During this window the
    // discovery cooldown is shortened (1 s no_device / 2 s busy instead of 5 s / 8 s) and retries are not blocked by a
    // cooldown left over from before the sleep; the agent's own retry interval is shortened too (AgentOptions).
    private DateTime _fastUntilUtc = DateTime.MinValue;

    public WifiLinkProvider(
        int discoveryTimeoutMs = WifiDiscovery.DefaultTimeoutMs,
        int connectTimeoutMs = 900,
        int authStepTimeoutMs = WifiAuth.DefaultStepTimeoutMs,
        DiscoverDelegate? discover = null,
        Func<string, int, int, CancellationToken, IByteChannel?>? openTcp = null)
    {
        _discoveryTimeoutMs = Math.Clamp(discoveryTimeoutMs, 100, 3000);
        _connectTimeoutMs = Math.Clamp(connectTimeoutMs, 100, 5000);
        _authStepTimeoutMs = Math.Clamp(authStepTimeoutMs, 200, 5000);
        _discover = discover ?? ((port, timeout, ct) => WifiDiscovery.DiscoverAsync(port, timeout, ct));
        _openTcp = openTcp ?? ((ip, port, timeout, ct) => TcpChannel.TryOpen(ip, port, timeout, ct));
    }

    public string? LastAttemptDetail { get; private set; }

    /// <summary>
    /// v0.6.0 (B1): called by the engine on <c>SYSTEM resume</c> (via FailoverLinkProvider). Drops the current
    /// cooldown so the next attempt happens right away and shortens the following cooldowns for
    /// <paramref name="fastWindow"/> (no_device → 1 s, busy → 2 s, usb_priority → 1 s); token/auth failures keep their
    /// 15 s cooldown (retrying cannot fix a wrong token). The status snapshot's RetryAfterUtc is refreshed so the UI
    /// does not show the stale pre-sleep cooldown.
    /// </summary>
    public void NoteResume(TimeSpan fastWindow) => EnterFastWindow(fastWindow);

    /// <summary>
    /// v0.7.0: OTA over Wi‑Fi — after <c>@A|OTA|OK|…|reboot=1</c> the dongle reboots and is unreachable
    /// for ~5–7 s. Same effect as <see cref="NoteResume"/>: drop the current cooldown and shorten the following
    /// discovery cooldowns (1–2 s instead of 5–8 s) for <paramref name="fastWindow"/> so the agent reconnects as soon
    /// as the dongle is back on the network; token/auth failures keep their 15 s cooldown.
    /// </summary>
    public void NoteOtaReboot(TimeSpan fastWindow) => EnterFastWindow(fastWindow);

    private void EnterFastWindow(TimeSpan fastWindow)
    {
        lock (_lock)
        {
            _fastUntilUtc = DateTime.UtcNow + (fastWindow > TimeSpan.Zero ? fastWindow : TimeSpan.Zero);
            _retryAfterUtc = DateTime.MinValue;
            // WifiLinkSnapshot is a plain class: copy it with the stale cooldown cleared.
            var snap = _snapshot;
            _snapshot = new WifiLinkSnapshot
            {
                Enabled = snap.Enabled,
                Mode = snap.Mode,
                State = snap.State,
                Address = snap.Address,
                Name = snap.Name,
                TokenConfigured = snap.TokenConfigured,
                Detail = snap.Detail,
                RetryAfterUtc = null,
                Found = snap.Found,
            };
        }
    }

    private bool FastReconnectActive
    {
        get
        {
            lock (_lock)
            {
                return DateTime.UtcNow < _fastUntilUtc;
            }
        }
    }

    public string TransportName => "wifi";

    public WifiLinkSnapshot WifiSnapshot
    {
        get
        {
            lock (_lock)
            {
                return _snapshot;
            }
        }
    }

    public IByteChannel? TryOpen(AgentConfig config, CancellationToken ct)
    {
        var wifi = config?.Wifi ?? new WifiConfig();
        var host = (wifi.Host ?? string.Empty).Trim();
        var port = wifi.Port is >= 1 and <= 65535 ? wifi.Port : WifiDiscovery.DefaultPort;
        var mode = host.Length > 0 ? "manual" : "auto";
        var tokenOk = WifiAuth.IsValidTokenHex(wifi.Token);

        if (!wifi.Enabled)
        {
            Publish(new WifiLinkSnapshot { Enabled = false, Mode = mode, State = "disabled", TokenConfigured = tokenOk, Detail = "Wi‑Fi is disabled" });
            LastAttemptDetail = "Wi‑Fi disabled";
            return null;
        }

        if (!tokenOk)
        {
            Publish(new WifiLinkSnapshot { Enabled = true, Mode = mode, State = "token_missing", TokenConfigured = false, Detail = "Wi‑Fi access is not configured; connect the dongle over USB" });
            LastAttemptDetail = "Wi‑Fi access is not configured";
            return null;
        }

        DateTime retryAfter;
        lock (_lock)
        {
            retryAfter = _retryAfterUtc;
        }

        if (DateTime.UtcNow < retryAfter)
        {
            // v0.6.0 (B1): keep the last REAL attempt detail during the cooldown. Overwriting it with "Wi‑Fi cooldown"
            // made the detail alternate between "cooldown" and the real failure, so the engine logged
            // "DONGLE search: …" on every attempt — field noise without new information. The snapshot already carries
            // State/Detail/RetryAfterUtc for the UI; the engine log now fires only when the real failure changes.
            return null;
        }

        ct.ThrowIfCancellationRequested();
        var found = new List<DiscoveredDongle>();
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var anyUsbPriority = false;
        var anyTokenMissing = false;
        var anyAuthFailed = false;
        var anyBusy = false;
        string? lastFailure = null;

        IByteChannel? TryCandidate(string ip, int candidatePort, string? name)
        {
            if (!tried.Add($"{ip}:{candidatePort}"))
            {
                return null;
            }

            ct.ThrowIfCancellationRequested();
            IByteChannel? channel;
            try
            {
                channel = _openTcp(ip, candidatePort, _connectTimeoutMs, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                channel = null;
            }

            if (channel == null)
            {
                lastFailure = $"connect failed {ip}:{candidatePort}";
                return null;
            }

            WifiAuthResult auth;
            try
            {
                auth = WifiAuth.Authenticate(channel, wifi.Token, _authStepTimeoutMs, ct);
            }
            catch (OperationCanceledException)
            {
                channel.Dispose();
                throw;
            }
            catch
            {
                channel.Dispose();
                lastFailure = $"auth error {ip}:{candidatePort}";
                return null;
            }

            if (auth.Ok)
            {
                Publish(new WifiLinkSnapshot
                {
                    Enabled = true,
                    Mode = mode,
                    State = "connected",
                    Address = $"{ip}:{candidatePort}",
                    Name = name,
                    TokenConfigured = true,
                    Found = found.ToList(),
                });
                lock (_lock)
                {
                    _retryAfterUtc = DateTime.MinValue;
                }

                LastAttemptDetail = $"{ip}:{candidatePort}";
                return channel;
            }

            channel.Dispose();
            lastFailure = $"{ip}:{candidatePort}: {auth.Reason}";
            switch (auth.Reason)
            {
                case "usb_priority":
                    anyUsbPriority = true;
                    break;
                case "no_token":
                    anyTokenMissing = true;
                    break;
                case "bad_auth":
                case "bad_server_proof":
                    anyAuthFailed = true;
                    break;
                case "busy":
                    anyBusy = true;
                    break;
            }

            return null;
        }

        // 1. Manual host (if configured) is tried first.
        if (host.Length > 0)
        {
            var manualIp = ResolveIpv4(host);
            if (manualIp != null)
            {
                var channel = TryCandidate(manualIp, port, null);
                if (channel != null)
                {
                    return channel;
                }
            }
            else
            {
                lastFailure = $"cannot resolve {host}";
            }
        }

        // 2. Discovery: the only source when host is empty; a fallback when the manual address did not work out
        //    (Q11 — a manual address must not block auto-discovery forever). Skipped when USB has priority.
        if (!anyUsbPriority)
        {
            IReadOnlyList<DiscoveredDongle> discovered;
            try
            {
                // TryOpen is synchronous by contract and runs on the engine loop task (never on the UI thread):
                // block on the bounded discovery task; discovery uses ConfigureAwait(false) internally.
                discovered = _discover(port, TimeSpan.FromMilliseconds(_discoveryTimeoutMs), ct).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                discovered = Array.Empty<DiscoveredDongle>();
            }

            var count = 0;
            foreach (var d in discovered)
            {
                if (!found.Any(f => string.Equals(f.Ip, d.Ip, StringComparison.OrdinalIgnoreCase)))
                {
                    found.Add(d);
                }

                if (count >= WifiDiscovery.MaxCandidates)
                {
                    continue;
                }

                count++;
                if (anyUsbPriority)
                {
                    break;
                }

                var channel = TryCandidate(d.Ip, d.Port, d.Name);
                if (channel != null)
                {
                    return channel;
                }
            }
        }

        // 3. No candidate worked: map the most informative outcome to a state + cooldown.
        var fast = FastReconnectActive;
        string state;
        int cooldownSeconds;
        string detail;
        if (anyUsbPriority)
        {
            state = "usb_priority";
            cooldownSeconds = fast ? 1 : 5;
            detail = "USB is connected and has priority over Wi‑Fi";
        }
        else if (anyTokenMissing)
        {
            state = "token_missing";
            cooldownSeconds = 15;
            detail = "The dongle has no Wi‑Fi access configured; connect it over USB";
        }
        else if (anyAuthFailed)
        {
            state = "auth_failed";
            cooldownSeconds = 15;
            detail = "Could not confirm Wi‑Fi access; connect the dongle over USB";
        }
        else if (anyBusy)
        {
            state = "busy";
            cooldownSeconds = fast ? 2 : 8;
            detail = "Another Wi‑Fi client is connected to the dongle";
        }
        else
        {
            state = "no_device";
            cooldownSeconds = fast ? 1 : 5;
            detail = found.Count == 0 && host.Length == 0
                ? "No dongle found on the network"
                : "No dongle answered on the network";
        }

        var until = DateTime.UtcNow.AddSeconds(cooldownSeconds);
        lock (_lock)
        {
            _retryAfterUtc = until;
        }

        Publish(new WifiLinkSnapshot
        {
            Enabled = true,
            Mode = mode,
            State = state,
            TokenConfigured = true,
            Detail = detail,
            RetryAfterUtc = until,
            Found = found.ToList(),
        });
        LastAttemptDetail = $"wifi {state}: {detail}";
        return null;
    }

    private void Publish(WifiLinkSnapshot snapshot)
    {
        lock (_lock)
        {
            _snapshot = snapshot;
        }
    }

    private static string? ResolveIpv4(string host)
    {
        if (IPAddress.TryParse(host, out var literal))
        {
            return literal.AddressFamily == AddressFamily.InterNetwork ? literal.ToString() : null;
        }

        try
        {
            foreach (var address in Dns.GetHostAddresses(host))
            {
                if (address.AddressFamily == AddressFamily.InterNetwork)
                {
                    return address.ToString();
                }
            }
        }
        catch
        {
            // unresolvable host
        }

        return null;
    }
}
