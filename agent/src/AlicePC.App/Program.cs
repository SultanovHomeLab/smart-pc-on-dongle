using System.Runtime.InteropServices;
using System.ServiceProcess;
using AlicePC.Agent;
using AlicePC.Config;
using AlicePC.Connectivity;
using AlicePC.Localization;
using AlicePC.Power;
using AlicePC.Service;
using AlicePC.SystemIntegration;
using AlicePC.Tray;

namespace AlicePC;

internal static class Program
{
    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    [STAThread]
    private static int Main(string[] args)
    {
        var mode = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "tray";
        try
        {
            return mode switch
            {
                "tray" => RunTray(args.Skip(1).ToArray()),
                "service" => RunService(),
                "console" => ConsoleHost.Run(args.Skip(1).ToArray()),
                "diagnose" => RunDiagnose(args.Skip(1).ToArray()),
                "status" => RunPipeReadCommand(args.Skip(1).ToArray(), status: true),
                "getconfig" => RunPipeReadCommand(args.Skip(1).ToArray(), status: false),
                "service-install" => RunServiceInstall(args.Skip(1).ToArray()),
                "service-uninstall" => RunServiceCommand(ServiceInstaller.Uninstall, "uninstall"),
                "service-start" => RunServiceCommand(ServiceInstaller.Start, "start"),
                "service-stop" => RunServiceCommand(ServiceInstaller.Stop, "stop"),
                "version" or "--version" or "-v" => PrintVersion(),
                "help" or "--help" or "-h" or "/?" => PrintHelp(),
                _ => UnknownCommand(mode),
            };
        }
        catch (Exception ex)
        {
            AttachParentConsole();
            TryWriteCrashLog(ex);
            Console.WriteLine($"Smart PC fatal error: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static void AttachParentConsole()
    {
        try
        {
            AttachConsole(AttachParentProcess);
        }
        catch
        {
            // no parent console (e.g. launched from Explorer)
        }
    }

    private static int PrintVersion()
    {
        AttachParentConsole();
        Console.WriteLine($"Smart PC {BuildInfo.Version}");
        return 0;
    }

    private static int PrintHelp()
    {
        AttachParentConsole();
        Console.WriteLine($"Smart PC {BuildInfo.Version}");
        Console.WriteLine("Usage:");
        Console.WriteLine("  SmartPC.exe [tray]                 Run the tray application (default; user session)");
    Console.WriteLine("      tray --tab status|pairing|settings|system|update   Open the settings window on this tab at start (demo/CLI)");
        Console.WriteLine("  SmartPC.exe service                Run as a Windows service (used by SCM; do not start manually)");
        Console.WriteLine("  SmartPC.exe console [options]      DEV: run the service core in the foreground with simulated power actions");
        Console.WriteLine("      --tcp <host:port>              DEV: use the TCP mock dongle instead of a serial port");
        Console.WriteLine("      --wifi-host <host[:port]>      DEV/demo: try this Wi-Fi dongle address first (manual host; discovery stays the fallback)");
        Console.WriteLine("      --wifi-token <64hex>           DEV/demo: Wi-Fi access token for the mock dongle (saved to config; never logged)");
        Console.WriteLine("      --serial-port <COMx>           DEV: force a manual COM port (e.g. COM15 for a stage-A board)");
        Console.WriteLine("      --data-dir <dir>               Use a custom data directory instead of %ProgramData%\\SmartPC");
        Console.WriteLine("      --pipe <name>                  Named pipe name (default SmartPC.Agent.v1)");
        Console.WriteLine("      --verbose                      Include debug lines (TX/RX) on the console");
        Console.WriteLine("      --fake-power-stuck             DEV demo: simulated hibernate/shutdown is accepted but the PC stays up");
        Console.WriteLine("      --watchdog-ms <ms>             DEV demo: shorten action watchdogs (>= 200 ms; service uses production timers)");
        Console.WriteLine("      --action-delay-ms <ms>         DEV demo: override the configured power delay (0..60000 ms; config powerDelaySeconds is 0..60 s, default 10)");
        Console.WriteLine("      --harden-acl                   DEV: apply the ProgramData-style ACL to this --data-dir (service enables it itself)");
        Console.WriteLine("  SmartPC.exe diagnose [--data-dir <dir>]   Print environment diagnostics (does not open COM ports)");
        Console.WriteLine("  SmartPC.exe service-install [--start]     Install/update the service and optionally start it (admin)");
        Console.WriteLine("  SmartPC.exe service-uninstall             Stop and remove the service (admin)");
        Console.WriteLine("  SmartPC.exe service-start | service-stop  Start/stop the service (admin)");
        Console.WriteLine("  SmartPC.exe status [--pipe <name>]        Print service status JSON via the named pipe (read-only)");
        Console.WriteLine("  SmartPC.exe getconfig [--pipe <name>]     Print the effective config JSON via the named pipe");
        Console.WriteLine("  SmartPC.exe version | help");
        return 0;
    }

    private static int UnknownCommand(string mode)
    {
        AttachParentConsole();
        Console.WriteLine($"Unknown command '{mode}'.");
        PrintHelp();
        return 2;
    }

    // ------------------------------------------------------------------ service host

    private static int RunService()
    {
        try
        {
            var logs = AppPaths.DefaultLogsDirectory;
            Directory.CreateDirectory(logs);
            var crashLogger = new FileLogger(Path.Combine(logs, "agent.log"), 5 * 1024 * 1024, 5, includeDebug: false);
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception ex)
                {
                    crashLogger.Error($"UNHANDLED {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
                }
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                crashLogger.Error($"UNOBSERVED TASK {e.Exception.GetType().Name}: {e.Exception.Message}");
                e.SetObserved();
            };
        }
        catch
        {
            // logging setup must not prevent the service from starting
        }

        ServiceBase.Run(new AliceService());
        return 0;
    }

    private static void TryWriteCrashLog(Exception ex)
    {
        try
        {
            var dir = AppPaths.DefaultLogsDirectory;
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "agent.log"), $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [ERROR] FATAL {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex}{Environment.NewLine}");
        }
        catch
        {
            // ignore
        }
    }

    // ------------------------------------------------------------------ tray

    private static int RunTray(string[] args)
    {
        var dataDir = GetOption(args, "--data-dir") ?? AppPaths.DefaultDataDirectory;
        var pipeName = GetOption(args, "--pipe") ?? PipeProtocol.DefaultPipeName;
        var tabOption = GetOption(args, "--tab")?.Trim().ToLowerInvariant();
        var startupTab = tabOption switch
        {
            "pairing" => SettingsTab.Pairing,
            "settings" => SettingsTab.Settings,
            "system" => SettingsTab.System,
            "update" => SettingsTab.Update,
            _ => SettingsTab.Status,
        };
        var openSettingsOnStart = !string.IsNullOrWhiteSpace(tabOption);
        // v0.3.3 (dev/demo only): --mock-flash runs the "Flash a new board" wizard against the in-memory
        // ESP32-S3 ROM emulator (no real COM port is opened); --mock-flash-scenario injects a failure/state
        // (no_board, only_dongle, multiple, rom_with_dongle, port_busy, wrong_chip, drop_data, md5, no_hello,
        // hello_mismatch). Ignored for the installed tray (not passed by autostart).
        var mockFlash = args.Any(a => string.Equals(a, "--mock-flash", StringComparison.OrdinalIgnoreCase));
        var mockFlashScenario = GetOption(args, "--mock-flash-scenario");

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        ILogger log = CreateTrayLogger(dataDir);
        Application.ThreadException += (_, e) =>
        {
            log.Error($"TRAY unhandled UI exception: {e.Exception.GetType().Name}: {e.Exception.Message}");
            try
            {
                var lang = ResolveTrayLanguage(null, dataDir);
                DialogForm.ShowMessage(null, L10n.Get(lang, "dialog.title"), L10n.Get(lang, "error.internal") + "\n\n" + e.Exception.Message, L10n.Get(lang, "dialog.ok"));
            }
            catch
            {
                // ignore
            }
        };

        // Single instance per user session (per pipe). A second launch just asks the running tray to open settings.
        // The installed tray uses the default pipe and therefore the default mutex/event names (SmartPC.Tray since
        // v0.5.0; the legacy AlicePC.Tray belonged to the old 0.4.x tray). A dev/demo tray
        // with a custom --pipe gets its own pair, so it can run next to the installed tray without hijacking it.
        var isDefaultPipe = string.Equals(pipeName, PipeProtocol.DefaultPipeName, StringComparison.OrdinalIgnoreCase);
        var trayInstance = isDefaultPipe ? "SmartPC.Tray" : "SmartPC.Tray." + SafeInstanceSuffix(pipeName);
        var mutexName = @"Local\" + trayInstance;
        var showEventName = mutexName + ".Show";
        using var mutex = new Mutex(true, mutexName, out var createdNew);
        if (!createdNew)
        {
            try
            {
                using var showEvent = EventWaitHandle.OpenExisting(showEventName);
                showEvent.Set();
            }
            catch
            {
                // The first instance may still be starting; nothing else to do.
            }

            return 0;
        }

        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, showEventName);
        log.Info($"TRAY start version={BuildInfo.Version} pipe={pipeName} dataDir={dataDir}");
        using var context = new TrayAppContext(dataDir, pipeName, log, showSignal, startupTab, openSettingsOnStart, mockFlash, mockFlashScenario);
        Application.Run(context);
        log.Info("TRAY exit");
        return 0;
    }

