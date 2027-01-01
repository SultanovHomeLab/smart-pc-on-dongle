using AlicePC.SystemIntegration;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.7.12: pure rules for "wake from a full shutdown (S5)" — the user's live case 01.01.2027: the PC woke
/// from sleep/hibernation but not from S5 (Wake on Magic Packet on, Enable PME off, Wake on Pattern Match on, Fast
/// Startup on; after Enable PME = Enabled, Pattern = Disabled and HiberbootEnabled = 0 WOL from S5 worked) — and the
/// static wiring of the System settings tab: the S5 block, the "Set up wake from S5" button + its handler, the
/// per-item buttons, the recommendations, the merged buttons; plus the two addenda: the hidden power-button settings
/// ("Show button settings" / buttons.unhide; action 4 "Turn off display") and the ACPI device presence gating
/// (PNP0C0C power button / PNP0C0E sleep button / PNP0C0D lid — a desktop without a lid/sleep button must not get
/// active rows for them). Everything here is a static source check — the WinForms form is not instantiated.
/// </summary>
public class S5WakeRulesTests
{
    [Fact]
    public void Evaluate_NeedsWakeOnMagicPacket_EnablePme_WakeArmed_AndFastStartupOff()
    {
        var ready = S5WakeRules.Evaluate(wakeOnMagicPacket: true, enablePme: true, wakeArmed: true, fastStartupEnabled: false);
        Assert.Equal(S5ItemState.Ok, ready.WakeOnMagicPacket);
        Assert.Equal(S5ItemState.Ok, ready.EnablePme);
        Assert.Equal(S5ItemState.Ok, ready.WakeArmed);
        Assert.Equal(S5ItemState.Ok, ready.FastStartup);
        Assert.Equal(S5WakeStatus.Ready, ready.Status);

        // Each single defect → NotReady with exactly that item "NeedsFix".
        var noWomp = S5WakeRules.Evaluate(false, true, true, false);
        Assert.Equal(S5ItemState.NeedsFix, noWomp.WakeOnMagicPacket);
        Assert.Equal(S5WakeStatus.NotReady, noWomp.Status);
        var noPme = S5WakeRules.Evaluate(true, false, true, false);
        Assert.Equal(S5ItemState.NeedsFix, noPme.EnablePme);
        Assert.Equal(S5WakeStatus.NotReady, noPme.Status);
        var notArmed = S5WakeRules.Evaluate(true, true, false, false);
        Assert.Equal(S5ItemState.NeedsFix, notArmed.WakeArmed);
        Assert.Equal(S5WakeStatus.NotReady, notArmed.Status);
        // Fast Startup on → "may interfere" (NeedsFix), never "OK" and never Ready.
        var fastStartup = S5WakeRules.Evaluate(true, true, true, true);
        Assert.Equal(S5ItemState.NeedsFix, fastStartup.FastStartup);
        Assert.Equal(S5WakeStatus.NotReady, fastStartup.Status);
        Assert.Equal(S5WakeStatus.Ready, S5WakeRules.Evaluate(true, true, true, false).Status);
    }

