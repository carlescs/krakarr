using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Logging;
using Krakarr.Core.Telemetry;
using Krakarr.Data;
using Krakarr.Media.Files;
using Krakarr.Subtitles.Plugins;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Krakarr.Subtitles;

/// <summary>A movie or episode file we manage subtitles for.</summary>
public sealed record SubtitleTarget
{
    public MediaType MediaType { get; init; }
    public int? MovieFileId { get; init; }
    public int? EpisodeFileId { get; init; }
    public int? MovieId { get; init; }
    public int? SeriesId { get; init; }
    public required string VideoPath { get; init; }
    public required string Label { get; init; }
    public required VideoInfo Video { get; init; }
    public string? ImdbId { get; init; }
    public int? TmdbId { get; init; }
    /// <summary>The series' TheTVDB id (episodes only).</summary>
    public int? TvdbId { get; init; }
}

/// <param name="NotFound">When the file was marked "not found" (every provider came up empty, or by hand); automatic searches skip it.</param>
/// <summary>Best subtitle per missing language, regardless of the minimum score (see <see cref="SubtitleService.BestMatchesAsync"/>).</summary>
public sealed record BestSubtitleMatches(IReadOnlyList<string> MissingLanguages, int MinimumScore, IReadOnlyList<ScoredSubtitle> Best, IReadOnlyList<string> Errors);

public sealed record WantedSubtitle(SubtitleTarget Target, IReadOnlyList<string> MissingLanguages, DateTimeOffset? NotFound = null);

/// <summary>Column the wanted list is sorted by; <see cref="Default"/> lists movies first, then episodes by series and season.</summary>
public enum WantedSort { Default, Type, Title, Missing }

/// <summary>One page of the wanted list, with the total for the filter and the totals per filter.</summary>
public sealed record WantedPage(IReadOnlyList<WantedSubtitle> Items, int Total, int Searching, int NotFound);

/// <summary>An external subtitle in a language the video already carries as an embedded track (same forced flag).</summary>
public sealed record RedundantSubtitle(int Id, MediaType MediaType, int? MovieId, int? SeriesId, int? MovieFileId, int? EpisodeFileId, string Label,
    string Language, bool HearingImpaired, bool Forced, string Path, string Provider, DateTimeOffset DateAdded, IReadOnlyList<EmbeddedSubtitle> Embedded);

/// <summary>A slice of the subtitles that duplicate an embedded track, with the total.</summary>
public sealed record RedundantPage(IReadOnlyList<RedundantSubtitle> Items, int Total);

