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
        var parsed = ReleaseParser.Parse(release.Title);
        var rejections = new List<string>();
        if (blocklist?.IsBlocked(release) == true)
        {
            rejections.Add("Release is blocklisted");
        }

        var releaseLanguages = ReleaseLanguages.Resolve(parsed, release);
        var languageRank = ReleaseLanguages.PreferenceRank(releaseLanguages, languages);
        var matched = formats is { Count: > 0 }
            ? formats.Match(new CustomFormatInput { Parsed = parsed, Languages = releaseLanguages, IndexerName = release.IndexerName, Size = release.Size })
            : [];
        var score = profile.FormatScore(matched.Select(m => m.Id));

        if (!IdMatches(movie, release))
        {
            CheckIdentity(movie, parsed, rejections);
        }

        if (languageRank is null)
        {
            rejections.Add(ReleaseLanguages.Rejection(releaseLanguages, languages!));
        }

        ProfileChecks.CheckQuality(profile, parsed.Quality, rejections);
        if (release.Size > 0)
        {
            ProfileChecks.CheckSize(profile, release.Size / 1024 / 1024, "", rejections);
        }

        ProfileChecks.CheckSeedersAndScore(profile, release, score, rejections);
        if (existingFileQuality is not null
            && UpgradeRejection(profile, existingFileQuality, existingFormatScore, parsed.Quality, score) is { } upgrade)
        {
            rejections.Add(upgrade);
        }

        return new ReleaseDecision
        {
            Release = release, Parsed = parsed, Rejections = rejections,
            Languages = releaseLanguages, LanguageRank = languageRank ?? int.MaxValue,
            CustomFormats = matched, CustomFormatScore = score,
        };
    }

    /// <summary>
    /// True when a parsed release title names the movie: its title, original title or one of its loaded
    /// <see cref="Movie.AlternateTitles"/>, all normalised the same way.
    /// </summary>
    public static bool TitleMatches(Movie movie, string? parsedTitle)
    {
        var normalized = ReleaseParser.NormalizeTitle(parsedTitle);
        return normalized.Length > 0
            && (normalized == ReleaseParser.NormalizeTitle(movie.Title)
                || normalized == ReleaseParser.NormalizeTitle(movie.OriginalTitle)
                || movie.AlternateTitles.Any(t => normalized == ReleaseParser.NormalizeTitle(t.Title)));
    }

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
