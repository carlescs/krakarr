using System.Runtime.CompilerServices;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Logging;
using Krakarr.Core.Metadata;
using Krakarr.Core.Telemetry;
using Krakarr.Data;
using Krakarr.Downloads;
using Krakarr.Indexers;
using Krakarr.Media.CustomFormats;
using Krakarr.Media.Files;
using Krakarr.Media.Parsing;
using Krakarr.Subtitles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Krakarr.Movies;

/// <param name="ExistingPath">Use this existing folder as-is (library import) instead of building one from the naming format.</param>
public sealed record AddMovieRequest(
    int TmdbId,
    int QualityProfileId,
    string RootFolderPath,
    bool Monitored = true,
    bool SearchForMovie = true,
    string? ExistingPath = null,
    MinimumAvailability MinimumAvailability = MinimumAvailability.Released,
    IReadOnlyList<string>? Languages = null);

public sealed class MovieService(
    KrakarrDbContext db,
    ITmdbClient tmdb,
    ISettingsService settings,
    IIndexerSearchService indexerSearch,
    IDownloadService downloads,
    IEventHub eventHub,
    ILogger<MovieService> logger,
    Krakarr.Core.Push.IPushNotifier? push = null,
    CustomFormatCache? formatCache = null,
    TimeProvider? time = null)
{
    /// <summary>The library's compiled custom formats (cached until they are edited).</summary>
    public Task<CustomFormatSet> FormatsAsync(CancellationToken ct = default) =>
        formatCache?.GetAsync(db.CustomFormats, ct) ?? Task.FromResult(CustomFormatSet.Empty);

    public async Task<Movie> AddAsync(AddMovieRequest request, CancellationToken ct = default)
    {
        if (await db.Movies.AnyAsync(m => m.TmdbId == request.TmdbId, ct))
        {
            throw new InvalidOperationException("Movie is already in the library");
        }

        if (!await db.QualityProfiles.AnyAsync(p => p.Id == request.QualityProfileId, ct))
        {
            throw new InvalidOperationException("Quality profile does not exist");
        }

        var lookup = await tmdb.GetMovieAsync(request.TmdbId, ct);
        var media = await settings.GetAsync<MediaManagementSettings>(ct);

        var movie = new Movie
        {
            TmdbId = lookup.TmdbId,
            ImdbId = lookup.ImdbId,
            Title = lookup.Title,
            OriginalTitle = lookup.OriginalTitle,
            SortTitle = MediaTitles.SortTitle(lookup.Title),
            Year = lookup.Year,
            Overview = lookup.Overview,
            PosterUrl = lookup.PosterUrl,
            FanartUrl = lookup.FanartUrl,
            Runtime = lookup.Runtime,
            Monitored = request.Monitored,
            MinimumAvailability = request.MinimumAvailability,
            QualityProfileId = request.QualityProfileId,
            Languages = request.Languages is null ? null : MediaLanguages.Clean(request.Languages),
            Path = string.Empty,
        };
        MovieReleases.Apply(movie, lookup.ReleaseDates, MapStatus(lookup.Status), Today);
        await ApplyCollectionAsync(movie, lookup.Collection, ct);
        await ApplyAlternateTitlesAsync(movie, lookup, ct);
        var roots = await db.RootFolders.AsNoTracking().Where(r => r.MediaType == MediaType.Movie).Select(r => new { r.Path, r.LibraryId }).ToListAsync(ct);
        movie.Path = LibraryPaths.ResolveItemFolder(roots.Select(r => r.Path).ToList(), request.RootFolderPath, request.ExistingPath,
            () => MovieNaming.BuildFolderName(movie, media.MovieFolderFormat));
        // The root folder decides the library the movie is listed in.
        movie.LibraryId = LibraryPaths.LibraryOf(roots.Select(r => (r.Path, r.LibraryId)), movie.Path) ?? throw new InvalidOperationException($"{movie.Path} is not in a library's root folder");
        if (await db.Movies.AnyAsync(m => m.Path == movie.Path, ct))
        {
            throw new InvalidOperationException($"Another movie already uses {movie.Path}");
        }

        db.Movies.Add(movie);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Added movie {Title} ({Year})", movie.Title, movie.Year);
        await eventHub.PublishAsync(EventNames.MovieUpdated, new { movie.Id }, ct);
        if (await MediaRequestUpdates.ApproveMatchingAsync(db, MediaType.Movie, movie.TmdbId, null, movie.Id, ct, push) > 0)
        {
            await eventHub.PublishAsync(EventNames.RequestsUpdated, null, ct);
        }
        return movie;
    }

    /// <summary>Refreshes metadata from TMDB and rescans the movie's folder on disk for added, replaced or removed files.</summary>
    public async Task RefreshAsync(Movie movie, CancellationToken ct = default)
    {
        MetadataException? metadataError = null;
        try
        {
            var lookup = await tmdb.GetMovieAsync(movie.TmdbId, ct);
            if (lookup.ImdbId is not null && lookup.ImdbId != movie.ImdbId)
            {
                movie.ImdbId = lookup.ImdbId;
                RatingsInfo.Reset(movie); // scores of the old id; the ratings task looks the new one up
            }
            movie.Title = lookup.Title;
            movie.OriginalTitle = lookup.OriginalTitle;
            movie.SortTitle = MediaTitles.SortTitle(lookup.Title);
            movie.Year = lookup.Year;
            movie.Overview = lookup.Overview;
            movie.PosterUrl = lookup.PosterUrl ?? movie.PosterUrl;
            movie.FanartUrl = lookup.FanartUrl ?? movie.FanartUrl;
            movie.Runtime = lookup.Runtime;
            MovieReleases.Apply(movie, lookup.ReleaseDates, MapStatus(lookup.Status), Today);
            await ApplyCollectionAsync(movie, lookup.Collection, ct);
            if (movie.Id > 0) await db.Entry(movie).Collection(m => m.AlternateTitles).LoadAsync(ct);
            await ApplyAlternateTitlesAsync(movie, lookup, ct);
        }
        catch (MetadataException ex)
        {
            metadataError = ex;
        }

        await RescanDiskAsync(movie, ct);
        if (metadataError is not null) throw metadataError;
    }

    /// <summary>Syncs the movie's video file and sidecar/embedded subtitles with what is currently in <see cref="Movie.Path"/>.</summary>
    public async Task RescanDiskAsync(Movie movie, CancellationToken ct = default)
    {
        var existing = movie.MovieFile
            ?? (movie.MovieFileId is { } fid ? await db.MovieFiles.FirstOrDefaultAsync(f => f.Id == fid, ct) : null)
            ?? await db.MovieFiles.FirstOrDefaultAsync(f => f.MovieId == movie.Id, ct);
        var files = MediaFolder.VideoFiles(movie.Path);
        var historyEntries = new List<HistoryEntry>();
        bool subtitlesChanged;

        if (files.Count == 0)
        {
            subtitlesChanged = existing is not null;
            if (existing is not null)
            {
                ForgetFile(movie, existing);
                historyEntries.Add(FileDeleted(movie, existing));
            }
        }
        else
        {
            var (source, size) = files[0];
            var relativePath = Path.GetRelativePath(movie.Path, source);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            subtitlesChanged = existing is not null && string.Equals(existing.RelativePath, relativePath, comparison)
                ? await KeepFileAsync(movie, existing, source, size, relativePath, ct)
                : await ReplaceFileAsync(movie, existing, source, size, relativePath, historyEntries, ct);
        }

        await db.SaveChangesAsync(ct);
        foreach (var entry in historyEntries)
        {
            await eventHub.PublishAsync(EventNames.HistoryAdded, entry, ct);
        }

        if (subtitlesChanged)
        {
            await eventHub.PublishAsync(EventNames.SubtitlesUpdated, new { MovieId = (int?)movie.Id, SeriesId = (int?)null }, ct);
        }

        await eventHub.PublishAsync(EventNames.MovieUpdated, new { movie.Id }, ct);
    }

    private void ForgetFile(Movie movie, MovieFile file)
    {
        movie.MovieFileId = null;
        movie.MovieFile = null;
        db.MovieFiles.Remove(file);
    }

    private HistoryEntry FileDeleted(Movie movie, MovieFile file)
    {
        var deleted = new HistoryEntry
        {
            EventType = HistoryEventType.FileDeleted,
            SourceTitle = file.RelativePath,
            MovieId = movie.Id,
            QualityId = file.QualityId,
            Message = "File no longer on disk",
        };
        db.History.Add(deleted);
        return deleted;
    }

    private static string FolderName(Movie movie) => Path.GetFileName(Path.TrimEndingDirectorySeparator(movie.Path));

    private static string? ReleaseGroupOf(string fileName, string folderName) =>
        ReleaseParser.Parse(fileName).ReleaseGroup ?? ReleaseParser.Parse(folderName).ReleaseGroup;

    /// <summary>The known file is still there: refreshes it if its size changed. True when its subtitles may have changed.</summary>
    private async Task<bool> KeepFileAsync(Movie movie, MovieFile existing, string source, long size, string relativePath, CancellationToken ct)
    {
        var changed = false;
        existing.RelativePath = relativePath;
        if (existing.Size != size)
        {
            var folderName = FolderName(movie);
            existing.Size = size;
            var parsedQuality = QualityOf(source, folderName);
            if (parsedQuality != Qualities.Unknown) existing.QualityId = parsedQuality.Id;
            var parsedGroup = ReleaseGroupOf(Path.GetFileNameWithoutExtension(source), folderName);
            if (parsedGroup is not null) existing.ReleaseGroup = parsedGroup;
            existing.EmbeddedSubtitles = null;
            existing.MediaInfo = null; // read again below, which also corrects the quality
            existing.LastSubtitleSearch = null;
            existing.SubtitlesNotFound = null;
            changed = true;
        }

        movie.MovieFileId = existing.Id;
        movie.MovieFile = existing;
        return await SubtitleService.SyncMovieFileAsync(db, movie.Path, existing, ct) || changed;
    }

    /// <summary>Another file is on disk: drops the known one and imports the found one.</summary>
    private async Task<bool> ReplaceFileAsync(Movie movie, MovieFile? existing, string source, long size, string relativePath,
        List<HistoryEntry> historyEntries, CancellationToken ct)
    {
        if (existing is not null)
        {
            if (!File.Exists(Path.Combine(movie.Path, existing.RelativePath)))
            {
                historyEntries.Add(FileDeleted(movie, existing));
            }

            ForgetFile(movie, existing);
            await db.SaveChangesAsync(ct);
        }

        var folderName = FolderName(movie);
        var fileName = Path.GetFileNameWithoutExtension(source);
        var movieFile = new MovieFile
        {
            MovieId = movie.Id,
            RelativePath = relativePath,
            Size = size,
            QualityId = QualityOf(source, folderName).Id,
            ReleaseGroup = ReleaseGroupOf(fileName, folderName),
            SceneName = fileName,
        };
        db.MovieFiles.Add(movieFile);
        await db.SaveChangesAsync(ct);

        movie.MovieFileId = movieFile.Id;
        movie.MovieFile = movieFile;
        // Reads the headers too, which may correct the quality.
        await SubtitleService.SyncMovieFileAsync(db, movie.Path, movieFile, ct);
        var imported = new HistoryEntry
        {
            EventType = HistoryEventType.Imported,
            SourceTitle = Path.GetFileName(source),
            MovieId = movie.Id,
            QualityId = movieFile.QualityId,
            Message = "Imported existing file",
            Notice = new(Silent: true),
        };
        db.History.Add(imported);
        historyEntries.Add(imported);
        return true;
    }

    public static Quality QualityOf(string file, string folderName)
    {
        var q = ReleaseParser.ParseQuality(Path.GetFileName(file));
        return q != Qualities.Unknown ? q : ReleaseParser.ParseQuality(folderName);
    }

    /// <summary>Links the movie to its TMDB collection, creating or updating the collection row. Does not save.</summary>
    private async Task ApplyCollectionAsync(Movie movie, CollectionLookup? lookup, CancellationToken ct)
    {
        if (lookup is null)
        {
            movie.CollectionId = null;
            movie.Collection = null;
            return;
        }

        var collection = db.MovieCollections.Local.FirstOrDefault(c => c.TmdbId == lookup.TmdbId)
            ?? await db.MovieCollections.FirstOrDefaultAsync(c => c.TmdbId == lookup.TmdbId, ct);
        if (collection is null)
        {
            collection = new MovieCollection { TmdbId = lookup.TmdbId, Name = lookup.Name };
            db.MovieCollections.Add(collection);
        }

        collection.Name = lookup.Name;
        collection.SortName = MediaTitles.SortTitle(lookup.Name);
        collection.PosterUrl = lookup.PosterUrl ?? collection.PosterUrl;
        collection.FanartUrl = lookup.FanartUrl ?? collection.FanartUrl;
        movie.Collection = collection;
    }

    /// <summary>
    /// Replaces the movie's metadata alternate titles (translations, original title, AKAs) with the ones from TMDB in the
    /// languages worth keeping. <see cref="Movie.AlternateTitles"/> must be loaded. Does not save.
    /// </summary>
    private async Task ApplyAlternateTitlesAsync(Movie movie, MovieLookup lookup, CancellationToken ct)
    {
        var keep = await AlternateTitleLanguages.ForAsync(db, settings, movie.Languages, lookup.OriginalLanguage, ct);
        var titles = AlternateTitles.Select(lookup.AlternateTitles, [movie.Title], ReleaseParser.NormalizeTitle, keep);
        db.AlternateTitles.RemoveRange(AlternateTitles.Sync(movie.AlternateTitles, AlternateTitleSource.Metadata, titles, ReleaseParser.NormalizeTitle));
    }

    /// <summary>Loads <see cref="Movie.AlternateTitles"/> for matching and searching, unless already loaded.</summary>
    public async Task EnsureAlternateTitlesAsync(Movie movie, CancellationToken ct = default)
    {
        if (movie.Id == 0) return;
        var entry = db.Entry(movie);
        if (entry.State != EntityState.Detached)
        {
            var collection = entry.Collection(m => m.AlternateTitles);
            if (!collection.IsLoaded) await collection.LoadAsync(ct);
            return;
        }

        if (movie.AlternateTitles.Count == 0)
        {
            movie.AlternateTitles = await db.AlternateTitles.AsNoTracking().Where(t => t.MovieId == movie.Id).ToListAsync(ct);
        }
    }

    /// <summary>Deletes collections that no movie in the library belongs to any more.</summary>
    public static Task<int> PruneCollectionsAsync(KrakarrDbContext db, CancellationToken ct = default) =>
        db.MovieCollections.Where(c => !db.Movies.Any(m => m.CollectionId == c.Id)).ExecuteDeleteAsync(ct);

    /// <summary>Searches all indexers for a movie and evaluates every release.</summary>
    /// <param name="automatic">Krakarr grabs the best one itself: a PROPER or REPACK then only replaces a recent file.</param>
    public async Task<(IReadOnlyList<ReleaseDecision> Decisions, IReadOnlyList<IndexerError> Errors, IReadOnlyList<IndexerQueryStatus> Indexers)> SearchAsync(
        Movie movie, bool automatic = false, CancellationToken ct = default)
    {
        var profile = movie.QualityProfile ?? await db.QualityProfiles.FirstAsync(p => p.Id == movie.QualityProfileId, ct);
        var formats = await FormatsAsync(ct);
        var existing = await ExistingFileAsync(movie, profile, formats, ct);
        await EnsureAlternateTitlesAsync(movie, ct);

        var result = await indexerSearch.SearchAsync(Criteria(movie, await SearchCategoriesAsync(movie, ct)), ct: ct);

        movie.LastSearched = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        var languages = (await settings.GetAsync<LanguageSettings>(ct)).For(movie.Languages);
        var blocklist = await FailedDownloads.ForMovieAsync(db, movie.Id, ct);
        return (MovieDecisionEngine.Evaluate(movie, profile, existing, result.Releases,
            new(languages, formats, blocklist, await RevisionRulesAsync(automatic, ct))), result.Errors, result.Indexers);
    }

    /// <summary>Interactive search that hands out evaluated releases as each indexer answers (see <see cref="SearchStream"/>).</summary>
    public async IAsyncEnumerable<SearchStreamEvent<ReleaseDecisionDto>> SearchStreamAsync(Movie movie, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var profile = movie.QualityProfile ?? await db.QualityProfiles.FirstAsync(p => p.Id == movie.QualityProfileId, ct);
        var formats = await FormatsAsync(ct);
        var existing = await ExistingFileAsync(movie, profile, formats, ct);
        var languages = (await settings.GetAsync<LanguageSettings>(ct)).For(movie.Languages);
        var blocklist = await FailedDownloads.ForMovieAsync(db, movie.Id, ct);
        await EnsureAlternateTitlesAsync(movie, ct);

        var criteria = new ReleaseCriteria(languages, formats, blocklist, await RevisionRulesAsync(automatic: false, ct));
        var run = await indexerSearch.StartAsync(Criteria(movie, await SearchCategoriesAsync(movie, ct)), ct: ct);
        movie.LastSearched = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        var events = run.EventsAsync(
            releases => MovieDecisionEngine.Evaluate(movie, profile, existing, releases, criteria).Select(ReleaseDecisionDto.From).ToList(),
            row => row.Release, ct);
        await foreach (var e in events) yield return e;
    }

    /// <summary>Extra indexer categories the movie's library searches.</summary>
    private async Task<IReadOnlyList<int>> SearchCategoriesAsync(Movie movie, CancellationToken ct) =>
        movie.Library?.SearchCategories
        ?? await db.Libraries.AsNoTracking().Where(l => l.Id == movie.LibraryId).Select(l => l.SearchCategories).FirstOrDefaultAsync(ct)
        ?? [];

    internal static SearchCriteria Criteria(Movie movie, IReadOnlyList<int>? extraCategories = null) => new()
    {
        Type = SearchType.Movie,
        ExtraCategories = extraCategories ?? [],
        Query = WithYear(movie.Title, movie.Year),
        ImdbId = movie.ImdbId,
        TmdbId = movie.TmdbId,
        AlternateTitles = movie.AlternateTitles.Select(t => new AlternateTitleInfo(WithYear(t.Title, movie.Year), t.Language)).ToList(),
    };

    private static string WithYear(string title, int year) => year > 0 ? $"{title} {year}" : title;

    /// <summary>Searches and grabs the best approved release. Returns a human readable outcome.</summary>
    public async Task<string> AutoSearchAsync(int movieId, CancellationToken ct = default)
    {
        using var activity = KrakarrTelemetry.StartActivity("movie search");
        activity?.SetTag(KrakarrTelemetry.MediaTypeTag, "movie");
        activity?.SetTag("krakarr.movie.id", movieId);
        try
        {
            var result = await AutoSearchCoreAsync(movieId, ct);
            activity?.SetTag("krakarr.search.result", result);
            return result;
        }
        catch (Exception ex)
        {
            activity.RecordException(ex);
            throw;
        }
    }

    private async Task<string> AutoSearchCoreAsync(int movieId, CancellationToken ct)
    {
        var movie = await db.Movies.Include(m => m.QualityProfile).FirstOrDefaultAsync(m => m.Id == movieId, ct)
            ?? throw new KeyNotFoundException($"Movie {movieId} not found");
        System.Diagnostics.Activity.Current?.SetTag("krakarr.movie.title", movie.Title);

        if (await HasActiveDownloadAsync(movie.Id, ct))
        {
            return $"{movie.Title}: a download is already in progress";
        }

        if (!MovieReleases.IsAvailable(movie, Today))
        {
            return $"{movie.Title}: not available yet (minimum availability: {AvailabilityLabel(movie.MinimumAvailability)})";
        }

        var (decisions, errors, _) = await SearchAsync(movie, automatic: true, ct);
        var best = decisions.FirstOrDefault(d => d.Approved);
        if (best is null)
        {
            var suffix = errors.Count > 0 ? $" ({errors.Count} indexer error(s))" : string.Empty;
            return $"{movie.Title}: no acceptable releases among {decisions.Count} result(s){suffix}";
        }

        await GrabAsync(movie, best.Release, ct);
        return $"{movie.Title}: grabbed {best.Release.Title}";
    }

    public async Task<Download> GrabAsync(Movie movie, ReleaseInfo release, CancellationToken ct = default)
    {
        var parsed = Media.Parsing.ReleaseParser.Parse(release.Title);
        var quality = parsed.Quality;
        var download = await downloads.GrabAsync(release, new AddTorrentOptions
        {
            Category = "movies",
            MediaType = MediaType.Movie,
            MovieId = movie.Id,
            QualityId = quality.Id,
            Revision = parsed.Revision,
            DisplayName = release.Title,
        }, ct);

        var entry = new HistoryEntry
        {
            EventType = HistoryEventType.Grabbed,
            SourceTitle = release.Title,
            MovieId = movie.Id,
            QualityId = quality.Id,
            Indexer = release.IndexerName,
        };
        db.History.Add(entry);
        await db.SaveChangesAsync(ct);
        await eventHub.PublishAsync(EventNames.HistoryAdded, entry, ct);
        logger.LogInformation("Grabbed {Release} for {Movie}", LogValue.Clean(release.Title), LogValue.Clean(movie.Title));
        return download;
    }

    public Task<bool> HasActiveDownloadAsync(int movieId, CancellationToken ct = default) =>
        db.Downloads.AnyAsync(d => d.MovieId == movieId && !d.Imported && d.ImportMessage == null, ct);

    private async Task<ExistingFile?> ExistingFileAsync(Movie movie, QualityProfile profile, CustomFormatSet formats, CancellationToken ct)
    {
        if (movie.MovieFileId is not { } fileId) return null;
        var file = await db.MovieFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId, ct);
        return file is null ? null : ExistingFile.From(file, profile, formats);
    }

    private async Task<RevisionRules> RevisionRulesAsync(bool automatic, CancellationToken ct) =>
        RevisionRules.For(await settings.GetAsync<AutomationSettings>(ct), (time ?? TimeProvider.System).GetUtcNow(), automatic);

    /// <summary>UTC date used for release-date and availability checks.</summary>
    public DateOnly Today => TodayOf(time ?? TimeProvider.System);

    /// <summary>UTC date from <paramref name="time"/> used for release-date and availability checks.</summary>
    public static DateOnly TodayOf(TimeProvider time) => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

    public static string AvailabilityLabel(MinimumAvailability availability) => availability switch
    {
        MinimumAvailability.Announced => "announced",
        MinimumAvailability.InCinemas => "in cinemas",
        _ => "released",
    };

    /// <summary>TMDB status, used only when TMDB has no release dates for the movie.</summary>
    private static MovieStatus MapStatus(string? status) => status switch
    {
        "Released" => MovieStatus.Released,
        _ => MovieStatus.Announced,
    };
}
