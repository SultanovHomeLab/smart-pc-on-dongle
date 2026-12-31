using System.Globalization;
using System.Management;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AlicePC.SystemIntegration;

/// <summary>
/// Allowlisted Windows power settings (v0.2.0). The pipe accepts only these keys; a value is a small
/// integer (0/1 for toggles, 0..3 for button actions; nic.wake/donglehid.wake are enable-only, value 1;
/// nic.wakepattern is 0/1: 0 = disable Wake on Pattern Match, 1 = enable it back; v0.4.3).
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

    public static readonly IReadOnlyList<string> All = new[]
    {
        PowerButtonAc, PowerButtonDc, SleepButtonAc, SleepButtonDc, LidActionAc, LidActionDc,
        HibernateEnabled, FastStartupEnabled, NicWake, NicWakePattern, DongleHidWake,
    };

    public static string Normalize(string? key) => (key ?? string.Empty).Trim().ToLowerInvariant();

    public static bool IsAllowed(string? key) => All.Contains(Normalize(key), StringComparer.Ordinal);

    public static bool IsValidValue(string key, int value) => Normalize(key) switch
    {
        PowerButtonAc or PowerButtonDc or SleepButtonAc or SleepButtonDc or LidActionAc or LidActionDc => value is >= 0 and <= 3,
        HibernateEnabled or FastStartupEnabled => value is 0 or 1,
        // Wake keys are enable-only: the agent/UI never disables wake. Reject 0 instead of silently enabling the
        // device when the caller asked to disable it (review 0.2.0 N2).
        NicWake or DongleHidWake => value == 1,
        NicWakePattern => value is 0 or 1,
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
            case DongleHidWake: return snapshot.DongleHidAllArmed switch { true => "armed", false => "not_armed", null => "unknown" };
            default: return "n/a";
        }
    }
}

public sealed class SystemButtonActions
{
    /// <summary>Action when plugged in: 0=do nothing, 1=sleep, 2=hibernate, 3=shut down; null = not exposed by Windows.</summary>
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

    /// <summary>Hibernation enabled (HKLM Power\HibernateEnabled, or powercfg /a fallback).</summary>
    public bool? HibernateEnabled { get; set; }
    public bool? HibernateAvailable { get; set; }

    /// <summary>Fast Startup (HiberbootEnabled).</summary>
    public bool? FastStartupEnabled { get; set; }

    public string? NicName { get; set; }
    public string? NicDescription { get; set; }
    /// <summary>NIC advanced property "Wake on Magic Packet" (1 = enabled); null when unreadable.</summary>
    public bool? NicWakeOnMagicPacket { get; set; }
    /// <summary>v0.4.3: NIC advanced property "Wake on Pattern Match" (true = enabled); null when the adapter
    /// does not expose it or it cannot be read.</summary>
    public bool? NicWakeOnPattern { get; set; }
    /// <summary>Actual registry keyword found for Wake on Pattern Match (e.g. "*WakeOnPattern", or "WakeOnPattern"
    /// on some drivers); null when the property is unavailable. Only used for the fixed apply command.</summary>
    public string? NicWakeOnPatternKeyword { get; set; }
    public bool? NicWakeArmed { get; set; }
    public bool? NicWakeProgrammable { get; set; }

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
    bool WriteDword(string subKey, string valueName, int value);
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
}

