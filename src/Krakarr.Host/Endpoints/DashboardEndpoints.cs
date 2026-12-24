using System.Text.Json;
using System.Text.Json.Serialization;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Host.Auth;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Host.Endpoints;

/// <param name="Missing">Monitored, available (see <see cref="MovieReleases.IsAvailable"/>) and without a file.</param>
/// <param name="Unreleased">Monitored and without a file, but not out yet.</param>
public sealed record DashboardMovieStats(int Total, int Monitored, int Downloaded, int Missing, int Unreleased);
public sealed record DashboardSeriesStats(int Total, int Monitored, int Continuing, int Ended);
public sealed record DashboardEpisodeStats(int Total, int Downloaded, int Missing, int AiringThisWeek);
/// <summary>Files of one resolution (480, 720, 1080, 2160; 0 = unknown) across movies and episodes.</summary>
public sealed record DashboardResolution(int Resolution, int Files, long Size);
public sealed record DashboardLibrary(
    DashboardMovieStats Movies, DashboardSeriesStats Series, DashboardEpisodeStats Episodes,
    int Files, long SizeOnDisk, int Subtitles, IReadOnlyList<DashboardResolution> Resolutions);

public sealed record DashboardRequester(string Username, int Requests);
public sealed record DashboardUsers(int Total, int Admins, int Managers, int Users, IReadOnlyList<DashboardRequester> TopRequesters);

public sealed record DashboardRequest(int Id, MediaType MediaType, string Title, int Year, string? PosterUrl, RequestStatus Status, string? RequestedBy, DateTimeOffset RequestedAt);
public sealed record DashboardRequests(int Total, int Pending, int Approved, int Declined, int Last30Days, IReadOnlyList<DashboardRequest> Recent);

/// <summary>History over the last <see cref="DashboardEndpoints.ActivityDays"/> days, plus downloads whose import failed.</summary>
public sealed record DashboardActivity(int Grabbed, int Imported, int Failed, int Subtitles, int ImportIssues);

public sealed record DashboardRecent(MediaType MediaType, int Id, string Title, int Year, string? PosterUrl, DateTimeOffset Date);

public sealed record DashboardDto(DashboardLibrary Library, DashboardUsers Users, DashboardRequests Requests, DashboardActivity Activity, IReadOnlyList<DashboardRecent> RecentlyImported,
    IReadOnlyList<DashboardRecent> RecentlyAdded);

/// <summary>Width of a panel in layouts saved before panels had a place and a height (1, 2 or 3 columns).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DashboardPanelSize>))]
public enum DashboardPanelSize { Small, Medium, Large }

/// <summary>
/// One panel of a user's dashboard grid. Ids are the web UI's ("downloads", "library"...). <see cref="X"/> and
/// <see cref="Y"/> are its column and row from 0, <see cref="W"/> and <see cref="H"/> its width and height in cells.
/// Layouts saved before panels had a place carry only <see cref="Size"/>; the web UI lays those out itself.
/// </summary>
public sealed record DashboardPanel(string Id, bool Hidden, int? X = null, int? Y = null, int? W = null, int? H = null, DashboardPanelSize? Size = null);

/// <summary>
/// A user's dashboard, panels in display order; empty = the default layout. <see cref="Columns"/> is the units across the
/// grid that the panels' places are in; it is missing for layouts saved on the first, three-column grid.
/// </summary>
public sealed record DashboardLayoutDto(IReadOnlyList<DashboardPanel> Panels, int? Columns = null);

public static class DashboardEndpoints
{
    internal const int ActivityDays = 7;
    internal const int RecentRequests = 5;
    /// <summary>Three pages of six on the dashboard.</summary>
    internal const int RecentImports = 18;
    internal const int RecentAdditions = 18;
    internal const int RecentPlays = 18;
    internal const int TopRequesters = 5;
    /// <summary>Far more than the dashboard has; bounds what one user can store.</summary>
    public const int MaxLayoutPanels = 32;
    internal const int MaxPanelIdLength = 40;
    /// <summary>Units across the grid: a panel is a third, a half, two thirds or all of it.</summary>
    internal const int GridColumns = 6;
    private static readonly int[] PanelWidths = [2, 3, 4, 6];
    /// <summary>Units a panel can start at: the left, a third, the half or two thirds.</summary>
    private static readonly int[] PanelStarts = [0, 2, 3, 4];
    internal const int MaxPanelRows = 3;
    /// <summary>Lowest row a panel may start on: far below any real dashboard, it only bounds what is stored.</summary>
    internal const int MaxPanelRow = 1000;

