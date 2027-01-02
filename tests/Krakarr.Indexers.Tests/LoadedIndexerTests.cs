using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Web;
using Krakarr.Core.Configuration;
using Krakarr.Data;
using Krakarr.Indexers.Plugins;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Indexers.Tests;

/// <summary>The Torznab plugin as Krakarr loads it: it can be used and then freed.</summary>
public sealed class LoadedIndexerTests : IAsyncLifetime
{
    private readonly string _config = Directory.CreateTempSubdirectory("krakarr-indexers").FullName;
    private readonly string _key = Guid.NewGuid().ToString("N") + "+/";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private ServiceProvider _services = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IndexerPlugins Plugins => _services.GetRequiredService<IndexerPlugins>();

    private IndexerConnection Connection(string key) => new(1, "Feed", Values.Of(("url", "https://feed.example.com"), ("apiKey", key)), [2000], [5000], "es");

    /// <summary>An indexer that repeats the key it refuses.</summary>
    private sealed class Feed(string key) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var body = (query["apikey"] == key, query["t"]) switch
            {
                (false, _) => $"<error code=\"100\" description=\"Unknown key {query["apikey"]} ({Uri.EscapeDataString(query["apikey"]!)})\" />",
                (_, "caps") => """
                    <caps><searching><search available="yes" /><movie-search available="yes" supportedParams="q,imdbid" /></searching>
                    <categories><category id="2000" name="Movies" /></categories></caps>
                    """,
                _ => """
                    <rss xmlns:torznab="http://torznab.com/schemas/2015/feed"><channel>
                    <item><title>Movie.2024.1080p.WEB-DL-GRP</title><guid>1</guid><link>https://feed.example.com/1.torrent</link><torznab:attr name="category" value="2000" /></item>
                    </channel></rss>
                    """,
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<KrakarrDbContext>(o => o.UseSqlite(_connection));
        services.AddKrakarrData();
        services.AddKrakarrIndexers();
        services.AddSingleton(new KrakarrPaths { ConfigDirectory = _config, DefaultDownloadDirectory = _config, BundledPluginsDirectory = Path.Combine(_config, "bundled") });
        services.AddHttpClient(IndexerRequests.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new Feed(_key));
        _services = services.BuildServiceProvider();
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Database.EnsureCreatedAsync(Ct);

        var bundled = Directory.CreateDirectory(Path.Combine(_config, "bundled", "indexers")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "plugins-to-load", "Krakarr.Indexers.Torznab.plugin"), Path.Combine(bundled, "Torznab.dll"));
        await Plugins.ScanAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
        Directory.Delete(_config, recursive: true);
    }

    [Fact]
    public async Task An_unloaded_type_leaves_memory_and_can_be_loaded_again()
    {
        var used = await UseAsync();
        var context = new WeakReference(PluginContext());

        Assert.True(await Plugins.UnloadAsync("Torznab", Ct));
        for (var i = 0; i < 50 && context.IsAlive; i++)
        {
            GC.GetTotalMemory(forceFullCollection: true);
            await Task.Delay(10, Ct);
        }

        Assert.False(context.IsAlive, "the plugin is still in memory");
        Assert.NotNull(used); // what it returned outlives it
        Assert.True(await Plugins.LoadAsync("Torznab", Ct));
        Assert.Equal(["Newznab", "Torznab"], Plugins.Providers.Select(p => p.DisplayName).Order());
    }

    [Fact]
    public async Task A_type_kept_after_unloading_says_so()
    {
        var type = Plugins.Providers.Single(p => p.Name == "torznab");
        Assert.True(await Plugins.UnloadAsync("Torznab", Ct));
        var failure = await Assert.ThrowsAsync<IndexerException>(() => type.SearchAsync(Connection(_key), new SearchCriteria(), Ct));
        Assert.Equal("Torznab was unloaded", failure.Message);
    }

    [Fact]
    public async Task Messages_of_an_indexer_never_show_its_key()
    {
        var type = Plugins.Providers.Single(p => p.Name == "torznab");
        var failure = await Assert.ThrowsAsync<IndexerException>(() => type.GetCapabilitiesAsync(Connection("wrong " + _key), ct: Ct));
        Assert.Equal($"Indexer error 100: Unknown key {Secrets.Mask} ({Secrets.Mask})", failure.Message);
    }

    /// <summary>Calls everything a type can do, and returns what it found.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<List<object>> UseAsync()
    {
        var found = new List<object>();
        foreach (var type in Plugins.Providers)
        {
            Assert.Equal($"{type.DisplayName} needs: URL", IndexerDirectory.Problem(type, []));
            Assert.Null(IndexerDirectory.Problem(type, Connection(_key).Settings));
            var caps = await type.GetCapabilitiesAsync(Connection(_key), refresh: true, Ct);
            Assert.Contains("imdbid", caps.MovieSearchParams);
            var releases = await type.SearchAsync(Connection(_key), new SearchCriteria { Type = SearchType.Movie, Query = "Movie 2024", AlternateTitles = [new("La película 2024", "es")] }, Ct);
            Assert.Equal([2000], Assert.Single(releases).Categories);
            found.AddRange([caps, releases]);
        }

        return found;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static AssemblyLoadContext PluginContext() => AssemblyLoadContext.All.Single(c => c.Name == "plugin:indexers:Torznab");
}
