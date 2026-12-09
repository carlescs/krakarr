using Krakarr.Core.Domain;
using Krakarr.Media.CustomFormats;
using Krakarr.Media.Parsing;

namespace Krakarr.Series;

public sealed record EpisodeDecision
{
    public required ReleaseInfo Release { get; init; }
    public required ParsedRelease Parsed { get; init; }
    /// <summary>Library episodes the release maps to (empty when it could not be mapped).</summary>
    public IReadOnlyList<Episode> Episodes { get; init; } = [];
    public IReadOnlyList<string> Rejections { get; init; } = [];
    public Quality Quality => Parsed.Quality;
    /// <summary>Audio languages of the release (see <see cref="ReleaseLanguages.Resolve"/>).</summary>
    public IReadOnlyList<string> Languages { get; init; } = [];
    /// <summary>Position of the release's best wanted language (lower is better); <see cref="int.MaxValue"/> when unwanted.</summary>
    public int LanguageRank { get; init; }
    /// <summary>Custom formats the release matches.</summary>
    public IReadOnlyList<MatchedFormat> CustomFormats { get; init; } = [];
    /// <summary>The profile's score for <see cref="CustomFormats"/>.</summary>
    public int CustomFormatScore { get; init; }
    public bool Approved => Rejections.Count == 0;
    public bool IsSeasonPack => Parsed.IsSeasonPack;
}

/// <summary>Restricts a search to a season and/or specific episodes.</summary>
public sealed record SearchScope(int? SeasonNumber, IReadOnlySet<int>? EpisodeIds);

/// <summary>Decides which releases are acceptable for a series and which episodes they cover.</summary>
public static class EpisodeDecisionEngine
{
    /// <param name="episodes">All episodes of the series, with <see cref="Episode.EpisodeFile"/> loaded.</param>
    /// <param name="requireMonitored">Automatic searches/RSS only grab monitored episodes.</param>
    /// <param name="languages">Wanted audio languages, most preferred first; null or empty = any.</param>
    /// <param name="formats">The library's custom formats (null = none).</param>
    /// <param name="blocklist">The series' blocklisted releases (null = none).</param>
    public static IReadOnlyList<EpisodeDecision> Evaluate(
        Core.Domain.Series series, QualityProfile profile, IReadOnlyCollection<Episode> episodes, IEnumerable<ReleaseInfo> releases,
        SearchScope? scope, bool requireMonitored, DateOnly today, IReadOnlyList<string>? languages = null, CustomFormatSet? formats = null,
        ReleaseBlocklist? blocklist = null) =>
        Rank(releases.Select(r => Evaluate(series, profile, episodes, r, scope, requireMonitored, today, languages, formats, blocklist)));

    private static EpisodeDecision Decision(ReleaseInfo release, ParsedRelease parsed, List<Episode> mapped, List<string> rejections,
        IReadOnlyList<string> languages, int? languageRank, IReadOnlyList<MatchedFormat> matched, int score) => new()
    {
        Release = release, Parsed = parsed, Episodes = mapped, Rejections = rejections,
        Languages = languages, LanguageRank = languageRank ?? int.MaxValue,
        CustomFormats = matched, CustomFormatScore = score,
    };

    /// <summary>True when the indexer tagged the release with the series' TheTVDB or TMDB id.</summary>
    private static bool IdMatches(Core.Domain.Series series, ReleaseInfo release) =>
        (release.TvdbId is { } tvdb && tvdb == series.TvdbId) || (release.TmdbId is { } tmdb && tmdb == series.TmdbId);

    /// <summary>Without an id match, the parsed title and year must be the series'.</summary>
    private static void CheckIdentity(Core.Domain.Series series, ParsedRelease parsed, List<string> rejections)
    {
        if (!TitleMatches(series, parsed.Title))
        {
            rejections.Add($"Series mismatch (parsed \"{parsed.Title}\")");
        }
        else if (parsed.Year is { } y && series.Year > 0 && Math.Abs(y - series.Year) > 1)
        {
            rejections.Add($"Year mismatch ({y} vs {series.Year})");
        }
    }

