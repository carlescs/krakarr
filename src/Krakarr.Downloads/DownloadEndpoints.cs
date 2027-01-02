using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Http;
using Krakarr.Core.Plugins;
using Krakarr.Data;
using Krakarr.Downloads.Clients;
using Krakarr.Downloads.Direct;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Krakarr.Downloads;

/// <param name="SavePath">Optional folder, inside the download directory, a root folder or the external client's path mapping.</param>
/// <param name="MovieId">Optional library movie to import the download into.</param>
/// <param name="SeriesId">Optional library series to import the download into.</param>
public sealed record AddMagnetRequest(string Magnet, string? Category, string? SavePath, bool Paused = false, int? MovieId = null, int? SeriesId = null);

/// <param name="Url">The http(s) address of the file. Credentials in it (https://user:password@host/…) are sent as basic authentication.</param>
/// <param name="Connections">Connections to fetch the file with. One unless the user asks for more; servers without range support always get one.</param>
/// <param name="FileName">Name for the file, with its extension; null takes the server's.</param>
/// <param name="Checksum">Optional MD5, SHA-1, SHA-256 or SHA-512 (hex, optionally prefixed "sha256:") the finished file must have.</param>
public sealed record AddDirectRequest(string Url, string? Category, string? SavePath, bool Paused = false, int? MovieId = null, int? SeriesId = null,
    int Connections = 1, string? FileName = null, string? Checksum = null);

public sealed record GrabReleaseRequest(ReleaseInfo Release, string? Category, int? MovieId = null, int? SeriesId = null);

/// <param name="Available">False while its plugin isn't loaded: then only its name is known.</param>
/// <param name="SeedLimits">It has seeding limits of its own, which apply while Krakarr sets none.</param>
public sealed record DownloadClientDto(string Name, string DisplayName, string? Hint, bool Available, IReadOnlyList<PluginField> Fields, bool SeedLimits);

public enum BulkDownloadAction { Pause, Resume, Remove }

/// <summary>A pause, resume or remove applied to every selected torrent (downloads page multi-selection).</summary>
public sealed record BulkDownloadRequest(IReadOnlyList<string> Hashes, BulkDownloadAction Action, bool DeleteData = false);

public static class DownloadEndpoints
{
    /// <summary>Most torrents one bulk request may name.</summary>
    private const int MaxBulkHashes = 5_000;

    /// <summary>Content type of an uploaded .torrent file.</summary>
    public const string TorrentContentType = "application/x-bittorrent";

    public static IEndpointRouteBuilder MapDownloadEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/downloads").WithTags("Downloads");

        group.MapGet("/", List);
        group.MapPost("/magnet", AddMagnet);
        group.MapPost("/direct", AddDirect);

        // The .torrent file is the raw body (application/x-bittorrent). A cross-site HTML form cannot send that content
        // type without a CORS preflight, so the endpoint needs no antiforgery token.
        group.MapPost("/torrent", AddTorrentFileAsync);
        group.MapPost("/release", GrabRelease);

        // The movie or series (and episodes) of each linked download, for naming and linking them in the UI.
        group.MapGet("/media", ListMedia);

        // Failed imports: list them, import again, or dismiss them.
        group.MapGet("/import-issues", ListImportIssues);
        group.MapPost("/import-issues/{id:int}/retry", RetryImportIssueAsync);
        group.MapDelete("/import-issues/{id:int}", DismissImportIssueAsync);
        group.MapPost("/{hash}/pause", Pause);
        group.MapPost("/{hash}/resume", Resume);
        group.MapDelete("/{hash}", Remove);
        group.MapPost("/bulk", BulkAsync);
        group.MapGet("/{hash}/details", GetDetailsAsync);

        // Which client new torrents go to and whether it is reachable, plus the other clients still running because
        // they own downloads.
        group.MapGet("/client", GetClientStatusAsync);

        // Test a (possibly unsaved) configuration. A masked password or API key means "use the stored one", which needs the stored URL.
        group.MapPost("/client/test", TestClientAsync);