    [Fact]
    public void Evaluate_UnknownIsNeverReady_AndNeedsFixWinsOverUnknown()
    {
        // Unknown (null) in any of the four items → Unknown, never Ready.
        Assert.Equal(S5WakeStatus.Unknown, S5WakeRules.Evaluate(null, true, true, false).Status);
        Assert.Equal(S5WakeStatus.Unknown, S5WakeRules.Evaluate(true, null, true, false).Status);
        Assert.Equal(S5WakeStatus.Unknown, S5WakeRules.Evaluate(true, true, null, false).Status);
        Assert.Equal(S5WakeStatus.Unknown, S5WakeRules.Evaluate(true, true, true, null).Status);
        Assert.Equal(S5ItemState.Unknown, S5WakeRules.Evaluate(true, null, true, false).EnablePme);
        // A definite NeedsFix wins over Unknown.
        Assert.Equal(S5WakeStatus.NotReady, S5WakeRules.Evaluate(null, false, null, null).Status);
        // The snapshot overload: all four from the snapshot.
        Assert.Equal(S5WakeStatus.Ready, S5WakeRules.Evaluate(new SystemSettingsSnapshot { NicWakeOnMagicPacket = true, NicEnablePme = true, NicWakeArmed = true, FastStartupEnabled = false }).Status);
        // The user's live case: Wake on Magic Packet on, Enable PME off, armed, Fast Startup on → NotReady.
        var live = S5WakeRules.Evaluate(new SystemSettingsSnapshot { NicWakeOnMagicPacket = true, NicEnablePme = false, NicWakeArmed = true, FastStartupEnabled = true });
        Assert.Equal(S5WakeStatus.NotReady, live.Status);
        Assert.Equal(S5ItemState.NeedsFix, live.EnablePme);
        Assert.Equal(S5ItemState.NeedsFix, live.FastStartup);
        // A missing snapshot is "unknown" everywhere.
        var missing = S5WakeRules.Evaluate((SystemSettingsSnapshot?)null);
        Assert.Equal(S5WakeStatus.Unknown, missing.Status);
        Assert.Equal(S5ItemState.Unknown, missing.WakeOnMagicPacket);
        Assert.Equal(S5ItemState.Unknown, missing.FastStartup);
    }

    [Fact]
    public void Plan_ChangesOnlyTheMissingItems_AndDoesNotGuessUnknownOnes()
    {
        // All in place (the state after the user's manual fix): nothing to change, nothing unknown.
        var ready = S5WakeRules.Plan(new SystemSettingsSnapshot { NicWakeOnMagicPacket = true, NicEnablePme = true, NicWakeArmed = true, NicWakeProgrammable = true, NicWakeOnPattern = false, FastStartupEnabled = false });
        Assert.False(ready.HasChanges);
        Assert.True(ready.AlreadyDone);
        Assert.Empty(ready.Unavailable);

        // The live case 01.01.2027: PME off, Fast Startup on, pattern on → set PME, Fast Startup off, pattern off.
        var live = S5WakeRules.Plan(new SystemSettingsSnapshot { NicWakeOnMagicPacket = true, NicEnablePme = false, NicWakeArmed = true, NicWakeProgrammable = true, NicWakeOnPattern = true, FastStartupEnabled = true });
        Assert.False(live.EnableWakeOnMagicPacket);
        Assert.True(live.EnablePme);
        Assert.True(live.DisableFastStartup);
        Assert.True(live.DisableWakeOnPattern);
        Assert.False(live.EnableDeviceWake);
        Assert.True(live.HasChanges);
        Assert.Empty(live.Unavailable);

        // Wake on Magic Packet off and the adapter not armed (programmable) → set WoMP + device wake.
        var notArmed = S5WakeRules.Plan(new SystemSettingsSnapshot { NicWakeOnMagicPacket = false, NicEnablePme = true, NicWakeArmed = false, NicWakeProgrammable = true, NicWakeOnPattern = false, FastStartupEnabled = false });
        Assert.True(notArmed.EnableWakeOnMagicPacket);
        Assert.False(notArmed.EnablePme);
        Assert.True(notArmed.EnableDeviceWake);
        Assert.Empty(notArmed.Unavailable);

        // Not programmable: never plan a device wake that cannot work; it is reported as unavailable.
        var notProgrammable = S5WakeRules.Plan(new SystemSettingsSnapshot { NicWakeOnMagicPacket = true, NicEnablePme = true, NicWakeArmed = false, NicWakeProgrammable = false, NicWakeOnPattern = false, FastStartupEnabled = false });
        Assert.False(notProgrammable.EnableDeviceWake);
        Assert.Contains(S5WakeItem.DeviceWake, notProgrammable.Unavailable);
        Assert.False(notProgrammable.AlreadyDone);

        // Unknown values are not guessed: PME null and WoMP null are unavailable, not "enable"; pattern null is not a
        // blocker (it is not required for S5) and is simply not touched.
        var unknown = S5WakeRules.Plan(new SystemSettingsSnapshot { NicWakeOnMagicPacket = null, NicEnablePme = null, NicWakeArmed = true, NicWakeProgrammable = true, NicWakeOnPattern = null, FastStartupEnabled = null });
        Assert.False(unknown.HasChanges);
        Assert.Contains(S5WakeItem.WakeOnMagicPacket, unknown.Unavailable);
        Assert.Contains(S5WakeItem.EnablePme, unknown.Unavailable);
        Assert.Contains(S5WakeItem.FastStartup, unknown.Unavailable);
        Assert.DoesNotContain(S5WakeItem.WakeOnPattern, unknown.Unavailable);
        Assert.False(unknown.AlreadyDone);

        // No snapshot at all: nothing to change, the four items are unavailable.
        var none = S5WakeRules.Plan(null);
        Assert.False(none.HasChanges);
        Assert.False(none.AlreadyDone);
        Assert.Contains(S5WakeItem.EnablePme, none.Unavailable);
        Assert.Contains(S5WakeItem.DeviceWake, none.Unavailable);
    }

