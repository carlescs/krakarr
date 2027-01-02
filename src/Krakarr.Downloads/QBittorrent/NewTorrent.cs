namespace Krakarr.Downloads.QBittorrent;

/// <summary>A torrent to add to qBittorrent, from a magnet link or from .torrent bytes.</summary>
public sealed record NewTorrent
{
    public string? Magnet { get; init; }
    public byte[]? File { get; init; }
    public required string Tag { get; init; }
    public string? Category { get; init; }
    public string? SavePath { get; init; }
    public bool Paused { get; init; }

    /// <summary>The torrent's own ratio limit (0 = none); null = qBittorrent's global one.</summary>
    public double? SeedRatio { get; init; }

    /// <summary>The torrent's own seeding time limit (0 = none); null = qBittorrent's global one.</summary>
    public int? SeedMinutes { get; init; }
}
