using System.Security.AccessControl;
using System.Security.Principal;

namespace AlicePC.SystemIntegration;

/// <summary>
/// Hardens %ProgramData%\SmartPC (v0.5.0; %ProgramData%\AlicePC before the rebranding) so non-elevated users cannot
/// replace config.json or flood the logs:
/// SYSTEM, Administrators and the creating account keep FullControl; BUILTIN\Users only get Read+Execute.
/// This mirrors the service's own access needs (LocalSystem) and keeps config/logs readable for the tray
/// ("Open logs" / "Open config"); the tray reads the config through the named pipe and writes its own log
/// to %LOCALAPPDATA%\SmartPC\logs when ProgramData is not writable.
/// </summary>
public static class DataDirectoryAcl
{
    /// <summary>Ensures the data/logs directories exist and applies the explicit ACL. Never throws.</summary>
    public static bool TryHarden(string dataDirectory, ILogger? log = null)
    {
        // Safety guard (review Nit): never re-ACL a drive root, a well-known system directory or a path that is
        // an ancestor of one (e.g. `--data-dir C:\` or `C:\Windows`). Checked BEFORE creating anything.
        if (IsDangerousPath(dataDirectory))
        {
            log?.Warn($"ACL hardening refused for dangerous/unsupported path '{dataDirectory}' (drive root, system directory or ancestor of one)");
            return false;
        }

        try
        {
            var logs = Path.Combine(dataDirectory, "logs");
            Directory.CreateDirectory(dataDirectory);
            Directory.CreateDirectory(logs);

            ApplyDirectory(dataDirectory);
            ApplyDirectory(logs);

            // Files created before hardening inherited the permissive ProgramData ACL; re-apply explicitly.
            foreach (var file in Directory.EnumerateFiles(dataDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                ApplyFile(file);
            }

            foreach (var file in Directory.EnumerateFiles(logs, "*", SearchOption.TopDirectoryOnly))
            {
                ApplyFile(file);
            }

            log?.Debug($"ACL hardened dataDir={dataDirectory} (SYSTEM/Administrators/current user FullControl; Users read-only)");
            return true;
        }
        catch (Exception ex)
        {
            // A failure to harden must never prevent the service from starting; keep the default ACL and warn.
            log?.Warn($"ACL hardening skipped for {dataDirectory}: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>True when the path is the canonical %ProgramData%\AlicePC data directory (the installed service's).</summary>
    public static bool IsCanonicalDataDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var full = Path.GetFullPath(path).TrimEnd('\\', '/');
            var canonical = Path.GetFullPath(AppPaths.DefaultDataDirectory).TrimEnd('\\', '/');
            return string.Equals(full, canonical, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// True for paths that must never be re-ACL'd: drive roots, well-known system/user roots, their ancestors,
    /// and single-level paths such as C:\foo. Allows %ProgramData%\AlicePC and deep custom/dev directories.
    /// </summary>
    public static bool IsDangerousPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path).TrimEnd('\\', '/');
        }
        catch
        {
            return true;
        }

        var root = (Path.GetPathRoot(full) ?? string.Empty).TrimEnd('\\', '/');
        if (root.Length == 0 || full.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            return true; // drive root like C:\
        }

        // Segments include the drive (e.g. "C:"); require at least drive + two directories, so C:\foo is refused
        // while C:\ProgramData\SmartPC and C:\Users\<user>\AppData\Local\Temp\<test>\data are allowed.
        var segments = full.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3)
        {
            return true; // C:\foo — too shallow to be a data directory
        }

        var protectedRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Path.GetTempPath(),
        };

        foreach (var candidate in protectedRoots)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            string protectedFull;
            try
            {
                protectedFull = Path.GetFullPath(candidate).TrimEnd('\\', '/');
            }
            catch
            {
                continue;
            }

            // The target IS a protected root, or is an ANCESTOR of one (e.g. C:\Users, C:\Users\Example\AppData).
            if (full.Equals(protectedFull, StringComparison.OrdinalIgnoreCase) ||
                protectedFull.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Also refuse anything inside the Windows / Program Files trees (only ProgramData, user profiles and
        // temp/output directories are legitimate places for agent data).
        var forbiddenTrees = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        };

        foreach (var tree in forbiddenTrees)
        {
            if (string.IsNullOrWhiteSpace(tree))
            {
                continue;
            }

            try
            {
                var treeFull = Path.GetFullPath(tree).TrimEnd('\\', '/');
                if (full.StartsWith(treeFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
                // ignore malformed special folder
            }
        }

        return false;
    }

    private static void ApplyDirectory(string path)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddDirectoryRule(security, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
        AddDirectoryRule(security, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        AddDirectoryRule(security, WindowsIdentity.GetCurrent().User);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
    }

    private static void AddDirectoryRule(DirectorySecurity security, SecurityIdentifier? sid)
    {
        if (sid == null)
        {
            return;
        }

        security.AddAccessRule(new FileSystemAccessRule(
            sid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
    }

    private static void ApplyFile(string path)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddFileRule(security, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
        AddFileRule(security, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        AddFileRule(security, WindowsIdentity.GetCurrent().User);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
    }

    private static void AddFileRule(FileSecurity security, SecurityIdentifier? sid)
    {
        if (sid == null)
        {
            return;
        }

        security.AddAccessRule(new FileSystemAccessRule(
            sid,
            FileSystemRights.FullControl,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Allow));
    }
}