    /// <summary>The library episodes the release covers (scene numbering first, see <see cref="SceneNumbering"/>).</summary>
    private static List<Episode> MapEpisodes(ParsedRelease parsed, IReadOnlyCollection<Episode> episodes, bool absolute, int season,
        DateOnly today, List<string> rejections)
    {
        if (absolute)
        {
            return MapNumbers(parsed.AbsoluteEpisodeNumbers, n => FindAbsolute(episodes, n), n => $"Unknown absolute episode {n}", rejections);
        }

        if (!parsed.IsSeasonPack)
        {
            return MapNumbers(parsed.EpisodeNumbers, n => SceneNumbering.Find(episodes, season, n),
                n => $"Unknown episode {SeriesNaming.EpisodeCode(season, [n])}", rejections);
        }

        var mapped = SceneNumbering.Season(episodes, season).Where(e => e.HasAired(today) || e.EpisodeFileId is not null).ToList();
        if (mapped.Count == 0) rejections.Add($"No aired episodes in season {season}");
        return mapped;
    }

    private static List<Episode> MapNumbers(IEnumerable<int> numbers, Func<int, Episode?> find, Func<int, string> unknown, List<string> rejections)
    {
        var mapped = new List<Episode>();
        foreach (var number in numbers)
        {
            var ep = find(number);
            if (ep is null) rejections.Add(unknown(number));
            else if (!mapped.Contains(ep)) mapped.Add(ep);
        }

        return mapped;
    }

    private static string? UnairedRejection(List<Episode> mapped, DateOnly today)
    {
        var unaired = mapped.Where(e => !e.HasAired(today) && e.EpisodeFileId is null).ToList();
        if (unaired.Count == 0) return null;
        return $"Not aired yet: {string.Join(", ", unaired.Select(e => $"{SeriesNaming.EpisodeCode(e.SeasonNumber, [e.EpisodeNumber])} ({AirDateLabel(e)})"))}";
    }

    private static string AirDateLabel(Episode e) => e.AirDate is { } d ? d.ToString("yyyy-MM-dd") : "air date unknown";

    /// <summary>Mapped episodes carry the library's numbering, which may differ from the release's scene numbering.</summary>
    private static void CheckScope(SearchScope scope, List<Episode> mapped, bool absolute, int season, List<string> rejections)
    {
        if (scope.SeasonNumber is { } wantedSeason && IsWrongSeason(mapped, absolute, season, wantedSeason))
        {
            var actual = mapped.Count == 0 ? season.ToString() : string.Join("/", mapped.Select(e => e.SeasonNumber).Distinct().Order());
            rejections.Add($"Wrong season ({actual} instead of {wantedSeason})");
        }

        if (scope.EpisodeIds is { Count: > 0 } wanted && mapped.Count > 0 && !mapped.Any(e => wanted.Contains(e.Id)))
        {
            rejections.Add("Does not contain the requested episode");
        }
    }

    private static bool IsWrongSeason(List<Episode> mapped, bool absolute, int season, int wantedSeason) =>
        mapped.Count == 0 ? !absolute && season != wantedSeason : mapped.Any(e => e.SeasonNumber != wantedSeason);

    /// <summary>Upgrades: every covered episode that already has a file must benefit.</summary>
    private static void CheckUpgrades(QualityProfile profile, CustomFormatSet formats, List<Episode> mapped, Quality quality, int score,
        List<string> rejections)
    {
        foreach (var ep in mapped.Where(e => e.EpisodeFile is not null))
        {
            var existing = Qualities.FindById(ep.EpisodeFile!.QualityId);
            var existingScore = formats.ScoreOf(ep.EpisodeFile, profile);
            var code = SeriesNaming.EpisodeCode(ep.SeasonNumber, [ep.EpisodeNumber]);
            var rejection = FormatUpgrade.Evaluate(profile, existing, existingScore, quality, score) switch
            {
                UpgradeVerdict.UpgradesDisabled => $"{code} already has a file and upgrades are disabled",
                UpgradeVerdict.CutoffMet => $"{code} meets cutoff ({FormatUpgrade.Describe(existing, existingScore)})",
                UpgradeVerdict.NotBetter => $"Not an upgrade for {code} ({FormatUpgrade.Describe(existing, existingScore)})",
                _ => null,
            };
            if (rejection is not null) rejections.Add(rejection);
        }
    }

