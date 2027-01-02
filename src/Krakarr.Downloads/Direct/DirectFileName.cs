using System.Net.Http.Headers;
using System.Text;

namespace Krakarr.Downloads.Direct;

/// <summary>Turns what a server or user calls a file into a name that is safe to create in the download folder.</summary>
public static class DirectFileName
{
    /// <summary>Most file systems allow 255 bytes; the rest is for the suffix of the partial file or " (2)".</summary>
    private const int MaxBytes = 200;
    private const string Fallback = "download";

    /// <summary>The server's Content-Disposition name, else the last part of the address the file came from, else of the one asked for.</summary>
    public static string From(ContentDispositionHeaderValue? disposition, Uri final, Uri original)
    {
        foreach (var name in new[] { disposition?.FileNameStar, disposition?.FileName?.Trim('"'), FromUrl(final), FromUrl(original) })
        {
            if (!string.IsNullOrWhiteSpace(name) && Clean(name) is var clean && clean != Fallback) return clean;
        }

        return Fallback;
    }

    public static string FromUrl(Uri url) => Uri.UnescapeDataString(url.Segments.Length == 0 ? string.Empty : url.Segments[^1].TrimEnd('/'));

    /// <summary>Keeps only the last path segment, replaces characters file systems (Windows shares too) refuse, and shortens it.</summary>
    public static string Clean(string name)
    {
        name = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
        var sb = new StringBuilder(name.Length);
        foreach (var c in name) sb.Append(char.IsControl(c) || c is ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : c);
        name = sb.ToString().Trim().TrimStart('.').TrimEnd('.', ' ');
        if (name.Length == 0) return Fallback;
        if (Encoding.UTF8.GetByteCount(name) <= MaxBytes) return name;

        var extension = Path.GetExtension(name);
        if (Encoding.UTF8.GetByteCount(extension) > 16) extension = string.Empty;
        var budget = MaxBytes - Encoding.UTF8.GetByteCount(extension);
        var stem = new StringBuilder();
        foreach (var rune in name[..^extension.Length].EnumerateRunes())
        {
            budget -= rune.Utf8SequenceLength;
            if (budget < 0) break;
            stem.Append(rune);
        }

        return stem.ToString().TrimEnd() + extension;
    }

    /// <summary>"movie.mkv", "movie (2).mkv", "movie (3).mkv"…</summary>
    public static string Numbered(string name, int number) =>
        number <= 1 ? name : $"{Path.GetFileNameWithoutExtension(name)} ({number}){Path.GetExtension(name)}";
}
