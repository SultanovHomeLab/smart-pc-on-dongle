using AlicePC.Firmware.Mock;
using AlicePC.Firmware.Ports;
using AlicePC.Firmware.Rom;

namespace AlicePC.Firmware;

/// <summary>HELLO reported by the dongle after flashing (direct probe or the agent service status).</summary>
public sealed record FwHelloResult(string Firmware, bool Ota, string? Port = null, bool FromService = false);

/// <summary>
/// Hardware/OS boundary of the "flash a new board" flow: port scan, byte transport, post-reset dongle
/// detection and HELLO probe. Production = <see cref="WindowsFlashEnvironment"/> (WMI + SerialPort);
/// tests/demo = <see cref="MockFlashEnvironment"/> (in-memory ESP32-S3 ROM emulator, no hardware touched).
/// </summary>
public interface IFlashEnvironment
{
    /// <summary>Current Espressif USB CDC ports (ROM 303A:1001 and dongle 303A:82A0).</summary>
    IReadOnlyList<EspPortInfo> FindEspPorts();

    /// <summary>Factory for the ROM transport of a COM port (production: SerialByteTransport; mock: in-memory ROM).</summary>
    Func<string, IByteTransport> TransportFactory { get; }

    /// <summary>
    /// v0.5.1: resolves the ROM port after a DTR/RTS download-mode reset (the chip may re-enumerate on
    /// another COM). Production uses PnP by VID/PID (303A:1001; the same COM if still present, else the single ROM
    /// port); the mock keeps the port. Default: keep the current port.
    /// </summary>
    string? ResolveRomPort(string currentPort) => currentPort;

    /// <summary>Waits for a NEW dongle port (303A:82A0) that was not present before flashing (so an old dongle that
    /// stayed connected is never mistaken for the freshly flashed board).</summary>
    EspPortInfo? WaitForNewDongle(IReadOnlySet<string> existingDonglePorts, int timeoutMs, CancellationToken ct);

    /// <summary>Best-effort HELLO read from the freshly flashed dongle port; null when the port is busy/unavailable.</summary>
    Task<FwHelloResult?> ProbeHelloAsync(string comPort, CancellationToken ct);
}

/// <summary>Production environment: real WMI port discovery + real serial ROM transport / HELLO probe.</summary>
public sealed class WindowsFlashEnvironment : IFlashEnvironment
{
    private readonly string _agentVersion;

    public WindowsFlashEnvironment(string agentVersion)
    {
        _agentVersion = agentVersion;
    }

    public IReadOnlyList<EspPortInfo> FindEspPorts() => EspPortLocator.FindEspPorts();

    public Func<string, IByteTransport> TransportFactory => static port => new SerialByteTransport(port);

    public string? ResolveRomPort(string currentPort) => EspPortLocator.ResolveRomPortAfterReset(currentPort);

    public EspPortInfo? WaitForNewDongle(IReadOnlySet<string> existingDonglePorts, int timeoutMs, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        do
        {
            ct.ThrowIfCancellationRequested();
            var found = EspPortLocator.FindDonglePorts()
                .FirstOrDefault(p => !existingDonglePorts.Contains(p.ComPort));
            if (found != null)
            {
                return found;
            }

            Thread.Sleep(400);
        }
        while (Environment.TickCount64 < deadline);
        return null;
    }

