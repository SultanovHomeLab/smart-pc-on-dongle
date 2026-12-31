using System.Diagnostics;
using System.Runtime.InteropServices;
using AlicePC.Config;
using AlicePC.SystemIntegration;

namespace AlicePC.Power;

public readonly record struct PowerActionResult(bool Success, string Detail);

/// <summary>Abstraction for PC power actions; tests/dev use simulated implementations, never real ones.</summary>
public interface IPowerActions
{
    string Name { get; }

    bool IsSimulated { get; }

    /// <summary>
    /// Executes "hibernate", "sleep" or "shutdown". Never called for "none". delaySeconds is the configured
    /// power delay: "shutdown" passes it to the OS as shutdown.exe /s /f /t N (the OS performs the countdown);
    /// "hibernate" and "sleep" ignore it because the engine waits its own timer before calling.
    /// </summary>
    Task<PowerActionResult> ExecuteAsync(string action, int delaySeconds, CancellationToken ct);

    /// <summary>
    /// Cancels an action that the OS is still counting down. "shutdown" runs shutdown.exe /a; "hibernate" and
    /// "sleep" are cancelled by the agent's own timer before they start, so AbortAsync is a no-op for them.
    /// </summary>
    Task<PowerActionResult> AbortAsync(string action, CancellationToken ct);
}

/// <summary>
/// Real power actions used only by the Windows service:
/// hibernate = shutdown.exe /h, sleep = SetSuspendState(false,false,false),
/// shutdown = shutdown.exe /s /f /t N (N = powerDelaySeconds; force-close applications: nobody is at the PC to
/// answer "save changes", and a blocking app must not turn a remote shutdown into a no-op; the delay is the OS
/// /t countdown, cancelled with shutdown.exe /a; the watchdog still covers the case where the OS accepts the
/// request but does not shut down).
/// </summary>
public sealed class WindowsPowerActions : IPowerActions
{
    public const string HibernateArguments = "/h";
    public const string ImmediateShutdownArguments = "/s /f /t 0";
    public const string AbortShutdownArguments = "/a";

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    public string Name => "windows";

    public bool IsSimulated => false;

    /// <summary>Exact shutdown.exe arguments for hibernate/shutdown (exposed for tests/diagnostics).</summary>
    public static string ShutdownArgumentsFor(string action, int delaySeconds = 0) => action switch
    {
        "hibernate" => HibernateArguments,
        "shutdown" => $"/s /f /t {Math.Clamp(delaySeconds, AgentConfig.MinPowerDelaySeconds, AgentConfig.MaxPowerDelaySeconds)}",
        _ => string.Empty,
    };

    /// <summary>Exact shutdown.exe arguments for aborting a scheduled shutdown.</summary>
    public static string AbortArgumentsFor(string action) => action == "shutdown" ? AbortShutdownArguments : string.Empty;

    public async Task<PowerActionResult> ExecuteAsync(string action, int delaySeconds, CancellationToken ct)
    {
        switch (action)
        {
            case "hibernate":
            {
                var result = await RunShutdownAsync(HibernateArguments, ct).ConfigureAwait(false);
                return result.ExitCode == 0
                    ? new PowerActionResult(true, $"shutdown.exe /h exit=0{FormatStderr(result.Stderr)}")
                    : new PowerActionResult(false, $"shutdown.exe /h exit={result.ExitCode}{FormatStderr(result.Stderr)}");
            }
            case "sleep":
            {
                try
                {
                    var ok = SetSuspendState(false, false, false);
                    if (ok)
                    {
                        return new PowerActionResult(true, "SetSuspendState(false,false,false) returned true");
                    }

                    var error = Marshal.GetLastWin32Error();
                    return new PowerActionResult(false, $"SetSuspendState returned false, win32={error}");
                }
                catch (Exception ex)
                {
                    return new PowerActionResult(false, $"SetSuspendState threw {ex.GetType().Name}: {ex.Message}");
                }
            }
            case "shutdown":
            {
                var arguments = ShutdownArgumentsFor("shutdown", delaySeconds);
                var result = await RunShutdownAsync(arguments, ct).ConfigureAwait(false);
                return result.ExitCode == 0
                    ? new PowerActionResult(true, $"shutdown.exe {arguments} exit=0")
                    : new PowerActionResult(false, $"shutdown.exe {arguments} exit={result.ExitCode}{FormatStderr(result.Stderr)}");
            }
            default:
                return new PowerActionResult(false, $"unsupported action '{action}'");
        }
    }

    public async Task<PowerActionResult> AbortAsync(string action, CancellationToken ct)
    {
        // Hibernate and sleep are never started while the agent is still counting down, so there is nothing the
        // OS could abort for them (the agent timer is cancelled by simply not launching the action).
        if (action is "hibernate" or "sleep")
        {
            return new PowerActionResult(true, $"no OS-side timer to abort for {action} (agent-side countdown)");
        }

        if (action != "shutdown")
        {
            return new PowerActionResult(false, $"unsupported abort action '{action}'");
        }

        // shutdown.exe /a: exit 0 = the pending shutdown was aborted; 1116 = no shutdown was in progress (nothing
        // to cancel — treated as success: no shutdown is pending); anything else (e.g. 1190 "shutdown already in
        // progress") is a real failure and the shutdown will still happen.
        var result = await RunShutdownAsync(AbortShutdownArguments, ct).ConfigureAwait(false);
        if (result.ExitCode == 0)
        {
            return new PowerActionResult(true, "shutdown.exe /a exit=0 (scheduled shutdown aborted)");
        }

        if (result.ExitCode == 1116)
        {
            return new PowerActionResult(true, "shutdown.exe /a exit=1116 (no shutdown was in progress; nothing to abort)");
        }

        return new PowerActionResult(false, $"shutdown.exe /a exit={result.ExitCode}{FormatStderr(result.Stderr)}");
    }

