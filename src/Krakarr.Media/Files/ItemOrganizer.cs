using Krakarr.Core.Domain;
using Krakarr.Core.Http;

namespace Krakarr.Media.Files;

/// <summary>Moves the folder and videos of a library item to their configured names, together with their subtitles.</summary>
public static class ItemOrganizer
{
    /// <summary>
    /// The folder an item should live in, when it differs from <paramref name="currentPath"/> and that sits directly in one
    /// of <paramref name="roots"/>. Null when it already matches or cannot be renamed.
    /// </summary>
    public static string? FolderTarget(IReadOnlyCollection<string> roots, string currentPath, Func<string> buildFolderName)
    {
        var current = MediaFolder.Normalize(currentPath);
        var root = roots.FirstOrDefault(r => MediaFolder.IsDirectChild(r, current));
        if (root is null) return null;
        try
        {
            var target = LibraryPaths.ResolveItemFolder(roots, root, null, buildFolderName);
            return string.Equals(target, current, StringComparison.Ordinal) ? null : target;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Moves an item's folder (if it exists on disk) and updates the paths of its <paramref name="subtitles"/>.
    /// Returns why it could not be moved, or null when it was.
    /// </summary>
    public static string? MoveFolder(string currentPath, string target, IEnumerable<SubtitleFile> subtitles)
    {
        var current = MediaFolder.Normalize(currentPath);
        var caseOnly = string.Equals(current, target, StringComparison.OrdinalIgnoreCase);
        if (!caseOnly && (Directory.Exists(target) || File.Exists(target))) return $"folder {target} already exists";

        try
        {
            if (Directory.Exists(current)) Directory.Move(current, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"folder: {PublicError.Describe(ex)}";
        }

        var prefix = current + Path.DirectorySeparatorChar;
        foreach (var sub in subtitles.Where(s => s.Path.StartsWith(prefix, StringComparison.Ordinal)))
        {
            sub.Path = Path.Combine(target, sub.Path[prefix.Length..]);
        }

        return null;
    }

    /// <summary>Moves a video and renames its subtitle files ("Old.en.srt" → "New.en.srt") alongside it.</summary>
    /// <exception cref="IOException">The video could not be moved.</exception>
    /// <exception cref="UnauthorizedAccessException">The video could not be moved.</exception>
    public static void MoveVideo(string source, string destination, IReadOnlyCollection<SubtitleFile> subtitles)
    {
        var sidecars = SidecarFiles.SubtitlesFor(source);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Move(source, destination);

        var oldBase = Path.GetFileNameWithoutExtension(source);
        var newBase = Path.GetFileNameWithoutExtension(destination);
        var newDir = Path.GetDirectoryName(destination)!;
        foreach (var sidecar in sidecars)
        {
            var target = Path.Combine(newDir, newBase + Path.GetFileName(sidecar)[oldBase.Length..]);
            if (File.Exists(target) && !string.Equals(target, sidecar, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                File.Move(sidecar, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var row in subtitles.Where(s => string.Equals(s.Path, sidecar, StringComparison.Ordinal))) row.Path = target;
        }
    }
}
