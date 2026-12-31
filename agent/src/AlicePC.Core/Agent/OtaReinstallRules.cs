using AlicePC.Update;

namespace AlicePC.Agent;

/// <summary>
/// v0.7.1 (; 0.7.0 review <c>m1</c>/<c>N3</c>): when may the firmware be installed again with the same version?
/// The dongle accepts an image with the same version (BEGIN version is only compared with the version inside the image),
/// while the agent's default rule is "the target must be newer". The "Reinstall the current version" checkbox opts in
/// for target == current only; an older version is never offered. These pure rules decide it, so the UI logic is covered
/// by tests; the WinForms path itself is exercised by the mock demo of the 0.7.0→0.7.0 reinstall.
/// </summary>
public static class OtaReinstallRules
{
    public enum CandidateVerdict
    {
        /// <summary>Target is newer than the installed firmware — the normal update path (no force needed).</summary>
        Newer,

        /// <summary>Target equals the installed firmware and the reinstall checkbox is on — allowed, needs otaForce.</summary>
        SameVersionReinstall,

        /// <summary>Target equals the installed firmware and the checkbox is off — "the installed version is up to date".</summary>
        SameVersionBlocked,

        /// <summary>Target is older than the installed firmware — never offered.</summary>
        OlderBlocked,
    }

    public static CandidateVerdict Classify(string? candidateVersion, string? currentVersion, bool reinstallChecked)
    {
        var cmp = FirmwareVersions.Compare(candidateVersion, currentVersion);
        if (cmp > 0)
        {
            return CandidateVerdict.Newer;
        }

        if (cmp == 0)
        {
            return reinstallChecked ? CandidateVerdict.SameVersionReinstall : CandidateVerdict.SameVersionBlocked;
        }

        return CandidateVerdict.OlderBlocked;
    }

    /// <summary>True when the selected candidate must be started with <c>otaForce</c>: it is the same version and the
    /// reinstall checkbox is still on. If the checkbox was turned off after the candidate had been picked, force is no
    /// longer passed and the same-version candidate must not be installed (see <see cref="IsBlockedAtApply"/>).</summary>
    public static bool NeedsForce(string? candidateVersion, string? currentVersion, bool reinstallChecked) =>
        Classify(candidateVersion, currentVersion, reinstallChecked) == CandidateVerdict.SameVersionReinstall;

    /// <summary>True when a previously picked same-version candidate must be refused at "Update firmware" time because
    /// the reinstall checkbox is now off (the candidate was chosen earlier).</summary>
    public static bool IsBlockedAtApply(string? candidateVersion, string? currentVersion, bool reinstallChecked) =>
        Classify(candidateVersion, currentVersion, reinstallChecked) == CandidateVerdict.SameVersionBlocked;
}