    /// <summary>Maps a pipe name to a safe suffix for the tray mutex/event names (letters, digits, '.', '-', '_').</summary>
    private static string SafeInstanceSuffix(string pipeName)
    {
        var chars = pipeName.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_').ToArray();
        var suffix = new string(chars);
        return suffix.Length == 0 ? "custom" : suffix;
    }

    private static ILogger CreateTrayLogger(string dataDir)
    {
        try
        {
            var logsDir = AppPaths.LogsDirectory(dataDir);
            Directory.CreateDirectory(logsDir);
            var probe = Path.Combine(logsDir, $".tray-write-test-{Environment.ProcessId}");
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            return new FileLogger(Path.Combine(logsDir, "tray.log"), 2 * 1024 * 1024, 3, includeDebug: true);
        }
        catch
        {
            try
            {
                var fallback = AppPaths.TrayFallbackLogsDirectory;
                Directory.CreateDirectory(fallback);
                return new FileLogger(Path.Combine(fallback, "tray.log"), 2 * 1024 * 1024, 3, includeDebug: true);
            }
            catch
            {
                return NullLogger.Instance;
            }
        }
    }

    /// <summary>Best-effort language for dialogs shown before/without service: config file, else system UI culture.</summary>
    private static string ResolveTrayLanguage(AgentStatus? status, string dataDir)
    {
        string? configured = null;
        if (status?.ConfigLanguage != null)
        {
            configured = status.ConfigLanguage;
        }
        else
        {
            try
            {
                var store = new ConfigStore(dataDir);
                if (store.TryRead(out var cfg) && cfg != null)
                {
                    configured = cfg.Language;
                }
            }
            catch
            {
                // ignore
            }
        }

        return L10n.ResolveLanguage(configured);
    }

