using System.Runtime.CompilerServices;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Http;
using Krakarr.Core.MediaServers;
using Krakarr.Data;
using Krakarr.Media.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Krakarr.Series;

/// <summary>One episode file whose path differs from what the naming settings produce.</summary>
public sealed record OrganizeItem(int EpisodeFileId, string Existing, string New, string? Problem = null);

/// <summary>What organizing a series would change. <see cref="NewPath"/> is null when the series folder already matches (or cannot be renamed).</summary>
public sealed record OrganizePreview(string Path, string? NewPath, IReadOnlyList<OrganizeItem> Files);

public sealed record OrganizeRequest(bool RenameFolder);

/// <summary>
/// Renames and moves the files of a series so they follow the configured naming formats (episode file, season folder and,
/// optionally, the series folder). Subtitle files next to a video are renamed with it.
/// </summary>
public sealed class SeriesOrganizer(KrakarrDbContext db, ISettingsService settings, IEventHub eventHub, IMediaServerNotifier mediaServers, ILogger<SeriesOrganizer> logger)
    : LibraryOrganizer(db, eventHub, logger)
{
    /// <summary>Series planned per query when organizing several: few, as each may have hundreds of episodes.</summary>
    private const int BatchSize = 20;

    private readonly KrakarrDbContext _db = db;
    private readonly IEventHub _eventHub = eventHub;
    private readonly ILogger<SeriesOrganizer> _logger = logger;

    protected override string ItemLabel => "series";

    public async Task<OrganizePreview?> PreviewAsync(int seriesId, CancellationToken ct = default)
    {
        var series = await _db.Series.AsNoTracking().Include(s => s.Library).FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null) return null;
        var media = await settings.GetAsync<MediaManagementSettings>(ct);
        var files = await _db.EpisodeFiles.AsNoTracking().Where(f => f.SeriesId == seriesId).ToListAsync(ct);
        return new OrganizePreview(series.Path, FolderTarget(await RootsAsync(ct), series, media), Plan(series, files, await EpisodesByFileAsync([seriesId], ct), media));
    }

    protected override async IAsyncEnumerable<OrganizeBatch> PlanManyAsync(IReadOnlyList<int> ids, [EnumeratorCancellation] CancellationToken ct)
    {
        var media = await settings.GetAsync<MediaManagementSettings>(ct);
        var roots = await RootsAsync(ct);
        foreach (var batch in ids.Chunk(BatchSize))
        {
            var found = await _db.Series.AsNoTracking().Include(s => s.Library).Where(s => batch.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
            var files = (await _db.EpisodeFiles.AsNoTracking().Where(f => batch.Contains(f.SeriesId)).ToListAsync(ct)).ToLookup(f => f.SeriesId);
            var episodes = await EpisodesByFileAsync(batch, ct);
            var changes = new List<BulkOrganizeItem>();
            foreach (var id in batch)
            {
                if (!found.TryGetValue(id, out var series)) continue;
                var renames = Plan(series, files[id], episodes, media).Where(i => i.Problem is null).ToList();
                var folder = FolderTarget(roots, series, media);
                if (folder is null && renames.Count == 0) continue;
                changes.Add(new BulkOrganizeItem(id, series.Title, series.Year, series.Path, folder,
                    renames.Take(MaxPreviewFiles).Select(i => new BulkOrganizeFile(i.Existing, i.New)).ToList(), renames.Count));
            }

            yield return new OrganizeBatch(batch.Length, found.Count, changes);
        }
    }

    protected override async Task<OrganizeOutcome> ApplyAsync(int id, bool renameFolder)
    {
        var ct = CancellationToken.None;
        var series = await _db.Series.Include(s => s.Library).FirstOrDefaultAsync(s => s.Id == id, ct) ?? throw new KeyNotFoundException($"Series {id} not found");
        var media = await settings.GetAsync<MediaManagementSettings>(ct);
        var files = await _db.EpisodeFiles.Where(f => f.SeriesId == id).ToListAsync(ct);
        var fileIds = files.Select(f => f.Id).ToList();
        var subtitles = await _db.SubtitleFiles.Where(s => s.EpisodeFileId != null && fileIds.Contains(s.EpisodeFileId.Value)).ToListAsync(ct);
        var outcome = new OrganizeOutcome(series.Title);

        if (renameFolder && FolderTarget(await RootsAsync(ct), series, media) is { } target)
        {
            if (await MoveFolderAsync(series, target, subtitles, outcome) is { } problem) outcome.Problems.Add(problem);
            else outcome.Done.Add($"moved folder to {target}");
        }

        var plan = Plan(series, files, await EpisodesByFileAsync([id], ct), media);
        outcome.Problems.AddRange(plan.Where(p => p.Problem is not null).Select(p => $"{p.Existing}: {p.Problem}"));
        var touchedDirs = new HashSet<string>(StringComparer.Ordinal);
        var renamed = RenameAll(series, plan.Where(p => p.Problem is null).ToList(), files, subtitles, outcome, touchedDirs);
        await _db.SaveChangesAsync(ct);
        foreach (var dir in touchedDirs) LibraryFiles.DeleteEmptyFolders(series.Path, dir);
        if (renamed > 0)
        {
            mediaServers.PathChanged(series.Path);
            outcome.Done.Add($"renamed {renamed} file{(renamed == 1 ? "" : "s")}");
        }

        await _eventHub.PublishAsync(EventNames.SeriesUpdated, new { series.Id }, ct);
        return outcome;
    }

    /// <summary>
    /// Renames the planned files and returns how many were. Files can block each other (A → B while B → C), so the blocked
    /// ones are retried while progress is made.
    /// </summary>
    private int RenameAll(Core.Domain.Series series, List<OrganizeItem> pending, List<EpisodeFile> files, List<SubtitleFile> subtitles,
        OrganizeOutcome outcome, HashSet<string> touchedDirs)
    {
        var renamed = 0;
        while (pending.Count > 0)
        {
            var results = pending.ConvertAll(item => (Item: item, Result: Rename(series, item, files, subtitles, outcome, touchedDirs)));
            renamed += results.Count(r => r.Result == RenameOutcome.Renamed);
            var blocked = results.Where(r => r.Result == RenameOutcome.Blocked).Select(r => r.Item).ToList();
            if (blocked.Count == pending.Count)
            {
                outcome.Problems.AddRange(blocked.Select(b => $"{b.Existing}: {b.New} already exists"));
                break;
            }

            pending = blocked;
        }

        return renamed;
    }

    private enum RenameOutcome { Renamed, Blocked, Failed }

    /// <summary>Moves one file (and its subtitles) to its planned name; Blocked while another file still has that name.</summary>
    private RenameOutcome Rename(Core.Domain.Series series, OrganizeItem item, List<EpisodeFile> files, List<SubtitleFile> subtitles,
        OrganizeOutcome outcome, HashSet<string> touchedDirs)
    {
        var source = Path.Combine(series.Path, item.Existing);
        var destination = Path.Combine(series.Path, item.New);
        if (!File.Exists(source))
        {
            outcome.Problems.Add($"{item.Existing}: file not found");
            return RenameOutcome.Failed;
        }

        if (File.Exists(destination) && !string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
        {
            return RenameOutcome.Blocked;
        }

        try
        {
            ItemOrganizer.MoveVideo(source, destination, subtitles);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            outcome.Problems.Add($"{item.Existing}: {PublicError.Describe(ex)}");
            return RenameOutcome.Failed;
        }

        files.First(f => f.Id == item.EpisodeFileId).RelativePath = item.New;
        Record(outcome, series, FileMove(item.Existing, item.New));
        touchedDirs.Add(Path.GetDirectoryName(source)!);
        _logger.LogInformation("Organized {Source} to {Destination}", source, destination);
        return RenameOutcome.Renamed;
    }

    /// <summary>Episode files whose relative path differs from the configured naming. Pure; unit tested.</summary>
    public static List<OrganizeItem> Plan(Core.Domain.Series series, IEnumerable<EpisodeFile> files, ILookup<int, Episode> episodesByFile, MediaManagementSettings media)
    {
        var expected = files
            .OrderBy(f => f.SeasonNumber).ThenBy(f => f.RelativePath, StringComparer.Ordinal)
            .Select(f => (File: f, Path: ExpectedPath(series, f, episodesByFile[f.Id].ToList(), media)))
            .ToList();

        // Files already at their target keep it; the others claim theirs in order, so two files never get the same name.
        var claimed = expected.Where(x => x.Path is not null && string.Equals(x.Path, x.File.RelativePath, StringComparison.Ordinal))
            .Select(x => x.Path!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var items = new List<OrganizeItem>();
        foreach (var (file, path) in expected)
        {
            if (path is null)
                items.Add(new OrganizeItem(file.Id, file.RelativePath, file.RelativePath, "no episodes linked to this file"));
            else if (string.Equals(path, file.RelativePath, StringComparison.Ordinal))
                continue;
            else if (!claimed.Add(path))
                items.Add(new OrganizeItem(file.Id, file.RelativePath, path, "another file gets the same name"));
            else
                items.Add(new OrganizeItem(file.Id, file.RelativePath, path));
        }

        return items;
    }

    /// <summary>Relative path (season folder + file name) an episode file should have, or null without episodes.</summary>
    public static string? ExpectedPath(Core.Domain.Series series, EpisodeFile file, IReadOnlyList<Episode> episodes, MediaManagementSettings media)
    {
        if (episodes.Count == 0) return null;
        var extension = Path.GetExtension(file.RelativePath);
        var fileName = media.RenameFiles
            ? SeriesNaming.BuildEpisodeFileName(series, episodes, Qualities.FindById(file.QualityId), file.ReleaseGroup, media, extension,
                MediaInfoSummary.Parse(file.MediaInfo))
            : Path.GetFileName(file.RelativePath);
        return series.SeasonFolder ? Path.Combine(SeriesNaming.BuildSeasonFolder(file.SeasonNumber, media.SeasonFolderFormat), fileName) : fileName;
    }

    private async Task<ILookup<int, Episode>> EpisodesByFileAsync(int[] seriesIds, CancellationToken ct) =>
        (await _db.Episodes.AsNoTracking()
            .Where(e => seriesIds.Contains(e.SeriesId) && e.EpisodeFileId != null)
            .Select(e => new Episode { Id = e.Id, SeriesId = e.SeriesId, SeasonNumber = e.SeasonNumber, EpisodeNumber = e.EpisodeNumber, AbsoluteNumber = e.AbsoluteNumber, AirDate = e.AirDate, Title = e.Title, EpisodeFileId = e.EpisodeFileId })
            .ToListAsync(ct))
        .ToLookup(e => e.EpisodeFileId!.Value);

    /// <summary>The folder the series should live in, when it differs from its current one and sits directly in a series root folder.</summary>
    private static string? FolderTarget(List<string> roots, Core.Domain.Series series, MediaManagementSettings media) =>
        ItemOrganizer.FolderTarget(roots, series.Path, () => SeriesNaming.BuildSeriesFolder(series, media.SeriesFolderFormat));

    private Task<List<string>> RootsAsync(CancellationToken ct) =>
        _db.RootFolders.AsNoTracking().Where(r => r.MediaType == MediaType.Series).Select(r => r.Path).ToListAsync(ct);

    /// <summary>Moves the series folder and saves its new path. Returns why it could not, or null when it did.</summary>
    private async Task<string?> MoveFolderAsync(Core.Domain.Series series, string target, List<SubtitleFile> subtitles, OrganizeOutcome outcome)
    {
        // A series without files may not have its folder on disk yet, so the database has to be asked as well.
        if (await _db.Series.AnyAsync(s => s.Id != series.Id && s.Path == target, CancellationToken.None)) return $"another series already uses {target}";

        var oldFolder = series.Path;
        if (ItemOrganizer.MoveFolder(oldFolder, target, subtitles) is { } problem) return problem;

        series.Path = target;
        Record(outcome, series, FolderMove(oldFolder, target));
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Moved series folder {Source} to {Destination}", oldFolder, target);
        mediaServers.PathChanged(oldFolder);
        mediaServers.PathChanged(target);
        return null;
    }

    private void Record(OrganizeOutcome outcome, Core.Domain.Series series, HistoryEntry entry)
    {
        entry.SeriesId = series.Id;
        Record(outcome, entry);
    }
}
