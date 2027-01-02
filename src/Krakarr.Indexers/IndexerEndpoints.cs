using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Http;
using Krakarr.Data;
using Krakarr.Media.Parsing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Indexers;

public sealed record IndexerTestResult(bool Success, string? Message, IndexerCapabilities? Capabilities);

/// <summary>A Prowlarr indexer as offered for import; <c>ExistingId</c> is set when it was imported before.</summary>
public sealed record ProwlarrIndexerDto(int Id, string Name, string Protocol, bool Supported, bool Enabled, int Priority, int? ExistingId);

public sealed record ProwlarrListResult(bool Success, string? Message, IReadOnlyList<ProwlarrIndexerDto> Indexers);

public sealed record ProwlarrImportRequest(string Url, string ApiKey, IReadOnlyList<int> IndexerIds);

public sealed record ProwlarrImportResult(int Added, int Updated);

public sealed record SearchResultDto(ReleaseInfo Release, string Quality, string? ParsedTitle, int? ParsedYear) : IReleaseRow<SearchResultDto>
{
    public SearchResultDto WithRelease(ReleaseInfo release) => this with { Release = release };
}

/// <summary>The manual search's query string.</summary>
/// <param name="IndexerIds">Comma-separated ids of the indexers to search; null = all enabled ones.</param>
public sealed record IndexerSearchQuery(
    string? Query, SearchType? Type, string? ImdbId, int? TmdbId, int? TvdbId, int? Season, int? Episode, string? IndexerIds);

/// <summary>An enabled indexer that manual search can target.</summary>
public sealed record SearchIndexerDto(int Id, string Name);

public static class IndexerEndpoints
{
    public static IEndpointRouteBuilder MapIndexerEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/indexers").WithTags("Indexers");

        group.MapGet("/", ListAsync);

        // Indexers that failed their last query and how long searches skip them.
        group.MapGet("/status", ListStatus);
        group.MapGet("/{id:int}", GetAsync);
        group.MapPost("/", CreateAsync);
        group.MapPut("/{id:int}", UpdateAsync);
        group.MapDelete("/{id:int}", DeleteAsync);

        // Tests a (possibly unsaved) configuration. Testing a saved indexer successfully ends its failure backoff.
        group.MapPost("/test", TestAsync);

        // Capabilities (search modes + categories) of a possibly unsaved indexer configuration.
        group.MapPost("/capabilities", GetCapabilitiesAsync);

        // Indexers configured in a Prowlarr instance, to import them as Torznab feeds.
        group.MapPost("/prowlarr/list", ListProwlarrIndexersAsync);

        // Adds the chosen Prowlarr indexers, or refreshes the API key and protocol of ones imported before (and their seeding limits while they have none).
        group.MapPost("/prowlarr/import", ImportFromProwlarrAsync);

        // Enabled indexers that manual search can target (no URLs or API keys, so managers can list them too).
        app.MapGet("/api/v1/search/indexers", ListSearchIndexersAsync).WithTags("Search");

        // Manual search across indexers (Prowlarr-style). With "Accept: application/x-ndjson" the results stream in as each indexer answers (SearchStream).
        app.MapGet("/api/v1/search", SearchAsync).WithTags("Search");

