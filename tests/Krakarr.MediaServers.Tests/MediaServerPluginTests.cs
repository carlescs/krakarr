using System.Net;
using System.Text.Json;
using Krakarr.Core.Plugins;
using Krakarr.MediaServers.Emby;
using Krakarr.MediaServers.Jellyfin;
using Krakarr.MediaServers.Plex;
using Microsoft.Extensions.Logging.Abstractions;

namespace Krakarr.MediaServers.Tests;

public sealed class MediaServerPluginTests
{
    private static JellyfinMediaServer Jellyfin(FakeMediaServer server) => new(new SingleHandlerFactory(server), NullLogger<JellyfinMediaServer>.Instance);

    private static EmbyMediaServer Emby(FakeMediaServer server) => new(new SingleHandlerFactory(server), NullLogger<EmbyMediaServer>.Instance);

    private static PlexMediaServer Plex(FakeMediaServer server) => new(new SingleHandlerFactory(server), NullLogger<PlexMediaServer>.Instance);

    private static PluginValues PlexAs(string token) => Values.Of(("url", "https://plex:32400"), ("token", token));

    private static readonly MediaServerRefreshBatch Folders = new(["/media/tv/Show/Season 01", "/media/movies/Dune (2021)"], false);

    [Fact]
    public async Task Jellyfin_gets_the_changed_folders()
    {
        var server = new FakeMediaServer();
        var client = Jellyfin(server);

        await client.RefreshAsync(Values.Of(("url", "https://jf:8096/base/"), ("apiKey", " secret ")), Folders, TestContext.Current.CancellationToken);

        var call = Assert.Single(server.Calls);
        Assert.Equal(HttpMethod.Post, call.Method);
        Assert.Equal("/base/Library/Media/Updated", call.PathAndQuery);
        Assert.Equal("MediaBrowser Token=\"secret\"", call.Headers["Authorization"]);
        var updates = JsonDocument.Parse(call.Body!).RootElement.GetProperty("Updates").EnumerateArray()
            .Select(u => (u.GetProperty("Path").GetString(), u.GetProperty("UpdateType").GetString())).ToList();
        Assert.Equal([("/media/tv/Show/Season 01", "Modified"), ("/media/movies/Dune (2021)", "Modified")], updates);
    }

    [Fact]
    public async Task Emby_falls_back_to_a_library_refresh_when_folder_updates_fail()
    {
        var server = new FakeMediaServer { Respond = c => c.PathAndQuery == "/Library/Refresh" ? new HttpResponseMessage(HttpStatusCode.NoContent) : null };
        var client = Emby(server);

        await client.RefreshAsync(Values.Of(("url", "https://emby:8096"), ("apiKey", "key")), Folders, TestContext.Current.CancellationToken);

        Assert.Equal(["/Library/Media/Updated", "/Library/Refresh"], server.Calls.Select(c => c.PathAndQuery));
        Assert.All(server.Calls, c => Assert.Equal("key", c.Headers["X-Emby-Token"]));
        Assert.All(server.Calls, c => Assert.False(c.Headers.ContainsKey("Authorization")));
    }

    [Fact]
    public async Task A_full_batch_refreshes_the_whole_library()
    {
        var server = new FakeMediaServer();
        var client = Jellyfin(server);
        await client.RefreshAsync(Values.Of(("url", "https://jf"), ("apiKey", "k")), new([], true), TestContext.Current.CancellationToken);
        Assert.Equal("/Library/Refresh", Assert.Single(server.Calls).PathAndQuery);
    }

    private const string PlexSections = """
        <MediaContainer size="2">
          <Directory key="1" type="movie" title="Movies"><Location id="1" path="/media/movies" /></Directory>
          <Directory key="2" type="show" title="TV"><Location id="2" path="/media/tv" /></Directory>
        </MediaContainer>
        """;

