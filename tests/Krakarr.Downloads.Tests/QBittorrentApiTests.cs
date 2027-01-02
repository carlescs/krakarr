using Krakarr.Core.Configuration;
using Krakarr.Downloads.Clients;
using Krakarr.Downloads.QBittorrent;

namespace Krakarr.Downloads.Tests;

public class QBittorrentApiTests
{
    private static QBittorrentApi Api(FakeQBittorrent fake) => new(fake, new QbtLogin("https://qbt.local:8080", "admin", fake.Password, null));

    private static QBittorrentApi ApiWithKey(FakeQBittorrent fake, string key) => new(fake, new QbtLogin("https://qbt.local:8080", null, null, key));

    [Fact]
    public async Task Logs_in_and_sends_session_cookie()
    {
        var fake = new FakeQBittorrent();
        using var api = Api(fake);
        Assert.Equal("v4.6.3", await api.GetVersionAsync(TestContext.Current.CancellationToken));
        Assert.Equal("/api/v2/auth/login", fake.Requests[0].Path);
        Assert.Contains("username=admin", fake.Requests[0].Body);
        Assert.Equal("SID=sid-1", fake.Requests[1].Cookie);
    }

    [Fact]
    public async Task Wrong_password_is_reported()
    {
        using var api = new QBittorrentApi(new FakeQBittorrent(), new QbtLogin("https://qbt.local:8080", "admin", Guid.NewGuid().ToString("N"), null));
        var ex = await Assert.ThrowsAsync<DownloadClientException>(() => api.LoginAsync(TestContext.Current.CancellationToken));
        Assert.Contains("username or password", ex.Message);
    }

    [Fact]
    public async Task Api_key_is_sent_as_bearer_token_without_login()
    {
        var fake = new FakeQBittorrent { ApiKey = "qbt_key" };
        using var api = ApiWithKey(fake, "qbt_key");
        await api.LoginAsync(TestContext.Current.CancellationToken);
        Assert.Equal("v4.6.3", await api.GetVersionAsync(TestContext.Current.CancellationToken));
        Assert.DoesNotContain(fake.Requests, r => r.Path == "/api/v2/auth/login");
        Assert.Null(fake.Requests.Single().Cookie);
    }

    [Fact]
    public async Task Wrong_api_key_is_reported_without_retrying()
    {
        var fake = new FakeQBittorrent { ApiKey = "qbt_key" };
        using var api = ApiWithKey(fake, "qbt_wrong");
        var ex = await Assert.ThrowsAsync<DownloadClientException>(() => api.GetVersionAsync(TestContext.Current.CancellationToken));
        Assert.Contains("API key", ex.Message);
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task Re_authenticates_once_after_403()
    {
        var fake = new FakeQBittorrent();
        using var api = Api(fake);
        await api.LoginAsync(TestContext.Current.CancellationToken);
        fake.ForbidNextRequests = 1;
        Assert.Equal("v4.6.3", await api.GetVersionAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, fake.Requests.Count(r => r.Path == "/api/v2/auth/login"));
        Assert.Equal("SID=sid-2", fake.Requests[^1].Cookie);
    }

    [Theory]
    [InlineData("<html>")]
    [InlineData("""[{"hash":""")]
    public async Task An_answer_that_isnt_json_is_reported(string body)
    {
        var fake = new FakeQBittorrent { ApiKey = "qbt_key", Answer = () => new(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) } };
        using var api = ApiWithKey(fake, "qbt_key");
        var ex = await Assert.ThrowsAsync<DownloadClientException>(() => api.GetTorrentsAsync("krakarr", TestContext.Current.CancellationToken));
        Assert.Contains("the address of its WebUI", ex.Message);
    }

    [Fact]
    public async Task Network_failures_and_http_errors_are_reported()
    {
        var fake = new FakeQBittorrent { ApiKey = "qbt_key", Answer = () => throw new HttpRequestException("no route") };
        using var api = ApiWithKey(fake, "qbt_key");
        var ct = TestContext.Current.CancellationToken;
        Assert.Contains("Cannot reach qBittorrent", (await Assert.ThrowsAsync<DownloadClientException>(() => api.GetVersionAsync(ct))).Message);

        fake.Answer = () => new(System.Net.HttpStatusCode.InternalServerError);
        Assert.Contains("HTTP 500", (await Assert.ThrowsAsync<DownloadClientException>(() => api.GetVersionAsync(ct))).Message);
        Assert.Contains("could not create category", (await Assert.ThrowsAsync<DownloadClientException>(() => api.CreateCategoryAsync("tv", ct))).Message);
    }

