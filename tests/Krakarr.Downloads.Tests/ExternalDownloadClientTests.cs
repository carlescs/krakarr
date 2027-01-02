using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Data;
using Krakarr.Downloads.Clients;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Krakarr.Downloads.Tests;

/// <summary>What Krakarr does for any external client, whatever its plugin. The details of it are in <see cref="QBittorrentClientTests"/>.</summary>
public sealed class ExternalDownloadClientTests : IAsyncLifetime
{
    private const string Hash = "0123456789abcdef0123456789abcdef01234567";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly FakeDownloadClient _fake = new();
    private readonly FakeDownloadClient _other = new("other");
    private readonly DownloadClientSettings _settings = new()
    {
        Client = "fake",
        Clients = new()
        {
            ["fake"] = new() { Settings = Values.Of(("url", "https://fake.test")), Category = "krakarr", SavePath = "/remote/all", RemotePathPrefix = "/remote", LocalPathPrefix = "/local" },
            ["other"] = new() { Settings = Values.Of(("url", "https://other.test")) },
        },
    };
    private FakeDirectory _directory = null!;
    private ServiceProvider _services = null!;
    private ExternalDownloadClients _clients = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ExternalDownloadClient Client => _clients.Get("fake");

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddDbContext<KrakarrDbContext>(o => o.UseSqlite(_connection));
        services.AddKrakarrData();
        _services = services.BuildServiceProvider();
        await WithDb(db => db.Database.EnsureCreatedAsync(Ct));
        await SaveAsync(_settings);
        _directory = new FakeDirectory(_fake, _other);
        _clients = new ExternalDownloadClients(_directory, _services.GetRequiredService<IServiceScopeFactory>(), new DownloadStatusFeed(new NullEventHub()), NullLogger<ExternalDownloadClients>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        _clients.Dispose();
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private async Task<T> WithDb<T>(Func<KrakarrDbContext, Task<T>> f)
    {
        using var scope = _services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KrakarrDbContext>());
    }

    private async Task SaveAsync(DownloadClientSettings settings)
    {
        using var scope = _services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(settings, Ct);
    }

    private Task<int> AddRowAsync(string client, string hash = Hash) => WithDb(db =>
    {
        db.Downloads.Add(new Download { Client = client, InfoHash = hash, Name = "Movie", SavePath = "/x", MovieId = 1, Added = DateTimeOffset.UtcNow.AddHours(-1) });
        return db.SaveChangesAsync(Ct);
    });

    private Task<Download> RowAsync() => WithDb(db => db.Downloads.AsNoTracking().SingleAsync(Ct));

    [Fact]
    public async Task Hands_a_torrent_on_with_its_hash_and_the_paths_the_client_sees()
    {
        var indexer = await WithDb(async db =>
        {
            var added = db.Indexers.Add(new Indexer { Name = "Private", BaseUrl = "https://a.test", SeedRatio = 2 }).Entity;
            await db.SaveChangesAsync(Ct);
            return added.Id;
        });

        var row = await Client.AddMagnetAsync($"magnet:?xt=urn:btih:{Hash.ToUpperInvariant()}&dn=Movie", new AddTorrentOptions { SavePath = "/local/tv", Category = "movies", Paused = true, IndexerId = indexer }, Ct);

        Assert.Equal((Hash, "Movie", "krakarr", "/remote/tv", true), (_fake.Added!.InfoHash, _fake.Added.Name, _fake.Added.Category, _fake.Added.SavePath, _fake.Added.Paused));
        Assert.Null(_fake.Added.SeedRatio); // it has no seeding limits
        Assert.Equal(("fake", Hash, "/local/tv", "krakarr"), (row.Client, row.InfoHash, row.SavePath, row.Category));

        await Client.AddMagnetAsync("magnet:?xt=urn:btih:2222222222222222222222222222222222222222", new AddTorrentOptions(), Ct);
        Assert.Equal("/remote/all", _fake.Added.SavePath);
        await Assert.ThrowsAsync<ArgumentException>(() => Client.AddMagnetAsync("nonsense", new AddTorrentOptions(), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Client.AddTorrentAsync([1, 2], new AddTorrentOptions(), Ct));
    }

    [Fact]
    public async Task Works_with_the_ids_the_client_uses()
    {
        _fake.Downloads.Add(new() { Id = "Job-7", Name = "Show", State = DownloadState.Downloading, Progress = 1, SavePath = "/remote/tv" });
        await Client.SyncAsync(_settings, Ct);

        // Downloaded, but the client isn't done with it: nothing to import yet.
        Assert.Equal(("job-7", null, "default"), ((await RowAsync()).InfoHash, (await RowAsync()).CompletedAt, (await RowAsync()).Category));
        Assert.Equal(["/local/tv/Show/e1.mkv"], (await Client.GetFilesAsync("job-7", Ct)).Select(f => f.Path));
        Assert.Equal("Fake client", (await Client.GetDetailsAsync("job-7", Ct))!.Client);
        await Client.PauseAsync("job-7");
        await Client.ResumeAsync("job-7");

        _fake.Downloads[0] = _fake.Downloads[0] with { State = DownloadState.Error };
        await Client.SyncAsync(_settings, Ct);
        Assert.Equal("Fake client reports an error", (await RowAsync()).ErrorMessage);

        await Client.RemoveAsync("job-7", deleteData: true);
        Assert.Equal(["pause Job-7", "resume Job-7", "remove Job-7 True"], _fake.Calls.Where(c => c != "list"));
        Assert.Empty(Client.GetStatuses());
        _fake.Downloads.Clear();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Client.RemoveAsync("job-7", deleteData: true));
    }