/// <summary>Parsers for powercfg output (exposed for tests with RU/EN samples).</summary>
public static class PowerCfgParser
{
    private static readonly Regex HexValue = new(@"0x([0-9a-fA-F]{1,8})", RegexOptions.Compiled);
    private static readonly Regex InstanceSuffix = new(@"\s*\(\d{3}\)\s*$", RegexOptions.Compiled);
    private static readonly Regex HexGuid = new(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", RegexOptions.Compiled);

    /// <summary>
    /// Parses `powercfg /q SCHEME_CURRENT SUB_BUTTONS`: PBUTTONACTION, SLEEPBUTTONACTION and LIDACTION AC/DC values.
    /// Only the alias names (ASCII tokens present in every language) and the hex current indices are used.
    /// Absent aliases stay null (= not exposed by Windows on this PC).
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
            // NOTE: "SLEEPBUTTONACTION" ends with "PBUTTONACTION", so the longer alias must be checked first.
            if (line.Contains("SLEEPBUTTONACTION", StringComparison.OrdinalIgnoreCase))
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

    private const string PowerShellExe = "powershell.exe";
    private const string PowerCfgExe = "powercfg.exe";

    private readonly ISystemCommandRunner _runner;
    private readonly ISystemRegistryAccess _registry;
    private readonly Func<IReadOnlyList<AdapterInfo>> _detectAdapters;
    private readonly Func<IReadOnlyList<(string Name, string InstanceId)>> _detectDongleHid;
    private readonly Func<string?, bool?> _readNicWol;
    private readonly Func<string?, (bool? Enabled, string? Keyword)> _readNicWakePattern;

    public WindowsSystemPowerSettings(
        ISystemCommandRunner? runner = null,
        ISystemRegistryAccess? registry = null,
        Func<IReadOnlyList<AdapterInfo>>? detectAdapters = null,
        Func<IReadOnlyList<(string Name, string InstanceId)>>? detectDongleHid = null,
        Func<string?, bool?>? readNicWol = null,
        Func<string?, (bool? Enabled, string? Keyword)>? readNicWakePattern = null)
    {
        _runner = runner ?? new ProcessSystemCommandRunner();
        _registry = registry ?? new WindowsRegistryAccess();
        _detectAdapters = detectAdapters ?? MacDetector.DetectAdapters;
        _detectDongleHid = detectDongleHid ?? DetectDongleHidDefault;
        _readNicWol = readNicWol ?? ReadNicWolDefault;
        _readNicWakePattern = readNicWakePattern ?? ReadNicWakePatternDefault;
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
                snapshot.HibernateAvailable = PowerCfgParser.ParseHibernateAvailable(raw.A);
                snapshot.WakeArmed = raw.Armed;
                snapshot.WakeProgrammable = raw.Programmable;
            }

            snapshot.HibernateEnabled = _registry.ReadDword(PowerKey, "HibernateEnabled") is int hibernate
                ? hibernate != 0
                : snapshot.HibernateAvailable;
            snapshot.FastStartupEnabled = _registry.ReadDword(SessionPowerKey, "HiberbootEnabled") is int fastStartup
                ? fastStartup != 0
                : null;

            var adapters = _detectAdapters();
            var nic = adapters.FirstOrDefault(a => a.InterfaceType.Equals("Ethernet", StringComparison.OrdinalIgnoreCase)) ?? adapters.FirstOrDefault();
            if (nic != null)
            {
                snapshot.NicName = nic.Name;
                snapshot.NicDescription = nic.Description;
                snapshot.NicWakeArmed = PowerCfgParser.ListContainsDevice(snapshot.WakeArmed, nic.Description) || PowerCfgParser.ListContainsDevice(snapshot.WakeArmed, nic.Name);
                snapshot.NicWakeProgrammable = PowerCfgParser.ListContainsDevice(snapshot.WakeProgrammable, nic.Description) || PowerCfgParser.ListContainsDevice(snapshot.WakeProgrammable, nic.Name);
                snapshot.NicWakeOnMagicPacket = _readNicWol(nic.Description);
                // v0.4.3: Wake on Pattern Match — read-only here; the value is changed only by an explicit
                // user action (nic.wakepattern via Apply), never automatically.
                var pattern = _readNicWakePattern(nic.Description);
                snapshot.NicWakeOnPattern = pattern.Enabled;
                snapshot.NicWakeOnPatternKeyword = pattern.Keyword;
            }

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
        var (alias, actions, ac) = key switch
        {
            SystemSettingKeys.PowerButtonAc => ("PBUTTONACTION", before.PowerButton, true),
            SystemSettingKeys.PowerButtonDc => ("PBUTTONACTION", before.PowerButton, false),
            SystemSettingKeys.SleepButtonAc => ("SLEEPBUTTONACTION", before.SleepButton, true),
            SystemSettingKeys.SleepButtonDc => ("SLEEPBUTTONACTION", before.SleepButton, false),
            SystemSettingKeys.LidActionAc => ("LIDACTION", before.LidClose, true),
            _ => ("LIDACTION", before.LidClose, false),
        };

        if (!actions.Supported)
        {
            return SystemSettingResult.Fail("not_supported", $"{alias} is not exposed by Windows on this PC", before);
        }

        var opt = ac ? "/setacvalueindex" : "/setdcvalueindex";
        var set = _runner.Run(PowerCfgExe, new[] { opt, "SCHEME_CURRENT", "SUB_BUTTONS", alias, value.ToString(CultureInfo.InvariantCulture) }, 8000);
        if (set.ExitCode != 0)
        {
            return SystemSettingResult.Fail("powercfg_failed", $"powercfg {opt} {alias} exit={set.ExitCode} {set.StdErr.Trim()}".Trim(), before);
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

    private static bool? ReadNicWolDefault(string? description) =>
        ReadNicAdvancedBoolDefault(description, "*WakeOnMagicPacket", out _);

    /// <summary>v0.4.3: reads "Wake on Pattern Match" from the selected adapter's CIM advanced properties.
    /// Intel I211 exposes it as <c>*WakeOnPattern</c>; a few drivers use the unstarred <c>WakeOnPattern</c> — both
    /// spellings are tried and the one that was actually found is returned so Apply uses the same keyword.</summary>
    private static (bool? Enabled, string? Keyword) ReadNicWakePatternDefault(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return (null, null);
        }

        foreach (var keyword in new[] { "*WakeOnPattern", "WakeOnPattern" })
        {
            var value = ReadNicAdvancedBoolDefault(description, keyword, out var found);
            if (found)
            {
                return (value, keyword);
            }
        }

        return (null, null);
    }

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
