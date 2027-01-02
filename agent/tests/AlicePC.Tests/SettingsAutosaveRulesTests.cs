using AlicePC.Agent;
using AlicePC.Localization;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.7.16 (; user request 02.01.2027): the Settings tab saves automatically — there is no "Save" button and
/// no shared footer ("Close" is gone too: the window is closed with the caption X / Alt+F4). The first part covers the
/// pure debounce / revision / close rules (SettingsAutosaveRules, SettingsAutosaveState); the second part pins the
/// window wiring with static checks of SettingsForm.cs, TrayAppContext.cs, ui_smoke.ps1 and the localization catalog
/// (WinForms forms are not instantiated in unit tests; the live behaviour is checked on the installed app).
/// </summary>
public class SettingsAutosaveRulesTests
{
    // ------------------------------------------------------------------ pure: debounce and state machine

    [Fact]
    public void Debounce_IsShortForSwitchesListsNumbers_AndLongerForText()
    {
        Assert.Equal(450, SettingsAutosaveRules.ImmediateDelayMs);
        Assert.Equal(850, SettingsAutosaveRules.TextDelayMs);
        Assert.Equal(SettingsAutosaveRules.ImmediateDelayMs, SettingsAutosaveRules.DebounceMs(SettingsChangeKind.Immediate));
        Assert.Equal(SettingsAutosaveRules.TextDelayMs, SettingsAutosaveRules.DebounceMs(SettingsChangeKind.Text));
        Assert.InRange(SettingsAutosaveRules.RetryDelayMs, 1, SettingsAutosaveRules.ImmediateDelayMs);
        Assert.InRange(SettingsAutosaveRules.BusyRetryMs, 1, 1000);
    }

    [Fact]
    public void AChange_BumpsTheRevision_MarksDirty_AndReturnsTheDelayForItsKind()
    {
        var state = new SettingsAutosaveState();
        Assert.Equal(0, state.Revision);
        Assert.False(state.Dirty);
        Assert.False(state.Saving);
        Assert.Null(state.InFlightRevision);

        Assert.Equal(850, state.OnChanged(SettingsChangeKind.Text)); // typing: wait for a pause
        Assert.Equal(1, state.Revision);
        Assert.True(state.Dirty);

        // The next change of another kind replaces the timer delay (coalescing: the last change decides).
        Assert.Equal(450, state.OnChanged(SettingsChangeKind.Immediate));
        Assert.Equal(2, state.Revision);
        Assert.True(state.Dirty);
        Assert.Equal(850, state.OnChanged(SettingsChangeKind.Text));
        Assert.Equal(3, state.Revision);
    }

    [Fact]
    public void Coalescing_SeveralQuickChanges_BeforeTheTimer_GiveOneSave_ForTheLatestRevision()
    {
        var state = new SettingsAutosaveState();
        for (var i = 0; i < 5; i++)
        {
            state.OnChanged(i % 2 == 0 ? SettingsChangeKind.Immediate : SettingsChangeKind.Text);
        }

        // The form's timer is restarted on every change; only when it finally fires does one request start — for the
        // latest revision.
        Assert.Equal(5, state.Revision);
        var revision = state.TryBeginSave();
        Assert.Equal(5, revision);
        Assert.True(state.Saving);
        Assert.Equal(5, state.InFlightRevision);

        // Completing it with no newer change clears the pending edits; nothing is left to save.
        Assert.Equal(SettingsSaveOutcome.Saved, state.CompleteSave(revision!.Value, success: true));
        Assert.False(state.Dirty);
        Assert.False(state.Saving);
        Assert.Null(state.InFlightRevision);
        Assert.Null(state.TryBeginSave());
    }

    [Fact]
    public void ChangeDuringTheSave_IsNotLost_TheStateIsSuperseded_AndTheLatestIsSavedAgain()
    {
        var state = new SettingsAutosaveState();
        state.OnChanged(SettingsChangeKind.Immediate);
        var first = state.TryBeginSave()!.Value;
        Assert.True(state.Saving);

        // The user changes something else while the request is in flight (debounce timer may fire; TryBeginSave is null
        // while the first request is still running).
        state.OnChanged(SettingsChangeKind.Text);
        Assert.Null(state.TryBeginSave());
        Assert.Equal(2, state.Revision);

        var outcome = state.CompleteSave(first, success: true);
        Assert.Equal(SettingsSaveOutcome.Superseded, outcome);
        Assert.True(state.Dirty);      // the newer edit is still pending
        Assert.False(state.Saving);
        Assert.Null(state.InFlightRevision);

        // Latest wins: the next request is built from revision 2; when it succeeds the pending edits are clean.
        var second = state.TryBeginSave();
        Assert.Equal(2, second);
        Assert.Equal(SettingsSaveOutcome.Saved, state.CompleteSave(second!.Value, success: true));
        Assert.False(state.Dirty);
        Assert.Equal(2, state.Revision);
    }

    [Fact]
    public void FailedSave_LeavesTheEditsPending_AndTheNextAttemptStartsAgain()
    {
        var state = new SettingsAutosaveState();
        state.OnChanged(SettingsChangeKind.Immediate);
        var first = state.TryBeginSave()!.Value;
        Assert.Equal(SettingsSaveOutcome.Failed, state.CompleteSave(first, success: false));
        Assert.True(state.Dirty);
        Assert.False(state.Saving);
        Assert.Equal(first, state.TryBeginSave()); // the same revision can be retried (close / the next edit)
    }

