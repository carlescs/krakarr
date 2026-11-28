using Krakarr.Downloads;

namespace Krakarr.Series;

/// <summary>Searches for other releases of the episodes of a failed download (see <see cref="FailedDownloads"/>).</summary>
public sealed class SeriesFailedDownloadSearch(SeriesService series) : IFailedDownloadSearch
{
    public async Task<string?> SearchAsync(FailedDownloadTarget target, CancellationToken ct = default)
    {
        if (target.SeriesId is not { } seriesId) return null;
        try
        {
            return await series.AutoSearchAsync(seriesId, null, target.EpisodeIds, ct);
        }
        catch (KeyNotFoundException)
        {
            return "The series is no longer in the library";
        }
    }
}
