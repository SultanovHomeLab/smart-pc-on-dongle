using System.Text.Json;
using AlicePC.Agent;
using AlicePC.SystemIntegration;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.2.0: System settings tab backend. Tests cover powercfg parsing (RU/EN samples), the allowlist,
/// the Windows implementation's fixed commands/read-back with an in-memory command runner + registry (no real
/// powercfg changes, no WMI, no registry writes), HID/NIC naming safety, the read-only dev wrapper and the
/// engine pipe commands (getSystemStatus / applySystemSetting with logging and errors).
/// </summary>
public class SystemSettingsTests
{
    private const string ButtonsRu = @"
GUID схемы питания: 9935e61f-1661-40c5-ae2f-8495027d5d5d  (AMD Ryzen High Performance)
  GUID подгруппы: 4f971e89-eebd-4455-a8de-9e59040e7347  (Кнопки питания и крышка)
    Псевдоним GUID: SUB_BUTTONS
    GUID настройки питания: a7066653-8d6c-40a8-910e-a1f54b84c7e5  (Кнопка питания меню ""Пуск"")
      Псевдоним GUID: UIBUTTON_ACTION
      Индекс возможной настройки: 000
      Понятное имя возможной настройки: Сон
      Индекс возможной настройки: 001
      Понятное имя возможной настройки: Гибернация
      Индекс возможной настройки: 002
      Понятное имя возможной настройки: Завершение работы
    Текущий индекс настройки питания от сети: 0x00000000
    Текущий индекс настройки питания от батарей: 0x00000000
    GUID настройки питания: 7648efa3-dd9c-4e3e-b566-50f929386280
      Псевдоним GUID: PBUTTONACTION
      Индекс возможной настройки: 000
      Индекс возможной настройки: 001
      Индекс возможной настройки: 002
      Индекс возможной настройки: 003
      Текущий индекс настройки питания от сети: 0x00000002
      Текущий индекс настройки питания от батарей: 0x00000001
    GUID настройки питания: 96996bc0-ad50-47ec-923b-6f41874dd9eb
      Псевдоним GUID: SLEEPBUTTONACTION
      Текущий индекс настройки питания от сети: 0x00000001
      Текущий индекс настройки питания от батарей: 0x00000000
    GUID настройки питания: 5ca83367-6e45-459f-a27b-476b1d01c936
      Псевдоним GUID: LIDACTION
      Текущий индекс настройки питания от сети: 0x00000003
      Текущий индекс настройки питания от батарей: 0x00000002
";

    private const string ButtonsEn = @"
Power Scheme GUID: 9935e61f-1661-40c5-ae2f-8495027d5d5d  (AMD Ryzen High Performance)
  Subgroup GUID: 4f971e89-eebd-4455-a8de-9e59040e7347  (Power buttons and lid)
    GUID Alias: SUB_BUTTONS
    Power Setting GUID: 7648efa3-dd9c-4e3e-b566-50f929386280
      GUID Alias: PBUTTONACTION
      Current AC Power Setting Index: 0x00000000
      Current DC Power Setting Index: 0x00000003
    Power Setting GUID: 96996bc0-ad50-47ec-923b-6f41874dd9eb
      GUID Alias: SLEEPBUTTONACTION
      Current AC Power Setting Index: 0x00000002
      Current DC Power Setting Index: 0x00000002
";

    [Fact]
    public void PowerCfgParser_ParsesButtonActions_RussianAndEnglish_AndAbsentAliases()
    {
        var ru = PowerCfgParser.ParseButtons(ButtonsRu);
        Assert.Equal(2, ru.Power.Ac);
        Assert.Equal(1, ru.Power.Dc);
        Assert.Equal(1, ru.Sleep.Ac);
        Assert.Equal(0, ru.Sleep.Dc);
        Assert.Equal(3, ru.Lid.Ac);
        Assert.Equal(2, ru.Lid.Dc);
        Assert.True(ru.Power.Supported && ru.Sleep.Supported && ru.Lid.Supported);

        var en = PowerCfgParser.ParseButtons(ButtonsEn);
        Assert.Equal(0, en.Power.Ac);
        Assert.Equal(3, en.Power.Dc);
        Assert.Equal(2, en.Sleep.Ac);
        Assert.Equal(2, en.Sleep.Dc);
        Assert.Null(en.Lid.Ac);
        Assert.Null(en.Lid.Dc);
        Assert.False(en.Lid.Supported);

        // Real machine without PBUTTONACTION/LIDACTION: only UIBUTTON_ACTION is present → not parsed, not invented.
        var onlyUi = PowerCfgParser.ParseButtons("GUID схемы питания: x\n  Псевдоним GUID: SUB_BUTTONS\n    Псевдоним GUID: UIBUTTON_ACTION\n    Текущий индекс настройки питания от сети: 0x00000000\n    Текущий индекс настройки питания от батарей: 0x00000000\n");
        Assert.False(onlyUi.Power.Supported);
        Assert.False(onlyUi.Sleep.Supported);
        Assert.False(onlyUi.Lid.Supported);

        var empty = PowerCfgParser.ParseButtons(null);
        Assert.False(empty.Power.Supported);
    }

    [Fact]
    public void PowerCfgParser_HibernateAvailability_AndDeviceLists()
    {
        Assert.True(PowerCfgParser.ParseHibernateAvailable("В данной системе доступны следующие состояния спящего режима:\n    Ждущий режим (S3)\n    Гибернация\n    Быстрый запуск\n\nСледующие состояния спящего режима недоступны:\n    Ждущий режим (S1)\n"));
        Assert.False(PowerCfgParser.ParseHibernateAvailable("Следующие состояния спящего режима недоступны в данной системе:\n    Гибернация\n"));
        Assert.True(PowerCfgParser.ParseHibernateAvailable("The following sleep states are available on this system:\n    Standby (S3)\n    Hibernate\n    Fast Startup\n"));
        Assert.False(PowerCfgParser.ParseHibernateAvailable("The following sleep states are not available on this system:\n    Hibernate\n"));

        var armed = PowerCfgParser.ParseDeviceList("Клавиатура HID (003)\r\n\r\nHID-совместимая мышь (005)\r\nIntel(R) I211 Gigabit Network Connection\r\n---\r\n");
        Assert.Equal(new[] { "Клавиатура HID (003)", "HID-совместимая мышь (005)", "Intel(R) I211 Gigabit Network Connection" }, armed.ToArray());
        Assert.Equal("Клавиатура HID", PowerCfgParser.BaseDeviceName("Клавиатура HID (003)"));
        Assert.Equal("HID-совместимая мышь", PowerCfgParser.BaseDeviceName(" HID-совместимая мышь (005) "));
        Assert.Equal("Intel(R) I211 Gigabit Network Connection", PowerCfgParser.BaseDeviceName("Intel(R) I211 Gigabit Network Connection"));
        Assert.True(PowerCfgParser.ListContainsDevice(armed, "Intel(R) I211 Gigabit Network Connection"));
        Assert.False(PowerCfgParser.ListContainsDevice(armed, "Intel(R) I211"));
    }

    [Fact]
    public void SystemSettingKeys_Allowlist_RejectsUnknownKeysAndOutOfRangeValues()
    {
        Assert.Equal(14, SystemSettingKeys.All.Count);
        Assert.Contains(SystemSettingKeys.NicWakePattern, SystemSettingKeys.All);
        // v0.7.12: Enable PME, Wake on Magic Packet and the reveal of the hidden button settings.
        Assert.Contains(SystemSettingKeys.NicPme, SystemSettingKeys.All);
        Assert.Contains(SystemSettingKeys.NicWol, SystemSettingKeys.All);
        Assert.Contains(SystemSettingKeys.ButtonsUnhide, SystemSettingKeys.All);
        foreach (var key in SystemSettingKeys.All)
        {
            Assert.True(SystemSettingKeys.IsAllowed(key));
            Assert.True(SystemSettingKeys.IsAllowed("  " + key.ToUpperInvariant() + " "));
        }

        foreach (var bad in new[] { "", "cmd", "powercfg /hibernate off", "powerbutton.ac; calc", "hibernate", "lan.wake", null })
        {
            Assert.False(SystemSettingKeys.IsAllowed(bad), $"'{bad}' must not be allowlisted");
        }

        // v0.7.12: action 4 = "Turn off the display" — powercfg accepts it for the power and sleep buttons;
        // the lid action keeps 0..3 (4 is rejected, not clamped to "shut down").
        foreach (var key in new[] { SystemSettingKeys.PowerButtonAc, SystemSettingKeys.PowerButtonDc, SystemSettingKeys.SleepButtonAc, SystemSettingKeys.SleepButtonDc })
        {
            Assert.True(SystemSettingKeys.IsValidValue(key, 0));
            Assert.True(SystemSettingKeys.IsValidValue(key, 3));
            Assert.True(SystemSettingKeys.IsValidValue(key, 4));
            Assert.False(SystemSettingKeys.IsValidValue(key, -1));
            Assert.False(SystemSettingKeys.IsValidValue(key, 5));
            Assert.False(SystemSettingKeys.IsValidValue(key, 99));
        }

        foreach (var key in new[] { SystemSettingKeys.LidActionAc, SystemSettingKeys.LidActionDc })
        {
            Assert.True(SystemSettingKeys.IsValidValue(key, 0));
            Assert.True(SystemSettingKeys.IsValidValue(key, 3));
            Assert.False(SystemSettingKeys.IsValidValue(key, -1));
            Assert.False(SystemSettingKeys.IsValidValue(key, 4));
            Assert.False(SystemSettingKeys.IsValidValue(key, 99));
        }

        foreach (var key in new[] { SystemSettingKeys.HibernateEnabled, SystemSettingKeys.FastStartupEnabled })
        {
            Assert.True(SystemSettingKeys.IsValidValue(key, 0));
            Assert.True(SystemSettingKeys.IsValidValue(key, 1));
            Assert.False(SystemSettingKeys.IsValidValue(key, 2));
            Assert.False(SystemSettingKeys.IsValidValue(key, -1));
        }

        // v0.2.1 (review 0.2.0 N2): wake keys are enable-only — the agent never disables wake, so 0 is rejected
        // instead of being silently treated as "enable".
        foreach (var key in new[] { SystemSettingKeys.NicWake, SystemSettingKeys.DongleHidWake })
        {
            Assert.True(SystemSettingKeys.IsValidValue(key, 1));
            Assert.False(SystemSettingKeys.IsValidValue(key, 0));
            Assert.False(SystemSettingKeys.IsValidValue(key, 2));
            Assert.False(SystemSettingKeys.IsValidValue(key, -1));
        }

        // v0.4.3: Wake on Pattern Match is a regular 0/1 toggle (0 = disable, 1 = enable back).
        Assert.True(SystemSettingKeys.IsValidValue(SystemSettingKeys.NicWakePattern, 0));
        Assert.True(SystemSettingKeys.IsValidValue(SystemSettingKeys.NicWakePattern, 1));
        Assert.False(SystemSettingKeys.IsValidValue(SystemSettingKeys.NicWakePattern, 2));
        Assert.False(SystemSettingKeys.IsValidValue(SystemSettingKeys.NicWakePattern, -1));
        Assert.False(SystemSettingKeys.IsAllowed("nic.wakepattern; calc"));

        // v0.7.12: nic.pme / nic.wol are regular 0/1 toggles; buttons.unhide is enable-only (value 1).
        foreach (var key in new[] { SystemSettingKeys.NicPme, SystemSettingKeys.NicWol })
        {
            Assert.True(SystemSettingKeys.IsValidValue(key, 0));
            Assert.True(SystemSettingKeys.IsValidValue(key, 1));
            Assert.False(SystemSettingKeys.IsValidValue(key, 2));
            Assert.False(SystemSettingKeys.IsValidValue(key, -1));
        }

        Assert.True(SystemSettingKeys.IsValidValue(SystemSettingKeys.ButtonsUnhide, 1));
        Assert.False(SystemSettingKeys.IsValidValue(SystemSettingKeys.ButtonsUnhide, 0));
        Assert.False(SystemSettingKeys.IsValidValue(SystemSettingKeys.ButtonsUnhide, 2));
        Assert.False(SystemSettingKeys.IsAllowed("buttons.unhide; calc"));
        Assert.False(SystemSettingKeys.IsAllowed("nic.pme; calc"));
        Assert.False(SystemSettingKeys.IsAllowed("nic.wol; calc"));
    }

