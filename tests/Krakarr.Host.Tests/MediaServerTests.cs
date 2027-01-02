using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.MediaServers;
using Krakarr.MediaServers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

public sealed class MediaServerFactory : KrakarrFactory
{
    public FakeMediaServer Jellyfin { get; } = new();
    public FakeMediaServer Emby { get; } = new();
    public FakeMediaServer Plex { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(s => s.AddHttpClient(HttpMediaServer.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new MediaServerHosts(("jellyfin", Jellyfin), ("emby", Emby), ("plex", Plex))));
    }
}

public sealed class MediaServerEndpointTests(MediaServerFactory factory) : IClassFixture<MediaServerFactory>
{
    private const string Api = "/api/v1/settings/media-servers";

    private async Task<HttpClient> AdminAsync(CancellationToken ct)
    {
        var client = factory.CreateClient(new() { HandleCookies = true });
        var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/status", ct);
        var url = status.GetProperty("setupRequired").GetBoolean() ? "/api/v1/auth/setup" : "/api/v1/auth/login";
        (await client.PostAsJsonAsync(url, new { username = "admin", password = "correct-horse", setupToken = KrakarrFactory.TestSetupToken }, ct)).EnsureSuccessStatusCode();
        return client;
    }

    [Fact]
    public async Task Saves_settings_tests_servers_and_refreshes_the_configured_ones()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await AdminAsync(ct);

