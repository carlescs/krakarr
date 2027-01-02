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
    /// <param name="series">With its episodes, and their <see cref="Episode.EpisodeFile"/>, loaded.</param>
    /// <param name="requireMonitored">Automatic searches/RSS only grab monitored episodes.</param>
    /// <param name="criteria">Wanted languages, custom formats and blocklist (null = none of them).</param>
    public static IReadOnlyList<EpisodeDecision> Evaluate(
        Core.Domain.Series series, QualityProfile profile, IEnumerable<ReleaseInfo> releases,
        SearchScope? scope, bool requireMonitored, DateOnly today, ReleaseCriteria? criteria = null) =>
        Rank(releases.Select(r => Evaluate(series, profile, r, scope, requireMonitored, today, criteria)), criteria?.Revisions);

    private static EpisodeDecision Decision(ReleaseInfo release, ReleaseEvaluation eval, List<Episode> mapped, List<string> rejections) => new()
    {
        Release = release, Parsed = eval.Parsed, Episodes = mapped, Rejections = rejections,
        Languages = eval.Languages, LanguageRank = eval.LanguageRank ?? int.MaxValue,
        CustomFormats = eval.CustomFormats, CustomFormatScore = eval.CustomFormatScore,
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
    private static List<Episode> MapEpisodes(ParsedRelease parsed, IReadOnlyCollection<Episode> episodes, DateOnly today, List<string> rejections)
    {
        if (parsed is { IsDaily: true, AirDate: { } date })
        {
            var (aired, problem) = FindByAirDate(episodes, date);
            if (problem is not null) rejections.Add(problem);
            return aired is null ? [] : [aired];
        }

        if (parsed.SeasonNumber is not { } season)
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
    private static void CheckScope(SearchScope scope, List<Episode> mapped, int? season, List<string> rejections)
    {
        if (scope.SeasonNumber is { } wantedSeason && IsWrongSeason(mapped, season, wantedSeason))
        {
            var actual = mapped.Count == 0 ? season.ToString() : string.Join("/", mapped.Select(e => e.SeasonNumber).Distinct().Order());
            rejections.Add($"Wrong season ({actual} instead of {wantedSeason})");
        }

        if (scope.EpisodeIds is { Count: > 0 } wanted && mapped.Count > 0 && !mapped.Any(e => wanted.Contains(e.Id)))
        {
            rejections.Add("Does not contain the requested episode");
        }
    }

    /// <summary>Releases that name no season (absolute numbers, air dates) are only checked once mapped.</summary>
    private static bool IsWrongSeason(List<Episode> mapped, int? season, int wantedSeason) =>
        mapped.Count == 0 ? season is not null && season != wantedSeason : mapped.Any(e => e.SeasonNumber != wantedSeason);

    /// <summary>Upgrades: every covered episode that already has a file must benefit.</summary>
    private static void CheckUpgrades(QualityProfile profile, ReleaseCriteria criteria, List<Episode> mapped, ReleaseEvaluation release, List<string> rejections)
    {
        foreach (var ep in mapped.Where(e => e.EpisodeFile is not null))
        {
            var existing = ExistingFile.From(ep.EpisodeFile!, profile, criteria.Formats ?? CustomFormatSet.Empty);
            var code = SeriesNaming.EpisodeCode(ep.SeasonNumber, [ep.EpisodeNumber]);
            var rejection = FormatUpgrade.Evaluate(profile, existing, release, criteria.Revisions) switch
            {
                UpgradeVerdict.UpgradesDisabled => $"{code} already has a file and upgrades are disabled",
                UpgradeVerdict.CutoffMet => $"{code} meets cutoff ({existing.Description})",
                UpgradeVerdict.NotBetter => $"Not an upgrade for {code} ({existing.Description})",
                UpgradeVerdict.RepackOfAnotherGroup => $"REPACK of another group's release ({code}: {existing.ReleaseGroup ?? "unknown group"})",
                UpgradeVerdict.FileTooOld => $"{code}'s file is over {RevisionRules.RecentDays} days old: not replaced automatically by a PROPER or REPACK",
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
        Core.Domain.Series series, QualityProfile profile, ReleaseInfo release,
        SearchScope? scope, bool requireMonitored, DateOnly today, ReleaseCriteria? criteria = null)
    {
        var rejections = new List<string>();
        criteria ??= ReleaseCriteria.None;
        var eval = ReleaseEvaluation.ParseAndScore(release, profile, criteria, rejections);

        // Anime releases often number episodes absolutely ("Show - 1071") and talk shows by air date: only series numbered so map them.
        if (eval.Parsed.SeasonNumber is null && !NamesEpisodes(eval.Parsed, series.EffectiveNumbering))
        {
            rejections.Add(eval.Parsed.IsDaily
                ? "Named by air date: the series' episode numbering is not Daily"
                : "Not a TV episode or season release");
            return Decision(release, eval, [], rejections);
        }

        if (!IdMatches(series, release))
        {
            CheckIdentity(series, eval.Parsed, rejections);
        }

        var mapped = MapEpisodes(eval.Parsed, series.Episodes, today, rejections);

        // Never grab episodes before their air date (an unknown date counts as not aired). Season packs already
        // leave unaired episodes out; a single-episode release for one is a fake or a leak.
        if (UnairedRejection(mapped, today) is { } unaired)
        {
            rejections.Add(unaired);
        }

        if (scope is not null)
        {
            CheckScope(scope, mapped, eval.Parsed.SeasonNumber, rejections);
        }

        eval.CheckProfileAndLanguage(release, profile, criteria.Languages, rejections);
        // Size limits apply per episode.
        if (mapped.Count > 0 && release.Size > 0)
        {
            ProfileChecks.CheckSize(profile, release.Size / mapped.Count / 1024 / 1024, " per episode", rejections);
        }

        CheckUpgrades(profile, criteria, mapped, eval, rejections);
        if (requireMonitored)
        {
            CheckMonitored(series, mapped, rejections);
        }

        return Decision(release, eval, mapped, rejections.Distinct().ToList());
    }

    /// <summary>
    /// Library episodes a release name covers, ignoring the ones the series does not know (lenient: used for
    /// manual downloads, whose files are mapped again at import). A season pack covers the season's aired episodes.
    /// </summary>
    /// <param name="numbering">The series' numbering: absolute numbers ("Show - 05") or air dates map too when it says so.</param>
    public static IReadOnlyList<Episode> MapEpisodes(IReadOnlyCollection<Episode> episodes, ParsedRelease parsed, DateOnly today,
        EpisodeNumbering numbering = EpisodeNumbering.Standard)
    {
        if (parsed is { IsDaily: true, AirDate: { } date })
        {
            return numbering == EpisodeNumbering.Daily && FindByAirDate(episodes, date).Episode is { } aired ? [aired] : [];
        }

        if (parsed.SeasonNumber is not { } season)
        {
            return numbering == EpisodeNumbering.Absolute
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
    /// Whether a name says which episodes it holds to a series with this numbering: season and episode always, absolute
    /// numbers and air dates only where the series uses them (<see cref="Core.Domain.Series.EffectiveNumbering"/>).
    /// </summary>
    public static bool NamesEpisodes(ParsedRelease parsed, EpisodeNumbering numbering) => parsed.IsEpisode
        || (numbering == EpisodeNumbering.Absolute && parsed.IsAbsolute)
        || (numbering == EpisodeNumbering.Daily && parsed.IsDaily);

    /// <summary>
    /// The episode that aired on a date, or why there is none. A special only counts when no regular episode aired that day,
    /// and two episodes on one day can't be told apart by it.
    /// </summary>
    public static (Episode? Episode, string? Problem) FindByAirDate(IEnumerable<Episode> episodes, DateOnly date)
    {
        var aired = episodes.Where(e => e.AirDate == date).ToList();
        var regular = aired.Where(e => e.SeasonNumber > 0).ToList();
        if (regular.Count > 0) aired = regular;
        return aired switch
        {
            [var only] => (only, null),
            [] => (null, $"No episode aired on {date:yyyy-MM-dd}"),
            _ => (null, $"{aired.Count} episodes aired on {date:yyyy-MM-dd}"),
        };
    }

    /// <summary>The regular episode with this absolute number (specials have none).</summary>
    public static Episode? FindAbsolute(IEnumerable<Episode> episodes, int absoluteNumber) =>
        episodes.FirstOrDefault(e => e.AbsoluteNumber == absoluteNumber && e.SeasonNumber > 0);

    /// <summary>
    /// True when a parsed release title names the series: its title, its metadata title (when the user renamed it) or one
    /// of its loaded <see cref="Core.Domain.Series.AlternateTitles"/>, all normalised the same way.
    /// </summary>
    public static bool TitleMatches(Core.Domain.Series series, string? parsedTitle) =>
        ReleaseEvaluation.TitleMatchesAny(
            parsedTitle,
            series.Title,
            series.MetadataTitle,
            series.AlternateTitles.Select(t => t.Title),
            SeriesNaming.NormalizedTitle);

    /// <summary>Approved first, then preferred language, best quality, custom format score, larger coverage (season packs), propers, seeders, indexer priority.</summary>
    public static IReadOnlyList<EpisodeDecision> Rank(IEnumerable<EpisodeDecision> decisions, RevisionRules? revisions = null) =>
        decisions
            .OrderByDescending(d => d.Approved)
            .ThenBy(d => d.LanguageRank)
            .ThenByDescending(d => d.Quality.Weight)
            .ThenByDescending(d => d.CustomFormatScore)
            .ThenByDescending(d => d.Episodes.Count)
            .ThenByDescending(d => RevisionRules.Rank(revisions, d.Parsed))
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