    private static readonly JsonSerializerOptions LayoutJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static IEndpointRouteBuilder MapDashboardEndpoints(this IEndpointRouteBuilder app)
    {
        // Staff overview. Every figure is an aggregate computed in SQL, or a handful of rows, so the cost doesn't grow
        // with the size of the library.
        app.MapGet("/api/v1/dashboard", async (KrakarrDbContext db, TimeProvider time, CancellationToken ct) =>
        {
            var now = time.GetUtcNow();
            return Results.Ok(new DashboardDto(
                await LibraryAsync(db, DateOnly.FromDateTime(now.UtcDateTime), ct),
                await UsersAsync(db, ct),
                await RequestsAsync(db, now, ct),
                await ActivityAsync(db, now, ct),
                await RecentlyImportedAsync(db, ct),
                await RecentlyAddedAsync(db, ct)));
        }).WithTags("Dashboard");

        // What was played last on the media servers set up to report it. Separate from the overview, so a slow or
        // unreachable media server never holds up the dashboard.
        app.MapGet("/api/v1/dashboard/recently-played", async (HttpContext http, Krakarr.Host.Integrations.PlayStatusService playStatus, CancellationToken ct) =>
            Results.Ok(await playStatus.RecentlyPlayedAsync(http.User.GetUserId(), RecentPlays, ct))).WithTags("Dashboard");

        // Each user's own arrangement of the panels.
        app.MapGet("/api/v1/dashboard/layout", GetLayoutAsync).WithTags("Dashboard");
        app.MapPut("/api/v1/dashboard/layout", SaveLayoutAsync).WithTags("Dashboard");
        app.MapDelete("/api/v1/dashboard/layout", ResetLayoutAsync).WithTags("Dashboard");

        return app;
    }

