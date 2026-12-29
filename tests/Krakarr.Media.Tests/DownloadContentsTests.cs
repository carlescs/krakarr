using Krakarr.Media.Files;

namespace Krakarr.Media.Tests;

public sealed class DownloadContentsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("krakarr-contents");

    public void Dispose() => _root.Delete(true);

    private static readonly byte[] Rar4Sig = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00];
    private static readonly byte[] Rar5Sig = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00];

    private static byte[] Rar4(ushort mainFlags, ushort fileFlags) =>
    [
        .. Rar4Sig,
        0, 0, 0x73, (byte)mainFlags, (byte)(mainFlags >> 8), 13, 0, 0, 0, 0, 0, 0, 0, // main header
        0, 0, 0x74, (byte)fileFlags, (byte)((fileFlags | 0x8000) >> 8), 32, 0, 10, 0, 0, 0, // file header (start)
    ];

    private static byte[] Rar5(bool encryptedFile, bool encryptedHeaders = false)
    {
        byte[] main = [0, 0, 0, 0, 3, 1, 0, 0]; // CRC, size 3: type 1 (main), flags 0, archive flags 0
        if (encryptedHeaders) return [.. Rar5Sig, 0, 0, 0, 0, 3, 4, 0, 0];
        // File header with an extra area holding one record: type 1 (encryption) or 7 (other).
        byte[] header = [2, 0x01, 3, 0, 0, 0, 0, 0, 1, (byte)'a', 2, encryptedFile ? (byte)1 : (byte)7, 0];
        return [.. Rar5Sig, .. main, 0, 0, 0, 0, (byte)header.Length, .. header];
    }

    [Fact]
    public void Detects_password_protected_archives()
    {
        Assert.True(ArchiveInspector.IsPasswordProtected(Rar4(0, 0x0004)));
        Assert.True(ArchiveInspector.IsPasswordProtected(Rar4(0x0080, 0))); // encrypted headers
        Assert.False(ArchiveInspector.IsPasswordProtected(Rar4(0, 0)));
        Assert.True(ArchiveInspector.IsPasswordProtected(Rar5(encryptedFile: true)));
        Assert.True(ArchiveInspector.IsPasswordProtected(Rar5(encryptedFile: false, encryptedHeaders: true)));
        Assert.False(ArchiveInspector.IsPasswordProtected(Rar5(encryptedFile: false)));
        Assert.True(ArchiveInspector.IsPasswordProtected([0x50, 0x4B, 0x03, 0x04, 20, 0, 0x01, 0]));
        Assert.False(ArchiveInspector.IsPasswordProtected([0x50, 0x4B, 0x03, 0x04, 20, 0, 0x00, 0]));
        Assert.False(ArchiveInspector.IsPasswordProtected("garbage"u8));
        Assert.False(ArchiveInspector.IsPasswordProtected([.. Rar5Sig, 0xFF])); // truncated
    }

    private (string Path, long Length) Write(string relative, byte[]? content = null)
    {
        var path = Path.Combine(_root.FullName, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content ?? new byte[16]);
        return (path, new FileInfo(path).Length);
    }

    [Fact]
    public void Finds_vob_files()
    {
        var video = Write("dvd/Movie.vob");
        Assert.Equal([video], DownloadContents.VideoFiles([video, Write("dvd/VIDEO_TS.IFO")], _root.FullName, "dvd"));
        Assert.Equal([Write("dvd2/VTS_01_1.VOB")], MediaFolder.VideoFiles(Path.Combine(_root.FullName, "dvd2")));
    }

    [Theory]
    [InlineData("a/VIDEO_TS/VTS_01_1.VOB", "a/VIDEO_TS/VTS_01_2.VOB", true)]
    [InlineData("vts_01_2.vob", "VTS_01_1.VOB", true)]
    [InlineData("a/VTS_01_1.VOB", "a/VTS_01_0.VOB", false)] // menu
    [InlineData("a/VTS_01_1.VOB", "a/VTS_02_1.VOB", false)] // another title
    [InlineData("a/VTS_01_1.VOB", "b/VTS_01_2.VOB", false)] // another disc
    [InlineData("a/Movie.vob", "a/VTS_01_2.VOB", false)]
    public void Tells_dvd_titles_split_over_several_files(string path, string other, bool split) =>
        Assert.Equal(split, DownloadContents.IsSplitDvdTitle(path, [path, other]));

    [Fact]
    public void Explains_what_a_download_without_video_holds()
    {
        Assert.Equal("download contains executables instead of video (Movie.2024.1080p.exe)",
            DownloadContents.NoVideoReason([Write("a/Movie.2024.1080p.exe"), Write("a/readme.txt")], _root.FullName, "a"));
        Assert.Equal("download is a password-protected archive (movie.part01.rar)",
            DownloadContents.NoVideoReason([Write("b/movie.part01.rar", Rar4(0, 0x0004)), Write("b/movie.part02.rar")], _root.FullName, "b"));
        Assert.Equal("download contains only archives, no video file",
            DownloadContents.NoVideoReason([Write("c/movie.rar", Rar4(0, 0)), Write("c/movie.r00")], _root.FullName, "c"));
        Assert.Equal("download contains only sample videos",
            DownloadContents.NoVideoReason([Write("d/movie.sample.mkv")], _root.FullName, "d"));
        Assert.Equal("no video file found in download", DownloadContents.NoVideoReason([], _root.FullName, "missing"));
        // Falls back to scanning the save path when the client lists nothing.
        Write("e/Movie.exe");
        Assert.StartsWith("download contains executables", DownloadContents.NoVideoReason([], _root.FullName, "e"));
    }
}
