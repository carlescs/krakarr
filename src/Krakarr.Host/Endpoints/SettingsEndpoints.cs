using System.Security.Cryptography;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Files;
using Krakarr.Core.Http;
using Krakarr.Core.Logging;
using Krakarr.Data;
using Krakarr.Host.Auth;
using Krakarr.Media.Files;
using Krakarr.Subtitles.Plugins;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Host.Endpoints;

public sealed record RootFolderDto(int Id, string Path, MediaType MediaType, int LibraryId, bool Accessible, long? FreeSpace);

/// <param name="LibraryId">Library the folder belongs to (its type wins over <paramref name="MediaType"/>); null = the first library of <paramref name="MediaType"/>.</param>
public sealed record AddRootFolderRequest(string Path, MediaType MediaType = MediaType.Movie, int? LibraryId = null);

public static class SettingsEndpoints
{
    public static IEndpointRouteBuilder MapSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var paths = app.ServiceProvider.GetRequiredService<KrakarrPaths>();
        var subtitles = app.ServiceProvider.GetRequiredService<SubtitlePlugins>();
        var settings = app.MapGroup("/api/v1/settings").WithTags("Settings");
        MapSection<GeneralSettings>(settings, "general", (current, incoming) => incoming with { ApiKey = current.ApiKey },
            validateAsync: ValidateGeneralAsync);
        MapSection<MediaManagementSettings>(settings, "media",
            merge: (_, incoming) => incoming with { RecycleBinPath = NormalizeFolder(incoming.RecycleBinPath) },
            validateAsync: (s, http) => ValidateMediaManagementAsync(s, paths, http.RequestServices.GetRequiredService<KrakarrDbContext>(), http.RequestAborted));
        MapSection<MetadataSettings>(settings, "metadata",
            merge: (current, incoming) => incoming.WithSecretsFrom(current) with { ReleaseRegion = MovieReleases.NormalizeRegion(incoming.ReleaseRegion) },
            present: s => s.Masked(),
            validate: ValidateMetadata);
        MapSection<DownloadClientSettings>(settings, "downloads",
            merge: (current, incoming) => incoming with { QBittorrent = incoming.QBittorrent.WithSecretsFrom(current.QBittorrent) },
            present: s => s with { QBittorrent = s.QBittorrent.Masked() },
            validate: s => ValidateDownloadClient(s, paths) ?? s.QBittorrent.SecretsProblem);
        MapSection<AutomationSettings>(settings, "automation",
            validate: s => s.Validate());
        MapSection<SubtitleSettings>(settings, "subtitles",
            merge: (current, incoming) => incoming.WithUnmaskedSecrets(current, subtitles.ExtraFields),
            present: s => s.Masked(subtitles.ExtraFields),
            validate: s => ValidateSubtitles(s, subtitles));

        MapSection<JellyfinSettings>(settings, "jellyfin",
            merge: (current, incoming) => incoming.WithSecretsFrom(current),
            present: s => s.Masked(),
            validate: s => ValidateMediaServer("Jellyfin", s.Url, s.PublicUrl, s.PathMappings) ?? s.SecretsProblem);

        MapSection<EmbySettings>(settings, "emby",
            merge: (current, incoming) => incoming.WithSecretsFrom(current),
            present: s => s.Masked(),
            validate: s => ValidateUrlAndMappings("Emby", s.Url, s.PathMappings) ?? s.SecretsProblem);

        MapSection<PlexSettings>(settings, "plex",
            merge: (current, incoming) => incoming.WithSecretsFrom(current),
            present: s => s.Masked(),
            validate: s => ValidateUrlAndMappings("Plex", s.Url, s.PathMappings) ?? s.SecretsProblem);

        MapSection<TelemetrySettings>(settings, "telemetry",
            merge: MergeTelemetry,
            present: s => s with { Headers = Secrets.Hide(s.Headers) },
            validate: s => s.Validate() ?? Secrets.Problem("OTLP endpoint", "headers", s.Headers));

