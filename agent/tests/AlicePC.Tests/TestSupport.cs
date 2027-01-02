using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AlicePC.Agent;
using AlicePC.Config;
using AlicePC.Connectivity;
using AlicePC.Power;
using AlicePC.Protocol;
using AlicePC.SystemIntegration;

namespace AlicePC.Tests;

/// <summary>Temp directory removed on Dispose.</summary>
internal sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "alicepc-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch
        {
            // best effort
        }
    }
}

internal sealed class RecordingLogger : ILogger
{
    private readonly object _lock = new();
    private readonly List<string> _lines = new();

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (_lock)
            {
                return _lines.ToList();
            }
        }
    }

    public string All
    {
        get
        {
            lock (_lock)
            {
                return string.Join("\n", _lines);
            }
        }
    }

    public void Debug(string message) => Add("DEBUG", message);

    public void Info(string message) => Add("INFO", message);

    public void Warn(string message) => Add("WARN", message);

    public void Error(string message) => Add("ERROR", message);

    private void Add(string level, string message)
    {
        lock (_lock)
        {
            _lines.Add($"[{level}] {message}");
        }
    }

    public bool Contains(string fragment)
    {
        lock (_lock)
        {
            return _lines.Any(l => l.Contains(fragment, StringComparison.Ordinal));
        }
    }

    public int Count(string fragment)
    {
        lock (_lock)
        {
            return _lines.Count(l => l.Contains(fragment, StringComparison.Ordinal));
        }
    }
}

/// <summary>Fake power executor for tests: records calls, never performs a real power action.</summary>
internal sealed class RecordingPowerActions : IPowerActions
{
    private readonly object _lock = new();
    private readonly List<string> _actions = new();
    private readonly List<string> _detail = new();
    private readonly List<int> _delays = new();
    private readonly List<string> _aborts = new();

    public string Name => "test-fake";

    public bool IsSimulated => true;

    /// <summary>Optional gate awaited before returning the result (to test busy/duplicate handling).</summary>
    public Task? Gate { get; set; }

    /// <summary>Optional custom result.</summary>
    public Func<string, PowerActionResult>? ResultFactory { get; set; }

    /// <summary>Optional custom result for AbortAsync (shutdown.exe /a in the real implementation).</summary>
    public Func<string, PowerActionResult>? AbortFactory { get; set; }

    /// <summary>Optional gate awaited inside AbortAsync (to hold /a in flight while the countdown ends — N1 test).</summary>
    public Task? AbortGate { get; set; }

    /// <summary>Signalled when a fake action starts executing.</summary>
    public TaskCompletionSource<string> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<string> Actions
    {
        get
        {
            lock (_lock)
            {
                return _actions.ToList();
            }
        }
    }

    public IReadOnlyList<string> Details
    {
        get
        {
            lock (_lock)
            {
                return _detail.ToList();
            }
        }
    }

    /// <summary>Delay (seconds) passed to ExecuteAsync for every recorded action, in call order.</summary>
    public IReadOnlyList<int> Delays
    {
        get
        {
            lock (_lock)
            {
                return _delays.ToList();
            }
        }
    }

    /// <summary>Actions passed to AbortAsync (e.g. "shutdown" for shutdown.exe /a), in call order.</summary>
    public IReadOnlyList<string> Aborts
    {
        get
        {
            lock (_lock)
            {
                return _aborts.ToList();
            }
        }
    }

    public async Task<PowerActionResult> ExecuteAsync(string action, int delaySeconds, CancellationToken ct)
    {
        lock (_lock)
        {
            _actions.Add(action);
            _delays.Add(delaySeconds);
        }

        Started.TrySetResult(action);
        if (Gate != null)
        {
            await Gate.WaitAsync(ct).ConfigureAwait(false);
        }

        var result = ResultFactory?.Invoke(action) ?? new PowerActionResult(true, $"fake {action}");
        lock (_lock)
        {
            _detail.Add(result.Detail);
        }

        return result;
    }

    public async Task<PowerActionResult> AbortAsync(string action, CancellationToken ct)
    {
        lock (_lock)
        {
            _aborts.Add(action);
        }

        if (AbortGate != null)
        {
            await AbortGate.WaitAsync(ct).ConfigureAwait(false);
        }

        var result = AbortFactory?.Invoke(action) ?? new PowerActionResult(true, $"fake abort {action}");
        return result;
    }
}

/// <summary>
/// In-process mock of the AlicePC dongle protocol v2 over a TCP loopback socket (dev/test only).
/// Mirrors the firmware behaviour described in docs/protocol.md.
/// </summary>
internal sealed class MockDongle : IAsyncDisposable
{
    private readonly int _port;
    private readonly object _writeLock = new();
    // v0.5.1: StreamWriter is not thread-safe. The accept loop sends the boot-noise lines while the
    // read loop already answers the agent's HELLO with HELLO+STATE (and later OTA replies), so a rare interleaving
    // could tear a line — the agent then parsed a truncated HELLO without ota=1 and OtaTests failed with
    // ota_unavailable/no_ota. Serialise write+flush so each protocol line reaches the socket intact.
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentQueue<string> _received = new();
    private readonly ConcurrentQueue<string> _rawReceived = new();
    private TcpListener? _listener;
    private TcpClient? _client;
    private StreamWriter? _writer;
    private StreamReader? _reader;
    private CancellationTokenSource _cts = new();
    private Task? _acceptLoop;
    private Task? _readLoop;

    public MockDongle(int port = 0)
    {
        var probe = new TcpListener(IPAddress.Loopback, port);
        probe.Start();
        _port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        _listener = new TcpListener(IPAddress.Loopback, _port);
    }

    public int Port => _port;

    public int ConnectionCount { get; private set; }

    public int HelloCount => _received.Count(l => l.StartsWith("@A|HELLO", StringComparison.Ordinal));

    // dongle state
    public string FirmwareVersion { get; set; } = "0.2.0";
    public int ProtocolVersion { get; set; } = 2;
    public int[] Lamps { get; set; } = { 4, 5, 6 };
    public string Mac { get; set; } = "-";
    public string HidKey { get; set; } = "SPACE";
    public bool WolEnabled { get; set; } = true;
    public bool HidEnabled { get; set; } = true;
    /// <summary>OTA capability: when true HELLO includes ota=1 and the mock accepts @A|OTA|... frames (v0.3.0).</summary>
    public bool Ota { get; set; }
    /// <summary>READY chunk (0.3.0 = 120, 0.3.1 = 128) and optional pipeline window (0.3.1 = 8; 0 = omit → stop-and-wait).</summary>
    public int OtaChunk { get; set; } = 120;
    public int OtaWindow { get; set; }
    public bool Pc { get; set; } = false;
    public bool Pending { get; set; } = false;
    public int Selected { get; set; } = 4;
    public Dictionary<int, bool> LampStates { get; set; } = new() { [4] = true, [5] = false, [6] = false };

    // behaviour switches
    public bool RespondToHello { get; set; } = true;
    public bool RespondToGet { get; set; } = true;
    public bool ApplyConfig { get; set; } = true;
    public string? RejectConfigReason { get; set; }
    public bool WolSentOnTest { get; set; } = true;
    /// <summary>When true the mock ignores @A|TEST|WOL completely (no EV|WAKE) — used for the TEST WOL timeout test.</summary>
    public bool IgnoreTestWol { get; set; }
    public bool SendBootNoiseOnConnect { get; set; } = true;
    /// <summary>v0.7.14: lines sent right after the agent's HELLO and BEFORE the mock's own HELLO+STATE reply —
    /// simulates firmware 0.7.7 flushing its ring journal as soon as it sees journal=1 (inside the agent's handshake
    /// window). Null/empty = the normal mock behaviour (no journal).</summary>
    public IReadOnlyList<string>? JournalOnHello { get; set; }
    public Action<string>? OnCommand { get; set; }

