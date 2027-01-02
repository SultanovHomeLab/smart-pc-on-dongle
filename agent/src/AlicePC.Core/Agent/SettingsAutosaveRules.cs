namespace AlicePC.Agent;

/// <summary>v0.7.16: how a changed Settings field is debounced. Switches / lists / numbers are sent after a
/// short pause so a quick series of clicks gives one request; text fields wait for a typing pause and also commit
/// immediately when the field is left or Enter is pressed.</summary>
public enum SettingsChangeKind
{
    Immediate = 0,
    Text = 1,
}

/// <summary>v0.7.16: what the close handler should do when the window is being closed (X / Alt+F4).</summary>
public enum SettingsCloseDecision
{
    /// <summary>No pending edits: close.</summary>
    Close = 0,

    /// <summary>Pending valid edits and saving is possible: wait for an in-flight save, save the rest, then close.</summary>
    FlushThenClose = 1,

    /// <summary>Saving is not possible right now (invalid input, service unavailable, another action is running):
    /// ask "Stay" (default) / "Close without saving".</summary>
    AskUnsaved = 2,
}

/// <summary>v0.7.16: the result of one autosave request.</summary>
public enum SettingsSaveOutcome
{
    /// <summary>The request failed (service error / exception): the edits stay pending and the error is shown.</summary>
    Failed = 0,

    /// <summary>The request succeeded and the form did not change while it was in flight: no pending edits.</summary>
    Saved = 1,

    /// <summary>The request succeeded but the user changed something while it was in flight: the newest state is still
    /// pending and must be saved again (latest wins).</summary>
    Superseded = 2,
}

/// <summary>
/// v0.7.16 (; user request 02.01.2027): the Settings tab saves automatically — there is no "Save" button and
/// no shared footer. These rules keep the debounce / close behaviour testable without WinForms:
/// <list type="bullet">
/// <item>a field change arms the timer with the delay for its kind (450 ms for switches/lists/numbers, 850 ms for text
/// fields); a newer change replaces the timer, so a burst of changes is coalesced into one request;</item>
/// <item>the request is sent only for a valid state; an invalid value is reported in the status line, nothing is sent
/// and the pending edits remain so that fixing the value saves automatically;</item>
/// <item>closing with pending edits saves first when possible; otherwise the Stay / Close-without-saving dialog is
/// shown (never a Save button).</item>
/// </list>
/// </summary>
public static class SettingsAutosaveRules
{
    /// <summary>Debounce for switches, lists and numbers: a short pause so a series of quick changes gives one request.</summary>
    public const int ImmediateDelayMs = 450;

    /// <summary>Debounce for text fields: wait until the user stops typing (Leave / Enter commits immediately).</summary>
    public const int TextDelayMs = 850;

    /// <summary>Delay before re-saving when a change arrived while the previous request was in flight.</summary>
    public const int RetryDelayMs = 50;

    /// <summary>Retry delay while another UI action is busy (a CONFIG request is not sent concurrently with it).</summary>
    public const int BusyRetryMs = 250;

    /// <summary>v0.7.16 (review m1): the autosave retries after a failed SetConfig request (service error or
    /// exception) with a growing delay — 1 s, 2 s, then 5 s for every further consecutive failure (cap). The counter
    /// resets on a successful save, on a new change (revision) and when the service comes back.</summary>
    public const int FailureBackoffFirstMs = 1000;
    public const int FailureBackoffSecondMs = 2000;
    public const int FailureBackoffMaxMs = 5000;

    /// <summary>v0.7.16 (review m1): repeat delay while the service/config is reported unavailable. This is
    /// a cheap local check — nothing is sent; when the service comes back the save happens automatically (also
    /// promptly via RefreshStatusAsync, RecoveredRetryMs).</summary>
    public const int ServiceUnavailableRetryMs = 2000;

    /// <summary>v0.7.16 (review m1): delay when RefreshStatusAsync sees the service available again while
    /// the autosave was waiting for it — save promptly and with a fresh backoff.</summary>
    public const int RecoveredRetryMs = 100;

    public static int DebounceMs(SettingsChangeKind kind) =>
        kind == SettingsChangeKind.Text ? TextDelayMs : ImmediateDelayMs;

