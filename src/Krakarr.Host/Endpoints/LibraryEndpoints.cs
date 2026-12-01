using System.Text.RegularExpressions;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Host.Endpoints;

/// <summary>A library as the navigation and the add dialogs see it. Root folder paths are left out (plain users read this).</summary>
/// <param name="ItemCount">Movies or series in the library.</param>
/// <param name="RootFolderIds">Ids of the library's root folders (see <c>GET /rootfolders</c> for their paths).</param>
public sealed record LibraryDto(
    int Id, string Name, MediaType MediaType, string Icon, int SortOrder, bool Anime, int? DefaultQualityProfileId, MonitorMode DefaultMonitor,
    bool BuiltIn, int ItemCount, IReadOnlyList<int> RootFolderIds);

/// <param name="MediaType">Only read when creating a library; a library's type cannot change once it exists.</param>
public sealed record SaveLibraryRequest(
    string Name, MediaType MediaType, string Icon, bool Anime = false, int? DefaultQualityProfileId = null, MonitorMode DefaultMonitor = MonitorMode.All);

public sealed record ReorderLibrariesRequest(IReadOnlyList<int> Ids);

public static partial class LibraryEndpoints
{
    public static IEndpointRouteBuilder MapLibraryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/libraries").WithTags("Libraries");

        group.MapGet("/", async (KrakarrDbContext db, CancellationToken ct) => await ListAsync(db, ct));

        group.MapPost("/", async (SaveLibraryRequest req, KrakarrDbContext db, IEventHub events, CancellationToken ct) =>
        {
            if (await ValidateAsync(req, req.MediaType, null, db, ct) is { } problem) return problem;
            var library = new Library { Name = req.Name.Trim(), MediaType = req.MediaType };
            Apply(library, req);
            library.SortOrder = (await db.Libraries.MaxAsync(l => (int?)l.SortOrder, ct) ?? -1) + 1;
            db.Libraries.Add(library);
            await db.SaveChangesAsync(ct);
            await events.PublishAsync(EventNames.LibrariesUpdated, null, ct);
            return Results.Created($"/api/v1/libraries/{library.Id}", (await ListAsync(db, ct)).First(l => l.Id == library.Id));
        });

        group.MapPut("/{id:int}", async (int id, SaveLibraryRequest req, KrakarrDbContext db, IEventHub events, CancellationToken ct) =>
        {
            var library = await db.Libraries.FindAsync([id], ct);
            if (library is null) return Results.NotFound();
            if (await ValidateAsync(req, library.MediaType, id, db, ct) is { } problem) return problem;
            library.Name = req.Name.Trim();
            Apply(library, req);
            await db.SaveChangesAsync(ct);
            await events.PublishAsync(EventNames.LibrariesUpdated, null, ct);
            return Results.Ok((await ListAsync(db, ct)).First(l => l.Id == id));
        });

        // Navigation order: the ids in the order to show them (libraries left out keep their place after them).
        group.MapPut("/order", async (ReorderLibrariesRequest req, KrakarrDbContext db, IEventHub events, CancellationToken ct) =>
        {
            var libraries = await db.Libraries.ToListAsync(ct);
            var order = req.Ids.Distinct().ToList();
            foreach (var library in libraries)
            {
                var index = order.IndexOf(library.Id);
                library.SortOrder = index >= 0 ? index : order.Count + library.SortOrder;
            }

            await db.SaveChangesAsync(ct);
            await events.PublishAsync(EventNames.LibrariesUpdated, null, ct);
            return Results.Ok(await ListAsync(db, ct));
        });

