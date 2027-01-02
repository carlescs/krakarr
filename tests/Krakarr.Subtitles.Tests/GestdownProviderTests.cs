using System.Net;
using System.Text;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Subtitles.Gestdown;
using Microsoft.Extensions.Configuration;

namespace Krakarr.Subtitles.Tests;

public class GestdownProviderTests
{
    private const string ShowId = "2bf0d5c6-0b4a-4a8e-9d3c-1f4b8f0e5a10";

    private sealed class FakeApi : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public HttpStatusCode TvdbStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode SubtitlesStatus { get; set; } = HttpStatusCode.OK;
        public string SubtitlesJson { get; set; } = """
            {
              "matchingSubtitles": [
                {"subtitleId": "a1", "version": "AMZN-NTb", "completed": true, "hearingImpaired": false, "corrected": true, "hd": true,
                 "downloadUri": "/subtitles/download/a1", "language": "English", "downloadCount": 812},
                {"subtitleId": "a2", "version": "720p WEB-DL", "completed": false, "hearingImpaired": false, "corrected": false, "hd": true,
                 "downloadUri": "/subtitles/download/a2", "language": "English", "downloadCount": 3},
                {"subtitleId": "a3", "version": "DIMENSION", "release": "Breaking.Bad.S02E05.720p.HDTV.x264-DIMENSION", "completed": true, "hearingImpaired": true, "corrected": false, "hd": false,
                 "downloadUri": "/subtitles/download/a3", "language": "English", "downloadCount": 40}
              ],
              "episode": {"season": 2, "number": 5, "title": "Hazard Pay", "show": "Breaking Bad"}
            }
            """;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            Requests.Add(path);
            HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            var shows = $$"""{"shows":[{"id":"{{ShowId}}","name":"Breaking Bad","nbSeasons":5,"tvDbId":81189}]}""";
            return Task.FromResult(path switch
            {
                "/shows/external/tvdb/81189" => TvdbStatus == HttpStatusCode.OK ? Json(shows) : new HttpResponseMessage(TvdbStatus),
                "/shows/search/Breaking Bad" => Json($$"""{"shows":[{"id":"other","name":"Breaking Bad Behind the Scenes"},{"id":"{{ShowId}}","name":"Breaking Bad"}]}"""),
                $"/subtitles/get/{ShowId}/2/5/English" => SubtitlesStatus == HttpStatusCode.OK ? Json(SubtitlesJson) : new HttpResponseMessage(SubtitlesStatus),
                "/subtitles/download/a1" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("1\n00:00:01,000 --> 00:00:02,000\nSay my name.\n") },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        }
    }

    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h, disposeHandler: false);
    }

    private static GestdownProvider Provider(FakeApi api) => new(
        new Factory(api),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Gestdown:BaseUrl"] = "https://gestdown.test" }).Build());

    private static readonly SubtitleSettings Settings = new() { Gestdown = new GestdownSettings { Enabled = true } };

    private static SubtitleQuery Episode(int? tvdbId = 81189) => new()
    {
        MediaType = MediaType.Series, Title = "Breaking Bad", TvdbId = tvdbId, SeasonNumber = 2, EpisodeNumber = 5, Languages = ["en"],
    };

    [Fact]
    public void Is_off_until_enabled()
    {
        var provider = Provider(new FakeApi());
        Assert.False(provider.IsConfigured(new SubtitleSettings()));
        Assert.True(provider.IsConfigured(Settings));
    }

    [Fact]
    public async Task Finds_the_show_by_tvdb_id_and_maps_completed_subtitles()
    {
        var api = new FakeApi();
        var results = await Provider(api).SearchAsync(Episode(), Settings, TestContext.Current.CancellationToken);

        Assert.Equal(["/shows/external/tvdb/81189", $"/subtitles/get/{ShowId}/2/5/English"], api.Requests);
        Assert.Equal(["/subtitles/download/a1", "/subtitles/download/a3"], results.Select(r => r.Payload));
        var first = results[0];
        Assert.Equal("gestdown", first.Provider);
        Assert.Equal("en", first.Language);
        Assert.True(first.MatchedById);
        Assert.True(first.TrustedUploader);
        Assert.Equal(812, first.Downloads);
        Assert.Equal((2, 5), (first.SeasonNumber, first.EpisodeNumber));
        Assert.Equal(["Breaking.Bad.S02E05.AMZN-NTb"], first.ReleaseNames);
        Assert.True(results[1].HearingImpaired);
        Assert.Equal(["Breaking.Bad.S02E05.720p.HDTV.x264-DIMENSION", "Breaking.Bad.S02E05.DIMENSION"], results[1].ReleaseNames);
    }

    [Fact]
    public async Task Falls_back_to_the_show_named_exactly_like_the_series()
    {
        var api = new FakeApi { TvdbStatus = HttpStatusCode.NotFound };
        var results = await Provider(api).SearchAsync(Episode(), Settings, TestContext.Current.CancellationToken);

        Assert.Contains("/shows/search/Breaking Bad", api.Requests);
        Assert.Contains($"/subtitles/get/{ShowId}/2/5/English", api.Requests);
        Assert.Equal(2, results.Count);
        Assert.False(results[0].MatchedById);
    }

    [Fact]
    public async Task Skips_movies_without_a_request()
    {
        var api = new FakeApi();
        var results = await Provider(api).SearchAsync(new SubtitleQuery { MediaType = MediaType.Movie, Title = "Heat", Year = 1995, Languages = ["en"] },
            Settings, TestContext.Current.CancellationToken);
        Assert.Empty(results);
        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task Nothing_found_is_empty_but_a_show_being_fetched_is_an_error()
    {
        var notFound = new FakeApi { SubtitlesStatus = HttpStatusCode.NotFound };
        Assert.Empty(await Provider(notFound).SearchAsync(Episode(), Settings, TestContext.Current.CancellationToken));

        var locked = new FakeApi { SubtitlesStatus = HttpStatusCode.Locked };
        var ex = await Assert.ThrowsAsync<SubtitleProviderException>(() => Provider(locked).SearchAsync(Episode(), Settings, TestContext.Current.CancellationToken));
        Assert.Contains("try again later", ex.Message);
    }

    [Fact]
    public async Task Downloads_the_subtitle_and_refuses_links_to_other_hosts()
    {
        var provider = Provider(new FakeApi());
        var candidates = await provider.SearchAsync(Episode(), Settings, TestContext.Current.CancellationToken);
        var content = await provider.DownloadAsync(candidates[0], Settings, TestContext.Current.CancellationToken);
        Assert.Equal(".srt", content.Extension);
        Assert.Contains("Say my name", Encoding.UTF8.GetString(content.Data));

        await Assert.ThrowsAsync<SubtitleProviderException>(() => provider.DownloadAsync(
            candidates[0] with { Payload = "https://evil.test/x" }, Settings, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Maps_language_names()
    {
        Assert.Equal("English", GestdownProvider.ToGestdownLanguage("en"));
        Assert.Equal("Portuguese (Brazilian)", GestdownProvider.ToGestdownLanguage("pt-br"));
        Assert.Equal("Catalan", GestdownProvider.ToGestdownLanguage("ca"));
    }
}
