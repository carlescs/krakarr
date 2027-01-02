using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Health;
using Krakarr.Core.Http;
using Krakarr.Core.Metadata;
using Krakarr.Data;

namespace Krakarr.Series;

/// <summary>
/// TMDB key (movies, Discover, and series when TMDB is the series source) missing or rejected, and the same for what
/// another series source needs. Also when the plugin of that source or of the scene mapping isn't loaded. Validations go through
/// <see cref="HealthValidationCache"/>, so the services are only asked when a key changes, daily after a success and hourly
/// after a failure.
/// </summary>
public sealed class MetadataHealthCheck(ISettingsService settings, TmdbApi tmdb, SeriesSourceDirectory sources, SceneMappingDirectory sceneMappings, HealthValidationCache cache) : IHealthCheck
{
    public string Id => "metadata";
    public string Name => "Metadata";

    public async Task<IReadOnlyList<HealthProblem>> CheckAsync(CancellationToken ct = default)
    {
        var meta = await settings.GetAsync<MetadataSettings>(ct);
        var problems = new List<HealthProblem>();

        if (string.IsNullOrWhiteSpace(meta.TmdbApiKey))
        {
            problems.Add(new HealthProblem("tmdb", HealthSeverity.Error,
                "No TMDB API key is set, so movies can't be added or refreshed and Discover stays empty.", "/settings/metadata"));
        }
        else if (await cache.GetAsync("tmdb", meta.TmdbApiKey.Trim(), token => ValidateTmdbAsync(meta, token), ct) is { } tmdbProblem)
        {
            problems.Add(tmdbProblem);
        }

        if (meta.SeriesSource != MetadataSettings.Tmdb && await CheckSourceAsync(meta, ct) is { } sourceProblem) problems.Add(sourceProblem);
        if (meta.SceneMappingProvider.Length > 0 && sceneMappings.Find(meta.SceneMappingProvider) is null)
        {
            problems.Add(new HealthProblem($"scenemapping.{meta.SceneMappingProvider}", HealthSeverity.Warning,
                $"The plugin of the scene mapping provider '{meta.SceneMappingProvider}' isn't loaded, so scene names and numbers are no longer updated. Those you have stay.", "/settings/metadata"));
        }

        return problems;
    }

    private async Task<HealthProblem?> ValidateTmdbAsync(MetadataSettings meta, CancellationToken ct)
    {
        try
        {
            await tmdb.GetAsync<JsonElement>(meta, "3/configuration", ct);
            return null;
        }
        catch (MetadataException ex) when (ex.IsAuthenticationFailure)
        {
            return new HealthProblem("tmdb", HealthSeverity.Error, "TMDB rejected the API key. Check it in Settings → Metadata.", "/settings/metadata");
        }
        catch (Exception ex) when (ex is MetadataException or HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return new HealthProblem("tmdb", HealthSeverity.Warning, $"Could not reach TMDB to check the API key: {PublicError.Describe(ex)}", "/settings/metadata");
        }
    }

    private async Task<HealthProblem?> CheckSourceAsync(MetadataSettings meta, CancellationToken ct)
    {
        HealthProblem Error(string message) => new(meta.SeriesSource, HealthSeverity.Error, message, "/settings/metadata");

        if (sources.Find(meta.SeriesSource) is not { } source)
            return Error($"The plugin of the series metadata source '{meta.SeriesSource}' isn't loaded, so series can't be added or refreshed.");
        var connection = SeriesSourceDirectory.Connection(source, meta);
        if (sources.SetupProblem(source, connection.Settings) is { } problem)
            return Error($"{source.DisplayName} is the series metadata source but isn't set up, so series can't be added or refreshed: {problem}");
        return await cache.GetAsync("series", $"{source.Name}\n{JsonSerializer.Serialize(connection.Settings)}", token => ValidateSourceAsync(source, connection, token), ct);
    }

    private static async Task<HealthProblem?> ValidateSourceAsync(ISeriesMetadataSource source, SeriesSourceConnection connection, CancellationToken ct)
    {
        try
        {
            await source.TestAsync(connection, ct);
            return null;
        }
        catch (MetadataException ex) when (ex.IsAuthenticationFailure)
        {
            return new HealthProblem(source.Name, HealthSeverity.Error, $"{source.DisplayName} rejected its settings. Check them in Settings → Metadata.", "/settings/metadata");
        }
        catch (Exception ex) when (ex is MetadataException or HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return new HealthProblem(source.Name, HealthSeverity.Warning, $"Could not reach {source.DisplayName} to check its settings: {PublicError.Describe(ex)}", "/settings/metadata");
        }
    }
}
