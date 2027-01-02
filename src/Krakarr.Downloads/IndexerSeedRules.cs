using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Downloads;

/// <summary>How long a torrent seeds; 0 = no limit.</summary>
public readonly record struct SeedLimits(double Ratio, int Minutes);

/// <summary>
/// The indexers that have their own seeding limits (private trackers' minimums). Read at every check rather than copied to
/// the download, so a corrected limit also applies to torrents that are already seeding.
/// </summary>
public sealed class IndexerSeedRules
{
    private static readonly IndexerSeedRules None = new([]);
    private readonly Dictionary<int, (double? Ratio, int? Minutes)> _rules;

    private IndexerSeedRules(Dictionary<int, (double? Ratio, int? Minutes)> rules) => _rules = rules;

    /// <summary>Loads the rules, or none without a query when nothing in <paramref name="rows"/> came from an indexer.</summary>
    public static async Task<IndexerSeedRules> LoadAsync(KrakarrDbContext db, IEnumerable<Download> rows, CancellationToken ct)
    {
        if (!rows.Any(r => r.IndexerId is not null)) return None;
        var indexers = await db.Indexers.AsNoTracking()
            .Where(i => i.SeedRatio != null || i.SeedTimeMinutes != null)
            .Select(i => new { i.Id, i.SeedRatio, i.SeedTimeMinutes })
            .ToListAsync(ct);
        return new(indexers.ToDictionary(i => i.Id, i => (i.SeedRatio, i.SeedTimeMinutes)));
    }

    /// <summary>The download's limits: its indexer's where set, else the global ones (also once the indexer is deleted).</summary>
    public SeedLimits For(Download row, DownloadClientSettings settings)
    {
        var (ratio, minutes) = row.IndexerId is { } id ? _rules.GetValueOrDefault(id) : default;
        return new(ratio ?? settings.SeedRatioLimit, minutes ?? settings.SeedTimeLimitMinutes);
    }
}
