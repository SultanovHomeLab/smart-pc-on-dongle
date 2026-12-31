using AlicePC.Update;

namespace AlicePC.Agent;

/// <summary>
/// v0.7.0: which link may carry a firmware update.
/// OTA over the Wi‑Fi transport (AUTH-TCP) is supported by firmware <see cref="WifiOtaFirmware"/> and newer only:
/// 0.5.0–0.6.0 reject OTA over TCP with <c>@A|ERR|cmd=OTA|reason=usb_only</c> (not an OTA frame). Over Wi‑Fi the
/// agent therefore sends OTA only when the HELLO firmware is ≥ 0.7.0; older/unknown firmware keeps the previous
/// <c>ota_unavailable/usb_required</c> answer and the "connect over USB" hint. USB has priority by failover (the
/// engine holds one active link), so a dongle connected over USB always updates over USB. The dev mock transport
/// <c>tcp(dev)</c> is not gated (tests/demo).
/// </summary>
public static class OtaTransportRules
{
    /// <summary>First firmware that accepts OTA over AUTH-TCP (0.7.0).</summary>
    public const string WifiOtaFirmware = "0.7.0";

    /// <summary>General OTA capability (HELLO <c>ota=1</c>) is unchanged since 0.5.0; the engine still enforces it.</summary>
    public const string FirstOtaFirmware = "0.5.0";

    /// <summary>True only for a known firmware ≥ 0.7.0 (unknown/null → false → the safe USB-only path).</summary>
    public static bool IsOtaOverWifiSupported(string? firmware) =>
        FirmwareVersions.Compare(firmware, WifiOtaFirmware) >= 0;

    public static bool IsWifiTransport(string? transport) =>
        string.Equals(transport, "wifi", StringComparison.OrdinalIgnoreCase);

    /// <summary>The active link is Wi‑Fi and the dongle firmware cannot update over TCP (0.5.0–0.6.0/unknown): the UI
    /// disables the update controls and shows the "USB only" hint; the engine refuses with
    /// <c>ota_unavailable/usb_required</c> before sending anything.</summary>
    public static bool IsOtaBlockedOnWifi(string? transport, string? firmware) =>
        IsWifiTransport(transport) && !IsOtaOverWifiSupported(firmware);
}