    private static void CheckMonitored(Core.Domain.Series series, List<Episode> mapped, List<string> rejections)
    {
        if (!series.Monitored) rejections.Add("Series is not monitored");
        var unmonitored = mapped.Where(e => !e.Monitored).ToList();
        if (unmonitored.Count > 0)
        {
            rejections.Add($"Not monitored: {string.Join(", ", unmonitored.Select(e => SeriesNaming.EpisodeCode(e.SeasonNumber, [e.EpisodeNumber])))}");
        }
    }

    public static EpisodeDecision Evaluate(
        Core.Domain.Series series, QualityProfile profile, IReadOnlyCollection<Episode> episodes, ReleaseInfo release,
        SearchScope? scope, bool requireMonitored, DateOnly today, IReadOnlyList<string>? languages = null, CustomFormatSet? formats = null,
        ReleaseBlocklist? blocklist = null)
    {
        var parsed = ReleaseParser.Parse(release.Title);
        var rejections = new List<string>();
        var releaseLanguages = ReleaseLanguages.Resolve(parsed, release);
        var languageRank = ReleaseLanguages.PreferenceRank(releaseLanguages, languages);
        formats ??= CustomFormatSet.Empty;
        var matched = formats.Count > 0
            ? formats.Match(new CustomFormatInput { Parsed = parsed, Languages = releaseLanguages, IndexerName = release.IndexerName, Size = release.Size })
            : [];
        var score = profile.FormatScore(matched.Select(m => m.Id));

        if (blocklist?.IsBlocked(release) == true)
        {
            rejections.Add("Release is blocklisted");
        }

        // Anime releases often number episodes absolutely ("Show - 1071"); only series of anime libraries map them.
        var absolute = parsed.IsAbsolute && UsesAbsoluteNumbering(series);
        if (parsed.SeasonNumber is null && !absolute)
        {
            rejections.Add("Not a TV episode or season release");
            return Decision(release, parsed, [], rejections, releaseLanguages, languageRank, matched, score);
        }

        // Absolute-numbered releases name no season: their episodes' seasons are checked once mapped.
        var season = parsed.SeasonNumber ?? 0;
        if (!IdMatches(series, release))
        {
            CheckIdentity(series, parsed, rejections);
        }

        var mapped = MapEpisodes(parsed, episodes, absolute, season, today, rejections);

        // Never grab episodes before their air date (an unknown date counts as not aired). Season packs already
        // leave unaired episodes out; a single-episode release for one is a fake or a leak.
        if (UnairedRejection(mapped, today) is { } unaired)
        {
            rejections.Add(unaired);
        }

        if (scope is not null)
        {
            CheckScope(scope, mapped, absolute, season, rejections);
        }

        if (languageRank is null)
        {
            rejections.Add(ReleaseLanguages.Rejection(releaseLanguages, languages!));
        }

        ProfileChecks.CheckQuality(profile, parsed.Quality, rejections);
        // Size limits apply per episode.
        if (mapped.Count > 0 && release.Size > 0)
        {
            ProfileChecks.CheckSize(profile, release.Size / mapped.Count / 1024 / 1024, " per episode", rejections);
        }

        ProfileChecks.CheckSeedersAndScore(profile, release, score, rejections);
        CheckUpgrades(profile, formats, mapped, parsed.Quality, score, rejections);
        if (requireMonitored)
        {
            CheckMonitored(series, mapped, rejections);
        }

        return Decision(release, parsed, mapped, rejections.Distinct().ToList(), releaseLanguages, languageRank, matched, score);
    }

    /// <summary>
    /// Library episodes a release name covers, ignoring the ones the series does not know (lenient: used for
    /// manual downloads, whose files are mapped again at import). A season pack covers the season's aired episodes.
    /// </summary>
    /// <param name="absoluteNumbering">The series' library is an anime library: absolute numbers ("Show - 05") map too.</param>
    public static IReadOnlyList<Episode> MapEpisodes(IReadOnlyCollection<Episode> episodes, ParsedRelease parsed, DateOnly today, bool absoluteNumbering = false)
    {
        if (parsed.SeasonNumber is not { } season)
        {
            return absoluteNumbering && parsed.IsAbsolute
                ? parsed.AbsoluteEpisodeNumbers.Select(n => FindAbsolute(episodes, n)).OfType<Episode>().Distinct().ToList()
                : [];
        }

        return parsed.IsSeasonPack
            ? SceneNumbering.Season(episodes, season).Where(e => e.HasAired(today) || e.EpisodeFileId is not null).ToList()
            : parsed.EpisodeNumbers
                .Select(n => SceneNumbering.Find(episodes, season, n))
                .OfType<Episode>()
                .Distinct()
                .ToList();
    }

