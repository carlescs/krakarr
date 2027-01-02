using System.Net;
using System.Text;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Subtitles.Subdivx;
using Microsoft.Extensions.Configuration;

namespace Krakarr.Subtitles.Tests;

public class SubdivxProviderTests
{
    private sealed class FakeApi : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public string? LastAuth { get; private set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public byte[] DownloadBytes { get; set; } = Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nHola.\n");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.PathAndQuery);
            LastAuth = request.Headers.Authorization?.ToString();

            if (Status != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(Status));

            if (request.RequestUri.AbsolutePath == "/api/subtitles/search")
            {
                const string json = """
                    {
                      "items": [
                        {
                          "id": "sub-1",
                          "video_type": "movie",
                          "title": "The Matrix",
                          "description": "The.Matrix.1999.1080p.BluRay.x264-GROUP",
                          "downloads": 420
                        },
                        {
                          "id": "sub-2",
                          "video_type": "episode",
                          "title": "Dexter",
                          "season": 1,
                          "episode": 2,
                          "description": "Dexter.S01E02.WEB-DL-NTb",
                          "downloads": 55
                        }
                      ],
                      "total": 2
                    }
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
            }

            if (request.RequestUri.AbsolutePath == "/api/subtitles/sub-1/download")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(DownloadBytes) });

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h, disposeHandler: false);
    }

    private static SubdivxProvider Provider(FakeApi api) => new(
        new Factory(api),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Subdivx:BaseUrl"] = "https://subx.test" }).Build());

    private static readonly SubtitleSettings Settings = new()
    {
        Providers = { ["subdivx"] = new SubtitleProviderSettings { Enabled = true, ApiKey = "subx-secret" } },
    };

    [Fact]
    public void Requires_enabled_and_api_key()
    {
        var provider = Provider(new FakeApi());
        Assert.False(provider.IsConfigured(new SubtitleSettings()));
        Assert.False(provider.IsConfigured(new SubtitleSettings { Providers = { ["subdivx"] = new SubtitleProviderSettings { Enabled = true } } }));
        Assert.True(provider.IsConfigured(Settings));
    }

    [Fact]
    public async Task Only_searches_when_spanish_is_requested()
    {
        var api = new FakeApi();
        var results = await Provider(api).SearchAsync(
            new SubtitleQuery { MediaType = MediaType.Movie, Title = "The Matrix", Year = 1999, Languages = ["en", "fr"] },
            Settings,
            TestContext.Current.CancellationToken);

        Assert.Empty(results);
        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task Searches_movies_and_episodes_with_bearer_token_and_downloads()
    {
        var api = new FakeApi();
        var provider = Provider(api);
        var ct = TestContext.Current.CancellationToken;

        var movieResults = await provider.SearchAsync(
            new SubtitleQuery { MediaType = MediaType.Movie, Title = "The Matrix", Year = 1999, Languages = ["es"] },
            Settings, ct);

        Assert.Equal("Bearer subx-secret", api.LastAuth);
        Assert.Contains(movieResults, r => r.Payload == "sub-1" && r.Language == "es" && r.Downloads == 420);

        var epResults = await provider.SearchAsync(
            new SubtitleQuery { MediaType = MediaType.Series, Title = "Dexter", SeasonNumber = 1, EpisodeNumber = 2, Languages = ["es"] },
            Settings, ct);

        Assert.Single(epResults);
        Assert.Equal("sub-2", epResults[0].Payload);
        Assert.Equal((1, 2), (epResults[0].SeasonNumber, epResults[0].EpisodeNumber));

        var downloaded = await provider.DownloadAsync(movieResults[0], Settings, ct);
        Assert.Equal(".srt", downloaded.Extension);
        Assert.Contains("Hola.", Encoding.UTF8.GetString(downloaded.Data));
    }

    [Fact]
    public async Task Rejects_rar_archives_with_clear_error()
    {
        var api = new FakeApi { DownloadBytes = "Rar!\x1a\x07\x00"u8.ToArray() };
        var provider = Provider(api);
        var candidate = new SubtitleCandidate { Provider = "subdivx", Payload = "sub-1", Language = "es" };
        var ex = await Assert.ThrowsAsync<SubtitleProviderException>(() => provider.DownloadAsync(candidate, Settings, TestContext.Current.CancellationToken));
        Assert.Contains("RAR", ex.Message);
    }

    [Fact]
    public async Task Test_reports_invalid_api_key()
    {
        var api = new FakeApi { Status = HttpStatusCode.Unauthorized };
        var ex = await Assert.ThrowsAsync<SubtitleProviderException>(() => Provider(api).TestAsync(Settings, TestContext.Current.CancellationToken));
        Assert.Contains("rejected", ex.Message);
    }

    [Fact]
    public void Descriptor_identifies_subx_api()
    {
        var provider = Provider(new FakeApi());
        Assert.Equal("Subdivx (SubX)", provider.DisplayName);
        Assert.Contains("subx-api.duckdns.org", provider.Descriptor.Description);
        var field = Assert.Single(provider.Descriptor.Fields!);
        Assert.Contains("https://subx-api.duckdns.org", field.Hint);
    }
}