        app.MapGet("/api/v1/settings/download-clients", ListClientsAsync).WithTags("Settings"); // below /settings, so for admins only
        app.MapBlocklistEndpoints();
        return app;
    }

    private static IReadOnlyList<TorrentStatus> List(ITorrentEngine engine) =>
        engine.GetStatuses();

    private static Task<IResult> AddMagnet(AddMagnetRequest req, ITorrentEngine engine, ManualDownloadLinks links, SavePathGuard savePaths, CancellationToken ct) =>
        AddAsync(async () => await links.AddAsync(
            new ManualDownloadLink(req.MovieId, req.SeriesId), req.Category,
            new AddTorrentOptions { SavePath = await savePaths.CheckAsync(req.SavePath, ct), Paused = req.Paused },
            o => engine.AddMagnetAsync(req.Magnet, o, ct), ct));

    private static Task<IResult> AddDirect(AddDirectRequest req, IDirectDownloads direct, ManualDownloadLinks links, SavePathGuard savePaths, CancellationToken ct) =>
        AddAsync(async () => await links.AddAsync(
            new ManualDownloadLink(req.MovieId, req.SeriesId), req.Category,
            new AddTorrentOptions { SavePath = await savePaths.CheckAsync(req.SavePath, ct), Paused = req.Paused },
            o => direct.AddAsync(new DirectDownloadRequest(req.Url, req.Connections, req.FileName, req.Checksum), o, ct), ct));

    private static Task<IResult> GrabRelease(GrabReleaseRequest req, IDownloadService downloads, ManualDownloadLinks links, ReleaseLinks releaseLinks, CancellationToken ct) =>
        AddAsync(() => links.AddAsync(
            new ManualDownloadLink(req.MovieId, req.SeriesId), req.Category, new AddTorrentOptions(),
            o => downloads.GrabAsync(releaseLinks.Restore(req.Release), o, ct), ct));

    private static Task<IReadOnlyList<DownloadMediaInfo>> ListMedia(DownloadMedia media, CancellationToken ct) =>
        media.ListAsync(ct);

    private static Task<IReadOnlyList<ImportIssue>> ListImportIssues(ImportIssues issues, CancellationToken ct) =>
        issues.ListAsync(ct);

    private static async Task<IResult> RetryImportIssueAsync(int id, ImportIssues issues, CancellationToken ct)
    {
        try
        {
            return await issues.RetryAsync(id, ct) ? Results.NoContent() : Results.NotFound();
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<IResult> DismissImportIssueAsync(int id, ImportIssues issues, CancellationToken ct) =>
        await issues.DismissAsync(id, ct) ? Results.NoContent() : Results.NotFound();

    private static Task<IResult> Pause(string hash, ITorrentEngine engine) =>
        Control(() => engine.PauseAsync(hash));

    private static Task<IResult> Resume(string hash, ITorrentEngine engine) =>
        Control(() => engine.ResumeAsync(hash));

    private static Task<IResult> Remove(string hash, bool? deleteData, ITorrentEngine engine) =>
        Control(() => engine.RemoveAsync(hash, deleteData ?? false));

    private static async Task<IResult> BulkAsync(BulkDownloadRequest req, ITorrentEngine engine)
    {
        if (req.Hashes is null || req.Hashes.Count is 0 or > MaxBulkHashes)
        {
            return Results.Problem($"Select between 1 and {MaxBulkHashes} torrents.", statusCode: 400);
        }

        if (!Enum.IsDefined(req.Action)) return Results.Problem("Unknown action.", statusCode: 400);

        // Torrents that are already gone (removed elsewhere) are skipped: they count as neither done nor failed.
        var names = engine.GetStatuses()
            .DistinctBy(t => t.InfoHash, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(t => t.InfoHash, t => t.Name, StringComparer.OrdinalIgnoreCase);
        var (affected, errors) = (0, new List<string>());
        foreach (var hash in req.Hashes.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!names.TryGetValue(hash, out var name)) continue;
            try
            {
                await (req.Action switch
                {
                    BulkDownloadAction.Pause => engine.PauseAsync(hash),
                    BulkDownloadAction.Resume => engine.ResumeAsync(hash),
                    _ => engine.RemoveAsync(hash, req.DeleteData),
                });
                affected++;
            }
            catch (KeyNotFoundException)
            {
                // Removed while the bulk action ran.
            }
            catch (Exception ex) when (ex is DownloadClientException or InvalidOperationException or HttpRequestException or IOException or UnauthorizedAccessException)
            {
                errors.Add($"{name}: {PublicError.Describe(ex)}");
            }
        }

        return Results.Ok(new BulkResult(affected, errors));
    }

    private static async Task<IResult> GetDetailsAsync(string hash, ITorrentEngine engine, CancellationToken ct)
    {
        try
        {
            return await engine.GetDetailsAsync(hash, ct) is { } details ? Results.Ok(TorrentPrivacy.Hide(details)) : Results.NotFound();
        }
        catch (Exception ex) when (ex is DownloadClientException or InvalidOperationException)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static async Task<object> GetClientStatusAsync(DownloadClientRouter router, DownloadClientDirectory directory, ISettingsService settings, CancellationToken ct)
    {
        var s = await settings.GetAsync<DownloadClientSettings>(ct);
        var client = router.Get(s.Client);
        return new
        {
            client.Name,
            client.DisplayName,
            Connected = client.LastError is null,
            Error = client.LastError,
            Scope = directory.Find(s.Client)?.Scope(s.Clients.GetValueOrDefault(s.Client)?.Settings ?? []),
            Others = router.All
                .Where(c => c.Name != s.Client && c.IsActive)
                .Select(c => new { c.Name, c.DisplayName, Connected = c.LastError is null, Error = c.LastError })
                .ToList(),
        };
    }

    /// <summary>The external clients there are to choose from, and those set up whose plugin isn't loaded.</summary>
    private static async Task<IReadOnlyList<DownloadClientDto>> ListClientsAsync(DownloadClientDirectory directory, ISettingsService settings, CancellationToken ct)
    {
        var known = (await settings.GetAsync<DownloadClientSettings>(ct)).Clients.Keys;
        return directory.Clients.Where(c => c.Descriptor.Features.HasFlag(DownloadClientFeatures.Torrents))
            .Select(c => new DownloadClientDto(c.Name, c.DisplayName, c.Descriptor.Hint, true, c.Descriptor.Fields, c.Descriptor.Features.HasFlag(DownloadClientFeatures.SeedLimits)))
            .Concat(known.Where(name => directory.Find(name) is null).Select(name => new DownloadClientDto(name, name, null, false, [], false)))
            .OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async Task<DownloadClientTestResult> TestClientAsync(DownloadClientSettings input, DownloadClientRouter router, DownloadClientDirectory directory, ISettingsService settings, CancellationToken ct)
    {
        var stored = await settings.GetAsync<DownloadClientSettings>(ct);
        input = directory.Restore(input, stored);
        if (DownloadClients.IsExternal(input.Client) && directory.Find(input.Client) is null)
            return new DownloadClientTestResult(false, null, $"The plugin of the download client '{input.Client}' isn't loaded");

        return await router.Get(input.Client).TestAsync(input, ct);
    }

    /// <summary>Adds a torrent and maps the expected failures to problem responses.</summary>
    /// <summary>Adds an uploaded .torrent file, sent as the raw request body, optionally linked to a library title.</summary>
    private static async Task<IResult> AddTorrentFileAsync(
        HttpRequest request,
        string? category,
        int? movieId,
        int? seriesId,
        ITorrentEngine engine,
        ManualDownloadLinks links,
        CancellationToken ct)
    {
        if (!string.Equals(request.ContentType, TorrentContentType, StringComparison.OrdinalIgnoreCase))
        {
            return Results.Problem($"Send the torrent file as the request body with Content-Type {TorrentContentType}",
                statusCode: StatusCodes.Status415UnsupportedMediaType);
        }

        if (request.ContentLength is not { } length || length is 0 or > BoundedContent.MaxTorrentBytes)
        {
            return Results.Problem("Torrent file must be between 1 byte and 10 MB", statusCode: 400);
        }

        // Read straight into an exactly sized array (a MemoryStream + ToArray would hold the file twice).
        var data = new byte[length];
        try
        {
            await request.Body.ReadExactlyAsync(data, ct);
        }
        catch (EndOfStreamException)
        {
            return Results.Problem("The torrent file is shorter than its Content-Length", statusCode: 400);
        }

        return await AddAsync(() => links.AddAsync(
            new ManualDownloadLink(movieId, seriesId), category, new AddTorrentOptions(),
            o => engine.AddTorrentAsync(data, o, ct), ct));
    }

    private static async Task<IResult> AddAsync(Func<Task<Download>> add)
    {
        try
        {
            return Results.Ok(await add());
        }
        catch (KeyNotFoundException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status404NotFound);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or HttpRequestException)
        {
            return Results.Problem(PublicError.Describe(ex), statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<IResult> Control(Func<Task> action)
    {
        try
        {
            await action();
            return Results.NoContent();
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (Exception ex) when (ex is DownloadClientException or InvalidOperationException)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
