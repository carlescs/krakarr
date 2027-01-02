using System.Globalization;

namespace Krakarr.MediaServers;

/// <summary>Tells which item of a media server is a title or episode of the library.</summary>
public static class MediaServerMatching
{
    /// <summary>
    /// Picks the item for <paramref name="lookup"/>: one with a matching TMDB, TheTVDB or IMDb id, otherwise one
    /// with the same name and (about) the same year whose own ids don't point at a different title.
    /// </summary>
    public static MediaServerItem? Match(IReadOnlyList<MediaServerItem> items, MediaServerLookup lookup)
    {
        var byId = items.FirstOrDefault(i => SameId(i, "Tmdb", lookup.TmdbId?.ToString(CultureInfo.InvariantCulture))
            || SameId(i, "Tvdb", lookup.TvdbId?.ToString(CultureInfo.InvariantCulture))
            || SameId(i, "Imdb", lookup.ImdbId));
        if (byId is not null) return byId;

        return items.FirstOrDefault(i =>
            (SameName(i.Name, lookup.Title) || SameName(i.Name, lookup.OriginalTitle))
            && (lookup.Year == 0 || i.Year is null || Math.Abs(i.Year.Value - lookup.Year) <= 1)
            && !Conflicts(i, "Tmdb", lookup.TmdbId?.ToString(CultureInfo.InvariantCulture))
            && !Conflicts(i, "Tvdb", lookup.TvdbId?.ToString(CultureInfo.InvariantCulture))
            && !Conflicts(i, "Imdb", lookup.ImdbId));
    }

    /// <summary>
    /// Picks the episode for <paramref name="episode"/> among a season's episodes: one with a matching TheTVDB or
    /// TMDB id, otherwise the one numbered like it (a multi-episode file covers every number up to its end index).
    /// </summary>
    public static MediaServerItem? MatchEpisode(IReadOnlyList<MediaServerItem> items, MediaServerEpisodeLookup episode)
    {
        var tvdb = episode.TvdbId?.ToString(CultureInfo.InvariantCulture);
        var tmdb = episode.TmdbId?.ToString(CultureInfo.InvariantCulture);
        var byId = items.FirstOrDefault(i => SameId(i, "Tvdb", tvdb) || SameId(i, "Tmdb", tmdb));
        if (byId is not null) return byId;

        return items.FirstOrDefault(i =>
            (i.SeasonNumber is null || i.SeasonNumber == episode.SeasonNumber)
            && i.EpisodeNumber is { } first
            && (first == episode.EpisodeNumber || (i.LastEpisodeNumber is { } last && first <= episode.EpisodeNumber && episode.EpisodeNumber <= last)));
    }

    /// <summary>
    /// <see cref="MatchEpisode"/> for many episodes at once (a whole series): indexes the items once instead of scanning
    /// them for every episode. The result lines up with <paramref name="episodes"/>.
    /// </summary>
    public static MediaServerItem?[] MatchEpisodes(IReadOnlyList<MediaServerItem> items, IReadOnlyList<MediaServerEpisodeLookup> episodes)
    {
        var byTvdb = new Dictionary<string, MediaServerItem>(StringComparer.OrdinalIgnoreCase);
        var byTmdb = new Dictionary<string, MediaServerItem>(StringComparer.OrdinalIgnoreCase);
        var byNumber = new Dictionary<(int Season, int Episode), MediaServerItem>();
        foreach (var item in items)
        {
            if (ProviderId(item, "Tvdb") is { } tvdb) byTvdb.TryAdd(tvdb, item);
            if (ProviderId(item, "Tmdb") is { } tmdb) byTmdb.TryAdd(tmdb, item);
            AddByNumber(byNumber, item);
        }

        var result = new MediaServerItem?[episodes.Count];
        for (var i = 0; i < episodes.Count; i++)
        {
            var e = episodes[i];
            result[i] = ByProviderId(byTvdb, e.TvdbId) ?? ByProviderId(byTmdb, e.TmdbId)
                ?? byNumber.GetValueOrDefault((e.SeasonNumber, e.EpisodeNumber));
        }
        return result;
    }

    /// <summary>A multi-episode file covers its whole range (capped, in case the server reports nonsense).</summary>
    private static void AddByNumber(Dictionary<(int Season, int Episode), MediaServerItem> byNumber, MediaServerItem item)
    {
        if (item is not { SeasonNumber: { } season, EpisodeNumber: { } first }) return;
        var last = item.LastEpisodeNumber is { } end && end >= first ? Math.Min(end, first + 50) : first;
        for (var n = first; n <= last; n++) byNumber.TryAdd((season, n), item);
    }

    private static MediaServerItem? ByProviderId(Dictionary<string, MediaServerItem> items, int? id) =>
        id is { } value ? items.GetValueOrDefault(value.ToString(CultureInfo.InvariantCulture)) : null;

    private static string? ProviderId(MediaServerItem item, string provider) =>
        ProviderId(item.ProviderIds, provider);

    /// <summary>An id by its provider's name in any case, or null when it is missing or empty.</summary>
    public static string? ProviderId(IReadOnlyDictionary<string, string?>? ids, string provider) =>
        ids?.FirstOrDefault(p => string.Equals(p.Key, provider, StringComparison.OrdinalIgnoreCase)).Value is { Length: > 0 } v ? v.Trim() : null;

    private static bool SameId(MediaServerItem item, string provider, string? ours) =>
        !string.IsNullOrEmpty(ours) && string.Equals(ProviderId(item, provider), ours, StringComparison.OrdinalIgnoreCase);

    private static bool Conflicts(MediaServerItem item, string provider, string? ours) =>
        !string.IsNullOrEmpty(ours) && ProviderId(item, provider) is { } theirs && !string.Equals(theirs, ours, StringComparison.OrdinalIgnoreCase);

    private static bool SameName(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && string.Equals(Normalize(a), Normalize(b), StringComparison.Ordinal);

    private static string Normalize(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