    public async Task<FwHelloResult?> ProbeHelloAsync(string comPort, CancellationToken ct)
    {
        try
        {
            var hello = await FlasherAsync.ReadHelloAsync(comPort, 5000, _agentVersion, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(hello))
            {
                return null;
            }

            var fields = DongleHello.ParseFields(hello);
            var fw = fields.TryGetValue("fw", out var value) ? value : string.Empty;
            return new FwHelloResult(fw, DongleHello.HasOta(hello), comPort);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// In-memory environment for tests and the dev demo (<c>--mock-flash</c>): an ESP32-S3 ROM emulator, a fake port
/// list (ROM and dongle ports by VID/PID) and a synthetic HELLO. It never opens a real COM port. Scenario names
/// inject failures: port_busy, wrong_chip, drop_data, md5, no_hello, hello_mismatch, hello_no_ota.
/// </summary>
public sealed class MockFlashEnvironment : IFlashEnvironment
{
    private string? _scenario;
    private MockEsp32S3Rom _rom;

    public MockFlashEnvironment(IEnumerable<EspPortInfo>? ports = null)
    {
        _rom = new MockEsp32S3Rom();
        if (ports != null)
        {
            Ports.AddRange(ports);
        }
    }

    /// <summary>The emulated flash (4 MB array) for byte-level assertions (NVS/otadata untouched, segments written).</summary>
    public MockEsp32S3Rom Rom => _rom;

    public List<EspPortInfo> Ports { get; } = new();

    public string NewDonglePort { get; set; } = "COM16";

    public string HelloVersion { get; set; } = EmbeddedFirmware.BuiltInVersion;

    public bool HelloOta { get; set; } = true;

    public string? Scenario
    {
        get => _scenario;
        set
        {
            _scenario = value;
            ApplyScenario();
        }
    }

    public int TransportOpened { get; private set; }

    public string? LastOpenedPort { get; private set; }

    /// <summary>v0.5.1: boot-loop blank board — the ROM port is momentarily absent every other scan
    /// until the flasher enters download mode (after that it stays present).</summary>
    public bool BootLoopPort { get; set; }

    private int _portScans;

    public static EspPortInfo RomPort(string com = "COM15") =>
        new(com, 0x303A, 0x1001, $"USB\\VID_303A&PID_1001&MI_00\\mock", $"USB Serial Device ({com})");

    public static EspPortInfo DonglePort(string com = "COM16") =>
            new(com, 0x303A, 0x82A0, $"USB\\VID_303A&PID_82A0&MI_00\\mock", $"Smart PC On Dongle ({com})");

    public IReadOnlyList<EspPortInfo> FindEspPorts()
    {
        if (BootLoopPort && _rom.BootLoop && _rom.DownloadModeEntries == 0)
        {
            _portScans++;
            if (_portScans % 2 == 0)
            {
                return Ports.Where(p => !p.IsRom).ToList();
            }
        }

        return Ports.ToList();
    }

    public Func<string, IByteTransport> TransportFactory => port =>
    {
        TransportOpened++;
        LastOpenedPort = port;
        if (_scenario == "port_busy")
        {
            throw new FlasherException(FlasherErrorCode.PortBusy, $"mock: port {port} is busy");
        }

        return _rom;
    };

    /// <summary>
    /// v0.5.2: the boot-loop port comes and goes. Until the download-mode pulse has caught the board, every
    /// other resolver poll reports "no ROM port present yet" (null) — the flasher must wait for the port and only
    /// then open a live port and pulse it. After the catch the port is stable (current COM).
    /// </summary>
    public string? ResolveRomPort(string currentPort)
    {
        if (BootLoopPort && _rom.BootLoop && _rom.DownloadModeEntries == 0)
        {
            _romResolveScans++;
            if (_romResolveScans % 2 == 0)
            {
                return null;
            }
        }

        return currentPort;
    }

    private int _romResolveScans;

    public EspPortInfo? WaitForNewDongle(IReadOnlySet<string> existingDonglePorts, int timeoutMs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Ports.RemoveAll(p => p.IsRom);
        if (_scenario == "no_hello")
        {
            Thread.Sleep(Math.Min(Math.Max(0, timeoutMs), 60));
            return null;
        }

        if (!_rom.Rebooted)
        {
            Thread.Sleep(Math.Min(Math.Max(0, timeoutMs), 20));
            return null;
        }

        var com = NewDonglePort;
        if (existingDonglePorts.Any(c => string.Equals(c, com, StringComparison.OrdinalIgnoreCase)))
        {
            com = "COM17";
        }

        var dongle = DonglePort(com);
        if (!Ports.Any(p => string.Equals(p.ComPort, com, StringComparison.OrdinalIgnoreCase)))
        {
            Ports.Add(dongle);
        }

        return dongle;
    }

    public Task<FwHelloResult?> ProbeHelloAsync(string comPort, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        FwHelloResult? result = _scenario switch
        {
            "no_hello" => null,
            "hello_mismatch" => new FwHelloResult("0.3.1", true, comPort),
            "hello_no_ota" => new FwHelloResult(HelloVersion, false, comPort),
            _ => new FwHelloResult(HelloVersion, HelloOta, comPort),
        };
        return Task.FromResult(result);
    }

    private void ApplyScenario()
    {
        _rom = new MockEsp32S3Rom();
        BootLoopPort = false;
        switch (_scenario)
        {
            case "wrong_chip":
                _rom.ChipId = 5;
                break;
            case "drop_data":
                _rom.DropFlashDataResponses = 500;
                break;
            case "md5":
                _rom.CorruptMd5Count = 1;
                break;
            case "boot_loop":
                // v0.5.1: blank board cycling in a boot loop; the flasher's DTR/RTS auto-reset catches it.
                _rom.BootLoop = true;
                BootLoopPort = true;
                break;
            case "boot_loop_drop":
                // Same, but the transport is lost on SYNC until the download-mode reset.
                _rom.BootLoop = true;
                _rom.BootLoopTransportLost = true;
                BootLoopPort = true;
                break;
            case "boot_loop_stuck":
                // The board never answers even after the reset (auto-catch must give up with a clear error).
                _rom.BootLoop = true;
                _rom.BootLoopIgnoreReset = true;
                BootLoopPort = true;
                break;
        }
    }
}
