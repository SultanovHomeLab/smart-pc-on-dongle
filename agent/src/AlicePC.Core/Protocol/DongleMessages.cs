using System.Globalization;

namespace AlicePC.Protocol;

/// <summary>Parsed @A|HELLO payload.</summary>
public sealed record HelloInfo
{
    public string? FirmwareVersion { get; init; }
    public int? Protocol { get; init; }
    public IReadOnlyList<int> Lamps { get; init; } = Array.Empty<int>();
    public bool? WolAvailable { get; init; }
    /// <summary>Target MAC from the dongle (12 hex) or "" when the dongle reports "-".</summary>
    public string? Mac { get; init; }
    public string? HidKey { get; init; }
    public bool? WolEnabled { get; init; }
    public bool? HidEnabled { get; init; }
    /// <summary>OTA capability: true when HELLO reports ota=1 (firmware 0.3.0+).</summary>
    public bool? Ota { get; init; }
    /// <summary>Network transport support (0.4.x): true when HELLO reports net=1 (network started AND TCP/UDP
    /// sockets are bound), false for net=0 (transient at boot before bind — see N17; or a persistent bind
    /// failure), null when the firmware predates net=0.4.0 (no key).</summary>
    public bool? Net { get; init; }
    /// <summary>Network extension version from net_ver (1 for 0.4.x); null when absent.</summary>
    public int? NetVersion { get; init; }
    public string Raw { get; init; } = string.Empty;
}

/// <summary>Parsed @A|STATE payload.</summary>
public sealed record StateInfo
{
    public bool? Pc { get; init; }
    public bool? Pending { get; init; }
    public int? Selected { get; init; }
    public IReadOnlyDictionary<int, bool> LampsOn { get; init; } = new Dictionary<int, bool>();
    public string Raw { get; init; } = string.Empty;
}

/// <summary>Parsed @A|EV|WAKE payload.</summary>
public sealed record WakeInfo
{
    public bool WolSent { get; init; }
    public bool HidSent { get; init; }
    public bool? HidMounted { get; init; }
    public string? Reason { get; init; }
}

/// <summary>Parsed @A|CONFIG|ok payload.</summary>
public sealed record ConfigAckInfo
{
    public bool? WolAvailable { get; init; }
    public string? Mac { get; init; }
    public string? HidKey { get; init; }
    public bool? WolEnabled { get; init; }
    public bool? HidEnabled { get; init; }
}

/// <summary>Typed parsers for dongle → agent messages; tolerant to missing/unknown fields.</summary>
public static class DongleMessages
{
    public static HelloInfo? ParseHello(ProtocolMessage message)
    {
        if (message.Kind != "HELLO")
        {
            return null;
        }

        var fw = message.Get("fw");
        if (fw is { Length: > 32 })
        {
            fw = fw[..32];
        }

        return new HelloInfo
        {
            FirmwareVersion = string.IsNullOrEmpty(fw) ? null : fw,
            Protocol = message.GetInt("proto"),
            Lamps = ParseLampsList(message.Get("lamps")),
            WolAvailable = message.GetBool("wol"),
            Mac = ParseMacField(message.Get("mac")),
            HidKey = NormalizeHidOrNull(message.Get("hid")),
            WolEnabled = message.GetBool("wol_enabled"),
            HidEnabled = message.GetBool("hid_enabled"),
            Ota = message.GetBool("ota"),
            Net = message.GetBool("net"),
            NetVersion = message.GetInt("net_ver"),
            Raw = message.Raw,
        };
    }

    public static StateInfo? ParseState(ProtocolMessage message)
    {
        if (message.Kind != "STATE")
        {
            return null;
        }

        return new StateInfo
        {
            Pc = message.GetBool("pc"),
            Pending = message.GetBool("pending"),
            Selected = message.GetInt("sel"),
            LampsOn = ParseLampStates(message.Get("lamps")),
            Raw = message.Raw,
        };
    }

    public static WakeInfo? ParseWake(ProtocolMessage message)
    {
        if (message.Kind != "EV" || message.Event != "WAKE")
        {
            return null;
        }

        return new WakeInfo
        {
            WolSent = message.GetBool("wol") ?? false,
            HidSent = message.GetBool("hid") ?? false,
            HidMounted = message.GetBool("hid_mounted"),
            Reason = message.Get("reason"),
        };
    }

    public static ConfigAckInfo? ParseConfigAck(ProtocolMessage message)
    {
        if (message.Kind != "CONFIG" || message.Status != "ok")
        {
            return null;
        }

        return new ConfigAckInfo
        {
            WolAvailable = message.GetBool("wol"),
            Mac = ParseMacField(message.Get("mac")),
            HidKey = NormalizeHidOrNull(message.Get("hid")),
            WolEnabled = message.GetBool("wol_enabled"),
            HidEnabled = message.GetBool("hid_enabled"),
        };
    }

    private static string? NormalizeHidOrNull(string? value)
    {
        return ProtocolValues.TryNormalizeHidKey(value, out var key) ? key : null;
    }

