using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.MediaServers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>Fake Jellyfin server: knows one movie and one series, and checks the API key.</summary>
public sealed class FakeJellyfin : HttpMessageHandler
{
    public List<string> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.PathAndQuery;
        lock (Requests) Requests.Add(path);
        if (request.Headers.Authorization?.Parameter != "Token=\"secret\"") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var body = Body(path);
        return Task.FromResult(body is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private static string? Body(string path) => path switch
    {
        var p when p.StartsWith("/jf/Shows/show-1/Episodes?Season=1&", StringComparison.Ordinal) =>
            """{"Items":[{"Id":"ep-1","Name":"Pilot","ServerId":"srv","ParentIndexNumber":1,"IndexNumber":1},{"Id":"ep-2","Name":"Two","ServerId":"srv","ParentIndexNumber":1,"IndexNumber":2,"IndexNumberEnd":3}]}""",
        "/jf/System/Info" => """{"ServerName":"Living room","Version":"10.10.3"}""",
        "/jf/Users" => """[{"Name":"zoe","Id":"u2"},{"Name":"Anna","Id":"u1"}]""",
        var p when p.StartsWith("/jf/Items?UserId=u1&Recursive=true&IncludeItemTypes=Movie,Episode&SortBy=DatePlayed", StringComparison.Ordinal) =>
            """{"Items":[{"Id":"ep-2","Type":"Episode","SeriesId":"show-1","ParentIndexNumber":1,"IndexNumber":2,"UserData":{"Played":false,"PlaybackPositionTicks":5,"LastPlayedDate":"2026-11-03T20:00:00Z"}},{"Id":"ep-1","Type":"Episode","SeriesId":"show-1","ParentIndexNumber":1,"IndexNumber":1,"UserData":{"Played":true,"LastPlayedDate":"2026-11-02T22:00:00Z"}},{"Id":"movie-1","Type":"Movie","ProviderIds":{"Tmdb":"7001"},"UserData":{"Played":true,"LastPlayedDate":"2026-11-02T20:00:00Z"}},{"Id":"other","Type":"Movie","ProviderIds":{"Tmdb":"1"},"UserData":{"Played":true,"LastPlayedDate":"2026-11-01T20:00:00Z"}},{"Id":"never","Type":"Movie","ProviderIds":{"Tmdb":"7001"},"UserData":{"Played":false}}]}""",
        var p when p.StartsWith("/jf/Items?Ids=show-1&", StringComparison.Ordinal) =>
            """{"Items":[{"Id":"show-1","Type":"Series","Name":"Jelly Show","ProviderIds":{"Tvdb":"8001"}}]}""",
        var p when p.StartsWith("/jf/Shows/show-1/Episodes?UserId=u1&", StringComparison.Ordinal) =>
            """{"Items":[{"Id":"ep-1","ParentIndexNumber":1,"IndexNumber":1,"UserData":{"Played":true,"PlayCount":2,"PlaybackPositionTicks":0,"LastPlayedDate":"2026-11-01T20:00:00Z"}},{"Id":"ep-2","ParentIndexNumber":1,"IndexNumber":2,"IndexNumberEnd":3,"RunTimeTicks":1000,"UserData":{"Played":false,"PlayCount":0,"PlaybackPositionTicks":250}}]}""",
        _ => ItemsBody(path),
    };

    /// <summary>The <c>/Items?</c> library listings, by item type and user.</summary>
    private static string? ItemsBody(string path) => path switch
    {
        var p when p.StartsWith("/jf/Items?", StringComparison.Ordinal) && p.Contains("IncludeItemTypes=Movie", StringComparison.Ordinal) && p.Contains("UserId=u2", StringComparison.Ordinal) =>
            """{"Items":[{"Id":"movie-1","Name":"Jelly Movie","ServerId":"srv","ProductionYear":2020,"ProviderIds":{"Tmdb":"7001"},"RunTimeTicks":7200,"UserData":{"Played":true,"PlayCount":1,"PlaybackPositionTicks":0}}]}""",
        var p when p.StartsWith("/jf/Items?", StringComparison.Ordinal) && p.Contains("IncludeItemTypes=Movie", StringComparison.Ordinal) && p.Contains("UserId=u1", StringComparison.Ordinal) =>
            """{"Items":[{"Id":"movie-1","Name":"Jelly Movie","ServerId":"srv","ProductionYear":2020,"ProviderIds":{"Tmdb":"7001"},"RunTimeTicks":7200,"UserData":{"Played":false,"PlayCount":0,"PlaybackPositionTicks":1800}}]}""",
        var p when p.StartsWith("/jf/Items?", StringComparison.Ordinal) && p.Contains("IncludeItemTypes=Movie", StringComparison.Ordinal) =>
            """{"Items":[{"Id":"movie-1","Name":"Jelly Movie","ServerId":"srv","ProductionYear":2020,"ProviderIds":{"Tmdb":"7001"}}]}""",
        var p when p.StartsWith("/jf/Items?", StringComparison.Ordinal) && p.Contains("IncludeItemTypes=Series", StringComparison.Ordinal) =>
            """{"Items":[{"Id":"show-1","Name":"Jelly Show","ServerId":"srv","ProductionYear":2019,"ProviderIds":{"Tvdb":"8001"}}]}""",
        _ => null,
    };
}

public sealed class JellyfinFactory : KrakarrFactory
{
    public FakeJellyfin Jellyfin { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(s => s.AddHttpClient(HttpMediaServer.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new MediaServerHosts(("jellyfin", Jellyfin))));
    }
}

public sealed class JellyfinTests(JellyfinFactory factory) : IClassFixture<JellyfinFactory>
{
    private async Task<HttpClient> AdminAsync(CancellationToken ct)
    {
        var client = factory.CreateClient(new() { HandleCookies = true });
        var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/status", ct);
        var url = status.GetProperty("setupRequired").GetBoolean() ? "/api/v1/auth/setup" : "/api/v1/auth/login";
        (await client.PostAsJsonAsync(url, new { username = "admin", password = TestPasswords.Any, setupToken = KrakarrFactory.TestSetupToken }, ct)).EnsureSuccessStatusCode();
        return client;
    }