        factory.Emby.Respond = c => c switch
        {
            _ when c.Headers.GetValueOrDefault("X-Emby-Token") != "emby-key" => new HttpResponseMessage(HttpStatusCode.Unauthorized),
            { PathAndQuery: "/System/Info" } => FakeMediaServer.Json("""{"ServerName":"Attic","Version":"4.8.10"}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NoContent),
        };
        factory.Plex.Respond = c => c.PathAndQuery switch
        {
            "/library/sections" => FakeMediaServer.Xml("""<MediaContainer><Directory key="7" title="TV"><Location path="/tv" /></Directory></MediaContainer>"""),
            "/" => FakeMediaServer.Xml("""<MediaContainer friendlyName="Den" version="1.41.2" />"""),
            _ => new HttpResponseMessage(HttpStatusCode.OK),
        };

        object[] mappings = [new { from = "/data/tv", to = "/tv" }];
        object Emby(string key) => new { settings = new { url = "https://emby:8096", apiKey = key }, pathMappings = mappings };
        object Plex(string token) => new { settings = new { url = "https://plex:32400", token }, pathMappings = mappings };

        var all = await client.GetFromJsonAsync<JsonElement[]>(Api, ct);
        Assert.Equal([("emby", true, true, false), ("jellyfin", true, true, true), ("plex", true, false, false)],
            all!.Select(s => (s.GetProperty("name").GetString(), s.GetProperty("playStatus").GetBoolean(), s.GetProperty("accounts").GetBoolean(), s.GetProperty("links").GetBoolean())));
        Assert.All(all!, s => Assert.Equal(JsonValueKind.Null, s.GetProperty("connection").ValueKind));

        // Secrets are masked on the way out and kept when the mask comes back. Saved side by side, none is lost.
        var saved = await Task.WhenAll(
            client.PutAsJsonAsync($"{Api}/emby", Emby("emby-key"), ct),
            client.PutAsJsonAsync($"{Api}/plex", Plex("plex-token"), ct),
            client.PutAsJsonAsync($"{Api}/jellyfin", new { settings = new { url = "https://jellyfin", apiKey = "jf" }, refreshLibrary = false }, ct));
        Assert.All(saved, r => r.EnsureSuccessStatusCode());
        var emby = (await saved[0].Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("connection");
        Assert.Equal(Secrets.Mask, emby.GetProperty("settings").GetProperty("apiKey").GetString());
        all = await client.GetFromJsonAsync<JsonElement[]>(Api, ct);
        Assert.All(all!, s => Assert.Equal(JsonValueKind.Object, s.GetProperty("connection").ValueKind));
        Assert.Equal(Secrets.Mask, all![2].GetProperty("connection").GetProperty("settings").GetProperty("token").GetString());

        foreach (var (server, body, problem) in new (string, object, string)[]
        {
            ("plex", new { settings = new { url = "plex:32400", token = "t" } }, "URL must be an absolute http(s) URL"),
            ("plex", new { settings = new { url = "https://plex:32400" } }, "Plex needs: Token"),
            ("plex", new { settings = new { url = "https://elsewhere", token = Secrets.Mask } }, "Enter"),
            ("emby", new { settings = new { url = "https://emby:8096", apiKey = Secrets.Mask }, pathMappings = new[] { new { from = "/data", to = "" } } }, "both paths"),
            ("jellyfin", new { settings = new { url = "https://jellyfin", apiKey = Secrets.Mask, publicUrl = "ftp://tv" } }, "Public URL"),
        })
        {
            var refused = await client.PutAsJsonAsync($"{Api}/{server}", body, ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains(problem, await refused.Content.ReadAsStringAsync(ct), StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"{Api}/kodi", Emby("x"), ct)).StatusCode);

        async Task<JsonElement> TestAsync(string server, object body) =>
            await (await client.PostAsJsonAsync($"{Api}/{server}/test", body, ct)).Content.ReadFromJsonAsync<JsonElement>(ct);
        var test = await TestAsync("emby", Emby(Secrets.Mask));
        Assert.True(test.GetProperty("success").GetBoolean());
        Assert.Equal("Attic", test.GetProperty("serverName").GetString());
        Assert.Equal("Emby answered HTTP 401", (await TestAsync("emby", Emby("wrong"))).GetProperty("message").GetString());
        Assert.True((await TestAsync("plex", Plex(Secrets.Mask))).GetProperty("success").GetBoolean());
        Assert.Equal("plex-token", factory.Plex.Calls[^1].Headers["X-Plex-Token"]);
        Assert.Equal("Plex needs: URL", (await TestAsync("plex", new { })).GetProperty("message").GetString());

        // The host's notifier is the queue the refresher drains.
        Assert.IsType<MediaServerRefreshQueue>(factory.Services.GetRequiredService<IMediaServerNotifier>());
        factory.Emby.Calls.Clear();
        factory.Plex.Calls.Clear();
        await factory.Services.GetRequiredService<MediaServerRefresher>().RefreshAsync(new(["/data/tv/Show/Season 01"], false), ct);

        var update = Assert.Single(factory.Emby.Calls);
        Assert.Equal("/Library/Media/Updated", update.PathAndQuery);
        Assert.Contains("\"/tv/Show/Season 01\"", update.Body, StringComparison.Ordinal);
        Assert.Equal("/library/sections/7/refresh?path=%2Ftv%2FShow%2FSeason%2001", factory.Plex.Calls[^1].PathAndQuery);
        Assert.Empty(factory.Jellyfin.Calls); // refreshes turned off for Jellyfin

        // Without its plugin a server keeps its settings, of which only the name is known.
        (await client.PostAsync(new Uri("/api/v1/plugins/mediaservers/Krakarr.MediaServers.Emby/unload", UriKind.Relative), null, ct)).EnsureSuccessStatusCode();
        var unloaded = (await client.GetFromJsonAsync<JsonElement[]>(Api, ct))!.Single(s => s.GetProperty("name").GetString() == "emby");
        Assert.False(unloaded.GetProperty("available").GetBoolean());
        Assert.Equal(Secrets.Mask, unloaded.GetProperty("connection").GetProperty("settings").GetProperty("url").GetString());
        factory.Emby.Calls.Clear();
        await factory.Services.GetRequiredService<MediaServerRefresher>().RefreshAsync(new(["/data/tv/Show"], false), ct);
        Assert.Empty(factory.Emby.Calls);
        (await client.PutAsJsonAsync($"{Api}/emby", new { settings = new { url = Secrets.Mask }, refreshLibrary = false }, ct)).EnsureSuccessStatusCode();
        (await client.PostAsync(new Uri("/api/v1/plugins/mediaservers/Krakarr.MediaServers.Emby/load", UriKind.Relative), null, ct)).EnsureSuccessStatusCode();
        var connection = (await client.GetFromJsonAsync<JsonElement[]>(Api, ct))![0].GetProperty("connection");
        Assert.Equal(("https://emby:8096", false), (connection.GetProperty("settings").GetProperty("url").GetString(), connection.GetProperty("refreshLibrary").GetBoolean()));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Api}/emby", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"{Api}/emby", ct)).StatusCode);
        Assert.Equal(["jellyfin", "plex"], (await client.GetFromJsonAsync<JsonElement[]>(Api, ct))!
            .Where(s => s.GetProperty("connection").ValueKind == JsonValueKind.Object).Select(s => s.GetProperty("name").GetString()));
    }
}
