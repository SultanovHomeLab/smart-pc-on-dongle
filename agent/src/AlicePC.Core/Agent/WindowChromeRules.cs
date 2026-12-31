namespace AlicePC.Agent;

/// <summary>
/// v0.7.6 (; user report 31.12 ~01:55): the settings window must behave like a normal window in the taskbar —
/// clicking its taskbar button a second time minimizes it, and the caption gets a minimize button. WinForms only adds
/// WS_MINIMIZEBOX (which the taskbar button needs for that minimize toggle) when the border style supports the boxes,
/// so the form uses <c>FixedSingle</c> + <c>MinimizeBox = true</c> + <c>MaximizeBox = false</c>: still non-resizable and
/// non-maximizable, same size and CenterScreen position, <c>ShowInTaskbar</c> stays true. Minimizing still dismisses the
/// finished-OTA progress line (0.7.3), and the tray restores the window (<c>ShowSettings</c>: Minimized → Normal +
/// Activate/BringToFront). Closing with X keeps its current behaviour.
/// </summary>
public static class WindowChromeRules
{
    /// <summary>Normal taskbar behaviour: the second click on the taskbar button minimizes; the caption has "Minimize".</summary>
    public const bool MinimizeBox = true;

    /// <summary>No maximize: the window is not resizable and must never fill the screen.</summary>
    public const bool MaximizeBox = false;

    /// <summary>The window keeps its taskbar button (so the click can toggle minimize/restore).</summary>
    public const bool ShowInTaskbar = true;
}
