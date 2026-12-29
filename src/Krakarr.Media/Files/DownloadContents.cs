using System.Text.RegularExpressions;
using Krakarr.Media.Parsing;

namespace Krakarr.Media.Files;

/// <summary>Locates the video files of a completed download.</summary>
public static partial class DownloadContents
{
    /// <summary>
    /// Returns the existing, non-sample video files of a download, largest first. Uses the file list reported by the
    /// download client and falls back to scanning <c>{savePath}/{name}</c> when the client knows nothing about it.
    /// </summary>
    public static IReadOnlyList<(string Path, long Length)> VideoFiles(
        IEnumerable<(string Path, long Length)> clientFiles, string savePath, string name) =>
        AllFiles(clientFiles, savePath, name)
            .Where(f => ReleaseParser.IsVideoFile(f.Path) && File.Exists(f.Path))
            .Where(f => !IsSample(f.Path))
            .OrderByDescending(f => f.Length)
            .ToList();

    /// <summary>
    /// Says what a download without usable video files holds instead, for the failure message: executables (a fake),
    /// a password-protected archive, archives only, or nothing usable at all.
    /// </summary>
    public static string NoVideoReason(IEnumerable<(string Path, long Length)> clientFiles, string savePath, string name)
    {
        var files = AllFiles(clientFiles, savePath, name).Where(f => File.Exists(f.Path)).ToList();
        var executables = files.Where(f => IsExecutable(f.Path)).Select(f => Path.GetFileName(f.Path)).ToList();
        if (executables.Count > 0)
        {
            return $"download contains executables instead of video ({string.Join(", ", executables.Take(3))}{(executables.Count > 3 ? ", …" : string.Empty)})";
        }

        var archives = files.Where(f => IsArchive(f.Path)).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
        if (archives.Count > 0)
        {
            // Every volume of a RAR set carries file headers, so any .rar (or the .zip) tells whether it is encrypted.
            var first = archives.FirstOrDefault(a => Path.GetExtension(a.Path).ToLowerInvariant() is ".rar" or ".zip");
            return first != default && ArchiveInspector.IsPasswordProtected(first.Path)
                ? $"download is a password-protected archive ({Path.GetFileName(first.Path)})"
                : "download contains only archives, no video file";
        }

        return files.Any(f => ReleaseParser.IsVideoFile(f.Path)) ? "download contains only sample videos" : "no video file found in download";
    }

    /// <summary>Files of a download: the client's list, or a scan of <c>{savePath}/{name}</c> when the client knows nothing.</summary>
    public static List<(string Path, long Length)> AllFiles(IEnumerable<(string Path, long Length)> clientFiles, string savePath, string name)
    {
        var files = clientFiles.ToList();
        if (files.Count == 0 && !string.IsNullOrEmpty(savePath))
        {
            var root = Path.Combine(savePath, name);
            if (File.Exists(root))
            {
                files = [(root, new FileInfo(root).Length)];
            }
            else if (Directory.Exists(root))
            {
                files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Select(f => (f, new FileInfo(f).Length)).ToList();
            }
        }

        return files;
    }

    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".lnk", ".scr", ".bat", ".cmd", ".com", ".msi", ".vbs", ".ps1", ".pif", ".jar", ".apk",
    };

    public static bool IsExecutable(string path) => ExecutableExtensions.Contains(Path.GetExtension(path));

    public static bool IsArchive(string path) => ArchiveRegex().IsMatch(Path.GetFileName(path));

    [GeneratedRegex(@"\.(rar|zip|7z|[rs]\d{2}|\d{3})$", RegexOptions.IgnoreCase)]
    private static partial Regex ArchiveRegex();

    public static bool IsSample(string path) =>
        SampleRegex().IsMatch(Path.GetFileNameWithoutExtension(path))
        || Path.GetDirectoryName(path)?.Split(Path.DirectorySeparatorChar, '/').Any(d => d.Equals("sample", StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>
    /// Whether <paramref name="path"/> is one part of a DVD title that goes on in others of <paramref name="files"/>
    /// ("VTS_01_1.VOB", "VTS_01_2.VOB"…): on its own it is not the whole movie. Part 0 is the title's menu.
    /// </summary>
    public static bool IsSplitDvdTitle(string path, IEnumerable<string> files)
    {
        var part = DvdPartRegex().Match(path);
        return part.Success && files.Any(f => DvdPartRegex().Match(f) is { Success: true } other
            && other.Groups["title"].Value.Equals(part.Groups["title"].Value, StringComparison.OrdinalIgnoreCase)
            && other.Groups["part"].Value != part.Groups["part"].Value);
    }

    [GeneratedRegex(@"^(?<title>(.*[/\\])?VTS_\d{2})_(?<part>[1-9])\.VOB$", RegexOptions.IgnoreCase)]
    private static partial Regex DvdPartRegex();

    [GeneratedRegex(@"(?<![a-z])sample(?![a-z])", RegexOptions.IgnoreCase)]
    private static partial Regex SampleRegex();
}
