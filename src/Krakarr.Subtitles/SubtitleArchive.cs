using System.IO.Compression;
using Krakarr.Core.Http;
using Krakarr.Media.Files;
using Krakarr.Media.Parsing;

namespace Krakarr.Subtitles;

/// <summary>Turns a downloaded subtitle (a plain file or a zip archive) into the one subtitle file that fits the candidate.</summary>
internal static class SubtitleArchive
{
    /// <param name="providerName">Display name of the provider, for error messages.</param>
    public static SubtitleContent Extract(byte[] bytes, SubtitleCandidate candidate, string providerName)
    {
        if (IsZipArchive(bytes)) return ExtractFromZip(bytes, candidate, providerName);
        if (IsRarArchive(bytes))
            throw new SubtitleProviderException($"{providerName} returned a RAR archive, which is not supported");

        var candidateExt = Path.GetExtension(candidate.FileName ?? candidate.Payload).ToLowerInvariant();
        if (!SidecarFiles.SubtitleExtensions.Contains(candidateExt, StringComparer.OrdinalIgnoreCase))
            candidateExt = ".srt";
        return new SubtitleContent(bytes, candidateExt);
    }

    private static SubtitleContent ExtractFromZip(byte[] bytes, SubtitleCandidate candidate, string providerName)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
            var entries = archive.Entries
                .Where(e => e.Length > 0 && !string.IsNullOrEmpty(e.Name) && SidecarFiles.IsSubtitle(e.Name))
                .ToList();
            if (entries.Count == 0)
                throw new SubtitleProviderException($"{providerName} archive did not contain any supported subtitle file");

            var chosen = PickBestEntry(entries, candidate);
            var ext = Path.GetExtension(chosen.Name).ToLowerInvariant();
            return new SubtitleContent(ReadEntry(chosen, providerName), string.IsNullOrEmpty(ext) ? ".srt" : ext);
        }
        catch (InvalidDataException ex)
        {
            throw new SubtitleProviderException($"{providerName} returned a corrupt zip archive: {ex.Message}");
        }
    }

    /// <summary>Reads an archive entry, refusing one larger than a subtitle may be (whatever its header claims).</summary>
    private static byte[] ReadEntry(ZipArchiveEntry entry, string providerName)
    {
        if (entry.Length > BoundedContent.MaxSubtitleBytes)
            throw new SubtitleProviderException($"{providerName} archive entry exceeds maximum subtitle size");

        using var entryStream = entry.Open();
        using var output = new MemoryStream((int)entry.Length);
        var buffer = new byte[16384];
        long total = 0;
        int read;
        while ((read = entryStream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > BoundedContent.MaxSubtitleBytes)
                throw new SubtitleProviderException($"{providerName} archive entry exceeds maximum subtitle size");
            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static ZipArchiveEntry PickBestEntry(List<ZipArchiveEntry> entries, SubtitleCandidate candidate)
    {
        if (entries.Count == 1) return entries[0];

        return entries
            .OrderByDescending(e => MatchesEpisode(e.Name, candidate))
            .ThenByDescending(e => MatchesRelease(e.Name, candidate))
            .ThenByDescending(e => IsTextSubtitle(e.Name))
            .ThenByDescending(e => e.Length)
            .First();
    }

    private static bool MatchesEpisode(string entryName, SubtitleCandidate candidate)
    {
        if (candidate.EpisodeNumber is not { } ep) return true;
        var parsed = ReleaseParser.Parse(Path.GetFileNameWithoutExtension(entryName));
        if (parsed.EpisodeNumbers.Count == 0) return false;
        return parsed.EpisodeNumbers.Contains(ep) && (candidate.SeasonNumber is null || parsed.SeasonNumber is null || parsed.SeasonNumber == candidate.SeasonNumber);
    }

    private static bool MatchesRelease(string entryName, SubtitleCandidate candidate)
    {
        var stem = Path.GetFileNameWithoutExtension(entryName);
        return candidate.ReleaseNames.Any(r => string.Equals(r, stem, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsTextSubtitle(string entryName) =>
        Path.GetExtension(entryName).ToLowerInvariant() is ".srt" or ".ass" or ".ssa" or ".vtt";

    private static bool IsZipArchive(byte[] bytes) =>
        bytes.Length >= 4 && bytes[0] == 'P' && bytes[1] == 'K' && bytes[2] == 3 && bytes[3] == 4;

    private static bool IsRarArchive(byte[] bytes) =>
        bytes.Length >= 4 && bytes[0] == 'R' && bytes[1] == 'a' && bytes[2] == 'r' && bytes[3] == '!';
}
