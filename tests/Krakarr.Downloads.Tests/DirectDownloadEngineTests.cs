using System.Net;
using System.Security.Cryptography;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Health;
using Krakarr.Data;
using Krakarr.Downloads.Direct;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Krakarr.Downloads.Tests;

public sealed class DirectDownloadEngineTests : IAsyncLifetime
{
    private const int Size = 3 * 1024 * 1024 + 123;
    private static readonly DirectTransferOptions Fast = new()
    {
        TickInterval = TimeSpan.FromMilliseconds(50),
        RetryDelay = TimeSpan.FromMilliseconds(20),
        CheckpointInterval = TimeSpan.FromMilliseconds(100),
        IdleTimeout = TimeSpan.FromSeconds(2),
        ResponseTimeout = TimeSpan.FromSeconds(5),
        MinSegmentBytes = 256 * 1024,
        RunDelays = [TimeSpan.FromMilliseconds(100)],
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "krakarr-direct-tests-" + Guid.NewGuid().ToString("N"));
    private readonly SpaceProbe _space = new();
    private ServiceProvider _services = null!;
    private KrakarrPaths _paths = null!;
    private FakeFileServer _server = null!;
    private DirectDownloadEngine _engine = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Folder => Path.Combine(_paths.DefaultDownloadDirectory, "manual");

    public async ValueTask InitializeAsync()
    {
        // A file, not a shared in-memory connection: runs store their progress while the test reads.
        Directory.CreateDirectory(_root);
        var services = new ServiceCollection();
        services.AddDbContext<KrakarrDbContext>(o => o.UseSqlite($"Data Source={Path.Combine(_root, "test.db")};Pooling=False"));
        services.AddKrakarrData();
        // The real handler, but for the address check: the test server is on loopback.
        services.AddHttpClient(DirectDownloadEngine.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() =>
            {
                var handler = DirectAddressGuard.CreateHandler();
                handler.ConnectCallback = null;
                handler.UseProxy = false;
                return handler;
            });
        _services = services.BuildServiceProvider();
        _paths = new KrakarrPaths { ConfigDirectory = Path.Combine(_root, "config"), DefaultDownloadDirectory = Path.Combine(_root, "downloads") };
        _paths.EnsureCreated();
        using (var scope = _services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Database.EnsureCreatedAsync(Ct);
        }

        _server = await FakeFileServer.StartAsync(Size);
        _engine = await StartEngineAsync(Fast);
    }

    public async ValueTask DisposeAsync()
    {
        await _engine.StopAsync(CancellationToken.None);
        _engine.Dispose();
        await _server.DisposeAsync();
        await _services.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private async Task<DirectDownloadEngine> StartEngineAsync(DirectTransferOptions options)
    {
        var engine = new DirectDownloadEngine(_services.GetRequiredService<IServiceScopeFactory>(), _paths, _services.GetRequiredService<SettingsCache>(),
            new DownloadStatusFeed(new NullEventHub()), _services.GetRequiredService<IHttpClientFactory>(), _space, TimeProvider.System,
            NullLogger<DirectDownloadEngine>.Instance, transferOptions: options);
        await engine.StartAsync(Ct);
        return engine;
    }

    private async Task RestartEngineAsync(DirectTransferOptions? options = null)
    {
        await _engine.StopAsync(Ct);
        _engine.Dispose();
        _engine = await StartEngineAsync(options ?? Fast);
    }

    private Task<Download> AddAsync(string path = "/Some.Movie.2020.1080p.mkv", int connections = 1, string? checksum = null, string? fileName = null, AddTorrentOptions? options = null) =>
        _engine.AddAsync(new DirectDownloadRequest(_server.Url + path, connections, fileName, checksum), options ?? new AddTorrentOptions { Category = "manual" }, Ct);

    private async Task<TorrentStatus> WaitForAsync(string hash, Func<TorrentStatus, bool> condition)
    {
        for (var i = 0; i < 1000; i++)
        {
            if (_engine.GetStatuses().FirstOrDefault(s => s.InfoHash == hash) is { } status && condition(status)) return status;
            await Task.Delay(20, Ct);
        }

        var last = _engine.GetStatuses().FirstOrDefault(s => s.InfoHash == hash);
        throw new TimeoutException($"Still {last?.State} at {last?.Progress}%: {last?.ErrorMessage}");
    }

    private async Task<string> CompletedFileAsync(Download download)
    {
        await WaitForAsync(download.InfoHash, s => s.State == DownloadState.Completed);
        return Assert.Single(await _engine.GetFilesAsync(download.InfoHash, Ct)).Path;
    }

    private async Task<T> WithDb<T>(Func<KrakarrDbContext, Task<T>> query)
    {
        using var scope = _services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<KrakarrDbContext>());
    }

