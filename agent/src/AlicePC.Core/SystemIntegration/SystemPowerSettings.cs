using System.Globalization;
using System.Management;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AlicePC.SystemIntegration;

/// <summary>
/// Allowlisted Windows power settings (v0.2.0). The pipe accepts only these keys; a value is a small
/// integer (0/1 for toggles; 0..4 for the power and sleep button actions — 4 = "Turn off display", v0.7.12 — and
/// 0..3 for the lid action; nic.wake/donglehid.wake/buttons.unhide are enable-only, value 1; nic.wakepattern /
/// nic.pme / nic.wol are 0/1: 0 = disable, 1 = enable; v0.4.3, ; v0.7.12).
/// No arbitrary command text ever reaches powercfg/PowerShell:
/// keys and values are validated here and mapped to fixed commands inside WindowsSystemPowerSettings.
/// </summary>
public static class SystemSettingKeys
{
    public const string PowerButtonAc = "powerbutton.ac";
    public const string PowerButtonDc = "powerbutton.dc";
    public const string SleepButtonAc = "sleepbutton.ac";
    public const string SleepButtonDc = "sleepbutton.dc";
    public const string LidActionAc = "lidaction.ac";
    public const string LidActionDc = "lidaction.dc";
    public const string HibernateEnabled = "hibernate.enabled";
    public const string FastStartupEnabled = "faststartup.enabled";
    public const string NicWake = "nic.wake";
    public const string DongleHidWake = "donglehid.wake";
    /// <summary>v0.4.3: NIC advanced property "Wake on Pattern Match" (0 = disable, 1 = enable). Not needed
    /// for AlicePC (the dongle wakes the PC with a magic packet), but it may cause random wake-ups; only the user
    /// changes it (via the System settings tab or the allowlisted pipe command), the agent never changes it on its own.</summary>
    public const string NicWakePattern = "nic.wakepattern";
    /// <summary>v0.7.12: NIC advanced property "Enable PME" (0 = Disabled, 1 = Enabled). Without PME an
    /// Intel NIC does not wake the PC from a full shutdown (S5). Only the user changes it (explicit button /
    /// allowlisted pipe command); the agent never changes it automatically.</summary>
    public const string NicPme = "nic.pme";
    /// <summary>v0.7.12: NIC advanced property "Wake on Magic Packet" (0 = Disabled, 1 = Enabled) — the
    /// magic-packet wake the dongle uses; before 0.7.12 it was only shown, now it can be changed explicitly.</summary>
    public const string NicWol = "nic.wol";
    /// <summary>v0.7.12: reveal the hidden power-button settings (powercfg -attributes SUB_BUTTONS &lt;guid&gt;
    /// -ATTRIB_HIDE for the five known power-setting GUIDs; value 1 only, explicit user action). Windows hides the
    /// button actions by default on some builds (Attributes=1); this removes the hide (reversible, never automatic).</summary>
    public const string ButtonsUnhide = "buttons.unhide";

    public static readonly IReadOnlyList<string> All = new[]
    {
        PowerButtonAc, PowerButtonDc, SleepButtonAc, SleepButtonDc, LidActionAc, LidActionDc,
        HibernateEnabled, FastStartupEnabled, NicWake, NicWakePattern, NicPme, NicWol, DongleHidWake, ButtonsUnhide,
    };

    public static string Normalize(string? key) => (key ?? string.Empty).Trim().ToLowerInvariant();

    public static bool IsAllowed(string? key) => All.Contains(Normalize(key), StringComparer.Ordinal);

    public static bool IsValidValue(string key, int value) => Normalize(key) switch
    {
        // v0.7.12: action 4 = "Turn off display" — powercfg accepts it for the power and sleep buttons;
        // the lid action keeps 0..3.
        PowerButtonAc or PowerButtonDc or SleepButtonAc or SleepButtonDc => value is >= 0 and <= 4,
        LidActionAc or LidActionDc => value is >= 0 and <= 3,
        HibernateEnabled or FastStartupEnabled => value is 0 or 1,
        // Wake keys are enable-only: the agent/UI never disables wake. Reject 0 instead of silently enabling the
        // device when the caller asked to disable it (review 0.2.0 N2).
        NicWake or DongleHidWake => value == 1,
        NicWakePattern or NicPme or NicWol => value is 0 or 1,
        ButtonsUnhide => value == 1,
        _ => false,
    };

    /// <summary>Human-readable "current" value for the log (what changed: before/after).</summary>
    public static string Describe(SystemSettingsSnapshot? snapshot, string key)
    {
        if (snapshot == null)
        {
            return "unknown";
        }

        switch (Normalize(key))
        {
            case PowerButtonAc: return snapshot.PowerButton.Ac?.ToString(CultureInfo.InvariantCulture) ?? "n/a";
            case PowerButtonDc: return snapshot.PowerButton.Dc?.ToString(CultureInfo.InvariantCulture) ?? "n/a";
            case SleepButtonAc: return snapshot.SleepButton.Ac?.ToString(CultureInfo.InvariantCulture) ?? "n/a";
            case SleepButtonDc: return snapshot.SleepButton.Dc?.ToString(CultureInfo.InvariantCulture) ?? "n/a";
            case LidActionAc: return snapshot.LidClose.Ac?.ToString(CultureInfo.InvariantCulture) ?? "n/a";
            case LidActionDc: return snapshot.LidClose.Dc?.ToString(CultureInfo.InvariantCulture) ?? "n/a";
            case HibernateEnabled: return snapshot.HibernateEnabled switch { true => "1", false => "0", null => "unknown" };
            case FastStartupEnabled: return snapshot.FastStartupEnabled switch { true => "1", false => "0", null => "unknown" };
            case NicWake: return snapshot.NicWakeArmed switch { true => "armed", false => "not_armed", null => "unknown" };
            case NicWakePattern: return snapshot.NicWakeOnPattern switch { true => "1", false => "0", null => "unknown" };
            // v0.7.12: Enable PME / Wake on Magic Packet (0/1) and the hidden button settings (shown/hidden).
            case NicPme: return snapshot.NicEnablePme switch { true => "1", false => "0", null => "unknown" };
            case NicWol: return snapshot.NicWakeOnMagicPacket switch { true => "1", false => "0", null => "unknown" };
            case ButtonsUnhide: return snapshot.HiddenButtonSettings.Count == 0 ? "shown" : "hidden(" + snapshot.HiddenButtonSettings.Count.ToString(CultureInfo.InvariantCulture) + ")";
            case DongleHidWake: return snapshot.DongleHidAllArmed switch { true => "armed", false => "not_armed", null => "unknown" };
            default: return "n/a";
        }
    }
}

public sealed class SystemButtonActions
{
    /// <summary>Action when plugged in: 0=do nothing, 1=sleep, 2=hibernate, 3=shut down, 4=turn off display (v0.7.12);
    /// null = not exposed by Windows.</summary>
    public int? Ac { get; set; }

    /// <summary>Action on battery: same values as <see cref="Ac"/>.</summary>
    public int? Dc { get; set; }

    public bool Supported => Ac.HasValue || Dc.HasValue;
}

public sealed class SystemHidDevice
{
    public string Name { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;

    /// <summary>True when at least one wake entry with this base name is in powercfg wake_armed.</summary>
    public bool Armed { get; set; }

    /// <summary>True when at least one wake entry with this base name is in powercfg wake_programmable.</summary>
    public bool Programmable { get; set; }

    /// <summary>Exact powercfg device name when exactly one programmable entry has this base name (safe to enable).</summary>
    public string? UniqueCandidate { get; set; }

    /// <summary>True when several programmable/armed entries share this base name (Windows cannot map them to the dongle).</summary>
    public bool Ambiguous { get; set; }

    /// <summary>All powercfg entries (armed or programmable) with this base name, for display.</summary>
    public List<string> MatchingEntries { get; set; } = new();
}

/// <summary>Read-only snapshot of the Windows power settings shown on the "System settings" tab.</summary>
public sealed class SystemSettingsSnapshot
{
    public SystemButtonActions PowerButton { get; set; } = new();
    public SystemButtonActions SleepButton { get; set; } = new();
    public SystemButtonActions LidClose { get; set; } = new();

    /// <summary>v0.7.12 (addendum 2): whether the ACPI device actually exists on this PC — PNP0C0C (power
    /// button), PNP0C0E (sleep button), PNP0C0D (lid). Windows keeps LIDACTION/SBUTTONACTION in the scheme even when
    /// the device is absent (a desktop has no lid and often no sleep button), so "powercfg reports the setting" alone
    /// is not enough: an action row is editable only when the device is present. null = could not be determined.</summary>
    public bool? PowerButtonPresent { get; set; }
    public bool? SleepButtonPresent { get; set; }
    public bool? LidPresent { get; set; }

    /// <summary>Hibernation enabled (HKLM Power\HibernateEnabled, or powercfg /a fallback).</summary>
    public bool? HibernateEnabled { get; set; }
    public bool? HibernateAvailable { get; set; }

    /// <summary>Fast Startup (HiberbootEnabled).</summary>
    public bool? FastStartupEnabled { get; set; }

