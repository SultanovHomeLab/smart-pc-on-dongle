using AlicePC.Agent;
using Xunit;

namespace AlicePC.Tests;

/// <summary>
/// v0.7.1 (; 0.7.0 review m1/N3): the pure rules behind the "Reinstall the current version" checkbox.
/// Newer target → normal update (no force); same version → allowed only while the checkbox is on and then started with
/// otaForce; same version with the checkbox off (or turned off after the candidate was picked) → blocked; an older
/// version is never offered. No WinForms, no dongle.
/// </summary>
public class OtaReinstallRulesTests
{
    [Theory]
    [InlineData("0.7.1", "0.7.0", false, OtaReinstallRules.CandidateVerdict.Newer)]
    [InlineData("0.7.1", "0.7.0", true, OtaReinstallRules.CandidateVerdict.Newer)]
    [InlineData("0.8.0", "0.7.0", true, OtaReinstallRules.CandidateVerdict.Newer)]
    [InlineData("0.7.0", "0.7.0", true, OtaReinstallRules.CandidateVerdict.SameVersionReinstall)]
    [InlineData("0.7.0", "0.7.0", false, OtaReinstallRules.CandidateVerdict.SameVersionBlocked)]
    [InlineData("0.6.0", "0.7.0", true, OtaReinstallRules.CandidateVerdict.OlderBlocked)]
    [InlineData("0.6.0", "0.7.0", false, OtaReinstallRules.CandidateVerdict.OlderBlocked)]
    public void Classify_NewerSameOlder(string candidate, string current, bool reinstallChecked, OtaReinstallRules.CandidateVerdict expected) =>
        Assert.Equal(expected, OtaReinstallRules.Classify(candidate, current, reinstallChecked));

    [Fact]
    public void NeedsForce_OnlyForSameVersionWithCheckboxOn()
    {
        // otaForce is passed ONLY when the target equals the installed firmware and the checkbox is on.
        Assert.True(OtaReinstallRules.NeedsForce("0.7.0", "0.7.0", true));
        Assert.False(OtaReinstallRules.NeedsForce("0.7.0", "0.7.0", false));
        Assert.False(OtaReinstallRules.NeedsForce("0.7.1", "0.7.0", true));
        Assert.False(OtaReinstallRules.NeedsForce("0.7.1", "0.7.0", false));
        Assert.False(OtaReinstallRules.NeedsForce("0.6.0", "0.7.0", true));
    }

    [Fact]
    public void IsBlockedAtApply_SameVersionCandidateRefusedWhenCheckboxTurnedOff()
    {
        // The user picked a same-version candidate with the checkbox on, then turned the checkbox off (0.7.0 review N3):
        // "Update firmware" must refuse instead of silently running a forced reinstall (or failing with not_newer).
        Assert.True(OtaReinstallRules.IsBlockedAtApply("0.7.0", "0.7.0", false));
        Assert.False(OtaReinstallRules.IsBlockedAtApply("0.7.0", "0.7.0", true));
        Assert.False(OtaReinstallRules.IsBlockedAtApply("0.7.1", "0.7.0", false));
        Assert.False(OtaReinstallRules.IsBlockedAtApply("0.6.0", "0.7.0", false));
        // An unknown current firmware is never treated as a same-version reinstall (safe: no force, no silent block).
        Assert.False(OtaReinstallRules.IsBlockedAtApply("0.7.0", null, false));
        Assert.False(OtaReinstallRules.IsBlockedAtApply("0.7.0", null, true));
    }
}