    [Fact]
    public void BuildDongleHid_Unique_Ambiguous_None_AndAlreadyArmed()
    {
        var keyboard = new[] { ("Клавиатура HID", "HID\\VID_303A&PID_82A0&MI_02&COL01\\1") };

        // Ambiguous: several same-name entries — must NOT be enabled blindly.
        var ambiguous = WindowsSystemPowerSettings.BuildDongleHid(
            keyboard,
            Array.Empty<string>(),
            new[] { "Клавиатура HID (003)", "Клавиатура HID (004)", "Клавиатура HID (005)" },
            out var allArmed1, out var canEnable1, out var reason1);
        Assert.Single(ambiguous);
        Assert.True(ambiguous[0].Ambiguous);
        Assert.Null(ambiguous[0].UniqueCandidate);
        Assert.False(ambiguous[0].Armed);
        Assert.False(allArmed1);
        Assert.False(canEnable1);
        Assert.Equal("ambiguous", reason1);

        // Unique candidate: exactly one programmable entry with this base name → safe to enable.
        var unique = WindowsSystemPowerSettings.BuildDongleHid(
            keyboard,
            new[] { "HID-совместимая мышь (004)" },
            new[] { "Клавиатура HID" },
            out var allArmed2, out var canEnable2, out var reason2);
        Assert.Equal("Клавиатура HID", unique[0].UniqueCandidate);
        Assert.True(unique[0].Programmable);
        Assert.False(unique[0].Armed);
        Assert.True(canEnable2);
        Assert.Equal("ready", reason2);
        Assert.False(allArmed2);

        // Already armed.
        var armed = WindowsSystemPowerSettings.BuildDongleHid(
            keyboard,
            new[] { "Клавиатура HID (005)" },
            new[] { "Клавиатура HID (005)" },
            out var allArmed3, out var canEnable3, out var reason3);
        Assert.True(armed[0].Armed);
        Assert.True(allArmed3);
        Assert.False(canEnable3);
        Assert.Equal("already_armed", reason3);

        // No dongle HID devices.
        var none = WindowsSystemPowerSettings.BuildDongleHid(Array.Empty<(string, string)>(), Array.Empty<string>(), Array.Empty<string>(), out var allArmed4, out var canEnable4, out var reason4);
        Assert.Empty(none);
        Assert.False(allArmed4);
        Assert.False(canEnable4);
        Assert.Equal("none", reason4);

        // Programmable entry missing → not programmable.
        var notProgrammable = WindowsSystemPowerSettings.BuildDongleHid(keyboard, Array.Empty<string>(), Array.Empty<string>(), out _, out var canEnable5, out var reason5);
        Assert.False(canEnable5);
        Assert.Equal("not_programmable", reason5);
    }