    public string? NicName { get; set; }
    public string? NicDescription { get; set; }
    /// <summary>NIC advanced property "Wake on Magic Packet" (1 = enabled); null when unreadable.</summary>
    public bool? NicWakeOnMagicPacket { get; set; }
    /// <summary>v0.7.12: NIC advanced property "Enable PME" (true = Enabled); null when the adapter does not
    /// expose it or the value cannot be read. Without PME an Intel NIC does not wake the PC from a full shutdown (S5).</summary>
    public bool? NicEnablePme { get; set; }
    /// <summary>v0.7.12 (addendum 3): the keyword actually found for Wake on Magic Packet ("*WakeOnMagicPacket"
    /// or "WakeOnMagicPacket" on some drivers); null when not exposed. Only used for the fixed apply command.</summary>
    public string? NicWakeOnMagicPacketKeyword { get; set; }
    /// <summary>v0.7.12 (addendum 3): the keyword actually found for Enable PME ("EnablePME", "*EnablePME" or
    /// "PMEEnable" on some drivers); null when not exposed.</summary>
    public string? NicEnablePmeKeyword { get; set; }
    /// <summary>v0.4.3: NIC advanced property "Wake on Pattern Match" (true = enabled); null when the adapter
    /// does not expose it or it cannot be read.</summary>
    public bool? NicWakeOnPattern { get; set; }
    /// <summary>Actual registry keyword found for Wake on Pattern Match (e.g. "*WakeOnPattern", or "WakeOnPattern"
    /// on some drivers); null when the property is unavailable. Only used for the fixed apply command.</summary>
    public string? NicWakeOnPatternKeyword { get; set; }
    public bool? NicWakeArmed { get; set; }
    public bool? NicWakeProgrammable { get; set; }

    /// <summary>v0.7.12: power-button settings found in the registry with the hidden attribute
    /// (ATTRIB_HIDE, Attributes bit 0) under Power\PowerSettings\SUB_BUTTONS — Windows hides the button actions on
    /// some builds, so powercfg does not list PBUTTONACTION/SBUTTONACTION/LIDACTION until they are un-hidden. The list
    /// holds only the known GUIDs of the button settings; empty = nothing hidden (or the definitions are missing).</summary>
    public List<string> HiddenButtonSettings { get; set; } = new();

    public List<string> WakeArmed { get; set; } = new();
    public List<string> WakeProgrammable { get; set; } = new();

    public List<SystemHidDevice> DongleHid { get; set; } = new();

    /// <summary>True when the dongle HID devices (VID_303A/PID_82A0) are found and all are in wake_armed.</summary>
    public bool? DongleHidAllArmed { get; set; }

    /// <summary>True when every not-yet-armed dongle HID device has exactly one unambiguous programmable entry.</summary>
    public bool DongleHidCanEnable { get; set; }

    /// <summary>Why the HID wake button is unavailable: none | ambiguous | not_programmable | already_armed | ready.</summary>
    public string DongleHidReason { get; set; } = "none";

    /// <summary>True for the dev console: status is readable, changes are refused.</summary>
    public bool ReadOnly { get; set; }

    public string? Error { get; set; }

    public DateTime ReadAtUtc { get; set; }
}

public sealed class SystemSettingResult
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public string? Detail { get; set; }
    public SystemSettingsSnapshot? Status { get; set; }

    public static SystemSettingResult Fail(string error, string? detail = null) => new() { Ok = false, Error = error, Detail = detail };
    public static SystemSettingResult Fail(string error, string? detail, SystemSettingsSnapshot? status) => new() { Ok = false, Error = error, Detail = detail, Status = status };
    public static SystemSettingResult Success(string? detail = null, SystemSettingsSnapshot? status = null) => new() { Ok = true, Detail = detail, Status = status };
}

/// <summary>Abstraction for the system power settings (real Windows implementation, read-only wrapper, test fake).</summary>
public interface ISystemPowerSettings
{
    string Name { get; }

    bool IsReadOnly { get; }

    /// <summary>Reads the current settings. Implementations should return a snapshot with Error set rather than throw.</summary>
    SystemSettingsSnapshot ReadStatus();

    /// <summary>Applies one allowlisted setting (key + small int value), verifies it by reading back and returns the new snapshot.</summary>
    SystemSettingResult Apply(string key, int value);
}

/// <summary>Read-only wrapper used by the dev console: real read-only status, but Apply is always refused.</summary>
public sealed class ReadOnlySystemPowerSettings : ISystemPowerSettings
{
    private readonly ISystemPowerSettings _inner;

    public ReadOnlySystemPowerSettings(ISystemPowerSettings inner) => _inner = inner;

    public string Name => "read-only(" + _inner.Name + ")";

    public bool IsReadOnly => true;

    public SystemSettingsSnapshot ReadStatus()
    {
        var snapshot = _inner.ReadStatus();
        snapshot.ReadOnly = true;
        return snapshot;
    }

    public SystemSettingResult Apply(string key, int value) =>
        SystemSettingResult.Fail("read_only", "dev console / read-only mode: system settings are never changed");
}

public sealed record SystemCommandResult(int ExitCode, string StdOut, string StdErr);

/// <summary>Runs an executable with an explicit argument list (never through a shell) for system settings.</summary>
public interface ISystemCommandRunner
{
    SystemCommandResult Run(string fileName, IReadOnlyList<string> arguments, int timeoutMs);
}

public sealed class ProcessSystemCommandRunner : ISystemCommandRunner
{
    public SystemCommandResult Run(string fileName, IReadOnlyList<string> arguments, int timeoutMs)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            };
            foreach (var argument in arguments)
            {
                psi.ArgumentList.Add(argument);
            }

            using var process = new System.Diagnostics.Process { StartInfo = psi };
            if (!process.Start())
            {
                return new SystemCommandResult(-1, string.Empty, "process did not start");
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(Math.Max(1000, timeoutMs)))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // ignore
                }

                return new SystemCommandResult(-1, string.Empty, $"timeout after {timeoutMs} ms");
            }

            Task.WaitAll(new Task[] { stdoutTask, stderrTask }, 2000);
            return new SystemCommandResult(process.ExitCode, stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty, stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty);
        }
        catch (Exception ex)
        {
            return new SystemCommandResult(-1, string.Empty, $"{ex.GetType().Name}: {ex.Message}");
        }
    }
}

public interface ISystemRegistryAccess
{
    int? ReadDword(string subKey, string valueName);
    /// <summary>v0.7.12 (addendum 3): a REG_SZ value (e.g. the NIC property REG_SZ "1"/"0", DriverDesc, the
    /// ActivePowerScheme GUID); null when the value is missing or not a string.</summary>
    string? ReadString(string subKey, string valueName);
    /// <summary>v0.7.12 (addendum 3): immediate subkey names (e.g. the adapter class instances NNNN).</summary>
    IReadOnlyList<string> ReadSubKeyNames(string subKey);
    bool WriteDword(string subKey, string valueName, int value);
    /// <summary>v0.7.12 (addendum 3): writes a REG_SZ value (NIC fallback keeps the existing REG_SZ type).</summary>
    bool WriteString(string subKey, string valueName, string value);
}

public sealed class WindowsRegistryAccess : ISystemRegistryAccess
{
    public int? ReadDword(string subKey, string valueName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subKey, writable: false);
            var value = key?.GetValue(valueName);
            if (value is int i)
            {
                return i;
            }

            if (value is long l)
            {
                return (int)l;
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    public bool WriteDword(string subKey, string valueName, int value)
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(subKey, writable: true);
            if (key == null)
            {
                return false;
            }

            key.SetValue(valueName, value, RegistryValueKind.DWord);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public string? ReadString(string subKey, string valueName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subKey, writable: false);
            return key?.GetValue(valueName) as string;
        }
        catch
        {
            return null;
        }
    }

    public IReadOnlyList<string> ReadSubKeyNames(string subKey)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subKey, writable: false);
            return key?.GetSubKeyNames() ?? Array.Empty<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public bool WriteString(string subKey, string valueName, string value)
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(subKey, writable: true);
            if (key == null)
            {
                return false;
            }

            key.SetValue(valueName, value, RegistryValueKind.String);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Parsers for powercfg output (exposed for tests with RU/EN samples).</summary>
public static class PowerCfgParser
{
    private static readonly Regex HexValue = new(@"0x([0-9a-fA-F]{1,8})", RegexOptions.Compiled);
    private static readonly Regex InstanceSuffix = new(@"\s*\(\d{3}\)\s*$", RegexOptions.Compiled);
    private static readonly Regex HexGuid = new(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", RegexOptions.Compiled);

    /// <summary>v0.7.12 (addendum 3): the SUB_BUTTONS setting GUIDs — the stable identity of the power button,
    /// sleep button and lid actions on every Windows 10/11 build and language (the aliases differ: SLEEPBUTTONACTION
    /// on older builds, SBUTTONACTION on the 26H2 build).</summary>
    public const string PowerButtonSettingGuid = "7648efa3-dd9c-4e3e-b566-50f929386280";
    public const string SleepButtonSettingGuid = "96996bc0-ad50-47ec-923b-6f41874dd9eb";
    public const string LidSettingGuid = "5ca83367-6e45-459f-a27b-476b1d01c936";

    private static readonly Regex GuidInLine = new(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.Compiled);

    /// <summary>v0.7.12 (addendum 3): the power scheme GUID from the powercfg /q output — the first GUID in the
    /// text (the "Power Scheme GUID: …" / "GUID схемы питания: …" header is localized, the GUID is not).</summary>
    public static string? TryGetSchemeGuid(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var match = GuidInLine.Match(text);
        return match.Success ? match.Value.ToLowerInvariant() : null;
    }

    /// <summary>
    /// Parses `powercfg /q SCHEME_CURRENT SUB_BUTTONS`: the power button, sleep button and lid AC/DC actions.
    /// v0.7.12 (addendum 3): the setting GUIDs are checked FIRST (a stable identity on every Windows 10/11
    /// build and language); the aliases (PBUTTONACTION, SLEEPBUTTONACTION/SBUTTONACTION, LIDACTION) are the secondary
    /// key. Absent settings stay null (= not exposed by Windows, or hidden) — ReadStatus adds the registry fallback.
    /// </summary>
    public static (SystemButtonActions Power, SystemButtonActions Sleep, SystemButtonActions Lid) ParseButtons(string? text)
    {
        var power = new SystemButtonActions();
        var sleep = new SystemButtonActions();
        var lid = new SystemButtonActions();
        if (string.IsNullOrEmpty(text))
        {
            return (power, sleep, lid);
        }

        SystemButtonActions? current = null;
        var index = 0;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            // v0.7.12 (addendum 3): identify the setting by its GUID first — the powercfg output of every
            // Windows 10/11 build/language carries the setting GUID, while the alias spelling varies (SLEEPBUTTONACTION
            // vs SBUTTONACTION). A GUID line that is not one of the three button settings (scheme / subgroup GUIDs)
            // resets the block; the aliases below stay as the secondary source.
            var guidMatch = GuidInLine.Match(line);
            if (guidMatch.Success)
            {
                var settingGuid = guidMatch.Value.ToLowerInvariant();
                if (settingGuid == PowerButtonSettingGuid)
                {
                    current = power;
                    index = 0;
                    continue;
                }

                if (settingGuid == SleepButtonSettingGuid)
                {
                    current = sleep;
                    index = 0;
                    continue;
                }

                if (settingGuid == LidSettingGuid)
                {
                    current = lid;
                    index = 0;
                    continue;
                }

                current = null;
                index = 0;
                continue;
            }

            // NOTE: "SLEEPBUTTONACTION" ends with "PBUTTONACTION", so the longer alias must be checked first.
            // v0.7.12: this Windows build (10 Enterprise 26H2) prints the sleep-button alias as
            // "SBUTTONACTION" (seen after the button definitions were un-hidden); accept both spellings.
            if (line.Contains("SLEEPBUTTONACTION", StringComparison.OrdinalIgnoreCase) || line.Contains("SBUTTONACTION", StringComparison.OrdinalIgnoreCase))
            {
                current = sleep;
                index = 0;
                continue;
            }

            if (line.Contains("PBUTTONACTION", StringComparison.OrdinalIgnoreCase))
            {
                current = power;
                index = 0;
                continue;
            }

            if (line.Contains("LIDACTION", StringComparison.OrdinalIgnoreCase))
            {
                current = lid;
                index = 0;
                continue;
            }

            if (current == null)
            {
                continue;
            }

            var match = HexValue.Match(line);
            if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            {
                continue;
            }

            if (index == 0)
            {
                current.Ac = value;
            }
            else if (index == 1)
            {
                current.Dc = value;
            }

            index++;
            if (index >= 2)
            {
                current = null;
            }
        }

        return (power, sleep, lid);
    }

