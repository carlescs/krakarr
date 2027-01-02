using Krakarr.Core.Health;
using Krakarr.Data;

namespace Krakarr.Plugins;

/// <summary>Plugins of any kind that could not be loaded, unless what they are for is off.</summary>
public sealed class PluginHealthCheck(IEnumerable<IPluginHost> hosts, ISettingsService settings) : IHealthCheck
{
    public string Id => "plugins";
    public string Name => "Plugins";

    public async Task<IReadOnlyList<HealthProblem>> CheckAsync(CancellationToken ct = default)
    {
        var problems = new List<HealthProblem>();
        foreach (var host in hosts)
        {
            var failed = host.List().Where(p => p.State == PluginState.Failed).ToList();
            if (failed.Count == 0 || !await host.InUseAsync(settings, ct)) continue;
            problems.AddRange(failed.Select(p => new HealthProblem(
                $"{host.Kind}.{p.Id}", HealthSeverity.Warning, $"The {host.Label} plugin {p.Id} could not be loaded: {p.Error}", host.SettingsLink)));
        }

        return problems;
    }
}
