using AlicePC.Update;

namespace AlicePC.Agent;

/// <summary>
/// v0.6.0: pairing state as reported by the dongle for <c>@A|PAIR</c> / <c>@A|PAIR|OPEN</c>.
/// All fields are nullable and parsed tolerantly (extra/unknown fields ignored, order/case-insensitive).
/// </summary>
public sealed class PairingInfo
{
    /// <summary>False when the dongle answered <c>ERR|cmd=PAIR|reason=unknown_cmd</c> (firmware older than 0.6.0).</summary>
    public bool Supported { get; set; } = true;

    public bool? Commissioned { get; set; }
    public int? Fabrics { get; set; }
    public bool? WindowOpen { get; set; }
    public int? RemainingSeconds { get; set; }

    /// <summary>Dongle firmware / transport, copied from the engine's snapshot for diagnostics (not from the PAIR line).</summary>
    public string? Firmware { get; set; }
    public string? Transport { get; set; }

    /// <summary>Reason when <see cref="Supported"/> is false (e.g. unknown_cmd), or a timeout/disconnect marker.</summary>
    public string? Reason { get; set; }
}

/// <summary>
/// v0.6.0: the pure UI rules of the "Pairing" tab and the Status pairing block — which text/error key to
/// show, which buttons are allowed (firmware 0.6.0+, FULL only over USB) and when the QR is shown automatically.
/// Kept free of WinForms so the logic is unit-tested; the SettingsForm only renders it.
/// </summary>
public static class PairingRules
{
    /// <summary>Minimum dongle firmware for @A|PAIR / @A|RESET (0.6.0).</summary>
    public const string PairingFirmware = "0.6.0";

    /// <summary>Minimum dongle firmware for the Status mode radios (@A|SELECT, 0.5.0).</summary>
    public const string ModeSelectionFirmware = "0.5.0";

    /// <summary>Commissioning window length used by @A|PAIR|OPEN / after a reset (15 min).</summary>
    public const int WindowSeconds = 900;

    /// <summary>Tolerant bool: "1"/"true"/"yes"/"on" = true, "0"/"false"/"no"/"off" = false, anything else = null.</summary>
    public static bool? ParseBool(string? value)
    {
        var v = (value ?? string.Empty).Trim();
        if (v.Length == 0)
        {
            return null;
        }

        if (v is "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("yes", StringComparison.OrdinalIgnoreCase) || v.Equals("on", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (v is "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase) || v.Equals("no", StringComparison.OrdinalIgnoreCase) || v.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return null;
    }

