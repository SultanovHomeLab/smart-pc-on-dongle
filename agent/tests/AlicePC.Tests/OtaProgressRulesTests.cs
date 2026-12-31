using AlicePC.Agent;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.7.3 (; user request 00:38–00:40): the OTA progress line (bar + caption) after the run.
/// A running OTA is always shown. A finished result (done/failed/aborted) stays visible with NO timeout while the user
/// is on the Update tab, and is dismissed for good when the user leaves the tab, minimizes the window or a new
/// check/update starts; a terminal status merely read back later (window reopened, tab revisited) must not bring the
/// bar back. The UI-level session flag is <c>_otaTerminalVisible</c> in SettingsForm; these tests pin the rule.
/// </summary>
public class OtaProgressRulesTests
{
    [Theory]
    [InlineData(true, false, true, false)]   // running: shown
    [InlineData(false, true, true, false)]   // this window is polling a run it started: shown
    [InlineData(true, true, false, false)]   // starting, no status yet: shown
    [InlineData(false, false, true, true)]   // terminal result of this Update-tab view: shown (no timeout involved)
    [InlineData(false, false, true, false)]  // terminal status read back later / after leaving the tab: NOT shown
    [InlineData(false, false, false, true)]  // no status at all
    [InlineData(false, false, false, false)] // idle
    public void ShowProgress_RunningAlways_FinishedOnlyInThisUpdateView(bool inProgress, bool polling, bool hasStatus, bool terminalVisible) =>
        Assert.Equal(inProgress || polling || (hasStatus && terminalVisible),
            OtaProgressRules.ShowProgress(inProgress, polling, hasStatus, terminalVisible));

    [Fact]
    public void FinishedResult_StaysWithoutTimeout_WhileTheUserIsOnTheUpdateTab()
    {
        // No timer in the rule: the same inputs at any later time still show the result (the form keeps the flag until
        // the tab is left / the window is minimized / a new check or update starts).
        Assert.True(OtaProgressRules.ShowProgress(inProgress: false, polling: false, hasStatus: true, terminalVisible: true));
    }

    [Fact]
    public void FinishedResult_AfterLeavingTheTab_IsNotShownAgain()
    {
        // Leaving the Update tab clears the session flag; the terminal status is still in the service, but reading it
        // back (wasActiveInThisView = false) does not reveal the bar again.
        Assert.False(OtaProgressRules.ShouldRevealTerminal(wasActiveInThisView: false, updateTabSelected: true, windowMinimized: false));
        Assert.False(OtaProgressRules.ShowProgress(inProgress: false, polling: false, hasStatus: true, terminalVisible: false));
    }

    [Fact]
    public void FinishedResult_RevealedOnlyWhenTheRunFinishedInTheCurrentUpdateView_NotMinimized()
    {
        Assert.True(OtaProgressRules.ShouldRevealTerminal(wasActiveInThisView: true, updateTabSelected: true, windowMinimized: false));
        // Finished while the user was on another tab: not revealed when they come back.
        Assert.False(OtaProgressRules.ShouldRevealTerminal(wasActiveInThisView: true, updateTabSelected: false, windowMinimized: false));
        // Finished with the window minimized: not revealed after restoring.
        Assert.False(OtaProgressRules.ShouldRevealTerminal(wasActiveInThisView: true, updateTabSelected: true, windowMinimized: true));
    }

    [Theory]
    [InlineData("done", true)]
    [InlineData("failed", true)]
    [InlineData("aborted", true)]
    [InlineData("idle", false)]
    [InlineData("starting", false)]
    [InlineData("begin", false)]
    [InlineData("transfer", false)]
    [InlineData("end", false)]
    [InlineData("rebooting", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsTerminalPhase_OnlyDoneFailedAborted(string? phase, bool expected) =>
        Assert.Equal(expected, OtaProgressRules.IsTerminalPhase(phase));

    [Fact]
    public void NewCheckOrUpdate_StartsANewSession()
    {
        // A new "Check for updates" / OTA start resets the flag: the old terminal status is not shown while checking;
        // a new run is shown because it is in progress, and its finish is revealed again by ShouldRevealTerminal.
        Assert.False(OtaProgressRules.ShowProgress(inProgress: false, polling: false, hasStatus: true, terminalVisible: false));
        Assert.True(OtaProgressRules.ShowProgress(inProgress: true, polling: false, hasStatus: true, terminalVisible: false));
        Assert.True(OtaProgressRules.ShouldRevealTerminal(wasActiveInThisView: true, updateTabSelected: true, windowMinimized: false));
    }
}
