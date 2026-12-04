using Krakarr.Core.Domain;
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
}
