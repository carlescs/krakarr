using Krakarr.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Data;

public static class LibraryQueries
{
    /// <summary>True when the library exists and holds titles of <paramref name="type"/>, so titles of that type may move into it.</summary>
    public static Task<bool> LibraryHoldsAsync(this KrakarrDbContext db, int libraryId, MediaType type, CancellationToken ct = default) =>
        db.Libraries.AnyAsync(l => l.Id == libraryId && l.MediaType == type, ct);
}
