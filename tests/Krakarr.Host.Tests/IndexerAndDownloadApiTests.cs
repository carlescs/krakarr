using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Krakarr.Host.Tests;

public sealed class IndexerAndDownloadApiTests(KrakarrFactory factory) : IClassFixture<KrakarrFactory>
{
    [Fact]
    public async Task Indexer_crud_validation_and_status_endpoints_work()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);

        // Invalid indexer (missing URL / bad scheme)
        var bad = await client.PostAsJsonAsync("/api/v1/indexers", new
        {
            name = "BadIdx",
            type = "torznab",
            settings = new { url = "ftp://example.com", apiKey = "secret" },
            enableRss = true,
            enableAutomaticSearch = true,
            enableInteractiveSearch = true,
        }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        // Create valid indexer
        var create = await client.PostAsJsonAsync("/api/v1/indexers", new
        {
            name = "TestTorznab",
            type = "torznab",
            settings = new { url = "https://indexer.example.test/torznab", apiKey = "key123" },
            enabled = true,
            enableRss = true,
            enableAutomaticSearch = true,
            enableInteractiveSearch = true,
            priority = 10,
            defaultLanguage = "en",
            seedRatio = 1.5,
            seedTimeMinutes = 4320,
        }, ct);
        create.EnsureSuccessStatusCode();
        var created = await create.Content.ReadFromJsonAsync<JsonElement>(ct);
        var id = created.GetProperty("id").GetInt32();

        // Duplicate name -> 400
        var dup = await client.PostAsJsonAsync("/api/v1/indexers", new
        {
            name = "TestTorznab",
            type = "torznab",
            settings = new { url = "https://indexer2.example.test/torznab", apiKey = "key123" },
        }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, dup.StatusCode);

        // List & Get & SearchIndexers & Status
        var list = await client.GetFromJsonAsync<JsonElement>("/api/v1/indexers", ct);
        Assert.True(list.GetArrayLength() >= 1);

        var got = await client.GetFromJsonAsync<JsonElement>($"/api/v1/indexers/{id}", ct);
        Assert.Equal("TestTorznab", got.GetProperty("name").GetString());
        Assert.Equal(1.5, got.GetProperty("seedRatio").GetDouble());
        Assert.Equal(4320, got.GetProperty("seedTimeMinutes").GetInt32());

        var negative = await client.PostAsJsonAsync("/api/v1/indexers",
            new { name = "Negative", type = "torznab", settings = new { url = "https://indexer3.example.test" }, seedRatio = -1, seedTimeMinutes = -1 }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, negative.StatusCode);
        var errors = (await negative.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("errors");
        Assert.True(errors.TryGetProperty("seedRatio", out _) && errors.TryGetProperty("seedTimeMinutes", out _));

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/indexers/999999", ct)).StatusCode);

        var searchIndexers = await client.GetFromJsonAsync<JsonElement>("/api/v1/search/indexers", ct);
        Assert.Contains(searchIndexers.EnumerateArray(), e => e.GetProperty("id").GetInt32() == id);

        var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/indexers/status", ct);
        Assert.Equal(JsonValueKind.Array, status.ValueKind);

        // Update
        var update = await client.PutAsJsonAsync($"/api/v1/indexers/{id}", new
        {
            name = "TestTorznabUpdated",
            type = "torznab",
            settings = new { url = "https://indexer.example.test/torznab", apiKey = "key123" },
            enabled = false,
            priority = 5,
        }, ct);
        update.EnsureSuccessStatusCode();

        // Delete & 404
        (await client.DeleteAsync($"/api/v1/indexers/{id}", ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/v1/indexers/{id}", ct)).StatusCode);
    }

    [Fact]
    public async Task Download_and_subtitle_read_endpoints_work()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.AdminClientAsync(ct);

        var downloads = await client.GetFromJsonAsync<JsonElement>("/api/v1/downloads", ct);
        Assert.Equal(JsonValueKind.Array, downloads.ValueKind);

        var media = await client.GetFromJsonAsync<JsonElement>("/api/v1/downloads/media", ct);
        Assert.Equal(JsonValueKind.Array, media.ValueKind);

        var issues = await client.GetFromJsonAsync<JsonElement>("/api/v1/downloads/import-issues", ct);
        Assert.Equal(JsonValueKind.Array, issues.ValueKind);

        var clientStatus = await client.GetFromJsonAsync<JsonElement>("/api/v1/downloads/client", ct);
        Assert.Equal(("embedded", "Built-in"), (clientStatus.GetProperty("name").GetString(), clientStatus.GetProperty("displayName").GetString()));

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/downloads/0000000000000000000000000000000000000000/details", ct)).StatusCode);

        var emptyBulk = await client.PostAsJsonAsync("/api/v1/downloads/bulk", new { hashes = Array.Empty<string>(), action = "Pause" }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, emptyBulk.StatusCode);

        // Subtitles read endpoints
        var languages = await client.GetFromJsonAsync<JsonElement>("/api/v1/subtitles/languages", ct);
        Assert.Equal(JsonValueKind.Array, languages.ValueKind);

        var files = await client.GetFromJsonAsync<JsonElement>("/api/v1/subtitles/files?movieFileId=999999", ct);
        Assert.Equal(JsonValueKind.Array, files.ValueKind);

        var wanted = await client.GetFromJsonAsync<JsonElement>("/api/v1/subtitles/wanted", ct);
        Assert.Equal(JsonValueKind.Object, wanted.ValueKind);
    }
}