    [Fact]
    public async Task Links_downloaded_titles_to_their_jellyfin_page()
    {
        var ct = TestContext.Current.CancellationToken;
        int downloaded, missing, show, emptyShow, episode, doubleEpisode, missingEpisode;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            var profile = await db.QualityProfiles.MinAsync(p => p.Id, ct);
            var m1 = new Movie { TmdbId = 7001, Title = "Jelly Movie", SortTitle = "jelly movie", Year = 2020, Path = "/movies/jelly", QualityProfileId = profile };
            var m2 = new Movie { TmdbId = 7002, Title = "Jelly Movie", SortTitle = "jelly movie", Year = 2020, Path = "/movies/jelly2", QualityProfileId = profile };
            var s1 = new Krakarr.Core.Domain.Series { TvdbId = 8001, Title = "Jelly Show", SortTitle = "jelly show", Year = 2019, Path = "/tv/jelly", QualityProfileId = profile };
            var s2 = new Krakarr.Core.Domain.Series { TvdbId = 8002, Title = "Empty Show", SortTitle = "empty show", Year = 2019, Path = "/tv/empty", QualityProfileId = profile };
            db.AddRange(m1, m2, s1, s2);
            await db.SaveChangesAsync(ct);
            m1.MovieFile = new MovieFile { MovieId = m1.Id, RelativePath = "jelly.mkv", QualityId = 17 };
            var f1 = new EpisodeFile { SeriesId = s1.Id, SeasonNumber = 1, RelativePath = "s01e01.mkv", QualityId = 17 };
            var f2 = new EpisodeFile { SeriesId = s1.Id, SeasonNumber = 1, RelativePath = "s01e02e03.mkv", QualityId = 17 };
            var e1 = new Episode { SeriesId = s1.Id, SeasonNumber = 1, EpisodeNumber = 1, EpisodeFile = f1 };
            var e3 = new Episode { SeriesId = s1.Id, SeasonNumber = 1, EpisodeNumber = 3, EpisodeFile = f2 };
            var e4 = new Episode { SeriesId = s1.Id, SeasonNumber = 1, EpisodeNumber = 4 };
            db.AddRange(e1, e3, e4);
            await db.SaveChangesAsync(ct);
            (downloaded, missing, show, emptyShow) = (m1.Id, m2.Id, s1.Id, s2.Id);
            (episode, doubleEpisode, missingEpisode) = (e1.Id, e3.Id, e4.Id);
        }

        var client = await AdminAsync(ct);
        async Task<List<(string? Server, string? Url)>> LinksAsync(string title) =>
            (await client.GetFromJsonAsync<JsonElement[]>($"/api/v1/{title}/mediaserver-links", ct))!
                .Select(l => (l.GetProperty("displayName").GetString(), l.GetProperty("url").GetString())).ToList();

        // Not set up yet: no server to link to, and Jellyfin isn't contacted.
        Assert.Empty(await LinksAsync($"movies/{downloaded}"));
        Assert.Empty(factory.Jellyfin.Requests);

