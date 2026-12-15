using Krakarr.Core.Domain;
using Krakarr.Media.CustomFormats;
using Krakarr.Media.Parsing;

namespace Krakarr.Movies;

public sealed record ReleaseDecision
{
    public required ReleaseInfo Release { get; init; }
    public required ParsedRelease Parsed { get; init; }
    public Quality Quality => Parsed.Quality;
    /// <summary>Audio languages of the release (see <see cref="ReleaseLanguages.Resolve"/>).</summary>
    public IReadOnlyList<string> Languages { get; init; } = [];
    /// <summary>Position of the release's best wanted language (lower is better); <see cref="int.MaxValue"/> when unwanted.</summary>
    public int LanguageRank { get; init; }
    /// <summary>Custom formats the release matches.</summary>
    public IReadOnlyList<MatchedFormat> CustomFormats { get; init; } = [];
    /// <summary>The profile's score for <see cref="CustomFormats"/>.</summary>
    public int CustomFormatScore { get; init; }
    public IReadOnlyList<string> Rejections { get; init; } = [];
    public bool Approved => Rejections.Count == 0;
}

/// <summary>Decides which releases are acceptable for a movie and ranks them.</summary>
public static class MovieDecisionEngine
{
    public static IReadOnlyList<ReleaseDecision> Evaluate(
        Movie movie,
        QualityProfile profile,
        Quality? existingFileQuality,
        IEnumerable<ReleaseInfo> releases,
        IReadOnlyList<string>? languages = null,
        CustomFormatSet? formats = null,
        int existingFormatScore = 0,
        ReleaseBlocklist? blocklist = null)
    {
        var decisions = releases.Select(r => Evaluate(movie, profile, existingFileQuality, r, languages, formats, existingFormatScore, blocklist)).ToList();
        return Rank(decisions);
    }

    /// <param name="languages">Wanted audio languages, most preferred first; null or empty = any.</param>
    /// <param name="formats">The library's custom formats (null = none).</param>
    /// <param name="existingFormatScore">Custom format score of the existing file under <paramref name="profile"/>.</param>
    /// <param name="blocklist">The movie's blocklisted releases (null = none).</param>
    /// <summary>True when the indexer tagged the release with the movie's TMDB or IMDb id.</summary>
    private static bool IdMatches(Movie movie, ReleaseInfo release) =>
        (release.TmdbId is { } tmdb && tmdb == movie.TmdbId)
        || (release.ImdbId is { } imdb && movie.ImdbId is not null && $"tt{imdb:D7}".Equals(movie.ImdbId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Without an id match, the parsed title and year must be the movie's (and not an episode).</summary>
    private static void CheckIdentity(Movie movie, ParsedRelease parsed, List<string> rejections)
    {
        if (parsed.IsEpisode || parsed.IsSeasonPack)
        {
            rejections.Add("Release is a TV episode/season");
        }

        if (!TitleMatches(movie, parsed.Title))
        {
            rejections.Add($"Title mismatch (parsed \"{parsed.Title}\")");
        }

        if (parsed.Year is { } year && movie.Year > 0 && Math.Abs(year - movie.Year) > 1)
        {
            rejections.Add($"Year mismatch ({year} vs {movie.Year})");
        }
    }

    private static string? UpgradeRejection(QualityProfile profile, Quality existingQuality, int existingScore, Quality quality, int score) =>
        FormatUpgrade.Evaluate(profile, existingQuality, existingScore, quality, score) switch
        {
            UpgradeVerdict.UpgradesDisabled => "Movie already has a file and upgrades are disabled",
            UpgradeVerdict.CutoffMet => $"Existing file meets cutoff ({FormatUpgrade.Describe(existingQuality, existingScore)})",
            UpgradeVerdict.NotBetter => $"Not an upgrade over existing {FormatUpgrade.Describe(existingQuality, existingScore)}",
            _ => null,
        };

    public static ReleaseDecision Evaluate(Movie movie, QualityProfile profile, Quality? existingFileQuality, ReleaseInfo release,
        IReadOnlyList<string>? languages = null, CustomFormatSet? formats = null, int existingFormatScore = 0, ReleaseBlocklist? blocklist = null)
    {
        var rejections = new List<string>();
        var eval = ReleaseEvaluation.ParseAndScore(release, profile, languages, formats, blocklist, rejections);

        if (!IdMatches(movie, release))
        {
            CheckIdentity(movie, eval.Parsed, rejections);
        }

        eval.CheckProfileAndLanguage(release, profile, languages, rejections);
        if (release.Size > 0)
        {
            ProfileChecks.CheckSize(profile, release.Size / 1024 / 1024, "", rejections);
        }

        if (existingFileQuality is not null
            && UpgradeRejection(profile, existingFileQuality, existingFormatScore, eval.Parsed.Quality, eval.CustomFormatScore) is { } upgrade)
        {
            rejections.Add(upgrade);
        }

        return new ReleaseDecision
        {
            Release = release, Parsed = eval.Parsed, Rejections = rejections,
            Languages = eval.Languages, LanguageRank = eval.LanguageRank ?? int.MaxValue,
            CustomFormats = eval.CustomFormats, CustomFormatScore = eval.CustomFormatScore,
        };
    }

    /// <summary>
    /// True when a parsed release title names the movie: its title, original title or one of its loaded
    /// <see cref="Movie.AlternateTitles"/>, all normalised the same way.
    /// </summary>
    public static bool TitleMatches(Movie movie, string? parsedTitle) =>
        ReleaseEvaluation.TitleMatchesAny(parsedTitle, movie.Title, movie.OriginalTitle, movie.AlternateTitles.Select(t => t.Title));

    /// <summary>Approved first, then preferred language, best quality, custom format score, propers/repacks, seeders and indexer priority.</summary>
    public static IReadOnlyList<ReleaseDecision> Rank(IEnumerable<ReleaseDecision> decisions) =>
        decisions
            .OrderByDescending(d => d.Approved)
            .ThenBy(d => d.LanguageRank)
            .ThenByDescending(d => d.Quality.Weight)
            .ThenByDescending(d => d.CustomFormatScore)
            .ThenByDescending(d => d.Parsed.IsProper || d.Parsed.IsRepack)
            .ThenByDescending(d => d.Release.Seeders ?? 0)
            .ThenBy(d => d.Release.IndexerPriority)
            .ThenByDescending(d => d.Release.Size)
            .ToList();
}