    private async Task AssertContentAsync(string path) =>
        Assert.True((await File.ReadAllBytesAsync(path, Ct)).SequenceEqual(_server.Content), "The file differs from the one on the server");

    // ---- Downloading ----

    [Fact]
    public async Task One_connection_is_used_unless_more_are_asked_for()
    {
        var download = await AddAsync();
        var path = await CompletedFileAsync(download);

        Assert.Equal(Path.Combine(Folder, "Some.Movie.2020.1080p.mkv"), path);
        await AssertContentAsync(path);
        Assert.Equal(1, _server.PeakConnections);
        Assert.Equal(["Some.Movie.2020.1080p.mkv"], Directory.GetFiles(Folder).Select(Path.GetFileName));
        var row = await WithDb(db => db.Downloads.SingleAsync(d => d.InfoHash == download.InfoHash, Ct));
        for (var i = 0; row.CompletedAt is null && i < 100; i++)
        {
            await Task.Delay(20, Ct);
            row = await WithDb(db => db.Downloads.SingleAsync(d => d.InfoHash == download.InfoHash, Ct));
        }

        Assert.Equal((DownloadClients.Direct, DownloadState.Completed, Size), (row.Client, row.State, row.Size));
        Assert.NotNull(row.CompletedAt); // what the importers wait for
    }

    [Fact]
    public async Task Several_connections_fetch_parts_of_the_file_at_once()
    {
        _server.Delay = TimeSpan.FromMilliseconds(5);
        var path = await CompletedFileAsync(await AddAsync(connections: 4, checksum: Convert.ToHexString(SHA256.HashData(_server.Content))));

        await AssertContentAsync(path);
        Assert.Equal(4, _server.PeakConnections);
        Assert.True(_server.BytesSent < Size * 1.5, "Parts were fetched more than once");
    }

    [Fact]
    public async Task A_finished_connection_takes_over_part_of_a_slow_ones_range()
    {
        _server.Intercept = async http =>
        {
            // The first quarter crawls; the others finish at once.
            if (http.Request.Headers.Range.ToString().StartsWith("bytes=0-", StringComparison.Ordinal) && http.Request.Headers.Range != "bytes=0-0") await Task.Delay(700, http.RequestAborted);
            return false;
        };
        var path = await CompletedFileAsync(await AddAsync(connections: 4));

        await AssertContentAsync(path);
        Assert.True(_server.Requests.Count > 5, "No range was split"); // probe + 4 planned ranges
    }

    [Fact]
    public async Task Servers_without_ranges_send_the_file_over_one_connection()
    {
        _server.Ranges = false;
        var path = await CompletedFileAsync(await AddAsync(connections: 8));
        await AssertContentAsync(path);
        Assert.Equal(1, _server.PeakConnections);
    }

    [Fact]
    public async Task A_file_of_unknown_size_is_read_to_its_end()
    {
        (_server.Ranges, _server.SendLength) = (false, false);
        var download = await AddAsync(connections: 4);
        Assert.Equal(0, download.Size);
        await AssertContentAsync(await CompletedFileAsync(download));
        Assert.Equal(Size, _engine.GetStatuses().Single().Size);
    }

    [Fact]
    public async Task An_empty_file_is_a_file_too()
    {
        _server.Content = [];
        Assert.Equal(0, new FileInfo(await CompletedFileAsync(await AddAsync(connections: 4))).Length);
    }

    // ---- Trouble ----

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Dropped_connections_go_on_where_they_stopped(int connections)
    {
        _server.DropAfter = 200 * 1024;
        var path = await CompletedFileAsync(await AddAsync(connections: connections));
        await AssertContentAsync(path);
        Assert.True(_server.BytesSent < Size * 1.5, $"{_server.BytesSent} bytes sent for a file of {Size}");
    }

    [Fact]
    public async Task Fewer_connections_are_used_when_the_server_refuses_more()
    {
        (_server.MaxConnections, _server.Delay) = (2, TimeSpan.FromMilliseconds(5));
        var path = await CompletedFileAsync(await AddAsync(connections: 8));
        await AssertContentAsync(path);
        Assert.True(_server.PeakConnections <= 2);
    }

