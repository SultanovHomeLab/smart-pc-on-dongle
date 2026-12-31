namespace AlicePC.Agent;

/// <summary>
/// v0.7.3 (; user request 00:38–00:40): when is the OTA progress line (bar + caption) shown?
/// <para>
/// 0.7.2 kept the final state of an OTA on the Update tab forever ("100 % / Done: firmware updated…" stayed after the
/// run, also when the window/tab was visited again). The user asked to remove that: the finished result is shown
/// (100 % / error, caption "Done: …" / error) <b>while the user stays on the Update tab</b> — with no timeout — and
/// disappears as soon as the user leaves the tab, minimizes the window or closes/opens the window again. Coming back
/// to the Update tab does not bring the old terminal state back (it is merely read from the service status, it did
/// not finish in this view). A new "Check for updates" / OTA start resets everything; an OTA that is really running
/// (<c>InProgress</c>) is always shown, as before.
/// </para>
/// <para>
/// The caller (SettingsForm) keeps a per-view flag <c>terminalVisible</c>: it is set only when a run that was active
/// in this view (polling, or the previous status was in progress) reaches done/failed/aborted while the Update tab is
/// selected and the window is not minimized, and it is cleared when the user leaves the tab, minimizes the window, or
/// starts a new check/update. The rule itself has no timer: the result stays as long as the user looks at it.
/// </para>
/// </summary>
public static class OtaProgressRules
{
    /// <summary>Terminal phases of an OTA run: the result is final and the run is no longer in progress.</summary>
    public static bool IsTerminalPhase(string? phase) => phase is "done" or "failed" or "aborted";

    /// <summary>
    /// Should the progress bar/caption be shown?
    /// <paramref name="inProgress"/> — the OTA status says a run is running; <paramref name="polling"/> — this window
    /// is polling a run it started; <paramref name="hasStatus"/> — there is an OTA status at all;
    /// <paramref name="terminalVisible"/> — a terminal result of this Update-tab view is still allowed to be shown
    /// (see <see cref="ShouldRevealTerminal"/>; cleared on leaving the tab / minimizing / reopening the window and on
    /// a new check or OTA start). There is deliberately no time limit: the result stays while the user is on the tab.
    /// </summary>
    public static bool ShowProgress(bool inProgress, bool polling, bool hasStatus, bool terminalVisible) =>
        inProgress || polling || (hasStatus && terminalVisible);

    /// <summary>
    /// May a terminal result become visible now? Only if the run was active in this view (started here / polled here,
    /// or the previous status was in progress — not a terminal status merely read back later), the Update tab is the
    /// current tab and the window is not minimized. A result that finishes while the user is on another tab or with the
    /// window minimized is not revealed when the user comes back.
    /// </summary>
    public static bool ShouldRevealTerminal(bool wasActiveInThisView, bool updateTabSelected, bool windowMinimized) =>
        wasActiveInThisView && updateTabSelected && !windowMinimized;
}
