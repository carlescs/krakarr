using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Series;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>Choosing where metadata comes from through the API, and what is left of a source while its plugin is unloaded.</summary>
public sealed class MetadataSettingsTests(KrakarrFactory factory) : IClassFixture<KrakarrFactory>
{
    private const string Path = "/api/v1/settings/metadata";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Different on every run.</summary>
    private readonly string _secret = Guid.NewGuid().ToString("N");

    private async Task<MetadataSettings> StoredAsync()
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ISettingsService>().GetAsync<MetadataSettings>(Ct);
    }

    [Fact]
    public async Task Secrets_are_masked_and_kept_also_while_the_plugin_is_unloaded()
    {
        var client = await factory.AdminClientAsync(Ct);
        try
        {
            var body = new { seriesSource = "TVDB", seriesSources = new { tvdb = new { apiKey = _secret, pin = "" } } };
            (await client.PutAsJsonAsync(Path, body, Ct)).EnsureSuccessStatusCode();
            var read = await client.GetFromJsonAsync<JsonElement>(Path, Ct);
            Assert.Equal("tvdb", read.GetProperty("seriesSource").GetString());
            Assert.Equal(Secrets.Mask, read.GetProperty("seriesSources").GetProperty("tvdb").GetProperty("apiKey").GetString());
            (await client.PutAsJsonAsync(Path, read, Ct)).EnsureSuccessStatusCode();
            Assert.Equal(_secret, (await StoredAsync()).SeriesSources["tvdb"].Text("apiKey"));
            Assert.Equal([("tmdb", true), ("tvdb", true)], await SourcesAsync(client));

            await PluginAsync(client, "unload");
            Assert.Equal([("tmdb", true), ("tvdb", false)], await SourcesAsync(client));
            var hidden = await client.GetStringAsync(Path, Ct);
            Assert.DoesNotContain(_secret, hidden);
            var lookup = await client.GetAsync("/api/v1/series/lookup?term=dark", Ct);
            Assert.False(lookup.IsSuccessStatusCode);
            Assert.Contains("plugin isn't loaded", (await lookup.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("detail").GetString());

            // The rest of the settings can still be saved, and nothing of the source is lost.
            (await client.PutAsync(Path, new StringContent(hidden, Encoding.UTF8, "application/json"), Ct)).EnsureSuccessStatusCode();
            (await client.PutAsJsonAsync(Path, new { language = "es-ES" }, Ct)).EnsureSuccessStatusCode();
            Assert.Equal(("tmdb", "es-ES", _secret), ((await StoredAsync()).SeriesSource, (await StoredAsync()).Language, (await StoredAsync()).SeriesSources["tvdb"].Text("apiKey")));
        }
        finally
        {
            await PluginAsync(client, "load");
            (await client.PutAsJsonAsync(Path, new { seriesSource = "tmdb" }, Ct)).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task A_source_that_is_unknown_or_not_set_up_cannot_be_selected()
    {
        var client = await factory.AdminClientAsync(Ct);
        foreach (var name in new[] { "nonsense", "tvdb" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(Path, new { seriesSource = name }, Ct)).StatusCode);
        Assert.Equal(MetadataSettings.Tmdb, (await StoredAsync()).SeriesSource);
    }

    [Fact]
    public async Task Ratings_and_scene_mapping_are_off_until_a_provider_is_selected()
    {
        var client = await factory.AdminClientAsync(Ct);
        Assert.Equal([("", true), ("omdb", true)], await SourcesAsync(client, "ratings-providers"));
        Assert.Equal([("", true), ("thexem", true)], await SourcesAsync(client, "scene-mapping-providers"));
        foreach (object body in new object[] { new { ratingsProvider = "omdb" }, new { ratingsProvider = "nonsense" }, new { sceneMappingProvider = "nonsense" }, new { ratingsDailyLimit = -1 } })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(Path, body, Ct)).StatusCode);

        (await client.PutAsJsonAsync(Path, new { sceneMappingProvider = "thexem" }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(("", "thexem"), ((await StoredAsync()).RatingsProvider, (await StoredAsync()).SceneMappingProvider));
        (await client.PutAsJsonAsync(Path, new { }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal("", (await StoredAsync()).SceneMappingProvider);
    }

    [Theory]
    [InlineData("""{"tmdbApiKey":"t","seriesSource":"Tvdb","tvdbApiKey":"k","tvdbPin":"1","omdbApiKey":"o","omdbDailyLimit":70,"sceneMapping":true}""", "tvdb", "k", "1", "o", 70, "thexem")]
    [InlineData("""{"tmdbApiKey":"t","seriesSource":"Tmdb","tvdbApiKey":"k","tvdbPin":null,"omdbApiKey":null,"omdbDailyLimit":500,"sceneMapping":false}""", "tmdb", "k", null, null, 500, "")]
    [InlineData("""{"tmdbApiKey":"t","seriesSource":"Tmdb","tvdbApiKey":null}""", "tmdb", null, null, null, 500, "")]
    [InlineData("""{"tmdbApiKey":"t","seriesSource":"tvdb","seriesSources":{"tvdb":{"apiKey":"k"}},"omdbApiKey":"o","omdbDailyLimit":0,"sceneMapping":true}""", "tvdb", "k", null, "o", 0, "thexem")]
    public async Task Settings_of_older_versions_are_converted(string old, string source, string? key, string? pin, string? omdb, int limit, string mapping)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var cache = new SettingsCache();
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == MetadataSettings.SectionKey, Ct);
        if (row is null)
        {
            row = new SettingEntry { Key = MetadataSettings.SectionKey, Value = "{}" };
            db.Settings.Add(row);
        }

        var before = row.Value;
        try
        {
            row.Value = old;
            await db.SaveChangesAsync(Ct);
            await LegacyMetadataSettings.ConvertAsync(db, cache, Ct);

            var settings = await new SettingsService(db, cache).GetAsync<MetadataSettings>(Ct);
            Assert.Equal(("t", source, limit), (settings.TmdbApiKey, settings.SeriesSource, settings.RatingsDailyLimit));
            var values = settings.SeriesSources.GetValueOrDefault("tvdb");
            Assert.Equal((key, pin), (values?.Text("apiKey"), values?.Text("pin")));
            Assert.Equal((omdb is null ? "" : "omdb", omdb), (settings.RatingsProvider, settings.RatingsProviders.GetValueOrDefault("omdb")?.Text("apiKey")));
            Assert.Equal((mapping, mapping.Length > 0), (settings.SceneMappingProvider, settings.SceneMappingProviders.ContainsKey("thexem")));
            foreach (var gone in new[] { "tvdbApiKey", "omdbApiKey", "omdbDailyLimit", "sceneMapping\"" }) Assert.DoesNotContain(gone, row.Value);

            var converted = row.Value;
            await LegacyMetadataSettings.ConvertAsync(db, cache, Ct);
            Assert.Equal(converted, row.Value); // nothing left to convert
        }
        finally
        {
            row.Value = before;
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private static async Task<List<(string?, bool)>> SourcesAsync(HttpClient client, string setting = "series-sources") =>
        (await client.GetFromJsonAsync<JsonElement>($"/api/v1/settings/{setting}", Ct)).EnumerateArray()
            .Select(s => (s.GetProperty("name").GetString(), s.GetProperty("available").GetBoolean())).ToList();

    private static async Task PluginAsync(HttpClient client, string action) =>
        (await client.PostAsync(new Uri($"/api/v1/plugins/series/Krakarr.Series.Tvdb/{action}", UriKind.Relative), null, CancellationToken.None)).EnsureSuccessStatusCode();
}
