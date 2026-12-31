using AlicePC.Agent;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.7.6 (; user report 31.12 ~01:55): the settings window must behave like a normal taskbar window — the
/// second click on its taskbar button minimizes it and the caption gets a minimize button — while staying
/// non-maximizable, non-resizable, in the taskbar and in the same place; the tray restores it and a minimize still
/// dismisses the finished-OTA progress line. These are static checks: WinForms windows are not instantiated in unit
/// tests; the live behaviour is verified on the installed app (the 0.7.6 UI check). The installer's silent tray
/// launch is covered by <see cref="InstallerScriptTests"/>.
/// </summary>
public class WindowChromeRulesTests
{
    [Fact]
    public void SettingsWindow_IsMinimizable_NotMaximizable_AndStaysInTaskbar()
    {
        Assert.True(WindowChromeRules.MinimizeBox);
        Assert.False(WindowChromeRules.MaximizeBox);
        Assert.True(WindowChromeRules.ShowInTaskbar);
    }

    [Fact]
    public void SettingsForm_UsesFixedSingleWithMinimizeBox_AndNoFixedDialog()
    {
        var src = RepoSource.Find("agent", "src", "AlicePC.App", "Tray", "SettingsForm.cs");
        Assert.Contains("FormBorderStyle = FormBorderStyle.FixedSingle;", src);
        Assert.Contains("MaximizeBox = WindowChromeRules.MaximizeBox;", src);
        Assert.Contains("MinimizeBox = WindowChromeRules.MinimizeBox;", src);
        Assert.Contains("ShowInTaskbar = WindowChromeRules.ShowInTaskbar;", src);
        Assert.DoesNotContain("FormBorderStyle.FixedDialog", src);
        Assert.DoesNotContain("MinimizeBox = false", src);
        Assert.DoesNotContain("MaximizeBox = true", src);
        // Size and positioning are unchanged (CenterScreen + the existing ClientSize expression).
        Assert.Contains("StartPosition = FormStartPosition.CenterScreen;", src);
        Assert.Contains("ClientSize = new Size(FormWidth, Math.Min(880, Math.Max(640, workHeight - 80)));", src);
    }

    [Fact]
    public void Minimizing_DismissesFinishedOtaProgress_AndTrayRestoresTheWindow()
    {
        var form = RepoSource.Find("agent", "src", "AlicePC.App", "Tray", "SettingsForm.cs");
        Assert.Contains("if (WindowState == FormWindowState.Minimized)", form);
        Assert.Contains("_otaTerminalVisible = false;", form);
        var tray = RepoSource.Find("agent", "src", "AlicePC.App", "Tray", "TrayAppContext.cs");
        Assert.Contains("if (_settingsForm.WindowState == FormWindowState.Minimized)", tray);
        Assert.Contains("_settingsForm.WindowState = FormWindowState.Normal;", tray);
        Assert.Contains("_settingsForm.Activate();", tray);
        Assert.Contains("_settingsForm.BringToFront();", tray);
    }
}

/// <summary>Finds a source file of this repository by walking up from the test binaries (and the current directory).</summary>
internal static class RepoSource
{
    public static string Find(params string[] relativeParts)
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(new[] { dir.FullName }.Concat(relativeParts).ToArray());
                if (File.Exists(candidate))
                {
                    return File.ReadAllText(candidate);
                }
            }
        }

        throw new FileNotFoundException($"Source file not found: {string.Join("/", relativeParts)} (searched up from {AppContext.BaseDirectory})");
    }
}
