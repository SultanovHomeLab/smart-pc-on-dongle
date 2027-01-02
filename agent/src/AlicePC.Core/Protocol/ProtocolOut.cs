using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AlicePC.Protocol;

/// <summary>Builds agent → dongle protocol commands (exact wire format of protocol v2).</summary>
public static class ProtocolOut
{
    /// <summary>v0.7.14: the HELLO advertises that the agent accepts the dongle's ring journal
    /// (<c>@A|JOURNAL|…</c>, firmware 0.7.7+): <c>@A|HELLO|agent=&lt;ver&gt;|journal=1</c>. Older firmware ignores the extra
    /// field; protocol v2 is unchanged. The dongle starts sending journal batches only after it has seen journal=1.</summary>
    public static string Hello(string agentVersion) =>
        $"@A|HELLO|agent={SanitizeVersion(agentVersion)}|journal=1";

    /// <summary>v0.7.14: acknowledges a dongle journal batch — every event of the batch has been written to
    /// dongle.log, so the dongle may drop the entries up to <paramref name="lastSeq"/>. Sent only after that write and
    /// only on the active channel the batch arrived on; a normal protocol line, never part of the OTA stream.</summary>
    public static string JournalAck(long lastSeq) =>
        $"@A|JOURNAL|ACK|last_seq={lastSeq.ToString(CultureInfo.InvariantCulture)}";

    public const string Get = "@A|GET";

    public static string State(bool pcOn) => pcOn ? "@A|STATE|ON" : "@A|STATE|OFF";

    /// <summary>SELECT (v0.5.0, firmware 0.5.0+ ): selects which shutdown mode the dongle's three switches
    /// use: 4 = hibernate, 5 = sleep, 6 = shutdown. The dongle confirms with STATE (sel=…) and SELECT|ok|sel=…,
    /// or refuses with ERR|cmd=SELECT|reason=bad_arg|internal|not_ready. This only changes the stored selection —
    /// it is NOT a power action and never produces MAIN_OFF/PC_ACTION; pc/pending stay unchanged.</summary>
    public static string Select(int endpoint) => $"@A|SELECT|sel={endpoint}";

    /// <summary>v0.6.0: pairing status query — <c>@A|PAIR</c> (same as <c>@A|PAIR|GET</c>). The dongle answers
    /// <c>@A|PAIR|state|commissioned=0|1|fabrics=N|window=0|1|remaining=S</c> or, on firmware older than 0.6.0,
    /// <c>@A|ERR|cmd=PAIR|reason=unknown_cmd</c>. Works over USB and AUTH-TCP.</summary>
    public const string PairGet = "@A|PAIR";

    /// <summary>v0.6.0: open the 15-minute commissioning window (no reset); answer <c>@A|PAIR|ok|window=1|remaining=S</c>.
    /// Idempotent when already open (remaining is the actual remaining time; the window is not extended).</summary>
    public const string PairOpen = "@A|PAIR|OPEN";

    /// <summary>v0.6.0: close the commissioning window; answer <c>@A|PAIR|ok|window=0|remaining=0</c> (idempotent).</summary>
    public const string PairClose = "@A|PAIR|CLOSE";

    /// <summary>v0.6.0: reset pairing (Matter fabrics/KVS; keeps alice_agent/settings/wifi_token). Answer before the
    /// reboot: <c>@A|RESET|ok|kind=pairing|reboot=1</c>; after the reboot the 15-minute window opens automatically.
    /// Allowed over USB and AUTH-TCP.</summary>
    public const string ResetPairing = "@A|RESET|PAIRING";

    /// <summary>v0.6.0: full reset (Matter + alice_agent + wifi_token + settings; the firmware stays). Answer
    /// <c>@A|RESET|ok|kind=full|reboot=1</c>; USB ONLY — over TCP the dongle answers
    /// <c>@A|ERR|cmd=RESET|reason=usb_only</c>.</summary>
    public const string ResetFull = "@A|RESET|FULL";

    /// <summary>PROVISION (USB only, firmware 0.4.x / net_ver=1): binds the agent's 32-byte Wi‑Fi token to the
    /// dongle. The resulting line contains the secret token and must NEVER be logged as-is (log TOKEN=***).</summary>
    public static string Provision(string tokenHex) => $"@A|PROVISION|TOKEN={tokenHex}";

