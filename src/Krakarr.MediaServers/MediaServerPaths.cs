using Krakarr.Core.Configuration;

namespace Krakarr.MediaServers;

/// <summary>Path helpers shared by the queue and the plugins.</summary>
public static class MediaServerPaths
{
    /// <summary>Trims whitespace and trailing separators, keeping a bare root ("/") as it is.</summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim();
        var withoutSlash = trimmed.TrimEnd('/', '\\');
        return withoutSlash.Length == 0 ? trimmed[..1] : withoutSlash;
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or lies inside it.</summary>
    public static bool IsSameOrUnder(string path, string folder) =>
        path.StartsWith(folder, StringComparison.Ordinal)
        && (path.Length == folder.Length || folder[^1] is '/' or '\\' || path[folder.Length] is '/' or '\\');

    /// <summary>
    /// Translates a path Krakarr sees into the path the media server sees, using the mapping with the longest matching
    /// <see cref="PathMapping.From"/>. A target with backslashes only (a Windows server) gets backslashes throughout.
    /// </summary>
    public static string Map(string path, IEnumerable<PathMapping>? mappings)
    {
        var best = (mappings ?? [])
            .Select(m => (From: Normalize(m.From), To: Normalize(m.To)))
            .Where(m => m.From is not null && m.To is not null && IsSameOrUnder(path, m.From))
            .OrderByDescending(m => m.From!.Length)
            .FirstOrDefault();
        if (best.From is null) return path;

        var rest = path[best.From.Length..].TrimStart('/', '\\');
        var to = best.To!;
        var separator = to.Contains('\\') && !to.Contains('/') ? '\\' : '/';
        if (rest.Length == 0) return to;
        if (separator == '\\') rest = rest.Replace('/', '\\');
        return to[^1] is '/' or '\\' ? to + rest : to + separator + rest;
    }
}
