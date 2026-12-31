using AlicePC.Agent;
using AlicePC.Update;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.7.8 (m3/m4 of the 0.7.7 review): pure rules for what the Update status line may claim after a firmware check,
/// and static wiring checks of the WinForms flow (the form itself is not instantiated in unit tests):
/// m3 — "Available: firmware X" only for an installable update (newer / same-version reinstall + OTA capability +
///      minVersion); no dongle / up-to-date / older feed / no OTA / minVersion not met are short notices (status line
///      + details dialog on a manual check); a newer firmware that cannot be installed is neither "available" nor
///      "the latest version is installed"; the background snapshot applies the same installability rule.
/// m4 — the first open of the window straight on the Update tab (LoadAsync) and an already-open window shown on the
///      Update tab without an index change (ShowTab) run the full CheckUpdatesAsync when a newer firmware is known and
///      no verified candidate is prepared yet.
/// </summary>
public class UpdateOfferRulesTests
{
    [Fact]
    public void Classify_ChecksVerdictThenOtaCapThenMinVersion()
    {
        Assert.Equal(UpdateOfferOutcome.Installable, UpdateOfferRules.Classify(OtaReinstallRules.CandidateVerdict.Newer, otaCap: true, minVersionOk: true));
        Assert.Equal(UpdateOfferOutcome.Installable, UpdateOfferRules.Classify(OtaReinstallRules.CandidateVerdict.SameVersionReinstall, otaCap: true, minVersionOk: true));

        // The verdict comes first: same-version (checkbox off) / older feed are not "no OTA".
        Assert.Equal(UpdateOfferOutcome.UpToDate, UpdateOfferRules.Classify(OtaReinstallRules.CandidateVerdict.SameVersionBlocked, otaCap: false, minVersionOk: false));
        Assert.Equal(UpdateOfferOutcome.OlderFeed, UpdateOfferRules.Classify(OtaReinstallRules.CandidateVerdict.OlderBlocked, otaCap: false, minVersionOk: false));

        // A newer firmware without OTA capability / below minVersion: not installable (this is what m3 was about).
        Assert.Equal(UpdateOfferOutcome.NoOtaCap, UpdateOfferRules.Classify(OtaReinstallRules.CandidateVerdict.Newer, otaCap: false, minVersionOk: true));
        Assert.Equal(UpdateOfferOutcome.NoOtaCap, UpdateOfferRules.Classify(OtaReinstallRules.CandidateVerdict.SameVersionReinstall, otaCap: false, minVersionOk: true));
        Assert.Equal(UpdateOfferOutcome.MinVersionNotMet, UpdateOfferRules.Classify(OtaReinstallRules.CandidateVerdict.Newer, otaCap: true, minVersionOk: false));
    }

    [Fact]
    public void Available_OnlyForInstallable_AndLatestOnlyForDefiniteNonInstallable()
    {
        // "Available: firmware X" — only an installable update.
        Assert.True(UpdateOfferRules.FirmwareAvailable(UpdateOfferOutcome.Installable));
        foreach (var outcome in new[] { UpdateOfferOutcome.UpToDate, UpdateOfferOutcome.OlderFeed, UpdateOfferOutcome.NoOtaCap, UpdateOfferOutcome.MinVersionNotMet })
        {
            Assert.False(UpdateOfferRules.FirmwareAvailable(outcome), $"{outcome} must not be shown as available");
        }

        // "The latest version is installed." — up to date / older feed (nothing newer to install) and an installable
        // update (where the availability summary takes over); NOT a newer firmware that cannot be installed.
        Assert.True(UpdateOfferRules.SummaryDefinite(UpdateOfferOutcome.Installable));
        Assert.True(UpdateOfferRules.SummaryDefinite(UpdateOfferOutcome.UpToDate));
        Assert.True(UpdateOfferRules.SummaryDefinite(UpdateOfferOutcome.OlderFeed));
        Assert.False(UpdateOfferRules.SummaryDefinite(UpdateOfferOutcome.NoOtaCap));
        Assert.False(UpdateOfferRules.SummaryDefinite(UpdateOfferOutcome.MinVersionNotMet));
    }

    [Fact]
    public void NoticeKeys_ForTheFiveNonInstallableOutcomes()
    {
        Assert.Null(UpdateOfferRules.NoticeKey(UpdateOfferOutcome.Installable));
        Assert.Equal("update.upToDate", UpdateOfferRules.NoticeKey(UpdateOfferOutcome.UpToDate));
        Assert.Equal("update.downgradeNotOffered", UpdateOfferRules.NoticeKey(UpdateOfferOutcome.OlderFeed));
        Assert.Equal("update.needOta", UpdateOfferRules.NoticeKey(UpdateOfferOutcome.NoOtaCap));
        Assert.Equal("update.minVersion", UpdateOfferRules.NoticeKey(UpdateOfferOutcome.MinVersionNotMet));
    }

