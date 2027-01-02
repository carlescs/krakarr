using Krakarr.Core.Configuration;
using Krakarr.Core.Metadata;
using Krakarr.Data;

namespace Krakarr.Series.Tests;

public class SeriesMetadataTests
{
    private sealed class Settings(MetadataSettings meta) : ISettingsService
    {
        public Task<T> GetAsync<T>(CancellationToken ct = default) where T : class, ISettingsSection, new() => Task.FromResult(meta as T ?? new T());
        public Task SaveAsync<T>(T value, CancellationToken ct = default) where T : class, ISettingsSection, new() => Task.CompletedTask;
    }

    private sealed class Tmdb : ITmdbTvClient
    {
        public List<string> Calls { get; } = [];
        public Task<IReadOnlyList<SeriesLookup>> SearchAsync(string query, CancellationToken ct = default)
        {
            Calls.Add("search");
            return Task.FromResult<IReadOnlyList<SeriesLookup>>([new SeriesLookup { TmdbId = 1396, Title = "Breaking Bad" }]);
        }

        public Task<SeriesInfo> GetSeriesAsync(int tmdbId, CancellationToken ct = default)
        {
            Calls.Add($"get {tmdbId}");
            return Task.FromResult(new SeriesInfo { TmdbId = tmdbId, Title = "TMDB" });
        }

        public Task<SeriesLookup?> FindByTvdbAsync(int tvdbId, CancellationToken ct = default) =>
            Task.FromResult(tvdbId == 81189 ? new SeriesLookup { TmdbId = 1396, Title = "Breaking Bad" } : null);

        public Task<int?> GetTvdbIdAsync(int tmdbId, CancellationToken ct = default) => Task.FromResult<int?>(tmdbId == 1396 ? 81189 : null);
    }

    private static (SeriesMetadata Metadata, Tmdb Tmdb, FakeSource Tvdb, FakeSourceDirectory Sources) Create(MetadataSettings settings)
    {
        var tmdb = new Tmdb();
        var tvdb = new FakeSource();
        var sources = new FakeSourceDirectory(tvdb);
        return (new SeriesMetadata(new Settings(settings), tmdb, sources), tmdb, tvdb, sources);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Defaults_to_tmdb()
    {
        var (metadata, tmdb, tvdb, _) = Create(new MetadataSettings());
        await metadata.SearchAsync("breaking", Ct);
        Assert.Equal(["search"], tmdb.Calls);
        Assert.Empty(tvdb.Calls);
        Assert.False(await metadata.UsesTvdbOrderAsync(Ct));
    }

    [Fact]
    public async Task Uses_the_selected_source()
    {
        var (metadata, tmdb, tvdb, _) = Create(Values.FromTvdb() with { Language = "es-ES" });
        var r = Assert.Single(await metadata.SearchAsync("breaking", Ct));
        Assert.Equal(81189, r.TvdbId);
        Assert.Equal(["search breaking es-ES"], tvdb.Calls);
        Assert.Empty(tmdb.Calls);
        Assert.True(await metadata.UsesTvdbOrderAsync(Ct));
    }

    [Fact]
    public async Task Tmdb_source_resolves_a_tvdb_id()
    {
        var (metadata, tmdb, _, _) = Create(new MetadataSettings());
        var info = await metadata.GetSeriesAsync(new SeriesIds(null, 81189), Ct);
        Assert.Equal(["get 1396"], tmdb.Calls);
        Assert.Equal(81189, info.TvdbId); // carried over when TMDB lacks it
        await Assert.ThrowsAsync<MetadataException>(() => metadata.GetSeriesAsync(new SeriesIds(null, 5), Ct));
    }

    [Fact]
    public async Task A_source_by_tvdb_id_resolves_a_tmdb_id()
    {
        var (metadata, _, tvdb, _) = Create(Values.FromTvdb());
        var info = await metadata.GetSeriesAsync(new SeriesIds(1396, null), Ct);
        Assert.Equal(["get 81189"], tvdb.Calls);
        Assert.Equal(1396, info.TmdbId);
        await Assert.ThrowsAsync<MetadataException>(() => metadata.GetSeriesAsync(new SeriesIds(7, null), Ct));
        await Assert.ThrowsAsync<MetadataException>(() => metadata.GetSeriesAsync(new SeriesIds(null, null), Ct));
    }

    [Fact]
    public async Task A_source_that_is_not_loaded_is_an_error_and_never_falls_back_to_tmdb()
    {
        var (metadata, tmdb, _, sources) = Create(Values.FromTvdb());
        sources.Loaded.Clear();
        var error = await Assert.ThrowsAsync<MetadataException>(() => metadata.GetSeriesAsync(new SeriesIds(1396, 81189), Ct));
        Assert.Contains("its plugin isn't loaded", error.Message);
        await Assert.ThrowsAsync<MetadataException>(() => metadata.SearchAsync("breaking", Ct));
        Assert.Empty(tmdb.Calls);
    }
}
