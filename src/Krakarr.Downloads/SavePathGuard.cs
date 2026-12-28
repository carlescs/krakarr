using Krakarr.Core.Configuration;
using Krakarr.Core.Files;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Downloads;

/// <summary>Limits the save path a request may choose for a download to the folders Krakarr is configured to use.</summary>
public sealed class SavePathGuard(KrakarrDbContext db, ISettingsService settings, KrakarrPaths paths)
{
    /// <summary>
    /// The normalized save path (as Krakarr sees it), or null when none was asked for. Allowed are the download directory,
    /// the root folders and, with qBittorrent, its save path and path mapping.
    /// </summary>
    /// <exception cref="ArgumentException">The path is outside those folders, or in a protected one.</exception>
    public async Task<string?> CheckAsync(string? savePath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(savePath)) return null;
        savePath = savePath.Trim();
        if (paths.Protected.WhyNotWritable(savePath) is { } problem) throw new ArgumentException($"Save path not allowed: {problem}");

        var client = await settings.GetAsync<DownloadClientSettings>(ct);
        List<string?> allowed = await db.RootFolders.AsNoTracking().Select(r => (string?)r.Path).ToListAsync(ct);
        allowed.Add(DownloadFolder.Resolve(client with { Client = DownloadClientKind.Embedded }, paths));
        if (client.Client == DownloadClientKind.QBittorrent)
        {
            allowed.Add(DownloadFolder.Resolve(client, paths));
            allowed.Add(client.QBittorrent.LocalPathPrefix?.Trim());
        }

        return PathGuard.IsInside(allowed, savePath)
            ? PathGuard.Normalize(savePath)
            : throw new ArgumentException($"Save path not allowed: {savePath} is outside the download directory and the root folders");
    }
}