    // v0.4.0 mock Wi‑Fi dongle (all opt-in; defaults keep the 0.3.x TCP-dev mock behaviour):
    /// <summary>NVS Wi‑Fi token. null = firmware without AUTH (TCP accepted without AUTH); "" = network enabled but
    /// no token (AUTH → ERR no_token); 64 hex = AUTH is required and this token is expected.</summary>
    public string? WifiToken { get; set; }
    /// <summary>HELLO net field: true → net=1|net_ver=1; false → net=0|net_ver=0; null → omitted (pre-0.4 firmware).</summary>
    public bool? Net { get; set; }
    public int NetVersion { get; set; } = 1;
    /// <summary>True for the "USB-side" mock: accepts PROVISION and OTA; false = Wi‑Fi session (usb_only for both).</summary>
    public bool AllowProvision { get; set; }
    public string? ProvisionFailReason { get; set; }
    /// <summary>v0.4.1 (N3): swallow PROVISION without any answer (tests the wifiRebind timeout path).</summary>
    public bool ProvisionNoReply { get; set; }
    /// <summary>v0.4.1 (N3): drop the TCP/USB link instead of answering PROVISION (tests the rollback on close).</summary>
    public bool ProvisionDropConnection { get; set; }
    /// <summary>False simulates a dongle on charger power (USB not mounted): HID is unavailable (hid=0).</summary>
    public bool HidAvailable { get; set; } = true;
    public bool UsbMounted { get; set; }
    public string? RejectAuthReason { get; set; }
    // v0.5.0 @A|SELECT behaviour switches:
    /// <summary>When set the mock refuses @A|SELECT with ERR|cmd=SELECT|reason=&lt;value&gt; (bad_arg/internal/not_ready).</summary>
    public string? RejectSelectReason { get; set; }
    /// <summary>Swallow @A|SELECT without any answer (timeout test).</summary>
    public bool SelectNoReply { get; set; }
    /// <summary>Drop the link instead of answering @A|SELECT (link-loss test).</summary>
    public bool SelectDropConnection { get; set; }
    /// <summary>Send SELECT|ok before STATE (both orders are legal; the agent must accept either).</summary>
    public bool SelectOkBeforeState { get; set; }
    /// <summary>Do not send STATE for SELECT (only the ok line) — used to test the "ok with a foreign sel" path.</summary>
    public bool SelectSkipState { get; set; }
    /// <summary>Place this sel into SELECT|ok instead of the requested one (mismatch test).</summary>
    public int? SelectAckSelOverride { get; set; }
    public int SelectCount => _received.Count(l => l.StartsWith("@A|SELECT|", StringComparison.Ordinal));
    // v0.6.0 @A|PAIR / @A|RESET behaviour (defaults: a 0.6.0 dongle that is paired and has no open window):
    /// <summary>False simulates firmware 0.5.0: PAIR/RESET answer ERR|cmd=…|reason=unknown_cmd.</summary>
    public bool PairingSupported { get; set; } = true;
    public bool Commissioned { get; set; } = true;
    public int Fabrics { get; set; } = 1;
    public bool PairingWindow { get; set; }
    public int PairingWindowRemaining { get; set; }
    /// <summary>Refuse @A|PAIR|OPEN with ERR|cmd=PAIR|reason=&lt;value&gt; (e.g. internal).</summary>
    public string? RejectPairOpenReason { get; set; }
    /// <summary>Refuse @A|RESET|PAIRING/FULL with ERR|cmd=RESET|reason=&lt;value&gt; (e.g. nvs, internal).</summary>
    public string? RejectResetReason { get; set; }
    /// <summary>Swallow @A|PAIR without an answer (status timeout test).</summary>
    public bool PairNoReply { get; set; }
    /// <summary>Drop the link instead of answering @A|RESET (ack lost before the reboot test).</summary>
    public bool ResetDropConnection { get; set; }
    /// <summary>Simulate the firmware's USB-only rule for @A|RESET|FULL (ERR|cmd=RESET|reason=usb_only).</summary>
    public bool FullResetUsbOnly { get; set; }
    public int PairCount => _received.Count(l => l.StartsWith("@A|PAIR", StringComparison.Ordinal));
    public int ResetCount => _received.Count(l => l.StartsWith("@A|RESET|", StringComparison.Ordinal));
    public string? LastResetKind { get; private set; }
    /// <summary>Accept the client proof but answer ERR bad_auth (tests the post-proof failure path).</summary>
    public bool RejectAuthAtProof { get; set; }
    public int AuthOkCount { get; private set; }
    public int AuthFailCount { get; private set; }
    public int AuthConnectCount { get; private set; }
    public int ProofReceivedCount { get; private set; }
    public string? ProvisionedToken { get; private set; }
    public int ProvisionCount => _received.Count(l => l.StartsWith("@A|PROVISION|", StringComparison.Ordinal));

    private readonly object _authLock = new();
    private DateTime _authBlockedUntilUtc = DateTime.MinValue;

    // OTA behaviour switches (tests)
    public string? OtaBeginError { get; set; }
    public int OtaBeginRollbackPending { get; set; }
    public string? OtaEndError { get; set; }
    /// <summary>Accept this many DATA frames without sending ACK (the agent retries the same seq; duplicate gets ACK).</summary>
    public int OtaDropAcks { get; set; }
    /// <summary>Never ACK DATA and never advance the session (agent retries, then ABORTs).</summary>
    public bool OtaStallData { get; set; }
    /// <summary>When false, OK is sent but the reboot keeps the old FirmwareVersion (simulates a rollback).</summary>
    public bool OtaChangeVersion { get; set; } = true;
    // v0.7.3: the firmware the mock "boots" with after an OTA OK (null = the image version). Models a
    // rollback of a same-version reinstall: the NEW connection comes back with a different firmware than the target.
    public string? OtaRebootVersion { get; set; }
    public int OtaRebootDelayMs { get; set; } = 120;
    /// <summary>v0.3.1: specific accepted seqs whose ACK is dropped (cumulative-ACK tests: first/middle/last seq of a
    /// batch, all ACKs of a batch, last batch). The frame is accepted/written; only the ACK is lost.</summary>
    public HashSet<int> OtaDropAckSeqs { get; } = new();
    /// <summary>v0.3.1: deliver the ACKs of each window batch in reverse order (out-of-order ACK test).</summary>
    public bool OtaReverseAcksInBatch { get; set; }
    /// <summary>v0.3.1: place a wrong sha256 into OK (agent-side N6 verification test).</summary>
    public string? OtaOkShaOverride { get; set; }
    /// <summary>v0.3.1: place a wrong size into OK (agent-side N6 verification test).</summary>
    public long? OtaOkSizeOverride { get; set; }
    /// <summary>v0.3.2: delay the OK response after END (keeps the agent in phase "end" for the N7 abort test).</summary>
    public int OtaEndDelayMs { get; set; }
    // v0.7.0: Wi-Fi OTA (AUTH-TCP) — firmware 0.7.0 accepts the same OTA frames over TCP.
    /// <summary>True: OTA over an AUTH'd Wi-Fi session is accepted (firmware 0.7.0). Default false keeps the old
    /// firmware rule: @A|ERR|cmd=OTA|reason=usb_only over Wi-Fi.</summary>
    public bool OtaOverWifi { get; set; }
    /// <summary>Send the OLD-firmware non-OTA error frame <c>@A|ERR|cmd=OTA|reason=usb_only</c> for BEGIN (tests the
    /// agent's mapping of that frame to a clear usb_only error instead of a begin timeout).</summary>
    public bool OtaBeginLegacyUsbOnly { get; set; }
    /// <summary>Swallow BEGIN without any answer (Wi-Fi OTA begin-timeout test).</summary>
    public bool OtaNoReplyToBegin { get; set; }
    /// <summary>Drop the connection when this DATA seq arrives (link loss mid-OTA over Wi-Fi; the dongle aborts the
    /// session and keeps the current slot; a manual retry starts from BEGIN).</summary>
    public int? OtaDropAtDataSeq { get; set; }
    /// <summary>After OK + reboot delay, refuse new connections for this many ms (the dongle is rebooting / Wi-Fi is
    /// coming up: discovery/TCP are not ready yet). 0 = accept immediately.</summary>
    public int OtaRefuseConnectMs { get; set; }

