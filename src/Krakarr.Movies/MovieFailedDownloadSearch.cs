using Krakarr.Downloads;

namespace Krakarr.Movies;

/// <summary>Searches for another release of a movie whose download failed (see <see cref="FailedDownloads"/>).</summary>
public sealed class MovieFailedDownloadSearch(MovieService movies) : IFailedDownloadSearch
{
    public async Task<string?> SearchAsync(FailedDownloadTarget target, CancellationToken ct = default)
    {
        if (target.MovieId is not { } movieId) return null;
        try
        {
            return await movies.AutoSearchAsync(movieId, ct);
        }
        catch (KeyNotFoundException)
        {
            return "The movie is no longer in the library";
        }
    }
}