    [Fact]
    public async Task A_silent_connection_is_replaced()
    {
        var hung = 0;
        await RestartEngineAsync(Fast with { IdleTimeout = TimeSpan.FromMilliseconds(300) });
        _server.Intercept = async http =>
        {
            if (http.Request.Headers.Range == "bytes=0-0" || Interlocked.Exchange(ref hung, 1) == 1) return false;
            http.Response.StatusCode = 206;
            http.Response.Headers.ContentRange = $"bytes 0-{Size - 1}/{Size}";
            await http.Response.Body.WriteAsync(_server.Content.AsMemory(0, 1000), http.RequestAborted);
            await http.Response.Body.FlushAsync(http.RequestAborted);
            await Task.Delay(Timeout.Infinite, http.RequestAborted).ContinueWith(_ => { }, CancellationToken.None);
            return true;
        };
        await AssertContentAsync(await CompletedFileAsync(await AddAsync()));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task A_file_that_changes_midway_is_fetched_again_and_never_mixed(int connections)
    {
        _server.Delay = TimeSpan.FromMilliseconds(10);
        var download = await AddAsync(connections: connections);
        await WaitForAsync(download.InfoHash, s => s.Progress > 10);
        await _engine.PauseAsync(download.InfoHash);

        var other = RandomNumberGenerator.GetBytes(Size);
        (_server.Content, _server.ETag, _server.Delay) = (other, "\"v2\"", TimeSpan.Zero);
        await _engine.ResumeAsync(download.InfoHash);

        await AssertContentAsync(await CompletedFileAsync(download));
    }

    [Fact]
    public async Task A_busy_server_gets_the_download_later()
    {
        var busy = true;
        _server.Intercept = http =>
        {
            if (busy) http.Response.StatusCode = 503;
            return Task.FromResult(busy);
        };
        await RestartEngineAsync(Fast with { MaxFailures = 2 });
        var download = await AddAsync();
        Assert.Equal("Some.Movie.2020.1080p.mkv", download.Name); // all that is known is the address
        var waiting = await WaitForAsync(download.InfoHash, s => s.ErrorMessage is not null);
        Assert.Contains("503", waiting.ErrorMessage);
        Assert.Equal(DownloadState.Downloading, waiting.State); // so the stall check counts the time

        busy = false;
        await AssertContentAsync(await CompletedFileAsync(download));
        Assert.Null(_engine.GetStatuses().Single().ErrorMessage);
    }

    [Fact]
    public async Task A_link_that_dies_fails_the_download_until_it_is_resumed()
    {
        _server.Delay = TimeSpan.FromMilliseconds(10);
        var download = await AddAsync(connections: 3);
        await WaitForAsync(download.InfoHash, s => s.Progress > 5);
        await _engine.PauseAsync(download.InfoHash);
        _server.Intercept = http =>
        {
            http.Response.StatusCode = 404;
            return Task.FromResult(true);
        };
        await _engine.ResumeAsync(download.InfoHash);
        var failed = await WaitForAsync(download.InfoHash, s => s.State == DownloadState.Error);
        Assert.Contains("not on the server", failed.ErrorMessage);
        Assert.True(failed.Progress > 5); // kept

        (_server.Intercept, _server.Delay) = (null, TimeSpan.Zero);
        await _engine.ResumeAsync(download.InfoHash);
        await AssertContentAsync(await CompletedFileAsync(download));
    }

    [Fact]
    public async Task A_wrong_checksum_fails_the_download()
    {
        var download = await AddAsync(checksum: new string('a', 64));
        var failed = await WaitForAsync(download.InfoHash, s => s.State == DownloadState.Error);
        Assert.Contains("checksum", failed.ErrorMessage);
        Assert.Empty(Directory.GetFiles(Folder));
        Assert.Empty(await _engine.GetFilesAsync(download.InfoHash, Ct));
    }

    [Fact]
    public async Task Nothing_is_written_when_the_file_does_not_fit()
    {
        _space.Free = 1024 * 1024;
        var download = await AddAsync();
        var failed = await WaitForAsync(download.InfoHash, s => s.State == DownloadState.Error);
        Assert.Contains("Not enough disk space", failed.ErrorMessage);
        Assert.Equal(0, _server.BytesSent);
    }

    // ---- Pausing, restarting, removing ----

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task A_restart_resumes_without_fetching_everything_again(int connections)
    {
        _server.Delay = TimeSpan.FromMilliseconds(10);
        var download = await AddAsync(connections: connections);
        await WaitForAsync(download.InfoHash, s => s.Progress > 40);
        // Only what is sent from here on counts: before, the server may be far ahead of a slow client, with the rest of
        // the file in the connection's buffers.
        await _engine.StopAsync(Ct);
        var before = _server.BytesSent;
        await RestartEngineAsync();
        _server.Delay = TimeSpan.Zero;

        await AssertContentAsync(await CompletedFileAsync(download));
        var sent = _server.BytesSent - before;
        Assert.True(sent < Size * 0.75, $"{sent} bytes sent after the restart for a file of {Size}, over 40% of which was there");
    }

    [Fact]
    public async Task A_lost_partial_file_is_fetched_again()
    {
        _server.Delay = TimeSpan.FromMilliseconds(10);
        var download = await AddAsync(connections: 4);
        await WaitForAsync(download.InfoHash, s => s.Progress > 20);
        await _engine.PauseAsync(download.InfoHash);
        File.Delete(Assert.Single(Directory.GetFiles(Folder)));
        _server.Delay = TimeSpan.Zero;
        await _engine.ResumeAsync(download.InfoHash);
        await AssertContentAsync(await CompletedFileAsync(download));
    }

    [Fact]
    public async Task A_crash_right_after_the_file_was_moved_does_not_fetch_it_again()
    {
        var download = await AddAsync();
        var path = await CompletedFileAsync(download);
        await _engine.StopAsync(Ct);
        // What the row says when the process dies between moving the file and storing that it is complete.
        await WithDb(async db =>
        {
            var row = await db.Downloads.SingleAsync(Ct);
            var state = DirectDownloadState.Parse(row.DirectState, row.Name);
            state.FinishingAs = Path.GetFileName(path);
            (row.CompletedAt, row.State, row.DirectState) = (null, DownloadState.Downloading, state.Serialize());
            return await db.SaveChangesAsync(Ct);
        });
        var sent = _server.BytesSent;
        _engine.Dispose();
        _engine = await StartEngineAsync(Fast);

        Assert.Equal(path, await CompletedFileAsync(download));
        Assert.Equal(sent, _server.BytesSent);
    }

    [Fact]
    public async Task Pausing_stops_and_removing_cleans_up()
    {
        _server.Delay = TimeSpan.FromMilliseconds(10);
        var download = await AddAsync(connections: 2);
        await WaitForAsync(download.InfoHash, s => s.Progress > 5);
        await _engine.PauseAsync(download.InfoHash);
        var paused = await WaitForAsync(download.InfoHash, s => s.State == DownloadState.Paused);
        await Task.Delay(1200, Ct);
        Assert.Equal(paused.Downloaded, _engine.GetStatuses().Single().Downloaded);

        await _engine.RemoveAsync(download.InfoHash, deleteData: false);
        Assert.Empty(Directory.GetFiles(Folder));
        Assert.Empty(_engine.GetStatuses());
        Assert.False(await WithDb(db => db.Downloads.AnyAsync(Ct)));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _engine.PauseAsync(download.InfoHash));
    }