    private DateTime _otaRefuseUntilUtc = DateTime.MinValue;

    private bool _otaActive;
    private long _otaSize;
    private string _otaSha = string.Empty;
    private string _otaVersion = string.Empty;
    private int _otaNextSeq;
    private int _otaDroppedAcksLeft;
    private readonly MemoryStream _otaBuffer = new();
    private readonly List<int> _otaPendingAcks = new();
    private readonly List<int> _otaAckOrder = new();

    /// <summary>v0.3.1: sequence of ACK values sent to the agent (for the reverse-order ACK test).</summary>
    public IReadOnlyList<int> OtaAckOrder => _otaAckOrder.ToList();

    public IReadOnlyList<string> Received => _received.ToList();

    public IReadOnlyList<string> RawReceived => _rawReceived.ToList();

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _listener ??= new TcpListener(IPAddress.Loopback, _port);
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    /// <summary>Stops accepting new connections (existing connection stays unless CloseConnection).</summary>
    public void StopListening()
    {
        try
        {
            _cts.Cancel();
        }
        catch
        {
            // ignore
        }

        try
        {
            _listener?.Stop();
        }
        catch
        {
            // ignore
        }

        _listener = null;
    }

    /// <summary>Closes the current connection (simulates unplug/reboot of the dongle).</summary>
    public void CloseConnection()
    {
        lock (_writeLock)
        {
            try
            {
                _writer?.Dispose();
            }
            catch
            {
                // ignore
            }

            _writer = null;
            try
            {
                _client?.Close();
            }
            catch
            {
                // ignore
            }

            _client = null;
            _reader = null;
        }
    }

    public async Task SendLineAsync(string line)
    {
        StreamWriter? writer;
        lock (_writeLock)
        {
            writer = _writer;
        }

        if (writer == null)
        {
            return;
        }

        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            try
            {
                await writer.WriteLineAsync(line).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
            }
            catch
            {
                // connection may be gone
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public Task SendHelloAsync()
    {
        var mac = string.IsNullOrEmpty(Mac) || Mac == "-" ? "-" : Mac;
        var lamps = string.Join(",", Lamps);
        var net = Net is bool n ? $"|net={(n ? 1 : 0)}|net_ver={(n ? NetVersion : 0)}" : string.Empty;
        return SendLineAsync($"@A|HELLO|fw={FirmwareVersion}|proto={ProtocolVersion}|lamps={lamps}|wol=1|mac={mac}|hid={HidKey}|wol_enabled={(WolEnabled ? 1 : 0)}|hid_enabled={(HidEnabled ? 1 : 0)}{(Ota ? "|ota=1" : string.Empty)}{net}");
    }

    public Task SendStateAsync()
    {
        var lamps = string.Join(",", Lamps.Select(ep => $"{ep}:{(LampStates.TryGetValue(ep, out var on) && on ? 1 : 0)}"));
        return SendLineAsync($"@A|STATE|pc={(Pc ? 1 : 0)}|pending={(Pending ? 1 : 0)}|sel={Selected}|lamps={lamps}");
    }

    public async Task SendHelloAndStateAsync()
    {
        await SendHelloAsync().ConfigureAwait(false);
        await SendStateAsync().ConfigureAwait(false);
    }

    /// <summary>Simulates the user selecting a lamp in Yandex: radio group + STATE.</summary>
    public async Task SelectAsync(int endpoint)
    {
        Selected = endpoint;
        Pending = false;
        foreach (var ep in Lamps)
        {
            LampStates[ep] = ep == endpoint;
        }

        if (LampStates.TryGetValue(endpoint, out _))
        {
            LampStates[endpoint] = true;
        }

        await SendStateAsync().ConfigureAwait(false);
    }

    /// <summary>Simulates Yandex turning the main device Off: pc=0 + EV MAIN_OFF + STATE.</summary>
    public async Task SendMainOffAsync(int? endpoint = null)
    {
        var sel = endpoint ?? Selected;
        Selected = sel;
        Pc = false;
        Pending = false;
        await SendLineAsync($"@A|EV|MAIN_OFF|sel={sel}").ConfigureAwait(false);
        await SendStateAsync().ConfigureAwait(false);
    }

    public Task SendFactoryResetAsync(string reason = "button") =>
        SendLineAsync($"@A|EV|FACTORY_RESET|reason={reason}");

    public Task SendWakeAsync(bool wol, bool hid, bool hidMounted, string reason) =>
        SendLineAsync($"@A|EV|WAKE|wol={(wol ? 1 : 0)}|hid={(hid ? 1 : 0)}|hid_mounted={(hidMounted ? 1 : 0)}|reason={reason}");

    public Task SendErrAsync(string cmd, string reason) =>
        SendLineAsync($"@A|ERR|cmd={cmd}|reason={reason}");

    public async Task<bool> WaitForAsync(Func<IReadOnlyList<string>, bool> predicate, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate(Received))
            {
                return true;
            }

            await Task.Delay(15).ConfigureAwait(false);
        }

        return predicate(Received);
    }

    public async Task<bool> WaitForCountAsync(string fragment, int count, int timeoutMs = 4000) =>
        await WaitForAsync(lines => lines.Count(l => l.StartsWith(fragment, StringComparison.Ordinal)) >= count, timeoutMs).ConfigureAwait(false);

    private async Task SendOtaAckAsync(int seq)
    {
        _otaAckOrder.Add(seq);
        await SendLineAsync($"@A|OTA|ACK|{seq}").ConfigureAwait(false);
    }

    private async Task FlushOtaPendingAcksAsync()
    {
        for (var i = _otaPendingAcks.Count - 1; i >= 0; i--)
        {
            await SendOtaAckAsync(_otaPendingAcks[i]).ConfigureAwait(false);
        }

        _otaPendingAcks.Clear();
    }

