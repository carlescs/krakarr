using Krakarr.Core.Configuration;
using Krakarr.Core.Files;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Downloads;

/// <summary>Limits the folders a request may name, to save a download or import files, to those Krakarr is configured to use.</summary>
public sealed class SavePathGuard(KrakarrDbContext db, ISettingsService settings, KrakarrPaths paths)
{
    /// <summary>
    /// The download directory, the root folders and, with qBittorrent, its save path and path mapping (as Krakarr sees them).
    /// Check a path against them with <see cref="PathGuard.IsInside"/>.
    /// </summary>
    public async Task<IReadOnlyList<string?>> AllowedFoldersAsync(CancellationToken ct)
    {
        var client = await settings.GetAsync<DownloadClientSettings>(ct);
        List<string?> allowed = await db.RootFolders.AsNoTracking().Select(r => (string?)r.Path).ToListAsync(ct);
        allowed.Add(DownloadFolder.Resolve(client with { Client = DownloadClientKind.Embedded }, paths));
        if (client.Client == DownloadClientKind.QBittorrent)
        {
            allowed.Add(DownloadFolder.Resolve(client, paths));
            allowed.Add(client.QBittorrent.LocalPathPrefix?.Trim());
        }

        return allowed;
    }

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

        var allowed = await AllowedFoldersAsync(ct);
        return PathGuard.IsInside(allowed, savePath)
            ? PathGuard.Normalize(savePath)
            : throw new ArgumentException($"Save path not allowed: {savePath} is outside the download directory and the root folders");
    }

    /// <summary>
    /// The chosen save path, or the category's folder in the download directory. The category comes from requests too, so it
    /// must not lead out of that directory ("../..", or an absolute path), and neither may end up in a protected folder.
    /// </summary>
    /// <exception cref="ArgumentException">The folder is not allowed.</exception>
    internal static string Resolve(AddTorrentOptions o, string downloadDirectory, KrakarrPaths paths)
    {
        var savePath = o.SavePath;
        if (string.IsNullOrWhiteSpace(savePath))
        {
            var category = string.IsNullOrWhiteSpace(o.Category) ? "default" : o.Category;
            if (category.Contains('\0') || !PathGuard.IsBelow(downloadDirectory, Path.Combine(downloadDirectory, category)))
                throw new ArgumentException("The category is not a valid folder name");
            savePath = Path.Combine(downloadDirectory, category);
        }

        savePath = PathGuard.Normalize(savePath);
        return paths.Protected.WhyNotWritable(savePath) is { } problem ? throw new ArgumentException($"Save path not allowed: {problem}") : savePath;
    }
}
