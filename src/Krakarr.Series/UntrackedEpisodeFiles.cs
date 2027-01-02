using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Http;
using Krakarr.Core.MediaServers;
using Krakarr.Data;
using Krakarr.Media.Files;
using Krakarr.Media.Parsing;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Series;

/// <summary>
/// A video file inside a series folder that no <see cref="EpisodeFile"/> points at: a leftover of an upgrade, a second copy
/// of an episode (rescans link only the best one) or a file whose episode is unknown.
/// </summary>
/// <param name="Episodes">Episodes its name maps to (<see cref="LibraryImport.SeriesLibraryImport.MatchEpisodes"/>), or null.</param>
/// <param name="Problem">Why it maps to no episode, when <paramref name="Episodes"/> is null.</param>
public sealed record UntrackedEpisodeFile(
    string Path, string RelativePath, long Size, DateTimeOffset Modified, Quality Quality, IReadOnlyList<Episode>? Episodes, string? Problem);

/// <summary>Outcome of <see cref="UntrackedEpisodeFiles.DeleteAsync"/>.</summary>
/// <param name="NotFound">Paths that name no untracked video file of the series (tracked, outside its folder, gone…).</param>
/// <param name="Errors">Files that could not be deleted, with the reason.</param>
public sealed record UntrackedDeletion(int Deleted, IReadOnlyList<string> NotFound, IReadOnlyList<string> Errors);

public static class UntrackedEpisodeFiles
{
    /// <summary>
    /// Video files in <paramref name="series"/>' folder (episodes loaded) that are not in the library, largest first.
    /// Walks the folder on disk, so call it for one series at a time.
    /// </summary>
    public static async Task<IReadOnlyList<UntrackedEpisodeFile>> ListAsync(KrakarrDbContext db, Core.Domain.Series series, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(series.Path) || !Directory.Exists(series.Path)) return [];
        var tracked = await db.EpisodeFiles.AsNoTracking().Where(f => f.SeriesId == series.Id).Select(f => f.RelativePath).ToListAsync(ct);
        // Files added in this context but not saved yet (an import in progress) count as tracked too.
        tracked.AddRange(db.ChangeTracker.Entries<EpisodeFile>().Where(e => e.Entity.SeriesId == series.Id).Select(e => e.Entity.RelativePath));
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var known = tracked.Select(r => MediaFolder.Normalize(System.IO.Path.Combine(series.Path, r))).ToHashSet(comparison);

        var result = new List<UntrackedEpisodeFile>();
        foreach (var (path, length) in MediaFolder.VideoFiles(series.Path))
        {
            if (known.Contains(MediaFolder.Normalize(path))) continue;
            var (episodes, problem) = LibraryImport.SeriesLibraryImport.MatchEpisodes(series, path);
            DateTimeOffset modified;
            try
            {
                modified = File.GetLastWriteTimeUtc(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                modified = DateTimeOffset.MinValue;
            }

            result.Add(new UntrackedEpisodeFile(path, System.IO.Path.GetRelativePath(series.Path, path), length, modified,
                ReleaseParser.Parse(System.IO.Path.GetFileName(path)).Quality, episodes, problem));
        }

        return result;
    }

    /// <summary>
    /// Deletes untracked files of <paramref name="series"/> (episodes loaded) by their paths relative to its folder, with their
    /// subtitle sidecars, and records each in the history. Only files <see cref="ListAsync"/> shows are deleted: never one the
    /// library tracks, nor anything outside the folder or not a video.
    /// </summary>
    public static async Task<UntrackedDeletion> DeleteAsync(KrakarrDbContext db, IEventHub eventHub, IMediaServerNotifier mediaServers, RecycleBin bin,
        Core.Domain.Series series, IReadOnlyCollection<string> relativePaths, CancellationToken ct)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        static string NormalizeKey(string path) => OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path;
        var untracked = (await ListAsync(db, series, ct)).ToDictionary(f => f.RelativePath, comparer);
        var notFound = new List<string>();
        var errors = new List<string>();
        var history = new List<HistoryEntry>();
        foreach (var relative in relativePaths.DistinctBy(NormalizeKey, comparer))
        {
            if (!untracked.TryGetValue(NormalizeKey(relative), out var file))
            {
                notFound.Add(relative);
                continue;
            }

            try
            {
                LibraryFiles.DeleteVideo(series.Path, file.RelativePath, bin);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                errors.Add($"{relative}: {PublicError.Describe(ex)}");
                continue;
            }

            mediaServers.PathChanged(System.IO.Path.GetDirectoryName(file.Path) ?? series.Path);
            var entry = new HistoryEntry
            {
                EventType = HistoryEventType.FileDeleted,
                SourceTitle = file.RelativePath,
                SeriesId = series.Id,
                QualityId = file.Quality.Id,
                Message = "Deleted manually (file not in the library)",
            };
            db.History.Add(entry);
            history.Add(entry);
        }

        if (history.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            foreach (var entry in history) await eventHub.PublishAsync(EventNames.HistoryAdded, entry, ct);
            await eventHub.PublishAsync(EventNames.SeriesUpdated, new { series.Id }, ct);
        }

        return new UntrackedDeletion(history.Count, notFound, errors);
    }
}
