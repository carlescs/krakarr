using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Plugins;

namespace Krakarr.Series.Tests;

/// <summary>The sources a test has, without plugins. Taking one away is what unloading its plugin does.</summary>
public sealed class FakeSourceDirectory(params ISeriesMetadataSource[] sources) : SeriesSourceDirectory(null)
{
    public List<ISeriesMetadataSource> Loaded { get; } = [.. sources];
    public override IReadOnlyList<ISeriesMetadataSource> Providers => Loaded;
}

/// <summary>The scene mapping providers a test has, without plugins.</summary>
public sealed class FakeSceneMappingDirectory(params ISceneMappingProvider[] providers) : SceneMappingDirectory(null)
{
    public List<ISceneMappingProvider> Loaded { get; } = [.. providers];
    public override IReadOnlyList<ISceneMappingProvider> Providers => Loaded;
}

/// <summary>A source that knows shows by their TheTVDB id, as the plugin for it does, and needs a key.</summary>
public class FakeSource : ISeriesMetadataSource
{
    public const string SourceName = "tvdb";

    public List<string> Calls { get; } = [];
    public Exception? Failure { get; set; }
    /// <summary>What it knows about a show, by id.</summary>
    public Func<int, SeriesInfo> Shows { get; set; } = id => new SeriesInfo { TvdbId = id, Title = "TVDB" };

    public string Name => SourceName;
    public string DisplayName => "TheTVDB";
    public SeriesSourceDescriptor Descriptor { get; init; } = new(
        [new PluginField { Key = "apiKey", Label = "API key", Type = PluginFieldType.Secret, Required = true }, new PluginField { Key = "pin", Label = "PIN", Type = PluginFieldType.Secret }],
        SeriesIdKind.Tvdb, TvdbOrder: true);

    public Task TestAsync(SeriesSourceConnection connection, CancellationToken ct = default) => Answer($"test {connection.Settings.Text("apiKey")}", true);

    public Task<IReadOnlyList<SeriesLookup>> SearchAsync(SeriesSourceConnection connection, string query, CancellationToken ct = default) =>
        Answer<IReadOnlyList<SeriesLookup>>($"search {query} {connection.Language}", [new SeriesLookup { TvdbId = 81189, Title = "Breaking Bad" }]);

    public Task<SeriesInfo> GetSeriesAsync(SeriesSourceConnection connection, int id, CancellationToken ct = default) => Answer($"get {id}", Shows(id));

    private Task<T> Answer<T>(string call, T answer)
    {
        Calls.Add(call);
        return Failure is null ? Task.FromResult(answer) : Task.FromException<T>(Failure);
    }
}

internal static class Values
{
    public static PluginValues Of(params (string Key, object? Value)[] values) =>
        new(values.Select(v => KeyValuePair.Create(v.Key, JsonSerializer.SerializeToElement(v.Value))));

    /// <summary>Settings with <see cref="FakeSource"/> as the source.</summary>
    public static MetadataSettings FromTvdb(params (string Key, object? Value)[] values) =>
        new() { SeriesSource = FakeSource.SourceName, SeriesSources = new() { [FakeSource.SourceName] = Of(values) } };
}
