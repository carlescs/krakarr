using System.Diagnostics;
using System.Diagnostics.Metrics;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Jobs;
using Krakarr.Core.MediaServers;
using Krakarr.Core.Processes;
using Krakarr.Core.Telemetry;
using Krakarr.Data;
using Krakarr.Media.Files;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Transcoding.Tests;

/// <summary>
/// Encodes a tiny generated H.264 clip to HEVC with libx265, end to end: scan, queue, encode, verify, replace. Needs an
/// ffmpeg with libx264 and libx265 on PATH; skipped otherwise.
/// </summary>
public sealed class EncodeIntegrationTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("krakarr-transcode");
    private readonly RecordingMediaServers _mediaServers = new();
    private ServiceProvider _services = null!;
    private string _movieFolder = null!;

    private static readonly Lazy<Task<string?>> Missing = new(FindMissingAsync);

    /// <summary>Why the test can't run here, or null.</summary>
    private static async Task<string?> FindMissingAsync()
    {
        var ffmpeg = ExternalProcess.Locate(null, "ffmpeg");
        if (ffmpeg is null || ExternalProcess.Locate(null, "ffprobe") is null) return "ffmpeg and ffprobe are not installed";
        var list = await ExternalProcess.CaptureAsync(ffmpeg, ["-hide_banner", "-encoders"], 256 * 1024, TimeSpan.FromSeconds(30), CancellationToken.None);
        var encoders = EncoderCatalog.ParseEncoderList(list.Output);
        return encoders.Contains("libx264") && encoders.Contains("libx265") ? null : "ffmpeg has no libx264 or libx265";
    }

    private sealed class RecordingMediaServers : IMediaServerNotifier
    {
        public List<string> Paths { get; } = [];
        public void PathChanged(string path) => Paths.Add(path);
    }

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<KrakarrDbContext>(o => o.UseSqlite(_connection));
        services.AddKrakarrData();
        services.AddSingleton<IEventHub, NullEventHub>();
        services.AddSingleton<IMediaServerNotifier>(_mediaServers);
        services.AddSingleton<BackgroundTasks>();
        services.AddKrakarrTranscoding();
        _services = services.BuildServiceProvider();
        using var scope = _services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Database.EnsureCreatedAsync();
        _movieFolder = Path.Combine(_root.FullName, "movies", "Clip (2020)");
        Directory.CreateDirectory(_movieFolder);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
        SqliteConnection.ClearAllPools();
        _root.Delete(recursive: true);
    }

    private static TranscodeRule Rule(int minSavings = 0, int quality = 34) => new()
    {
        Name = "To HEVC",
        Conditions = new() { Codecs = ["AVC"] },
        Action = new() { Codec = TargetCodec.Hevc, Preference = EncoderPreference.SoftwareOnly, Quality = quality, Speed = EncodeSpeed.Fast, MinSavingsPercent = minSavings },
    };

    /// <summary>A noisy 3 s H.264 clip (<paramref name="crf"/>: 10 = big, 40 = already small) with an audio track and an SRT track, plus an external subtitle.</summary>
    private async Task<(int MovieId, string Video)> AddClipAsync(CancellationToken ct, int crf = 10)
    {
        var video = Path.Combine(_movieFolder, "Clip (2020) [WEBDL-1080p] x264.mkv");
        var srt = Path.Combine(_root.FullName, "in.srt");
        await File.WriteAllTextAsync(srt, "1\n00:00:00,500 --> 00:00:02,000\nHello\n", ct);
        var run = await ExternalProcess.RunAsync("ffmpeg",
            ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=25:duration=3,noise=alls=40:allf=t",
             "-f", "lavfi", "-i", "sine=frequency=440:duration=3", "-i", srt,
             "-map", "0", "-map", "1", "-map", "2", "-c:v", "libx264", "-preset", "ultrafast", "-crf", crf.ToString(System.Globalization.CultureInfo.InvariantCulture), "-c:a", "aac", "-c:s", "srt", video],
            TimeSpan.FromMinutes(2), ct);
        Assert.True(run.Success, run.Output);
        await File.WriteAllTextAsync(Path.ChangeExtension(video, ".en.srt"), "1\n00:00:00,500 --> 00:00:02,000\nHello\n", ct);

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var profile = new QualityProfile { Name = "HD" };
        var movie = new Movie { TmdbId = 1, Title = "Clip", Year = 2020, Path = _movieFolder, QualityProfile = profile };
        db.Movies.Add(movie);
        await db.SaveChangesAsync(ct);
        var file = new MovieFile
        {
            MovieId = movie.Id, RelativePath = Path.GetFileName(video), Size = new FileInfo(video).Length, QualityId = Qualities.WebDl1080.Id,
            DateAdded = DateTimeOffset.UtcNow.AddDays(-30), MediaInfo = await MediaInfoSummary.ReadFileAsync(video, ct),
        };
        db.MovieFiles.Add(file);
        await db.SaveChangesAsync(ct);
        movie.MovieFileId = file.Id;
        db.SubtitleFiles.Add(new SubtitleFile { MovieFileId = file.Id, Language = "en", Path = Path.ChangeExtension(video, ".en.srt"), Provider = "disk" });
        await db.SaveChangesAsync(ct);
        return (movie.Id, video);
    }

    private async Task ConfigureAsync(TranscodeRule rule, CancellationToken ct)
    {
        using var scope = _services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
        await settings.SaveAsync(new TranscodeSettings { Enabled = true, SoftwareThreads = 2 }, ct);
        await settings.SaveAsync(new TranscodeRuleSet { Rules = [rule] }, ct);
    }

    private async Task<TranscodeJob> QueueAndRunAsync(int movieId, CancellationToken ct, TranscodeAction? options = null)
    {
        int jobId;
        using (var scope = _services.CreateScope())
        {
            var result = await scope.ServiceProvider.GetRequiredService<TranscodeScanner>()
                .ScanAsync(new TranscodeScope(MovieId: movieId), queue: true, options: options, ct: ct);
            Assert.True(result.Queued == 1, result.Reason);
            jobId = await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().TranscodeJobs.Select(j => j.Id).SingleAsync(ct);
        }

        using (var scope = _services.CreateScope())
        {
            using var control = new TranscodeJobControl(jobId);
            await scope.ServiceProvider.GetRequiredService<TranscodeRunner>().RunAsync(control, ct);
        }

        using (var scope = _services.CreateScope())
            return await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().TranscodeJobs.AsNoTracking().SingleAsync(j => j.Id == jobId, ct);
    }

    [Fact]
    public async Task Encodes_verifies_and_replaces_the_file()
    {
        if (await Missing.Value is { } why) Assert.Skip(why);
        var ct = TestContext.Current.CancellationToken;
        await ConfigureAsync(Rule(), ct);
        var (movieId, video) = await AddClipAsync(ct);
        var originalSize = new FileInfo(video).Length;

        var job = await QueueAndRunAsync(movieId, ct);

        Assert.True(job.Status == TranscodeJobStatus.Succeeded, job.Message);
        Assert.Equal("libx265", job.Encoder);
        Assert.False(job.Hardware);
        Assert.Equal("AVC", job.SourceCodec);
        Assert.Equal("HEVC", job.TargetCodec);
        Assert.True(job.OutputSize < originalSize);
        Assert.True(job.DurationSeconds > 0);
        Assert.Null(job.TempPath);

        var renamed = Path.Combine(_movieFolder, "Clip (2020) [WEBDL-1080p] x265.mkv");
        Assert.False(File.Exists(video));
        Assert.True(File.Exists(renamed));
        Assert.True(File.Exists(Path.ChangeExtension(renamed, ".en.srt")));
        Assert.DoesNotContain(Directory.EnumerateFiles(_movieFolder), TranscodeRunner.IsTempFile);
        Assert.Contains(_movieFolder, _mediaServers.Paths);

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var file = await db.MovieFiles.SingleAsync(ct);
        Assert.Equal(Path.GetFileName(renamed), file.RelativePath);
        Assert.Equal(new FileInfo(renamed).Length, file.Size);
        Assert.Equal("HEVC", MediaInfoSummary.Parse(file.MediaInfo)?.VideoCodec);
        Assert.Equal(Path.ChangeExtension(renamed, ".en.srt"), (await db.SubtitleFiles.SingleAsync(ct)).Path);

        // The job is counted in the stored statistics, under its movie's library.
        var stat = await db.TranscodeStats.SingleAsync(ct);
        Assert.Equal((TranscodeJobStatus.Succeeded, 1, "libx265"), (stat.Status, stat.Count, stat.Encoder));
        Assert.Equal(originalSize - job.OutputSize, stat.SourceBytes - stat.OutputBytes);
        Assert.Equal(Library.SeededMovies, stat.LibraryId);

        // The output keeps the audio and subtitle tracks.
        var info = await MediaInfoReader.ReadAsync(renamed, ct);
        Assert.Single(info.Audio);
        Assert.Single(info.Subtitles);

        // Already HEVC now: another scan finds nothing.
        var again = await scope.ServiceProvider.GetRequiredService<TranscodeScanner>().ScanAsync(new TranscodeScope(), queue: false, TranscodeTrigger.Scan, ct: ct);
        Assert.Equal(0, again.Matched);
    }

    [Fact]
    public async Task Keeps_the_original_when_the_result_is_not_worth_it()
    {
        if (await Missing.Value is { } why) Assert.Skip(why);
        var ct = TestContext.Current.CancellationToken;
        // A small source encoded at a much higher quality only grows.
        await ConfigureAsync(Rule(minSavings: 10, quality: 0), ct);
        var (movieId, video) = await AddClipAsync(ct, crf: 40);
        var originalSize = new FileInfo(video).Length;

        var job = await QueueAndRunAsync(movieId, ct);

        Assert.True(job.Status == TranscodeJobStatus.Skipped, job.Message);
        Assert.StartsWith("Not worth it", job.Message);
        Assert.Equal(originalSize, new FileInfo(video).Length);
        Assert.DoesNotContain(Directory.EnumerateFiles(_movieFolder), TranscodeRunner.IsTempFile);

        // Marked: the scheduled scan leaves it alone, a scan by hand doesn't.
        using var scope = _services.CreateScope();
        var scanner = scope.ServiceProvider.GetRequiredService<TranscodeScanner>();
        Assert.Equal(0, (await scanner.ScanAsync(new TranscodeScope(), queue: false, TranscodeTrigger.Scan, ct: ct)).Matched);
        Assert.Equal(1, (await scanner.ScanAsync(new TranscodeScope(MovieId: movieId), queue: false, TranscodeTrigger.Manual, ct: ct)).Matched);
    }

    [Fact]
    public async Task Offers_to_force_a_file_no_rule_matches()
    {
        if (await Missing.Value is { } why) Assert.Skip(why);
        var ct = TestContext.Current.CancellationToken;
        await ConfigureAsync(Rule() with { Conditions = new() { Codecs = ["MPEG-2"] } }, ct);
        var (movieId, _) = await AddClipAsync(ct);

        using var scope = _services.CreateScope();
        var scanner = scope.ServiceProvider.GetRequiredService<TranscodeScanner>();
        var manual = await scanner.ScanAsync(new TranscodeScope(MovieId: movieId), queue: false, TranscodeTrigger.Manual, ct: ct);
        Assert.Equal(0, manual.Matched);
        Assert.Contains("isn't one of MPEG-2", manual.Reason);
        Assert.True(manual.CanForce);
        // The library scan never forces, so it doesn't offer to.
        Assert.False((await scanner.ScanAsync(new TranscodeScope(), queue: false, TranscodeTrigger.Scan, ct: ct)).CanForce);

        var forced = await scanner.ScanAsync(new TranscodeScope(MovieId: movieId), queue: false, TranscodeTrigger.Forced, ct: ct);
        Assert.Equal(1, forced.Matched);
        Assert.False(forced.CanForce);
    }

    [Fact]
    public async Task Encodes_with_options_given_for_the_run()
    {
        if (await Missing.Value is { } why) Assert.Skip(why);
        var ct = TestContext.Current.CancellationToken;
        // No rule matches the clip; the run's own options apply anyway.
        await ConfigureAsync(Rule() with { Conditions = new() { Codecs = ["MPEG-2"] } }, ct);
        var (movieId, video) = await AddClipAsync(ct);
        var options = new TranscodeAction
        {
            Codec = TargetCodec.Hevc, Preference = EncoderPreference.SoftwareOnly, Quality = 34, Speed = EncodeSpeed.Fast, TenBit = false, MinSavingsPercent = 0,
        };

        var job = await QueueAndRunAsync(movieId, ct, options);

        Assert.True(job.Status == TranscodeJobStatus.Succeeded, job.Message);
        Assert.Equal(TranscodeTrigger.Custom, job.Trigger);
        Assert.Equal(TranscodeRule.CustomName, job.RuleName);
        Assert.Equal(options, CustomTranscode.Parse(job.Options));
        Assert.False(File.Exists(video));

        // Already HEVC: the rules leave it alone, but another custom run may re-encode it at another quality.
        using var scope = _services.CreateScope();
        var scanner = scope.ServiceProvider.GetRequiredService<TranscodeScanner>();
        Assert.Equal(0, (await scanner.ScanAsync(new TranscodeScope(MovieId: movieId), queue: false, TranscodeTrigger.Forced, ct: ct)).Matched);
        var again = await scanner.ScanAsync(new TranscodeScope(MovieId: movieId), queue: false, options: options with { Quality = 40 }, ct: ct);
        Assert.Equal(1, again.Matched);
        Assert.Equal(TranscodeRule.CustomName, again.Matches[0].Rule);
    }

    [Fact]
    public async Task Keeps_both_files_when_asked_in_a_custom_run()
    {
        if (await Missing.Value is { } why) Assert.Skip(why);
        var ct = TestContext.Current.CancellationToken;
        await ConfigureAsync(Rule(), ct);
        var (movieId, video) = await AddClipAsync(ct);
        var originalSize = new FileInfo(video).Length;
        var options = new TranscodeAction
        {
            Codec = TargetCodec.Hevc, Preference = EncoderPreference.SoftwareOnly, Quality = 34, Speed = EncodeSpeed.Fast, TenBit = false, MinSavingsPercent = 0, KeepOriginal = true,
        };

        var job = await QueueAndRunAsync(movieId, ct, options);

        Assert.True(job.Status == TranscodeJobStatus.Succeeded, job.Message);
        Assert.Equal(options, CustomTranscode.Parse(job.Options));
        var copy = Path.Combine(_movieFolder, "Clip (2020) [WEBDL-1080p] x265 - HEVC.mkv");
        Assert.True(File.Exists(video));
        Assert.Equal(originalSize, new FileInfo(video).Length);
        Assert.True(File.Exists(copy));
        Assert.True(new FileInfo(copy).Length < originalSize);
        Assert.True(File.Exists(Path.ChangeExtension(video, ".en.srt")));

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var file = await db.MovieFiles.SingleAsync(ct);
        Assert.Equal(Path.GetFileName(video), file.RelativePath);
        Assert.Equal(originalSize, file.Size);
        var stat = await db.TranscodeStats.SingleAsync(ct);
        Assert.Equal((1, 0L, 0L), (stat.Count, stat.SourceBytes, stat.OutputBytes));
    }

    [Fact]
    public async Task A_custom_run_not_worth_it_does_not_mark_the_file()
    {
        if (await Missing.Value is { } why) Assert.Skip(why);
        var ct = TestContext.Current.CancellationToken;
        await ConfigureAsync(Rule(), ct);
        var (movieId, video) = await AddClipAsync(ct, crf: 40);
        var originalSize = new FileInfo(video).Length;

        var job = await QueueAndRunAsync(movieId, ct, new TranscodeAction
        {
            Codec = TargetCodec.Hevc, Preference = EncoderPreference.SoftwareOnly, Quality = 0, Speed = EncodeSpeed.Fast, MinSavingsPercent = 10,
        });

        Assert.True(job.Status == TranscodeJobStatus.Skipped, job.Message);
        Assert.Contains("the run wants 10 %", job.Message);
        Assert.Equal(originalSize, new FileInfo(video).Length);
        // The rules may still try it: the scheduled scan picks it up.
        using var scope = _services.CreateScope();
        Assert.Equal(1, (await scope.ServiceProvider.GetRequiredService<TranscodeScanner>().ScanAsync(new TranscodeScope(), queue: false, TranscodeTrigger.Scan, ct: ct)).Matched);
    }

    [Fact]
    public async Task Detection_finds_the_software_encoders()
    {
        if (await Missing.Value is { } why) Assert.Skip(why);
        var ct = TestContext.Current.CancellationToken;
        var detection = _services.GetRequiredService<EncoderDetection>();
        var caps = await detection.DetectAsync(new TranscodeSettings(), ct);
        Assert.Null(caps.Error);
        var x265 = caps.Encoders.Single(e => e.Encoder == "libx265");
        Assert.True(x265.Works, x265.Error);
        Assert.True(x265.TenBit);
        Assert.True(x265.Hdr);
        Assert.Same(caps, await detection.GetAsync(new TranscodeSettings(), ct));
        Assert.Contains(caps.Encoders, e => e.Encoder == "hevc_vaapi");
    }

    [Fact]
    public async Task Records_spans_and_metrics()
    {
        if (await Missing.Value is { } why) Assert.Skip(why);
        var ct = TestContext.Current.CancellationToken;
        await ConfigureAsync(Rule(), ct);
        var (movieId, _) = await AddClipAsync(ct);

        // Other tests run in parallel: keep only this run's trace and the measurements tagged with its encoder.
        List<Activity> spans = [];
        using var activities = new ActivityListener
        {
            ShouldListenTo = s => s.Name == KrakarrTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { lock (spans) spans.Add(a); },
        };
        ActivitySource.AddActivityListener(activities);
        List<(string Name, double Value, Dictionary<string, object?> Tags)> measurements = [];
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == KrakarrTelemetry.Name && instrument.Name.StartsWith("krakarr.transcode.", StringComparison.Ordinal))
                listener.EnableMeasurementEvents(instrument);
        };
        void Add(Instrument i, double v, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var copy = new Dictionary<string, object?>();
            foreach (var t in tags) copy[t.Key] = t.Value;
            lock (measurements) measurements.Add((i.Name, v, copy));
        }
        meters.SetMeasurementEventCallback<long>((i, v, tags, _) => Add(i, v, tags));
        meters.SetMeasurementEventCallback<double>((i, v, tags, _) => Add(i, v, tags));
        meters.Start();

        var job = await QueueAndRunAsync(movieId, ct);
        Assert.True(job.Status == TranscodeJobStatus.Succeeded, job.Message);

        Activity root;
        lock (spans) root = spans.Single(a => a.OperationName == "transcode" && Equals(a.GetTagItem("krakarr.transcode.job"), job.Id));
        Assert.Equal("succeeded", root.GetTagItem(KrakarrTelemetry.OutcomeTag));
        Assert.Equal("libx265", root.GetTagItem(KrakarrTelemetry.EncoderTag));
        Assert.Equal(job.SourceSize - job.OutputSize, root.GetTagItem("krakarr.transcode.saved.size"));
        string[] children;
        lock (spans) children = spans.Where(a => a.TraceId == root.TraceId && a != root).Select(a => a.OperationName).ToArray();
        Assert.Contains("transcode check", children);
        Assert.Contains("transcode encode", children);
        Assert.Contains("transcode verify", children);
        Assert.Contains("transcode swap", children);

        (string Name, double Value, Dictionary<string, object?> Tags)[] mine;
        lock (measurements) mine = measurements.ToArray();
        Assert.Contains(mine, m => m.Name == "krakarr.transcode.jobs" && Equals(m.Tags[KrakarrTelemetry.OutcomeTag], "succeeded") && Equals(m.Tags[KrakarrTelemetry.EncoderTag], "libx265"));
        Assert.Contains(mine, m => m.Name == "krakarr.transcode.attempts" && Equals(m.Tags[KrakarrTelemetry.OutcomeTag], KrakarrTelemetry.Success));
        Assert.Contains(mine, m => m.Name == "krakarr.transcode.speed" && m.Value > 0);
        Assert.Contains(mine, m => m.Name == "krakarr.transcode.saved.size" && m.Value > 0);
        Assert.Contains(mine, m => m.Name == "krakarr.transcode.running" && m.Value > 0);
        Assert.Contains(mine, m => m.Name == "krakarr.transcode.running" && m.Value < 0);
    }
}
