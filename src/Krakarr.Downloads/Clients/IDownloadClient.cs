using Krakarr.Core.Domain;
using Krakarr.Core.Plugins;

namespace Krakarr.Downloads.Clients;

/// <summary>What a download client can do. Krakarr only asks for what is listed here.</summary>
[Flags]
public enum DownloadClientFeatures
{
    None = 0,
    /// <summary>Downloads torrents, from magnet links and .torrent files.</summary>
    Torrents = 1,
    /// <summary>Downloads from usenet, from NZB files. Krakarr has no usenet indexers yet, so such a client can't be selected.</summary>
    Usenet = 2,
    /// <summary>Has seeding limits of its own, which apply while Krakarr sets none, and takes them per download.</summary>
    SeedLimits = 4,
}

/// <param name="Fields">Settings it asks for. It can be used once every required one is filled in. Category, save path and path mapping are Krakarr's own.</param>
/// <param name="Hint">What using it does, shown below its name.</param>
public sealed record DownloadClientDescriptor(IReadOnlyList<PluginField> Fields, DownloadClientFeatures Features, string? Hint = null);

/// <summary>Something to download. Exactly one of <see cref="Magnet"/> and <see cref="File"/> is set.</summary>
public sealed record NewDownload
{
    public required string Name { get; init; }
    /// <summary>Lower-case hex info hash (v1, or v2 when there is none); null for usenet.</summary>
    public string? InfoHash { get; init; }
    public string? Magnet { get; init; }
    /// <summary>The bytes of a .torrent or NZB file.</summary>
    public byte[]? File { get; init; }
    public string? Category { get; init; }
    /// <summary>As the client sees it; null = its default.</summary>
    public string? SavePath { get; init; }
    public bool Paused { get; init; }
    /// <summary>The torrent's own ratio limit (0 = none); null = the client's.</summary>
    public double? SeedRatio { get; init; }
    /// <summary>The torrent's own seeding time limit (0 = none); null = the client's.</summary>
    public int? SeedMinutes { get; init; }
}

/// <summary>A download as the client reports it.</summary>
public sealed record ClientDownload
{
    /// <summary>What the client calls it; the other calls are made with it.</summary>
    public required string Id { get; init; }
    /// <summary>The hash Krakarr knows it by (v1 for a torrent that has one); null = <see cref="Id"/>.</summary>
    public string? InfoHash { get; init; }
    /// <summary>Further hashes it may be known by, e.g. the v2 hash of a hybrid torrent.</summary>
    public IReadOnlyList<string> OtherHashes { get; init; } = [];
    public required string Name { get; init; }
    public DownloadState State { get; init; }
    /// <summary>Why it is in <see cref="DownloadState.Error"/>.</summary>
    public string? Error { get; init; }
    /// <summary>0–1.</summary>
    public double Progress { get; init; }
    /// <summary>Its files are complete and in <see cref="SavePath"/> (for usenet: checked and unpacked), so they can be imported.</summary>
    public bool Completed { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public DateTimeOffset? Added { get; init; }
    public long Size { get; init; }
    public long Downloaded { get; init; }
    public long Uploaded { get; init; }
    /// <summary>Bytes/s.</summary>
    public long DownloadRate { get; init; }
    public long UploadRate { get; init; }
    public int Seeds { get; init; }
    public int Leechers { get; init; }
    public double Ratio { get; init; }
    public long? EtaSeconds { get; init; }
    public string? Category { get; init; }
    /// <summary>The folder its files are in, as the client sees it; null = unknown yet.</summary>
    public string? SavePath { get; init; }
}

/// <param name="Path">Relative to <see cref="ClientDownload.SavePath"/>.</param>
public sealed record ClientFile(string Path, long Size);

/// <summary>A download client did not do what was asked; the message is shown to users.</summary>
public sealed class DownloadClientException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// An external download client, which comes from a plugin. Plugins compile against it, so changing it breaks them. One instance
/// serves every call, and the settings to use come with each. Krakarr keeps track of the downloads itself (<see cref="ExternalDownloadClient"/>):
/// a client only reports and controls those that are Krakarr's, which it has to tell apart by a tag, a category or the like.
/// Paths are as the client sees them. Failures are thrown as <see cref="DownloadClientException"/>.
/// </summary>
public interface IDownloadClient
{
    /// <summary>Identifies the client in settings and as the owner of downloads, e.g. "qbittorrent".</summary>
    string Name { get; }
    string DisplayName { get; }
    DownloadClientDescriptor Descriptor { get; }

    /// <summary>Why these settings can't be used, or null. That required ones are missing is checked by Krakarr.</summary>
    string? Problem(PluginValues settings);

    /// <summary>What marks Krakarr's downloads in the client, in a few words (e.g. "tag krakarr"); null = nothing to say.</summary>
    string? Scope(PluginValues settings);

    Task<DownloadClientTestResult> TestAsync(PluginValues settings, CancellationToken ct = default);

    /// <summary>Krakarr's downloads, finished ones included. Asked for every two seconds, so make it cheap.</summary>
    Task<IReadOnlyList<ClientDownload>> ListAsync(PluginValues settings, CancellationToken ct = default);

    /// <summary>Adds a download marked as Krakarr's. Returns its <see cref="ClientDownload.Id"/>, or null when it isn't known yet.</summary>
    Task<string?> AddAsync(PluginValues settings, NewDownload download, CancellationToken ct = default);

    Task PauseAsync(PluginValues settings, string id, CancellationToken ct = default);
    Task ResumeAsync(PluginValues settings, string id, CancellationToken ct = default);
    Task RemoveAsync(PluginValues settings, string id, bool deleteData, CancellationToken ct = default);
    Task<IReadOnlyList<ClientFile>> FilesAsync(PluginValues settings, string id, CancellationToken ct = default);

    /// <summary>Everything the client can tell about a download.</summary>
    /// <param name="settings">How to reach the client.</param>
    /// <param name="id">The download's <see cref="ClientDownload.Id"/>.</param>
    /// <param name="status">What Krakarr knows of it, for <see cref="TorrentDetails.Status"/>.</param>
    /// <param name="ct">Cancels the call.</param>
    Task<TorrentDetails?> DetailsAsync(PluginValues settings, string id, TorrentStatus status, CancellationToken ct = default);
}