    [Fact]
    public async Task Lists_only_tagged_torrents_and_filters_by_tag()
    {
        var fake = new FakeQBittorrent();
        fake.Torrents.Add(new("aaa", "Ours", "krakarr"));
        fake.Torrents.Add(new("bbb", "Ours too", "other, Krakarr"));
        fake.Torrents.Add(new("ccc", "Not ours", "linux-isos"));
        fake.Torrents.Add(new("ddd", "Untagged", ""));
        using var api = Api(fake);

        var torrents = await api.GetTorrentsAsync("krakarr", TestContext.Current.CancellationToken);

        Assert.Equal(["aaa", "bbb"], torrents.Select(t => t.Id));
        Assert.Contains("tag=krakarr", fake.Requests.Single(r => r.Path == "/api/v2/torrents/info").Query);
    }

    [Fact]
    public async Task Add_sends_tag_category_and_save_path()
    {
        var fake = new FakeQBittorrent();
        using var api = Api(fake);
        var torrent = new NewDownload { Name = "A", Magnet = "magnet:?xt=urn:btih:abc", Category = "movies", SavePath = "/data/downloads" };
        await api.AddAsync(torrent, "krakarr", TestContext.Current.CancellationToken);

        var add = fake.Requests.Single(r => r.Path == "/api/v2/torrents/add");
        Assert.Contains("name=tags", add.Body);
        Assert.Contains("krakarr", add.Body);
        Assert.Contains("name=category", add.Body);
        Assert.Contains("movies", add.Body);
        Assert.Contains("/data/downloads", add.Body);
        Assert.Contains("magnet:?xt=urn:btih:abc", add.Body);
    }

    [Theory]
    [InlineData("2.9.3", "/api/v2/torrents/pause", "/api/v2/torrents/resume")]
    [InlineData("2.11.2", "/api/v2/torrents/stop", "/api/v2/torrents/start")]
    public async Task Uses_pause_or_stop_depending_on_webapi_version(string version, string pausePath, string resumePath)
    {
        var fake = new FakeQBittorrent { WebApiVersion = version };
        using var api = Api(fake);
        await api.PauseAsync("aaa", TestContext.Current.CancellationToken);
        await api.ResumeAsync("aaa", TestContext.Current.CancellationToken);
        Assert.Contains(fake.Requests, r => r.Path == pausePath);
        Assert.Contains(fake.Requests, r => r.Path == resumePath);
    }

    [Theory]
    [InlineData("metaDL", 0, Krakarr.Core.Domain.DownloadState.FetchingMetadata)]
    [InlineData("downloading", 0.4, Krakarr.Core.Domain.DownloadState.Downloading)]
    [InlineData("stalledDL", 0.4, Krakarr.Core.Domain.DownloadState.Downloading)]
    [InlineData("queuedDL", 0, Krakarr.Core.Domain.DownloadState.Queued)]
    [InlineData("pausedDL", 0.4, Krakarr.Core.Domain.DownloadState.Paused)]
    [InlineData("stoppedDL", 0.4, Krakarr.Core.Domain.DownloadState.Paused)]
    [InlineData("uploading", 1, Krakarr.Core.Domain.DownloadState.Seeding)]
    [InlineData("stalledUP", 1, Krakarr.Core.Domain.DownloadState.Seeding)]
    [InlineData("pausedUP", 1, Krakarr.Core.Domain.DownloadState.Completed)]
    [InlineData("stoppedUP", 1, Krakarr.Core.Domain.DownloadState.Completed)]
    [InlineData("missingFiles", 1, Krakarr.Core.Domain.DownloadState.Error)]
    [InlineData("moving", 1, Krakarr.Core.Domain.DownloadState.Seeding)]
    public void Maps_states(string state, double progress, Krakarr.Core.Domain.DownloadState expected)
    {
        Assert.Equal(expected, QbtTorrent.MapState(state, progress));
    }

    [Theory]
    [InlineData("/downloads/movies/Film", "/downloads", "/data/downloads", "/data/downloads/movies/Film")]
    [InlineData("/downloads", "/downloads/", "/data/downloads", "/data/downloads")]
    [InlineData("/other/path", "/downloads", "/data/downloads", "/other/path")]
    [InlineData("/downloadsX/a", "/downloads", "/data/downloads", "/downloadsX/a")]
    [InlineData(@"D:\Torrents\Film", @"D:\Torrents", "/data/downloads", "/data/downloads/Film")]
    [InlineData("/downloads/a", "", "/x", "/downloads/a")]
    public void Maps_remote_paths(string remote, string remotePrefix, string localPrefix, string expected)
    {
        var settings = new DownloadClientConnection { RemotePathPrefix = remotePrefix, LocalPathPrefix = localPrefix };
        Assert.Equal(expected, RemotePaths.ToLocal(remote, settings));
    }

    [Fact]
    public void Unmaps_local_paths()
    {
        var settings = new DownloadClientConnection { RemotePathPrefix = "/downloads", LocalPathPrefix = "/data/downloads" };
        Assert.Equal("/downloads/movies", RemotePaths.ToRemote("/data/downloads/movies", settings));
    }
}
