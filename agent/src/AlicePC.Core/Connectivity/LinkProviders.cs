using System.Globalization;
using System.IO.Ports;
using System.Management;
using System.Text.RegularExpressions;
using AlicePC.Config;
using AlicePC.Protocol;

namespace AlicePC.Connectivity;

/// <summary>Opens a channel to the dongle; returns null when no dongle is available right now.</summary>
public interface IDongleLinkProvider
{
    /// <summary>Attempts to open a channel with the current configuration (port selection, Wi‑Fi settings).</summary>
    IByteChannel? TryOpen(AgentConfig config, CancellationToken ct);

    /// <summary>Human-readable detail of the last attempt (for logs/status).</summary>
    string? LastAttemptDetail { get; }

    /// <summary>Transport of the last successful <see cref="TryOpen"/>: "usb", "wifi" or the dev mock "tcp(dev)".</summary>
    string TransportName { get; }

    /// <summary>
    /// v0.6.0 (B1): the PC has just resumed from sleep/hibernate — retry discovery fast for the given window
    /// (1–2 s cooldown instead of 5 s) and drop any cooldown left over from before the sleep. Providers without a
    /// discovery cooldown (USB/dev TCP) keep the default no-op.
    /// </summary>
    void NoteResume(TimeSpan fastWindow)
    {
    }

    /// <summary>
    /// v0.7.0: OTA over Wi‑Fi — the dongle has just accepted the image and is rebooting; its TCP endpoint
    /// and UDP discovery are unavailable for several seconds. Retry discovery/AUTH fast for the given window
    /// (1–2 s cooldown instead of 5–8 s) and drop a cooldown left from the transfer. USB/dev TCP keep the default
    /// no-op (their reconnect is a plain open every 1 s during the engine's fast window).
    /// </summary>
    void NoteOtaReboot(TimeSpan fastWindow)
    {
    }
}

