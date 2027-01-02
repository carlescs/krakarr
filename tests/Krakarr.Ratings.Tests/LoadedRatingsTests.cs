using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Metadata;
using Krakarr.Core.Plugins;
using Krakarr.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Ratings.Tests;

/// <summary>The OMDb plugin as Krakarr loads it: it can be used and then freed.</summary>
public sealed class LoadedRatingsTests : IAsyncLifetime
{
    private const string Plugin = "Krakarr.Ratings.Omdb";

    private readonly string _config = Directory.CreateTempSubdirectory("krakarr-ratings").FullName;
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly PluginValues _settings = new([KeyValuePair.Create("apiKey", JsonSerializer.SerializeToElement(Guid.NewGuid().ToString("N")))]);
    private ServiceProvider _services = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private RatingsPlugins Plugins => _services.GetRequiredService<RatingsPlugins>();

    private sealed class Omdb : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri!.Query;
            string Id(string id) => $"i={id}&";
            var (status, body) = query switch
            {
                _ when query.Contains(Id("tt0000001")) => (HttpStatusCode.OK, """{"Response":"True","imdbRating":"8.7","imdbVotes":"1,234","Metascore":"N/A","Rated":"Not Rated","Ratings":[{"Source":"Rotten Tomatoes","Value":"83%"},{"Source":"Metacritic","Value":"73/100"}],"tomatoURL":"https://tomatoes.example.com/m/x"}"""),
                _ when query.Contains(Id("tt0000002")) => (HttpStatusCode.OK, """{"Response":"False","Error":"Movie not found!"}"""),
                _ when query.Contains(Id("tt0000003")) => (HttpStatusCode.OK, """{"Response":"False","Error":"Request limit reached!"}"""),
                _ when query.Contains(Id("tt0000004")) => (HttpStatusCode.Unauthorized, "{}"),
                _ when query.Contains(Id("tt0000005")) => (HttpStatusCode.OK, """{"Response":"False","Error":"Something odd"}"""),
                _ when query.Contains(Id("tt0000006")) => (HttpStatusCode.OK, "<html>"),
                _ when query.Contains(Id("tt0000007")) => throw new HttpRequestException("Name or service not known"),
                _ => (HttpStatusCode.BadGateway, ""),
            };
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddDbContext<KrakarrDbContext>(o => o.UseSqlite(_connection));
        services.AddKrakarrData();
        services.AddKrakarrRatings();
        services.AddSingleton(new KrakarrPaths { ConfigDirectory = _config, DefaultDownloadDirectory = _config, BundledPluginsDirectory = Path.Combine(_config, "bundled") });
        services.AddHttpClient(RatingsModule.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new Omdb());
        _services = services.BuildServiceProvider();
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Database.EnsureCreatedAsync(Ct);

        var bundled = Directory.CreateDirectory(Path.Combine(_config, "bundled", "ratings")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "plugins-to-load", $"{Plugin}.plugin"), Path.Combine(bundled, $"{Plugin}.dll"));
        await Plugins.ScanAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
        Directory.Delete(_config, recursive: true);
    }

    [Fact]
    public async Task An_unloaded_provider_leaves_memory_and_can_be_loaded_again()
    {
        var used = await UseAsync();
        var context = new WeakReference(PluginContext());

        Assert.True(await Plugins.UnloadAsync(Plugin, Ct));
        for (var i = 0; i < 50 && context.IsAlive; i++)
        {
            GC.GetTotalMemory(forceFullCollection: true);
            await Task.Delay(10, Ct);
        }

        Assert.False(context.IsAlive, "the plugin is still in memory");
        Assert.NotNull(used); // what it returned outlives it
        Assert.True(await Plugins.LoadAsync(Plugin, Ct));
        Assert.Equal("OMDb", Assert.Single(Plugins.Providers).DisplayName);
    }

    [Theory]
    [InlineData("tt0000002", RatingsOutcome.NotFound)]
    [InlineData("tt0000003", RatingsOutcome.Refused)]
    [InlineData("tt0000004", RatingsOutcome.Refused)]
    public async Task Unknown_titles_and_a_used_up_quota_are_told_apart(string imdbId, RatingsOutcome expected) =>
        Assert.Equal(new RatingsLookup(expected), await Assert.Single(Plugins.Providers).LookupAsync(_settings, imdbId, Ct));

    [Theory]
    [InlineData("tt0000005", "Something odd")]
    [InlineData("tt0000006", "can't be read")]
    [InlineData("tt0000007", "can't be read")]
    [InlineData("tt0000008", "HTTP 502")]
    public async Task Anything_else_is_a_failure(string imdbId, string expected)
    {
        var failure = await Assert.ThrowsAsync<MetadataException>(() => Assert.Single(Plugins.Providers).LookupAsync(_settings, imdbId, Ct));
        Assert.Contains(expected, failure.Message);
    }

    [Fact]
    public async Task Its_health_only_matters_while_ratings_are_on()
    {
        await using var scope = _services.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
        Assert.False(await Plugins.InUseAsync(settings, Ct));
        await settings.SaveAsync(new MetadataSettings { RatingsProvider = "omdb" }, Ct);
        Assert.True(await Plugins.InUseAsync(settings, Ct));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<RatingsInfo> UseAsync()
    {
        var provider = Assert.Single(Plugins.Providers);
        var directory = _services.GetRequiredService<RatingsDirectory>();
        Assert.Equal("OMDb needs: API key", directory.SetupProblem(provider, []));
        Assert.Null(directory.SetupProblem(provider, _settings));
        var found = await provider.LookupAsync(_settings, "tt0000001", Ct);
        Assert.Equal(new RatingsLookup(RatingsOutcome.Found, new RatingsInfo(8.7, 1234, 83, 73, null)), found);
        return found.Info!;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static AssemblyLoadContext PluginContext() => AssemblyLoadContext.All.Single(c => c.Name == $"plugin:ratings:{Plugin}");
}
