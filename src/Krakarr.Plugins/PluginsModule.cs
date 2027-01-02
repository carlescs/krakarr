using Krakarr.Core.Health;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Krakarr.Plugins;

public static class PluginsModule
{
    /// <summary>Registers a kind of plugin: its host as itself and as <see cref="IPluginHost"/>.</summary>
    public static IServiceCollection AddPluginHost<THost>(this IServiceCollection services) where THost : class, IPluginHost
    {
        services.AddSingleton<THost>();
        services.AddSingleton<IPluginHost>(sp => sp.GetRequiredService<THost>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IHealthCheck, PluginHealthCheck>());
        return services;
    }
}