    [Fact]
    public async Task Removing_a_finished_download_keeps_or_deletes_its_file_as_asked()
    {
        var kept = await AddAsync("/a.mkv");
        var deleted = await AddAsync("/b.mkv");
        var (keptPath, deletedPath) = (await CompletedFileAsync(kept), await CompletedFileAsync(deleted));
        await _engine.RemoveAsync(kept.InfoHash, deleteData: false);
        await _engine.RemoveAsync(deleted.InfoHash, deleteData: true);
        Assert.True(File.Exists(keptPath));
        Assert.False(File.Exists(deletedPath));
    }

    [Fact]
    public async Task An_imported_download_is_removed_with_its_data()
    {
        var download = await AddAsync(options: new AddTorrentOptions { Category = "manual", MovieId = 5, MediaType = MediaType.Movie });
        var path = await CompletedFileAsync(download);
        await WithDb(db => db.Downloads.ExecuteUpdateAsync(s => s.SetProperty(d => d.Imported, true), Ct));
        for (var i = 0; _engine.GetStatuses().Count > 0 && i < 500; i++) await Task.Delay(20, Ct);
        Assert.Empty(_engine.GetStatuses());
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Downloads_wait_their_turn()
    {
        using (var scope = _services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(new DownloadClientSettings { Direct = new() { MaxActive = 1 } }, Ct);
        }

        _server.Delay = TimeSpan.FromMilliseconds(10);
        var first = await AddAsync("/a.mkv");
        var second = await AddAsync("/b.mkv");
        await WaitForAsync(first.InfoHash, s => s.State == DownloadState.Downloading);
        Assert.Equal(DownloadState.Queued, _engine.GetStatuses().Single(s => s.InfoHash == second.InfoHash).State);
        _server.Delay = TimeSpan.Zero;
        await CompletedFileAsync(first);
        await CompletedFileAsync(second);
    }

    [Fact]
    public async Task The_speed_limit_holds_for_all_connections_together()
    {
        using (var scope = _services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(new DownloadClientSettings { Direct = new() { MaxDownloadRateKiB = 1024 } }, Ct);
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await CompletedFileAsync(await AddAsync(connections: 4));
        Assert.True(watch.Elapsed > TimeSpan.FromSeconds(2.5), $"3 MB at 1 MB/s took {watch.Elapsed}");
    }

    // ---- Adding ----

    [Fact]
    public async Task Bad_links_are_refused_when_added()
    {
        _server.ContentType = "text/html; charset=utf-8";
        Assert.Contains("web page", (await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync())).Message);
        _server.Intercept = http =>
        {
            http.Response.StatusCode = 404;
            return Task.FromResult(true);
        };
        Assert.Contains("not on the server", (await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync())).Message);
        await Assert.ThrowsAsync<ArgumentException>(() => AddAsync(connections: 17));
        await Assert.ThrowsAsync<ArgumentException>(() => AddAsync(checksum: "nonsense"));
        await Assert.ThrowsAsync<ArgumentException>(() => AddAsync(options: new AddTorrentOptions { Category = "../../etc" }));
        foreach (var url in new[] { "", "movie.mkv", "ftp://host/movie.mkv", "file:///etc/passwd" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => _engine.AddAsync(new DirectDownloadRequest(url), new AddTorrentOptions(), Ct));
        }

        Assert.Empty(_engine.GetStatuses());
    }

