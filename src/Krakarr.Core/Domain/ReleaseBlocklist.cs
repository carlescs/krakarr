namespace Krakarr.Core.Domain;

/// <summary>One blocklisted release, as the decision engines need it (no ids, dates or reasons).</summary>
public sealed record BlockedRelease(string SourceTitle, string? InfoHash, string? Indexer);

/// <summary>
/// The blocklisted releases of one movie or series, as a slim lookup the (pure) decision engines can use. A release
/// is blocked when its info hash matches; releases without a known hash match by title and indexer (an entry without
/// an indexer blocks the title from every indexer).
/// </summary>
public sealed class ReleaseBlocklist
{
    public static readonly ReleaseBlocklist Empty = new([]);

    private readonly HashSet<string> _hashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string Title, string Indexer)> _titles = [];

    public ReleaseBlocklist(IEnumerable<BlockedRelease> entries)
    {
        foreach (var entry in entries)
        {
            if (!string.IsNullOrWhiteSpace(entry.InfoHash)) _hashes.Add(entry.InfoHash.Trim());
            _titles.Add((Normalize(entry.SourceTitle), Normalize(entry.Indexer)));
        }
    }

    public int Count => _titles.Count;

    public bool IsBlocked(ReleaseInfo release)
    {
        if (_titles.Count == 0) return false;
        if (!string.IsNullOrWhiteSpace(release.InfoHash) && _hashes.Contains(release.InfoHash.Trim())) return true;
        var title = Normalize(release.Title);
        return _titles.Contains((title, Normalize(release.IndexerName))) || _titles.Contains((title, string.Empty));
    }

    private static string Normalize(string? value) => value?.Trim().ToLowerInvariant() ?? string.Empty;
}
