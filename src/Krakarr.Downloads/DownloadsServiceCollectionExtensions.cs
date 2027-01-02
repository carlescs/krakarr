using Krakarr.Core.Health;
using Krakarr.Core.Http;
using Krakarr.Core.Jobs;
using Krakarr.Downloads.Clients;
using Krakarr.Downloads.Direct;
using Krakarr.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Krakarr.Downloads;

public static class DownloadsServiceCollectionExtensions
{
    public static IServiceCollection AddKrakarrDownloads(this IServiceCollection services)
    {
        services.AddSingleton<DownloadStatusFeed>();

        // Built-in engine (runs while selected or while it owns downloads).
        services.AddSingleton<EmbeddedTorrentEngine>();
        services.AddSingleton<IDownloadClientImpl>(sp => sp.GetRequiredService<EmbeddedTorrentEngine>());
        services.AddHostedService(sp => sp.GetRequiredService<EmbeddedTorrentEngine>());

        // External clients, from plugins (each syncs while selected or while it owns downloads).
        services.AddPluginHost<DownloadClientPlugins>();
        services.AddSingleton<DownloadClientDirectory>();
        services.AddSingleton<ExternalDownloadClients>();
        services.AddHostedService(sp => sp.GetRequiredService<ExternalDownloadClients>());
        services.AddHttpClient(DownloadClientHttp.ClientName, c => c.DefaultRequestHeaders.UserAgent.ParseAdd("Krakarr/0.1"))
            .ConfigurePrimaryHttpMessageHandler(DownloadClientHttp.CreateHandler)
            .RemoveAllLoggers();

        // Direct HTTP downloads: always available, next to the selected torrent client.
        services.AddSingleton<DirectDownloadEngine>();
        services.AddSingleton<IDirectDownloads>(sp => sp.GetRequiredService<DirectDownloadEngine>());
        services.AddSingleton<IDownloadClientImpl>(sp => sp.GetRequiredService<DirectDownloadEngine>());
        services.AddHostedService(sp => sp.GetRequiredService<DirectDownloadEngine>());
        services.AddHttpClient(DirectDownloadEngine.HttpClientName, c =>
            {
                c.Timeout = Timeout.InfiniteTimeSpan; // files take hours; DirectSource times out on silence instead
                c.DefaultRequestHeaders.UserAgent.ParseAdd("Krakarr/0.1");
            })
            .ConfigurePrimaryHttpMessageHandler(() => DirectAddressGuard.CreateHandler());

        // Everyone else goes through the router: new torrents to the selected client, the rest to the owning client.
        services.AddSingleton<DownloadClientRouter>();
        services.AddSingleton<ITorrentEngine>(sp => sp.GetRequiredService<DownloadClientRouter>());

        services.AddScoped<IDownloadService, DownloadService>();
        services.AddScoped<ManualDownloadLinks>();
        services.AddScoped<SavePathGuard>();
        services.AddScoped<ImportIssues>();
        services.AddScoped<DownloadMedia>();

        // Failed downloads: blocklist, automatic redownload and stalled torrent detection.
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<Krakarr.Core.Push.IPushNotifier, Krakarr.Core.Push.NullPushNotifier>();
        services.AddScoped<FailedDownloads>();
        services.AddSingleton<StallTracker>();
        services.AddScheduledTask<StalledDownloadTask>();
        services.AddScoped<IHealthCheck, DownloadClientHealthCheck>();
        services.AddScoped<IHealthCheck, RootFolderHealthCheck>();
        services.AddScoped<IHealthCheck, DownloadFolderHealthCheck>();
        services.AddScoped<IHealthCheck, DiskSpaceHealthCheck>();
        services.AddHttpClient(DownloadService.HttpClientName, c =>
            {
                c.Timeout = TimeSpan.FromSeconds(60);
                c.DefaultRequestHeaders.UserAgent.ParseAdd("Krakarr/0.1");
            })
            .ConfigurePrimaryHttpMessageHandler(OutboundConnections.CreateHandler);
        return services;
    }
}
