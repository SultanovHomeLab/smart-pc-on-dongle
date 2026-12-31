namespace AlicePC.Agent;

/// <summary>
/// v0.7.2: vertical scroll math for the System settings page. That page is rebuilt on every refresh/apply
/// (<c>Controls.Clear</c> + <c>BuildSystemPage</c>), which resets the AutoScroll position to the top; the window
/// remembers the offset before the rebuild and restores it (clamped to the new content) afterwards.
/// </summary>
public static class ScrollRestoreRules
{
    /// <summary>Largest valid vertical scroll offset (content height minus the viewport height); never negative.</summary>
    public static int MaxOffset(int contentHeight, int viewportHeight) => Math.Max(0, contentHeight - viewportHeight);

    /// <summary>Clamps a saved vertical offset to the current scrollable range (e.g. after the content changed).</summary>
    public static int ClampOffset(int savedOffset, int contentHeight, int viewportHeight) =>
        Math.Clamp(savedOffset, 0, MaxOffset(contentHeight, viewportHeight));
}
