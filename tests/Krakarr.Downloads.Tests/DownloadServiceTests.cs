using System.Net;
using Krakarr.Core.Domain;
using Microsoft.Extensions.Logging.Abstractions;

namespace Krakarr.Downloads.Tests;

public sealed class DownloadServiceTests
{
    private sealed class FakeEngine : ITorrentEngine
    {
        public List<byte[]> Torrents { get; } = [];
        public List<string> Magnets { get; } = [];
        public AddTorrentOptions? LastOptions { get; private set; }
        public Task<Download> AddMagnetAsync(string magnetUri, AddTorrentOptions options, CancellationToken ct = default)
        {
            Magnets.Add(magnetUri);
            LastOptions = options;
            return Task.FromResult(new Download { InfoHash = "mag1", Name = options.DisplayName ?? "mag", SavePath = "/dl" });
        }
        public Task<Download> AddTorrentAsync(byte[] torrentData, AddTorrentOptions options, CancellationToken ct = default)
        {
            Torrents.Add(torrentData);
            LastOptions = options;
            return Task.FromResult(new Download { InfoHash = "tor1", Name = options.DisplayName ?? "tor", SavePath = "/dl" });
        }
        public Task PauseAsync(string infoHash) => Task.CompletedTask;
        public Task ResumeAsync(string infoHash) => Task.CompletedTask;
        public Task RemoveAsync(string infoHash, bool deleteData) => Task.CompletedTask;
        public IReadOnlyList<TorrentStatus> GetStatuses() => [];
        public Task<IReadOnlyList<(string Path, long Length)>> GetFilesAsync(string infoHash, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<(string Path, long Length)>>([]);
        public void MarkImported(string infoHash) { }
        public Task<TorrentDetails?> GetDetailsAsync(string infoHash, CancellationToken ct = default) => Task.FromResult<TorrentDetails?>(null);
    }

    private sealed class FakeHttpFactory(Func<HttpRequestMessage, HttpResponseMessage> handler) : IHttpClientFactory
    {
        private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(fn(request));
        }

        public HttpClient CreateClient(string name) => new(new DelegateHandler(handler));
    }

    [Fact]
    public async Task GrabAsync_fetches_torrent_and_follows_http_and_magnet_redirects()
    {
        var ct = TestContext.Current.CancellationToken;
        var engine = new FakeEngine();
        var factory = new FakeHttpFactory(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/direct.torrent")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("d8:announce4:teste"u8.ToArray()) };
            if (req.RequestUri.AbsolutePath == "/redir-http")
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("/direct.torrent", UriKind.Relative);
                return r;
            }
            if (req.RequestUri.AbsolutePath == "/redir-magnet")
            {
                var r = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                r.Headers.Location = new Uri("magnet:?xt=urn:btih:ABCDEF");
                return r;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var svc = new DownloadService(engine, factory, NullLogger<DownloadService>.Instance);
        var opts = new AddTorrentOptions { MovieId = 1, Category = "movies" };

        // Direct .torrent
        var d1 = await svc.GrabAsync(new ReleaseInfo { Guid = "1", Title = "Rel1", IndexerId = 1, IndexerName = "Idx", DownloadUrl = "https://idx.test/direct.torrent", Size = 100 }, opts, ct);
        Assert.Equal("tor1", d1.InfoHash);
        Assert.Single(engine.Torrents);
        Assert.Equal((1, "Idx"), (engine.LastOptions!.IndexerId, engine.LastOptions.IndexerName));

        // HTTP -> HTTP redirect
        var d2 = await svc.GrabAsync(new ReleaseInfo { Guid = "2", Title = "Rel2", IndexerId = 1, IndexerName = "Idx", DownloadUrl = "https://idx.test/redir-http", Size = 100 }, opts, ct);
        Assert.Equal("tor1", d2.InfoHash);
        Assert.Equal(2, engine.Torrents.Count);

        // HTTP -> magnet redirect
        var d3 = await svc.GrabAsync(new ReleaseInfo { Guid = "3", Title = "Rel3", IndexerId = 1, IndexerName = "Idx", DownloadUrl = "https://idx.test/redir-magnet", Size = 100 }, opts, ct);
        Assert.Equal("mag1", d3.InfoHash);
        Assert.Single(engine.Magnets);
    }

    [Fact]
    public async Task GrabAsync_uses_magnet_url_or_info_hash_and_throws_on_missing_or_http_error()
    {
        var ct = TestContext.Current.CancellationToken;
        var engine = new FakeEngine();
        var factory = new FakeHttpFactory(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));
        var svc = new DownloadService(engine, factory, NullLogger<DownloadService>.Instance);
        var opts = new AddTorrentOptions();

        // MagnetUrl fallback
        await svc.GrabAsync(new ReleaseInfo { Guid = "1", Title = "M1", MagnetUrl = "magnet:?xt=urn:btih:111" }, opts, ct);
        Assert.Contains("magnet:?xt=urn:btih:111", engine.Magnets);
        Assert.Null(engine.LastOptions!.IndexerId); // not from one of our indexers

        // InfoHash fallback
        await svc.GrabAsync(new ReleaseInfo { Guid = "2", Title = "My Movie", InfoHash = "DEAD" }, opts, ct);
        Assert.Contains(engine.Magnets, m => m.Contains("btih:DEAD"));

        // No usable link
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.GrabAsync(new ReleaseInfo { Guid = "3", Title = "Empty" }, opts, ct));

        // HTTP error
        await Assert.ThrowsAnyAsync<Exception>(() =>
            svc.GrabAsync(new ReleaseInfo { Guid = "4", Title = "Err", DownloadUrl = "https://idx.test/fail" }, opts, ct));
    }
}
