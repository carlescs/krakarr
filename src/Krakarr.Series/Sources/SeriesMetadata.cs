using Krakarr.Core.Configuration;
using Krakarr.Core.Metadata;
using Krakarr.Data;

namespace Krakarr.Series;

/// <summary>A show found by a search. The id of the active metadata source is always set; the other one only when known.</summary>
public sealed record SeriesLookup
{
    public int? TmdbId { get; init; }
    public int? TvdbId { get; init; }
    public required string Title { get; init; }
    public int Year { get; init; }
    public string? Overview { get; init; }
    public string? PosterUrl { get; init; }
    public string? Network { get; init; }
    public string? Status { get; init; }
    /// <summary>TMDB average user score (0-10); only set by discovery lists.</summary>
    public double? Rating { get; init; }
    /// <summary>Local series id when the show is already in the library.</summary>
    public int? SeriesId { get; init; }
}

public sealed record EpisodeInfo
{
    public int? TmdbId { get; init; }
    public int? TvdbId { get; init; }
    public int SeasonNumber { get; init; }
    public int EpisodeNumber { get; init; }
    public int? AbsoluteNumber { get; init; }
    public string? Title { get; init; }
    public string? Overview { get; init; }
    public DateOnly? AirDate { get; init; }
    public int Runtime { get; init; }
}

public sealed record SeriesInfo
{
    public int? TmdbId { get; init; }
    /// <summary>TheTVDB id; indexers search and tag TV releases by it.</summary>
    public int? TvdbId { get; init; }
    public required string Title { get; init; }
    public int Year { get; init; }
    public string? Overview { get; init; }
    public string? PosterUrl { get; init; }
    public string? FanartUrl { get; init; }
    public string? Network { get; init; }
    /// <summary>Normalised to "Continuing", "Ended" or "Upcoming".</summary>
    public string? Status { get; init; }
    public int Runtime { get; init; }
    public string? ImdbId { get; init; }
    public DateOnly? FirstAired { get; init; }
    public IReadOnlyList<EpisodeInfo> Episodes { get; init; } = [];
    /// <summary>Language the show was made in (<see cref="Core.Domain.MediaLanguages"/> code), when known.</summary>
    public string? OriginalLanguage { get; init; }
    /// <summary>
    /// Original name, translations, alternative titles and aliases in every language. The caller picks the ones to keep
    /// (<see cref="Media.Parsing.AlternateTitles.Select"/>).
    /// </summary>
    public IReadOnlyList<Core.Domain.AlternateTitleInfo> AlternateTitles { get; init; } = [];
}

/// <summary>Ids a series is known by; at least one is set.</summary>
public sealed record SeriesIds(int? TmdbId, int? TvdbId)
{
    public bool IsEmpty => TmdbId is null && TvdbId is null;
}

/// <summary>Series metadata from the source chosen in Settings → Metadata: TMDB or a plugin's.</summary>
public interface ISeriesMetadata
{
    /// <summary>True when the source numbers episodes as TheTVDB does, which scene mappings are made for.</summary>
    Task<bool> UsesTvdbOrderAsync(CancellationToken ct = default);
    Task<IReadOnlyList<SeriesLookup>> SearchAsync(string query, CancellationToken ct = default);
    /// <summary>Full show with episodes. A missing id for the active source is resolved through TMDB.</summary>
    Task<SeriesInfo> GetSeriesAsync(SeriesIds ids, CancellationToken ct = default);
}

/// <summary>TMDB as a source. Not a plugin, as movies, Discover and looking up ids need its client anyway. Its key is a setting of its own.</summary>
internal sealed class TmdbSeriesSource(ITmdbTvClient tmdb) : ISeriesMetadataSource
{
    public string Name => MetadataSettings.Tmdb;
    public string DisplayName => "TMDB";
    public SeriesSourceDescriptor Descriptor { get; } = new([], SeriesIdKind.Tmdb);
    public Task TestAsync(SeriesSourceConnection connection, CancellationToken ct = default) => tmdb.SearchAsync(DisplayName, ct);
    public Task<IReadOnlyList<SeriesLookup>> SearchAsync(SeriesSourceConnection connection, string query, CancellationToken ct = default) => tmdb.SearchAsync(query, ct);
    public Task<SeriesInfo> GetSeriesAsync(SeriesSourceConnection connection, int id, CancellationToken ct = default) => tmdb.GetSeriesAsync(id, ct);
}

public sealed class SeriesMetadata(ISettingsService settings, ITmdbTvClient tmdb, SeriesSourceDirectory sources) : ISeriesMetadata
{
    public async Task<bool> UsesTvdbOrderAsync(CancellationToken ct = default) => (await SourceAsync(ct)).Source.Descriptor.TvdbOrder;

    public async Task<IReadOnlyList<SeriesLookup>> SearchAsync(string query, CancellationToken ct = default)
    {
        var (source, connection) = await SourceAsync(ct);
        return await source.SearchAsync(connection, query, ct);
    }

    public async Task<SeriesInfo> GetSeriesAsync(SeriesIds ids, CancellationToken ct = default)
    {
        if (ids.IsEmpty) throw new MetadataException("A TMDB or TheTVDB id is required");

        var (source, connection) = await SourceAsync(ct);
        ids = source.Descriptor.Id == SeriesIdKind.Tvdb
            ? ids with { TvdbId = ids.TvdbId ?? await TvdbIdAsync(ids.TmdbId!.Value, ct) }
            : ids with { TmdbId = ids.TmdbId ?? await TmdbIdAsync(ids.TvdbId!.Value, ct) };
        var info = await source.GetSeriesAsync(connection, (source.Descriptor.Id == SeriesIdKind.Tvdb ? ids.TvdbId : ids.TmdbId)!.Value, ct);
        return info with { TmdbId = info.TmdbId ?? ids.TmdbId, TvdbId = info.TvdbId ?? ids.TvdbId };
    }

    private async Task<int> TvdbIdAsync(int tmdbId, CancellationToken ct) =>
        await tmdb.GetTvdbIdAsync(tmdbId, ct) ?? throw new MetadataException($"TMDB show {tmdbId} has no TheTVDB id");

    private async Task<int> TmdbIdAsync(int tvdbId, CancellationToken ct) =>
        (await tmdb.FindByTvdbAsync(tvdbId, ct))?.TmdbId ?? throw new MetadataException($"No TMDB show found for TheTVDB id {tvdbId}");

    /// <exception cref="MetadataException">The plugin of the chosen source isn't loaded.</exception>
    private async Task<(ISeriesMetadataSource Source, SeriesSourceConnection Connection)> SourceAsync(CancellationToken ct)
    {
        var meta = await settings.GetAsync<MetadataSettings>(ct);
        ISeriesMetadataSource? source = meta.SeriesSource == MetadataSettings.Tmdb ? new TmdbSeriesSource(tmdb) : sources.Find(meta.SeriesSource);
        if (source is null) throw new MetadataException($"The series metadata source '{meta.SeriesSource}' can't be used: its plugin isn't loaded (Settings → Metadata)");
        return (source, SeriesSourceDirectory.Connection(source, meta));
    }
}
