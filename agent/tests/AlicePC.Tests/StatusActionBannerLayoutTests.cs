using AlicePC.Agent;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.7.1 (M1): the Status scheduled-action banner must become visible on the very first refresh when the
/// window is opened while an action is already scheduled (the ordinary "open the window and press Cancel" case).
/// The settings window is not created in unit tests; these tests pin the pure layout rule the window uses: the
/// banner's Visible always follows the state (what the caller assigns on every refresh), while the shift of the
/// blocks below happens only when the layout state changes.
/// </summary>
public class StatusActionBannerLayoutTests
{
    [Fact]
    public void WindowOpenedWhileActionIsScheduled_ShowsTheBannerOnTheFirstRefresh()
    {
        // After BuildStatusPage: controls are laid out with the 58 px banner slot reserved, the panel is hidden.
        var layout = new StatusActionBannerLayout();
        Assert.True(layout.LayoutWithBanner);
        Assert.False(layout.Visible);

        // First refresh (LoadAsync) sees Agent.ScheduledAction != null. M1: the old code skipped the whole block, so
        // the panel stayed hidden and the reserved slot was empty. Visible must become true and nothing moves.
        var shift = layout.Apply(show: true);

        Assert.True(layout.Visible);
        Assert.True(layout.LayoutWithBanner);
        Assert.False(shift);
    }

    [Fact]
    public void IdleWindow_FirstRefreshKeepsTheBannerHiddenAndMovesTheBlocksUpOnce()
    {
        var layout = new StatusActionBannerLayout();
        Assert.True(layout.LayoutWithBanner);
        Assert.False(layout.Visible);

        // The page was built with the 58 px slot reserved; with nothing scheduled the first refresh moves the blocks
        // up (the banner was already hidden, so its Visible stays false).
        var shift = layout.Apply(show: false);

        Assert.True(shift);
        Assert.False(layout.Visible);
        Assert.False(layout.LayoutWithBanner);
        // The 1 s poll must not move the blocks again.
        Assert.False(layout.Apply(show: false));
    }

    [Fact]
    public void HidingTheBanner_MovesTheBlocksUp_Once()
    {
        var layout = new StatusActionBannerLayout();
        layout.Apply(show: true);

        Assert.True(layout.Apply(show: false));
        Assert.False(layout.Visible);
        Assert.False(layout.LayoutWithBanner);

        // Repeated idle refreshes (the 1 s poll) must not shift the controls again.
        Assert.False(layout.Apply(show: false));
        Assert.False(layout.Visible);
        Assert.False(layout.LayoutWithBanner);
    }

    [Fact]
    public void ShowingTheBannerAgain_MovesTheBlocksDown_Once()
    {
        var layout = new StatusActionBannerLayout();
        layout.Apply(show: false);
        Assert.False(layout.Visible);
        Assert.False(layout.LayoutWithBanner);

        // A new action is scheduled while the window is open: the banner appears and the blocks move down.
        Assert.True(layout.Apply(show: true));
        Assert.True(layout.Visible);
        Assert.True(layout.LayoutWithBanner);

        // The next poll with the same scheduled action does not move anything.
        Assert.False(layout.Apply(show: true));
        Assert.True(layout.Visible);
    }

    [Fact]
    public void Reset_RestoresTheStateAfterBuildStatusPage()
    {
        var layout = new StatusActionBannerLayout();
        layout.Apply(show: true);
        layout.Apply(show: false); // hidden, blocks moved up

        layout.Reset();

        Assert.True(layout.LayoutWithBanner);
        Assert.False(layout.Visible);
        // Rebuilding the page and opening the window with an action already scheduled works again (M1 case).
        Assert.False(layout.Apply(show: true));
        Assert.True(layout.Visible);
    }
}