    /// <summary>
    /// OTA protocol mock (v0.3.0, updated in v0.3.1 for review 0.3.0 M1): BEGIN/READY, DATA/ACK, END/OK (then
    /// "reboot": the version changes and the connection is closed so the agent reconnects), ABORT/ABORTED, ERR.
    /// Firmware-0.3.1 semantics are kept honestly: FIFO acceptance in seq order, per-frame ACK, a duplicate of the
    /// LAST accepted seq is re-ACKed without writing, any other duplicate/out-of-order seq → ERR bad_seq. Test
    /// switches add lost ACKs per seq and reverse-order ACK delivery.
    /// </summary>
    private async Task HandleOtaAsync(string[] tokens)
    {
        // v0.4.0: OTA over the Wi‑Fi transport is refused by firmware 0.5.0–0.6.0 (USB only).
        // v0.7.0: firmware 0.7.0 accepts the same OTA frames over AUTH-TCP (OtaOverWifi = true).
        if (WifiToken != null && !AllowProvision && !OtaOverWifi)
        {
            await SendLineAsync("@A|ERR|cmd=OTA|reason=usb_only").ConfigureAwait(false);
            return;
        }

        if (tokens.Length < 3)
        {
            await SendLineAsync("@A|OTA|ERR|code=bad_arg").ConfigureAwait(false);
            return;
        }

        var sub = tokens[2];
        switch (sub)
        {
            case "BEGIN":
            {
                if (OtaBeginLegacyUsbOnly)
                {
                    // Old firmware over TCP: @A|ERR|cmd=OTA|reason=usb_only (NOT an @A|OTA|… frame).
                    await SendLineAsync("@A|ERR|cmd=OTA|reason=usb_only").ConfigureAwait(false);
                    return;
                }

                if (OtaNoReplyToBegin)
                {
                    return;
                }

                var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                for (var i = 3; i < tokens.Length; i++)
                {
                    var eq = tokens[i].IndexOf('=');
                    if (eq > 0)
                    {
                        fields[tokens[i][..eq]] = tokens[i][(eq + 1)..];
                    }
                }

                if (OtaBeginRollbackPending > 0)
                {
                    OtaBeginRollbackPending--;
                    await SendLineAsync("@A|OTA|ERR|code=rollback_pending").ConfigureAwait(false);
                    return;
                }

                if (!Ota)
                {
                    await SendLineAsync("@A|OTA|ERR|code=unavailable").ConfigureAwait(false);
                    return;
                }

                if (OtaBeginError != null)
                {
                    await SendLineAsync($"@A|OTA|ERR|code={OtaBeginError}").ConfigureAwait(false);
                    return;
                }

                if (_otaActive)
                {
                    await SendLineAsync("@A|OTA|ERR|code=busy").ConfigureAwait(false);
                    return;
                }

                if (!fields.TryGetValue("size", out var sizeText) || !long.TryParse(sizeText, out var size) || size <= 0 ||
                    !fields.TryGetValue("sha256", out var sha) || sha.Length != 64 ||
                    !fields.TryGetValue("version", out var version) || version.Length == 0)
                {
                    await SendLineAsync("@A|OTA|ERR|code=bad_arg").ConfigureAwait(false);
                    return;
                }

                _otaActive = true;
                _otaSize = size;
                _otaSha = sha.ToLowerInvariant();
                _otaVersion = version;
                _otaNextSeq = 0;
                _otaDroppedAcksLeft = OtaDropAcks;
                _otaBuffer.SetLength(0);
                _otaPendingAcks.Clear();
                _otaAckOrder.Clear();
                await SendLineAsync($"@A|OTA|READY|chunk={OtaChunk}|slot=ota_1{(OtaWindow > 0 ? $"|window={OtaWindow}" : string.Empty)}").ConfigureAwait(false);
                break;
            }

            case "DATA":
            {
                if (!_otaActive)
                {
                    await SendLineAsync("@A|OTA|ERR|code=not_started").ConfigureAwait(false);
                    return;
                }

                if (tokens.Length < 5 || !int.TryParse(tokens[3], out var seq))
                {
                    await SendLineAsync("@A|OTA|ERR|code=bad_arg").ConfigureAwait(false);
                    return;
                }

                if (seq == _otaNextSeq - 1)
                {
                    // Duplicate after a lost ACK: repeat the ACK without writing again.
                    await SendOtaAckAsync(seq).ConfigureAwait(false);
                    return;
                }

                if (seq != _otaNextSeq)
                {
                    await SendLineAsync($"@A|OTA|ERR|code=bad_seq|seq={seq}").ConfigureAwait(false);
                    return;
                }

                if (OtaStallData)
                {
                    // Simulate a silent link: neither accept nor ACK; the agent times out and ABORTs.
                    return;
                }

                if (OtaDropAtDataSeq is int dropSeq && seq == dropSeq)
                {
                    // v0.7.0: link loss mid-OTA (e.g. USB plugged in or Wi-Fi dropped): close the TCP connection; the
                    // firmware aborts the network OTA and keeps the current slot.
                    _otaActive = false;
                    _otaBuffer.SetLength(0);
                    CloseConnection();
                    return;
                }

                byte[] data;
                try
                {
                    data = Convert.FromBase64String(tokens[4]);
                }
                catch (FormatException)
                {
                    await SendLineAsync("@A|OTA|ERR|code=bad_b64").ConfigureAwait(false);
                    return;
                }

                if (data.Length > OtaChunk)
                {
                    await SendLineAsync($"@A|OTA|ERR|code=chunk_too_big|seq={seq}").ConfigureAwait(false);
                    return;
                }

                if (_otaBuffer.Length + data.Length > _otaSize)
                {
                    await SendLineAsync($"@A|OTA|ERR|code=size_overflow|seq={seq}").ConfigureAwait(false);
                    return;
                }

                _otaBuffer.Write(data, 0, data.Length);
                _otaNextSeq++;
                if (_otaDroppedAcksLeft > 0)
                {
                    _otaDroppedAcksLeft--;
                    // Accepted but no ACK: the agent retries the same seq and gets the ACK via the duplicate branch.
                    return;
                }

                if (OtaDropAckSeqs.Contains(seq))
                {
                    // Accepted and written, only this ACK is lost; the agent must tolerate it via cumulative ACKs.
                    return;
                }

                if (OtaReverseAcksInBatch && OtaWindow > 0)
                {
                    // Out-of-order ACK delivery: collect a window batch and send its ACKs in reverse order.
                    _otaPendingAcks.Add(seq);
                    if (_otaPendingAcks.Count >= OtaWindow)
                    {
                        await FlushOtaPendingAcksAsync().ConfigureAwait(false);
                    }

                    break;
                }

                await SendOtaAckAsync(seq).ConfigureAwait(false);
                break;
            }

            case "END":
            {
                if (!_otaActive)
                {
                    await SendLineAsync("@A|OTA|ERR|code=not_started").ConfigureAwait(false);
                    return;
                }

                _otaActive = false;
                await FlushOtaPendingAcksAsync().ConfigureAwait(false);
                if (OtaEndError != null)
                {
                    await SendLineAsync($"@A|OTA|ERR|code={OtaEndError}").ConfigureAwait(false);
                    return;
                }

                if (_otaBuffer.Length != _otaSize)
                {
                    await SendLineAsync("@A|OTA|ERR|code=size_mismatch").ConfigureAwait(false);
                    return;
                }

                var actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(_otaBuffer.ToArray())).ToLowerInvariant();
                if (actual != _otaSha)
                {
                    await SendLineAsync("@A|OTA|ERR|code=sha_mismatch").ConfigureAwait(false);
                    return;
                }

                var targetVersion = _otaVersion;
                if (OtaEndDelayMs > 0)
                {
                    // Accepted END; the dongle is "validating" before OK — the agent is in phase "end" (not abortable).
                    await Task.Delay(OtaEndDelayMs).ConfigureAwait(false);
                }

                var okSha = OtaOkShaOverride ?? _otaSha;
                var okSize = OtaOkSizeOverride ?? _otaSize;
                await SendLineAsync($"@A|OTA|OK|size={okSize}|sha256={okSha}|slot=ota_1|version={targetVersion}|reboot=1").ConfigureAwait(false);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(OtaRebootDelayMs).ConfigureAwait(false);
                    if (OtaChangeVersion)
                    {
                        FirmwareVersion = OtaRebootVersion ?? targetVersion;
                    }

                    if (OtaRefuseConnectMs > 0)
                    {
                        // The dongle is rebooting / rejoining Wi-Fi: TCP is not ready for a while (new connections are
                        // accepted and closed at once → the agent's discovery/TCP attempts fail and retry).
                        _otaRefuseUntilUtc = DateTime.UtcNow.AddMilliseconds(OtaRefuseConnectMs);
                    }

                    Pc = false;
                    Pending = false;
                    CloseConnection();
                });
                break;
            }

            case "ABORT":
            {
                if (_otaActive)
                {
                    _otaActive = false;
                    _otaBuffer.SetLength(0);
                    _otaPendingAcks.Clear();
                    await SendLineAsync("@A|OTA|ABORTED").ConfigureAwait(false);
                }
                else
                {
                    await SendLineAsync("@A|OTA|ERR|code=not_started").ConfigureAwait(false);
                }

                break;
            }

            default:
                await SendLineAsync("@A|OTA|ERR|code=bad_arg").ConfigureAwait(false);
                break;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                var listener = _listener;
                if (listener == null)
                {
                    break;
                }

                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                continue;
            }

            if (DateTime.UtcNow < _otaRefuseUntilUtc)
            {
                // v0.7.0: after an OTA reboot the dongle is not on the network yet — drop the connection at once.
                try
                {
                    client.Close();
                }
                catch
                {
                    // ignore
                }

                continue;
            }

            lock (_writeLock)
            {
                try
                {
                    _client?.Close();
                }
                catch
                {
                    // ignore
                }

                _client = client;
                var stream = client.GetStream();
                _reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
                _writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = false };
            }

            ConnectionCount++;
            if (WifiToken != null && !AllowProvision)
            {
                // v0.4.0: AUTH-enabled mock (net_ver=1 dongle): the handshake runs before any protocol command.
                // AllowProvision=true marks the "USB-side" mock: PROVISION writes WifiToken (NVS) there, but USB
                // itself is not an AUTH link — a reconnecting USB client must not be asked for AUTH (v0.4.1 fix).
                StreamReader? authReader;
                StreamWriter? authWriter;
                lock (_writeLock)
                {
                    authReader = _reader;
                    authWriter = _writer;
                }

                var authed = authReader != null && authWriter != null && await TryAuthenticateAsync(authReader, authWriter, ct).ConfigureAwait(false);
                if (!authed)
                {
                    // Let the client read the final ERR frame before the socket closes (the firmware closes right
                    // after sending it; closing instantly in-process can race with the peer's read).
                    await Task.Delay(60, ct).ConfigureAwait(false);
                    CloseConnection();
                    continue;
                }
            }

            _readLoop = Task.Run(() => ReadLoopAsync(client, ct), CancellationToken.None);

            if (SendBootNoiseOnConnect)
            {
                // Non-protocol dongle log lines (must be filtered by the agent, not parsed as protocol).
                await SendLineAsync("I (123) alice: mock dongle boot, ESP_LOG noise line").ConfigureAwait(false);
                await SendLineAsync("W (124) alice: пример лога с кириллицей и 中文 символами").ConfigureAwait(false);
            }
        }
    }

    private async Task ReadLoopAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                StreamReader? reader;
                lock (_writeLock)
                {
                    reader = ReferenceEquals(_client, client) ? _reader : null;
                }

                if (reader == null)
                {
                    break;
                }

                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null)
                {
                    break;
                }

                _rawReceived.Enqueue(line);
                if (!line.StartsWith("@A|", StringComparison.Ordinal))
                {
                    continue;
                }

                _received.Enqueue(line);
                try
                {
                    OnCommand?.Invoke(line);
                }
                catch
                {
                    // test hook must not break the mock
                }

                await HandleCommandAsync(line).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
        catch (IOException)
        {
            // connection closed
        }
        catch (ObjectDisposedException)
        {
            // connection closed
        }
    }

    /// <summary>Server side of the 0.4.x AUTH handshake (mirrors firmware alice_net.c) for the mock dongle.</summary>
    private async Task<bool> TryAuthenticateAsync(StreamReader reader, StreamWriter writer, CancellationToken ct)
    {
        lock (_authLock)
        {
            AuthConnectCount++;
            if (_authBlockedUntilUtc > DateTime.UtcNow)
            {
                return false; // rate-limited: silent close (firmware accepts and closes without a frame)
            }
        }

        if (UsbMounted)
        {
            await WriteAuthLineAsync(writer, "@A|ERR|cmd=AUTH|reason=usb_priority").ConfigureAwait(false);
            return false;
        }

        if (RejectAuthReason != null)
        {
            await WriteAuthLineAsync(writer, $"@A|ERR|cmd=AUTH|reason={RejectAuthReason}").ConfigureAwait(false);
            return false;
        }

        var token = WifiToken;
        if (string.IsNullOrEmpty(token) || !WifiAuth.IsValidTokenHex(token))
        {
            await WriteAuthLineAsync(writer, "@A|ERR|cmd=AUTH|reason=no_token").ConfigureAwait(false);
            return false;
        }

        var first = await ReadAuthLineAsync(reader, ct).ConfigureAwait(false);
        if (first == null || !first.StartsWith("@A|AUTH|", StringComparison.Ordinal) || ParseFields(first.Split('|').ToList(), 0).TryGetValue("proof", out _))
        {
            await WriteAuthLineAsync(writer, "@A|ERR|cmd=AUTH|reason=bad_arg").ConfigureAwait(false);
            return false;
        }

        var fields = ParseFields(first.Split('|').ToList(), 0);
        if (!fields.TryGetValue("ver", out var ver) || ver != "1" ||
            !fields.TryGetValue("nonce", out var clientNonce) || clientNonce.Length != 32 || clientNonce.Any(ch => !Uri.IsHexDigit(ch)))
        {
            await WriteAuthLineAsync(writer, "@A|ERR|cmd=AUTH|reason=bad_arg").ConfigureAwait(false);
            return false;
        }

        var serverNonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var serverProof = WifiAuth.ServerProofHex(token, clientNonce, serverNonce);
        await WriteAuthLineAsync(writer, $"@A|AUTH|ver=1|challenge={serverNonce}|server_proof={serverProof}").ConfigureAwait(false);

        var second = await ReadAuthLineAsync(reader, ct).ConfigureAwait(false);
        if (second == null || !second.StartsWith("@A|AUTH|", StringComparison.Ordinal))
        {
            await WriteAuthLineAsync(writer, "@A|ERR|cmd=AUTH|reason=bad_arg").ConfigureAwait(false);
            return false;
        }

        var proofFields = ParseFields(second.Split('|').ToList(), 0);
        if (!proofFields.TryGetValue("proof", out var proof) || proof.Length != 64 || proof.Any(ch => !Uri.IsHexDigit(ch)))
        {
            await WriteAuthLineAsync(writer, "@A|ERR|cmd=AUTH|reason=bad_arg").ConfigureAwait(false);
            return false;
        }

        ProofReceivedCount++;
        var expected = WifiAuth.ClientProofHex(token, clientNonce, serverNonce);
        if (RejectAuthAtProof || !WifiAuth.FixedTimeHexEquals(expected, proof))
        {
            lock (_authLock)
            {
                AuthFailCount++;
            }

            await WriteAuthLineAsync(writer, "@A|ERR|cmd=AUTH|reason=bad_auth").ConfigureAwait(false);
            return false;
        }

        lock (_authLock)
        {
            AuthOkCount++;
        }

        await WriteAuthLineAsync(writer, "@A|AUTH|ok|ver=1").ConfigureAwait(false);
        return true;
    }

    private async Task WriteAuthLineAsync(StreamWriter writer, string line)
    {
        try
        {
            await writer.WriteLineAsync(line).ConfigureAwait(false);
            await writer.FlushAsync().ConfigureAwait(false);
        }
        catch
        {
            // connection may be gone
        }
    }

    private static async Task<string?> ReadAuthLineAsync(StreamReader reader, CancellationToken ct)
    {
        try
        {
            return await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, string> ParseFields(IReadOnlyList<string> tokens, int start)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = start; i < tokens.Count; i++)
        {
            var eq = tokens[i].IndexOf('=');
            if (eq > 0 && eq < tokens[i].Length - 1)
            {
                fields[tokens[i][..eq]] = tokens[i][(eq + 1)..];
            }
        }

        return fields;
    }

    private async Task HandleCommandAsync(string line)
    {
        var tokens = line.Split('|');
        if (tokens.Length < 2)
        {
            return;
        }

        switch (tokens[1])
        {
            case "HELLO":
                if (JournalOnHello is { Count: > 0 })
                {
                    foreach (var journalLine in JournalOnHello)
                    {
                        await SendLineAsync(journalLine).ConfigureAwait(false);
                    }
                }

                if (RespondToHello)
                {
                    await SendHelloAndStateAsync().ConfigureAwait(false);
                }

                break;
            case "GET":
                if (RespondToGet)
                {
                    await SendHelloAndStateAsync().ConfigureAwait(false);
                }

                break;
            case "STATE":
            {
                var on = tokens.Length >= 3 && tokens[2] == "ON";
                var changed = Pc != on || Pending;
                Pc = on;
                Pending = false;
                if (changed)
                {
                    await SendStateAsync().ConfigureAwait(false);
                }

                break;
            }
            case "SELECT":
            {
                // v0.5.0: firmware 0.5.0 @A|SELECT|sel=<4|5|6>. Success: STATE|…|sel=N + SELECT|ok|sel=N
                // (either order), pc/pending unchanged. Invalid arg: ERR|cmd=SELECT|reason=bad_arg.
                var fields = ParseFields(tokens, 2);
                if (!fields.TryGetValue("sel", out var selText) || !int.TryParse(selText, out var sel) || sel is not (4 or 5 or 6))
                {
                    await SendErrAsync("SELECT", "bad_arg").ConfigureAwait(false);
                    break;
                }

                if (RejectSelectReason != null)
                {
                    await SendErrAsync("SELECT", RejectSelectReason).ConfigureAwait(false);
                    break;
                }

                if (SelectDropConnection)
                {
                    CloseConnection();
                    break;
                }

                if (SelectNoReply)
                {
                    break;
                }

                Selected = sel;
                foreach (var ep in Lamps)
                {
                    LampStates[ep] = ep == sel;
                }

                var ackSel = SelectAckSelOverride ?? sel;
                if (SelectOkBeforeState)
                {
                    await SendLineAsync($"@A|SELECT|ok|sel={ackSel}").ConfigureAwait(false);
                }

                if (!SelectSkipState)
                {
                    await SendStateAsync().ConfigureAwait(false);
                }

                if (!SelectOkBeforeState)
                {
                    await SendLineAsync($"@A|SELECT|ok|sel={ackSel}").ConfigureAwait(false);
                }

                break;
            }
            case "PAIR":
            {
                // v0.6.0: @A|PAIR (or |GET) → PAIR|state|commissioned=…|fabrics=…|window=…|remaining=…;
                // |OPEN → PAIR|ok|window=1|remaining=…; |CLOSE → PAIR|ok|window=0|remaining=0; unknown → bad_arg.
                // Firmware 0.5.0: ERR|cmd=PAIR|reason=unknown_cmd.
                var sub = tokens.Length >= 3 ? tokens[2].Trim().ToUpperInvariant() : "GET";
                if (!PairingSupported)
                {
                    await SendErrAsync("PAIR", "unknown_cmd").ConfigureAwait(false);
                    break;
                }

                if (PairNoReply)
                {
                    break;
                }

                if (sub == "GET")
                {
                    var remaining = PairingWindow ? Math.Max(0, PairingWindowRemaining) : 0;
                    await SendLineAsync($"@A|PAIR|state|commissioned={(Commissioned ? 1 : 0)}|fabrics={Fabrics}|window={(PairingWindow ? 1 : 0)}|remaining={remaining}").ConfigureAwait(false);
                    break;
                }

                if (sub == "OPEN")
                {
                    if (RejectPairOpenReason != null)
                    {
                        await SendErrAsync("PAIR", RejectPairOpenReason).ConfigureAwait(false);
                        break;
                    }

                    if (!PairingWindow)
                    {
                        PairingWindow = true;
                        PairingWindowRemaining = 900;
                    }

                    await SendLineAsync($"@A|PAIR|ok|window=1|remaining={PairingWindowRemaining}").ConfigureAwait(false);
                    break;
                }

                if (sub == "CLOSE")
                {
                    PairingWindow = false;
                    PairingWindowRemaining = 0;
                    await SendLineAsync("@A|PAIR|ok|window=0|remaining=0").ConfigureAwait(false);
                    break;
                }

                await SendErrAsync("PAIR", "bad_arg").ConfigureAwait(false);
                break;
            }
            case "RESET":
            {
                // v0.6.0: @A|RESET|PAIRING (Matter reset; alice_agent/settings/wifi_token kept) or
                // @A|RESET|FULL (Matter + alice_agent + wifi_token + settings; USB only; like a new board).
                // Confirmation before the reboot: RESET|ok|kind=…|reboot=1. Errors: unknown_cmd (0.5.0), bad_arg,
                // usb_only (FULL over TCP), nvs (erase failed: nothing reset), internal.
                var kind = tokens.Length >= 3 ? tokens[2].Trim().ToLowerInvariant() : string.Empty;
                if (!PairingSupported)
                {
                    await SendErrAsync("RESET", "unknown_cmd").ConfigureAwait(false);
                    break;
                }

                if (kind is not ("pairing" or "full"))
                {
                    await SendErrAsync("RESET", "bad_arg").ConfigureAwait(false);
                    break;
                }

                if (kind == "full" && FullResetUsbOnly)
                {
                    await SendErrAsync("RESET", "usb_only").ConfigureAwait(false);
                    break;
                }

                if (RejectResetReason != null)
                {
                    await SendErrAsync("RESET", RejectResetReason).ConfigureAwait(false);
                    break;
                }

                if (ResetDropConnection)
                {
                    CloseConnection();
                    break;
                }

                LastResetKind = kind;
                Commissioned = false;
                Fabrics = 0;
                PairingWindow = true;
                PairingWindowRemaining = 900;
                if (kind == "full")
                {
                    // alice_agent / settings / wifi_token wiped: the dongle behaves like a new board.
                    Selected = 4;
                    Mac = "-";
                    HidKey = "SPACE";
                    ProvisionedToken = null;
                }

                await SendLineAsync($"@A|RESET|ok|kind={kind}|reboot=1").ConfigureAwait(false);
                break;
            }
            case "CONFIG":
            {
                var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                for (var i = 2; i < tokens.Length; i++)
                {
                    var eq = tokens[i].IndexOf('=');
                    if (eq > 0)
                    {
                        fields[tokens[i][..eq]] = tokens[i][(eq + 1)..];
                    }
                }

                if (!ApplyConfig)
                {
                    break;
                }

                if (RejectConfigReason != null)
                {
                    await SendErrAsync("CONFIG", RejectConfigReason).ConfigureAwait(false);
                    break;
                }

                if (fields.TryGetValue("WOL_MAC", out var macField))
                {
                    if (!ProtocolValues.TryNormalizeMac(macField, out var mac) || mac.Length != 12)
                    {
                        await SendErrAsync("CONFIG", "bad_mac").ConfigureAwait(false);
                        break;
                    }

                    Mac = mac;
                }

                if (fields.TryGetValue("HID_KEY", out var hidField))
                {
                    if (!ProtocolValues.TryNormalizeHidKey(hidField, out var key))
                    {
                        await SendErrAsync("CONFIG", "bad_key").ConfigureAwait(false);
                        break;
                    }

                    HidKey = key;
                }

                if (fields.TryGetValue("WOL_ENABLED", out var wolField))
                {
                    WolEnabled = wolField == "1";
                }

                if (fields.TryGetValue("HID_ENABLED", out var hidEnabledField))
                {
                    HidEnabled = hidEnabledField == "1";
                }

                await SendLineAsync($"@A|CONFIG|ok|wol=1|mac={(string.IsNullOrEmpty(Mac) ? "-" : Mac)}|hid={HidKey}|wol_enabled={(WolEnabled ? 1 : 0)}|hid_enabled={(HidEnabled ? 1 : 0)}").ConfigureAwait(false);
                break;
            }

            case "OTA":
                await HandleOtaAsync(tokens).ConfigureAwait(false);
                break;
            case "PROVISION":
            {
                // v0.4.0: token provisioning is USB-only; over the Wi‑Fi session the dongle answers usb_only.
                if (!AllowProvision)
                {
                    await SendErrAsync("PROVISION", "usb_only").ConfigureAwait(false);
                    break;
                }

                if (ProvisionFailReason != null)
                {
                    await SendErrAsync("PROVISION", ProvisionFailReason).ConfigureAwait(false);
                    break;
                }

                if (ProvisionDropConnection)
                {
                    // Simulates a USB/link loss right after the dongle received the new token: no answer, link gone.
                    CloseConnection();
                    break;
                }

                if (ProvisionNoReply)
                {
                    break;
                }

                var fields = ParseFields(tokens, 2);
                if (!fields.TryGetValue("TOKEN", out var tokenValue) || !WifiAuth.IsValidTokenHex(tokenValue.ToLowerInvariant()))
                {
                    await SendErrAsync("PROVISION", "bad_arg").ConfigureAwait(false);
                    break;
                }

                lock (_authLock)
                {
                    ProvisionedToken = tokenValue.ToLowerInvariant();
                    WifiToken = ProvisionedToken;
                }

                var netOk = Net == true;
                await SendLineAsync($"@A|PROVISION|ok|net={(netOk ? 1 : 0)}|net_ver={(netOk ? NetVersion : 0)}|token=1").ConfigureAwait(false);
                break;
            }
            case "TEST":
            {
                var what = tokens.Length >= 3 ? tokens[2] : string.Empty;
                if (what == "WOL")
                {
                    if (!IgnoreTestWol)
                    {
                        await SendWakeAsync(WolSentOnTest, false, HidAvailable, "test").ConfigureAwait(false);
                    }
                }
                else if (what == "HID")
                {
                    await SendWakeAsync(false, HidAvailable, HidAvailable, "test").ConfigureAwait(false);
                }
                else
                {
                    await SendErrAsync("TEST", "bad_arg").ConfigureAwait(false);
                }

                break;
            }
            default:
                await SendErrAsync(tokens[1], "unknown_cmd").ConfigureAwait(false);
                break;
        }
    }

    public async ValueTask DisposeAsync()
    {
        StopListening();
        CloseConnection();
        try
        {
            if (_readLoop != null)
            {
                await _readLoop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
        }
        catch
        {
            // ignore
        }

        try
        {
            if (_acceptLoop != null)
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
        }
        catch
        {
            // ignore
        }

        _cts.Dispose();
    }
}