    [Fact]
    public void SettingsForm_SystemTab_HasTheS5Block_OneSetupButton_AndNoAutomaticChanges()
    {
        var form = ReadSource("agent", "src", "AlicePC.App", "Tray", "SettingsForm.cs");
        var buildStart = form.IndexOf("private void BuildSystemPage()", StringComparison.Ordinal);
        var buildEnd = form.IndexOf("private string ActionName(int? value)", buildStart, StringComparison.Ordinal);
        Assert.True(buildStart > 0 && buildEnd > buildStart);
        var build = form[buildStart..buildEnd];

        // v0.7.12: the S5 block on the System settings tab — title, hint, the four status lines + the PME
        // hint, the two per-item buttons and the one "Set up wake from S5" button, the verdict line, recommendations.
        foreach (var key in new[]
                 {
                     "system.section.s5", "system.hint.s5", "system.s5.womp", "system.s5.pme", "system.s5.pmeHint",
                     "system.s5.armed", "system.s5.fastStartup", "system.s5.enableWomp", "system.s5.enablePme",
                     "system.s5.configure", "system.s5.summary", "system.s5.recommendations",
                 })
        {
            Assert.Contains("T(\"" + key + "\"", build);
        }

        Assert.Contains("var s5 = S5WakeRules.Evaluate(snap);", build);
        Assert.Contains("T(\"system.s5.summary\", ReadyText(s5.Status))", build);
        Assert.Contains("UiTheme.FontBold,\n            s5.Status == S5WakeStatus.Ready ? UiTheme.Good : s5.Status == S5WakeStatus.NotReady ? UiTheme.Bad : UiTheme.Warn);", build);
        Assert.Contains("btnS5Womp.Click += async (_, _) => await EnableS5WakeOnMagicPacketAsync();", build);
        Assert.Contains("btnS5Pme.Click += async (_, _) => await EnableS5EnablePmeAsync();", build);
        Assert.Contains("btnS5Configure.Click += async (_, _) => await ConfigureS5WakeAsync();", build);
        // The page builder itself changes nothing: every apply is behind an explicit click handler.
        Assert.Contains("Register(btnS5Configure, true);", build);
        Assert.Contains("Register(btnS5Womp, true);", build);
        Assert.Contains("Register(btnS5Pme, true);", build);
        Assert.Equal(2, CountOf(form, "ConfigureS5WakeAsync()"));            // the definition + the single click handler
        Assert.Equal(2, CountOf(form, "EnableS5WakeOnMagicPacketAsync()"));
        Assert.Equal(2, CountOf(form, "EnableS5EnablePmeAsync()"));
        Assert.Contains("if (snap.NicWakeOnMagicPacket == false)", build);
        Assert.Contains("if (snap.NicEnablePme == false)", build);
        Assert.Contains("if (snap.NicName != null)", build);

        // --- the handler: plan → "already" / "nothing to change" → confirmation → per-step allowlisted applies →
        // refresh → summary with the fresh verdict.
        var handlerStart = form.IndexOf("private async Task ConfigureS5WakeAsync()", StringComparison.Ordinal);
        var handlerEnd = form.IndexOf("private async Task UnhideButtonSettingsAsync()", handlerStart, StringComparison.Ordinal);
        Assert.True(handlerStart > 0 && handlerEnd > handlerStart);
        var handler = form[handlerStart..handlerEnd];
        Assert.Contains("var plan = S5WakeRules.Plan(snap);", handler);
        Assert.Contains("if (plan.AlreadyDone)", handler);
        Assert.Contains("T(\"system.s5.already\")", handler);
        Assert.Contains("T(\"system.s5.nothingToChange\")", handler);
        Assert.Contains("T(\"system.s5.unknownItems\"", handler);
        Assert.Contains("T(\"system.s5.changeWomp\")", handler);
        Assert.Contains("T(\"system.s5.changePme\")", handler);
        Assert.Contains("T(\"system.s5.changePattern\")", handler);
        Assert.Contains("T(\"system.s5.changeFastStartup\")", handler);
        Assert.Contains("T(\"system.s5.changeDeviceWake\")", handler);
        Assert.Contains("T(\"system.s5.changeUnavailable\", S5ItemLabel(item))", handler);
        Assert.Contains("T(\"system.s5.confirm\", snap.NicDescription ?? snap.NicName, string.Join(\"\\n\", lines))", handler);
        Assert.Contains("DialogForm.Ask(", handler);
        // The allowlisted keys and values: WoMP=1, PME=1, pattern=0, Fast Startup=0, device wake=1.
        Assert.Contains("steps.Add((SystemSettingKeys.NicWol, 1, T(\"system.s5.itemWomp\")));", handler);
        Assert.Contains("steps.Add((SystemSettingKeys.NicPme, 1, T(\"system.s5.itemPme\")));", handler);
        Assert.Contains("steps.Add((SystemSettingKeys.NicWakePattern, 0, T(\"system.s5.itemPattern\")));", handler);
        Assert.Contains("steps.Add((SystemSettingKeys.FastStartupEnabled, 0, T(\"system.s5.itemFastStartup\")));", handler);
        Assert.Contains("steps.Add((SystemSettingKeys.NicWake, 1, T(\"system.s5.itemDeviceWake\")));", handler);
        Assert.Contains("await _pipe.ApplySystemSettingAsync(key, value)", handler);
        // A failed step is reported and the others still run (no break); "already_*" goes to the "already" list.
        Assert.Contains("if (response.Ok == true)", handler);
        Assert.Contains("response.Detail is \"already_enabled\" or \"already_disabled\" or \"already_armed\"", handler);
        Assert.Contains("\"system.s5.result\"", handler);
        Assert.Contains("await RefreshSystemStatusAsync();", handler);
        Assert.Contains("S5WakeRules.Evaluate(_systemStatus)", handler);
        Assert.True(handler.IndexOf("var plan = S5WakeRules.Plan(snap);", StringComparison.Ordinal) < handler.IndexOf("DialogForm.Ask(", StringComparison.Ordinal), "plan → confirmation");
        Assert.True(handler.IndexOf("DialogForm.Ask(", StringComparison.Ordinal) < handler.IndexOf("await _pipe.ApplySystemSettingAsync(key, value)", StringComparison.Ordinal), "confirmation → apply");
        Assert.True(handler.IndexOf("await _pipe.ApplySystemSettingAsync(key, value)", StringComparison.Ordinal) < handler.IndexOf("await RefreshSystemStatusAsync();", StringComparison.Ordinal), "apply → refresh/read-back → summary");
        Assert.Contains("if (!SystemApplyAllowed || _systemStatus == null)", handler);

        // Individual buttons: confirmation first, then the one allowlisted key.
        var wompStart = form.IndexOf("private async Task EnableS5WakeOnMagicPacketAsync()", StringComparison.Ordinal);
        var womp = form[wompStart..form.IndexOf("private async Task EnableS5EnablePmeAsync()", wompStart, StringComparison.Ordinal)];
        Assert.Contains("if (!SystemApplyAllowed || _systemStatus == null || string.IsNullOrEmpty(_systemStatus.NicName) || _systemStatus.NicWakeOnMagicPacket != false)", womp);
        Assert.Contains("T(\"system.s5.confirmWomp\", _systemStatus.NicDescription ?? _systemStatus.NicName)", womp);
        Assert.Contains("DialogForm.Ask(", womp);
        Assert.Contains("await ApplySystemChangesAsync(new[] { (SystemSettingKeys.NicWol, 1) });", womp);
        Assert.True(womp.IndexOf("DialogForm.Ask(", StringComparison.Ordinal) < womp.IndexOf("ApplySystemChangesAsync(", StringComparison.Ordinal));
        var pmeStart = form.IndexOf("private async Task EnableS5EnablePmeAsync()", StringComparison.Ordinal);
        var pme = form[pmeStart..form.IndexOf("private async Task ConfigureS5WakeAsync()", pmeStart, StringComparison.Ordinal)];
        Assert.Contains("if (!SystemApplyAllowed || _systemStatus == null || string.IsNullOrEmpty(_systemStatus.NicName) || _systemStatus.NicEnablePme != false)", pme);
        Assert.Contains("T(\"system.s5.confirmPme\", _systemStatus.NicDescription ?? _systemStatus.NicName)", pme);
        Assert.Contains("await ApplySystemChangesAsync(new[] { (SystemSettingKeys.NicPme, 1) });", pme);
    }

