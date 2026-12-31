namespace AlicePC.Agent;

/// <summary>
/// v0.7.1 (M1): layout state of the scheduled-action banner at the top of the Status block.
/// <para>
/// <c>BuildStatusPage</c> lays the controls below out "with the banner slot reserved" (<see cref="LayoutWithBanner"/> =
/// true) and creates the banner panel hidden. The first refresh may already have a scheduled action — the ordinary
/// "open the window and press Cancel" case (10 s countdown after "Off" in Yandex). The old code set the panel's
/// <c>Visible</c> only when the layout state changed, so with the flag already true the panel stayed hidden while its
/// 58 px slot stayed reserved: an empty gap and no "Cancel action" button.
/// </para>
/// <para>
/// This pure state machine separates the two decisions: <see cref="Apply"/> always reports the required visibility
/// (<see cref="Visible"/>, which the caller assigns to the panel on every refresh) and returns whether the blocks
/// below must move (a layout change). Covered by <c>StatusActionBannerLayoutTests</c>.
/// </para>
/// </summary>
public sealed class StatusActionBannerLayout
{
    /// <summary>True when the controls below sit in the "banner visible" positions (after <c>BuildStatusPage</c>).</summary>
    public bool LayoutWithBanner { get; private set; } = true;

    /// <summary>What the banner panel's <c>Visible</c> must be after the last <see cref="Apply"/>; starts hidden.</summary>
    public bool Visible { get; private set; }

    /// <summary>
    /// Applies the current state: always sets <see cref="Visible"/> and returns true when the layout must shift (the
    /// blocks below move by the banner height and the page's <c>AutoScrollMinSize</c> follows). A first call with
    /// <c>show = true</c> (window opened while an action is already scheduled) makes the banner visible and returns
    /// false — the controls are already in the "with banner" positions. A first call with <c>show = false</c> returns
    /// true: the page was built with the slot reserved and the blocks move up.
    /// </summary>
    public bool Apply(bool show)
    {
        Visible = show;
        if (LayoutWithBanner == show)
        {
            return false;
        }

        LayoutWithBanner = show;
        return true;
    }

    /// <summary>Restores the state right after <c>BuildStatusPage</c>: the layout reserves the banner slot, the panel
    /// itself is still hidden until the first refresh decides.</summary>
    public void Reset()
    {
        LayoutWithBanner = true;
        Visible = false;
    }
}
