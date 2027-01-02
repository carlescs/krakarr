using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Downloads.Clients;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Downloads.Tests;

/// <summary>The qBittorrent plugin as Krakarr loads it: it can be used and then freed.</summary>
public sealed class LoadedDownloadClientTests : IAsyncLifetime
{
    private const string Hash = "0123456789abcdef0123456789abcdef01234567";
    private readonly string _config = Directory.CreateTempSubdirectory("krakarr-downloads").FullName;
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly FakeQBittorrent _http = new();
    private ServiceProvider _services = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DownloadClientPlugins Plugins => _services.GetRequiredService<DownloadClientPlugins>();

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<KrakarrDbContext>(o => o.UseSqlite(_connection));
        services.AddKrakarrData();
        services.AddKrakarrDownloads();
        services.AddSingleton(new KrakarrPaths { ConfigDirectory = _config, DefaultDownloadDirectory = _config, BundledPluginsDirectory = Path.Combine(_config, "bundled") });
        services.AddHttpClient(DownloadClientHttp.ClientName).ConfigurePrimaryHttpMessageHandler(() => _http);
        _services = services.BuildServiceProvider();
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Database.EnsureCreatedAsync(Ct);

        var bundled = Directory.CreateDirectory(Path.Combine(_config, "bundled", "downloads")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "plugins-to-load", "Krakarr.Downloads.QBittorrent.plugin"), Path.Combine(bundled, "QBittorrent.dll"));
        await Plugins.ScanAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
        Directory.Delete(_config, recursive: true);
    }

    [Fact]
    public async Task An_unloaded_client_leaves_memory_and_can_be_loaded_again()
    {
        var used = await UseAsync();
        var context = new WeakReference(PluginContext());

        Assert.True(await Plugins.UnloadAsync("QBittorrent", Ct));
        for (var i = 0; i < 50 && context.IsAlive; i++)
        {
            GC.GetTotalMemory(forceFullCollection: true);
            await Task.Delay(10, Ct);
        }

        Assert.False(context.IsAlive, "the plugin is still in memory");
        Assert.NotNull(used); // what it returned outlives it
        Assert.True(await Plugins.LoadAsync("QBittorrent", Ct));
        Assert.Equal("qBittorrent", Assert.Single(Plugins.Providers).DisplayName);
    }

    [Fact]
    public async Task A_client_kept_after_unloading_says_so()
    {
        var client = Assert.Single(Plugins.Providers);
        Assert.True(await Plugins.UnloadAsync("QBittorrent", Ct));
        var failure = await Assert.ThrowsAsync<DownloadClientException>(() => client.PauseAsync([], Hash, Ct));
        Assert.Equal("qBittorrent was unloaded", failure.Message);
        Assert.Null(client.Scope([]));
    }

    /// <summary>Calls everything a client can do, and returns what it found.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<List<object>> UseAsync()
    {
        var client = Assert.Single(Plugins.Providers);
        var settings = Values.Of(("url", "https://qbt.local"), ("username", "admin"), ("password", _http.Password), ("tag", "krakarr"));
        Assert.Null(DownloadClientDirectory.Problem(client, settings));
        Assert.Equal("The tag can't contain a comma", DownloadClientDirectory.Problem(client, Values.Of(("url", "https://qbt.local"), ("tag", "a,b"))));
        Assert.Equal("tag krakarr", client.Scope(settings));

        Assert.True((await client.TestAsync(settings, Ct)).Success);
        await client.AddAsync(settings, new NewDownload { Name = "Movie", InfoHash = Hash, File = [1], Category = "movies", Paused = true }, Ct);
        _http.Torrents.Add(new(Hash, "Movie", "krakarr", Progress: 0.5));
        _http.Torrents.Add(new("ffffffffffffffffffffffffffffffffffffffff", "Not ours", "linux"));
        var downloads = await client.ListAsync(settings, Ct);
        Assert.Equal((Hash, DownloadState.Downloading), (Assert.Single(downloads).Id, downloads[0].State));
        await client.PauseAsync(settings, Hash, Ct);
        await client.ResumeAsync(settings, Hash, Ct);
        var files = await client.FilesAsync(settings, Hash, Ct);
        Assert.Equal(2, files.Count);
        var details = await client.DetailsAsync(settings, Hash, new TorrentStatus { InfoHash = Hash, Name = "Movie", Category = "", SavePath = "" }, Ct);
        Assert.Equal("qBittorrent v4.6.3", details!.Client);
        await client.RemoveAsync(settings, Hash, deleteData: false, Ct);
        Assert.Empty(await client.ListAsync(settings, Ct));
        return [downloads, files, details];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static AssemblyLoadContext PluginContext() => AssemblyLoadContext.All.Single(c => c.Name == "plugin:downloads:QBittorrent");
}
