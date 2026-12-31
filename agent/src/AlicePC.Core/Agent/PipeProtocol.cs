using AlicePC.Config;
using AlicePC.SystemIntegration;

namespace AlicePC.Agent;

/// <summary>Named pipe protocol between the service (server) and the tray (client): one JSON line per request/response.</summary>
public static class PipeProtocol
{
    /// <summary>v0.5.0 (rebranding): renamed from AlicePC.Agent.v1. The old 0.4.x service/tray are stopped and
    /// removed by the 0.5.0 installer (legacy migration), so no compatibility alias for the old pipe is provided.</summary>
    public const string DefaultPipeName = "SmartPC.Agent.v1";

    // Commands. The handler is a switch so new commands (e.g. getSystemStatus/applySystemSetting) can be added
    // without changing the transport.
    public const string CmdPing = "ping";
    public const string CmdStatus = "status";
    public const string CmdGetConfig = "getconfig";
    public const string CmdSetConfig = "setconfig";
    public const string CmdTestWol = "testwol";
    public const string CmdRunAction = "runAction";
    public const string CmdCancelAction = "cancelAction";
    public const string CmdGetSystemStatus = "getSystemStatus";
    public const string CmdApplySystemSetting = "applySystemSetting";
    public const string CmdOtaStart = "otaStart";
    public const string CmdOtaAbort = "otaAbort";
    public const string CmdGetOtaStatus = "getOtaStatus";
    /// <summary>flashBusy (v0.3.3): the tray's "Flash a new board" wizard holds a short lock while it owns the
    /// board's ROM port; the service then refuses power actions (busy) and OTA starts (ota_busy/flash_in_progress)
    /// so the flash is not interrupted. Released with busy=false; auto-expires after 10 minutes if the tray dies.</summary>
    public const string CmdFlashBusy = "flashBusy";
    /// <summary>wifiRebind (v0.4.0): rotate the Wi‑Fi access token and re-provision the dongle over USB.</summary>
    public const string CmdWifiRebind = "wifiRebind";
    /// <summary>wifiScan (v0.4.0): UDP discovery of AlicePC dongles on the local network ("Find now").</summary>
    public const string CmdWifiScan = "wifiScan";
    /// <summary>selectMode (v0.5.0): choose the dongle's shutdown mode (endpoint 4/5/6) via @A|SELECT.</summary>
    public const string CmdSelectMode = "selectMode";
    /// <summary>pairStatus (v0.6.0): query the dongle pairing state via @A|PAIR.</summary>
    public const string CmdPairStatus = "pairStatus";
    /// <summary>pairOpen (v0.6.0): open the commissioning window via @A|PAIR|OPEN and show the QR.</summary>
    public const string CmdPairOpen = "pairOpen";
    /// <summary>resetDevice (v0.6.0): reset the pairing (@A|RESET|PAIRING) or the whole device (@A|RESET|FULL).</summary>
    public const string CmdResetDevice = "resetDevice";

    // Error codes (localized by the tray).
    public const string ErrBadRequest = "bad_request";
    public const string ErrUnknownCmd = "unknown_cmd";
    public const string ErrInvalidConfig = "invalid_config";
    public const string ErrNotConnected = "not_connected";
    public const string ErrNoMac = "no_mac";
    public const string ErrBusy = "busy";
    public const string ErrNoResponse = "no_response";
    public const string ErrWolNotSent = "wol_not_sent";
    public const string ErrInternal = "internal";
    /// <summary>cancelAction: nothing is scheduled (the delay already elapsed, the action was cancelled or it never existed).</summary>
    public const string ErrNotScheduled = "not_scheduled";
    /// <summary>cancelAction: the OS refused to abort the scheduled shutdown (shutdown.exe /a failed).</summary>
    public const string ErrCancelFailed = "cancel_failed";
    /// <summary>applySystemSetting: unknown key or out-of-range value (allowlist).</summary>
    public const string ErrInvalidSetting = "invalid_setting";
    /// <summary>applySystemSetting: dev console / read-only mode never changes system settings.</summary>
    public const string ErrReadOnly = "read_only";
    /// <summary>applySystemSetting: powercfg/registry failed or read-back did not match.</summary>
    public const string ErrSystemSettingFailed = "system_setting_failed";
    /// <summary>otaStart: dongle not connected / firmware has no OTA capability (ota=1) / PC is off.</summary>
    public const string ErrOtaUnavailable = "ota_unavailable";
    /// <summary>otaStart: an OTA or a power action is already running (detail: in_progress | power_action).</summary>
    public const string ErrOtaBusy = "ota_busy";
    /// <summary>otaStart: bad path/version/size, not an AlicePC app image, or SHA-256 mismatch (detail explains).</summary>
    public const string ErrOtaInvalid = "ota_invalid";
    /// <summary>otaAbort: no OTA session is running (or it is already rebooting — detail: not_abortable; v0.3.1).</summary>
    public const string ErrOtaNotRunning = "ota_not_running";
    /// <summary>wifiRebind (v0.4.0): an active USB dongle connection is required (detail: usb_required | net_not_ready).</summary>
    public const string ErrUsbRequired = "usb_required";
    /// <summary>wifiScan (v0.4.0): Wi‑Fi is disabled in the configuration.</summary>
    public const string ErrWifiDisabled = "wifi_disabled";
    /// <summary>wifiRebind (v0.4.1, review 0.4.0 N3): the dongle did not confirm PROVISION|ok (ERR/timeout/USB closed);
    /// the previous access token was restored. The UI shows a simple "could not update Wi‑Fi access" message.</summary>
    public const string ErrProvisionFailed = "provision_failed";
    /// <summary>selectMode (v0.5.0): the dongle did not accept the new mode (ERR bad_arg/internal/not_ready, timeout,
    /// link loss or an unexpected answer); the previous selection is kept. The UI shows a simple "could not change
    /// the mode — check the dongle connection and try again" message.</summary>
    public const string ErrSelectFailed = "select_failed";
    /// <summary>pairStatus/pairOpen (v0.6.0): the pairing command failed (detail: unknown_cmd | bad_arg | not_ready |
    /// internal | timeout | disconnected | not_connected | busy | write_failed). unknown_cmd means firmware &lt; 0.6.0.</summary>
    public const string ErrPairFailed = "pair_failed";
    /// <summary>resetDevice (v0.6.0): the reset failed (detail: unknown_cmd | usb_only | nvs | bad_arg | not_ready |
    /// internal | timeout | disconnected | not_connected | busy | write_failed). nvs = abort, nothing was reset.</summary>
    public const string ErrResetFailed = "reset_failed";
}

