using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Host.Tests;

/// <summary>Deleting single movie and episode files from the library.</summary>
public sealed class FileDeletionTests(KrakarrFactory factory) : IClassFixture<KrakarrFactory>, IDisposable
{
    private readonly string _media = Directory.CreateTempSubdirectory("krakarr-media").FullName;

    public void Dispose() => Directory.Delete(_media, recursive: true);

    private async Task<HttpClient> AdminAsync(CancellationToken ct)
    {
        var client = factory.CreateClient(new() { HandleCookies = true });
        var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/status", ct);
        var url = status.GetProperty("setupRequired").GetBoolean() ? "/api/v1/auth/setup" : "/api/v1/auth/login";
        (await client.PostAsJsonAsync(url, new { username = "admin", password = "correct-horse", setupToken = KrakarrFactory.TestSetupToken }, ct)).EnsureSuccessStatusCode();
        return client;
    }

    private async Task<T> WithDbAsync<T>(Func<KrakarrDbContext, Task<T>> action)
    {
        using var scope = factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<KrakarrDbContext>());
    }

    private string Touch(params string[] segments)
    {
        var path = Path.Combine([_media, .. segments]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "video");
        return path;
    }

    [Fact]
    public async Task Bulk_deletes_subtitle_files_and_their_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        Touch("Bulk (2002)", "Bulk (2002).mkv");
        var english = Touch("Bulk (2002)", "Bulk (2002).en.srt");
        var german = Touch("Bulk (2002)", "Bulk (2002).de.srt");
        var french = Touch("Bulk (2002)", "Bulk (2002).fr.srt");
        var (fileId, ids) = await WithDbAsync(async db =>
        {
            var profile = await db.QualityProfiles.MinAsync(p => p.Id, ct);
            var movie = new Movie { TmdbId = 81_002, Title = "Bulk", SortTitle = "bulk", Year = 2002, Path = Path.Combine(_media, "Bulk (2002)"), QualityProfileId = profile };
            db.Movies.Add(movie);
            await db.SaveChangesAsync(ct);
            var file = new MovieFile { MovieId = movie.Id, RelativePath = "Bulk (2002).mkv", Size = 5, QualityId = Qualities.Bluray1080.Id };
            db.MovieFiles.Add(file);
            await db.SaveChangesAsync(ct);
            var subtitles = new[] { english, german, french }
                .Select(path => new SubtitleFile { MovieFileId = file.Id, Language = Path.GetFileNameWithoutExtension(path)[^2..], Path = path, Provider = "opensubtitles" })
                .ToList();
            db.SubtitleFiles.AddRange(subtitles);
            await db.SaveChangesAsync(ct);
            return (file.Id, subtitles.Select(s => s.Id).ToList());
        });
        var client = await AdminAsync(ct);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/subtitles/bulk/delete", new { ids = Array.Empty<int>() }, ct)).StatusCode);

        // An unknown id is skipped; the French subtitle stays.
        var response = await client.PostAsJsonAsync("/api/v1/subtitles/bulk/delete", new { ids = new[] { ids[0], ids[1], 999_999 } }, ct);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(2, result.GetProperty("affected").GetInt32());
        Assert.Equal(0, result.GetProperty("errors").GetArrayLength());

        Assert.False(File.Exists(english));
        Assert.False(File.Exists(german));
        Assert.True(File.Exists(french));
        var left = await WithDbAsync(db => db.SubtitleFiles.Where(s => s.MovieFileId == fileId).Select(s => s.Id).ToListAsync(ct));
        Assert.Equal([ids[2]], left);
    }

    [Fact]
    public async Task Refuses_to_delete_a_subtitle_path_outside_its_title_folder()
    {
        var ct = TestContext.Current.CancellationToken;
        Touch("Guard (2003)", "Guard (2003).mkv");
        var outside = Touch("Elsewhere", "keep.txt");
        var traversal = Touch("Elsewhere", "keep-too.txt");
        var ids = await WithDbAsync(async db =>
        {
            var profile = await db.QualityProfiles.MinAsync(p => p.Id, ct);
            var movie = new Movie { TmdbId = 81_003, Title = "Guard", SortTitle = "guard", Year = 2003, Path = Path.Combine(_media, "Guard (2003)"), QualityProfileId = profile };
            db.Movies.Add(movie);
            await db.SaveChangesAsync(ct);
            var file = new MovieFile { MovieId = movie.Id, RelativePath = "Guard (2003).mkv", Size = 5, QualityId = Qualities.Bluray1080.Id };
            db.MovieFiles.Add(file);
            await db.SaveChangesAsync(ct);
            var subtitles = new[] { outside, Path.Combine(movie.Path, "..", "Elsewhere", "keep-too.txt") }
                .Select(path => new SubtitleFile { MovieFileId = file.Id, Language = "en", Path = path, Provider = "disk" })
                .ToList();
            db.SubtitleFiles.AddRange(subtitles);
            await db.SaveChangesAsync(ct);
            return subtitles.Select(s => s.Id).ToList();
        });
        var client = await AdminAsync(ct);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.DeleteAsync($"/api/v1/subtitles/{ids[0]}", ct)).StatusCode);

        var response = await client.PostAsJsonAsync("/api/v1/subtitles/bulk/delete", new { ids }, ct);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(0, result.GetProperty("affected").GetInt32());
        Assert.Equal(2, result.GetProperty("errors").GetArrayLength());

        Assert.True(File.Exists(outside));
        Assert.True(File.Exists(traversal));
        Assert.Equal(2, await WithDbAsync(db => db.SubtitleFiles.CountAsync(s => ids.Contains(s.Id), ct)));
    }

    [Fact]
    public async Task Deletes_a_movie_file_and_optionally_unmonitors_the_movie()
    {
        var ct = TestContext.Current.CancellationToken;
        var video = Touch("Film (2001)", "Film (2001).mkv");
        var subtitle = Touch("Film (2001)", "Film (2001).en.srt");
        var (movieId, fileId) = await WithDbAsync(async db =>
        {
            var profile = await db.QualityProfiles.MinAsync(p => p.Id, ct);
            var movie = new Movie { TmdbId = 81_001, Title = "Film", SortTitle = "film", Year = 2001, Path = Path.Combine(_media, "Film (2001)"), QualityProfileId = profile };
            db.Movies.Add(movie);
            await db.SaveChangesAsync(ct);
            var file = new MovieFile { MovieId = movie.Id, RelativePath = "Film (2001).mkv", Size = 5, QualityId = Qualities.Bluray1080.Id };
            db.MovieFiles.Add(file);
            await db.SaveChangesAsync(ct);
            movie.MovieFileId = file.Id;
            db.SubtitleFiles.Add(new SubtitleFile { MovieFileId = file.Id, Language = "en", Path = subtitle, Provider = "disk" });
            await db.SaveChangesAsync(ct);
            return (movie.Id, file.Id);
        });
        var client = await AdminAsync(ct);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/moviefiles/{fileId}?unmonitor=true", ct)).StatusCode);

        Assert.False(File.Exists(video));
        Assert.False(File.Exists(subtitle));
        var state = await WithDbAsync(async db => new
        {
            Movie = await db.Movies.AsNoTracking().FirstAsync(m => m.Id == movieId, ct),
            Files = await db.MovieFiles.CountAsync(f => f.Id == fileId, ct),
            Subtitles = await db.SubtitleFiles.CountAsync(s => s.MovieFileId == fileId, ct),
            Deleted = await db.History.CountAsync(h => h.MovieId == movieId && h.EventType == HistoryEventType.FileDeleted, ct),
        });
        Assert.Null(state.Movie.MovieFileId);
        Assert.False(state.Movie.Monitored);
        Assert.Equal(0, state.Files);
        Assert.Equal(0, state.Subtitles);
        Assert.Equal(1, state.Deleted);

        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/v1/moviefiles/{fileId}", ct)).StatusCode);
    }

    [Fact]
    public async Task Deletes_episode_files_in_bulk_and_keeps_the_episodes()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = Touch("Show", "Season 01", "S01E01.mkv");
        var second = Touch("Show", "Season 01", "S01E02.mkv");
        var kept = Touch("Show", "Season 01", "S01E03.mkv");
        var (seriesId, fileIds) = await WithDbAsync(async db =>
        {
            var profile = await db.QualityProfiles.MinAsync(p => p.Id, ct);
            var series = new Krakarr.Core.Domain.Series { TvdbId = 82_001, Title = "Show", SortTitle = "show", Year = 2010, Path = Path.Combine(_media, "Show"), QualityProfileId = profile };
            db.Series.Add(series);
            await db.SaveChangesAsync(ct);
            var files = new[] { "S01E01.mkv", "S01E02.mkv", "S01E03.mkv" }
                .Select(name => new EpisodeFile { SeriesId = series.Id, SeasonNumber = 1, RelativePath = Path.Combine("Season 01", name), Size = 5, QualityId = Qualities.Hdtv720.Id })
                .ToList();
            db.EpisodeFiles.AddRange(files);
            await db.SaveChangesAsync(ct);
            db.Episodes.AddRange(files.Select((f, i) => new Episode { SeriesId = series.Id, SeasonNumber = 1, EpisodeNumber = i + 1, EpisodeFileId = f.Id }));
            await db.SaveChangesAsync(ct);
            return (series.Id, files.Select(f => f.Id).ToArray());
        });
        var client = await AdminAsync(ct);

        var response = await client.PostAsJsonAsync("/api/v1/episodefiles/bulk/delete", new { ids = fileIds[..2], unmonitor = true }, ct);
        response.EnsureSuccessStatusCode();
        Assert.Equal(2, (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("affected").GetInt32());

        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
        Assert.True(File.Exists(kept));
        var episodes = await WithDbAsync(db => db.Episodes.AsNoTracking().Where(e => e.SeriesId == seriesId).OrderBy(e => e.EpisodeNumber)
            .Select(e => new { e.EpisodeFileId, e.Monitored }).ToListAsync(ct));
        Assert.Equal(3, episodes.Count);
        Assert.Equal([null, null, fileIds[2]], episodes.Select(e => e.EpisodeFileId));
        Assert.Equal([false, false, true], episodes.Select(e => e.Monitored));

        // Single delete removes the last file and, with it, the emptied season folder.
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/episodefiles/{fileIds[2]}", ct)).StatusCode);
        Assert.False(Directory.Exists(Path.Combine(_media, "Show", "Season 01")));
        Assert.True(await WithDbAsync(db => db.Episodes.AnyAsync(e => e.SeriesId == seriesId && e.EpisodeNumber == 3 && e.Monitored && e.EpisodeFileId == null, ct)));
    }

    [Fact]
    public async Task Lists_and_deletes_files_the_library_does_not_track()
    {
        var ct = TestContext.Current.CancellationToken;
        var tracked = Touch("Dupes", "Season 01", "Dupes - S01E08 [WEBDL-2160p].mkv");
        var copy = Touch("Dupes", "Season 01", "Dupes - S01E08.mkv");
        var copySubtitle = Touch("Dupes", "Season 01", "Dupes - S01E08.es.srt");
        var stray = Touch("Dupes", "Extras", "Behind the scenes.mkv");
        var seriesId = await WithDbAsync(async db =>
        {
            var profile = await db.QualityProfiles.MinAsync(p => p.Id, ct);
            var series = new Krakarr.Core.Domain.Series { TvdbId = 82_002, Title = "Dupes", SortTitle = "dupes", Year = 2026, Path = Path.Combine(_media, "Dupes"), QualityProfileId = profile };
            db.Series.Add(series);
            await db.SaveChangesAsync(ct);
            var file = new EpisodeFile { SeriesId = series.Id, SeasonNumber = 1, RelativePath = Path.Combine("Season 01", "Dupes - S01E08 [WEBDL-2160p].mkv"), Size = 5, QualityId = Qualities.WebDl2160.Id };
            db.EpisodeFiles.Add(file);
            await db.SaveChangesAsync(ct);
            db.Episodes.Add(new Episode { SeriesId = series.Id, SeasonNumber = 1, EpisodeNumber = 8, EpisodeFileId = file.Id });
            await db.SaveChangesAsync(ct);
            return series.Id;
        });
        var client = await AdminAsync(ct);

        var listed = await client.GetFromJsonAsync<JsonElement>($"/api/v1/series/{seriesId}/untrackedfiles", ct);
        var byPath = listed.EnumerateArray().ToDictionary(f => f.GetProperty("relativePath").GetString()!);
        Assert.Equal([Path.Combine("Extras", "Behind the scenes.mkv"), Path.Combine("Season 01", "Dupes - S01E08.mkv")], byPath.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("S01E08", byPath[Path.Combine("Season 01", "Dupes - S01E08.mkv")].GetProperty("episodes").GetString());
        Assert.Equal(JsonValueKind.Null, byPath[Path.Combine("Extras", "Behind the scenes.mkv")].GetProperty("episodes").ValueKind);

        // One by one, the relative path in the URL: the tracked file and paths outside the folder are not found.
        var url = $"/api/v1/series/{seriesId}/untrackedfiles/";
        static string Escape(params string[] segments) => string.Join('/', segments.Select(Uri.EscapeDataString));
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(url + Escape("Season 01", "Dupes - S01E08 [WEBDL-2160p].mkv"), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(url + Escape("..", "Dupes", "Season 01", "Dupes - S01E08.mkv"), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(url + Escape("Season 01", "Dupes - S01E08.mkv"), ct)).StatusCode);
        Assert.False(File.Exists(copy));
        Assert.False(File.Exists(copySubtitle));
        Assert.True(File.Exists(tracked));
        Assert.True(await WithDbAsync(db => db.History.AnyAsync(h => h.SeriesId == seriesId && h.EventType == HistoryEventType.FileDeleted, ct)));

        // In bulk: what can be deleted is, the rest is reported.
        var response = await client.PostAsJsonAsync($"/api/v1/series/{seriesId}/untrackedfiles/bulk/delete",
            new { paths = new[] { Path.Combine("Extras", "Behind the scenes.mkv"), Path.Combine("Season 01", "Dupes - S01E08 [WEBDL-2160p].mkv"), Path.Combine("..", "elsewhere.mkv") } }, ct);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(1, result.GetProperty("affected").GetInt32());
        Assert.Equal(2, result.GetProperty("errors").GetArrayLength());
        Assert.False(File.Exists(stray));
        Assert.True(File.Exists(tracked));

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/v1/series/{seriesId}/untrackedfiles/bulk/delete", new { paths = Array.Empty<string>() }, ct)).StatusCode);
    }
}
