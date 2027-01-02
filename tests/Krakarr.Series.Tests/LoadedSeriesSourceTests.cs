using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Krakarr.Core.Configuration;
using Krakarr.Core.Metadata;
using Krakarr.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Series.Tests;

/// <summary>The TheTVDB plugin as Krakarr loads it: it can be used and then freed.</summary>
public sealed class LoadedSeriesSourceTests : IAsyncLifetime
{
    private readonly string _config = Directory.CreateTempSubdirectory("krakarr-series").FullName;
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly SeriesSourceConnection _source = new(Values.Of(("apiKey", Guid.NewGuid().ToString("N"))), "es-ES");
    private ServiceProvider _services = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SeriesSourcePlugins Plugins => _services.GetRequiredService<SeriesSourcePlugins>();

    private sealed class Tvdb : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.RequestUri!.AbsolutePath switch
            {
                "/v4/login" => """{"data":{"token":"tok"}}""",
                "/v4/search" => """{"data":[{"tvdb_id":"81189","name":"Breaking Bad"},{"tvdb_id":"-1","name":"Nothing"}]}""",
                "/v4/series/81189/extended" => """{"data":{"id":81189,"name":"Breaking Bad","aliases":[{"language":"spa","name":"Metástasis"}]}}""",
                "/v4/series/81189/episodes/default/spa" => """{"data":{"episodes":[{"id":1,"seasonNumber":1,"number":1},{"id":2,"seasonNumber":1,"number":1}]}}""",
                _ => null,
            };
            return Task.FromResult(body is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync(Ct);
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddDbContext<KrakarrDbContext>(o => o.UseSqlite(_connection));
        services.AddKrakarrData();
        services.AddKrakarrSeries();
        services.AddSingleton(new KrakarrPaths { ConfigDirectory = _config, DefaultDownloadDirectory = _config, BundledPluginsDirectory = Path.Combine(_config, "bundled") });
        services.AddHttpClient(SeriesSourceTools.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new Tvdb());
        _services = services.BuildServiceProvider();
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Database.EnsureCreatedAsync(Ct);

        var bundled = Directory.CreateDirectory(Path.Combine(_config, "bundled", "series")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "plugins-to-load", "Krakarr.Series.Tvdb.plugin"), Path.Combine(bundled, "Tvdb.dll"));
        await Plugins.ScanAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
        Directory.Delete(_config, recursive: true);
    }

    [Fact]
    public async Task An_unloaded_source_leaves_memory_and_can_be_loaded_again()
    {
        var used = await UseAsync();
        var context = new WeakReference(PluginContext());

        Assert.True(await Plugins.UnloadAsync("Tvdb", Ct));
        for (var i = 0; i < 50 && context.IsAlive; i++)
        {
            GC.GetTotalMemory(forceFullCollection: true);
            await Task.Delay(10, Ct);
        }

        Assert.False(context.IsAlive, "the plugin is still in memory");
        Assert.NotNull(used); // what it returned outlives it
        Assert.True(await Plugins.LoadAsync("Tvdb", Ct));
        Assert.Equal("TheTVDB", Assert.Single(Plugins.Providers).DisplayName);
    }

    [Fact]
    public async Task A_source_kept_after_unloading_says_so()
    {
        var source = Assert.Single(Plugins.Providers);
        Assert.True(await Plugins.UnloadAsync("Tvdb", Ct));
        var failure = await Assert.ThrowsAsync<MetadataException>(() => source.GetSeriesAsync(_source, 81189, Ct));
        Assert.Equal("TheTVDB was unloaded", failure.Message);
    }

    [Fact]
    public async Task Its_health_only_matters_while_another_source_than_tmdb_is_selected()
    {
        await using var scope = _services.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
        Assert.False(await Plugins.InUseAsync(settings, Ct));
        await settings.SaveAsync(Values.FromTvdb(), Ct);
        Assert.True(await Plugins.InUseAsync(settings, Ct));
        Assert.Equal(("series metadata", "/settings/metadata"), (Plugins.Label, Plugins.SettingsLink));
    }

    /// <summary>Calls everything a source can do, and returns what it found.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<List<object>> UseAsync()
    {
        var source = Assert.Single(Plugins.Providers);
        var directory = _services.GetRequiredService<SeriesSourceDirectory>();
        Assert.Equal("TheTVDB needs: API key", directory.SetupProblem(source, []));
        Assert.Null(directory.SetupProblem(source, _source.Settings));
        await source.TestAsync(_source, Ct);
        var results = await source.SearchAsync(_source, "breaking", Ct);
        Assert.Equal(81189, Assert.Single(results).TvdbId);
        var info = await source.GetSeriesAsync(_source, 81189, Ct);
        Assert.Equal(1, Assert.Single(info.Episodes).TvdbId); // the same episode twice counts once
        Assert.Contains(info.AlternateTitles, t => t is { Title: "Metástasis", Language: "es" });
        return [results, info];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static AssemblyLoadContext PluginContext() => AssemblyLoadContext.All.Single(c => c.Name == "plugin:series:Tvdb");
}