/// <summary>
/// In-memory fake of the Windows system settings: never touches powercfg/WMI/registry. Owns a mutable
/// snapshot; Apply mutates it so read-back works like the real implementation; failures can be injected.
/// </summary>
internal sealed class FakeSystemPowerSettings : ISystemPowerSettings
{
    public string Name => "fake-system";

    public bool IsReadOnly { get; set; }

    public SystemSettingsSnapshot Snapshot { get; set; } = CreateDefault();

    public List<(string Key, int Value)> Applied { get; } = new();

    public int ReadCount { get; private set; }

    /// <summary>Optional custom Apply result (e.g. a powercfg failure); when Ok the fake still mutates its snapshot.</summary>
    public Func<string, int, SystemSettingResult>? ApplyFactory { get; set; }

    private static SystemSettingsSnapshot CreateDefault() => new()
    {
        PowerButton = new SystemButtonActions { Ac = 1, Dc = 1 },
        SleepButton = new SystemButtonActions { Ac = 2, Dc = 2 },
        LidClose = new SystemButtonActions { Ac = 2, Dc = 2 },
        HibernateEnabled = true,
        HibernateAvailable = true,
        FastStartupEnabled = true,
        // v0.7.12: the ACPI devices are present by default in the fake (the real desktop has only the
        // power button — tests for the presence logic set the snapshot fields explicitly).
        PowerButtonPresent = true,
        SleepButtonPresent = true,
        LidPresent = true,
        NicName = "Ethernet 2",
        NicDescription = "Intel(R) I211 Gigabit Network Connection",
        NicWakeOnMagicPacket = true,
        NicEnablePme = true,
        NicWakeOnPattern = true,
        NicWakeOnPatternKeyword = "*WakeOnPattern",
        NicWakeArmed = false,
        NicWakeProgrammable = true,
        WakeArmed = new List<string> { "Клавиатура HID (003)" },
        WakeProgrammable = new List<string> { "Intel(R) I211 Gigabit Network Connection", "Клавиатура HID" },
        DongleHid = new List<SystemHidDevice>
        {
            new() { Name = "Клавиатура HID", InstanceId = "HID\\VID_303A&PID_82A0&MI_02&COL01\\1", Armed = false, Programmable = true, UniqueCandidate = "Клавиатура HID", MatchingEntries = new List<string> { "Клавиатура HID" } },
        },
        DongleHidAllArmed = false,
        DongleHidCanEnable = true,
        DongleHidReason = "ready",
        ReadOnly = false,
        ReadAtUtc = DateTime.UtcNow,
    };

