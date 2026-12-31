using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using AlicePC.Protocol;
using AlicePC.Update;

namespace AlicePC.Config;

public sealed class LampConfig
{
    /// <summary>User-set name; empty means "use the localized name of the action".</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Fixed by endpoint since v0.2.0: 4 = hibernate, 5 = sleep, 6 = shutdown, other = none. The field is kept in
    /// config.json for backward compatibility and is normalized to the fixed value (the UI has no mapping control).
    /// </summary>
    public string Action { get; set; } = "none";
}

public sealed class WolConfig
{
    public bool Enabled { get; set; } = true;

    /// <summary>12 uppercase hex chars, or empty to use auto-detected physical Ethernet MAC.</summary>
    public string Mac { get; set; } = string.Empty;
}

public sealed class HidConfig
{
    public bool Enabled { get; set; } = true;

    /// <summary>SPACE | ESC | RCLICK | NONE</summary>
    public string Key { get; set; } = "SPACE";
}

public sealed class PortConfig
{
    /// <summary>auto | manual</summary>
    public string Mode { get; set; } = "auto";

    /// <summary>COMx, used when Mode == manual.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Extended auto-search: when true (auto mode only), USB-attached COM ports are probed with @A|HELLO in
    /// addition to the VID_303A&amp;PID_82A0 match. Off by default: arbitrary COM ports are never written to.
    /// Needed only for non-standard firmware (e.g. stage-A USB Serial/JTAG on a different VID/PID); those
    /// builds can simply use manual COM mode instead.
    /// </summary>
    public bool Probe { get; set; }
}

/// <summary>Firmware update settings (v0.3.0): where to look for a release manifest (https URL or local path).</summary>
public sealed class UpdateConfig
{
    /// <summary>Empty = not configured; https URL of alicepc-manifest.json or a local manifest/release directory.</summary>
    public string Source { get; set; } = string.Empty;
}

/// <summary>
/// Wi‑Fi fallback settings (v0.4.0, config version 3). Defaults: enabled, no manual host, port 3232, no token
/// (the agent generates a 32-byte token at start and binds it to the dongle over USB: PROVISION|TOKEN).
/// <see cref="Token"/> is a secret: never logged, never returned by status/getconfig/setconfig/diagnose/UI
/// (only "configured / not configured"). It is stored in config.json (S1 model: %ProgramData%\AlicePC grants
/// BUILTIN\Users read; this residual risk is documented in README/report — decision Q2).
/// </summary>
public sealed class WifiConfig
{
    /// <summary>"Use Wi‑Fi when USB is unavailable" (default true).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Empty = auto-discovery (UDP 3232); otherwise a manual IPv4 address or hostname (tried first;
    /// discovery remains the fallback when it does not answer).</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>TCP port of the dongle's Wi‑Fi transport (default 3232; 1..65535).</summary>
    public int Port { get; set; } = 3232;

    /// <summary>64 lowercase hex (32 random bytes). Secret — see the class summary.</summary>
    public string Token { get; set; } = string.Empty;
}

public sealed class AgentConfig
{
    public const int CurrentVersion = 3;
    public const int MaxLampNameLength = 64;
    public const int DefaultPowerDelaySeconds = 10;
    public const int MinPowerDelaySeconds = 0;
    public const int MaxPowerDelaySeconds = 60;

    public int Version { get; set; } = CurrentVersion;
    public string Language { get; set; } = "auto";

    /// <summary>
    /// Delay before a power action (hibernate/sleep/shutdown), in seconds; 0 = no delay. One setting for all
    /// three actions and for both MAIN_OFF and the tray buttons. For shutdown the delay is passed to the OS as
    /// shutdown.exe /s /f /t N (the agent does not wait itself); hibernate and sleep use the agent's own timer.
    /// </summary>
    public int PowerDelaySeconds { get; set; } = DefaultPowerDelaySeconds;

    public Dictionary<string, LampConfig> Lamps { get; set; } = new();
    public WolConfig Wol { get; set; } = new();
    public HidConfig Hid { get; set; } = new();
    public PortConfig Port { get; set; } = new();
    public UpdateConfig Update { get; set; } = new();
    public WifiConfig Wifi { get; set; } = new();