    [Fact]
    public void NothingChanged_OrARequestAlreadyInFlight_DoesNotStartAnotherRequest()
    {
        var state = new SettingsAutosaveState();
        Assert.Null(state.TryBeginSave()); // clean: no request

        state.OnChanged(SettingsChangeKind.Immediate);
        var revision = state.TryBeginSave();
        Assert.NotNull(revision);
        Assert.Null(state.TryBeginSave()); // one request at a time
    }

    [Fact]
    public void Discard_StopsTrackingThePendingEdits_AndNoRequestIsStarted()
    {
        var state = new SettingsAutosaveState();
        state.OnChanged(SettingsChangeKind.Text);
        Assert.True(state.Dirty);
        state.Discard(); // "Close without saving"
        Assert.False(state.Dirty);
        Assert.Null(state.TryBeginSave());
    }

    [Theory]
    [InlineData(false, false, false, false, SettingsCloseDecision.Close)]       // nothing pending
    [InlineData(false, true, true, true, SettingsCloseDecision.Close)]         // nothing pending, even while busy
    [InlineData(true, false, true, true, SettingsCloseDecision.FlushThenClose)] // pending + can save: save, then close
    [InlineData(true, true, true, true, SettingsCloseDecision.AskUnsaved)]      // another action is running
    [InlineData(true, false, false, true, SettingsCloseDecision.AskUnsaved)]   // service unavailable
    [InlineData(true, false, true, false, SettingsCloseDecision.AskUnsaved)]   // config did not come from the service
    public void CloseDecision_SavesPendingValidEditsFirst_AndAsksOtherwise(
        bool dirty, bool busy, bool serviceAvailable, bool configFromService, SettingsCloseDecision expected) =>
        Assert.Equal(expected, SettingsAutosaveRules.CloseDecision(dirty, busy, serviceAvailable, configFromService));

    // ------------------------------------------------------------------ static checks: SettingsForm.cs

    private static string Between(string source, string start, string end)
    {
        var i = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(i >= 0, "start not found: " + start);
        var j = source.IndexOf(end, i + start.Length, StringComparison.Ordinal);
        Assert.True(j > i, "end not found after start: " + end);
        return source[i..j];
    }