    private SystemSettingsSnapshot Clone() =>
        JsonSerializer.Deserialize<SystemSettingsSnapshot>(JsonSerializer.Serialize(Snapshot, ConfigJson.Options), ConfigJson.Options) ?? new SystemSettingsSnapshot();

    public SystemSettingsSnapshot ReadStatus()
    {
        ReadCount++;
        return Clone();
    }

    public SystemSettingResult Apply(string key, int value)
    {
        Applied.Add((key, value));
        if (IsReadOnly)
        {
            return SystemSettingResult.Fail("read_only", "fake read-only", Clone());
        }

        var custom = ApplyFactory?.Invoke(key, value);
        if (custom != null)
        {
            if (custom.Ok)
            {
                Mutate(key, value);
            }

            custom.Status ??= Clone();
            return custom;
        }

        Mutate(key, value);
        return SystemSettingResult.Success("fake applied", Clone());
    }

    private void Mutate(string key, int value)
    {
        switch (SystemSettingKeys.Normalize(key))
        {
            case SystemSettingKeys.PowerButtonAc:
                Snapshot.PowerButton.Ac = value;
                break;
            case SystemSettingKeys.PowerButtonDc:
                Snapshot.PowerButton.Dc = value;
                break;
            case SystemSettingKeys.SleepButtonAc:
                Snapshot.SleepButton.Ac = value;
                break;
            case SystemSettingKeys.SleepButtonDc:
                Snapshot.SleepButton.Dc = value;
                break;
            case SystemSettingKeys.LidActionAc:
                Snapshot.LidClose.Ac = value;
                break;
            case SystemSettingKeys.LidActionDc:
                Snapshot.LidClose.Dc = value;
                break;
            case SystemSettingKeys.HibernateEnabled:
                Snapshot.HibernateEnabled = value != 0;
                break;
            case SystemSettingKeys.FastStartupEnabled:
                Snapshot.FastStartupEnabled = value != 0;
                break;
            case SystemSettingKeys.NicWake:
                Snapshot.NicWakeArmed = value != 0;
                break;
            case SystemSettingKeys.NicWakePattern:
                Snapshot.NicWakeOnPattern = value != 0;
                Snapshot.NicWakeOnPatternKeyword ??= "*WakeOnPattern";
                break;
            // v0.7.12: Enable PME, Wake on Magic Packet and the button-settings reveal.
            case SystemSettingKeys.NicPme:
                Snapshot.NicEnablePme = value != 0;
                break;
            case SystemSettingKeys.NicWol:
                Snapshot.NicWakeOnMagicPacket = value != 0;
                break;
            case SystemSettingKeys.ButtonsUnhide:
                if (value != 0)
                {
                    Snapshot.HiddenButtonSettings = new List<string>();
                }

                break;
            case SystemSettingKeys.DongleHidWake:
                if (value != 0)
                {
                    Snapshot.DongleHidAllArmed = true;
                    Snapshot.DongleHidCanEnable = false;
                    Snapshot.DongleHidReason = "already_armed";
                    foreach (var device in Snapshot.DongleHid)
                    {
                        device.Armed = true;
                    }
                }

                break;
        }
    }
}