        (await client.PutAsJsonAsync("/api/v1/settings/media-servers/jellyfin", new { settings = new { url = "https://jellyfin/jf", apiKey = "secret", publicUrl = "https://tv.example.com" } }, ct)).EnsureSuccessStatusCode();
        // Another public address doesn't ask for the key again.
        (await client.PutAsJsonAsync("/api/v1/settings/media-servers/jellyfin", new { settings = new { url = "https://jellyfin/jf", apiKey = Secrets.Mask, publicUrl = "https://tv.example.com/" } }, ct)).EnsureSuccessStatusCode();

        static (string?, string?) Link(string id) => ("Jellyfin", $"https://tv.example.com/web/#/details?id={id}&serverId=srv");
        Assert.Equal([Link("movie-1")], await LinksAsync($"movies/{downloaded}"));
        Assert.Equal([Link("show-1")], await LinksAsync($"series/{show}"));
        Assert.Equal([Link("ep-1")], await LinksAsync($"series/{show}/episodes/{episode}"));
        Assert.Equal([Link("ep-2")], await LinksAsync($"series/{show}/episodes/{doubleEpisode}"));

        // Nothing downloaded: no link, without asking Jellyfin.
        var before = factory.Jellyfin.Requests.Count;
        Assert.Empty(await LinksAsync($"series/{show}/episodes/{missingEpisode}"));
        Assert.Empty(await LinksAsync($"movies/{missing}"));
        Assert.Empty(await LinksAsync($"series/{emptyShow}"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/series/{emptyShow}/episodes/{episode}/mediaserver-links", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/movies/999999/mediaserver-links", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/series/999999/mediaserver-links", ct)).StatusCode);
        Assert.Equal(before, factory.Jellyfin.Requests.Count);

        // A server that can't be reached is listed without a link, so the page can ask again.
        (await client.PutAsJsonAsync("/api/v1/settings/media-servers/jellyfin", new { settings = new { url = "https://gone", apiKey = "secret" } }, ct)).EnsureSuccessStatusCode();
        Assert.Equal([("Jellyfin", null)], await LinksAsync($"movies/{downloaded}"));
    }
}

public sealed class PlayStatusFactory : KrakarrFactory
{
    public FakeJellyfin Jellyfin { get; } = new();

    public FakeMediaServer Plex { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(s => s.AddHttpClient(HttpMediaServer.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new MediaServerHosts(("jellyfin", Jellyfin), ("plex", Plex))));
    }
}

public sealed class PlayStatusTests(PlayStatusFactory factory) : IClassFixture<PlayStatusFactory>
{
    [Fact]
    public async Task Reports_watched_state_from_jellyfin_and_plex()
    {
        var ct = TestContext.Current.CancellationToken;
        factory.Plex.Respond = call => call.PathAndQuery switch
        {
            "/library/sections" => FakeMediaServer.Xml("""
                <MediaContainer><Directory key="1" type="movie" title="Movies"><Location path="/m" /></Directory><Directory key="2" type="show" title="TV"><Location path="/t" /></Directory></MediaContainer>
                """),
            var p when p.StartsWith("/library/sections/1/all?type=1&includeGuids=1&title=Jelly%20Movie", StringComparison.Ordinal) => FakeMediaServer.Xml("""
                <MediaContainer><Video ratingKey="5" title="Jelly Movie" year="2020" viewCount="1" duration="1000"><Guid id="tmdb://7001" /></Video></MediaContainer>
                """),
            var p when p.StartsWith("/library/sections/2/all?type=2&includeGuids=1&title=Jelly%20Show", StringComparison.Ordinal) => FakeMediaServer.Xml("""
                <MediaContainer><Directory ratingKey="7" title="Jelly Show" year="2019"><Guid id="tvdb://8001" /></Directory></MediaContainer>
                """),
            var p when p.StartsWith("/status/sessions/history/all?sort=viewedAt:desc&accountID=1&", StringComparison.Ordinal) => FakeMediaServer.Xml("""
                <MediaContainer><Video type="episode" grandparentKey="/library/metadata/7" parentIndex="1" index="3" viewedAt="1700000000" /><Video type="movie" ratingKey="5" viewedAt="1600000000" /><Video type="track" ratingKey="9" viewedAt="1800000000" /></MediaContainer>
                """),
            "/library/metadata/7,5?includeGuids=1" => FakeMediaServer.Xml("""
                <MediaContainer><Directory ratingKey="7" title="Jelly Show"><Guid id="tvdb://8001" /></Directory><Video ratingKey="5" title="Jelly Movie"><Guid id="tmdb://7001" /></Video></MediaContainer>
                """),
            "/library/metadata/7/allLeaves?includeGuids=1" => FakeMediaServer.Xml("""
                <MediaContainer><Video ratingKey="71" parentIndex="1" index="1" duration="1000" /><Video ratingKey="73" parentIndex="1" index="3" viewCount="1" duration="1000" /></MediaContainer>
                """),
            _ => null,
        };

        int movie, show, e1, e3;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            var profile = await db.QualityProfiles.MinAsync(p => p.Id, ct);
            var m1 = new Movie { TmdbId = 7001, Title = "Jelly Movie", SortTitle = "jelly movie", Year = 2020, Path = "/movies/jelly", QualityProfileId = profile };
            var s1 = new Krakarr.Core.Domain.Series { TvdbId = 8001, Title = "Jelly Show", SortTitle = "jelly show", Year = 2019, Path = "/tv/jelly", QualityProfileId = profile };
            db.AddRange(m1, s1);
            await db.SaveChangesAsync(ct);
            m1.MovieFile = new MovieFile { MovieId = m1.Id, RelativePath = "jelly.mkv", QualityId = 17 };
            var f1 = new EpisodeFile { SeriesId = s1.Id, SeasonNumber = 1, RelativePath = "s01e01.mkv", QualityId = 17 };
            var f2 = new EpisodeFile { SeriesId = s1.Id, SeasonNumber = 1, RelativePath = "s01e02e03.mkv", QualityId = 17 };
            var ep1 = new Episode { SeriesId = s1.Id, SeasonNumber = 1, EpisodeNumber = 1, EpisodeFile = f1 };
            var ep3 = new Episode { SeriesId = s1.Id, SeasonNumber = 1, EpisodeNumber = 3, EpisodeFile = f2 };
            db.AddRange(ep1, ep3, new Episode { SeriesId = s1.Id, SeasonNumber = 1, EpisodeNumber = 4 });
            await db.SaveChangesAsync(ct);
            (movie, show, e1, e3) = (m1.Id, s1.Id, ep1.Id, ep3.Id);
        }

