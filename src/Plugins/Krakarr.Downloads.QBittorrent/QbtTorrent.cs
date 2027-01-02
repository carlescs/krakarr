using System.Collections.Frozen;
using System.Text.Json;
using Krakarr.Core.Domain;
using Krakarr.Downloads.Clients;

namespace Krakarr.Downloads.QBittorrent;

/// <summary>Reads a torrent of the WebUI API's list.</summary>
internal static class QbtTorrent
{
    /// <summary>What qBittorrent says when it can't tell how long a download will take.</summary>
    private const long NoEta = 8_640_000;

    private static readonly FrozenDictionary<string, DownloadState> States = new Dictionary<string, DownloadState>
    {
        ["metaDL"] = DownloadState.FetchingMetadata, ["forcedMetaDL"] = DownloadState.FetchingMetadata,
        ["downloading"] = DownloadState.Downloading, ["forcedDL"] = DownloadState.Downloading, ["stalledDL"] = DownloadState.Downloading,
        ["checkingDL"] = DownloadState.Downloading, ["allocating"] = DownloadState.Downloading,
        ["queuedDL"] = DownloadState.Queued,
        ["pausedDL"] = DownloadState.Paused, ["stoppedDL"] = DownloadState.Paused,
        ["uploading"] = DownloadState.Seeding, ["stalledUP"] = DownloadState.Seeding, ["queuedUP"] = DownloadState.Seeding,
        ["forcedUP"] = DownloadState.Seeding, ["checkingUP"] = DownloadState.Seeding,
        ["pausedUP"] = DownloadState.Completed, ["stoppedUP"] = DownloadState.Completed,
        ["error"] = DownloadState.Error, ["missingFiles"] = DownloadState.Error,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static DownloadState MapState(string state, double progress)
    {
        if (States.TryGetValue(state, out var mapped)) return mapped;
        return progress >= 1 ? DownloadState.Seeding : DownloadState.Downloading; // moving, checkingResumeData, unknown
    }

    public static bool HasTag(JsonElement torrent, string tag) =>
        (QbtJson.Str(torrent, "tags") ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Contains(tag, StringComparer.OrdinalIgnoreCase);

    /// <summary>The v2 hash, whole and truncated to the length of a v1 hash.</summary>
    private static IReadOnlyList<string> V2Hashes(string? hash) => hash switch
    {
        null => [],
        { Length: > 40 } => [hash, hash[..40]],
        _ => [hash],
    };

    /// <summary>
    /// qBittorrent's own "hash" (the torrent's ID) is the v1 hash for v1 torrents but the truncated v2 hash for hybrid and v2 ones,
    /// whereas Krakarr knows downloads by their v1 hash, or else the v2 one. qBittorrent before 4.4 only reports the ID.
    /// </summary>
    public static ClientDownload Read(JsonElement t)
    {
        var id = QbtJson.Str(t, "hash") ?? string.Empty;
        var state = QbtJson.Str(t, "state") ?? string.Empty;
        var progress = QbtJson.Double(t, "progress") ?? 0;
        var mapped = MapState(state, progress);
        return new ClientDownload
        {
            Id = id,
            InfoHash = QbtJson.Str(t, "infohash_v1"),
            OtherHashes = V2Hashes(QbtJson.Str(t, "infohash_v2")),
            Name = QbtJson.Str(t, "name") ?? id,
            State = mapped,
            Error = mapped == DownloadState.Error ? $"qBittorrent state: {state}" : null,
            Progress = progress,
            Completed = progress >= 1,
            CompletedAt = QbtJson.Time(t, "completion_on"),
            Added = QbtJson.Time(t, "added_on"),
            Size = QbtJson.Long(t, "size") is > 0 and var size ? size : QbtJson.Long(t, "total_size") ?? 0,
            Downloaded = QbtJson.Long(t, "downloaded") ?? 0,
            Uploaded = QbtJson.Long(t, "uploaded") ?? 0,
            DownloadRate = QbtJson.Long(t, "dlspeed") ?? 0,
            UploadRate = QbtJson.Long(t, "upspeed") ?? 0,
            Seeds = QbtJson.Count(t, "num_seeds") ?? 0,
            Leechers = QbtJson.Count(t, "num_leechs") ?? 0,
            Ratio = QbtJson.Double(t, "ratio") ?? 0,
            EtaSeconds = QbtJson.Long(t, "eta") is > 0 and < NoEta and var eta ? eta : null,
            Category = QbtJson.Str(t, "category"),
            SavePath = QbtJson.Str(t, "save_path"),
        };
    }
}
