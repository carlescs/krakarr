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

/// <summary>Choosing where series come from through the API, and what is left of a source while its plugin is unloaded.</summary>
public sealed class SeriesSourceSettingsTests(KrakarrFactory factory) : IClassFixture<KrakarrFactory>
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

    [Theory]
    [InlineData("""{"tmdbApiKey":"t","seriesSource":"Tvdb","tvdbApiKey":"k","tvdbPin":"1","sceneMapping":true}""", "tvdb", "k", "1")]
    [InlineData("""{"tmdbApiKey":"t","seriesSource":"Tmdb","tvdbApiKey":"k","tvdbPin":null,"sceneMapping":true}""", "tmdb", "k", null)]
    [InlineData("""{"tmdbApiKey":"t","seriesSource":"Tmdb","tvdbApiKey":null,"sceneMapping":true}""", "tmdb", null, null)]
    public async Task Settings_of_older_versions_are_converted(string old, string source, string? key, string? pin)
    {
        _ = factory.Services;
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
            await LegacySeriesSourceSettings.ConvertAsync(db, cache, Ct);

            var settings = await new SettingsService(db, cache).GetAsync<MetadataSettings>(Ct);
            Assert.Equal(("t", source, true), (settings.TmdbApiKey, settings.SeriesSource, settings.SceneMapping));
            var values = settings.SeriesSources.GetValueOrDefault("tvdb");
            Assert.Equal((key, pin), (values?.Text("apiKey"), values?.Text("pin")));
            Assert.DoesNotContain("tvdbApiKey", row.Value);

            var converted = row.Value;
            await LegacySeriesSourceSettings.ConvertAsync(db, cache, Ct);
            Assert.Equal(converted, row.Value); // nothing left to convert
        }
        finally
        {
            row.Value = before;
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private static async Task<List<(string?, bool)>> SourcesAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>("/api/v1/settings/series-sources", Ct)).EnumerateArray()
            .Select(s => (s.GetProperty("name").GetString(), s.GetProperty("available").GetBoolean())).ToList();

    private static async Task PluginAsync(HttpClient client, string action) =>
        (await client.PostAsync(new Uri($"/api/v1/plugins/series/Krakarr.Series.Tvdb/{action}", UriKind.Relative), null, CancellationToken.None)).EnsureSuccessStatusCode();
}
