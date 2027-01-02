using Krakarr.Core.Domain;

namespace Krakarr.Series;

/// <summary>
/// Scene numbering for matching releases and building searches: a release's season/episode is looked up in the
/// scene numbers first, then in the metadata numbers of episodes that have no scene mapping.
/// </summary>
public static class SceneNumbering
{
    /// <summary>Stores the mapping on the episodes; episodes it does not list lose theirs. Returns how many episodes changed.</summary>
    public static int Apply(IEnumerable<Episode> episodes, IReadOnlyCollection<SceneMapping> mappings)
    {
        var map = new Dictionary<(int, int), SceneMapping>();
        foreach (var m in mappings) map.TryAdd((m.Season, m.Episode), m);
        var changed = 0;
        foreach (var e in episodes)
        {
            int? season = null, number = null;
            if (map.TryGetValue((e.SeasonNumber, e.EpisodeNumber), out var m))
            {
                season = m.SceneSeason;
                number = m.SceneEpisode;
            }

            if (e.SceneSeasonNumber == season && e.SceneEpisodeNumber == number) continue;
            e.SceneSeasonNumber = season;
            e.SceneEpisodeNumber = number;
            changed++;
        }

        return changed;
    }

    /// <summary>The episode a release's season/episode number names.</summary>
    public static Episode? Find(IEnumerable<Episode> episodes, int season, int number)
    {
        Episode? fallback = null;
        foreach (var e in episodes)
        {
            if (e.SceneSeasonNumber == season && e.SceneEpisodeNumber == number) return e;
            if (fallback is null && e.SceneSeasonNumber is null && e.SeasonNumber == season && e.EpisodeNumber == number) fallback = e;
        }

        return fallback;
    }

    /// <summary>Episodes a season pack of scene season <paramref name="season"/> holds.</summary>
    public static IEnumerable<Episode> Season(IEnumerable<Episode> episodes, int season) =>
        episodes.Where(e => (e.SceneSeasonNumber ?? e.SeasonNumber) == season);

    /// <summary>Season and episode number scene releases use for an episode.</summary>
    public static (int Season, int Episode) SceneNumbers(Episode e) =>
        e.SceneSeasonNumber is { } s && e.SceneEpisodeNumber is { } n ? (s, n) : (e.SeasonNumber, e.EpisodeNumber);

    /// <summary>Scene season to search for a metadata season: the only scene season its episodes map to, otherwise the season itself.</summary>
    public static int SearchSeason(IEnumerable<Episode> seasonEpisodes, int season)
    {
        var scene = seasonEpisodes.Select(e => SceneNumbers(e).Season).Distinct().Take(2).ToList();
        return scene.Count == 1 ? scene[0] : season;
    }
}
