using Krakarr.Core.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Krakarr.MediaServers;

/// <summary>Sends the queued folder refreshes to every media server that should get them.</summary>
public sealed class MediaServerRefresher(MediaServerRefreshQueue queue, IServiceScopeFactory scopes, TimeProvider time, ILogger<MediaServerRefresher> logger) : BackgroundService
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Poll, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                if (queue.TakeDue() is { } batch) await RefreshAsync(batch, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task RefreshAsync(MediaServerRefreshBatch batch, CancellationToken ct)
    {
        IReadOnlyList<ConnectedMediaServer> servers;
        await using (var scope = scopes.CreateAsyncScope())
        {
            servers = await scope.ServiceProvider.GetRequiredService<MediaServerDirectory>().ConnectedAsync(ct);
        }

        foreach (var (server, connection) in servers.Where(s => s.Connection.RefreshLibrary)) await TryRefreshAsync(server, connection, batch, ct);
    }

    private async Task TryRefreshAsync(IMediaServer server, MediaServerConnection connection, MediaServerRefreshBatch batch, CancellationToken ct)
    {
        try
        {
            var folders = batch.Folders.Select(f => MediaServerPaths.Map(f, connection.PathMappings)).ToList();
            await server.RefreshAsync(connection.Settings, batch with { Folders = folders }, ct);
            logger.LogDebug("Asked {Server} to refresh {Folders}", server.DisplayName, batch.Everything ? "the whole library" : string.Join(", ", folders));
        }
        catch (MediaServerException ex)
        {
            // The server still picks the change up with its own scheduled scan.
            logger.LogWarning("Could not ask {Server} to refresh its library: {Error}", server.DisplayName, ex.Message);
        }
    }
}
