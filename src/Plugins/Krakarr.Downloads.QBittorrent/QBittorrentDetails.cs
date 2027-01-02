using System.Text.Json;

namespace Krakarr.Downloads.QBittorrent;

/// <summary>Maps what the WebUI API tells about one torrent to <see cref="TorrentDetails"/>.</summary>
internal static class QBittorrentDetails
{
    /// <summary>The WebUI API's answers about one torrent; the optional ones are null when the request failed.</summary>
    internal readonly record struct DetailResponses(
        JsonElement Info, JsonElement Props, JsonElement Files,
        JsonElement Trackers, JsonElement? Peers, JsonElement? Pieces,
        JsonElement? WebSeeds);

    public static TorrentDetails Map(TorrentStatus status, string? version, DetailResponses responses)
    {
        var (info, props, files, trackers, peers, pieces, webSeeds) = responses;
        static long? Positive(long? v) => v is >= 0 ? v : null;

        var fileList = files.ValueKind == JsonValueKind.Array
            ? files.EnumerateArray().Select(MapFile).ToList()
            : [];

        var trackerList = trackers.ValueKind == JsonValueKind.Array
            ? trackers.EnumerateArray().Select(MapTracker).ToList()
            : [];

        var peerList = MapPeers(peers);
        string? pieceMap = pieces is { ValueKind: JsonValueKind.Array } ps
            ? PieceMap.Build(ps.EnumerateArray().Select(x => x.TryGetInt32(out var n) ? n : 0).ToList())
            : null;

        return new TorrentDetails
        {
            Status = status,
            Client = version is null ? "qBittorrent" : $"qBittorrent {version}",
            ClientState = QbtJson.Str(info, "state"),
            InfoHashV1 = InfoHashV1(info, props),
            InfoHashV2 = QbtJson.Str(info, props, "infohash_v2"),
            MagnetUri = QbtJson.Str(info, "magnet_uri"),
            Comment = QbtJson.Str(props, "comment"),
            CreatedBy = QbtJson.Str(props, "created_by"),
            CreationDate = QbtJson.Time(QbtJson.Long(props, "creation_date")),
            IsPrivate = IsPrivate(info, props),
            PieceSize = Positive(QbtJson.Long(props, "piece_size")),
            PieceCount = QbtJson.Count(props, "pieces_num", min: 1),
            PiecesHave = QbtJson.Count(props, "pieces_have"),
            TotalSize = Positive(QbtJson.Long(info, "total_size", props)),
            SelectedSize = Positive(QbtJson.Long(info, "size")),
            SessionDownloaded = Positive(QbtJson.Long(props, "total_downloaded_session")),
            SessionUploaded = Positive(QbtJson.Long(props, "total_uploaded_session")),
            Wasted = Positive(QbtJson.Long(props, "total_wasted")),
            Availability = Availability(info),
            TimeActiveSeconds = Positive(QbtJson.Long(props, "time_elapsed", info, "time_active")),
            SeedingTimeSeconds = Positive(QbtJson.Long(props, "seeding_time", info)),
            Connections = QbtJson.Count(props, "nb_connections"),
            ConnectionsLimit = QbtJson.Count(props, "nb_connections_limit", min: 1),
            SeedsConnected = QbtJson.Count(props, "seeds"),
            SeedsTotal = QbtJson.Count(props, "seeds_total"),
            PeersConnected = QbtJson.Count(props, "peers"),
            PeersTotal = QbtJson.Count(props, "peers_total"),
            DownloadLimit = Math.Max(0, QbtJson.Long(props, "dl_limit", info).GetValueOrDefault()),
            UploadLimit = Math.Max(0, QbtJson.Long(props, "up_limit", info).GetValueOrDefault()),
            AverageDownloadRate = Positive(QbtJson.Long(props, "dl_speed_avg")),
            AverageUploadRate = Positive(QbtJson.Long(props, "up_speed_avg")),
            LastActivity = QbtJson.Time(QbtJson.Long(info, "last_activity")),
            LastSeenComplete = QbtJson.Time(QbtJson.Long(props, "last_seen", info, "seen_complete")),
            NextAnnounceSeconds = Positive(QbtJson.Long(props, "reannounce")),
            ContentPath = QbtJson.Str(info, "content_path"),
            Tags = Tags(info),
            WebSeeds = WebSeedUrls(webSeeds),
            Files = fileList,
            Peers = peerList.OrderByDescending(p => p.DownloadRate + p.UploadRate).ThenByDescending(p => p.Progress).ToList(),
            Trackers = trackerList,
            Pieces = pieceMap,
        };
    }

