using System.Text.RegularExpressions;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Host.Endpoints;

/// <summary>A library as the navigation and the add dialogs see it. Root folder paths are left out (plain users read this).</summary>
/// <param name="ItemCount">Movies or series in the library; its type can only change while this is 0.</param>
/// <param name="RootFolderIds">Ids of the library's root folders (see <c>GET /rootfolders</c> for their paths).</param>
public sealed record LibraryDto(
    int Id, string Name, MediaType MediaType, string Icon, int SortOrder, EpisodeNumbering DefaultNumbering, IReadOnlyList<int> SearchCategories,
    int? DefaultQualityProfileId, MonitorMode DefaultMonitor, int ItemCount, IReadOnlyList<int> RootFolderIds);

/// <param name="MediaType">Can change only while the library holds no titles; its root folders follow.</param>
/// <param name="DefaultNumbering">Series libraries: <see cref="EpisodeNumbering.Standard"/> or <see cref="EpisodeNumbering.Absolute"/>.</param>
/// <param name="SearchCategories">Indexer categories searched on top of each indexer's movie or TV ones (e.g. 5070 TV/Anime).</param>
public sealed record SaveLibraryRequest(
    string Name, MediaType MediaType, string Icon, EpisodeNumbering DefaultNumbering = EpisodeNumbering.Standard,
    IReadOnlyList<int>? SearchCategories = null, int? DefaultQualityProfileId = null, MonitorMode DefaultMonitor = MonitorMode.All);

public sealed record ReorderLibrariesRequest(IReadOnlyList<int> Ids);

/// <summary>
/// Libraries are all alike: any of them can be renamed, re-iconed, reconfigured, retyped while empty, reordered and
/// deleted while empty. What makes one "Anime" is only its settings.
/// </summary>
public static partial class LibraryEndpoints
{
    public static IEndpointRouteBuilder MapLibraryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/libraries").WithTags("Libraries");

        group.MapGet("/", async (KrakarrDbContext db, CancellationToken ct) => await ListAsync(db, ct));

        group.MapPost("/", CreateAsync);

        group.MapPut("/{id:int}", UpdateAsync);

        // Navigation order: the ids in the order to show them (libraries left out keep their place after them).
        group.MapPut("/order", ReorderAsync);

        // Deletes an empty library and its root folders (the folders on disk are left alone).
        group.MapDelete("/{id:int}", DeleteAsync);

