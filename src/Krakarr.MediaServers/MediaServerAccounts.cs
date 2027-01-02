using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Krakarr.MediaServers;

/// <summary>
/// The accounts of the media servers, cached for a few minutes, to find the one named like a Krakarr user without listing
/// them on every page view. Holds one entry per server and its settings.
/// </summary>
public sealed class MediaServerAccounts(TimeProvider time, ILogger<MediaServerAccounts> logger)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    /// <summary>A server that couldn't be listed is asked again sooner.</summary>
    public static readonly TimeSpan FailedLifetime = TimeSpan.FromMinutes(1);
    /// <summary>Room for a few servers, and for settings that changed recently.</summary>
    private const int MaxServers = 8;

    private sealed record Entry(DateTimeOffset Expires, IReadOnlyList<MediaServerUser> Users);

    private readonly ConcurrentDictionary<string, Entry> cache = new();

    /// <summary>The id of the server's account named <paramref name="name"/> (ignoring case), or null.</summary>
    public async Task<string?> FindByNameAsync(ConnectedMediaServer server, string name, CancellationToken ct)
    {
        var wanted = name.Trim();
        if (wanted.Length == 0) return null;
        var users = await ListAsync(server, ct);
        return users.FirstOrDefault(u => string.Equals(u.Name?.Trim(), wanted, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    /// <summary>The server's accounts, from the cache while it's fresh; none when it can't be reached.</summary>
    public async Task<IReadOnlyList<MediaServerUser>> ListAsync(ConnectedMediaServer server, CancellationToken ct)
    {
        var key = Key(server);
        var now = time.GetUtcNow();
        if (cache.TryGetValue(key, out var cached) && cached.Expires > now) return cached.Users;

        Entry entry;
        try
        {
            entry = new(now + Lifetime, await server.Server.AccountsAsync(server.Connection.Settings, ct));
        }
        catch (MediaServerException ex)
        {
            logger.LogWarning("Cannot list the {Server} accounts: {Error}", server.Server.DisplayName, ex.Message);
            entry = new(now + FailedLifetime, []);
        }

        foreach (var (old, value) in cache)
            if (value.Expires <= now) cache.TryRemove(old, out _);
        if (cache.Count >= MaxServers) cache.Clear();
        cache[key] = entry;
        return entry.Users;
    }

    private static string Key(ConnectedMediaServer server) =>
        string.Join('\n', server.Connection.Settings.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => $"{v.Key}={v.Value.GetRawText()}").Prepend(server.Server.Name));
}
