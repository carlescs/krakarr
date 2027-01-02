using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

public abstract class ApiTests
{
    private readonly KrakarrFactory _factory;

    protected ApiTests(KrakarrFactory factory) => _factory = factory;

    private HttpClient NewClient() => _factory.CreateClient(new() { HandleCookies = true });

    private async Task<HttpClient> LoggedInClientAsync()
    {
        var client = NewClient();
        var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/status", TestContext.Current.CancellationToken);
        var creds = new { username = "admin", password = "correct-horse", setupToken = KrakarrFactory.TestSetupToken };
        var url = status.GetProperty("setupRequired").GetBoolean() ? "/api/v1/auth/setup" : "/api/v1/auth/login";
        var res = await client.PostAsJsonAsync(url, creds, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
        return client;
    }

    [Fact]
    public async Task Health_is_anonymous()
    {
        var res = await NewClient().GetAsync("/api/v1/health", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Fact]
    public async Task Api_requires_authentication()
    {
        var res = await NewClient().GetAsync("/api/v1/movies", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Setup_then_login_flow()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await LoggedInClientAsync();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/movies", ct)).StatusCode);

        // Setup can only run once.
        var again = await NewClient().PostAsJsonAsync("/api/v1/auth/setup", new { username = "evil", password = "12345678", setupToken = KrakarrFactory.TestSetupToken }, ct);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);

        var wrong = await NewClient().PostAsJsonAsync("/api/v1/auth/login", new { username = "admin", password = "nope-nope" }, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
    }

    [Fact]
    public async Task Logout_ends_the_session_with_no_content()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await LoggedInClientAsync();

        var res = await client.PostAsync("/api/v1/auth/logout", null, ct);

        Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/movies", ct)).StatusCode);
    }

    [Fact]
    public async Task Api_key_authenticates()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await LoggedInClientAsync();
        var general = await client.GetFromJsonAsync<JsonElement>("/api/v1/settings/general", ct);
        var key = general.GetProperty("apiKey").GetString();
        Assert.False(string.IsNullOrEmpty(key));

        var apiClient = NewClient();
        apiClient.DefaultRequestHeaders.Add("X-Api-Key", key);
        Assert.Equal(HttpStatusCode.OK, (await apiClient.GetAsync("/api/v1/qualityprofiles", ct)).StatusCode);

        var bad = NewClient();
        bad.DefaultRequestHeaders.Add("X-Api-Key", "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, (await bad.GetAsync("/api/v1/qualityprofiles", ct)).StatusCode);
    }

    [Fact]
    public async Task Api_key_cannot_read_or_replace_itself_or_change_users()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await LoggedInClientAsync();
        var key = (await client.GetFromJsonAsync<JsonElement>("/api/v1/settings/general", ct)).GetProperty("apiKey").GetString();
        var apiClient = NewClient();
        apiClient.DefaultRequestHeaders.Add("X-Api-Key", key);

        Assert.Equal(HttpStatusCode.OK, (await apiClient.GetAsync("/api/v1/settings/media", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await apiClient.GetAsync("/api/v1/settings/general", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await apiClient.PostAsync("/api/v1/settings/general/regenerate-api-key", null, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await apiClient.PostAsJsonAsync("/api/v1/users", new { username = "backdoor", role = "Admin" }, ct)).StatusCode);
        Assert.Equal(key, (await client.GetFromJsonAsync<JsonElement>("/api/v1/settings/general", ct)).GetProperty("apiKey").GetString());
    }

    [Fact]
    public async Task Api_key_in_the_url_is_ignored_outside_the_calendar_feed()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await LoggedInClientAsync();
        var key = (await client.GetFromJsonAsync<JsonElement>("/api/v1/settings/general", ct)).GetProperty("apiKey").GetString();

        Assert.Equal(HttpStatusCode.Unauthorized, (await NewClient().GetAsync($"/api/v1/qualityprofiles?apikey={key}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await NewClient().GetAsync($"/api/v1/calendar?apikey={key}", ct)).StatusCode);
    }

    [Fact]
    public async Task Seeds_quality_profiles_and_validates_input()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await LoggedInClientAsync();
        var profiles = await client.GetFromJsonAsync<JsonElement[]>("/api/v1/qualityprofiles", ct);
        Assert.Equal(4, profiles!.Length);

        var badIndexer = await client.PostAsJsonAsync("/api/v1/indexers", new { name = "", baseUrl = "not a url" }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, badIndexer.StatusCode);

        var badProfile = await client.PostAsJsonAsync("/api/v1/qualityprofiles", new { name = "x", allowedQualityIds = new[] { 16 }, cutoffQualityId = 17 }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, badProfile.StatusCode);
    }

    [Fact]
    public async Task Settings_round_trip_and_api_key_is_read_only()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await LoggedInClientAsync();
        var original = (await client.GetFromJsonAsync<JsonElement>("/api/v1/settings/general", ct)).GetProperty("apiKey").GetString();

        var put = await client.PutAsJsonAsync("/api/v1/settings/general", new { apiKey = "hijack", instanceName = "Test" }, ct);
        put.EnsureSuccessStatusCode();
        var after = await client.GetFromJsonAsync<JsonElement>("/api/v1/settings/general", ct);
        Assert.Equal(original, after.GetProperty("apiKey").GetString());
        Assert.Equal("Test", after.GetProperty("instanceName").GetString());

        var media = await client.PutAsJsonAsync("/api/v1/settings/media", new { renameFiles = false, movieFolderFormat = "{Movie Title}", movieFileFormat = "{Movie Title}", useHardlinks = true, minimumVideoFileSizeMb = 10 }, ct);
        media.EnsureSuccessStatusCode();
        var mediaAfter = await client.GetFromJsonAsync<JsonElement>("/api/v1/settings/media", ct);
        Assert.False(mediaAfter.GetProperty("renameFiles").GetBoolean());
    }

    [Fact]
    public async Task Wanted_languages_are_normalized_and_published_with_the_catalogue()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await LoggedInClientAsync();
        var put = await client.PutAsJsonAsync("/api/v1/settings/languages", new { preferred = new[] { "ES", "klingon", "en", "es" } }, ct);
        put.EnsureSuccessStatusCode();

        var languages = await client.GetFromJsonAsync<JsonElement>("/api/v1/languages", ct);
        Assert.Equal(["es", "en"], languages.GetProperty("preferred").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains(languages.GetProperty("all").EnumerateArray(), l => l.GetProperty("code").GetString() == "fr");

        (await client.PutAsJsonAsync("/api/v1/settings/languages", new { preferred = Array.Empty<string>() }, ct)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Spa_fallback_does_not_swallow_unknown_api_routes()
    {
        var client = await LoggedInClientAsync();
        var res = await client.GetAsync("/api/v1/does-not-exist", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task QBittorrent_password_is_masked_and_preserved()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await LoggedInClientAsync();
        var settings = new
        {
            client = "QBittorrent",
            qBittorrent = new { url = "http://qbt:8080", username = "admin", password = "hunter22", apiKey = "qbt_secret", tag = "krakarr" },
        };
        (await client.PutAsJsonAsync("/api/v1/settings/downloads", settings, ct)).EnsureSuccessStatusCode();

        var read = await client.GetFromJsonAsync<JsonElement>("/api/v1/settings/downloads", ct);
        Assert.Equal("QBittorrent", read.GetProperty("client").GetString());
        Assert.Equal("********", read.GetProperty("qBittorrent").GetProperty("password").GetString());
        Assert.Equal("********", read.GetProperty("qBittorrent").GetProperty("apiKey").GetString());
        Assert.False(read.GetProperty("qBittorrent").TryGetProperty("usesApiKey", out _));

        // Saving the masked value back keeps the real password (verified through the stored settings).
        var masked = new { client = "QBittorrent", qBittorrent = new { url = "http://qbt:8080", username = "admin", password = "********", apiKey = "********", tag = "krakarr" } };
        (await client.PutAsJsonAsync("/api/v1/settings/downloads", masked, ct)).EnsureSuccessStatusCode();
        using var scope = _factory.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<Krakarr.Data.ISettingsService>()
            .GetAsync<Krakarr.Core.Configuration.DownloadClientSettings>(ct);
        Assert.Equal("hunter22", stored.QBittorrent.Password);
        Assert.Equal("qbt_secret", stored.QBittorrent.ApiKey);

        var noTag = new { client = "QBittorrent", qBittorrent = new { url = "http://qbt:8080", tag = "" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync("/api/v1/settings/downloads", noTag, ct)).StatusCode);

        // Reset so other tests keep using the built-in client.
        (await client.PutAsJsonAsync("/api/v1/settings/downloads", new { client = "Embedded" }, ct)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Repeated_failed_logins_lock_the_username()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = NewClient();
        for (var i = 0; i < 5; i++)
        {
            var res = await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "ghost", password = "wrong-password" }, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }

        var locked = await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "Ghost ", password = "wrong-password" }, ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.True(locked.Headers.RetryAfter?.Delta > TimeSpan.Zero);
    }

    [Fact]
    public async Task Deleting_files_outside_root_folders_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await LoggedInClientAsync();
        var outside = Directory.CreateTempSubdirectory("krakarr-outside");
        await File.WriteAllTextAsync(Path.Combine(outside.FullName, "keep.txt"), "x", ct);
        try
        {
            int id;
            using (var scope = _factory.Services.CreateScope())
            {
                // Simulates a movie stored with an arbitrary path (e.g. added before path validation existed).
                var db = scope.ServiceProvider.GetRequiredService<Krakarr.Data.KrakarrDbContext>();
                var movie = new Krakarr.Core.Domain.Movie { TmdbId = 987654, Title = "Evil", Path = outside.FullName, QualityProfileId = 1 };
                db.Movies.Add(movie);
                await db.SaveChangesAsync(ct);
                id = movie.Id;
            }

            var res = await client.DeleteAsync($"/api/v1/movies/{id}?deleteFiles=true", ct);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.True(File.Exists(Path.Combine(outside.FullName, "keep.txt")));
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/movies/{id}", ct)).StatusCode);
        }
        finally
        {
            outside.Delete(true);
        }
    }

    [Fact]
    public async Task Manual_download_link_must_point_to_a_library_item()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await LoggedInClientAsync();
        var magnet = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=Some.Movie.2020.1080p";

        var unknown = await client.PostAsJsonAsync("/api/v1/downloads/magnet", new { magnet, movieId = 424242 }, ct);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        var both = await client.PostAsJsonAsync("/api/v1/downloads/magnet", new { magnet, movieId = 1, seriesId = 1 }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);
    }

    [Fact]
    public async Task Direct_downloads_check_the_request_and_their_settings()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await LoggedInClientAsync();
        foreach (var body in new object[]
                 {
                     new { url = "not a link" },
                     new { url = "file:///etc/passwd" },
                     new { url = "https://files.example.test/a.mkv", connections = 0 },
                     new { url = "https://files.example.test/a.mkv", connections = 17 },
                     new { url = "https://files.example.test/a.mkv", checksum = "abc" },
                     new { url = "https://files.example.test/a.mkv", savePath = "/etc" },
                 })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/downloads/direct", body, ct)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/v1/downloads/direct", new { url = "https://files.example.test/a.mkv", movieId = 424242 }, ct)).StatusCode);

        const string settings = "/api/v1/settings/downloads";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(settings, new { client = "Direct" }, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(settings, new { client = "Embedded", direct = new { maxActive = 0 } }, ct)).StatusCode);
        (await client.PutAsJsonAsync(settings, new { client = "Embedded" }, ct)).EnsureSuccessStatusCode();
        Assert.Equal(3, (await client.GetFromJsonAsync<JsonElement>(settings, ct)).GetProperty("direct").GetProperty("maxActive").GetInt32());
    }

    [Fact]
    public async Task OpenApi_document_describes_the_endpoints()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await LoggedInClientAsync();
        var doc = await client.GetFromJsonAsync<JsonElement>("/api/openapi/v1.json", ct);
        var paths = doc.GetProperty("paths");
        Assert.True(paths.TryGetProperty("/api/v1/series/{id}", out _));
        Assert.True(paths.TryGetProperty("/api/v1/movies/{id}/releases", out _));
        Assert.True(paths.TryGetProperty("/api/v1/customformats/schema", out _));

        // Bound through [AsParameters] records, but still documented in camelCase.
        var history = paths.GetProperty("/api/v1/history").GetProperty("get").GetProperty("parameters").EnumerateArray();
        Assert.Equal(["desc", "eventType", "movieId", "page", "pageSize", "q", "seriesId", "sort"],
            history.Select(p => p.GetProperty("name").GetString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Torrent_upload_takes_the_raw_file_body()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await LoggedInClientAsync();

        // A multipart form (what a cross-site HTML form can send) is refused.
        using var form = new MultipartFormDataContent { { new ByteArrayContent([1, 2, 3]), "file", "a.torrent" } };
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await client.PostAsync("/api/v1/downloads/torrent", form, ct)).StatusCode);

        using var empty = new ByteArrayContent([]);
        empty.Headers.ContentType = new("application/x-bittorrent");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/v1/downloads/torrent", empty, ct)).StatusCode);

        // The link is validated before the torrent is added, so the query parameters are bound.
        using var file = new ByteArrayContent([1, 2, 3]);
        file.Headers.ContentType = new("application/x-bittorrent");
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/v1/downloads/torrent?movieId=424242", file, ct)).StatusCode);
    }

    [Fact]
    public async Task Bulk_download_actions_validate_and_skip_unknown_torrents()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await LoggedInClientAsync();

        var none = await client.PostAsJsonAsync("/api/v1/downloads/bulk", new { hashes = Array.Empty<string>(), action = "Pause" }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);

        var tooMany = Enumerable.Range(0, 5001).Select(i => i.ToString("x40")).ToArray();
        var big = await client.PostAsJsonAsync("/api/v1/downloads/bulk", new { hashes = tooMany, action = "Resume" }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, big.StatusCode);

        // Torrents that are already gone count as neither done nor failed.
        var unknown = new[] { "ffffffffffffffffffffffffffffffffffffffff", "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee" };
        foreach (var action in new[] { "Pause", "Resume", "Remove" })
        {
            var res = await client.PostAsJsonAsync("/api/v1/downloads/bulk", new { hashes = unknown, action, deleteData = true }, ct);
            res.EnsureSuccessStatusCode();
            var result = await res.Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal(0, result.GetProperty("affected").GetInt32());
            Assert.Equal(0, result.GetProperty("errors").GetArrayLength());
        }
    }

    [Fact]
    public async Task Blocklist_lists_pages_and_deletes_entries()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await LoggedInClientAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Krakarr.Data.KrakarrDbContext>();
            await db.Blocklist.ExecuteDeleteAsync(ct);
            db.Blocklist.AddRange(
                new Krakarr.Core.Domain.BlocklistEntry { SourceTitle = "Old.Release", Reason = "Stalled", Date = DateTimeOffset.UtcNow.AddDays(-1) },
                new Krakarr.Core.Domain.BlocklistEntry { SourceTitle = "New.Release", Indexer = "Tracker", QualityId = Krakarr.Core.Domain.Qualities.WebDl1080.Id });
            await db.SaveChangesAsync(ct);
        }

        var page = await client.GetFromJsonAsync<JsonElement>("/api/v1/blocklist?page=1&pageSize=1", ct);
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        var first = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal("New.Release", first.GetProperty("sourceTitle").GetString());
        Assert.Equal("WEBDL-1080p", first.GetProperty("quality").GetString());

        var id = first.GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/blocklist/{id}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/v1/blocklist/{id}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/v1/blocklist", ct)).StatusCode);
        Assert.Equal(0, (await client.GetFromJsonAsync<JsonElement>("/api/v1/blocklist", ct)).GetProperty("total").GetInt32());

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/v1/downloads/ffffffffffffffffffffffffffffffffffffffff/blocklist", null, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/v1/history/987654/blocklist", null, ct)).StatusCode);
    }
}

public sealed class ApiSqliteTests(KrakarrFactory factory) : ApiTests(factory), IClassFixture<KrakarrFactory>;

public sealed class ApiPostgresTests : ApiTests, IClassFixture<Postgres.PostgresKrakarrFactory>
{
    public ApiPostgresTests(Postgres.PostgresKrakarrFactory factory)
        : base(factory) => factory.SkipIfUnavailable();
}