    public static AgentConfig CreateDefault(string? detectedMac = null)
    {
        var mac = string.Empty;
        if (ProtocolValues.TryNormalizeMac(detectedMac, out var normalized))
        {
            mac = normalized;
        }

        return new AgentConfig
        {
            Version = CurrentVersion,
            Language = "auto",
            PowerDelaySeconds = DefaultPowerDelaySeconds,
            Lamps = new Dictionary<string, LampConfig>
            {
                ["4"] = new() { Name = string.Empty, Action = "hibernate" },
                ["5"] = new() { Name = string.Empty, Action = "sleep" },
                ["6"] = new() { Name = string.Empty, Action = "shutdown" },
            },
            Wol = new WolConfig { Enabled = true, Mac = mac },
            Hid = new HidConfig { Enabled = true, Key = "SPACE" },
            Port = new PortConfig { Mode = "auto", Name = string.Empty, Probe = false },
            Update = new UpdateConfig(),
            Wifi = new WifiConfig(),
        };
    }

    public AgentConfig Clone()
    {
        var copy = new AgentConfig
        {
            Version = Version,
            Language = Language,
            PowerDelaySeconds = PowerDelaySeconds,
            Lamps = new Dictionary<string, LampConfig>(StringComparer.Ordinal),
            Wol = new WolConfig { Enabled = Wol?.Enabled ?? true, Mac = Wol?.Mac ?? string.Empty },
            Hid = new HidConfig { Enabled = Hid?.Enabled ?? true, Key = Hid?.Key ?? "SPACE" },
            Port = new PortConfig { Mode = Port?.Mode ?? "auto", Name = Port?.Name ?? string.Empty, Probe = Port?.Probe ?? false },
            Update = new UpdateConfig { Source = Update?.Source ?? string.Empty },
            Wifi = new WifiConfig { Enabled = Wifi?.Enabled ?? true, Host = Wifi?.Host ?? string.Empty, Port = Wifi?.Port is >= 1 and <= 65535 ? Wifi.Port : 3232, Token = Wifi?.Token ?? string.Empty },
        };

        if (Lamps != null)
        {
            foreach (var pair in Lamps)
            {
                copy.Lamps[pair.Key] = new LampConfig
                {
                    Name = pair.Value?.Name ?? string.Empty,
                    Action = pair.Value?.Action ?? "none",
                };
            }
        }

        return copy;
    }
}

public static class ConfigJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly JsonSerializerOptions Compact = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

public sealed record ConfigNormalizationResult(AgentConfig Config, List<string> Errors, List<string> Warnings);

