using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;

namespace Krakarr.Core.Telemetry;

/// <summary>
/// Krakarr's own traces and metrics. Modules record through these; the host exports them over OTLP when
/// telemetry is enabled in Settings → Telemetry. With nothing listening, <see cref="StartActivity"/>
/// returns null and instruments drop measurements, so instrumented code costs next to nothing when telemetry is off.
/// </summary>
/// <remarks>
/// Keep tag values low-cardinality (media type, indexer name, task id, outcome). Titles and ids belong on spans, never on metrics.
/// </remarks>
public static class KrakarrTelemetry
{
    public const string Name = "Krakarr";

    public static readonly string Version =
        typeof(KrakarrTelemetry).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public static readonly ActivitySource ActivitySource = new(Name, Version);
    public static readonly Meter Meter = new(Name, Version);

    /// <summary>Set on requests whose address holds a secret (a bot token, a webhook URL), which traces would otherwise record.</summary>
    public static readonly HttpRequestOptionsKey<bool> Untraced = new("Krakarr.Untraced");

    /// <summary>
    /// Starts a span named <paramref name="name"/> under the current one (or <paramref name="parentContext"/>); null with
    /// nothing listening. The names show in dashboards, so callers give them rather than the compiler filling them in.
    /// </summary>
    public static Activity? StartActivity(string name, ActivityKind kind = ActivityKind.Internal, ActivityContext parentContext = default) =>
        ActivitySource.StartActivity(name, kind, parentContext);

    // ---- Indexers ----
    public static readonly Counter<long> IndexerQueries = Meter.CreateCounter<long>(
        "krakarr.indexer.queries", "{query}", "Queries sent to indexers.");
    public static readonly Histogram<double> IndexerQueryDuration = Meter.CreateHistogram<double>(
        "krakarr.indexer.query.duration", "s", "Time an indexer took to answer a query.",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.25, 0.5, 1, 2, 5, 10, 20, 30, 60] });
    public static readonly Counter<long> IndexerReleases = Meter.CreateCounter<long>(
        "krakarr.indexer.releases", "{release}", "Releases returned by indexers (after the minimum seeders filter).");

    // ---- Downloads ----
    public static readonly Counter<long> Grabs = Meter.CreateCounter<long>(
        "krakarr.downloads.grabs", "{grab}", "Releases sent to the download client.");
    public static readonly Counter<long> GrabbedBytes = Meter.CreateCounter<long>(
        "krakarr.downloads.grabbed.size", "By", "Size of the releases sent to the download client.");

    // ---- Library ----
    public static readonly Counter<long> HistoryEvents = Meter.CreateCounter<long>(
        "krakarr.history.events", "{event}", "History events: grabbed, imported, download failed, file deleted, subtitle downloaded.");
    public static readonly Counter<long> LibraryItemsAdded = Meter.CreateCounter<long>(
        "krakarr.library.items.added", "{item}", "Movies and series added to the library.");
    public static readonly Counter<long> LibraryItemsRemoved = Meter.CreateCounter<long>(
        "krakarr.library.items.removed", "{item}", "Movies and series removed from the library.");
    public static readonly Counter<long> MediaRequestsCreated = Meter.CreateCounter<long>(
        "krakarr.media_requests.created", "{request}", "Movie and series requests made by users.");

    // ---- Background work ----
    public static readonly Histogram<double> TaskDuration = Meter.CreateHistogram<double>(
        "krakarr.task.duration", "s", "Duration of scheduled task runs.",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.01, 0.05, 0.1, 0.5, 1, 5, 15, 60, 300, 900, 3600] });
    public static readonly Histogram<double> CommandDuration = Meter.CreateHistogram<double>(
        "krakarr.command.duration", "s", "Duration of queued commands (searches, refreshes, library imports).",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.1, 0.5, 1, 5, 15, 60, 300, 900, 3600] });

    // ---- Re-encoding ----
    public static readonly Counter<long> TranscodeJobs = Meter.CreateCounter<long>(
        "krakarr.transcode.jobs", "{job}", "Re-encode jobs that ended, by outcome (succeeded, skipped, failed, cancelled, requeued), encoder and target codec.");
    public static readonly Histogram<double> TranscodeDuration = Meter.CreateHistogram<double>(
        "krakarr.transcode.duration", "s", "Time a re-encode job ran, from the first check to the swap.",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [10, 60, 300, 600, 1200, 1800, 3600, 7200, 14400, 28800, 57600] });
    public static readonly Histogram<double> TranscodeSpeed = Meter.CreateHistogram<double>(
        "krakarr.transcode.speed", "1", "Encode speed relative to playback (2 = twice realtime) of successful ffmpeg attempts.",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.1, 0.25, 0.5, 1, 2, 4, 8, 16, 32] });
    public static readonly Counter<long> TranscodeAttempts = Meter.CreateCounter<long>(
        "krakarr.transcode.attempts", "{attempt}", "ffmpeg encode attempts by encoder and outcome; a failed hardware attempt falls back to the next.");
    public static readonly Counter<long> TranscodeSourceSize = Meter.CreateCounter<long>(
        "krakarr.transcode.source.size", "By", "Size of the originals of successful re-encodes.");
    public static readonly Counter<long> TranscodeSavedSize = Meter.CreateCounter<long>(
        "krakarr.transcode.saved.size", "By", "Disk space saved by successful re-encodes.");
    public static readonly UpDownCounter<long> TranscodeRunning = Meter.CreateUpDownCounter<long>(
        "krakarr.transcode.running", "{job}", "Re-encode jobs running now.");

    // ---- Auth ----
    public static readonly Counter<long> Logins = Meter.CreateCounter<long>(
        "krakarr.auth.logins", "{login}", "Sign-in attempts.");

    // ---- Tag names ----
    public const string MediaTypeTag = "krakarr.media_type";
    public const string IndexerTag = "krakarr.indexer";
    public const string OutcomeTag = "krakarr.outcome";
    public const string TaskTag = "krakarr.task";
    public const string CommandTag = "krakarr.command";
    public const string EventTag = "krakarr.event";
    public const string SearchKindTag = "krakarr.search.kind";
    public const string ClientTag = "krakarr.download_client";
    public const string EncoderTag = "krakarr.transcode.encoder";
    public const string HardwareTag = "krakarr.transcode.hardware";
    public const string CodecTag = "krakarr.transcode.codec";

    public const string Success = "success";
    public const string Failure = "failure";

    /// <summary>"movie", "series" or "other".</summary>
    public static string MediaTypeValue(Domain.MediaType? type) => type switch
    {
        Domain.MediaType.Movie => "movie",
        Domain.MediaType.Series => "series",
        _ => "other",
    };

    /// <summary>Marks the activity failed and records the exception as a span event.</summary>
    public static void RecordException(this Activity? activity, Exception ex)
    {
        if (activity is null) return;
        activity.SetStatus(ActivityStatusCode.Error, ex.Message);
        activity.AddException(ex);
    }
}
