using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.IO.Hashing;
using System.Text.RegularExpressions;
using Krakarr.Core.Health;
using Krakarr.Core.Jobs;
using Krakarr.Media.Parsing;
using Microsoft.Extensions.Logging;
using SharpCompress.Archives.Rar;

namespace Krakarr.Media.Files;

/// <summary>A video inside an archive.</summary>
/// <param name="Volumes">The archive's files in order: one, or every volume of a RAR set.</param>
/// <param name="Entry">Name of the video inside the archive, as the archive spells it.</param>
/// <param name="Size">Unpacked size in bytes.</param>
public sealed record ArchivedVideo(IReadOnlyList<string> Volumes, string Entry, long Size)
{
    /// <summary>The archive's first file, which names it.</summary>
    public string Archive => Volumes[0];
}

/// <summary>An archive that can't be unpacked.</summary>
public sealed class ArchiveException(string message, bool badRelease, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The release itself is to blame (password, corrupt), not this server (disk space): another release may work.</summary>
    public bool BadRelease { get; } = badRelease;
}

/// <summary>Videos unpacked to a temporary folder, which goes away when this is disposed. Nothing else is unpacked until then.</summary>
public sealed class UnpackedVideos : IDisposable
{
    private readonly Action _cleanUp;
    private bool _disposed;

    internal UnpackedVideos(IReadOnlyList<(string Path, ArchivedVideo Video)> files, Action cleanUp) => (Files, _cleanUp) = (files, cleanUp);

    /// <summary>Where each video was unpacked to.</summary>
    public IReadOnlyList<(string Path, ArchivedVideo Video)> Files { get; }

    /// <summary>The unpacked files as <see cref="DownloadContents.VideoFiles"/> lists them, largest first.</summary>
    public IReadOnlyList<(string Path, long Length)> VideoFiles => Files.Select(f => (f.Path, f.Video.Size)).OrderByDescending(f => f.Size).ToList();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cleanUp();
    }
}

/// <summary>
/// Unpacks the videos of RAR (also multi-volume, with new and old volume names) and ZIP archives. The archives stay as
/// they are, so their torrent keeps seeding. Entries are streamed to disk, one download at a time.
/// </summary>
public sealed partial class ArchiveExtractor(ILogger<ArchiveExtractor> logger, IStorageProbe? storage = null, BackgroundTasks? tasks = null)
{
    /// <summary>Folder the videos are unpacked to, next to the download. Hidden, so library scans skip it even below a root folder.</summary>
    public const string FolderPrefix = ".krakarr-unpack-";

    /// <summary>Largest RAR dictionary accepted: unpacking holds all of it in memory. WinRAR's default is 32 MB.</summary>
    public const long MaxDictionaryBytes = 256L * 1024 * 1024;

    private const int BufferSize = 1024 * 1024;

    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    /// <summary>
    /// The videos (samples aside) inside the archives among <paramref name="files"/>, largest first. Reads only the
    /// archives' headers. An archive that can't be read is skipped as long as another one holds a video.
    /// </summary>
    /// <exception cref="ArchiveException">No video was found, and an archive is password-protected or can't be read.</exception>
    public IReadOnlyList<ArchivedVideo> ListVideos(IEnumerable<string> files)
    {
        var videos = new List<ArchivedVideo>();
        ArchiveException? problem = null;
        foreach (var volumes in ArchiveSets(files))
        {
            try
            {
                videos.AddRange(Guard(volumes[0], () => ReadVideos(volumes)));
            }
            catch (ArchiveException ex)
            {
                logger.LogInformation("Skipping {Archive}: {Message}", volumes[0], ex.Message);
                problem ??= ex;
            }
        }

        if (videos.Count == 0 && problem is not null) throw problem;
        return videos.OrderByDescending(v => v.Size).ToList();
    }

