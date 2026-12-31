using AlicePC.Agent;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.7.2: the busy-focus rule that keeps the clicked button enabled while its own action runs — and so
/// keeps keyboard focus on it. Disabling the focused button made WinForms move focus to the next enabled control
/// ("Open logs"/"Open configuration" at the bottom of the Settings page) and the AutoScroll page jumped there.
/// The rule only relaxes the transient busy flags: everything that disables a control while idle (no service,
/// dev/read-only, old firmware, OTA blocked, flash lock, candidate missing, …) still disables it.
/// </summary>
public class BusyFocusRulesTests
{
    [Fact]
    public void FocusedControl_ThatIsEnabledWhenIdle_StaysEnabledWhileBusy()
    {
        // The clicked button: disabled by the busy flag, enabled when nothing is busy, has focus -> stays enabled.
        Assert.True(BusyFocusRules.EffectiveEnabled(enabledNow: false, enabledWhenIdle: true, busy: true, focused: true));
    }

    [Fact]
    public void EnabledControl_StaysEnabled_RegardlessOfFocus()
    {
        Assert.True(BusyFocusRules.EffectiveEnabled(true, true, busy: true, focused: false));
        Assert.True(BusyFocusRules.EffectiveEnabled(true, true, busy: false, focused: true));
        Assert.True(BusyFocusRules.EffectiveEnabled(true, false, busy: true, focused: true));
    }

    [Fact]
    public void FocusedControl_DisabledWhenIdle_IsStillDisabledWhileBusy()
    {
        // e.g. OTA blocked over Wi-Fi on old firmware, no service, read-only, no update candidate, old firmware.
        Assert.False(BusyFocusRules.EffectiveEnabled(enabledNow: false, enabledWhenIdle: false, busy: true, focused: true));
        Assert.False(BusyFocusRules.EffectiveEnabled(false, false, busy: false, focused: true));
    }

    [Fact]
    public void NotFocusedControl_IsDisabledWhileBusy()
    {
        // The whole point: only the clicked (focused) control stays enabled; every other control is disabled as before.
        Assert.False(BusyFocusRules.EffectiveEnabled(enabledNow: false, enabledWhenIdle: true, busy: true, focused: false));
    }

    [Fact]
    public void Idle_ReturnsTheEnabledNowValue()
    {
        Assert.True(BusyFocusRules.EffectiveEnabled(true, true, busy: false, focused: false));
        Assert.False(BusyFocusRules.EffectiveEnabled(false, true, busy: false, focused: true));
        Assert.False(BusyFocusRules.EffectiveEnabled(false, false, busy: false, focused: false));
    }
}
