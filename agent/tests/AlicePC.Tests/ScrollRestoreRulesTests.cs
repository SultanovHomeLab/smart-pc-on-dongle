using AlicePC.Agent;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.7.2: the System settings page is rebuilt on every refresh/apply (Controls.Clear + BuildSystemPage),
/// which resets its AutoScroll position to the top. The window saves the offset before the rebuild and restores it
/// afterwards, clamped to the new content (ScrollRestoreRules). These tests pin the offset math; the UI-level proof
/// (the page stays at the same scroll position when "Refresh status" is clicked while scrolled) is in the mock demo.
/// </summary>
public class ScrollRestoreRulesTests
{
    [Theory]
    [InlineData(500, 1400, 460, 500)]   // in range -> unchanged
    [InlineData(900, 1400, 460, 900)]   // in range as well (max = 1400 - 460 = 940)
    [InlineData(940, 1400, 460, 940)]   // exactly content minus viewport
    [InlineData(1200, 1400, 460, 940)]  // beyond the new content -> clamped to the maximum
    [InlineData(0, 1400, 460, 0)]
    [InlineData(500, 300, 460, 0)]      // content shorter than the viewport -> top
    [InlineData(-10, 1400, 460, 0)]     // never negative
    public void ClampOffset_KeepsThePositionWithinTheNewContent(int saved, int content, int viewport, int expected) =>
        Assert.Equal(expected, ScrollRestoreRules.ClampOffset(saved, content, viewport));

    [Theory]
    [InlineData(1400, 460, 940)]
    [InlineData(300, 460, 0)]
    [InlineData(0, 0, 0)]
    [InlineData(460, 460, 0)]
    public void MaxOffset_IsContentMinusViewport_NeverNegative(int content, int viewport, int expected) =>
        Assert.Equal(expected, ScrollRestoreRules.MaxOffset(content, viewport));
}
