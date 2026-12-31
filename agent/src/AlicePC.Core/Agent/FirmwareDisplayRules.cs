namespace AlicePC.Agent;

/// <summary>
/// v0.7.5 (; user decision 31.12 ~01:37): the firmware text shown in the Status and Update tabs is just the
/// firmware version — no "(proto N)" suffix. The protocol number stays in <see cref="DongleInfo.Protocol"/>, in the
/// logs and in the compatibility checks (e.g. Wi-Fi discovery rejects proto != 2); it is not user-facing. A missing or
/// null protocol therefore never adds a "?" to the text: the version alone is shown (the old Status text was
/// "0.7.2 (proto ?)" when the dongle did not report proto).
/// </summary>
public static class FirmwareDisplayRules
{
    /// <summary>Status tab: the version; "?" when a connected dongle reports no firmware; "—" when there is no dongle.</summary>
    public static string ForStatusTab(DongleInfo? dongle, bool connected) =>
        connected && dongle != null ? Version(dongle.Firmware) : "—";

    /// <summary>Update tab: the version, or <paramref name="unknownText"/> when the dongle/firmware is unknown (including
    /// an empty/blank version — v0.7.6, N4 of the 0.7.5 review).</summary>
    public static string ForUpdateTab(DongleInfo? dongle, bool connected, string unknownText) =>
        connected && !string.IsNullOrWhiteSpace(dongle?.Firmware) ? Version(dongle?.Firmware) : unknownText;

    private static string Version(string? firmware) =>
        string.IsNullOrWhiteSpace(firmware) ? "?" : firmware.Trim();
}