/// <summary>Validation and normalization of the agent configuration, shared by load and setconfig paths.</summary>
public static class ConfigNormalizer
{
    public static ConfigNormalizationResult Normalize(AgentConfig? input, bool strict)
    {
        input ??= new AgentConfig();
        var errors = new List<string>();
        var warnings = new List<string>();
        var result = new AgentConfig { Version = AgentConfig.CurrentVersion };

        if (input.Version == 2)
        {
            // v0.4.0: config v2 → v3 migration (Wi‑Fi defaults are added). A warning makes ConfigStore persist the
            // migrated file; all existing fields/settings are preserved.
            warnings.Add("config version 2 migrated to 3 (Wi‑Fi fallback defaults added)");
        }
        else if (input.Version != 0 && input.Version != AgentConfig.CurrentVersion)
        {
            if (strict)
            {
                errors.Add("unsupported_version");
            }
            else
            {
                warnings.Add($"config version {input.Version} is not {AgentConfig.CurrentVersion}; using {AgentConfig.CurrentVersion}");
            }
        }

        // language
        if (ProtocolValues.TryNormalizeLanguage(input.Language, out var language))
        {
            result.Language = language;
        }
        else if (string.IsNullOrWhiteSpace(input.Language))
        {
            result.Language = "auto";
        }
        else
        {
            if (strict)
            {
                errors.Add("invalid_language");
            }
            else
            {
                warnings.Add($"invalid language '{input.Language}', using auto");
            }

            result.Language = "auto";
        }

        // lamps
        var delay = input.PowerDelaySeconds;
        if (delay < AgentConfig.MinPowerDelaySeconds || delay > AgentConfig.MaxPowerDelaySeconds)
        {
            if (strict)
            {
                errors.Add("invalid_power_delay");
            }
            else
            {
                var clamped = Math.Clamp(delay, AgentConfig.MinPowerDelaySeconds, AgentConfig.MaxPowerDelaySeconds);
                warnings.Add($"power delay {delay} s is out of range {AgentConfig.MinPowerDelaySeconds}..{AgentConfig.MaxPowerDelaySeconds}, using {clamped} s");
                delay = clamped;
            }
        }

        // Always keep the normalized value in range, even in strict mode (where the error is reported instead).
        result.PowerDelaySeconds = Math.Clamp(delay, AgentConfig.MinPowerDelaySeconds, AgentConfig.MaxPowerDelaySeconds);

        // lamps
        var lamps = new Dictionary<int, LampConfig>();
        if (input.Lamps != null)
        {
            foreach (var pair in input.Lamps)
            {
                if (!int.TryParse(pair.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var endpoint) ||
                    endpoint is < 1 or > 65535)
                {
                    if (strict)
                    {
                        errors.Add("invalid_endpoint");
                    }
                    else
                    {
                        warnings.Add($"invalid lamp endpoint '{pair.Key}' ignored");
                    }

                    continue;
                }

                var source = pair.Value ?? new LampConfig();
                var name = (source.Name ?? string.Empty).Trim();
                if (name.Length > AgentConfig.MaxLampNameLength)
                {
                    if (strict)
                    {
                        errors.Add("name_too_long");
                    }
                    else
                    {
                        warnings.Add($"lamp {endpoint} name too long, truncated");
                    }

                    name = name[..AgentConfig.MaxLampNameLength];
                }

                // v0.2.0: the endpoint→action mapping is fixed (4→hibernate, 5→sleep, 6→shutdown, others→none).
                // Any legacy per-endpoint action in config.json is ignored and normalized to the fixed value.
                lamps[endpoint] = new LampConfig { Name = name, Action = ActionMapper.DefaultActionForEndpoint(endpoint) };
            }
        }

        // The three known lamps always exist; new endpoints reported by the dongle are added by the engine.
        foreach (var endpoint in new[] { 4, 5, 6 })
        {
            if (!lamps.ContainsKey(endpoint))
            {
                lamps[endpoint] = new LampConfig { Name = string.Empty, Action = ActionMapper.DefaultActionForEndpoint(endpoint) };
            }
        }

        result.Lamps = new Dictionary<string, LampConfig>(StringComparer.Ordinal);
        foreach (var endpoint in lamps.Keys.OrderBy(k => k))
        {
            result.Lamps[endpoint.ToString(CultureInfo.InvariantCulture)] = lamps[endpoint];
        }

        // wol
        var wol = input.Wol ?? new WolConfig();
        result.Wol = new WolConfig { Enabled = wol.Enabled };
        if (ProtocolValues.TryNormalizeMac(wol.Mac, out var mac))
        {
            result.Wol.Mac = mac;
        }
        else
        {
            if (strict)
            {
                errors.Add("invalid_mac");
            }
            else
            {
                warnings.Add("invalid WOL MAC cleared");
            }

            result.Wol.Mac = string.Empty;
        }

        // hid
        var hid = input.Hid ?? new HidConfig();
        result.Hid = new HidConfig { Enabled = hid.Enabled };
        if (ProtocolValues.TryNormalizeHidKey(hid.Key, out var key))
        {
            result.Hid.Key = key;
        }
        else if (string.IsNullOrWhiteSpace(hid.Key))
        {
            result.Hid.Key = "SPACE";
        }
        else
        {
            if (strict)
            {
                errors.Add("invalid_hid_key");
            }
            else
            {
                warnings.Add($"invalid HID key '{hid.Key}', using SPACE");
            }

            result.Hid.Key = "SPACE";
        }

        // port
        var port = input.Port ?? new PortConfig();
        result.Port = new PortConfig();
        if (ProtocolValues.TryNormalizePortMode(port.Mode, out var mode))
        {
            result.Port.Mode = mode;
        }
        else if (string.IsNullOrWhiteSpace(port.Mode))
        {
            result.Port.Mode = "auto";
        }
        else
        {
            if (strict)
            {
                errors.Add("invalid_port_mode");
            }
            else
            {
                warnings.Add($"invalid port mode '{port.Mode}', using auto");
            }

            result.Port.Mode = "auto";
        }

        if (ProtocolValues.TryNormalizeComPort(port.Name, out var com))
        {
            result.Port.Name = com;
        }
        else
        {
            if (strict)
            {
                errors.Add("invalid_port");
            }
            else
            {
                warnings.Add($"invalid COM port '{port.Name}', cleared");
            }

            result.Port.Name = string.Empty;
        }

        result.Port.Probe = port.Probe;

        if (result.Port.Mode == "manual" && result.Port.Name.Length == 0)
        {
            if (strict)
            {
                errors.Add("invalid_port");
            }
            else
            {
                warnings.Add("manual port mode without a port name, using auto");
                result.Port.Mode = "auto";
            }
        }

        // update source (v0.3.0): https URL or local manifest/release path. Empty is valid (= not configured).
        var updateSource = (input.Update?.Source ?? string.Empty).Trim();
        if (!FirmwareUpdate.IsValidSource(updateSource))
        {
            if (strict)
            {
                errors.Add("invalid_update_source");
            }
            else
            {
                warnings.Add("invalid update source cleared");
            }

            updateSource = string.Empty;
        }

        result.Update = new UpdateConfig { Source = updateSource };

        // wifi (v0.4.0, config v3)
        var wifi = input.Wifi ?? new WifiConfig();
        var wifiHost = (wifi.Host ?? string.Empty).Trim();
        if (wifiHost.Length > 0 && !IsValidWifiHost(wifiHost))
        {
            if (strict)
            {
                errors.Add("invalid_wifi_host");
            }
            else
            {
                warnings.Add("invalid Wi‑Fi host cleared");
            }

            wifiHost = string.Empty;
        }

        var wifiPort = wifi.Port;
        if (wifiPort is < 1 or > 65535)
        {
            if (strict)
            {
                errors.Add("invalid_wifi_port");
            }
            else
            {
                warnings.Add($"invalid Wi‑Fi port {wifiPort}, using 3232");
            }

            wifiPort = 3232;
        }

        var wifiToken = (wifi.Token ?? string.Empty).Trim().ToLowerInvariant();
        if (wifiToken.Length > 0 && !IsValidWifiToken(wifiToken))
        {
            if (strict)
            {
                errors.Add("invalid_wifi_token");
            }
            else
            {
                // Never echo the value: it is a secret.
                warnings.Add("invalid Wi‑Fi access token ignored (will be regenerated)");
            }

            wifiToken = string.Empty;
        }

        result.Wifi = new WifiConfig { Enabled = wifi.Enabled, Host = wifiHost, Port = wifiPort, Token = wifiToken };

        return new ConfigNormalizationResult(result, errors, warnings);
    }

