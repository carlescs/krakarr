using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Downloads.Clients;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>Setting up an external download client through the API, and what is left of it while its plugin is unloaded.</summary>
public sealed class DownloadClientSettingsTests(KrakarrFactory factory) : IClassFixture<KrakarrFactory>
{
    private const string Path = "/api/v1/settings/downloads";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Different on every run.</summary>
    private readonly string _secret = Guid.NewGuid().ToString("N");

    private static object Body(string client, string password, string? savePath = null) => new
    {
        client,
        clients = new { qbittorrent = new { settings = new { url = "https://qbt.test", username = "admin", password }, savePath } },
    };

    private async Task<DownloadClientSettings> StoredAsync()
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ISettingsService>().GetAsync<DownloadClientSettings>(Ct);
    }

    [Fact]
    public async Task Secrets_are_masked_and_kept_also_while_the_plugin_is_unloaded()
    {
        var client = await factory.AdminClientAsync(Ct);
        try
        {
            (await client.PutAsJsonAsync(Path, Body("QBittorrent", _secret, "/downloads"), Ct)).EnsureSuccessStatusCode();
            var read = await client.GetFromJsonAsync<JsonElement>(Path, Ct);
            Assert.Equal("qbittorrent", read.GetProperty("client").GetString());
            var settings = read.GetProperty("clients").GetProperty("qbittorrent").GetProperty("settings");
            Assert.Equal((Secrets.Mask, "krakarr"), (settings.GetProperty("password").GetString(), settings.GetProperty("tag").GetString()));

            (await client.PutAsJsonAsync(Path, read, Ct)).EnsureSuccessStatusCode();
            Assert.Equal(_secret, (await StoredAsync()).Clients["qbittorrent"].Settings.Text("password"));
            var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/downloads/client", Ct);
            Assert.Equal(("qBittorrent", "tag krakarr"), (status.GetProperty("displayName").GetString(), status.GetProperty("scope").GetString()));
            Assert.True(Assert.Single((await ClientsAsync(client)).EnumerateArray()).GetProperty("seedLimits").GetBoolean());

            await PluginAsync(client, "unload");
            var gone = Assert.Single((await ClientsAsync(client)).EnumerateArray());
            Assert.Equal(("qbittorrent", false), (gone.GetProperty("name").GetString(), gone.GetProperty("available").GetBoolean()));
            var hidden = await client.GetStringAsync(Path, Ct);
            Assert.DoesNotContain(_secret, hidden);
            Assert.DoesNotContain("qbt.test", hidden); // nothing is known about its values, so none is shown

            // The rest of the settings can still be saved, and nothing of the client is lost.
            (await client.PutAsync(Path, new StringContent(hidden, System.Text.Encoding.UTF8, "application/json"), Ct)).EnsureSuccessStatusCode();
            Assert.Equal((_secret, "/downloads"), ((await StoredAsync()).Clients["qbittorrent"].Settings.Text("password"), (await StoredAsync()).Clients["qbittorrent"].SavePath));
            status = await client.GetFromJsonAsync<JsonElement>("/api/v1/downloads/client", Ct);
            Assert.Equal("its plugin isn't loaded", status.GetProperty("error").GetString());
            var test = await (await client.PostAsJsonAsync("/api/v1/downloads/client/test", Body("qbittorrent", _secret), Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.False(test.GetProperty("success").GetBoolean());

            var refused = await client.PostAsJsonAsync("/api/v1/downloads/magnet", new { magnet = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=A" }, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("qBittorrent can't be used", (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("detail").GetString());
        }
        finally
        {
            await PluginAsync(client, "load");
            (await client.PutAsJsonAsync(Path, new { client = "embedded" }, Ct)).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task A_client_that_is_unknown_or_not_set_up_cannot_be_selected()
    {
        var client = await factory.AdminClientAsync(Ct);
        foreach (var name in new[] { "direct", "nonsense", "qbittorrent" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(Path, new { client = name }, Ct)).StatusCode);
        Assert.Equal(DownloadClients.Embedded, (await StoredAsync()).Client);
    }

    [Fact]
    public async Task Settings_of_older_versions_are_converted()
    {
        _ = factory.Services;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var cache = new SettingsCache();
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == DownloadClientSettings.SectionKey, Ct);
        if (row is null)
        {
            row = new SettingEntry { Key = DownloadClientSettings.SectionKey, Value = "{}" };
            db.Settings.Add(row);
        }

        var before = row.Value;
        try
        {
            row.Value = """
                {"client":"QBittorrent","qBittorrent":{"url":"https://qbt:8080","username":"admin","password":" p ","apiKey":null,"tag":"krakarr","category":"","savePath":"/downloads/krakarr ",
                 "remotePathPrefix":"/downloads","localPathPrefix":"/data/downloads"},"direct":{"maxActive":5},"seedRatioLimit":2.5,"seedLimitAction":"Stop"}
                """;
            await db.SaveChangesAsync(Ct);
            await LegacyDownloadClientSettings.ConvertAsync(db, cache, Ct);

            var settings = await new SettingsService(db, cache).GetAsync<DownloadClientSettings>(Ct);
            Assert.Equal(("qbittorrent", 5, 2.5, SeedLimitAction.Stop), (settings.Client, settings.Direct.MaxActive, settings.SeedRatioLimit, settings.SeedLimitAction));
            var connection = Assert.Single(settings.Clients).Value;
            Assert.Equal(("https://qbt:8080", "admin", " p ", "krakarr"),
                (connection.Settings.Text("url"), connection.Settings.Text("username"), connection.Settings.Text("password"), connection.Settings.Text("tag")));
            Assert.False(connection.Settings.ContainsKey("apiKey"));
            Assert.Equal((null, "/downloads/krakarr", "/downloads", "/data/downloads"), (connection.Category, connection.SavePath, connection.RemotePathPrefix, connection.LocalPathPrefix));

            var converted = row.Value;
            await LegacyDownloadClientSettings.ConvertAsync(db, cache, Ct);
            Assert.Equal(converted, row.Value); // nothing left to convert

            // With the built-in client selected, what was entered for qBittorrent is kept too.
            row.Value = """{"client":"Embedded","qBittorrent":{"url":"https://old","tag":"krakarr"}}""";
            await db.SaveChangesAsync(Ct);
            await LegacyDownloadClientSettings.ConvertAsync(db, cache, Ct);
            settings = await new SettingsService(db, cache).GetAsync<DownloadClientSettings>(Ct);
            Assert.Equal((DownloadClients.Embedded, "https://old"), (settings.Client, settings.Clients["qbittorrent"].Settings.Text("url")));
        }
        finally
        {
            row.Value = before;
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private static Task<JsonElement> ClientsAsync(HttpClient client) => client.GetFromJsonAsync<JsonElement>("/api/v1/settings/download-clients", Ct);

    private static async Task PluginAsync(HttpClient client, string action) =>
        (await client.PostAsync(new Uri($"/api/v1/plugins/downloads/Krakarr.Downloads.QBittorrent/{action}", UriKind.Relative), null, CancellationToken.None)).EnsureSuccessStatusCode();
}