    private static int Count(string source, string fragment)
    {
        var count = 0;
        for (var i = source.IndexOf(fragment, StringComparison.Ordinal); i >= 0; i = source.IndexOf(fragment, i + fragment.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static string Form() => RepoSource.Find("agent", "src", "AlicePC.App", "Tray", "SettingsForm.cs");

    [Fact]
    public void SettingsWindow_HasNoSaveOrCloseButtons_AndNoSharedFooter()
    {
        var form = Form();
        Assert.DoesNotContain("_btnSave", form);
        Assert.DoesNotContain("_btnClose", form);
        Assert.DoesNotContain("settings.buttons.save", form);
        Assert.DoesNotContain("settings.buttons.close", form);
        Assert.DoesNotContain("ShowUnsavedDialog", form);
        Assert.DoesNotContain("private async Task<bool> SaveAsync()", form);
        Assert.DoesNotContain("await SaveAsync()", form);
        Assert.DoesNotContain("footer.Controls", form);
        Assert.DoesNotContain("_root.Controls.Add(footer", form);
        // The root layout of the window has only header, banners and tabs now (the 52 px footer row is gone).
        Assert.Equal(3, Count(form, "_root.RowStyles.Add("));
        Assert.Equal(1, Count(form, "_root.RowStyles.Add(new RowStyle(SizeType.Absolute, 52F));"));
        Assert.Contains("RowCount = 3,", form);
        // No "Save" or "Close" button is created anywhere in the window.
        Assert.DoesNotContain("CreateButton(T(\"settings.buttons.save\")", form);
        Assert.DoesNotContain("CreateButton(T(\"settings.buttons.close\")", form);
    }

    [Fact]
    public void AutosaveStatus_IsAPinnedRowInsideTheSettingsTab_NotAFooter()
    {
        var form = Form();
        var build = Between(form, "private void BuildSettingsPage()", "private void BuildUpdatePage()");
        Assert.Contains("_lblSaveState = new Label", build);
        Assert.Equal(1, Count(form, "_lblSaveState = new Label"));
        Assert.Contains("layout.Controls.Add(_lblSaveState, 0, 1);", build);
        Assert.Contains("Text = T(\"settings.autosaveHint\"),", build);
        Assert.Contains("layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34F));", build);
        Assert.Contains("AutoScroll = true,", build);
        // The Settings tab page itself no longer scrolls; the scrollable content sits above the status row.
        Assert.Contains("_pageSettings.AutoScroll = false;", form);
        Assert.Contains("_pageSettings.Padding = new Padding(0);", form);
        Assert.DoesNotContain("_root.Controls.Add(_lblSaveState", form);
        // Status colours: green "Saved", muted "Saving...", red error text.
        Assert.Contains("SetSaveState(T(\"settings.saved\"), UiTheme.Good);", form);
        Assert.Contains("SetSaveState(T(\"settings.saving\"), UiTheme.Muted);", form);
        Assert.Contains("SetSaveState(errorText, UiTheme.Bad);", form);
        Assert.Contains("_lblSaveState.ForeColor = color;", form);
    }

    [Fact]
    public void ImmediateControls_ArmTheShortDebounce_AndTextFields_UseTheTextDebounce()
    {
        var form = Form();
        // Switches / lists / numbers: the default (Immediate) MarkDirty.
        foreach (var handler in new[]
                 {
                     "_chkWolEnabled.CheckedChanged += (_, _) => MarkDirty();",
                     "_chkHidEnabled.CheckedChanged += (_, _) => MarkDirty();",
                     "_cmbHidKey.SelectedIndexChanged += (_, _) => MarkDirty();",
                     "_numDelay.ValueChanged += (_, _) => MarkDirty();",
                     "_cmbLang.SelectedIndexChanged += (_, _) => MarkDirty();",
                     "_chkPortProbe.CheckedChanged += (_, _) => MarkDirty();",
                     "_chkWifiEnabled.CheckedChanged += (_, _) => MarkDirty();",
                 })
        {
            Assert.Contains(handler, form);
        }

        // Text fields: typing waits for the text debounce; Leave / Enter commits immediately (WireAutosaveText).
        foreach (var wire in new[]
                 {
                     "WireAutosaveText(_txtMac, normalizeMac: true);",
                     "WireAutosaveText(_txtPort);",
                     "WireAutosaveText(_txtWifiHost);",
                     "WireAutosaveText(_txtWifiPort);",
                 })
        {
            Assert.Contains(wire, form);
        }

        Assert.DoesNotContain("_txtMac.TextChanged += (_, _) => MarkDirty();", form);
        Assert.DoesNotContain("_txtPort.TextChanged += (_, _) => MarkDirty();", form);
        Assert.DoesNotContain("_txtWifiHost.TextChanged += (_, _) => MarkDirty();", form);
        Assert.DoesNotContain("_txtWifiPort.TextChanged += (_, _) => MarkDirty();", form);

        var wireBody = Between(form, "private void WireAutosaveText(TextBox box, bool normalizeMac = false)", "private void CommitTextEdit()");
        Assert.Contains("box.TextChanged += (_, _) => MarkDirty(SettingsChangeKind.Text);", wireBody);
        Assert.Contains("box.Leave += (_, _) =>", wireBody);
        Assert.Contains("CommitTextEdit();", wireBody);
        Assert.Contains("box.KeyDown += OnTextKeyDown;", wireBody);

        var key = Between(form, "private void OnTextKeyDown(object? sender, KeyEventArgs e)", "private void NormalizeMacOnLeave()");
        Assert.Contains("e.KeyCode != Keys.Enter", key);
        Assert.Contains("e.SuppressKeyPress = true;", key);
        Assert.Contains("CommitTextEdit();", key);
        Assert.Contains("private void NormalizeMacOnLeave()", form);

        var mark = Between(form, "private void MarkDirty(SettingsChangeKind kind = SettingsChangeKind.Immediate)", "private void WireAutosaveText(");
        Assert.Contains("var delay = _autosave.OnChanged(kind);", mark);
        Assert.Contains("SetSaveState(T(\"settings.saving\"), UiTheme.Muted);", mark);
        Assert.Contains("ScheduleAutosave(delay);", mark);
        Assert.DoesNotContain("DialogForm", mark);
        Assert.DoesNotContain("_busy = true", mark);
    }

    [Fact]
    public void Autosave_DoesNotUseTheBusyOverlay_AndConditionalDirtyIsRevisionBased()
    {
        var form = Form();
        var run = Between(form, "private async Task RunAutosaveAsync()", "private Task<bool> StartSaveAsync(AgentConfig cfg)");
        Assert.Contains("if (!TryBuildConfig(out var cfg, out var errorText))", run);
        Assert.Contains("SetSaveState(errorText, UiTheme.Bad);", run);
        Assert.DoesNotContain("DialogForm", run);
        Assert.DoesNotContain("_busy = true", run); // the window is not blocked by a background autosave (BusyFocus / scroll)
        Assert.Contains("if (_busy)", run);
        Assert.Contains("ScheduleAutosave(SettingsAutosaveRules.BusyRetryMs);", run);
        Assert.Contains("await StartSaveAsync(cfg);", run);

        var core = Between(form, "private async Task<bool> SaveConfigCoreAsync(AgentConfig cfg)", "private async Task<bool> FlushPendingSaveAsync()");
        Assert.DoesNotContain("_busy = true", core);
        Assert.DoesNotContain("DialogForm", core);
        Assert.Contains("var outcome = _autosave.CompleteSave(rev, true);", core);
        Assert.Contains("outcome == SettingsSaveOutcome.Saved", core);
        Assert.Contains("outcome == SettingsSaveOutcome.Superseded", core);
        Assert.Contains("ScheduleAutosave(SettingsAutosaveRules.RetryDelayMs);", core);
        Assert.Contains("SetSaveState(T(\"settings.saved\"), UiTheme.Good);", core);
        // Language: the UI is rebuilt only after a successful save with no newer edits.
        Assert.Contains("var newLang = L10n.ResolveLanguage(_config.Language, CultureInfo.CurrentUICulture);", core);
        Assert.Contains("if (!string.Equals(newLang, _lang, StringComparison.Ordinal))", core);
        Assert.Contains("RebuildUi(_tabs.SelectedIndex);", core);
    }

    [Fact]
    public void Validation_IsInline_NotModal_AndUsesTheSameRulesAsBefore()
    {
        var form = Form();
        var build = Between(form, "private bool TryBuildConfig(out AgentConfig cfg, out string errorText)", "private void RebuildUi(int selectedTab)");
        Assert.Contains("ProtocolValues.TryNormalizeMac(_txtMac.Text, out var mac)", build);
        Assert.Contains("T(\"error.invalid_mac\")", build);
        Assert.Contains("ProtocolValues.TryNormalizeComPort(_txtPort.Text, out var portName)", build);
        Assert.Contains("T(\"error.invalid_port\")", build);
        Assert.Contains("ConfigNormalizer.IsValidWifiHost(wifiHost)", build);
        Assert.Contains("T(\"wifi.invalidHost\")", build);
        Assert.Contains("wifiPort < 1 || wifiPort > 65535", build);
        Assert.Contains("T(\"wifi.invalidPort\")", build);
        Assert.DoesNotContain("DialogForm", build); // no modal dialog on a keystroke / invalid value
        Assert.DoesNotContain("Focus()", build);
        Assert.DoesNotContain("SelectAll()", build);
        // No modal validation dialogs anywhere on the autosave path (the old SaveAsync showed them).
        foreach (var modal in new[]
                 {
                     "DialogForm.ShowMessage(this, T(\"dialog.title\"), T(\"error.invalid_mac\")",
                     "DialogForm.ShowMessage(this, T(\"dialog.title\"), T(\"error.invalid_port\")",
                     "DialogForm.ShowMessage(this, T(\"dialog.title\"), T(\"wifi.invalidHost\")",
                     "DialogForm.ShowMessage(this, T(\"dialog.title\"), T(\"wifi.invalidPort\")",
                     "DialogForm.ShowMessage(this, T(\"dialog.title\"), T(\"error.save_failed\")",
                 })
        {
            Assert.DoesNotContain(modal, form);
        }
    }

    [Fact]
    public void Close_FlushesPendingValidEdits_ThenCloses_AndAsksStayOrDiscardOtherwise()
    {
        var form = Form();
        var closing = Between(form, "protected override void OnFormClosing(FormClosingEventArgs e)", "private async Task CloseAfterAutosaveAsync(");
        Assert.Contains("SettingsAutosaveRules.CloseDecision(_autosave.Dirty, _busy, _serviceAvailable, _configFromService)", closing);
        Assert.Contains("e.Cancel = true;", closing);
        Assert.Contains("CloseAfterAutosaveAsync(decision);", closing);
        Assert.Contains("CloseReason.WindowsShutDown or CloseReason.TaskManagerClosing", closing);
        Assert.Contains("_autosaveTimer.Stop();", closing);

        var close = Between(form, "private async Task CloseAfterAutosaveAsync(SettingsCloseDecision decision)", "// ------------------------------------------------------------------ loading");
        Assert.Contains("saved = await FlushAllPendingSavesAsync() && !_autosave.Dirty;", close);
        Assert.Contains("if (saved)", close);
        Assert.Contains("_allowClose = true;", close);
        Assert.Contains("Close();", close);
        // The dialog has only "Close without saving" and "Stay" (default) — no "Save" button.
        Assert.Contains("T(\"dialog.unsaved\")", close);
        Assert.Contains("new DialogChoice(T(\"dialog.closeWithoutSaving\"), Primary: true), new DialogChoice(T(\"dialog.stay\"), Cancel: true)", close);
        Assert.Contains("defaultIndex: 1", close);
        Assert.DoesNotContain("settings.buttons.save", close);
        Assert.DoesNotContain("SaveAsync()", close);
        // Discard: cancels the timer, clears the pending state, no request is sent.
        Assert.Contains("_autosaveTimer.Stop();", close);
        Assert.Contains("_autosave.Discard();", close);
        // Stay: the pending edits are kept and the autosave retries.
        Assert.Contains("if (_autosave.Dirty)", close);
        Assert.Contains("ScheduleAutosave(SettingsAutosaveRules.ImmediateDelayMs);", close);

        var all = Between(form, "private async Task<bool> FlushAllPendingSavesAsync()", "private bool TryBuildConfig(");
        Assert.Contains("while (_autosave.Dirty)", all);
        Assert.Contains("await inFlight", all);
        Assert.Contains("return await StartSaveAsync(cfg);", Between(form, "private async Task<bool> FlushPendingSaveAsync()", "private async Task<bool> FlushAllPendingSavesAsync()"));
        Assert.Contains("if (!await StartSaveAsync(cfg))", all);
    }

    [Fact]
    public void ActionsUsingTheSavedConfig_FlushThePendingAutosaveFirst_AndDoNotStartOnInvalidInput()
    {
        var form = Form();
        var testWol = Between(form, "private async Task TestWolAsync()", "private async Task CancelScheduledActionAsync()");
        Assert.Contains("if (!await FlushPendingSaveAsync())", testWol);
        var flush = testWol.IndexOf("FlushPendingSaveAsync()", StringComparison.Ordinal);
        var busy = testWol.IndexOf("_busy = true;", StringComparison.Ordinal);
        Assert.True(flush >= 0 && busy > flush, "Test WOL must flush the pending autosave before it starts (sets _busy)");

        var find = Between(form, "private async Task WifiFindNowAsync()", "private async Task WifiRebindAsync()");
        Assert.Contains("if (!await FlushPendingSaveAsync() || _busy || _otaPolling)", find);
        Assert.True(find.IndexOf("FlushPendingSaveAsync()", StringComparison.Ordinal) < find.IndexOf("_busy = true;", StringComparison.Ordinal));

        var rebind = Between(form, "private async Task WifiRebindAsync()", "// ------------------------------------------------------------------ autosave (v0.7.16)");
        Assert.Contains("if (!await FlushPendingSaveAsync() || _busy || _otaPolling)", rebind);
        Assert.True(rebind.IndexOf("FlushPendingSaveAsync()", StringComparison.Ordinal) < rebind.IndexOf("_busy = true;", StringComparison.Ordinal));

        // "Detect automatically" is a local action (it picks the adapter MAC and changes the field, which itself starts
        // the autosave; it does not use the saved config) — it does not flush.
        var detect = Between(form, "private void DetectMac()", "private void UpdateStatusForTest(");
        Assert.DoesNotContain("FlushPendingSaveAsync()", detect);
        Assert.Contains("MarkDirty();", detect);

        var flushBody = Between(form, "private async Task<bool> FlushPendingSaveAsync()", "private async Task<bool> FlushAllPendingSavesAsync()");
        Assert.Contains("await inFlight", flushBody);
        Assert.Contains("if (!TryBuildConfig(out var cfg, out var errorText))", flushBody);
        Assert.Contains("SetSaveState(errorText, UiTheme.Bad);", flushBody);
        Assert.Contains("return await StartSaveAsync(cfg);", flushBody);
        Assert.DoesNotContain("DialogForm", flushBody);
    }

    [Fact]
    public void ForceClose_AndOnFormClosed_StopAndDisposeTheAutosaveTimer()
    {
        var form = Form();
        var force = Between(form, "public void ForceClose()", "/// <summary>v0.7.16: the tray \"Exit\" path");
        Assert.Contains("_autosaveTimer.Stop();", force);
        Assert.Contains("_allowClose = true;", force);
        Assert.Contains("Close();", force);

        var closed = Between(form, "protected override void OnFormClosed(FormClosedEventArgs e)", "firmware update (OTA, v0.3.0)");
        Assert.Contains("_autosaveTimer.Stop();", closed);
        Assert.Contains("_autosaveTimer.Dispose();", closed);
    }

    // ------------------------------------------------------------------ static checks: tray exit, ui_smoke, L10n

    [Fact]
    public void TrayExit_FlushesThePendingSettingsWithABoundedWait_BeforeClosingTheWindow()
    {
        var tray = RepoSource.Find("agent", "src", "AlicePC.App", "Tray", "TrayAppContext.cs");
        Assert.Contains("private async void ExitApp()", tray);
        Assert.Contains("form.FlushPendingForExitAsync()", tray);
        Assert.Contains("await Task.WhenAny(flush, Task.Delay(2000))", tray);
        Assert.Contains("_ui.Post(_ => FinishExit(), null);", tray);
        Assert.Contains("private void FinishExit()", tray);
        var finish = Between(tray, "private void FinishExit()", "protected override void Dispose(bool disposing)");
        Assert.Contains("_settingsForm?.ForceClose();", finish);
        Assert.Contains("ExitThread();", finish);
        var form = Form();
        var exitFlush = Between(form, "public async Task<bool> FlushPendingForExitAsync()", "protected override void OnFormClosing(FormClosingEventArgs e)");
        Assert.Contains("_autosaveTimer.Stop();", exitFlush);
        Assert.Contains("return await FlushAllPendingSavesAsync();", exitFlush);
        Assert.DoesNotContain("DialogForm", exitFlush);
    }

    [Fact]
    public void UiSmokeScript_ClosesTheWindowInsteadOfClickingSave_AndUsesTheAutosaveForTheLanguage()
    {
        var script = RepoSource.Find("agent", "tests", "ui_smoke.ps1");
        Assert.DoesNotContain("SaveButtonName", script);
        Assert.DoesNotContain("[switch]$Save", script);
        Assert.DoesNotContain("SAVE BUTTON", script);
        Assert.DoesNotContain("Save OK", script);
        Assert.Contains("[switch]$CloseWindow", script);
        Assert.Contains("WindowPattern", script);
        Assert.Contains("autosave", script);
    }

    [Fact]
    public void AutosaveStrings_AreLocalized_AndTheRemovedButtonKeys_AreGone()
    {
        Assert.True(L10n.HasKey("ru", "settings.saving"));
        Assert.True(L10n.HasKey("en", "settings.saving"));
        Assert.Equal("Сохранение…", L10n.Get("ru", "settings.saving"));
        Assert.Equal("Saving…", L10n.Get("en", "settings.saving"));
        Assert.True(L10n.HasKey("ru", "settings.autosaveHint"));
        Assert.True(L10n.HasKey("en", "settings.autosaveHint"));
        Assert.Equal("Изменения сохраняются автоматически", L10n.Get("ru", "settings.autosaveHint"));
        Assert.Equal("Changes are saved automatically", L10n.Get("en", "settings.autosaveHint"));
        Assert.Equal("Сохранено", L10n.Get("ru", "settings.saved"));
        Assert.Equal("Saved", L10n.Get("en", "settings.saved"));
        // The dialog of the close handler is still localized (no Save choice any more).
        Assert.True(L10n.HasKey("ru", "dialog.unsaved"));
        Assert.True(L10n.HasKey("en", "dialog.unsaved"));
        Assert.Equal("Остаться", L10n.Get("ru", "dialog.stay"));
        Assert.Equal("Stay", L10n.Get("en", "dialog.stay"));
        Assert.Equal("Закрыть без сохранения", L10n.Get("ru", "dialog.closeWithoutSaving"));
        Assert.Equal("Close without saving", L10n.Get("en", "dialog.closeWithoutSaving"));
        // The "Save" and "Close" button keys were used only by the removed footer / dialog button.
        Assert.False(L10n.HasKey("ru", "settings.buttons.save"));
        Assert.False(L10n.HasKey("en", "settings.buttons.save"));
        Assert.False(L10n.HasKey("ru", "settings.buttons.close"));
        Assert.False(L10n.HasKey("en", "settings.buttons.close"));
    }

    [Fact]
    public void Readme_DescribesTheAutosaveVersion_InBothLanguages()
    {
        var readme = RepoSource.Find("agent", "README.md");
        Assert.Contains("### Что нового в 0.7.16", readme);
        Assert.Contains("### What's new in 0.7.16", readme);
        Assert.Contains("### Ограничения v0.7.16", readme);
        Assert.Contains("### Limitations of v0.7.16", readme);
        // (review N3): the 0.7.15 history no longer says that 0.7.8 is still under review.
        Assert.DoesNotContain("прошивка 0.7.8 на плате (ревью — отдельно)", readme);
        Assert.DoesNotContain("firmware 0.7.8 on the board (review separately)", readme);
    }

    // ------------------------------------------------------------------ m1: autosave retries after failure / an unavailable service

    [Fact]
    public void RetryPolicy_AfterFailure_BacksOff_1s_2s_5s_AndCaps_AndServiceWaitsAreSlowButPromptOnRecovery()
    {
        Assert.Equal(1000, SettingsAutosaveRules.FailureBackoffFirstMs);
        Assert.Equal(2000, SettingsAutosaveRules.FailureBackoffSecondMs);
        Assert.Equal(5000, SettingsAutosaveRules.FailureBackoffMaxMs);
        Assert.Equal(1000, SettingsAutosaveRules.DelayAfterFailure(0));
        Assert.Equal(1000, SettingsAutosaveRules.DelayAfterFailure(1));
        Assert.Equal(2000, SettingsAutosaveRules.DelayAfterFailure(2));
        Assert.Equal(5000, SettingsAutosaveRules.DelayAfterFailure(3));
        Assert.Equal(5000, SettingsAutosaveRules.DelayAfterFailure(4));
        Assert.Equal(5000, SettingsAutosaveRules.DelayAfterFailure(50)); // cap — no request storm
        Assert.InRange(SettingsAutosaveRules.ServiceUnavailableRetryMs, 1500, 2500); // a slow local check (2 s)
        Assert.InRange(SettingsAutosaveRules.RecoveredRetryMs, 1, SettingsAutosaveRules.ImmediateDelayMs); // prompt on recovery
        Assert.True(SettingsAutosaveRules.ServiceUnavailableRetryMs >= SettingsAutosaveRules.FailureBackoffSecondMs,
            "the unavailable-service check must not spin faster than the failure backoff");
    }

    [Fact]
    public void FailedAttempts_CountConsecutiveFailures_AndResetOnSuccessNewChangeOrServiceRecovery()
    {
        var state = new SettingsAutosaveState();
        Assert.Equal(0, state.FailedAttempts);
        state.OnChanged(SettingsChangeKind.Immediate);

        // Failure 1 → retry after 1 s.
        Assert.Equal(SettingsSaveOutcome.Failed, state.CompleteSave(state.TryBeginSave()!.Value, success: false));
        Assert.Equal(1, state.FailedAttempts);
        Assert.Equal(1000, SettingsAutosaveRules.DelayAfterFailure(state.FailedAttempts));
        Assert.True(state.Dirty);

        // Failure 2 → 2 s.
        Assert.Equal(SettingsSaveOutcome.Failed, state.CompleteSave(state.TryBeginSave()!.Value, success: false));
        Assert.Equal(2, state.FailedAttempts);
        Assert.Equal(2000, SettingsAutosaveRules.DelayAfterFailure(state.FailedAttempts));

        // Failures 3 and 4 → 5 s (cap).
        Assert.Equal(SettingsSaveOutcome.Failed, state.CompleteSave(state.TryBeginSave()!.Value, success: false));
        Assert.Equal(3, state.FailedAttempts);
        Assert.Equal(5000, SettingsAutosaveRules.DelayAfterFailure(state.FailedAttempts));
        Assert.Equal(SettingsSaveOutcome.Failed, state.CompleteSave(state.TryBeginSave()!.Value, success: false));
        Assert.Equal(4, state.FailedAttempts);
        Assert.Equal(5000, SettingsAutosaveRules.DelayAfterFailure(state.FailedAttempts));

        // A new change (new revision) resets the backoff.
        state.OnChanged(SettingsChangeKind.Text);
        Assert.Equal(0, state.FailedAttempts);

        // A successful save resets it as well.
        Assert.Equal(SettingsSaveOutcome.Failed, state.CompleteSave(state.TryBeginSave()!.Value, success: false));
        Assert.Equal(SettingsSaveOutcome.Failed, state.CompleteSave(state.TryBeginSave()!.Value, success: false));
        Assert.Equal(2, state.FailedAttempts);
        Assert.Equal(SettingsSaveOutcome.Saved, state.CompleteSave(state.TryBeginSave()!.Value, success: true));
        Assert.Equal(0, state.FailedAttempts);
        Assert.False(state.Dirty);

        // The explicit service-recovery reset: the pending edit stays pending and the next attempt uses 1 s.
        state.OnChanged(SettingsChangeKind.Immediate);
        state.CompleteSave(state.TryBeginSave()!.Value, success: false);
        state.CompleteSave(state.TryBeginSave()!.Value, success: false);
        Assert.Equal(2, state.FailedAttempts);
        state.ResetBackoff();
        Assert.Equal(0, state.FailedAttempts);
        Assert.Equal(1000, SettingsAutosaveRules.DelayAfterFailure(state.FailedAttempts));
        Assert.True(state.Dirty);
        Assert.Equal(3, state.TryBeginSave()); // revision 3: still saveable after the backoff reset
    }

    [Fact]
    public void ServiceUnavailable_RetriesSlowly_WithRedStatus_KeepsTheWindowUsable_AndInvalidInputIsNotRetried()
    {
        var form = Form();
        var run = Between(form, "private async Task RunAutosaveAsync()", "private Task<bool> StartSaveAsync(AgentConfig cfg)");
        var unavailable = Between(run, "if (!_serviceAvailable || !_configFromService)", "if (!TryBuildConfig(out var cfg, out var errorText))");
        Assert.Contains("_autosaveAwaitingService = true;", unavailable);
        Assert.Contains("SetSaveState(T(\"error.save_failed\"), UiTheme.Bad);", unavailable);
        Assert.Contains("ScheduleAutosave(SettingsAutosaveRules.ServiceUnavailableRetryMs);", unavailable);
        Assert.DoesNotContain("_busy = true", unavailable);

        // Invalid input: the validation error is shown once and nothing is retried until the value is fixed.
        var invalid = Between(run, "if (!TryBuildConfig(out var cfg, out var errorText))", "await StartSaveAsync(cfg);");
        Assert.Contains("SetSaveState(errorText, UiTheme.Bad);", invalid);
        Assert.DoesNotContain("ScheduleAutosave", invalid);
        // When the service is considered available again the waiting flag is cleared.
        Assert.Contains("_autosaveAwaitingService = false;", run);
        Assert.DoesNotContain("DialogForm", run);
    }

    [Fact]
    public void FailedSave_RetriesWithBackoff_AndOnlyClosingOrDisposingSkipsTheRetry()
    {
        var form = Form();
        var core = Between(form, "private async Task<bool> SaveConfigCoreAsync(AgentConfig cfg)", "private async Task<bool> FlushPendingSaveAsync()");
        var closing = Between(core, "if (_allowClose || IsDisposed)", "if (savedConfig == null)");
        Assert.Contains("_autosave.CompleteSave(rev, false);", closing);
        Assert.DoesNotContain("ScheduleAutosave", closing); // closing/disposed: no retry
        var failed = Between(core, "if (savedConfig == null)", "_config = savedConfig;");
        Assert.Contains("_autosave.CompleteSave(rev, false);", failed);
        Assert.Contains("SetSaveState(failureText, UiTheme.Bad);", failed);
        Assert.Contains("ScheduleAutosave(SettingsAutosaveRules.DelayAfterFailure(_autosave.FailedAttempts));", failed);
        Assert.DoesNotContain("_busy = true", failed);
        Assert.DoesNotContain("DialogForm", failed);
        // A successful save clears the waiting-for-service flag (CompleteSave resets the failure counter — pure test).
        Assert.True(core.IndexOf("_autosaveAwaitingService = false;", StringComparison.Ordinal) > core.IndexOf("_config = savedConfig;", StringComparison.Ordinal));
    }

    [Fact]
    public void RefreshStatus_WhenTheServiceComesBack_ResumesThePendingAutosave_WithAFreshBackoff()
    {
        var form = Form();
        var refresh = Between(form, "private async Task RefreshStatusAsync()", "private void UpdateUpdateUi()");
        var was = refresh.IndexOf("var wasServiceAvailable = _serviceAvailable;", StringComparison.Ordinal);
        var update = refresh.IndexOf("_serviceAvailable = _status != null && _configFromService;", StringComparison.Ordinal);
        var resume = refresh.IndexOf("ResumeAutosaveAfterServiceRecovery(wasServiceAvailable);", StringComparison.Ordinal);
        Assert.True(was >= 0 && was < update && resume > update,
            "RefreshStatusAsync must remember the previous availability, update _serviceAvailable and then call the recovery hook");

        var hook = Between(form, "private void ResumeAutosaveAfterServiceRecovery(bool wasServiceAvailable)", "/// <summary>v0.7.16: saves the pending valid state now");
        Assert.Contains("_closingInProgress", hook); // the hook does nothing while a close-time flush runs
        Assert.Contains("_allowClose", hook); // no recovery scheduling while the window is closing
        Assert.Contains("!_autosaveAwaitingService", hook);
        Assert.Contains("!_serviceAvailable || !_configFromService || !_autosave.Dirty || _saveInFlightTask is { IsCompleted: false }", hook);
        Assert.Contains("if (!_autosaveAwaitingService && wasServiceAvailable)", hook); // a steady-state Failed keeps its backoff
        Assert.Contains("_autosaveAwaitingService = false;", hook);
        Assert.Contains("_autosave.ResetBackoff();", hook);
        Assert.Contains("ScheduleAutosave(SettingsAutosaveRules.RecoveredRetryMs);", hook);
        Assert.DoesNotContain("_busy = true", hook);
        Assert.DoesNotContain("DialogForm", hook);
        // Only the waiting-for-service state is reset here; the request-failure backoff is not shortened by a refresh.
        Assert.Contains("!_autosaveAwaitingService", hook);
    }

    [Fact]
    public void ActionFlush_WhenTheServiceVanished_ReArmsTheSlowRetry_AndTheActionAborts()
    {
        var form = Form();
        // Test WOL / Find now / Re-bind stop the autosave timer and flush first. If the service disappeared while the
        // in-flight request was awaited, the flush must re-arm the slow retry (m1) — and the action must not run.
        var flush = Between(form, "private async Task<bool> FlushPendingSaveAsync()", "private async Task<bool> FlushAllPendingSavesAsync()");
        var unavailable = Between(flush, "if (!_built || !_serviceAvailable || !_configFromService)", "if (!TryBuildConfig(out var cfg, out var errorText))");
        Assert.Contains("_autosaveAwaitingService = true;", unavailable);
        Assert.Contains("ScheduleAutosave(SettingsAutosaveRules.ServiceUnavailableRetryMs);", unavailable);
        Assert.Contains("return false;", unavailable);
        Assert.DoesNotContain("_busy = true", unavailable);

        var testWol = Between(form, "private async Task TestWolAsync()", "private async Task CancelScheduledActionAsync()");
        Assert.Contains("if (!await FlushPendingSaveAsync())", testWol);
        Assert.True(testWol.IndexOf("await FlushPendingSaveAsync()", StringComparison.Ordinal) < testWol.IndexOf("_busy = true", StringComparison.Ordinal));
        var find = Between(form, "private async Task WifiFindNowAsync()", "private async Task WifiRebindAsync()");
        Assert.Contains("if (!await FlushPendingSaveAsync() || _busy || _otaPolling)", find);
        Assert.True(find.IndexOf("await FlushPendingSaveAsync()", StringComparison.Ordinal) < find.IndexOf("_busy = true", StringComparison.Ordinal));
        var rebind = Between(form, "private async Task WifiRebindAsync()", "private void SetSaveState(string text, Color color)");
        Assert.Contains("if (!await FlushPendingSaveAsync() || _busy || _otaPolling)", rebind);
        Assert.True(rebind.IndexOf("await FlushPendingSaveAsync()", StringComparison.Ordinal) < rebind.IndexOf("_busy = true", StringComparison.Ordinal));
    }

    [Fact]
    public void TypingDuringTheCloseTimeFlush_IsStillTracked_AndSavedAgain()
    {
        var form = Form();
        var mark = Between(form, "private void MarkDirty(SettingsChangeKind kind = SettingsChangeKind.Immediate)", "private void WireAutosaveText(");
        Assert.DoesNotContain("_closingInProgress", mark); // the revision bump is not suppressed while the close flush runs
        Assert.Contains("_allowClose", mark);
        var schedule = Between(form, "private void ScheduleAutosave(int delayMs)", "private void ResumeAutosaveAfterServiceRecovery(bool wasServiceAvailable)");
        Assert.Contains("_closingInProgress", schedule); // no separate timer during the close-time flush
        var all = Between(form, "private async Task<bool> FlushAllPendingSavesAsync()", "private bool TryBuildConfig(");
        Assert.Contains("while (_autosave.Dirty)", all);
        var core = Between(form, "private async Task<bool> SaveConfigCoreAsync(AgentConfig cfg)", "private async Task<bool> FlushPendingSaveAsync()");
        Assert.Contains("outcome == SettingsSaveOutcome.Superseded", core); // revision changed during the request -> save again
        Assert.Contains("ScheduleAutosave(SettingsAutosaveRules.RetryDelayMs);", core);
    }
}