    [Fact]
    public void DetailsDialog_OnAManualCheck_ForErrors_InstallableThings_AndNotices()
    {
        // Notice outcomes now have a dialog on a manual check (m3).
        Assert.True(UpdateOfferRules.ShouldShowDetailsDialog(userInitiated: true, error: false, somethingToInstall: false, notice: true));
        // Errors and things that can be installed keep their dialog on a manual check (0.7.7 behaviour).
        Assert.True(UpdateOfferRules.ShouldShowDetailsDialog(userInitiated: true, error: true, somethingToInstall: false, notice: false));
        Assert.True(UpdateOfferRules.ShouldShowDetailsDialog(userInitiated: true, error: false, somethingToInstall: true, notice: false));
        // A quiet all-up-to-date result with no notice and nothing to install has no dialog (the status line carries it).
        Assert.False(UpdateOfferRules.ShouldShowDetailsDialog(userInitiated: true, error: false, somethingToInstall: false, notice: false));
        // Automatic checks / background-triggered full checks never show the dialog.
        Assert.False(UpdateOfferRules.ShouldShowDetailsDialog(userInitiated: false, error: true, somethingToInstall: true, notice: true));
    }

    [Fact]
    public void SettingsForm_SetsFirmwareAvailability_OnlyForAnInstallableOffer_AndUsesShortNotices()
    {
        var form = ReadSource("agent", "src", "AlicePC.App", "Tray", "SettingsForm.cs");
        var start = form.IndexOf("private async Task CheckUpdatesAsync(bool userInitiated = false)", StringComparison.Ordinal);
        var finishStart = form.IndexOf("private void FinishUpdateCheck(", start, StringComparison.Ordinal);
        Assert.True(start > 0 && finishStart > start);
        var body = form[start..finishStart];

        // m3: minVersionOk -> UpdateOfferRules.Classify -> availability -> image download. No availability is set
        // before the otaCap/minVersion outcome is known (the 0.7.7 bug: _firmwareAvailable was set right after the
        // verdict, before the !otaCap / minVersion checks).
        var minVersion = body.IndexOf("var minVersionOk = reinstall ||", StringComparison.Ordinal);
        var classify = body.IndexOf("var offerOutcome = UpdateOfferRules.Classify(verdict, otaCap, minVersionOk);", StringComparison.Ordinal);
        var available = body.IndexOf("_firmwareAvailable = UpdateOfferRules.FirmwareAvailable(offerOutcome) ? manifest.Version : null;", StringComparison.Ordinal);
        var image = body.IndexOf("var appLocation = FirmwareUpdate.ResolveAppLocation(", StringComparison.Ordinal);
        Assert.True(minVersion > 0 && classify > minVersion && available > classify && image > available, "minVersionOk → Classify → availability → image download");
        var beforeClassify = body[..classify];
        Assert.DoesNotContain("_firmwareAvailable = manifest.Version", beforeClassify);
        Assert.DoesNotContain("_firmwareAvailable = verdict", beforeClassify);
        Assert.Contains("_firmwareCheckKnown = UpdateOfferRules.SummaryDefinite(offerOutcome);", body);

        // m3: every non-installable outcome goes through a short notice (status line) — no dongle, up to date, older
        // feed, no OTA, minVersion — and none of them sets the availability.
        Assert.Contains("var noDongleText = T(\"update.needDongle\");", body);
        Assert.Contains("_firmwareAvailable = null;\n                _firmwareCheckKnown = false;\n                FinishUpdateCheck(info, userInitiated, error: false, noticeText: noDongleText, noticeColor: UiTheme.Warn);", body);
        Assert.Contains("var noticeKey = UpdateOfferRules.NoticeKey(offerOutcome)!;", body);
        Assert.Contains("UpdateOfferOutcome.UpToDate => T(noticeKey, currentFw),", body);
        Assert.Contains("UpdateOfferOutcome.OlderFeed => T(noticeKey, manifest.Version, currentFw),", body);
        Assert.Contains("UpdateOfferOutcome.MinVersionNotMet => T(noticeKey, manifest.MinVersion, currentFw),", body);
        Assert.Contains("FinishUpdateCheck(info, userInitiated, error: false, noticeText: noticeText,", body);

        // FinishUpdateCheck: the notice goes to the status line; the dialog decision is the pure rule.
        var finish = form[finishStart..];
        var finishBody = finish[..finish.IndexOf("private void UpdateStatusLine()", StringComparison.Ordinal)];
        Assert.Contains("var notice = !error && !string.IsNullOrWhiteSpace(noticeText);", finishBody);
        Assert.Contains("_updateMessage = noticeText!.Trim();", finishBody);
        Assert.Contains("UpdateOfferRules.ShouldShowDetailsDialog(userInitiated, error, somethingToInstall, notice)", finishBody);
        // The old incomplete condition (error || somethingToInstall only) is gone.
        Assert.DoesNotContain("(error || somethingToInstall))\n", finishBody);

        // The background snapshot applies the same installability rule: a newer firmware without OTA / with minVersion
        // not met is not "available" and does not claim "the latest version is installed".
        var applyStart = form.IndexOf("public void ApplyUpdateAvailability(UpdateAvailability result)", StringComparison.Ordinal);
        var agentStart = form.IndexOf("private async Task UpdateAgentAsync()", applyStart, StringComparison.Ordinal);
        Assert.True(applyStart > 0 && agentStart > applyStart);
        var applyBody = form[applyStart..agentStart];
        Assert.Contains("_firmwareAvailable = fwInfo != null && otaCapForOffer && minVersionOkForOffer ? fwInfo.Version : null;", applyBody);
        Assert.Contains("_firmwareCheckKnown = fwInfo == null || (otaCapForOffer && minVersionOkForOffer);", applyBody);
        Assert.Contains("var minVersionOkForOffer = fwInfo == null || fwInfo.MinVersion.Length == 0 || FirmwareVersions.Compare(currentFwForOffer, fwInfo.MinVersion) >= 0;", applyBody);
        // The full check still runs when the background result offers a newer firmware (the tab shows the notice if it
        // cannot be installed).
        Assert.Contains("if (result.Firmware != null && _updateCandidate == null && _tabs != null && _tabs.SelectedTab == _pageUpdate &&", applyBody);
    }