    /// <summary>v0.7.16 (review m1): the retry delay after the <paramref name="failedAttempts"/>-th
    /// consecutive failed SetConfig request (1-based): 1 s, 2 s, then 5 s (cap). Never retried for invalid input —
    /// TryBuildConfig reports the validation error and the autosave waits for the value to be fixed.</summary>
    public static int DelayAfterFailure(int failedAttempts) =>
        failedAttempts <= 1 ? FailureBackoffFirstMs
        : failedAttempts == 2 ? FailureBackoffSecondMs
        : FailureBackoffMaxMs;

    /// <summary>
    /// v0.7.16: the close-handler decision. Without pending edits the window closes; with pending edits the
    /// close handler first waits for an in-flight save and saves the latest state when the service is available and no
    /// other action is running; otherwise it asks "Stay" (default) / "Close without saving".
    /// </summary>
    public static SettingsCloseDecision CloseDecision(bool dirty, bool busy, bool serviceAvailable, bool configFromService)
    {
        if (!dirty)
        {
            return SettingsCloseDecision.Close;
        }

        if (!busy && serviceAvailable && configFromService)
        {
            return SettingsCloseDecision.FlushThenClose;
        }

        return SettingsCloseDecision.AskUnsaved;
    }
}

/// <summary>
/// v0.7.16: the pure state of the Settings autosave: the form revision (bumped by every user change), the
/// pending ("dirty") flag and the in-flight request. The form calls <see cref="OnChanged"/> from MarkDirty,
/// <see cref="TryBeginSave"/> before a SetConfig request and <see cref="CompleteSave"/> when it finishes; the outcome
/// decides whether the edits are clean, must be saved again (a newer change arrived meanwhile) or stay pending after
/// a failure. The revision check is what guarantees that the last change is never lost.
/// </summary>
public sealed class SettingsAutosaveState
{
    /// <summary>Every user change bumps the revision; a save request remembers the revision it was built from.</summary>
    public long Revision { get; private set; }

    /// <summary>There are edits not yet acknowledged by a successful save.</summary>
    public bool Dirty { get; private set; }

    /// <summary>A save request is in flight (between TryBeginSave and CompleteSave).</summary>
    public bool Saving { get; private set; }

    /// <summary>The form revision the in-flight request was built from (null when no request is in flight).</summary>
    public long? InFlightRevision { get; private set; }

    /// <summary>v0.7.16 (review m1): consecutive failed save requests (Failed); reset by a successful save, a
    /// new change (revision) and ResetBackoff() (service recovered). Drives SettingsAutosaveRules.DelayAfterFailure.</summary>
    public int FailedAttempts { get; private set; }

    /// <summary>A user change: bumps the revision, marks the state dirty and returns the debounce delay for the field
    /// kind (a later change replaces the timer — coalescing; a change during a request makes it superseded).</summary>
    public int OnChanged(SettingsChangeKind kind)
    {
        Revision++;
        Dirty = true;
        FailedAttempts = 0;
        return SettingsAutosaveRules.DebounceMs(kind);
    }

    /// <summary>Starts a save request for the current revision. Returns the revision to pass to CompleteSave, or null
    /// when there is nothing to save or a request is already in flight.</summary>
    public long? TryBeginSave()
    {
        if (Saving || !Dirty)
        {
            return null;
        }

        Saving = true;
        InFlightRevision = Revision;
        return Revision;
    }

    /// <summary>
    /// Finishes the request begun for <paramref name="revision"/>. On success the edits are clean only when the form
    /// revision did not change since the request started; otherwise the newest edits stay pending (Superseded) and the
    /// form saves again. A failed request always leaves the edits pending.
    /// </summary>
    public SettingsSaveOutcome CompleteSave(long revision, bool success)
    {
        Saving = false;
        InFlightRevision = null;
        if (!success)
        {
            FailedAttempts++;
            return SettingsSaveOutcome.Failed;
        }

        FailedAttempts = 0;
        if (Revision == revision)
        {
            Dirty = false;
            return SettingsSaveOutcome.Saved;
        }

        return SettingsSaveOutcome.Superseded;
    }

    /// <summary>The user chose "Close without saving": stop tracking the pending edits (the timer is cancelled by the
    /// close handler and nothing more is sent).</summary>
    public void Discard()
    {
        Dirty = false;
    }

    /// <summary>v0.7.16 (review m1): the service came back (RefreshStatusAsync) — retry promptly with a fresh
    /// backoff instead of waiting for the slow service retry timer or the next edit.</summary>
    public void ResetBackoff()
    {
        FailedAttempts = 0;
    }
}