    /// <summary>
    /// The videos of a completed download that holds archives instead of videos, unpacked next to it; null when its archives
    /// (if any) hold none. <paramref name="select"/> picks which to unpack.
    /// </summary>
    /// <param name="files">The client's file list, as for <see cref="DownloadContents.VideoFiles"/>.</param>
    /// <exception cref="ArchiveException">The archives can't be unpacked.</exception>
    public async Task<UnpackedVideos?> UnpackDownloadAsync(IEnumerable<(string Path, long Length)> files, string savePath, string name,
        Func<IReadOnlyList<ArchivedVideo>, IEnumerable<ArchivedVideo>> select, CancellationToken ct)
    {
        var videos = ListVideos(DownloadContents.AllFiles(files, savePath, name).Select(f => f.Path).Where(File.Exists));
        if (videos.Count == 0) return null;

        var taskId = $"unpack.{Guid.NewGuid():N}";
        tasks?.Queue(taskId, "unpack", $"Unpack {name}", "/downloads", cancellable: false);
        try
        {
            var unpacked = await UnpackAsync(select(videos).ToList(), Directory.Exists(savePath) ? savePath : null,
                () => tasks?.Stage(taskId, "Unpacking…"), percent => tasks?.Report(taskId, percent), ct);
            tasks?.Complete(taskId, success: true, "Unpacked");
            return unpacked;
        }
        catch (Exception ex)
        {
            tasks?.Complete(taskId, success: false, ex.Message, cancelled: ex is OperationCanceledException);
            throw;
        }
    }

    /// <summary>
    /// Unpacks <paramref name="videos"/> to a temporary folder in <paramref name="folder"/> (null = next to the first archive),
    /// once nothing else is being unpacked.
    /// </summary>
    /// <exception cref="ArchiveException">An archive can't be unpacked. Nothing is left behind.</exception>
    public async Task<UnpackedVideos> UnpackAsync(IReadOnlyList<ArchivedVideo> videos, string? folder, Action? started, Action<double>? progress, CancellationToken ct)
    {
        await _oneAtATime.WaitAsync(ct);
        folder ??= Path.GetDirectoryName(videos[0].Archive)!;
        var target = Path.Combine(folder, $"{FolderPrefix}{Guid.NewGuid():N}");
        void CleanUp()
        {
            try
            {
                DeleteFolder(target);
            }
            finally
            {
                _oneAtATime.Release();
            }
        }

        try
        {
            started?.Invoke();
            // Only one download is unpacked at a time, so any other such folder was left by a process that was killed.
            foreach (var stale in Directory.EnumerateDirectories(folder, FolderPrefix + "*").ToList()) DeleteFolder(stale);

            var total = videos.Sum(v => v.Size);
            if (storage?.GetSpace(folder) is { } space && space.FreeBytes < total)
            {
                throw new ArchiveException(string.Create(CultureInfo.InvariantCulture,
                    $"not enough disk space to unpack the archive: {Gigabytes(total)} needed, {Gigabytes(space.FreeBytes)} free in {folder}"), badRelease: false);
            }

            var files = await Task.Run(() => Extract(videos, target, total, progress, ct), ct);
            return new UnpackedVideos(files, CleanUp);
        }
        catch
        {
            CleanUp();
            throw;
        }
    }

    private List<(string Path, ArchivedVideo Video)> Extract(IReadOnlyList<ArchivedVideo> videos, string target, long total, Action<double>? progress, CancellationToken ct)
    {
        var files = new List<(string Path, ArchivedVideo Video)>();
        long done = 0;
        void Advance(int bytes)
        {
            done += bytes;
            progress?.Invoke(total == 0 ? 100 : 100.0 * done / total);
        }

        foreach (var archive in videos.GroupBy(v => v.Archive))
        {
            // Each video gets a folder of its own and only the last part of its name: no entry can lead out of the target.
            var wanted = archive.DistinctBy(v => v.Entry).ToDictionary(v => v.Entry, v =>
            {
                var path = Path.Combine(target, (files.Count + 1).ToString(CultureInfo.InvariantCulture), FileName(v.Entry));
                files.Add((path, v));
                return (Path: path, Video: v);
            });
            Guard(archive.Key, () =>
            {
                ReadEntries(archive.First().Volumes, wanted.ContainsKey, (entry, size, crc, content) =>
                {
                    if (!wanted.Remove(entry, out var file)) return; // a second entry of the same name
                    WriteEntry(content, file.Path, size, crc, Advance, ct);
                });
                return wanted.Count == 0 ? true : throw new InvalidDataException("entry not found");
            });
            logger.LogInformation("Unpacked {Count} video(s) of {Archive}", archive.Count(), archive.Key);
        }

        return files;
    }

