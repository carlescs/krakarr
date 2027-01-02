using Krakarr.Core.Domain;

namespace Krakarr.Indexers.Tests;

public class TorznabTests
{
    private static readonly Indexer Indexer = new() { Id = 7, Name = "Test", BaseUrl = "http://localhost:9117/api/v2.0/indexers/test/results/torznab", ApiKey = "abc", Priority = 10 };

    private const string ResultsXml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <rss version="2.0" xmlns:atom="http://www.w3.org/2005/Atom" xmlns:torznab="http://torznab.com/schemas/2015/feed">
          <channel>
            <title>Test</title>
            <item>
              <title>The.Matrix.1999.1080p.BluRay.x264-SPARKS</title>
              <guid>https://tracker/details/1</guid>
              <link>https://tracker/download/1.torrent</link>
              <comments>https://tracker/details/1</comments>
              <pubDate>Sat, 01 Jun 2024 12:00:00 +0000</pubDate>
              <size>8589934592</size>
              <enclosure url="https://tracker/download/1.torrent" length="8589934592" type="application/x-bittorrent" />
              <torznab:attr name="category" value="2000" />
              <torznab:attr name="category" value="2040" />
              <torznab:attr name="seeders" value="42" />
              <torznab:attr name="peers" value="50" />
              <torznab:attr name="imdbid" value="tt0133093" />
              <torznab:attr name="infohash" value="ABCDEF0123456789ABCDEF0123456789ABCDEF01" />
            </item>
            <item>
              <title>Some Magnet Release</title>
              <guid>magnet-guid</guid>
              <link>magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567</link>
              <torznab:attr name="seeders" value="0" />
            </item>
          </channel>
        </rss>
        """;

    [Fact]
    public void Parses_results()
    {
        var results = TorznabParser.ParseResults(ResultsXml, Indexer);
        Assert.Equal(2, results.Count);

        var first = results[0];
        Assert.Equal("The.Matrix.1999.1080p.BluRay.x264-SPARKS", first.Title);
        Assert.Equal("https://tracker/download/1.torrent", first.DownloadUrl);
        Assert.Equal(8589934592, first.Size);
        Assert.Equal(42, first.Seeders);
        Assert.Equal(133093, first.ImdbId);
        Assert.Equal("abcdef0123456789abcdef0123456789abcdef01", first.InfoHash);
        Assert.Equal([2000, 2040], first.Categories);
        Assert.Equal("Test", first.IndexerName);
        Assert.Equal(10, first.IndexerPriority);
        Assert.Equal(new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero), first.PublishDate);

        var second = results[1];
        Assert.Null(second.DownloadUrl);
        Assert.StartsWith("magnet:", second.MagnetUrl);
        Assert.Equal(0, second.Seeders);
    }

    [Fact]
    public void Reads_language_attribute_and_indexer_default_language()
    {
        const string xml = """
            <rss version="2.0" xmlns:torznab="http://torznab.com/schemas/2015/feed">
              <channel>
                <item><title>Movie.2020.1080p.WEB-DL-GRP</title><guid>1</guid><link>https://t/1.torrent</link>
                  <torznab:attr name="language" value="French, German" /></item>
                <item><title>Other.2020.1080p.WEB-DL-GRP</title><guid>2</guid><link>https://t/2.torrent</link></item>
              </channel>
            </rss>
            """;
        var indexer = new Indexer { Id = 3, Name = "ES", BaseUrl = "http://x", DefaultLanguage = "es" };
        var results = TorznabParser.ParseResults(xml, indexer);
        Assert.Equal(["fr", "de"], results[0].Languages);
        Assert.Empty(results[1].Languages);
        Assert.All(results, r => Assert.Equal("es", r.IndexerLanguage));
    }

    [Fact]
    public void Throws_on_error_document()
    {
        var ex = Assert.Throws<IndexerException>(() =>
            TorznabParser.ParseResults("""<?xml version="1.0"?><error code="100" description="Invalid API Key" />""", Indexer));
        Assert.Contains("Invalid API Key", ex.Message);
    }

    [Fact]
    public void Parses_capabilities()
    {
        var caps = TorznabParser.ParseCapabilities("""
            <caps>
              <searching>
                <search available="yes" supportedParams="q" />
                <tv-search available="yes" supportedParams="q,season,ep,tvdbid" />
                <movie-search available="yes" supportedParams="q,imdbid" />
              </searching>
              <categories>
                <category id="2000" name="Movies"><subcat id="2040" name="Movies/HD" /></category>
                <category id="5000" name="TV" />
              </categories>
            </caps>
            """);

        Assert.True(caps.MovieSearchAvailable);
        Assert.Contains("imdbid", caps.MovieSearchParams);
        Assert.Contains("tvdbid", caps.TvSearchParams);
        Assert.Equal(3, caps.Categories.Count);
        Assert.Equal(new IndexerCategory(2000, "Movies"), caps.Categories[0]);
        Assert.Equal(new IndexerCategory(2040, "Movies/HD", 2000), caps.Categories[1]);
        Assert.Equal(new IndexerCategory(5000, "TV"), caps.Categories[2]);
    }

    [Fact]
    public void Builds_movie_search_using_imdb_when_supported()
    {
        var caps = new IndexerCapabilities { MovieSearchAvailable = true, MovieSearchParams = new HashSet<string> { "q", "imdbid" } };
        var p = TorznabClient.BuildSearchParameters(Indexer, new SearchCriteria { Type = SearchType.Movie, Query = "The Matrix 1999", ImdbId = "tt0133093" }, caps);

        Assert.Contains(("t", "movie"), p);
        Assert.Contains(("imdbid", "0133093"), p);
        Assert.Contains(("cat", "2000"), p);
        Assert.DoesNotContain(p, x => x.Key == "q");
    }

    [Fact]
    public void Falls_back_to_text_search_without_caps()
    {
        var p = TorznabClient.BuildSearchParameters(Indexer, new SearchCriteria { Type = SearchType.Movie, Query = "The Matrix 1999", ImdbId = "tt0133093" }, new IndexerCapabilities());
        Assert.Contains(("t", "search"), p);
        Assert.Contains(("q", "The Matrix 1999"), p);
    }

    [Fact]
    public void Builds_url_with_api_key()
    {
        var url = TorznabClient.BuildUrl(Indexer, [("t", "caps")]);
        Assert.Equal("http://localhost:9117/api/v2.0/indexers/test/results/torznab/api?t=caps&apikey=abc", url.ToString());
    }

    [Fact]
    public void Builds_tv_search_with_tvdb_id_season_and_episode()
    {
        var caps = new IndexerCapabilities { TvSearchAvailable = true, TvSearchParams = new HashSet<string> { "q", "season", "ep", "tvdbid" } };
        var p = TorznabClient.BuildSearchParameters(Indexer, new SearchCriteria { Type = SearchType.Tv, Query = "The Office", TvdbId = 73244, Season = 5, Episode = 14 }, caps);
        Assert.Contains(("t", "tvsearch"), p);
        Assert.Contains(("tvdbid", "73244"), p);
        Assert.Contains(("season", "5"), p);
        Assert.Contains(("ep", "14"), p);
        Assert.Contains(("cat", "5000"), p);
    }

    [Fact]
    public void Tv_search_without_caps_puts_episode_in_query()
    {
        var p = TorznabClient.BuildSearchParameters(Indexer, new SearchCriteria { Type = SearchType.Tv, Query = "The Office", Season = 5, Episode = 14 }, new IndexerCapabilities());
        Assert.Contains(("q", "The Office S05E14"), p);
        var season = TorznabClient.BuildSearchParameters(Indexer, new SearchCriteria { Type = SearchType.Tv, Query = "The Office", Season = 5 }, new IndexerCapabilities());
        Assert.Contains(("q", "The Office S05"), season);
    }

    [Fact]
    public void Library_categories_are_searched_too()
    {
        var caps = new IndexerCapabilities { TvSearchAvailable = true, TvSearchParams = new HashSet<string> { "q", "season", "ep" } };
        var anime = TorznabClient.BuildSearchParameters(Indexer, new SearchCriteria { Type = SearchType.Tv, Query = "Frieren", ExtraCategories = [5070] }, caps);
        Assert.Contains(("cat", "5000,5070"), anime);
        var rss = TorznabClient.BuildSearchParameters(Indexer, new SearchCriteria { Type = SearchType.Tv, Rss = true, ExtraCategories = [5070, 5000] }, caps);
        Assert.Contains(("cat", "5000,5070"), rss);
        var plain = TorznabClient.BuildSearchParameters(Indexer, new SearchCriteria { Type = SearchType.Tv, Query = "Frieren" }, caps);
        Assert.Contains(("cat", "5000"), plain);
    }

    [Fact]
    public void Daily_episodes_are_searched_by_date_and_by_number()
    {
        var caps = new IndexerCapabilities { TvSearchAvailable = true, TvSearchParams = new HashSet<string> { "q", "season", "ep", "tvdbid" } };
        var criteria = new SearchCriteria { Type = SearchType.Tv, Query = "Late Show", TvdbId = 71256, Season = 29, Episode = 20, AirDate = new DateOnly(2024, 3, 5) };
        var p = TorznabClient.BuildSearchParameters(Indexer, criteria, caps);
        Assert.Contains(("tvdbid", "71256"), p);
        Assert.Equal(["2024"], p.Where(x => x.Key == "season").Select(x => x.Value));
        Assert.Equal(["03/05"], p.Where(x => x.Key == "ep").Select(x => x.Value));

        var numbered = TorznabClient.BuildSearchParameters(Indexer, Assert.Single(TorznabClient.ExtraQueries(Indexer, criteria, caps)), caps);
        Assert.Contains(("tvdbid", "71256"), numbered);
        Assert.Contains(("season", "29"), numbered);
        Assert.Contains(("ep", "20"), numbered);

        // No tv-search: the date is part of the text.
        Assert.Contains(("q", "Late Show 2024 03 05"), TorznabClient.BuildSearchParameters(Indexer, criteria, new IndexerCapabilities()));
    }

    [Fact]
    public void Seasons_of_daily_shows_are_also_searched_by_year()
    {
        var caps = new IndexerCapabilities { TvSearchAvailable = true, TvSearchParams = new HashSet<string> { "q", "season", "ep", "tvdbid" } };
        var criteria = new SearchCriteria { Type = SearchType.Tv, Query = "Late Show", TvdbId = 71256, Season = 29, AirYears = [2024, 2023, 2022] };
        Assert.Contains(("season", "29"), TorznabClient.BuildSearchParameters(Indexer, criteria, caps));
        var extras = TorznabClient.ExtraQueries(Indexer, criteria, caps).Select(c => TorznabClient.BuildSearchParameters(Indexer, c, caps)).ToList();
        Assert.Equal(["Late Show 2024", "Late Show 2023"], extras.Select(p => p.Single(x => x.Key == "q").Value));
        Assert.All(extras, p => Assert.DoesNotContain(p, x => x.Key is "tvdbid" or "season" or "ep"));
        Assert.Empty(TorznabClient.ExtraQueries(Indexer, criteria with { Rss = true }, caps));
    }

    [Fact]
    public void Anime_episodes_are_also_searched_by_absolute_number()
    {
        var caps = new IndexerCapabilities { TvSearchAvailable = true, TvSearchParams = new HashSet<string> { "q", "season", "ep", "tvdbid" } };
        var criteria = new SearchCriteria { Type = SearchType.Tv, Query = "Frieren", TvdbId = 424536, Season = 2, Episode = 1, ExtraCategories = [5070], AbsoluteEpisode = 5 };
        var extra = Assert.Single(TorznabClient.ExtraQueries(Indexer, criteria, caps));
        var p = TorznabClient.BuildSearchParameters(Indexer, extra, caps);
        // A text query with no id, season or episode: fansub releases name none of them.
        Assert.Contains(("q", "Frieren 05"), p);
        Assert.DoesNotContain(p, x => x.Item1 is "tvdbid" or "season" or "ep");
        Assert.Contains(("cat", "5000,5070"), p);

        Assert.Empty(TorznabClient.ExtraQueries(Indexer, criteria with { AbsoluteEpisode = null }, caps));
        Assert.Empty(TorznabClient.ExtraQueries(Indexer, criteria with { Rss = true }, caps));
    }
}

public class TorznabAlternateTitleTests
{
    private sealed class FakeIndexer(string caps) : HttpMessageHandler
    {
        public List<string> Queries { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            if (query["t"] == "caps") return Xml(caps);
            var q = query["q"] ?? string.Empty;
            Queries.Add(q);
            return Xml($"""
                <rss version="2.0"><channel>
                  <item><title>{q.Replace(' ', '.')}.1080p.WEB-DL-GRP</title><guid>{q}</guid><link>https://t/{Uri.EscapeDataString(q)}.torrent</link></item>
                  <item><title>Shared.Release</title><guid>shared</guid><link>https://t/shared.torrent</link></item>
                </channel></rss>
                """);
        }

        private static Task<HttpResponseMessage> Xml(string body) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static readonly SearchCriteria Criteria = new()
    {
        Type = SearchType.Movie,
        Query = "Spirited Away 2001",
        ImdbId = "tt0245429",
        AlternateTitles = [new("El viaje de Chihiro 2001", "es"), new("Le Voyage de Chihiro 2001", "fr"), new("Sen to Chihiro 2001"), new("Spirited Away 2001")],
    };

    [Fact]
    public void Alternate_queries_only_without_id_search()
    {
        var spanish = new Indexer { Id = 1, Name = "ES", BaseUrl = "http://x", DefaultLanguage = "es" };
        var byId = new IndexerCapabilities { MovieSearchAvailable = true, MovieSearchParams = new HashSet<string> { "q", "imdbid" } };
        Assert.Empty(TorznabClient.AlternateQueries(spanish, Criteria, byId));
        Assert.Empty(TorznabClient.AlternateQueries(spanish, Criteria with { Rss = true }, new IndexerCapabilities()));

        Assert.Equal(["El viaje de Chihiro 2001", "Sen to Chihiro 2001"], TorznabClient.AlternateQueries(spanish, Criteria, new IndexerCapabilities()));
        // English indexer: titles of unknown language; never the main query again.
        var english = new Indexer { Id = 2, Name = "EN", BaseUrl = "http://x" };
        Assert.Equal(["Sen to Chihiro 2001"], TorznabClient.AlternateQueries(english, Criteria, new IndexerCapabilities()));
    }

    [Fact]
    public async Task Text_search_also_queries_alternate_titles_and_merges_results()
    {
        var fake = new FakeIndexer("""<caps><searching><search available="yes" supportedParams="q" /><movie-search available="yes" supportedParams="q" /></searching></caps>""");
        var client = new TorznabClient(new Factory(fake), Microsoft.Extensions.Logging.Abstractions.NullLogger<TorznabClient>.Instance);
        var indexer = new Indexer { Id = 991, Name = "ES", BaseUrl = $"http://alt-{Guid.NewGuid():N}", DefaultLanguage = "es" };

        var releases = await client.SearchAsync(indexer, Criteria, TestContext.Current.CancellationToken);

        Assert.Equal(["Spirited Away 2001", "El viaje de Chihiro 2001", "Sen to Chihiro 2001"], fake.Queries);
        Assert.Equal(4, releases.Count); // one per query plus the release every query returned, once
        Assert.Single(releases, r => r.Guid == "shared");
    }
}
