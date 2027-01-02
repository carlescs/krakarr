using Krakarr.Core.Health;
using Krakarr.Core.Jobs;
using Krakarr.Plugins;
using Krakarr.Subtitles.Plugins;
using Krakarr.Subtitles.Sync;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Krakarr.Subtitles;

public static class SubtitlesModule
{
    public static IServiceCollection AddKrakarrSubtitles(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient();
        // The providers themselves are plugins (src/Plugins), which SubtitlePlugins loads.
        services.AddPluginHost<SubtitlePlugins>();
        services.AddScoped<SubtitleService>();
        services.AddScoped<IHealthCheck, SubtitleHealthCheck>();
        services.AddScheduledTask<SubtitleSearchTask>();
        services.AddSingleton<SubtitleSyncGate>();
        services.AddSingleton<SubtitleSyncProgress>();
        services.AddScoped<SubtitleSyncService>();
        services.AddScheduledTask<SubtitleSyncTask>();
        return services;
    }
}
