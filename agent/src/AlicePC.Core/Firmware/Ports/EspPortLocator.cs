using System.Globalization;
using System.Management;
using System.Text.RegularExpressions;

namespace AlicePC.Firmware.Ports;

/// <summary>ESP USB serial interface found in Windows PnP.</summary>
public sealed record EspPortInfo(string ComPort, ushort Vid, ushort Pid, string PnpDeviceId, string Name)
{
    public bool IsRom => Vid == 0x303A && Pid == 0x1001;
    public bool IsDongle => Vid == 0x303A && Pid == 0x82A0;
    public string Kind => IsRom ? "ROM download" : IsDongle ? "Smart PC On Dongle (TinyUSB CDC)" : "Espressif USB serial";
}

/// <summary>
/// Locates ESP32-S3 ports by USB VID/PID (never by "first COM"): ROM downloader = 303A:1001,
/// product firmware (TinyUSB CDC) = 303A:82A0. Logic mirrors the agent's existing SerialPortLocator.
/// </summary>
public static class EspPortLocator
{
    public const string EspressifVid = "303A";
    public const string RomPid = "1001";
    public const string DonglePid = "82A0";

    private static readonly Regex ComRegex = new(@"\((COM\d+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VidPidRegex = new(@"VID_([0-9A-Fa-f]{4})&PID_([0-9A-Fa-f]{4})", RegexOptions.Compiled);

    /// <summary>Parses a PnP Name/PNPDeviceID pair into a port descriptor; null when it is not an ESP COM port.</summary>
    public static EspPortInfo? Parse(string? name, string? pnpId)
    {
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(pnpId))
        {
            return null;
        }
        var com = ComRegex.Match(name);
        var vidpid = VidPidRegex.Match(pnpId);
        if (!com.Success || !vidpid.Success)
        {
            return null;
        }
        if (!string.Equals(vidpid.Groups[1].Value, EspressifVid, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new EspPortInfo(
            com.Groups[1].Value.ToUpperInvariant(),
            ushort.Parse(vidpid.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            ushort.Parse(vidpid.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            pnpId,
            name);
    }

    /// <summary>All Espressif USB CDC ports currently present (ROM, dongle, other Espressif boards).</summary>
    public static List<EspPortInfo> FindEspPorts()
    {
        var result = new List<EspPortInfo>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE PNPDeviceID LIKE '%VID_303A%'");
            foreach (var item in searcher.Get())
            {
                try
                {
                    var info = Parse(item["Name"] as string, item["PNPDeviceID"] as string);
                    if (info != null && !result.Any(p => string.Equals(p.ComPort, info.ComPort, StringComparison.OrdinalIgnoreCase)))
                    {
                        result.Add(info);
                    }
                }
                catch
                {
                    // skip a broken WMI object
                }
            }
        }
        catch
        {
            // WMI unavailable: return what we have (empty)
        }

        return result.OrderBy(p => PortNumber(p.ComPort)).ToList();
    }

    public static List<EspPortInfo> FindRomPorts() => FindEspPorts().Where(p => p.IsRom).ToList();

    /// <summary>
    /// v0.5.1: picks the ROM port to use after a DTR/RTS download-mode reset. The chip may re-enumerate
    /// on another COM port, so the current port is preferred if it is still present as 303A:1001; otherwise the
    /// single ROM port present is used. Returns null when no ROM port is present or the choice is ambiguous
    /// (several ROM ports: never guess).
    /// </summary>
    public static string? ResolveRomPortAfterReset(string currentPort)
    {
        var roms = FindRomPorts();
        if (roms.Any(p => string.Equals(p.ComPort, currentPort, StringComparison.OrdinalIgnoreCase)))
        {
            return currentPort;
        }

        return roms.Count == 1 ? roms[0].ComPort : null;
    }

    public static List<EspPortInfo> FindDonglePorts() => FindEspPorts().Where(p => p.IsDongle).ToList();

    /// <summary>Polls PnP until a 303A:82A0 dongle port appears, or the timeout expires.</summary>
    public static EspPortInfo? WaitForDongle(int timeoutMs, int pollMs = 500, CancellationToken ct = default)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        do
        {
            ct.ThrowIfCancellationRequested();
            var dongle = FindDonglePorts().FirstOrDefault();
            if (dongle != null)
            {
                return dongle;
            }
            Thread.Sleep(pollMs);
        } while (Environment.TickCount64 < deadline);
        return null;
    }

    /// <summary>Waits until the given COM port is no longer present in PnP (e.g. ROM port disappears after reset).</summary>
    public static bool WaitForPortGone(string comPort, int timeoutMs, int pollMs = 100, CancellationToken ct = default)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        do
        {
            ct.ThrowIfCancellationRequested();
            if (!FindEspPorts().Any(p => string.Equals(p.ComPort, comPort, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
            Thread.Sleep(pollMs);
        } while (Environment.TickCount64 < deadline);
        return false;
    }

    public static int PortNumber(string? comPort)
    {
        if (string.IsNullOrEmpty(comPort))
        {
            return int.MaxValue;
        }
        var digits = new string(comPort.Where(char.IsDigit).ToArray());
        return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : int.MaxValue;
    }
}
