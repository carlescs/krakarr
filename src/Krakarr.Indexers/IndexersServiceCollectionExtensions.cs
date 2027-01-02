using Krakarr.Core.Health;
using Krakarr.Core.Http;
using Krakarr.Indexers.Plugins;
using Krakarr.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Krakarr.Indexers;

public static class IndexersServiceCollectionExtensions
{
    public static IServiceCollection AddKrakarrIndexers(this IServiceCollection services)
    {
        services.AddHttpClient(IndexerRequests.HttpClientName, c =>
        {
            c.Timeout = TimeSpan.FromSeconds(60);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Krakarr/0.1");
        }).ConfigurePrimaryHttpMessageHandler(OutboundConnections.CreateHandler); // redirects: see IndexerRequests
        services.AddPluginHost<IndexerPlugins>();
        services.AddSingleton<IndexerDirectory>();
        services.AddScoped<IProwlarrClient, ProwlarrClient>();
        services.AddScoped<IIndexerSearchService, IndexerSearchService>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IndexerBackoff>();
        services.AddSingleton<Krakarr.Core.Domain.ReleaseLinks>();
        services.AddScoped<IHealthCheck, IndexerHealthCheck>();
        return services;
    }
}
