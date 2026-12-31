using AlicePC.Localization;
using AlicePC.Update;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.7.9: "Update agent from file…" — pure rules (match / mismatch / no feed; the version from the Setup
/// name) and static wiring checks of the WinForms flow (the form is not instantiated in unit tests): the download
/// progress line, the file button state and the order mismatch → confirm → TryLaunch. Also the m2 fix of the manual
/// check dialog: "Available: firmware X" and the release notes are added to the details only for an installable offer.
/// </summary>
public class AgentUpdateFileRulesTests
{
    private const string ShaA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string ShaB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static AgentUpdateInfo Info(long size = 62_830_959, string sha = ShaA) => new()
    {
        Version = "0.7.9",
        SetupUrl = "https://sourcecraft.dev/api/attachments/42",
        SetupSize = size,
        SetupSha256 = sha,
    };

    [Fact]
    public void Classify_MatchesOnlyTheSameSizeAndSha_WithAKnownFeedEntry()
    {
        var info = Info();
        Assert.Equal(AgentFileVerdict.VerifiedMatch, AgentUpdateFileRules.Classify(info, info.SetupSize, ShaA));
        Assert.Equal(AgentFileVerdict.VerifiedMatch, AgentUpdateFileRules.Classify(info, info.SetupSize, ShaA.ToUpperInvariant()));

        // A known feed entry with a different size or SHA-256 → Mismatch (the launch must be refused).
        Assert.Equal(AgentFileVerdict.Mismatch, AgentUpdateFileRules.Classify(info, info.SetupSize - 1, ShaA));
        Assert.Equal(AgentFileVerdict.Mismatch, AgentUpdateFileRules.Classify(info, info.SetupSize + 1, ShaA));
        Assert.Equal(AgentFileVerdict.Mismatch, AgentUpdateFileRules.Classify(info, info.SetupSize, ShaB));
        Assert.Equal(AgentFileVerdict.Mismatch, AgentUpdateFileRules.Classify(info, info.SetupSize, "not-a-sha"));

        // No feed entry (offline / parse error), no usable SHA in the feed, or no file hash → Unverified (warning).
        Assert.Equal(AgentFileVerdict.Unverified, AgentUpdateFileRules.Classify(null, info.SetupSize, ShaA));
        Assert.Equal(AgentFileVerdict.Unverified, AgentUpdateFileRules.Classify(Info(sha: string.Empty), info.SetupSize, ShaA));
        Assert.Equal(AgentFileVerdict.Unverified, AgentUpdateFileRules.Classify(Info(sha: "abc"), info.SetupSize, ShaA));
        Assert.Equal(AgentFileVerdict.Unverified, AgentUpdateFileRules.Classify(info, info.SetupSize, null));
        Assert.Equal(AgentFileVerdict.Unverified, AgentUpdateFileRules.Classify(info, info.SetupSize, string.Empty));
    }

    [Fact]
    public void VersionFromFileName_ReadsOnlyTheSetupName()
    {
        Assert.Equal("0.7.10", AgentUpdateFileRules.VersionFromFileName("SmartPC-Setup-0.7.10.exe"));
        Assert.Equal("0.7.10", AgentUpdateFileRules.VersionFromFileName(@"C:\Users\Example\Downloads\SmartPC-Setup-0.7.10.exe"));
        Assert.Equal("0.7.10", AgentUpdateFileRules.VersionFromFileName(@"C:\Temp\smartpc-setup-0.7.10.EXE")); // case-insensitive
        Assert.Equal("0.7.10-rc.1", AgentUpdateFileRules.VersionFromFileName("SmartPC-Setup-0.7.10-rc.1.exe"));

        Assert.Null(AgentUpdateFileRules.VersionFromFileName("SmartPC.exe"));
        Assert.Null(AgentUpdateFileRules.VersionFromFileName("SmartPC-Setup-bad.exe"));
        Assert.Null(AgentUpdateFileRules.VersionFromFileName("SmartPC-Setup-0.7.10.exe.bak"));
        Assert.Null(AgentUpdateFileRules.VersionFromFileName("SmartPC-Setup-0.7.exe"));
        Assert.Null(AgentUpdateFileRules.VersionFromFileName("other-0.7.10.exe"));
        Assert.Null(AgentUpdateFileRules.VersionFromFileName(null));
        Assert.Null(AgentUpdateFileRules.VersionFromFileName(string.Empty));
    }

    [Fact]
    public void FileButtonRules_NeedAReadyServiceAndNoBusyWork_ButNoKnownFeedUpdate()
    {
        // Enabled with a ready service and nothing running — independent of the feed (an offline file is allowed).
        Assert.True(AgentUpdateRules.FileButtonEnabled(true, false, false, false, false));
        Assert.True(AgentUpdateRules.CanStartFile(true, true, false, false, false, false));

        // Service not ready / not built → disabled.
        Assert.False(AgentUpdateRules.FileButtonEnabled(false, false, false, false, false));
        Assert.False(AgentUpdateRules.CanStartFile(false, true, false, false, false, false));

        // Any busy work disables it: UI operation, OTA polling, a running OTA, a PC action / another agent update.
        Assert.False(AgentUpdateRules.FileButtonEnabled(true, true, false, false, false));
        Assert.False(AgentUpdateRules.FileButtonEnabled(true, false, true, false, false));
        Assert.False(AgentUpdateRules.FileButtonEnabled(true, false, false, true, false));
        Assert.False(AgentUpdateRules.FileButtonEnabled(true, false, false, false, true));
        Assert.False(AgentUpdateRules.CanStartFile(true, true, true, false, false, false));
        Assert.False(AgentUpdateRules.CanStartFile(true, true, false, true, false, false));
        Assert.False(AgentUpdateRules.CanStartFile(true, true, false, false, true, false));
        Assert.False(AgentUpdateRules.CanStartFile(true, true, false, false, false, true));

        // The new rule is not the old "Update agent" one: no hasUpdate flag.
        Assert.True(AgentUpdateRules.FileButtonEnabled(true, false, false, false, false));
        Assert.False(AgentUpdateRules.ButtonEnabled(true, false, false, false, false, hasUpdate: false));
    }

    [Fact]
    public void SettingsForm_ShowsTheAgentFileButton_RemembersTheFeedEntry_AndShowsDownloadProgress()
    {
        var form = ReadSource("agent", "src", "AlicePC.App", "Tray", "SettingsForm.cs");

        // The button exists, sits next to "Update agent", and is gated by AgentUpdateRules.FileButtonEnabled.
        Assert.Contains("private Button _btnUpdateAgentFile = null!;", form);
        Assert.Contains("_btnUpdateAgentFile = CreateButton(T(\"update.agentFile\"), primary: false);", form);
        Assert.Contains("_btnUpdateAgentFile.Click += async (_, _) => await UpdateAgentFromFileAsync();", form);
        Assert.Contains("SetEnabled(_btnUpdateAgentFile,", form);
        Assert.Contains("AgentUpdateRules.FileButtonEnabled(serviceReady, _busy, _otaPolling, otaRunning, agentBusy),", form);
        Assert.Contains("AgentUpdateRules.FileButtonEnabled(serviceReady, false, false, otaRunning, agentBusy));", form);

        // The latest feed entry (even when not newer) is remembered from the initial snapshot, the check and the
        // background result — the file check must not depend on a newer version being available.
        Assert.Contains("_agentFeedInfo = initialAvailability.AgentLatest ?? initialAvailability.Agent;", form);
        Assert.Contains("_agentFeedInfo = agentCheck.Latest;", form);
        Assert.Contains("_agentFeedInfo = result.AgentLatest ?? result.Agent;", form);

        // Download progress: a Progress<(Done, Total)> callback → the status line "Downloading: NN% (X / Y)", at most
        // ~5 refreshes per second (200 ms) with the final value always shown; the OTA bar/caption are not touched.
        Assert.Contains("_lastAgentProgressUtc = DateTime.MinValue;", form);
        Assert.Contains("var progress = new Progress<(long Done, long Total)>(OnAgentDownloadProgress);", form);
        Assert.Contains("AgentUpdateInstaller.DownloadVerifiedSetupAsync(info, _log, progress: progress)", form);
        var progressStart = form.IndexOf("private void OnAgentDownloadProgress((long Done, long Total) p)", StringComparison.Ordinal);
        Assert.True(progressStart > 0);
        var progressBody = form[progressStart..form.IndexOf("private async Task UpdateAgentFromFileAsync()", progressStart, StringComparison.Ordinal)];
        Assert.Contains("T(\"update.agentDownloadProgress\", percent, SetupDownloader.FormatMegabytes(done, _lang), SetupDownloader.FormatMegabytes(p.Total, _lang))", progressBody);
        Assert.Contains("SetUpdateMessage(", progressBody);
        Assert.Contains("TotalMilliseconds < 200", progressBody);
        Assert.Contains("var final = done >= p.Total;", progressBody);
        Assert.DoesNotContain("_barUpdate", progressBody);
        Assert.DoesNotContain("_lblUpdateProgress", progressBody);
        Assert.DoesNotContain("DialogForm", progressBody);
    }

    [Fact]
    public void SettingsForm_UpdateAgentFromFile_VerifiesThenRefusesMismatch_OrConfirms_AndOnlyThenLaunches()
    {
        var form = ReadSource("agent", "src", "AlicePC.App", "Tray", "SettingsForm.cs");
        var start = form.IndexOf("private async Task UpdateAgentFromFileAsync()", StringComparison.Ordinal);
        Assert.True(start > 0);
        var body = form[start..form.IndexOf("private static string AgentUpdateErrorKey(string? code)", start, StringComparison.Ordinal)];

        // Guards: the same service/busy rule as "Update agent" (no OTA / PC action / other operation), no feed needed.
        Assert.Contains("AgentUpdateRules.CanStartFile(_built, _serviceAvailable && _configFromService, _busy, _otaPolling, _otaStatus?.InProgress == true, agentBusy)", body);
        Assert.Contains("T(\"update.agentBusy\")", body);

        // The file picker + hashing + classification against the remembered feed entry.
        Assert.Contains("Title = T(\"update.agentFileDialogTitle\"),", body);
        Assert.Contains("Filter = T(\"update.agentFileDialogFilter\"),", body);
        Assert.Contains("var fileSize = new FileInfo(path).Length;", body);
        Assert.Contains("var fileSha = await Task.Run(() => AgentUpdateInstaller.Sha256FileHex(path));", body);
        Assert.Contains("var verdict = AgentUpdateFileRules.Classify(_agentFeedInfo, fileSize, fileSha);", body);
        Assert.Contains("AGENT_UPDATE file picked verdict=", body);

        // Mismatch with a known feed → the message + dialog, and NO launch path is reached (the branch returns).
        var mismatch = body.IndexOf("if (verdict == AgentFileVerdict.Mismatch)", StringComparison.Ordinal);
        var confirm = body.IndexOf("T(\"update.agentFileConfirm\", _agentFeedInfo!.Version, fileSize)", StringComparison.Ordinal);
        var unverified = body.IndexOf("T(\"update.agentFileUnverified\", Path.GetFileName(path), fileSize, AgentUpdateFileRules.VersionFromFileName(path) ?? \"?\")", StringComparison.Ordinal);
        var ask = body.IndexOf("DialogForm.Ask(this, T(\"dialog.title\"), confirmText", StringComparison.Ordinal);
        var launch = body.IndexOf("AgentUpdateInstaller.TryLaunch(path, out var launchError)", StringComparison.Ordinal);
        Assert.True(mismatch > 0 && mismatch < confirm && confirm < ask && ask < launch, "classify → mismatch branch → confirmation → launch");
        Assert.True(unverified > mismatch && unverified < ask);
        Assert.Contains("T(\"update.agentFileMismatch\", _agentFeedInfo!.Version, _agentFeedInfo.SetupSize)", body);
        var mismatchToConfirm = body[mismatch..confirm];
        Assert.Contains("return;", mismatchToConfirm); // the mismatch branch returns before the confirmation/launch

        // Offline: the warning text about unverified integrity + the launch only after the same confirmation.
        Assert.Contains("verdict == AgentFileVerdict.VerifiedMatch", body);

        // The launch is the existing TryLaunch (silent install, UAC/runas) — and the file path is not downloaded again.
        Assert.Contains("SetUpdateMessage(T(\"update.agentLaunched\"), UiTheme.Good);", body);
        Assert.Contains("AGENT_UPDATE installer launched version=", body);
        Assert.Contains("file=1 verified=", body);
        Assert.DoesNotContain("DownloadVerifiedSetupAsync", body);
        Assert.DoesNotContain("SetupDownloader.DownloadAsync", body);
    }

    [Fact]
    public void SettingsForm_ManualCheckDetails_AddAvailabilityAndNotesOnlyForAnInstallableOffer()
    {
        // v0.7.9 (; m2 of the 0.7.8 review): "Available: firmware X" + release notes are added to the details
        // AFTER the classification and only on the installable path. The non-installable outcomes (no dongle / up to
        // date / older feed / no OTA / minVersion) produce a notice only — no "Available…" next to "up to date".
        var form = ReadSource("agent", "src", "AlicePC.App", "Tray", "SettingsForm.cs");
        var start = form.IndexOf("private async Task CheckUpdatesAsync(bool userInitiated = false)", StringComparison.Ordinal);
        var end = form.IndexOf("private void FinishUpdateCheck(", start, StringComparison.Ordinal);
        Assert.True(start > 0 && end > start);
        var body = form[start..end];

        var classify = body.IndexOf("var offerOutcome = UpdateOfferRules.Classify(verdict, otaCap, minVersionOk);", StringComparison.Ordinal);
        var notInstallable = body.IndexOf("if (offerOutcome != UpdateOfferOutcome.Installable)", StringComparison.Ordinal);
        var found = body.IndexOf("info.Append(T(\"update.found\", manifest.Version, manifest.AppSize, manifest.AppSha256));", StringComparison.Ordinal);
        var notes = body.IndexOf("info.Append('\\n').Append(T(\"update.notes\", humanNotes));", StringComparison.Ordinal);
        var reinstall = body.IndexOf("info.Append(T(\"update.reinstallFound\", manifest.Version));", StringComparison.Ordinal);
        var appLocation = body.IndexOf("var appLocation = FirmwareUpdate.ResolveAppLocation(", StringComparison.Ordinal);
        Assert.True(classify > 0 && notInstallable > classify, "the offer is classified before the notice branch");
        Assert.True(found > notInstallable, "update.found must come after the non-installable notice branch");
        Assert.True(notes > found && reinstall > notes && appLocation > reinstall, "details: found → notes → reinstall → image");

        // No "update.found" / "update.notes" anywhere before the classification: the notice branches get info text
        // that does not claim an available update.
        var beforeClassify = body[..classify];
        Assert.DoesNotContain("update.found", beforeClassify);
        Assert.DoesNotContain("update.notes", beforeClassify);
        var noticeBranch = body[notInstallable..found];
        Assert.Contains("FinishUpdateCheck(info, userInitiated, error: false, noticeText: noticeText,", noticeBranch);
        Assert.Contains("return;", noticeBranch);
        Assert.DoesNotContain("update.found", noticeBranch);
        Assert.DoesNotContain("update.notes", noticeBranch);
        Assert.DoesNotContain("update.reinstallFound", noticeBranch);

        // The installable path keeps the details before the image is resolved/downloaded.
        var installable = body[found..appLocation];
        Assert.Contains("info.Append(T(\"update.found\", manifest.Version, manifest.AppSize, manifest.AppSha256));", installable);
        Assert.Contains("info.Append('\\n').Append(T(\"update.notes\", humanNotes));", installable);
    }

    [Fact]
    public void SettingsForm_UpdateCheckMessages_PassTheInstalledAgentVersion_AndKeepTheAgentLineBeforeTheFirmwareLine()
    {
        // v0.7.11: the agent line now shows the available version and the installed one
        // ("Агент: доступно обновление 0.7.11 (установлена 0.7.10). …") — the call passes currentAgent as the 2nd
        // argument; the firmware line with its "Прошивка донгла: …" label stays AFTER the agent line in the manual-check
        // details. Only texts + this one argument changed: the classification, the m2 order and the status line are the same.
        var form = ReadSource("agent", "src", "AlicePC.App", "Tray", "SettingsForm.cs");
        Assert.Contains("info.Append(T(\"update.agentAvailable\", agentCheck.Agent.Version, currentAgent));", form);
        Assert.Contains("info.Append(T(\"update.agentUpToDate\", currentAgent));", form);
        Assert.Contains("info.Append(T(\"update.agentCheckFailed\"));", form);
        var agentLine = form.IndexOf("info.Append(T(\"update.agentAvailable\", agentCheck.Agent.Version, currentAgent));", StringComparison.Ordinal);
        var firmwareNotice = form.IndexOf("var noticeKey = UpdateOfferRules.NoticeKey(offerOutcome)!;", StringComparison.Ordinal);
        Assert.True(agentLine > 0 && firmwareNotice > agentLine, "the agent lines come before the firmware line in the details");

        // The firmware lines all come from the labelled L10n keys (the texts are checked in LocalizationTests.V081).
        Assert.Contains("UpdateOfferOutcome.UpToDate => T(noticeKey, currentFw),", form);
        Assert.Contains("info.Append(T(\"update.found\", manifest.Version, manifest.AppSize, manifest.AppSha256));", form);
        Assert.Contains("info.Append(T(reinstall ? \"update.readyReinstall\" : \"update.ready\", manifest.Version));", form);
        Assert.Contains("T(\"update.availableFirmware\", _firmwareAvailable)", form);
        Assert.Contains("_lblUpdateAvailable.Text = T(\"update.available\", string.Join(\" · \", parts));", form);
        Assert.Contains("_lblUpdateAvailable.Text = T(\"update.allUpToDate\");", form);
        Assert.Contains("info.Append(T(\"update.reinstallFound\", manifest.Version));", form);
        Assert.Contains("info.Append('\\n').Append(T(\"update.notes\", humanNotes));", form);
    }

    [Fact]
    public void BoardWizard_IsOneButton_AndTheModeIsChosenInsideTheWizard()
    {
        // v0.7.9 (UX): the Update tab had two buttons ("Flash a new board…" / "Restore my board…") that opened
        // the same wizard (FlashBoardForm) with the same image/segments and the same preserved NVS/otadata; the only
        // difference was the preselected "Mode" radio. Now there is ONE button "Flash or restore the board…"; it opens
        // the wizard in the NewBoard mode and both mode radio buttons stay available inside the wizard.
        var form = ReadSource("agent", "src", "AlicePC.App", "Tray", "SettingsForm.cs");
        Assert.Contains("private Button _btnFlash = null!;", form);
        Assert.Contains("_btnFlash = CreateButton(T(\"flash.btn\"), primary: false);", form);
        Assert.Contains("_btnFlash.Click += (_, _) => OpenFlashWizard(FlashMode.NewBoard);", form);
        Assert.Contains("SetEnabled(_btnFlash, !_busy && !_otaPolling && !otaRunning && flashPcOk, !otaRunning && flashPcOk);", form);
        Assert.DoesNotContain("_btnFlashNew", form);
        Assert.DoesNotContain("_btnFlashRecovery", form);
        Assert.DoesNotContain("OpenFlashWizard(FlashMode.Recovery)", form);
        Assert.Equal(1, CountOf(form, "OpenFlashWizard(FlashMode.")); // exactly one entry point into the wizard

        // The wizard: both mode radio buttons exist, both react to a change, and the choice decides the mode.
        var wizard = ReadSource("agent", "src", "AlicePC.App", "Tray", "FlashBoardForm.cs");
        Assert.Contains("_rbNew = new RadioButton { Text = T(\"flash.modeNew\"),", wizard);
        Assert.Contains("_rbRecovery = new RadioButton { Text = T(\"flash.modeRecovery\"),", wizard);
        Assert.Contains("_rbNew.CheckedChanged += (_, _) => OnModeChanged();", wizard);
        Assert.Contains("_rbRecovery.CheckedChanged += (_, _) => OnModeChanged();", wizard);
        Assert.Contains("_mode = _rbRecovery.Checked ? FlashMode.Recovery : FlashMode.NewBoard;", wizard);
        Assert.DoesNotContain("_rbRecovery.Enabled = false", wizard);
        Assert.DoesNotContain("_rbRecovery.Visible = false", wizard);

        // Localisation: one button label; the old button keys are gone; the section wording matches the single button.
        Assert.Contains("Прошить или восстановить плату", L10n.Get("ru", "flash.btn"));
        Assert.Contains("Flash or restore the board", L10n.Get("en", "flash.btn"));
        Assert.False(L10n.HasKey("ru", "flash.btnNew"));
        Assert.False(L10n.HasKey("en", "flash.btnRecovery"));
        Assert.Contains("Прошить или восстановить плату", L10n.Get("ru", "flash.section"));
        Assert.Contains("Flash or restore the board", L10n.Get("en", "flash.section"));
        Assert.Contains("В мастере выберите режим", L10n.Get("ru", "flash.sectionHint"));
        Assert.Contains("In the wizard choose the mode", L10n.Get("en", "flash.sectionHint"));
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
                // Normalised line endings: the source files may be CRLF on Windows and the checks above use "\n".
                return File.ReadAllText(candidate).Replace("\r\n", "\n").Replace("\r", "\n");
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Source file not found: {string.Join('/', relativeParts)} (searched up from {AppContext.BaseDirectory})");
    }
}
