using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Media.Parsing;

namespace Krakarr.Media.CustomFormats;

/// <summary>How PROPER and REPACK releases (revisions, see <see cref="ParsedRelease.Revision"/>) are treated.</summary>
/// <param name="AddedSince">Only files added since then are replaced by a revision; null = any file (the user is choosing).</param>
public sealed record RevisionRules(ProperHandling Handling, DateTimeOffset? AddedSince = null)
{
    /// <summary>Automatic grabs only replace files this recent: a fix for an older one is likely a release nobody missed.</summary>
    public const int RecentDays = 7;

    public static RevisionRules For(AutomationSettings settings, DateTimeOffset now, bool automatic) =>
        new(settings.Propers, automatic ? now.AddDays(-RecentDays) : null);

    /// <summary>What a release's revision counts for among others of the same quality.</summary>
    public static int Rank(RevisionRules? rules, ParsedRelease release) =>
        rules?.Handling == ProperHandling.Ignore ? 0 : release.Revision;
}

/// <summary>The file a title already has, as upgrades compare it.</summary>
public sealed record ExistingFile(Quality Quality, int FormatScore, int Revision = 1, string? ReleaseGroup = null, DateTimeOffset DateAdded = default)
{
    public static ExistingFile From(ILibraryFile file, QualityProfile profile, CustomFormatSet formats) => new(
        Qualities.FindById(file.QualityId), formats.ScoreOf(file, profile),
        file.Revision ?? (string.IsNullOrWhiteSpace(file.SceneName) ? 1 : ReleaseParser.Parse(file.SceneName).Revision),
        file.ReleaseGroup, file.DateAdded);

    /// <summary>"Bluray-1080p" or "Bluray-1080p, score 150".</summary>
    public string Description => FormatUpgrade.Describe(Quality, FormatScore);
}
