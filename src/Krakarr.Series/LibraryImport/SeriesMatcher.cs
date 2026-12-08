using Krakarr.Core.Domain;
using Krakarr.Media.Parsing;

namespace Krakarr.Series.LibraryImport;

public sealed record SeriesMatch(SeriesLookup? Series, MatchConfidence Confidence);

/// <summary>Picks the metadata search result that best fits a library folder.</summary>
public static class SeriesMatcher
{
    /// <summary>How well a candidate matches the folder's title and year; a title alone is High only when no other candidate shares it.</summary>
    private static MatchConfidence Confidence(ParsedFolder folder, SeriesLookup c, string wanted, IReadOnlyList<SeriesLookup> candidates)
    {
        var titleMatch = wanted.Length > 0 && SeriesNaming.NormalizedTitle(c.Title) == wanted;
        return (titleMatch, folder.Year) switch
        {
            (true, { } y) when c.Year == y => MatchConfidence.High,
            (true, { } y) when c.Year > 0 && Math.Abs(c.Year - y) <= 1 => MatchConfidence.Medium,
            (true, null) => candidates.Count(x => SeriesNaming.NormalizedTitle(x.Title) == wanted) == 1 ? MatchConfidence.High : MatchConfidence.Medium,
            _ => MatchConfidence.None,
        };
    }

    public static SeriesMatch Pick(ParsedFolder folder, IReadOnlyList<SeriesLookup> candidates)
    {
        // Id tags win: {tmdb-…} and {tvdb-…} both work whatever the metadata source, the other id is resolved on add.
        if (folder.TmdbId is not null || folder.TvdbId is not null)
        {
            var byId = candidates.FirstOrDefault(c => (folder.TmdbId is not null && c.TmdbId == folder.TmdbId) || (folder.TvdbId is not null && c.TvdbId == folder.TvdbId))
                ?? new SeriesLookup { TmdbId = folder.TmdbId, TvdbId = folder.TvdbId, Title = folder.Title, Year = folder.Year ?? 0 };
            return new SeriesMatch(byId, MatchConfidence.Exact);
        }

        if (candidates.Count == 0) return new SeriesMatch(null, MatchConfidence.None);

        // "The Office (US)" folders must match "The Office (US)" — keep the suffix, only drop a trailing year.
        var wanted = SeriesNaming.NormalizedTitle(folder.Title);
        SeriesLookup? best = null;
        var bestConfidence = MatchConfidence.None;
        foreach (var c in candidates)
        {
            var confidence = Confidence(folder, c, wanted, candidates);

            if (confidence > bestConfidence)
            {
                best = c;
                bestConfidence = confidence;
            }
        }

        return best is not null ? new SeriesMatch(best, bestConfidence) : new SeriesMatch(candidates[0], MatchConfidence.Low);
    }
}