    private static string? ParseMacField(string? value)
    {
        if (value == null)
        {
            return null;
        }

        if (value == ProtocolConstants.MacNone)
        {
            return string.Empty;
        }

        return ProtocolValues.TryNormalizeMac(value, out var mac) ? mac : null;
    }

    /// <summary>Parses "4,5,6" (tolerant: ignores invalid/duplicate/out-of-range entries).</summary>
    public static IReadOnlyList<int> ParseLampsList(string? value)
    {
        var result = new List<int>();
        if (string.IsNullOrEmpty(value))
        {
            return result;
        }

        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var endpoint) &&
                endpoint is >= 1 and <= 65535)
            {
                if (!result.Contains(endpoint))
                {
                    result.Add(endpoint);
                }
            }
        }

        return result;
    }

    /// <summary>Parses "4:0,5:1,6:0" into a dictionary; invalid entries are ignored.</summary>
    public static IReadOnlyDictionary<int, bool> ParseLampStates(string? value)
    {
        var result = new Dictionary<int, bool>();
        if (string.IsNullOrEmpty(value))
        {
            return result;
        }

        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = part.IndexOf(':');
            if (colon <= 0 || colon == part.Length - 1)
            {
                continue;
            }

            if (!int.TryParse(part[..colon], NumberStyles.Integer, CultureInfo.InvariantCulture, out var endpoint) ||
                endpoint is < 1 or > 65535)
            {
                continue;
            }

            switch (part[(colon + 1)..])
            {
                case "1":
                    result[endpoint] = true;
                    break;
                case "0":
                    result[endpoint] = false;
                    break;
            }
        }

        return result;
    }
}

/// <summary>Mutable snapshot of what the dongle reported; engine owns it under a lock and clones for status.</summary>
public sealed class DongleSnapshot
{
    public bool HasHello { get; set; }
    public string? FirmwareVersion { get; set; }
    public int? Protocol { get; set; }
    public List<int> Lamps { get; set; } = new();
    public bool? WolAvailable { get; set; }
    public string? Mac { get; set; }
    public string? HidKey { get; set; }
    public bool? WolEnabled { get; set; }
    public bool? HidEnabled { get; set; }
    public bool? Ota { get; set; }
    public bool? NetAvailable { get; set; }
    public int? NetVersion { get; set; }
    public DateTime? HelloAtUtc { get; set; }

    public bool? Pc { get; set; }
    public bool? Pending { get; set; }
    public int? Selected { get; set; }
    public Dictionary<int, bool> LampsOn { get; set; } = new();
    public DateTime? StateAtUtc { get; set; }

    public DongleSnapshot Clone()
    {
        return new DongleSnapshot
        {
            HasHello = HasHello,
            FirmwareVersion = FirmwareVersion,
            Protocol = Protocol,
            Lamps = new List<int>(Lamps),
            WolAvailable = WolAvailable,
            Mac = Mac,
            HidKey = HidKey,
            WolEnabled = WolEnabled,
            HidEnabled = HidEnabled,
            Ota = Ota,
            NetAvailable = NetAvailable,
            NetVersion = NetVersion,
            HelloAtUtc = HelloAtUtc,
            Pc = Pc,
            Pending = Pending,
            Selected = Selected,
            LampsOn = new Dictionary<int, bool>(LampsOn),
            StateAtUtc = StateAtUtc,
        };
    }

    public void ApplyHello(HelloInfo hello, DateTime nowUtc)
    {
        HasHello = true;
        FirmwareVersion = hello.FirmwareVersion;
        Protocol = hello.Protocol;
        Lamps = new List<int>(hello.Lamps);
        WolAvailable = hello.WolAvailable;
        Mac = hello.Mac;
        HidKey = hello.HidKey;
        WolEnabled = hello.WolEnabled;
        HidEnabled = hello.HidEnabled;
        Ota = hello.Ota;
        NetAvailable = hello.Net;
        NetVersion = hello.NetVersion;
        HelloAtUtc = nowUtc;
    }

    public void ApplyState(StateInfo state, DateTime nowUtc)
    {
        if (state.Pc.HasValue)
        {
            Pc = state.Pc;
        }

        if (state.Pending.HasValue)
        {
            Pending = state.Pending;
        }

        if (state.Selected.HasValue)
        {
            Selected = state.Selected;
        }

        if (state.LampsOn.Count > 0 || (LampsOn.Count > 0 && state.LampsOn.Count == 0))
        {
            LampsOn = new Dictionary<int, bool>(state.LampsOn);
        }

        StateAtUtc = nowUtc;
    }

    public void ApplyConfigAck(ConfigAckInfo ack)
    {
        if (ack.WolAvailable.HasValue)
        {
            WolAvailable = ack.WolAvailable;
        }

        if (ack.Mac != null)
        {
            Mac = ack.Mac;
        }

        if (ack.HidKey != null)
        {
            HidKey = ack.HidKey;
        }

        if (ack.WolEnabled.HasValue)
        {
            WolEnabled = ack.WolEnabled;
        }

        if (ack.HidEnabled.HasValue)
        {
            HidEnabled = ack.HidEnabled;
        }
    }
}
