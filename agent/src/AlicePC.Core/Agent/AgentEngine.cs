using System.Globalization;
using System.Text;
using System.Threading.Channels;
using AlicePC.Config;
using AlicePC.Connectivity;
using AlicePC.Power;
using AlicePC.Protocol;
using AlicePC.SystemIntegration;
using AlicePC.Update;

namespace AlicePC.Agent;

public sealed class AgentOptions
{
    public string DataDirectory { get; set; } = AppPaths.DefaultDataDirectory;
    public string AgentVersion { get; set; } = BuildInfo.Version;
    public string PipeName { get; set; } = PipeProtocol.DefaultPipeName;
    public bool EnablePipe { get; set; } = true;
    /// <summary>Transport mode label logged at start: "auto" (USB first, Wi‑Fi fallback; v0.4.0), "tcp(dev)" for the
    /// dev mock. The actual per-connection transport is reported by the provider (Connection.Transport).</summary>
    public string TransportName { get; set; } = "auto";

    // Protocol v2 timings. The production defaults are the documented values (5 s heartbeat).
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(ProtocolConstants.HeartbeatSeconds);
    public TimeSpan ReconnectInterval { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>v0.6.0 (B1): after a system resume the agent retries the link faster for ~30 s
    /// (<see cref="ResumeFastReconnectWindow"/>) with this interval and the Wi‑Fi provider shortens its discovery
    /// cooldown (1–2 s instead of 5 s); the goal is a reconnect within a few seconds once the network is ready.</summary>
    public TimeSpan ResumeFastReconnectWindow { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>v0.6.0 (B1): retry interval while the resume fast-reconnect window is active.</summary>
    public TimeSpan FastReconnectInterval { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(4);
    public TimeSpan WatchdogGetAfter { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan WatchdogDeadAfter { get; set; } = TimeSpan.FromSeconds(25);
    /// <summary>
    /// v0.3.0 (link-loss bug): maximum silence on a connected link before it is treated as lost. Normal traffic
    /// (HELLO/STATE/ACK/OTA) arrives every 5-10 s; 15 s of no RX means the dongle vanished (unplugged / ROM / reboot)
    /// or a read stalled. The engine then closes the channel, sets connected=false/lastError and reconnects.
    /// </summary>
    public TimeSpan LinkStaleAfter { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan GetMinInterval { get; set; } = TimeSpan.FromSeconds(4);
    public TimeSpan TickInterval { get; set; } = TimeSpan.FromMilliseconds(25);
    /// <summary>v0.4.0 (N17): how long a transient HELLO net=0 over USB is re-checked with HELLO/GET before the
    /// engine declares Wi‑Fi unavailable on the dongle (Q8: up to 10 s). Tests shorten it.</summary>
    public TimeSpan WifiNetRecheckWindow { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>v0.4.0 (N17): interval between HELLO/GET re-checks while the dongle reports net=0 (Q8: ~1.5 s).</summary>
    public TimeSpan WifiNetRecheckInterval { get; set; } = TimeSpan.FromSeconds(1.5);
    /// <summary>v0.4.1 (review 0.4.0 N3): how long wifiRebind waits for the dongle's PROVISION|ok before rolling the
    /// token back and answering provision_failed (about 2–3 s). Tests shorten it.</summary>
    public TimeSpan WifiRebindTimeout { get; set; } = TimeSpan.FromSeconds(3);
    /// <summary>v0.5.0: how long a selectMode request waits for the dongle's STATE|sel=N / SELECT|ok|sel=N
    /// (2.5–3 s on the real link; tests use a short value).</summary>
    public TimeSpan SelectTimeout { get; set; } = TimeSpan.FromSeconds(3);
    /// <summary>v0.6.0: how long pairStatus / pairOpen wait for the dongle's PAIR|state / PAIR|ok answer
    /// (tests shorten it).</summary>
    public TimeSpan PairTimeout { get; set; } = TimeSpan.FromSeconds(3);
    /// <summary>v0.6.0: how long resetDevice waits for RESET|ok|kind=…|reboot=1 before the dongle reboots.
    /// The dongle answers before rebooting; the engine never retries a reset.</summary>
    public TimeSpan ResetTimeout { get; set; } = TimeSpan.FromSeconds(8);
    public TimeSpan ActionStateOffSettle { get; set; } = TimeSpan.FromMilliseconds(150);
    public TimeSpan ConfigRetryDelay { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan TestWolTimeout { get; set; } = TimeSpan.FromSeconds(2.5);
    /// <summary>v0.7.14: the maximum number of dongle journal events collected before the end marker; a larger
    /// batch is dropped and never acknowledged (tests lower it so the overflow guard can be exercised quickly).</summary>
    public int JournalBatchMax { get; set; } = 4096;

    // OTA (firmware update over the dongle link, v0.3.0; protocol in docs/protocol.md §4). Stop-and-wait:
    // one DATA chunk (≤120 bytes, base64) per ACK; a lost ACK is retried with the same seq. Timeouts are
    // overridden with short values in tests.
    public TimeSpan OtaBeginTimeout { get; set; } = TimeSpan.FromSeconds(6);
    public TimeSpan OtaAckTimeout { get; set; } = TimeSpan.FromSeconds(3);
    public int OtaMaxRetries { get; set; } = 3;
    public TimeSpan OtaEndTimeout { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan OtaReconnectTimeout { get; set; } = TimeSpan.FromSeconds(90);
    /// <summary>v0.7.0: wait for the dongle to come back on the LAN after an OTA over Wi‑Fi reboot
    /// (firmware 0.7.0: reboot ~0.6–1.1 s, discovery/TCP again ~5–7 s after OK — 35 s with a wide margin).</summary>
    public TimeSpan OtaWifiReconnectTimeout { get; set; } = TimeSpan.FromSeconds(35);
    /// <summary>v0.7.0: after <c>@A|OTA|OK|…|reboot=1</c> over Wi‑Fi, retry discovery/AUTH and the link
    /// every 1 s for this window (Wi‑Fi provider cooldown 1–2 s instead of 5–8 s; <c>NoteOtaReboot</c>).</summary>
    public TimeSpan OtaRebootFastWindow { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan OtaRollbackRetryDelay { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan OtaRollbackRetryWindow { get; set; } = TimeSpan.FromSeconds(20);
    /// <summary>Max decoded bytes per OTA DATA frame (0.3.1 firmware: chunk=128; 0.3.0: 120 — READY wins).</summary>
    public int OtaChunkMax { get; set; } = 128;
    /// <summary>Max pipelined DATA frames in flight when READY announces a window (0.3.1: window=8; absent = 1).</summary>
    public int OtaWindowMax { get; set; } = 8;

    // Power-action watchdogs: the OS accepting a shutdown/hibernate request (exit code 0 / "initiated ok")
    // does not guarantee that the PC actually goes down. If neither Suspend/Resume nor OnShutdown confirms
    // the action within these timeouts, the engine restores the factual state (pcOn=true + STATE ON) and
    // clears "busy" so the action can be repeated. Production values:
    //   hibernate 35 s (shutdown.exe /h returns immediately; hibernation file write/power-off normally < 30 s),
    //   sleep     40 s (SetSuspendState blocks until resume; guards a hung/failed suspend call),
    //   shutdown  75 s (forced shutdown stops services; allows slow service stop/updates to complete).
    public TimeSpan ActionWatchdogHibernate { get; set; } = TimeSpan.FromSeconds(35);
    public TimeSpan ActionWatchdogSleep { get; set; } = TimeSpan.FromSeconds(40);
    public TimeSpan ActionWatchdogShutdown { get; set; } = TimeSpan.FromSeconds(75);

    /// <summary>
    /// DEV/TEST ONLY override for the power-action delay. When null (production: service and dev console) the
    /// engine uses the configured PowerDelaySeconds (0..60 s, default 10). Tests and demos can set a short
    /// TimeSpan (e.g. 500 ms or zero). For shutdown the OS /t value is derived from this delay rounded to whole
    /// seconds, so tests of the shutdown path should use whole-second values.
    /// </summary>
    public TimeSpan? ActionDelayOverride { get; set; }

    /// <summary>True only for the dev console host. The Windows service never sets this.</summary>
    public bool DevMode { get; set; }

    /// <summary>
    /// Harden the data directory ACL at startup (SYSTEM/Admins/creator Full, Users read-only). Off by default:
    /// the Windows service enables it for the canonical %ProgramData%\AlicePC (AliceService sets HardenDataAcl=true);
    /// the dev console never re-ACLs an arbitrary --data-dir unless --harden-acl (AllowNonCanonicalDataAcl) is passed.
    /// </summary>
    public bool HardenDataAcl { get; set; }

    /// <summary>
    /// Dev/test opt-in: allow ACL hardening of a non-canonical data directory (e.g. a temp/test directory).
    /// Never allows drive roots or well-known system directories — DataDirectoryAcl rejects those regardless.
    /// </summary>
    public bool AllowNonCanonicalDataAcl { get; set; }

    public IPowerActions PowerActions { get; set; } = new WindowsPowerActions();
    /// <summary>
    /// Windows power settings for the "System settings" tab. The service uses the real implementation
    /// (LocalSystem); the dev console wraps it in ReadOnlySystemPowerSettings; tests inject a fake.
    /// </summary>
    public ISystemPowerSettings SystemSettings { get; set; } = new WindowsSystemPowerSettings();
    public IDongleLinkProvider? LinkProvider { get; set; }
    /// <summary>v0.4.0: UDP discovery for the "Find now" (wifiScan) pipe command; tests override it to avoid broadcasts.</summary>
    public Func<int, TimeSpan, CancellationToken, Task<IReadOnlyList<DiscoveredDongle>>> DiscoverWifi { get; set; } =
        (port, timeout, ct) => WifiDiscovery.DiscoverAsync(port, timeout, ct);
    public Func<string?>? DetectMac { get; set; } = MacDetector.DetectBestMac;
    public Func<IReadOnlyList<AdapterInfo>>? DetectAdapters { get; set; } = MacDetector.DetectAdapters;
    public ILogger Logger { get; set; } = NullLogger.Instance;
    public ILogger DongleLogger { get; set; } = NullLogger.Instance;
}

/// <summary>
/// Service core: owns the dongle connection, protocol v2 state machine, config, power actions and the pipe API.
/// Runs without UI and without admin-only API calls so it can be hosted by the Windows service, the dev console
/// and integration tests identically.
/// </summary>
public sealed class AgentEngine : IAsyncDisposable
{
    private readonly AgentOptions _options;
    private readonly ILogger _log;
    private readonly ILogger _dongleLog;
    private readonly ConfigStore _store;
    private readonly object _gate = new();
    private readonly object _macLock = new();
    private readonly SemaphoreSlim _configApplyLock = new(1, 1);
    private readonly SemaphoreSlim _shutdownLaunchLock = new(1, 1);
    private readonly SemaphoreSlim _systemApplyLock = new(1, 1);
    private readonly object _otaLock = new();
    private OtaStatus _otaStatus = new();
    private Channel<OtaFrame>? _otaFrames;
    private CancellationTokenSource? _otaAbortCts;
    private bool _otaInProgress;
    // v0.3.3: flash lock held by the tray's "Flash a new board" wizard while it owns the board's ROM
    // port. While active, power actions are ignored/refused and OTA cannot start, so a scheduled hibernate or
    // shutdown cannot interrupt a flash. Auto-expires after 10 minutes in case the tray disappears mid-flash.
    private bool _flashBusy;
    private DateTime _flashBusyUntilUtc = DateTime.MinValue;
    private const int FlashBusyTtlMinutes = 10;
    /// <summary>v0.3.1 (review 0.3.0 N1): OTA session generation. FinishOta/finally of a stale run must not
    /// clear the busy flag or the frame channel of a newer session that started right after the terminal status.</summary>
    private long _otaGeneration;
    private readonly Channel<PowerWorkItem> _powerQueue = Channel.CreateUnbounded<PowerWorkItem>();
    private readonly CancellationTokenSource _cts = new();
    private readonly LineAssembler _assembler = new();
    private readonly DateTime _serviceStartedUtc = DateTime.UtcNow;
    private readonly List<AdapterInfo> _cachedAdapters = new();
    private DateTime _macCacheAtUtc = DateTime.MinValue;
    private string? _cachedDetectedMac;
    private readonly object _systemStatusLock = new();
    private SystemSettingsSnapshot? _systemStatusCache;
    private DateTime _systemStatusCacheAtUtc = DateTime.MinValue;
    private const int SystemStatusCacheSeconds = 3;

    private PipeServer? _pipe;
    private Task? _loopTask;
    private Task? _workerTask;

    private AgentConfig _config = AgentConfig.CreateDefault();
    private IByteChannel? _channel;
    private DongleSnapshot _dongle = new();
    private string _portDescription = string.Empty;
    // v0.4.0 (Wi‑Fi fallback): actual transport of the current/last connection ("usb", "wifi", "tcp(dev)").
    private string? _activeTransport;
    // PROVISION is sent at most once per USB connection, after HELLO reports net=1 (or a later GET/HELLO does).
    private bool _provisionSentForConnection;
    private bool _provisionPending;
    // v0.4.1 (review 0.4.0 N3): wifiRebind waits for PROVISION|ok before saving/answering ok; the token is rolled
    // back on ERR / timeout / USB close. _provisionInFlight = a PROVISION line was sent and its answer not seen yet
    // (a stale ok/err from that send must not be mistaken for the answer to the rebind's new token).
    private ProvisionWait? _provisionWait;
    private bool _provisionInFlight;
    private bool _rebindInProgress;
    // v0.5.0: one SELECT at a time; completed by STATE (sel=…) or SELECT|ok|sel=…, failed by ERR|cmd=SELECT,
    // a malformed/foreign answer, disconnect/reconnect or the timeout in SelectModeFromPipeAsync.
    private SelectWait? _selectWait;
    // v0.6.0: one PAIR/RESET request at a time; completed by the direct answer (PAIR|state, PAIR|ok,
    // RESET|ok|kind=…|reboot=1), failed by ERR|cmd=PAIR/RESET, disconnect/reconnect or the timeout. There are NO
    // EV events for pairing/reset (firmware): only these direct replies.
    private PairWait? _pairWait;
    private string? _lastPairStateLog;

    // v0.7.14: the dongle ring journal (firmware 0.7.7+). Events are collected until the
    // "@A|JOURNAL|end=1|last_seq=N" marker, then written to dongle.log ("[JOURNAL] <local time> seq=… ev=… k=v…") and
    // acknowledged. The dongle has no RTC: _journalBootWall = local time of the dongle's boot, recomputed from every
    // ESP_LOG "I (<ms>)" line (ESP-IDF log timestamp = milliseconds since boot; bootWall = local now − uptime); an
    // event time = bootWall + its uptime t. Both are milliseconds since boot, but from different clocks: the ESP_LOG
    // prefix is esp_log_timestamp (RTOS ticks — with CONFIG_LOG_TIMESTAMP_SOURCE_RTOS=y and FREERTOS_HZ=100 quantised to
    // 10 ms), t is esp_timer ms — the two may differ by up to ~0.1 s, which is irrelevant for the journal's local time.
    private readonly object _journalGate = new();
    private readonly List<JournalEvent> _journalBatch = new();
    private bool _journalBatchOverflow;
    private DateTimeOffset? _journalBootWall;
    private long? _journalPendingAck;

    private enum PairRequestKind
    {
        Status,
        Open,
        ResetPairing,
        ResetFull,
    }

    private sealed class PairWait
    {
        public PairWait(TaskCompletionSource<PairOutcome> tcs, PairRequestKind kind)
        {
            Tcs = tcs;
            Kind = kind;
        }

        public TaskCompletionSource<PairOutcome> Tcs { get; }
        public PairRequestKind Kind { get; }
    }

    private readonly record struct PairOutcome(bool Ok, string? Reason, PairingInfo? Info);

    private sealed class SelectWait
    {
        public SelectWait(TaskCompletionSource<SelectOutcome> tcs, int endpoint)
        {
            Tcs = tcs;
            Endpoint = endpoint;
        }

        public TaskCompletionSource<SelectOutcome> Tcs { get; }

        public int Endpoint { get; }
    }

    private readonly record struct SelectOutcome(bool Ok, string? Reason);

    private sealed class ProvisionWait
    {
        public ProvisionWait(TaskCompletionSource<ProvisionOutcome> tcs, int skipAnswers)
        {
            Tcs = tcs;
            SkipAnswers = skipAnswers;
        }

        public TaskCompletionSource<ProvisionOutcome> Tcs { get; }

        /// <summary>PROVISION answers that belong to an earlier in-flight PROVISION (sent before the rebind).</summary>
        public int SkipAnswers { get; set; }
    }

    private readonly record struct ProvisionOutcome(bool Ok, string? Reason);
    // N17: HELLO net=0 at boot may be transient (sockets bound within ~2 s). While the dongle is connected over USB
    // we re-ask for HELLO/GET every ~1.5 s for up to 10 s before declaring Wi‑Fi unavailable on the dongle.
    private DateTime _netRecheckUntilUtc = DateTime.MinValue;
    private DateTime _nextNetRecheckUtc = DateTime.MinValue;
    private bool _netUnavailableLogged;
    private string? _lastConnectionError;
    private string? _lastConnectFailDetail;
    private string? _lastError;
    private string? _pendingDisconnect;
    private bool _pcOn = true;
    private bool _actionInProgress;
    private long _actionSerial;
    private long _activeActionId;
    private long _pendingActionId;
    private long _powerEventGeneration;
    private string? _pendingPowerAction;
    private DateTime _pendingPowerDeadlineUtc;
    private string? _scheduledAction;
    private string? _scheduledSource;
    private int? _scheduledEndpoint;
    private DateTime _scheduledAtUtc;
    private DateTime _scheduledDeadlineUtc;
    private string? _lastAction;
    private DateTime? _lastActionUtc;
    private DateTime? _lastFactoryResetUtc;
    private WakeStatus? _lastWake;
    private DateTime _connectedSinceUtc;
    private DateTime _lastRxUtc;
    private DateTime _lastHeartbeatUtc;
    private DateTime _lastGetUtc;
    private DateTime _lastHelloUtc = DateTime.MinValue;
    private bool _helloSnapshotPending;
    private bool _offAcknowledged;
    private DateTime _lastHeartbeatSentUtc = DateTime.MinValue;
    private bool _heartbeatEchoPending;
    private DateTime _nextConnectAttemptUtc = DateTime.MinValue;
    // v0.6.0 (B1): set on SYSTEM resume; while now &lt; this, failed connect attempts are retried every
    // FastReconnectInterval (and the Wi‑Fi provider's discovery cooldown is shortened by NoteResume).
    private DateTime _fastReconnectUntilUtc = DateTime.MinValue;
    private DateTime _configRetryAfterUtc = DateTime.MinValue;
    private DateTime _lastConfigSentUtc = DateTime.MinValue;
    private string? _lastConfigFingerprint;
    private string? _failedConfigFingerprint;
    private TaskCompletionSource<WakeInfo>? _testWolTcs;

    public AgentEngine(AgentOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _log = options.Logger ?? NullLogger.Instance;
        _dongleLog = options.DongleLogger ?? NullLogger.Instance;
        _store = new ConfigStore(options.DataDirectory);
    }

    public string DataDirectory => _options.DataDirectory;

    public string ConfigPath => _store.ConfigPath;

    public string LogsDirectory => _store.LogsDirectory;

    /// <summary>Starts the engine: loads config, starts the pipe server, reader/reconnect loop and power worker.</summary>
    public Task StartAsync(CancellationToken ct = default)
    {
        if (_options.HardenDataAcl)
        {
            if (DataDirectoryAcl.IsCanonicalDataDirectory(_options.DataDirectory) || _options.AllowNonCanonicalDataAcl)
            {
                DataDirectoryAcl.TryHarden(_options.DataDirectory, _log);
            }
            else
            {
                _log.Warn($"ACL hardening skipped: data directory '{_options.DataDirectory}' is not %ProgramData%\\SmartPC; dev/custom paths require --harden-acl (AllowNonCanonicalDataAcl)");
            }
        }

        _store.EnsureDirectories();
        var created = false;
        _config = _store.LoadOrCreate(() => GetDetectedMacCached(), _log, out created);
        EnsureWifiTokenLocked();
        _log.Info($"AGENT start version={_options.AgentVersion} dataDir={_options.DataDirectory} transport={_options.TransportName} provider={_options.LinkProvider?.GetType().Name ?? "(none)"} power={_options.PowerActions.Name} simulated={_options.PowerActions.IsSimulated} devMode={_options.DevMode}");

        if (_options.PowerActions.IsSimulated)
        {
            _log.Warn("POWER actions are SIMULATED (dev mode): real shutdown/sleep/hibernate will NOT be executed");
        }

        if (_options.PowerActions is SimulatedPowerActions simulated)
        {
            simulated.OnSimulatedResume = _ => NotifySystemResume();
        }

        if (_options.EnablePipe)
        {
            _pipe = new PipeServer(_options.PipeName, HandlePipeRequestAsync, _log);
            _pipe.Start();
            _log.Info($"PIPE listening name={_options.PipeName}");
        }

        // Dedicated threads (not thread-pool work items): the reader blocks in short Read calls and the power
        // worker may block for the whole suspend, so they must never starve the thread pool (tray pipe replies!).
        _loopTask = Task.Factory.StartNew(
            () => MainLoopAsync(_cts.Token),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
        _workerTask = Task.Factory.StartNew(
            () => PowerWorkerAsync(_cts.Token),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
        return Task.CompletedTask;
    }

    /// <summary>Stops the engine. Does not send STATE OFF: stopping the service does not mean the PC is off.</summary>
    public async Task StopAsync()
    {
        _log.Info("AGENT stopping");
        try
        {
            _cts.Cancel();
        }
        catch
        {
            // ignore
        }

        if (_pipe != null)
        {
            await _pipe.StopAsync().ConfigureAwait(false);
        }

        if (_loopTask != null)
        {
            try
            {
                await _loopTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }

        _powerQueue.Writer.TryComplete();
        if (_workerTask != null)
        {
            try
            {
                await _workerTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }
        }

        CloseChannel("service stopping");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        try
        {
            _cts.Dispose();
        }
        catch
        {
            // ignore
        }
    }

    // ------------------------------------------------------------------ system power events (service callbacks)

    /// <summary>Called by the service when Windows suspends (manual sleep/hibernate or our own action).</summary>
    public void NotifySystemSuspend()
    {
        lock (_gate)
        {
            _log.Info("SYSTEM suspend");
            // A real power event supersedes any scheduled/in-flight action: the generation bump makes a launching
            // worker abandon its action instead of arming a watchdog after the OS has already suspended (the
            // v0.1.2 real-hibernate race: shutdown.exe /h returned only after Resume and re-armed the watchdog).
            _powerEventGeneration++;
            if (_scheduledAction != null)
            {
                var scheduled = _scheduledAction;
                if (scheduled == "shutdown")
                {
                    _log.Info("ACTION cancelled action=shutdown reason=system_suspend (aborting the OS /t countdown)");
                    _ = Task.Run(() => AbortScheduledShutdownAfterPowerEventAsync("system_suspend"));
                }
                else
                {
                    _log.Info($"ACTION cancelled action={scheduled} reason=system_suspend (scheduled action will not run)");
                }

                ClearScheduledFieldsLocked();
            }

            if (_pendingPowerAction != null)
            {
                // Confirmation that the system is really suspending/hibernating (e.g. our own shutdown /h):
                // the action watchdog is no longer needed; Resume/OnShutdown will finish the state transition.
                _log.Info($"SYSTEM suspend: cancelling watchdog for pending action={_pendingPowerAction}");
                ClearPendingFieldsLocked();
            }

            _actionInProgress = false;

            if (!_pcOn)
            {
                _log.Info("SYSTEM suspend: STATE OFF not sent (already off/suspending)");
                return;
            }

            _pcOn = false;
            if (_channel != null)
            {
                SendStateLocked(false, "system_suspend");
            }
            else
            {
                _log.Warn("SYSTEM suspend: dongle not connected; STATE OFF not sent");
            }
        }
    }

    /// <summary>Called by the service on resume from sleep/hibernate; also used by the simulated action in dev mode.</summary>
    public void NotifySystemResume()
    {
        lock (_gate)
        {
            _log.Info("SYSTEM resume");
            // v0.6.0 (B1): the network may still be coming up after sleep. Retry discovery fast (1 s) for ~30 s,
            // drop the Wi‑Fi cooldown left from before the sleep and ask the provider for fast retries. Together with
            // the firmware's stale-TCP client drop (0.6.0: idle 30 s, stale >=20 s) this removes the old 10–28 s wait.
            _fastReconnectUntilUtc = DateTime.UtcNow + _options.ResumeFastReconnectWindow;
            _nextConnectAttemptUtc = DateTime.UtcNow;
            _lastConnectFailDetail = null; // v0.7.0 (0.6.0 review N4): log the effective (fast) retry interval again
            _options.LinkProvider?.NoteResume(_options.ResumeFastReconnectWindow);
            // The PC is awake: this also ends the "action in progress" state of a launching thread that may still
            // be blocked (shutdown.exe /h / SetSuspendState can return only after resume). Its completion is
            // recognized by the changed generation and must not re-arm a watchdog or repeat STATE ON.
            _powerEventGeneration++;
            if (_scheduledAction != null)
            {
                var scheduled = _scheduledAction;
                if (scheduled == "shutdown")
                {
                    _log.Info("ACTION cancelled action=shutdown reason=system_resume (aborting the OS /t countdown)");
                    _ = Task.Run(() => AbortScheduledShutdownAfterPowerEventAsync("system_resume"));
                }
                else
                {
                    _log.Info($"ACTION cancelled action={scheduled} reason=system_resume (scheduled action will not run)");
                }

                ClearScheduledFieldsLocked();
            }

            if (_pendingPowerAction != null)
            {
                _log.Info($"SYSTEM resume: cancelling watchdog for pending action={_pendingPowerAction}");
                ClearPendingFieldsLocked();
            }

            _pcOn = true;
            _actionInProgress = false;
            _lastHeartbeatUtc = DateTime.UtcNow;
            if (_channel != null)
            {
                if (SendStateLocked(true, "system_resume"))
                {
                    // v0.7.15: the USB link may be re-enumerated while the PC sleeps and the dongle's
                    // firmware drops its journal capability when the USB link is unmounted (0.7.7 journalPollUsb).
                    // This process survives the sleep with the same channel and normally sends only STATE ON, so the
                    // dongle never sees a new HELLO and keeps the events of the sleep in RAM unserved. Re-send HELLO
                    // (it carries journal=1) after STATE ON: the dongle re-arms the capability for the current USB
                    // epoch and flushes the journal, with AGENT_STATE ON already recorded for this resume. A reconnect
                    // (channel null or a failed write) sends HELLO in its handshake anyway. A repeated Resume
                    // notification is harmless: the dongle re-arms the capability and skips a batch that is already
                    // waiting for our ACK (it does not send it twice).
                    if (SendLine(ProtocolOut.Hello(_options.AgentVersion)))
                    {
                        _log.Info("HELLO_TX reason=system_resume");
                    }
                    else
                    {
                        _log.Warn("HELLO_TX reason=system_resume failed (write error); reconnect will re-send HELLO");
                    }
                }
            }
            else
            {
                _log.Warn("SYSTEM resume: dongle not connected; STATE ON will be sent after reconnect");
            }
        }
    }

    /// <summary>Called by the service on OnShutdown (PC really goes off).</summary>
    public void NotifySystemShutdown()
    {
        lock (_gate)
        {
            _log.Info("SYSTEM shutdown");
            _powerEventGeneration++;
            if (_scheduledAction != null)
            {
                var scheduled = _scheduledAction;
                _log.Info(scheduled == "shutdown"
                    ? "ACTION schedule completed action=shutdown reason=system_shutdown (system shutdown started)"
                    : $"ACTION cancelled action={scheduled} reason=system_shutdown (scheduled action will not run)");
                ClearScheduledFieldsLocked();
            }

            if (_pendingPowerAction != null)
            {
                _log.Info($"SYSTEM shutdown: cancelling watchdog for pending action={_pendingPowerAction}");
                ClearPendingFieldsLocked();
            }

            if (_pcOn && _channel != null)
            {
                SendStateLocked(false, "system_shutdown");
            }

            _pcOn = false;
            _actionInProgress = false;
        }
    }

    /// <summary>Clears the scheduled-action state. Caller must hold _gate.</summary>
    private void ClearScheduledFieldsLocked()
    {
        _scheduledAction = null;
        _scheduledSource = null;
        _scheduledEndpoint = null;
        _scheduledAtUtc = default;
        _scheduledDeadlineUtc = default;
    }

    /// <summary>Clears the pending-OS-confirmation watchdog state. Caller must hold _gate.</summary>
    private void ClearPendingFieldsLocked()
    {
        _pendingPowerAction = null;
        _pendingActionId = 0;
        _pendingPowerDeadlineUtc = default;
    }

    // ------------------------------------------------------------------ status / config accessors

    public AgentStatus GetStatus()
    {
        var adapters = GetAdaptersCached(out var detectedMac);
        lock (_gate)
        {
            var connected = _channel != null;
            var now = DateTime.UtcNow;
            var remaining = _scheduledAction != null
                ? Math.Max(0, (int)Math.Ceiling((_scheduledDeadlineUtc - now).TotalSeconds))
                : 0;
            var status = new AgentStatus
            {
                ServiceVersion = _options.AgentVersion,
                ServiceStartedUtc = _serviceStartedUtc,
                SimulatedPower = _options.PowerActions.IsSimulated,
                DevMode = _options.DevMode,
                ConfigLanguage = _config.Language,
                Connection = new ConnectionStatus
                {
                    Connected = connected,
                    Port = connected ? _portDescription : null,
                    ConnectedSinceUtc = connected ? _connectedSinceUtc : null,
                    LastRxUtc = connected ? _lastRxUtc : null,
                    LastError = connected ? null : _lastConnectionError,
                    Transport = connected ? _activeTransport : null,
                },
                Agent = new AgentStateInfo
                {
                    PcOn = _pcOn,
                    LastHeartbeatUtc = _lastHeartbeatUtc == default ? null : _lastHeartbeatUtc,
                    LastAction = _lastAction,
                    LastActionUtc = _lastActionUtc,
                    LastFactoryResetUtc = _lastFactoryResetUtc,
                ActionInProgress = _actionInProgress || _pendingPowerAction != null || _scheduledAction != null,
                FlashBusy = FlashBusyActiveLocked(),
                    PendingAction = _pendingPowerAction,
                    ScheduledAction = _scheduledAction,
                    ScheduledAtUtc = _scheduledAction != null ? _scheduledAtUtc : null,
                    ExecuteAtUtc = _scheduledAction != null ? _scheduledDeadlineUtc : null,
                    RemainingSeconds = remaining,
                    LastWake = _lastWake == null
                        ? null
                        : new WakeStatus
                        {
                            WolSent = _lastWake.WolSent,
                            HidSent = _lastWake.HidSent,
                            HidMounted = _lastWake.HidMounted,
                            Reason = _lastWake.Reason,
                            AtUtc = _lastWake.AtUtc,
                        },
                },
                LastError = _lastError,
                DetectedMac = detectedMac,
                Adapters = adapters.Select(a => new AdapterStatus
                {
                    Name = a.Name,
                    Description = a.Description,
                    Mac = a.Mac,
                    MacDisplay = a.MacDisplay,
                    IsUp = a.IsUp,
                }).ToList(),
            };

            if (connected)
            {
                status.Dongle = new DongleInfo
                {
                    Firmware = _dongle.FirmwareVersion,
                    Protocol = _dongle.Protocol,
                    Lamps = new List<int>(_dongle.Lamps),
                    Mac = _dongle.Mac,
                    HidKey = _dongle.HidKey,
                    WolEnabled = _dongle.WolEnabled,
                    HidEnabled = _dongle.HidEnabled,
                    WolAvailable = _dongle.WolAvailable,
                    Ota = _dongle.Ota,
                    NetAvailable = _dongle.NetAvailable,
                    NetVersion = _dongle.NetVersion,
                };
                status.Pc = new DonglePcState
                {
                    Pc = _dongle.Pc,
                    Pending = _dongle.Pending,
                    Selected = _dongle.Selected,
                    LampsOn = new Dictionary<int, bool>(_dongle.LampsOn),
                };
            }

            status.Wifi = BuildWifiStatusLocked(connected);
            return status;
        }
    }

    /// <summary>v0.4.0: Wi‑Fi link status for status/UI (no secrets). Caller must hold _gate.</summary>
    private WifiLinkStatus BuildWifiStatusLocked(bool connected)
    {
        var snapshot = (_options.LinkProvider as IWifiLinkInfo)?.WifiSnapshot;
        var enabled = _config.Wifi.Enabled;
        var tokenConfigured = WifiAuth.IsValidTokenHex(_config.Wifi.Token);
        var mode = string.IsNullOrWhiteSpace(_config.Wifi.Host) ? "auto" : "manual";
        string state;
        if (!enabled)
        {
            state = "disabled";
        }
        else if (!tokenConfigured)
        {
            state = "token_missing";
        }
        else if (connected && string.Equals(_activeTransport, "usb", StringComparison.OrdinalIgnoreCase))
        {
            state = "usb_priority";
        }
        else if (connected && string.Equals(_activeTransport, "wifi", StringComparison.OrdinalIgnoreCase))
        {
            state = "connected";
        }
        else if (connected && string.Equals(_activeTransport, "tcp(dev)", StringComparison.OrdinalIgnoreCase))
        {
            // Dev mock transport: Wi‑Fi is not in play.
            state = "disabled";
        }
        else
        {
            var reported = snapshot?.State;
            state = reported is { Length: > 0 } && reported is not ("connected" or "disabled")
                ? reported
                : "searching";
        }

        return new WifiLinkStatus
        {
            Enabled = enabled,
            Mode = mode,
            State = state,
            Address = snapshot?.Address,
            Name = snapshot?.Name,
            TokenConfigured = tokenConfigured,
            Detail = snapshot?.Detail,
            RetryAfterUtc = snapshot?.RetryAfterUtc,
            Found = (snapshot?.Found ?? Array.Empty<DiscoveredDongle>())
                .Select(d => new WifiFoundInfo
                {
                    Name = d.Name,
                    Ip = d.Ip,
                    Port = d.Port,
                    Firmware = d.Firmware,
                    Usb = d.Usb,
                    AuthRequired = d.AuthRequired,
                })
                .ToList(),
        };
    }

    public AgentConfig GetConfig()
    {
        lock (_gate)
        {
            return _config.Clone();
        }
    }

    /// <summary>Configuration for pipe responses/UI: the Wi‑Fi token is a secret and is NEVER returned
    /// (only "configured / not configured" via status.Wifi.TokenConfigured).</summary>
    private AgentConfig GetConfigForPipe()
    {
        lock (_gate)
        {
            var copy = _config.Clone();
            copy.Wifi.Token = string.Empty;
            return copy;
        }
    }

    /// <summary>v0.4.0: generates the 32-byte Wi‑Fi token once (at engine start) and stores it in config.json.
    /// The token is created even without a dongle; it is bound to the dongle over USB (PROVISION|TOKEN).
    /// The value is never logged — only "generated (stored)".</summary>
    private void EnsureWifiTokenLocked()
    {
        lock (_gate)
        {
            if (WifiAuth.IsValidTokenHex(_config.Wifi.Token))
            {
                return;
            }

            var previous = _config.Wifi.Token;
            _config.Wifi.Token = WifiAuth.NewTokenHex();
            try
            {
                _store.Save(_config);
            }
            catch (Exception ex)
            {
                _log.Error($"WIFI_TOKEN save failed: {ex.GetType().Name}: {ex.Message}");
                _lastError = "wifi token save failed";
            }

            _log.Info(string.IsNullOrEmpty(previous)
                ? "WIFI_TOKEN generated (stored; value redacted)"
                : "WIFI_TOKEN regenerated (invalid stored value replaced; value redacted)");
        }
    }

    /// <summary>N17/PROVISION bookkeeping on HELLO. Caller must hold _gate. Only meaningful over USB (PROVISION is
    /// USB-only). A missing net field means firmware &lt; 0.4.0: nothing to do, no warning spam.</summary>
    private void NoteNetStateLocked(bool? net)
    {
        if (!string.Equals(_activeTransport, "usb", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (net == true)
        {
            _netRecheckUntilUtc = DateTime.MinValue;
            _nextNetRecheckUtc = DateTime.MinValue;
            _netUnavailableLogged = false;
            if (!_provisionSentForConnection)
            {
                _provisionPending = true;
            }

            return;
        }

        if (net == false && _netRecheckUntilUtc == DateTime.MinValue && !_provisionSentForConnection)
        {
            // Transient net=0 at boot (N17): re-ask HELLO/GET for up to 10 s; do not treat the first net=0 as final.
            var now = DateTime.UtcNow;
            _netRecheckUntilUtc = now + _options.WifiNetRecheckWindow;
            _nextNetRecheckUtc = now + _options.WifiNetRecheckInterval;
            _log.Debug($"WIFI_NET net=0 at HELLO; re-asking HELLO/GET (up to {_options.WifiNetRecheckWindow.TotalSeconds:0.#} s) before declaring Wi-Fi unavailable");
        }
    }

    /// <summary>Sends PROVISION|TOKEN over USB once the dongle reports net=1. Caller must hold _gate and the
    /// channel must be connected (Tick checks). The token is never logged: TX line is shown as TOKEN=***.
    /// Failures are non-fatal: a later ERR is logged redacted; the next USB connection retries.</summary>
    private void TrySendProvisionLocked()
    {
        if (_provisionSentForConnection || !string.Equals(_activeTransport, "usb", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_dongle.NetAvailable != true)
        {
            return;
        }

        var token = _config.Wifi.Token;
        if (!WifiAuth.IsValidTokenHex(token))
        {
            _provisionPending = false;
            return;
        }

        _provisionPending = false;
        if (SendLine(ProtocolOut.Provision(token)))
        {
            _provisionSentForConnection = true;
            _provisionInFlight = true;
            _netRecheckUntilUtc = DateTime.MinValue;
            _nextNetRecheckUtc = DateTime.MinValue;
            _log.Info("TX @A|PROVISION|TOKEN=***");
            _log.Info("WIFI_PROVISION requested (USB; token redacted)");
        }
        else
        {
            _log.Warn("WIFI_PROVISION write failed (non-fatal; will retry on the next USB connection)");
        }
    }

    private void HandleProvision(ProtocolMessage message)
    {
        // ProtocolParser does not set Status for PROVISION (no key=value status convention like CONFIG), so the
        // ok token is detected from the raw line. PROVISION|ok carries no secret; ERR is handled by HandleErr.
        var ok = message.Raw.StartsWith("@A|PROVISION|ok", StringComparison.Ordinal);
        if (ok)
        {
            ProvisionWait? complete = null;
            lock (_gate)
            {
                _provisionInFlight = false;
                var wait = _provisionWait;
                if (wait != null)
                {
                    if (wait.SkipAnswers > 0)
                    {
                        // Answer to an earlier PROVISION sent before the rebind: not the confirmation we wait for.
                        wait.SkipAnswers--;
                    }
                    else
                    {
                        _provisionWait = null;
                        complete = wait;
                    }
                }
            }

            _log.Info($"WIFI_PROVISION ok token={(message.Get("token") ?? "?")} net={(message.Get("net") ?? "?")} net_ver={(message.Get("net_ver") ?? "?")}");
            complete?.Tcs.TrySetResult(new ProvisionOutcome(true, null));
        }
        else
        {
            _log.Warn($"WIFI_PROVISION unexpected response: {message.Raw}");
        }
    }

    // ------------------------------------------------------------------ main loop / connection

    private async Task MainLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[1024];
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_channel == null)
                {
                    // The action watchdog must run even while no dongle is connected: a tray-initiated action
                    // can be accepted without a dongle, and the dongle may disappear while an action is pending
                    // (then HandleDisconnect leaves the pending action to the watchdog). Tick() handles the
                    // pending-action watchdog before its channel checks and skips heartbeat/GET when there is
                    // no channel; STATE ON is simply not sent (it is sent after the reconnect).
                    Tick();

                    if (DateTime.UtcNow >= _nextConnectAttemptUtc)
                    {
                        await TryConnectAsync(ct).ConfigureAwait(false);
                        if (_channel == null)
                        {
                            // v0.6.0 (B1): faster retries during the post-resume window; normal interval otherwise.
                            _nextConnectAttemptUtc = DateTime.UtcNow + (DateTime.UtcNow < _fastReconnectUntilUtc ? _options.FastReconnectInterval : _options.ReconnectInterval);
                        }
                    }

                    // Tick again in case the connect attempt above was slow (e.g. handshake timeout / probe) and
                    // the watchdog deadline passed while waiting for the dongle.
                    Tick();
                    await Task.Delay(40, ct).ConfigureAwait(false);
                    continue;
                }

                var n = _channel.Read(buffer, 0, buffer.Length, 25);
                if (n < 0)
                {
                    HandleDisconnect("read failed or port closed");
                    await Task.Delay(40, ct).ConfigureAwait(false);
                    continue;
                }

                if (n > 0)
                {
                    lock (_gate)
                    {
                        _lastRxUtc = DateTime.UtcNow;
                    }

                    foreach (var line in _assembler.Feed(buffer.AsSpan(0, n)))
                    {
                        ProcessLine(line);
                        if (_channel == null)
                        {
                            break;
                        }
                    }
                }

                Tick();
                // v0.3.0: during OTA do not sleep between reads — every ACK gates the next DATA chunk, and the
                // normal 25 ms loop delay would stretch a 1.5 MB image (~12,700 chunks) to ~5 minutes. 0 keeps the
                // stop-and-wait OTA at millisecond latency; the loop still blocks on Read when there is no data.
                var loopDelayMs = _otaInProgress ? 0 : (int)_options.TickInterval.TotalMilliseconds;
                await Task.Delay(loopDelayMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Error($"AGENT loop error: {ex.GetType().Name}: {ex.Message}");
                HandleDisconnect($"loop error: {ex.Message}");
                try
                {
                    await Task.Delay((int)_options.ReconnectInterval.TotalMilliseconds, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task TryConnectAsync(CancellationToken ct)
    {
        var provider = _options.LinkProvider;
        if (provider == null)
        {
            _lastConnectionError = "no link provider configured";
            return;
        }

        IByteChannel? channel = null;
        AgentConfig cfgSnapshot;
        lock (_gate)
        {
            cfgSnapshot = _config.Clone();
        }

        // v0.7.14: a new connection attempt starts a new journal session — drop a partial batch / deferred ACK
        // from the previous one. Those events were never acknowledged, so the dongle still has them and resends them.
        ResetJournalBatch();

        string transport;
        try
        {
            channel = provider.TryOpen(cfgSnapshot, ct);
            transport = provider.TransportName;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _lastConnectionError = $"{ex.GetType().Name}: {ex.Message}";
            transport = provider.TransportName;
        }

        if (channel == null)
        {
            var detail = provider.LastAttemptDetail ?? "no dongle found";
            if (_lastConnectFailDetail != detail)
            {
                _lastConnectFailDetail = detail;
                _lastConnectionError = detail;
                // v0.7.0 (0.6.0 review N4): print the EFFECTIVE retry interval — 1 s during the post-resume / OTA-reboot
                // fast window, the normal interval otherwise (the old line always said 2 s even when retrying every 1 s).
                var retryInterval = DateTime.UtcNow < _fastReconnectUntilUtc ? _options.FastReconnectInterval : _options.ReconnectInterval;
                _log.Info($"DONGLE search: {detail} (retrying every {retryInterval.TotalSeconds:0.#} s)");
            }

            return;
        }

        // Handshake: HELLO → HELLO + STATE within HandshakeTimeout.
        HelloInfo? hello = null;
        StateInfo? state = null;
        var assembler = new LineAssembler();
        var buffer = new byte[1024];
        var deadline = DateTime.UtcNow + _options.HandshakeTimeout;
        // The dongle sends HELLO and STATE back-to-back; a TCP/CDC segment boundary can split them into two reads.
        // After HELLO, give STATE a short grace window so a snapshot that arrives in the next read is not lost
        // (previously the loop exited right after HELLO; the Wi-Fi AUTH flow made that race reproducible).
        var stateGraceDeadline = DateTime.MinValue;
        try
        {
            if (!channel.WriteLine(ProtocolOut.Hello(_options.AgentVersion)))
            {
                channel.Dispose();
                _lastConnectionError = "handshake write failed";
                return;
            }

            while ((hello == null || (state == null && DateTime.UtcNow < stateGraceDeadline)) && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                var n = channel.Read(buffer, 0, buffer.Length, 50);
                if (n < 0)
                {
                    break;
                }

                if (n == 0)
                {
                    continue;
                }

                foreach (var line in assembler.Feed(buffer.AsSpan(0, n)))
                {
                    if (line.Overflow)
                    {
                        if (ProtocolParser.IsProtocolLine(line.Text))
                        {
                            _log.Warn("RX protocol frame too long during handshake; ignored");
                        }

                        continue;
                    }

                    if (line.Text.Length == 0)
                    {
                        continue;
                    }

                    if (!ProtocolParser.IsProtocolLine(line.Text))
                    {
                        // v0.7.14: a dongle ESP_LOG info line "I (<ms>) …" is also the uptime sample for the
                        // journal boot anchor (the dongle has no RTC): bootWall = local now − uptime (milliseconds).
                        if (DongleJournal.TryParseUptimeMilliseconds(line.Text, out var handshakeUptimeMs))
                        {
                            NoteDongleUptime(handshakeUptimeMs);
                        }

                        _dongleLog.Info(line.Text);
                        _log.Debug($"DONGLE {line.Text}");
                        continue;
                    }

                    if (!ProtocolParser.TryParse(line.Text, out var message))
                    {
                        _log.Warn($"RX malformed/oversize protocol line ignored ({line.Text.Length} chars)");
                        continue;
                    }

                    if (message.Kind == "HELLO")
                    {
                        hello = DongleMessages.ParseHello(message);
                        if (hello == null)
                        {
                            break;
                        }

                        stateGraceDeadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(150);
                    }
                    else if (message.Kind == "STATE")
                    {
                        state = DongleMessages.ParseState(message);
                    }
                    else if (message.Kind == "JOURNAL")
                    {
                        // v0.7.14: the dongle flushes its ring journal right after it sees journal=1 in our
                        // HELLO — that can already be inside the handshake window. Collect and log the batch here; the
                        // ACK is deferred until the channel is accepted (FlushPendingJournalAck).
                        HandleJournal(message, allowAck: false);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            channel.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            _log.Debug($"handshake error: {ex.GetType().Name}: {ex.Message}");
        }

        if (hello == null)
        {
            channel.Dispose();
            ResetJournalBatch();
            var reason = $"handshake timeout: no @A|HELLO from {channel.Description} within {_options.HandshakeTimeout.TotalSeconds:0.#} s";
            if (_lastConnectFailDetail != reason)
            {
                _lastConnectFailDetail = reason;
                _lastConnectionError = reason;
                _log.Info($"DONGLE search: {reason}");
            }

            return;
        }

        // Accept the connection.
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            _channel = channel;
            _activeTransport = transport;
            _provisionSentForConnection = false;
            _provisionPending = false;
            _provisionInFlight = false;
            var staleWait = _provisionWait;
            _provisionWait = null;
            staleWait?.Tcs.TrySetResult(new ProvisionOutcome(false, "reconnected")); // a rebind can never cross connections
            var staleSelect = _selectWait;
            _selectWait = null;
            staleSelect?.Tcs.TrySetResult(new SelectOutcome(false, "reconnected")); // a selection can never cross connections
            var stalePair = _pairWait;
            _pairWait = null;
            stalePair?.Tcs.TrySetResult(new PairOutcome(false, "reconnected", null)); // pairing/reset never cross connections
            _netRecheckUntilUtc = DateTime.MinValue;
            _nextNetRecheckUtc = DateTime.MinValue;
            _netUnavailableLogged = false;
            _assembler.Reset();
            _dongle = new DongleSnapshot();
            _dongle.ApplyHello(hello, now);
            NoteNetStateLocked(hello.Net);
            _lastHelloUtc = now;
            _helloSnapshotPending = false;
            _heartbeatEchoPending = false;
            if (state != null)
            {
                _dongle.ApplyState(state, now);
                if (state.Pc == false && (_scheduledAction != null || _pendingPowerAction == "shutdown"))
                {
                    _offAcknowledged = true;
                }
            }

            _connectedSinceUtc = now;
            _lastRxUtc = now;
            _lastGetUtc = now;
            _lastHeartbeatUtc = now;
            // Wi‑Fi channels describe themselves as tcp://ip:port; status/UI show the friendly "ip:port" (the Wi‑Fi
            // address). USB (COMx) and the dev mock keep their channel description.
            _portDescription = string.Equals(transport, "wifi", StringComparison.OrdinalIgnoreCase) &&
                               channel.Description.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase)
                ? channel.Description[6..]
                : channel.Description;
            _lastConnectionError = null;
            _lastConnectFailDetail = null;
            _configRetryAfterUtc = DateTime.MinValue;
            _failedConfigFingerprint = null;
            _lastConfigFingerprint = null;
            _testWolTcs = null;

            _log.Info($"DONGLE connected port={_portDescription} transport={_activeTransport}");
            _log.Info($"RX {hello.Raw}");
            if (hello.Protocol is not null && hello.Protocol != ProtocolConstants.ProtocolVersion)
            {
                _log.Warn($"DONGLE protocol={hello.Protocol}, agent speaks protocol {ProtocolConstants.ProtocolVersion}; continuing with known fields");
            }

            if (state != null)
            {
                _log.Info($"RX {state.Raw}");
            }

            EnsureLampsFromDongleLocked();
            SendConfigIfNeededLocked(force: false, reason: "connect");
            SendStateLocked(_pcOn, "connect");
            _lastHeartbeatUtc = now;
            // v0.7.14: a journal batch that ended during the handshake was logged but not yet acknowledged
            // (there was no active channel); send the deferred ACK now.
            FlushPendingJournalAck();
        }

        // Reconnect while a delayed action (or shutdown /t) is pending: if the dongle reports the PC as on in its
        // handshake STATE, treat it like a remote On (M1) — do not power off a PC that is already on.
        if (state?.Pc == true)
        {
            HandleRemoteOnSignal(dongleAlreadyPc1: true, trigger: "STATE pc=1 on reconnect");
        }

        await Task.CompletedTask;
    }

    private void HandleDisconnect(string reason)
    {
        IByteChannel? channel;
        lock (_gate)
        {
            channel = _channel;
            if (channel == null)
            {
                return;
            }

            _channel = null;
            _activeTransport = null;
            _provisionSentForConnection = false;
            _provisionPending = false;
            _provisionInFlight = false;
            var lostWait = _provisionWait;
            _provisionWait = null;
            lostWait?.Tcs.TrySetResult(new ProvisionOutcome(false, "disconnected"));
            var lostSelect = _selectWait;
            _selectWait = null;
            lostSelect?.Tcs.TrySetResult(new SelectOutcome(false, "disconnected"));
            var lostPair = _pairWait;
            _pairWait = null;
            lostPair?.Tcs.TrySetResult(new PairOutcome(false, "disconnected", null));
            _netRecheckUntilUtc = DateTime.MinValue;
            _nextNetRecheckUtc = DateTime.MinValue;
            _netUnavailableLogged = false;
            _assembler.Reset();
            ResetJournalBatch();
            _helloSnapshotPending = false;
            _heartbeatEchoPending = false;
            _lastConnectionError = reason;
            _lastConnectFailDetail = null;
            _portDescription = string.Empty;
            _pendingDisconnect = null;
            _configRetryAfterUtc = DateTime.MinValue;
            _failedConfigFingerprint = null;
            _lastConfigFingerprint = null;
            _lastGetUtc = DateTime.MinValue;
            var tcs = _testWolTcs;
            _testWolTcs = null;
            tcs?.TrySetCanceled();
            _log.Warn($"DONGLE disconnected: {reason}");
        }

        try
        {
            channel.Dispose();
        }
        catch
        {
            // ignore
        }

            // v0.6.0 (B1): faster retries during the post-resume window; normal interval otherwise.
            _nextConnectAttemptUtc = DateTime.UtcNow + (DateTime.UtcNow < _fastReconnectUntilUtc ? _options.FastReconnectInterval : _options.ReconnectInterval);
    }

    private void CloseChannel(string reason)
    {
        IByteChannel? channel;
        lock (_gate)
        {
            channel = _channel;
            _channel = null;
            var tcs = _testWolTcs;
            _testWolTcs = null;
            tcs?.TrySetCanceled();
        }

        try
        {
            channel?.Dispose();
        }
        catch
        {
            // ignore
        }

        if (channel != null)
        {
            _log.Info($"DONGLE closed: {reason}");
        }
    }

    // ------------------------------------------------------------------ protocol processing

    private void ProcessLine(AssembledLine line)
    {
        if (line.Overflow && ProtocolParser.IsProtocolLine(line.Text))
        {
            _log.Warn($"RX protocol frame too long; ignored ({line.Text.Length}+ chars)");
            return;
        }

        if (line.Text.Length == 0)
        {
            return;
        }

        if (!ProtocolParser.IsProtocolLine(line.Text))
        {
            // v0.7.14: a dongle ESP_LOG info line "I (<ms>) ..." is also the uptime sample for the journal
            // boot anchor (the dongle has no RTC): bootWall = local now − uptime (milliseconds). Fresh HEAP_FREE_NOW lines
            // arrive every ~10 s, so the anchor follows a dongle reboot and stays exact after a PC sleep.
            if (DongleJournal.TryParseUptimeMilliseconds(line.Text, out var uptimeMs))
            {
                NoteDongleUptime(uptimeMs);
            }

            // Dongle debug log line: filtered out of the protocol path, written to dongle.log for diagnostics.
            _dongleLog.Info(line.Text + (line.Overflow ? " [truncated]" : string.Empty));
            _log.Debug($"DONGLE {line.Text}");
            return;
        }

        if (!ProtocolParser.TryParse(line.Text, out var message))
        {
            _log.Warn($"RX malformed/oversize protocol line ignored ({line.Text.Length} chars)");
            return;
        }

        _log.Debug($"RX {message.Raw}");
        HandleProtocolMessage(message);
    }

    private void HandleProtocolMessage(ProtocolMessage message)
    {
        switch (message.Kind)
        {
            case "HELLO":
                HandleHello(message);
                break;
            case "STATE":
                HandleState(message);
                break;
            case "EV":
                HandleEvent(message);
                break;
            case "CONFIG":
                HandleConfig(message);
                break;
            case "ERR":
                HandleErr(message);
                break;
            case "PROVISION":
                HandleProvision(message);
                break;
            case "SELECT":
                HandleSelect(message);
                break;
            case "PAIR":
                HandlePair(message);
                break;
            case "RESET":
                HandleReset(message);
                break;
            case "OTA":
                HandleOtaMessage(message);
                break;
            case "JOURNAL":
                HandleJournal(message);
                break;
            default:
                _log.Warn($"RX unknown protocol kind '{message.Kind}' ignored");
                break;
        }
    }

    // ------------------------------------------------------------------ dongle ring journal (v0.7.14)

    /// <summary>Updates the dongle boot anchor from a fresh ESP_LOG uptime sample ("I (&lt;ms&gt;) …", the ESP-IDF log
    /// timestamp in milliseconds since boot): bootWall = local now − uptime. The freshest sample wins; the same boot gives the same bootWall, a dongle reboot (uptime
    /// restarts) gives the new boot's wall clock.</summary>
    private void NoteDongleUptime(long uptimeMs)
    {
        // review m1: an implausible or overflowing sample is ignored (the previous anchor — or none — stays); the RX loop
        // must never throw on a bad "I (<ms>)" line.
        if (!DongleJournal.TryBootWall(DateTimeOffset.Now, uptimeMs, out var bootWall))
        {
            return;
        }

        lock (_journalGate)
        {
            _journalBootWall = bootWall;
        }
    }

    /// <summary>Local wall time of one journal event from the current boot anchor. null when there is no anchor yet or
    /// when the computed time is far in the future (an anchor from before a dongle reboot: the uptime restarted and the
    /// anchor is dropped so the event is logged with its uptime honestly instead of a wrong wall time).</summary>
    private DateTimeOffset? JournalEventLocalTime(JournalEvent journalEvent)
    {
        DateTimeOffset? bootWall;
        lock (_journalGate)
        {
            bootWall = _journalBootWall;
        }

        if (bootWall is not DateTimeOffset anchor)
        {
            return null;
        }

        // review m1: an implausible/overflowing t is never turned into a wall time — the event is logged with its raw
        // uptime (t=<ms>ms) and the anchor is left as it is.
        if (!DongleJournal.TryEventLocalTime(anchor, journalEvent.UptimeMs, out var local))
        {
            return null;
        }

        if (local > DateTimeOffset.Now + TimeSpan.FromMinutes(10))
        {
            lock (_journalGate)
            {
                if (_journalBootWall == anchor)
                {
                    _journalBootWall = null;
                }
            }

            return null;
        }

        return local;
    }

    /// <summary>v0.7.14: the dongle's ring journal (firmware 0.7.7+; protocol: @A|JOURNAL|…). Event lines are
    /// collected until the end marker; then the whole batch is written to dongle.log ([JOURNAL] + the event's LOCAL
    /// time from the dongle uptime and the boot anchor, or t=&lt;ms&gt;ms honestly when there is no anchor) and only after
    /// that acknowledged with @A|JOURNAL|ACK|last_seq=N on the same channel. Malformed frames/garbage and a batch that
    /// could not be fully logged are never acknowledged (the dongle keeps the journal and retries later).
    /// v0.7.15: an end marker of firmware 0.7.8+ also carries first_seq; a batch that does not cover every
    /// seq from first_seq to last_seq exactly once is dropped unlogged and unacknowledged (the dongle re-sends it).</summary>
    private void HandleJournal(ProtocolMessage message, bool allowAck = true)
    {
        if (DongleJournal.TryParseEnd(message, out var lastSeq, out var firstSeq))
        {
            CompleteJournalBatch(lastSeq, firstSeq, allowAck);
            return;
        }

        if (!DongleJournal.TryParseEvent(message, out var journalEvent))
        {
            _log.Warn($"RX JOURNAL frame ignored (not a valid event nor end=1|first_seq=N|last_seq=N): {message.Raw}");
            return;
        }

        var batchMax = Math.Max(1, _options.JournalBatchMax);
        var overflowed = false;
        lock (_journalGate)
        {
            if (_journalBatchOverflow)
            {
                return;
            }

            if (_journalBatch.Count >= batchMax)
            {
                // A runaway batch (no end marker): never grow without bound and never acknowledge what was not logged.
                _journalBatchOverflow = true;
                _journalBatch.Clear();
                overflowed = true;
            }
            else
            {
                _journalBatch.Add(journalEvent);
            }
        }

        if (overflowed)
        {
            _log.Warn($"JOURNAL batch exceeds {batchMax} events; the batch will not be acknowledged");
        }
    }

    private void CompleteJournalBatch(long lastSeq, long? firstSeq, bool allowAck)
    {
        JournalEvent[] batch;
        bool overflow;
        lock (_journalGate)
        {
            batch = _journalBatch.ToArray();
            _journalBatch.Clear();
            overflow = _journalBatchOverflow;
            _journalBatchOverflow = false;
        }

        if (overflow)
        {
            _log.Warn($"JOURNAL batch ignored (too many events); last_seq={lastSeq} not acknowledged");
            return;
        }

        // v0.7.15: firmware 0.7.8+ names the first seq of the batch in the end marker. The batch is accepted
        // only if it covers every seq from first_seq to last_seq exactly once — no gaps, no duplicates (the order does
        // not matter). A lost event (e.g. the first line of the batch lost on the wire during the USB remount after
        // sleep) makes the batch incomplete: nothing is written to dongle.log and nothing is acknowledged, the batch
        // buffer is already cleared here, and the dongle keeps the journal and re-sends the whole batch with a new
        // first_seq/last_seq end after its ACK timeout. An end without first_seq (0.7.7, older) cannot be verified:
        // the previous behaviour is kept for it.
        if (firstSeq is long first)
        {
            var expected = lastSeq - first + 1;
            var complete = expected == batch.Length;
            if (complete)
            {
                var seqs = batch.Select(e => e.Seq).OrderBy(s => s).ToArray();
                for (var i = 0; i < seqs.Length; i++)
                {
                    if (seqs[i] != first + i)
                    {
                        complete = false;
                        break;
                    }
                }
            }

            if (!complete)
            {
                _log.Warn($"JOURNAL incomplete first={first} last={lastSeq} got={batch.Length}");
                return;
            }
        }

        var written = 0;
        var failed = 0;
        foreach (var journalEvent in batch)
        {
            // review m1: formatting is inside the per-event try — a bad value must never escape into the RX loop (an
            // exception there would drop the link and the ACK would never be sent).
            // review m2: a write that the logger reports as failed (disk full / ACL) counts as a failure, so the batch is
            // not acknowledged and the dongle keeps the journal.
            try
            {
                var line = DongleJournal.FormatEvent(journalEvent, JournalEventLocalTime(journalEvent));
                if (TryWriteJournalLine(line))
                {
                    written++;
                }
                else
                {
                    failed++;
                    _log.Warn($"JOURNAL log write failed seq={journalEvent.Seq}: the logger reported a failed write");
                }
            }
            catch (Exception ex)
            {
                failed++;
                _log.Warn($"JOURNAL log write failed seq={journalEvent.Seq}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (failed > 0)
        {
            _log.Warn($"JOURNAL batch not acknowledged (log write failed: {failed}/{batch.Length}) last_seq={lastSeq}; the dongle keeps the journal and retries");
            return;
        }

        // A batch that ended during the handshake was logged without an active channel: remember the ACK and send it right
        // after the channel is accepted (FlushPendingJournalAck). The dongle keeps the journal until it gets the ACK.
        if (!allowAck)
        {
            if (written > 0)
            {
                _log.Info($"JOURNAL rx count={written} last_seq={lastSeq}");
            }

            lock (_journalGate)
            {
                _journalPendingAck = lastSeq;
            }

            return;
        }

        // ACK only after every line of the batch was written to dongle.log. SendLine is the normal protocol path (not the
        // OTA frame stream): one short line on the active channel, no wait for an answer, the heartbeat timer is untouched.
        var acked = SendLine(ProtocolOut.JournalAck(lastSeq));
        if (acked)
        {
            if (written > 0)
            {
                _log.Info($"JOURNAL rx count={written} last_seq={lastSeq}");
            }
        }
        else
        {
            _log.Warn($"JOURNAL ack failed last_seq={lastSeq} (not connected or write error); the dongle keeps the journal and retries");
        }
    }

    /// <summary>v0.7.14 (review m2): writes one [JOURNAL] line to dongle.log and reports whether it was actually
    /// written. A logger that implements <see cref="ITryLogger"/> (FileLogger / CompositeLogger / ConsoleLogger do)
    /// returns the real result of the write — a disk-full/ACL failure is observable and the batch is then NOT acknowledged
    /// (the dongle keeps the journal and retries). A logger that does not implement it cannot report a failure: the
    /// legacy Info is used (the pre-review behaviour; an exception is still a failure via the caller's catch).</summary>
    private bool TryWriteJournalLine(string line)
    {
        if (_dongleLog is ITryLogger strict)
        {
            return strict.TryInfo(line);
        }

        _dongleLog.Info(line);
        return true;
    }

    /// <summary>v0.7.14: sends the ACK of a batch that ended during the handshake, now that the channel has
    /// been accepted. Without the ACK the dongle keeps the batch and repeats it on the next HELLO/GET (no loss, only a
    /// duplicate).</summary>
    private void FlushPendingJournalAck()
    {
        long? pending;
        lock (_journalGate)
        {
            pending = _journalPendingAck;
            _journalPendingAck = null;
        }

        if (pending is long lastSeq && !SendLine(ProtocolOut.JournalAck(lastSeq)))
        {
            _log.Warn($"JOURNAL ack failed last_seq={lastSeq} (not connected or write error); the dongle keeps the journal and retries");
        }
    }

    /// <summary>Drops a partial journal batch and a deferred ACK of a previous connection. The dongle never received an
    /// ACK for those events, so it keeps them in its ring and resends them on the next session.</summary>
    private void ResetJournalBatch()
    {
        lock (_journalGate)
        {
            _journalBatch.Clear();
            _journalBatchOverflow = false;
            _journalPendingAck = null;
        }
    }

    private void HandleHello(ProtocolMessage message)
    {
        var hello = DongleMessages.ParseHello(message);
        if (hello == null)
        {
            _log.Warn("RX HELLO malformed; ignored");
            return;
        }

        lock (_gate)
        {
            _dongle.ApplyHello(hello, DateTime.UtcNow);
            NoteNetStateLocked(hello.Net);
            _lastHelloUtc = DateTime.UtcNow;
            _helloSnapshotPending = true;
            _log.Info($"RX {hello.Raw}");
            if (hello.Protocol is not null && hello.Protocol != ProtocolConstants.ProtocolVersion)
            {
                _log.Warn($"DONGLE protocol={hello.Protocol}, agent speaks protocol {ProtocolConstants.ProtocolVersion}; continuing with known fields");
            }

            EnsureLampsFromDongleLocked();
            SendConfigIfNeededLocked(force: false, reason: "hello");
        }
    }

    private void HandleState(ProtocolMessage message)
    {
        var state = DongleMessages.ParseState(message);
        if (state == null)
        {
            _log.Warn("RX STATE malformed; ignored");
            return;
        }

        bool followsHello;
        bool offAcknowledgedBefore = false;
        bool heartbeatEcho = false;
        var pcOn = state.Pc == true;
        lock (_gate)
        {
            // HELLO+STATE is how the dongle answers GET/watchdog and periodic hello: that STATE is a snapshot and
            // may have been captured before our STATE OFF reached the dongle. Consume the flag on the next STATE.
            followsHello = _helloSnapshotPending && DateTime.UtcNow - _lastHelloUtc <= TimeSpan.FromSeconds(1);
            _helloSnapshotPending = false;
            var stateNow = DateTime.UtcNow;
            if (state.Pc == true && state.Pending != true && _heartbeatEchoPending)
            {
                // v0.2.1: a heartbeat STATE ON put on the wire just before MAIN_OFF may be processed by the dongle
                // after it has already reported pc=0 for our STATE OFF. Its echo (pc=1, pending=0) is our own
                // heartbeat, not a remote On — do not cancel the action because of it.
                _heartbeatEchoPending = false;
                if (stateNow - _lastHeartbeatSentUtc <= TimeSpan.FromSeconds(2))
                {
                    heartbeatEcho = true;
                }
            }

            if (_scheduledAction != null || _pendingPowerAction == "shutdown")
            {
                if (state.Pc == false)
                {
                    // The dongle acknowledged our STATE OFF (or its EV MAIN_OFF state): from now on a pc=1 is a
                    // real On, not a late acknowledgement of a heartbeat STATE ON sent before the countdown.
                    _offAcknowledged = true;
                }
                else
                {
                    offAcknowledgedBefore = _offAcknowledged;
                }
            }

            _dongle.ApplyState(state, DateTime.UtcNow);
            _log.Info($"RX {state.Raw}");
            // v0.5.0: STATE sel=… updates the dongle snapshot (and thus the UI radios — also for a change made in
            // Yandex). The pending SELECT itself is confirmed by SELECT|ok|sel=N (HandleSelect); STATE may arrive
            // before or after it. A selection never triggers a power action here.
            if (state.Selected.HasValue && _selectWait is { } pendingSelect && state.Selected.Value == pendingSelect.Endpoint)
            {
                _log.Info($"SELECT state sel={state.Selected.Value} (waiting for SELECT|ok)");
            }
        }

        // v0.2.0 (review 0.1.3 M1): the dongle reports pc=1 after we already sent STATE OFF while an action is
        // waiting for its delay (or the OS /t countdown is still pending) — the user pressed On in Yandex, or the
        // PC is actually on (e.g. reconnect). Cancel the scheduled action instead of powering the PC off anyway.
        // A STATE that follows a HELLO is a GET/watchdog snapshot (it may have been captured before our STATE OFF
        // reached the dongle) and must not be mistaken for an On command: WAKE reason=cmd is the reliable signal,
        // and a real On also sends STATE pc=1 right after EV WAKE.
        if (state.Pc == true)
        {
            if (followsHello)
            {
                _log.Debug("STATE pc=1 follows HELLO/GET snapshot; not treated as a remote On signal");
            }
            else if (!offAcknowledgedBefore)
            {
                _log.Debug("STATE pc=1 before the STATE OFF was acknowledged (late heartbeat ack); not treated as a remote On signal");
            }
            else if (heartbeatEcho)
            {
                _log.Debug("STATE pc=1 is the echo of our own heartbeat STATE ON; not treated as a remote On signal");
            }
            else
            {
                HandleRemoteOnSignal(dongleAlreadyPc1: true, trigger: "STATE pc=1");
            }
        }
    }

    private void HandleEvent(ProtocolMessage message)
    {
        switch (message.Event)
        {
            case "MAIN_OFF":
            {
                int selected;
                string action;
                lock (_gate)
                {
                    selected = message.GetInt("sel") ?? _dongle.Selected ?? 0;
                    action = ActionMapper.Resolve(_config, selected);
                    _log.Info($"EVENT MAIN_OFF sel={selected} action={action}");
                }

                if (action == "none")
                {
                    _log.Info($"ACTION none: lamp ep{selected} is mapped to 'none'; no PC action, heartbeat continues");
                    return;
                }

                var refusal = EnqueuePowerAction(action, "MAIN_OFF", selected);
                if (refusal != null)
                {
                    _log.Warn($"EVENT MAIN_OFF sel={selected}: action '{action}' not started ({refusal.Error})");
                }

                break;
            }
            case "WAKE":
            {
                var wake = DongleMessages.ParseWake(message);
                if (wake == null)
                {
                    _log.Warn("RX EV WAKE malformed; ignored");
                    return;
                }

                TaskCompletionSource<WakeInfo>? tcs;
                lock (_gate)
                {
                    _lastWake = new WakeStatus
                    {
                        WolSent = wake.WolSent,
                        HidSent = wake.HidSent,
                        HidMounted = wake.HidMounted,
                        Reason = wake.Reason,
                        AtUtc = DateTime.UtcNow,
                    };
                    tcs = _testWolTcs;
                    if (wake.Reason != "test")
                    {
                        _testWolTcs = null;
                    }

                    _log.Info($"EVENT WAKE wol={(wake.WolSent ? 1 : 0)} hid={(wake.HidSent ? 1 : 0)} hid_mounted={(wake.HidMounted == true ? 1 : 0)} reason={wake.Reason ?? "-"}");
                }

                if (wake.Reason == "test")
                {
                    tcs?.TrySetResult(wake);
                }

                // v0.2.0 (M1): EV|WAKE|reason=cmd is the dongle's report of an On/"Включить" command from Yandex.
                // If a delayed action is scheduled (or the shutdown /t timer is still pending), On cancels it.
                if (string.Equals(wake.Reason, "cmd", StringComparison.OrdinalIgnoreCase))
                {
                    HandleRemoteOnSignal(dongleAlreadyPc1: false, trigger: "EV WAKE reason=cmd");
                }

                break;
            }
            case "FACTORY_RESET":
            {
                var reason = message.Get("reason") ?? "unknown";
                lock (_gate)
                {
                    _lastFactoryResetUtc = DateTime.UtcNow;
                    _log.Warn($"EVENT FACTORY_RESET reason={reason}: pairing was reset on the dongle (not an error); dongle will reboot and reopen the pairing window");
                }

                break;
            }
            default:
                _log.Info($"EVENT {message.Event ?? "?"} ignored ({message.Raw})");
                break;
        }
    }

    private void HandleConfig(ProtocolMessage message)
    {
        if (message.Status != "ok")
        {
            _log.Warn($"RX CONFIG without 'ok' ignored ({message.Raw})");
            return;
        }

        var ack = DongleMessages.ParseConfigAck(message);
        lock (_gate)
        {
            if (ack != null)
            {
                _dongle.ApplyConfigAck(ack);
            }

            _lastConfigFingerprint = null;
            _failedConfigFingerprint = null;
            _configRetryAfterUtc = DateTime.MinValue;
            _log.Info($"RX {message.Raw}");
        }
    }

    private void HandleErr(ProtocolMessage message)
    {
        var cmd = message.Get("cmd") ?? "?";
        var reason = message.Get("reason") ?? "?";
        lock (_gate)
        {
            _log.Warn($"RX ERR cmd={cmd} reason={reason}");
            if (string.Equals(cmd, "CONFIG", StringComparison.OrdinalIgnoreCase))
            {
                _configRetryAfterUtc = DateTime.UtcNow + _options.ConfigRetryDelay;
                _failedConfigFingerprint = _lastConfigFingerprint;
                _lastConfigFingerprint = null;
                _log.Warn($"CONFIG rejected by dongle (reason={reason}); retrying after {_options.ConfigRetryDelay.TotalSeconds:0} s if it still differs");
            }
            else if (string.Equals(cmd, "PROVISION", StringComparison.OrdinalIgnoreCase))
            {
                // v0.4.0: PROVISION failures are non-fatal (handshake/STATE/CONFIG continue); the next USB connection
                // (or wifiRebind) retries. The reason never contains the token value. v0.4.1 (N3): a pending
                // wifiRebind fails and rolls the token back; a stale ERR for an earlier PROVISION is skipped.
                ProvisionWait? fail = null;
                lock (_gate)
                {
                    _provisionInFlight = false;
                    var wait = _provisionWait;
                    if (wait != null)
                    {
                        if (wait.SkipAnswers > 0)
                        {
                            wait.SkipAnswers--;
                        }
                        else
                        {
                            _provisionWait = null;
                            fail = wait;
                        }
                    }
                }

                _log.Warn($"WIFI_PROVISION error reason={reason} (non-fatal; will retry on the next USB connection)");
                fail?.Tcs.TrySetResult(new ProvisionOutcome(false, reason));
            }
            else if (string.Equals(cmd, "SELECT", StringComparison.OrdinalIgnoreCase))
            {
                // v0.5.0: the dongle refused the mode change (bad_arg/internal/not_ready); the previous selection
                // stays in effect and the UI rolls back. This is not an error for the power path.
                SelectWait? fail = _selectWait;
                _selectWait = null;
                _log.Warn($"SELECT rejected by dongle reason={reason} (selection unchanged)");
                fail?.Tcs.TrySetResult(new SelectOutcome(false, reason));
            }
            else if (string.Equals(cmd, "PAIR", StringComparison.OrdinalIgnoreCase))
            {
                // v0.6.0: @A|PAIR / @A|PAIR|OPEN refused: bad_arg | not_ready | internal; firmware < 0.6.0
                // answers unknown_cmd. The UI maps unknown_cmd to "firmware 0.6.0 required" and everything else to a
                // simple retry message; nothing on the dongle changes.
                PairWait? fail = null;
                lock (_gate)
                {
                    var wait = _pairWait;
                    if (wait != null && wait.Kind is PairRequestKind.Status or PairRequestKind.Open)
                    {
                        _pairWait = null;
                        fail = wait;
                    }
                }

                _log.Warn($"PAIR rejected by dongle reason={reason}");
                fail?.Tcs.TrySetResult(new PairOutcome(false, reason, null));
            }
            else if (string.Equals(cmd, "RESET", StringComparison.OrdinalIgnoreCase))
            {
                // v0.6.0: reset refused/aborted: bad_arg | usb_only (full reset over TCP) | nvs (erase failed,
                // nothing reset, no reboot) | not_ready | internal (e.g. a reset is already in progress) | unknown_cmd
                // (firmware < 0.6.0). The device is unchanged on any of these.
                PairWait? fail = null;
                lock (_gate)
                {
                    var wait = _pairWait;
                    if (wait != null && wait.Kind is PairRequestKind.ResetPairing or PairRequestKind.ResetFull)
                    {
                        _pairWait = null;
                        fail = wait;
                    }
                }

                _log.Warn($"RESET rejected by dongle reason={reason} (nothing was reset)");
                fail?.Tcs.TrySetResult(new PairOutcome(false, reason, null));
            }
            else if (string.Equals(cmd, "OTA", StringComparison.OrdinalIgnoreCase))
            {
                // v0.7.0: firmware 0.5.0–0.6.0 rejects OTA over TCP with @A|ERR|cmd=OTA|reason=usb_only — this
                // is NOT an @A|OTA|… frame (0.7.0 uses @A|OTA|ERR|code=… for OTA-task errors). Feed it to the running
                // session as an OTA ERR so BEGIN/transfer/END fail at once with a clear code instead of timing out.
                Channel<OtaFrame>? frames;
                lock (_otaLock)
                {
                    frames = _otaFrames;
                }

                _log.Warn($"OTA rejected by dongle: cmd=OTA reason={reason} (non-OTA error frame)");
                frames?.Writer.TryWrite(new OtaFrame("ERR", message.Raw, Code: reason));
            }
        }
    }

    private void HandleSelect(ProtocolMessage message)
    {
        // ProtocolParser does not set Status for SELECT (same as PROVISION): the ok token is in the raw line,
        // `@A|SELECT|ok|sel=4`. ERR|cmd=SELECT|reason=… is handled by HandleErr.
        if (!message.Raw.StartsWith("@A|SELECT|ok", StringComparison.Ordinal))
        {
            _log.Warn($"RX unexpected SELECT response: {message.Raw}");
            return;
        }

        var sel = message.GetInt("sel");
        SelectWait? done = null;
        SelectWait? mismatched = null;
        lock (_gate)
        {
            var wait = _selectWait;
            if (wait != null)
            {
                _selectWait = null;
                if (sel == wait.Endpoint)
                {
                    // Reflect the confirmed selection right away, even if STATE has not arrived yet (STATE is
                    // idempotent and follows). pc/pending are NOT touched: SELECT is not a power action.
                    _dongle.Selected = sel;
                    done = wait;
                    _log.Info($"SELECT ok sel={sel}");
                }
                else
                {
                    mismatched = wait;
                    _log.Warn($"SELECT ok with unexpected sel={sel?.ToString() ?? "?"} (requested {wait.Endpoint})");
                }
            }
        }

        if (done != null)
        {
            done.Tcs.TrySetResult(new SelectOutcome(true, null));
        }
        else if (mismatched != null)
        {
            mismatched.Tcs.TrySetResult(new SelectOutcome(false, "sel_mismatch"));
        }
        else
        {
            _log.Info($"SELECT ok sel={sel?.ToString() ?? "?"} ignored (no pending selection)");
        }
    }

    /// <summary>
    /// v0.6.0: direct answers to @A|PAIR / @A|PAIR|OPEN — <c>@A|PAIR|state|commissioned=0|1|fabrics=n|window=0|1|
    /// remaining=s</c> or <c>@A|PAIR|ok|window=1|remaining=s</c>. Parsed tolerantly (unknown/extra fields ignored;
    /// commissioned/fabrics and window/remaining are cross-checked). ERR|cmd=PAIR is handled by HandleErr. There are no
    /// EV events for pairing: only these direct replies.
    /// </summary>
    private void HandlePair(ProtocolMessage message)
    {
        var raw = message.Raw;
        var isState = raw.StartsWith("@A|PAIR|state", StringComparison.OrdinalIgnoreCase);
        var isOk = raw.StartsWith("@A|PAIR|ok", StringComparison.OrdinalIgnoreCase);
        if (!isState && !isOk)
        {
            _log.Warn($"RX unexpected PAIR response: {raw}");
            return;
        }

        var info = new PairingInfo { Supported = true };
        if (isState)
        {
            info.Commissioned = PairingRules.ParseBool(message.Get("commissioned"));
            info.Fabrics = PairingRules.ParseInt(message.Get("fabrics"));
            info.WindowOpen = PairingRules.ParseBool(message.Get("window"));
            info.RemainingSeconds = PairingRules.ParseInt(message.Get("remaining"));
            // Tolerant normalization: commissioned=1 ⇔ fabrics>0; remaining is 0 while the window is closed.
            if (info.Commissioned == null && info.Fabrics is int fabrics)
            {
                info.Commissioned = fabrics > 0;
            }

            if (info.WindowOpen == false)
            {
                info.RemainingSeconds = 0;
            }
        }
        else
        {
            info.WindowOpen = PairingRules.ParseBool(message.Get("window"));
            info.RemainingSeconds = PairingRules.ParseInt(message.Get("remaining"));
        }

        PairWait? done = null;
        var ignored = false;
        lock (_gate)
        {
            var wait = _pairWait;
            if (wait != null && isState && wait.Kind == PairRequestKind.Status)
            {
                _pairWait = null;
                done = wait;
            }
            else if (wait != null && isOk && wait.Kind == PairRequestKind.Open)
            {
                _pairWait = null;
                // v0.7.0 (0.6.0 review N1): a successful PAIR|OPEN also clears the stale lastError shown in status.
                _lastError = null;
                done = wait;
            }
            else
            {
                ignored = true;
            }
        }

        if (done != null)
        {
            if (isState)
            {
                var stateLine = $"commissioned={(info.Commissioned == true ? 1 : 0)} fabrics={info.Fabrics?.ToString(CultureInfo.InvariantCulture) ?? "?"} window={(info.WindowOpen == true ? 1 : 0)} remaining={info.RemainingSeconds?.ToString(CultureInfo.InvariantCulture) ?? "?"}";
                if (!string.Equals(_lastPairStateLog, stateLine, StringComparison.Ordinal))
                {
                    _lastPairStateLog = stateLine;
                    _log.Info($"PAIR state {stateLine}");
                }
                else
                {
                    _log.Debug($"PAIR state {stateLine} (unchanged)");
                }
            }
            else
            {
                _log.Info($"PAIR open ok window={(info.WindowOpen == true ? 1 : 0)} remaining={info.RemainingSeconds?.ToString(CultureInfo.InvariantCulture) ?? "?"}");
            }

            done.Tcs.TrySetResult(new PairOutcome(true, null, info));
        }
        else if (ignored)
        {
            _log.Debug($"PAIR answer ignored (no matching pending request): {raw}");
        }
    }

    /// <summary>
    /// v0.6.0: the direct confirmation <c>@A|RESET|ok|kind=pairing|full|reboot=1</c> sent before the dongle
    /// reboots. A mismatched kind does not complete the pending reset. ERR|cmd=RESET is handled by HandleErr.
    /// </summary>
    private void HandleReset(ProtocolMessage message)
    {
        var raw = message.Raw;
        if (!raw.StartsWith("@A|RESET|ok", StringComparison.OrdinalIgnoreCase))
        {
            _log.Warn($"RX unexpected RESET response: {raw}");
            return;
        }

        var kind = (message.Get("kind") ?? string.Empty).Trim().ToLowerInvariant();
        var reboot = PairingRules.ParseBool(message.Get("reboot"));
        PairWait? done = null;
        PairRequestKind doneKind = PairRequestKind.ResetPairing;
        var mismatch = false;
        lock (_gate)
        {
            var wait = _pairWait;
            if (wait != null && wait.Kind is PairRequestKind.ResetPairing or PairRequestKind.ResetFull)
            {
                var expected = wait.Kind == PairRequestKind.ResetFull ? "full" : "pairing";
                if (kind.Length == 0 || kind == expected)
                {
                    _pairWait = null;
                    done = wait;
                    doneKind = wait.Kind;
                }
                else
                {
                    mismatch = true;
                }
            }
        }

        if (done != null)
        {
            var effectiveKind = kind.Length == 0 ? (doneKind == PairRequestKind.ResetFull ? "full" : "pairing") : kind;
            _log.Info($"RESET ok kind={effectiveKind} reboot={(reboot == true ? 1 : 0)} (the dongle is rebooting; no retry)");
            // After the reboot the 15-minute commissioning window opens automatically; the tray shows the QR right
            // away and re-reads @A|PAIR after the reconnect (expected: commissioned=0, window=1).
            done.Tcs.TrySetResult(new PairOutcome(true, effectiveKind, new PairingInfo
            {
                Supported = true,
                Commissioned = false,
                Fabrics = 0,
                WindowOpen = true,
                RemainingSeconds = PairingRules.WindowSeconds,
            }));
        }
        else if (mismatch)
        {
            _log.Warn($"RESET ok with an unexpected kind={kind}; ignored (another reset kind is pending)");
        }
        else
        {
            _log.Debug($"RESET ok ignored (no pending reset request): {raw}");
        }
    }

    // ------------------------------------------------------------------ periodic tick

    private void Tick()
    {
        string? disconnect = null;
        lock (_gate)
        {
            var now = DateTime.UtcNow;

            // 1. Scheduled-action timer. Runs before the channel check, so the countdown and the launch work
            //    without a dongle (tray-initiated action, or the dongle unplugged during the countdown). For
            //    hibernate/sleep the action is launched here when the delay elapses. For shutdown the OS /t
            //    countdown was already started at scheduling time (shutdown.exe /s /f /t N); here the countdown
            //    ends and the watchdog keeps waiting for OnShutdown for the grace period after /t.
            if (_scheduledAction != null && now >= _scheduledDeadlineUtc)
            {
                var scheduled = _scheduledAction;
                var source = _scheduledSource ?? "timer";
                var endpoint = _scheduledEndpoint;
                var id = _activeActionId;
                var startGeneration = _powerEventGeneration;
                ClearScheduledFieldsLocked();

                if (scheduled == "shutdown")
                {
                    _log.Info($"ACTION shutdown /t countdown elapsed; awaiting system shutdown (watchdog {(WatchdogForAction("shutdown").TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture))}s more)");
                }
                else if (!_powerQueue.Writer.TryWrite(new PowerWorkItem(id, scheduled, source, endpoint, StateOffAlreadySent: true, ShutdownDelaySeconds: 0, ScheduledDeadlineUtc: default, startGeneration)))
                {
                    _log.Error($"ACTION {scheduled} could not be started after the delay (power queue closed)");
                    if (_activeActionId == id)
                    {
                        _actionInProgress = false;
                    }

                    RestorePcOnLocked("schedule_launch_failed");
                }
                else
                {
                    _log.Info($"ACTION delay elapsed action={scheduled} source={source}; starting");
                }
            }

            // 2. Watchdog for an accepted-but-not-completed power action. Runs even while the dongle is
            //    disconnected: the PC is still up, so the factual state must be restored and "busy" cleared.
            if (_pendingPowerAction != null && now >= _pendingPowerDeadlineUtc)
            {
                var expired = _pendingPowerAction;
                var timeout = WatchdogForAction(expired);
                ClearPendingFieldsLocked();
                _lastError = $"power action not completed: {expired}";
                _log.Warn($"POWER_ACTION_NOT_COMPLETED action={expired} timeout={timeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)}s: OS did not suspend/shut down; restoring STATE ON and clearing busy");
                RestorePcOnLocked("watchdog:" + expired);
            }

            if (_channel == null)
            {
                return;
            }

            if (_pendingDisconnect != null)
            {
                disconnect = _pendingDisconnect;
                _pendingDisconnect = null;
            }

            if (disconnect == null && now - _lastRxUtc >= _options.LinkStaleAfter)
            {
                // v0.3.0 (link-loss bug): a device that vanished without a read/write error (USB CDC removal in ROM,
                // or a stalled read) is still detected by silence. No RX for LinkStaleAfter => close + reconnect.
                // This also runs during OTA: after OK the dongle reboots, and the OTA task waits for a reconnect.
                var silentSeconds = (now - _lastRxUtc).TotalSeconds;
                _log.Warn($"DONGLE stale (no RX for {silentSeconds:0.#} s; threshold {_options.LinkStaleAfter.TotalSeconds:0.#} s): treating the link as lost");
                disconnect = $"stale: no RX for {silentSeconds:0.#} s";
            }

            if (!_otaInProgress && disconnect == null)
            {
                if (now - _lastRxUtc >= _options.WatchdogDeadAfter)
                {
                    disconnect = $"watchdog: no data from dongle for {_options.WatchdogDeadAfter.TotalSeconds:0.#} s";
                }
                else if (now - _lastRxUtc >= _options.WatchdogGetAfter && now - _lastGetUtc >= _options.GetMinInterval)
                {
                    if (SendLine(ProtocolOut.Get))
                    {
                        _lastGetUtc = now;
                        _log.Debug("TX GET (watchdog)");
                    }
                    else
                    {
                        disconnect = "watchdog GET write failed";
                    }
                }
            }

            if (!_otaInProgress && disconnect == null && _pcOn && !_actionInProgress && _pendingPowerAction == null && now - _lastHeartbeatUtc >= _options.HeartbeatInterval)
            {
                if (SendLine(ProtocolOut.State(true)))
                {
                    _lastHeartbeatUtc = now;
                    _lastHeartbeatSentUtc = now;
                    _heartbeatEchoPending = true;
                    _log.Debug("TX @A|STATE|ON (heartbeat)");
                }
                else
                {
                    disconnect = "heartbeat write failed";
                }
            }

            // v0.4.0: USB-only Wi‑Fi token provisioning + N17 net=0 re-check. Runs after the handshake,
            // never blocks it, and does not touch the heartbeat/OTA state machine.
            if (!_otaInProgress && disconnect == null && string.Equals(_activeTransport, "usb", StringComparison.OrdinalIgnoreCase))
            {
                if (_provisionPending)
                {
                    TrySendProvisionLocked();
                }

                if (!_provisionSentForConnection && _netRecheckUntilUtc != DateTime.MinValue && _dongle.NetAvailable != true)
                {
                    if (now >= _netRecheckUntilUtc)
                    {
                        _netRecheckUntilUtc = DateTime.MinValue;
                        _nextNetRecheckUtc = DateTime.MinValue;
                        if (!_netUnavailableLogged)
                        {
                            _netUnavailableLogged = true;
                            _log.Warn($"WIFI_NET unavailable: dongle still reports net=0 after {_options.WifiNetRecheckWindow.TotalSeconds:0.#} s; Wi‑Fi on the dongle is not available (USB only; will re-check on the next HELLO/GET)");
                        }
                    }
                    else if (now >= _nextNetRecheckUtc)
                    {
                        if (SendLine(ProtocolOut.Get))
                        {
                            _lastGetUtc = now;
                            _nextNetRecheckUtc = now + _options.WifiNetRecheckInterval;
                            _log.Debug("TX GET (net recheck N17)");
                        }
                    }
                }
            }
        }

        if (disconnect != null)
        {
            HandleDisconnect(disconnect);
        }
    }

    // ------------------------------------------------------------------ sending / config apply

    /// <summary>Sends one protocol line. Caller must hold _gate (lock is reentrant on the same thread).</summary>
    private bool SendLine(string line)
    {
        lock (_gate)
        {
            if (_channel == null)
            {
                return false;
            }

            var bytes = Encoding.ASCII.GetBytes(line + "\n");
            if (!_channel.Write(bytes, 0, bytes.Length))
            {
                if (_pendingDisconnect == null)
                {
                    _pendingDisconnect = "write failed";
                }

                return false;
            }

            return true;
        }
    }

    private bool SendStateLocked(bool on, string reason)
    {
        var ok = SendLine(ProtocolOut.State(on));
        if (ok)
        {
            _log.Info($"STATE_TX {(on ? "ON" : "OFF")} reason={reason}");
            if (on)
            {
                _lastHeartbeatUtc = DateTime.UtcNow;
            }
        }
        else
        {
            _log.Warn($"STATE_TX {(on ? "ON" : "OFF")} reason={reason} failed (not connected or write error)");
        }

        return ok;
    }

    private void EnsureLampsFromDongleLocked()
    {
        var added = new List<int>();
        foreach (var endpoint in _dongle.Lamps)
        {
            var key = endpoint.ToString(CultureInfo.InvariantCulture);
            if (!_config.Lamps.ContainsKey(key))
            {
                _config.Lamps[key] = new LampConfig { Name = string.Empty, Action = ActionMapper.DefaultActionForEndpoint(endpoint) };
                added.Add(endpoint);
            }
        }

        if (added.Count == 0)
        {
            return;
        }

        _config = ConfigNormalizer.Normalize(_config, strict: false).Config;
        try
        {
            _store.Save(_config);
            _log.Info($"CONFIG lamp endpoint(s) added from dongle: {string.Join(",", added)}");
        }
        catch (Exception ex)
        {
            _log.Error($"CONFIG save failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private string EffectiveMacLocked()
    {
        if (!string.IsNullOrEmpty(_config.Wol.Mac))
        {
            return _config.Wol.Mac;
        }

        return GetDetectedMacCached() ?? string.Empty;
    }

    private void SendConfigIfNeededLocked(bool force, string reason)
    {
        if (_channel == null)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var mac = EffectiveMacLocked();
        var hidKey = _config.Hid.Key;
        var wolEnabled = _config.Wol.Enabled;
        var hidEnabled = _config.Hid.Enabled;

        var hidDiffers = _dongle.HidKey != null && _dongle.HidKey != hidKey;
        var wolEnabledDiffers = _dongle.WolEnabled != null && _dongle.WolEnabled != wolEnabled;
        var hidEnabledDiffers = _dongle.HidEnabled != null && _dongle.HidEnabled != hidEnabled;
        // An empty desired MAC cannot clear the dongle's stored MAC (protocol v2 has no "clear" value).
        var macDiffers = mac.Length > 0 && _dongle.Mac != null && _dongle.Mac != mac;
        var allUnknown = _dongle.WolEnabled == null && _dongle.HidEnabled == null && _dongle.HidKey == null && _dongle.Mac == null;
        if (!force && !hidDiffers && !wolEnabledDiffers && !hidEnabledDiffers && !macDiffers && !allUnknown)
        {
            return;
        }

        var fingerprint = $"{mac}|{hidKey}|{wolEnabled}|{hidEnabled}";
        if (!force && fingerprint == _lastConfigFingerprint && now - _lastConfigSentUtc < TimeSpan.FromSeconds(1.5))
        {
            return;
        }

        if (now < _configRetryAfterUtc && fingerprint == _failedConfigFingerprint)
        {
            return;
        }

        if (mac.Length == 0)
        {
            _log.Warn("CONFIG: no WOL MAC configured and auto-detect found no physical Ethernet adapter; WOL_MAC is omitted");
        }

        var line = ProtocolOut.Config(mac, hidKey, wolEnabled, hidEnabled);
        if (SendLine(line))
        {
            _lastConfigFingerprint = fingerprint;
            _lastConfigSentUtc = now;
            _log.Info($"CONFIG_TX {line} reason={reason}{(force ? " force=true" : string.Empty)}");
        }
    }

    // ------------------------------------------------------------------ power actions

    /// <summary>Effective delay before the next action: test/demo override or the configured 0..60 s value.</summary>
    private TimeSpan ActionDelayLocked()
    {
        if (_options.ActionDelayOverride is { } overridden)
        {
            return overridden < TimeSpan.Zero ? TimeSpan.Zero : overridden;
        }

        return TimeSpan.FromSeconds(Math.Clamp(_config.PowerDelaySeconds, AgentConfig.MinPowerDelaySeconds, AgentConfig.MaxPowerDelaySeconds));
    }

    /// <summary>Whole seconds passed to shutdown.exe /t (the override is rounded to whole seconds).</summary>
    private static int ShutdownDelaySeconds(TimeSpan delay) =>
        Math.Clamp((int)Math.Round(delay.TotalSeconds, MidpointRounding.AwayFromZero), AgentConfig.MinPowerDelaySeconds, AgentConfig.MaxPowerDelaySeconds);

    private static string SecondsText(TimeSpan delay) => delay.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture);

    /// <summary>v0.3.3: true while the tray's flash wizard holds the lock (caller holds _gate).</summary>
    private bool FlashBusyActiveLocked() => _flashBusy && DateTime.UtcNow < _flashBusyUntilUtc;

    private PipeResponse? EnqueuePowerAction(string action, string source, int? endpoint)
    {
        lock (_gate)
        {
            if (_otaInProgress)
            {
                // A firmware update owns the link (stop-and-wait OTA frames); no power action may be started
                // during it (v0.3.0).
                _log.Warn($"ACTION ignored: {action} source={source} — firmware update (OTA) is in progress");
                return PipeResponse.Fail(PipeProtocol.ErrBusy);
            }

            if (FlashBusyActiveLocked())
            {
                // v0.3.3: the tray's "Flash a new board" wizard owns the board's ROM port. A power
                // action would hibernate/shut down the PC (or the board's power) right in the middle of a flash.
                _log.Warn($"ACTION ignored: {action} source={source} — board firmware is being flashed (flash lock)");
                return PipeResponse.Fail(PipeProtocol.ErrBusy, "flash_in_progress");
            }

            if (_scheduledAction != null)
            {
                var remaining = Math.Max(0, (int)Math.Ceiling((_scheduledDeadlineUtc - DateTime.UtcNow).TotalSeconds));
                _log.Warn($"ACTION ignored: {action} source={source} — '{_scheduledAction}' is already scheduled in {remaining} s; cancel it first");
                return PipeResponse.Fail(PipeProtocol.ErrBusy);
            }

            if (_actionInProgress)
            {
                _log.Warn($"ACTION ignored: {action} source={source} — another action is already in progress");
                return PipeResponse.Fail(PipeProtocol.ErrBusy);
            }

            if (_pendingPowerAction != null)
            {
                _log.Warn($"ACTION ignored: {action} source={source} — previous action '{_pendingPowerAction}' is still pending OS confirmation");
                return PipeResponse.Fail(PipeProtocol.ErrBusy);
            }

            if (!_pcOn)
            {
                _log.Warn($"ACTION ignored: {action} source={source} — PC is already off/suspending");
                return PipeResponse.Fail(PipeProtocol.ErrBusy);
            }

            var now = DateTime.UtcNow;
            var delay = ActionDelayLocked();
            var id = ++_actionSerial;
            _offAcknowledged = false;
            _lastAction = action;
            _lastActionUtc = now;

            if (delay <= TimeSpan.Zero)
            {
                // No countdown: STATE OFF and launch immediately, exactly as in v0.1.2.
                _actionInProgress = true;
                _activeActionId = id;
                if (!_powerQueue.Writer.TryWrite(new PowerWorkItem(id, action, source, endpoint, StateOffAlreadySent: false, ShutdownDelaySeconds: 0, ScheduledDeadlineUtc: default, _powerEventGeneration)))
                {
                    _actionInProgress = false;
                    _activeActionId = 0;
                    return PipeResponse.Fail(PipeProtocol.ErrInternal);
                }

                return null;
            }

            // Countdown. STATE OFF is sent immediately so Yandex does not keep showing "on" while the action is
            // pending; _pcOn=false suppresses heartbeats. No state transition happens at the end for the dongle:
            // it already knows the PC is off and does not repeat MAIN_OFF.
            _actionInProgress = true;
            _activeActionId = id;
            _scheduledAction = action;
            _scheduledSource = source;
            _scheduledEndpoint = endpoint;
            _scheduledAtUtc = now;
            _scheduledDeadlineUtc = now + delay;
            _pcOn = false;

            var sentOff = false;
            if (_channel != null)
            {
                sentOff = SendStateLocked(false, "power_action_scheduled:" + action);
            }

            _log.Info($"ACTION scheduled action={action} source={source}{(endpoint.HasValue ? $" endpoint={endpoint.Value}" : string.Empty)} delay={SecondsText(delay)}s executeAt={_scheduledDeadlineUtc:O}");
            if (!sentOff)
            {
                _log.Warn($"STATE OFF was not sent when scheduling action={action} (dongle not connected or write failed)");
            }

            if (action == "shutdown")
            {
                // shutdown.exe has its own countdown: launch it now with /s /f /t N. The OS performs the delay
                // (there is no second wait in the agent); the agent mirrors it so the tray can show the countdown
                // and cancel with shutdown.exe /a. The watchdog covers the grace period after /t expires.
                var shutdownDelay = ShutdownDelaySeconds(delay);
                if (!_powerQueue.Writer.TryWrite(new PowerWorkItem(id, action, source, endpoint, StateOffAlreadySent: true, ShutdownDelaySeconds: shutdownDelay, ScheduledDeadlineUtc: _scheduledDeadlineUtc, _powerEventGeneration)))
                {
                    _log.Error($"ACTION {action} could not be scheduled (power queue closed)");
                    ClearScheduledFieldsLocked();
                    _actionInProgress = false;
                    RestorePcOnLocked("schedule_launch_failed");
                    return PipeResponse.Fail(PipeProtocol.ErrInternal);
                }
            }
            // hibernate/sleep: Tick() enqueues the work item when the delay elapses.

            return null;
        }
    }

    /// <summary>Watchdog timeout for an action that was accepted by the OS but not yet confirmed.</summary>
    private TimeSpan WatchdogForAction(string action) => action switch
    {
        "hibernate" => _options.ActionWatchdogHibernate,
        "sleep" => _options.ActionWatchdogSleep,
        "shutdown" => _options.ActionWatchdogShutdown,
        _ => TimeSpan.Zero,
    };

    private async Task PowerWorkerAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var item in _powerQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await ExecutePowerActionAsync(item, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    lock (_gate)
                    {
                        _actionInProgress = false;
                    }

                    break;
                }
                catch (Exception ex)
                {
                    _log.Error($"ACTION worker error: {ex.GetType().Name}: {ex.Message}");
                    RestorePcOn("worker_error");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    }

    private async Task ExecutePowerActionAsync(PowerWorkItem item, CancellationToken ct)
    {
        var action = item.Action;
        var simulated = _options.PowerActions.IsSimulated;
        var watchdog = WatchdogForAction(action);
        lock (_gate)
        {
            if (_activeActionId != item.Id)
            {
                _log.Info($"ACTION {action} superseded before start (action id {item.Id} is no longer active); not executed");
                return;
            }

            if (_powerEventGeneration != item.StartGeneration)
            {
                _log.Info($"ACTION {action} cancelled before start (power event during delay); not executed");
                if (_activeActionId == item.Id)
                {
                    _actionInProgress = false;
                    _activeActionId = 0;
                }

                return;
            }

            // Protocol: STATE|OFF is sent before the power action is executed.
            // A scheduled action already sent STATE OFF when it was scheduled; never send it twice.
            var sentOff = item.StateOffAlreadySent;
            if (!sentOff && _channel != null)
            {
                sentOff = SendStateLocked(false, "power_action:" + action);
            }

            _lastAction = action;
            _lastActionUtc = DateTime.UtcNow;
            _log.Info($"ACTION begin action={action} source={item.Source}{(item.Endpoint.HasValue ? $" endpoint={item.Endpoint.Value}" : string.Empty)} simulated={simulated}");
            _pcOn = false;

            // Arm the watchdog BEFORE launching. "Initiated ok" only means the request was accepted, and the
            // launching call itself can block: in the real 0.1.2 test shutdown.exe /h returned only AFTER Resume.
            // Suspend/Resume/OnShutdown cancel this pending state, and the generation check below guarantees that
            // a completion arriving after a power event never re-arms the watchdog.
            _pendingPowerAction = action;
            _pendingActionId = item.Id;
            _pendingPowerDeadlineUtc = action == "shutdown" && item.ShutdownDelaySeconds > 0
                ? item.ScheduledDeadlineUtc + watchdog
                : DateTime.UtcNow + watchdog;

            if (!sentOff)
            {
                _log.Warn($"STATE OFF was not sent before action={action} (dongle not connected or write failed)");
            }
        }

        var startGeneration = item.StartGeneration;
        PowerActionResult result;
        try
        {
            await Task.Delay(_options.ActionStateOffSettle, ct).ConfigureAwait(false);

            if (action == "shutdown")
            {
                // Serialize the shutdown launch with shutdown.exe /a: a cancel must not run /a before /t N has
                // been registered, and once /a succeeded the delayed launch must not start afterwards.
                await _shutdownLaunchLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    lock (_gate)
                    {
                        if (_activeActionId != item.Id || _powerEventGeneration != startGeneration)
                        {
                            _log.Info($"ACTION shutdown cancelled before launch (action id {item.Id} is no longer active); not executed");
                            if (_activeActionId == item.Id)
                            {
                                _actionInProgress = false;
                            }

                            return;
                        }
                    }

                    result = await ExecutePowerCallAsync(action, item.ShutdownDelaySeconds, ct).ConfigureAwait(false);
                }
                finally
                {
                    _shutdownLaunchLock.Release();
                }
            }
            else
            {
                lock (_gate)
                {
                    if (_activeActionId != item.Id || _powerEventGeneration != startGeneration)
                    {
                        _log.Info($"ACTION {action} cancelled before launch (action id {item.Id} is no longer active); not executed");
                        if (_activeActionId == item.Id)
                        {
                            _actionInProgress = false;
                        }

                        return;
                    }
                }

                result = await ExecutePowerCallAsync(action, 0, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                if (_activeActionId == item.Id)
                {
                    _actionInProgress = false;
                    if (_pendingActionId == item.Id)
                    {
                        ClearPendingFieldsLocked();
                    }
                }
            }

            throw;
        }

        bool pcOnNow;
        bool pendingStillOurs;
        bool eventsDuringCall;
        lock (_gate)
        {
            if (_activeActionId != item.Id)
            {
                _log.Info($"ACTION {action} completion ignored: action id {item.Id} is no longer active (current {_activeActionId}); pcOn={_pcOn}, pending={_pendingPowerAction ?? "-"}");
                return;
            }

            _actionInProgress = false;
            pcOnNow = _pcOn;
            pendingStillOurs = _pendingPowerAction == action && _pendingActionId == item.Id;
            eventsDuringCall = _powerEventGeneration != startGeneration;
        }

        if (!result.Success)
        {
            _log.Error($"ACTION {action} FAILED: {result.Detail}");
            if (eventsDuringCall)
            {
                // A power event already resolved the state (e.g. Resume restored ON); do not touch it or send a
                // duplicate STATE ON just because the late call reported a failure.
                return;
            }

            if (pendingStillOurs || !pcOnNow)
            {
                RestorePcOn($"action_failed:{action}");
            }

            return;
        }

        if (eventsDuringCall)
        {
            // Resume/Suspend/OnShutdown happened while the launching call was still running (or before it could
            // start): the power event already resolved the state. Never re-arm the watchdog here and never repeat
            // STATE ON — this was the false POWER_ACTION_NOT_COMPLETED and ~20 s heartbeat gap in 0.1.2.
            if (pendingStillOurs)
            {
                lock (_gate)
                {
                    if (_pendingActionId == item.Id)
                    {
                        ClearPendingFieldsLocked();
                    }
                }
            }

            _log.Info($"ACTION {action} completed after power events (generation {startGeneration}->{_powerEventGeneration}); pcOn={pcOnNow}; watchdog not armed");
            return;
        }

        if (action == "sleep")
        {
            if (pendingStillOurs)
            {
                lock (_gate)
                {
                    if (_pendingActionId == item.Id)
                    {
                        ClearPendingFieldsLocked();
                    }
                }
            }

            if (pcOnNow)
            {
                // The watchdog or Resume already restored the state while the call was blocked: do not send a
                // duplicate STATE ON or re-arm anything.
                _log.Info($"ACTION sleep call returned ({result.Detail}); already restored (resume/watchdog)");
            }
            else
            {
                _log.Info($"ACTION sleep call returned ({result.Detail}); no suspend/resume event; restoring STATE ON");
                RestorePcOn("sleep_resumed");
            }

            return;
        }

        if (action is "hibernate" or "shutdown")
        {
            if (pendingStillOurs)
            {
                DateTime deadline;
                lock (_gate)
                {
                    deadline = _pendingPowerDeadlineUtc;
                }

                var remaining = deadline - DateTime.UtcNow;
                if (remaining < TimeSpan.Zero)
                {
                    remaining = TimeSpan.Zero;
                }

                // "Accepted" is not "done": the OS may still fail to shut down / hibernate (e.g. a process or
                // service vetoes it). The watchdog was armed before launch; Suspend/Resume/OnShutdown confirm or
                // cancel it. For shutdown with /t N it covers the grace period after the OS countdown expires.
                _log.Info($"ACTION {action} initiated ok ({result.Detail}); STATE OFF stands; awaiting {(action == "shutdown" ? "system shutdown" : "resume or suspend")}; watchdog {SecondsText(remaining)}s");
            }
            else
            {
                _log.Info($"ACTION {action} completed; pending already cleared (pcOn={pcOnNow}); not re-arming watchdog");
            }

            return;
        }

        _log.Warn($"ACTION unsupported '{action}'");
        RestorePcOn("unsupported_action");
    }

    /// <summary>Runs one fake/real power action; exceptions become a failed result, cancellation propagates.</summary>
    private async Task<PowerActionResult> ExecutePowerCallAsync(string action, int delaySeconds, CancellationToken ct)
    {
        try
        {
            return await _options.PowerActions.ExecuteAsync(action, delaySeconds, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PowerActionResult(false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void RestorePcOn(string reason)
    {
        lock (_gate)
        {
            RestorePcOnLocked(reason);
        }
    }

    /// <summary>Restores the factual state (PC on, STATE ON, busy cleared). Caller must hold _gate.</summary>
    private void RestorePcOnLocked(string reason)
    {
        _offAcknowledged = false;
        if (_scheduledAction != null)
        {
            var scheduled = _scheduledAction;
            _log.Info($"ACTION scheduled action={scheduled} cleared reason={reason}");
            ClearScheduledFieldsLocked();
        }

        _pcOn = true;
        _actionInProgress = false;
        ClearPendingFieldsLocked();
        var sent = _channel != null && SendStateLocked(true, reason);
        _lastHeartbeatUtc = DateTime.UtcNow;
        _log.Info($"ACTION state restored to ON reason={reason} sent={sent}");
    }

    // ------------------------------------------------------------------ pipe API

    private async Task<PipeResponse> HandlePipeRequestAsync(PipeRequest request)
    {
        switch ((request.Cmd ?? string.Empty).Trim().ToLowerInvariant())
        {
            case PipeProtocol.CmdPing:
                return new PipeResponse { Ok = true, Version = _options.AgentVersion };
            case PipeProtocol.CmdStatus:
                return new PipeResponse { Ok = true, Version = _options.AgentVersion, Status = GetStatus() };
            case PipeProtocol.CmdGetConfig:
                // v0.4.0: the Wi‑Fi token is never returned over the pipe (only status.Wifi.TokenConfigured).
                return new PipeResponse { Ok = true, Version = _options.AgentVersion, Config = GetConfigForPipe() };
            case PipeProtocol.CmdSetConfig:
                return await SetConfigFromPipeAsync(request.Config).ConfigureAwait(false);
            case PipeProtocol.CmdTestWol:
                return await TestWolAsync().ConfigureAwait(false);
            case "runaction":
            {
                // PipeProtocol.CmdRunAction is "runAction"; the switch key is normalized to lower case.
                var actionResponse = RunActionFromPipe(request.Action);
                if (actionResponse.Ok)
                {
                    _lastError = null; // v0.6.0 (nit N1): a newly accepted action clears the stale lastError
                }

                return actionResponse;
            }
            case "cancelaction":
                // PipeProtocol.CmdCancelAction is "cancelAction".
                return await CancelScheduledActionFromPipeAsync().ConfigureAwait(false);
            case "getsystemstatus":
                // PipeProtocol.CmdGetSystemStatus: read-only snapshot of Windows power settings (v0.2.0).
                // v0.2.1 (review 0.2.0 M3): ReadSystemStatusSafe caches the snapshot for a few seconds and
                // serializes reads, so rapid refreshes / several clients do not start a PowerShell+CIM storm.
                return new PipeResponse { Ok = true, Version = _options.AgentVersion, System = ReadSystemStatusSafe() };
            case "applysystemsetting":
                // PipeProtocol.CmdApplySystemSetting: allowlisted system setting, applied by the service only.
                return await ApplySystemSettingFromPipeAsync(request).ConfigureAwait(false);
            case "otastart":
                // PipeProtocol.CmdOtaStart: validates a local app-only image and starts the OTA session (v0.3.0).
                return StartOtaFromPipeAsync(request);
            case "otaabort":
                // PipeProtocol.CmdOtaAbort: asks the running OTA task to ABORT and keep the current slot.
                return AbortOtaFromPipe();
            case "getotastatus":
                // PipeProtocol.CmdGetOtaStatus: current OTA session state/progress (polled by the tray).
                return new PipeResponse { Ok = true, Version = _options.AgentVersion, Ota = GetOtaStatus() };
            case "flashbusy":
                // PipeProtocol.CmdFlashBusy (v0.3.3): the tray's "Flash a new board" wizard holds/releases the
                // flash lock; while held the service refuses power actions and OTA starts.
                return SetFlashBusyFromPipe(request);
            case "wifirebind":
                // v0.4.0: rotate the Wi‑Fi access token and re-provision the dongle over USB (Q6).
                return await WifiRebindFromPipeAsync().ConfigureAwait(false);
            case "wifiscan":
                // v0.4.0: UDP discovery for the "Find now" button (untrusted hints; no token).
                return await WifiScanFromPipeAsync(request).ConfigureAwait(false);
            case "selectmode":
                // PipeProtocol.CmdSelectMode (v0.5.0): select the dongle's shutdown mode (4/5/6) via @A|SELECT.
                return await SelectModeFromPipeAsync(request).ConfigureAwait(false);
            case "pairstatus":
                // PipeProtocol.CmdPairStatus (v0.6.0): pairing state via @A|PAIR.
                return await PairStatusFromPipeAsync().ConfigureAwait(false);
            case "pairopen":
                // PipeProtocol.CmdPairOpen (v0.6.0): open the commissioning window via @A|PAIR|OPEN.
                return await PairOpenFromPipeAsync().ConfigureAwait(false);
            case "resetdevice":
                // PipeProtocol.CmdResetDevice (v0.6.0): @A|RESET|PAIRING (settings/token kept) or @A|RESET|FULL
                // (USB only; like a new board). The dongle confirms before rebooting; no retry.
                return await ResetFromPipeAsync(request).ConfigureAwait(false);
            default:
                // Extension point: future commands (getSystemStatus, applySystemSetting, ...) are added here.
                return PipeResponse.Fail(PipeProtocol.ErrUnknownCmd, request.Cmd);
        }
    }

    private async Task<PipeResponse> SetConfigFromPipeAsync(AgentConfig? incoming)
    {
        if (incoming == null)
        {
            return PipeResponse.Fail(PipeProtocol.ErrInvalidConfig, "missing config");
        }

        var normalized = ConfigNormalizer.Normalize(incoming, strict: true);
        if (normalized.Errors.Count > 0)
        {
            return PipeResponse.Fail(PipeProtocol.ErrInvalidConfig, string.Join(",", normalized.Errors));
        }

        await _configApplyLock.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                var updated = normalized.Config;
                // v0.4.0: the access token is managed by the agent only (generated at start, rotated by wifiRebind).
                // setconfig never changes it — whatever the tray/caller submitted is ignored.
                updated.Wifi.Token = _config.Wifi.Token;
                // The tray may have loaded the config before the dongle reported a new endpoint. Preserve endpoints
                // that exist in the current config but are absent from the submitted copy (under the same _gate as
                // EnsureLampsFromDongleLocked, so the save and the in-memory state can never diverge).
                foreach (var pair in _config.Lamps)
                {
                    if (!updated.Lamps.ContainsKey(pair.Key))
                    {
                        updated.Lamps[pair.Key] = new LampConfig { Name = pair.Value.Name, Action = pair.Value.Action };
                    }
                }

                try
                {
                    _store.Save(updated);
                }
                catch (Exception ex)
                {
                    _log.Error($"CONFIG save failed: {ex.GetType().Name}: {ex.Message}");
                    _lastError = $"config save failed: {ex.Message}";
                    return PipeResponse.Fail(PipeProtocol.ErrInternal, "save_failed");
                }

                _config = updated;
                _log.Info($"CONFIG saved language={updated.Language} mac={updated.Wol.Mac} wol_enabled={updated.Wol.Enabled} hid={updated.Hid.Key} hid_enabled={updated.Hid.Enabled} port={updated.Port.Mode}:{updated.Port.Name} wifi={(updated.Wifi.Enabled ? "true" : "false")}:{(string.IsNullOrEmpty(updated.Wifi.Host) ? "auto" : updated.Wifi.Host)}:{updated.Wifi.Port} lamps={string.Join(",", updated.Lamps.OrderBy(p => int.TryParse(p.Key, out var n) ? n : int.MaxValue).Select(p => $"{p.Key}:{p.Value.Action}"))}");
                SendConfigIfNeededLocked(force: false, reason: "config_changed");
                _lastError = null; // v0.6.0 (nit N1)
                return new PipeResponse { Ok = true, Version = _options.AgentVersion, Config = GetConfigForPipe() };
            }
        }
        finally
        {
            _configApplyLock.Release();
        }
    }

    /// <summary>v0.5.0: selects the dongle's shutdown mode (4 = hibernate, 5 = sleep, 6 = shutdown) with
    /// <c>@A|SELECT|sel=N</c> over the current link (USB or Wi‑Fi). This is NOT a power action: it only changes the
    /// stored selection; pc/pending are untouched and no MAIN_OFF/PC_ACTION is produced. Waits outside _gate up to
    /// <see cref="AgentOptions.SelectTimeout"/> for <c>STATE|…|sel=N</c> or <c>SELECT|ok|sel=N</c> (either order);
    /// <c>ERR|cmd=SELECT|reason=…</c>, link loss/reconnect, a foreign/mismatched answer or a timeout returns
    /// <c>select_failed</c> (the previous selection stays). Dev console and read-only mode never change the
    /// selection (<c>read_only</c>); no connection → <c>not_connected</c>; OTA/flash lock/another SELECT → <c>busy</c>.</summary>
    private async Task<PipeResponse> SelectModeFromPipeAsync(PipeRequest request)
    {
        var endpoint = request.Endpoint ?? 0;
        if (endpoint is not (4 or 5 or 6))
        {
            _log.Warn($"SELECT rejected: endpoint {endpoint} is not a shutdown mode (4/5/6)");
            return PipeResponse.Fail(PipeProtocol.ErrInvalidConfig, "invalid_mode");
        }

        if (_options.DevMode || _options.SystemSettings.IsReadOnly)
        {
            _log.Warn($"SELECT refused: sel={endpoint} — dev console / read-only mode never changes the dongle selection");
            return new PipeResponse { Ok = false, Error = PipeProtocol.ErrReadOnly, Detail = "dev_mode" };
        }

        SelectWait wait;
        TaskCompletionSource<SelectOutcome> tcs;
        lock (_gate)
        {
            if (_channel == null || !_dongle.HasHello)
            {
                _log.Info($"SELECT refused: sel={endpoint} — dongle is not connected");
                return PipeResponse.Fail(PipeProtocol.ErrNotConnected, "not_connected");
            }

            if (_otaInProgress)
            {
                _log.Info($"SELECT refused: sel={endpoint} — firmware update (OTA) is in progress");
                return PipeResponse.Fail(PipeProtocol.ErrBusy, "ota_in_progress");
            }

            if (FlashBusyActiveLocked())
            {
                _log.Info($"SELECT refused: sel={endpoint} — board firmware is being flashed (flash lock)");
                return PipeResponse.Fail(PipeProtocol.ErrBusy, "flash_in_progress");
            }

            if (_selectWait != null)
            {
                _log.Info("SELECT refused: another selection is already in progress");
                return PipeResponse.Fail(PipeProtocol.ErrBusy, "select_in_progress");
            }

            tcs = new TaskCompletionSource<SelectOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            wait = new SelectWait(tcs, endpoint);
            // Send under _gate and install the wait before releasing it: a fast STATE/SELECT|ok cannot slip in
            // between the write and _selectWait being set (the RX loop needs _gate to process the answer).
            if (!SendLine(ProtocolOut.Select(endpoint)))
            {
                _log.Warn($"SELECT_TX sel={endpoint} failed: write error");
                return PipeResponse.Fail(PipeProtocol.ErrSelectFailed, "write_failed");
            }

            _selectWait = wait;
            _log.Info($"SELECT_TX sel={endpoint}");
        }

        SelectOutcome outcome;
        try
        {
            // Wait outside _gate: the RX loop and Tick keep running; they complete the TCS via HandleState /
            // HandleSelect / HandleErr / HandleDisconnect / the accept path. Never longer than SelectTimeout.
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(_options.SelectTimeout)).ConfigureAwait(false);
            outcome = completed == tcs.Task ? await tcs.Task.ConfigureAwait(false) : new SelectOutcome(false, "timeout");
        }
        catch (Exception ex)
        {
            _log.Warn($"SELECT wait error: {ex.GetType().Name}");
            outcome = new SelectOutcome(false, "wait_error");
        }

        lock (_gate)
        {
            if (ReferenceEquals(_selectWait, wait))
            {
                _selectWait = null;
            }
        }

        if (outcome.Ok)
        {
            _log.Info($"SELECT_TX sel={endpoint} ok");
            _lastError = null; // v0.6.0 (nit N1): a successful operation clears the stale lastError shown in status
            return new PipeResponse { Ok = true, Version = _options.AgentVersion, Detail = "ok" };
        }

        _log.Warn($"SELECT_TX sel={endpoint} failed reason={outcome.Reason ?? "-"} (selection unchanged)");
        _lastError = $"select failed: sel={endpoint}: {outcome.Reason}";
        return PipeResponse.Fail(PipeProtocol.ErrSelectFailed, outcome.Reason ?? "failed");
    }

    /// <summary>
    /// v0.6.0: sends a PAIR/RESET line over the active link (USB or AUTH-TCP) and waits (outside _gate, up
    /// to PairTimeout for PAIR / ResetTimeout for RESET) for the direct answer. Checks: connected (not_connected),
    /// OTA/flash lock/another pairing/config request (busy), full reset only over USB (reset_failed/usb_only).
    /// A non-ok outcome is pair_failed (status/open) or reset_failed (reset) with the dongle's reason as Detail.
    /// </summary>
    private async Task<PipeResponse> SendPairCommandAsync(PairRequestKind kind, string line, string label)
    {
        var isReset = kind is PairRequestKind.ResetPairing or PairRequestKind.ResetFull;
        var errorCode = isReset ? PipeProtocol.ErrResetFailed : PipeProtocol.ErrPairFailed;
        PairWait wait;
        TaskCompletionSource<PairOutcome> tcs;
        lock (_gate)
        {
            if (_channel == null || !_dongle.HasHello)
            {
                _log.Info($"{label} refused: dongle is not connected");
                return PipeResponse.Fail(PipeProtocol.ErrNotConnected, "not_connected");
            }

            if (_otaInProgress)
            {
                _log.Info($"{label} refused: firmware update (OTA) is in progress");
                return PipeResponse.Fail(PipeProtocol.ErrBusy, "ota_in_progress");
            }

            if (FlashBusyActiveLocked())
            {
                _log.Info($"{label} refused: board firmware is being flashed (flash lock)");
                return PipeResponse.Fail(PipeProtocol.ErrBusy, "flash_in_progress");
            }

            if (kind == PairRequestKind.ResetFull && !PairingRules.CanResetFull(_activeTransport))
            {
                // FULL wipes the Wi-Fi access token/settings: USB only. The dongle enforces the same rule over TCP
                // (ERR|cmd=RESET|reason=usb_only); we refuse early so the user sees the simple "connect over USB" text.
                _log.Info($"RESET FULL refused: full reset is USB-only (transport={_activeTransport ?? "?"})");
                return PipeResponse.Fail(PipeProtocol.ErrResetFailed, "usb_only");
            }

            if (_pairWait != null)
            {
                _log.Info($"{label} refused: another pairing request is already in progress");
                return PipeResponse.Fail(PipeProtocol.ErrBusy, "pair_in_progress");
            }

            if (isReset && (_selectWait != null || _provisionWait != null || _rebindInProgress))
            {
                _log.Info($"{label} refused: another configuration request is in progress");
                return PipeResponse.Fail(PipeProtocol.ErrBusy, "busy");
            }

            tcs = new TaskCompletionSource<PairOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            wait = new PairWait(tcs, kind);
            // Send under _gate and install the wait before releasing it: a fast direct answer cannot slip in between
            // the write and _pairWait being set (the RX loop needs _gate to process the answer).
            if (!SendLine(line))
            {
                _log.Warn($"{label} TX failed: write error");
                return PipeResponse.Fail(errorCode, "write_failed");
            }

            _pairWait = wait;
            _log.Info($"{label} TX");
        }

        PairOutcome outcome;
        try
        {
            var timeout = isReset ? _options.ResetTimeout : _options.PairTimeout;
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeout)).ConfigureAwait(false);
            outcome = completed == tcs.Task ? await tcs.Task.ConfigureAwait(false) : new PairOutcome(false, "timeout", null);
        }
        catch (Exception ex)
        {
            _log.Warn($"{label} wait error: {ex.GetType().Name}");
            outcome = new PairOutcome(false, "wait_error", null);
        }

        lock (_gate)
        {
            if (ReferenceEquals(_pairWait, wait))
            {
                _pairWait = null;
            }
        }

        if (outcome.Ok)
        {
            _log.Info($"{label} ok");
            return new PipeResponse { Ok = true, Version = _options.AgentVersion, Detail = outcome.Reason ?? "ok", Pairing = outcome.Info };
        }

        _log.Warn($"{label} failed reason={outcome.Reason ?? "-"}");
        return PipeResponse.Fail(errorCode, outcome.Reason ?? "failed");
    }

    /// <summary>
    /// v0.6.0: returns the pairing state from @A|PAIR. Firmware older than 0.6.0 answers
    /// ERR|cmd=PAIR|reason=unknown_cmd → Ok=true with Pairing { Supported=false, Reason=unknown_cmd } (the tab shows
    /// "firmware 0.6.0 required" and the rest of the agent keeps working).
    /// </summary>
    private async Task<PipeResponse> PairStatusFromPipeAsync()
    {
        var response = await SendPairCommandAsync(PairRequestKind.Status, ProtocolOut.PairGet, "PAIR").ConfigureAwait(false);
        if (!response.Ok && response.Error == PipeProtocol.ErrPairFailed && response.Detail == "unknown_cmd")
        {
            _lastPairStateLog = null;
            return new PipeResponse
            {
                Ok = true,
                Version = _options.AgentVersion,
                Detail = "unsupported",
                Pairing = new PairingInfo { Supported = false, Reason = "unknown_cmd" },
            };
        }

        return response;
    }

    /// <summary>v0.6.0: opens the 15-minute commissioning window via @A|PAIR|OPEN (idempotent on the dongle).</summary>
    private Task<PipeResponse> PairOpenFromPipeAsync() =>
        SendPairCommandAsync(PairRequestKind.Open, ProtocolOut.PairOpen, "PAIR OPEN");

    /// <summary>
    /// v0.6.0: "pairing" → @A|RESET|PAIRING (Matter reset; alice_agent/settings/wifi_token kept; re-add in
    /// Yandex); "full" → @A|RESET|FULL (Matter + alice_agent + wifi_token + settings; USB only; like a new board).
    /// The dongle confirms (RESET|ok|kind=…|reboot=1) BEFORE rebooting and the engine does NOT retry: the tray waits
    /// for the reconnect, re-reads @A|PAIR (window=1, commissioned=0) and shows the QR. Only "pairing"/"full" are
    /// accepted (anything else → reset_failed/bad_arg).
    /// </summary>
    private async Task<PipeResponse> ResetFromPipeAsync(PipeRequest request)
    {
        var kind = (request.ResetKind ?? string.Empty).Trim().ToLowerInvariant();
        if (kind is not ("pairing" or "full"))
        {
            _log.Warn($"RESET rejected: unknown kind '{request.ResetKind}' (expected pairing|full)");
            return PipeResponse.Fail(PipeProtocol.ErrResetFailed, "bad_arg");
        }

        var response = await SendPairCommandAsync(
            kind == "full" ? PairRequestKind.ResetFull : PairRequestKind.ResetPairing,
            kind == "full" ? ProtocolOut.ResetFull : ProtocolOut.ResetPairing,
            $"RESET {kind.ToUpperInvariant()}").ConfigureAwait(false);
        if (response.Ok)
        {
            _lastError = null; // v0.6.0 (nit N1)
        }

        return response;
    }

    /// <summary>v0.4.0 (Q6) / v0.4.1 (review 0.4.0 N3): rotate the Wi‑Fi access token and re-provision the dongle over
    /// the current USB connection. Requires an active USB link reporting net=1. The new token is kept in memory
    /// only until the dongle confirms <c>PROVISION|ok|…|token=1</c> (waited for here, outside _gate, up to
    /// <see cref="AgentOptions.WifiRebindTimeout"/>); only then is it saved and ok is returned. On ERR, timeout or a
    /// closed USB link the old token is restored (memory and file) and <c>provision_failed</c> is returned; the old
    /// token is re-provisioned on the still-open link / next USB connection so dongle and config agree again.</summary>
    private async Task<PipeResponse> WifiRebindFromPipeAsync()
    {
        ProvisionWait wait;
        TaskCompletionSource<ProvisionOutcome> tcs;
        string previous;
        lock (_gate)
        {
            if (!string.Equals(_activeTransport, "usb", StringComparison.OrdinalIgnoreCase) || _channel == null)
            {
                _log.Info("WIFI_REBIND refused: an active USB dongle connection is required");
                return PipeResponse.Fail(PipeProtocol.ErrUsbRequired, "usb_required");
            }

            if (_dongle.NetAvailable != true)
            {
                _log.Info("WIFI_REBIND refused: dongle reports net=0 (Wi‑Fi unavailable on the dongle)");
                return PipeResponse.Fail(PipeProtocol.ErrUsbRequired, "net_not_ready");
            }

            if (_rebindInProgress || _provisionWait != null)
            {
                _log.Info("WIFI_REBIND refused: another re-bind is already in progress");
                return PipeResponse.Fail(PipeProtocol.ErrBusy, "rebind_in_progress");
            }

            previous = _config.Wifi.Token;
            // A PROVISION sent earlier on this connection (initial binding) may still be unanswered: its ok/err must
            // not be mistaken for the confirmation of the new token.
            var skipAnswers = _provisionInFlight ? 1 : 0;
            tcs = new TaskCompletionSource<ProvisionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            wait = new ProvisionWait(tcs, skipAnswers);
            _provisionWait = wait;
            _rebindInProgress = true;
            // Rotate in memory only: the file keeps the previous token until the dongle confirms. A failed rebind is a
            // pure rollback (the file was never changed).
            _config.Wifi.Token = WifiAuth.NewTokenHex();
            _provisionSentForConnection = false;
            _provisionPending = true;
            _log.Info("WIFI_TOKEN rotated (new token not yet saved; value redacted); waiting for PROVISION|ok over USB");
        }

        ProvisionOutcome outcome;
        try
        {
            // Wait outside _gate: the RX loop and Tick keep running; they complete the TCS via HandleProvision /
            // HandleErr / HandleDisconnect. Never longer than WifiRebindTimeout (2–3 s in production).
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(_options.WifiRebindTimeout)).ConfigureAwait(false);
            outcome = completed == tcs.Task ? await tcs.Task.ConfigureAwait(false) : new ProvisionOutcome(false, "timeout");
        }
        catch (Exception ex)
        {
            _log.Warn($"WIFI_REBIND wait error: {ex.GetType().Name}");
            outcome = new ProvisionOutcome(false, "wait_error");
        }

        lock (_gate)
        {
            _rebindInProgress = false;
            if (ReferenceEquals(_provisionWait, wait))
            {
                _provisionWait = null;
            }

            if (outcome.Ok)
            {
                try
                {
                    _store.Save(_config);
                }
                catch (Exception ex)
                {
                    _config.Wifi.Token = previous;
                    _provisionSentForConnection = false;
                    _provisionPending = true; // re-provision the old token on the next tick / next USB connection
                    _log.Error($"WIFI_TOKEN save failed: {ex.GetType().Name}: {ex.Message}");
                    _lastError = "wifi token save failed";
                    _log.Warn("WIFI_REBIND failed (old token restored)");
                    return PipeResponse.Fail(PipeProtocol.ErrInternal, "save_failed");
                }

                _log.Info("WIFI_REBIND ok (new token saved; value redacted)");
                _lastError = null; // v0.6.0 (nit N1)
                return new PipeResponse { Ok = true, Version = _options.AgentVersion, Detail = "provisioned" };
            }

            // ERR / timeout / USB closed: roll the token back. The file was never changed; put the old token back in
            // memory and re-provision it so the dongle and the config agree again (the dongle may still have the old
            // token, or may have applied the new one before its answer was lost).
            _config.Wifi.Token = previous;
            _provisionSentForConnection = false;
            _provisionPending =
                _channel != null &&
                string.Equals(_activeTransport, "usb", StringComparison.OrdinalIgnoreCase) &&
                _dongle.NetAvailable == true;
            _log.Warn($"WIFI_REBIND failed (old token restored); reason={outcome.Reason ?? "unknown"}");
            return PipeResponse.Fail(PipeProtocol.ErrProvisionFailed, "provision_failed");
        }
    }

    /// <summary>v0.4.0 (Q6): UDP discovery for the "Find now" button. Answers are untrusted hints; no token is sent
    /// or returned. Runs outside _gate (can take up to 3 s).</summary>
    private async Task<PipeResponse> WifiScanFromPipeAsync(PipeRequest request)
    {
        bool enabled;
        int port;
        lock (_gate)
        {
            enabled = _config.Wifi.Enabled;
            port = _config.Wifi.Port;
        }

        if (!enabled)
        {
            return PipeResponse.Fail(PipeProtocol.ErrWifiDisabled, "wifi_disabled");
        }

        var timeoutMs = Math.Clamp(request.TimeoutMs ?? WifiDiscovery.DefaultTimeoutMs, 200, 3000);
        IReadOnlyList<DiscoveredDongle> found;
        try
        {
            found = await _options.DiscoverWifi(port, TimeSpan.FromMilliseconds(timeoutMs), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn($"WIFI_SCAN failed: {ex.GetType().Name}: {ex.Message}");
            return PipeResponse.Fail(PipeProtocol.ErrInternal, "scan_failed");
        }

        var list = found
            .Select(d => new WifiFoundInfo
            {
                Name = d.Name,
                Ip = d.Ip,
                Port = d.Port,
                Firmware = d.Firmware,
                Usb = d.Usb,
                AuthRequired = d.AuthRequired,
            })
            .ToList();
        _log.Info($"WIFI_SCAN found={list.Count}{(list.Count > 0 ? " (" + string.Join(", ", list.Select(x => $"{x.Ip}:{x.Port}")) + ")" : string.Empty)}");
        return new PipeResponse { Ok = true, Version = _options.AgentVersion, WifiFound = list };
    }

    private async Task<PipeResponse> TestWolAsync()
    {
        TaskCompletionSource<WakeInfo>? tcs = null;
        lock (_gate)
        {
            if (_channel == null)
            {
                return new PipeResponse
                {
                    Ok = false,
                    Error = PipeProtocol.ErrNotConnected,
                    Test = new TestWolResult { Ok = false, Error = PipeProtocol.ErrNotConnected },
                };
            }

            if (EffectiveMacLocked().Length == 0)
            {
                return new PipeResponse
                {
                    Ok = false,
                    Error = PipeProtocol.ErrNoMac,
                    Test = new TestWolResult { Ok = false, Error = PipeProtocol.ErrNoMac },
                };
            }

            tcs = new TaskCompletionSource<WakeInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            _testWolTcs = tcs;
            if (!SendLine(ProtocolOut.TestWol))
            {
                _testWolTcs = null;
                return new PipeResponse
                {
                    Ok = false,
                    Error = PipeProtocol.ErrNotConnected,
                    Test = new TestWolResult { Ok = false, Error = PipeProtocol.ErrNotConnected },
                };
            }

            _log.Info("WOL TEST_TX @A|TEST|WOL");
        }

        TestWolResult test;
        try
        {
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(_options.TestWolTimeout)).ConfigureAwait(false);
            if (completed == tcs.Task)
            {
                var wake = await tcs.Task.ConfigureAwait(false);
                test = new TestWolResult
                {
                    Ok = wake.WolSent,
                    WolSent = wake.WolSent,
                    HidSent = wake.HidSent,
                    HidMounted = wake.HidMounted,
                    Error = wake.WolSent ? null : PipeProtocol.ErrWolNotSent,
                    Detail = wake.Reason,
                };
            }
            else
            {
                test = new TestWolResult { Ok = false, Error = PipeProtocol.ErrNoResponse };
            }
        }
        catch (OperationCanceledException)
        {
            test = new TestWolResult { Ok = false, Error = PipeProtocol.ErrNoResponse };
        }

        lock (_gate)
        {
            if (ReferenceEquals(_testWolTcs, tcs))
            {
                _testWolTcs = null;
            }
        }

        return new PipeResponse
        {
            Ok = test.Ok,
            Error = test.Error,
            Detail = test.Detail,
            Test = test,
        };
    }

    private PipeResponse RunActionFromPipe(string? actionText)
    {
        if (!ProtocolValues.TryNormalizeAction(actionText, out var action) || action == "none")
        {
            return PipeResponse.Fail(PipeProtocol.ErrInvalidConfig, "invalid_action");
        }

        var refused = EnqueuePowerAction(action, "tray", null);
        if (refused != null)
        {
            return refused;
        }

        return new PipeResponse { Ok = true, Version = _options.AgentVersion, Action = action };
    }

    /// <summary>
    /// Cancels the action that is waiting for its delay. hibernate/sleep: the agent timer is dropped and the
    /// action never starts. shutdown: the OS /t countdown is aborted with shutdown.exe /a (serialized with the
    /// launch). Works without a dongle too: STATE ON is not sent then and is sent after reconnect.
    /// </summary>
    private async Task<PipeResponse> CancelScheduledActionFromPipeAsync()
    {
        string action;
        string? source;
        int? endpoint;
        int remaining;
        long id;
        lock (_gate)
        {
            if (_scheduledAction == null)
            {
                _log.Warn("CANCEL ignored: no scheduled action");
                return PipeResponse.Fail(PipeProtocol.ErrNotScheduled);
            }

            action = _scheduledAction;
            source = _scheduledSource ?? "tray";
            endpoint = _scheduledEndpoint;
            id = _activeActionId;
            remaining = Math.Max(0, (int)Math.Ceiling((_scheduledDeadlineUtc - DateTime.UtcNow).TotalSeconds));
        }

        string? abortDetail = null;
        if (action == "shutdown")
        {
            await _shutdownLaunchLock.WaitAsync().ConfigureAwait(false);
            try
            {
                bool stillOurs;
                lock (_gate)
                {
                    stillOurs = _scheduledAction == "shutdown" && _activeActionId == id;
                }

                if (stillOurs)
                {
                    var abort = await _options.PowerActions.AbortAsync("shutdown", CancellationToken.None).ConfigureAwait(false);
                    if (!abort.Success)
                    {
                        _log.Error($"ACTION cancel FAILED action=shutdown: {abort.Detail}; the scheduled shutdown is still pending");
                        return PipeResponse.Fail(PipeProtocol.ErrCancelFailed, abort.Detail);
                    }

                    abortDetail = abort.Detail;
                }
            }
            finally
            {
                _shutdownLaunchLock.Release();
            }
        }

        lock (_gate)
        {
            if (_scheduledAction == action && _activeActionId == id)
            {
                return CompleteCancelLocked(action, source, endpoint, id, remaining, abortDetail, DateTime.UtcNow);
            }

            if (action == "shutdown" && abortDetail != null && _pendingPowerAction == "shutdown" && _pendingActionId == id)
            {
                // The /t countdown elapsed while /a was running: the scheduled state is gone, but the OS shutdown
                // was just aborted before it started. Clear the pending watchdog and restore ON immediately
                // instead of waiting for the 75 s grace watchdog.
                ClearPendingFieldsLocked();
                _actionInProgress = false;
                _activeActionId = 0;
                _pcOn = true;
                var sent = _channel != null && SendStateLocked(true, "action_cancelled:shutdown");
                _lastHeartbeatUtc = DateTime.UtcNow;
                _log.Info($"ACTION cancelled action=shutdown source={source} remaining=0s; shutdown.exe /a ok ({abortDetail}); STATE ON {(sent ? "sent" : "not sent (no dongle)")}");
                return new PipeResponse { Ok = true, Version = _options.AgentVersion, Action = action, Detail = "cancelled" };
            }

            if (_pendingPowerAction != null || !_pcOn)
            {
                // The delay already elapsed and the action was launched (or the system is already going down).
                var reason = action == "shutdown" ? "shutdown already in progress" : "action already started";
                _log.Warn($"CANCEL failed: action={action} is no longer scheduled ({reason})");
                return PipeResponse.Fail(PipeProtocol.ErrCancelFailed, reason);
            }

            _log.Info($"CANCEL: action={action} was already resolved by a power event; nothing to do");
            return new PipeResponse { Ok = true, Version = _options.AgentVersion, Action = action, Detail = "already_cleared" };
        }
    }

    /// <summary>Clears the schedule/pending state after a successful cancel and restores STATE ON. Caller must hold _gate.</summary>
    private PipeResponse CompleteCancelLocked(string action, string? source, int? endpoint, long id, int remaining, string? abortDetail, DateTime now)
    {
        ClearScheduledFieldsLocked();
        if (_pendingActionId == id)
        {
            ClearPendingFieldsLocked();
        }

        _actionInProgress = false;
        _activeActionId = 0;
        _pcOn = true;
        var sent = _channel != null && SendStateLocked(true, "action_cancelled:" + action);
        _lastHeartbeatUtc = now;
        var abortNote = abortDetail != null ? $"; shutdown.exe /a ok ({abortDetail})" : string.Empty;
        _log.Info($"ACTION cancelled action={action} source={source}{(endpoint.HasValue ? $" endpoint={endpoint.Value}" : string.Empty)} remaining={remaining}s{abortNote}; STATE ON {(sent ? "sent" : "not sent (no dongle)")}");
        return new PipeResponse { Ok = true, Version = _options.AgentVersion, Action = action, Detail = "cancelled" };
    }

    // ------------------------------------------------------------------ remote On during a countdown (review 0.1.3 M1)

    /// <summary>
    /// Handles an "On" from Yandex during a countdown: EV|WAKE|reason=cmd and/or STATE pc=1 received after we
    /// already sent STATE OFF while an action is scheduled (or while the shutdown /t countdown is still pending).
    /// hibernate/sleep are cancelled synchronously under _gate (so Tick cannot launch them at the deadline);
    /// shutdown must abort the OS timer with shutdown.exe /a asynchronously first and keeps the schedule if /a
    /// fails (same cancel_failed control as the tray cancel). No-op when nothing is scheduled.
    /// </summary>
    private void HandleRemoteOnSignal(bool dongleAlreadyPc1, string trigger)
    {
        long expectedId;
        bool expectedScheduled;
        lock (_gate)
        {
            if (_scheduledAction is "hibernate" or "sleep")
            {
                CancelScheduledOnRemoteOnLocked(dongleAlreadyPc1, trigger);
                return;
            }

            if (_scheduledAction == "shutdown")
            {
                // Pin the signal to the schedule it was received for: a delayed task must never cancel a NEWER
                // action that was scheduled after this On signal (e.g. under heavy load).
                expectedId = _activeActionId;
                expectedScheduled = true;
            }
            else if (_pendingPowerAction == "shutdown" && _pendingActionId != 0)
            {
                expectedId = _pendingActionId;
                expectedScheduled = false;
            }
            else
            {
                return;
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await CancelShutdownOnRemoteOnAsync(dongleAlreadyPc1, trigger, expectedId, expectedScheduled).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Warn($"ACTION remote_on cancel error: {ex.GetType().Name}: {ex.Message}");
            }
        });
    }

    /// <summary>Cancels a scheduled hibernate/sleep on remote On (no OS timer to abort). Caller must hold _gate.</summary>
    private void CancelScheduledOnRemoteOnLocked(bool dongleAlreadyPc1, string trigger)
    {
        var action = _scheduledAction!;
        var source = _scheduledSource;
        var endpoint = _scheduledEndpoint;
        var remaining = Math.Max(0, (int)Math.Ceiling((_scheduledDeadlineUtc - DateTime.UtcNow).TotalSeconds));
        ClearScheduledFieldsLocked();
        _actionInProgress = false;
        _activeActionId = 0;
        _pcOn = true;
        var sent = false;
        if (!dongleAlreadyPc1 && _channel != null)
        {
            sent = SendStateLocked(true, "action_cancelled:" + action);
        }

        _lastHeartbeatUtc = DateTime.UtcNow;
        var stateText = dongleAlreadyPc1
            ? "STATE ON not needed (dongle reported pc=1)"
            : sent
                ? "STATE ON sent"
                : "STATE ON not sent (no dongle)";
        _log.Info($"ACTION cancelled reason=remote_on action={action} source={source ?? "-"}{(endpoint.HasValue ? $" endpoint={endpoint.Value}" : string.Empty)} remaining={remaining}s ({trigger}); {stateText}");
    }

    /// <summary>
    /// Cancels a scheduled shutdown (or a pending shutdown whose /t already expired) on remote On: aborts the OS
    /// timer with shutdown.exe /a under _shutdownLaunchLock, then clears schedule/pending and restores STATE ON.
    /// If /a fails the schedule/pending stays (the OS still shuts down; OnShutdown/watchdog resolve it).
    /// </summary>
    private async Task CancelShutdownOnRemoteOnAsync(bool dongleAlreadyPc1, string trigger, long expectedId, bool expectedScheduled)
    {
        string? source;
        int? endpoint;
        int remaining;
        long id;
        var scheduled = expectedScheduled;
        lock (_gate)
        {
            var scheduledStillOurs = expectedScheduled && _scheduledAction == "shutdown" && _activeActionId == expectedId;
            var pendingStillOurs = _pendingPowerAction == "shutdown" && _pendingActionId == expectedId;
            if (scheduledStillOurs)
            {
                source = _scheduledSource;
                endpoint = _scheduledEndpoint;
                id = expectedId;
                remaining = Math.Max(0, (int)Math.Ceiling((_scheduledDeadlineUtc - DateTime.UtcNow).TotalSeconds));
            }
            else if (pendingStillOurs)
            {
                // N1 (review 0.2.0): the On signal was pinned to the schedule while it still existed, but Tick
                // cleared the schedule at the deadline before this task took the lock. The pending shutdown carries
                // the same id — fall through to it (call /a and clear pending) instead of dropping the On.
                scheduled = false;
                source = "remote_on";
                endpoint = null;
                id = expectedId;
                remaining = 0;
            }
            else
            {
                return;
            }
        }

        await _shutdownLaunchLock.WaitAsync().ConfigureAwait(false);
        string? abortDetail = null;
        try
        {
            bool stillOurs;
            lock (_gate)
            {
                // N1 (review 0.2.0): the deadline may also pass while this task waits for _shutdownLaunchLock —
                // then the schedule is gone but the pending shutdown (same id) still needs /a.
                stillOurs = (scheduled && _scheduledAction == "shutdown" && _activeActionId == id)
                    || (_pendingPowerAction == "shutdown" && _pendingActionId == id);
            }

            if (stillOurs)
            {
                var abort = await _options.PowerActions.AbortAsync("shutdown", CancellationToken.None).ConfigureAwait(false);
                if (!abort.Success)
                {
                    _log.Error($"ACTION remote_on cancel FAILED action=shutdown ({trigger}): {abort.Detail}; the scheduled shutdown is still pending");
                    return;
                }

                abortDetail = abort.Detail;
            }
        }
        finally
        {
            _shutdownLaunchLock.Release();
        }

        lock (_gate)
        {
            var now = DateTime.UtcNow;
            var scheduledStillOurs = scheduled && _scheduledAction == "shutdown" && _activeActionId == id;
            var pendingStillOurs = _pendingPowerAction == "shutdown" && _pendingActionId == id;
            if (scheduledStillOurs)
            {
                ClearScheduledFieldsLocked();
                if (pendingStillOurs)
                {
                    ClearPendingFieldsLocked();
                }

                _actionInProgress = false;
                _activeActionId = 0;
                _pcOn = true;
                var sent = false;
                if (!dongleAlreadyPc1 && _channel != null)
                {
                    sent = SendStateLocked(true, "action_cancelled:shutdown");
                }

                _lastHeartbeatUtc = now;
                var stateText = dongleAlreadyPc1
                    ? "STATE ON not needed (dongle reported pc=1)"
                    : sent
                        ? "STATE ON sent"
                        : "STATE ON not sent (no dongle)";
                var abortNote = abortDetail != null ? $"; shutdown.exe /a ok ({abortDetail})" : string.Empty;
                _log.Info($"ACTION cancelled reason=remote_on action=shutdown source={source ?? "-"}{(endpoint.HasValue ? $" endpoint={endpoint.Value}" : string.Empty)} remaining={remaining}s ({trigger}){abortNote}; {stateText}");
                return;
            }

            if (pendingStillOurs && abortDetail != null)
            {
                // The agent countdown had already ended while the OS /t timer was still running (or it ended while
                // /a was in flight — N1, review 0.2.0): /a succeeded, so the shutdown was aborted before it started.
                // Clear pending and restore ON immediately instead of waiting for the 75 s watchdog.
                ClearPendingFieldsLocked();
                _actionInProgress = false;
                _activeActionId = 0;
                _pcOn = true;
                var sent = false;
                if (!dongleAlreadyPc1 && _channel != null)
                {
                    sent = SendStateLocked(true, "action_cancelled:shutdown");
                }

                _lastHeartbeatUtc = now;
                var stateText = dongleAlreadyPc1
                    ? "STATE ON not needed (dongle reported pc=1)"
                    : sent
                        ? "STATE ON sent"
                        : "STATE ON not sent (no dongle)";
                _log.Info($"ACTION cancelled reason=remote_on action=shutdown source=remote_on remaining=0s ({trigger}); shutdown.exe /a ok ({abortDetail}); {stateText}");
                return;
            }

            // Resolved concurrently (manual cancel, OnShutdown, another remote_on task): nothing left to do.
            _log.Debug($"ACTION remote_on signal ignored: nothing to cancel (scheduled={_scheduledAction ?? "-"}, pending={_pendingPowerAction ?? "-"})");
        }
    }

    /// <summary>
    /// Best-effort abort of a shutdown that the OS is still counting down with /t when Resume/Suspend cancels the
    /// scheduled action: without it the OS timer could shut the PC down after the agent already reported STATE ON.
    /// Runs on a worker thread (never inside the power-event handler) and is serialized with the /t launch.
    /// </summary>
    private async Task AbortScheduledShutdownAfterPowerEventAsync(string reason)
    {
        try
        {
            await _shutdownLaunchLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var abort = await _options.PowerActions.AbortAsync("shutdown", CancellationToken.None).ConfigureAwait(false);
                if (abort.Success)
                {
                    _log.Info($"ACTION shutdown.exe /t timer aborted after power event reason={reason} ({abort.Detail})");
                }
                else
                {
                    _log.Warn($"ACTION shutdown.exe /t timer abort FAILED after power event reason={reason}: {abort.Detail}; the OS may still shut down");
                }
            }
            finally
            {
                _shutdownLaunchLock.Release();
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"ACTION shutdown timer abort error: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ system power settings (v0.2.0)

    /// <summary>Reads the system settings snapshot; never throws; marks read-only in dev mode.</summary>
    private void SetSystemStatusCache(SystemSettingsSnapshot snapshot)
    {
        lock (_systemStatusLock)
        {
            _systemStatusCache = snapshot;
            _systemStatusCacheAtUtc = DateTime.UtcNow;
        }
    }

    private SystemSettingsSnapshot ReadSystemStatusSafe(bool force = false)
    {
        // The lock serializes reads: concurrent callers wait for the first read and then receive the cached
        // snapshot instead of each starting their own PowerShell/CIM query (v0.2.1, review 0.2.0 M3).
        lock (_systemStatusLock)
        {
            var now = DateTime.UtcNow;
            if (!force && _systemStatusCache != null && now - _systemStatusCacheAtUtc < TimeSpan.FromSeconds(SystemStatusCacheSeconds))
            {
                _log.Debug($"SYSTEM status served from cache (age={(now - _systemStatusCacheAtUtc).TotalMilliseconds:0} ms)");
                return _systemStatusCache;
            }

            SystemSettingsSnapshot snapshot;
            try
            {
                snapshot = _options.SystemSettings.ReadStatus();
            }
            catch (Exception ex)
            {
                _log.Warn($"SYSTEM status read failed: {ex.GetType().Name}: {ex.Message}");
                snapshot = new SystemSettingsSnapshot { ReadAtUtc = DateTime.UtcNow, Error = $"{ex.GetType().Name}: {ex.Message}" };
            }

            if (_options.DevMode || _options.SystemSettings.IsReadOnly)
            {
                snapshot.ReadOnly = true;
            }

            _systemStatusCache = snapshot;
            _systemStatusCacheAtUtc = DateTime.UtcNow;
            return snapshot;
        }
    }

    /// <summary>
    /// Applies one allowlisted system setting. The tray only requests; the service validates the key/value against
    /// the allowlist and runs fixed powercfg/registry operations. Before/after/result are logged; the response
    /// carries the read-back snapshot.
    /// </summary>
    private async Task<PipeResponse> ApplySystemSettingFromPipeAsync(PipeRequest request)
    {
        var key = SystemSettingKeys.Normalize(request.SettingKey);
        if (!SystemSettingKeys.IsAllowed(key))
        {
            _log.Warn($"SYSTEM_APPLY rejected: key '{(request.SettingKey ?? "(null)")}' is not allowlisted");
            return PipeResponse.Fail(PipeProtocol.ErrInvalidSetting, "key");
        }

        if (!SystemSettingKeys.IsValidValue(key, request.SettingValue))
        {
            _log.Warn($"SYSTEM_APPLY rejected: key={key} value={request.SettingValue} is out of range");
            return PipeResponse.Fail(PipeProtocol.ErrInvalidSetting, "value");
        }

        if (_options.DevMode || _options.SystemSettings.IsReadOnly)
        {
            _log.Warn($"SYSTEM_APPLY refused: key={key} — dev console / read-only mode never changes system settings");
            return new PipeResponse { Ok = false, Error = PipeProtocol.ErrReadOnly, Detail = "dev_mode", System = ReadSystemStatusSafe() };
        }

        await _systemApplyLock.WaitAsync().ConfigureAwait(false);
        try
        {
            SystemSettingsSnapshot? before = null;
            try
            {
                before = _options.SystemSettings.ReadStatus();
            }
            catch
            {
                // logging only; Apply still runs and reads back
            }

            var result = _options.SystemSettings.Apply(key, request.SettingValue);
            var after = result.Status ?? ReadSystemStatusSafe(force: true);
            if (_options.DevMode || _options.SystemSettings.IsReadOnly)
            {
                after.ReadOnly = true;
            }

            // Keep the short read cache in sync with the fresh read-back so the tray's immediate refresh after
            // apply does not spawn another PowerShell read and never shows the pre-apply state (v0.2.1, M3).
            SetSystemStatusCache(after);

            var beforeText = SystemSettingKeys.Describe(before, key);
            var afterText = SystemSettingKeys.Describe(after, key);
            if (!result.Ok)
            {
                _log.Warn($"SYSTEM_APPLY key={key} value={request.SettingValue} before={beforeText} after={afterText} ok=false error={result.Error ?? "-"} detail={result.Detail ?? "-"}");
                _lastError = $"system setting failed: {key}: {result.Error}";
                return new PipeResponse { Ok = false, Error = PipeProtocol.ErrSystemSettingFailed, Detail = result.Error, System = after };
            }

            _log.Info($"SYSTEM_APPLY key={key} value={request.SettingValue} before={beforeText} after={afterText} ok=true detail={result.Detail ?? "-"}");
            _lastError = null; // v0.6.0 (nit N1)
            return new PipeResponse { Ok = true, Version = _options.AgentVersion, Detail = result.Detail, System = after };
        }
        catch (Exception ex)
        {
            _log.Error($"SYSTEM_APPLY error: {ex.GetType().Name}: {ex.Message}");
            _lastError = $"system setting failed: {key}: {ex.Message}";
            return new PipeResponse { Ok = false, Error = PipeProtocol.ErrSystemSettingFailed, Detail = "internal", System = ReadSystemStatusSafe(force: true) };
        }
        finally
        {
            _systemApplyLock.Release();
        }
    }

    // ------------------------------------------------------------------ OTA (firmware update, v0.3.0)

    public OtaStatus GetOtaStatus()
    {
        lock (_otaLock)
        {
            return _otaStatus.Clone();
        }
    }

    private void UpdateOta(Action<OtaStatus> mutate)
    {
        lock (_otaLock)
        {
            mutate(_otaStatus);
            _otaStatus.UpdatedAtUtc = DateTime.UtcNow;
        }
    }

    /// <summary>Clears the busy flag BEFORE publishing the terminal status, so a client that saw "done"/"failed"
    /// can immediately start the next OTA (no in_progress race). Both happen under _gate and only for the
    /// current session generation (v0.3.1, review 0.3.0 N1): a stale run cannot overwrite a newer session.</summary>
    private void FinishOta(long runId, Action<OtaStatus> mutate)
    {
        lock (_gate)
        {
            if (_otaGeneration != runId)
            {
                return;
            }

            lock (_otaLock)
            {
                _otaInProgress = false;
                mutate(_otaStatus);
                _otaStatus.InProgress = false;
                _otaStatus.CanAbort = false;
                _otaStatus.UpdatedAtUtc = DateTime.UtcNow;
            }
        }
    }

    /// <summary>
    /// v0.3.3: acquires/releases the flash lock on behalf of the tray's wizard. Acquiring is refused
    /// while an OTA or a PC action (scheduled/pending/running) is active, so the wizard never flashes over an
    /// update or during a countdown; releasing is always accepted (idempotent). Trusted interactive pipe caller
    /// (S1 model), like every other command.
    /// </summary>
    private PipeResponse SetFlashBusyFromPipe(PipeRequest request)
    {
        var busy = request.Busy == true;
        lock (_gate)
        {
            if (!busy)
            {
                var was = _flashBusy;
                _flashBusy = false;
                _flashBusyUntilUtc = DateTime.MinValue;
                _log.Info($"FLASH_LOCK released (was={(was ? "held" : "not held")}) — power actions/OTA allowed");
                return new PipeResponse { Ok = true, Version = _options.AgentVersion };
            }

            if (_otaInProgress)
            {
                _log.Warn("FLASH_LOCK refused: firmware update (OTA) is in progress");
                return PipeResponse.Fail(PipeProtocol.ErrOtaBusy, "in_progress");
            }

            if (_scheduledAction != null || _pendingPowerAction != null || _actionInProgress)
            {
                _log.Warn("FLASH_LOCK refused: a PC action is scheduled, pending or in progress");
                return PipeResponse.Fail(PipeProtocol.ErrBusy, "power_action");
            }

            _flashBusy = true;
            _flashBusyUntilUtc = DateTime.UtcNow.AddMinutes(FlashBusyTtlMinutes);
            _log.Info($"FLASH_LOCK held for {FlashBusyTtlMinutes} min — power actions and OTA are blocked while the board is being flashed");
            return new PipeResponse { Ok = true, Version = _options.AgentVersion };
        }
    }

    private PipeResponse StartOtaFromPipeAsync(PipeRequest request)
    {
        string? transport;
        string? fwNow;
        lock (_gate)
        {
            transport = _activeTransport;
            fwNow = _dongle.FirmwareVersion;
        }

        if (OtaTransportRules.IsOtaBlockedOnWifi(transport, fwNow))
        {
            // v0.7.0: OTA over the Wi‑Fi link (AUTH-TCP) is supported by firmware 0.7.0 and newer only
            // (0.5.0–0.6.0 answer @A|ERR|cmd=OTA|reason=usb_only over TCP). Older or unknown firmware keeps the old
            // refusal and the "connect over USB" hint; 0.7.0+ proceeds over the active Wi‑Fi link. USB has priority
            // by failover, so a USB-connected dongle always updates over USB.
            _log.Warn($"OTA start refused: Wi‑Fi update requires firmware {OtaTransportRules.WifiOtaFirmware}+ (current={fwNow ?? "?"}); connect the dongle over USB");
            return PipeResponse.Fail(PipeProtocol.ErrOtaUnavailable, "usb_required");
        }

        var path = (request.OtaPath ?? string.Empty).Trim();
        var version = (request.OtaVersion ?? string.Empty).Trim();
        var sha = (request.OtaSha256 ?? string.Empty).Trim().ToLowerInvariant();
        var size = request.OtaSize;

        if (path.Length == 0 || path.Length > 400 || path.Any(ch => ch < 0x20 || ch == 0x7F))
        {
            return PipeResponse.Fail(PipeProtocol.ErrOtaInvalid, "path");
        }

        if (!FirmwareUpdate.IsValidVersion(version))
        {
            return PipeResponse.Fail(PipeProtocol.ErrOtaInvalid, "version");
        }

        if (size < FirmwareUpdate.MinAppSize || size > FirmwareUpdate.MaxAppSize)
        {
            return PipeResponse.Fail(PipeProtocol.ErrOtaInvalid, "size");
        }

        if (sha.Length != 64 || sha.Any(ch => !Uri.IsHexDigit(ch)))
        {
            return PipeResponse.Fail(PipeProtocol.ErrOtaInvalid, "sha");
        }

        string fullPath;
        byte[] image;
        try
        {
            fullPath = Path.GetFullPath(path);
            if (!File.Exists(fullPath))
            {
                return PipeResponse.Fail(PipeProtocol.ErrOtaInvalid, "path");
            }

            image = File.ReadAllBytes(fullPath);
        }
        catch (Exception ex)
        {
            _log.Warn($"OTA start: cannot read image '{path}': {ex.GetType().Name}: {ex.Message}");
            return PipeResponse.Fail(PipeProtocol.ErrOtaInvalid, "path");
        }

        if (image.LongLength != size)
        {
            return PipeResponse.Fail(PipeProtocol.ErrOtaInvalid, "file_size");
        }

        var actualSha = EspAppImage.Sha256Hex(image);
        if (!string.Equals(actualSha, sha, StringComparison.OrdinalIgnoreCase))
        {
            _log.Warn($"OTA start: SHA-256 mismatch for '{path}' (file {actualSha}, requested {sha})");
            return PipeResponse.Fail(PipeProtocol.ErrOtaInvalid, "sha_mismatch");
        }

        if (!EspAppImage.TryReadInfo(image, out var imageVersion, out var imageProject))
        {
            return PipeResponse.Fail(PipeProtocol.ErrOtaInvalid, "image");
        }

        if (!EspAppImage.IsSupportedProject(imageProject))
        {
            return PipeResponse.Fail(PipeProtocol.ErrOtaInvalid, "project");
        }

        if (!string.Equals(imageVersion, version, StringComparison.Ordinal))
        {
            _log.Warn($"OTA start: image version '{imageVersion}' does not match requested '{version}'");
            return PipeResponse.Fail(PipeProtocol.ErrOtaInvalid, "version_mismatch");
        }

        string? fwBefore;
        lock (_gate)
        {
            if (_otaInProgress)
            {
                _log.Warn("OTA start refused: another update is already running (in_progress)");
                return PipeResponse.Fail(PipeProtocol.ErrOtaBusy, "in_progress");
            }

            if (FlashBusyActiveLocked())
            {
                // v0.3.3: the tray's "Flash a new board" wizard is writing the board through its ROM port; OTA
                // frames over the dongle link must not start concurrently.
                return PipeResponse.Fail(PipeProtocol.ErrOtaBusy, "flash_in_progress");
            }

            if (_channel == null)
            {
                return PipeResponse.Fail(PipeProtocol.ErrOtaUnavailable, "not_connected");
            }

            if (_dongle.Ota != true)
            {
                return PipeResponse.Fail(PipeProtocol.ErrOtaUnavailable, "no_ota");
            }

            // v0.3.1 (review 0.3.0 m2): by default the engine accepts only a strictly newer firmware and honours
            // the manifest's minVersion. The tray passes minVersion from the manifest; an explicit otaForce from
            // a trusted local pipe caller bypasses both checks (re-flash / downgrade / recovery).
            var minVersion = (request.OtaMinVersion ?? string.Empty).Trim();
            if (!request.OtaForce)
            {
                if (!FirmwareVersions.IsNewer(version, _dongle.FirmwareVersion))
                {
                    _log.Warn($"OTA start: target {version} is not newer than current {_dongle.FirmwareVersion ?? "?"} (otaForce not set)");
                    return PipeResponse.Fail(PipeProtocol.ErrOtaInvalid, "not_newer");
                }

                if (minVersion.Length > 0 &&
                    (!FirmwareUpdate.IsValidVersion(minVersion) || FirmwareVersions.Compare(_dongle.FirmwareVersion, minVersion) < 0))
                {
                    _log.Warn($"OTA start: current firmware {_dongle.FirmwareVersion ?? "?"} does not satisfy minVersion {minVersion}");
                    return PipeResponse.Fail(PipeProtocol.ErrOtaInvalid, "min_version");
                }
            }
            else
            {
                _log.Info($"OTA start: force requested by caller (target={version}, current={_dongle.FirmwareVersion ?? "?"}, minVersion={(minVersion.Length > 0 ? minVersion : "-")})");
            }

            if (_scheduledAction != null || _pendingPowerAction != null || _actionInProgress)
            {
                return PipeResponse.Fail(PipeProtocol.ErrOtaBusy, "power_action");
            }

            if (!_pcOn)
            {
                return PipeResponse.Fail(PipeProtocol.ErrOtaUnavailable, "pc_off");
            }

            fwBefore = _dongle.FirmwareVersion;
            var connectedSince = _connectedSinceUtc;
            _otaInProgress = true;
            var abortCts = new CancellationTokenSource();
            _otaAbortCts = abortCts;
            var runId = ++_otaGeneration;
            var now = DateTime.UtcNow;
            lock (_otaLock)
            {
                _otaFrames = Channel.CreateUnbounded<OtaFrame>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
                _otaStatus = new OtaStatus
                {
                    InProgress = true,
                    Phase = "starting",
                    CurrentVersion = fwBefore,
                    TargetVersion = version,
                    Size = size,
                    ChunksTotal = (int)((size + OtaFrames.MaxChunk - 1) / OtaFrames.MaxChunk),
                    StartedAtUtc = now,
                    UpdatedAtUtc = now,
                    CanAbort = true,
                };
            }

            var token = abortCts.Token;
            _ = Task.Run(() => RunOtaAsync(fullPath, version, size, sha, fwBefore, connectedSince, runId, token, abortCts, transport));
        }

        _log.Info($"OTA start requested: target={version} size={size} sha256={sha} current={fwBefore ?? "?"} transport={transport ?? "?"} file={fullPath}");
        if (OtaTransportRules.IsWifiTransport(transport))
        {
            _log.Info($"OTA over Wi‑Fi: target={version} size={size} current={fwBefore ?? "?"} (transport=wifi; USB has priority when the dongle is connected over USB)");
        }

        return new PipeResponse { Ok = true, Version = _options.AgentVersion, Detail = "started", Ota = GetOtaStatus() };
    }

    private PipeResponse AbortOtaFromPipe()
    {
        bool running;
        lock (_gate)
        {
            running = _otaInProgress;
            if (running)
            {
                // v0.3.1 (review 0.3.0 N2) / v0.3.2 (review 0.3.1 N7): from END on the update cannot be
                // cancelled anymore (phase "end": CanAbort=false; phase "rebooting": after OK). Report it as
                // not abortable instead of pretending "aborting" while the wait/reconnect loop keeps going.
                var status = GetOtaStatus();
                if (!status.CanAbort || status.Phase is "end" or "rebooting")
                {
                    _log.Info($"OTA abort refused: phase={status.Phase} (not abortable)");
                    return PipeResponse.Fail(PipeProtocol.ErrOtaNotRunning, "not_abortable");
                }

                try
                {
                    _otaAbortCts?.Cancel();
                }
                catch
                {
                    // already disposed
                }
            }
        }

        if (!running)
        {
            return PipeResponse.Fail(PipeProtocol.ErrOtaNotRunning);
        }

        _log.Info("OTA abort requested");
        return new PipeResponse { Ok = true, Version = _options.AgentVersion, Detail = "aborting", Ota = GetOtaStatus() };
    }

    private void HandleOtaMessage(ProtocolMessage message)
    {
        var frame = OtaFrames.Parse(message);
        if (frame == null)
        {
            _log.Warn("RX OTA malformed; ignored");
            return;
        }

        if (frame.Type is not ("ACK" or "READY"))
        {
            _log.Info($"RX OTA {frame.Raw}");
        }

        Channel<OtaFrame>? frames;
        lock (_otaLock)
        {
            frames = _otaFrames;
        }

        if (frames == null)
        {
            _log.Debug("RX OTA frame ignored: no active OTA session");
            return;
        }

        frames.Writer.TryWrite(frame);
    }

    private bool TrySendOtaFrame(string frame) => SendLine(frame);

    private async Task<OtaFrame> WaitOtaFrameAsync(Func<OtaFrame, bool> match, TimeSpan timeout, CancellationToken ct)
    {
        Channel<OtaFrame>? frames;
        lock (_otaLock)
        {
            frames = _otaFrames;
        }

        if (frames == null)
        {
            throw new OtaFailedException("internal", "no active OTA session");
        }

        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new OtaTimeoutException();
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(remaining);
            OtaFrame frame;
            try
            {
                frame = await frames.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new OtaTimeoutException();
            }

            if (match(frame))
            {
                return frame;
            }

            _log.Debug($"OTA frame ignored while waiting: {frame.Type} seq={frame.Seq}");
        }
    }

    private async Task<OtaFrame> OtaBeginAsync(long size, string sha256, string version, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + _options.OtaRollbackRetryWindow;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!TrySendOtaFrame(OtaFrames.Begin(size, sha256, version)))
            {
                throw new OtaFailedException("disconnected", "link lost before BEGIN");
            }

            OtaFrame frame;
            try
            {
                frame = await WaitOtaFrameAsync(f => f.Type == "READY" || f.Type == "ERR", _options.OtaBeginTimeout, ct).ConfigureAwait(false);
            }
            catch (OtaTimeoutException)
            {
                throw new OtaFailedException("begin_timeout", "no READY/ERR from dongle");
            }

            if (frame.Type == "READY")
            {
                return frame;
            }

            if (frame.Code == "rollback_pending" && DateTime.UtcNow < deadline)
            {
                // The previous OTA image is still in its validation window; BEGIN is retried until it ends
                // (docs/protocol.md §11.3).
                _log.Info("OTA begin: dongle reports rollback_pending; retrying after validation window");
                await Task.Delay(_options.OtaRollbackRetryDelay, ct).ConfigureAwait(false);
                continue;
            }

            throw new OtaFailedException(frame.Code ?? "err", $"BEGIN rejected: {frame.Code}");
        }
    }

    private async Task RunOtaAsync(string path, string version, long size, string sha256, string? fwBefore, DateTime connectedSince, long runId, CancellationToken ct, CancellationTokenSource abortCts, string? transport)
    {
        try
        {
            var overWifi = OtaTransportRules.IsWifiTransport(transport);
            var image = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            if (image.LongLength != size)
            {
                throw new OtaFailedException("file_size", $"file size {image.LongLength} changed after validation");
            }

            var actualSha = EspAppImage.Sha256Hex(image);
            if (!string.Equals(actualSha, sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new OtaFailedException("sha_mismatch", "file changed after validation");
            }

            UpdateOta(s =>
            {
                s.Phase = "begin";
                s.CurrentVersion = fwBefore;
                s.TargetVersion = version;
                s.Size = size;
                s.BytesSent = 0;
                s.Seq = -1;
                s.CanAbort = true;
            });
            _log.Info($"OTA begin target={version} size={size} sha256={sha256} current={fwBefore ?? "?"} transport={transport ?? "?"}");
            if (overWifi)
            {
                _log.Info($"OTA over Wi‑Fi: begin target={version} size={size} (heartbeat/GET are paused while the update runs; the dongle keeps the current slot on any failure)");
            }

            var ready = await OtaBeginAsync(size, sha256, version, ct).ConfigureAwait(false);
            var chunk = Math.Clamp(ready.Chunk > 0 ? ready.Chunk : OtaFrames.MaxChunk, 1, Math.Min(_options.OtaChunkMax, OtaFrames.MaxChunk));
            // 0.3.1 firmware: READY ...|chunk=128|window=8 → send up to `window` DATA frames before collecting ACKs
            // (ACKs are cumulative and may arrive in any order; a timeout retransmits only the highest sent seq).
            // No window → stop-and-wait (window=1), as 0.3.0.
            var window = Math.Clamp(ready.Window > 0 ? ready.Window : 1, 1, Math.Max(1, Math.Min(_options.OtaWindowMax, 32)));
            var totalChunks = (int)((size + chunk - 1) / chunk);
            UpdateOta(s =>
            {
                s.Phase = "transfer";
                s.ChunksTotal = totalChunks;
                s.Slot = ready.Slot;
            });
            _log.Info($"OTA ready chunk={chunk} window={window} slot={ready.Slot ?? "?"} chunks={totalChunks}");

            // Cumulative sliding window (v0.3.1, review 0.3.0 M1). The link is an ordered FIFO (USB CDC): the
            // dongle accepts DATA strictly in seq order and answers an ACK for every accepted frame. Therefore
            // ACK|N means "all seq <= N are accepted", regardless of the order in which ACK frames are delivered.
            // At most `window` frames are unacknowledged/in flight (sentUpTo - ackedUpTo <= window).
            // On timeout ONLY the highest sent seq (sentUpTo-1) is retransmitted: firmware 0.3.1 re-ACKs a
            // duplicate of its last accepted seq (seq == next_seq-1) and rejects any older duplicate with
            // ERR bad_seq; its ACK cumulatively covers everything before it. A seq is never resent once a
            // higher seq has been sent.
            var ackedUpTo = 0; // all seq < ackedUpTo are accepted (cumulative ACK)
            var sentUpTo = 0;  // seq < sentUpTo were sent at least once
            var resends = 0;   // timeouts/retransmissions of the highest sent seq since the last progress

            string DataFrame(int seq)
            {
                var offset = (long)seq * chunk;
                var count = (int)Math.Min(chunk, size - offset);
                return OtaFrames.Data(seq, Convert.ToBase64String(image, (int)offset, count));
            }

            void PublishProgress()
            {
                var sent = Math.Min(size, (long)ackedUpTo * chunk);
                var percent = (int)Math.Min(100, sent * 100 / size);
                var isLast = ackedUpTo >= totalChunks;
                UpdateOta(s =>
                {
                    s.BytesSent = sent;
                    s.ChunksSent = ackedUpTo;
                    s.Seq = ackedUpTo - 1;
                    s.Percent = percent;
                    s.Phase = isLast ? "end" : "transfer";
                });
                if (ackedUpTo == totalChunks || ackedUpTo % 100 == 0)
                {
                    _log.Info($"OTA progress {sent}/{size} bytes ({percent}%)");
                }
            }

            while (ackedUpTo < totalChunks)
            {
                ct.ThrowIfCancellationRequested();

                // Top up the window with frames not sent yet (new seqs only; cumulative ACKs move the base).
                while (sentUpTo < totalChunks && sentUpTo < ackedUpTo + window)
                {
                    var seq = sentUpTo;
                    if (!TrySendOtaFrame(DataFrame(seq)))
                    {
                        throw new OtaFailedException("disconnected", "link lost during transfer");
                    }

                    sentUpTo++;
                }

                OtaFrame frame;
                try
                {
                    frame = await WaitOtaFrameAsync(x => x.Type is "ACK" or "ERR", _options.OtaAckTimeout, ct).ConfigureAwait(false);
                }
                catch (OtaTimeoutException)
                {
                    // No ACK/ERR within the timeout. Retransmit ONLY the highest sent seq: the dongle re-ACKs a
                    // duplicate of its last accepted seq without writing it again, and that ACK cumulatively
                    // confirms all earlier frames. Resending an older seq would be answered with ERR bad_seq.
                    var seq = sentUpTo - 1;
                    resends++;
                    _log.Warn($"OTA ack timeout seq={seq} attempt={resends}/{_options.OtaMaxRetries + 1}");
                    if (resends > _options.OtaMaxRetries)
                    {
                        throw new OtaFailedException("ack_timeout", $"no ACK for seq={seq} after {_options.OtaMaxRetries + 1} attempts");
                    }

                    if (!TrySendOtaFrame(DataFrame(seq)))
                    {
                        throw new OtaFailedException("disconnected", "link lost during transfer");
                    }

                    continue;
                }

                if (frame.Type == "ERR")
                {
                    throw new OtaFailedException(frame.Code ?? "err", $"DATA rejected: {frame.Code}");
                }

                if (frame.Seq >= 0 && frame.Seq < totalChunks)
                {
                    // Cumulative ACK: ACK|N confirms every seq <= N (the transport is FIFO). ACK frames may
                    // arrive in any order; a lower/duplicate ACK never moves the base backwards.
                    var next = Math.Max(ackedUpTo, frame.Seq + 1);
                    if (next > ackedUpTo)
                    {
                        ackedUpTo = Math.Min(next, totalChunks);
                        resends = 0; // progress: fresh retry budget for the next highest unacked seq
                        PublishProgress();
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            // v0.3.2 (review 0.3.1 N7): END closes the transfer — from here on the update can no longer be
            // cancelled: the dongle may already validate the image / reboot, and reporting "aborted" would be
            // false. CanAbort=false makes otaAbort return ota_not_running/not_abortable; the END/OK wait and the
            // reconnect loop deliberately ignore the abort token. The transition is done under _gate so an
            // abort that won the race just before END still aborts cleanly (END is then not sent at all).
            lock (_gate)
            {
                if (ct.IsCancellationRequested)
                {
                    ct.ThrowIfCancellationRequested();
                }

                lock (_otaLock)
                {
                    _otaStatus.Phase = "end";
                    _otaStatus.CanAbort = false;
                    _otaStatus.UpdatedAtUtc = DateTime.UtcNow;
                }
            }

            if (!TrySendOtaFrame(OtaFrames.End))
            {
                throw new OtaFailedException("disconnected", "link lost before END");
            }

            OtaFrame endFrame;
            try
            {
                endFrame = await WaitOtaFrameAsync(f => f.Type == "OK" || f.Type == "ERR", _options.OtaEndTimeout, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OtaTimeoutException)
            {
                throw new OtaFailedException("end_timeout", "no OK/ERR after END");
            }

            if (endFrame.Type == "ERR")
            {
                throw new OtaFailedException(endFrame.Code ?? "err", $"END rejected: {endFrame.Code}");
            }

            // v0.3.1 (review 0.3.0 N6): defense in depth — the OK summary must match what was sent. The dongle
            // already verified its own SHA-256; this guards against an old image / wrong slot being reported as OK.
            if (!string.IsNullOrEmpty(endFrame.Sha256) && !string.Equals(endFrame.Sha256, sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new OtaFailedException("ok_sha_mismatch", $"OK sha256={endFrame.Sha256} does not match expected {sha256}");
            }

            if (endFrame.Size > 0 && endFrame.Size != size)
            {
                throw new OtaFailedException("ok_size_mismatch", $"OK size={endFrame.Size} does not match expected {size}");
            }

            var newVersion = endFrame.Version ?? version;
            _log.Info($"OTA ok slot={endFrame.Slot ?? ready.Slot ?? "?"} version={newVersion} size={endFrame.Size} reboot={(endFrame.Reboot ? 1 : 0)}; waiting for reconnect");
            UpdateOta(s =>
            {
                s.Phase = "rebooting";
                s.Slot = endFrame.Slot ?? ready.Slot;
                s.TargetVersion = newVersion;
                s.BytesSent = size;
                s.ChunksSent = totalChunks;
                s.Percent = 100;
                s.CanAbort = false;
            });

            TimeSpan reconnectTimeout;
            if (overWifi)
            {
                // v0.7.0: after OTA|OK the dongle reboots (~0.6–1.1 s) and leaves Wi‑Fi; discovery/TCP are
                // reachable again ~5–7 s after OK. Retry discovery/AUTH and the link every 1 s for the fast window
                // (30 s) and wait up to OtaWifiReconnectTimeout (35 s) for HELLO fw=<target>; a rollback shows the old
                // fw on the new connection → version_mismatch. The reset is never retried; a manual retry starts from BEGIN.
                var fastWindow = _options.OtaRebootFastWindow > TimeSpan.Zero ? _options.OtaRebootFastWindow : TimeSpan.FromSeconds(30);
                lock (_gate)
                {
                    _fastReconnectUntilUtc = DateTime.UtcNow + fastWindow;
                    _lastConnectFailDetail = null;
                    _nextConnectAttemptUtc = DateTime.UtcNow;
                }

                _options.LinkProvider?.NoteOtaReboot(fastWindow);
                reconnectTimeout = _options.OtaWifiReconnectTimeout;
                _log.Info($"OTA over Wi‑Fi: dongle is rebooting after OK; waiting up to {reconnectTimeout.TotalSeconds:0.#} s for it to come back on the network (fast discovery for {fastWindow.TotalSeconds:0.#} s; the update is not retried)");
            }
            else
            {
                reconnectTimeout = _options.OtaReconnectTimeout;
            }

            var deadline = DateTime.UtcNow + reconnectTimeout;
            while (DateTime.UtcNow < deadline)
            {
                string? fw;
                bool connected;
                DateTime since;
                lock (_gate)
                {
                    connected = _channel != null;
                    fw = _dongle.FirmwareVersion;
                    since = _connectedSinceUtc;
                }

                // v0.7.3: only a NEW connection counts as "reconnected". After OK the pre-reboot connection
                // stays open for a while (the live 0.7.1 run: OK → disconnect ~5 s later → reconnect +7.4 s). On a
                // SAME-VERSION reinstall that old connection already reports fw == newVersion, so the old condition
                // ("connected && fw == newVersion") declared "dongle reconnected" / "OTA done" right on OK — before the
                // dongle rebooted — and could not tell a rollback from success. Now both "done" and "version_mismatch"
                // require a connection established after the OK (_connectedSinceUtc changed): the new connection with
                // fw == target is the real confirmation; a new connection with another version is a rollback /
                // unchanged firmware. Until then we keep waiting (up to reconnectTimeout → reconnect_timeout).
                if (connected && since != connectedSince)
                {
                    if (string.Equals(fw, newVersion, StringComparison.Ordinal))
                    {
                        if (overWifi)
                        {
                            _log.Info($"OTA over Wi‑Fi: dongle reconnected with fw={fw}; the new firmware is confirmed after the reboot");
                        }

                        _log.Info($"OTA done: dongle reconnected with fw={fw}");
                        FinishOta(runId, s =>
                        {
                            s.Phase = "done";
                            s.Ok = true;
                            s.Percent = 100;
                            s.Detail = "ok";
                        });
                        return;
                    }

                    if (!string.IsNullOrEmpty(fw))
                    {
                        throw new OtaFailedException("version_mismatch", $"dongle reconnected with fw={fw}, expected {newVersion}");
                    }
                }

                // Deliberately not cancellable: AFTER OK the dongle reboots and the abort button is disabled.
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
            }

            throw new OtaFailedException("reconnect_timeout", $"dongle did not reconnect with fw={newVersion} within {reconnectTimeout.TotalSeconds:0.#} s");
        }
        catch (OperationCanceledException)
        {
            _log.Info("OTA aborted by user");
            TrySendOtaFrame(OtaFrames.Abort);
            try
            {
                await WaitOtaFrameAsync(f => f.Type == "ABORTED" || f.Type == "ERR", TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // best effort: the dongle aborts the session on its own 30 s timeout at the latest
            }

            FinishOta(runId, s =>
            {
                s.Phase = "aborted";
                s.Ok = false;
                s.Error = "aborted";
                s.Detail = "user";
            });
        }
        catch (OtaFailedException ex)
        {
            _log.Warn($"OTA failed code={ex.Code} detail={ex.Detail}");
            if (ex.Code is "ack_timeout" or "disconnected" or "begin_timeout" or "end_timeout" or "internal")
            {
                // Make sure the dongle closes the session (the current slot stays intact); best effort.
                TrySendOtaFrame(OtaFrames.Abort);
            }

            FinishOta(runId, s =>
            {
                s.Phase = "failed";
                s.Ok = false;
                s.Error = ex.Code;
                s.Detail = ex.Detail;
            });
        }
        catch (Exception ex)
        {
            _log.Error($"OTA internal error: {ex.GetType().Name}: {ex.Message}");
            TrySendOtaFrame(OtaFrames.Abort);
            FinishOta(runId, s =>
            {
                s.Phase = "failed";
                s.Ok = false;
                s.Error = "internal";
                s.Detail = $"{ex.GetType().Name}: {ex.Message}";
            });
        }
        finally
        {
            bool current;
            lock (_gate)
            {
                current = _otaGeneration == runId;
                if (current)
                {
                    _otaInProgress = false;
                }
            }

            if (current)
            {
                lock (_otaLock)
                {
                    // Only the current session owns the frame channel / abort CTS. A stale run (a new session
                    // started right after the terminal status — review 0.3.0 N1) must not destroy it.
                    _otaFrames = null;
                    if (ReferenceEquals(_otaAbortCts, abortCts))
                    {
                        _otaAbortCts = null;
                    }
                }
            }

            abortCts.Dispose();
        }
    }

    private sealed class OtaTimeoutException : Exception
    {
    }

    private sealed class OtaFailedException : Exception
    {
        public OtaFailedException(string code, string detail)
            : base(detail)
        {
            Code = code;
            Detail = detail;
        }

        public string Code { get; }

        public string Detail { get; }
    }

    // ------------------------------------------------------------------ MAC/adapters cache

    private IReadOnlyList<AdapterInfo> GetAdaptersCached(out string? detectedMac)
    {
        lock (_macLock)
        {
            if (DateTime.UtcNow - _macCacheAtUtc > TimeSpan.FromSeconds(2))
            {
                try
                {
                    var adapters = _options.DetectAdapters?.Invoke() ?? Array.Empty<AdapterInfo>();
                    _cachedAdapters.Clear();
                    _cachedAdapters.AddRange(adapters);
                    _cachedDetectedMac = _cachedAdapters.Count > 0 ? _cachedAdapters[0].Mac : null;
                }
                catch
                {
                    _cachedAdapters.Clear();
                    _cachedDetectedMac = null;
                }

                _macCacheAtUtc = DateTime.UtcNow;
            }

            detectedMac = _cachedDetectedMac;
            return _cachedAdapters.ToList();
        }
    }

    private string? GetDetectedMacCached()
    {
        GetAdaptersCached(out var detected);
        return detected;
    }

    /// <summary>
    /// One power action to execute. Id ties the work item to the currently active action (a newer action or a
    /// cancel invalidates older items); StateOffAlreadySent means STATE OFF was sent when the action was
    /// scheduled; ShutdownDelaySeconds > 0 means shutdown.exe was already started with /t N at scheduling time
    /// and the pending watchdog covers the grace period after the /t deadline (ScheduledDeadlineUtc).
    /// </summary>
    private readonly record struct PowerWorkItem(
        long Id,
        string Action,
        string Source,
        int? Endpoint,
        bool StateOffAlreadySent,
        int ShutdownDelaySeconds,
        DateTime ScheduledDeadlineUtc,
        long StartGeneration);
}