    /// <summary>Streams one entry to disk, checking its size and checksum: SharpCompress doesn't report a wrong checksum.</summary>
    private static void WriteEntry(Stream content, string path, long size, uint? crc, Action<int> advance, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1);
        var hash = new Crc32();
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long written = 0;
            while (true)
            {
                var read = content.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                ct.ThrowIfCancellationRequested();
                written += read;
                if (written > size) throw new InvalidDataException("more data than announced");
                hash.Append(buffer.AsSpan(0, read));
                WriteToDisk(output, buffer, read);
                advance(read);
            }

            if (written != size) throw new InvalidDataException("less data than announced");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (crc is { } expected && hash.GetCurrentHashAsUInt32() != expected) throw new InvalidDataException("wrong checksum");
    }

    /// <summary>A full or failing disk isn't the archive's fault: keep it apart from what reading the archive throws.</summary>
    private static void WriteToDisk(FileStream output, byte[] buffer, int count)
    {
        try
        {
            output.Write(buffer, 0, count);
        }
        catch (IOException ex)
        {
            throw new ArchiveException($"could not write the unpacked file: {ex.Message}", badRelease: false, ex);
        }
    }

    private static List<ArchivedVideo> ReadVideos(IReadOnlyList<string> volumes)
    {
        var videos = new List<ArchivedVideo>();
        ReadEntries(volumes, entry => IsVideo(entry), (entry, size, _, _) => videos.Add(new ArchivedVideo(volumes, entry, size)), contents: false);
        return videos;
    }

    private static bool IsVideo(string entry) => ReleaseParser.IsVideoFile(entry) && !DownloadContents.IsSample(entry.Replace('\\', '/'));

    private delegate void EntryAction(string name, long size, uint? crc, Stream content);

    /// <summary>Calls <paramref name="action"/> for each file in the archive that <paramref name="wanted"/> accepts, in the archive's order.</summary>
    /// <param name="contents">False to only list: the content stream is empty.</param>
    private static void ReadEntries(IReadOnlyList<string> volumes, Func<string, bool> wanted, EntryAction action, bool contents = true)
    {
        if (Path.GetExtension(volumes[0]).Equals(".zip", StringComparison.OrdinalIgnoreCase)) ReadZip(volumes[0], wanted, action, contents);
        else ReadRar(volumes, wanted, action, contents);
    }

    private static void ReadZip(string path, Func<string, bool> wanted, EntryAction action, bool contents)
    {
        using var zip = ZipFile.OpenRead(path);
        foreach (var entry in zip.Entries.Where(e => e.Length > 0 && wanted(e.FullName)))
        {
            if (entry.IsEncrypted) throw PasswordProtected(path);
            using var content = contents ? entry.Open() : Stream.Null;
            action(entry.FullName, entry.Length, entry.Crc32, content);
        }
    }

    private static void ReadRar(IReadOnlyList<string> volumes, Func<string, bool> wanted, EntryAction action, bool contents)
    {
        if (ArchiveInspector.IsPasswordProtected(volumes[0])) throw PasswordProtected(volumes[0]);
        if (contents) CheckDictionary(volumes[0]);
        using var rar = RarArchive.Open(volumes.Select(v => new FileInfo(v)));
        if (contents && rar.IsSolid) ReadSolid(rar, wanted, action);
        else ReadSeparately(rar, volumes[0], wanted, action, contents);
    }

    /// <summary>Each file of a solid archive continues the one before: they can only be read in order.</summary>
    private static void ReadSolid(RarArchive rar, Func<string, bool> wanted, EntryAction action)
    {
        using var reader = rar.ExtractAllEntries();
        while (reader.MoveToNextEntry())
        {
            if (reader.Entry.IsDirectory || reader.Entry.Key is not { } key || !wanted(key)) continue;
            using var stream = reader.OpenEntryStream();
            action(key, reader.Entry.Size, Checksum(() => reader.Entry.Crc), stream);
        }
    }

    private static void ReadSeparately(RarArchive rar, string volume, Func<string, bool> wanted, EntryAction action, bool contents)
    {
        foreach (var entry in rar.Entries.Where(e => !e.IsDirectory && !e.IsRedir && e.Key is { } key && wanted(key)))
        {
            if (entry.IsEncrypted) throw PasswordProtected(volume);
            if (!entry.IsComplete) throw new InvalidDataException("volumes are missing");
            if (entry.Size <= 0) continue;
            using var content = contents ? entry.OpenEntryStream() : Stream.Null;
            action(entry.Key!, entry.Size, Checksum(() => entry.Crc), content);
        }
    }

    /// <summary>The CRC32 of a RAR entry, or null when the archive has none (it may use BLAKE2 instead, which the library fails on).</summary>
    private static uint? Checksum(Func<long> crc)
    {
        try
        {
            return unchecked((uint)crc());
        }
        catch (ArgumentNullException)
        {
            return null;
        }
    }

    private static void CheckDictionary(string volume)
    {
        var size = ArchiveInspector.Rar5DictionarySize(volume);
        if (size > MaxDictionaryBytes)
        {
            throw new ArchiveException($"unpacking {Path.GetFileName(volume)} would take {size / (1024 * 1024)} MB of memory (at most {MaxDictionaryBytes / (1024 * 1024)} MB is allowed)",
                badRelease: true);
        }
    }

    private static ArchiveException PasswordProtected(string archive, Exception? inner = null) =>
        new($"download is a password-protected archive ({Path.GetFileName(archive)})", badRelease: true, inner);

    /// <summary>Turns whatever reading a broken archive throws into an <see cref="ArchiveException"/>. Disk errors pass through.</summary>
    private static T Guard<T>(string archive, Func<T> read)
    {
        try
        {
            return read();
        }
        catch (SharpCompress.Common.CryptographicException ex)
        {
            throw PasswordProtected(archive, ex);
        }
        catch (Exception ex) when (ex is EndOfStreamException
            || ex is not (ArchiveException or OperationCanceledException or IOException or UnauthorizedAccessException or OutOfMemoryException))
        {
            throw new ArchiveException($"archive {Path.GetFileName(archive)} is corrupt or incomplete ({ex.Message})", badRelease: true, ex);
        }
    }

    /// <summary>
    /// Groups archive files into archives with their volumes in order: "x.part01.rar, x.part02.rar…", "x.rar, x.r00, x.r01…"
    /// (then x.s00), or one file. 7z and plain split files (.001) are not supported.
    /// </summary>
    internal static IReadOnlyList<IReadOnlyList<string>> ArchiveSets(IEnumerable<string> files) =>
        files.Select(f => (File: f, Volume: VolumeOf(f)))
            .Where(x => x.Volume is not null)
            .GroupBy(x => x.Volume!.Value.Set)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (IReadOnlyList<string>)g.OrderBy(x => x.Volume!.Value.Number).Select(x => x.File).ToList())
            .ToList();

    private static (string Set, int Number)? VolumeOf(string file)
    {
        var name = Path.GetFileName(file);
        var folder = Path.GetDirectoryName(file) ?? string.Empty;
        string Set(string baseName, string kind) => Path.Combine(folder, baseName.ToUpperInvariant()) + kind;
        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return (Set(name, "|zip"), 0);
        if (PartVolume().Match(name) is { Success: true } part)
        {
            return (Set(part.Groups["name"].Value, "|part"), int.Parse(part.Groups["n"].Value, CultureInfo.InvariantCulture));
        }

        if (name.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)) return (Set(name[..^4], "|rar"), -1);
        if (OldVolume().Match(name) is { Success: true } old)
        {
            var letter = char.ToLowerInvariant(old.Groups["letter"].Value[0]) - 'r';
            return (Set(old.Groups["name"].Value, "|rar"), letter * 100 + int.Parse(old.Groups["n"].Value, CultureInfo.InvariantCulture));
        }

        return null;
    }

    [GeneratedRegex(@"^(?<name>.+)\.part(?<n>[0-9]{1,6})\.rar$", RegexOptions.IgnoreCase)]
    private static partial Regex PartVolume();

    [GeneratedRegex(@"^(?<name>.+)\.(?<letter>[rs])(?<n>[0-9]{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex OldVolume();

    private static string FileName(string entry) => entry[(entry.LastIndexOfAny(['/', '\\']) + 1)..];

    private static string Gigabytes(long bytes) => (bytes / (1024.0 * 1024 * 1024)).ToString("0.#", CultureInfo.InvariantCulture) + " GB";

    private void DeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete {Folder}", folder);
        }
    }
}
