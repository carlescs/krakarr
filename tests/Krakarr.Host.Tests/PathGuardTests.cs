using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Files;
using Krakarr.Data;
using Krakarr.Downloads;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

public sealed class PathGuardTests : IDisposable
{
    private readonly string _root = PathGuard.TryResolve(Directory.CreateTempSubdirectory("krakarr-guard").FullName)!;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Dir(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    [Fact]
    public void Inside_is_judged_by_segments_after_resolving_dots()
    {
        var data = Dir("data");
        Assert.True(PathGuard.IsInside([data], data));
        Assert.True(PathGuard.IsInside([null, "", data + "/"], data + "/new/folder"));
        Assert.False(PathGuard.IsInside([data], data + "2"));
        Assert.False(PathGuard.IsInside([data], data + "/../other"));
        Assert.False(PathGuard.IsInside([data], "data"));
        Assert.False(PathGuard.IsInside([data], data + "/a\0b"));
        Assert.False(PathGuard.IsInside(["relative", ""], data));
        Assert.True(PathGuard.IsInside(["/"], data));
    }

    [Fact]
    public void Symlinks_are_followed_in_every_segment()
    {
        var data = Dir("data");
        var secret = Dir("secret/deep");
        Directory.CreateSymbolicLink(Path.Combine(data, "absolute"), Path.Combine(_root, "secret"));
        Directory.CreateSymbolicLink(Path.Combine(data, "relative"), "../secret");
        Directory.CreateSymbolicLink(Path.Combine(_root, "alias"), data);
        // ".." in a target counts from where the link before it leads, not from its name.
        Directory.CreateSymbolicLink(Path.Combine(data, "tricky"), "absolute/deep/..");

        Assert.False(PathGuard.IsInside([data], Path.Combine(data, "absolute", "new")));
        Assert.Equal(secret, PathGuard.TryResolve(Path.Combine(data, "relative", "deep")));
        Assert.Equal(Path.Combine(_root, "secret"), PathGuard.TryResolve(Path.Combine(data, "tricky")));
        Assert.True(PathGuard.IsInside([data], Path.Combine(_root, "alias", "movies")));
        Assert.True(PathGuard.IsInside([Path.Combine(_root, "alias")], Path.Combine(data, "movies")));
    }

    [Fact]
    public void Link_loops_are_inside_nothing_and_protected()
    {
        var loop = Path.Combine(_root, "loop");
        Directory.CreateSymbolicLink(loop, loop);
        var paths = new KrakarrPaths { ConfigDirectory = Dir("config"), DefaultDownloadDirectory = Dir("downloads") };

        Assert.Null(PathGuard.TryResolve(loop));
        Assert.False(PathGuard.IsInside([_root], loop));
        Assert.True(paths.Protected.Contains(loop));
        Assert.NotNull(paths.Protected.WhyNotWritable(loop));
    }

    [Fact]
    public void Config_and_system_folders_are_protected_but_not_downloads_inside_config()
    {
        var config = Dir("config");
        var paths = new KrakarrPaths { ConfigDirectory = config, DefaultDownloadDirectory = Path.Combine(config, "downloads") };
        Directory.CreateSymbolicLink(Path.Combine(_root, "alias"), config);

        Assert.All([config, config + "/keys", Path.Combine(_root, "alias", "keys"), "/etc", "/proc/self/root" + config],
            p => Assert.True(paths.Protected.Contains(p), p));
        Assert.All([config + "/downloads", config + "/downloads/tv", config + "2", _root],
            p => Assert.False(paths.Protected.Contains(p), p));

        // A folder holding the config directory may be browsed, not written to.
        Assert.NotNull(paths.Protected.WhyNotWritable(_root));
        Assert.NotNull(paths.Protected.WhyNotWritable("/"));
        Assert.Null(paths.Protected.WhyNotWritable(config + "/downloads/tv"));
    }
}

public sealed class RequestPathTests(KrakarrFactory factory) : IClassFixture<KrakarrFactory>
{
    private const string Magnet = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=Some.Movie.2020.1080p";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Magnet_save_path_outside_the_allowed_folders_is_refused()
    {
        var client = await factory.AdminClientAsync(Ct);
        var outside = Path.Combine(Path.GetTempPath(), "krakarr-outside-" + Guid.NewGuid().ToString("N"));
        foreach (var savePath in new[] { outside, factory.ConfigDirectory, factory.ConfigDirectory + "/downloads/../keys", "/", "relative" })
        {
            var response = await client.PostAsJsonAsync("/api/v1/downloads/magnet", new { magnet = Magnet, savePath }, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("Save path not allowed", await response.Content.ReadAsStringAsync(Ct));
        }

        Assert.False(Directory.Exists(outside));
    }

    [Fact]
    public async Task Save_paths_in_downloads_root_folders_and_the_qbittorrent_mapping_are_allowed()
    {
        _ = factory.Services;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
        var guard = scope.ServiceProvider.GetRequiredService<SavePathGuard>();
        db.RootFolders.Add(new RootFolder { Path = "/guard-media/movies", MediaType = MediaType.Movie, LibraryId = Library.SeededMovies });
        await db.SaveChangesAsync(Ct);
        try
        {
            Assert.Null(await guard.CheckAsync(" ", Ct));
            var downloads = Path.Combine(factory.ConfigDirectory, "downloads", "tv");
            Assert.Equal(downloads, await guard.CheckAsync(downloads + "/x/../", Ct));
            Assert.Equal("/guard-media/movies", await guard.CheckAsync("/guard-media/movies", Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => guard.CheckAsync("/guard-mapped/tv", Ct));

            await settings.SaveAsync(new DownloadClientSettings
            {
                Client = DownloadClientKind.QBittorrent,
                QBittorrent = new QBittorrentSettings { RemotePathPrefix = "/downloads", LocalPathPrefix = "/guard-mapped", SavePath = "/guard-other" },
            }, Ct);
            Assert.Equal("/guard-mapped/tv", await guard.CheckAsync("/guard-mapped/tv", Ct));
            Assert.Equal("/guard-other/tv", await guard.CheckAsync("/guard-other/tv", Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => guard.CheckAsync("/guard-elsewhere", Ct));
        }
        finally
        {
            await settings.SaveAsync(new DownloadClientSettings(), Ct);
            await db.RootFolders.Where(r => r.Path == "/guard-media/movies").ExecuteDeleteAsync(Ct);
        }
    }

    [Fact]
    public async Task Root_folders_and_the_download_directory_cannot_be_in_the_config_directory()
    {
        var client = await factory.AdminClientAsync(Ct);
        var inConfig = Path.Combine(factory.ConfigDirectory, "movies");
        foreach (var path in new[] { inConfig, factory.ConfigDirectory, "/", "/etc/krakarr", "/tmp/../etc/krakarr" })
        {
            var response = await client.PostAsJsonAsync("/api/v1/rootfolders", new { path }, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        Assert.False(Directory.Exists(inConfig));
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PutAsJsonAsync("/api/v1/settings/downloads", new { client = "Embedded", downloadDirectory = inConfig }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Folder_browser_hides_the_config_directory_and_system_folders()
    {
        var client = await factory.AdminClientAsync(Ct);
        async Task<HttpResponseMessage> BrowseAsync(string path) => await client.GetAsync("/api/v1/filesystem?path=" + Uri.EscapeDataString(path), Ct);

        foreach (var path in new[] { factory.ConfigDirectory, factory.ConfigDirectory + "/keys", factory.ConfigDirectory + "/missing", "/etc", "/proc/self", "/sys" })
            Assert.Equal(HttpStatusCode.Forbidden, (await BrowseAsync(path)).StatusCode);

        var top = await (await BrowseAsync("/")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        var names = top.GetProperty("directories").EnumerateArray().Select(d => d.GetProperty("name").GetString()).ToList();
        Assert.Contains("tmp", names);
        Assert.DoesNotContain("etc", names);
        Assert.DoesNotContain("proc", names);

        var outer = Directory.CreateTempSubdirectory("krakarr-browse");
        try
        {
            outer.CreateSubdirectory("media");
            Directory.CreateSymbolicLink(Path.Combine(outer.FullName, "alias"), factory.ConfigDirectory);
            var listing = await (await BrowseAsync(outer.FullName)).Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal("media", Assert.Single(listing.GetProperty("directories").EnumerateArray()).GetProperty("name").GetString());
            Assert.Equal(HttpStatusCode.Forbidden, (await BrowseAsync(Path.Combine(outer.FullName, "alias"))).StatusCode);
        }
        finally
        {
            outer.Delete(true);
        }

        // Downloads kept inside the config directory (as outside Docker) can be browsed, but don't lead up to it.
        var downloads = await (await BrowseAsync(Path.Combine(factory.ConfigDirectory, "downloads"))).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.False(downloads.TryGetProperty("parent", out var parent) && parent.ValueKind != JsonValueKind.Null);
    }
}