        MapSection<BackupSettings>(settings, "backup",
            validate: ValidateBackup);

        MapSection<WatchedMovieSettings>(settings, "watched",
            validate: ValidateWatched);

        MapSection<LanguageSettings>(settings, "languages",
            merge: (_, incoming) => incoming with { Preferred = MediaLanguages.Clean(incoming.Preferred) });

        // Language catalogue plus the global wanted languages, which movie and series pages show as their default.
        app.MapGet("/api/v1/languages", GetLanguagesAsync).WithTags("Languages");
        settings.MapPost("/general/regenerate-api-key", RegenerateApiKeyAsync);
        app.MapGet("/api/v1/qualities", ListQualities).WithTags("Quality");

        var profiles = app.MapGroup("/api/v1/qualityprofiles").WithTags("Quality");
        profiles.MapGet("/", ListProfilesAsync);
        profiles.MapPost("/", CreateProfileAsync);
        profiles.MapPut("/{id:int}", UpdateProfileAsync);
        profiles.MapDelete("/{id:int}", DeleteProfileAsync);

        var roots = app.MapGroup("/api/v1/rootfolders").WithTags("Root folders");
        roots.MapGet("/", ListRootFoldersAsync);
        roots.MapPost("/", AddRootFolderAsync);
        roots.MapDelete("/{id:int}", DeleteRootFolderAsync);
        app.MapGet("/api/v1/filesystem", BrowseFileSystem).WithTags("Filesystem");