    private static async Task<IResult> GetLayoutAsync(HttpContext http, KrakarrDbContext db, CancellationToken ct)
    {
        if (http.User.GetUserId() is not { } userId) return Results.Unauthorized();
        var json = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.DashboardLayout).SingleOrDefaultAsync(ct);
        return Results.Ok(ParseLayout(json));
    }

    private static async Task<IResult> SaveLayoutAsync(HttpContext http, DashboardLayoutDto layout, KrakarrDbContext db, CancellationToken ct)
    {
        if (http.User.GetUserId() is not { } userId) return Results.Unauthorized();
        if (ValidateLayout(layout) is { } error) return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);

        var json = layout.Panels.Count == 0 ? null : JsonSerializer.Serialize(layout, LayoutJson);
        await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.DashboardLayout, json), ct);
        return Results.Ok(layout);
    }

    private static async Task<IResult> ResetLayoutAsync(HttpContext http, KrakarrDbContext db, CancellationToken ct)
    {
        if (http.User.GetUserId() is not { } userId) return Results.Unauthorized();
        await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.DashboardLayout, (string?)null), ct);
        return Results.NoContent();
    }

    /// <summary>
    /// The stored layout, or none (the default) when it is missing or unreadable. Layouts saved before the grid had units
    /// are a bare list of panels, with no <see cref="DashboardLayoutDto.Columns"/>.
    /// </summary>
    internal static DashboardLayoutDto ParseLayout(string? json)
    {
        if (string.IsNullOrEmpty(json)) return new([]);
        try
        {
            if (json.TrimStart().StartsWith('['))
                return new(JsonSerializer.Deserialize<List<DashboardPanel>>(json, LayoutJson) ?? []);
            var layout = JsonSerializer.Deserialize<DashboardLayoutDto>(json, LayoutJson);
            return layout?.Panels is null ? new([]) : layout;
        }
        catch (JsonException)
        {
            return new([]);
        }
    }

    internal static string? ValidateLayout(DashboardLayoutDto? layout)
    {
        if (layout?.Panels is null) return "The layout needs a list of panels.";
        if (layout.Panels.Count > MaxLayoutPanels) return $"A dashboard has at most {MaxLayoutPanels} panels.";
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var panel in layout.Panels)
        {
            if (ValidatePanel(panel, layout.Columns) is { } error) return error;
            if (!ids.Add(panel!.Id)) return $"Panel '{panel.Id}' is listed twice.";
        }
        return null;
    }

    private static string? ValidatePanel(DashboardPanel? panel, int? columns)
    {
        if (panel is null || string.IsNullOrEmpty(panel.Id) || panel.Id.Length > MaxPanelIdLength
            || !panel.Id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
            return $"Panel ids are 1 to {MaxPanelIdLength} lowercase letters, digits or dashes.";
        if (panel.Size is { } size && !Enum.IsDefined(size)) return $"Panel '{panel.Id}' has an unknown size.";
        return ValidatePlace(panel, columns);
    }

    private static string? ValidatePlace(DashboardPanel panel, int? columns)
    {
        int?[] place = [panel.X, panel.Y, panel.W, panel.H];
        if (place.All(v => v is null)) return null;
        if (place.Any(v => v is null)) return $"Panel '{panel.Id}' needs all of x, y, w and h, or none.";
        if (columns != GridColumns) return $"Places are in {GridColumns} units across the grid (columns: {GridColumns}).";
        return ValidateCell(panel.Id, panel.X!.Value, panel.Y!.Value, panel.W!.Value, panel.H!.Value);
    }

    private static string? ValidateCell(string id, int x, int y, int w, int h)
    {
        if (!PanelWidths.Contains(w) || h is < 1 or > MaxPanelRows)
            return $"Panel '{id}' is a third, a half, two thirds or all of the grid wide ({string.Join(", ", PanelWidths)} units) and 1 to {MaxPanelRows} rows tall.";
        // Any width starts at the left, a third, the half or two thirds, and must fit.
        if (!PanelStarts.Contains(x) || x + w > GridColumns || y is < 0 or > MaxPanelRow)
            return $"Panel '{id}' is outside the grid.";
        return null;
    }

    private static async Task<DashboardLibrary> LibraryAsync(KrakarrDbContext db, DateOnly today, CancellationToken ct)
    {
        // At most eight rows (monitored × has file × available), folded here.
        var movieGroups = await db.Movies.AsNoTracking()
            .GroupBy(MovieReleases.WithAvailability(today, (m, available) => new { m.Monitored, HasFile = m.MovieFileId != null, Available = available }))
            .Select(g => new { g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var movies = new DashboardMovieStats(
            movieGroups.Sum(g => g.Count),
            movieGroups.Where(g => g.Key.Monitored).Sum(g => g.Count),
            movieGroups.Where(g => g.Key.HasFile).Sum(g => g.Count),
            movieGroups.Where(g => g.Key.Monitored && !g.Key.HasFile && g.Key.Available).Sum(g => g.Count),
            movieGroups.Where(g => g.Key.Monitored && !g.Key.HasFile && !g.Key.Available).Sum(g => g.Count));

        var series = await db.Series.AsNoTracking().GroupBy(_ => 1)
            .Select(g => new DashboardSeriesStats(
                g.Count(),
                g.Count(s => s.Monitored),
                g.Count(s => s.Status == SeriesStatus.Continuing),
                g.Count(s => s.Status == SeriesStatus.Ended)))
            .SingleOrDefaultAsync(ct) ?? new DashboardSeriesStats(0, 0, 0, 0);

        // Regular episodes only: specials are rarely wanted and would make "missing" look worse than it is.
        var weekEnd = today.AddDays(7);
        // "Missing" counts what the Wanted page lists: monitored episodes of monitored series.
        var episodes = await db.Episodes.AsNoTracking().Where(e => e.SeasonNumber > 0)
            .Join(db.Series, e => e.SeriesId, s => s.Id, (e, s) => new { e.EpisodeFileId, e.AirDate, Monitored = e.Monitored && s.Monitored })
            .GroupBy(_ => 1)
            .Select(g => new DashboardEpisodeStats(
                g.Count(),
                g.Count(e => e.EpisodeFileId != null),
                g.Count(e => e.Monitored && e.EpisodeFileId == null && e.AirDate != null && e.AirDate <= today),
                g.Count(e => e.AirDate != null && e.AirDate > today && e.AirDate <= weekEnd)))
            .SingleOrDefaultAsync(ct) ?? new DashboardEpisodeStats(0, 0, 0, 0);

        // One row per quality (a couple of dozen at most), folded into resolutions here.
        var movieQualities = await db.MovieFiles.AsNoTracking().GroupBy(f => f.QualityId)
            .Select(g => new { QualityId = g.Key, Files = g.Count(), Size = g.Sum(f => f.Size) }).ToListAsync(ct);
        var episodeQualities = await db.EpisodeFiles.AsNoTracking().GroupBy(f => f.QualityId)
            .Select(g => new { QualityId = g.Key, Files = g.Count(), Size = g.Sum(f => f.Size) }).ToListAsync(ct);
        var resolutions = movieQualities.Concat(episodeQualities)
            .GroupBy(q => Qualities.FindById(q.QualityId).Resolution)
            .Select(g => new DashboardResolution(g.Key, g.Sum(q => q.Files), g.Sum(q => q.Size)))
            .OrderByDescending(r => r.Resolution)
            .ToList();

        var subtitles = await db.SubtitleFiles.CountAsync(ct);
        return new DashboardLibrary(movies, series, episodes,
            resolutions.Sum(r => r.Files), resolutions.Sum(r => r.Size), subtitles, resolutions);
    }

    private static async Task<DashboardUsers> UsersAsync(KrakarrDbContext db, CancellationToken ct)
    {
        var roles = await db.Users.AsNoTracking().GroupBy(u => u.Role)
            .Select(g => new { Role = g.Key, Count = g.Count() }).ToListAsync(ct);
        int Count(UserRole role) => roles.FirstOrDefault(r => r.Role == role)?.Count ?? 0;

        var top = await db.MediaRequests.AsNoTracking().GroupBy(r => r.RequestedById)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            .OrderByDescending(x => x.Count).ThenBy(x => x.UserId)
            .Take(TopRequesters).ToListAsync(ct);
        var ids = top.Select(t => t.UserId).ToList();
        var names = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.Username }).ToDictionaryAsync(u => u.Id, u => u.Username, ct);

        return new DashboardUsers(roles.Sum(r => r.Count), Count(UserRole.Admin), Count(UserRole.Manager), Count(UserRole.User),
            top.Where(t => names.ContainsKey(t.UserId)).Select(t => new DashboardRequester(names[t.UserId], t.Count)).ToList());
    }

    private static async Task<DashboardRequests> RequestsAsync(KrakarrDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var byStatus = await db.MediaRequests.AsNoTracking().GroupBy(r => r.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(ct);
        int Count(RequestStatus status) => byStatus.FirstOrDefault(r => r.Status == status)?.Count ?? 0;

        var since = now.AddDays(-30);
        var last30 = await db.MediaRequests.CountAsync(r => r.RequestedAt >= since, ct);

        var recent = await db.MediaRequests.AsNoTracking()
            .OrderByDescending(r => r.RequestedAt).ThenByDescending(r => r.Id)
            .Take(RecentRequests)
            .Select(r => new DashboardRequest(r.Id, r.MediaType, r.Title, r.Year, r.PosterUrl, r.Status,
                r.RequestedBy != null ? r.RequestedBy.Username : null, r.RequestedAt))
            .ToListAsync(ct);

        return new DashboardRequests(byStatus.Sum(r => r.Count), Count(RequestStatus.Pending), Count(RequestStatus.Approved),
            Count(RequestStatus.Declined), last30, recent);
    }

    private static async Task<DashboardActivity> ActivityAsync(KrakarrDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var since = now.AddDays(-ActivityDays);
        var events = await db.History.AsNoTracking().Where(h => h.Date >= since).GroupBy(h => h.EventType)
            .Select(g => new { Type = g.Key, Count = g.Count() }).ToListAsync(ct);
        int Count(HistoryEventType type) => events.FirstOrDefault(e => e.Type == type)?.Count ?? 0;

        var importIssues = await db.Downloads.CountAsync(d => !d.Imported && d.ImportMessage != null, ct);
        return new DashboardActivity(Count(HistoryEventType.Grabbed), Count(HistoryEventType.Imported),
            Count(HistoryEventType.DownloadFailed), Count(HistoryEventType.SubtitleDownloaded), importIssues);
    }

    /// <summary>The titles of the latest imports, newest first, one entry per movie or series.</summary>
    private static async Task<IReadOnlyList<DashboardRecent>> RecentlyImportedAsync(KrakarrDbContext db, CancellationToken ct)
    {
        // A season pack imports many episodes of one show at once: read a few more rows than needed, then dedupe.
        var imports = await db.History.AsNoTracking()
            .Where(h => h.EventType == HistoryEventType.Imported && (h.MovieId != null || h.SeriesId != null))
            .OrderByDescending(h => h.Date).ThenByDescending(h => h.Id)
            .Take(RecentImports * 5)
            .Select(h => new { h.MovieId, h.SeriesId, h.Date })
            .ToListAsync(ct);

        var latest = imports.DistinctBy(h => (h.MovieId, h.SeriesId)).Take(RecentImports).ToList();
        var movieIds = latest.Where(h => h.MovieId != null).Select(h => h.MovieId!.Value).ToList();
        var seriesIds = latest.Where(h => h.MovieId == null).Select(h => h.SeriesId!.Value).ToList();
        var movies = await db.Movies.AsNoTracking().Where(m => movieIds.Contains(m.Id))
            .Select(m => new { m.Id, m.Title, m.Year, m.PosterUrl }).ToDictionaryAsync(m => m.Id, ct);
        var shows = await db.Series.AsNoTracking().Where(s => seriesIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Title, s.Year, s.PosterUrl }).ToDictionaryAsync(s => s.Id, ct);

        var result = new List<DashboardRecent>(latest.Count);
        foreach (var h in latest)
        {
            if (h.MovieId is { } movieId)
            {
                if (movies.TryGetValue(movieId, out var m)) result.Add(new DashboardRecent(MediaType.Movie, m.Id, m.Title, m.Year, m.PosterUrl, h.Date));
            }
            else if (shows.TryGetValue(h.SeriesId!.Value, out var s))
            {
                result.Add(new DashboardRecent(MediaType.Series, s.Id, s.Title, s.Year, s.PosterUrl, h.Date));
            }
        }

        return result;
    }

    /// <summary>The movies and series added to the library most recently, newest first.</summary>
    private static async Task<IReadOnlyList<DashboardRecent>> RecentlyAddedAsync(KrakarrDbContext db, CancellationToken ct)
    {
        // The newest few of each, merged: never more than twice the rows shown.
        var movies = await db.Movies.AsNoTracking()
            .OrderByDescending(m => m.Added).ThenByDescending(m => m.Id)
            .Take(RecentAdditions)
            .Select(m => new DashboardRecent(MediaType.Movie, m.Id, m.Title, m.Year, m.PosterUrl, m.Added))
            .ToListAsync(ct);
        var shows = await db.Series.AsNoTracking()
            .OrderByDescending(s => s.Added).ThenByDescending(s => s.Id)
            .Take(RecentAdditions)
            .Select(s => new DashboardRecent(MediaType.Series, s.Id, s.Title, s.Year, s.PosterUrl, s.Added))
            .ToListAsync(ct);

        return movies.Concat(shows).OrderByDescending(r => r.Date).Take(RecentAdditions).ToList();
    }
}
