using System.Collections.Concurrent;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Hosting;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Krakarr.Downloads.Clients;

/// <summary>
/// The external download clients in use: the selected one, and those that still own downloads. Each syncs on its own every two
/// seconds, so one that doesn't answer doesn't hold up the others.
/// </summary>
public sealed class ExternalDownloadClients(
    DownloadClientDirectory directory,
    IServiceScopeFactory scopeFactory,
    DownloadStatusFeed statusFeed,
    ILogger<ExternalDownloadClients> logger,
    InstanceLease? instance = null) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    /// <summary>By name. Only names from the settings and the Download table get here, so there are never more than a few.</summary>
    private readonly ConcurrentDictionary<string, ExternalDownloadClient> _clients = new();
    private readonly Dictionary<string, Task> _polls = [];

    public IEnumerable<ExternalDownloadClient> All => _clients.Values;

    public ExternalDownloadClient Get(string name) =>
        _clients.GetOrAdd(name, n => new ExternalDownloadClient(n, directory, scopeFactory, statusFeed, logger));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            if (instance is not null) await instance.WhenActiveAsync(stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await TickAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Cannot tell which download clients are in use");
                }

                await Task.Delay(PollInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }

        await Task.WhenAll(_polls.Values).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>Starts a sync of every client in use whose last one is done, and lets go of those no longer in use.</summary>
    internal async Task TickAsync(CancellationToken ct)
    {
        var (settings, names) = await InUseAsync(ct);
        foreach (var name in names.Where(Idle)) _polls[name] = Get(name).PollAsync(settings, ct);
        foreach (var client in _clients.Values.Where(c => c.IsActive && !names.Contains(c.Name) && Idle(c.Name))) await client.DeactivateAsync(ct);
    }

    private bool Idle(string name) => !_polls.TryGetValue(name, out var poll) || poll.IsCompleted;

    private async Task<(DownloadClientSettings Settings, IReadOnlySet<string> Names)> InUseAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var settings = await scope.ServiceProvider.GetRequiredService<ISettingsService>().GetAsync<DownloadClientSettings>(ct);
        var owners = await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Downloads.AsNoTracking()
            .Where(d => d.Client != DownloadClients.Embedded && d.Client != DownloadClients.Direct)
            .Select(d => d.Client).Distinct().ToListAsync(ct);
        var names = owners.ToHashSet(StringComparer.Ordinal);
        if (DownloadClients.IsExternal(settings.Client)) names.Add(settings.Client);
        return (settings, names);
    }
}
