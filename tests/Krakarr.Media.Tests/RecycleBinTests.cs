using Krakarr.Media.Files;

namespace Krakarr.Media.Tests;

public sealed class RecycleBinTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("krakarr-recycle").FullName;
    private readonly RecycleBin _bin;

    public RecycleBinTests() => _bin = new RecycleBin(Path.Combine(_root, "bin"), new FixedTime());

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 31, 12, 0, 0, TimeSpan.Zero);
    }

    private string Touch(string relative, string content = "x")
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private string[] Files(string folder) => Directory.GetFiles(Path.Combine(_root, folder), "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(_root, f).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void Moves_a_video_with_its_subtitles_and_keeps_the_folders()
    {
        Touch("tv/Show (2001)/Season 01/S01E01.mkv");
        Touch("tv/Show (2001)/Season 01/S01E01.en.srt");
        Touch("tv/Show (2001)/Season 02/S02E01.mkv");

        LibraryFiles.DeleteVideo(Path.Combine(_root, "tv", "Show (2001)"), "Season 01/S01E01.mkv", _bin);

        Assert.Equal(["bin/2026-01-31/Show (2001)/Season 01/S01E01.en.srt", "bin/2026-01-31/Show (2001)/Season 01/S01E01.mkv"], Files("bin"));
        Assert.Equal(["tv/Show (2001)/Season 02/S02E01.mkv"], Files("tv"));
        Assert.False(Directory.Exists(Path.Combine(_root, "tv", "Show (2001)", "Season 01")));
    }

    [Fact]
    public void Numbers_files_and_folders_whose_name_is_taken()
    {
        var movie = Path.Combine(_root, "movies", "Movie (2000)");
        for (var i = 1; i <= 2; i++)
        {
            Touch("movies/Movie (2000)/Movie.mkv", $"video {i}");
            Touch("movies/Movie (2000)/Movie.en.srt");
            _bin.RemoveVideo(movie, Path.Combine(movie, "Movie.mkv"));
        }

        Touch("movies/Movie (2000)/Movie.mkv", "video 3");
        _bin.RemoveFile(movie, Path.Combine(movie, "Movie.mkv"));
        Touch("movies/Movie (2000)/Movie.mkv", "video 4");
        _bin.RemoveFolder(movie);

        const string day = "bin/2026-01-31/";
        Assert.Equal(
            [
                day + "Movie (2000) (2)/Movie.mkv", day + "Movie (2000)/Movie (2).en.srt", day + "Movie (2000)/Movie (2).mkv",
                day + "Movie (2000)/Movie (3).mkv", day + "Movie (2000)/Movie.en.srt", day + "Movie (2000)/Movie.mkv",
            ], Files("bin"));
        Assert.Equal("video 1", File.ReadAllText(Path.Combine(_root, day, "Movie (2000)", "Movie.mkv")));
        Assert.Equal("video 2", File.ReadAllText(Path.Combine(_root, day, "Movie (2000)", "Movie (2).mkv")));
        Assert.False(Directory.Exists(movie));
    }

    /// <summary>A new folder only this user can open on any writable RAM disk, or null when there is none.</summary>
    private static string? PrivateFolderOnRamDisk()
    {
        if (OperatingSystem.IsWindows()) return null;
        foreach (var disk in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Ram))
        {
            try
            {
                var path = Path.Combine(disk.Name, "krakarr-recycle-" + Guid.NewGuid().ToString("N"));
                return Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute).FullName;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Read-only or not ours: try the next one.
            }
        }

        return null;
    }

    [Fact]
    public void Moves_folders_to_another_filesystem()
    {
        var other = PrivateFolderOnRamDisk();
        Assert.SkipWhen(other is null, "Needs a second filesystem");
        try
        {
            Touch("tv/Show/Season 01/S01E01.mkv", "one");
            Touch("tv/Show/poster.jpg");
            new RecycleBin(other, new FixedTime()).RemoveFolder(Path.Combine(_root, "tv", "Show"));

            Assert.False(Directory.Exists(Path.Combine(_root, "tv", "Show")));
            Assert.Equal("one", File.ReadAllText(Path.Combine(other, "2026-01-31", "Show", "Season 01", "S01E01.mkv")));
            Assert.True(File.Exists(Path.Combine(other, "2026-01-31", "Show", "poster.jpg")));
        }
        finally
        {
            Directory.Delete(other, recursive: true);
        }
    }

    [Fact]
    public void Keeps_the_file_when_the_bin_cannot_be_used()
    {
        var video = Touch("movies/Movie/Movie.mkv");
        var broken = new RecycleBin(Touch("not-a-folder"), new FixedTime());

        Assert.ThrowsAny<IOException>(() => broken.RemoveVideo(Path.GetDirectoryName(video)!, video));
        Assert.ThrowsAny<IOException>(() => broken.RemoveFolder(Path.GetDirectoryName(video)!));

        Assert.True(File.Exists(video));
    }

    [Fact]
    public void Preserves_a_file_that_is_about_to_be_replaced()
    {
        var video = Touch("movies/Movie/Movie.mkv", "original");
        var folder = Path.GetDirectoryName(video)!;

        Assert.Null(RecycleBin.None.Preserve(folder, video));
        var kept = _bin.Preserve(folder, video);
        Assert.True(File.Exists(video));
        File.Move(Touch("new.mkv", "new"), video, overwrite: true);

        Assert.Equal("original", File.ReadAllText(kept!));
        Assert.Equal(["bin/2026-01-31/Movie/Movie.mkv"], Files("bin"));
        Assert.ThrowsAny<IOException>(() => new RecycleBin(Touch("not-a-folder"), new FixedTime()).Preserve(folder, video));
    }

    [Fact]
    public void Deletes_for_good_without_a_bin()
    {
        var video = Touch("movies/Movie/Movie.mkv");
        Touch("movies/Movie/Movie.en.srt");
        RecycleBin.None.RemoveVideo(Path.GetDirectoryName(video)!, video);
        Assert.Empty(Files("movies"));

        RecycleBin.None.RemoveFolder(Path.GetDirectoryName(video)!);
        Assert.False(Directory.Exists(Path.GetDirectoryName(video)));
    }

    [Fact]
    public void Cleans_up_only_its_own_folders_past_their_days()
    {
        Touch("bin/2026-01-23/Old/a.mkv");
        Touch("bin/2026-01-24/Kept/b.mkv");
        Touch("bin/Mine/c.mkv");
        Touch("bin/notes.txt");
        var today = new DateOnly(2026, 1, 31);
        var bin = Path.Combine(_root, "bin");
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal(0, RecycleBin.CleanUp(bin, 0, today, ct).Deleted); // 0 = never
        Assert.Equal(1, RecycleBin.CleanUp(bin, 7, today, ct).Deleted);
        Assert.Equal(["bin/2026-01-24/Kept/b.mkv", "bin/Mine/c.mkv", "bin/notes.txt"], Files("bin"));
        Assert.Equal(0, RecycleBin.CleanUp(Path.Combine(_root, "missing"), 7, today, ct).Deleted);
    }
}
