using Krakarr.Core.Health;
using Krakarr.Core.Jobs;
using Krakarr.Core.MediaServers;
using Krakarr.Core.Metadata;
using Krakarr.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Krakarr.Series;

public static class SeriesModule
{
    public static IServiceCollection AddKrakarrSeries(this IServiceCollection services)
    {
        services.AddTmdbApi();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IMediaServerNotifier, NullMediaServerNotifier>();
        services.TryAddSingleton<Krakarr.Core.Push.IPushNotifier, Krakarr.Core.Push.NullPushNotifier>();
        services.AddPluginHost<SeriesSourcePlugins>();
        services.AddSingleton<SeriesSourceDirectory>();
        services.AddPluginHost<SceneMappingPlugins>();
        services.AddSingleton<SceneMappingDirectory>();
        services.AddHttpClient(SeriesSourceTools.HttpClientName, c =>
        {
            c.Timeout = TimeSpan.FromSeconds(30);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Krakarr/0.1");
        });
        services.AddHttpClient(SceneMappingHttp.ClientName, c =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Krakarr/0.1");
        });
        services.AddScoped<ITmdbTvClient, TmdbTvClient>();
        services.AddScoped<ISeriesMetadata, SeriesMetadata>();
        services.AddScoped<IHealthCheck, MetadataHealthCheck>();
        services.AddScoped<ISeriesDiscovery, TmdbSeriesDiscovery>();
        services.AddScoped<SeriesService>();
        services.AddScoped<Downloads.IFailedDownloadSearch, SeriesFailedDownloadSearch>();
        services.AddScoped<Downloads.IManualDownloadLinker, SeriesDownloadLinker>();
        services.AddScoped<SeriesOrganizer>();
        services.AddScoped<LibraryImport.SeriesLibraryImport>();
        services.AddScheduledTask<SeriesImportService>();
        services.AddScoped<Media.IManualImporter>(sp => sp.GetRequiredService<SeriesImportService>());
        services.AddScheduledTask<SeriesRssSyncTask>();
        services.AddScheduledTask<SeriesRefreshTask>();
        return services;
    }
}