    /// <summary>Manual Wi‑Fi host: 1..253 chars of [A-Za-z0-9.-] (IPv4 or hostname; no scheme/port/path).</summary>
    public static bool IsValidWifiHost(string host)
    {
        if (host.Length is 0 or > 253)
        {
            return false;
        }

        foreach (var ch in host)
        {
            var ok = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch is '.' or '-';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Wi‑Fi access token: exactly 64 lowercase hex characters (32 bytes).</summary>
    public static bool IsValidWifiToken(string token)
    {
        if (token.Length != 64)
        {
            return false;
        }

        foreach (var ch in token)
        {
            var ok = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f');
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Maps a lamp endpoint to the configured PC action (with protocol defaults).</summary>
public static class ActionMapper
{
    public static string DefaultActionForEndpoint(int endpoint) => endpoint switch
    {
        4 => "hibernate",
        5 => "sleep",
        6 => "shutdown",
        _ => "none",
    };

    /// <summary>
    /// v0.2.0: the mapping is fixed by hardware endpoint (4→hibernate, 5→sleep, 6→shutdown, anything else→none).
    /// Per-endpoint action overrides from older configs are ignored; the UI only renames the three modes.
    /// </summary>
    public static string Resolve(AgentConfig config, int endpoint) => DefaultActionForEndpoint(endpoint);
}
