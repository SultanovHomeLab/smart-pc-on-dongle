using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AlicePC.Config;
using Microsoft.Win32.SafeHandles;

namespace AlicePC.Agent;

/// <summary>Client used by the tray and the CLI to talk to the service over the named pipe.</summary>
public sealed class PipeClient
{
    public const int DefaultConnectTimeoutMs = 400;
    public const int DefaultIoTimeoutMs = 2500;

    /// <summary>
    /// Timeout for the TEST WOL exchange. MUST exceed AgentOptions.TestWolTimeout (2500 ms) so the client
    /// receives the server's structured "no_response" answer instead of timing out itself.
    /// </summary>
    public const int TestWolIoTimeoutMs = 5000;
    public const int TestWolConnectTimeoutMs = 1500;

    /// <summary>
    /// System settings (v0.2.0): reading runs powercfg/CIM and can take a couple of seconds; applying runs
    /// powercfg (hibernate off may delete hiberfil.sys) and is read back. The client waits longer than the
    /// server's command timeout so the structured result/error is received instead of a generic client timeout.
    /// v0.2.1 (review 0.2.0 M3): the old 12 s status timeout could fire before the server's 15 s PowerShell read
    /// plus CIM/WMI under CPU load; 40 s leaves room. Apply can run `powercfg /hibernate off/on` (up to 60 s) plus
    /// before/after reads, so 120 s. The server also caches getSystemStatus briefly (3 s) and serializes reads.
    /// </summary>
    public const int SystemStatusIoTimeoutMs = 40000;
    public const int SystemApplyIoTimeoutMs = 120000;
    public const int SystemConnectTimeoutMs = 1500;

    /// <summary>
    /// OTA (v0.3.0): otaStart validates a ~1.5 MB file (SHA-256) and returns immediately; getOtaStatus/otaAbort are
    /// short control calls. Progress is polled while the service streams the image to the dongle.
    /// </summary>
    public const int OtaControlIoTimeoutMs = 8000;
    public const int OtaConnectTimeoutMs = 1500;

    /// <summary>
    /// selectMode (v0.5.0): the server sends `@A|SELECT` and waits up to AgentOptions.SelectTimeout (3 s) for
    /// `STATE|sel=` / `SELECT|ok`. The client waits longer so it receives the structured select_failed answer
    /// (timeout/disconnected) instead of a generic client timeout.
    /// </summary>
    public const int SelectIoTimeoutMs = 6000;

    private readonly string _pipeName;
    private readonly int _connectTimeoutMs;
    private readonly int _ioTimeoutMs;
    private readonly bool _verifyServerProcess;

    public PipeClient(
        string pipeName = PipeProtocol.DefaultPipeName,
        int connectTimeoutMs = DefaultConnectTimeoutMs,
        int ioTimeoutMs = DefaultIoTimeoutMs,
        bool verifyServerProcess = true)
    {
        _pipeName = pipeName;
        _connectTimeoutMs = connectTimeoutMs;
        _ioTimeoutMs = ioTimeoutMs;
        _verifyServerProcess = verifyServerProcess;
    }

    public string PipeName => _pipeName;

    /// <summary>Optional diagnostics sink for failed exchanges (the tray may log it; tests can inspect it).</summary>
    public Action<string>? ErrorSink { get; set; }

    /// <summary>Sends one request; returns null when the service/pipe is unavailable or the exchange failed.</summary>
    public Task<PipeResponse?> SendAsync(PipeRequest request, CancellationToken ct = default) =>
        SendAsync(request, _ioTimeoutMs, ct);

