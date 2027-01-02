using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Downloads;
using Krakarr.Indexers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>Search results never show the links indexers put their API key or a passkey in, and can still be grabbed.</summary>
public sealed class ReleaseLinksTests(KrakarrFactory factory) : IClassFixture<KrakarrFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>What must not leak: a made-up key, different on every run.</summary>
    private static readonly string Key = Guid.NewGuid().ToString("N");
    private static readonly string DownloadUrl = $"https://tracker.test/download/1?apikey={Key}";
    private static readonly string MagnetUrl = $"magnet:?xt=urn:btih:{new string('a', 40)}&tr=https%3A%2F%2Ftracker.test%2F{Key}%2Fannounce";

    /// <summary>Two indexers with the same release, so that the better copy replaces the other one in a stream.</summary>
    private sealed class LeakyType : IIndexerClient
    {
        public string Name => "torznab";
        public string DisplayName => "Leaky";
        public IndexerDescriptor Descriptor => new([]);

        public Task<IReadOnlyList<ReleaseInfo>> SearchAsync(IndexerConnection indexer, SearchCriteria criteria, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ReleaseInfo>>([Release(criteria.Season is null ? "Leak.Test.2020.1080p.BluRay" : "Leak.Test.S01E01.1080p.BluRay", indexer)]);

        public Task<IndexerCapabilities> GetCapabilitiesAsync(IndexerConnection indexer, bool refresh = false, CancellationToken ct = default) =>
            throw new NotSupportedException();

        private static ReleaseInfo Release(string title, IndexerConnection indexer) => new()
        {
            Title = title, Guid = $"{DownloadUrl}&from={indexer.Name}", DownloadUrl = DownloadUrl, MagnetUrl = MagnetUrl, InfoUrl = DownloadUrl, Size = 5_000_000_000, Seeders = 10,
        };
    }

    private sealed class RecordingDownloads : IDownloadService
    {
        public List<ReleaseInfo> Grabbed { get; } = [];

        public Task<Download> GrabAsync(ReleaseInfo release, AddTorrentOptions options, CancellationToken ct = default)
        {
            Grabbed.Add(release);
            return Task.FromResult(new Download { InfoHash = new string('a', 40), Name = release.Title, SavePath = "/d", MagnetUri = release.MagnetUrl });
        }
    }

    [Theory]
    [InlineData("search?query=leak", "results", "downloads/release")]
    [InlineData("movies/{movie}/releases", "releases", "movies/{movie}/releases/grab")]
    [InlineData("series/{series}/releases?season=1", "releases", "series/{series}/releases/grab")]
    public async Task Links_are_hidden_and_restored_on_grab(string search, string rows, string grab)
    {
        var downloads = new RecordingDownloads();
        using var app = factory.WithWebHostBuilder(b => b.ConfigureServices(s => s
            .AddSingleton<IndexerDirectory>(new FakeIndexerTypes(new LeakyType())).AddScoped<IDownloadService>(_ => downloads)));
        await factory.AdminClientAsync(Ct); // creates the account
        var client = app.CreateClient();
        using (var scope = app.Services.CreateScope())
        {
            var general = await scope.ServiceProvider.GetRequiredService<ISettingsService>().GetAsync<GeneralSettings>(Ct);
            client.DefaultRequestHeaders.Add("X-Api-Key", general.ApiKey);
        }

        var (movie, series) = await SeedAsync(app.Services);
        string Url(string path) => "/api/v1/" + path.Replace("{movie}", $"{movie}").Replace("{series}", $"{series}");

        var text = await client.GetStringAsync(Url(search), Ct);
        Assert.DoesNotContain(Key, text);
        var release = Assert.Single(JsonDocument.Parse(text).RootElement.GetProperty(rows).EnumerateArray()).GetProperty("release");

        using var request = new HttpRequestMessage(HttpMethod.Get, Url(search));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(SearchStream.ContentType));
        var stream = await (await client.SendAsync(request, Ct)).Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain(Key, stream);
        // The ids that replaced and order refer to are those of the rows.
        var events = stream.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        var ids = events.Where(e => e.GetProperty("type").GetString() == "releases").SelectMany(e => e.GetProperty("releases").EnumerateArray())
            .Select(r => r.GetProperty("release").GetProperty("guid").GetString()).ToList();
        Assert.Equal(release.GetProperty("guid").GetString(), Assert.Single(events[^1].GetProperty("order").EnumerateArray()).GetString());
        Assert.Contains(release.GetProperty("guid").GetString(), ids);
        Assert.All(events.Where(e => e.TryGetProperty("replaced", out var r) && r.ValueKind == JsonValueKind.Array)
            .SelectMany(e => e.GetProperty("replaced").EnumerateArray()), r => Assert.Contains(r.GetString(), ids));

        var grabbed = await client.PostAsJsonAsync(Url(grab), new { release }, Ct);
        Assert.Equal(HttpStatusCode.OK, grabbed.StatusCode);
        Assert.DoesNotContain(Key, await grabbed.Content.ReadAsStringAsync(Ct));
        var sent = Assert.Single(downloads.Grabbed);
        Assert.Equal((DownloadUrl, MagnetUrl), (sent.DownloadUrl, sent.MagnetUrl));

        var forged = JsonSerializer.Deserialize<Dictionary<string, object?>>(release)!;
        forged["linkToken"] = "forged";
        var refused = await client.PostAsJsonAsync(Url(grab), new { release = forged }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("Search again", await refused.Content.ReadAsStringAsync(Ct));
        Assert.Single(downloads.Grabbed);
    }

    [Fact]
    public void Expired_tokens_are_refused_and_own_links_accepted()
    {
        var provider = new EphemeralDataProtectionProvider();
        var links = new ReleaseLinks(provider);
        var expired = provider.CreateProtector(ReleaseLinks.Purpose).ToTimeLimitedDataProtector()
            .Protect(JsonSerializer.Serialize(new ReleaseLinks.Links(DownloadUrl, null)), DateTimeOffset.UtcNow.AddMinutes(-1));
        var release = new ReleaseInfo { Title = "t", Guid = "g" };

        Assert.Throws<InvalidOperationException>(() => links.Restore(release with { LinkToken = expired }));
        Assert.Equal(MagnetUrl, links.Restore(release with { MagnetUrl = MagnetUrl }).MagnetUrl);
        Assert.Null(links.Hide(release).LinkToken);
    }

    [Theory]
    [InlineData("https://tracker.test/details.php?id=12345", true)]
    [InlineData("https://tracker.test/torrent/123/the-matrix-1999-1080p-bluray", true)]
    [InlineData("https://tracker.test/details?id=1&passkey=short", false)]
    [InlineData("https://tracker.test/details?id=1&torrent_pass=short", false)]
    [InlineData("https://tracker.test/0123456789abcdef0123456789abcdef/details", false)]
    [InlineData("https://user@tracker.test/details", false)]
    [InlineData("magnet:?xt=urn:btih:1", false)]
    [InlineData("not a link", false)]
    [InlineData(null, false)]
    public void Info_link_is_kept_only_without_credentials(string? url, bool kept) =>
        Assert.Equal(kept ? url : null, new ReleaseLinks(new EphemeralDataProtectionProvider()).Hide(new ReleaseInfo { Title = "t", Guid = "g", InfoUrl = url }).InfoUrl);

    private static async Task<(int Movie, int Series)> SeedAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        await db.Movies.ExecuteDeleteAsync(Ct);
        await db.Series.ExecuteDeleteAsync(Ct);
        await db.Indexers.ExecuteDeleteAsync(Ct);
        var profile = await db.QualityProfiles.OrderBy(p => p.Id).FirstAsync(Ct);
        var movie = new Movie { TmdbId = 1, Title = "Leak Test", SortTitle = "leak test", Year = 2020, Path = "/m/leak", QualityProfileId = profile.Id, Status = MovieStatus.Released };
        var series = new Core.Domain.Series
        {
            TmdbId = 2, Title = "Leak Test", SortTitle = "leak test", Path = "/s/leak", QualityProfileId = profile.Id,
            Episodes = [new Episode { SeasonNumber = 1, EpisodeNumber = 1, AirDate = new DateOnly(2020, 1, 1) }],
        };
        db.AddRange(movie, series,
            new Indexer { Name = "First", Type = "torznab", Priority = 30 },
            new Indexer { Name = "Second", Type = "torznab", Priority = 10 });
        await db.SaveChangesAsync(Ct);
        return (movie.Id, series.Id);
    }
}