/// <summary>Finds the dongle's COM port: WMI VID/PID match, then @A|HELLO probe, or manual COM.</summary>
public static class SerialPortLocator
{
    public const string DongleVidPid = "VID_303A&PID_82A0";
    private static readonly Regex ComRegex = new(@"\((COM\d+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>COM ports whose PnP device ID contains VID_303A&amp;PID_82A0.</summary>
    public static IReadOnlyList<string> FindDongleComPorts()
    {
        var ports = new List<string>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE PNPDeviceID LIKE '%VID_303A%'");
            foreach (var item in searcher.Get())
            {
                try
                {
                    var pnpId = item["PNPDeviceID"] as string ?? string.Empty;
                    if (!pnpId.Contains(DongleVidPid, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var name = item["Name"] as string ?? string.Empty;
                    var match = ComRegex.Match(name);
                    if (match.Success)
                    {
                        var com = match.Groups[1].Value.ToUpperInvariant();
                        if (!ports.Contains(com, StringComparer.OrdinalIgnoreCase))
                        {
                            ports.Add(com);
                        }
                    }
                }
                catch
                {
                    // skip a broken WMI object
                }
            }
        }
        catch
        {
            // WMI unavailable: caller falls back to probing all COM ports / manual mode.
        }

        return ports;
    }

    /// <summary>All COM port names present in the registry, sorted numerically.</summary>
    public static IReadOnlyList<string> GetAllComPorts()
    {
        try
        {
            return SerialPort.GetPortNames()
                .Select(p => p.Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(PortNumber)
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// COM ports of USB-attached serial devices (PNPDeviceID starting with "USB\"), excluding the dongle's own
    /// VID/PID (those are returned by <see cref="FindDongleComPorts"/>). Used ONLY for the opt-in extended
    /// search (<c>port.probe=true</c>); the default auto mode never touches these ports.
    /// </summary>
    public static IReadOnlyList<string> FindUsbComPorts()
    {
        var ports = new List<string>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'USB%'");
            foreach (var item in searcher.Get())
            {
                try
                {
                    var pnpId = item["PNPDeviceID"] as string ?? string.Empty;
                    if (!IsUsbPnpId(pnpId) || pnpId.Contains(DongleVidPid, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var name = item["Name"] as string ?? string.Empty;
                    var match = ComRegex.Match(name);
                    if (match.Success)
                    {
                        var com = match.Groups[1].Value.ToUpperInvariant();
                        if (!ports.Contains(com, StringComparer.OrdinalIgnoreCase))
                        {
                            ports.Add(com);
                        }
                    }
                }
                catch
                {
                    // skip a broken WMI object
                }
            }
        }
        catch
        {
            // WMI unavailable: extended search simply finds nothing
        }

        return ports;
    }

    /// <summary>True for PnP device IDs of USB devices (USB\VID_...); PCI, Bluetooth, ACPI etc. are not USB serial.</summary>
    public static bool IsUsbPnpId(string? pnpId) =>
        !string.IsNullOrEmpty(pnpId) && pnpId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase);

    private static int PortNumber(string name)
    {
        var digits = new string(name.Where(char.IsDigit).ToArray());
        return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : int.MaxValue;
    }

    /// <summary>Extracts "COM5" from strings like "USB Serial Device (COM5)".</summary>
    public static string? ExtractComName(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var match = ComRegex.Match(text);
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : null;
    }
}

/// <summary>
/// Serial link provider used by the real service.
/// auto: only a responsive dongle port matched by WMI VID_303A&amp;PID_82A0; with the opt-in extended search
/// (<c>port.probe=true</c>) USB-attached serial ports are probed too. Arbitrary COM ports are never written to.
/// manual: open the configured COM port (the engine performs the HELLO handshake).
/// </summary>
public sealed class SerialLinkProvider : IDongleLinkProvider
{
    private readonly string _agentVersion;
    private readonly int _probeTimeoutMs;
    private readonly Func<IReadOnlyList<string>> _findDonglePorts;
    private readonly Func<IReadOnlyList<string>> _findUsbPorts;

    public SerialLinkProvider(
        string agentVersion,
        int probeTimeoutMs = 600,
        Func<IReadOnlyList<string>>? findDonglePorts = null,
        Func<IReadOnlyList<string>>? findUsbPorts = null)
    {
        _agentVersion = agentVersion;
        _probeTimeoutMs = probeTimeoutMs;
        _findDonglePorts = findDonglePorts ?? SerialPortLocator.FindDongleComPorts;
        _findUsbPorts = findUsbPorts ?? SerialPortLocator.FindUsbComPorts;
    }

    public string? LastAttemptDetail { get; private set; }

    public string TransportName => "usb";

    public IByteChannel? TryOpen(AgentConfig config, CancellationToken ct)
    {
        var port = config?.Port;
        var mode = port?.Mode ?? "auto";
        var manualName = port?.Name ?? string.Empty;
        if (mode == "manual")
        {
            if (string.IsNullOrEmpty(manualName))
            {
                LastAttemptDetail = "manual port mode without port name";
                return null;
            }

            return OpenManual(manualName);
        }

        var dongleCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string>();
        foreach (var com in _findDonglePorts())
        {
            if (!candidates.Contains(com, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(com);
                dongleCandidates.Add(com);
            }
        }

        var extendedProbe = port?.Probe == true;
        if (extendedProbe)
        {
            foreach (var com in _findUsbPorts())
            {
                if (!candidates.Contains(com, StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(com);
                }
            }
        }

        foreach (var com in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var channel = TryProbe(com, ct);
            if (channel != null)
            {
                LastAttemptDetail = dongleCandidates.Contains(com)
                    ? $"{com} (VID_303A&PID_82A0)"
                    : $"{com} (USB serial probe, port.probe=true)";
                return channel;
            }
        }

        LastAttemptDetail = candidates.Count > 0
            ? $"candidate port(s) {string.Join(",", candidates)} did not answer HELLO"
            : extendedProbe
                ? "no VID_303A&PID_82A0 dongle or USB serial COM port found"
                : "no VID_303A&PID_82A0 dongle port found (manual COM or extended USB search can be enabled in settings)";
        return null;
    }

    private IByteChannel? OpenManual(string portName)
    {
        try
        {
            var channel = new SerialChannel(portName);
            LastAttemptDetail = $"{portName} (manual)";
            return channel;
        }
        catch (Exception ex)
        {
            LastAttemptDetail = $"cannot open {portName}: {ex.Message}";
            return null;
        }
    }

    private IByteChannel? TryProbe(string portName, CancellationToken ct)
    {
        SerialChannel? channel = null;
        try
        {
            channel = new SerialChannel(portName);
            if (!ProbeHello(channel, ct))
            {
                channel.Dispose();
                return null;
            }

            return channel;
        }
        catch
        {
            channel?.Dispose();
            return null;
        }
    }

    /// <summary>Sends @A|HELLO and waits for an @A|HELLO reply. Consumes the probe response lines.</summary>
    private bool ProbeHello(SerialChannel channel, CancellationToken ct)
    {
        try
        {
            if (!channel.WriteLine(ProtocolOut.Hello(_agentVersion)))
            {
                return false;
            }

            var assembler = new LineAssembler();
            var buffer = new byte[512];
            var deadline = Environment.TickCount64 + _probeTimeoutMs;
            while (Environment.TickCount64 < deadline && !ct.IsCancellationRequested)
            {
                var remaining = (int)Math.Max(1, deadline - Environment.TickCount64);
                var n = channel.Read(buffer, 0, buffer.Length, Math.Min(100, remaining));
                if (n < 0)
                {
                    return false;
                }

                if (n == 0)
                {
                    continue;
                }

                foreach (var line in assembler.Feed(buffer.AsSpan(0, n)))
                {
                    if (line.Overflow)
                    {
                        continue;
                    }

                    if (ProtocolParser.TryParse(line.Text, out var message) &&
                        message.Kind == "HELLO" &&
                        !string.IsNullOrEmpty(line.Text) &&
                        line.Text.StartsWith("@A|HELLO", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Dev/test link provider: connects to the Python/C# mock dongle over TCP. Never used by the service.</summary>
public sealed class TcpLinkProvider : IDongleLinkProvider
{
    private readonly string _host;
    private readonly int _port;
    private readonly int _connectTimeoutMs;

    public TcpLinkProvider(string host, int port, int connectTimeoutMs = 1500)
    {
        _host = host;
        _port = port;
        _connectTimeoutMs = connectTimeoutMs;
    }

    public string? LastAttemptDetail { get; private set; }

    public string TransportName => "tcp(dev)";

    public IByteChannel? TryOpen(AgentConfig config, CancellationToken ct)
    {
        var channel = TcpChannel.TryOpen(_host, _port, _connectTimeoutMs, ct);
        LastAttemptDetail = channel != null ? $"tcp://{_host}:{_port}" : $"tcp://{_host}:{_port} unavailable";
        return channel;
    }
}
