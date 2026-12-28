using System.Globalization;
using Krakarr.Core.Configuration;

namespace Krakarr.Media.Files;

/// <summary>
/// Where deleted and replaced library files go. With a folder configured they are moved to
/// <c>{bin}/{yyyy-MM-dd}/{Title (Year)}/…</c>; without one they are deleted right away.
/// </summary>
/// <remarks>
/// The day a file was deleted is kept in the folder name rather than in the file's timestamp: a library file is often
/// hardlinked to a download that is still seeding, and both share one timestamp. It also means that
/// <see cref="CleanUp"/> only ever deletes folders the bin made itself.
/// </remarks>
public sealed class RecycleBin(string? folder, TimeProvider? time = null)
{
    public const int MaxCleanupDays = 3650;
    private const string DayFormat = "yyyy-MM-dd";

    private readonly string? _folder = string.IsNullOrWhiteSpace(folder) ? null : folder;
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>No recycle bin: files are deleted right away.</summary>
    public static RecycleBin None { get; } = new(null);

    public static RecycleBin From(MediaManagementSettings settings) => new(settings.RecycleBinPath);

    /// <summary>
    /// Removes a video and its subtitle sidecars from <paramref name="itemFolder"/> (a movie or series folder). A video that is
    /// already gone is not an error, and a sidecar that can't be removed is left behind.
    /// </summary>
    /// <exception cref="IOException">The video could not be removed.</exception>
    /// <exception cref="UnauthorizedAccessException">The video could not be removed.</exception>
    public void RemoveVideo(string itemFolder, string video)
    {
        var sidecars = SidecarFiles.SubtitlesFor(video);
        if (_folder is null)
        {
            if (File.Exists(video)) File.Delete(video);
            foreach (var sidecar in sidecars) IgnoreIOErrors(() => File.Delete(sidecar));
            return;
        }

        var baseName = Path.GetFileNameWithoutExtension(video);
        string[] files = File.Exists(video) ? [video, .. sidecars] : [.. sidecars];
        if (files.Length == 0) return;

        // One number for all of them, so the subtitles still match their video.
        var target = TargetFolder(itemFolder, video);
        string Target(string file, string suffix) => Path.Combine(target, baseName + suffix + Path.GetFileName(file)[baseName.Length..]);
        var free = FreeSuffix(suffix => files.All(f => !Path.Exists(Target(f, suffix))));

        Directory.CreateDirectory(target);
        foreach (var file in files)
        {
            if (file == video) MoveFile(file, Target(file, free));
            else IgnoreIOErrors(() => MoveFile(file, Target(file, free)));
        }
    }

    /// <summary>Removes one file from <paramref name="itemFolder"/>, if it exists, and nothing that belongs to it.</summary>
    /// <exception cref="IOException">The file could not be removed.</exception>
    /// <exception cref="UnauthorizedAccessException">The file could not be removed.</exception>
    public void RemoveFile(string itemFolder, string file)
    {
        if (!File.Exists(file)) return;
        if (_folder is null)
        {
            File.Delete(file);
            return;
        }

        MoveFile(file, FreeTarget(itemFolder, file));
    }