    /// <summary>v0.7.12 (addendum 3): like ParseHibernateAvailable, but null means "the text was not
    /// recognized" (foreign build/locale) — the caller then uses the registry HibernateEnabled and hiberfil.sys instead
    /// of claiming "not available".</summary>
    public static bool? ParseHibernateAvailableOrNull(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var unavailable = false;
        var recognized = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.Contains("недоступны", StringComparison.OrdinalIgnoreCase) || line.Contains("not available", StringComparison.OrdinalIgnoreCase))
            {
                unavailable = true;
                recognized = true;
                continue;
            }

            if (line.Contains("Доступны", StringComparison.OrdinalIgnoreCase) || line.Contains("available", StringComparison.OrdinalIgnoreCase))
            {
                recognized = true;
                continue;
            }

            if (line.Contains("Гибернация", StringComparison.OrdinalIgnoreCase) || line.Contains("Hibernate", StringComparison.OrdinalIgnoreCase) || line.Contains("Hibernation", StringComparison.OrdinalIgnoreCase))
            {
                return !unavailable;
            }
        }

        return recognized ? (unavailable ? false : (bool?)null) : null;
    }

    /// <summary>True when `powercfg /a` lists Hibernate/Hibernation among the AVAILABLE sleep states (RU/EN).</summary>
    public static bool ParseHibernateAvailable(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var unavailable = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.Contains("недоступны", StringComparison.OrdinalIgnoreCase) || line.Contains("not available", StringComparison.OrdinalIgnoreCase))
            {
                unavailable = true;
                continue;
            }

            if (!unavailable && (line.Contains("Гибернация", StringComparison.OrdinalIgnoreCase) || line.Contains("Hibernate", StringComparison.OrdinalIgnoreCase) || line.Contains("Hibernation", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Parses `powercfg -devicequery wake_armed|wake_programmable` (one device name per line).</summary>
    public static List<string> ParseDeviceList(string? text)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(text))
        {
            return list;
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("---", StringComparison.Ordinal) || HexGuid.IsMatch(line))
            {
                continue;
            }

            list.Add(line);
        }

        return list;
    }

    /// <summary>Strips the " (NNN)" duplicate-instance suffix powercfg appends to ambiguous device names.</summary>
    public static string BaseDeviceName(string? name) => InstanceSuffix.Replace((name ?? string.Empty).Trim(), string.Empty).Trim();

    public static bool IsSameDevice(string? a, string? b) =>
        string.Equals((a ?? string.Empty).Trim(), (b ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);

    public static bool ListContainsDevice(IEnumerable<string>? list, string? name)
    {
        if (list == null || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var target = name.Trim();
        return list.Any(item => string.Equals(item.Trim(), target, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Real Windows implementation (service / LocalSystem): reads with one fixed PowerShell script for powercfg
/// (UTF-8 JSON; no user input), CIM/WMI for NIC and dongle HID devices, and the registry for hibernate/Fast Startup.
/// Changes are made only with fixed powercfg.exe arguments or registry writes; keys/values are allowlisted by
/// <see cref="SystemSettingKeys"/>; every change is read back. The script contains no interpolated data.
/// </summary>
public sealed class WindowsSystemPowerSettings : ISystemPowerSettings
{
    public const string PowerKey = @"SYSTEM\CurrentControlSet\Control\Power";
    public const string SessionPowerKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Power";
    public const string DongleVidPidPrefix = "HID\\VID_303A&PID_82A0";

    /// <summary>v0.7.12: registry root of the per-setting definitions; the button settings live under
    /// the SUB_BUTTONS subgroup (4f971e89-...). A definition with Attributes bit 0 (ATTRIB_HIDE) set is hidden by
    /// Windows and powercfg does not list it until the hide is removed.</summary>
    public const string PowerSettingsKey = @"SYSTEM\CurrentControlSet\Control\Power\PowerSettings";
    public const string SubButtonsGroupGuid = "4f971e89-eebd-4455-a8de-9e59040e7347";

    /// <summary>v0.7.12: the known power-button setting GUIDs (power button action, sleep button action, lid
    /// close action, and the two further SUB_BUTTONS definitions that Windows hides together with them). ONLY these
    /// GUIDs are ever passed to powercfg -attributes (never anything from a request).</summary>
    public static readonly IReadOnlyList<string> ButtonActionSettingGuids = new[]
    {
        "7648efa3-dd9c-4e3e-b566-50f929386280",
        "96996bc0-ad50-47ec-923b-6f41874dd9eb",
        "5ca83367-6e45-459f-a27b-476b1d01c936",
        "99ff10e7-23b1-4c07-a9d1-5c3206d741b4",
        "833a6b62-dfa4-46d1-82f8-e09e34d029d6",
    };

    /// <summary>v0.7.12: the NIC advanced property keyword for "Enable PME" (REG_SZ "1"/"0"), written by
    /// the same fixed Set-NetAdapterAdvancedProperty script as Wake on Pattern Match. Fixed, never from a request.</summary>
    public const string NicPmeKeyword = "EnablePME";

    /// <summary>v0.7.12: the keyword "Wake on Magic Packet" is read and written under (Intel I211).</summary>
    public const string NicWakeOnMagicPacketKeyword = "*WakeOnMagicPacket";

    // Fixed script, no user input: reads powercfg values as UTF-8 JSON. `[Console]::OutputEncoding = UTF8` makes
    // powercfg emit UTF-8 and PowerShell decode it correctly on both RU and EN Windows.
    public const string PowerCfgReadScript =
        "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; " +
        "$q = (& powercfg.exe /q SCHEME_CURRENT SUB_BUTTONS 2>&1 | Out-String); " +
        "$a = (& powercfg.exe /a 2>&1 | Out-String); " +
        "$wa = @(& powercfg.exe -devicequery wake_armed 2>&1 | ForEach-Object { \"$_\" }); " +
        "$wp = @(& powercfg.exe -devicequery wake_programmable 2>&1 | ForEach-Object { \"$_\" }); " +
        "@{ q = $q; a = $a; armed = $wa; programmable = $wp } | ConvertTo-Json -Compress -Depth 4";

    /// <summary>v0.4.3: fixed PowerShell script for "Wake on Pattern Match". <see cref="BuildNicWakePatternCommand"/>
    /// appends the adapter name, registry keyword and value as single-quoted literals (single quotes are doubled);
    /// the keyword is validated against the two known spellings and the adapter name comes from the snapshot (never
    /// from the pipe request). The whole command is ONE argument of powershell.exe (-Command) — separate arguments
    /// would be re-split on spaces ("Ethernet 2" became "Ethernet" + "2" in testing).</summary>
    public const string NicWakePatternSetScript =
        "& { param($adapter,$keyword,$value) Set-NetAdapterAdvancedProperty -Name $adapter -RegistryKeyword $keyword -RegistryValue ([uint32]$value) -ErrorAction Stop }";

    /// <summary>Builds the one-argument -Command text: fixed scriptblock + single-quoted adapter name, keyword, value
    /// (quotes in the adapter name are doubled, so a strange adapter name stays literal data).</summary>
    public static string BuildNicWakePatternCommand(string adapterName, string keyword, string value)
    {
        static string Quote(string s) => "'" + (s ?? string.Empty).Replace("'", "''") + "'";
        return NicWakePatternSetScript + " " + Quote(adapterName) + " " + Quote(keyword) + " " + Quote(value);
    }

    /// <summary>v0.7.12 (addendum 3): Windows PowerShell 5.1 ships with every Windows 10/11 build; the full
    /// System32 path is used (an unusual PATH does not matter). When the file is missing or disabled the callers fall
    /// back: NIC properties are written to the adapter class registry, the hidden button settings to the setting
    /// definition (both then read back), and the read path uses the registry/WMI fallbacks.</summary>
    public static readonly string PowerShellExe = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    private const string PowerCfgExe = "powercfg.exe";

    private readonly ISystemCommandRunner _runner;
    private readonly ISystemRegistryAccess _registry;
    private readonly Func<IReadOnlyList<AdapterInfo>> _detectAdapters;
    private readonly Func<IReadOnlyList<(string Name, string InstanceId)>> _detectDongleHid;
    private readonly Func<string?, (bool? Enabled, string? Keyword)> _readNicWol;
    private readonly Func<string?, (bool? Enabled, string? Keyword)> _readNicWakePattern;
    private readonly Func<string?, (bool? Enabled, string? Keyword)> _readNicEnablePme;
    private readonly Func<string?, bool?> _readNicWakeArmedWmi;
    private readonly Func<string?, string, (bool? Value, bool Found)> _readNicAdvancedCim;
    private readonly Func<IReadOnlyList<string>?> _detectButtonDevices;
    private readonly Func<bool> _hiberfilExists;

    public WindowsSystemPowerSettings(
        ISystemCommandRunner? runner = null,
        ISystemRegistryAccess? registry = null,
        Func<IReadOnlyList<AdapterInfo>>? detectAdapters = null,
        Func<IReadOnlyList<(string Name, string InstanceId)>>? detectDongleHid = null,
        Func<IReadOnlyList<string>?>? detectButtonDevices = null,
        Func<string?, (bool? Enabled, string? Keyword)>? readNicWol = null,
        Func<string?, (bool? Enabled, string? Keyword)>? readNicWakePattern = null,
        Func<string?, (bool? Enabled, string? Keyword)>? readNicEnablePme = null,
        Func<string?, bool?>? readNicWakeArmedWmi = null,
        Func<string?, string, (bool? Value, bool Found)>? readNicAdvancedCim = null,
        Func<bool>? hiberfilExists = null)
    {
        _runner = runner ?? new ProcessSystemCommandRunner();
        _registry = registry ?? new WindowsRegistryAccess();
        _detectAdapters = detectAdapters ?? MacDetector.DetectAdapters;
        _detectDongleHid = detectDongleHid ?? DetectDongleHidDefault;
        _readNicWol = readNicWol ?? ReadNicWolDefault;
        _readNicWakePattern = readNicWakePattern ?? ReadNicWakePatternDefault;
        _readNicEnablePme = readNicEnablePme ?? ReadNicEnablePmeDefault;
        _readNicWakeArmedWmi = readNicWakeArmedWmi ?? ReadNicWakeArmedWmiDefault;
        _readNicAdvancedCim = readNicAdvancedCim ?? ReadNicAdvancedCimDefault;
        _detectButtonDevices = detectButtonDevices ?? DetectButtonDevicesDefault;
        _hiberfilExists = hiberfilExists ?? HiberfilExistsDefault;
    }

    public string Name => "windows";

    public bool IsReadOnly => false;

    public SystemSettingsSnapshot ReadStatus()
    {
        var snapshot = new SystemSettingsSnapshot { ReadAtUtc = DateTime.UtcNow };
        try
        {
            var raw = ReadPowerCfg();
            if (raw != null)
            {
                var buttons = PowerCfgParser.ParseButtons(raw.Q);
                snapshot.PowerButton = buttons.Power;
                snapshot.SleepButton = buttons.Sleep;
                snapshot.LidClose = buttons.Lid;
                // v0.7.12 (addendum 3): null = the /a text was not recognized (foreign build/locale) — then
                // the registry HibernateEnabled and hiberfil.sys decide below, never a false "not available".
                snapshot.HibernateAvailable = PowerCfgParser.ParseHibernateAvailableOrNull(raw.A);
                snapshot.WakeArmed = raw.Armed;
                snapshot.WakeProgrammable = raw.Programmable;
            }

            // v0.7.12 (addendum 3): the registry is the fallback source for the button actions (hidden
            // settings are not listed in /q at all; some builds/locales may lack the aliases).
            var buttonsFromRegistry = ReadButtonsFromRegistry(raw?.Q);
            if (!snapshot.PowerButton.Supported)
            {
                snapshot.PowerButton = buttonsFromRegistry.Power;
            }

            if (!snapshot.SleepButton.Supported)
            {
                snapshot.SleepButton = buttonsFromRegistry.Sleep;
            }

            if (!snapshot.LidClose.Supported)
            {
                snapshot.LidClose = buttonsFromRegistry.Lid;
            }

            // v0.7.12 (addendum 3): hibernation — the registry HibernateEnabled first, then hiberfil.sys (the
            // file exists only while hibernation is on), then the powercfg /a answer (null = unknown → keep null).
            snapshot.HibernateEnabled = _registry.ReadDword(PowerKey, "HibernateEnabled") is int hibernate
                ? hibernate != 0
                : _hiberfilExists()
                    ? true
                    : snapshot.HibernateAvailable;
            snapshot.FastStartupEnabled = _registry.ReadDword(SessionPowerKey, "HiberbootEnabled") is int fastStartup
                ? fastStartup != 0
                : null;

            // v0.7.12 (addendum 2): the ACPI devices actually present (PNP0C0C power button, PNP0C0E sleep
            // button, PNP0C0D lid). Windows keeps LIDACTION/SBUTTONACTION in the scheme even when the device is absent,
            // so the presence decides whether an action row is editable.
            var buttonDevices = _detectButtonDevices();
            snapshot.PowerButtonPresent = HasButtonDevice(buttonDevices, "PNP0C0C");
            snapshot.SleepButtonPresent = HasButtonDevice(buttonDevices, "PNP0C0E");
            snapshot.LidPresent = HasButtonDevice(buttonDevices, "PNP0C0D");

            var adapters = _detectAdapters();
            var nic = adapters.FirstOrDefault(a => a.InterfaceType.Equals("Ethernet", StringComparison.OrdinalIgnoreCase)) ?? adapters.FirstOrDefault();
            if (nic != null)
            {
                snapshot.NicName = nic.Name;
                snapshot.NicDescription = nic.Description;
                var armedByName = PowerCfgParser.ListContainsDevice(snapshot.WakeArmed, nic.Description) || PowerCfgParser.ListContainsDevice(snapshot.WakeArmed, nic.Name);
                // v0.7.12 (addendum 3): the wake_armed names are localized — when the name-matched list does
                // not contain the adapter, the root\wmi MSPower_DeviceWakeEnable answer is the fallback; a failed WMI
                // query keeps the name-based answer (false).
                snapshot.NicWakeArmed = armedByName || _readNicWakeArmedWmi(nic.Description) == true;
                snapshot.NicWakeProgrammable = PowerCfgParser.ListContainsDevice(snapshot.WakeProgrammable, nic.Description) || PowerCfgParser.ListContainsDevice(snapshot.WakeProgrammable, nic.Name);
                // v0.7.12 (addendum 3): the keyword actually found (CIM first, then the adapter class registry
                // fallback): *WakeOnMagicPacket/WakeOnMagicPacket, *WakeOnPattern/WakeOnPattern, EnablePME/*EnablePME/PMEEnable.
                var wol = _readNicWol(nic.Description);
                snapshot.NicWakeOnMagicPacket = wol.Enabled;
                snapshot.NicWakeOnMagicPacketKeyword = wol.Keyword;
                // v0.4.3: Wake on Pattern Match — read-only here; the value is changed only by an explicit
                // user action (nic.wakepattern via Apply), never automatically.
                var pattern = _readNicWakePattern(nic.Description);
                snapshot.NicWakeOnPattern = pattern.Enabled;
                snapshot.NicWakeOnPatternKeyword = pattern.Keyword;
                // v0.7.12: "Enable PME" — without PME an Intel NIC does not wake the PC from S5. Read-only
                // here; changed only by the explicit "Set up wake from S5" action / the individual button.
                var pme = _readNicEnablePme(nic.Description);
                snapshot.NicEnablePme = pme.Enabled;
                snapshot.NicEnablePmeKeyword = pme.Keyword;
            }

            // v0.7.12: hidden power-button settings (ATTRIB_HIDE, Attributes bit 0). On some Windows builds
            // powercfg does not expose PBUTTONACTION/SBUTTONACTION/LIDACTION until the user un-hides them.
            snapshot.HiddenButtonSettings = ReadHiddenButtonSettings();

            snapshot.DongleHid = BuildDongleHid(_detectDongleHid(), snapshot.WakeArmed, snapshot.WakeProgrammable, out var allArmed, out var canEnable, out var reason);
            snapshot.DongleHidAllArmed = snapshot.DongleHid.Count == 0 ? null : allArmed;
            snapshot.DongleHidCanEnable = canEnable;
            snapshot.DongleHidReason = reason;
        }
        catch (Exception ex)
        {
            snapshot.Error = $"{ex.GetType().Name}: {ex.Message}";
        }

        return snapshot;
    }

    public SystemSettingResult Apply(string key, int value)
    {
        var normalized = SystemSettingKeys.Normalize(key);
        if (!SystemSettingKeys.IsAllowed(normalized))
        {
            return SystemSettingResult.Fail("invalid_setting", "key is not allowlisted");
        }

        if (!SystemSettingKeys.IsValidValue(normalized, value))
        {
            return SystemSettingResult.Fail("invalid_value", "value is out of range");
        }

        try
        {
            switch (normalized)
            {
                case SystemSettingKeys.PowerButtonAc:
                case SystemSettingKeys.PowerButtonDc:
                case SystemSettingKeys.SleepButtonAc:
                case SystemSettingKeys.SleepButtonDc:
                case SystemSettingKeys.LidActionAc:
                case SystemSettingKeys.LidActionDc:
                    return ApplyButtonAction(normalized, value);
                case SystemSettingKeys.HibernateEnabled:
                    return ApplyHibernate(value != 0);
                case SystemSettingKeys.FastStartupEnabled:
                    return ApplyFastStartup(value != 0);
                case SystemSettingKeys.NicWake:
                    return ApplyNicWake();
                case SystemSettingKeys.NicWakePattern:
                    return ApplyNicWakePattern(value != 0);
                // v0.7.12: Enable PME / Wake on Magic Packet (explicit user action only) and the reveal of the
                // hidden power-button settings (fixed powercfg -attributes for the five known GUIDs).
                case SystemSettingKeys.NicPme:
                    return ApplyNicAdvancedSetting(enable: value != 0, s => (s.NicEnablePme, s.NicEnablePmeKeyword), NormalizeEnablePmeKeyword, "Enable PME", "enable_pme");
                case SystemSettingKeys.NicWol:
                    return ApplyNicAdvancedSetting(enable: value != 0, s => (s.NicWakeOnMagicPacket, s.NicWakeOnMagicPacketKeyword), NormalizeWakeOnMagicPacketKeyword, "Wake on Magic Packet", "wake_on_magic_packet");
                case SystemSettingKeys.ButtonsUnhide:
                    return ApplyUnhideButtonSettings();
                case SystemSettingKeys.DongleHidWake:
                    return ApplyDongleHidWake();
                default:
                    return SystemSettingResult.Fail("invalid_setting");
            }
        }
        catch (Exception ex)
        {
            return SystemSettingResult.Fail("exception", $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ apply implementation

    private SystemSettingResult ApplyButtonAction(string key, int value)
    {
        var before = ReadStatus();
        // v0.7.12 (addendum 2): never send powercfg for a device that does not exist on this PC — Windows
        // keeps LIDACTION/SBUTTONACTION in the scheme even on a desktop without a lid / sleep button.
        var present = key switch
        {
            SystemSettingKeys.PowerButtonAc or SystemSettingKeys.PowerButtonDc => before.PowerButtonPresent,
            SystemSettingKeys.SleepButtonAc or SystemSettingKeys.SleepButtonDc => before.SleepButtonPresent,
            _ => before.LidPresent,
        };
        // Addendum 3: presence unknown (null = the PnP detection failed) is fail-open — only a device known to be
        // absent is refused; the UI shows the hint and the device, if present, accepts the value.
        if (present == false)
        {
            return SystemSettingResult.Fail("device_not_present", "the ACPI device for this button/lid is not present on this PC", before);
        }

        var (alias, settingGuid, actions, ac) = key switch
        {
            SystemSettingKeys.PowerButtonAc => ("PBUTTONACTION", PowerCfgParser.PowerButtonSettingGuid, before.PowerButton, true),
            SystemSettingKeys.PowerButtonDc => ("PBUTTONACTION", PowerCfgParser.PowerButtonSettingGuid, before.PowerButton, false),
            SystemSettingKeys.SleepButtonAc => ("SLEEPBUTTONACTION", PowerCfgParser.SleepButtonSettingGuid, before.SleepButton, true),
            SystemSettingKeys.SleepButtonDc => ("SLEEPBUTTONACTION", PowerCfgParser.SleepButtonSettingGuid, before.SleepButton, false),
            SystemSettingKeys.LidActionAc => ("LIDACTION", PowerCfgParser.LidSettingGuid, before.LidClose, true),
            _ => ("LIDACTION", PowerCfgParser.LidSettingGuid, before.LidClose, false),
        };

        if (!actions.Supported)
        {
            return SystemSettingResult.Fail("not_supported", $"{alias} is not exposed by Windows on this PC", before);
        }

        var opt = ac ? "/setacvalueindex" : "/setdcvalueindex";
        // v0.7.12 (addendum 3): the GUID form is primary (SCHEME_CURRENT <SUB_BUTTONS GUID> <setting GUID>
        // <value>) — the aliases may differ between builds; the alias form is the fallback when exit != 0.
        var set = _runner.Run(PowerCfgExe, new[] { opt, "SCHEME_CURRENT", SubButtonsGroupGuid, settingGuid, value.ToString(CultureInfo.InvariantCulture) }, 8000);
        if (set.ExitCode != 0)
        {
            set = _runner.Run(PowerCfgExe, new[] { opt, "SCHEME_CURRENT", "SUB_BUTTONS", alias, value.ToString(CultureInfo.InvariantCulture) }, 8000);
        }

        if (set.ExitCode != 0)
        {
            return SystemSettingResult.Fail("powercfg_failed", $"powercfg {opt} {SubButtonsGroupGuid} {settingGuid} exit={set.ExitCode} (and the alias fallback {alias}) {set.StdErr.Trim()}".Trim(), before);
        }

        var activate = _runner.Run(PowerCfgExe, new[] { "/setactive", "SCHEME_CURRENT" }, 8000);
        if (activate.ExitCode != 0)
        {
            return SystemSettingResult.Fail("powercfg_failed", $"powercfg /setactive exit={activate.ExitCode} {activate.StdErr.Trim()}".Trim(), before);
        }

        var after = ReadStatus();
        var actual = key switch
        {
            SystemSettingKeys.PowerButtonAc => after.PowerButton.Ac,
            SystemSettingKeys.PowerButtonDc => after.PowerButton.Dc,
            SystemSettingKeys.SleepButtonAc => after.SleepButton.Ac,
            SystemSettingKeys.SleepButtonDc => after.SleepButton.Dc,
            SystemSettingKeys.LidActionAc => after.LidClose.Ac,
            _ => after.LidClose.Dc,
        };
        return actual == value
            ? SystemSettingResult.Success($"button action {alias} {(ac ? "AC" : "DC")} = {value}", after)
            : SystemSettingResult.Fail("readback_failed", $"button action {alias} {(ac ? "AC" : "DC")} is {actual?.ToString(CultureInfo.InvariantCulture) ?? "n/a"} after applying {value}", after);
    }

    private SystemSettingResult ApplyHibernate(bool enable)
    {
        var set = _runner.Run(PowerCfgExe, new[] { "/hibernate", enable ? "on" : "off" }, 60000);
        if (set.ExitCode != 0)
        {
            return SystemSettingResult.Fail("powercfg_failed", $"powercfg /hibernate {(enable ? "on" : "off")} exit={set.ExitCode} {set.StdErr.Trim()}".Trim());
        }

        var after = ReadStatus();
        return after.HibernateEnabled == enable
            ? SystemSettingResult.Success($"hibernate {(enable ? "on" : "off")}", after)
            : SystemSettingResult.Fail("readback_failed", $"HibernateEnabled={after.HibernateEnabled?.ToString() ?? "unknown"} after applying {(enable ? "on" : "off")}", after);
    }

    private SystemSettingResult ApplyFastStartup(bool enable)
    {
        if (enable)
        {
            // Fast Startup needs hiberfil.sys. With hibernation disabled, writing HiberbootEnabled=1 and reading it
            // back would report a false success (review 0.2.0 M1): refuse with a clear reason instead.
            var hibernate = _registry.ReadDword(PowerKey, "HibernateEnabled");
            if (hibernate != 1)
            {
                return SystemSettingResult.Fail(
                    "hibernate_disabled",
                    $"Fast Startup requires hibernation; HibernateEnabled={hibernate?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} (enable hibernation first)",
                    ReadStatus());
            }
        }

        if (!_registry.WriteDword(SessionPowerKey, "HiberbootEnabled", enable ? 1 : 0))
        {
            return SystemSettingResult.Fail("registry_write_failed", "cannot write HiberbootEnabled");
        }

        var after = ReadStatus();
        return after.FastStartupEnabled == enable
            ? SystemSettingResult.Success($"fast startup {(enable ? "on" : "off")}", after)
            : SystemSettingResult.Fail("readback_failed", $"HiberbootEnabled={after.FastStartupEnabled?.ToString() ?? "unknown"} after applying {(enable ? "on" : "off")}", after);
    }

    private SystemSettingResult ApplyNicWake()
    {
        var before = ReadStatus();
        if (string.IsNullOrEmpty(before.NicDescription))
        {
            return SystemSettingResult.Fail("no_nic", "no physical Ethernet adapter found", before);
        }

        if (before.NicWakeArmed == true)
        {
            return SystemSettingResult.Success("already_armed", before);
        }

        // The exact device name must come from powercfg's own wake_programmable list (never from user input).
        var entry = before.WakeProgrammable.FirstOrDefault(e => PowerCfgParser.IsSameDevice(e, before.NicDescription) || PowerCfgParser.IsSameDevice(e, before.NicName));
        if (entry == null)
        {
            return SystemSettingResult.Fail("nic_not_programmable", $"adapter '{before.NicDescription}' is not in wake_programmable", before);
        }

        var set = _runner.Run(PowerCfgExe, new[] { "/deviceenablewake", entry }, 8000);
        if (set.ExitCode != 0)
        {
            return SystemSettingResult.Fail("powercfg_failed", $"powercfg /deviceenablewake \"{entry}\" exit={set.ExitCode} {set.StdErr.Trim()}".Trim(), before);
        }

        var after = ReadStatus();
        return after.NicWakeArmed == true
            ? SystemSettingResult.Success($"nic wake enabled: {entry}", after)
            : SystemSettingResult.Fail("readback_failed", $"adapter '{before.NicDescription}' is still not in wake_armed", after);
    }

    /// <summary>
    /// v0.4.3: enables/disables the NIC advanced property "Wake on Pattern Match" (<c>nic.wakepattern</c>,
    /// 0 = Disabled, 1 = Enabled). Only the adapter from the current snapshot is touched (exact name + registry
    /// keyword from the snapshot, bound as PowerShell arguments to a fixed script — never interpolated, never taken
    /// from the pipe input), then the setting is read back and the actual value is verified. The agent never calls
    /// this on its own: only an explicit user action (UI button with confirmation or an allowlisted pipe request).
    /// </summary>
    private SystemSettingResult ApplyNicWakePattern(bool enable)
    {
        var before = ReadStatus();
        if (string.IsNullOrEmpty(before.NicName) || string.IsNullOrEmpty(before.NicDescription))
        {
            return SystemSettingResult.Fail("no_nic", "no physical Ethernet adapter found", before);
        }

        if (before.NicWakeOnPattern == null)
        {
            return SystemSettingResult.Fail("not_supported", $"Wake on Pattern Match is not exposed by adapter '{before.NicName}' (or its value cannot be read)", before);
        }

        var keyword = NormalizeWakePatternKeyword(before.NicWakeOnPatternKeyword);
        if (keyword == null)
        {
            return SystemSettingResult.Fail("not_supported", "Wake on Pattern Match registry keyword is not one of the known keys", before);
        }

        if (before.NicWakeOnPattern == enable)
        {
            return SystemSettingResult.Success(enable ? "already_enabled" : "already_disabled", before);
        }

        var target = enable ? "1" : "0";
        var command = BuildNicWakePatternCommand(before.NicName, keyword, target);
        var set = _runner.Run(
            PowerShellExe,
            new[]
            {
                "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
                command,
            },
            15000);
        if (set.ExitCode != 0)
        {
            return SystemSettingResult.Fail(
                "set_failed",
                $"Set-NetAdapterAdvancedProperty -Name \"{before.NicName}\" -RegistryKeyword {keyword} -RegistryValue {target} exit={set.ExitCode} {set.StdErr.Trim()}".Trim(),
                before);
        }

        var after = ReadStatus();
        return after.NicWakeOnPattern == enable
            ? SystemSettingResult.Success($"wake on pattern match {(enable ? "enabled" : "disabled")}: {keyword} on '{before.NicName}'", after)
            : SystemSettingResult.Fail(
                "readback_failed",
                $"Wake on Pattern Match is {after.NicWakeOnPattern?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} after applying {(enable ? "enabled" : "disabled")}",
                after);
    }

    /// <summary>
    /// v0.7.12: enables/disables ONE NIC advanced property by its fixed registry keyword — "Enable PME"
    /// (keyword <c>EnablePME</c>) or "Wake on Magic Packet" (keyword <c>*WakeOnMagicPacket</c>). Same fixed PowerShell
    /// script and read-back as ApplyNicWakePattern: the adapter name comes from the snapshot, the keyword and the
    /// target are constants of this class (never from the pipe input), bound as single-quoted arguments; the value is
    /// verified by reading it back and the fresh snapshot is returned. Only an explicit user action calls this — the
    /// agent never changes NIC properties on its own (no install/update/start change).
    /// </summary>
    private SystemSettingResult ApplyNicAdvancedSetting(bool enable, Func<SystemSettingsSnapshot, (bool? Value, string? Keyword)> read, Func<string?, string> normalizeKeyword, string label, string id)
    {
        var before = ReadStatus();
        if (string.IsNullOrEmpty(before.NicName) || string.IsNullOrEmpty(before.NicDescription))
        {
            return SystemSettingResult.Fail("no_nic", "no physical Ethernet adapter found", before);
        }

        var (current, foundKeyword) = read(before);
        if (current == null)
        {
            return SystemSettingResult.Fail("not_supported", $"{label} is not exposed by adapter '{before.NicName}' (or its value cannot be read)", before);
        }

        if (current == enable)
        {
            return SystemSettingResult.Success(enable ? "already_enabled" : "already_disabled", before);
        }

        var keyword = normalizeKeyword(foundKeyword);
        var target = enable ? "1" : "0";
        var command = BuildNicWakePatternCommand(before.NicName, keyword, target);
        var set = _runner.Run(
            PowerShellExe,
            new[]
            {
                "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
                command,
            },
            15000);
        if (set.ExitCode != 0)
        {
            // v0.7.12 (addendum 3): PowerShell missing/refused → fallback: write the value directly into the
            // adapter class registry (keeping its REG_SZ/DWORD type), restart the adapter (netsh disable/enable) and
            // read back. When even that fails — an honest error with the Device Manager hint (error.set_failed).
            if (!WriteNicAdvancedToClassRegistry(before.NicDescription, keyword, enable))
            {
                return SystemSettingResult.Fail(
                    "set_failed",
                    $"Set-NetAdapterAdvancedProperty -Name \"{before.NicName}\" -RegistryKeyword {keyword} -RegistryValue {target} exit={set.ExitCode} {set.StdErr.Trim()}; the registry fallback failed".Trim(),
                    before);
            }

            RestartNic(before.NicName);
        }

        // A NIC property change may briefly restart the adapter — ReadStatus is called after the command has finished;
        // the value is verified by reading it back (the same approach as Wake on Pattern Match).
        var after = ReadStatus();
        return read(after).Value == enable
            ? SystemSettingResult.Success($"{id} {(enable ? "enabled" : "disabled")}: {keyword} on '{before.NicName}'" + (set.ExitCode != 0 ? " (registry fallback)" : string.Empty), after)
            : SystemSettingResult.Fail(
                "readback_failed",
                $"{label} is {read(after).Value?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} after applying {(enable ? "enabled" : "disabled")}",
                after);
    }

    /// <summary>v0.7.12 (addendum 3): normalizes the Enable PME keyword to a known spelling (EnablePME on Intel,
    /// *EnablePME / PMEEnable on some drivers); anything else falls back to EnablePME — a fixed constant, never a request.</summary>
    public static string NormalizeEnablePmeKeyword(string? keyword)
    {
        var k = (keyword ?? string.Empty).Trim();
        if (k.Equals("*EnablePME", StringComparison.OrdinalIgnoreCase))
        {
            return "*EnablePME";
        }

        return k.Equals("PMEEnable", StringComparison.OrdinalIgnoreCase) ? "PMEEnable" : NicPmeKeyword;
    }

    /// <summary>v0.7.12 (addendum 3): the Wake on Magic Packet keyword — "*WakeOnMagicPacket" (Intel) or
    /// "WakeOnMagicPacket" (some drivers); anything else falls back to the starred constant.</summary>
    public static string NormalizeWakeOnMagicPacketKeyword(string? keyword)
    {
        var k = (keyword ?? string.Empty).Trim();
        return k.Equals("WakeOnMagicPacket", StringComparison.OrdinalIgnoreCase) ? "WakeOnMagicPacket" : NicWakeOnMagicPacketKeyword;
    }

    /// <summary>v0.7.12 (addendum 3): fallback write of a NIC advanced property into the adapter class registry
    /// (HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}\&lt;NNNN&gt;, DriverDesc == the
    /// adapter description, value by keyword) — used only when PowerShell failed; the existing value type (REG_SZ or
    /// DWORD) is preserved. Returns false when the adapter's class key/value cannot be found or written.</summary>
    private bool WriteNicAdvancedToClassRegistry(string description, string keyword, bool enable)
    {
        var classKey = FindNicClassKey(description);
        if (classKey == null)
        {
            return false;
        }

        if (_registry.ReadDword(classKey, keyword) is int)
        {
            return _registry.WriteDword(classKey, keyword, enable ? 1 : 0);
        }

        if (_registry.ReadString(classKey, keyword) != null)
        {
            return _registry.WriteString(classKey, keyword, enable ? "1" : "0");
        }

        return false;
    }

    /// <summary>v0.7.12 (addendum 3): the registry class key of the adapter with this description (DriverDesc),
    /// e.g. ...\Class\{4d36e972-...}\0001; null when not found.</summary>
    private string? FindNicClassKey(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        const string classKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
        foreach (var sub in _registry.ReadSubKeyNames(classKey))
        {
            if (sub.Length == 0 || !sub.All(char.IsDigit))
            {
                continue;
            }

            var key = classKey + "\\" + sub;
            if (string.Equals(_registry.ReadString(key, "DriverDesc")?.Trim(), description.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return key;
            }
        }

        return null;
    }

    /// <summary>v0.7.12 (addendum 3): restart the adapter so that a registry-level value change takes effect
    /// (netsh disable + enable; best effort — the read-back decides). Only used after the PowerShell fallback.</summary>
    private void RestartNic(string adapterName)
    {
        try
        {
            _runner.Run("netsh.exe", new[] { "interface", "set", "interface", "name=" + adapterName, "admin=disable" }, 8000);
            _runner.Run("netsh.exe", new[] { "interface", "set", "interface", "name=" + adapterName, "admin=enable" }, 8000);
        }
        catch
        {
            // best effort: the read-back below reports the actual state
        }
    }

    /// <summary>
    /// v0.7.12: reveals the hidden power-button settings. On some Windows builds (10 Enterprise 26H2) the
    /// SUB_BUTTONS definitions have Attributes=1 (ATTRIB_HIDE): powercfg /q lists only UIBUTTON_ACTION and the power /
    /// sleep / lid actions cannot be shown or changed. For each hidden GUID from the known list (never from a request)
    /// the fixed command <c>powercfg -attributes SUB_BUTTONS &lt;guid&gt; -ATTRIB_HIDE</c> is run (reversible with
    /// +ATTRIB_HIDE), then the registry/settings are read back. Only an explicit user action calls this.
    /// </summary>
    private SystemSettingResult ApplyUnhideButtonSettings()
    {
        var before = ReadStatus();
        if (before.HiddenButtonSettings.Count == 0)
        {
            return SystemSettingResult.Success("already_shown", before);
        }

        foreach (var guid in before.HiddenButtonSettings)
        {
            var set = _runner.Run(PowerCfgExe, new[] { "-attributes", "SUB_BUTTONS", guid, "-ATTRIB_HIDE" }, 8000);
            if (set.ExitCode == 0)
            {
                continue;
            }

            // v0.7.12 (addendum 3): powercfg -attributes failed → fallback: clear Attributes bit 0 directly in
            // the setting definition (HKLM\...\Control\Power\PowerSettings\SUB_BUTTONS\<guid>), keeping all other
            // bits; the read-back below verifies the result.
            var attributeKey = PowerSettingsKey + "\\" + SubButtonsGroupGuid + "\\" + guid;
            var attributes = _registry.ReadDword(attributeKey, "Attributes") ?? 0;
            if (!_registry.WriteDword(attributeKey, "Attributes", attributes & ~1))
            {
                return SystemSettingResult.Fail("powercfg_failed", $"powercfg -attributes SUB_BUTTONS {guid} -ATTRIB_HIDE exit={set.ExitCode} {set.StdErr.Trim()}; the registry fallback failed".Trim(), before);
            }
        }

        var after = ReadStatus();
        return after.HiddenButtonSettings.Count == 0
            ? SystemSettingResult.Success("button settings shown: " + string.Join(", ", before.HiddenButtonSettings), after)
            : SystemSettingResult.Fail("readback_failed", $"button settings are still hidden after applying: {string.Join(", ", after.HiddenButtonSettings)}", after);
    }

    /// <summary>Only the two known spellings of the Wake on Pattern Match registry keyword are accepted.</summary>
    public static string? NormalizeWakePatternKeyword(string? keyword)
    {
        var k = (keyword ?? string.Empty).Trim();
        if (k.Equals("*WakeOnPattern", StringComparison.OrdinalIgnoreCase))
        {
            return "*WakeOnPattern";
        }

        return k.Equals("WakeOnPattern", StringComparison.OrdinalIgnoreCase) ? "WakeOnPattern" : null;
    }

    private SystemSettingResult ApplyDongleHidWake()
    {
        var before = ReadStatus();
        if (before.DongleHid.Count == 0)
        {
            return SystemSettingResult.Fail("no_dongle_hid", "dongle HID devices (VID_303A&PID_82A0) not found", before);
        }

        if (before.DongleHidAllArmed == true)
        {
            return SystemSettingResult.Success("already_armed", before);
        }

        if (!before.DongleHidCanEnable)
        {
            // Windows cannot map several same-name HID devices to the dongle: never enable unrelated devices blindly.
            return SystemSettingResult.Fail(
                before.DongleHidReason == "ambiguous" ? "hid_ambiguous" : "hid_not_programmable",
                "dongle HID wake entries cannot be uniquely identified; enable the dongle HID devices manually in Device Manager",
                before);
        }

        var candidates = before.DongleHid.Where(d => !d.Armed && d.UniqueCandidate != null).Select(d => d.UniqueCandidate!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var candidate in candidates)
        {
            var set = _runner.Run(PowerCfgExe, new[] { "/deviceenablewake", candidate }, 8000);
            if (set.ExitCode != 0)
            {
                return SystemSettingResult.Fail("powercfg_failed", $"powercfg /deviceenablewake \"{candidate}\" exit={set.ExitCode} {set.StdErr.Trim()}".Trim(), before);
            }
        }

        var after = ReadStatus();
        return after.DongleHidAllArmed == true
            ? SystemSettingResult.Success("dongle HID wake enabled: " + string.Join(", ", candidates), after)
            : SystemSettingResult.Fail("readback_failed", "dongle HID wake entries are not all in wake_armed after applying", after);
    }

    // ------------------------------------------------------------------ reading helpers

    private sealed record PowerCfgRaw(string Q, string A, List<string> Armed, List<string> Programmable);

    private PowerCfgRaw? ReadPowerCfg()
    {
        var result = _runner.Run(PowerShellExe, new[] { "-NoProfile", "-NonInteractive", "-Command", PowerCfgReadScript }, 15000);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(result.StdOut);
        var root = doc.RootElement;
        string GetString(string name) => root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() ?? string.Empty : string.Empty;
        List<string> GetList(string name)
        {
            var list = new List<string>();
            if (!root.TryGetProperty(name, out var prop))
            {
                return list;
            }

            if (prop.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in prop.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        list.Add(item.GetString() ?? string.Empty);
                    }
                }
            }
            else if (prop.ValueKind == JsonValueKind.String)
            {
                list.Add(prop.GetString() ?? string.Empty);
            }

            return list;
        }

        return new PowerCfgRaw(GetString("q"), GetString("a"), PowerCfgParser.ParseDeviceList(string.Join("\n", GetList("armed"))), PowerCfgParser.ParseDeviceList(string.Join("\n", GetList("programmable"))));
    }

    /// <summary>Builds the dongle HID view from PnP instances and powercfg wake lists. Pure logic (unit-testable).</summary>
    public static List<SystemHidDevice> BuildDongleHid(
        IReadOnlyList<(string Name, string InstanceId)> hidDevices,
        IReadOnlyList<string> wakeArmed,
        IReadOnlyList<string> wakeProgrammable,
        out bool allArmed,
        out bool canEnable,
        out string reason)
    {
        var armed = wakeArmed.Select(e => e.Trim()).Where(e => e.Length > 0).ToList();
        var programmable = wakeProgrammable.Select(e => e.Trim()).Where(e => e.Length > 0).ToList();
        var result = new List<SystemHidDevice>();

        // Distinct PnP devices by base name (the keyboard and the mouse collection share no name, but a composite
        // device can expose several HID children with the same friendly name: keep one row per base name).
        foreach (var group in hidDevices.GroupBy(d => PowerCfgParser.BaseDeviceName(d.Name), StringComparer.OrdinalIgnoreCase))
        {
            var baseName = group.Key.Trim();
            if (baseName.Length == 0)
            {
                continue;
            }

            var matchingArmed = armed.Where(e => string.Equals(PowerCfgParser.BaseDeviceName(e), baseName, StringComparison.OrdinalIgnoreCase)).ToList();
            var matchingProgrammable = programmable.Where(e => string.Equals(PowerCfgParser.BaseDeviceName(e), baseName, StringComparison.OrdinalIgnoreCase)).ToList();
            var matching = matchingArmed.Concat(matchingProgrammable).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(e => e, StringComparer.OrdinalIgnoreCase).ToList();
            var uniqueCandidate = matchingProgrammable.Count == 1 ? matchingProgrammable[0] : null;
            result.Add(new SystemHidDevice
            {
                Name = baseName,
                InstanceId = group.First().InstanceId,
                Armed = matchingArmed.Count > 0,
                Programmable = matchingProgrammable.Count > 0,
                UniqueCandidate = uniqueCandidate,
                Ambiguous = matchingProgrammable.Count > 1,
                MatchingEntries = matching,
            });
        }

        allArmed = result.Count > 0 && result.All(d => d.Armed);
        if (result.Count == 0)
        {
            canEnable = false;
            reason = "none";
        }
        else if (allArmed)
        {
            canEnable = false;
            reason = "already_armed";
        }
        else if (result.Where(d => !d.Armed).Any(d => d.Ambiguous))
        {
            // Several same-name HID devices: Windows cannot say which one is the dongle's; do not guess.
            canEnable = false;
            reason = "ambiguous";
        }
        else if (result.Where(d => !d.Armed).Any(d => d.UniqueCandidate == null))
        {
            canEnable = false;
            reason = "not_programmable";
        }
        else
        {
            canEnable = true;
            reason = "ready";
        }

        return result;
    }

    private static IReadOnlyList<(string Name, string InstanceId)> DetectDongleHidDefault()
    {
        var list = new List<(string, string)>();
        try
        {
            using var searcher = new ManagementObjectSearcher("root\\CIMV2", "SELECT Name, PNPDeviceID FROM Win32_PnPEntity");
            foreach (ManagementObject obj in searcher.Get())
            {
                var id = obj["PNPDeviceID"] as string;
                var name = obj["Name"] as string;
                if (id != null && name != null && id.StartsWith(DongleVidPidPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    list.Add((name, id));
                }
            }
        }
        catch
        {
            // WMI unavailable: treat as no dongle HID devices, the UI shows a hint.
        }

        return list;
    }

    /// <summary>
    /// v0.7.12 (addendum 2): true when one of the PnP ids contains the ACPI hardware id — PNP0C0C (power
    /// button), PNP0C0E (sleep button), PNP0C0D (lid). null when the list could not be read (presence is unknown).
    /// Windows keeps LIDACTION/SBUTTONACTION in the scheme even when the device is absent, so the presence of the
    /// device — not the presence of the setting — decides whether an action row is editable.
    /// </summary>
    public static bool? HasButtonDevice(IEnumerable<string>? pnpIds, string hardwareId)
    {
        if (pnpIds == null)
        {
            return null;
        }

        var found = false;
        foreach (var id in pnpIds)
        {
            if (!string.IsNullOrEmpty(id) && id.Contains(hardwareId, StringComparison.OrdinalIgnoreCase))
            {
                found = true;
            }
        }

        return found;
    }

    /// <summary>Reads the ACPI button/lid hardware ids: Win32_PnPEntity WHERE PNPDeviceID LIKE 'ACPI\PNP0C0%' — the same
    /// System.Management path as the dongle HID detection (no external tools). null when WMI is unavailable (the UI
    /// then says that the presence could not be determined and keeps the rows disabled).</summary>
    private static IReadOnlyList<string>? DetectButtonDevicesDefault()
    {
        try
        {
            var list = new List<string>();
            using var searcher = new ManagementObjectSearcher("root\\CIMV2", "SELECT PNPDeviceID FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'ACPI\\\\PNP0C0%'");
            foreach (ManagementObject obj in searcher.Get())
            {
                if (obj["PNPDeviceID"] is string id && !string.IsNullOrWhiteSpace(id))
                {
                    list.Add(id);
                }
            }

            return list;
        }
        catch
        {
            // v0.7.12 (addendum 3): Win32_PnPEntity failed (stripped/old WMI) → CIM fallback MSFT_PnPDevice.
            try
            {
                var list = new List<string>();
                using var searcher = new ManagementObjectSearcher("root\\StandardCimv2", "SELECT PNPDeviceID FROM MSFT_PnPDevice");
                foreach (ManagementObject obj in searcher.Get())
                {
                    if (obj["PNPDeviceID"] is string id && id.Contains("PNP0C0", StringComparison.OrdinalIgnoreCase))
                    {
                        list.Add(id);
                    }
                }

                return list;
            }
            catch
            {
                // Neither source works: presence is unknown (fail-open in the UI with a hint; the service allows the edit).
                return null;
            }
        }
    }

    /// <summary>v0.7.12: reads "Wake on Magic Packet" — *WakeOnMagicPacket (Intel) or WakeOnMagicPacket (some
    /// drivers); CIM first, then the adapter class registry.</summary>
    private (bool? Enabled, string? Keyword) ReadNicWolDefault(string? description) =>
        ReadNicAdvancedWithFallback(description, new[] { NicWakeOnMagicPacketKeyword, "WakeOnMagicPacket" });

    /// <summary>v0.7.12 (addendum 3): reads "Enable PME" — EnablePME (Intel, REG_SZ "1"/"0"), *EnablePME or
    /// PMEEnable on some drivers; CIM first, then the adapter class registry.</summary>
    private (bool? Enabled, string? Keyword) ReadNicEnablePmeDefault(string? description) =>
        ReadNicAdvancedWithFallback(description, new[] { NicPmeKeyword, "*EnablePME", "PMEEnable" });

    /// <summary>v0.7.12 (addendum 3): CIM (root\StandardCimv2 MSFT_NetAdapterAdvancedPropertySettingData) first;
    /// the actual keyword found is returned. When CIM is unavailable or does not expose any of the spellings, the adapter
    /// class registry is the fallback (older/stripped builds): HKLM\...\Control\Class\{4d36e972-...}\&lt;NNNN&gt; with
    /// DriverDesc == the adapter description, value by keyword (REG_SZ "1"/"0" or DWORD — both parsed).</summary>
    private (bool? Enabled, string? Keyword) ReadNicAdvancedWithFallback(string? description, string[] keywords)
    {
        foreach (var keyword in keywords)
        {
            var (value, found) = _readNicAdvancedCim(description, keyword);
            if (found)
            {
                return (value, keyword);
            }
        }

        foreach (var keyword in keywords)
        {
            var value = ReadNicAdvancedFromClassRegistry(description, keyword, out var found);
            if (found)
            {
                return (value, keyword);
            }
        }

        return (null, null);
    }

    /// <summary>Default CIM source of the advanced-property read (one keyword); injected in tests so that the registry
    /// fallback can be exercised without WMI.</summary>
    private static (bool? Value, bool Found) ReadNicAdvancedCimDefault(string? description, string keyword)
    {
        var value = ReadNicAdvancedBoolDefault(description, keyword, out var found);
        return (value, found);
    }

    /// <summary>v0.7.12 (addendum 3): registry fallback for one NIC advanced property — the adapter's class key
    /// is found by DriverDesc; the value named like the keyword is read as DWORD or REG_SZ. found=false when the adapter
    /// or the value is not there (the caller then reports "unknown / not available" for that property).</summary>
    private bool? ReadNicAdvancedFromClassRegistry(string? description, string keyword, out bool found)
    {
        found = false;
        var classKey = FindNicClassKey(description);
        if (classKey == null)
        {
            return null;
        }

        if (_registry.ReadDword(classKey, keyword) is int dw)
        {
            found = true;
            return dw != 0;
        }

        var text = _registry.ReadString(classKey, keyword);
        if (text != null)
        {
            found = true;
            return ParseNicAdvancedBool(text);
        }

        return null;
    }

    /// <summary>v0.7.12 (addendum 3): the button actions from the active power scheme in the registry —
    /// Power\User\PowerSchemes\&lt;scheme GUID&gt;\4f971e89-...\&lt;setting GUID&gt; ACSettingIndex / DCSettingIndex (DWORD).
    /// Visible even while the settings are hidden (Attributes=1) and independent of the /q aliases; the scheme GUID is
    /// taken from the /q header (or ActivePowerScheme); GUID compare is case-insensitive.</summary>
    private (SystemButtonActions Power, SystemButtonActions Sleep, SystemButtonActions Lid) ReadButtonsFromRegistry(string? powerCfgQ)
    {
        var power = new SystemButtonActions();
        var sleep = new SystemButtonActions();
        var lid = new SystemButtonActions();
        var scheme = PowerCfgParser.TryGetSchemeGuid(powerCfgQ) ?? _registry.ReadString(PowerKey + "\\User\\PowerSchemes", "ActivePowerScheme");
        if (string.IsNullOrWhiteSpace(scheme))
        {
            return (power, sleep, lid);
        }

        void Read(SystemButtonActions target, string settingGuid)
        {
            var key = PowerKey + "\\User\\PowerSchemes\\" + scheme.Trim() + "\\" + SubButtonsGroupGuid + "\\" + settingGuid;
            if (_registry.ReadDword(key, "ACSettingIndex") is int ac)
            {
                target.Ac = ac;
            }

            if (_registry.ReadDword(key, "DCSettingIndex") is int dc)
            {
                target.Dc = dc;
            }
        }

        Read(power, PowerCfgParser.PowerButtonSettingGuid);
        Read(sleep, PowerCfgParser.SleepButtonSettingGuid);
        Read(lid, PowerCfgParser.LidSettingGuid);
        return (power, sleep, lid);
    }

    /// <summary>v0.7.12 (addendum 3): hiberfil.sys presence — the file exists only while hibernation is enabled;
    /// used as the second source when the HibernateEnabled registry value is missing and /a was not recognized.</summary>
    private static bool HiberfilExistsDefault()
    {
        try
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return !string.IsNullOrEmpty(windows) && File.Exists(Path.Combine(windows, "hiberfil.sys"));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>v0.7.12 (addendum 3): fallback for "the adapter is allowed to wake" when the powercfg wake_armed
    /// list does not match the (localized) device name: root\wmi MSPower_DeviceWakeEnable (InstanceName = the device's
    /// PNP id prefix, Enable) — the PNP id is looked up by the adapter's description in Win32_PnPEntity. null when WMI is
    /// unavailable or the device is not found (the name-based answer stays).</summary>
    private static bool? ReadNicWakeArmedWmiDefault(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        try
        {
            string? pnpId = null;
            using (var searcher = new ManagementObjectSearcher("root\\CIMV2", "SELECT Name, PNPDeviceID FROM Win32_PnPEntity"))
            {
                foreach (ManagementObject obj in searcher.Get())
                {
                    if (obj["Name"] is string name && name.Equals(description, StringComparison.OrdinalIgnoreCase) && obj["PNPDeviceID"] is string id)
                    {
                        pnpId = id;
                        break;
                    }
                }
            }

            if (pnpId == null)
            {
                return null;
            }

            using var wakeSearcher = new ManagementObjectSearcher("root\\WMI", "SELECT InstanceName, Enable FROM MSPower_DeviceWakeEnable");
            foreach (ManagementObject obj in wakeSearcher.Get())
            {
                if (obj["InstanceName"] is string instance && instance.StartsWith(pnpId, StringComparison.OrdinalIgnoreCase))
                {
                    return obj["Enable"] switch
                    {
                        bool b => b,
                        byte by => by != 0,
                        ushort us => us != 0,
                        int i => i != 0,
                        string s => s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1",
                        _ => null,
                    };
                }
            }
        }
        catch
        {
            // WMI unavailable: keep the name-based answer.
        }

        return null;
    }

    /// <summary>v0.7.12: the known button-setting GUIDs whose definition has Attributes bit 0 (ATTRIB_HIDE)
    /// set — Windows hides them, so powercfg does not list the button actions. Only the known GUIDs are examined; a
    /// missing definition (null) is not "hidden".</summary>
    private List<string> ReadHiddenButtonSettings()
    {
        var hidden = new List<string>();
        foreach (var guid in ButtonActionSettingGuids)
        {
            var attributes = _registry.ReadDword(PowerSettingsKey + "\\" + SubButtonsGroupGuid + "\\" + guid, "Attributes");
            if (attributes is int a && (a & 1) != 0)
            {
                hidden.Add(guid);
            }
        }

        return hidden;
    }

    /// <summary>v0.4.3: reads "Wake on Pattern Match" — CIM first (*WakeOnPattern / WakeOnPattern), then the
    /// adapter class registry fallback (v0.7.12, addendum 3); the keyword actually found is returned for Apply.</summary>
    private (bool? Enabled, string? Keyword) ReadNicWakePatternDefault(string? description) =>
        ReadNicAdvancedWithFallback(description, new[] { "*WakeOnPattern", "WakeOnPattern" });

    /// <summary>Reads one NIC advanced property of the selected adapter via CIM and parses its value. <paramref name="found"/>
    /// reports whether the property exists for the adapter (the value may still be null when it is unknown).</summary>
    private static bool? ReadNicAdvancedBoolDefault(string? description, string keyword, out bool found)
    {
        found = false;
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        try
        {
            using var searcher = new ManagementObjectSearcher("root\\StandardCimv2", "SELECT InterfaceDescription, RegistryKeyword, RegistryValue FROM MSFT_NetAdapterAdvancedPropertySettingData");
            foreach (ManagementObject obj in searcher.Get())
            {
                if (!string.Equals(obj["RegistryKeyword"] as string, keyword, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.Equals(obj["InterfaceDescription"] as string, description, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                found = true;
                var raw = obj["RegistryValue"];
                var text = raw switch
                {
                    string[] array => string.Join(",", array),
                    string s => s,
                    _ => raw?.ToString(),
                };
                return ParseNicAdvancedBool(text);
            }
        }
        catch
        {
            // CIM namespace/class unavailable: the UI shows "unknown".
        }

        return null;
    }

    /// <summary>Parses a NIC advanced-property value: 1/0, Enabled/Disabled, localized Включено/Отключено, {1}/{0}.
    /// Returns null for an unknown/empty value (the UI shows "unknown").</summary>
    public static bool? ParseNicAdvancedBool(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return null;
        }

        var value = rawText.Trim().Trim('{', '}').Trim();
        if (value == "1" || value.Equals("Enabled", StringComparison.OrdinalIgnoreCase) || value.Equals("Включено", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (value == "0" || value.Equals("Disabled", StringComparison.OrdinalIgnoreCase) || value.Equals("Отключено", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return null;
    }
}