public sealed class PipeRequest
{
    public string Cmd { get; set; } = string.Empty;

    /// <summary>Full configuration sent by setconfig.</summary>
    public AgentConfig? Config { get; set; }

    /// <summary>Action for runAction: hibernate | sleep | shutdown.</summary>
    public string? Action { get; set; }

    /// <summary>Allowlisted system setting key for applySystemSetting (see SystemSettingKeys).</summary>
    public string? SettingKey { get; set; }

    /// <summary>Small integer value: 0/1 for toggles, 0..3 for button actions (validated on the server).</summary>
    public int SettingValue { get; set; }

    /// <summary>otaStart: local path of the app-only image (the service re-validates size/SHA/image/version).</summary>
    public string? OtaPath { get; set; }

    /// <summary>otaStart: target firmware version (x.y.z, must match the app descriptor inside the image).</summary>
    public string? OtaVersion { get; set; }

    /// <summary>otaStart: image size in bytes.</summary>
    public long OtaSize { get; set; }

    /// <summary>otaStart: SHA-256 (64 hex) of the whole app-only image.</summary>
    public string? OtaSha256 { get; set; }

    /// <summary>otaStart (v0.3.1): optional minimum current firmware version from the manifest (minVersion).
    /// The engine rejects the start with ota_invalid/min_version when the dongle is below it.</summary>
    public string? OtaMinVersion { get; set; }

    /// <summary>otaStart (v0.3.1): explicit force — bypasses the "target must be newer than current" and
    /// minVersion checks (re-flash / downgrade / recovery). Trusted local pipe callers only (S1 model); the UI
    /// never sets it. Without force the engine rejects a same-version or older target (ota_invalid/not_newer).</summary>
    public bool OtaForce { get; set; }

    /// <summary>flashBusy (v0.3.3): true = the wizard starts/is flashing and wants power actions/OTA blocked;
    /// false = the wizard finished (success, error or cancel) and releases the lock.</summary>
    public bool? Busy { get; set; }

    /// <summary>wifiScan (v0.4.0): discovery collection time in milliseconds (clamped 200..3000 on the server).</summary>
    public int? TimeoutMs { get; set; }

    /// <summary>selectMode (v0.5.0): shutdown mode endpoint to select: 4 = hibernate, 5 = sleep, 6 = shutdown.
    /// Validated on the server (anything else is rejected with invalid_config/invalid_mode).</summary>
    public int? Endpoint { get; set; }

    /// <summary>resetDevice (v0.6.0): "pairing" (keep settings/token; re-add in Yandex) or "full" (like a new board;
    /// USB only). Validated on the server (anything else → reset_failed/bad_arg).</summary>
    public string? ResetKind { get; set; }
}

public sealed class TestWolResult
{
    public bool Ok { get; set; }
    public bool WolSent { get; set; }
    public bool HidSent { get; set; }
    public bool? HidMounted { get; set; }
    public string? Error { get; set; }
    public string? Detail { get; set; }
}

public sealed class PipeResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public string? Detail { get; set; }
    public string? Version { get; set; }
    public AgentConfig? Config { get; set; }
    public AgentStatus? Status { get; set; }
    public TestWolResult? Test { get; set; }
    public string? Action { get; set; }

    /// <summary>Result of getSystemStatus / applySystemSetting: current system settings snapshot.</summary>
    public SystemSettingsSnapshot? System { get; set; }

    /// <summary>Result of otaStart / otaAbort / getOtaStatus: firmware update session state.</summary>
    public OtaStatus? Ota { get; set; }

    /// <summary>Result of wifiScan (v0.4.0): dongles found on the local network (untrusted hints, no secrets).</summary>
    public List<WifiFoundInfo>? WifiFound { get; set; }

    /// <summary>Result of pairStatus / pairOpen (v0.6.0): pairing state from @A|PAIR (or the opened window).</summary>
    public PairingInfo? Pairing { get; set; }

    public static PipeResponse Fail(string error, string? detail = null) =>
        new() { Ok = false, Error = error, Detail = detail };
}
