using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Krakarr.Core.Configuration;
using Krakarr.Core.Logging;
using Krakarr.Core.Metadata;
using Microsoft.Extensions.Logging;

namespace Krakarr.Ratings;

/// <summary>
/// Asks the selected provider for scores and a few facts by IMDb id. They only add to the metadata, through the IMDb ids it gives.
/// Live lookups (titles outside the library) go through a small bounded cache so they don't spend the key's daily quota.
/// </summary>
public sealed partial class RatingsService(RatingsDirectory providers, TimeProvider time, ILogger<RatingsService> logger)
{
    /// <summary>Upper bound for cached titles; well above what anyone browses in a day, and each entry is tiny.</summary>
    internal const int CacheCapacity = 1000;

    private static readonly TimeSpan Fresh = TimeSpan.FromHours(24);
    private static readonly TimeSpan Failed = TimeSpan.FromMinutes(30);

    /// <summary>By provider and IMDb id.</summary>
    private readonly ConcurrentDictionary<(string Provider, string ImdbId), (RatingsInfo? Info, DateTimeOffset Expires)> _cache = new();

    [GeneratedRegex("^tt[0-9]{5,10}$", RegexOptions.IgnoreCase)]
    public static partial Regex ImdbIdPattern();

    /// <summary>The selected provider, if its plugin is loaded and it has the settings it needs.</summary>
    public IRatingsProvider? Provider(MetadataSettings settings) =>
        settings.RatingsProvider.Length > 0 && providers.Find(settings.RatingsProvider) is { } provider
        && providers.SetupProblem(provider, settings.RatingsProviders.GetValueOrDefault(provider.Name) ?? []) is null ? provider : null;

    /// <summary>What the provider knows about <paramref name="imdbId"/>, or null when there is none, it doesn't know the title or can't be reached. Cached.</summary>
    public async Task<RatingsInfo?> GetAsync(MetadataSettings settings, string imdbId, CancellationToken ct)
    {
        if (!ImdbIdPattern().IsMatch(imdbId) || Provider(settings) is not { } provider) return null;
        if (_cache.TryGetValue(Key(provider, imdbId), out var hit) && hit.Expires > time.GetUtcNow()) return hit.Info;
        return (await LookupAsync(provider, settings, imdbId, ct))?.Info;
    }

    /// <summary>Asks the provider now (no cache read), and caches what it answers for <see cref="GetAsync"/>. Null when it failed: worth trying again later.</summary>
    public async Task<RatingsLookup?> LookupAsync(IRatingsProvider provider, MetadataSettings settings, string imdbId, CancellationToken ct)
    {
        if (!ImdbIdPattern().IsMatch(imdbId)) return new(RatingsOutcome.NotFound);

        RatingsLookup? result = null;
        try
        {
            result = await provider.LookupAsync(settings.RatingsProviders.GetValueOrDefault(provider.Name) ?? [], imdbId, ct);
            if (result is { Outcome: RatingsOutcome.Refused })
                logger.LogWarning("{Provider} refused the key for {ImdbId} (invalid, or its quota is used up)", provider.DisplayName, LogValue.Clean(imdbId));
        }
        catch (MetadataException ex)
        {
            logger.LogWarning("Could not load {ImdbId} from {Provider}: {Message}", LogValue.Clean(imdbId), provider.DisplayName, LogValue.Clean(ex.Message));
        }

        Store(Key(provider, imdbId), result?.Info, time.GetUtcNow() + (result is { Outcome: RatingsOutcome.Found or RatingsOutcome.NotFound } ? Fresh : Failed));
        return result;
    }

    private static (string, string) Key(IRatingsProvider provider, string imdbId) => (provider.Name, imdbId.ToLowerInvariant());

    private void Store((string, string) key, RatingsInfo? info, DateTimeOffset expires)
    {
        if (_cache.Count >= CacheCapacity && !_cache.ContainsKey(key))
        {
            var now = time.GetUtcNow();
            foreach (var entry in _cache.Where(e => e.Value.Expires <= now)) _cache.TryRemove(entry.Key, out _);
            // Still full of fresh entries: drop the ones closest to expiring (the oldest).
            if (_cache.Count >= CacheCapacity)
            {
                foreach (var entry in _cache.OrderBy(e => e.Value.Expires).Take(CacheCapacity / 4).ToList()) _cache.TryRemove(entry.Key, out _);
            }
        }

        _cache[key] = (info, expires);
    }

    internal int CachedCount => _cache.Count;
}
