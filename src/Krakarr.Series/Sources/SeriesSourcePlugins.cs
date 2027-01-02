using Krakarr.Core.Configuration;
using Krakarr.Core.Metadata;
using Krakarr.Core.Plugins;
using Krakarr.Data;
using Krakarr.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Krakarr.Series;

/// <summary>Series metadata plugins an admin unloaded, by id.</summary>
public sealed record SeriesSourcePluginSettings : IPluginSettings
{
    public static string SectionKey => "series.plugins";

    public List<string> Unloaded { get; init; } = [];
}

/// <summary>The sources of series metadata that come from plugins (see <see cref="PluginHost{TProvider, TSettings}"/>).</summary>
public sealed class SeriesSourcePlugins(KrakarrPaths paths, IServiceScopeFactory scopes, IServiceProvider services, ILogger<SeriesSourcePlugins> logger)
    : PluginHost<ISeriesMetadataSource, SeriesSourcePluginSettings>(paths, scopes, services, logger)
{
    public override string Kind => "series";
    public override string Label => "series metadata";
    public override string SettingsLink => "/settings/metadata";

    protected override IReadOnlyCollection<string> ReservedNames => [MetadataSettings.Tmdb];

    public override async Task<bool> InUseAsync(ISettingsService settings, CancellationToken ct = default) =>
        (await settings.GetAsync<MetadataSettings>(ct)).SeriesSource != MetadataSettings.Tmdb;

    protected override string NameOf(ISeriesMetadataSource provider) => provider.Name;

    protected override PluginProxy Wrap(LoadedPlugin plugin, ISeriesMetadataSource provider) => new PluginSeriesSource(plugin, provider, logger);
}

/// <summary>A plugin's source as the rest of Krakarr sees it.</summary>
internal sealed class PluginSeriesSource : PluginProxy, ISeriesMetadataSource
{
    private readonly ISeriesMetadataSource _inner;

    public PluginSeriesSource(LoadedPlugin plugin, ISeriesMetadataSource inner, ILogger logger) : base(plugin, inner.Name, inner.DisplayName, logger)
    {
        _inner = inner;
        // Copied, so the plugin can't change it after it was checked.
        var descriptor = inner.Descriptor;
        Descriptor = descriptor with { Fields = descriptor.Fields.Select(f => f with { Options = f.Options?.ToList() }).ToList() };
        if (PluginFields.DeclarationProblem(Descriptor.Fields) is { } problem) throw new PluginLoadException($"The series metadata source '{Name}' can't be used: {problem}.");
        if (!Enum.IsDefined(Descriptor.Id)) throw new PluginLoadException($"The series metadata source '{Name}' can't be used: it looks shows up by an unknown id.");
    }

    public SeriesSourceDescriptor Descriptor { get; }

    public string? Problem(PluginValues settings) => Ask(() => _inner.Problem(settings), "settings check");

    public Task TestAsync(SeriesSourceConnection connection, CancellationToken ct = default) =>
        QueryAsync(connection, async () =>
        {
            await _inner.TestAsync(connection, ct);
            return true;
        }, ct);

    public Task<IReadOnlyList<SeriesLookup>> SearchAsync(SeriesSourceConnection connection, string query, CancellationToken ct = default) =>
        QueryAsync<IReadOnlyList<SeriesLookup>>(connection, async () => (await _inner.SearchAsync(connection, query, ct))
            .Where(r => !string.IsNullOrWhiteSpace(r.Title) && (Descriptor.Id == SeriesIdKind.Tvdb ? r.TvdbId : r.TmdbId) > 0)
            .ToList(), ct);

    public Task<SeriesInfo> GetSeriesAsync(SeriesSourceConnection connection, int id, CancellationToken ct = default) =>
        QueryAsync(connection, async () =>
        {
            var info = await _inner.GetSeriesAsync(connection, id, ct);
            if (string.IsNullOrWhiteSpace(info.Title)) throw new MetadataException($"{DisplayName} returned a show without a title");
            return info with
            {
                Episodes = info.Episodes.Where(e => e is { SeasonNumber: >= 0, EpisodeNumber: >= 0 }).DistinctBy(e => (e.SeasonNumber, e.EpisodeNumber)).ToList(),
                AlternateTitles = info.AlternateTitles.ToList(),
            };
        }, ct);

    /// <summary>Messages end up in responses, Health and the log, so what the plugin says never shows the source's keys.</summary>
    private async Task<T> QueryAsync<T>(SeriesSourceConnection connection, Func<Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await CallAsync(call, ct);
        }
        catch (MetadataException ex) when (PluginFields.Redact(Descriptor.Fields, connection.Settings, ex.Message) is var message && message != ex.Message)
        {
            throw ex is MetadataNotFoundException ? new MetadataNotFoundException(message) : new MetadataException(message, ex.StatusCode);
        }
    }

    protected override Exception Failure(string message) => new MetadataException(message);

    protected override bool IsFailure(Exception ex) => ex is MetadataException;
}
