using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Health;
using Krakarr.Data;
using Krakarr.Subtitles.Plugins;

namespace Krakarr.Subtitles;

/// <summary>
/// Subtitles are on but no provider has an API key, a provider rejects its key, or a plugin can't be loaded. Provider tests go through
/// <see cref="HealthValidationCache"/>, so they run when the provider settings change, daily after a success and
/// hourly after a failure, and never while a provider asked us to back off.
/// </summary>
public sealed class SubtitleHealthCheck(ISettingsService settings, IEnumerable<ISubtitleProvider> builtIn, HealthValidationCache cache, TimeProvider time,
    SubtitlePlugins? plugins = null)
    : IHealthCheck
{
    public string Id => "subtitles";
    public string Name => "Subtitles";

    public async Task<IReadOnlyList<HealthProblem>> CheckAsync(CancellationToken ct = default)
    {
        var s = await settings.GetAsync<SubtitleSettings>(ct);
        if (!s.Enabled) return [];

        var problems = (plugins?.List() ?? []).Where(p => p.State == SubtitlePluginState.Failed)
            .Select(p => new HealthProblem($"plugin.{p.Id}", HealthSeverity.Warning, $"The subtitle plugin {p.Id} could not be loaded: {p.Error}", "/settings/subtitles"))
            .ToList();
        List<ISubtitleProvider> providers = [.. builtIn, .. plugins?.Providers ?? []];
        var configured = providers.Where(p => p.IsConfigured(s)).ToList();
        if (configured.Count == 0)
        {
            problems.Add(new HealthProblem("none", HealthSeverity.Error,
                "Subtitles are on, but no subtitle provider is set up (enable a provider or add an API key), so none can be downloaded.",
                "/settings/subtitles"));
            return problems;
        }

        var fingerprint = JsonSerializer.Serialize(providers.Select(p => new { p.Name, Settings = s.GetProvider(p.Name, p.Descriptor.DefaultEnabled) }));
        foreach (var provider in configured)
        {
            if (provider.BackoffUntil > time.GetUtcNow()) continue; // the provider is reachable, just rate limiting us

            var problem = await cache.GetAsync($"subtitles.{provider.Name}", fingerprint, async token =>
            {
                try
                {
                    await provider.TestAsync(s, token);
                    return null;
                }
                catch (Exception ex) when (ex is SubtitleProviderException or HttpRequestException || (ex is OperationCanceledException && !token.IsCancellationRequested))
                {
                    return new HealthProblem(provider.Name, HealthSeverity.Warning, $"{provider.DisplayName} doesn't work: {ex.Message}", "/settings/subtitles");
                }
            }, ct);
            if (problem is not null) problems.Add(problem);
        }

        return problems;
    }
}