        var client = factory.CreateClient(new() { HandleCookies = true });
        (await client.PostAsJsonAsync("/api/v1/auth/setup", new { username = "admin", password = TestPasswords.Any, setupToken = KrakarrFactory.TestSetupToken }, ct)).EnsureSuccessStatusCode();

        // Nothing set up to report play status yet.
        Assert.Empty(await client.GetFromJsonAsync<JsonElement[]>($"/api/v1/movies/{movie}/playstatus", ct) ?? []);
        Assert.False((await client.GetFromJsonAsync<JsonElement>("/api/v1/dashboard/recently-played", ct)).GetProperty("enabled").GetBoolean());

        object Jellyfin(string key, bool playStatus, string? account) => new { settings = new { url = "https://jellyfin/jf", apiKey = key }, playStatus, defaultAccount = account };
        const string JellyfinApi = "/api/v1/settings/media-servers/jellyfin";
        (await client.PutAsJsonAsync(JellyfinApi, Jellyfin("secret", false, "u1"), ct)).EnsureSuccessStatusCode();
        Assert.Empty(await client.GetFromJsonAsync<JsonElement[]>($"/api/v1/movies/{movie}/playstatus", ct) ?? []); // turned off
        var users = await (await client.PostAsJsonAsync($"{JellyfinApi}/accounts", Jellyfin(Secrets.Mask, true, null), ct)).Content.ReadFromJsonAsync<JsonElement[]>(ct);
        Assert.Equal(["Anna", "zoe"], users!.Select(u => u.GetProperty("name").GetString()));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{JellyfinApi}/accounts", new { settings = new { url = "" } }, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadGateway, (await client.PostAsJsonAsync($"{JellyfinApi}/accounts", Jellyfin("wrong", true, null), ct)).StatusCode);

        (await client.PutAsJsonAsync(JellyfinApi, Jellyfin(Secrets.Mask, true, "u1"), ct)).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync("/api/v1/settings/media-servers/plex", new { settings = new { url = "https://plex:32400", token = "tok" }, playStatus = true }, ct)).EnsureSuccessStatusCode();

        var movieStates = await client.GetFromJsonAsync<JsonElement[]>($"/api/v1/movies/{movie}/playstatus", ct);
        var jf = movieStates!.Single(s => s.GetProperty("server").GetString() == "Jellyfin");
        Assert.False(jf.GetProperty("played").GetBoolean());
        Assert.Equal(0.25, jf.GetProperty("progress").GetDouble());
        Assert.True(movieStates!.Single(s => s.GetProperty("server").GetString() == "Plex").GetProperty("played").GetBoolean());

