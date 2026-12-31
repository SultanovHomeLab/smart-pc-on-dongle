using System.Text.RegularExpressions;

namespace AlicePC.Update;

/// <summary>What the picked installer file looks like compared with the published feed entry.</summary>
public enum AgentFileVerdict
{
    /// <summary>Size and SHA-256 both match the feed entry's Setup.</summary>
    VerifiedMatch,

    /// <summary>The feed entry is known, but the file's size or SHA-256 differs from it.</summary>
    Mismatch,

    /// <summary>No feed entry (offline / parse error) or no usable SHA in it — the file cannot be verified.</summary>
    Unverified,
}

/// <summary>
/// v0.7.9: pure rules for "Update agent from file…". The picked file is compared with the latest published
/// agent feed entry (<see cref="AgentFeedCheck.Latest"/>): the same size and SHA-256 → a verified match
/// (confirmation + launch); a known feed entry with a different size or SHA-256 → <see cref="AgentFileVerdict.Mismatch"/>
/// (refuse to launch — the published entry is the reference); no feed entry (offline / parse error) →
/// <see cref="AgentFileVerdict.Unverified"/> (the user is warned that integrity is not confirmed and may still launch
/// the file after an explicit confirmation). The file name is never trusted for the decision, only for the warning.
/// </summary>
public static class AgentUpdateFileRules
{
    private static readonly Regex SetupNameRegex = new(
        @"\ASmartPC-Setup-(?<ver>[0-9]+\.[0-9]+\.[0-9]+(?:[-+][0-9A-Za-z.\-]+)?)\.exe\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static AgentFileVerdict Classify(AgentUpdateInfo? info, long fileSize, string? fileSha256)
    {
        if (info == null || !AgentUpdateFeed.IsValidSha256(info.SetupSha256) || string.IsNullOrEmpty(fileSha256))
        {
            return AgentFileVerdict.Unverified;
        }

        if (fileSize == info.SetupSize && string.Equals(fileSha256, info.SetupSha256, StringComparison.OrdinalIgnoreCase))
        {
            return AgentFileVerdict.VerifiedMatch;
        }

        return AgentFileVerdict.Mismatch;
    }

    /// <summary>The version encoded in a Setup file name ("SmartPC-Setup-0.7.10.exe" → "0.7.10"), or null.</summary>
    public static string? VersionFromFileName(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var name = Path.GetFileName(path);
        var match = SetupNameRegex.Match(name);
        if (!match.Success)
        {
            return null;
        }

        var version = match.Groups["ver"].Value;
        return FirmwareUpdate.IsValidVersion(version) ? version : null;
    }
}
