using Krakarr.Core.Health;
using Krakarr.Core.Jobs;
using Krakarr.Subtitles.Plugins;
using Krakarr.Subtitles.Sync;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;

namespace Krakarr.Subtitles;

public static class SubtitlesModule
{
    public static IServiceCollection AddKrakarrSubtitles(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<OpenSubtitlesBackoff>();
        services.AddHttpClient(OpenSubtitlesProvider.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30))
            .AddResilienceHandler("opensubtitles-backoff", (pipeline, context) => pipeline.AddOpenSubtitlesBackoff(
                context.ServiceProvider.GetRequiredService<OpenSubtitlesBackoff>(), context.ServiceProvider.GetRequiredService<TimeProvider>()));
        services.AddScoped<ISubtitleProvider, OpenSubtitlesProvider>();
        services.AddSubtitleProvider<SubdlProvider>(SubdlProvider.HttpClientName);
        services.AddSubtitleProvider<YifySubtitlesProvider>(YifySubtitlesProvider.HttpClientName);
        services.AddSubtitleProvider<SubdivxProvider>(SubdivxProvider.HttpClientName);
        services.AddSubtitleProvider<SubtitulamosProvider>(SubtitulamosProvider.HttpClientName);
        services.AddSubtitleProvider<GestdownProvider>(GestdownProvider.HttpClientName);
        services.AddSingleton<SubtitlePlugins>();
        services.AddScoped<SubtitleService>();
        services.AddScoped<IHealthCheck, SubtitleHealthCheck>();
        services.AddScheduledTask<SubtitleSearchTask>();
        services.AddSingleton<SubtitleSyncGate>();
        services.AddSingleton<SubtitleSyncProgress>();
        services.AddScoped<SubtitleSyncService>();
        services.AddScheduledTask<SubtitleSyncTask>();
        return services;
    }

    private static IServiceCollection AddSubtitleProvider<TProvider>(this IServiceCollection services, string httpClientName)
        where TProvider : class, ISubtitleProvider
    {
        services.AddHttpClient(httpClientName, c => c.Timeout = TimeSpan.FromSeconds(30));
        services.AddScoped<ISubtitleProvider, TProvider>();
        return services;
    }
}