        return app;
    }

    /// <summary>Trimmed, without a trailing separator; null when empty. An invalid path stays as it is, for validation to refuse.</summary>
    private static string? NormalizeFolder(string? path)
    {
        var trimmed = path?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        return Path.IsPathFullyQualified(trimmed) && !trimmed.Contains('\0') ? MediaFolder.Normalize(trimmed) : trimmed;
    }

    /// <summary>One is the other or lies inside it, following symlinks.</summary>
    private static bool Overlaps(string a, string b) => PathGuard.IsInside([a], b) || PathGuard.IsInside([b], a);

    /// <summary>
    /// The recycle bin must lie outside the root folders, or its files would be seen as library titles. It is created here, so a
    /// path Krakarr can't use is refused now rather than when something is deleted.
    /// </summary>
    private static async Task<string?> ValidateMediaManagementAsync(MediaManagementSettings s, KrakarrPaths paths, KrakarrDbContext db, CancellationToken ct)
    {
        if (s.RecycleBinCleanupDays is < 0 or > RecycleBin.MaxCleanupDays)
            return $"Days to keep files in the recycle bin must be between 0 (forever) and {RecycleBin.MaxCleanupDays}";
        if (Krakarr.Series.SeriesNaming.ContinuousFormatProblem(s.ContinuousEpisodeFileFormat) is { } formatProblem) return formatProblem;
        if (Krakarr.Series.SeriesNaming.DailyFormatProblem(s.DailyEpisodeFileFormat) is { } dailyProblem) return dailyProblem;
        if (s.RecycleBinPath is not { } bin) return null;
        if (paths.Protected.WhyNotWritable(bin) is { } problem) return $"Recycle bin not allowed: {problem}";
        var roots = await db.RootFolders.AsNoTracking().Select(r => r.Path).ToListAsync(ct);
        if (roots.FirstOrDefault(r => Overlaps(bin, r)) is { } root)
            return $"The recycle bin {bin} overlaps the root folder {root}. Pick a folder outside the root folders.";
        try
        {
            Directory.CreateDirectory(bin);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Cannot create the recycle bin: {PublicError.Describe(ex)}";
        }
    }

    private static TelemetrySettings MergeTelemetry(TelemetrySettings current, TelemetrySettings incoming) => incoming with
    {
        Headers = Secrets.Restore(incoming.Headers, current.Headers, incoming.Endpoint, current.Endpoint),
        Endpoint = string.IsNullOrWhiteSpace(incoming.Endpoint) ? null : incoming.Endpoint.Trim(),
        ServiceName = incoming.ServiceName?.Trim() ?? string.Empty,
    };

    private static string? ValidateWatched(WatchedMovieSettings s) =>
        s.RemindAfterDays is < 1 or > WatchedMovieSettings.MaxRemindAfterDays
            ? $"Remind after between 1 and {WatchedMovieSettings.MaxRemindAfterDays} days"
            : null;

    private static string? ValidateUrlAndMappings(string server, string? url, List<PathMapping>? mappings) =>
        !IsHttpUrl(url) ? $"{server} URL must be an absolute http(s) URL" : ValidateMappings(mappings);

    private static async Task<object> GetLanguagesAsync(ISettingsService s, CancellationToken ct) =>
        new
        {
            All = MediaLanguages.All.Select(l => new { l.Code, l.Name }),
            (await s.GetAsync<LanguageSettings>(ct)).Preferred,
        };

    private static async Task<GeneralSettings> RegenerateApiKeyAsync(ISettingsService s, CancellationToken ct)
    {
        var general = await s.GetAsync<GeneralSettings>(ct);
        var updated = general with { ApiKey = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) };
        await s.SaveAsync(updated, ct);
        return updated;
    }

    private static IReadOnlyList<Quality> ListQualities() =>
        Qualities.All;

    private static async Task<List<QualityProfile>> ListProfilesAsync(KrakarrDbContext db, CancellationToken ct) =>
        await db.QualityProfiles.AsNoTracking().OrderBy(p => p.Id).ToListAsync(ct);

    private static async Task<IResult> CreateProfileAsync(QualityProfile input, KrakarrDbContext db, CancellationToken ct)
    {
        if (ValidateProfile(input) is { } problem) return problem;
        if (await UnknownFormatsAsync(input, db, ct) is { } unknown) return unknown;
        input.Id = 0;
        db.QualityProfiles.Add(input);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/v1/qualityprofiles/{input.Id}", input);
    }

    private static async Task<IResult> UpdateProfileAsync(int id, QualityProfile input, KrakarrDbContext db, CancellationToken ct)
    {
        if (ValidateProfile(input) is { } problem) return problem;
        if (await UnknownFormatsAsync(input, db, ct) is { } unknown) return unknown;
        var existing = await db.QualityProfiles.FindAsync([id], ct);
        if (existing is null) return Results.NotFound();
        existing.Name = input.Name;
        existing.AllowedQualityIds = input.AllowedQualityIds;
        existing.CutoffQualityId = input.CutoffQualityId;
        existing.UpgradeAllowed = input.UpgradeAllowed;
        existing.MinSizeMb = input.MinSizeMb;
        existing.MaxSizeMb = input.MaxSizeMb;
        existing.FormatScores = input.FormatScores;
        existing.MinFormatScore = input.MinFormatScore;
        existing.CutoffFormatScore = input.CutoffFormatScore;
        await db.SaveChangesAsync(ct);
        return Results.Ok(existing);
    }

    private static async Task<IResult> DeleteProfileAsync(int id, KrakarrDbContext db, CancellationToken ct)
    {
        if (await db.Movies.AnyAsync(m => m.QualityProfileId == id, ct) || await db.Series.AnyAsync(s => s.QualityProfileId == id, ct))
            return Results.Problem("Profile is in use", statusCode: StatusCodes.Status409Conflict);
        return await db.QualityProfiles.Where(p => p.Id == id).ExecuteDeleteAsync(ct) > 0 ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IEnumerable<RootFolderDto>> ListRootFoldersAsync(KrakarrDbContext db, CancellationToken ct) =>
        (await db.RootFolders.AsNoTracking().OrderBy(r => r.Path).ToListAsync(ct)).Select(ToDto);

    private static async Task<IResult> AddRootFolderAsync(AddRootFolderRequest req, KrakarrDbContext db, ISettingsService settings, KrakarrPaths paths, ILoggerFactory logs, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Path) || !Path.IsPathRooted(req.Path))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["path"] = ["An absolute path is required"] });
        if (paths.Protected.WhyNotWritable(req.Path.Trim()) is { } problem)
            return Results.Problem($"Root folder not allowed: {problem}", statusCode: StatusCodes.Status400BadRequest);
        var path = PathGuard.Normalize(req.Path.Trim());
        if (await db.RootFolders.AnyAsync(r => r.Path == path, ct))
            return Results.Problem("Root folder already exists", statusCode: StatusCodes.Status409Conflict);
        // A folder inside another root folder would make the library of its titles ambiguous.
        var existing = await db.RootFolders.AsNoTracking().Select(r => r.Path).ToListAsync(ct);
        if (existing.FirstOrDefault(r => MediaFolder.IsInside(r, path) || MediaFolder.IsInside(path, r)) is { } overlap)
            return Results.Problem($"{path} overlaps the root folder {overlap}", statusCode: StatusCodes.Status409Conflict);
        if ((await settings.GetAsync<MediaManagementSettings>(ct)).RecycleBinPath is { Length: > 0 } bin && Overlaps(bin, path))
            return Results.Problem($"{path} overlaps the recycle bin {bin}", statusCode: StatusCodes.Status409Conflict);
        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logs.CreateLogger("Krakarr.Settings").LogWarning(ex, "Could not create root folder {Path}", LogValue.Clean(path));
            return Results.Problem($"Cannot create folder: {PublicError.Describe(ex)}", statusCode: StatusCodes.Status400BadRequest);
        }

        var library = req.LibraryId is { } libraryId
            ? await db.Libraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == libraryId, ct)
            : await db.Libraries.AsNoTracking().Where(l => l.MediaType == req.MediaType).OrderBy(l => l.SortOrder).ThenBy(l => l.Id).FirstOrDefaultAsync(ct);
        if (library is null) return Results.Problem("Library does not exist", statusCode: StatusCodes.Status400BadRequest);
        var folder = new RootFolder { Path = path, MediaType = library.MediaType, LibraryId = library.Id };
        db.RootFolders.Add(folder);
        await db.SaveChangesAsync(ct);
        return Results.Ok(ToDto(folder));
    }

    private static async Task<IResult> DeleteRootFolderAsync(int id, KrakarrDbContext db, CancellationToken ct) =>
        await db.RootFolders.Where(r => r.Id == id).ExecuteDeleteAsync(ct) > 0 ? Results.NoContent() : Results.NotFound();

    private static IResult BrowseFileSystem(string? path, KrakarrPaths paths)
    {
        if (string.IsNullOrWhiteSpace(path)) path = "/";
        if (path.Contains('\0')) return Results.NotFound();
        var target = Path.GetFullPath(path);
        // Checked before existence, so the answer doesn't tell what is in a protected folder.
        if (PathGuard.TryResolve(target) is not { } real || paths.Protected.ContainsResolved(real))
            return Results.Problem("This folder can't be browsed", statusCode: StatusCodes.Status403Forbidden);
        if (!Directory.Exists(target)) return Results.NotFound();
        try
        {
            var dirs = new DirectoryInfo(target).EnumerateDirectories()
                .Where(d => !d.Name.StartsWith('.'))
                .Where(d => d.LinkTarget is null ? !paths.Protected.ContainsResolved(Path.Combine(real, d.Name)) : !paths.Protected.Contains(d.FullName))
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .Select(d => new { d.Name, Path = d.FullName })
                .Take(500)
                .ToList();
            var parent = Directory.GetParent(Path.TrimEndingDirectorySeparator(target))?.FullName;
            if (parent is not null && paths.Protected.Contains(parent)) parent = null;
            return Results.Ok(new { Path = target, Parent = parent, Directories = dirs });
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Problem("Access denied", statusCode: StatusCodes.Status403Forbidden);
        }
    }

    /// <summary>An admin without a second factor would take their own access away by requiring one.</summary>
    private static async Task<string?> ValidateGeneralAsync(GeneralSettings settings, HttpContext http)
    {
        if (!settings.RequireSecondFactorForStaff || http.User.GetUserId() is not { } id) return null;
        var caller = await http.RequestServices.GetRequiredService<UserSessions>().GetAsync(id, http.RequestAborted);
        return caller is { HasSecondFactor: true }
            ? null
            : "Set up two-factor sign-in for yourself, or turn off your password sign-in, before you require it of others.";
    }

    private static void MapSection<T>(
        RouteGroupBuilder group,
        string name,
        Func<T, T, T>? merge = null,
        Func<T, T>? present = null,
        Func<T, string?>? validate = null,
        Func<T, HttpContext, Task<string?>>? validateAsync = null)
        where T : class, ISettingsSection, new()
    {
        present ??= v => v;
        group.MapGet($"/{name}", async (ISettingsService s, CancellationToken ct) => present(await s.GetAsync<T>(ct)));
        group.MapPut($"/{name}", async (T input, ISettingsService s, HttpContext http, CancellationToken ct) =>
        {
            var value = merge is null ? input : merge(await s.GetAsync<T>(ct), input);
            if (validate?.Invoke(value) is { } error)
            {
                return Results.Problem(error, statusCode: StatusCodes.Status400BadRequest);
            }

            if (validateAsync is not null && await validateAsync(value, http) is { } problem)
            {
                return Results.Problem(problem, statusCode: StatusCodes.Status400BadRequest);
            }

            await s.SaveAsync(value, ct);
            return Results.Ok(present(value));
        });
    }

    /// <summary>True for an empty value or an absolute http(s) URL.</summary>
    private static string? ValidateMappings(List<PathMapping>? mappings)
    {
        if (mappings is null) return "Path mappings must be a list";
        if (mappings.Count > 20) return "Add at most 20 path mappings";
        return mappings.Any(m => string.IsNullOrWhiteSpace(m.From) || string.IsNullOrWhiteSpace(m.To))
            ? "Each path mapping needs both a Krakarr path and a server path"
            : null;
    }

    private static string? ValidateMediaServer(string name, string? url, string? publicUrl, List<PathMapping>? mappings)
    {
        if (!IsHttpUrl(url)) return $"{name} URL must be an absolute http(s) URL";
        if (!IsHttpUrl(publicUrl)) return $"{name} public URL must be an absolute http(s) URL";
        return ValidateMappings(mappings);
    }

    private static string? ValidateMetadata(MetadataSettings s)
    {
        if (s.ReleaseRegion is { } r && (r.Length != 2 || !r.All(char.IsAsciiLetterUpper)))
            return "Release region must be a two-letter country code (ISO 3166-1), e.g. US or ES";
        return s.OmdbDailyLimit is < 0 or > 100_000 ? "OMDb daily requests must be between 0 (off) and 100,000" : null;
    }

    private static string? ValidateDownloadClient(DownloadClientSettings s, KrakarrPaths paths)
    {
        // Relative paths are resolved against the working directory, as the engine does.
        if (!string.IsNullOrWhiteSpace(s.DownloadDirectory)
            && (s.DownloadDirectory.Contains('\0') || paths.Protected.Contains(Path.GetFullPath(s.DownloadDirectory))))
            return "The download directory can't be inside Krakarr's config directory or a system folder";
        if (s.Client is not (DownloadClientKind.Embedded or DownloadClientKind.QBittorrent)) return "Choose the built-in client or qBittorrent for torrents";
        if (s.Direct is null || s.Direct.MaxActive is < 1 or > DirectDownloadSettings.MaxActiveLimit)
            return $"Between 1 and {DirectDownloadSettings.MaxActiveLimit} direct downloads can run at once";
        if (s.Direct.MaxDownloadRateKiB < 0) return "The direct download limit can't be negative";
        if (s.Client != DownloadClientKind.QBittorrent) return null;
        if (string.IsNullOrWhiteSpace(s.QBittorrent.Tag)) return "A qBittorrent tag is required so Krakarr only manages its own torrents";
        var valid = Uri.TryCreate(s.QBittorrent.Url, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https");
        return valid ? null : "qBittorrent URL must be an absolute http(s) URL";
    }

    private static string? ValidateSubtitles(SubtitleSettings s, SubtitlePlugins plugins)
    {
        if (s.Languages.Any(string.IsNullOrWhiteSpace)) return "Languages must not be empty";
        if (s.MinimumScoreMovies is < 0 or > 100 || s.MinimumScoreEpisodes is < 0 or > 100) return "Minimum scores must be between 0 and 100";
        return s.Providers
            .Select(p => p.Value.Problem(plugins.ExtraFields(p.Key)) is { } problem ? $"{p.Key}: {problem}" : null)
            .FirstOrDefault(problem => problem is not null);
    }

    private static string? ValidateBackup(BackupSettings s)
    {
        if (s.IntervalDays is < 0 or > 365) return "Backup interval must be between 0 (off) and 365 days";
        return s.RetentionCount is < 1 or > 100 ? "Keep between 1 and 100 backups" : null;
    }

    private static bool IsHttpUrl(string? value) =>
        string.IsNullOrWhiteSpace(value)
        || (Uri.TryCreate(value.Trim(), UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps));

    private static IResult? ValidateProfile(QualityProfile p)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(p.Name)) errors["name"] = ["Name is required"];
        if (p.AllowedQualityIds.Count == 0) errors["allowedQualityIds"] = ["Select at least one quality"];
        if (!p.AllowedQualityIds.Contains(p.CutoffQualityId)) errors["cutoffQualityId"] = ["Cutoff must be one of the allowed qualities"];
        if (p.MaxSizeMb > 0 && p.MinSizeMb > p.MaxSizeMb) errors["maxSizeMb"] = ["Maximum size must be larger than minimum size"];
        p.FormatScores ??= [];
        if (p.FormatScores.Count > 1000) errors["formatScores"] = ["Too many custom format scores"];
        else if (p.FormatScores.GroupBy(s => s.FormatId).Any(g => g.Count() > 1)) errors["formatScores"] = ["Each custom format can only be scored once"];
        // Zero scores change nothing; keep the stored list to the formats that count.
        p.FormatScores = p.FormatScores.Where(s => s.Score != 0).ToList();
        return errors.Count > 0 ? Results.ValidationProblem(errors) : null;
    }

    private static async Task<IResult?> UnknownFormatsAsync(QualityProfile p, KrakarrDbContext db, CancellationToken ct)
    {
        if (p.FormatScores.Count == 0) return null;
        var ids = p.FormatScores.Select(s => s.FormatId).ToList();
        var known = await db.CustomFormats.CountAsync(f => ids.Contains(f.Id), ct);
        return known == ids.Count ? null : Results.ValidationProblem(new Dictionary<string, string[]> { ["formatScores"] = ["Unknown custom format"] });
    }

    private static RootFolderDto ToDto(RootFolder r)
    {
        var accessible = Directory.Exists(r.Path);
        long? free = null;
        if (accessible)
        {
            try
            {
                free = new DriveInfo(r.Path).AvailableFreeSpace;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Free space is informational; it stays unknown when the drive can't be queried.
            }
        }

        return new RootFolderDto(r.Id, r.Path, r.MediaType, r.LibraryId, accessible, free);
    }
}
