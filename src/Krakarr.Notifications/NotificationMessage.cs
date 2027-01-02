using Krakarr.Core.Domain;

namespace Krakarr.Notifications;

/// <summary>What happened, ready to be put in any service's format.</summary>
/// <param name="Title">The movie or series; null when it is no longer in the library.</param>
/// <param name="Episodes">The episodes it is about, e.g. "S01E02".</param>
/// <param name="Release">The release name.</param>
/// <param name="Details">Why a download failed, or which subtitle was downloaded.</param>
public sealed record NotificationMessage(NotificationEvents Event, string? Title, int? Year = null, string? Episodes = null,
    string? Quality = null, string? Release = null, string? Indexer = null, string? Details = null, string? PosterUrl = null,
    int? MovieId = null, int? SeriesId = null)
{
    public DateTimeOffset Date { get; init; } = DateTimeOffset.UtcNow;
    public bool Test { get; init; }

    public bool Failed => Event == NotificationEvents.Failed;

    /// <summary>"Imported", "Download failed"…</summary>
    public string What => Test ? "Test" : Event switch
    {
        NotificationEvents.Grabbed => "Grabbed",
        NotificationEvents.Imported => "Imported",
        NotificationEvents.Upgraded => "Upgraded",
        NotificationEvents.Failed => "Download failed",
        NotificationEvents.SubtitleDownloaded => "Subtitle downloaded",
        _ => Event.ToString(),
    };

    /// <summary>"Dune (2021)", "Severance S02E01", or the release name when the title is unknown.</summary>
    public string Subject
    {
        get
        {
            if (string.IsNullOrEmpty(Title)) return Release ?? "Krakarr";
            if (!string.IsNullOrEmpty(Episodes)) return $"{Title} {Episodes}";
            return Year is > 0 ? $"{Title} ({Year})" : Title;
        }
    }

    public string Heading => $"{What}: {Subject}";

    /// <summary>The facts worth a line each, in reading order.</summary>
    public IEnumerable<(string Name, string Value)> Facts()
    {
        if (!string.IsNullOrEmpty(Details)) yield return (Failed ? "Reason" : "Details", Details);
        if (!string.IsNullOrEmpty(Quality)) yield return ("Quality", Quality);
        if (!string.IsNullOrEmpty(Release)) yield return ("Release", Release);
        if (!string.IsNullOrEmpty(Indexer)) yield return ("Indexer", Indexer);
    }

    /// <summary>The <see cref="Facts"/> as plain text, one per line.</summary>
    public string Text => string.Join('\n', Facts().Select(f => $"{f.Name}: {f.Value}"));

    /// <summary>What the Test button sends.</summary>
    public static NotificationMessage Sample() => new(NotificationEvents.Imported, "Krakarr", Details: "Notifications from Krakarr arrive here.") { Test = true };
}
