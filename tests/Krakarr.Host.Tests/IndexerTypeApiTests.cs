using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Data;
using Krakarr.Indexers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>Types of indexer through the API: what each asks for, and what is left of an indexer while its plugin is unloaded.</summary>
public sealed class IndexerTypeApiTests(KrakarrFactory factory) : IClassFixture<KrakarrFactory>
{
    private const string Path = "/api/v1/indexers";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Different on every run.</summary>
    private readonly string _secret = Guid.NewGuid().ToString("N");

    private async Task<Dictionary<string, Core.Domain.Indexer>> StoredAsync()
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Indexers.AsNoTracking().ToDictionaryAsync(i => i.Name, Ct);
    }

    private static async Task<string> ErrorAsync(HttpResponseMessage response, string key)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty(key)[0].GetString()!;
    }

    [Fact]
    public async Task Types_say_what_they_ask_for_and_it_is_checked()
    {
        var client = await factory.AdminClientAsync(Ct);
        var types = await client.GetFromJsonAsync<JsonElement>($"{Path}/types", Ct);
        Assert.Equal(["newznab", "torznab"], types.EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        Assert.Equal(["url", "apiPath", "apiKey"], types[1].GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("key").GetString()));

        Assert.Equal("Torznab needs: URL", await ErrorAsync(await client.PostAsJsonAsync(Path, new { name = "A", type = "torznab" }, Ct), "settings"));
        Assert.Equal("URL must be an absolute http(s) URL",
            await ErrorAsync(await client.PostAsJsonAsync(Path, new { name = "A", type = "torznab", settings = new { url = "ftp://a" } }, Ct), "settings"));
        Assert.Equal("The plugin of this type of indexer isn't loaded", await ErrorAsync(await client.PostAsJsonAsync(Path, new { name = "A", type = "tracker" }, Ct), "settings"));
    }

    [Fact]
    public async Task An_indexer_keeps_its_settings_while_its_plugin_is_unloaded()
    {
        var client = await factory.AdminClientAsync(Ct);
        var create = await client.PostAsJsonAsync(Path, new { name = "Kept", type = "Torznab", settings = new { url = "https://kept.test", apiKey = _secret, other = "x" } }, Ct);
        create.EnsureSuccessStatusCode();
        var id = (await create.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        var stored = (await StoredAsync())["Kept"];
        Assert.Equal(("torznab", "/api", _secret, false), (stored.Type, stored.Settings.Text("apiPath"), stored.Settings.Text("apiKey"), stored.Settings.Has("other")));
        try
        {
            await PluginAsync(client, "unload");
            var hidden = await client.GetStringAsync($"{Path}/{id}", Ct);
            Assert.DoesNotContain(_secret, hidden);
            Assert.DoesNotContain("kept.test", hidden); // nothing is known about its values, so none is shown

            var test = await (await client.PostAsync($"{Path}/test", Json(hidden), Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal("The plugin of this type of indexer isn't loaded", test.GetProperty("message").GetString());

            // The rest can still be changed, and nothing is lost.
            (await client.PutAsync($"{Path}/{id}", Json(hidden.Replace("\"priority\":25", "\"priority\":3", StringComparison.Ordinal)), Ct)).EnsureSuccessStatusCode();
            stored = (await StoredAsync())["Kept"];
            Assert.Equal((3, "https://kept.test", _secret), (stored.Priority, stored.Settings.Text("url"), stored.Settings.Text("apiKey")));
        }
        finally
        {
            await PluginAsync(client, "load");
            (await client.DeleteAsync($"{Path}/{id}", CancellationToken.None)).EnsureSuccessStatusCode();
        }
    }

    private sealed class FakeProwlarr : IProwlarrClient
    {
        public Task<IReadOnlyList<ProwlarrIndexer>> GetIndexersAsync(ProwlarrConnection connection, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ProwlarrIndexer>>([new ProwlarrIndexer(4, "From Prowlarr", "torrent", true, 12, true, [], SeedRatio: 2)]);
    }

    [Fact]
    public async Task Prowlarr_indexers_are_added_as_Torznab_feeds_and_get_a_new_key_later()
    {
        await factory.AdminClientAsync(Ct); // creates the account
        using var app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddScoped<IProwlarrClient, FakeProwlarr>()));
        var client = app.CreateClient();
        using (var scope = app.Services.CreateScope())
        {
            client.DefaultRequestHeaders.Add("X-Api-Key", (await scope.ServiceProvider.GetRequiredService<ISettingsService>().GetAsync<GeneralSettings>(Ct)).ApiKey);
        }

        foreach (var (key, outcome) in new[] { (Guid.NewGuid().ToString("N"), (1, 0)), (_secret, (0, 1)) })
        {
            var import = await client.PostAsJsonAsync($"{Path}/prowlarr/import", new { url = "https://prowlarr.test/", apiKey = key, indexerIds = new[] { 4 } }, Ct);
            var result = await import.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal(outcome, (result.GetProperty("added").GetInt32(), result.GetProperty("updated").GetInt32()));
            var stored = (await StoredAsync())["From Prowlarr"];
            Assert.Equal(("torznab", "https://prowlarr.test/4", "/api", key, 2), (stored.Type, stored.Settings.Text("url"), stored.Settings.Text("apiPath"), stored.Settings.Text("apiKey"), stored.SeedRatio));
        }

        var list = await (await client.PostAsJsonAsync($"{Path}/prowlarr/list", new { url = "https://prowlarr.test", apiKey = _secret }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal((await StoredAsync())["From Prowlarr"].Id, Assert.Single(list.GetProperty("indexers").EnumerateArray()).GetProperty("existingId").GetInt32());
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task PluginAsync(HttpClient client, string action) =>
        (await client.PostAsync(new Uri($"/api/v1/plugins/indexers/Krakarr.Indexers.Torznab/{action}", UriKind.Relative), null, CancellationToken.None)).EnsureSuccessStatusCode();
}