    [Fact]
    public void SettingsForm_ButtonSettings_Action4_ShowButtonSettings_AndDevicePresenceGating()
    {
        var form = ReadSource("agent", "src", "AlicePC.App", "Tray", "SettingsForm.cs");
        var buildStart = form.IndexOf("private void BuildSystemPage()", StringComparison.Ordinal);
        var buildEnd = form.IndexOf("private string ActionName(int? value)", buildStart, StringComparison.Ordinal);
        var build = form[buildStart..buildEnd];

        // v0.7.12 (addendum 1): action 4 "Turn off the display" — power/sleep rows 0..4, the lid row 0..3;
        // the combos clamp to the row maximum (never to 3 — 4 would have shown as "shut down").
        Assert.Contains("ComboBox AddActionRow(string title, SystemButtonActions actions, int maxAction, bool? present, string deviceLabel, out ComboBox acCombo, out ComboBox dcCombo)", build);
        Assert.Equal(2, CountOf(build, "for (var i = 0; i <= maxAction; i++)"));
        Assert.Contains("acCombo.SelectedIndex = Math.Clamp(acValue, 0, maxAction);", build);
        Assert.Contains("dcCombo.SelectedIndex = Math.Clamp(dcValue, 0, maxAction);", build);
        // v0.7.12 addendum 3: the snapshot presence (bool?) is passed through so that "unknown" (null = the PnP
        // detection failed) stays fail-open: the row is editable and a hint says the presence could not be determined.
        Assert.Contains("AddActionRow(T(\"system.powerButton\"), snap.PowerButton, 4, snap.PowerButtonPresent, T(\"system.device.powerButton\"), out var powerAc, out var powerDc);", build);
        Assert.Contains("AddActionRow(T(\"system.sleepButton\"), snap.SleepButton, 4, snap.SleepButtonPresent, T(\"system.device.sleepButton\"), out var sleepAc, out var sleepDc);", build);
        Assert.Contains("AddActionRow(T(\"system.lid\"), snap.LidClose, 3, snap.LidPresent, T(\"system.device.lid\"), out var lidAc, out var lidDc);", build);
        Assert.Contains("value is >= 0 and <= 4 ? T(\"system.action.\" + value.Value.ToString(CultureInfo.InvariantCulture)) : \"—\";", form);
        Assert.Contains("T(\"system.action.\" + i.ToString(CultureInfo.InvariantCulture))", build);

        // Addendum 2: the row is editable only when powercfg exposes the action AND the ACPI device exists; a desktop
        // without a lid/sleep button gets disabled rows + a hint. Addendum 3: a failed detection (null) is fail-open.
        Assert.Contains("Register(acCombo, actions.Supported && present != false);", build);
        Assert.Contains("Register(dcCombo, actions.Supported && present != false);", build);
        Assert.Contains("T(\"system.noButtonDevice\", deviceLabel)", build);
        Assert.Contains("T(\"system.deviceUnknown\", deviceLabel)", build);
        Assert.Contains("var anyButtonPresent = (snap.PowerButton.Supported && snap.PowerButtonPresent != false)", build);
        Assert.Contains("|| (snap.SleepButton.Supported && snap.SleepButtonPresent != false)", build);
        Assert.Contains("|| (snap.LidClose.Supported && snap.LidPresent != false);", build);
        Assert.Contains("Register(btnApplyPower, anyButtonSupported && anyButtonPresent);", build);

        // The apply collects only rows whose device is not known-absent even though Windows may report the action.
        Assert.Contains("void Consider(SystemButtonActions actions, bool? present, ComboBox? ac, ComboBox? dc, string title, string acKey, string dcKey)", form);
        Assert.Contains("if (!actions.Supported || present == false || ac == null || dc == null)", form);
        Assert.Contains("Consider(snap.PowerButton, snap.PowerButtonPresent, _sysPowerAc, _sysPowerDc, T(\"system.powerButton\"), SystemSettingKeys.PowerButtonAc, SystemSettingKeys.PowerButtonDc);", form);
        Assert.Contains("Consider(snap.SleepButton, snap.SleepButtonPresent, _sysSleepAc, _sysSleepDc, T(\"system.sleepButton\"), SystemSettingKeys.SleepButtonAc, SystemSettingKeys.SleepButtonDc);", form);
        Assert.Contains("Consider(snap.LidClose, snap.LidPresent, _sysLidAc, _sysLidDc, T(\"system.lid\"), SystemSettingKeys.LidActionAc, SystemSettingKeys.LidActionDc);", form);

        // Addendum 1: "Show button settings" (buttons.unhide) when the powercfg settings are missing AND the known
        // definitions are hidden (Attributes & 1); a note + explicit confirmation → the allowlisted service call.
        Assert.Contains("var buttonsNeedUnhide = (!snap.PowerButton.Supported || !snap.SleepButton.Supported || !snap.LidClose.Supported)", build);
        Assert.Contains("&& snap.HiddenButtonSettings.Count > 0;", build);
        Assert.Contains("T(\"system.buttonsHiddenNote\")", build);
        Assert.Contains("T(\"system.buttonsUnhide\")", build);
        Assert.Contains("btnUnhide.Click += async (_, _) => await UnhideButtonSettingsAsync();", build);
        Assert.Contains("Register(btnUnhide, true);", build);
        Assert.Contains("T(\"system.buttonsUnsupportedExplain\")", build);
        var unhideStart = form.IndexOf("private async Task UnhideButtonSettingsAsync()", StringComparison.Ordinal);
        Assert.True(unhideStart > 0);
        var unhide = form[unhideStart..form.IndexOf("private async Task ApplySystemChangesAsync(", unhideStart, StringComparison.Ordinal)];
        Assert.Contains("if (!SystemApplyAllowed || _systemStatus == null || _systemStatus.HiddenButtonSettings.Count == 0)", unhide);
        Assert.Contains("T(\"system.confirmUnhide\")", unhide);
        Assert.Contains("DialogForm.Ask(", unhide);
        Assert.Contains("await ApplySystemChangesAsync(new[] { (SystemSettingKeys.ButtonsUnhide, 1) });", unhide);
        Assert.True(unhide.IndexOf("DialogForm.Ask(", StringComparison.Ordinal) < unhide.IndexOf("ApplySystemChangesAsync(", StringComparison.Ordinal));
        Assert.Equal(2, CountOf(form, "UnhideButtonSettingsAsync()")); // the definition + the single click handler
    }

    private static int CountOf(string text, string fragment)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(fragment, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += fragment.Length;
        }

        return count;
    }

    private static string ReadSource(params string[] relativeParts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(relativeParts).ToArray());
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate).Replace("\r\n", "\n").Replace("\r", "\n");
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Source file not found: {string.Join('/', relativeParts)} (searched up from {AppContext.BaseDirectory})");
    }
}