    [Fact]
    public async Task Keeps_everything_while_the_plugin_is_not_loaded()
    {
        await AddRowAsync("fake");
        _fake.Downloads.Add(new() { Id = Hash, Name = "Movie", State = DownloadState.Downloading });
        await _clients.TickAsync(Ct);
        Assert.Single(Client.GetStatuses());
        Assert.Null(Client.LastError);

        _directory.Loaded.Remove(_fake);
        Assert.Equal("its plugin isn't loaded", Client.LastError); // said at once, not only after the next sync
        await _clients.TickAsync(Ct);

        Assert.Empty(Client.GetStatuses());
        Assert.Equal(("Movie", null), ((await RowAsync()).Name, (await RowAsync()).ImportMessage));
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Client.AddMagnetAsync("magnet:?xt=urn:btih:2222222222222222222222222222222222222222", new AddTorrentOptions(), Ct));
        Assert.StartsWith("Fake client can't be used: its plugin isn't loaded", refused.Message); // its name is remembered
        await Assert.ThrowsAsync<DownloadClientException>(() => Client.RemoveAsync(Hash, deleteData: true));
        Assert.False((await Client.TestAsync(_settings, Ct)).Success);
        Assert.Equal(1, await WithDb(db => db.Downloads.CountAsync(Ct)));

        _directory.Loaded.Add(_fake);
        await _clients.TickAsync(Ct);
        Assert.Equal("Movie", Assert.Single(Client.GetStatuses()).Name);
    }

    [Fact]
    public async Task A_failing_client_is_reported_and_keeps_its_rows()
    {
        await AddRowAsync("fake");
        _fake.Failure = "no route";
        await _clients.TickAsync(Ct);

        Assert.Equal("no route", Client.LastError);
        Assert.Null((await RowAsync()).ImportMessage);

        await SaveAsync(_settings with { Clients = [] });
        await _clients.TickAsync(Ct);
        Assert.Equal("Fake client needs: URL", Client.LastError);
    }

    [Fact]
    public async Task Syncs_the_selected_client_and_those_that_own_downloads()
    {
        await _clients.TickAsync(Ct);
        Assert.Equal(["fake"], _clients.All.Select(c => c.Name));

        await AddRowAsync("other");
        _other.Downloads.Add(new() { Id = Hash, Name = "Movie" });
        await SaveAsync(_settings with { Client = DownloadClients.Embedded });
        await _clients.TickAsync(Ct);
        Assert.Equal([("fake", false), ("other", true)], _clients.All.Select(c => (c.Name, c.IsActive)).Order());
        Assert.Single(_clients.Get("other").GetStatuses());

        await WithDb(db => db.Downloads.ExecuteDeleteAsync(Ct));
        await _clients.TickAsync(Ct);
        Assert.False(_clients.Get("other").IsActive);
        Assert.Empty(_clients.Get("other").GetStatuses());
    }

    [Fact]
    public async Task A_client_that_does_not_answer_does_not_hold_up_another()
    {
        var answer = new TaskCompletionSource();
        _other.Blocked = answer.Task;
        await AddRowAsync("other");
        await _clients.TickAsync(Ct);
        await _clients.TickAsync(Ct);

        Assert.Equal(2, _fake.Calls.Count);
        Assert.Single(_other.Calls); // and isn't asked again before it answered
        answer.SetResult();
    }

    [Fact]
    public void Settings_come_back_without_secrets_and_keep_those_of_absent_clients()
    {
        var stored = _settings with
        {
            Clients = new()
            {
                ["fake"] = new() { Settings = Values.Of(("url", "https://fake.test"), ("key", "k1")) },
                ["gone"] = new() { Settings = Values.Of(("url", "https://gone.test"), ("token", "k2")) },
            },
        };
        var shown = _directory.Hide(stored);
        Assert.Equal((Secrets.Mask, Secrets.Mask, "https://fake.test"),
            (shown.Clients["fake"].Settings.Text("key"), shown.Clients["gone"].Settings.Text("token"), shown.Clients["fake"].Settings.Text("url")));

        var incoming = shown with
        {
            Client = " Fake ",
            Clients = new(shown.Clients) { ["unknown"] = new(), ["fake"] = shown.Clients["fake"] with { Category = " ", SavePath = " /d " }, ["gone"] = new() { Category = "changed" } },
        };
        var restored = _directory.Restore(incoming, stored);
        Assert.Equal(("fake", "k1", null, "/d"), (restored.Client, restored.Clients["fake"].Settings.Text("key"), restored.Clients["fake"].Category, restored.Clients["fake"].SavePath));
        Assert.Same(stored.Clients["gone"], restored.Clients["gone"]);
        Assert.False(restored.Clients.ContainsKey("unknown"));
        Assert.Null(_directory.Problem(restored));

        // A secret is only reused for the address it was saved with.
        var moved = incoming with { Clients = new() { ["fake"] = new() { Settings = Values.Of(("url", "https://evil.test"), ("key", Secrets.Mask)) } } };
        Assert.Contains("again", _directory.Problem(_directory.Restore(moved, stored)));
    }

    [Fact]
    public void Only_a_torrent_client_that_is_set_up_can_be_selected()
    {
        Assert.Null(_directory.Problem(new DownloadClientSettings()));
        Assert.Equal("Fake client needs: URL", _directory.Problem(new DownloadClientSettings { Client = "fake" }));
        Assert.Contains("no download client 'gone'", _directory.Problem(new DownloadClientSettings { Client = "gone" }));
        Assert.Null(_directory.Problem(new DownloadClientSettings { Client = "gone", Clients = new() { ["gone"] = new() } })); // only its plugin is missing

        _directory.Loaded.Add(new FakeDownloadClient("nzb") { Descriptor = new([], DownloadClientFeatures.Usenet) });
        Assert.Contains("can't download torrents", _directory.Problem(new DownloadClientSettings { Client = "nzb" }));
    }
}