        var seriesStates = await client.GetFromJsonAsync<JsonElement[]>($"/api/v1/series/{show}/playstatus", ct);
        var jfShow = seriesStates!.Single(s => s.GetProperty("server").GetString() == "Jellyfin");
        Assert.Equal((1, 2), (jfShow.GetProperty("watched").GetInt32(), jfShow.GetProperty("total").GetInt32()));
        var jfEpisodes = jfShow.GetProperty("episodes").EnumerateArray().ToDictionary(e => e.GetProperty("episodeId").GetInt32());
        Assert.True(jfEpisodes[e1].GetProperty("played").GetBoolean());
        Assert.Equal(0.25, jfEpisodes[e3].GetProperty("progress").GetDouble()); // the multi-episode file covers E03
        var plexShow = seriesStates!.Single(s => s.GetProperty("server").GetString() == "Plex");
        Assert.Equal(e3, plexShow.GetProperty("episodes").EnumerateArray().Single().GetProperty("episodeId").GetInt32());

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/movies/999999/playstatus", ct)).StatusCode);

        // Recently played: newest first, one entry per library title, titles not in the library left out.
        var recent = await client.GetFromJsonAsync<JsonElement>("/api/v1/dashboard/recently-played", ct);
        Assert.True(recent.GetProperty("enabled").GetBoolean());
        var items = recent.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([("Series", show, "Jellyfin"), ("Movie", movie, "Jellyfin")],
            items.Select(i => (i.GetProperty("mediaType").GetString(), i.GetProperty("id").GetInt32(), i.GetProperty("server").GetString())));
        Assert.Equal((1, 2), (items[0].GetProperty("seasonNumber").GetInt32(), items[0].GetProperty("episodeNumber").GetInt32()));
        Assert.False(items[0].GetProperty("finished").GetBoolean());

        // Each Krakarr user sees their own Jellyfin account: linked, else the one with the same name, else the default.
        var accounts = Assert.Single((await client.GetFromJsonAsync<JsonElement[]>("/api/v1/users/mediaserver-accounts", ct))!); // Plex has none
        Assert.Equal(("jellyfin", "Jellyfin"), (accounts.GetProperty("server").GetString(), accounts.GetProperty("displayName").GetString()));
        Assert.Equal(["Anna", "zoe"], accounts.GetProperty("accounts").EnumerateArray().Select(u => u.GetProperty("name").GetString()));

        (await client.PostAsJsonAsync("/api/v1/users", new { username = "Zoe", password = TestPasswords.Any, role = "User" }, ct)).EnsureSuccessStatusCode();
        var bob = await (await client.PostAsJsonAsync("/api/v1/users", new { username = "bob", password = TestPasswords.Any, role = "User", mediaServerAccounts = new { jellyfin = "u2", emby = "" } }, ct))
            .Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("""{"jellyfin":"u2"}""", bob.GetProperty("mediaServerAccounts").GetRawText());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"/api/v1/users/{bob.GetProperty("id").GetInt32()}",
            new { username = "bob", role = "User", mediaServerAccounts = new { jellyfin = new string('x', 65) } }, ct)).StatusCode);

        async Task<JsonElement> JellyfinStateAsync(string username, string password)
        {
            var user = factory.CreateClient(new() { HandleCookies = true });
            (await user.PostAsJsonAsync("/api/v1/auth/login", new { username, password }, ct)).EnsureSuccessStatusCode();
            var states = await user.GetFromJsonAsync<JsonElement[]>($"/api/v1/movies/{movie}/playstatus", ct);
            return states!.Single(s => s.GetProperty("server").GetString() == "Jellyfin");
        }

        Assert.True((await JellyfinStateAsync("Zoe", TestPasswords.Any)).GetProperty("played").GetBoolean()); // same name, any case
        (await client.PutAsJsonAsync($"/api/v1/users/{bob.GetProperty("id").GetInt32()}", new { username = "bob", role = "User" }, ct)).EnsureSuccessStatusCode(); // links not mentioned: kept
        Assert.True((await JellyfinStateAsync("bob", TestPasswords.Any)).GetProperty("played").GetBoolean()); // linked
        (await client.PutAsJsonAsync($"/api/v1/users/{bob.GetProperty("id").GetInt32()}", new { username = "bob", role = "User", mediaServerAccounts = new { } }, ct)).EnsureSuccessStatusCode();
        Assert.Equal(0.25, (await JellyfinStateAsync("bob", TestPasswords.Any)).GetProperty("progress").GetDouble()); // unlinked: the default user
    }
}

internal static class TestPasswords
{
    /// <summary>A made-up password, different on every run.</summary>
    public static readonly string Any = $"p-{Guid.NewGuid():N}";
}
