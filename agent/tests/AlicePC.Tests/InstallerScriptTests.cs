using System.Text.RegularExpressions;
using AlicePC.SystemIntegration;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.5.0 (review M1): static guards for the Inno Setup script. The service/tray use
/// <c>%ProgramData%\SmartPC</c> (<see cref="AppPaths.ProductDirectoryName"/> = "SmartPC", no space), while the
/// product/display name is "Smart PC" (with a space). The installer must use the no-space data directory name in
/// EVERY {commonappdata} path (upgrade marker, install-time DirExists, ssDone cleanup, /KEEPDATA check and the
/// uninstall DelTree) — otherwise the uninstaller deletes the wrong directory, /KEEPDATA is a no-op and the
/// in-place-upgrade marker is written where neither the old uninstaller nor the cleanup looks. The install dir
/// (C:\Program Files\Smart PC) and the Run value still use the display name.
/// </summary>
public class InstallerScriptTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "agent", "installer", "AlicePC.iss")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Repository root (agent/installer/AlicePC.iss) not found above the test output directory");
    }

    private static string ReadIss() => File.ReadAllText(Path.Combine(RepoRoot(), "agent", "installer", "AlicePC.iss"));

    [Fact]
    public void Installer_DataPaths_UseNoSpaceSmartPC_MatchingServiceDataDirectory()
    {
        var iss = ReadIss();

        // The single source of the data directory name in the installer.
        var define = Regex.Match(iss, @"#define\s+AppDataDirName\s+""([^""]+)""");
        Assert.True(define.Success, "AppDataDirName define is missing");
        Assert.Equal("SmartPC", define.Groups[1].Value);

        // It must be exactly the directory the service/tray use (%ProgramData%\SmartPC).
        Assert.Equal("SmartPC", AppPaths.ProductDirectoryName);
        Assert.Equal(AppPaths.ProductDirectoryName, define.Groups[1].Value);
        Assert.EndsWith(Path.Combine("ProgramData", "SmartPC"), Path.GetFullPath(AppPaths.DefaultDataDirectory));

        // Every {commonappdata} path in the installer goes through {#AppDataDirName} (no "{#AppName}" = "Smart PC").
        var dataPathRefs = Regex.Matches(iss, @"\{commonappdata\}[^'""\r\n]*").Select(m => m.Value).ToList();
        Assert.True(dataPathRefs.Count >= 5, $"expected at least 5 {{commonappdata}} references, found {dataPathRefs.Count}: {string.Join(" | ", dataPathRefs)}");
        foreach (var reference in dataPathRefs)
        {
            Assert.Contains(@"\{#AppDataDirName}", reference);
            Assert.DoesNotContain("{#AppName}", reference);
            Assert.DoesNotContain("Smart PC", reference);
        }

        // Both the marker and the /KEEPDATA check are part of the data-path logic (review M1).
        Assert.Contains("UpgradeMarkerName", iss);
        Assert.Contains("/KEEPDATA", iss);
        Assert.Contains("FileExists(ExpandConstant('{commonappdata}\\{#AppDataDirName}\\{#UpgradeMarkerName}'))", iss);
        Assert.Contains("DelTree(ExpandConstant('{commonappdata}\\{#AppDataDirName}')", iss);
        Assert.Contains("DirExists(ExpandConstant('{commonappdata}\\{#AppDataDirName}'))", iss);
    }

    [Fact]
    public void Installer_InstallDirectoryAndDisplayName_StillUseSmartPcWithSpace()
    {
        var iss = ReadIss();

        // The product/display name keeps the space: install dir C:\Program Files\Smart PC, Run value "Smart PC",
        // shortcuts/uninstall entry and the install folder name.
        Assert.Contains("#define AppName \"Smart PC\"", iss);
        Assert.Contains("#define AppExeName \"SmartPC.exe\"", iss);
        Assert.Contains("#define AppServiceName \"SmartPC\"", iss);
        Assert.Contains("DefaultDirName={autopf}\\{#AppName}", iss);
        Assert.Contains("DefaultGroupName={#AppName}", iss);
        Assert.Contains("ValueName: \"{#AppName}\"", iss);
        Assert.Contains("UninstallDisplayName={#AppName} {#AppVersion}", iss);

        // The installer still runs the service install and only launches the tray after a successful service install.
        Assert.Contains("service-install --start", iss);
        Assert.Contains("Check: ShouldLaunchTray", iss);
        Assert.Contains("service-uninstall", iss);

        // The data directory must not be used for the install dir (and vice versa).
        Assert.DoesNotContain("DefaultDirName={autopf}\\{#AppDataDirName}", iss);
    }

    [Fact]
    public void Installer_SilentInstall_StartsTheTrayAsOriginalUser_InteractiveKeepsFinishPageEntry()
    {
        // v0.7.6 (; user report 31.12 ~01:55): after a silent install/upgrade (/VERYSILENT) the tray was not
        // started at all — the only tray launch was the [Run] postinstall entry with skipifsilent (a Finish-page
        // checkbox), so no Finish page meant no tray. Now a silent install starts the tray from [Code] right after the
        // service is installed, as the original (non-elevated) user (ExecAsOriginalUser, same mechanism as the
        // runasoriginaluser flag). The interactive path stays a Finish-page entry and is still skipped in silent mode,
        // so exactly one of the two paths runs; both are guarded by the successful service install.
        var iss = ReadIss();

        // Interactive install: the Finish page offers to start the tray as the original user (unchanged), skipped
        // when Setup runs silently.
        var runEntries = iss.Split('\n').Where(l => l.TrimStart().StartsWith("Filename:", StringComparison.Ordinal)).ToList();
        var trayRun = Assert.Single(runEntries, l => l.Contains("Parameters: \"tray\"", StringComparison.Ordinal));
        Assert.Contains("postinstall", trayRun);
        Assert.Contains("skipifsilent", trayRun);
        Assert.Contains("runasoriginaluser", trayRun);
        Assert.Contains("Check: ShouldLaunchTray", trayRun);

        // Silent install: the tray is launched from [Code] after a successful service install, as the original user.
        Assert.Contains("if ServiceInstallOk and WizardSilent then", iss);
        Assert.Contains("ExecAsOriginalUser(ExpandConstant('{app}\\{#AppExeName}'), 'tray', ExpandConstant('{app}'), SW_SHOWNORMAL, ewNoWait, ResultCode)", iss);
        Assert.Contains("function ShouldLaunchTray(): Boolean;", iss);
        Assert.Contains("ServiceInstallOk := False;", iss);
        Assert.Contains("ServiceInstallOk := True;", iss);
        // The silent launch lives inside the successful-install branch, not before the service install.
        var serviceOk = iss.IndexOf("ServiceInstallOk := True;", StringComparison.Ordinal);
        var silentLaunch = iss.IndexOf("if ServiceInstallOk and WizardSilent then", StringComparison.Ordinal);
        Assert.True(serviceOk >= 0 && silentLaunch > serviceOk, "the silent tray launch must come after the successful service install");
    }
}
