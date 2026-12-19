using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Media.Files;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Transcoding;

/// <summary>A movie or episode file as the scanner reads it: slim, no tracking.</summary>
public sealed record LibraryFileRow(
    bool IsMovie,
    int FileId,
    int ItemId,
    string ItemPath,
    string RelativePath,
    long Size,
    string? MediaInfo,
    int LibraryId,
    int QualityProfileId,
    DateTimeOffset DateAdded,
    bool Excluded,
    string Title,
    int Year,
    int SeasonNumber)
{
    public string FullPath => Path.Combine(ItemPath, RelativePath);
}

/// <summary>Which files a scan looks at; nothing set = the whole library.</summary>
public sealed record TranscodeScope(
    int? MovieId = null,
    int? SeriesId = null,
    int? SeasonNumber = null,
    int? MovieFileId = null,
    int? EpisodeFileId = null,
    DateTimeOffset? AddedSince = null)
{
    public bool Movies => SeriesId is null && EpisodeFileId is null;
    public bool Episodes => MovieId is null && MovieFileId is null;
}

/// <summary>Reads library files page by page for the scanner and the runner.</summary>
public sealed class TranscodeLibrary(KrakarrDbContext db)
{
    public const int PageSize = 500;

    public Task<List<LibraryFileRow>> MoviePageAsync(TranscodeScope scope, int afterId, CancellationToken ct)
    {
        var query = db.MovieFiles.AsNoTracking().Where(f => f.Id > afterId);
        if (scope.MovieFileId is { } fileId) query = query.Where(f => f.Id == fileId);
        if (scope.MovieId is { } movieId) query = query.Where(f => f.MovieId == movieId);
        if (scope.AddedSince is { } since) query = query.Where(f => f.DateAdded >= since);
        return query.OrderBy(f => f.Id).Take(PageSize)
            .Join(db.Movies.AsNoTracking(), f => f.MovieId, m => m.Id, (f, m) => new LibraryFileRow(
                true, f.Id, m.Id, m.Path, f.RelativePath, f.Size, f.MediaInfo, m.LibraryId, m.QualityProfileId, f.DateAdded,
                m.SkipTranscode, m.Title, m.Year, 0))
            .ToListAsync(ct);
    }

    public Task<List<LibraryFileRow>> EpisodePageAsync(TranscodeScope scope, int afterId, CancellationToken ct)
    {
        var query = db.EpisodeFiles.AsNoTracking().Where(f => f.Id > afterId);
        if (scope.EpisodeFileId is { } fileId) query = query.Where(f => f.Id == fileId);
        if (scope.SeriesId is { } seriesId) query = query.Where(f => f.SeriesId == seriesId);
        if (scope.SeasonNumber is { } season) query = query.Where(f => f.SeasonNumber == season);
        if (scope.AddedSince is { } since) query = query.Where(f => f.DateAdded >= since);
        return query.OrderBy(f => f.Id).Take(PageSize)
            .Join(db.Series.AsNoTracking(), f => f.SeriesId, s => s.Id, (f, s) => new LibraryFileRow(
                false, f.Id, s.Id, s.Path, f.RelativePath, f.Size, f.MediaInfo, s.LibraryId, s.QualityProfileId, f.DateAdded,
                s.SkipTranscode, s.Title, s.Year, f.SeasonNumber))
            .ToListAsync(ct);
    }

    public async Task<LibraryFileRow?> FileAsync(TranscodeJob job, CancellationToken ct)
    {
        if (job.MovieFileId is { } movieFile)
            return (await MoviePageAsync(new TranscodeScope(MovieFileId: movieFile), 0, ct)).FirstOrDefault();
        if (job.EpisodeFileId is { } episodeFile)
            return (await EpisodePageAsync(new TranscodeScope(EpisodeFileId: episodeFile), 0, ct)).FirstOrDefault();
        return null;
    }

    /// <summary>Skip marks and active jobs of the files in a page.</summary>
    public async Task<(Dictionary<int, long> Skipped, HashSet<int> Active)> MarksAsync(bool movies, IReadOnlyCollection<int> fileIds, CancellationToken ct)
    {
        var jobs = movies
            ? db.TranscodeJobs.AsNoTracking().Where(j => j.MovieFileId != null && fileIds.Contains(j.MovieFileId.Value))
                .Select(j => new { FileId = j.MovieFileId!.Value, j.Status, j.SourceSize, j.Trigger })
            : db.TranscodeJobs.AsNoTracking().Where(j => j.EpisodeFileId != null && fileIds.Contains(j.EpisodeFileId.Value))
                .Select(j => new { FileId = j.EpisodeFileId!.Value, j.Status, j.SourceSize, j.Trigger });
        var rows = await jobs.Where(j => j.Status == TranscodeJobStatus.Skipped || j.Status == TranscodeJobStatus.Queued || j.Status == TranscodeJobStatus.Running)
            .ToListAsync(ct);
        var skipped = new Dictionary<int, long>();
        // A run with its own options that didn't save enough says nothing about what the rules would save.
        foreach (var r in rows.Where(r => r.Status == TranscodeJobStatus.Skipped && r.Trigger != TranscodeTrigger.Custom)) skipped[r.FileId] = r.SourceSize;
        return (skipped, rows.Where(r => r.Status != TranscodeJobStatus.Skipped).Select(r => r.FileId).ToHashSet());
    }

    public static TranscodeCandidate Candidate(LibraryFileRow row, long? skippedAtSize = null, bool active = false) => new(
        row.FullPath, row.ItemPath, row.Size, MediaInfoSummary.Parse(row.MediaInfo), row.LibraryId, row.QualityProfileId, row.DateAdded,
        row.Excluded, skippedAtSize, active);

    /// <summary>
    /// For the minimum age of rules that aren't queued by hand: counts a file from when it was written when that is
    /// earlier than when it was added. Files of a library imported in place are added on the import day, though they may
    /// have been on disk for years; a fresh download is written when it arrives. Reads the file only when the age could
    /// decide (an enabled rule has a minimum age the file hasn't reached yet).
    /// </summary>
    public static TranscodeCandidate WithFileAge(TranscodeCandidate file, IReadOnlyList<TranscodeRule> rules, DateTimeOffset now)
    {
        var minAgeDays = rules.Where(r => r.Enabled).Select(r => r.Conditions.MinAgeDays).DefaultIfEmpty(0).Max();
        if (minAgeDays <= 0 || now - file.DateAdded >= TimeSpan.FromDays(minAgeDays)) return file;
        try
        {
            var info = new FileInfo(file.FullPath);
            if (!info.Exists) return file;
            var written = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
            return written < file.DateAdded ? file with { DateAdded = written } : file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return file;
        }
    }

    /// <summary>"Dune (2021)" or "Severance S01E03".</summary>
    public async Task<string> TitleAsync(LibraryFileRow row, CancellationToken ct)
    {
        if (row.IsMovie) return row.Year > 0 ? $"{row.Title} ({row.Year})" : row.Title;
        var episode = await db.Episodes.AsNoTracking().Where(e => e.EpisodeFileId == row.FileId)
            .OrderBy(e => e.SeasonNumber).ThenBy(e => e.EpisodeNumber)
            .Select(e => new { e.SeasonNumber, e.EpisodeNumber }).FirstOrDefaultAsync(ct);
        return episode is null ? $"{row.Title} S{row.SeasonNumber:00}" : $"{row.Title} S{episode.SeasonNumber:00}E{episode.EpisodeNumber:00}";
    }
}