    [Fact]
    public void WindowsSettings_ReadStatus_BuildsSnapshot_AndUnknownValuesStayNull()
    {
        var env = new FakeSystemEnvironment();
        env.Adapters = new[] { new AdapterInfo("Ethernet 2", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet") };
        env.DongleHid = new[] { ("Клавиатура HID", "HID\\VID_303A&PID_82A0&MI_02&COL01\\1") };
        env.Runner.Ac["PBUTTONACTION"] = 2;
        env.Runner.Dc["PBUTTONACTION"] = 1;
        env.Runner.Ac["SLEEPBUTTONACTION"] = 1;
        env.Runner.Dc["SLEEPBUTTONACTION"] = 0;
        env.Runner.Armed.Add("Intel(R) I211 Gigabit Network Connection");
        env.Runner.Armed.Add("Клавиатура HID (005)");
        env.Runner.Programmable.Add("Intel(R) I211 Gigabit Network Connection");
        env.Runner.Programmable.Add("Клавиатура HID (005)");
        env.NicWolResult = true;
        env.Registry.Set(WindowsSystemPowerSettings.PowerKey, "HibernateEnabled", 1);
        env.Registry.Set(WindowsSystemPowerSettings.SessionPowerKey, "HiberbootEnabled", 0);

        var settings = env.Create();
        var snapshot = settings.ReadStatus();

        Assert.Null(snapshot.Error);
        Assert.Equal(2, snapshot.PowerButton.Ac);
        Assert.Equal(1, snapshot.PowerButton.Dc);
        Assert.Equal(1, snapshot.SleepButton.Ac);
        Assert.Equal(0, snapshot.SleepButton.Dc);
        Assert.False(snapshot.LidClose.Supported);
        Assert.True(snapshot.HibernateEnabled);
        Assert.True(snapshot.HibernateAvailable);
        Assert.False(snapshot.FastStartupEnabled);
        Assert.Equal("Ethernet 2", snapshot.NicName);
        Assert.True(snapshot.NicWakeOnMagicPacket);
        Assert.True(snapshot.NicWakeArmed);
        Assert.True(snapshot.NicWakeProgrammable);
        Assert.Single(snapshot.DongleHid);
        Assert.True(snapshot.DongleHid[0].Armed);
        Assert.True(snapshot.DongleHidAllArmed);
        Assert.Equal("already_armed", snapshot.DongleHidReason);
        Assert.False(snapshot.ReadOnly);

        // The fixed read script is passed as one argument; no user data is embedded in it.
        // v0.7.12 (addendum 3): Windows PowerShell is called by its full System32 path now.
        Assert.Contains(env.Runner.Commands, c => c.Contains("powershell.exe", StringComparison.OrdinalIgnoreCase) && c.Contains(WindowsSystemPowerSettings.PowerCfgReadScript, StringComparison.Ordinal));
    }

    [Fact]
    public void WindowsSettings_Apply_HibernateAndFastStartup_FixedCommands_AndReadBack()
    {
        var env = new FakeSystemEnvironment();
        env.Registry.Set(WindowsSystemPowerSettings.PowerKey, "HibernateEnabled", 1);
        env.Registry.Set(WindowsSystemPowerSettings.SessionPowerKey, "HiberbootEnabled", 1);
        env.Runner.OnHibernate = on => env.Registry.Set(WindowsSystemPowerSettings.PowerKey, "HibernateEnabled", on ? 1 : 0);
        var settings = env.Create();

        var off = settings.Apply(SystemSettingKeys.HibernateEnabled, 0);
        Assert.True(off.Ok, off.Error + " " + off.Detail);
        Assert.Equal(0, env.Registry.Get(WindowsSystemPowerSettings.PowerKey, "HibernateEnabled"));
        Assert.Contains("powercfg.exe /hibernate off", env.Runner.Commands);
        Assert.False(off.Status!.HibernateEnabled);

        var on = settings.Apply(SystemSettingKeys.HibernateEnabled, 1);
        Assert.True(on.Ok, on.Error + " " + on.Detail);
        Assert.Equal(1, env.Registry.Get(WindowsSystemPowerSettings.PowerKey, "HibernateEnabled"));
        Assert.True(on.Status!.HibernateEnabled);

        var fsOff = settings.Apply(SystemSettingKeys.FastStartupEnabled, 0);
        Assert.True(fsOff.Ok, fsOff.Error + " " + fsOff.Detail);
        Assert.Equal(0, env.Registry.Get(WindowsSystemPowerSettings.SessionPowerKey, "HiberbootEnabled"));
        Assert.False(fsOff.Status!.FastStartupEnabled);
        Assert.Equal(1, env.Registry.Get(WindowsSystemPowerSettings.PowerKey, "HibernateEnabled")); // untouched

        var fsOn = settings.Apply(SystemSettingKeys.FastStartupEnabled, 1);
        Assert.True(fsOn.Ok, fsOn.Error + " " + fsOn.Detail);
        Assert.True(fsOn.Status!.FastStartupEnabled);

        // A runner failure is reported and nothing is reported as applied.
        env.Runner.FailHibernate = true;
        var failed = settings.Apply(SystemSettingKeys.HibernateEnabled, 0);
        Assert.False(failed.Ok);
        Assert.Equal("powercfg_failed", failed.Error);
        Assert.Contains("exit=5", failed.Detail);
    }

    [Fact]
    public void WindowsSettings_Apply_PowerButton_RejectsUnsupported_AndReadsBack()
    {
        var env = new FakeSystemEnvironment();
        env.Runner.Ac["PBUTTONACTION"] = 1;
        env.Runner.Dc["PBUTTONACTION"] = 1;
        env.Registry.Set(WindowsSystemPowerSettings.PowerKey, "HibernateEnabled", 1);
        var settings = env.Create();

        var okay = settings.Apply(SystemSettingKeys.PowerButtonAc, 2);
        Assert.True(okay.Ok, okay.Error + " " + okay.Detail);
        Assert.Equal(2, okay.Status!.PowerButton.Ac);
        Assert.Equal(1, okay.Status.PowerButton.Dc);
        // v0.7.12 (addendum 3): the GUID form is primary (SCHEME_CURRENT <SUB_BUTTONS GUID> <setting GUID>).
        Assert.Contains("powercfg.exe /setacvalueindex SCHEME_CURRENT 4f971e89-eebd-4455-a8de-9e59040e7347 7648efa3-dd9c-4e3e-b566-50f929386280 2", env.Runner.Commands);
        Assert.Contains("powercfg.exe /setactive SCHEME_CURRENT", env.Runner.Commands);
        Assert.Equal(2, env.Runner.Ac["PBUTTONACTION"]);

        var dc = settings.Apply(SystemSettingKeys.PowerButtonDc, 3);
        Assert.True(dc.Ok, dc.Error + " " + dc.Detail);
        Assert.Equal(3, dc.Status!.PowerButton.Dc);
        Assert.Contains("powercfg.exe /setdcvalueindex SCHEME_CURRENT 4f971e89-eebd-4455-a8de-9e59040e7347 7648efa3-dd9c-4e3e-b566-50f929386280 3", env.Runner.Commands);

        // The desktop has no LIDACTION: the key is supported in the allowlist, but Windows does not expose it here.
        env.Runner.CommandsBefore();
        var unsupported = settings.Apply(SystemSettingKeys.LidActionAc, 2);
        Assert.False(unsupported.Ok);
        Assert.Equal("not_supported", unsupported.Error);
        Assert.DoesNotContain(env.Runner.Commands, c => c.Contains("LIDACTION", StringComparison.Ordinal));
        Assert.NotNull(unsupported.Status);

        var badValue = settings.Apply(SystemSettingKeys.PowerButtonAc, 9);
        Assert.False(badValue.Ok);
        Assert.Equal("invalid_value", badValue.Error);
    }

    [Fact]
    public void WindowsSettings_Apply_NicWake_UsesOnlyObservedDeviceName_AndReadsBack()
    {
        var env = new FakeSystemEnvironment();
        env.Adapters = new[] { new AdapterInfo("Ethernet 2", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet") };
        env.Runner.Programmable.Add("Intel(R) I211 Gigabit Network Connection");
        env.NicWolResult = true;
        env.Registry.Set(WindowsSystemPowerSettings.PowerKey, "HibernateEnabled", 1);
        var settings = env.Create();

        var result = settings.Apply(SystemSettingKeys.NicWake, 1);
        Assert.True(result.Ok, result.Error + " " + result.Detail);
        Assert.True(result.Status!.NicWakeArmed);
        Assert.Equal(new[] { "powercfg.exe /deviceenablewake Intel(R) I211 Gigabit Network Connection" }, env.Runner.EnableDeviceCommands.ToArray());

        // Already armed → no second command, success "already_armed".
        env.Runner.CommandsBefore();
        var again = settings.Apply(SystemSettingKeys.NicWake, 1);
        Assert.True(again.Ok, again.Error + " " + again.Detail);
        Assert.Equal("already_armed", again.Detail);
        Assert.Empty(env.Runner.EnableDeviceCommands);

        // A description that looks like a command injection is never passed to powercfg: the name must come from
        // the observed wake_programmable list.
        env.Runner.Armed.Clear();
        env.Runner.EnableDeviceCommands.Clear();
        env.Adapters = new[] { new AdapterInfo("Ethernet 2", "Intel\"; calc.exe & \"", "02A1B2C3D4E5", true, "Ethernet") };
        env.Runner.Programmable.Clear();
        env.Runner.Programmable.Add("Intel(R) I211 Gigabit Network Connection");
        var injected = env.Create().Apply(SystemSettingKeys.NicWake, 1);
        Assert.False(injected.Ok);
        Assert.Equal("nic_not_programmable", injected.Error);
        Assert.Empty(env.Runner.EnableDeviceCommands);
    }

    [Fact]
    public void WindowsSettings_Apply_DongleHidWake_AmbiguousRefused_UniqueEnabled()
    {
        var env = new FakeSystemEnvironment();
        env.DongleHid = new[] { ("Клавиатура HID", "HID\\VID_303A&PID_82A0&MI_02&COL01\\1") };
        env.Runner.Programmable.AddRange(new[] { "Клавиатура HID (003)", "Клавиатура HID (004)" });
        env.Registry.Set(WindowsSystemPowerSettings.PowerKey, "HibernateEnabled", 1);
        var settings = env.Create();

        var ambiguous = settings.Apply(SystemSettingKeys.DongleHidWake, 1);
        Assert.False(ambiguous.Ok);
        Assert.Equal("hid_ambiguous", ambiguous.Error);
        Assert.Empty(env.Runner.EnableDeviceCommands);
        Assert.False(ambiguous.Status!.DongleHidAllArmed);
        Assert.Equal("ambiguous", ambiguous.Status.DongleHidReason);

        // Only one same-name device in the wake lists → it is uniquely attributable to the dongle HID name.
        env.Runner.Programmable.Clear();
        env.Runner.Programmable.Add("Клавиатура HID (005)");
        var unique = settings.Apply(SystemSettingKeys.DongleHidWake, 1);
        Assert.True(unique.Ok, unique.Error + " " + unique.Detail);
        Assert.True(unique.Status!.DongleHidAllArmed);
        Assert.Equal(new[] { "powercfg.exe /deviceenablewake Клавиатура HID (005)" }, env.Runner.EnableDeviceCommands.ToArray());
    }

    [Fact]
    public void ReadOnlyWrapper_ReadsStatus_ButNeverApplies()
    {
        var env = new FakeSystemEnvironment();
        env.Registry.Set(WindowsSystemPowerSettings.PowerKey, "HibernateEnabled", 1);
        env.Runner.Ac["PBUTTONACTION"] = 1;
        env.Runner.Dc["PBUTTONACTION"] = 1;
        var inner = env.Create();
        var readOnly = new ReadOnlySystemPowerSettings(inner);
        Assert.True(readOnly.IsReadOnly);

        var snapshot = readOnly.ReadStatus();
        Assert.True(snapshot.ReadOnly);
        Assert.Equal(1, snapshot.PowerButton.Ac);

        env.Runner.CommandsBefore();
        var result = readOnly.Apply(SystemSettingKeys.PowerButtonAc, 2);
        Assert.False(result.Ok);
        Assert.Equal("read_only", result.Error);
        Assert.DoesNotContain(env.Runner.Commands, c => c.Contains("setacvalueindex", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, env.Runner.Ac["PBUTTONACTION"]);
    }

    // ------------------------------------------------------------------ engine / pipe

    [Fact]
    public async Task Engine_SystemStatusAndApply_ThroughPipe_LogsBeforeAfter_AndUpdatesSnapshot()
    {
        // Service-like options: DevMode=false (the dev console is read-only for system settings; the service is not).
        await using var h = await EngineHarness.StartAsync(withPipe: true, configureOptions: o => o.DevMode = false);
        var client = h.CreatePipeClient();

        var status = await client.GetSystemStatusAsync();
        Assert.NotNull(status);
        Assert.True(status!.Ok, status.Error);
        Assert.NotNull(status.System);
        Assert.Equal(1, status.System!.PowerButton.Ac);
        Assert.True(status.System.HibernateEnabled);
        Assert.False(status.System.ReadOnly);

        var apply = await client.ApplySystemSettingAsync(SystemSettingKeys.PowerButtonAc, 2);
        Assert.NotNull(apply);
        Assert.True(apply!.Ok, apply.Error + " " + apply.Detail);
        Assert.NotNull(apply.System);
        Assert.Equal(2, apply.System!.PowerButton.Ac);
        Assert.Equal(new[] { ("powerbutton.ac", 2) }, h.System.Applied.ToArray());
        Assert.True(h.Log.Contains("SYSTEM_APPLY key=powerbutton.ac value=2 before=1 after=2 ok=true"), h.Log.All);
        Assert.True(h.Log.Contains("SYSTEM_APPLY key=powerbutton.ac value=2 before=1 after=2 ok=true detail=fake applied"), h.Log.All);

        var hibernate = await client.ApplySystemSettingAsync(SystemSettingKeys.HibernateEnabled, 0);
        Assert.NotNull(hibernate);
        Assert.True(hibernate!.Ok, hibernate.Error + " " + hibernate.Detail);
        Assert.False(hibernate.System!.HibernateEnabled);
        Assert.True(h.Log.Contains("SYSTEM_APPLY key=hibernate.enabled value=0 before=1 after=0 ok=true"), h.Log.All);
        Assert.Equal(2, h.System.Applied.Count);
    }

    [Fact]
    public async Task Engine_ApplySystemSetting_RejectsUnknownKeysAndValues_NoCommandsReachSettings()
    {
        await using var h = await EngineHarness.StartAsync(withPipe: true);
        var client = h.CreatePipeClient();

        foreach (var key in new[] { "evil", "powerbutton.ac; calc", "cmd", "hibernate", "" })
        {
            var response = await client.ApplySystemSettingAsync(key, 1);
            Assert.NotNull(response);
            Assert.False(response!.Ok);
            Assert.Equal("invalid_setting", response.Error);
            Assert.Equal("key", response.Detail);
        }

        foreach (var (key, value) in new[] { (SystemSettingKeys.PowerButtonAc, 9), (SystemSettingKeys.HibernateEnabled, 2), (SystemSettingKeys.NicWake, -1), (SystemSettingKeys.NicWake, 0), (SystemSettingKeys.DongleHidWake, 0) })
        {
            var response = await client.ApplySystemSettingAsync(key, value);
            Assert.NotNull(response);
            Assert.False(response!.Ok);
            Assert.Equal("invalid_setting", response.Error);
            Assert.Equal("value", response.Detail);
        }

        Assert.Empty(h.System.Applied);
        Assert.True(h.Log.Contains("SYSTEM_APPLY rejected: key 'evil' is not allowlisted"));
        Assert.True(h.Log.Contains("SYSTEM_APPLY rejected: key=powerbutton.ac value=9 is out of range"));
    }

    [Fact]
    public async Task Engine_SystemSettings_InDevMode_AreReadOnly_AndApplyIsRefused()
    {
        await using var h = await EngineHarness.StartAsync(withPipe: true); // FastOptions: DevMode=true
        var client = h.CreatePipeClient();

        var status = await client.GetSystemStatusAsync();
        Assert.NotNull(status);
        Assert.True(status!.Ok);
        Assert.True(status.System!.ReadOnly);

        var apply = await client.ApplySystemSettingAsync(SystemSettingKeys.HibernateEnabled, 0);
        Assert.NotNull(apply);
        Assert.False(apply!.Ok);
        Assert.Equal("read_only", apply.Error);
        Assert.Empty(h.System.Applied);
        Assert.True(h.Log.Contains("SYSTEM_APPLY refused: key=hibernate.enabled — dev console / read-only mode"));
    }

    [Fact]
    public async Task Engine_ApplySystemSetting_Failure_ReturnsError_AndKeepsReadBackSnapshot()
    {
        await using var h = await EngineHarness.StartAsync(withPipe: true, configureOptions: o => o.DevMode = false);
        h.System.ApplyFactory = (_, _) => SystemSettingResult.Fail("powercfg_failed", "powercfg /hibernate off exit=5");
        var client = h.CreatePipeClient();

        var response = await client.ApplySystemSettingAsync(SystemSettingKeys.HibernateEnabled, 0);
        Assert.NotNull(response);
        Assert.False(response!.Ok);
        Assert.Equal("system_setting_failed", response.Error);
        Assert.Equal("powercfg_failed", response.Detail);
        Assert.NotNull(response.System);
        Assert.True(response.System!.HibernateEnabled); // unchanged, read back
        Assert.Single(h.System.Applied);
        Assert.True(h.Log.Contains("SYSTEM_APPLY key=hibernate.enabled value=0 before=1 after=1 ok=false error=powercfg_failed detail=powercfg /hibernate off exit=5"), h.Log.All);
        Assert.Contains("system setting failed: hibernate.enabled: powercfg_failed", h.Engine.GetStatus().LastError);
    }

    [Fact]
    public async Task SystemSettings_ConcurrentApply_IsSerialized()
    {
        await using var h = await EngineHarness.StartAsync(withPipe: true, configureOptions: o => o.DevMode = false);
        var client = h.CreatePipeClient();
        var tasks = new List<Task<PipeResponse?>>();
        for (var i = 0; i < 6; i++)
        {
            tasks.Add(client.ApplySystemSettingAsync(SystemSettingKeys.FastStartupEnabled, i % 2));
        }

        var responses = await Task.WhenAll(tasks);
        Assert.All(responses, r => Assert.NotNull(r));
        Assert.All(responses, r => Assert.True(r!.Ok, r.Error + " " + r.Detail));
        Assert.Equal(6, h.System.Applied.Count);
        Assert.All(h.System.Applied, a => Assert.Equal("faststartup.enabled", a.Key));
        // Final snapshot matches the last applied value in the serialized order.
        var last = h.System.Applied[^1].Value;
        Assert.Equal(last != 0, h.System.Snapshot.FastStartupEnabled);
    }

    [Fact]
    public void WindowsSettings_Apply_FastStartup_RequiresHibernate_NoFalseSuccess()
    {
        // v0.2.1 (review 0.2.0 M1): HiberbootEnabled=1 without hiberfil.sys does not work, so enabling Fast
        // Startup while hibernation is off must fail with a clear reason and must not write the value.
        var env = new FakeSystemEnvironment();
        env.Registry.Set(WindowsSystemPowerSettings.PowerKey, "HibernateEnabled", 0);
        env.Registry.Set(WindowsSystemPowerSettings.SessionPowerKey, "HiberbootEnabled", 0);
        var settings = env.Create();

        var refused = settings.Apply(SystemSettingKeys.FastStartupEnabled, 1);
        Assert.False(refused.Ok);
        Assert.Equal("hibernate_disabled", refused.Error);
        Assert.Contains("HibernateEnabled=0", refused.Detail);
        Assert.Equal(0, env.Registry.Get(WindowsSystemPowerSettings.SessionPowerKey, "HiberbootEnabled"));
        Assert.False(refused.Status!.FastStartupEnabled);

        // Disabling remains possible regardless of hibernation.
        var off = settings.Apply(SystemSettingKeys.FastStartupEnabled, 0);
        Assert.True(off.Ok, off.Error + " " + off.Detail);
        Assert.Equal(0, env.Registry.Get(WindowsSystemPowerSettings.SessionPowerKey, "HiberbootEnabled"));

        // With hibernation enabled the same request succeeds and is verified by reading back.
        env.Registry.Set(WindowsSystemPowerSettings.PowerKey, "HibernateEnabled", 1);
        var on = settings.Apply(SystemSettingKeys.FastStartupEnabled, 1);
        Assert.True(on.Ok, on.Error + " " + on.Detail);
        Assert.True(on.Status!.FastStartupEnabled);
        Assert.Equal(1, env.Registry.Get(WindowsSystemPowerSettings.SessionPowerKey, "HiberbootEnabled"));
    }

    [Fact]
    public async Task Engine_ApplyFastStartup_WhenHibernateOff_ReturnsError_AndKeepsSnapshot()
    {
        await using var h = await EngineHarness.StartAsync(withPipe: true, configureOptions: o => o.DevMode = false);
        h.System.Snapshot.HibernateEnabled = false;
        h.System.Snapshot.FastStartupEnabled = false;
        h.System.ApplyFactory = (key, value) =>
        {
            if (SystemSettingKeys.Normalize(key) == SystemSettingKeys.FastStartupEnabled && value == 1)
            {
                return SystemSettingResult.Fail("hibernate_disabled", "Fast Startup requires hibernation; HibernateEnabled=0 (enable hibernation first)");
            }

            return SystemSettingResult.Success("fake applied");
        };
        var client = h.CreatePipeClient();

        var response = await client.ApplySystemSettingAsync(SystemSettingKeys.FastStartupEnabled, 1);
        Assert.NotNull(response);
        Assert.False(response!.Ok);
        Assert.Equal("system_setting_failed", response.Error);
        Assert.Equal("hibernate_disabled", response.Detail);
        Assert.NotNull(response.System);
        Assert.False(response.System!.FastStartupEnabled);
        Assert.True(h.Log.Contains("SYSTEM_APPLY key=faststartup.enabled value=1 before=0 after=0 ok=false error=hibernate_disabled"), h.Log.All);
        Assert.Contains("system setting failed: faststartup.enabled: hibernate_disabled", h.Engine.GetStatus().LastError);
    }

    [Fact]
    public async Task Engine_GetSystemStatus_IsCachedSerialized_AndRefreshedAfterApply()
    {
        // v0.2.1 (review 0.2.0 M3): a short read cache avoids a PowerShell+CIM query per refresh; apply refreshes
        // the cache from its read-back so the tray never sees a stale pre-apply snapshot.
        await using var h = await EngineHarness.StartAsync(withPipe: true, configureOptions: o => o.DevMode = false);
        var client = h.CreatePipeClient();

        var first = await client.GetSystemStatusAsync();
        Assert.NotNull(first);
        Assert.True(first!.Ok, first.Error);
        Assert.Equal(1, h.System.ReadCount);

        var second = await client.GetSystemStatusAsync();
        Assert.NotNull(second);
        Assert.True(second!.Ok, second.Error);
        Assert.Equal(1, h.System.ReadCount); // served from cache
        Assert.True(h.Log.Contains("SYSTEM status served from cache"), h.Log.All);

        var apply = await client.ApplySystemSettingAsync(SystemSettingKeys.PowerButtonAc, 3);
        Assert.NotNull(apply);
        Assert.True(apply!.Ok, apply.Error + " " + apply.Detail);
        Assert.Equal(3, apply.System!.PowerButton.Ac);
        var readsAfterApply = h.System.ReadCount;

        var third = await client.GetSystemStatusAsync();
        Assert.NotNull(third);
        Assert.True(third!.Ok, third.Error);
        Assert.Equal(3, third.System!.PowerButton.Ac); // fresh read-back from the apply, not the old cache
        Assert.Equal(readsAfterApply, h.System.ReadCount);

        // The cache expires after ~3 s: the next read really queries the settings again.
        await Task.Delay(3300);
        var fourth = await client.GetSystemStatusAsync();
        Assert.NotNull(fourth);
        Assert.True(fourth!.Ok, fourth.Error);
        Assert.Equal(readsAfterApply + 1, h.System.ReadCount);
    }

    [Fact]
    public void PipeClient_SystemTimeouts_CoverServerReadAndApplyBudgets()
    {
        // The server's PowerShell read timeout is 15 s plus CIM/WMI work; the old 12 s client timeout could fire
        // first under load. Apply may run /hibernate (up to 60 s) plus before/after reads.
        Assert.True(PipeClient.SystemStatusIoTimeoutMs >= 30000, $"status timeout {PipeClient.SystemStatusIoTimeoutMs} ms is too short");
        Assert.True(PipeClient.SystemApplyIoTimeoutMs >= 120000, $"apply timeout {PipeClient.SystemApplyIoTimeoutMs} ms is too short");
        Assert.True(PipeClient.SystemApplyIoTimeoutMs > PipeClient.SystemStatusIoTimeoutMs);
    }

    // ------------------------------------------------------------------ v0.4.3: Wake on Pattern Match

    [Fact]
    public void WakePattern_ParseNicAdvancedBool_HandlesNumbersLocalizedAndUnknown()
    {
        // CIM/RegistryValue can be 1/0, "{1}"/"{0}", Enabled/Disabled or localized Включено/Отключено.
        foreach (var raw in new[] { "1", " 1 ", "{1}", "Enabled", "enabled", "Включено", "включено" })
        {
            Assert.True(WindowsSystemPowerSettings.ParseNicAdvancedBool(raw), $"expected true for '{raw}'");
        }

        foreach (var raw in new[] { "0", " 0 ", "{0}", "Disabled", "disabled", "Отключено", "отключено" })
        {
            Assert.False(WindowsSystemPowerSettings.ParseNicAdvancedBool(raw), $"expected false for '{raw}'");
        }

        foreach (var raw in new[] { null, "", "  ", "auto", "2", "Enabled,Disabled" })
        {
            Assert.Null(WindowsSystemPowerSettings.ParseNicAdvancedBool(raw));
        }

        // Only the two known registry spellings are accepted for the apply command.
        Assert.Equal("*WakeOnPattern", WindowsSystemPowerSettings.NormalizeWakePatternKeyword(" *WakeOnPattern "));
        Assert.Equal("*WakeOnPattern", WindowsSystemPowerSettings.NormalizeWakePatternKeyword("*wakeonpattern"));
        Assert.Equal("WakeOnPattern", WindowsSystemPowerSettings.NormalizeWakePatternKeyword("WakeOnPattern"));
        Assert.Null(WindowsSystemPowerSettings.NormalizeWakePatternKeyword("*WakeOnPattern; calc"));
        Assert.Null(WindowsSystemPowerSettings.NormalizeWakePatternKeyword(null));
    }

    [Fact]
    public void WakePattern_ReadStatus_ReportsEnabledDisabledUnknownAndKeyword()
    {
        // Enabled (real PC state): true + "*WakeOnPattern" (Intel I211). The agent only READS it here.
        var env = new FakeSystemEnvironment();
        env.Adapters = new[] { new AdapterInfo("Ethernet 2", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet") };
        env.NicWakePatternResult = true;
        env.NicWakePatternKeyword = "*WakeOnPattern";
        var on = env.Create().ReadStatus();
        Assert.Null(on.Error);
        Assert.True(on.NicWakeOnPattern);
        Assert.Equal("*WakeOnPattern", on.NicWakeOnPatternKeyword);
        Assert.Equal("1", SystemSettingKeys.Describe(on, SystemSettingKeys.NicWakePattern));
        // Reading never changes anything (no Set command, no powercfg/registry writes).
        Assert.Empty(env.Runner.AdvancedSetCalls);

        // Disabled with the unstarred keyword spelling on another driver.
        env.NicWakePatternResult = false;
        env.NicWakePatternKeyword = "WakeOnPattern";
        var off = env.Create().ReadStatus();
        Assert.False(off.NicWakeOnPattern);
        Assert.Equal("WakeOnPattern", off.NicWakeOnPatternKeyword);
        Assert.Equal("0", SystemSettingKeys.Describe(off, SystemSettingKeys.NicWakePattern));

        // Not exposed / unreadable: null + null keyword; Describe says "unknown"; UI shows "Недоступно".
        env.NicWakePatternResult = null;
        var unknown = env.Create().ReadStatus();
        Assert.Null(unknown.NicWakeOnPattern);
        Assert.Null(unknown.NicWakeOnPatternKeyword);
        Assert.Equal("unknown", SystemSettingKeys.Describe(unknown, SystemSettingKeys.NicWakePattern));
        Assert.Equal("unknown", SystemSettingKeys.Describe(null, SystemSettingKeys.NicWakePattern));
    }

    [Fact]
    public void WindowsSettings_Apply_WakeOnPattern_DisableAndEnable_UsesSnapshotAdapterAndKeyword_ReadsBack()
    {
        var env = new FakeSystemEnvironment();
        env.Adapters = new[] { new AdapterInfo("Ethernet 2", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet") };
        env.NicWakePatternResult = true; // Enabled on the real PC today
        env.NicWakePatternKeyword = "*WakeOnPattern";
        var settings = env.Create();

        // Disable: the fixed PowerShell command carries the exact adapter name from the snapshot + "*WakeOnPattern".
        var disabled = settings.Apply(SystemSettingKeys.NicWakePattern, 0);
        Assert.True(disabled.Ok, disabled.Error + " " + disabled.Detail);
        Assert.False(disabled.Status!.NicWakeOnPattern);
        Assert.Equal("*WakeOnPattern", disabled.Status.NicWakeOnPatternKeyword);
        var call = Assert.Single(env.Runner.AdvancedSetCalls);
        Assert.Equal(("Ethernet 2", "*WakeOnPattern", 0), call);
        var command = Assert.Single(env.Runner.Commands, c => c.Contains("Set-NetAdapterAdvancedProperty", StringComparison.Ordinal));
        Assert.Contains("-NoProfile", command);
        Assert.Contains("-NonInteractive", command);
        Assert.Contains(WindowsSystemPowerSettings.NicWakePatternSetScript, command);
        Assert.Contains("'Ethernet 2' '*WakeOnPattern' '0'", command);
        Assert.Contains("wake on pattern match disabled", disabled.Detail);

        // Already disabled → success "already_disabled", no second Set command.
        var again = settings.Apply(SystemSettingKeys.NicWakePattern, 0);
        Assert.True(again.Ok, again.Error + " " + again.Detail);
        Assert.Equal("already_disabled", again.Detail);
        Assert.Single(env.Runner.AdvancedSetCalls);

        // Enable back: a new command with value 1; read-back shows Enabled.
        var enabled = settings.Apply(SystemSettingKeys.NicWakePattern, 1);
        Assert.True(enabled.Ok, enabled.Error + " " + enabled.Detail);
        Assert.True(enabled.Status!.NicWakeOnPattern);
        Assert.Equal(("Ethernet 2", "*WakeOnPattern", 1), env.Runner.AdvancedSetCalls[^1]);
        Assert.Equal("already_enabled", settings.Apply(SystemSettingKeys.NicWakePattern, 1).Detail);

        // A driver using the unstarred keyword: the keyword found by ReadStatus is what Apply sends.
        env.NicWakePatternResult = true;
        env.NicWakePatternKeyword = "WakeOnPattern";
        var alias = env.Create().Apply(SystemSettingKeys.NicWakePattern, 0);
        Assert.True(alias.Ok, alias.Error + " " + alias.Detail);
        Assert.Equal(("Ethernet 2", "WakeOnPattern", 0), env.Runner.AdvancedSetCalls[^1]);

        // Adapter name with a quote is embedded as a single-quoted literal with doubled quotes, never as code.
        env.NicWakePatternResult = true;
        env.NicWakePatternKeyword = "*WakeOnPattern";
        env.Adapters = new[] { new AdapterInfo("Ethernet'; calc.exe; '", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet") };
        var injected = env.Create().Apply(SystemSettingKeys.NicWakePattern, 0);
        Assert.True(injected.Ok, injected.Error + " " + injected.Detail);
        var injectedCall = env.Runner.AdvancedSetCalls[^1];
        Assert.Equal("Ethernet'; calc.exe; '", injectedCall.Adapter);
        var injectedCommand = env.Runner.Commands.Last(c => c.Contains("Set-NetAdapterAdvancedProperty", StringComparison.Ordinal));
        Assert.Contains("'Ethernet''; calc.exe; ''' '*WakeOnPattern' '0'", injectedCommand);
        // The script text itself is the fixed constant — no adapter data is interpolated into it.
        Assert.EndsWith(WindowsSystemPowerSettings.NicWakePatternSetScript + " 'Ethernet''; calc.exe; ''' '*WakeOnPattern' '0'", injectedCommand);
    }

    [Fact]
    public void WindowsSettings_Apply_WakeOnPattern_Errors_SetFailed_ReadbackFailed_NotSupported_NoNic()
    {
        var env = new FakeSystemEnvironment();
        env.Adapters = new[] { new AdapterInfo("Ethernet 2", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet") };
        env.NicWakePatternResult = true;

        // Set-NetAdapterAdvancedProperty fails (exit != 0): clear error, value unchanged.
        env.Runner.FailSetAdvanced = true;
        var failed = env.Create().Apply(SystemSettingKeys.NicWakePattern, 0);
        Assert.False(failed.Ok);
        Assert.Equal("set_failed", failed.Error);
        Assert.True(failed.Status!.NicWakeOnPattern);
        Assert.Single(env.Runner.AdvancedSetCalls);

        // Command "succeeds" but read-back still shows Enabled: readback_failed (no false success).
        env.Runner.FailSetAdvanced = false;
        env.Runner.IgnoreSetAdvanced = true;
        var readback = env.Create().Apply(SystemSettingKeys.NicWakePattern, 0);
        Assert.False(readback.Ok);
        Assert.Equal("readback_failed", readback.Error);
        Assert.True(readback.Status!.NicWakeOnPattern);
        env.Runner.IgnoreSetAdvanced = false;

        // Adapter does not expose the property (null value): not_supported, no command at all.
        env.Runner.AdvancedSetCalls.Clear();
        env.Runner.CommandsBefore();
        env.NicWakePatternResult = null;
        var unsupported = env.Create().Apply(SystemSettingKeys.NicWakePattern, 0);
        Assert.False(unsupported.Ok);
        Assert.Equal("not_supported", unsupported.Error);
        Assert.Empty(env.Runner.AdvancedSetCalls);

        // Unknown keyword from a future/odd driver: refused before any command.
        env.NicWakePatternResult = true;
        env.NicWakePatternKeyword = "WakeOnPattern; calc";
        var badKeyword = env.Create().Apply(SystemSettingKeys.NicWakePattern, 0);
        Assert.False(badKeyword.Ok);
        Assert.Equal("not_supported", badKeyword.Error);
        Assert.Empty(env.Runner.AdvancedSetCalls);

        // No physical adapter: no_nic.
        env.NicWakePatternResult = true;
        env.NicWakePatternKeyword = "*WakeOnPattern";
        env.Adapters = Array.Empty<AdapterInfo>();
        var noNic = env.Create().Apply(SystemSettingKeys.NicWakePattern, 0);
        Assert.False(noNic.Ok);
        Assert.Equal("no_nic", noNic.Error);
        Assert.Empty(env.Runner.AdvancedSetCalls);
    }

    [Fact]
    public void WakePattern_ReadOnlyWrapper_ReadsThrough_AndRefusesApply()
    {
        var env = new FakeSystemEnvironment();
        env.Adapters = new[] { new AdapterInfo("Ethernet 2", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet") };
        env.NicWakePatternResult = true;
        var readOnly = new ReadOnlySystemPowerSettings(env.Create());

        var snapshot = readOnly.ReadStatus();
        Assert.True(snapshot.ReadOnly);
        Assert.True(snapshot.NicWakeOnPattern);
        Assert.Equal("*WakeOnPattern", snapshot.NicWakeOnPatternKeyword);

        var refused = readOnly.Apply(SystemSettingKeys.NicWakePattern, 0);
        Assert.False(refused.Ok);
        Assert.Equal("read_only", refused.Error);
        Assert.Empty(env.Runner.AdvancedSetCalls);
        Assert.True(env.NicWakePatternResult); // nothing changed
    }

    [Fact]
    public async Task Engine_ApplyWakePattern_ThroughPipe_DisableAndEnable_LogsAndRefreshesSnapshot()
    {
        // FakeSystemPowerSettings (TestSupport): no real Windows/NIC changes, but the same allowlist/pipe/read-back path.
        await using var h = await EngineHarness.StartAsync(withPipe: true, configureOptions: o => o.DevMode = false);
        var client = h.CreatePipeClient();

        var before = await client.GetSystemStatusAsync();
        Assert.True(before!.Ok, before.Error);
        Assert.True(before.System!.NicWakeOnPattern); // fake default: Enabled, like the real PC
        Assert.Equal("*WakeOnPattern", before.System.NicWakeOnPatternKeyword);

        var disable = await client.ApplySystemSettingAsync(SystemSettingKeys.NicWakePattern, 0);
        Assert.NotNull(disable);
        Assert.True(disable!.Ok, disable.Error + " " + disable.Detail);
        Assert.False(disable.System!.NicWakeOnPattern);
        Assert.Equal("nic.wakepattern", h.System.Applied[^1].Key);
        Assert.Equal(0, h.System.Applied[^1].Value);
        Assert.Contains("SYSTEM_APPLY key=nic.wakepattern value=0 before=1 after=0 ok=true", h.Log.All);

        // The fresh read-back is cached: the tray's immediate refresh sees Disabled without a new read.
        var readsAfterApply = h.System.ReadCount;
        var after = await client.GetSystemStatusAsync();
        Assert.False(after!.System!.NicWakeOnPattern);
        Assert.Equal(readsAfterApply, h.System.ReadCount);

        // Enable back.
        var enable = await client.ApplySystemSettingAsync(SystemSettingKeys.NicWakePattern, 1);
        Assert.True(enable!.Ok, enable.Error + " " + enable.Detail);
        Assert.True(enable.System!.NicWakeOnPattern);
        Assert.Contains("SYSTEM_APPLY key=nic.wakepattern value=1 before=0 after=1 ok=true", h.Log.All);

        // Out-of-range value is rejected by the allowlist before reaching the settings implementation.
        var invalid = await client.ApplySystemSettingAsync(SystemSettingKeys.NicWakePattern, 2);
        Assert.False(invalid!.Ok);
        Assert.Equal("invalid_setting", invalid.Error);
        Assert.Equal("value", invalid.Detail);
        Assert.Equal(2, h.System.Applied.Count);
    }

    [Fact]
    public async Task Engine_ApplyWakePattern_InDevMode_IsReadOnly()
    {
        // The dev console (dev mode) never changes Windows settings; the pattern value stays as read.
        await using var h = await EngineHarness.StartAsync(withPipe: true);
        var client = h.CreatePipeClient();
        var response = await client.ApplySystemSettingAsync(SystemSettingKeys.NicWakePattern, 0);
        Assert.NotNull(response);
        Assert.False(response!.Ok);
        Assert.Equal("read_only", response.Error);
        Assert.True(response.System!.ReadOnly);
        Assert.True(response.System.NicWakeOnPattern);
        Assert.Empty(h.System.Applied);
    }

    // ------------------------------------------------------------------ v0.7.12: S5 WOL NIC properties

    [Fact]
    public void WindowsSettings_ReadsEnablePme_AndDescribesTheNewNicKeys()
    {
        var env = new FakeSystemEnvironment();
        env.Adapters = new[] { new AdapterInfo("Ethernet 2", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet") };

        env.NicEnablePmeResult = true;
        env.NicWolResult = true;
        var on = env.Create().ReadStatus();
        Assert.True(on.NicEnablePme);
        Assert.Equal("1", SystemSettingKeys.Describe(on, SystemSettingKeys.NicPme));
        Assert.Equal("1", SystemSettingKeys.Describe(on, SystemSettingKeys.NicWol));

        env.NicEnablePmeResult = false;
        env.NicWolResult = false;
        var off = env.Create().ReadStatus();
        Assert.False(off.NicEnablePme);
        Assert.Equal("0", SystemSettingKeys.Describe(off, SystemSettingKeys.NicPme));
        Assert.Equal("0", SystemSettingKeys.Describe(off, SystemSettingKeys.NicWol));

        // Not exposed / unreadable → null ("unknown"), never invented.
        env.NicEnablePmeResult = null;
        env.NicWolResult = null;
        var unknownEnv = env.Create().ReadStatus();
        Assert.Null(unknownEnv.NicEnablePme);
        Assert.Null(unknownEnv.NicWakeOnMagicPacket);
        Assert.Equal("unknown", SystemSettingKeys.Describe(unknownEnv, SystemSettingKeys.NicPme));
        Assert.Equal("unknown", SystemSettingKeys.Describe(unknownEnv, SystemSettingKeys.NicWol));
    }

    [Fact]
    public void WindowsSettings_Apply_EnablePme_UsesTheSnapshotAdapterAndFixedKeyword_ReadsBack()
    {
        var env = new FakeSystemEnvironment();
        env.Adapters = new[] { new AdapterInfo("Ethernet 2", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet") };
        env.NicEnablePmeResult = false; // the live case: Wake on Magic Packet on, Enable PME off → no wake from S5
        var settings = env.Create();

        var enabled = settings.Apply(SystemSettingKeys.NicPme, 1);
        Assert.True(enabled.Ok, enabled.Error + " " + enabled.Detail);
        Assert.True(enabled.Status!.NicEnablePme);
        var call = Assert.Single(env.Runner.AdvancedSetCalls);
        Assert.Equal(("Ethernet 2", "EnablePME", 1), call);
        var command = Assert.Single(env.Runner.Commands, c => c.Contains("Set-NetAdapterAdvancedProperty", StringComparison.Ordinal));
        Assert.Contains(WindowsSystemPowerSettings.NicWakePatternSetScript, command);
        Assert.Contains("'Ethernet 2' 'EnablePME' '1'", command);

        // Already enabled: no second PowerShell call.
        var again = settings.Apply(SystemSettingKeys.NicPme, 1);
        Assert.True(again.Ok);
        Assert.Equal("already_enabled", again.Detail);
        Assert.Single(env.Runner.AdvancedSetCalls);

        // Disable back explicitly (0 is allowed for this property).
        var disabled = settings.Apply(SystemSettingKeys.NicPme, 0);
        Assert.True(disabled.Ok, disabled.Error + " " + disabled.Detail);
        Assert.False(disabled.Status!.NicEnablePme);
        Assert.Equal(("Ethernet 2", "EnablePME", 0), env.Runner.AdvancedSetCalls[^1]);
        Assert.Equal("already_disabled", settings.Apply(SystemSettingKeys.NicPme, 0).Detail);
    }

    [Fact]
    public void WindowsSettings_Apply_WakeOnMagicPacket_UsesTheFixedKeyword_AndReportsFailures()
    {
        var env = new FakeSystemEnvironment();
        env.Adapters = new[] { new AdapterInfo("Ethernet 2", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet") };
        env.NicWolResult = false;
        var settings = env.Create();

        var enabled = settings.Apply(SystemSettingKeys.NicWol, 1);
        Assert.True(enabled.Ok, enabled.Error + " " + enabled.Detail);
        Assert.True(enabled.Status!.NicWakeOnMagicPacket);
        Assert.Equal(("Ethernet 2", "*WakeOnMagicPacket", 1), Assert.Single(env.Runner.AdvancedSetCalls));
        Assert.Contains("'Ethernet 2' '*WakeOnMagicPacket' '1'", Assert.Single(env.Runner.Commands, c => c.Contains("Set-NetAdapterAdvancedProperty", StringComparison.Ordinal)));
        Assert.Equal("already_enabled", settings.Apply(SystemSettingKeys.NicWol, 1).Detail);

        // Not exposed → not_supported, nothing is sent.
        env.NicWolResult = null;
        env.Runner.AdvancedSetCalls.Clear();
        var unsupported = env.Create().Apply(SystemSettingKeys.NicWol, 1);
        Assert.False(unsupported.Ok);
        Assert.Equal("not_supported", unsupported.Error);
        Assert.Empty(env.Runner.AdvancedSetCalls);

        // PowerShell failed → set_failed; read-back unchanged → readback_failed.
        env.NicWolResult = false;
        env.Runner.FailSetAdvanced = true;
        Assert.Equal("set_failed", env.Create().Apply(SystemSettingKeys.NicWol, 1).Error);
        env.Runner.FailSetAdvanced = false;
        env.Runner.IgnoreSetAdvanced = true;
        Assert.Equal("readback_failed", env.Create().Apply(SystemSettingKeys.NicWol, 1).Error);
        env.Runner.IgnoreSetAdvanced = false;

        // No NIC → no_nic.
        env.Adapters = Array.Empty<AdapterInfo>();
        Assert.Equal("no_nic", env.Create().Apply(SystemSettingKeys.NicWol, 1).Error);
        Assert.Equal("no_nic", env.Create().Apply(SystemSettingKeys.NicPme, 1).Error);
    }

    [Fact]
    public void WindowsSettings_Apply_EnablePme_RejectsInjectedAdapterNames_AndReadOnlyRefuses()
    {
        var env = new FakeSystemEnvironment();
        env.Adapters = new[] { new AdapterInfo("Ethernet'; calc.exe; '", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet") };
        env.NicEnablePmeResult = false;
        var result = env.Create().Apply(SystemSettingKeys.NicPme, 1);
        Assert.True(result.Ok, result.Error + " " + result.Detail);
        var command = Assert.Single(env.Runner.Commands, c => c.Contains("Set-NetAdapterAdvancedProperty", StringComparison.Ordinal));
        Assert.EndsWith(WindowsSystemPowerSettings.NicWakePatternSetScript + " 'Ethernet''; calc.exe; ''' 'EnablePME' '1'", command);

        env.NicEnablePmeResult = false;
        var readOnly = new ReadOnlySystemPowerSettings(env.Create());
        var refused = readOnly.Apply(SystemSettingKeys.NicPme, 1);
        Assert.False(refused.Ok);
        Assert.Equal("read_only", refused.Error);
    }

    // ------------------------------------------------------------------ v0.7.12: hidden button settings

    [Fact]
    public void WindowsSettings_HiddenButtonSettings_AreReadFromTheRegistryAttributesBit0()
    {
        var env = new FakeSystemEnvironment();
        var baseKey = WindowsSystemPowerSettings.PowerSettingsKey + "\\" + WindowsSystemPowerSettings.SubButtonsGroupGuid;
        // The real 26H2 state: all five SUB_BUTTONS definitions hidden (Attributes=1).
        foreach (var guid in WindowsSystemPowerSettings.ButtonActionSettingGuids)
        {
            env.Registry.Set(baseKey + "\\" + guid, "Attributes", 1);
        }

        var hidden = env.Create().ReadStatus();
        Assert.Equal(WindowsSystemPowerSettings.ButtonActionSettingGuids.Count, hidden.HiddenButtonSettings.Count);
        Assert.Equal("hidden(5)", SystemSettingKeys.Describe(hidden, SystemSettingKeys.ButtonsUnhide));

        // Attributes=0 (or the definition missing) is not hidden; other attribute bits do not count as ATTRIB_HIDE.
        env.Registry.Set(baseKey + "\\" + WindowsSystemPowerSettings.ButtonActionSettingGuids[0], "Attributes", 0);
        env.Registry.Set(baseKey + "\\" + WindowsSystemPowerSettings.ButtonActionSettingGuids[1], "Attributes", 2);
        var partial = env.Create().ReadStatus();
        Assert.Equal(3, partial.HiddenButtonSettings.Count);
        Assert.DoesNotContain(WindowsSystemPowerSettings.ButtonActionSettingGuids[0], partial.HiddenButtonSettings);
        Assert.DoesNotContain(WindowsSystemPowerSettings.ButtonActionSettingGuids[1], partial.HiddenButtonSettings);
    }

    [Fact]
    public void WindowsSettings_Apply_ButtonsUnhide_RunsTheFixedPowerCfgForEachHiddenGuid_AndReadsBack()
    {
        var env = new FakeSystemEnvironment();
        var baseKey = WindowsSystemPowerSettings.PowerSettingsKey + "\\" + WindowsSystemPowerSettings.SubButtonsGroupGuid;
        foreach (var guid in WindowsSystemPowerSettings.ButtonActionSettingGuids)
        {
            env.Registry.Set(baseKey + "\\" + guid, "Attributes", 1);
        }

        var settings = env.Create();
        var result = settings.Apply(SystemSettingKeys.ButtonsUnhide, 1);
        Assert.True(result.Ok, result.Error + " " + result.Detail);
        Assert.Empty(result.Status!.HiddenButtonSettings);
        // One fixed powercfg -attributes SUB_BUTTONS <guid> -ATTRIB_HIDE per known GUID — no arbitrary arguments.
        Assert.Equal(WindowsSystemPowerSettings.ButtonActionSettingGuids.Count, env.Runner.UnhideCalls.Count);
        for (var i = 0; i < WindowsSystemPowerSettings.ButtonActionSettingGuids.Count; i++)
        {
            Assert.Equal("powercfg.exe -attributes SUB_BUTTONS " + WindowsSystemPowerSettings.ButtonActionSettingGuids[i] + " -ATTRIB_HIDE", env.Runner.UnhideCalls[i]);
        }

        // Already shown: success without any command.
        var again = settings.Apply(SystemSettingKeys.ButtonsUnhide, 1);
        Assert.True(again.Ok);
        Assert.Equal("already_shown", again.Detail);
        Assert.Equal(WindowsSystemPowerSettings.ButtonActionSettingGuids.Count, env.Runner.UnhideCalls.Count);

        // v0.7.12 (addendum 3): powercfg failed → registry fallback clears Attributes bit 0 (other bits
        // are kept), the read-back confirms.
        env.Registry.Set(baseKey + "\\" + WindowsSystemPowerSettings.ButtonActionSettingGuids[0], "Attributes", 0x11);
        env.Runner.FailUnhide = true;
        var fallback = settings.Apply(SystemSettingKeys.ButtonsUnhide, 1);
        Assert.True(fallback.Ok, fallback.Error + " " + fallback.Detail);
        Assert.Empty(fallback.Status!.HiddenButtonSettings);
        Assert.Equal(0x10, env.Registry.Get(baseKey + "\\" + WindowsSystemPowerSettings.ButtonActionSettingGuids[0], "Attributes"));
        env.Runner.FailUnhide = false;

        // powercfg failed AND the registry write failed → powercfg_failed (honest error, nothing changed).
        env.Registry.Set(baseKey + "\\" + WindowsSystemPowerSettings.ButtonActionSettingGuids[0], "Attributes", 1);
        env.Runner.FailUnhide = true;
        env.Registry.FailWrites = true;
        var failed = settings.Apply(SystemSettingKeys.ButtonsUnhide, 1);
        Assert.False(failed.Ok);
        Assert.Equal("powercfg_failed", failed.Error);
        env.Registry.FailWrites = false;
        env.Runner.FailUnhide = false;
    }

    // ------------------------------------------------------------------ v0.7.12: button devices / aliases / action 4

    [Fact]
    public void PowerCfgParser_ParsesTheReal26H2Format_WithSbuttonAction_AndAction4()
    {
        // Real format after the button definitions were un-hidden (Windows 10 Enterprise 26H2, 01.01.2027):
        // LIDACTION, PBUTTONACTION, SHUTDOWN, SBUTTONACTION, LIDOPENWAKE + UIBUTTON_ACTION; actions 0..4.
        const string real = """
GUID схемы питания: 381b4222-f694-41f0-9685-ff5bb260df2e  (Сбалансированная)
  GUID подгруппы: 4f971e89-eebd-4455-a8de-9e59040e7347  (Кнопки питания и крышка)
    GUID настройки питания: 5ca83367-6e45-459f-a27b-476b1d01c936  (Действие при закрытии крышки)
      Псевдоним GUID: LIDACTION
      Текущий индекс настройки питания от сети: 0x00000001
      Текущий индекс настройки питания от батарей: 0x00000001
    GUID настройки питания: 7648efa3-dd9c-4e3e-b566-50f929386280  (Действие кнопки питания)
      Псевдоним GUID: PBUTTONACTION
      Текущий индекс настройки питания от сети: 0x00000002
      Текущий индекс настройки питания от батарей: 0x00000003
    GUID настройки питания: 96996bc0-ad50-47ec-923b-6f41874dd9eb  (Действие кнопки сна)
      Псевдоним GUID: SBUTTONACTION
      Текущий индекс настройки питания от сети: 0x00000002
      Текущий индекс настройки питания от батарей: 0x00000001
    GUID настройки питания: 99ff10e7-23b1-4c07-a9d1-5c3206d741b4  (Действие кнопки питания в меню «Пуск»)
      Псевдоним GUID: UIBUTTON_ACTION
      Текущий индекс настройки питания от сети: 0x00000004
      Текущий индекс настройки питания от батарей: 0x00000004
""";
        var parsed = PowerCfgParser.ParseButtons(real);
        Assert.True(parsed.Power.Supported);
        Assert.Equal(2, parsed.Power.Ac); // hibernate on AC
        Assert.Equal(3, parsed.Power.Dc); // shut down on battery
        Assert.True(parsed.Sleep.Supported);
        Assert.Equal(2, parsed.Sleep.Ac);
        Assert.Equal(1, parsed.Sleep.Dc);
        Assert.True(parsed.Lid.Supported);
        Assert.Equal(1, parsed.Lid.Ac);
        Assert.Equal(1, parsed.Lid.Dc);

        // Action 4 ("Turn off the display") is parsed as 4, not confused with "shut down".
        var off = PowerCfgParser.ParseButtons("    Псевдоним GUID: SBUTTONACTION\n      Текущий индекс настройки питания от сети: 0x00000004\n      Текущий индекс настройки питания от батарей: 0x00000004\n");
        Assert.Equal(4, off.Sleep.Ac);
        Assert.Equal(4, off.Sleep.Dc);

        // The old alias still works (previous builds printed SLEEPBUTTONACTION); SBUTTONACTION is not confused with
        // PBUTTONACTION (it does not contain that token) nor with UIBUTTON_ACTION.
        var both = PowerCfgParser.ParseButtons(ButtonsRu);
        Assert.Equal(1, both.Sleep.Ac);
        Assert.Equal(2, both.Power.Ac);

        // Only UIBUTTON_ACTION (hidden definitions): nothing invented.
        var onlyUi = PowerCfgParser.ParseButtons("      Псевдоним GUID: UIBUTTON_ACTION\n      Текущий индекс настройки питания от сети: 0x00000004\n");
        Assert.False(onlyUi.Power.Supported);
        Assert.False(onlyUi.Sleep.Supported);
        Assert.False(onlyUi.Lid.Supported);
    }

    [Fact]
    public void WindowsSettings_ReadsAcpiButtonDevicePresence_AndApplyRefusesAbsentDevices()
    {
        var env = new FakeSystemEnvironment();
        // The real desktop: only ACPI\PNP0C0C (power button) exists; no PNP0C0E (sleep button), no PNP0C0D (lid).
        env.ButtonDevices = new[] { "ACPI\\PNP0C0C\\2&daba3ff&0" };
        env.Runner.Ac["PBUTTONACTION"] = 2;
        env.Runner.Ac["SLEEPBUTTONACTION"] = 2;
        env.Runner.Ac["LIDACTION"] = 1;
        var settings = env.Create();
        var snapshot = settings.ReadStatus();
        Assert.True(snapshot.PowerButtonPresent);
        Assert.False(snapshot.SleepButtonPresent);
        Assert.False(snapshot.LidPresent);
        // Windows still reports the actions in the scheme even though the devices are absent.
        Assert.True(snapshot.SleepButton.Supported);
        Assert.True(snapshot.LidClose.Supported);

        // The power button (present) can be changed; the absent sleep button and lid are refused before any powercfg
        // call (the service validates the device presence itself — the pipe/UI cannot bypass it).
        var power = settings.Apply(SystemSettingKeys.PowerButtonAc, 3);
        Assert.True(power.Ok, power.Error + " " + power.Detail);
        Assert.Equal(3, power.Status!.PowerButton.Ac);

        var sleep = settings.Apply(SystemSettingKeys.SleepButtonAc, 3);
        Assert.False(sleep.Ok);
        Assert.Equal("device_not_present", sleep.Error);
        Assert.DoesNotContain(env.Runner.Commands, c => c.Contains("SLEEPBUTTONACTION", StringComparison.Ordinal));
        var lid = settings.Apply(SystemSettingKeys.LidActionAc, 3);
        Assert.False(lid.Ok);
        Assert.Equal("device_not_present", lid.Error);
        Assert.DoesNotContain(env.Runner.Commands, c => c.Contains("LIDACTION", StringComparison.Ordinal));

        // All three present (a laptop): everything is editable.
        env.ButtonDevices = new[] { "ACPI\\PNP0C0C\\2&daba3ff&0", "ACPI\\PNP0C0E\\2&daba3ff&0", "ACPI\\PNP0C0D\\2&daba3ff&0" };
        var laptop = env.Create().ReadStatus();
        Assert.True(laptop.PowerButtonPresent);
        Assert.True(laptop.SleepButtonPresent);
        Assert.True(laptop.LidPresent);
        Assert.True(env.Create().Apply(SystemSettingKeys.SleepButtonAc, 3).Ok);
        Assert.True(env.Create().Apply(SystemSettingKeys.LidActionAc, 2).Ok);

        // Detection failed (WMI unavailable): presence is "unknown", not "present" and not "absent". v0.7.12
        // (addendum 3): unknown is fail-open — the edit is allowed (the UI shows the hint), only a known-absent device
        // is refused.
        env.ButtonDevices = null;
        var unknown = env.Create().ReadStatus();
        Assert.Null(unknown.PowerButtonPresent);
        Assert.Null(unknown.SleepButtonPresent);
        Assert.Null(unknown.LidPresent);
        Assert.True(env.Create().Apply(SystemSettingKeys.PowerButtonAc, 2).Ok);
        Assert.False(env.Create().ReadStatus().PowerButton.Ac != 2 ? true : false);

        // Pure helper on PnP ids (case-insensitive; a foreign id does not match).
        Assert.True(WindowsSystemPowerSettings.HasButtonDevice(new[] { "ACPI\\PNP0C0C\\2&daba3ff&0" }, "PNP0C0C"));
        Assert.True(WindowsSystemPowerSettings.HasButtonDevice(new[] { "acpi\\pnp0c0e\\x" }, "PNP0C0E"));
        Assert.False(WindowsSystemPowerSettings.HasButtonDevice(new[] { "ACPI\\PNP0C0C\\x" }, "PNP0C0D"));
        Assert.False(WindowsSystemPowerSettings.HasButtonDevice(Array.Empty<string>(), "PNP0C0C"));
        Assert.Null(WindowsSystemPowerSettings.HasButtonDevice(null, "PNP0C0C"));
    }

    // ------------------------------------------------------------------ v0.7.12 (addendum 3): Win10/11 compatibility

    [Fact]
    public void PowerCfgParser_GuidFirst_WithoutAliases_AndSchemeGuid()
    {
        // GUID-only output (no alias lines at all — a build/locale where the aliases differ): the settings are still
        // identified by their GUIDs; the scheme GUID is the first GUID in the text.
        const string guidOnly = """
Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)
  Subgroup GUID: 4f971e89-eebd-4455-a8de-9e59040e7347
    Power Setting GUID: 7648efa3-dd9c-4e3e-b566-50f929386280
      Current AC Power Setting Index: 0x00000004
      Current DC Power Setting Index: 0x00000003
    Power Setting GUID: 96996bc0-ad50-47ec-923b-6f41874dd9eb
      Current AC Power Setting Index: 0x00000001
      Current DC Power Setting Index: 0x00000000
    Power Setting GUID: 5ca83367-6e45-459f-a27b-476b1d01c936
      Current AC Power Setting Index: 0x00000002
      Current DC Power Setting Index: 0x00000002
""";
        var parsed = PowerCfgParser.ParseButtons(guidOnly);
        Assert.True(parsed.Power.Supported);
        Assert.Equal(4, parsed.Power.Ac); // "Turn off the display"
        Assert.Equal(3, parsed.Power.Dc);
        Assert.True(parsed.Sleep.Supported);
        Assert.Equal(1, parsed.Sleep.Ac);
        Assert.Equal(0, parsed.Sleep.Dc);
        Assert.True(parsed.Lid.Supported);
        Assert.Equal(2, parsed.Lid.Ac);
        Assert.Equal(2, parsed.Lid.Dc);
        Assert.Equal("381b4222-f694-41f0-9685-ff5bb260df2e", PowerCfgParser.TryGetSchemeGuid(guidOnly));
        Assert.Null(PowerCfgParser.TryGetSchemeGuid("no guid here"));
        Assert.Null(PowerCfgParser.TryGetSchemeGuid(null));
    }

    [Fact]
    public void WindowsSettings_ReadsTheButtonActionsFromTheRegistry_WhenQTextHasNoButtons()
    {
        var env = new FakeSystemEnvironment();
        const string scheme = "381b4222-f694-41f0-9685-ff5bb260df2e";
        var optionsKey = WindowsSystemPowerSettings.PowerKey + "\\User\\PowerSchemes";
        var schemeKey = optionsKey + "\\" + scheme + "\\" + WindowsSystemPowerSettings.SubButtonsGroupGuid;
        // The active scheme stores the button actions in the registry (visible even while the settings are hidden).
        env.Registry.Set(schemeKey + "\\" + PowerCfgParser.PowerButtonSettingGuid, "ACSettingIndex", 2);
        env.Registry.Set(schemeKey + "\\" + PowerCfgParser.PowerButtonSettingGuid, "DCSettingIndex", 3);
        env.Registry.Set(schemeKey + "\\" + PowerCfgParser.SleepButtonSettingGuid, "ACSettingIndex", 1);
        env.Registry.Set(schemeKey + "\\" + PowerCfgParser.SleepButtonSettingGuid, "DCSettingIndex", 0);
        env.Registry.Set(schemeKey + "\\" + PowerCfgParser.LidSettingGuid, "ACSettingIndex", 1);
        env.Registry.Set(schemeKey + "\\" + PowerCfgParser.LidSettingGuid, "DCSettingIndex", 1);
        env.Registry.SetString(optionsKey, "ActivePowerScheme", scheme);

        // /q contains no button blocks at all (hidden settings / aliases missing) but the scheme GUID header.
        env.Runner.QOverride = "Power Scheme GUID: " + scheme + "  (Balanced)\\n  Subgroup GUID: 4f971e89-eebd-4455-a8de-9e59040e7347\\n";
        var snapshot = env.Create().ReadStatus();
        Assert.Equal(2, snapshot.PowerButton.Ac);
        Assert.Equal(3, snapshot.PowerButton.Dc);
        Assert.Equal(1, snapshot.SleepButton.Ac);
        Assert.Equal(0, snapshot.SleepButton.Dc);
        Assert.Equal(1, snapshot.LidClose.Ac);
        Assert.Equal(1, snapshot.LidClose.Dc);

        // /q without any GUID → the ActivePowerScheme value of the registry gives the scheme.
        env.Runner.QOverride = "no scheme guid here";
        var fromActiveScheme = env.Create().ReadStatus();
        Assert.Equal(2, fromActiveScheme.PowerButton.Ac);
        Assert.Equal(3, fromActiveScheme.PowerButton.Dc);
    }

    [Fact]
    public void WindowsSettings_Hibernation_FallsBackToTheRegistryAndHiberfil_WhenPowercfgATextIsNotRecognized()
    {
        var env = new FakeSystemEnvironment();
        env.Registry.Remove(WindowsSystemPowerSettings.PowerKey, "HibernateEnabled");
        env.Runner.AOverride = "Ein lokalisierter Text ohne die erwarteten Schlüsselwörter";
        env.HiberfilExists = true;
        var withFile = env.Create().ReadStatus();
        Assert.Null(withFile.HibernateAvailable); // unrecognized text → unknown, not "not available"
        Assert.True(withFile.HibernateEnabled);    // hiberfil.sys exists → hibernation is on

        env.HiberfilExists = false;
        var unknown = env.Create().ReadStatus();
        Assert.Null(unknown.HibernateAvailable);
        Assert.Null(unknown.HibernateEnabled);     // no registry, no file, unrecognized /a → unknown (not false)

        // A recognized /a text is still used as before (registry absent, no file).
        env.Runner.AOverride = null;
        env.Runner.HibernateAvailable = false;
        var unavailable = env.Create().ReadStatus();
        Assert.False(unavailable.HibernateAvailable);
        Assert.False(unavailable.HibernateEnabled);
    }

    [Fact]
    public void WindowsSettings_WakeArmed_FallsBackToWmiMSPowerDeviceWakeEnable_WhenTheNameDoesNotMatch()
    {
        var env = new FakeSystemEnvironment();
        env.Adapters = new[] { new AdapterInfo("Ethernet 2", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet") };
        // wake_armed does not list the adapter (e.g. a localized name) → the WMI answer is used.
        env.NicWakeArmedWmiResult = true;
        Assert.True(env.Create().ReadStatus().NicWakeArmed);
        env.NicWakeArmedWmiResult = false;
        Assert.False(env.Create().ReadStatus().NicWakeArmed);
        env.NicWakeArmedWmiResult = null;
        Assert.False(env.Create().ReadStatus().NicWakeArmed);
        // The name-based match still wins (the fallback is not needed).
        env.Runner.Armed.Add("Intel(R) I211 Gigabit Network Connection");
        env.NicWakeArmedWmiResult = false;
        Assert.True(env.Create().ReadStatus().NicWakeArmed);
    }

    [Fact]
    public void WindowsSettings_Apply_UsesTheActualNicKeywordVariants()
    {
        var env = new FakeSystemEnvironment();
        env.Adapters = new[] { new AdapterInfo("Ethernet 2", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet") };
        // Driver variants: unstarred "WakeOnMagicPacket" and "*EnablePME".
        env.NicWolResult = false;
        env.NicWolKeyword = "WakeOnMagicPacket";
        env.NicEnablePmeResult = false;
        env.NicEnablePmeKeyword = "*EnablePME";
        var settings = env.Create();
        var wol = settings.Apply(SystemSettingKeys.NicWol, 1);
        Assert.True(wol.Ok, wol.Error + " " + wol.Detail);
        Assert.Equal("WakeOnMagicPacket", wol.Status!.NicWakeOnMagicPacketKeyword);
        Assert.Contains("'Ethernet 2' 'WakeOnMagicPacket' '1'", Assert.Single(env.Runner.Commands, c => c.Contains("Set-NetAdapterAdvancedProperty", StringComparison.Ordinal)));
        var pme = settings.Apply(SystemSettingKeys.NicPme, 1);
        Assert.True(pme.Ok, pme.Error + " " + pme.Detail);
        Assert.Equal("*EnablePME", pme.Status!.NicEnablePmeKeyword);
        Assert.Contains("'Ethernet 2' '*EnablePME' '1'", Assert.Single(env.Runner.Commands, c => c.Contains("Set-NetAdapterAdvancedProperty", StringComparison.Ordinal) && c.Contains("*EnablePME", StringComparison.Ordinal)));

        // The keyword normalizers only accept the known spellings; anything else falls back to the fixed default.
        Assert.Equal("*EnablePME", WindowsSystemPowerSettings.NormalizeEnablePmeKeyword("*EnablePME"));
        Assert.Equal("PMEEnable", WindowsSystemPowerSettings.NormalizeEnablePmeKeyword("pmeenable"));
        Assert.Equal("EnablePME", WindowsSystemPowerSettings.NormalizeEnablePmeKeyword("EnablePME; calc"));
        Assert.Equal("WakeOnMagicPacket", WindowsSystemPowerSettings.NormalizeWakeOnMagicPacketKeyword("WakeOnMagicPacket"));
        Assert.Equal("*WakeOnMagicPacket", WindowsSystemPowerSettings.NormalizeWakeOnMagicPacketKeyword("evil"));
    }

    [Fact]
    public void WindowsSettings_ReadsNicPropertiesFromTheAdapterClassRegistry_WhenCimIsUnavailable()
    {
        var env = new FakeSystemEnvironment();
        env.Adapters = new[] { new AdapterInfo("Ethernet 2", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet") };
        const string classKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
        // The adapter instance 0001 with DriverDesc == the description; the values are by keyword (REG_SZ and DWORD).
        env.Registry.SetString(classKey + "\\0001", "DriverDesc", "Intel(R) I211 Gigabit Network Connection");
        env.Registry.SetString(classKey + "\\0001", "*WakeOnMagicPacket", "1");
        env.Registry.Set(classKey + "\\0001", "EnablePME", 0);
        env.Registry.SetString(classKey + "\\0001", "WakeOnPattern", "0");
        // CIM unavailable (no keyword found there) → the class registry fallback answers.
        var settings = new WindowsSystemPowerSettings(
            runner: env.Runner,
            registry: env.Registry,
            detectAdapters: () => env.Adapters,
            detectDongleHid: () => Array.Empty<(string, string)>(),
            detectButtonDevices: () => Array.Empty<string>(),
            readNicWakeArmedWmi: _ => null,
            readNicAdvancedCim: (_, _) => (null, false),
            hiberfilExists: () => false);
        var snapshot = settings.ReadStatus();
        Assert.True(snapshot.NicWakeOnMagicPacket);
        Assert.Equal("*WakeOnMagicPacket", snapshot.NicWakeOnMagicPacketKeyword);
        Assert.False(snapshot.NicEnablePme);
        Assert.Equal("EnablePME", snapshot.NicEnablePmeKeyword);
        Assert.False(snapshot.NicWakeOnPattern);
        Assert.Equal("WakeOnPattern", snapshot.NicWakeOnPatternKeyword);
    }

    [Fact]
    public void WindowsSettings_Apply_WakeOnMagicPacket_PowerShellFails_WritesTheClassRegistryAndRestartsTheAdapter()
    {
        var env = new FakeSystemEnvironment();
        env.Adapters = new[] { new AdapterInfo("Ethernet 2", "Intel(R) I211 Gigabit Network Connection", "02A1B2C3D4E5", true, "Ethernet") };
        const string classKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}\0001";
        env.Registry.SetString(classKey, "DriverDesc", "Intel(R) I211 Gigabit Network Connection");
        env.Registry.SetString(classKey, "*WakeOnMagicPacket", "0"); // REG_SZ is the real type for this property
        env.Runner.FailSetAdvanced = true; // Set-NetAdapterAdvancedProperty fails (PowerShell unavailable)
        var settings = new WindowsSystemPowerSettings(
            runner: env.Runner,
            registry: env.Registry,
            detectAdapters: () => env.Adapters,
            detectDongleHid: () => Array.Empty<(string, string)>(),
            detectButtonDevices: () => Array.Empty<string>(),
            readNicWakeArmedWmi: _ => null,
            readNicAdvancedCim: (_, _) => (null, false),
            hiberfilExists: () => false);

        var result = settings.Apply(SystemSettingKeys.NicWol, 1);
        Assert.True(result.Ok, result.Error + " " + result.Detail);
        Assert.True(result.Status!.NicWakeOnMagicPacket);
        Assert.EndsWith("(registry fallback)", result.Detail);
        // The value type is preserved (REG_SZ), the adapter was restarted with the fixed netsh arguments, then read back.
        Assert.Equal("1", env.Registry.GetString(classKey, "*WakeOnMagicPacket"));
        Assert.Contains(env.Runner.NetshCalls, c => c.Contains("name=Ethernet 2 admin=disable", StringComparison.Ordinal));
        Assert.Contains(env.Runner.NetshCalls, c => c.Contains("name=Ethernet 2 admin=enable", StringComparison.Ordinal));

        // Without a class key/value the fallback cannot write → an honest set_failed (the UI text points to Device Manager).
        var env2 = new FakeSystemEnvironment();
        env2.Adapters = env.Adapters;
        env2.NicWolResult = false;
        env2.Runner.FailSetAdvanced = true;
        Assert.Equal("set_failed", env2.Create().Apply(SystemSettingKeys.NicWol, 1).Error);
    }

    [Fact]
    public void WindowsSettings_Apply_ButtonActions_UsesTheGuidForm_AndFallsBackToTheAlias()
    {
        var env = new FakeSystemEnvironment();
        env.Registry.Set(WindowsSystemPowerSettings.PowerKey, "HibernateEnabled", 1);
        env.Runner.Ac["PBUTTONACTION"] = 1;
        env.Runner.Dc["PBUTTONACTION"] = 1;
        var settings = env.Create();

        // Primary: powercfg /setacvalueindex SCHEME_CURRENT 4f971e89-... 7648efa3-... 2 (GUID form; the aliases differ
        // between builds, the GUIDs do not).
        var ok = settings.Apply(SystemSettingKeys.PowerButtonAc, 2);
        Assert.True(ok.Ok, ok.Error + " " + ok.Detail);
        Assert.Equal(2, ok.Status!.PowerButton.Ac);
        var set = Assert.Single(env.Runner.Commands, c => c.Contains("/setacvalueindex", StringComparison.Ordinal));
        Assert.Contains("/setacvalueindex SCHEME_CURRENT 4f971e89-eebd-4455-a8de-9e59040e7347 7648efa3-dd9c-4e3e-b566-50f929386280 2", set);
        Assert.DoesNotContain("SUB_BUTTONS", set);

        // A build that rejects the GUID form (value 4 = "Turn off the display") → retry with the alias form
        // (SUB_BUTTONS PBUTTONACTION), then read back.
        env.Runner.FailGuidButtonSet = true;
        var countBefore = env.Runner.Commands.Count;
        var fallback = settings.Apply(SystemSettingKeys.PowerButtonAc, 4);
        Assert.True(fallback.Ok, fallback.Error + " " + fallback.Detail);
        Assert.Equal(4, fallback.Status!.PowerButton.Ac);
        var sets = env.Runner.Commands.Skip(countBefore).Where(c => c.Contains("/setacvalueindex", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, sets.Count);
        Assert.Contains("4f971e89-eebd-4455-a8de-9e59040e7347 7648efa3-dd9c-4e3e-b566-50f929386280 4", sets[0]);
        Assert.Contains("SUB_BUTTONS PBUTTONACTION 4", sets[1]);
        env.Runner.FailGuidButtonSet = false;
    }
}

/// <summary>In-memory environment for WindowsSystemPowerSettings tests: fake command runner + registry + WMI delegates.</summary>
internal sealed class FakeSystemEnvironment
{
    public FakePowerCfgRunner Runner { get; } = new();
    public FakeSystemRegistry Registry { get; } = new();
    public IReadOnlyList<AdapterInfo> Adapters { get; set; } = Array.Empty<AdapterInfo>();
    public IReadOnlyList<(string Name, string InstanceId)> DongleHid { get; set; } = Array.Empty<(string, string)>();
    public bool? NicWolResult { get; set; }
    /// <summary>v0.4.3: fake value of the NIC "Wake on Pattern Match" advanced property.</summary>
    public bool? NicWakePatternResult { get; set; } = true;
    /// <summary>Registry keyword reported for Wake on Pattern Match (Intel: "*WakeOnPattern").</summary>
    public string? NicWakePatternKeyword { get; set; } = "*WakeOnPattern";
    /// <summary>v0.7.12: fake value of the NIC "Enable PME" advanced property (Intel: EnablePME).</summary>
    public bool? NicEnablePmeResult { get; set; }
    /// <summary>v0.7.12 (addendum 2): ACPI device ids seen by the button-device detector (PNP0C0C power
    /// button, PNP0C0E sleep button, PNP0C0D lid). Default: all three present; a desktop has only PNP0C0C; null =
    /// detection failed (presence unknown).</summary>
    public IReadOnlyList<string>? ButtonDevices { get; set; } = new[] { "ACPI\\PNP0C0C\\2&daba3ff&0", "ACPI\\PNP0C0E\\2&daba3ff&0", "ACPI\\PNP0C0D\\2&daba3ff&0" };
    /// <summary>v0.7.12 (addendum 3): the keyword variant reported for Wake on Magic Packet / Enable PME
    /// (defaults: "*WakeOnMagicPacket" / "EnablePME"); e.g. "WakeOnMagicPacket" or "*EnablePME" on some drivers.</summary>
    public string? NicWolKeyword { get; set; }
    public string? NicEnablePmeKeyword { get; set; }
    /// <summary>v0.7.12 (addendum 3): the root\wmi MSPower_DeviceWakeEnable fallback answer for the NIC.</summary>
    public bool? NicWakeArmedWmiResult { get; set; }
    /// <summary>v0.7.12 (addendum 3): whether hiberfil.sys exists (the second hibernation source).</summary>
    public bool HiberfilExists { get; set; }

    public FakeSystemEnvironment()
    {
        Runner.Registry = Registry;
        // v0.7.12: the fake Set-NetAdapterAdvancedProperty callback is keyword-aware now — EnablePME and
        // *WakeOnMagicPacket are changed by the same fixed script as *WakeOnPattern.
        Runner.OnSetAdvanced = (_, keyword, value) =>
        {
            // v0.7.12 (addendum 3): the driver keyword variants are recognised by the fake as well.
            if (keyword.Equals("EnablePME", StringComparison.OrdinalIgnoreCase) || keyword.Equals("*EnablePME", StringComparison.OrdinalIgnoreCase) || keyword.Equals("PMEEnable", StringComparison.OrdinalIgnoreCase))
            {
                NicEnablePmeResult = value != 0;
            }
            else if (keyword.Equals("*WakeOnMagicPacket", StringComparison.OrdinalIgnoreCase) || keyword.Equals("WakeOnMagicPacket", StringComparison.OrdinalIgnoreCase))
            {
                NicWolResult = value != 0;
            }
            else
            {
                NicWakePatternResult = value != 0;
            }
        };
        Registry.Set(WindowsSystemPowerSettings.PowerKey, "HibernateEnabled", 1);
        Registry.Set(WindowsSystemPowerSettings.SessionPowerKey, "HiberbootEnabled", 1);
    }

    public WindowsSystemPowerSettings Create() => new(
        runner: Runner,
        registry: Registry,
        detectAdapters: () => Adapters,
        detectDongleHid: () => DongleHid,
        detectButtonDevices: () => ButtonDevices,
        readNicWol: _ => (NicWolResult, NicWolResult == null ? null : (NicWolKeyword ?? "*WakeOnMagicPacket")),
        readNicWakePattern: _ => (NicWakePatternResult, NicWakePatternResult == null ? null : NicWakePatternKeyword),
        readNicEnablePme: _ => (NicEnablePmeResult, NicEnablePmeResult == null ? null : (NicEnablePmeKeyword ?? "EnablePME")),
        readNicWakeArmedWmi: _ => NicWakeArmedWmiResult,
        hiberfilExists: () => HiberfilExists);
}

internal sealed class FakeSystemRegistry : ISystemRegistryAccess
{
    private readonly Dictionary<string, int> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _strings = new(StringComparer.OrdinalIgnoreCase);

    public bool FailWrites { get; set; }

    public void Set(string subKey, string valueName, int value) => _values[subKey + "\\" + valueName] = value;

    public int? Get(string subKey, string valueName) => _values.TryGetValue(subKey + "\\" + valueName, out var value) ? value : null;

    public void SetString(string subKey, string valueName, string value) => _strings[subKey + "\\" + valueName] = value;

    public string? GetString(string subKey, string valueName) => _strings.TryGetValue(subKey + "\\" + valueName, out var value) ? value : null;

    public void Remove(string subKey, string valueName)
    {
        _values.Remove(subKey + "\\" + valueName);
        _strings.Remove(subKey + "\\" + valueName);
    }

    public int? ReadDword(string subKey, string valueName) => Get(subKey, valueName);

    public string? ReadString(string subKey, string valueName) => GetString(subKey, valueName);

    public IReadOnlyList<string> ReadSubKeyNames(string subKey)
    {
        const string sep = "\\";
        var prefix = subKey + sep;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in _values.Keys.Concat(_strings.Keys))
        {
            if (!key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rest = key[prefix.Length..];
            var idx = rest.IndexOf(sep, StringComparison.Ordinal);
            if (idx > 0)
            {
                names.Add(rest[..idx]);
            }
        }

        return names.ToList();
    }

    public bool WriteDword(string subKey, string valueName, int value)
    {
        if (FailWrites)
        {
            return false;
        }

        Set(subKey, valueName, value);
        return true;
    }

    public bool WriteString(string subKey, string valueName, string value)
    {
        if (FailWrites)
        {
            return false;
        }

        SetString(subKey, valueName, value);
        return true;
    }
}

internal sealed class FakePowerCfgRunner : ISystemCommandRunner
{
    public FakeSystemRegistry? Registry { get; set; }
    public Dictionary<string, int> Ac { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> Dc { get; } = new(StringComparer.Ordinal);
    public List<string> Armed { get; } = new();
    public List<string> Programmable { get; } = new();
    public List<string> Commands { get; } = new();
    public List<string> EnableDeviceCommands { get; } = new();
    /// <summary>v0.4.3: parsed (adapter, keyword, value) of each Set-NetAdapterAdvancedProperty call.</summary>
    public List<(string Adapter, string Keyword, int Value)> AdvancedSetCalls { get; } = new();
    public bool FailSetAdvanced { get; set; }
    /// <summary>v0.7.12: parsed powercfg -attributes calls ("powercfg.exe -attributes SUB_BUTTONS &lt;guid&gt; -ATTRIB_HIDE").</summary>
    public List<string> UnhideCalls { get; } = new();
    public bool FailUnhide { get; set; }
    /// <summary>v0.7.12 (addendum 3): the build rejects the GUID form of /setacvalueindex (the alias fallback
    /// must then be used); parsed netsh calls (the adapter restart after the registry fallback); custom /q and /a texts
    /// (hibernation text not recognized / no button blocks in /q).</summary>
    public bool FailGuidButtonSet { get; set; }
    public List<string> NetshCalls { get; } = new();
    public string? QOverride { get; set; }
    public string? AOverride { get; set; }
    /// <summary>Accepts the command (exit 0) but does not change the value — simulates a failed read-back.</summary>
    public bool IgnoreSetAdvanced { get; set; }
    public Action<string, string, int>? OnSetAdvanced { get; set; }
    public bool HibernateAvailable { get; set; } = true;
    public bool FailHibernate { get; set; }
    public bool FailEnableDevices { get; set; }
    public Action<bool>? OnHibernate { get; set; }

    public void CommandsBefore() => EnableDeviceCommands.Clear();

    public SystemCommandResult Run(string fileName, IReadOnlyList<string> arguments, int timeoutMs)
    {
        Commands.Add(fileName + " " + string.Join(" ", arguments));
        // v0.7.12 (addendum 3): PowerShell is now called by its full System32 path — compare the file name.
        if (Path.GetFileName(fileName).Equals("powershell.exe", StringComparison.OrdinalIgnoreCase))
        {
            // v0.4.3: Set-NetAdapterAdvancedProperty ("Wake on Pattern Match") — a fixed script with
            // quoted adapter/keyword/value in ONE -Command argument. The fake never runs PowerShell for it.
            var commandArg = arguments.FirstOrDefault(a => a.Contains("Set-NetAdapterAdvancedProperty", StringComparison.Ordinal));
            if (commandArg != null)
            {
                var (adapter, keyword, value) = ParseAdvancedCommand(commandArg);
                AdvancedSetCalls.Add((adapter, keyword, value));
                if (FailSetAdvanced)
                {
                    return new SystemCommandResult(1, string.Empty, "Set-NetAdapterAdvancedProperty failed (fake)");
                }

                if (!IgnoreSetAdvanced)
                {
                    OnSetAdvanced?.Invoke(adapter, keyword, value);
                }

                return new SystemCommandResult(0, string.Empty, string.Empty);
            }

            var q = QOverride ?? BuildQ();
            var a = AOverride ?? (HibernateAvailable ? "Доступны:\n    Гибернация\n" : "Недоступны:\n    Гибернация\n");
            return new SystemCommandResult(0, JsonSerializer.Serialize(new { q, a, armed = Armed.ToArray(), programmable = Programmable.ToArray() }), string.Empty);
        }

        if (fileName.Equals("powercfg.exe", StringComparison.OrdinalIgnoreCase) && arguments.Count > 0)
        {
            switch (arguments[0].ToLowerInvariant())
            {
                case "/hibernate":
                    if (FailHibernate)
                    {
                        return new SystemCommandResult(5, string.Empty, "access denied");
                    }

                    var on = arguments.Count > 1 && arguments[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                    OnHibernate?.Invoke(on);
                    return new SystemCommandResult(0, string.Empty, string.Empty);
                case "/setacvalueindex":
                    // v0.7.12 (addendum 3): the GUID form is primary (SCHEME_CURRENT <SUB_BUTTONS GUID>
                    // <setting GUID> <value>), the alias form is the fallback. The fake stores the actions under their
                    // aliases (BuildQ prints the alias blocks); FailGuidButtonSet simulates a build that rejects the
                    // GUID form → the caller must retry with the alias.
                    if (FailGuidButtonSet && arguments.Count >= 3 && !arguments[2].Equals("SUB_BUTTONS", StringComparison.OrdinalIgnoreCase))
                    {
                        return new SystemCommandResult(1, string.Empty, "GUID form rejected (fake)");
                    }

                    if (arguments.Count >= 5 && int.TryParse(arguments[4], out var acValue))
                    {
                        Ac[ButtonAliasFor(arguments[3])] = acValue;
                    }

                    return new SystemCommandResult(0, string.Empty, string.Empty);
                case "/setdcvalueindex":
                    if (FailGuidButtonSet && arguments.Count >= 3 && !arguments[2].Equals("SUB_BUTTONS", StringComparison.OrdinalIgnoreCase))
                    {
                        return new SystemCommandResult(1, string.Empty, "GUID form rejected (fake)");
                    }

                    if (arguments.Count >= 5 && int.TryParse(arguments[4], out var dcValue))
                    {
                        Dc[ButtonAliasFor(arguments[3])] = dcValue;
                    }

                    return new SystemCommandResult(0, string.Empty, string.Empty);
                case "/setactive":
                    return new SystemCommandResult(0, string.Empty, string.Empty);
                case "/deviceenablewake":
                    if (FailEnableDevices || arguments.Count < 2)
                    {
                        return new SystemCommandResult(1, string.Empty, "powercfg deviceenablewake failed");
                    }

                    var name = arguments[1];
                    EnableDeviceCommands.Add("powercfg.exe /deviceenablewake " + name);
                    if (!Armed.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        Armed.Add(name);
                    }

                    return new SystemCommandResult(0, string.Empty, string.Empty);
                case "-attributes":
                    // v0.7.12: powercfg -attributes SUB_BUTTONS <guid> -ATTRIB_HIDE clears Attributes bit 0 of
                    // the setting definition (the fake registry mirrors Power\PowerSettings\SUB_BUTTONS\<guid>).
                    if (FailUnhide || arguments.Count < 4 || !arguments[1].Equals("SUB_BUTTONS", StringComparison.OrdinalIgnoreCase))
                    {
                        return new SystemCommandResult(1, string.Empty, "powercfg -attributes failed (fake)");
                    }

                    UnhideCalls.Add("powercfg.exe -attributes " + string.Join(" ", arguments.Skip(1)));
                    if (arguments[3].Equals("-ATTRIB_HIDE", StringComparison.OrdinalIgnoreCase) && Registry != null)
                    {
                        var defKey = WindowsSystemPowerSettings.PowerSettingsKey + "\\" + WindowsSystemPowerSettings.SubButtonsGroupGuid + "\\" + arguments[2];
                        Registry.Set(defKey, "Attributes", (Registry.Get(defKey, "Attributes") ?? 0) & ~1);
                    }

                    return new SystemCommandResult(0, string.Empty, string.Empty);
            }
        }

        if (fileName.Equals("netsh.exe", StringComparison.OrdinalIgnoreCase))
        {
            // v0.7.12 (addendum 3): the adapter restart after the registry fallback (best effort — fake: ok).
            NetshCalls.Add(string.Join(" ", arguments));
            return new SystemCommandResult(0, string.Empty, string.Empty);
        }

        return new SystemCommandResult(1, string.Empty, "unexpected command");
    }

    /// <summary>v0.7.12 (addendum 3): the fake stores the button actions under their aliases (BuildQ prints the
    /// alias blocks) — the GUID form of /setacvalueindex passes the setting GUID as arguments[3].</summary>
    private static string ButtonAliasFor(string keyOrGuid)
    {
        if (keyOrGuid.Equals(PowerCfgParser.PowerButtonSettingGuid, StringComparison.OrdinalIgnoreCase))
        {
            return "PBUTTONACTION";
        }

        if (keyOrGuid.Equals(PowerCfgParser.SleepButtonSettingGuid, StringComparison.OrdinalIgnoreCase))
        {
            return "SLEEPBUTTONACTION";
        }

        if (keyOrGuid.Equals(PowerCfgParser.LidSettingGuid, StringComparison.OrdinalIgnoreCase))
        {
            return "LIDACTION";
        }

        return keyOrGuid.ToUpperInvariant();
    }

    /// <summary>Parses the three single-quoted literals appended to the fixed Wake-on-Pattern script (quotes doubled).</summary>
    private static (string Adapter, string Keyword, int Value) ParseAdvancedCommand(string command)
    {
        var start = command.IndexOf(WindowsSystemPowerSettings.NicWakePatternSetScript, StringComparison.Ordinal);
        var rest = start >= 0 ? command[(start + WindowsSystemPowerSettings.NicWakePatternSetScript.Length)..] : command;
        var parts = new List<string>();
        var i = 0;
        while (i < rest.Length && parts.Count < 3)
        {
            while (i < rest.Length && rest[i] != '\'')
            {
                i++;
            }

            if (i >= rest.Length)
            {
                break;
            }

            i++; // opening quote
            var sb = new System.Text.StringBuilder();
            while (i < rest.Length)
            {
                if (rest[i] == '\'')
                {
                    if (i + 1 < rest.Length && rest[i + 1] == '\'')
                    {
                        sb.Append('\'');
                        i += 2;
                        continue;
                    }

                    i++;
                    break;
                }

                sb.Append(rest[i++]);
            }

            parts.Add(sb.ToString());
        }

        return parts.Count == 3 ? (parts[0], parts[1], int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture)) : (string.Empty, string.Empty, -1);
    }

    private string BuildQ()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("GUID схемы питания: 00000000-0000-0000-0000-000000000000  (Test)");
        sb.AppendLine("  GUID подгруппы: 4f971e89-eebd-4455-a8de-9e59040e7347  (Кнопки питания и крышка)");
        sb.AppendLine("    Псевдоним GUID: SUB_BUTTONS");
        foreach (var alias in new[] { "PBUTTONACTION", "SLEEPBUTTONACTION", "LIDACTION" })
        {
            if (!Ac.ContainsKey(alias) && !Dc.ContainsKey(alias))
            {
                continue;
            }

            sb.AppendLine("    GUID настройки питания: 11111111-1111-1111-1111-111111111111");
            sb.AppendLine("      Псевдоним GUID: " + alias);
            sb.AppendLine("      Текущий индекс настройки питания от сети: 0x" + (Ac.TryGetValue(alias, out var ac) ? ac : 0).ToString("X8"));
            sb.AppendLine("      Текущий индекс настройки питания от батарей: 0x" + (Dc.TryGetValue(alias, out var dc) ? dc : 0).ToString("X8"));
        }

        return sb.ToString();
    }
}