    private static string FormatStderr(string? stderr) =>
        string.IsNullOrWhiteSpace(stderr) ? string.Empty : $", stderr={stderr.Trim()}";

    private static async Task<(int ExitCode, string Stderr)> RunShutdownAsync(string arguments, CancellationToken ct)
    {
        try
        {
            var shutdown = Path.Combine(Environment.SystemDirectory, "shutdown.exe");
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(shutdown, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                },
            };

            if (!process.Start())
            {
                return (-1, "process did not start");
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // ignore
                }

                return (-1, "shutdown.exe timeout");
            }

            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            return (process.ExitCode, stderrTask.Result ?? string.Empty);
        }
        catch (Exception ex)
        {
            return (-1, $"{ex.GetType().Name}: {ex.Message}");
        }
    }
}

/// <summary>
/// Simulated power actions for dev console mode / demos. NEVER exists in the real service.
/// It logs the action and simulates a resume shortly afterwards so the whole STATE OFF → action → STATE ON
/// sequence can be observed safely.
/// </summary>
public sealed class SimulatedPowerActions : IPowerActions
{
    private readonly ILogger _logger;
    private readonly int _resumeDelayMs;
    private readonly object _resumeLock = new();
    private CancellationTokenSource? _resumeCts;

    public SimulatedPowerActions(ILogger logger, int resumeDelayMs = 2000)
    {
        _logger = logger;
        _resumeDelayMs = Math.Max(50, resumeDelayMs);
    }

    public string Name => "simulated";

    public bool IsSimulated => true;

    /// <summary>Invoked for hibernate/shutdown after a delay to imitate the PC coming back.</summary>
    public Action<string>? OnSimulatedResume { get; set; }

    /// <summary>
    /// DEV demo only: when true, simulated hibernate/shutdown is "accepted" (success) but the PC never goes
    /// down/resumes — used to demonstrate the watchdog recovery (POWER_ACTION_NOT_COMPLETED -> STATE ON).
    /// </summary>
    public bool SuppressResume { get; set; }

    public async Task<PowerActionResult> ExecuteAsync(string action, int delaySeconds, CancellationToken ct)
    {
        var delay = Math.Clamp(delaySeconds, AgentConfig.MinPowerDelaySeconds, AgentConfig.MaxPowerDelaySeconds);
        if (SuppressResume)
        {
            _logger.Warn($"FAKE_POWER action={action} simulated=true delay={delay}s accepted but PC stays up (SuppressResume: watchdog demo; no real action)");
            return new PowerActionResult(true, $"simulated {action} (accepted, PC did not go down)");
        }

        _logger.Warn($"FAKE_POWER action={action} simulated=true delay={delay}s (no real power action is executed in dev mode)");
        switch (action)
        {
            case "sleep":
                await Task.Delay(_resumeDelayMs, ct).ConfigureAwait(false);
                return new PowerActionResult(true, "simulated sleep (resume after delay)");
            case "hibernate":
            case "shutdown":
                // Shutdown carries the delay inside shutdown.exe (/t N): the simulated "shutdown" happens N
                // seconds after the request. Hibernate is launched by the agent when its timer expires, so the
                // simulated resume follows immediately after the call.
                var simulatedDelayMs = action == "shutdown" ? delay * 1000 : 0;
                ScheduleSimulatedResume(simulatedDelayMs + _resumeDelayMs, action);
                return new PowerActionResult(true, $"simulated {action}");
            default:
                return new PowerActionResult(false, $"unsupported action '{action}'");
        }
    }

    /// <summary>Imitates the PC waking up after the action; aborted by AbortAsync (cancel of a scheduled shutdown).</summary>
    private void ScheduleSimulatedResume(int delayMs, string action)
    {
        CancellationToken token;
        lock (_resumeLock)
        {
            _resumeCts?.Cancel();
            _resumeCts = new CancellationTokenSource();
            token = _resumeCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                OnSimulatedResume?.Invoke(action);
            }
            catch (OperationCanceledException)
            {
                // aborted (simulated shutdown cancelled)
            }
            catch
            {
                // ignore
            }
        });
    }

    public Task<PowerActionResult> AbortAsync(string action, CancellationToken ct)
    {
        lock (_resumeLock)
        {
            if (action == "shutdown")
            {
                // Cancel the simulated wake-up too: a cancelled simulated shutdown would not resume later.
                try
                {
                    _resumeCts?.Cancel();
                }
                catch
                {
                    // ignore
                }
            }
        }

        _logger.Warn($"FAKE_POWER action=abort action={action} simulated=true (no real shutdown.exe /a is executed in dev mode)");
        return Task.FromResult(action is "shutdown" or "hibernate" or "sleep"
            ? new PowerActionResult(true, $"simulated abort {action}")
            : new PowerActionResult(false, $"unsupported action '{action}'"));
    }
}
