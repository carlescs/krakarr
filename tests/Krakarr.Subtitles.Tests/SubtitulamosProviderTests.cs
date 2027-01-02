using System.Net;
using System.Text;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Subtitles.Subtitulamos;
using Microsoft.Extensions.Configuration;

namespace Krakarr.Subtitles.Tests;

public class SubtitulamosProviderTests
{
    private sealed class FakeApi : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            Requests.Add(path);

            if (path == "/search/query?q=Westworld")
                return Task.FromResult(Json("""[{"show_id":343,"show_name":"Westworld"}]"""));

            // Season redirect lands on latest episode (4x08), with season/episode choice links.
            if (path == "/shows/343/season/2")
            {
                return Task.FromResult(Html("""
                    <div class="blue-b text small" id="episode-numbers">(4x08)</div>
                    <div id="season-choices" class="choices">
                      <a href="/episodes/2161/westworld-2x01-journey" class="choice ">2</a>
                      <a href="/episodes/9424/westworld-4x01-auguries" class="choice selected">4</a>
                    </div>
                    """));
            }

            if (path == "/episodes/2161/westworld-2x01-journey")
            {
                return Task.FromResult(Html("""
                    <div class="blue-b text small" id="episode-numbers">(2x01)</div>
                    <div id="season-choices" class="choices">
                      <a href="/episodes/2161/westworld-2x01-journey" class="choice selected">2</a>
                    </div>
                    <div id="episode-choices" class="choices">
                      <a href="/episodes/2161/westworld-2x01-journey" class="choice selected">1</a>
                      <a href="/episodes/2165/westworld-2x03-virtu" class="choice ">3</a>
                    </div>
                    """));
            }

            if (path == "/episodes/2165/westworld-2x03-virtu")
            {
                return Task.FromResult(Html("""
                    <div class="blue-b text small" id="episode-numbers">(2x03)</div>
                    <div id="languages">
                      <div class="language-container">
                        <div class="text small bold blue-a language-name" data-lang-id="5">Español (España)</div>
                        <div class="language-content">
                          <div class="version-container ">
                            <p class="text mini">versión</p>
                            <p class="text tiny spaced bold">NTb/ION10</p>
                            <div class="version-info">
                              <div class="version-buttons">
                                <a rel="nofollow" href="/subtitles/24125/download"><div class="download-button"></div></a>
                              </div>
                            </div>
                          </div>
                        </div>
                      </div>
                      <div class="language-container">
                        <div class="text small bold blue-a language-name" data-lang-id="1">English</div>
                        <div class="language-content">
                          <div class="version-container ">
                            <p class="text mini">versión</p>
                            <p class="text tiny spaced bold">AMZN</p>
                            <div class="version-info">
                              <div class="version-buttons"></div>
                            </div>
                          </div>
                        </div>
                      </div>
                    </div>
                    """));
            }

            if (path == "/subtitles/24125/download")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("1\n00:00:01,000 --> 00:00:02,000\nHola.\n") });

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Json(string s) => new(HttpStatusCode.OK) { Content = new StringContent(s, Encoding.UTF8, "application/json") };
        private static HttpResponseMessage Html(string s) => new(HttpStatusCode.OK) { Content = new StringContent(s, Encoding.UTF8, "text/html") };
    }

    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h, disposeHandler: false);
    }

    private static SubtitulamosProvider Provider(FakeApi api) => new(
        new Factory(api),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Subtitulamos:BaseUrl"] = "https://subtitulamos.test" }).Build());

    private static readonly SubtitleSettings Settings = new()
    {
        Providers = { ["subtitulamos"] = new SubtitleProviderSettings { Enabled = true } },
    };

    [Fact]
    public void Is_off_until_enabled_and_episodes_only()
    {
        var provider = Provider(new FakeApi());
        Assert.False(provider.IsConfigured(new SubtitleSettings()));
        Assert.True(provider.IsConfigured(Settings));
        Assert.Equal(SubtitleProviderMedia.EpisodesOnly, provider.Descriptor.Media);
    }

    [Fact]
    public async Task Navigates_season_and_episode_and_parses_downloadable_subtitles()
    {
        var api = new FakeApi();
        var provider = Provider(api);
        var ct = TestContext.Current.CancellationToken;

        var results = await provider.SearchAsync(new SubtitleQuery
        {
            MediaType = MediaType.Series,
            Title = "Westworld",
            SeasonNumber = 2,
            EpisodeNumber = 3,
            Languages = ["es", "en"],
        }, Settings, ct);

        Assert.Single(results);
        var sub = results[0];
        Assert.Equal("24125", sub.Payload);
        Assert.Equal("es", sub.Language);
        Assert.Equal((2, 3), (sub.SeasonNumber, sub.EpisodeNumber));
        Assert.Contains("Westworld.S02E03.NTb", sub.ReleaseNames);
        Assert.Contains("Westworld.S02E03.ION10", sub.ReleaseNames);

        var downloaded = await provider.DownloadAsync(sub, Settings, ct);
        Assert.Equal(".srt", downloaded.Extension);
        Assert.Contains("Hola.", Encoding.UTF8.GetString(downloaded.Data));
    }

    [Fact]
    public async Task Test_checks_reachability()
    {
        var msg = await Provider(new FakeApi()).TestAsync(Settings, TestContext.Current.CancellationToken);
        Assert.Equal("Subtitulamos.tv is reachable", msg);
    }
}
