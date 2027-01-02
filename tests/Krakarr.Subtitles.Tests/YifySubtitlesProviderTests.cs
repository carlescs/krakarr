using System.IO.Compression;
using System.Net;
using System.Text;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Subtitles.YifySubtitles;
using Microsoft.Extensions.Configuration;

namespace Krakarr.Subtitles.Tests;

public class YifySubtitlesProviderTests
{
    private sealed class FakeApi : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public HttpStatusCode PageStatus { get; set; } = HttpStatusCode.OK;
        public string MovieHtml { get; set; } = """
            <html><body><table>
            <tr data-id="119081">
              <td class="rating-cell"><span class="label label-success">12</span></td>
              <td class="flag-cell"><span class="flag flag-gb"></span><span class="sub-lang">English</span></td>
              <td><a href="/subtitles/the-matrix-1999-english-yify-119081"><span class="text-muted">subtitle</span> The.Matrix.1999.1080p.BluRay.x264-YIFY<br />The.Matrix.1999.720p.BluRay.x264-YIFY</a></td>
              <td class="other-cell"></td>
            </tr>
            <tr data-id="119082">
              <td class="rating-cell"><span class="label">3</span></td>
              <td class="flag-cell"><span class="flag flag-es"></span><span class="sub-lang">Spanish</span></td>
              <td><a href="/subtitles/the-matrix-1999-spanish-yify-119082"><span class="text-muted">subtitle</span> The.Matrix.1999.1080p.BluRay</a></td>
              <td class="other-cell"><span class="hi">HI</span></td>
            </tr>
            <tr data-id="119083">
              <td class="rating-cell"><span class="label">5</span></td>
              <td class="flag-cell"><span class="flag flag-fr"></span><span class="sub-lang">French</span></td>
              <td><a href="/subtitles/the-matrix-1999-french-yify-119083"><span class="text-muted">subtitle</span> The.Matrix.1999</a></td>
              <td class="other-cell"></td>
            </tr>
            </table></body></html>
            """;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath == "/movie-imdb/tt0133093")
            {
                return Task.FromResult(PageStatus == HttpStatusCode.OK
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(MovieHtml, Encoding.UTF8, "text/html") }
                    : new HttpResponseMessage(PageStatus));
            }

            if (request.RequestUri.AbsolutePath == "/subtitle/the-matrix-1999-english-yify-119081.zip")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ZipWith("The.Matrix.srt", "1\n00:00:01,000 --> 00:00:02,000\nWake up, Neo.\n")) });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h, disposeHandler: false);
    }

    private static byte[] ZipWith(string fileName, string content)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry(fileName);
            using var w = new StreamWriter(entry.Open(), Encoding.UTF8);
            w.Write(content);
        }
        return ms.ToArray();
    }

    private static YifySubtitlesProvider Provider(FakeApi api) => new(
        new Factory(api),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["YifySubtitles:BaseUrl"] = "https://yify.test" }).Build());

    private static readonly SubtitleSettings Settings = new()
    {
        Providers = { ["yifysubtitles"] = new SubtitleProviderSettings { Enabled = true } },
    };

    [Fact]
    public void Is_off_until_enabled_and_movies_only()
    {
        var provider = Provider(new FakeApi());
        Assert.False(provider.IsConfigured(new SubtitleSettings()));
        Assert.True(provider.IsConfigured(Settings));
        Assert.Equal(SubtitleProviderMedia.MoviesOnly, provider.Descriptor.Media);
    }

    [Fact]
    public async Task Ignores_series_and_missing_imdb()
    {
        var api = new FakeApi();
        var provider = Provider(api);
        var ct = TestContext.Current.CancellationToken;

        Assert.Empty(await provider.SearchAsync(new SubtitleQuery { MediaType = MediaType.Series, Title = "Lost", ImdbId = "tt0411008", SeasonNumber = 1, EpisodeNumber = 1, Languages = ["en"] }, Settings, ct));
        Assert.Empty(await provider.SearchAsync(new SubtitleQuery { MediaType = MediaType.Movie, Title = "The Matrix", Languages = ["en"] }, Settings, ct));
        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task Searches_by_imdb_filters_languages_and_downloads_zip()
    {
        var api = new FakeApi();
        var provider = Provider(api);
        var ct = TestContext.Current.CancellationToken;

        var results = await provider.SearchAsync(new SubtitleQuery
        {
            MediaType = MediaType.Movie,
            Title = "The Matrix",
            Year = 1999,
            ImdbId = "tt0133093",
            Languages = ["en", "es"],
        }, Settings, ct);

        Assert.Equal(2, results.Count);
        Assert.Equal("the-matrix-1999-english-yify-119081", results[0].Payload);
        Assert.Equal("en", results[0].Language);
        Assert.Equal(["The.Matrix.1999.1080p.BluRay.x264-YIFY", "The.Matrix.1999.720p.BluRay.x264-YIFY"], results[0].ReleaseNames);
        Assert.Equal(12, results[0].Downloads);
        Assert.True(results[0].MatchedById);
        Assert.False(results[0].HearingImpaired);

        Assert.Equal("es", results[1].Language);
        Assert.True(results[1].HearingImpaired);

        var downloaded = await provider.DownloadAsync(results[0], Settings, ct);
        Assert.Equal(".srt", downloaded.Extension);
        Assert.Contains("Wake up, Neo.", Encoding.UTF8.GetString(downloaded.Data));
    }

    [Fact]
    public async Task Rejects_unsafe_payloads_on_download()
    {
        var provider = Provider(new FakeApi());
        var candidate = new SubtitleCandidate { Provider = "yifysubtitles", Payload = "../evil", Language = "en" };
        await Assert.ThrowsAsync<SubtitleProviderException>(() => provider.DownloadAsync(candidate, Settings, TestContext.Current.CancellationToken));
    }
}