/// <summary>Spins up a mock dongle + engine with fast test timings and recording fakes.</summary>
internal sealed class EngineHarness : IAsyncDisposable
{
    private readonly TempDir _dir;
    private readonly bool _pipeEnabled;

    private EngineHarness(TempDir dir, MockDongle mock, RecordingPowerActions power, RecordingLogger log, RecordingLogger dongleLog, AgentEngine engine, string pipeName, bool pipeEnabled, FakeSystemPowerSettings system)
    {
        _dir = dir;
        Mock = mock;
        Power = power;
        Log = log;
        DongleLog = dongleLog;
        Engine = engine;
        PipeName = pipeName;
        _pipeEnabled = pipeEnabled;
        System = system;
    }

    public MockDongle Mock { get; }

    public RecordingPowerActions Power { get; }

    public RecordingLogger Log { get; }

    public RecordingLogger DongleLog { get; }

    public AgentEngine Engine { get; }

    public FakeSystemPowerSettings System { get; }

    public string DataDir => _dir.Path;

    public string PipeName { get; }

    public bool PipeEnabled => _pipeEnabled;

    public static AgentOptions FastOptions(string dataDir, int mockPort, RecordingPowerActions power, RecordingLogger log, RecordingLogger dongleLog, bool enablePipe, string pipeName, FakeSystemPowerSettings? systemSettings = null, Action<AgentOptions>? configure = null)
    {
        var options = new AgentOptions
        {
            DataDirectory = dataDir,
            AgentVersion = "0.1.0-test",
            PipeName = pipeName,
            EnablePipe = enablePipe,
            TransportName = "tcp(dev)",
            DevMode = true,
            LinkProvider = new TcpLinkProvider("127.0.0.1", mockPort, connectTimeoutMs: 300),
            PowerActions = power,
            HeartbeatInterval = TimeSpan.FromMilliseconds(150),
            ReconnectInterval = TimeSpan.FromMilliseconds(120),
            HandshakeTimeout = TimeSpan.FromMilliseconds(700),
            WatchdogGetAfter = TimeSpan.FromMilliseconds(600),
            WatchdogDeadAfter = TimeSpan.FromMilliseconds(1600),
            GetMinInterval = TimeSpan.FromMilliseconds(300),
            TickInterval = TimeSpan.FromMilliseconds(10),
            ActionStateOffSettle = TimeSpan.FromMilliseconds(10),
            ConfigRetryDelay = TimeSpan.FromMilliseconds(400),
            TestWolTimeout = TimeSpan.FromMilliseconds(800),
            // Long enough that the existing MAIN_OFF/Resume tests (which wait <1 s) do not trip the watchdog;
            // watchdog tests override these with short values via configureOptions.
            ActionWatchdogHibernate = TimeSpan.FromMilliseconds(2000),
            ActionWatchdogSleep = TimeSpan.FromMilliseconds(2000),
            ActionWatchdogShutdown = TimeSpan.FromMilliseconds(2000),
            // v0.1.3: power actions are delayed (config default 10 s; one setting for hibernate/sleep/shutdown).
            // Existing tests keep the old immediate semantics; the delay tests override this explicitly.
            ActionDelayOverride = TimeSpan.Zero,
            SystemSettings = systemSettings ?? new FakeSystemPowerSettings(),
            Logger = log,
            DongleLogger = dongleLog,
            DetectMac = () => "02A1B2C3D4E5",
            DetectAdapters = () => new[]
            {
                new AdapterInfo("Ethernet 2", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet"),
            },
        };
        configure?.Invoke(options);
        return options;
    }

    public static async Task<EngineHarness> StartAsync(
        Action<MockDongle>? configureMock = null,
        Action<AgentOptions>? configureOptions = null,
        bool withPipe = false,
        bool startMock = true,
        string? initialConfig = null,
        int? mockPort = null,
        bool startEngine = true)
    {
        var dir = new TempDir();
        if (initialConfig != null)
        {
            File.WriteAllText(Path.Combine(dir.Path, "config.json"), initialConfig, new UTF8Encoding(false));
        }

        var mock = new MockDongle(mockPort ?? 0);
        configureMock?.Invoke(mock);
        if (startMock)
        {
            mock.Start();
        }

        var power = new RecordingPowerActions();
        var system = new FakeSystemPowerSettings();
        var log = new RecordingLogger();
        var dongleLog = new RecordingLogger();
        var pipeName = "AlicePC.Test." + Guid.NewGuid().ToString("N");
        var options = FastOptions(dir.Path, mock.Port, power, log, dongleLog, withPipe, pipeName, system, configureOptions);
        var engine = new AgentEngine(options);
        if (startEngine)
        {
            await engine.StartAsync().ConfigureAwait(false);
        }

        return new EngineHarness(dir, mock, power, log, dongleLog, engine, pipeName, withPipe, system);
    }

    // verifyServerProcess=false: in unit/integration tests the pipe server is the test host, not AlicePC.exe.
    public PipeClient CreatePipeClient() => new(PipeName, connectTimeoutMs: 3000, ioTimeoutMs: 8000, verifyServerProcess: false);

    public async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(15).ConfigureAwait(false);
        }

        return condition();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Engine.StopAsync().ConfigureAwait(false);
        }
        catch
        {
            // ignore
        }

        await Mock.DisposeAsync().ConfigureAwait(false);
        _dir.Dispose();
    }
}
