namespace AlicePC.Agent;

/// <summary>
/// v0.7.2: which controls stay enabled while a UI action is running.
/// <para>
/// Disabling the control that has keyboard focus makes WinForms move focus to the next enabled control in the tab
/// order. On the Settings tab that was "Open logs"/"Open configuration" at the bottom of the AutoScroll page, so the
/// page jumped to the bottom when the user clicked "Test WOL" or "Find now": the clicked button was disabled by
/// <c>UpdateEnabledState</c> because <c>_busy = true</c>. The clicked button's handler has already started and guards
/// re-entry with the busy flag, so the focused control may stay enabled while the action runs — but only if it would
/// be enabled when nothing is busy. Every invariant that is not about the transient busy flags (no service,
/// dev/read-only, old firmware, OTA blocked, flash lock, …) still disables the control.
/// </para>
/// </summary>
public static class BusyFocusRules
{
    /// <summary>
    /// Effective <c>Enabled</c> value: <paramref name="enabledNow"/> is the value computed with the busy flag applied,
    /// <paramref name="enabledWhenIdle"/> the same expression without the transient busy flags. A focused control that
    /// would be enabled when idle stays enabled while <paramref name="busy"/> is true.
    /// </summary>
    public static bool EffectiveEnabled(bool enabledNow, bool enabledWhenIdle, bool busy, bool focused) =>
        enabledNow || (busy && focused && enabledWhenIdle);
}