    [Fact]
    public async Task The_same_link_is_added_once_and_equal_names_do_not_overwrite_each_other()
    {
        _server.ContentDisposition = "attachment; filename=\"../../evil.mkv\"";
        var first = await CompletedFileAsync(await AddAsync("/1"));
        Assert.Contains("already added", (await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync("/1"))).Message);
        var second = await CompletedFileAsync(await AddAsync("/2"));
        Assert.Equal([Path.Combine(Folder, "evil.mkv"), Path.Combine(Folder, "evil (2).mkv")], [first, second]);
        await AssertContentAsync(second);
    }

    [Fact]
    public async Task Credentials_go_to_their_server_only_and_are_never_shown()
    {
        await using var other = await FakeFileServer.StartAsync();
        other.Content = _server.Content;
        _server.Intercept = http =>
        {
            http.Response.Redirect(other.Url + "/file.mkv?token=abc");
            return Task.FromResult(true);
        };
        const string login = "me:s%40cret";
        var url = _server.Url.Replace("//", $"//{login}@", StringComparison.Ordinal) + "/get?key=hidden";
        var download = await _engine.AddAsync(new DirectDownloadRequest(url, 2), new AddTorrentOptions { Category = "manual" }, Ct);
        Assert.Equal("file.mkv", download.Name);
        await AssertContentAsync(await CompletedFileAsync(download));

        Assert.All(_server.Requests, r => Assert.Equal("Basic " + Convert.ToBase64String("me:s@cret"u8), r.Authorization));
        Assert.All(other.Requests, r => Assert.Null(r.Authorization));
        var details = await _engine.GetDetailsAsync(download.InfoHash, Ct);
        Assert.Equal(_server.Url + "/get?…", details!.SourceUrl);
        var json = System.Text.Json.JsonSerializer.Serialize(download);
        Assert.DoesNotContain("cret", json);
        Assert.DoesNotContain("hidden", json);
    }

    [Fact]
    public async Task Details_show_the_connections_and_which_parts_are_there()
    {
        _server.Delay = TimeSpan.FromMilliseconds(10);
        var download = await AddAsync(connections: 4);
        await WaitForAsync(download.InfoHash, s => s is { Progress: > 10, Connections: 4 });
        var details = (await _engine.GetDetailsAsync(download.InfoHash, Ct))!;
        Assert.Equal((4, "Downloading"), (details.ConnectionsLimit, details.ClientState));
        Assert.Equal(PieceMap.MaxBuckets, details.Pieces!.Length);
        Assert.Equal('0', details.Pieces[PieceMap.MaxBuckets / 4 - 1]); // the end of the first range comes last…
        Assert.Equal('2', details.Pieces[PieceMap.MaxBuckets / 4 + 1]); // …but the second one has begun
        Assert.Null(await _engine.GetDetailsAsync("unknown", Ct));
    }

    private sealed class SpaceProbe : IStorageProbe
    {
        public long Free { get; set; } = long.MaxValue;
        public bool DirectoryExists(string path) => true;
        public bool HasEntries(string path) => true;
        public bool IsWritable(string path) => true;
        public StorageSpace GetSpace(string path) => new("/", Free, long.MaxValue);
    }
}

