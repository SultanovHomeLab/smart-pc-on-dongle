using System.Globalization;
using System.Runtime.InteropServices;
using AlicePC.Agent;
using AlicePC.Config;
using AlicePC.Connectivity;
using AlicePC.Power;
using AlicePC.Protocol;
using AlicePC.SystemIntegration;

namespace AlicePC;

/// <summary>
/// DEV-ONLY foreground host. Runs the same AgentEngine + pipe server as the service, but with
/// SIMULATED power actions (never real shutdown/sleep/hibernate) and optionally the TCP mock dongle.
/// </summary>
internal static class ConsoleHost
{
    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    public static int Run(string[] args)
    {
        try
        {
            AttachConsole(AttachParentProcess);
        }
        catch
        {
            // ignore
        }

        var dataDir = Program.GetOption(args, "--data-dir") ?? AppPaths.DefaultDataDirectory;
        var pipeName = Program.GetOption(args, "--pipe") ?? PipeProtocol.DefaultPipeName;
        var tcp = Program.GetOption(args, "--tcp");
        var serialPort = Program.GetOption(args, "--serial-port");
        var wifiHost = Program.GetOption(args, "--wifi-host");
        var wifiToken = Program.GetOption(args, "--wifi-token");
        var wifiPortText = Program.GetOption(args, "--wifi-port");
        var verbose = Program.HasFlag(args, "--verbose");

        var logsDir = AppPaths.LogsDirectory(dataDir);
        Directory.CreateDirectory(logsDir);
        var agentFile = new FileLogger(Path.Combine(logsDir, "agent.log"), 5 * 1024 * 1024, 5, includeDebug: verbose);
        var dongleFile = new FileLogger(Path.Combine(logsDir, "dongle.log"), 2 * 1024 * 1024, 3, includeDebug: true);
        var console = new ConsoleLogger(verbose);
        var log = new CompositeLogger(console, agentFile);
        var dongleLog = new CompositeLogger(console, dongleFile);

        IDongleLinkProvider provider;
        var transport = "auto";
        if (!string.IsNullOrWhiteSpace(tcp))
        {
            var colon = tcp.LastIndexOf(':');
            if (colon <= 0 || !int.TryParse(tcp[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var tcpPort))
            {
                Console.WriteLine($"Invalid --tcp value '{tcp}'; expected host:port (e.g. 127.0.0.1:45678)");
                return 2;
            }

            provider = new TcpLinkProvider(tcp[..colon], tcpPort);
            transport = "tcp(dev)";
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(serialPort))
            {
                // DEV convenience: force the configured COM port (e.g. COM15 for a stage-A board using USB Serial/JTAG).
                if (!ProtocolValues.TryNormalizeComPort(serialPort, out var com) || com.Length == 0)
                {
                    Console.WriteLine($"Invalid --serial-port value '{serialPort}'; expected COMx");
                    return 2;
                }

                var store = new ConfigStore(dataDir);
                var created = false;
                var cfg = store.LoadOrCreate(() => MacDetector.DetectBestMac(), log, out created);
                cfg.Port = new PortConfig { Mode = "manual", Name = com };
                store.Save(ConfigNormalizer.Normalize(cfg, strict: false).Config);
                log.Info($"CONSOLE serial-port override: manual port {com} saved to config (DEV only)");
            }

            // v0.4.0 (Q7): DEV-only Wi‑Fi overrides for the mock dongle/demos. Saved into the data-dir config
            // (the engine reloads it at start). The token is NEVER logged — only "token=***".
            if (!string.IsNullOrWhiteSpace(wifiHost) || !string.IsNullOrWhiteSpace(wifiToken) || !string.IsNullOrWhiteSpace(wifiPortText))
            {
                var store = new ConfigStore(dataDir);
                var created = false;
                var cfg = store.LoadOrCreate(() => MacDetector.DetectBestMac(), log, out created);
                cfg.Wifi.Enabled = true;
                if (!string.IsNullOrWhiteSpace(wifiHost))
                {
                    var host = wifiHost.Trim();
                    var port = cfg.Wifi.Port;
                    var colon = host.LastIndexOf(':');
                    if (colon > 0)
                    {
                        if (!int.TryParse(host[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535)
                        {
                            Console.WriteLine($"Invalid --wifi-host port in '{wifiHost}'; expected host:port (e.g. 127.0.0.1:3232)");
                            return 2;
                        }

                        host = host[..colon];
                    }

                    if (host.Length == 0 || !ConfigNormalizer.IsValidWifiHost(host))
                    {
                        Console.WriteLine($"Invalid --wifi-host value '{wifiHost}'; expected host or host:port (e.g. 192.168.1.50:3232)");
                        return 2;
                    }

                    cfg.Wifi.Host = host;
                    cfg.Wifi.Port = port;
                }

                if (!string.IsNullOrWhiteSpace(wifiPortText))
                {
                    if (!int.TryParse(wifiPortText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var manualPort) || manualPort < 1 || manualPort > 65535)
                    {
                        Console.WriteLine($"Invalid --wifi-port value '{wifiPortText}'; expected 1..65535");
                        return 2;
                    }

                    cfg.Wifi.Port = manualPort;
                }

                if (!string.IsNullOrWhiteSpace(wifiToken))
                {
                    var token = wifiToken.Trim().ToLowerInvariant();
                    if (!WifiAuth.IsValidTokenHex(token))
                    {
                        Console.WriteLine("Invalid --wifi-token value; expected exactly 64 hex characters");
                        return 2;
                    }

                    cfg.Wifi.Token = token;
                }

                store.Save(ConfigNormalizer.Normalize(cfg, strict: false).Config);
                log.Info($"CONSOLE wifi override (DEV only): host={(string.IsNullOrEmpty(cfg.Wifi.Host) ? "auto" : cfg.Wifi.Host)} port={cfg.Wifi.Port} token=***");
            }

            // v0.4.0: USB first (SerialLinkProvider), then Wi‑Fi fallback (WifiLinkProvider: manual host first, then UDP
            // discovery, TCP 3232 + AUTH). Exactly one transport is active at a time.
            provider = new FailoverLinkProvider(new SerialLinkProvider(BuildInfo.Version), new WifiLinkProvider());
        }

        var simulated = new SimulatedPowerActions(log, resumeDelayMs: 2000);
        var options = new AgentOptions
        {
            DataDirectory = dataDir,
            AgentVersion = BuildInfo.Version,
            PipeName = pipeName,
            TransportName = transport,
            DevMode = true,
            LinkProvider = provider,
            // The console host ALWAYS uses simulated power actions; real shutdown/sleep/hibernate only from the service.
            PowerActions = simulated,
            // Dev console: the System settings tab is readable, but it NEVER changes Windows settings.
            SystemSettings = new ReadOnlySystemPowerSettings(new WindowsSystemPowerSettings()),
            Logger = log,
            DongleLogger = dongleLog,
            DetectMac = MacDetector.DetectBestMac,
            DetectAdapters = MacDetector.DetectAdapters,
        };

        // DEV-only demo switches for the "accepted but the PC did not go down" recovery scenario (Major review fix):
        //   --fake-power-stuck : simulated hibernate/shutdown returns success but never resumes (OS "did not go down")
        //   --watchdog-ms N    : shorten the action watchdog timers (dev only) so the recovery can be observed quickly
        if (Program.HasFlag(args, "--fake-power-stuck"))
        {
            simulated.SuppressResume = true;
            log.Warn("DEV: simulated actions will be accepted but the PC will NOT go down/resume (only for watchdog demo)");
        }

        var watchdogMs = Program.GetOption(args, "--watchdog-ms");
        if (!string.IsNullOrWhiteSpace(watchdogMs))
        {
            if (!int.TryParse(watchdogMs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) || ms < 200)
            {
                Console.WriteLine($"Invalid --watchdog-ms value '{watchdogMs}'; expected >= 200");
                return 2;
            }

            var timeout = TimeSpan.FromMilliseconds(ms);
            options.ActionWatchdogHibernate = timeout;
            options.ActionWatchdogSleep = timeout;
            options.ActionWatchdogShutdown = timeout;
            log.Warn($"DEV: action watchdogs shortened to {ms} ms (dev only; service uses production timers)");
        }

        // DEV-only: override the configured power-action delay (config powerDelaySeconds, 0..60 s, default 10 s)
        // with a short value for demos/tests. The installed service always uses the configured value.
        var delayMs = Program.GetOption(args, "--action-delay-ms");
        if (!string.IsNullOrWhiteSpace(delayMs))
        {
            if (!int.TryParse(delayMs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) || ms < 0 || ms > 60000)
            {
                Console.WriteLine($"Invalid --action-delay-ms value '{delayMs}'; expected 0..60000");
                return 2;
            }

            options.ActionDelayOverride = TimeSpan.FromMilliseconds(ms);
            log.Warn($"DEV: configured power-action delay overridden to {ms} ms (dev only; service uses config powerDelaySeconds)");
        }

        // Dev-only opt-in: re-ACL the custom --data-dir (for testing ProgramData-like hardening). By default the
        // console never touches ACLs of arbitrary directories; the installed service hardens %ProgramData%\AlicePC.
        if (Program.HasFlag(args, "--harden-acl"))
        {
            options.HardenDataAcl = true;
            options.AllowNonCanonicalDataAcl = true;
            log.Warn($"DEV: ACL hardening enabled for custom data directory {dataDir} (--harden-acl; dangerous roots are refused)");
        }

        var engine = new AgentEngine(options);
        var exit = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            exit.Set();
        };

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
    Console.WriteLine($"Smart PC {BuildInfo.Version} DEV CONSOLE: transport={transport}, pipe={pipeName}, dataDir={dataDir}");
            Console.WriteLine("Power actions are SIMULATED (no real shutdown/sleep/hibernate). Press Ctrl+C to stop.");
            exit.Wait();
        }
        catch (Exception ex)
        {
            log.Error($"CONSOLE error: {ex.GetType().Name}: {ex.Message}");
            Console.WriteLine($"Error: {ex.Message}");
            return 1;
        }
        finally
        {
            try
            {
                engine.StopAsync().GetAwaiter().GetResult();
            }
            catch
            {
                // ignore
            }

            exit.Dispose();
        }

        log.Info("CONSOLE stopped");
        return 0;
    }
}