    private async Task<PipeResponse?> SendAsync(PipeRequest request, int ioTimeoutMs, CancellationToken ct)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectCts.CancelAfter(_connectTimeoutMs);
                await client.ConnectAsync(connectCts.Token).ConfigureAwait(false);
            }

            if (_verifyServerProcess)
            {
                // Pipe squatting protection: only trust a server that is our own AlicePC process (the service in
                // session 0, or the dev console in this session). A local user could otherwise pre-create the pipe.
                if (!IsExpectedServerProcess(client.SafePipeHandle, out var detail))
                {
                    ErrorSink?.Invoke(detail);
                    return null;
                }
            }

            using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, 8192, leaveOpen: true);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), 8192, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };

            var json = JsonSerializer.Serialize(request, ConfigJson.Compact);
            await writer.WriteLineAsync(json).ConfigureAwait(false);
            await writer.FlushAsync().ConfigureAwait(false);

            using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ioCts.CancelAfter(ioTimeoutMs);
            var line = await reader.ReadLineAsync(ioCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line))
            {
                return null;
            }

            return JsonSerializer.Deserialize<PipeResponse>(line, ConfigJson.Compact);
        }
        catch (Exception ex)
        {
            ErrorSink?.Invoke($"{ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    public Task<PipeResponse?> PingAsync(CancellationToken ct = default) =>
        SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdPing }, ct);

    public Task<PipeResponse?> GetStatusAsync(CancellationToken ct = default) =>
        SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdStatus }, ct);

    public Task<PipeResponse?> GetConfigAsync(CancellationToken ct = default) =>
        SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdGetConfig }, ct);

    public Task<PipeResponse?> SetConfigAsync(AgentConfig config, CancellationToken ct = default) =>
        SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdSetConfig, Config = config }, ct);

    /// <summary>v0.3.3: acquire/release the flash lock while the "Flash a new board" wizard owns the ROM port
    /// (the service refuses power actions and OTA starts while it is held; auto-expires after 10 minutes).</summary>
    public Task<PipeResponse?> SetFlashBusyAsync(bool busy, CancellationToken ct = default) =>
        SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdFlashBusy, Busy = busy }, ct);

    /// <summary>
    /// TEST WOL: the server waits up to TestWolTimeout (2.5 s) for EV|WAKE and then answers no_response. The
    /// client therefore uses a longer I/O timeout (5 s) and a longer connect timeout; otherwise it would give up
    /// first and the UI would show a generic "service" error instead of "the dongle did not respond".
    /// </summary>
    public Task<PipeResponse?> TestWolAsync(CancellationToken ct = default)
    {
        // Use a temporary client with a longer connect timeout (service may be busy for a moment), same pipe name
        // and verification setting; I/O timeout is explicitly TestWolIoTimeoutMs.
        var helper = new PipeClient(_pipeName, TestWolConnectTimeoutMs, TestWolIoTimeoutMs, _verifyServerProcess)
        {
            ErrorSink = ErrorSink,
        };
        return helper.SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdTestWol }, TestWolIoTimeoutMs, ct);
    }

    public Task<PipeResponse?> RunActionAsync(string action, CancellationToken ct = default) =>
        SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdRunAction, Action = action }, ct);

    /// <summary>
    /// Cancels the action that is waiting for its delay (hibernate/sleep: agent timer; shutdown: shutdown.exe /a).
    /// Fails with not_scheduled when nothing is waiting for the delay.
    /// </summary>
    public Task<PipeResponse?> CancelActionAsync(CancellationToken ct = default) =>
        SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdCancelAction }, ct);

    /// <summary>Reads the Windows power settings snapshot (powercfg/CIM/registry, read-only).</summary>
    public Task<PipeResponse?> GetSystemStatusAsync(CancellationToken ct = default)
    {
        var helper = new PipeClient(_pipeName, SystemConnectTimeoutMs, SystemStatusIoTimeoutMs, _verifyServerProcess)
        {
            ErrorSink = ErrorSink,
        };
        return helper.SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdGetSystemStatus }, SystemStatusIoTimeoutMs, ct);
    }

    /// <summary>Applies one allowlisted system setting through the service and returns the read-back snapshot.</summary>
    public Task<PipeResponse?> ApplySystemSettingAsync(string key, int value, CancellationToken ct = default)
    {
        var helper = new PipeClient(_pipeName, SystemConnectTimeoutMs, SystemApplyIoTimeoutMs, _verifyServerProcess)
        {
            ErrorSink = ErrorSink,
        };
        return helper.SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdApplySystemSetting, SettingKey = key, SettingValue = value }, SystemApplyIoTimeoutMs, ct);
    }

    /// <summary>Starts a firmware update (OTA) of the dongle from a local app-only image; the service validates and streams it.
    /// v0.3.1: minVersion (from the manifest) is checked by the engine; force bypasses the version guards (trusted callers only).</summary>
    public Task<PipeResponse?> OtaStartAsync(string path, string version, long size, string sha256, string? minVersion = null, bool force = false, CancellationToken ct = default)
    {
        var helper = new PipeClient(_pipeName, OtaConnectTimeoutMs, OtaControlIoTimeoutMs, _verifyServerProcess)
        {
            ErrorSink = ErrorSink,
        };
        return helper.SendAsync(
            new PipeRequest
            {
                Cmd = PipeProtocol.CmdOtaStart,
                OtaPath = path,
                OtaVersion = version,
                OtaSize = size,
                OtaSha256 = sha256,
                OtaMinVersion = string.IsNullOrWhiteSpace(minVersion) ? null : minVersion,
                OtaForce = force,
            },
            OtaControlIoTimeoutMs,
            ct);
    }

    /// <summary>Aborts the running OTA session (the dongle keeps the current slot).</summary>
    public Task<PipeResponse?> OtaAbortAsync(CancellationToken ct = default)
    {
        var helper = new PipeClient(_pipeName, OtaConnectTimeoutMs, OtaControlIoTimeoutMs, _verifyServerProcess)
        {
            ErrorSink = ErrorSink,
        };
        return helper.SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdOtaAbort }, OtaControlIoTimeoutMs, ct);
    }

    /// <summary>Reads the current OTA session state/progress.</summary>
    public Task<PipeResponse?> GetOtaStatusAsync(CancellationToken ct = default)
    {
        var helper = new PipeClient(_pipeName, OtaConnectTimeoutMs, OtaControlIoTimeoutMs, _verifyServerProcess)
        {
            ErrorSink = ErrorSink,
        };
        return helper.SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdGetOtaStatus }, OtaControlIoTimeoutMs, ct);
    }

    /// <summary>
    /// v0.4.0: rotates the Wi‑Fi access token and re-provisions the dongle over USB. The token itself is never
    /// transferred over the pipe; only the result (provisioning scheduled / usb_required / net_not_ready).
    /// </summary>
    public Task<PipeResponse?> WifiRebindAsync(CancellationToken ct = default)
    {
        var helper = new PipeClient(_pipeName, OtaConnectTimeoutMs, OtaControlIoTimeoutMs, _verifyServerProcess)
        {
            ErrorSink = ErrorSink,
        };
        return helper.SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdWifiRebind }, OtaControlIoTimeoutMs, ct);
    }

    /// <summary>
    /// v0.4.0: UDP discovery for the "Find now" button. Runs up to timeoutMs (clamped 200..3000 on the server;
    /// default 800) plus connect overhead, so the client waits a little longer than the server.
    /// </summary>
    public Task<PipeResponse?> WifiScanAsync(int? timeoutMs = null, CancellationToken ct = default)
    {
        const int scanIoTimeoutMs = 6000;
        var helper = new PipeClient(_pipeName, OtaConnectTimeoutMs, scanIoTimeoutMs, _verifyServerProcess)
        {
            ErrorSink = ErrorSink,
        };
        return helper.SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdWifiScan, TimeoutMs = timeoutMs }, scanIoTimeoutMs, ct);
    }

    /// <summary>
    /// v0.5.0: asks the service to select the dongle's shutdown mode (4 = hibernate, 5 = sleep, 6 = shutdown) with
    /// `@A|SELECT|sel=N`. The service waits for `STATE|sel=N` or `SELECT|ok|sel=N` (up to 3 s) and returns
    /// ok / select_failed / not_connected / read_only / busy / invalid_config.
    /// </summary>
    public Task<PipeResponse?> SelectModeAsync(int endpoint, CancellationToken ct = default)
    {
        var helper = new PipeClient(_pipeName, OtaConnectTimeoutMs, SelectIoTimeoutMs, _verifyServerProcess)
        {
            ErrorSink = ErrorSink,
        };
        return helper.SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdSelectMode, Endpoint = endpoint }, SelectIoTimeoutMs, ct);
    }

    /// <summary>
    /// v0.6.0: queries the dongle pairing state (@A|PAIR → PAIR|state|commissioned=…|fabrics=…|window=…
    /// |remaining=…). Returns ok with Pairing (Supported=false + Reason=unknown_cmd on firmware older than 0.6.0),
    /// pair_failed (timeout/disconnected/…), not_connected or busy.
    /// </summary>
    public Task<PipeResponse?> GetPairingAsync(CancellationToken ct = default)
    {
        var helper = new PipeClient(_pipeName, OtaConnectTimeoutMs, SelectIoTimeoutMs, _verifyServerProcess)
        {
            ErrorSink = ErrorSink,
        };
        return helper.SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdPairStatus }, SelectIoTimeoutMs, ct);
    }

    /// <summary>
    /// v0.6.0: opens the 15-minute commissioning window (@A|PAIR|OPEN). Returns ok with Pairing
    /// (WindowOpen=true, RemainingSeconds=…) or pair_failed (unknown_cmd on firmware &lt; 0.6.0 | bad_arg | not_ready |
    /// internal | timeout | disconnected | busy).
    /// </summary>
    public Task<PipeResponse?> PairOpenAsync(CancellationToken ct = default)
    {
        var helper = new PipeClient(_pipeName, OtaConnectTimeoutMs, SelectIoTimeoutMs, _verifyServerProcess)
        {
            ErrorSink = ErrorSink,
        };
        return helper.SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdPairOpen }, SelectIoTimeoutMs, ct);
    }

    /// <summary>
    /// v0.6.0: resets the pairing ("pairing": @A|RESET|PAIRING, settings/token kept) or the whole device
    /// ("full": @A|RESET|FULL, USB only; like a new board). The dongle confirms before rebooting; the service does not
    /// retry the reset. Returns ok (the caller waits for the reconnect and re-reads @A|PAIR) or reset_failed
    /// (usb_only | nvs | unknown_cmd | bad_arg | not_ready | internal | timeout | disconnected | busy).
    /// </summary>
    public Task<PipeResponse?> ResetDeviceAsync(string kind, CancellationToken ct = default)
    {
        var helper = new PipeClient(_pipeName, OtaConnectTimeoutMs, SelectIoTimeoutMs, _verifyServerProcess)
        {
            ErrorSink = ErrorSink,
        };
        return helper.SendAsync(new PipeRequest { Cmd = PipeProtocol.CmdResetDevice, ResetKind = kind }, SelectIoTimeoutMs, ct);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    /// <summary>
    /// Verifies that the pipe server is our own agent process: executable/process name "SmartPC" (v0.5.0; "AlicePC"
    /// before the rebranding) and either the service session (session 0) or the caller's own interactive session
    /// (dev console).
    /// </summary>
    internal static bool IsExpectedServerProcess(SafePipeHandle pipe, out string detail)
    {
        try
        {
            if (!GetNamedPipeServerProcessId(pipe, out var pid) || pid == 0)
            {
                detail = "cannot determine named pipe server process";
                return false;
            }

            using var process = Process.GetProcessById((int)pid);
            var name = process.ProcessName;
            var session = process.SessionId;
            var currentSession = Process.GetCurrentProcess().SessionId;
            var expected = string.Equals(name, "SmartPC", StringComparison.OrdinalIgnoreCase) &&
                           (session == 0 || session == currentSession);
            detail = expected
                ? $"pipe server verified: pid={pid} name={name} session={session}"
                : $"unexpected pipe server process '{name}' (pid={pid}, session={session}); expected SmartPC (service session 0 or this session)";
            return expected;
        }
        catch (Exception ex)
        {
            detail = $"cannot verify named pipe server: {ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }
}
