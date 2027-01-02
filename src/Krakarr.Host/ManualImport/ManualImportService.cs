using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Files;
using Krakarr.Data;
using Krakarr.Downloads;
using Krakarr.Downloads.QBittorrent;
using Krakarr.Media;
using Krakarr.Media.Files;
using Krakarr.Media.Parsing;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Host.ManualImport;

/// <summary>Where the files come from: a completed download, or a folder inside the download or root folders. Exactly one is set.</summary>
public sealed record ManualImportOrigin(int? DownloadId, string? Path);

/// <summary>A video that can be imported, with what it seems to be.</summary>
/// <param name="Path">The video, or the archive holding it.</param>
/// <param name="ArchiveEntry">Its name inside the archive; null for a plain file.</param>
/// <param name="Name">Path to show, relative to the download or folder.</param>
/// <param name="SeasonNumber">Season its name says, matched to a title or not; null with <paramref name="EpisodeNumbers"/> = absolute numbers, or none when it says an air date.</param>
/// <param name="EpisodeNumbers">Episode numbers its name says, to preselect them in the series the user picks.</param>
/// <param name="Rejections">Why the automatic import would leave it out.</param>
public sealed record ManualImportItem(
    string Path, string? ArchiveEntry, string Name, long Size, int? MovieId, int? SeriesId, string? Title, int? Year,
    IReadOnlyList<ManualImportEpisode> Episodes, int? SeasonNumber, IReadOnlyList<int> EpisodeNumbers, int QualityId, IReadOnlyList<string> Languages, string? ReleaseGroup,
    IReadOnlyList<string> Rejections, IReadOnlyList<string> Warnings);

/// <param name="Name">The download's name or the folder.</param>
/// <param name="Truncated">There are more files than are listed.</param>
public sealed record ManualImportScan(string Name, IReadOnlyList<ManualImportItem> Files, bool Truncated);

/// <param name="Languages">Audio languages; null = as the file's name says.</param>
public sealed record ManualImportFile(
    string Path, string? ArchiveEntry, int? MovieId, int? SeriesId, IReadOnlyList<int>? EpisodeIds, int QualityId,
    IReadOnlyList<string>? Languages, string? ReleaseGroup);

/// <param name="Move">Move the files out of the folder instead of hardlinking or copying them. Files of a torrent are never moved.</param>
public sealed record ManualImportRequest(int? DownloadId, string? Path, bool Move, IReadOnlyList<ManualImportFile>? Files);

public sealed record ManualImportResult(int Imported, IReadOnlyList<string> Problems, bool Cancelled)
{
    public string Summary => BulkLimits.Summary($"Imported {Imported} file(s)", Problems);
}

