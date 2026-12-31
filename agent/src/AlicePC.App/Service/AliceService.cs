using System.ServiceProcess;
using AlicePC.Agent;
using AlicePC.Connectivity;
using AlicePC.Power;
using AlicePC.SystemIntegration;

namespace AlicePC.Service;

/// <summary>
/// Windows service host (SCM starts "AlicePC.exe service"). LocalSystem, auto start, recovery set by the installer.
/// The actual work is done by AgentEngine; this class only bridges ServiceBase callbacks (power events/shutdown).
/// </summary>
public sealed class AliceService : ServiceBase
{
    private AgentEngine? _engine;
    private ILogger? _log;

    public AliceService()
    {
        ServiceName = ServiceInstaller.ServiceName;
        CanStop = true;
        CanShutdown = true;
        CanHandlePowerEvent = true;
        CanPauseAndContinue = false;
        AutoLog = false;
    }

    protected override void OnStart(string[] args)
    {
        try
        {
            var dataDirectory = AppPaths.DefaultDataDirectory;
            Directory.CreateDirectory(Path.Combine(dataDirectory, "logs"));
            var agentLog = new FileLogger(Path.Combine(dataDirectory, "logs", "agent.log"), 5 * 1024 * 1024, 5, includeDebug: false);
            var dongleLog = new FileLogger(Path.Combine(dataDirectory, "logs", "dongle.log"), 2 * 1024 * 1024, 3, includeDebug: true);
            _log = agentLog;

            var options = new AgentOptions
            {
                DataDirectory = dataDirectory,
                AgentVersion = BuildInfo.Version,
                PipeName = PipeProtocol.DefaultPipeName,
                TransportName = "auto",
                PowerActions = new WindowsPowerActions(),
                // v0.4.0: USB first, Wi‑Fi fallback (manual host first, then UDP discovery; TCP 3232 + AUTH).
                // The token is provisioned to the dongle over USB; OTA stays USB-only.
                LinkProvider = new FailoverLinkProvider(
                    new SerialLinkProvider(BuildInfo.Version),
                    new WifiLinkProvider()),
                // Service mode: never simulated. DevMode stays false. Only the installed service hardens the
                // canonical %ProgramData%\AlicePC ACL; the dev console does not re-ACL arbitrary --data-dir paths.
                DevMode = false,
                HardenDataAcl = true,
                AllowNonCanonicalDataAcl = false,
                Logger = agentLog,
                DongleLogger = dongleLog,
                DetectMac = MacDetector.DetectBestMac,
                DetectAdapters = MacDetector.DetectAdapters,
            };

            _engine = new AgentEngine(options);
            _engine.StartAsync().GetAwaiter().GetResult();
            _log.Info("SERVICE started");
        }
        catch (Exception ex)
        {
            _log?.Error($"SERVICE start failed: {ex.GetType().Name}: {ex.Message}");
            try
            {
                Directory.CreateDirectory(AppPaths.DefaultLogsDirectory);
                File.AppendAllText(
                    Path.Combine(AppPaths.DefaultLogsDirectory, "agent.log"),
                    $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [ERROR] SERVICE start failed: {ex}{Environment.NewLine}");
            }
            catch
            {
                // ignore
            }

            throw;
        }
    }

    protected override void OnStop()
    {
        _log?.Info("SERVICE stopping");
        try
        {
            _engine?.StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _log?.Error($"SERVICE stop error: {ex.GetType().Name}: {ex.Message}");
        }
    }

    protected override void OnShutdown()
    {
        try
        {
            _log?.Info("SERVICE OnShutdown");
            _engine?.NotifySystemShutdown();
        }
        catch (Exception ex)
        {
            _log?.Error($"SERVICE OnShutdown error: {ex.GetType().Name}: {ex.Message}");
        }

        base.OnShutdown();
    }

    protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
    {
        try
        {
            switch (powerStatus)
            {
                case PowerBroadcastStatus.Suspend:
                    _log?.Info("SERVICE OnPowerEvent Suspend");
                    _engine?.NotifySystemSuspend();
                    break;
                case PowerBroadcastStatus.ResumeCritical:
                case PowerBroadcastStatus.ResumeSuspend:
                case PowerBroadcastStatus.ResumeAutomatic:
                    _log?.Info($"SERVICE OnPowerEvent {powerStatus}");
                    _engine?.NotifySystemResume();
                    break;
            }
        }
        catch (Exception ex)
        {
            _log?.Error($"SERVICE OnPowerEvent({powerStatus}) error: {ex.GetType().Name}: {ex.Message}");
        }

        return true;
    }
}
