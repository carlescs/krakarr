using Krakarr.Core.Configuration;

namespace Krakarr.Core.Files;

/// <summary>
/// Folders no request may list, or put media or downloads in: Krakarr's config directory (database, keys, config.json) and
/// the operating system's own. The default download directory stays usable where it lies inside the config directory, as
/// it does outside Docker.
/// </summary>
public sealed class ProtectedPaths
{
    private static readonly string[] SystemFolders = OperatingSystem.IsWindows() ? [] : ["/proc", "/sys", "/dev", "/etc", "/boot"];

    private readonly string _config;
    private readonly string[] _all;
    private readonly string? _downloads;

    public ProtectedPaths(KrakarrPaths paths)
    {
        _config = PathGuard.TryResolve(paths.ConfigDirectory) ?? PathGuard.Normalize(paths.ConfigDirectory);
        _all = [_config, .. SystemFolders.Select(f => PathGuard.TryResolve(f) ?? f)];
        var downloads = PathGuard.TryResolve(paths.DefaultDownloadDirectory);
        _downloads = downloads is not null && PathGuard.IsBelow(_config, downloads) ? downloads : null;
    }

    /// <summary>True when <paramref name="path"/> is a protected folder or inside one, following symlinks (or can't be resolved).</summary>
    public bool Contains(string path) => PathGuard.TryResolve(path) is not { } real || ContainsResolved(real);

    /// <summary><see cref="Contains"/> for a path without symlinks (see <see cref="PathGuard.TryResolve"/>); doesn't touch the disk.</summary>
    public bool ContainsResolved(string real) =>
        _all.Any(p => PathGuard.IsSameOrBelow(p, real)) && !(_downloads is not null && PathGuard.IsSameOrBelow(_downloads, real));

    /// <summary>
    /// Why nothing may be written to <paramref name="path"/>, or null when it may. A folder that holds a protected one is
    /// refused too: a torrent or a title named like the folder below would end up in it.
    /// </summary>
    public string? WhyNotWritable(string path)
    {
        if (PathGuard.TryResolve(path) is not { } real) return $"{path} is not a valid absolute path";
        if (ContainsResolved(real)) return $"{path} is inside Krakarr's config directory or a system folder";
        return _all.Any(p => PathGuard.IsBelow(real, p)) ? $"{path} contains Krakarr's config directory or a system folder" : null;
    }
}
