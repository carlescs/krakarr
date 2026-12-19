using System.IO.Compression;
using System.Net;
using System.Text;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Microsoft.Extensions.Configuration;

namespace Krakarr.Subtitles.Tests;

public class PodnapisiProviderTests
{
    private const string MovieXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <results>
          <pagination><current>1</current><count>1</count><results>3</results></pagination>
          <subtitle>
            <id>2441</id><pid>Hw8C</pid><title>The Matrix</title><year>1999</year>
            <url>https://www.podnapisi.net/subtitles/en-the-matrix-1999/Hw8C</url>
            <release>The.Matrix.1999.1080p.BluRay.x264-SPARKS The.Matrix.1999.720p.BluRay.x264-SPARKS</release>
            <language>en</language><flags>n</flags><downloads>4123</downloads><tvSeason>0</tvSeason><tvEpisode>0</tvEpisode>
          </subtitle>
          <subtitle>
            <id>2442</id><pid>Zz9A</pid><title>The Matrix</title><year>1999</year>
            <release>The.Matrix.1999.DVDRip.XviD</release>
            <language>en</language><flags>f</flags><tvSeason>0</tvSeason><tvEpisode>0</tvEpisode>
          </subtitle>
          <subtitle>
            <id>2443</id><pid>Ep01</pid><title>The Matrix</title><year>2021</year>
            <release>The.Matrix.S01E01.WEB</release>
            <language>en</language><flags></flags><tvSeason>1</tvSeason><tvEpisode>1</tvEpisode>
          </subtitle>
        </results>
        """;

    private sealed class FakeApi : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public string SearchXml { get; set; } = MovieXml;
        public byte[] DownloadBytes { get; set; } = Zip(("The.Matrix.1999.1080p.BluRay.x264-SPARKS.srt", "1\n00:00:01,000 --> 00:00:02,000\nWake up, Neo...\n"));
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!.ToString());
            if (Status != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(Status));
            return Task.FromResult(request.RequestUri.AbsolutePath switch
            {
                "/subtitles/search/old" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SearchXml, Encoding.UTF8, "text/xml") },
                "/subtitles/Hw8C/download" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(DownloadBytes) },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        }
    }

    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h, disposeHandler: false);
    }

    private static PodnapisiProvider Provider(FakeApi api) => new(
        new Factory(api),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Podnapisi:BaseUrl"] = "https://podnapisi.test" }).Build());

    private static byte[] Zip(params (string Name, string Content)[] files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        }

        return ms.ToArray();
    }

    private static readonly SubtitleSettings Settings = new() { Podnapisi = new PodnapisiSettings { Enabled = true } };

    [Fact]
    public void Is_off_until_enabled()
    {
        var provider = Provider(new FakeApi());
        Assert.False(provider.IsConfigured(new SubtitleSettings()));
        Assert.True(provider.IsConfigured(Settings));
    }

    [Fact]
    public void Builds_search_parameters_for_movies_and_episodes()
    {
        var movie = PodnapisiProvider.BuildSearchParameters(new SubtitleQuery
        {
            MediaType = MediaType.Movie, Title = "The Matrix", Year = 1999, Languages = ["en"],
        }, "pt-br");
        Assert.Equal("sXML=1&sL=pt-BR&sK=The%20Matrix&sY=1999", movie);

        var episode = PodnapisiProvider.BuildSearchParameters(new SubtitleQuery
        {
            MediaType = MediaType.Series, Title = "Dark", Year = 2017, SeasonNumber = 2, EpisodeNumber = 5, Languages = ["en"],
        }, "en", page: 2);
        Assert.Equal("sXML=1&sL=en&sK=Dark&sTS=2&sTE=5&page=2", episode);
    }

    [Fact]
    public async Task Searches_and_maps_candidates_skipping_episodes_for_movies()
    {
        var api = new FakeApi();
        var results = await Provider(api).SearchAsync(new SubtitleQuery
        {
            MediaType = MediaType.Movie, Title = "The Matrix", Year = 1999, Languages = ["en"],
        }, Settings, TestContext.Current.CancellationToken);

        Assert.Single(api.Requests);
        Assert.Equal(["Hw8C", "Zz9A"], results.Select(r => r.Payload));
        var first = results[0];
        Assert.Equal("podnapisi", first.Provider);
        Assert.Equal("en", first.Language);
        Assert.True(first.HearingImpaired);
        Assert.False(first.Forced);
        Assert.Equal(4123, first.Downloads);
        Assert.Equal("The Matrix", first.FeatureTitle);
        Assert.Equal(1999, first.FeatureYear);
        Assert.Equal(["The.Matrix.1999.1080p.BluRay.x264-SPARKS", "The.Matrix.1999.720p.BluRay.x264-SPARKS"], first.ReleaseNames);
        Assert.True(results[1].Forced);
    }

    [Fact]
    public async Task Reads_further_pages_up_to_a_limit()
    {
        var api = new FakeApi { SearchXml = MovieXml.Replace("<count>1</count>", "<count>9</count>") };
        await Provider(api).SearchAsync(new SubtitleQuery
        {
            MediaType = MediaType.Movie, Title = "The Matrix", Year = 1999, Languages = ["en", "es"],
        }, Settings, TestContext.Current.CancellationToken);

        Assert.Equal(6, api.Requests.Count);
        Assert.Contains(api.Requests, r => r.Contains("sL=es") && r.EndsWith("page=3"));
    }

    [Fact]
    public async Task Downloads_and_unzips()
    {
        var api = new FakeApi();
        var provider = Provider(api);
        var candidates = await provider.SearchAsync(new SubtitleQuery
        {
            MediaType = MediaType.Movie, Title = "The Matrix", Year = 1999, Languages = ["en"],
        }, Settings, TestContext.Current.CancellationToken);

        var content = await provider.DownloadAsync(candidates[0], Settings, TestContext.Current.CancellationToken);
        Assert.Equal(".srt", content.Extension);
        Assert.Contains("Wake up, Neo", Encoding.UTF8.GetString(content.Data));
    }

    [Fact]
    public async Task Reports_http_failures()
    {
        var api = new FakeApi { Status = HttpStatusCode.TooManyRequests };
        var ex = await Assert.ThrowsAsync<SubtitleProviderException>(() => Provider(api).TestAsync(Settings, TestContext.Current.CancellationToken));
        Assert.Contains("rate limit", ex.Message);
    }

    [Fact]
    public async Task Test_succeeds_when_the_search_answers()
    {
        var message = await Provider(new FakeApi()).TestAsync(Settings, TestContext.Current.CancellationToken);
        Assert.Equal("Podnapisi is reachable", message);
    }
}