/// <summary>Lists the videos of a download or folder and imports those the user picked, as what the user says they are.</summary>
public sealed class ManualImportService(
    KrakarrDbContext db,
    ITorrentEngine engine,
    SavePathGuard folders,
    KrakarrPaths paths,
    ArchiveExtractor archives,
    IEnumerable<IManualImporter> importers,
    ILogger<ManualImportService> logger)
{
    /// <summary>Most files listed or imported at once; the headers of each are read.</summary>
    public const int MaxFiles = 200;

    /// <summary>Most archive files looked at in a folder.</summary>
    private const int MaxArchiveFiles = 5_000;

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>The files to choose from.</summary>
    /// <param name="Folder">Folder the names are shown relative to.</param>
    /// <param name="Download">The download they belong to, if any.</param>
    private sealed record Source(string Name, string Folder, Download? Download, IReadOnlyList<string> Videos, IReadOnlyList<string> Archives, bool Truncated);

    /// <exception cref="KeyNotFoundException">There is no such download or folder.</exception>
    /// <exception cref="ArgumentException">The folder is not allowed.</exception>
    /// <exception cref="InvalidOperationException">The download can't be imported now.</exception>
    public async Task<ManualImportScan> ScanAsync(ManualImportOrigin origin, CancellationToken ct)
    {
        var source = await OpenAsync(origin, ct);
        var archived = ArchivedVideos(source, out var archiveProblem);
        var single = IsSingle(source, archived);
        var items = new List<ManualImportItem>();
        foreach (var video in source.Videos.Order(PathComparer))
        {
            ct.ThrowIfCancellationRequested();
            var info = MediaInfoSummary.From(await MediaInfoReader.ReadAsync(video, ct));
            items.Add(await DescribeAsync(source, video, null, new FileInfo(video).Length, info, single, ct));
        }

        foreach (var video in archived.OrderBy(v => v.Archive, PathComparer).ThenBy(v => v.Entry, StringComparer.OrdinalIgnoreCase))
        {
            items.Add(await DescribeAsync(source, video.Archive, video.Entry, video.Size, null, single, ct));
        }

        if (items.Count == 0 && archiveProblem is not null) throw new InvalidOperationException($"Nothing to import: {archiveProblem}");
        return new ManualImportScan(source.Name, items.Take(MaxFiles).ToList(), source.Truncated || items.Count > MaxFiles);
    }

    /// <summary>Refuses a request that can't be carried out, before it is queued.</summary>
    /// <inheritdoc cref="ScanAsync" path="/exception"/>
    public async Task CheckAsync(ManualImportRequest req, CancellationToken ct)
    {
        if (req.Files is null || req.Files.Count is 0 or > MaxFiles) throw new ArgumentException($"Select between 1 and {MaxFiles} files.");
        if (req.Files.Any(f => string.IsNullOrWhiteSpace(f.Path))) throw new ArgumentException("Each file needs a path.");
        if (req.Files.DistinctBy(f => (f.Path, f.ArchiveEntry)).Count() != req.Files.Count) throw new ArgumentException("A file is selected twice.");

        var targets = new HashSet<(MediaType, int)>();
        foreach (var file in req.Files)
        {
            var name = Name(file);
            var (importer, choice) = Choice(file);
            if (await importer.CheckAsync(choice, ct) is { } problem) throw new ArgumentException($"{name}: {problem}");
            var ids = importer.MediaType == MediaType.Movie ? [choice.TitleId] : choice.EpisodeIds;
            if (!ids.All(id => targets.Add((importer.MediaType, id)))) throw new ArgumentException($"{name}: another selected file is the same movie or episode");
        }

        var source = await OpenAsync(new ManualImportOrigin(req.DownloadId, req.Path), ct, listAll: false);
        await EnsureAllowedAsync(source, req, ct);
    }

    /// <summary>
    /// Imports the files one by one; one that fails doesn't stop the rest. Tripping <paramref name="ct"/> stops between two
    /// files (or while unpacking), and still returns what was done.
    /// </summary>
    public async Task<ManualImportResult> ImportAsync(ManualImportRequest req, Action<double>? progress, CancellationToken ct)
    {
        var source = await OpenAsync(new ManualImportOrigin(req.DownloadId, req.Path), ct, listAll: false);
        var files = req.Files!;
        await EnsureAllowedAsync(source, req, ct); // links may have changed since the request
        var plain = files.Where(f => f.ArchiveEntry is null).ToList();
        // A torrent still needs its files where they are: those are linked or copied even when the user asked to move.
        var ofTorrents = source.Download is null ? await TorrentFilesAsync(plain.Select(f => f.Path).ToList(), ct) : null;
        var run = new ImportRun(req, source, plain.Select(f => MediaFolder.Normalize(f.Path)).ToHashSet(PathComparer), ofTorrents,
            source.Download is not null && IsSingle(source, ArchivedVideos(source, out _)));
        void Report(double withinFile) => progress?.Invoke(100.0 * (run.Done + withinFile) / files.Count);

        try
        {
            foreach (var file in plain)
            {
                ct.ThrowIfCancellationRequested();
                await ImportOneAsync(run, file, file.Path, ModeOf(run, file.Path), ct);
                Report(0);
            }

            foreach (var archive in files.Where(f => f.ArchiveEntry is not null).GroupBy(f => f.Path, PathComparer))
            {
                ct.ThrowIfCancellationRequested();
                await ImportArchivedAsync(run, archive.Key, archive.ToList(), Report, ct);
                Report(0);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await FinishDownloadAsync(run);
            return new ManualImportResult(run.Imported.Count, run.Problems, Cancelled: true);
        }

        await FinishDownloadAsync(run);
        return new ManualImportResult(run.Imported.Count, run.Problems, Cancelled: false);
    }

    /// <param name="Reserved">The plain files still to be imported.</param>
    /// <param name="TorrentFiles">Those a torrent client uses; null when that couldn't be told.</param>
    private sealed record ImportRun(ManualImportRequest Request, Source Source, HashSet<string> Reserved, IReadOnlySet<string>? TorrentFiles, bool Single)
    {
        public List<ManualImportFile> Imported { get; } = [];
        public List<string> Problems { get; } = [];
        public int Done { get; set; }
    }

    private static TransferMode? ModeOf(ImportRun run, string path) =>
        run.Request.Move && run.Source.Download is null && run.TorrentFiles is { } used && !used.Contains(MediaFolder.Normalize(path)) ? TransferMode.Move : null;

    private async Task ImportArchivedAsync(ImportRun run, string archive, IReadOnlyList<ManualImportFile> files, Action<double> report, CancellationToken ct)
    {
        UnpackedVideos unpacked;
        try
        {
            var inside = archives.ListVideos(run.Source.Archives).Where(v => PathComparer.Equals(v.Archive, archive)).DistinctBy(v => v.Entry).ToDictionary(v => v.Entry);
            var wanted = files.Select(f => inside.GetValueOrDefault(f.ArchiveEntry!) ?? throw new ArchiveException($"{f.ArchiveEntry} is not in the archive", badRelease: false)).ToList();
            unpacked = await archives.UnpackAsync(wanted, Directory.Exists(run.Source.Folder) ? run.Source.Folder : null, null,
                percent => report(percent / 100 * files.Count), ct);
        }
        catch (Exception ex) when (ex is ArchiveException or IOException or UnauthorizedAccessException)
        {
            run.Problems.AddRange(files.Select(f => $"{Name(f)}: {ex.Message}"));
            run.Done += files.Count;
            return;
        }

        using (unpacked)
        {
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                await ImportOneAsync(run, file, unpacked.Files.First(f => f.Video.Entry == file.ArchiveEntry).Path, TransferMode.Move, ct);
            }
        }
    }

    /// <param name="path">The video on disk: the file itself, or its unpacked copy.</param>
    private async Task ImportOneAsync(ImportRun run, ManualImportFile file, string path, TransferMode? mode, CancellationToken ct)
    {
        run.Done++;
        db.ChangeTracker.Clear(); // keep only the current title tracked
        try
        {
            if (!File.Exists(path)) throw new InvalidOperationException("the file is gone");
            // The library may have taken it in since it was listed; importing it would move it away from its title.
            if (file.ArchiveEntry is null && (await InLibraryAsync([path], ct)).Count > 0) throw new InvalidOperationException("the file is already in the library");
            run.Reserved.Remove(MediaFolder.Normalize(path));
            var (importer, choice) = Choice(file);
            // Not cancellable: a file that is in place must be recorded.
            await importer.ImportAsync(new ManualImportSource(path, ReleaseName(run.Source, file.Path, file.ArchiveEntry, run.Single), run.Source.Download?.IndexerName, mode, run.Reserved),
                choice, CancellationToken.None);
            run.Imported.Add(file);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Manual import of {File} failed", path);
            run.Problems.Add($"{Name(file)}: {ex.Message}");
            if (file.ArchiveEntry is null) run.Reserved.Add(MediaFolder.Normalize(path)); // the next files must not clean it up either
        }
    }

    /// <summary>Links the download to what was imported from it, which also settles its import issue.</summary>
    private async Task FinishDownloadAsync(ImportRun run)
    {
        if (run.Source.Download is not { Id: var id } || run.Imported.Count == 0) return;
        db.ChangeTracker.Clear();
        if (await db.Downloads.FirstOrDefaultAsync(d => d.Id == id) is not { } download) return;
        var first = run.Imported[0];
        download.MediaType = first.MovieId is not null ? MediaType.Movie : MediaType.Series;
        download.MovieId = first.MovieId;
        download.SeriesId = first.SeriesId;
        download.EpisodeIds = first.SeriesId is null ? []
            : run.Imported.Where(f => f.SeriesId == first.SeriesId).SelectMany(f => f.EpisodeIds ?? []).Distinct().ToList();
        download.QualityId = first.QualityId;
        download.Imported = true;
        download.ImportedAt = DateTimeOffset.UtcNow;
        download.ImportMessage = null;
        await db.SaveChangesAsync();
        engine.MarkImported(download.InfoHash);
    }

    private (IManualImporter Importer, ManualImportChoice Choice) Choice(ManualImportFile file)
    {
        var (type, id) = file switch
        {
            { MovieId: { } movie, SeriesId: null } => (MediaType.Movie, movie),
            { MovieId: null, SeriesId: { } series } => (MediaType.Series, series),
            _ => throw new ArgumentException($"{Name(file)}: choose a movie or a series"),
        };
        var quality = Qualities.FindById(file.QualityId);
        if (quality.Id != file.QualityId) throw new ArgumentException($"{Name(file)}: unknown quality");
        if (file.Languages?.FirstOrDefault(l => !MediaLanguages.IsKnown(l)) is { } unknown) throw new ArgumentException($"{Name(file)}: unknown language {unknown}");
        var languages = file.Languages is { Count: > 0 } ? MediaLanguages.Clean(file.Languages) : null;
        var group = string.IsNullOrWhiteSpace(file.ReleaseGroup) ? null : file.ReleaseGroup.Trim();
        return (importers.First(i => i.MediaType == type), new ManualImportChoice(id, file.EpisodeIds?.Distinct().ToList() ?? [], quality, group, languages));
    }

    private static string Name(ManualImportFile file) => FileName(file.ArchiveEntry ?? file.Path);

    private static string FileName(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    /// <param name="listAll">False to only open the source: the videos of a folder are not listed (the request names them).</param>
    private async Task<Source> OpenAsync(ManualImportOrigin origin, CancellationToken ct, bool listAll = true)
    {
        if ((origin.DownloadId is null) == string.IsNullOrWhiteSpace(origin.Path)) throw new ArgumentException("Choose a download or a folder.");
        return origin.DownloadId is { } id ? await OpenDownloadAsync(id, ct) : await OpenFolderAsync(origin.Path!.Trim(), listAll, ct);
    }

    private async Task<Source> OpenDownloadAsync(int id, CancellationToken ct)
    {
        var download = await db.Downloads.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct) ?? throw new KeyNotFoundException("The download no longer exists");
        if (download.CompletedAt is null) throw new InvalidOperationException("The download hasn't finished yet");
        if (!download.Imported && download.ImportMessage is null && (download.MovieId is not null || download.SeriesId is not null))
        {
            throw new InvalidOperationException("The download is about to be imported automatically. Try again in a minute.");
        }

        var files = DownloadContents.AllFiles(await engine.GetFilesAsync(download.InfoHash, ct), download.SavePath, download.Name)
            .Select(f => f.Path).Where(File.Exists).ToList();
        var videos = files.Where(ReleaseParser.IsVideoFile).ToList();
        return new Source(download.Name, download.SavePath, download, videos.Take(MaxFiles).ToList(), files.Where(DownloadContents.IsArchive).ToList(), videos.Count > MaxFiles);
    }

    private async Task<Source> OpenFolderAsync(string path, bool listAll, CancellationToken ct)
    {
        // Checked before existence, so the answer doesn't tell what is in other folders.
        var allowed = await folders.AllowedFoldersAsync(ct);
        if (!IsAllowed(allowed, path)) throw new ArgumentException($"{path} is outside the download directory and the root folders");
        if (!Directory.Exists(path)) throw new KeyNotFoundException($"{path} doesn't exist");
        path = MediaFolder.Normalize(path);

        var (videos, packed) = (new List<string>(), new List<string>());
        // Root folders hold thousands of library files: skip those a batch at a time, until there are enough others.
        foreach (var batch in FolderVideos(path, allowed, listAll, packed, ct).Chunk(MaxFiles))
        {
            var known = await InLibraryAsync(batch, ct);
            videos.AddRange(batch.Where(f => !known.Contains(MediaFolder.Normalize(f))));
            if (videos.Count > MaxFiles) break;
        }

        return new Source(path, path, null, videos.Take(MaxFiles).ToList(), packed, videos.Count > MaxFiles);
    }

    /// <summary>The videos in a folder, listed as they are read. Archives on the way go to <paramref name="packed"/>.</summary>
    private IEnumerable<string> FolderVideos(string path, IReadOnlyList<string?> allowed, bool listVideos, List<string> packed, CancellationToken ct)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        foreach (var file in Directory.EnumerateFiles(path, "*", options))
        {
            ct.ThrowIfCancellationRequested();
            var archive = DownloadContents.IsArchive(file);
            var wanted = archive ? packed.Count < MaxArchiveFiles : listVideos && ReleaseParser.IsVideoFile(file);
            if (!wanted || !IsAllowed(allowed, file)) continue;
            if (archive) packed.Add(file);
            else yield return file;
        }
    }

    /// <summary>Whether there is one video (samples aside), which is then what the release's name says.</summary>
    private static bool IsSingle(Source source, IReadOnlyCollection<ArchivedVideo> archived) =>
        source.Videos.Count(v => !DownloadContents.IsSample(v)) + archived.Count == 1;

    private bool IsAllowed(IReadOnlyList<string?> allowed, string path) => !paths.Protected.Contains(path) && PathGuard.IsInside(allowed, path);

    /// <summary>Every file must be one of the download's, or a video or archive inside the folder.</summary>
    private async Task EnsureAllowedAsync(Source source, ManualImportRequest req, CancellationToken ct)
    {
        var known = source.Archives.Concat(source.Videos).ToHashSet(PathComparer);
        var allowed = source.Download is null ? await folders.AllowedFoldersAsync(ct) : [];
        foreach (var file in req.Files!)
        {
            if (file.ArchiveEntry is null ? !ReleaseParser.IsVideoFile(file.Path) : !DownloadContents.IsArchive(file.Path))
            {
                throw new ArgumentException($"{Name(file)} is not a video");
            }

            // Archives are always listed; the videos of a folder are not, so they are checked by where they are.
            var ok = source.Download is not null || file.ArchiveEntry is not null
                ? known.Contains(file.Path)
                : PathGuard.IsInside([source.Folder], file.Path) && IsAllowed(allowed, file.Path);
            if (!ok) throw new ArgumentException($"{Name(file)} is not in {source.Name}");
        }

        if (source.Download is not null) return;
        var torrents = await TorrentFilesAsync(req.Files.Select(f => f.Path).ToList(), ct, unfinishedOnly: true);
        if (req.Files.FirstOrDefault(f => torrents?.Contains(MediaFolder.Normalize(f.Path)) == true) is { } unfinished)
        {
            throw new InvalidOperationException($"{Name(unfinished)} is still being downloaded");
        }
    }

    private List<ArchivedVideo> ArchivedVideos(Source source, out string? problem)
    {
        problem = null;
        try
        {
            return archives.ListVideos(source.Archives).Take(MaxFiles + 1).ToList();
        }
        catch (ArchiveException ex)
        {
            problem = ex.Message;
            return [];
        }
    }

    private async Task<ManualImportItem> DescribeAsync(Source source, string path, string? entry, long size, MediaInfoSummary? info, bool single, CancellationToken ct)
    {
        var fileName = FileName(entry ?? path);
        var file = ReleaseParser.Parse(fileName);
        var release = ReleaseParser.Parse(ReleaseName(source, path, entry, single));
        var described = file.IsEpisode || file.IsAbsolute || file.IsDaily ? file : release;
        var download = source.Download;
        var grabbed = download?.QualityId is > 0 and var id ? Qualities.FindById(id) : release.Quality;
        var quality = MediaInfoChecks.Correct(file.Quality != Qualities.Unknown ? file.Quality : grabbed, info);

        var (type, match) = await MatchAsync(described, fileName, quality, info, download, ct);
        List<string> rejections = [.. match?.Rejections ?? ["Not matched to a title in your library"]];
        if (DownloadContents.IsSample((entry ?? Path.GetRelativePath(source.Folder, path)).Replace('\\', '/'))) rejections.Add("Named like a sample");
        IReadOnlyList<string>[] languageSources = [file.Languages, release.Languages, info?.AudioLanguages ?? []];
        var languages = languageSources.FirstOrDefault(l => l.Count > 0) ?? [];
        var shown = Path.GetRelativePath(source.Folder, path) + (entry is null ? string.Empty : $" › {entry}");
        return new ManualImportItem(path, entry, shown, size,
            type == MediaType.Movie ? match?.Id : null, type == MediaType.Series ? match?.Id : null, match?.Title, match?.Year, match?.Episodes ?? [],
            described.SeasonNumber, described.IsAbsolute ? described.AbsoluteEpisodeNumbers : described.EpisodeNumbers, quality.Id,
            MediaLanguages.Clean(languages.Where(MediaLanguages.IsKnown)), file.ReleaseGroup ?? release.ReleaseGroup, rejections, match?.Warnings ?? []);
    }

    /// <summary>Asks the module of the download's title, else the series module (which only takes names of episodes) and then the movies.</summary>
    private async Task<(MediaType? Type, ManualImportMatch? Match)> MatchAsync(ParsedRelease described, string fileName, Quality quality, MediaInfoSummary? info,
        Download? download, CancellationToken ct)
    {
        (MediaType Type, int? Id)[] candidates = download switch
        {
            { MovieId: { } movie } => [(MediaType.Movie, movie)],
            { SeriesId: { } series } => [(MediaType.Series, series)],
            _ when described.IsEpisode || described.IsSeasonPack => [(MediaType.Series, null)],
            _ => [(MediaType.Series, null), (MediaType.Movie, null)],
        };
        foreach (var (type, id) in candidates)
        {
            var importer = importers.First(i => i.MediaType == type);
            if (await importer.MatchAsync(new ManualImportProbe(fileName, described, quality, info, id), ct) is { } match) return (type, match);
        }

        return (null, null);
    }

    /// <summary>
    /// Name of the release a file came in: the download's for its only file, else the file's own name, or its folder's when
    /// that says more (scene releases: "Movie.2020.1080p.WEB-GRP/grp-movie.mkv").
    /// </summary>
    private static string ReleaseName(Source source, string path, string? entry, bool single)
    {
        if (single && source.Download is { } download) return download.Name;
        var own = Path.GetFileNameWithoutExtension(FileName(entry ?? path));
        if (ReleaseParser.ParseQuality(own) != Qualities.Unknown || ReleaseParser.Parse(own) is { IsEpisode: true } or { IsDaily: true }) return own;
        var folder = Path.GetFileName(Path.GetDirectoryName(path));
        return !string.IsNullOrEmpty(folder) && ReleaseParser.ParseQuality(folder) != Qualities.Unknown ? folder : own;
    }

    /// <summary>Those of <paramref name="files"/> that are a movie's or episode's file (normalized paths).</summary>
    private async Task<HashSet<string>> InLibraryAsync(IReadOnlyCollection<string> files, CancellationToken ct)
    {
        var normalized = files.Select(MediaFolder.Normalize).ToHashSet(PathComparer);
        var titleFolders = normalized.SelectMany(Ancestors).Distinct(PathComparer).ToList();
        var movies = await db.Movies.AsNoTracking().Where(m => m.MovieFile != null && titleFolders.Contains(m.Path))
            .Select(m => new { m.Path, m.MovieFile!.RelativePath }).ToListAsync(ct);
        var known = movies.Select(m => MediaFolder.Normalize(Path.Combine(m.Path, m.RelativePath))).Where(normalized.Contains).ToHashSet(PathComparer);
        var series = await db.Series.AsNoTracking().Where(s => titleFolders.Contains(s.Path)).Select(s => new { s.Id, s.Path }).ToListAsync(ct);
        foreach (var s in series)
        {
            var relative = await db.EpisodeFiles.AsNoTracking().Where(f => f.SeriesId == s.Id).Select(f => f.RelativePath).ToListAsync(ct);
            known.UnionWith(relative.Select(r => MediaFolder.Normalize(Path.Combine(s.Path, r))).Where(normalized.Contains));
        }

        return known;
    }

    private static IEnumerable<string> Ancestors(string path)
    {
        for (var folder = Path.GetDirectoryName(path); !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder)) yield return folder;
    }

    /// <summary>Those of <paramref name="files"/> that a torrent client uses (normalized paths). Null when a client couldn't tell.</summary>
    private async Task<IReadOnlySet<string>?> TorrentFilesAsync(IReadOnlyCollection<string> files, CancellationToken ct, bool unfinishedOnly = false)
    {
        var wanted = files.Select(MediaFolder.Normalize).ToHashSet(PathComparer);
        var used = new HashSet<string>(PathComparer);
        bool MayUse(TorrentStatus t) => t.SavePath.Length == 0 || wanted.Any(f => PathGuard.IsBelow(t.SavePath, f));
        foreach (var torrent in engine.GetStatuses().Where(t => !(unfinishedOnly && t.CompletedAt is not null) && MayUse(t)))
        {
            try
            {
                var theirs = await engine.GetFilesAsync(torrent.InfoHash, ct);
                used.UnionWith(theirs.Select(f => MediaFolder.Normalize(f.Path)).Where(wanted.Contains));
            }
            catch (Exception ex) when (ex is QBittorrentException or HttpRequestException or InvalidOperationException or KeyNotFoundException)
            {
                logger.LogWarning(ex, "Could not list the files of {Torrent}", torrent.Name);
                if (!unfinishedOnly) return null;
            }
        }

        return used;
    }
}
