using Krakarr.Core.MediaServers;
using Krakarr.MediaServers.Plugins;
using Krakarr.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Krakarr.MediaServers;

public static class MediaServersModule
{
    public static IServiceCollection AddKrakarrMediaServers(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient(HttpMediaServer.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(10));
        services.AddPluginHost<MediaServerPlugins>();
        services.AddScoped<MediaServerDirectory>();
        services.AddSingleton<MediaServerAccounts>();
        services.AddSingleton<MediaServerRefreshQueue>();
        services.Replace(ServiceDescriptor.Singleton<IMediaServerNotifier>(sp => sp.GetRequiredService<MediaServerRefreshQueue>()));
        services.AddSingleton<MediaServerRefresher>();
        services.AddHostedService(sp => sp.GetRequiredService<MediaServerRefresher>());
        return services;
    }
}