    public static int? ParseInt(string? value) =>
        int.TryParse((value ?? string.Empty).Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    /// <summary>True when the dongle firmware is 0.6.0 or newer. Unknown/empty firmware is treated as "try it":
    /// the dongle then answers unknown_cmd if it is older, and the UI switches to the "firmware 0.6.0 required" text.</summary>
    public static bool IsPairingFirmwareSupported(string? firmware)
    {
        if (string.IsNullOrWhiteSpace(firmware) || !FirmwareVersions.TryParse(firmware, out _, out _, out _))
        {
            return true;
        }

        return FirmwareVersions.Compare(firmware, PairingFirmware) >= 0;
    }

    /// <summary>Nit N2 of 0.5.0: the Status mode radios need firmware 0.5.0+ (@A|SELECT). Unknown firmware → allow (old
    /// dongles answer ERR unknown_cmd and the selection rolls back with the simple error message).</summary>
    public static bool IsModeSelectionFirmwareSupported(string? firmware)
    {
        if (string.IsNullOrWhiteSpace(firmware) || !FirmwareVersions.TryParse(firmware, out _, out _, out _))
        {
            return true;
        }

        return FirmwareVersions.Compare(firmware, ModeSelectionFirmware) >= 0;
    }

    /// <summary>
    /// A full reset (@A|RESET|FULL) wipes the dongle's Wi‑Fi access token and settings: USB only. The dev/test link
    /// "tcp(dev)" is the mock dongle (USB-equivalent in the dev console/demo) and is allowed for tests/demo; the real
    /// Wi‑Fi link is refused with usb_only. The firmware enforces the same rule on its side.
    /// </summary>
    public static bool CanResetFull(string? transport) =>
        string.Equals(transport, "usb", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(transport, "tcp(dev)", StringComparison.OrdinalIgnoreCase);

    /// <summary>L10n key for the pairing state line. <paramref name="afterResetOk"/> keeps the "restarting…" text
    /// while the dongle reboots after a successful reset (no link yet); <paramref name="loaded"/> separates "checking"
    /// from "unknown".</summary>
    public static string StateKey(PairingInfo? info, bool offline, bool afterResetOk, bool loaded)
    {
        if (offline)
        {
            return afterResetOk ? "pairing.state.restarting" : "pairing.state.offline";
        }

        if (info == null)
        {
            return loaded ? "pairing.state.unknown" : "pairing.state.loading";
        }

        if (!info.Supported)
        {
            return "pairing.oldFirmware";
        }

        if (info.WindowOpen == true)
        {
            return info.RemainingSeconds is > 0 ? "pairing.state.windowOpen" : "pairing.state.windowOpenNoRemaining";
        }

        return info.Commissioned switch
        {
            true => "pairing.state.commissioned",
            false => "pairing.state.notCommissioned",
            _ => "pairing.state.unknown",
        };
    }

    /// <summary>v0.7.3: is the primary Pairing button ("Start pairing mode and show QR" / "Show QR")
    /// available? Yes for an unpaired dongle or while the pairing window is already open. On an already paired
    /// dongle with a closed window it is disabled: on firmware 0.6.0–0.7.1 PAIR|OPEN made the dongle reboot without a
    /// usable window (live 0.7.1, USB: `PAIR OPEN failed reason=disconnected`; BLE advertising is off after
    /// commissioning), and firmware 0.7.2+ answers `ERR|cmd=PAIR|reason=commissioned`. Re-pairing goes through
    /// "Reset pairing" (the dongle then opens the window automatically after the reboot). Unknown commissioning state
    /// (null) keeps the previous "try it" behaviour. v0.7.5: whether a click actually sends PAIR|OPEN is a
    /// separate rule — <see cref="ShouldSendOpenOnClick"/>.</summary>
    public static bool CanOpenPairingWindow(bool? commissioned, bool? windowOpen) =>
        windowOpen == true || commissioned != true;

    /// <summary>v0.7.5 (; N1 of the 0.7.4 review): does a click of the primary Pairing button send
    /// @A|PAIR|OPEN? Only when the window is not known to be open and the dongle is not known to be paired. When the
    /// window is already open the button just says "Show QR": the dongle is already advertising, so the agent reveals
    /// the QR and re-reads the state without sending an idempotent OPEN (firmware 0.7.2+ would answer
    /// `ERR|cmd=PAIR|reason=commissioned` on a paired dongle, and older firmware 0.7.1 could not be trusted to keep
    /// the link alive in the `commissioned=1 && window=1` state).</summary>
    public static bool ShouldSendOpenOnClick(bool? commissioned, bool? windowOpen) =>
        windowOpen != true && commissioned != true;

    /// <summary>Maps a pipe error/detail of pairOpen/resetDevice to a simple L10n message key.</summary>
    public static string ErrorKey(string? error, string? detail)
    {
        var d = (detail ?? string.Empty).Trim().ToLowerInvariant();
        switch (d)
        {
            // v0.7.3: firmware 0.7.2+ refuses PAIR|OPEN on an already paired dongle with this reason; it is
            // shown as the same "already paired — use Reset pairing" hint (not as an error).
            case "commissioned":
                return "pairing.error.commissioned";
            case "unknown_cmd":
            case "unsupported":
                return "pairing.error.unknown_cmd";
            case "usb_only":
                return "pairing.error.usb_only";
            case "nvs":
                return "pairing.error.nvs";
            case "not_ready":
                return "pairing.error.not_ready";
            case "bad_arg":
                return "pairing.error.bad_arg";
            case "internal":
                return "pairing.error.internal";
            case "timeout":
            case "wait_error":
            case "no_response":
                return "pairing.error.timeout";
            case "disconnected":
            case "reconnected":
            case "write_failed":
                return "pairing.error.disconnected";
            case "not_connected":
                return "pairing.error.not_connected";
            case "busy":
            case "ota_in_progress":
            case "flash_in_progress":
            case "pair_in_progress":
            case "select_in_progress":
                return "pairing.error.busy";
        }

        return (error ?? string.Empty) switch
        {
            PipeProtocol.ErrNotConnected => "pairing.error.not_connected",
            PipeProtocol.ErrBusy => "pairing.error.busy",
            PipeProtocol.ErrNoResponse => "pairing.error.timeout",
            _ => "pairing.error.generic",
        };
    }

    /// <summary>
    /// Whether the QR block is shown on the Pairing tab: automatically when the pairing window is open or the dongle is
    /// not paired (a fresh/reset board), and always right after a successful "open window"/reset. A failed reset does
    /// NOT show the QR (the caller clears the flag and suppresses the auto rule until the next successful action).
    /// </summary>
    public static bool ShouldAutoShowQr(PairingInfo? info, bool afterResetOk)
    {
        if (afterResetOk)
        {
            return true;
        }

        if (info == null || !info.Supported)
        {
            return false;
        }

        return info.WindowOpen == true || info.Commissioned == false;
    }
}