    private static FakeMediaServer FakePlex() => new()
    {
        Respond = c => c switch
        {
            _ when c.Headers.GetValueOrDefault("X-Plex-Token") != "token" => new HttpResponseMessage(HttpStatusCode.Unauthorized),
            { PathAndQuery: "/library/sections" } => FakeMediaServer.Xml(PlexSections),
            { PathAndQuery: "/" } => FakeMediaServer.Xml("""<MediaContainer friendlyName="Den" version="1.41.2" />"""),
            _ when c.PathAndQuery.Contains("/refresh", StringComparison.Ordinal) => new HttpResponseMessage(HttpStatusCode.OK),
            _ => null,
        },
    };

    [Fact]
    public async Task Plex_refreshes_the_section_of_each_folder_by_path()
    {
        var server = FakePlex();
        var client = Plex(server);

        await client.RefreshAsync(PlexAs("token"), new(["/media/tv/Show/Season 01", "/media/movies/Dune (2021)", "/elsewhere/Movie"], false), TestContext.Current.CancellationToken);

        Assert.Equal(
            ["/library/sections", "/library/sections/2/refresh?path=%2Fmedia%2Ftv%2FShow%2FSeason%2001", "/library/sections/1/refresh?path=%2Fmedia%2Fmovies%2FDune%20%282021%29"],
            server.Calls.Select(c => c.PathAndQuery));
    }

    [Fact]
    public async Task Plex_refreshes_every_section_for_a_full_batch()
    {
        var server = FakePlex();
        var client = Plex(server);
        await client.RefreshAsync(PlexAs("token"), new([], true), TestContext.Current.CancellationToken);
        Assert.Equal(["/library/sections", "/library/sections/1/refresh", "/library/sections/2/refresh"], server.Calls.Select(c => c.PathAndQuery));
    }

    [Fact]
    public async Task Plex_test_reports_the_server_or_the_error()
    {
        var client = Plex(FakePlex());
        var ct = TestContext.Current.CancellationToken;

        var ok = await client.TestAsync(PlexAs("token"), ct);
        Assert.True(ok.Success);
        Assert.Equal(("Den", "1.41.2"), (ok.ServerName, ok.Version));

        var bad = await Assert.ThrowsAsync<MediaServerException>(() => client.TestAsync(PlexAs("wrong"), ct));
        Assert.Equal("Plex answered HTTP 401", bad.Message);
    }

    [Fact]
    public async Task Odd_answers_are_failures_or_read_as_far_as_they_make_sense()
    {
        var server = new FakeMediaServer { Respond = _ => FakeMediaServer.Json("<html>") };
        var settings = Values.Of(("url", "https://jf"), ("apiKey", "k"));
        var ct = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<MediaServerException>(() => Jellyfin(server).TestAsync(settings, ct));

        server.Respond = _ => FakeMediaServer.Json("""{"Items":[{"Id":"a","Name":"Dune","ProductionYear":"2021","ProviderIds":null,"UserData":{"Played":true,"LastPlayedDate":"never"}}]}""");
        var found = await Jellyfin(server).FindAsync(settings, new(MediaServerTitleKind.Movie, "Dune", null, 2021, 1, null, null), "u", ct);
        Assert.Equal(("a", null, true, null), (found!.Id, found.Year, found.Play!.Played, found.Play.LastPlayed));

        server.Respond = _ => FakeMediaServer.Json("[]");
        Assert.Empty(await Jellyfin(server).EpisodesAsync(settings, found, null, null, ct));
    }

    [Fact]
    public void Jellyfin_links_to_the_public_address_when_set()
    {
        var item = new MediaServerItem("abc", "Dune", 2021, ServerId: "srv");
        var jellyfin = Jellyfin(new FakeMediaServer());
        Assert.Equal("https://jf:8096/web/#/details?id=abc&serverId=srv", jellyfin.LinkTo(Values.Of(("url", "https://jf:8096/")), item));
        Assert.Equal("https://tv.example.com/web/#/details?id=abc&serverId=srv",
            jellyfin.LinkTo(Values.Of(("url", "https://jf:8096"), ("publicUrl", "https://tv.example.com/")), item));
    }
}
