using System.IO.Compression;
using Krakarr.Core.Health;
using Krakarr.Media.Files;
using Microsoft.Extensions.Logging.Abstractions;

namespace Krakarr.Media.Tests;

public sealed class ArchiveExtractorTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("krakarr-archives");
    private readonly ArchiveExtractor _extractor = new(NullLogger<ArchiveExtractor>.Instance);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _root.Delete(true);

    private string At(string name) => Path.Combine(_root.FullName, name);

    private static byte[] Content(int length, int seed = 1) => RarFixture.Content(length, seed);

    private string[] Files() => Directory.GetFiles(_root.FullName);

    private string[] UnpackFolders() => Directory.GetDirectories(_root.FullName, ArchiveExtractor.FolderPrefix + "*");

    private Task<UnpackedVideos> UnpackAllAsync() => _extractor.UnpackAsync(_extractor.ListVideos(Files()), _root.FullName, null, null, Ct);

    [Theory]
    [InlineData("movie.part01.rar", "movie.part02.rar", "movie.part03.rar")]
    [InlineData("movie.rar", "movie.r00", "movie.r01")]
    public async Task Unpacks_a_multi_volume_rar_and_cleans_up(params string[] volumes)
    {
        var content = Content(300_001);
        RarFixture.WriteVolumes(volumes.Select(At).ToList(), "Movie.2020.1080p-GRP/grp-movie.mkv", content);

        var video = Assert.Single(_extractor.ListVideos(Files().Reverse()));
        Assert.Equal(At(volumes[0]), video.Archive);
        Assert.Equal(content.Length, video.Size);

        using (var unpacked = await UnpackAllAsync())
        {
            var file = Assert.Single(unpacked.Files);
            Assert.Equal("grp-movie.mkv", Path.GetFileName(file.Path));
            Assert.Equal(content, await File.ReadAllBytesAsync(file.Path, Ct));
            Assert.Single(UnpackFolders());
        }

        Assert.Empty(UnpackFolders());
        Assert.Equal(3, Files().Length); // the torrent keeps its archives
    }

    [Fact]
    public async Task Unpacks_zip_and_several_archives_but_only_videos_that_are_no_samples()
    {
        RarFixture.Write(At("a.rar"), ("readme.nfo", Content(10)), ("Sample/a-sample.mkv", Content(20)), ("a.mkv", Content(1000)));
        await using (var zip = await ZipFile.OpenAsync(At("b.zip"), ZipArchiveMode.Create, Ct))
        {
            await using var entry = await zip.CreateEntry("b.mkv").OpenAsync(Ct);
            await entry.WriteAsync(Content(2000, 2), Ct);
        }

        Assert.Equal(["b.mkv", "a.mkv"], _extractor.ListVideos(Files()).Select(v => v.Entry)); // largest first
        using var unpacked = await UnpackAllAsync();
        Assert.Equal([2000, 1000], unpacked.VideoFiles.Select(f => (int)new FileInfo(f.Path).Length));
        Assert.Equal(Content(2000, 2), await File.ReadAllBytesAsync(unpacked.VideoFiles[0].Path, Ct));
    }

    [Fact]
    public async Task Unpacks_a_solid_rar_in_order()
    {
        RarFixture.WriteSolid(At("a.rar"), ("a.nfo", Content(50)), ("a.mkv", Content(1000)), ("b.mkv", Content(2000, 2)));
        using var unpacked = await UnpackAllAsync();
        Assert.Equal(["b.mkv", "a.mkv"], unpacked.VideoFiles.Select(f => Path.GetFileName(f.Path)));
        Assert.Equal(Content(2000, 2), await File.ReadAllBytesAsync(unpacked.VideoFiles[0].Path, Ct));
        Assert.Equal(Content(1000), await File.ReadAllBytesAsync(unpacked.VideoFiles[1].Path, Ct));
    }

    [Fact]
    public async Task Entries_cannot_leave_the_folder()
    {
        RarFixture.Write(At("a.rar"), ("../../evil.mkv", Content(100)));
        await using (var zip = await ZipFile.OpenAsync(At("b.zip"), ZipArchiveMode.Create, Ct))
        {
            await using var entry = await zip.CreateEntry("..\\..\\worse.mkv").OpenAsync(Ct);
            await entry.WriteAsync(Content(100), Ct);
        }

        using var unpacked = await UnpackAllAsync();
        var folder = Assert.Single(UnpackFolders());
        Assert.Equal(2, unpacked.Files.Count);
        Assert.All(unpacked.Files, f => Assert.StartsWith(folder + Path.DirectorySeparatorChar, Path.GetFullPath(f.Path), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_wrong_checksum_fails_and_leaves_nothing_behind()
    {
        RarFixture.Write(At("a.rar"), ("a.mkv", Content(5000)));
        var bytes = await File.ReadAllBytesAsync(At("a.rar"), Ct);
        bytes[2500] ^= 1;
        await File.WriteAllBytesAsync(At("a.rar"), bytes, Ct);

        var ex = await Assert.ThrowsAsync<ArchiveException>(UnpackAllAsync);
        Assert.True(ex.BadRelease);
        Assert.Contains("a.rar is corrupt or incomplete", ex.Message, StringComparison.Ordinal);
        Assert.Empty(UnpackFolders());

        // The lock was released: another download can be unpacked.
        File.Delete(At("a.rar"));
        RarFixture.Write(At("b.rar"), ("b.mkv", Content(10)));
        (await UnpackAllAsync()).Dispose();
    }

    [Fact]
    public async Task Missing_volumes_passwords_and_garbage_fail()
    {
        var volumes = new[] { "m.part1.rar", "m.part2.rar", "m.part3.rar" }.Select(At).ToList();
        RarFixture.WriteVolumes(volumes, "m.mkv", Content(3000));
        var middle = await File.ReadAllBytesAsync(volumes[1], Ct);
        File.Delete(volumes[1]);
        Assert.True((await Assert.ThrowsAsync<ArchiveException>(UnpackAllAsync)).BadRelease);
        await File.WriteAllBytesAsync(volumes[1], middle, Ct);
        File.Delete(volumes[2]);
        Assert.Contains("incomplete", Assert.Throws<ArchiveException>(() => _extractor.ListVideos(Files())).Message, StringComparison.Ordinal);

        foreach (var file in Files()) File.Delete(file);
        await File.WriteAllBytesAsync(At("secret.rar"), RarFixture.Encrypted(), Ct);
        Assert.Equal("download is a password-protected archive (secret.rar)", Assert.Throws<ArchiveException>(() => _extractor.ListVideos(Files())).Message);

        File.Delete(At("secret.rar"));
        await File.WriteAllBytesAsync(At("junk.rar"), Content(500), Ct);
        await File.WriteAllBytesAsync(At("junk.zip"), Content(500), Ct);
        Assert.True(Assert.Throws<ArchiveException>(() => _extractor.ListVideos(Files())).BadRelease);

        // An unreadable archive (subtitles, say) doesn't matter when another one holds the video.
        RarFixture.Write(At("a.rar"), ("a.mkv", Content(10)));
        Assert.Single(_extractor.ListVideos(Files()));
    }

    [Fact]
    public async Task Refuses_archives_that_need_too_much_memory()
    {
        await File.WriteAllBytesAsync(At("big.rar"), RarFixture.Compressed(dictionary: 12), Ct); // 512 MB
        Assert.Equal(512L * 1024 * 1024, ArchiveInspector.Rar5DictionarySize(At("big.rar")));
        Assert.Contains("512 MB of memory", (await Assert.ThrowsAsync<ArchiveException>(UnpackAllAsync)).Message, StringComparison.Ordinal);

        // A header claiming an absurd size: not followed.
        byte[] broken = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00, 0, 0, 0, 0, .. Enumerable.Repeat((byte)0xFF, 9), 0x01, 1, 0, 0];
        await File.WriteAllBytesAsync(At("broken.rar"), broken, Ct);
        Assert.Equal(0, ArchiveInspector.Rar5DictionarySize(At("broken.rar")));

        RarFixture.Write(At("stored.rar"), ("a.mkv", Content(10)));
        Assert.Equal(0, ArchiveInspector.Rar5DictionarySize(At("stored.rar")));
        Assert.Equal(0, ArchiveInspector.Rar5DictionarySize(typeof(ArchiveExtractorTests).Assembly.Location));
    }

    private sealed class FullDisk : IStorageProbe
    {
        public bool DirectoryExists(string path) => true;
        public bool HasEntries(string path) => true;
        public bool IsWritable(string path) => true;
        public StorageSpace? GetSpace(string path) => new("/", 5, 100);
    }

    [Fact]
    public async Task Too_little_disk_space_is_not_the_releases_fault()
    {
        RarFixture.Write(At("a.rar"), ("a.mkv", Content(10)));
        var extractor = new ArchiveExtractor(NullLogger<ArchiveExtractor>.Instance, new FullDisk());
        var ex = await Assert.ThrowsAsync<ArchiveException>(() => extractor.UnpackAsync(extractor.ListVideos(Files()), null, null, null, Ct));
        Assert.False(ex.BadRelease);
        Assert.Contains("not enough disk space", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Removes_what_a_killed_process_left()
    {
        var stale = Directory.CreateDirectory(At(ArchiveExtractor.FolderPrefix + "old"));
        await File.WriteAllBytesAsync(Path.Combine(stale.FullName, "half.mkv"), new byte[10], Ct);
        RarFixture.Write(At("a.rar"), ("a.mkv", Content(10)));
        using var unpacked = await UnpackAllAsync();
        Assert.DoesNotContain(stale.FullName, UnpackFolders());
    }
}
