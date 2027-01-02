using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>Stored secrets are never returned, and never reused for another address than they were saved with.</summary>
public sealed class SecretTests(KrakarrFactory factory) : IClassFixture<KrakarrFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A made-up secret, different on every run.</summary>
    private static string NewSecret() => $"s-{Guid.NewGuid():N}";

    private async Task<T> StoredAsync<T>() where T : class, ISettingsSection, new()
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ISettingsService>().GetAsync<T>(Ct);
    }

    [Theory]
    [InlineData("https://host:443/", " HTTPS://HOST ", true)]
    [InlineData("https://host/jf", "https://host/jf/", true)]
    [InlineData(null, "", true)]
    [InlineData("http://localhost", "https://localhost", false)]
    [InlineData("https://host", "https://host:81", false)]
    [InlineData("https://host/a", "https://host/b", false)]
    [InlineData("https://host", "https://host@evil.test", false)]
    [InlineData("https://host", null, false)]
    public void Same_target_ignores_only_spelling(string? a, string? b, bool same) => Assert.Equal(same, Secrets.SameTarget(a, b));

    [Theory]
    [InlineData("downloads", "{\"client\":\"qbittorrent\",\"clients\":{\"qbittorrent\":{\"settings\":{\"url\":\"URL\",\"password\":\"SECRET\"}}}}", "downloads/client/test")]
    [InlineData("media-servers/jellyfin", "{\"settings\":{\"url\":\"URL\",\"apiKey\":\"SECRET\"}}", "settings/media-servers/jellyfin/test")]
    [InlineData("media-servers/emby", "{\"settings\":{\"url\":\"URL\",\"apiKey\":\"SECRET\"}}", "settings/media-servers/emby/test")]
    [InlineData("media-servers/plex", "{\"settings\":{\"url\":\"URL\",\"token\":\"SECRET\"}}", "settings/media-servers/plex/test")]
    [InlineData("telemetry", "{\"enabled\":false,\"endpoint\":\"URL\",\"headers\":\"SECRET\"}", null)]
    public async Task Secret_is_not_reused_for_another_address(string section, string template, string? test)
    {
        var client = await factory.AdminClientAsync(Ct);
        StringContent Body(string url, string secret) =>
            new(template.Replace("URL", url).Replace("SECRET", secret), System.Text.Encoding.UTF8, "application/json");
        var path = $"/api/v1/settings/{section}";
        var original = NewSecret();

        var saved = await client.PutAsync(path, Body("https://good.test", $"key={original}"), Ct);
        saved.EnsureSuccessStatusCode();
        Assert.DoesNotContain(original, await saved.Content.ReadAsStringAsync(Ct));
        (await client.PutAsync(path, Body("https://good.test/", Secrets.Mask), Ct)).EnsureSuccessStatusCode();

        var moved = await client.PutAsync(path, Body("https://evil.test", Secrets.Mask), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, moved.StatusCode);
        Assert.Contains("again", await moved.Content.ReadAsStringAsync(Ct));
        if (test is not null)
        {
            var result = await (await client.PostAsync($"/api/v1/{test}", Body("https://evil.test", Secrets.Mask), Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.False(result.GetProperty("success").GetBoolean());
            Assert.Contains("again", result.GetProperty("message").GetString());
        }

        var mediaServer = section.StartsWith("media-servers/", StringComparison.Ordinal);
        if (mediaServer)
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync($"{path}/accounts", Body("https://evil.test", Secrets.Mask), Ct)).StatusCode);

        // The refused save changed nothing, and entering the secret again moves it.
        var read = await client.GetStringAsync(mediaServer ? "/api/v1/settings/media-servers" : path, Ct);
        Assert.Contains("https://good.test", read);
        Assert.DoesNotContain(original, read);
        (await client.PutAsync(path, Body("https://new.test", $"key={NewSecret()}"), Ct)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Metadata_keys_are_masked_and_kept()
    {
        var client = await factory.AdminClientAsync(Ct);
        var original = await StoredAsync<MetadataSettings>();
        try
        {
            (await client.PutAsJsonAsync("/api/v1/settings/metadata", new { tmdbApiKey = "s-tmdb", ratingsProvider = "omdb", ratingsProviders = new { omdb = new { apiKey = "s-omdb" } } }, Ct)).EnsureSuccessStatusCode();
            var read = await client.GetFromJsonAsync<JsonElement>("/api/v1/settings/metadata", Ct);
            Assert.Equal(Secrets.Mask, read.GetProperty("tmdbApiKey").GetString());
            Assert.Equal(Secrets.Mask, read.GetProperty("ratingsProviders").GetProperty("omdb").GetProperty("apiKey").GetString());

            (await client.PutAsJsonAsync("/api/v1/settings/metadata", read, Ct)).EnsureSuccessStatusCode();
            var stored = await StoredAsync<MetadataSettings>();
            Assert.Equal(("s-tmdb", "omdb", "s-omdb"), (stored.TmdbApiKey, stored.RatingsProvider, stored.RatingsProviders["omdb"].Text("apiKey")));
        }
        finally
        {
            using var scope = factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveAsync(original, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Subtitle_provider_keys_are_masked_and_kept()
    {
        var client = await factory.AdminClientAsync(Ct);
        const string path = "/api/v1/settings/subtitles";
        var accountPassword = NewSecret();
        (await client.PutAsJsonAsync(path, new
        {
            openSubtitles = new { apiKey = "s-os", password = accountPassword },
            subdl = new { apiKey = "s-subdl" },
            providers = new { subdivx = new { enabled = false, apiKey = "s-subx" } },
        }, Ct)).EnsureSuccessStatusCode();
        var text = await client.GetStringAsync(path, Ct);
        Assert.DoesNotContain("s-", text);

        // The settings page copies the older typed settings into Providers, mask included.
        (await client.PutAsJsonAsync(path, new
        {
            openSubtitles = new { apiKey = Secrets.Mask, password = Secrets.Mask },
            subdl = new { apiKey = Secrets.Mask },
            providers = new { subdivx = new { apiKey = Secrets.Mask }, subdl = new { apiKey = Secrets.Mask }, opensubtitles = new { apiKey = Secrets.Mask, password = Secrets.Mask } },
        }, Ct)).EnsureSuccessStatusCode();
        var stored = await StoredAsync<SubtitleSettings>();
        Assert.Equal(("s-os", accountPassword, "s-subdl"), (stored.OpenSubtitles.ApiKey, stored.OpenSubtitles.Password, stored.Subdl.ApiKey));
        Assert.Equal(("s-subx", "s-subdl", "s-os", accountPassword), (stored.GetProvider("subdivx").ApiKey, stored.GetProvider("subdl").ApiKey,
            stored.GetProvider("opensubtitles").ApiKey, stored.GetProvider("opensubtitles").Password));
    }

    [Fact]
    public async Task Indexer_key_is_masked_and_only_reused_for_its_url()
    {
        var client = await factory.AdminClientAsync(Ct);
        object Indexer(int id, string url, string? key) => new { id, name = "Masked", type = "torznab", settings = new { url, apiKey = key } };
        const string good = "https://good.test/torznab", evil = "https://evil.test/torznab";

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/indexers", Indexer(0, good, Secrets.Mask), Ct)).StatusCode);
        var create = await client.PostAsJsonAsync("/api/v1/indexers", Indexer(0, good, "s3cret"), Ct);
        create.EnsureSuccessStatusCode();
        var created = await create.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(Secrets.Mask, created.GetProperty("settings").GetProperty("apiKey").GetString());
        var id = created.GetProperty("id").GetInt32();
        var path = $"/api/v1/indexers/{id}";

        Assert.DoesNotContain("s3cret", await client.GetStringAsync("/api/v1/indexers", Ct));
        Assert.DoesNotContain("s3cret", await client.GetStringAsync(path, Ct));

        var update = await client.PutAsJsonAsync(path, Indexer(id, good + "/", Secrets.Mask), Ct);
        update.EnsureSuccessStatusCode();
        Assert.DoesNotContain("s3cret", await update.Content.ReadAsStringAsync(Ct));
        Assert.Equal("s3cret", await StoredKeyAsync(id));

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(path, Indexer(id, evil, Secrets.Mask), Ct)).StatusCode);
        foreach (var action in new[] { "test", "capabilities" })
        {
            var result = await (await client.PostAsJsonAsync($"/api/v1/indexers/{action}", Indexer(id, evil, Secrets.Mask), Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.False(result.GetProperty("success").GetBoolean());
            Assert.Contains("again", result.GetProperty("message").GetString());
        }

        Assert.Equal("s3cret", await StoredKeyAsync(id));
        (await client.PutAsJsonAsync(path, Indexer(id, evil, "other"), Ct)).EnsureSuccessStatusCode();
        Assert.Equal("other", await StoredKeyAsync(id));
        (await client.DeleteAsync(path, Ct)).EnsureSuccessStatusCode();
    }

    private async Task<string?> StoredKeyAsync(int id)
    {
        using var scope = factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Indexers.AsNoTracking().SingleAsync(i => i.Id == id, Ct)).Settings.Text("apiKey");
    }
}