    private static List<TorrentPeerDetails> MapPeers(JsonElement? peers)
    {
        if (peers is not { } pr || !pr.TryGetProperty("peers", out var peerMap) || peerMap.ValueKind != JsonValueKind.Object) return [];
        return peerMap.EnumerateObject().Select(p => MapPeer(p.Name, p.Value)).ToList();
    }

    private static TorrentPeerDetails MapPeer(string address, JsonElement v) => new()
    {
        Address = address,
        Client = QbtJson.Str(v, "client"),
        Progress = Math.Round((QbtJson.Double(v, "progress") ?? 0) * 100, 1),
        DownloadRate = QbtJson.Long(v, "dl_speed") ?? 0,
        UploadRate = QbtJson.Long(v, "up_speed") ?? 0,
        Downloaded = QbtJson.Long(v, "downloaded") ?? 0,
        Uploaded = QbtJson.Long(v, "uploaded") ?? 0,
        Flags = QbtJson.Str(v, "flags"),
        FlagsDescription = QbtJson.Str(v, "flags_desc")?.Replace("\n", ", "),
        Connection = QbtJson.Str(v, "connection"),
        Country = QbtJson.Str(v, "country") is { } country && country != "N/A" ? country : null,
        IsSeeder = QbtJson.Double(v, "progress") is { } prog ? prog >= 1 : null,
    };

    /// <summary>The v1 hash qBittorrent reports, or its "hash" when that is a v1 (40 hex) hash.</summary>
    private static string? InfoHashV1(JsonElement info, JsonElement props) =>
        QbtJson.Str(info, props, "infohash_v1") ?? (QbtJson.Str(info, "hash") is { Length: 40 } h ? h : null);

    private static bool? IsPrivate(JsonElement info, JsonElement props) =>
        QbtJson.Bool(props, "is_private") ?? QbtJson.Bool(props, "isPrivate") ?? QbtJson.Bool(info, "private");

    private static double? Availability(JsonElement info) =>
        QbtJson.Double(info, "availability") is >= 0 and var av ? Math.Round(av, 3) : null;

    /// <summary>The category first, then the torrent's tags.</summary>
    private static List<string> Tags(JsonElement info)
    {
        var tags = (QbtJson.Str(info, "tags") ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        var category = QbtJson.Str(info, "category");
        if (!string.IsNullOrEmpty(category)) tags.Insert(0, category);
        return tags;
    }

    private static List<string> WebSeedUrls(JsonElement? webSeeds) =>
        webSeeds is { ValueKind: JsonValueKind.Array } ws ? ws.EnumerateArray().Select(w => QbtJson.Str(w, "url")).OfType<string>().ToList() : [];

    private static TorrentFileDetails MapFile(JsonElement f, int i) => new(
        (int)(QbtJson.Long(f, "index") ?? i),
        QbtJson.Str(f, "name") ?? $"file {i}",
        QbtJson.Long(f, "size") ?? 0,
        Math.Round((QbtJson.Double(f, "progress") ?? 0) * 100, 2),
        (QbtJson.Long(f, "priority") ?? 1) switch { 0 => "Skip", 6 => "High", 7 => "Maximum", _ => "Normal" },
        QbtJson.Double(f, "availability") is >= 0 and var a ? Math.Round(a, 3) : null);

    private static TorrentTrackerDetails MapTracker(JsonElement t)
    {
        var url = QbtJson.Str(t, "url") ?? "?";
        var tier = (int)(QbtJson.Long(t, "tier") ?? -1);
        var status = QbtJson.Long(t, "status") ?? 1;
        if (status == 0)
        {
            return new TorrentTrackerDetails { Url = url, Tier = tier, Status = "Disabled", Message = QbtJson.Str(t, "msg") };
        }

        return new TorrentTrackerDetails
        {
            Url = url,
            Tier = tier,
            Status = status switch
            {
                1 => "Not contacted", 2 => "Working", 3 => "Updating", 4 => "Not working", _ => "Unknown",
            },
            Seeds = QbtJson.Count(t, "num_seeds"),
            Leechers = QbtJson.Count(t, "num_leeches"),
            Peers = QbtJson.Count(t, "num_peers"),
            Downloaded = QbtJson.Count(t, "num_downloaded"),
            Message = QbtJson.Str(t, "msg"),
        };
    }
}
