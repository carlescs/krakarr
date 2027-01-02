using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Krakarr.Core.Configuration;
using Krakarr.Core.Plugins;
using Krakarr.Data;
using Krakarr.MediaServers.Plugins;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.MediaServers.Tests;

/// <summary>The plugins as Krakarr loads them: each of them can be used and then freed.</summary>
public sealed class LoadedMediaServerTests : IAsyncLifetime
{
    private readonly string _config = Directory.CreateTempSubdirectory("krakarr-mediaservers").FullName;
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly FakeMediaServer _http = new();
    private ServiceProvider _services = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private MediaServerPlugins Plugins => _services.GetRequiredService<MediaServerPlugins>();

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<KrakarrDbContext>(o => o.UseSqlite(_connection));
        services.AddKrakarrMediaServers();
        services.AddSingleton<SettingsCache>();
        services.AddScoped<ISettingsService, SettingsService>();
        services.AddSingleton(new KrakarrPaths { ConfigDirectory = _config, DefaultDownloadDirectory = _config, BundledPluginsDirectory = Path.Combine(_config, "bundled") });
        services.AddHttpClient(HttpMediaServer.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _http);
        _services = services.BuildServiceProvider();
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Database.EnsureCreatedAsync(Ct);

        var bundled = Directory.CreateDirectory(Path.Combine(_config, "bundled", "mediaservers")).FullName;
        foreach (var name in new[] { "Jellyfin", "Emby", "Plex" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, "plugins-to-load", $"Krakarr.MediaServers.{name}.plugin"), Path.Combine(bundled, name + ".dll"));
        await Plugins.ScanAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
        Directory.Delete(_config, recursive: true);
    }

    [Theory]
    [InlineData("Jellyfin")]
    [InlineData("Emby")]
    [InlineData("Plex")]
    public async Task An_unloaded_server_leaves_memory_and_can_be_loaded_again(string name)
    {
        _http.Respond = Answer;
        var used = await UseAsync(name);
        var context = new WeakReference(PluginContext(name));

        Assert.True(await Plugins.UnloadAsync(name, Ct));
        for (var i = 0; i < 50 && context.IsAlive; i++)
        {
            GC.GetTotalMemory(forceFullCollection: true);
            await Task.Delay(10, Ct);
        }

        Assert.False(context.IsAlive, "the plugin is still in memory");
        Assert.NotNull(used); // what it returned outlives it
        Assert.True(await Plugins.LoadAsync(name, Ct));
        Assert.Contains(Plugins.Providers, p => p.DisplayName == name);
    }

    [Fact]
    public async Task A_server_kept_after_unloading_says_so()
    {
        var server = Plugins.Providers.Single(p => p.Name == "plex");
        Assert.True(await Plugins.UnloadAsync("Plex", Ct));
        var failure = await Assert.ThrowsAsync<MediaServerException>(() => server.RefreshAsync([], new([], true), Ct));
        Assert.Equal("Plex was unloaded", failure.Message);
    }

    /// <summary>Calls everything a server can do, and returns what it found.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<List<object>> UseAsync(string name)
    {
        var server = Plugins.Providers.Single(p => p.DisplayName == name);
        var account = server.Descriptor.Features.HasFlag(MediaServerFeatures.Accounts) ? "u1" : null;
        PluginValues settings = Values.Of(("url", "https://server"), (name == "Plex" ? "token" : "apiKey", "key"));
        Assert.Null(MediaServerDirectory.Problem(server, settings));

        Assert.True((await server.TestAsync(settings, Ct)).Success);
        await server.RefreshAsync(settings, new(["/movies/Dune"], false), Ct);
        var show = await server.FindAsync(settings, new(MediaServerTitleKind.Series, "Show", null, 2020, null, 7, null), account, Ct);
        Assert.NotNull(show);
        var episodes = await server.EpisodesAsync(settings, show, null, account, Ct);
        Assert.Single(episodes);
        var recent = await server.RecentlyPlayedAsync(settings, account, 10, Ct);
        Assert.Equal((1, 2), (Assert.Single(recent).SeasonNumber, recent[0].EpisodeNumber));
        var accounts = await server.AccountsAsync(settings, Ct);
        Assert.Equal(account is null ? 0 : 1, accounts.Count);
        Assert.Equal(name == "Jellyfin", server.LinkTo(settings, show) is not null);
        return [show, episodes, recent, accounts];
    }

    private static HttpResponseMessage? Answer(FakeMediaServer.Call call)
    {
        var path = call.PathAndQuery;
        const string Show = """{"Id":"s","Name":"Show","ProviderIds":{"Tvdb":"7"}}""";
        const string Episode = """{"Id":"e","Type":"Episode","SeriesId":"s","ParentIndexNumber":1,"IndexNumber":2,"UserData":{"Played":true,"LastPlayedDate":"2026-11-03T20:00:00Z"}}""";
        if (call.Method == HttpMethod.Post || path.Contains("/refresh", StringComparison.Ordinal)) return new HttpResponseMessage(System.Net.HttpStatusCode.NoContent);
        return path switch
        {
            "/System/Info" => FakeMediaServer.Json("""{"ServerName":"Den","Version":"1"}"""),
            "/Users" => FakeMediaServer.Json("""[{"Id":"u1","Name":"Anna"}]"""),
            _ when path.Contains("/Episodes", StringComparison.Ordinal) || path.Contains("SortBy=DatePlayed", StringComparison.Ordinal) => FakeMediaServer.Json($$"""{"Items":[{{Episode}}]}"""),
            _ when path.StartsWith("/Items", StringComparison.Ordinal) => FakeMediaServer.Json($$"""{"Items":[{{Show}}]}"""),
            "/library/sections" => FakeMediaServer.Xml("""<MediaContainer><Directory key="1" type="show"><Location path="/movies" /></Directory></MediaContainer>"""),
            _ when path.Contains("/allLeaves", StringComparison.Ordinal) => FakeMediaServer.Xml("""<MediaContainer><Video ratingKey="e" parentIndex="1" index="2" /></MediaContainer>"""),
            _ when path.StartsWith("/status", StringComparison.Ordinal) =>
                FakeMediaServer.Xml("""<MediaContainer><Video type="episode" grandparentKey="/library/metadata/s" parentIndex="1" index="2" viewedAt="1700000000" /></MediaContainer>"""),
            _ => FakeMediaServer.Xml("""<MediaContainer><Directory ratingKey="s" title="Show"><Guid id="tvdb://7" /></Directory></MediaContainer>"""),
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static AssemblyLoadContext PluginContext(string name) =>
        AssemblyLoadContext.All.Single(c => c.Name == "plugin:mediaservers:" + name && c.Assemblies.Any(a => a.GetName().Name == "Krakarr.MediaServers." + name));
}