    public static string TestWol = "@A|TEST|WOL";
    public static string TestHid = "@A|TEST|HID";

    /// <summary>
    /// CONFIG command. All four fields are sent; WOL_MAC is omitted when no MAC is configured
    /// (protocol v2 does not define a way to clear the stored MAC).
    /// </summary>
    public static string Config(string? mac12Hex, string hidKey, bool wolEnabled, bool hidEnabled)
    {
        var sb = new StringBuilder("@A|CONFIG");
        if (!string.IsNullOrEmpty(mac12Hex))
        {
            sb.Append("|WOL_MAC=").Append(mac12Hex);
        }

        sb.Append("|HID_KEY=").Append(hidKey)
          .Append("|WOL_ENABLED=").Append(wolEnabled ? '1' : '0')
          .Append("|HID_ENABLED=").Append(hidEnabled ? '1' : '0');
        return sb.ToString();
    }

    public static string SanitizeVersion(string? version)
    {
        var clean = Regex.Replace(version ?? string.Empty, "[^A-Za-z0-9._+-]+", "-").Trim('-');
        if (clean.Length == 0)
        {
            clean = "0";
        }

        return clean.Length > 24 ? clean[..24] : clean;
    }
}

/// <summary>Normalization/validation helpers shared by the protocol and config layers.</summary>
public static class ProtocolValues
{
    /// <summary>
    /// Normalizes a MAC address to 12 uppercase hex chars. Accepts AABBCCDDEEFF, AA:BB:CC:DD:EE:FF,
    /// AA-BB-CC-DD-EE-FF (and mixed separators/spaces). An empty/whitespace input yields "" (no MAC)
    /// and returns true. Returns false for anything else.
    /// </summary>
    public static bool TryNormalizeMac(string? input, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return true;
        }

        var sb = new StringBuilder(12);
        foreach (var ch in input.Trim())
        {
            if (ch is ':' or '-' or ' ' or '.')
            {
                continue;
            }

            if (ch is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F')
            {
                sb.Append(char.ToUpperInvariant(ch));
            }
            else
            {
                return false;
            }
        }

        if (sb.Length != 12)
        {
            return false;
        }

        normalized = sb.ToString();
        return true;
    }

    /// <summary>Formats 12 hex chars as AA-BB-CC-DD-EE-FF for display. Returns input unchanged if not valid.</summary>
    public static string FormatMacForDisplay(string? mac12Hex)
    {
        if (!TryNormalizeMac(mac12Hex, out var mac) || mac.Length != 12)
        {
            return mac12Hex ?? string.Empty;
        }

        return string.Join('-', Enumerable.Range(0, 6).Select(i => mac.Substring(i * 2, 2)));
    }

    public static bool TryNormalizeHidKey(string? input, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var upper = input.Trim().ToUpperInvariant();
        foreach (var key in ProtocolConstants.HidKeys)
        {
            if (key == upper)
            {
                normalized = upper;
                return true;
            }
        }

        return false;
    }

    public static bool TryNormalizeAction(string? input, out string action)
    {
        action = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var lower = input.Trim().ToLowerInvariant();
        if (lower is "hibernate" or "sleep" or "shutdown" or "none")
        {
            action = lower;
            return true;
        }

        return false;
    }

    public static bool TryNormalizeLanguage(string? input, out string language)
    {
        language = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var lower = input.Trim().ToLowerInvariant();
        if (lower is "auto" or "ru" or "en")
        {
            language = lower;
            return true;
        }

        return false;
    }

    public static bool TryNormalizePortMode(string? input, out string mode)
    {
        mode = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var lower = input.Trim().ToLowerInvariant();
        if (lower is "auto" or "manual")
        {
            mode = lower;
            return true;
        }

        return false;
    }

    /// <summary>COM1..COM256 (Windows supports COM1-COM256 for serial ports).</summary>
    public static bool TryNormalizeComPort(string? input, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return true; // empty is allowed (no manual port)
        }

        var upper = input.Trim().ToUpperInvariant();
        if (upper.StartsWith("\\\\.\\", StringComparison.Ordinal))
        {
            upper = upper[4..];
        }

        if (Regex.IsMatch(upper, "^COM([1-9]|1[0-9]|2[0-4][0-9]|25[0-6])$"))
        {
            normalized = upper;
            return true;
        }

        return false;
    }
}