public sealed class DirectDownloadPartsTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.8.8.8", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("::", true)]
    [InlineData("fe80::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:169.254.169.254", true)]
    [InlineData("192.168.1.20", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("93.184.216.34", false)]
    [InlineData("2606:2800:220:1::1", false)]
    public void Only_addresses_of_this_machine_are_blocked(string address, bool blocked) =>
        Assert.Equal(blocked, DirectAddressGuard.IsBlocked(IPAddress.Parse(address)));

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("[::1]")]
    public async Task The_handler_does_not_connect_to_this_machine(string host)
    {
        await using var server = await FakeFileServer.StartAsync(10);
        using var handler = DirectAddressGuard.CreateHandler();
        handler.UseProxy = false;
        using var http = new HttpClient(handler);
        var source = new DirectSource(http, new UriBuilder(server.Url) { Host = host, Path = "/x" }.Uri.AbsoluteUri, new DirectTransferOptions());
        var ex = await Assert.ThrowsAsync<DirectDownloadException>(() => source.ProbeAsync(TestContext.Current.CancellationToken));
        Assert.Equal(DirectFailure.Fatal, ex.Kind);
        Assert.Empty(server.Requests);
    }

    [Theory]
    [InlineData("movie.mkv", "movie.mkv")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("C:\\Users\\x\\movie.mkv", "movie.mkv")]
    [InlineData(".hidden", "hidden")]
    [InlineData("a:b?c.mkv", "a_b_c.mkv")]
    [InlineData("line\nbreak.mkv", "line_break.mkv")]
    [InlineData("..", "download")]
    [InlineData("", "download")]
    public void File_names_are_made_safe(string name, string expected) => Assert.Equal(expected, DirectFileName.Clean(name));

    [Fact]
    public void Long_file_names_keep_their_extension()
    {
        var clean = DirectFileName.Clean(new string('é', 300) + ".mkv");
        Assert.EndsWith("é.mkv", clean);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(clean), 190, 200);
    }

    [Theory]
    [InlineData("D41D8CD98F00B204E9800998ECF8427E", "md5:d41d8cd98f00b204e9800998ecf8427e")]
    [InlineData("SHA-1: da39a3ee5e6b4b0d3255bfef95601890afd80709", "sha1:da39a3ee5e6b4b0d3255bfef95601890afd80709")]
    [InlineData("  ", null)]
    public void Checksums_are_recognised_by_length_or_name(string text, string? expected) => Assert.Equal(expected, DirectChecksum.Normalize(text));

    [Fact]
    public void Finished_ranges_are_merged()
    {
        var state = new DirectDownloadState
        {
            Length = 400,
            Segments =
            [
                new() { Start = 200, Position = 300, End = 300 },
                new() { Start = 0, Position = 100, End = 100 },
                new() { Start = 300, Position = 350, End = 400 },
                new() { Start = 100, Position = 200, End = 200 },
            ],
        };
        state.Compact();
        Assert.Equal([(0, 300, 300), (300, 350, 400)], state.Segments.Select(s => (s.Start, s.Position, s.End)));
        Assert.Equal(350, state.Downloaded);
        Assert.InRange(state.Map()!.Count(c => c == '0'), 36, 38); // 50 of 400 bytes missing, in 300 buckets
    }
}
