using Krakarr.Core.Domain;
using Krakarr.Media.Files;
using Krakarr.Media.Parsing;

namespace Krakarr.Media;

/// <summary>A video the user may import by hand, and what is known about it so far.</summary>
/// <param name="FileName">Its file name (the name inside the archive for an archived one).</param>
/// <param name="Release">What its name says, or the release's name where the file's says too little.</param>
/// <param name="Quality">Its quality, with the resolution the video really has.</param>
/// <param name="TitleId">The movie or series its download is linked to, if any.</param>
public sealed record ManualImportProbe(string FileName, ParsedRelease Release, Quality Quality, MediaInfoSummary? MediaInfo, int? TitleId);

/// <summary>An episode a file seems to hold.</summary>
public sealed record ManualImportEpisode(int Id, string Code);

/// <summary>The library title a file seems to belong to.</summary>
/// <param name="Rejections">Why the automatic import would leave the file out.</param>
/// <param name="Warnings">What looks off about it (mislabelled resolution, unwanted audio), without being a reason to leave it out.</param>
public sealed record ManualImportMatch(
    int Id, string Title, int Year, IReadOnlyList<ManualImportEpisode> Episodes, IReadOnlyList<string> Rejections, IReadOnlyList<string> Warnings);

/// <summary>What the user decided a file is.</summary>
/// <param name="TitleId">The movie or series.</param>
/// <param name="EpisodeIds">The episodes it holds (series only).</param>
/// <param name="Languages">Its audio languages; null = as its name says.</param>
public sealed record ManualImportChoice(int TitleId, IReadOnlyList<int> EpisodeIds, Quality Quality, string? ReleaseGroup, IReadOnlyList<string>? Languages);

/// <param name="Path">The video on disk.</param>
/// <param name="ReleaseName">Name of the release it came in, for custom formats and subtitle searches.</param>
/// <param name="Mode">How it goes into the library; null = as the settings say (hardlink or copy).</param>
/// <param name="Reserved">Other files of the same import that are still to be imported: never replaced or cleaned up on the way.</param>
public sealed record ManualImportSource(string Path, string ReleaseName, string? Indexer, TransferMode? Mode, IReadOnlySet<string> Reserved);

/// <summary>
/// Imports files the user picked as the title they say it is, skipping the checks of the automatic import (runtime, better
/// existing file). The movie and series modules each register one.
/// </summary>
public interface IManualImporter
{
    MediaType MediaType { get; }

    /// <summary>The title (and episodes) a file seems to belong to; null when the library has none that fits.</summary>
    Task<ManualImportMatch?> MatchAsync(ManualImportProbe file, CancellationToken ct = default);

    /// <summary>Why a choice is not possible (unknown title or episodes), or null when it is.</summary>
    Task<string?> CheckAsync(ManualImportChoice choice, CancellationToken ct = default);

    /// <summary>Imports one file into the library, replacing what the title had, and records it in the history.</summary>
    Task ImportAsync(ManualImportSource source, ManualImportChoice choice, CancellationToken ct = default);
}

/// <summary>Steps the automatic and manual imports share for putting a file in the library.</summary>
public static class LibraryPlacement
{
    /// <summary>Puts <paramref name="source"/> at <paramref name="destination"/>. A file that is already there is left alone.</summary>
    /// <param name="itemFolder">The movie or series folder, for the recycle bin.</param>
    public static TransferMode Place(IFileTransfer transfer, RecycleBin bin, string itemFolder, string source, string destination, TransferMode mode)
    {
        if (MediaFolder.SamePath(source, destination)) return TransferMode.Move;
        bin.RemoveFile(itemFolder, destination); // a file with the new name that the library didn't know
        return transfer.Transfer(source, destination, mode);
    }

    /// <summary>Refuses to overwrite a file the same import still has to handle. Call it before removing anything.</summary>
    /// <exception cref="InvalidOperationException">The destination is one of <paramref name="reserved"/>.</exception>
    public static void EnsureNotReserved(string source, string destination, IReadOnlySet<string>? reserved)
    {
        if (reserved is not null && !MediaFolder.SamePath(source, destination) && reserved.Contains(MediaFolder.Normalize(destination)))
        {
            throw new InvalidOperationException($"{Path.GetFileName(destination)} is another selected file: import that one first");
        }
    }
}