        // Deletes an empty library and its root folders (the folders on disk are left alone). The built-in ones stay.
        group.MapDelete("/{id:int}", async (int id, KrakarrDbContext db, IEventHub events, CancellationToken ct) =>
        {
            if (id is Library.DefaultMovies or Library.DefaultSeries)
                return Results.Problem("The built-in libraries can be renamed but not deleted", statusCode: StatusCodes.Status409Conflict);
            if (!await db.Libraries.AnyAsync(l => l.Id == id, ct)) return Results.NotFound();
            if (await db.Movies.AnyAsync(m => m.LibraryId == id, ct) || await db.Series.AnyAsync(s => s.LibraryId == id, ct))
                return Results.Problem("The library is not empty: move or delete its titles first", statusCode: StatusCodes.Status409Conflict);
            await db.RootFolders.Where(r => r.LibraryId == id).ExecuteDeleteAsync(ct);
            await db.Libraries.Where(l => l.Id == id).ExecuteDeleteAsync(ct);
            await events.PublishAsync(EventNames.LibrariesUpdated, null, ct);
            return Results.NoContent();
        });

        return app;
    }

    private static void Apply(Library library, SaveLibraryRequest req)
    {
        library.Icon = req.Icon.Trim();
        library.Anime = library.MediaType == MediaType.Series && req.Anime;
        library.DefaultQualityProfileId = req.DefaultQualityProfileId;
        library.DefaultMonitor = library.MediaType == MediaType.Series ? req.DefaultMonitor : MonitorMode.All;
    }

    private static async Task<IResult?> ValidateAsync(SaveLibraryRequest req, MediaType type, int? id, KrakarrDbContext db, CancellationToken ct)
    {
        var name = req.Name?.Trim() ?? string.Empty;
        if (name.Length == 0) return Bad("A name is required");
        if (name.Length > Library.MaxNameLength) return Bad($"The name must be at most {Library.MaxNameLength} characters");
        if (!Enum.IsDefined(type)) return Bad("Unknown media type");
        if (req.Icon is null || !IconKey().IsMatch(req.Icon.Trim())) return Bad("Pick an icon");
        if (!Enum.IsDefined(req.DefaultMonitor)) return Bad("Unknown monitor option");
        if (req.DefaultQualityProfileId is { } profileId && !await db.QualityProfiles.AnyAsync(p => p.Id == profileId, ct))
            return Bad("Quality profile does not exist");
        // Names are compared case-insensitively in memory: there are only a handful of libraries.
        var names = await db.Libraries.AsNoTracking().Where(l => l.Id != (id ?? 0)).Select(l => l.Name).ToListAsync(ct);
        if (names.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)))
            return Results.Problem($"There is already a library called {name}", statusCode: StatusCodes.Status409Conflict);
        return null;
    }

    private static IResult Bad(string message) => Results.Problem(message, statusCode: StatusCodes.Status400BadRequest);

    private static async Task<IReadOnlyList<LibraryDto>> ListAsync(KrakarrDbContext db, CancellationToken ct)
    {
        var libraries = await db.Libraries.AsNoTracking()
            .OrderBy(l => l.SortOrder).ThenBy(l => l.Id)
            .Select(l => new
            {
                l.Id, l.Name, l.MediaType, l.Icon, l.SortOrder, l.Anime, l.DefaultQualityProfileId, l.DefaultMonitor,
                RootFolderIds = l.RootFolders.OrderBy(r => r.Path).Select(r => r.Id).ToList(),
            })
            .ToListAsync(ct);
        // Counts per library in SQL, not by loading titles.
        var movies = await db.Movies.AsNoTracking().GroupBy(m => m.LibraryId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var series = await db.Series.AsNoTracking().GroupBy(s => s.LibraryId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        return libraries.Select(l => new LibraryDto(
            l.Id, l.Name, l.MediaType, l.Icon, l.SortOrder, l.Anime, l.DefaultQualityProfileId, l.DefaultMonitor,
            l.Id is Library.DefaultMovies or Library.DefaultSeries,
            (l.MediaType == MediaType.Series ? series : movies).GetValueOrDefault(l.Id),
            l.RootFolderIds)).ToList();
    }

    [GeneratedRegex("^[a-z0-9-]{1,30}$")]
    private static partial Regex IconKey();
}