        return app;
    }

    private static async Task<IEnumerable<Indexer>> ListAsync(KrakarrDbContext db, CancellationToken ct) =>
        (await db.Indexers.AsNoTracking().OrderBy(i => i.Priority).ThenBy(i => i.Name).ToListAsync(ct)).Select(i => Masked(i, db));

    private static IReadOnlyList<IndexerStatus> ListStatus(IndexerBackoff backoff) =>
        backoff.All;

    private static async Task<IResult> GetAsync(int id, KrakarrDbContext db, CancellationToken ct) =>
        await db.Indexers.FindAsync([id], ct) is { } indexer ? Results.Ok(Masked(indexer, db)) : Results.NotFound();

    private static async Task<IResult> CreateAsync(Indexer input, KrakarrDbContext db, CancellationToken ct)
    {
        if (Validate(input) is { } problem) return problem;
        if (input.ApiKey == Secrets.Mask) return ApiKeyProblem("Enter the API key"); // a new indexer has no stored one
        input.DefaultLanguage = NormalizeLanguage(input.DefaultLanguage);
        if (await db.Indexers.AnyAsync(i => i.Name == input.Name, ct))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["name"] = ["An indexer with this name already exists"] });

        input.Id = 0;
        input.Added = DateTimeOffset.UtcNow;
        db.Indexers.Add(input);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/v1/indexers/{input.Id}", Masked(input, db));
    }

    private static async Task<IResult> UpdateAsync(int id, Indexer input, KrakarrDbContext db, IndexerBackoff backoff, CancellationToken ct)
    {
        if (Validate(input) is { } problem) return problem;
        var existing = await db.Indexers.FindAsync([id], ct);
        if (existing is null) return Results.NotFound();
        input.ApiKey = Secrets.Restore(input.ApiKey, existing.ApiKey, input.BaseUrl, existing.BaseUrl);
        if (SecretsProblem(input) is { } secret) return ApiKeyProblem(secret);

        existing.Name = input.Name;
        existing.Protocol = input.Protocol;
        existing.BaseUrl = input.BaseUrl;
        existing.ApiPath = input.ApiPath;
        existing.ApiKey = input.ApiKey;
        existing.MovieCategories = input.MovieCategories;
        existing.TvCategories = input.TvCategories;
        existing.Enabled = input.Enabled;
        existing.EnableRss = input.EnableRss;
        existing.Priority = input.Priority;
        existing.MinimumSeeders = input.MinimumSeeders;
        existing.DefaultLanguage = NormalizeLanguage(input.DefaultLanguage);
        existing.SeedRatio = input.SeedRatio;
        existing.SeedTimeMinutes = input.SeedTimeMinutes;
        await db.SaveChangesAsync(ct);
        backoff.Reset(id); // the fix may be in the new settings, so give it a fresh start
        return Results.Ok(Masked(existing, db));
    }

    private static async Task<IResult> DeleteAsync(int id, KrakarrDbContext db, IndexerBackoff backoff, CancellationToken ct)
    {
        var deleted = await db.Indexers.Where(i => i.Id == id).ExecuteDeleteAsync(ct);
        backoff.Reset(id);
        return deleted > 0 ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> TestAsync(Indexer input, KrakarrDbContext db, ITorznabClient client, IndexerBackoff backoff, CancellationToken ct)
    {
        await RestoreApiKeyAsync(input, db, ct);
        if (SecretsProblem(input) is { } secret) return Results.Ok(new IndexerTestResult(false, secret, null));
        try
        {
            var caps = await client.GetCapabilitiesAsync(input, forceRefresh: true, ct);
            await client.SearchAsync(input, new SearchCriteria { Rss = true, Limit = 5 }, ct);
            if (input.Id > 0) backoff.Reset(input.Id);
            return Results.Ok(new IndexerTestResult(true, null, caps));
        }
        catch (Exception ex) when (ex is IndexerException or HttpRequestException or TaskCanceledException)
        {
            return Results.Ok(new IndexerTestResult(false, PublicError.Describe(ex), null));
        }
    }

    private static async Task<IResult> GetCapabilitiesAsync(Indexer input, KrakarrDbContext db, ITorznabClient client, CancellationToken ct)
    {
        if (Validate(input) is { } problem) return problem;
        await RestoreApiKeyAsync(input, db, ct);
        if (SecretsProblem(input) is { } secret) return Results.Ok(new IndexerTestResult(false, secret, null));
        try
        {
            return Results.Ok(new IndexerTestResult(true, null, await client.GetCapabilitiesAsync(input, forceRefresh: true, ct)));
        }
        catch (Exception ex) when (ex is IndexerException or HttpRequestException or TaskCanceledException)
        {
            return Results.Ok(new IndexerTestResult(false, PublicError.Describe(ex), null));
        }
    }

    private static async Task<IResult> ListProwlarrIndexersAsync(ProwlarrConnection input, IProwlarrClient prowlarr, KrakarrDbContext db, CancellationToken ct)
    {
        if (ValidateProwlarr(input) is { } problem) return problem;
        try
        {
            var indexers = await prowlarr.GetIndexersAsync(input, ct);
            var existing = await ExistingFeedsAsync(db, ct);
            return Results.Ok(new ProwlarrListResult(true, null, indexers
                .Select(i => new ProwlarrIndexerDto(i.Id, i.Name, i.Protocol, i.Supported, i.Enabled, i.Priority,
                    existing.TryGetValue(ProwlarrClient.FeedUrl(input.Url, i.Id), out var id) ? id : null))
                .ToList()));
        }
        catch (Exception ex) when (ex is IndexerException or HttpRequestException or TaskCanceledException)
        {
            return Results.Ok(new ProwlarrListResult(false, PublicError.Describe(ex), []));
        }
    }

    private static async Task<IResult> ImportFromProwlarrAsync(ProwlarrImportRequest input, IProwlarrClient prowlarr, KrakarrDbContext db, CancellationToken ct)
    {
        var connection = new ProwlarrConnection(input.Url, input.ApiKey);
        if (ValidateProwlarr(connection) is { } problem) return problem;

        IReadOnlyList<ProwlarrIndexer> available;
        try
        {
            available = await prowlarr.GetIndexersAsync(connection, ct);
        }
        catch (Exception ex) when (ex is IndexerException or HttpRequestException or TaskCanceledException)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["url"] = [PublicError.Describe(ex)] });
        }

        var wanted = input.IndexerIds.ToHashSet();
        var chosen = available.Where(i => wanted.Contains(i.Id) && i.Supported).ToList();
        var existing = await ExistingFeedsAsync(db, ct);
        var names = (await db.Indexers.AsNoTracking().Select(i => i.Name).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int added = 0, updated = 0;
        foreach (var p in chosen)
        {
            var feedUrl = ProwlarrClient.FeedUrl(connection.Url, p.Id);
            if (existing.TryGetValue(feedUrl, out var existingId))
            {
                var current = await db.Indexers.FindAsync([existingId], ct);
                if (current is null) continue;
                current.ApiKey = connection.ApiKey;
                current.ApiPath = "/api";
                current.Protocol = IndexerProtocol.Torznab;
                current.SeedRatio ??= p.SeedRatio; // limits entered here win
                current.SeedTimeMinutes ??= p.SeedTimeMinutes;
                updated++;
                continue;
            }

            var name = UniqueName(p.Name, names);
            names.Add(name);
            db.Indexers.Add(new Indexer
            {
                Name = name,
                Protocol = IndexerProtocol.Torznab,
                BaseUrl = feedUrl,
                ApiPath = "/api",
                ApiKey = connection.ApiKey,
                MovieCategories = ProwlarrClient.SuggestCategories(p.Categories, 2000, 2999, 2000),
                TvCategories = ProwlarrClient.SuggestCategories(p.Categories, 5000, 5999, 5000),
                Enabled = p.Enabled,
                EnableRss = p.Enabled && p.SupportsRss,
                Priority = p.Priority,
                SeedRatio = p.SeedRatio,
                SeedTimeMinutes = p.SeedTimeMinutes,
            });
            added++;
        }

        await db.SaveChangesAsync(ct);
        return Results.Ok(new ProwlarrImportResult(added, updated));
    }

    private static async Task<List<SearchIndexerDto>> ListSearchIndexersAsync(KrakarrDbContext db, CancellationToken ct) =>
        await db.Indexers.AsNoTracking()
            .Where(i => i.Enabled)
            .OrderBy(i => i.Priority)
            .ThenBy(i => i.Name)
            .Select(i => new SearchIndexerDto(i.Id, i.Name))
            .ToListAsync(ct);

    private static async Task<IResult> SearchAsync(
        [AsParameters] IndexerSearchQuery query, HttpRequest request, IIndexerSearchService search, ReleaseLinks links, CancellationToken ct)
    {
        List<int>? ids = null;
        if (!string.IsNullOrWhiteSpace(query.IndexerIds))
        {
            ids = [];
            foreach (var part in query.IndexerIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!int.TryParse(part, out var id))
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["indexerIds"] = ["Indexer ids must be integers"] });
                ids.Add(id);
            }
        }

        var criteria = new SearchCriteria
        {
            Type = query.Type ?? SearchType.Generic,
            Query = query.Query,
            ImdbId = query.ImdbId,
            TmdbId = query.TmdbId,
            TvdbId = query.TvdbId,
            Season = query.Season,
            Episode = query.Episode,
        };

        if (SearchStream.Requested(request))
        {
            var run = await search.StartAsync(criteria, ids, ct);
            return SearchStream.Result(run.EventsAsync(ToSearchResults, r => r.Release, ct), links);
        }

        var result = await search.SearchAsync(criteria, ids, ct);
        return Results.Ok(new
        {
            Results = links.Hide(ToSearchResults(result.Releases)),
            result.Errors,
            result.Indexers,
        });
    }

    /// <summary>Parsed search results, most seeders first.</summary>
    private static IReadOnlyList<SearchResultDto> ToSearchResults(IReadOnlyList<ReleaseInfo> releases) =>
        releases
            .Select(r =>
            {
                var parsed = ReleaseParser.Parse(r.Title);
                return new SearchResultDto(r, parsed.Quality.Name, parsed.Title, parsed.Year);
            })
            .OrderByDescending(r => r.Release.Seeders ?? 0)
            .ToList();

    /// <summary>The indexer as responses show it: detached, so the mask can't be saved, and without its API key.</summary>
    private static Indexer Masked(Indexer indexer, KrakarrDbContext db)
    {
        db.Entry(indexer).State = EntityState.Detached;
        indexer.ApiKey = Secrets.Hide(indexer.ApiKey);
        return indexer;
    }

    /// <summary>Replaces a masked API key with the saved indexer's, unless the URL changed (see <see cref="SecretsProblem"/>).</summary>
    private static async Task RestoreApiKeyAsync(Indexer input, KrakarrDbContext db, CancellationToken ct)
    {
        if (input.ApiKey != Secrets.Mask) return;
        var stored = await db.Indexers.AsNoTracking().Where(i => i.Id == input.Id).Select(i => new { i.BaseUrl, i.ApiKey }).FirstOrDefaultAsync(ct);
        if (stored is not null) input.ApiKey = Secrets.Restore(input.ApiKey, stored.ApiKey, input.BaseUrl, stored.BaseUrl);
    }

    private static string? SecretsProblem(Indexer input) => Secrets.Problem("indexer URL", "API key", input.ApiKey);

    private static IResult ApiKeyProblem(string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { ["apiKey"] = [message] });

    private static string? NormalizeLanguage(string? code) => string.IsNullOrWhiteSpace(code) ? null : MediaLanguages.Normalize(code);

    /// <summary>Indexer ids keyed by their feed URL (trailing slash trimmed), to recognise Prowlarr feeds imported before.</summary>
    private static async Task<Dictionary<string, int>> ExistingFeedsAsync(KrakarrDbContext db, CancellationToken ct)
    {
        var rows = await db.Indexers.AsNoTracking().Select(i => new { i.Id, i.BaseUrl }).ToListAsync(ct);
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows) result.TryAdd(ProwlarrClient.NormalizeUrl(row.BaseUrl), row.Id);
        return result;
    }

    /// <summary>The Prowlarr name, or "Name (Prowlarr)", "Name (Prowlarr 2)"… when an indexer already has it.</summary>
    internal static string UniqueName(string name, IReadOnlySet<string> taken)
    {
        if (!taken.Contains(name)) return name;
        var candidate = $"{name} (Prowlarr)";
        for (var n = 2; taken.Contains(candidate); n++) candidate = $"{name} (Prowlarr {n})";
        return candidate;
    }

    private static IResult? ValidateProwlarr(ProwlarrConnection input)
    {
        var errors = new Dictionary<string, string[]>();
        if (!Uri.TryCreate(input.Url?.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            errors["url"] = ["A valid http(s) URL is required"];
        if (string.IsNullOrWhiteSpace(input.ApiKey)) errors["apiKey"] = ["The Prowlarr API key is required"];
        return errors.Count > 0 ? Results.ValidationProblem(errors) : null;
    }

    private static IResult? Validate(Indexer input)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(input.Name)) errors["name"] = ["Name is required"];
        if (!Uri.TryCreate(input.BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            errors["baseUrl"] = ["A valid http(s) URL is required"];
        if (!string.IsNullOrWhiteSpace(input.DefaultLanguage) && !MediaLanguages.IsKnown(input.DefaultLanguage))
            errors["defaultLanguage"] = ["Unknown language"];
        if (input.SeedRatio is { } ratio && !(ratio >= 0 && double.IsFinite(ratio))) errors["seedRatio"] = ["The seed ratio can't be negative"];
        if (input.SeedTimeMinutes < 0) errors["seedTimeMinutes"] = ["The seed time can't be negative"];
        return errors.Count > 0 ? Results.ValidationProblem(errors) : null;
    }
}
