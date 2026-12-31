using AlicePC.Agent;

namespace AlicePC.Update;

/// <summary>
/// v0.7.8 (m3 of the 0.7.7 review): pure rules for what the Update status line may claim after a firmware check.
/// "Available: firmware X" is shown only for an update that can actually be installed (newer, or a same-version
/// reinstall with the checkbox, and the dongle connected with OTA and the manifest's minVersion satisfied). The other
/// definite outcomes (feed not newer, no OTA capability, minVersion not met) get a short notice sentence in the
/// status line instead of the availability summary; a newer firmware that cannot be installed is neither "available"
/// nor "the latest version is installed". The details dialog of a manual check is shown on an error, when something
/// can be installed (a firmware candidate / an agent update), or for a notice outcome.
/// </summary>
public enum UpdateOfferOutcome
{
    /// <summary>Newer, or a same-version reinstall with the checkbox, and otaCap/minVersion satisfied.</summary>
    Installable,

    /// <summary>The feed has the installed version and the reinstall checkbox is off.</summary>
    UpToDate,

    /// <summary>The feed has an older version than the installed firmware.</summary>
    OlderFeed,

    /// <summary>The dongle reports no OTA capability (legacy firmware, ota ≠ 1).</summary>
    NoOtaCap,

    /// <summary>The installed firmware is below the manifest's minVersion (and this is not a reinstall).</summary>
    MinVersionNotMet,
}

public static class UpdateOfferRules
{
    /// <summary>Classifies the firmware check outcome. The verdict comes from <see cref="OtaReinstallRules.Classify"/>;
    /// "no dongle" is handled by the caller before a verdict exists (it has no verdict and no availability).</summary>
    public static UpdateOfferOutcome Classify(OtaReinstallRules.CandidateVerdict verdict, bool otaCap, bool minVersionOk)
    {
        if (verdict == OtaReinstallRules.CandidateVerdict.SameVersionBlocked)
        {
            return UpdateOfferOutcome.UpToDate;
        }

        if (verdict == OtaReinstallRules.CandidateVerdict.OlderBlocked)
        {
            return UpdateOfferOutcome.OlderFeed;
        }

        if (!otaCap)
        {
            return UpdateOfferOutcome.NoOtaCap;
        }

        if (!minVersionOk)
        {
            return UpdateOfferOutcome.MinVersionNotMet;
        }

        return UpdateOfferOutcome.Installable;
    }

    /// <summary>The status line may say "Available: firmware X" only when the update is installable.</summary>
    public static bool FirmwareAvailable(UpdateOfferOutcome outcome) => outcome == UpdateOfferOutcome.Installable;

    /// <summary>The "The latest version is installed." summary is accurate only when the firmware check found nothing
    /// newer to install. NoOtaCap/MinVersionNotMet mean a newer firmware exists but cannot be installed — not
    /// "available", and not "up to date" either (the short notice is shown instead).</summary>
    public static bool SummaryDefinite(UpdateOfferOutcome outcome) =>
        outcome is UpdateOfferOutcome.Installable or UpdateOfferOutcome.UpToDate or UpdateOfferOutcome.OlderFeed;

    /// <summary>Short status-line/dialog message key for a non-installable outcome (null for Installable). The keys
    /// take arguments: <c>upToDate(current)</c>, <c>downgradeNotOffered(feed, current)</c>,
    /// <c>minVersion(required, current)</c>; <c>needOta</c> has none.</summary>
    public static string? NoticeKey(UpdateOfferOutcome outcome) => outcome switch
    {
        UpdateOfferOutcome.UpToDate => "update.upToDate",
        UpdateOfferOutcome.OlderFeed => "update.downgradeNotOffered",
        UpdateOfferOutcome.NoOtaCap => "update.needOta",
        UpdateOfferOutcome.MinVersionNotMet => "update.minVersion",
        _ => null,
    };

    /// <summary>The details dialog of a manual "Check for updates": shown on an error, when something can be installed
    /// (a firmware candidate / an agent update), or for a definite non-installable outcome (a short notice).</summary>
    public static bool ShouldShowDetailsDialog(bool userInitiated, bool error, bool somethingToInstall, bool notice) =>
        userInitiated && (error || somethingToInstall || notice);
}