    // ------------------------------------------------------------------ diagnostics

    private static int RunDiagnose(string[] args)
    {
        AttachParentConsole();
        var dataDir = GetOption(args, "--data-dir") ?? AppPaths.DefaultDataDirectory;
        Console.WriteLine($"Smart PC {BuildInfo.Version}");
        Console.WriteLine($"Data directory: {dataDir} (exists={Directory.Exists(dataDir)})");
        Console.WriteLine($"Administrator: {ServiceInstaller.IsAdministrator()}");
        Console.WriteLine($"Service '{ServiceInstaller.ServiceName}': {ServiceInstaller.QueryState()}");
        var ping = new PipeClient().PingAsync().GetAwaiter().GetResult();
        Console.WriteLine($"Service pipe reachable: {(ping?.Ok == true ? "yes" : "no")}");
        Console.WriteLine("Physical Ethernet adapters (WOL candidates):");
        var adapters = MacDetector.DetectAdapters();
        if (adapters.Count == 0)
        {
            Console.WriteLine("  (none found)");
        }

        foreach (var adapter in adapters)
        {
            Console.WriteLine($"  [{(adapter.IsUp ? "up" : "down")}] {adapter.Name} | {adapter.Description} | {adapter.MacDisplay}");
        }

        Console.WriteLine($"Detected WOL MAC: {adapters.FirstOrDefault()?.MacDisplay ?? "(none)"}");
        var donglePorts = SerialPortLocator.FindDongleComPorts();
        Console.WriteLine($"Dongle ports (VID_303A&PID_82A0): {(donglePorts.Count == 0 ? "(none)" : string.Join(", ", donglePorts))}");
        Console.WriteLine($"COM ports present (not opened): {string.Join(", ", SerialPortLocator.GetAllComPorts())}");
        // v0.4.0: Wi‑Fi fallback diagnostics. Read-only: the token value is never printed (only configured/not).
        try
        {
            var configPath = Path.Combine(dataDir, ConfigStore.ConfigFileName);
            if (File.Exists(configPath))
            {
                var store = new ConfigStore(dataDir);
                var created = false;
                var cfg = store.LoadOrCreate(null, null, out created);
                var wifi = cfg.Wifi ?? new WifiConfig();
                var host = string.IsNullOrWhiteSpace(wifi.Host) ? "(auto: UDP discovery)" : wifi.Host;
                Console.WriteLine($"Wi-Fi fallback: enabled={wifi.Enabled} host={host} port={wifi.Port} access={((WifiAuth.IsValidTokenHex(wifi.Token ?? string.Empty)) ? "configured" : "not configured")}");
                if (wifi.Enabled)
                {
                    Console.WriteLine("Wi-Fi discovery broadcast endpoints: " + string.Join(", ", WifiDiscovery.BuildBroadcastEndpoints(wifi.Port)));
                }
            }
            else
            {
                Console.WriteLine("Wi-Fi fallback: config.json not found (defaults: enabled, auto discovery, port 3232; access not configured)");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Wi-Fi fallback: cannot read config ({ex.GetType().Name}: {ex.Message})");
        }

        Console.WriteLine("Note: diagnose does not open COM ports and does not change the system.");
        return 0;
    }

    /// <summary>Support CLI: prints the service status/config JSON over the named pipe (read-only).</summary>
    private static int RunPipeReadCommand(string[] args, bool status)
    {
        AttachParentConsole();
        var pipeName = GetOption(args, "--pipe") ?? PipeProtocol.DefaultPipeName;
        var client = new PipeClient(pipeName, connectTimeoutMs: 1200, ioTimeoutMs: 4000);
        var response = status
            ? client.GetStatusAsync().GetAwaiter().GetResult()
            : client.GetConfigAsync().GetAwaiter().GetResult();
        if (response?.Ok != true)
        {
            Console.WriteLine(response == null
                ? "Service pipe is not reachable (service not installed/running, or wrong --pipe)."
                : $"Request failed: {response.Error} {response.Detail}".Trim());
            return 1;
        }

        var payload = status ? (object?)response.Status : response.Config;
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(payload, ConfigJson.Options));
        return 0;
    }

    // ------------------------------------------------------------------ service install helpers

    private static int RunServiceInstall(string[] args)
    {
        AttachParentConsole();
        var start = args.Any(a => string.Equals(a, "--start", StringComparison.OrdinalIgnoreCase));
        var result = ServiceInstaller.Install(Environment.ProcessPath, start);
        Console.WriteLine(result.Message);
        return result.Ok ? 0 : result.ExitCode == 0 ? 1 : result.ExitCode;
    }

    private static int RunServiceCommand(Func<ScmResult> action, string name)
    {
        AttachParentConsole();
        var result = action();
        Console.WriteLine(result.Message);
        return result.Ok ? 0 : result.ExitCode == 0 ? 1 : result.ExitCode;
    }

    // ------------------------------------------------------------------ arg helpers

    internal static string? GetOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1];
            }
        }

        return null;
    }

    internal static bool HasFlag(string[] args, string name) =>
        args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
}