    [Fact]
    public void SettingsForm_RunsTheFullCheck_WhenTheWindowOpensOrIsShownOnTheUpdateTab()
    {
        var form = ReadSource("agent", "src", "AlicePC.App", "Tray", "SettingsForm.cs");

        // m4: LoadAsync — the first open of the window straight on the Update tab. BuildUi selects the initial tab
        // before SelectedIndexChanged is subscribed, so the handler does not fire for that first selection; LoadAsync
        // (runs after BuildUi) must start the full check itself.
        var loadStart = form.IndexOf("private async Task LoadAsync()", StringComparison.Ordinal);
        var loadEnd = form.IndexOf("// ------------------------------------------------------------------ UI construction", loadStart, StringComparison.Ordinal);
        Assert.True(loadStart > 0 && loadEnd > loadStart);
        var load = form[loadStart..loadEnd];
        Assert.Contains("(_initialTab == SettingsTab.Update || _tabs.SelectedTab == _pageUpdate) && _firmwareAvailable != null", load);
        Assert.Contains("_updateCandidate == null && !_busy && !_otaPolling && _serviceAvailable && _configFromService", load);
        Assert.Contains("_ = CheckUpdatesAsync();", load);
        // The check is started after the built flag and the status load (inside the finally, after _built = true).
        Assert.True(load.IndexOf("_built = true;", StringComparison.Ordinal) < load.IndexOf("_ = CheckUpdatesAsync();", StringComparison.Ordinal));

        // m4: ShowTab — an already-open window shown on the Update tab when the index does not change (no
        // SelectedIndexChanged): the same full check is started from ShowTab.
        var showStart = form.IndexOf("public void ShowTab(SettingsTab tab)", StringComparison.Ordinal);
        var showEnd = form.IndexOf("private void ResetUpdateScroll()", showStart, StringComparison.Ordinal);
        Assert.True(showStart > 0 && showEnd > showStart);
        var show = form[showStart..showEnd];
        Assert.Contains("if (tab == SettingsTab.Update)", show);
        Assert.Contains("_firmwareAvailable != null && _updateCandidate == null && !_busy && !_otaPolling && _serviceAvailable && _configFromService", show);
        Assert.Contains("_ = CheckUpdatesAsync();", show);

        // The tab-switch handler and ApplyUpdateAvailability still trigger the full check too.
        var handlerStart = form.IndexOf("if (_tabs.SelectedTab == _pageUpdate)\n", StringComparison.Ordinal);
        Assert.True(handlerStart > 0);
        var handler = form[handlerStart..];
        var handlerEnd = handler.IndexOf("UpdateStatusUi();", StringComparison.Ordinal);
        Assert.True(handlerEnd > 0);
        Assert.Contains("_ = CheckUpdatesAsync();", handler[..handlerEnd]);
        var applyStart = form.IndexOf("public void ApplyUpdateAvailability(UpdateAvailability result)", StringComparison.Ordinal);
        Assert.True(applyStart > 0);
        Assert.Contains("_ = CheckUpdatesAsync();", form[applyStart..(applyStart + 4000)]);
    }

    /// <summary>Reads a repository source file (searched upward from the test binary, like the other static tests).</summary>
    private static string ReadSource(params string[] relativeParts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(relativeParts).ToArray());
            if (File.Exists(candidate))
            {
                // Normalised line endings: the source files may be CRLF on Windows and the checks below use "\n".
                return File.ReadAllText(candidate).Replace("\r\n", "\n").Replace("\r", "\n");
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Source file not found: {string.Join("/", relativeParts)} (searched up from {AppContext.BaseDirectory})");
    }
}