    /// <summary>
    /// Puts a file that is about to be replaced in the bin while leaving it in place: a hardlink, or a copy when the bin is on
    /// another filesystem. The caller can then swap in the new file atomically. Returns the path in the bin, or null without one;
    /// delete it if the swap fails, as the original would otherwise count as hardlinked.
    /// </summary>
    /// <exception cref="IOException">The file could not be put in the bin.</exception>
    /// <exception cref="UnauthorizedAccessException">The file could not be put in the bin.</exception>
    public string? Preserve(string itemFolder, string file)
    {
        if (_folder is null) return null;
        var target = FreeTarget(itemFolder, file);
        if (FileTransfer.TryHardLink(file, target)) return target;
        try
        {
            File.Copy(file, target, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            IgnoreIOErrors(() => File.Delete(target)); // a copy that stopped half way
            throw;
        }

        return target;
    }

    /// <summary>Removes a movie or series folder with everything in it.</summary>
    /// <exception cref="IOException">The folder could not be removed (completely).</exception>
    /// <exception cref="UnauthorizedAccessException">The folder could not be removed (completely).</exception>
    public void RemoveFolder(string itemFolder)
    {
        // A link holds no files of its own: only the link goes, as with a plain delete.
        if (_folder is null || new DirectoryInfo(itemFolder).LinkTarget is not null)
        {
            Directory.Delete(itemFolder, recursive: true);
            return;
        }

        var target = DayFolder(itemFolder);
        target += FreeSuffix(suffix => !Path.Exists(target + suffix));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        try
        {
            Directory.Move(itemFolder, target);
        }
        catch (IOException) when (Directory.Exists(itemFolder))
        {
            // Folders can't be renamed to another filesystem: move the files one by one.
            MoveContents(new DirectoryInfo(itemFolder), target);
            Directory.Delete(itemFolder, recursive: true);
        }
    }

    /// <summary>
    /// Deletes what was put in <paramref name="folder"/> more than <paramref name="days"/> days before <paramref name="today"/>
    /// (UTC). Anything else in there is left alone. Returns the number of days deleted, and what could not be.
    /// </summary>
    public static (int Deleted, IReadOnlyList<Exception> Errors) CleanUp(string folder, int days, DateOnly today, CancellationToken ct = default)
    {
        var deleted = 0;
        var errors = new List<Exception>();
        if (days <= 0 || !Directory.Exists(folder)) return (deleted, errors);
        foreach (var path in Directory.GetDirectories(folder))
        {
            ct.ThrowIfCancellationRequested();
            if (!DateOnly.TryParseExact(Path.GetFileName(path), DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                || today.DayNumber - day.DayNumber <= days) continue;
            try
            {
                Directory.Delete(path, recursive: true);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add(ex);
            }
        }

        return (deleted, errors);
    }

    /// <summary>Today's folder for an item, e.g. <c>/data/recycle/2026-01-31/Movie (2000)</c>.</summary>
    private string DayFolder(string itemFolder) => Path.Combine(_folder!,
        _time.GetUtcNow().ToString(DayFormat, CultureInfo.InvariantCulture), Path.GetFileName(MediaFolder.Normalize(itemFolder)));

    /// <summary>Where a file of the item goes, keeping sub-folders such as "Season 01".</summary>
    private string TargetFolder(string itemFolder, string file)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(file))!;
        return MediaFolder.IsInside(itemFolder, dir)
            ? Path.Combine(DayFolder(itemFolder), Path.GetRelativePath(itemFolder, dir))
            : DayFolder(itemFolder);
    }

    /// <summary>An unused path for one file of the item, in a folder that exists.</summary>
    private string FreeTarget(string itemFolder, string file)
    {
        var target = TargetFolder(itemFolder, file);
        string Target(string suffix) => Path.Combine(target, Path.GetFileNameWithoutExtension(file) + suffix + Path.GetExtension(file));
        Directory.CreateDirectory(target);
        return Target(FreeSuffix(suffix => !Path.Exists(Target(suffix))));
    }

    /// <summary>"" when that name is free, else " (2)", " (3)"… so nothing in the bin is overwritten.</summary>
    private static string FreeSuffix(Func<string, bool> isFree)
    {
        var suffix = string.Empty;
        for (var n = 2; !isFree(suffix); n++) suffix = $" ({n})";
        return suffix;
    }

    private static void MoveContents(DirectoryInfo source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var entry in source.EnumerateFileSystemInfos())
        {
            if (entry.LinkTarget is not null) continue; // no data of its own; goes with the folder
            var destination = Path.Combine(target, entry.Name);
            if (entry is DirectoryInfo dir) MoveContents(dir, destination);
            else MoveFile(entry.FullName, destination);
        }
    }

    /// <summary>Renames the file, or copies and deletes it when the bin is on another filesystem.</summary>
    private static void MoveFile(string source, string destination)
    {
        try
        {
            File.Move(source, destination);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The copy may have stopped half way (disk full): the original is still there, so drop what was written.
            if (File.Exists(source)) IgnoreIOErrors(() => File.Delete(destination));
            throw;
        }
    }

    private static void IgnoreIOErrors(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a sidecar in use or already gone shouldn't stop the rest.
        }
    }
}
