using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;

namespace Krakarr.Media.CustomFormats;

public enum UpgradeVerdict
{
    Upgrade,
    UpgradesDisabled,
    CutoffMet,
    NotBetter,
    /// <summary>A REPACK fixes its own group's release, and the file is not from that group.</summary>
    RepackOfAnotherGroup,
    /// <summary>A newer revision of the same quality, but the file is too old to replace automatically.</summary>
    FileTooOld,
}

/// <summary>Upgrade rules shared by movies and episodes: quality first, then custom format score up to the profile's "upgrade until".</summary>
public static class FormatUpgrade
{
    /// <summary>True when an existing file still has room to improve under the profile (quality or score below the cutoffs).</summary>
    public static bool CutoffNotMet(QualityProfile profile, Quality existing, int existingScore) =>
        profile.UpgradeAllowed
        && (existing.Weight < Qualities.FindById(profile.CutoffQualityId).Weight || existingScore < profile.CutoffFormatScore);

    /// <summary>Whether a release upgrades an existing file.</summary>
    public static UpgradeVerdict Evaluate(QualityProfile profile, Quality existing, int existingScore, Quality candidate, int candidateScore)
    {
        if (!profile.UpgradeAllowed) return UpgradeVerdict.UpgradesDisabled;

        var qualityCutoffMet = existing.Weight >= Qualities.FindById(profile.CutoffQualityId).Weight;
        var scoreCutoffMet = existingScore >= profile.CutoffFormatScore;
        if (qualityCutoffMet && scoreCutoffMet) return UpgradeVerdict.CutoffMet;
        if (candidate.Weight < existing.Weight) return UpgradeVerdict.NotBetter;

        // A better quality is an upgrade until the quality cutoff; past it (or at the same quality) only a better score is.
        if (candidate.Weight > existing.Weight && !qualityCutoffMet) return UpgradeVerdict.Upgrade;
        return !scoreCutoffMet && candidateScore > existingScore ? UpgradeVerdict.Upgrade : UpgradeVerdict.NotBetter;
    }

    /// <summary>
    /// Whether a release upgrades an existing file, counting a newer revision (PROPER, REPACK) of the same quality as one when
    /// <paramref name="revisions"/> say so. That holds past the cutoffs too: it replaces a faulty release, not a worse one.
    /// </summary>
    public static UpgradeVerdict Evaluate(QualityProfile profile, ExistingFile existing, ReleaseEvaluation candidate, RevisionRules? revisions)
    {
        var verdict = Evaluate(profile, existing.Quality, existing.FormatScore, candidate.Parsed.Quality, candidate.CustomFormatScore);
        if (verdict is UpgradeVerdict.Upgrade or UpgradeVerdict.UpgradesDisabled) return verdict;
        if (revisions?.Handling != ProperHandling.PreferAndUpgrade || !IsNewerRevision(existing, candidate)) return verdict;
        if (candidate.Parsed is { IsRepack: true, IsProper: false } && !SameGroup(existing.ReleaseGroup, candidate.Parsed.ReleaseGroup))
            return UpgradeVerdict.RepackOfAnotherGroup;
        return existing.DateAdded < revisions.AddedSince ? UpgradeVerdict.FileTooOld : UpgradeVerdict.Upgrade;
    }

    /// <summary>A higher revision of the same quality that doesn't lose custom format score, so a later upgrade can't undo it.</summary>
    private static bool IsNewerRevision(ExistingFile existing, ReleaseEvaluation candidate) =>
        candidate.Parsed.Quality.Id == existing.Quality.Id
        && candidate.Parsed.Revision > existing.Revision
        && candidate.CustomFormatScore >= existing.FormatScore;

    private static bool SameGroup(string? file, string? release) =>
        !string.IsNullOrEmpty(file) && string.Equals(file, release, StringComparison.OrdinalIgnoreCase);

    /// <summary>"Bluray-1080p" or "Bluray-1080p, score 150".</summary>
    public static string Describe(Quality quality, int score) => score == 0 ? quality.Name : $"{quality.Name}, score {score}";
}
