namespace AlicePC.Agent;

public sealed class ConnectionStatus
{
    public bool Connected { get; set; }
    public string? Port { get; set; }
    public DateTime? ConnectedSinceUtc { get; set; }
    public DateTime? LastRxUtc { get; set; }
    public string? LastError { get; set; }
    public string? Transport { get; set; }
}

public sealed class DongleInfo
{
    public string? Firmware { get; set; }
    public int? Protocol { get; set; }
    public List<int> Lamps { get; set; } = new();
    public string? Mac { get; set; }
    public string? HidKey { get; set; }
    public bool? WolEnabled { get; set; }
    public bool? HidEnabled { get; set; }
    public bool? WolAvailable { get; set; }
    /// <summary>OTA capability reported by the dongle in HELLO (ota=1, firmware 0.3.0+).</summary>
    public bool? Ota { get; set; }
    /// <summary>Wi‑Fi network support in HELLO (net=1, firmware 0.4.0+): network started and sockets bound.
    /// false = net=0 (may be transient at boot, N17); null = firmware without the net field.</summary>
    public bool? NetAvailable { get; set; }
    public int? NetVersion { get; set; }
}

/// <summary>One dongle found by Wi‑Fi discovery (no secrets; answers are untrusted hints).</summary>
public sealed class WifiFoundInfo
{
    public string Name { get; set; } = string.Empty;
    public string Ip { get; set; } = string.Empty;
    public int Port { get; set; }
    public string? Firmware { get; set; }
    public bool Usb { get; set; }
    public bool AuthRequired { get; set; }
}

/// <summary>Wi‑Fi link state for status/UI (v0.4.0). Never contains the access token — only TokenConfigured.</summary>
public sealed class WifiLinkStatus
{
    public bool Enabled { get; set; }
    /// <summary>auto = discovery; manual = wifi.host is set (tried first, discovery is the fallback).</summary>
    public string Mode { get; set; } = "auto";
    /// <summary>disabled | token_missing | searching | no_device | auth_failed | usb_priority | busy | connected | error</summary>
    public string State { get; set; } = "disabled";
    public string? Address { get; set; }
    public string? Name { get; set; }
    public bool TokenConfigured { get; set; }
    public string? Detail { get; set; }
    public DateTime? RetryAfterUtc { get; set; }
    public List<WifiFoundInfo> Found { get; set; } = new();
}

/// <summary>State of the firmware update (OTA) session, polled by the tray via getOtaStatus (v0.3.0).</summary>
public sealed class OtaStatus
{
    public bool InProgress { get; set; }
    /// <summary>idle | starting | begin | transfer | end | rebooting | done | failed | aborted</summary>
    public string Phase { get; set; } = "idle";
    public string? CurrentVersion { get; set; }
    public string? TargetVersion { get; set; }
    public long Size { get; set; }
    public long BytesSent { get; set; }
    public int ChunksTotal { get; set; }
    public int ChunksSent { get; set; }
    public int Seq { get; set; } = -1;
    public int Percent { get; set; }
    public string? Slot { get; set; }
    /// <summary>Machine token of the failure (same as dongle ERR code where applicable), or "aborted".</summary>
    public string? Error { get; set; }
    public string? Detail { get; set; }
    public bool Ok { get; set; }
    public bool CanAbort { get; set; }
    public DateTime StartedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }

    public OtaStatus Clone()
    {
        return (OtaStatus)MemberwiseClone();
    }
}

public sealed class DonglePcState
{
    public bool? Pc { get; set; }
    public bool? Pending { get; set; }
    public int? Selected { get; set; }
    public Dictionary<int, bool> LampsOn { get; set; } = new();
}

public sealed class WakeStatus
{
    public bool WolSent { get; set; }
    public bool HidSent { get; set; }
    public bool? HidMounted { get; set; }
    public string? Reason { get; set; }
    public DateTime AtUtc { get; set; }
}

public sealed class AgentStateInfo
{
    /// <summary>PC state as known by the agent (heartbeat ON / sent OFF).</summary>
    public bool PcOn { get; set; }
    public DateTime? LastHeartbeatUtc { get; set; }
    public string? LastAction { get; set; }
    public DateTime? LastActionUtc { get; set; }
    public DateTime? LastFactoryResetUtc { get; set; }
    public WakeStatus? LastWake { get; set; }
    /// <summary>True while an action is scheduled (delay countdown), executing or awaiting OS confirmation (Suspend/Resume/OnShutdown/watchdog).</summary>
    public bool ActionInProgress { get; set; }
    /// <summary>Action that was accepted by the OS but is not yet confirmed (hibernate/sleep/shutdown), or null.</summary>
    public string? PendingAction { get; set; }

    /// <summary>
    /// Action waiting for its delay to elapse (hibernate/sleep: agent timer; shutdown: the OS /t countdown),
    /// or null. While set, the action can be cancelled via the cancelAction pipe command.
    /// </summary>
    public string? ScheduledAction { get; set; }

    /// <summary>When the scheduled action was requested (UTC).</summary>
    public DateTime? ScheduledAtUtc { get; set; }

    /// <summary>When the scheduled action is due: agent timer expires, or shutdown.exe /t countdown ends (UTC).</summary>
    public DateTime? ExecuteAtUtc { get; set; }

    /// <summary>Whole seconds left until ExecuteAtUtc (rounded up, >= 0); 0 when nothing is scheduled.</summary>
    public int RemainingSeconds { get; set; }

    /// <summary>v0.3.3: the tray's "Flash a new board" wizard holds the flash lock — power actions and OTA are
    /// refused until it releases (or the 10-minute safety TTL expires).</summary>
    public bool FlashBusy { get; set; }
}

public sealed class AdapterStatus
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Mac { get; set; } = string.Empty;
    public string MacDisplay { get; set; } = string.Empty;
    public bool IsUp { get; set; }
}

/// <summary>Snapshot returned by the 'status' pipe command and used by the tray/settings window.</summary>
public sealed class AgentStatus
{
    public string ServiceVersion { get; set; } = string.Empty;
    public DateTime ServiceStartedUtc { get; set; }
    /// <summary>True when the dev console host is running: PC actions are simulated, no real power action is executed.</summary>
    public bool SimulatedPower { get; set; }
    public bool DevMode { get; set; }
    /// <summary>Raw config language ("auto"/"ru"/"en"). The tray resolves "auto" against the user's UI culture.</summary>
    public string ConfigLanguage { get; set; } = "auto";
    public ConnectionStatus Connection { get; set; } = new();
    public DongleInfo? Dongle { get; set; }
    public WifiLinkStatus Wifi { get; set; } = new();
    public DonglePcState? Pc { get; set; }
    public AgentStateInfo Agent { get; set; } = new();
    public string? DetectedMac { get; set; }
    public List<AdapterStatus> Adapters { get; set; } = new();
    public string? LastError { get; set; }
}
