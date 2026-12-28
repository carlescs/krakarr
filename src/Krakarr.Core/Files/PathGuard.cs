namespace Krakarr.Core.Files;

/// <summary>Decides whether a path from a request lies where Krakarr may work.</summary>
public static class PathGuard
{
    /// <summary>Links followed for one path before giving up, as Linux does (ELOOP).</summary>
    private const int MaxLinks = 40;

    private static readonly StringComparison Comparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// True when <paramref name="path"/> is one of <paramref name="allowedRoots"/> or lies below one, after resolving
    /// ".." and symlinks on both sides. Roots that are empty or relative allow nothing.
    /// </summary>
    public static bool IsInside(IEnumerable<string?> allowedRoots, string path)
    {
        if (TryResolve(path) is not { } real) return false;
        return allowedRoots.Any(r => r is not null && TryResolve(r) is { } root && IsSameOrBelow(root, real));
    }

    /// <summary>
    /// True when <paramref name="path"/> lies strictly below <paramref name="root"/> (never the root itself), after
    /// resolving "." and ".." segments. Compares names only: symlinks are not followed.
    /// </summary>
    public static bool IsBelow(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path)) return false;
        var fullRoot = Normalize(root);
        var fullPath = Normalize(path);
        var prefix = Path.EndsInDirectorySeparator(fullRoot) ? fullRoot : fullRoot + Path.DirectorySeparatorChar; // "/" stays "/"
        return fullPath.Length > prefix.Length && fullPath.StartsWith(prefix, Comparison);
    }

    /// <summary>As <see cref="IsBelow"/>, or the root itself.</summary>
    public static bool IsSameOrBelow(string root, string path) =>
        IsBelow(root, path)
        || (!string.IsNullOrWhiteSpace(root) && !string.IsNullOrWhiteSpace(path) && string.Equals(Normalize(root), Normalize(path), Comparison));

    /// <summary>Normalized absolute form of <paramref name="path"/> without a trailing separator.</summary>
    public static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>
    /// Where <paramref name="path"/> really is: normalized, with the symlinks in every existing segment followed (the
    /// rest need not exist yet). Null when that can't be told: not absolute, not a valid path, or links in a loop.
    /// </summary>
    public static string? TryResolve(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || !Path.IsPathFullyQualified(path)) return null;
        var full = Path.GetFullPath(path);
        var current = Path.GetPathRoot(full)!;
        var pending = new Stack<string>();
        Push(pending, full[current.Length..]);

        var links = 0;
        while (pending.TryPop(out var segment))
        {
            if (segment == ".") continue;
            if (segment == "..") // only from a link's target, and relative to where the link really is
            {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }

            var next = Path.Combine(current, segment);
            if (new DirectoryInfo(next).LinkTarget is not { Length: > 0 } target)
            {
                current = next;
                continue;
            }

            if (++links > MaxLinks) return null;
            if (Path.IsPathFullyQualified(target))
            {
                current = Path.GetPathRoot(target)!;
                target = target[current.Length..];
            }

            Push(pending, target);
        }

        return Path.TrimEndingDirectorySeparator(current);
    }

    private static void Push(Stack<string> pending, string path)
    {
        var segments = path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (var i = segments.Length - 1; i >= 0; i--) pending.Push(segments[i]);
    }
}