        return app;
    }

    private static async Task<IResult> CreateAsync(SaveLibraryRequest req, KrakarrDbContext db, IEventHub events, CancellationToken ct)
    {
        if (await ValidateAsync(req, null, db, ct) is { } problem) return problem;
        var library = new Library { Name = req.Name.Trim(), MediaType = req.MediaType };
        Apply(library, req);
        library.SortOrder = (await db.Libraries.MaxAsync(l => (int?)l.SortOrder, ct) ?? -1) + 1;
        db.Libraries.Add(library);
        await db.SaveChangesAsync(ct);
        await events.PublishAsync(EventNames.LibrariesUpdated, null, ct);
        return Results.Created($"/api/v1/libraries/{library.Id}", (await ListAsync(db, ct)).First(l => l.Id == library.Id));
    }

    private static async Task<IResult> UpdateAsync(int id, SaveLibraryRequest req, KrakarrDbContext db, IEventHub events, CancellationToken ct)
    {
        var library = await db.Libraries.FindAsync([id], ct);
        if (library is null) return Results.NotFound();
        if (await ValidateAsync(req, id, db, ct) is { } problem) return problem;
        if (req.MediaType != library.MediaType)
        {
            if (await HasTitlesAsync(db, id, ct))
                return Results.Problem("Only an empty library can hold another type: move or delete its titles first", statusCode: StatusCodes.Status409Conflict);
            library.MediaType = req.MediaType;
            await db.RootFolders.Where(r => r.LibraryId == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.MediaType, req.MediaType), ct);
        }

        library.Name = req.Name.Trim();
        Apply(library, req);
        await db.SaveChangesAsync(ct);
        await events.PublishAsync(EventNames.LibrariesUpdated, null, ct);
        return Results.Ok((await ListAsync(db, ct)).First(l => l.Id == id));
    }

    private static async Task<IResult> ReorderAsync(ReorderLibrariesRequest req, KrakarrDbContext db, IEventHub events, CancellationToken ct)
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
    }

    private static async Task<IResult> DeleteAsync(int id, KrakarrDbContext db, IEventHub events, CancellationToken ct)
    {
        if (!await db.Libraries.AnyAsync(l => l.Id == id, ct)) return Results.NotFound();
        if (await HasTitlesAsync(db, id, ct))
            return Results.Problem("The library is not empty: move or delete its titles first", statusCode: StatusCodes.Status409Conflict);
        await db.RootFolders.Where(r => r.LibraryId == id).ExecuteDeleteAsync(ct);
        await db.Libraries.Where(l => l.Id == id).ExecuteDeleteAsync(ct);
        await events.PublishAsync(EventNames.LibrariesUpdated, null, ct);
        return Results.NoContent();
    }

    private static async Task<bool> HasTitlesAsync(KrakarrDbContext db, int id, CancellationToken ct) =>
        await db.Movies.AnyAsync(m => m.LibraryId == id, ct) || await db.Series.AnyAsync(s => s.LibraryId == id, ct);

    private static void Apply(Library library, SaveLibraryRequest req)
    {
        var series = library.MediaType == MediaType.Series;
        library.Icon = req.Icon.Trim();
        library.DefaultNumbering = series ? req.DefaultNumbering : EpisodeNumbering.Standard;
        library.SearchCategories = (req.SearchCategories ?? []).Distinct().Order().ToList();
        library.DefaultQualityProfileId = req.DefaultQualityProfileId;
        library.DefaultMonitor = series ? req.DefaultMonitor : MonitorMode.All;
    }

    /// <summary>Checks the request's own fields (no database lookups).</summary>
    private static IResult? ValidateFields(SaveLibraryRequest req, string name)
    {
        if (name.Length == 0) return Bad("A name is required");
        if (name.Length > Library.MaxNameLength) return Bad($"The name must be at most {Library.MaxNameLength} characters");
        if (!Enum.IsDefined(req.MediaType)) return Bad("Unknown media type");
        if (req.Icon is null || !IconKey().IsMatch(req.Icon.Trim())) return Bad("Pick an icon");
        if (req.DefaultNumbering is not (EpisodeNumbering.Standard or EpisodeNumbering.Absolute)) return Bad("Pick season or absolute numbering");
        if (req.SearchCategories is { } categories && (categories.Count > Library.MaxSearchCategories || categories.Any(c => c <= 0)))
            return Bad($"Categories are up to {Library.MaxSearchCategories} positive numbers, e.g. 5070");
        return Enum.IsDefined(req.DefaultMonitor) ? null : Bad("Unknown monitor option");
    }

    private static async Task<IResult?> ValidateAsync(SaveLibraryRequest req, int? id, KrakarrDbContext db, CancellationToken ct)
    {
        var name = req.Name?.Trim() ?? string.Empty;
        if (ValidateFields(req, name) is { } problem) return problem;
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
                l.Id, l.Name, l.MediaType, l.Icon, l.SortOrder, l.DefaultNumbering, l.SearchCategories, l.DefaultQualityProfileId, l.DefaultMonitor,
                RootFolderIds = l.RootFolders.OrderBy(r => r.Path).Select(r => r.Id).ToList(),
            })
            .ToListAsync(ct);
        // Counts per library in SQL, not by loading titles.
        var movies = await db.Movies.AsNoTracking().GroupBy(m => m.LibraryId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var series = await db.Series.AsNoTracking().GroupBy(s => s.LibraryId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        return libraries.Select(l => new LibraryDto(
            l.Id, l.Name, l.MediaType, l.Icon, l.SortOrder, l.DefaultNumbering, l.SearchCategories, l.DefaultQualityProfileId, l.DefaultMonitor,
            movies.GetValueOrDefault(l.Id) + series.GetValueOrDefault(l.Id),
            l.RootFolderIds)).ToList();
    }

    [GeneratedRegex("^[a-z0-9-]{1,30}$")]
    private static partial Regex IconKey();
}