    /// <summary>
    /// True when the series maps absolute episode numbers: set on the series, else from its anime library
    /// (needs <see cref="Core.Domain.Series.Library"/> loaded). See <see cref="Core.Domain.Series.UsesAbsoluteNumbering"/>.
    /// </summary>
    public static bool UsesAbsoluteNumbering(Core.Domain.Series series) => series.UsesAbsoluteNumbering;

    /// <summary>The regular episode with this absolute number (specials have none).</summary>
    public static Episode? FindAbsolute(IEnumerable<Episode> episodes, int absoluteNumber) =>
        episodes.FirstOrDefault(e => e.AbsoluteNumber == absoluteNumber && e.SeasonNumber > 0);

    /// <summary>
    /// True when a parsed release title names the series: its title, its metadata title (when the user renamed it) or one
    /// of its loaded <see cref="Core.Domain.Series.AlternateTitles"/>, all normalised the same way.
    /// </summary>
    public static bool TitleMatches(Core.Domain.Series series, string? parsedTitle)
    {
        var normalized = ReleaseParser.NormalizeTitle(parsedTitle);
        return normalized.Length > 0
            && (normalized == SeriesNaming.NormalizedTitle(series.Title)
                || (series.MetadataTitle.Length > 0 && normalized == SeriesNaming.NormalizedTitle(series.MetadataTitle))
                || series.AlternateTitles.Any(t => normalized == SeriesNaming.NormalizedTitle(t.Title)));
    }

    /// <summary>Approved first, then preferred language, best quality, custom format score, larger coverage (season packs), propers, seeders, indexer priority.</summary>
    public static IReadOnlyList<EpisodeDecision> Rank(IEnumerable<EpisodeDecision> decisions) =>
        decisions
            .OrderByDescending(d => d.Approved)
            .ThenBy(d => d.LanguageRank)
            .ThenByDescending(d => d.Quality.Weight)
            .ThenByDescending(d => d.CustomFormatScore)
            .ThenByDescending(d => d.Episodes.Count)
            .ThenByDescending(d => d.Parsed.IsProper || d.Parsed.IsRepack)
            .ThenByDescending(d => d.Release.Seeders ?? 0)
            .ThenBy(d => d.Release.IndexerPriority)
            .ToList();

    /// <summary>
    /// Picks approved releases in rank order so that no episode is downloaded twice
    /// (episodes in <paramref name="alreadyCovered"/> — e.g. active downloads — are skipped too).
    /// </summary>
    public static IReadOnlyList<EpisodeDecision> SelectGrabs(IEnumerable<EpisodeDecision> ranked, IEnumerable<int> alreadyCovered)
    {
        var covered = alreadyCovered.ToHashSet();
        var picked = new List<EpisodeDecision>();
        foreach (var decision in ranked.Where(d => d.Approved && d.Episodes.Count > 0))
        {
            if (decision.Episodes.Any(e => covered.Contains(e.Id))) continue;
            picked.Add(decision);
            foreach (var e in decision.Episodes) covered.Add(e.Id);
        }

        return picked;
    }

    /// <summary>Monitored, aired episodes that are missing or below the profile cutoff (quality or custom format score).</summary>
    public static bool IsWanted(Episode episode, QualityProfile profile, DateOnly today, CustomFormatSet? formats = null)
    {
        if (!episode.Monitored || !episode.HasAired(today)) return false;
        if (episode.EpisodeFile is not { } file) return true;
        var score = (formats ?? CustomFormatSet.Empty).ScoreOf(file, profile);
        return FormatUpgrade.CutoffNotMet(profile, Qualities.FindById(file.QualityId), score);
    }
}
