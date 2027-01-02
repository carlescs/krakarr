using System.Net;
using System.Text;
using Krakarr.Core.Metadata;
using Krakarr.Series.Tvdb;
using Microsoft.Extensions.Configuration;

namespace Krakarr.Series.Tests;

public class TvdbSourceTests
{
    private sealed class FakeTvdb : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public int Logins { get; private set; }
        public bool ExpireOnce { get; set; }
        public bool Down { get; set; }
        public (HttpStatusCode Status, string Body) Login { get; init; } = (HttpStatusCode.OK, """{"data":{"token":"tok"}}""");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Down) throw new HttpRequestException("Name or service not known");
            var path = request.RequestUri!.PathAndQuery;
            Paths.Add(path);
            if (path.EndsWith("/login", StringComparison.Ordinal))
            {
                Logins++;
                return Json(Login.Body, Login.Status);
            }

            if (request.Headers.Authorization?.Parameter != "tok") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            if (ExpireOnce)
            {
                ExpireOnce = false;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            return path switch
            {
                var p when p.StartsWith("/v4/search", StringComparison.Ordinal) => Json("""
                    {"data":[{"tvdb_id":"81189","name":"Breaking Bad","year":"2008","image_url":"https://img.example.com/p.jpg","network":"AMC","status":"Ended","translations":{"eng":"Breaking Bad"},"overviews":{"eng":"Chemistry teacher."}}]}
                    """),
                "/v4/series/81189/extended" => Json("""
                    {"data":{"id":81189,"name":"Breaking Bad (orig)","year":"2008","firstAired":"2008-01-20","averageRuntime":47,
                     "status":{"name":"Ended"},"originalNetwork":{"name":"AMC"},
                     "remoteIds":[{"id":"tt0903747","sourceName":"IMDB"},{"id":"1396","sourceName":"TheMovieDB.com"}],
                     "artworks":[{"image":"https://img.example.com/poster.jpg","type":2,"score":10},{"image":"https://img.example.com/fanart.jpg","type":3,"score":5}]}}
                    """),
                "/v4/series/81189/translations/eng" => Json("""{"data":{"name":"Breaking Bad","overview":"A chemistry teacher..."}}"""),
                "/v4/series/81189/episodes/default/eng?page=0" => Json("""
                    {"data":{"episodes":[{"id":1,"seasonNumber":1,"number":1,"name":"Pilot","aired":"2008-01-20","runtime":58},
                                         {"id":2,"seasonNumber":1,"number":2,"name":"Cat's in the Bag...","aired":"2008-01-27"}]},
                     "links":{"next":"https://api4.thetvdb.com/v4/series/81189/episodes/default/eng?page=1"}}
                    """),
                "/v4/series/81189/episodes/default/eng?page=1" => Json("""
                    {"data":{"episodes":[{"id":3,"seasonNumber":0,"number":1,"name":"Special","aired":null}]},"links":{"next":null}}
                    """),
                _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)),
            };
        }

        private static Task<HttpResponseMessage> Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static readonly SeriesSourceConnection Connection = new(Values.Of(("apiKey", Guid.NewGuid().ToString("N"))), "en-US");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TvdbSource Source(FakeTvdb fake) => new(new Factory(fake), new ConfigurationBuilder().Build(), TimeProvider.System);

    [Fact]
    public async Task Searches_series()
    {
        using var source = Source(new FakeTvdb());
        var results = await source.SearchAsync(Connection, "breaking", Ct);
        var r = Assert.Single(results);
        Assert.Equal(81189, r.TvdbId);
        Assert.Equal("Breaking Bad", r.Title);
        Assert.Equal(2008, r.Year);
        Assert.Equal("Chemistry teacher.", r.Overview);
    }

    [Fact]
    public async Task Reads_series_with_translation_artwork_and_all_episode_pages()
    {
        var fake = new FakeTvdb();
        using var source = Source(fake);
        var info = await source.GetSeriesAsync(Connection, 81189, Ct);

        Assert.Equal("Breaking Bad", info.Title); // translated name wins
        Assert.Equal("A chemistry teacher...", info.Overview);
        Assert.Equal("tt0903747", info.ImdbId);
        Assert.Equal(1396, info.TmdbId); // from remote ids
        Assert.Equal(81189, info.TvdbId);
        // No absolute numbers there: regular episodes are counted, specials are not.
        Assert.Equal([1, 2, null], info.Episodes.Select(e => e.AbsoluteNumber));
        Assert.Equal("https://img.example.com/poster.jpg", info.PosterUrl);
        Assert.Equal("https://img.example.com/fanart.jpg", info.FanartUrl);
        Assert.Equal("Ended", info.Status);
        Assert.Equal("AMC", info.Network);
        Assert.Equal(47, info.Runtime);
        Assert.Equal(new DateOnly(2008, 1, 20), info.FirstAired);
        Assert.Equal(3, info.Episodes.Count);
        Assert.Equal("Pilot", info.Episodes[0].Title);
        Assert.Equal(1, info.Episodes[0].TvdbId);
        Assert.Null(info.Episodes[0].TmdbId);
        Assert.Null(info.Episodes[2].AirDate);
    }

    [Fact]
    public async Task Logs_in_again_when_the_token_expires_or_the_settings_change()
    {
        var fake = new FakeTvdb();
        using var source = Source(fake);
        await source.SearchAsync(Connection, "a", Ct);
        await source.SearchAsync(Connection, "b", Ct);
        Assert.Equal(1, fake.Logins);
        fake.ExpireOnce = true;
        await source.SearchAsync(Connection, "c", Ct);
        Assert.Equal(2, fake.Logins);

        await source.SearchAsync(Connection with { Settings = Values.Of(("apiKey", Connection.Settings.Text("apiKey")), ("pin", "1234")) }, "d", Ct);
        Assert.Equal(3, fake.Logins);
        await source.TestAsync(Connection, Ct); // always asks
        Assert.Equal(4, fake.Logins);
    }

    [Fact]
    public async Task Missing_api_key_is_reported()
    {
        using var source = Source(new FakeTvdb());
        var ex = await Assert.ThrowsAsync<MetadataException>(() => source.SearchAsync(Connection with { Settings = [] }, "x", Ct));
        Assert.Contains("API key", ex.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "{}", "login failed (HTTP 401)")]
    [InlineData(HttpStatusCode.OK, "{}", "returned no token")]
    [InlineData(HttpStatusCode.OK, "<html>", "invalid response")]
    public async Task A_login_that_fails_says_why(HttpStatusCode status, string body, string expected)
    {
        using var source = Source(new FakeTvdb { Login = (status, body) });
        var ex = await Assert.ThrowsAsync<MetadataException>(() => source.TestAsync(Connection, Ct));
        Assert.Contains(expected, ex.Message);
        Assert.Equal(status == HttpStatusCode.Unauthorized, ex.IsAuthenticationFailure);
    }

    [Fact]
    public async Task A_missing_show_or_a_dead_service_is_a_metadata_error()
    {
        var fake = new FakeTvdb();
        using var source = Source(fake);
        var missing = await Assert.ThrowsAsync<MetadataException>(() => source.GetSeriesAsync(Connection, 5, Ct));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        fake.Down = true;
        Assert.Contains("Cannot reach TheTVDB", (await Assert.ThrowsAsync<MetadataException>(() => source.SearchAsync(Connection, "x", Ct))).Message);
    }
}
