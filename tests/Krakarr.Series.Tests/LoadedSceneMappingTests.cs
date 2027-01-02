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

/// <summary>The TheXEM plugin as Krakarr loads it: it can be used and then freed.</summary>
public sealed class LoadedSceneMappingTests : IAsyncLifetime
{
    private const string Plugin = "Krakarr.SceneMapping.TheXem";

    private readonly string _config = Directory.CreateTempSubdirectory("krakarr-scene").FullName;
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private ServiceProvider _services = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SceneMappingPlugins Plugins => _services.GetRequiredService<SceneMappingPlugins>();

    private sealed class Xem : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = request.RequestUri!.PathAndQuery switch
            {
                "/map/all?id=7&origin=tvdb" => (HttpStatusCode.OK, """{"result":"success","data":[{"scene":{"season":1,"episode":13},"tvdb":{"season":2,"episode":1}}]}"""),
                "/map/names?id=7&origin=tvdb" => (HttpStatusCode.OK, """{"result":"success","data":{"all":["Scene Show"]}}"""),
                "/map/names?id=8&origin=tvdb" => (HttpStatusCode.OK, """{"result":"failure","message":"no show with the tvdb_id 8 found"}"""),
                "/map/names?id=9&origin=tvdb" => (HttpStatusCode.OK, "<html>"),
                "/map/names?id=10&origin=tvdb" => throw new HttpRequestException("Name or service not known"),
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
        services.AddKrakarrSeries();
        services.AddSingleton(new KrakarrPaths { ConfigDirectory = _config, DefaultDownloadDirectory = _config, BundledPluginsDirectory = Path.Combine(_config, "bundled") });
        services.AddHttpClient(SceneMappingHttp.ClientName).ConfigurePrimaryHttpMessageHandler(() => new Xem());
        _services = services.BuildServiceProvider();
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Database.EnsureCreatedAsync(Ct);

        var bundled = Directory.CreateDirectory(Path.Combine(_config, "bundled", "scenemapping")).FullName;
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
        Assert.Equal("TheXEM", Assert.Single(Plugins.Providers).DisplayName);
    }

    [Theory]
    [InlineData(9, "invalid response")]
    [InlineData(10, "Cannot reach TheXEM")]
    [InlineData(11, "HTTP 502")]
    public async Task Failures_are_told_apart_from_series_without_a_mapping(int tvdbId, string expected)
    {
        var provider = Assert.Single(Plugins.Providers);
        Assert.Empty(await provider.GetNamesAsync([], 8, Ct));
        Assert.Contains(expected, (await Assert.ThrowsAsync<MetadataException>(() => provider.GetNamesAsync([], tvdbId, Ct))).Message);
    }

    [Fact]
    public async Task Its_health_only_matters_while_scene_mapping_is_on()
    {
        await using var scope = _services.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
        Assert.False(await Plugins.InUseAsync(settings, Ct));
        await settings.SaveAsync(new MetadataSettings { SceneMappingProvider = "thexem" }, Ct);
        Assert.True(await Plugins.InUseAsync(settings, Ct));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<List<object>> UseAsync()
    {
        var provider = Assert.Single(Plugins.Providers);
        Assert.Null(_services.GetRequiredService<SceneMappingDirectory>().SetupProblem(provider, []));
        var mappings = await provider.GetMappingsAsync([], 7, Ct);
        Assert.Equal([new Series.SceneMapping(2, 1, 1, 13)], mappings);
        var names = await provider.GetNamesAsync([], 7, Ct);
        Assert.Equal(["Scene Show"], names);
        return [mappings, names];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static AssemblyLoadContext PluginContext() => AssemblyLoadContext.All.Single(c => c.Name == $"plugin:scenemapping:{Plugin}");
}