/// <summary>Finds, scores, downloads and tracks external subtitles for library files.</summary>
public sealed class SubtitleService(
    KrakarrDbContext db,
    IEnumerable<ISubtitleProvider> providers,
    ISettingsService settings,
    IEventHub eventHub,
    TimeProvider time,
    ILogger<SubtitleService> logger,
    SubtitlePlugins? plugins = null)
{
    private readonly List<ISubtitleProvider> _builtIn = providers.ToList();

    /// <summary>Any registered in the container (Krakarr registers none itself) and those of the plugins loaded right now, which can change while a long search runs.</summary>
    public IReadOnlyList<ISubtitleProvider> Providers => [.. _builtIn, .. plugins?.Providers ?? []];

    // ---- Targets -----------------------------------------------------------------------------

    public async Task<SubtitleTarget?> GetMovieTargetAsync(int movieFileId, CancellationToken ct = default)
    {
        var row = await db.MovieFiles.AsNoTracking()
            .Join(db.Movies.AsNoTracking(), f => f.MovieId, m => m.Id, (f, m) => new { File = f, Movie = m })
            .FirstOrDefaultAsync(x => x.File.Id == movieFileId, ct);
        return row is null ? null : MovieTarget(row.File, row.Movie);
    }

    private static SubtitleTarget MovieTarget(MovieFile file, Movie movie) => new()
    {
        MediaType = MediaType.Movie,
        MovieFileId = file.Id,
        MovieId = movie.Id,
        VideoPath = Path.Combine(movie.Path, file.RelativePath),
        Label = movie.Year > 0 ? $"{movie.Title} ({movie.Year})" : movie.Title,
        ImdbId = movie.ImdbId,
        TmdbId = movie.TmdbId,
        Video = new VideoInfo
        {
            MediaType = MediaType.Movie,
            Title = movie.Title,
            Year = movie.Year,
            ReleaseName = file.SceneName ?? Path.GetFileNameWithoutExtension(file.RelativePath),
        },
    };

    public async Task<SubtitleTarget?> GetEpisodeTargetAsync(int episodeFileId, CancellationToken ct = default)
    {
        var file = await db.EpisodeFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == episodeFileId, ct);
        if (file is null) return null;
        var series = await db.Series.AsNoTracking().FirstAsync(s => s.Id == file.SeriesId, ct);
        var episode = await db.Episodes.AsNoTracking().Where(e => e.EpisodeFileId == file.Id).OrderBy(e => e.EpisodeNumber).FirstOrDefaultAsync(ct);
        return episode is null ? null : EpisodeTarget(file, series, episode.SeasonNumber, episode.EpisodeNumber);
    }

    private static SubtitleTarget EpisodeTarget(EpisodeFile file, Core.Domain.Series series, int seasonNumber, int episodeNumber)
    {
        // The original release name carries source, group and codec; the renamed library file usually does not.
        var releaseName = file.SceneName ?? Path.GetFileNameWithoutExtension(file.RelativePath);
        return new SubtitleTarget
        {
            MediaType = MediaType.Series,
            EpisodeFileId = file.Id,
            SeriesId = series.Id,
            VideoPath = Path.Combine(series.Path, file.RelativePath),
            Label = $"{series.Title} S{seasonNumber:00}E{episodeNumber:00}",
            ImdbId = series.ImdbId,
            TmdbId = series.TmdbId,
            TvdbId = series.TvdbId,
            Video = new VideoInfo
            {
                MediaType = MediaType.Series,
                // Providers know the series by its metadata title, not by a title the user edited.
                Title = series.MetadataTitle.Length > 0 ? series.MetadataTitle : series.Title,
                Year = series.Year,
                SeasonNumber = seasonNumber,
                EpisodeNumber = episodeNumber,
                ReleaseName = releaseName,
            },
        };
    }

    // ---- Existing subtitles ------------------------------------------------------------------

    /// <summary>
    /// Records subtitle files found next to the video, forgets rows whose file is gone, and reads the subtitle tracks
    /// inside the video the first time the file is seen.
    /// </summary>
    public async Task SyncDiskAsync(SubtitleTarget target, CancellationToken ct = default)
    {
        await SyncEmbeddedAsync(target, ct);
        await SyncSidecarsAsync(db, target.VideoPath, target.MovieFileId, target.EpisodeFileId, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Syncs external subtitle files next to a movie file, and reads embedded subtitle tracks and media info when not read yet.
    /// Does not save changes so the caller can batch saves.
    /// </summary>
    public static Task<bool> SyncMovieFileAsync(KrakarrDbContext db, string moviePath, MovieFile file, CancellationToken ct = default) =>
        SyncFileSubtitlesAsync(db, Path.Combine(moviePath, file.RelativePath), file.Id, null, file, ct);

    /// <summary>
    /// Syncs external subtitle files next to an episode file, and reads embedded subtitle tracks and media info when not read yet.
    /// Does not save changes so the caller can batch saves.
    /// </summary>
    public static Task<bool> SyncEpisodeFileAsync(KrakarrDbContext db, string seriesPath, EpisodeFile file, CancellationToken ct = default) =>
        SyncFileSubtitlesAsync(db, Path.Combine(seriesPath, file.RelativePath), null, file.Id, file, ct);

    private static async Task<bool> SyncFileSubtitlesAsync(
        KrakarrDbContext db, string videoPath, int? movieFileId, int? episodeFileId, ILibraryFile file, CancellationToken ct)
    {
        var changed = false;
        // One read of the headers gives both the media info and the subtitle tracks.
        if (await MediaFileProbe.ProbeAsync(videoPath, file, ct) is { } tracks)
        {
            file.EmbeddedSubtitles ??= EmbeddedSubtitleList.Format(EmbeddedSubtitleList.FromTracks(tracks));
            changed = true;
        }

        if (await SyncSidecarsAsync(db, videoPath, movieFileId, episodeFileId, ct))
        {
            changed = true;
        }

        return changed;
    }

    private static async Task<bool> SyncSidecarsAsync(KrakarrDbContext db, string videoPath, int? movieFileId, int? episodeFileId, CancellationToken ct)
    {
        var changed = false;
        var rows = movieFileId is { } mf
            ? await db.SubtitleFiles.Where(s => s.MovieFileId == mf).ToListAsync(ct)
            : await db.SubtitleFiles.Where(s => s.EpisodeFileId == episodeFileId).ToListAsync(ct);
        foreach (var gone in rows.Where(r => !File.Exists(r.Path)))
        {
            db.SubtitleFiles.Remove(gone);
            changed = true;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var known = rows.Select(r => r.Path).ToHashSet(comparison);
        var baseName = Path.GetFileNameWithoutExtension(videoPath);
        foreach (var path in SidecarFiles.SubtitlesFor(videoPath).Where(p => !known.Contains(p)))
        {
            if (Languages.FromSidecarName(Path.GetFileName(path), baseName) is not { } info) continue;
            db.SubtitleFiles.Add(new SubtitleFile
            {
                MovieFileId = movieFileId,
                EpisodeFileId = episodeFileId,
                Language = info.Language,
                HearingImpaired = info.HearingImpaired,
                Forced = info.Forced,
                Path = path,
                Provider = SubtitleUpgrade.DiskProvider,
            });
            changed = true;
        }

        return changed;
    }

    private async Task SyncEmbeddedAsync(SubtitleTarget target, CancellationToken ct)
    {
        if (await EmbeddedAsync(target, ct) is not null || !File.Exists(target.VideoPath)) return;
        var embedded = EmbeddedSubtitleList.Format(EmbeddedSubtitleList.FromTracks(EmbeddedSubtitles.Read(target.VideoPath)));
        if (target.MovieFileId is { } mf)
            await db.MovieFiles.Where(f => f.Id == mf).ExecuteUpdateAsync(x => x.SetProperty(f => f.EmbeddedSubtitles, embedded), ct);
        else
            await db.EpisodeFiles.Where(f => f.Id == target.EpisodeFileId).ExecuteUpdateAsync(x => x.SetProperty(f => f.EmbeddedSubtitles, embedded), ct);
        if (embedded.Length > 0) logger.LogDebug("Embedded subtitles in {Target}: {Languages}", target.Label, embedded);
    }

    /// <summary>The stored subtitle tracks inside the video ("" = none, null = not read yet).</summary>
    private Task<string?> EmbeddedAsync(SubtitleTarget target, CancellationToken ct) =>
        target.MovieFileId is { } mf
            ? db.MovieFiles.AsNoTracking().Where(f => f.Id == mf).Select(f => f.EmbeddedSubtitles).FirstOrDefaultAsync(ct)
            : db.EpisodeFiles.AsNoTracking().Where(f => f.Id == target.EpisodeFileId).Select(f => f.EmbeddedSubtitles).FirstOrDefaultAsync(ct);

    private Task<List<SubtitleFile>> RowsAsync(SubtitleTarget target, CancellationToken ct) =>
        target.MovieFileId is { } mf
            ? db.SubtitleFiles.Where(s => s.MovieFileId == mf).ToListAsync(ct)
            : db.SubtitleFiles.Where(s => s.EpisodeFileId == target.EpisodeFileId).ToListAsync(ct);

    /// <summary>Wanted languages without a (non-forced) subtitle, external or (when enabled) inside the video.</summary>
    public async Task<IReadOnlyList<string>> MissingLanguagesAsync(SubtitleTarget target, SubtitleSettings s, CancellationToken ct = default)
    {
        var have = (await RowsAsync(target, ct)).Where(r => !r.Forced).Select(r => r.Language).ToHashSet();
        if (s.UseEmbeddedSubtitles) have.UnionWith(EmbeddedSubtitleList.FullLanguages(await EmbeddedAsync(target, ct)));
        return s.Languages.Where(l => !have.Contains(l)).ToList();
    }

    // ---- Search & download -------------------------------------------------------------------

    /// <summary>Queries configured providers (optionally filtered to <paramref name="providers"/>) for the given languages; provider failures are reported, not thrown.</summary>
    public async Task<(IReadOnlyList<SubtitleCandidate> Candidates, IReadOnlyList<string> Errors)> SearchProvidersAsync(
        SubtitleTarget target, IReadOnlyList<string> languages, SubtitleSettings s, CancellationToken ct = default,
        IReadOnlyCollection<string>? providers = null)
    {
        string? hash = null;
        long size = 0;
        if (File.Exists(target.VideoPath))
        {
            size = new FileInfo(target.VideoPath).Length;
            hash = OpenSubtitlesHash.Compute(target.VideoPath);
        }

        var query = new SubtitleQuery
        {
            MediaType = target.MediaType,
            Title = target.Video.Title,
            Year = target.Video.Year,
            ImdbId = target.ImdbId,
            TmdbId = target.TmdbId,
            TvdbId = target.TvdbId,
            SeasonNumber = target.Video.SeasonNumber,
            EpisodeNumber = target.Video.EpisodeNumber,
            Languages = languages,
            FileHash = hash,
            FileSize = size,
        };

        var candidates = new List<SubtitleCandidate>();
        var errors = new List<string>();
        foreach (var provider in ConfiguredProviders(s, providers))
        {
            try
            {
                candidates.AddRange(await provider.SearchAsync(query, s, ct));
            }
            catch (SubtitleProviderException ex)
            {
                errors.Add($"{provider.Name}: {ex.Message}");
                logger.LogWarning("Subtitle search on {Provider} failed: {Message}", provider.Name, ex.Message);
            }
        }

        return (candidates.Where(c => languages.Contains(c.Language)).ToList(), errors);
    }

    /// <summary>
    /// Automatic search: downloads the best acceptable subtitle for each missing wanted language, and upgrades recent
    /// low-scoring downloads (see <see cref="SubtitleUpgrade.Select"/>): they are replaced when a candidate scores higher.
    /// With <paramref name="upgrade"/>, every language that already has a downloaded subtitle is searched too.
    /// Subtitles found on disk have no score and are never replaced, and languages present only inside the video
    /// (see <see cref="SubtitleSettings.UseEmbeddedSubtitles"/>) are not searched.
    /// Returns a short summary for the task log.
    /// </summary>
    public async Task<string> SearchMissingAsync(
        SubtitleTarget target, CancellationToken ct = default, bool upgrade = false, IReadOnlyCollection<string>? providers = null)
    {
        using var activity = KrakarrTelemetry.StartActivity("subtitle search");
        activity?.SetTag("krakarr.subtitle.target", target.Label);
        activity?.SetTag("krakarr.subtitle.upgrade", upgrade);
        try
        {
            var result = await SearchMissingCoreAsync(target, upgrade, providers, ct);
            activity?.SetTag("krakarr.subtitle.result", result);
            return result;
        }
        catch (Exception ex)
        {
            activity.RecordException(ex);
            throw;
        }
    }

    private async Task<string> SearchMissingCoreAsync(
        SubtitleTarget target, bool upgrade, IReadOnlyCollection<string>? providers, CancellationToken ct)
    {
        var s = await settings.GetAsync<SubtitleSettings>(ct);
        await SyncDiskAsync(target, ct);
        var missing = await MissingLanguagesAsync(target, s, ct);
        // Score to beat per language already present; disk subtitles are left alone.
        var current = SubtitleUpgrade.Select(await RowsAsync(target, ct), s, time.GetUtcNow(), upgrade)
            .Where(kv => !missing.Contains(kv.Key)).ToDictionary();
        // Don't query providers that asked us to back off, and leave the file due so it is searched once they allow it.
        if ((missing.Count > 0 || current.Count > 0) && BackoffUntil(s, providers) is { } until)
            return $"{target.Label}: skipped, subtitle providers paused until {until.ToLocalTime():g}";

        await MarkSearchedAsync(target, ct);

        var languages = missing.Concat(current.Keys).ToList();
        if (languages.Count == 0)
        {
            await MarkNotFoundAsync(target, false, ct);
            return $"{target.Label}: all subtitles present";
        }

        var (candidates, providerErrors) = await SearchProvidersAsync(target, languages, s, ct, providers);
        var errors = providerErrors.ToList();
        var downloaded = new List<string>();
        var upgraded = new List<string>();
        foreach (var language in languages)
        {
            var toBeat = current.TryGetValue(language, out var score) ? score : -1;
            var ranked = SubtitleScorer.Rank(target.Video, candidates.Where(c => c.Language == language), s);
            if (await DownloadBestAsync(target, ranked.Where(r => r.Acceptable && r.Score > toBeat).Take(3), s, errors, ct))
            {
                (toBeat >= 0 ? upgraded : downloaded).Add(language);
            }
        }

        var stillMissing = missing.Except(downloaded).ToList();
        await MarkResultAsync(target, stillMissing.Count == 0, errors.Count == 0 && providers is not { Count: > 0 } && ConfiguredProviders(s, null).Any(), ct);
        return $"{target.Label}: {SearchSummary(downloaded, upgraded, stillMissing, errors, nothingWasMissing: current.Count > 0 && missing.Count == 0)}";
    }

    /// <summary>
    /// Marks the file when nothing is missing, or when every configured provider answered and none had a missing language
    /// (<paramref name="conclusive"/>), so the scheduled search stops retrying it. Errors may be transient, and a search
    /// limited to some providers proves nothing.
    /// </summary>
    private async Task MarkResultAsync(SubtitleTarget target, bool complete, bool conclusive, CancellationToken ct)
    {
        if (complete) await MarkNotFoundAsync(target, false, ct);
        else if (conclusive) await MarkNotFoundAsync(target, true, ct);
    }

    /// <summary>Downloads the first of the choices that works; stops early when a provider is out of quota.</summary>
    private async Task<bool> DownloadBestAsync(SubtitleTarget target, IEnumerable<ScoredSubtitle> choices, SubtitleSettings s, List<string> errors,
        CancellationToken ct)
    {
        foreach (var choice in choices)
        {
            try
            {
                await DownloadAsync(target, choice.Candidate, choice.Score, s, ct);
                return true;
            }
            catch (SubtitleProviderException ex)
            {
                errors.Add($"{choice.Candidate.Provider}: {ex.Message}");
                if (ex is SubtitleRateLimitException || ex.Message.Contains("quota", StringComparison.OrdinalIgnoreCase)) return false;
            }
        }

        return false;
    }

    private static string SearchSummary(List<string> downloaded, List<string> upgraded, List<string> stillMissing, List<string> errors, bool nothingWasMissing)
    {
        var parts = new List<string>();
        if (downloaded.Count > 0) parts.Add($"downloaded {string.Join(", ", downloaded)}");
        if (upgraded.Count > 0) parts.Add($"upgraded {string.Join(", ", upgraded)}");
        var nothingNew = nothingWasMissing ? "no better subtitles found" : "nothing suitable found";
        var summary = parts.Count > 0 ? string.Join("; ", parts) : nothingNew;
        if (stillMissing.Count > 0 && parts.Count > 0) summary += $"; still missing {string.Join(", ", stillMissing)}";
        if (errors.Count > 0) summary += $" ({string.Join("; ", errors.Distinct())})";
        return summary;
    }

    /// <summary>
    /// The best subtitle for each missing wanted language, even when it scores below the minimum automatic downloads
    /// need; the hearing-impaired, AI-translated and forced rules still apply, and a wrong episode (score 0) never
    /// qualifies. Nothing is downloaded: the caller confirms each choice and downloads it.
    /// </summary>
    public async Task<BestSubtitleMatches> BestMatchesAsync(SubtitleTarget target, CancellationToken ct = default)
    {
        var s = await settings.GetAsync<SubtitleSettings>(ct);
        await SyncDiskAsync(target, ct);
        var missing = await MissingLanguagesAsync(target, s, ct);
        var minimum = SubtitleScorer.MinimumScore(target.Video, s);
        if (missing.Count == 0) return new BestSubtitleMatches(missing, minimum, [], []);
        if (BackoffUntil(s) is { } until)
            return new BestSubtitleMatches(missing, minimum, [], [$"Subtitle providers paused until {until.ToLocalTime():g}"]);

        var (candidates, errors) = await SearchProvidersAsync(target, missing, s, ct);
        var best = new List<ScoredSubtitle>();
        foreach (var language in missing)
        {
            var top = SubtitleScorer.Rank(target.Video, candidates.Where(c => c.Language == language), s, ignoreMinimum: true)
                .FirstOrDefault(r => r.Acceptable && r.Score > 0);
            if (top is not null) best.Add(top);
        }

        return new BestSubtitleMatches(missing, minimum, best, errors);
    }

    /// <summary>
    /// When every selected configured provider asked us to back off (rate limit or quota), the earliest time one of
    /// them can be queried again; null when at least one can be queried now.
    /// </summary>
    public DateTimeOffset? BackoffUntil(SubtitleSettings s, IReadOnlyCollection<string>? providers = null)
    {
        DateTimeOffset? earliest = null;
        foreach (var provider in ConfiguredProviders(s, providers))
        {
            if (provider.BackoffUntil is not { } until) return null;
            if (earliest is null || until < earliest) earliest = until;
        }

        return earliest;
    }

    private IEnumerable<ISubtitleProvider> ConfiguredProviders(SubtitleSettings s, IReadOnlyCollection<string>? providers)
    {
        var configured = Providers.Where(p => p.IsConfigured(s));
        if (providers is not { Count: > 0 }) return configured;
        var allowed = new HashSet<string>(providers, StringComparer.OrdinalIgnoreCase);
        return configured.Where(p => allowed.Contains(p.Name));
    }

    /// <summary>Downloads a subtitle and stores it next to the video as "{video}.{lang}[.hi][.forced].{ext}".</summary>
    /// <param name="manual">Picked by hand in the interactive search: automatic upgrades leave it alone.</param>
    /// <summary>
    /// The candidate comes from the client in a manual download, and the extension from the provider's file name:
    /// keep both to a plain language code and a subtitle extension so the file can't land outside the video's folder.
    /// </summary>
    private static string SafeSubtitlePath(SubtitleTarget target, SubtitleCandidate candidate, string extension)
    {
        if (!IsSafeLanguageCode(candidate.Language))
            throw new SubtitleProviderException($"Invalid subtitle language '{candidate.Language}'");
        if (!SidecarFiles.IsSubtitle("x" + extension))
            throw new SubtitleProviderException($"Unsupported subtitle format '{extension}'");
        var path = SubtitlePath(target.VideoPath, candidate.Language, candidate.HearingImpaired, candidate.Forced, extension);
        if (!string.Equals(Path.GetDirectoryName(path), Path.GetDirectoryName(target.VideoPath) ?? ".", StringComparison.Ordinal))
            throw new SubtitleProviderException("Invalid subtitle path");
        return path;
    }

    public async Task<SubtitleFile> DownloadAsync(SubtitleTarget target, SubtitleCandidate candidate, int? score, SubtitleSettings? s = null, CancellationToken ct = default,
        bool manual = false)
    {
        s ??= await settings.GetAsync<SubtitleSettings>(ct);
        var provider = Providers.FirstOrDefault(p => p.Name == candidate.Provider)
            ?? throw new SubtitleProviderException($"Unknown subtitle provider {candidate.Provider}");
        if (!File.Exists(target.VideoPath))
            throw new SubtitleProviderException($"Video file not found: {target.VideoPath}");

        using var activity = KrakarrTelemetry.StartActivity("subtitle download");
        activity?.SetTag("krakarr.subtitle.provider", provider.Name);
        activity?.SetTag("krakarr.subtitle.language", candidate.Language);
        activity?.SetTag("krakarr.subtitle.score", score);
        var content = await provider.DownloadAsync(candidate, s, ct);
        if (content.Data.Length == 0) throw new SubtitleProviderException("Downloaded subtitle is empty");

        var path = SafeSubtitlePath(target, candidate, content.Extension);
        await File.WriteAllBytesAsync(path, content.Data, ct);

        // One subtitle per language/flags: replace a previous one.
        var rows = await RowsAsync(target, ct);
        foreach (var old in rows.Where(r => r.Language == candidate.Language && r.Forced == candidate.Forced))
        {
            if (old.Path != path && File.Exists(old.Path)) File.Delete(old.Path);
            db.SubtitleFiles.Remove(old);
        }

        var row = new SubtitleFile
        {
            MovieFileId = target.MovieFileId,
            EpisodeFileId = target.EpisodeFileId,
            Language = candidate.Language,
            HearingImpaired = candidate.HearingImpaired,
            Forced = candidate.Forced,
            Path = path,
            Provider = provider.Name,
            Score = score,
            Release = candidate.ReleaseNames.FirstOrDefault() ?? candidate.FileName,
            Manual = manual,
            DateAdded = time.GetUtcNow(),
        };
        db.SubtitleFiles.Add(row);
        var entry = new HistoryEntry
        {
            EventType = HistoryEventType.SubtitleDownloaded,
            SourceTitle = row.Release ?? Path.GetFileName(path),
            MovieId = target.MovieId,
            SeriesId = target.SeriesId,
            Language = candidate.Language,
            Message = $"{Languages.Name(candidate.Language)} for {target.Label} from {provider.Name}" + (score is { } sc ? $" (score {sc})" : string.Empty),
        };
        db.History.Add(entry);
        await db.SaveChangesAsync(ct);

        logger.LogInformation("Downloaded {Language} subtitle for {Target} from {Provider} (score {Score})", LogValue.Clean(candidate.Language), LogValue.Clean(target.Label), provider.Name, score);
        await eventHub.PublishAsync(EventNames.HistoryAdded, entry, ct);
        await eventHub.PublishAsync(EventNames.SubtitlesUpdated, new { target.MovieId, target.SeriesId }, ct);
        return row;
    }

    /// <summary>Letters, digits and dashes only ("en", "pt-br", "zh-tw"): safe to put in a file name.</summary>
    internal static bool IsSafeLanguageCode(string? language) =>
        !string.IsNullOrEmpty(language) && language.Length <= 16 && language.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    public static string SubtitlePath(string videoPath, string language, bool hearingImpaired, bool forced, string extension)
    {
        var dir = Path.GetDirectoryName(videoPath) ?? ".";
        var name = Path.GetFileNameWithoutExtension(videoPath) + "." + language
            + (hearingImpaired ? ".hi" : string.Empty)
            + (forced ? ".forced" : string.Empty)
            + (extension.StartsWith('.') ? extension : "." + extension);
        return Path.Combine(dir, name);
    }

    private async Task MarkSearchedAsync(SubtitleTarget target, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (target.MovieFileId is { } mf)
            await db.MovieFiles.Where(f => f.Id == mf).ExecuteUpdateAsync(x => x.SetProperty(f => f.LastSubtitleSearch, now), ct);
        else
            await db.EpisodeFiles.Where(f => f.Id == target.EpisodeFileId).ExecuteUpdateAsync(x => x.SetProperty(f => f.LastSubtitleSearch, now), ct);
    }

    /// <summary>
    /// Sets or clears the "not found" mark; a first mark is kept. Only movie files are marked automatically: episode
    /// subtitles often appear days after airing, so episode files are only marked by hand (<see cref="MarkAllNotFoundAsync"/>),
    /// but finding their subtitles clears the mark. Publishes <see cref="EventNames.SubtitlesUpdated"/> when the mark
    /// changes so the wanted list and its counts refresh.
    /// </summary>
    private async Task MarkNotFoundAsync(SubtitleTarget target, bool notFound, CancellationToken ct)
    {
        int changed;
        if (target.MovieFileId is not { } mf)
        {
            if (notFound || target.EpisodeFileId is not { } ef) return;
            changed = await db.EpisodeFiles.Where(f => f.Id == ef && f.SubtitlesNotFound != null).ExecuteUpdateAsync(x => x.SetProperty(f => f.SubtitlesNotFound, (DateTimeOffset?)null), ct);
        }
        else if (notFound)
        {
            var now = time.GetUtcNow();
            changed = await db.MovieFiles.Where(f => f.Id == mf && f.SubtitlesNotFound == null).ExecuteUpdateAsync(x => x.SetProperty(f => f.SubtitlesNotFound, now), ct);
            if (changed > 0) logger.LogInformation("No subtitles found for {Target} on any provider; it will not be searched automatically again", target.Label);
        }
        else
        {
            changed = await db.MovieFiles.Where(f => f.Id == mf && f.SubtitlesNotFound != null).ExecuteUpdateAsync(x => x.SetProperty(f => f.SubtitlesNotFound, (DateTimeOffset?)null), ct);
        }

        if (changed > 0) await eventHub.PublishAsync(EventNames.SubtitlesUpdated, new { target.MovieId, target.SeriesId }, ct);
    }

    /// <summary>
    /// Clears the "not found" mark of one movie or episode file (or of every marked file when neither is given) and makes
    /// it due, so the scheduled search tries it again. Returns how many files were reset.
    /// </summary>
    public async Task<int> RetryNotFoundAsync(int? movieFileId, CancellationToken ct = default, int? episodeFileId = null)
    {
        var count = 0;
        if (episodeFileId is null)
        {
            var movies = db.MovieFiles.Where(f => f.SubtitlesNotFound != null);
            if (movieFileId is { } id) movies = movies.Where(f => f.Id == id);
            count += await movies.ExecuteUpdateAsync(x => x
                .SetProperty(f => f.SubtitlesNotFound, (DateTimeOffset?)null)
                .SetProperty(f => f.LastSubtitleSearch, (DateTimeOffset?)null), ct);
        }

        if (movieFileId is null)
        {
            var episodes = db.EpisodeFiles.Where(f => f.SubtitlesNotFound != null);
            if (episodeFileId is { } id) episodes = episodes.Where(f => f.Id == id);
            count += await episodes.ExecuteUpdateAsync(x => x
                .SetProperty(f => f.SubtitlesNotFound, (DateTimeOffset?)null)
                .SetProperty(f => f.LastSubtitleSearch, (DateTimeOffset?)null), ct);
        }

        if (count > 0)
        {
            logger.LogInformation("Subtitles: retrying {Count} file(s) where nothing was found", count);
            await eventHub.PublishAsync(EventNames.SubtitlesUpdated, new { MovieId = (int?)null, SeriesId = (int?)null }, ct);
        }

        return count;
    }

    /// <summary>
    /// Marks one movie or episode file "not found" by hand (e.g. the best subtitle on offer was not good enough), so the
    /// scheduled search stops retrying it until it is retried. A file already marked keeps its mark. Returns 1 when marked.
    /// </summary>
    public async Task<int> MarkFileNotFoundAsync(int? movieFileId, int? episodeFileId, CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        var count = 0;
        if (movieFileId is { } mf)
            count = await db.MovieFiles.Where(f => f.Id == mf && f.SubtitlesNotFound == null).ExecuteUpdateAsync(x => x.SetProperty(f => f.SubtitlesNotFound, now), ct);
        else if (episodeFileId is { } ef)
            count = await db.EpisodeFiles.Where(f => f.Id == ef && f.SubtitlesNotFound == null).ExecuteUpdateAsync(x => x.SetProperty(f => f.SubtitlesNotFound, now), ct);
        if (count > 0) await eventHub.PublishAsync(EventNames.SubtitlesUpdated, new { MovieId = (int?)null, SeriesId = (int?)null }, ct);
        return count;
    }

    /// <summary>
    /// Marks every movie and episode file still missing a wanted language "not found", so the scheduled search stops
    /// retrying them until they are retried (or replaced, or the wanted languages or providers change). Files already
    /// marked keep their mark. Returns how many files were marked.
    /// </summary>
    public async Task<int> MarkAllNotFoundAsync(CancellationToken ct = default)
    {
        // Ids only: the wanted scan already works from slim rows.
        var movieIds = new List<int>();
        var episodeIds = new List<int>();
        await foreach (var file in WantedFilesAsync(false, ct))
            (file.MediaType == MediaType.Movie ? movieIds : episodeIds).Add(file.Id);

        var now = time.GetUtcNow();
        var count = 0;
        foreach (var chunk in movieIds.Chunk(500))
            count += await db.MovieFiles.Where(f => chunk.Contains(f.Id) && f.SubtitlesNotFound == null)
                .ExecuteUpdateAsync(x => x.SetProperty(f => f.SubtitlesNotFound, now), ct);
        foreach (var chunk in episodeIds.Chunk(500))
            count += await db.EpisodeFiles.Where(f => chunk.Contains(f.Id) && f.SubtitlesNotFound == null)
                .ExecuteUpdateAsync(x => x.SetProperty(f => f.SubtitlesNotFound, now), ct);

        if (count > 0)
        {
            logger.LogInformation("Subtitles: marked {Count} file(s) as not found; they will not be searched automatically until retried", count);
            await eventHub.PublishAsync(EventNames.SubtitlesUpdated, new { MovieId = (int?)null, SeriesId = (int?)null }, ct);
        }

        return count;
    }

    // ---- Wanted -------------------------------------------------------------------------------

    /// <summary>
    /// Library files missing at least one wanted language (based on known subtitle rows and embedded tracks).
    /// <paramref name="notFound"/>: true = only files marked "not found", false = only unmarked files.
    /// </summary>
    public async Task<IReadOnlyList<WantedSubtitle>> WantedAsync(int limit, CancellationToken ct = default, bool? notFound = null)
    {
        var files = new List<WantedFile>(Math.Min(limit, 1000));
        await foreach (var file in WantedFilesAsync(notFound, ct))
        {
            files.Add(file);
            if (files.Count >= limit) break;
        }

        return await WantedTargetsAsync(files, ct);
    }

    /// <summary>
    /// Builds the targets of a slice of wanted files in a few batched queries (one per media type and chunk) rather than
    /// one to three queries per file. Keeps the order of <paramref name="files"/>; files whose target is gone are skipped.
    /// </summary>
    private async Task<List<WantedSubtitle>> WantedTargetsAsync(IReadOnlyList<WantedFile> files, CancellationToken ct)
    {
        var movies = await MovieTargetsAsync(files.Where(f => f.MediaType == MediaType.Movie).Select(f => f.Id), ct);
        var episodes = await EpisodeTargetsAsync(files.Where(f => f.MediaType == MediaType.Series).Select(f => f.Id), ct);

        var result = new List<WantedSubtitle>(files.Count);
        foreach (var file in files)
            if ((file.MediaType == MediaType.Movie ? movies : episodes).TryGetValue(file.Id, out var target))
                result.Add(new WantedSubtitle(target, file.Missing, file.NotFound));
        return result;
    }

    /// <summary>Targets of movie files by file id, a chunk of files per query.</summary>
    private async Task<Dictionary<int, SubtitleTarget>> MovieTargetsAsync(IEnumerable<int> fileIds, CancellationToken ct)
    {
        var movies = new Dictionary<int, SubtitleTarget>();
        foreach (var chunk in fileIds.Chunk(500))
            foreach (var row in await db.MovieFiles.AsNoTracking().Where(f => chunk.Contains(f.Id))
                         .Join(db.Movies.AsNoTracking(), f => f.MovieId, m => m.Id, (f, m) => new { File = f, Movie = m })
                         .ToListAsync(ct))
                movies[row.File.Id] = MovieTarget(row.File, row.Movie);
        return movies;
    }

    /// <summary>Targets of episode files by file id, a chunk of files per query; each series is loaded once.</summary>
    private async Task<Dictionary<int, SubtitleTarget>> EpisodeTargetsAsync(IEnumerable<int> fileIds, CancellationToken ct)
    {
        var episodes = new Dictionary<int, SubtitleTarget>();
        var seriesById = new Dictionary<int, Core.Domain.Series>();
        foreach (var chunk in fileIds.Chunk(500))
        {
            var rows = await db.EpisodeFiles.AsNoTracking().Where(f => chunk.Contains(f.Id)).ToListAsync(ct);
            // The first episode each file holds (multi-episode files name the lowest), from the (EpisodeFileId, EpisodeNumber) index.
            var firstEpisodes = (await db.Episodes.AsNoTracking()
                    .Where(e => e.EpisodeFileId != null && chunk.Contains(e.EpisodeFileId.Value))
                    .Select(e => new { FileId = e.EpisodeFileId!.Value, e.SeasonNumber, e.EpisodeNumber })
                    .ToListAsync(ct))
                .GroupBy(e => e.FileId)
                .ToDictionary(g => g.Key, g => g.MinBy(e => e.EpisodeNumber)!);
            var missingSeries = rows.Select(r => r.SeriesId).Distinct().Where(id => !seriesById.ContainsKey(id)).ToList();
            if (missingSeries.Count > 0)
                foreach (var series in await db.Series.AsNoTracking().Where(x => missingSeries.Contains(x.Id)).ToListAsync(ct))
                    seriesById[series.Id] = series;
            foreach (var file in rows)
                if (firstEpisodes.TryGetValue(file.Id, out var episode) && seriesById.TryGetValue(file.SeriesId, out var series))
                    episodes[file.Id] = EpisodeTarget(file, series, episode.SeasonNumber, episode.EpisodeNumber);
        }

        return episodes;
    }

    /// <summary>
    /// One page of the files missing a wanted language, sorted on the server so the list can be scrolled page by page.
    /// Only the page's targets are built; the rest of the list stays as slim rows.
    /// </summary>
    public async Task<WantedPage> WantedPageAsync(int page, int pageSize, CancellationToken ct = default, bool? notFound = null,
        WantedSort sort = WantedSort.Default, bool desc = false)
    {
        var files = new List<WantedFile>();
        int searching = 0, marked = 0;
        await foreach (var file in WantedFilesAsync(null, ct))
        {
            if (file.NotFound is null) searching++;
            else marked++;
            if (notFound is null || (file.NotFound is not null) == notFound) files.Add(file);
        }

        // List.Sort is not stable: ties fall back to the default order (the index in the list).
        var keyed = files.Select((f, i) => (File: f, Index: i)).ToList();
        int Compare((WantedFile File, int Index) a, (WantedFile File, int Index) b)
        {
            var c = sort switch
            {
                WantedSort.Type => a.File.MediaType.CompareTo(b.File.MediaType),
                WantedSort.Missing => a.File.Missing.Count.CompareTo(b.File.Missing.Count),
                WantedSort.Title => CompareTitles(a.File, b.File),
                _ => a.Index.CompareTo(b.Index),
            };
            if (c == 0) return a.Index.CompareTo(b.Index);
            return desc ? -c : c;
        }
        keyed.Sort(Compare);

        var items = await WantedTargetsAsync(keyed.Skip((page - 1) * pageSize).Take(pageSize).Select(k => k.File).ToList(), ct);

        return new WantedPage(items, files.Count, searching, marked);
    }

    private static int CompareTitles(WantedFile a, WantedFile b)
    {
        var c = string.CompareOrdinal(a.SortTitle, b.SortTitle);
        if (c == 0) c = a.Number1.CompareTo(b.Number1);
        if (c == 0) c = a.Number2.CompareTo(b.Number2);
        return c;
    }

    /// <summary>How many files are missing a wanted language: still searched automatically, and marked "not found".</summary>
    public async Task<(int Searching, int NotFound)> WantedCountsAsync(CancellationToken ct = default)
    {
        int searching = 0, notFound = 0;
        await foreach (var file in WantedFilesAsync(null, ct))
        {
            if (file.NotFound is null) searching++;
            else notFound++;
        }

        return (searching, notFound);
    }

    /// <summary>A file missing a wanted language. Sorting by title uses the sort title, then year (movies) or season and episode.</summary>
    private sealed record WantedFile(MediaType MediaType, int Id, IReadOnlyList<string> Missing, DateTimeOffset? NotFound, string SortTitle, int Number1, int Number2);

    /// <summary>
    /// Files missing a wanted language, movies first, from slim rows (no targets are built). Episode files no episode points
    /// at are left out: they have no target to search for.
    /// </summary>
    private async IAsyncEnumerable<WantedFile> WantedFilesAsync(bool? notFound, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var s = await settings.GetAsync<SubtitleSettings>(ct);
        if (s.Languages.Count == 0) yield break;

        var subs = await db.SubtitleFiles.AsNoTracking().Where(x => !x.Forced)
            .Select(x => new { x.MovieFileId, x.EpisodeFileId, x.Language }).ToListAsync(ct);
        var movieLangs = subs.Where(x => x.MovieFileId != null).ToLookup(x => x.MovieFileId!.Value, x => x.Language);
        var episodeLangs = subs.Where(x => x.EpisodeFileId != null).ToLookup(x => x.EpisodeFileId!.Value, x => x.Language);

        var wanted = s.Languages.Distinct().ToList();
        var useEmbedded = s.UseEmbeddedSubtitles;

        var movieRows = await WithNotFound(db.MovieFiles.AsNoTracking(), notFound)
            .Join(db.Movies.AsNoTracking(), f => f.MovieId, m => m.Id, (f, m) => new { f.Id, f.EmbeddedSubtitles, f.SubtitlesNotFound, m.SortTitle, m.Year })
            .OrderBy(f => f.Id).ToListAsync(ct);
        foreach (var file in movieRows)
        {
            if (MissingLanguages(wanted, movieLangs[file.Id], useEmbedded ? file.EmbeddedSubtitles : null) is { } missing)
                yield return new WantedFile(MediaType.Movie, file.Id, missing, file.SubtitlesNotFound, file.SortTitle, file.Year, 0);
        }
        movieRows = null;

        // A few hundred series at most: one shared title per series instead of one string per episode row.
        var seriesTitles = await db.Series.AsNoTracking().Select(x => new { x.Id, x.SortTitle }).ToDictionaryAsync(x => x.Id, x => x.SortTitle, ct);

        // One grouped scan of the (EpisodeFileId, EpisodeNumber) index instead of a lookup per file; the inner join also
        // leaves out files no episode points at.
        var firstEpisodes = db.Episodes.Where(e => e.EpisodeFileId != null)
            .GroupBy(e => e.EpisodeFileId!.Value)
            .Select(g => new { FileId = g.Key, Episode = g.Min(e => e.EpisodeNumber) });
        foreach (var file in await WithNotFound(db.EpisodeFiles.AsNoTracking(), notFound)
                     .Join(firstEpisodes, f => f.Id, e => e.FileId,
                         (f, e) => new { f.Id, f.SeriesId, f.SeasonNumber, f.EmbeddedSubtitles, f.SubtitlesNotFound, e.Episode })
                     .OrderBy(f => f.SeriesId).ThenBy(f => f.SeasonNumber).ThenBy(f => f.Id)
                     .ToListAsync(ct))
        {
            if (MissingLanguages(wanted, episodeLangs[file.Id], useEmbedded ? file.EmbeddedSubtitles : null) is { } missing)
                yield return new WantedFile(MediaType.Series, file.Id, missing, file.SubtitlesNotFound, seriesTitles.GetValueOrDefault(file.SeriesId, ""), file.SeasonNumber, file.Episode);
        }
    }

    /// <summary>true = only files marked "not found", false = only unmarked files, null = all.</summary>
    private static IQueryable<MovieFile> WithNotFound(IQueryable<MovieFile> files, bool? notFound) => notFound switch
    {
        true => files.Where(f => f.SubtitlesNotFound != null),
        false => files.Where(f => f.SubtitlesNotFound == null),
        null => files,
    };

    /// <inheritdoc cref="WithNotFound(IQueryable{MovieFile}, bool?)"/>
    private static IQueryable<EpisodeFile> WithNotFound(IQueryable<EpisodeFile> files, bool? notFound) => notFound switch
    {
        true => files.Where(f => f.SubtitlesNotFound != null),
        false => files.Where(f => f.SubtitlesNotFound == null),
        null => files,
    };

    /// <summary>
    /// Wanted languages neither an external subtitle nor (when given) a non-forced embedded track covers; null when none
    /// is missing, so files that are complete allocate nothing. The embedded list is only parsed when still needed.
    /// </summary>
    private static List<string>? MissingLanguages(List<string> wanted, IEnumerable<string> external, string? embedded)
    {
        List<string>? missing = null;
        List<string>? embeddedLanguages = null;
        foreach (var language in wanted)
        {
            if (external.Contains(language)) continue;
            if (!string.IsNullOrEmpty(embedded))
            {
                embeddedLanguages ??= EmbeddedSubtitleList.FullLanguages(embedded).ToList();
                if (embeddedLanguages.Contains(language)) continue;
            }

            (missing ??= []).Add(language);
        }

        return missing;
    }

    // ---- Redundant ----------------------------------------------------------------------------

    /// <summary>
    /// External subtitles in a language the video already has as an embedded track (forced matching forced), sorted by
    /// title then language. The whole list is built from slim rows; only the requested rows are loaded in full. An offset
    /// (rather than a page) lets the UI append exactly what follows the rows it shows after deleting some of them.
    /// </summary>
    /// <remarks>
    /// The SQL filter (the language code appears in the embedded list) drops most rows before they are loaded;
    /// Covers then checks the exact token and forced flag. Codes are canonical on both sides, so case matches.
    /// </remarks>
    private async Task AddRedundantMovieKeysAsync(List<RedundantKey> matches, CancellationToken ct)
    {
        var movieRows = await db.SubtitleFiles.AsNoTracking()
            .Join(db.MovieFiles.AsNoTracking().Where(f => f.EmbeddedSubtitles != null && f.EmbeddedSubtitles != ""),
                s => s.MovieFileId, f => (int?)f.Id, (s, f) => new { s.Id, s.Language, s.Forced, f.EmbeddedSubtitles, f.MovieId })
            .Where(x => x.EmbeddedSubtitles!.Contains(x.Language))
            .Join(db.Movies.AsNoTracking(), x => x.MovieId, m => m.Id, (x, m) => new { x.Id, x.Language, x.Forced, x.EmbeddedSubtitles, m.SortTitle, m.Year })
            .ToListAsync(ct);
        foreach (var row in movieRows)
            if (EmbeddedSubtitleList.Covers(row.EmbeddedSubtitles, row.Language, row.Forced))
                matches.Add(new RedundantKey(row.Id, row.SortTitle, row.Year, 0, row.Language));
    }

    private async Task AddRedundantEpisodeKeysAsync(List<RedundantKey> matches, CancellationToken ct)
    {
        var episodeRows = await db.SubtitleFiles.AsNoTracking()
            .Join(db.EpisodeFiles.AsNoTracking().Where(f => f.EmbeddedSubtitles != null && f.EmbeddedSubtitles != ""),
                s => s.EpisodeFileId, f => (int?)f.Id,
                (s, f) => new { s.Id, s.Language, s.Forced, f.EmbeddedSubtitles, FileId = f.Id, f.SeriesId, f.SeasonNumber })
            .Where(x => x.EmbeddedSubtitles!.Contains(x.Language))
            .ToListAsync(ct);
        var episodeMatches = episodeRows.Where(r => EmbeddedSubtitleList.Covers(r.EmbeddedSubtitles, r.Language, r.Forced))
            .Select(r => (r.Id, r.Language, r.FileId, r.SeriesId, r.SeasonNumber)).ToList();
        episodeRows = null;
        if (episodeMatches.Count == 0) return;

        // Episode numbers (for sorting) only for the matching files, a chunk at a time.
        var episodeNumbers = new Dictionary<int, int>();
        foreach (var chunk in episodeMatches.Select(m => m.FileId).Distinct().Chunk(500))
            foreach (var n in await db.Episodes.AsNoTracking().Where(e => e.EpisodeFileId != null && chunk.Contains(e.EpisodeFileId.Value))
                         .GroupBy(e => e.EpisodeFileId!.Value).Select(g => new { g.Key, Episode = g.Min(e => e.EpisodeNumber) }).ToListAsync(ct))
                episodeNumbers[n.Key] = n.Episode;
        var seriesTitles = await db.Series.AsNoTracking().Select(x => new { x.Id, x.SortTitle }).ToDictionaryAsync(x => x.Id, x => x.SortTitle, ct);
        foreach (var m in episodeMatches)
            matches.Add(new RedundantKey(m.Id, seriesTitles.GetValueOrDefault(m.SeriesId, ""), m.SeasonNumber, episodeNumbers.GetValueOrDefault(m.FileId), m.Language));
    }

    private static int CompareRedundant(RedundantKey a, RedundantKey b)
    {
        var c = string.CompareOrdinal(a.SortTitle, b.SortTitle);
        if (c == 0) c = a.Number1.CompareTo(b.Number1);
        if (c == 0) c = a.Number2.CompareTo(b.Number2);
        if (c == 0) c = string.CompareOrdinal(a.Language, b.Language);
        return c != 0 ? c : a.Id.CompareTo(b.Id);
    }

    public async Task<RedundantPage> RedundantPageAsync(int offset, int limit, CancellationToken ct = default)
    {
        var matches = new List<RedundantKey>();
        await AddRedundantMovieKeysAsync(matches, ct);
        await AddRedundantEpisodeKeysAsync(matches, ct);
        matches.Sort(CompareRedundant);

        var ids = matches.Skip(offset).Take(limit).Select(m => m.Id).ToList();
        var rows = await db.SubtitleFiles.AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(ct);
        var movieFileIds = rows.Where(r => r.MovieFileId != null).Select(r => r.MovieFileId!.Value).ToList();
        var episodeFileIds = rows.Where(r => r.EpisodeFileId != null).Select(r => r.EpisodeFileId!.Value).ToList();
        var movies = await db.MovieFiles.AsNoTracking().Where(f => movieFileIds.Contains(f.Id))
            .Join(db.Movies.AsNoTracking(), f => f.MovieId, m => m.Id, (f, m) => new { f.Id, f.MovieId, f.EmbeddedSubtitles, m.Title, m.Year })
            .ToDictionaryAsync(x => x.Id, ct);
        var episodes = await db.EpisodeFiles.AsNoTracking().Where(f => episodeFileIds.Contains(f.Id))
            .Join(db.Series.AsNoTracking(), f => f.SeriesId, s => s.Id, (f, s) => new
            {
                f.Id, f.SeriesId, f.SeasonNumber, f.EmbeddedSubtitles, s.Title,
                Episode = db.Episodes.Where(e => e.EpisodeFileId == f.Id).Min(e => (int?)e.EpisodeNumber),
            })
            .ToDictionaryAsync(x => x.Id, ct);

        var byId = rows.ToDictionary(r => r.Id);
        var items = new List<RedundantSubtitle>(ids.Count);
        foreach (var id in ids)
        {
            if (!byId.TryGetValue(id, out var r)) continue;
            if (r.MovieFileId is { } mf && movies.TryGetValue(mf, out var m))
                items.Add(new RedundantSubtitle(r.Id, MediaType.Movie, m.MovieId, null, mf, null, m.Year > 0 ? $"{m.Title} ({m.Year})" : m.Title,
                    r.Language, r.HearingImpaired, r.Forced, r.Path, r.Provider, r.DateAdded, EmbeddedSubtitleList.Parse(m.EmbeddedSubtitles)));
            else if (r.EpisodeFileId is { } ef && episodes.TryGetValue(ef, out var e))
                items.Add(new RedundantSubtitle(r.Id, MediaType.Series, null, e.SeriesId, null, ef,
                    e.Episode is { } n ? $"{e.Title} S{e.SeasonNumber:00}E{n:00}" : $"{e.Title} S{e.SeasonNumber:00}",
                    r.Language, r.HearingImpaired, r.Forced, r.Path, r.Provider, r.DateAdded, EmbeddedSubtitleList.Parse(e.EmbeddedSubtitles)));
        }

        return new RedundantPage(items, matches.Count);
    }

    private sealed record RedundantKey(int Id, string SortTitle, int Number1, int Number2, string Language);
}
