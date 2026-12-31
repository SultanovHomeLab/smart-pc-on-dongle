using AlicePC.Firmware.Ports;

namespace AlicePC.Firmware;

public enum FlashPortStatus
{
    /// <summary>No Espressif port at all: nothing plugged in / no bootloader mode.</summary>
    NoBoard,
    /// <summary>Only an already flashed AlicePC dongle (303A:82A0) is present — never a flash target.</summary>
    OnlyDongle,
    /// <summary>Exactly one ROM port (303A:1001) — the flash target.</summary>
    OneRom,
    /// <summary>More than one ROM port — the user must choose; nothing is guessed.</summary>
    MultipleRoms,
    /// <summary>One ROM port plus the current dongle (303A:82A0): the dongle stays untouched.</summary>
    RomWithDongle,
}

/// <summary>Result of scanning Espressif USB ports for the "flash a new board" wizard.</summary>
public sealed record FlashPortSelection(
    FlashPortStatus Status,
    IReadOnlyList<EspPortInfo> RomPorts,
    IReadOnlyList<EspPortInfo> DonglePorts,
    EspPortInfo? Selected)
{
    public bool CanFlash => Selected != null;
}

/// <summary>
/// Pure port-selection policy (v0.3.3, review): ROM = 303A:1001 (usually COM15), active dongle =
/// 303A:82A0 (COM16, owned by the service). Only a ROM port may be a flash target; an active dongle is never
/// opened or written. Several ROM ports are not guessed: the user picks one. No "first COM" heuristics.
/// </summary>
public static class FlashPortSelector
{
    public static FlashPortSelection Select(IReadOnlyList<EspPortInfo> ports)
    {
        var roms = ports.Where(p => p.IsRom).OrderBy(p => EspPortLocator.PortNumber(p.ComPort)).ToList();
        var dongles = ports.Where(p => p.IsDongle).OrderBy(p => EspPortLocator.PortNumber(p.ComPort)).ToList();

        if (roms.Count == 0)
        {
            return new FlashPortSelection(
                dongles.Count > 0 ? FlashPortStatus.OnlyDongle : FlashPortStatus.NoBoard,
                roms,
                dongles,
                null);
        }

        if (roms.Count == 1)
        {
            return new FlashPortSelection(
                dongles.Count > 0 ? FlashPortStatus.RomWithDongle : FlashPortStatus.OneRom,
                roms,
                dongles,
                roms[0]);
        }

        return new FlashPortSelection(FlashPortStatus.MultipleRoms, roms, dongles, null);
    }

    /// <summary>True when the given COM port is an active AlicePC dongle (303A:82A0) — must never be flashed.</summary>
    public static bool IsActiveDongle(IReadOnlyList<EspPortInfo> ports, string? comPort) =>
        !string.IsNullOrEmpty(comPort) &&
        ports.Any(p => p.IsDongle && string.Equals(p.ComPort, comPort, StringComparison.OrdinalIgnoreCase));
}
