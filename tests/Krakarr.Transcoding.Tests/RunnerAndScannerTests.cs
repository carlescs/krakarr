using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Jobs;
using Krakarr.Core.MediaServers;
using Krakarr.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Krakarr.Transcoding.Tests;

public sealed class RunnerAndScannerTests : IAsyncLifetime
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("krakarr-tc-unit");
    private readonly RecordingMediaServers _mediaServers = new();
    private ServiceProvider _services = null!;
    private string _dbPath = null!;
    private string _movieFolder = null!;
    private string _fakeFfmpeg = null!;
    private string _fakeFfprobe = null!;

    private sealed class RecordingMediaServers : IMediaServerNotifier
    {
        public List<string> Paths { get; } = [];
        public void PathChanged(string path) => Paths.Add(path);
    }

    public async ValueTask InitializeAsync()
    {
        _dbPath = Path.Combine(_root.FullName, "transcode.db");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<KrakarrDbContext>(o => o.UseSqlite($"Data Source={_dbPath};Pooling=False"));
        services.AddKrakarrData();
        services.AddSingleton<IEventHub, NullEventHub>();
        services.AddSingleton<IMediaServerNotifier>(_mediaServers);
        services.AddSingleton<BackgroundTasks>();
        services.AddKrakarrTranscoding();
        _services = services.BuildServiceProvider();
        using var scope = _services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Database.EnsureCreatedAsync();
        _movieFolder = Path.Combine(_root.FullName, "movies", "Test Movie (2022)");
        Directory.CreateDirectory(_movieFolder);

        _fakeFfmpeg = Path.Combine(_root.FullName, "ffmpeg");
        _fakeFfprobe = Path.Combine(_root.FullName, "ffprobe");
        if (OperatingSystem.IsLinux())
        {
            await File.WriteAllTextAsync(_fakeFfmpeg, """
                #!/bin/sh
                for arg in "$@"; do
                  case "$arg" in
                    -version) echo "ffmpeg version 7.0"; exit 0 ;;
                    -encoders) echo " V..... libx265              libx265 H.265 / HEVC"; exit 0 ;;
                  esac
                done
                out=""
                for arg in "$@"; do out="$arg"; done
                if [ -n "$KRAKARR_FAIL_FFMPEG" ]; then
                  echo "simulated failure" >&2
                  exit 1
                fi
                echo "out_time_ms=500000"
                echo "progress=end"
                if [ "$out" != "-" ]; then
                  printf '%*s' "${KRAKARR_OUT_BYTES:-100}" '' > "$out"
                fi
                exit 0
                """);
            await File.WriteAllTextAsync(_fakeFfprobe, """
                #!/bin/sh
                cat <<'EOF'
                {"streams":[{"codec_type":"video","codec_name":"hevc","width":1920,"height":1080},{"codec_type":"audio","codec_name":"aac"}],"format":{"duration":"120.0"}}
                EOF
                exit 0
                """);
            File.SetUnixFileMode(_fakeFfmpeg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(_fakeFfprobe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        SqliteConnection.ClearAllPools();
        _root.Delete(recursive: true);
    }

    private async Task ConfigureFakeToolsAsync(CancellationToken ct)
    {
        using var scope = _services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
        await settings.SaveAsync(new TranscodeSettings
        {
            Enabled = true,
            FfmpegPath = _fakeFfmpeg,
            FfprobePath = _fakeFfprobe,
            LowPriority = false,
        }, ct);
        await settings.SaveAsync(new TranscodeRuleSet
        {
            Rules =
            [
                new TranscodeRule
                {
                    Name = "AVC to HEVC",
                    Enabled = true,
                    Conditions = new() { Codecs = ["AVC"] },
                    Action = new()
                    {
                        Codec = TargetCodec.Hevc,
                        Preference = EncoderPreference.SoftwareOnly,
                        Quality = 28,
                        MinSavingsPercent = 10,
                    },
                },
            ],
        }, ct);
    }

    private async Task<(int MovieId, int MovieFileId, string FilePath)> SeedMovieAsync(string fileName, int sizeBytes, string codec = "AVC", CancellationToken ct = default)
    {
        var path = Path.Combine(_movieFolder, fileName);
        await File.WriteAllBytesAsync(path, new byte[sizeBytes], ct);
        await File.WriteAllTextAsync(Path.ChangeExtension(path, ".en.srt"), "1\n00:00:00,000 --> 00:00:01,000\nHi\n", ct);

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var profile = new QualityProfile { Name = "HD-1080p" };
        var movie = new Movie { TmdbId = Random.Shared.Next(1, 999999), Title = "Test Movie", Year = 2022, Path = _movieFolder, QualityProfile = profile };
        db.Movies.Add(movie);
        await db.SaveChangesAsync(ct);

        var mf = new MovieFile
        {
            MovieId = movie.Id,
            RelativePath = fileName,
            Size = sizeBytes,
            DateAdded = DateTimeOffset.UtcNow.AddDays(-10),
            MediaInfo = $$"""{"vc":"{{codec}}","w":1920,"h":1080,"d":120}""",
        };
        db.MovieFiles.Add(mf);
        await db.SaveChangesAsync(ct);
        return (movie.Id, mf.Id, path);
    }

    [Fact]
    public async Task EncoderDetection_detects_missing_and_fake_ffmpeg_and_caches()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Shell script fake tools require Linux");
        var ct = TestContext.Current.CancellationToken;

        using var scope = _services.CreateScope();
        var detection = scope.ServiceProvider.GetRequiredService<EncoderDetection>();

        var missing = await detection.DetectAsync(new TranscodeSettings { FfmpegPath = "/nonexistent/ffmpeg" }, ct);
        Assert.NotNull(missing.Error);
        Assert.False(missing.AnyWorking);

        var detected = await detection.DetectAsync(new TranscodeSettings { FfmpegPath = _fakeFfmpeg, FfprobePath = _fakeFfprobe }, ct);
        Assert.Null(detected.Error);
        Assert.True(detected.AnyWorking);
        Assert.Contains(detected.Encoders, e => e.Encoder == "libx265" && e.Works);

        var cached = await detection.GetAsync(new TranscodeSettings { FfmpegPath = _fakeFfmpeg, FfprobePath = _fakeFfprobe }, ct);
        Assert.Same(detected, cached);
    }

    [Fact]
    public async Task Scanner_previews_queues_and_respects_custom_and_forced_triggers()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Shell script fake tools require Linux");
        var ct = TestContext.Current.CancellationToken;
        await ConfigureFakeToolsAsync(ct);
        var (movieId, fileId, _) = await SeedMovieAsync("Test.Movie.2022.x264.mkv", 2000, "AVC", ct);
        var (_, hevcFileId, _) = await SeedMovieAsync("Already.Hevc.2022.mkv", 2000, "HEVC", ct);

        using var scope = _services.CreateScope();
        var scanner = scope.ServiceProvider.GetRequiredService<TranscodeScanner>();

        // Preview (queue = false)
        var preview = await scanner.ScanAsync(new TranscodeScope(MovieId: movieId), queue: false, ct: ct);
        Assert.Equal(1, preview.Checked);
        Assert.Equal(1, preview.Matched);
        Assert.Equal(0, preview.Queued);
        Assert.Single(preview.Matches);

        // HEVC file doesn't match AVC->HEVC rule, CanForce is false because rule is already HEVC or no fallback
        var hevcPreview = await scanner.ScanAsync(new TranscodeScope(MovieFileId: hevcFileId), queue: false, ct: ct);
        Assert.Equal(0, hevcPreview.Matched);
        Assert.NotNull(hevcPreview.Reason);

        // Queue AVC file
        var queued = await scanner.ScanAsync(new TranscodeScope(MovieFileId: fileId), queue: true, ct: ct);
        Assert.Equal(1, queued.Queued);

        // Second queue skips already-active file
        var second = await scanner.ScanAsync(new TranscodeScope(MovieFileId: fileId), queue: true, ct: ct);
        Assert.Equal(0, second.Queued);

        // Custom trigger on HEVC file
        var custom = await scanner.ScanAsync(
            new TranscodeScope(MovieFileId: hevcFileId),
            queue: true,
            options: new TranscodeAction { Codec = TargetCodec.Hevc, Preference = EncoderPreference.SoftwareOnly, Quality = 28, MinSavingsPercent = 0 },
            ct: ct);
        Assert.Equal(1, custom.Queued);
    }

    private static async Task RunJobAsync(
        IServiceProvider sp,
        int jobId,
        string? outBytes = null,
        bool fail = false,
        bool? stopRequeue = null,
        CancellationToken ct = default)
    {
        Environment.SetEnvironmentVariable("KRAKARR_OUT_BYTES", outBytes);
        Environment.SetEnvironmentVariable("KRAKARR_FAIL_FFMPEG", fail ? "1" : null);
        try
        {
            var runner = sp.GetRequiredService<TranscodeRunner>();
            using var control = new TranscodeJobControl(jobId);
            if (stopRequeue is { } requeue)
                control.Stop(requeue);
            await runner.RunAsync(control, ct);
        }
        finally
        {
            Environment.SetEnvironmentVariable("KRAKARR_OUT_BYTES", null);
            Environment.SetEnvironmentVariable("KRAKARR_FAIL_FFMPEG", null);
        }
    }

    [Fact]
    public async Task Runner_succeeds_replaces_file_renames_sidecars_and_notifies_media_servers()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Shell script fake tools require Linux");
        var ct = TestContext.Current.CancellationToken;
        await ConfigureFakeToolsAsync(ct);
        var (movieId, fileId, path) = await SeedMovieAsync("Clip.2022.x264.mkv", 2000, "AVC", ct);

        using var scope = _services.CreateScope();
        var scanner = scope.ServiceProvider.GetRequiredService<TranscodeScanner>();
        var scan = await scanner.ScanAsync(new TranscodeScope(MovieId: movieId), queue: true, ct: ct);
        Assert.Equal(1, scan.Queued);

        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var job = await db.TranscodeJobs.FirstAsync(j => j.MovieFileId == fileId, ct);
        await RunJobAsync(scope.ServiceProvider, job.Id, outBytes: "200", ct: ct);

        var updated = await db.TranscodeJobs.AsNoTracking().FirstAsync(j => j.Id == job.Id, ct);
        Assert.Equal(TranscodeJobStatus.Succeeded, updated.Status);
        Assert.Equal(200, updated.OutputSize);
        Assert.False(File.Exists(path));
        var mf = await db.MovieFiles.AsNoTracking().FirstAsync(f => f.Id == fileId, ct);
        Assert.Equal(200, mf.Size);
        Assert.Contains("x265", mf.RelativePath);
        Assert.True(File.Exists(Path.ChangeExtension(Path.Combine(_movieFolder, mf.RelativePath), ".en.srt")));
        Assert.Contains(_movieFolder, _mediaServers.Paths);
    }

    [Theory]
    [InlineData("Clip.2022.x264.mkv")] // renamed to x265
    [InlineData("Clip.2022.mkv")] // same name, replaced in place
    public async Task Runner_moves_the_original_to_the_recycle_bin(string fileName)
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Shell script fake tools require Linux");
        var ct = TestContext.Current.CancellationToken;
        await ConfigureFakeToolsAsync(ct);
        var (movieId, fileId, path) = await SeedMovieAsync(fileName, 2000, "AVC", ct);
        var temp = Directory.CreateTempSubdirectory("krakarr-bin").FullName;
        try
        {
            using var scope = _services.CreateScope();
            var settings = scope.ServiceProvider.GetRequiredService<ISettingsService>();
            var scanner = scope.ServiceProvider.GetRequiredService<TranscodeScanner>();
            var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
            async Task<TranscodeJob> EncodeAsync(string bin)
            {
                await settings.SaveAsync(new MediaManagementSettings { RecycleBinPath = bin }, ct);
                await scanner.ScanAsync(new TranscodeScope(MovieId: movieId), queue: true, ct: ct);
                var id = await db.TranscodeJobs.Where(j => j.MovieFileId == fileId).MaxAsync(j => j.Id, ct);
                await RunJobAsync(scope.ServiceProvider, id, outBytes: "200", ct: ct);
                return await db.TranscodeJobs.AsNoTracking().FirstAsync(j => j.Id == id, ct);
            }

            // A bin that can't be used: the job fails and the original stays.
            var blocked = Path.Combine(temp, "a-file");
            await File.WriteAllTextAsync(blocked, "", ct);
            Assert.Equal(TranscodeJobStatus.Failed, (await EncodeAsync(blocked)).Status);
            Assert.Equal(2000, new FileInfo(path).Length);
            Assert.Single(Directory.GetFiles(_movieFolder, "*.mkv"));
            await db.TranscodeJobs.ExecuteDeleteAsync(ct);
            db.ChangeTracker.Clear();

            var bin = Path.Combine(temp, "bin");
            Assert.Equal(TranscodeJobStatus.Succeeded, (await EncodeAsync(bin)).Status);
            var original = Assert.Single(Directory.GetFiles(bin, "*", SearchOption.AllDirectories));
            Assert.Equal(fileName, Path.GetFileName(original));
            Assert.Equal(2000, new FileInfo(original).Length);
            Assert.Equal(200, new FileInfo(Assert.Single(Directory.GetFiles(_movieFolder, "*.mkv"))).Length);
            Assert.Single(Directory.GetFiles(_movieFolder, "*.srt")); // subtitles stay with the new file
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task Runner_keeps_both_files_for_custom_run_including_hardlinks_and_collisions()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Shell script fake tools require Linux");
        var ct = TestContext.Current.CancellationToken;
        await ConfigureFakeToolsAsync(ct);
        var (movieId, fileId, path) = await SeedMovieAsync("KeepBoth (2022) [WEBDL-1080p].mkv", 2000, "AVC", ct);
        var originalSubtitle = Path.ChangeExtension(path, ".en.srt");
        // Hardlink to simulate a seeding torrent: replacing would be blocked, keeping both is allowed.
        var seedLink = Path.Combine(_root.FullName, "seeding-copy.mkv");
        Assert.True(Krakarr.Media.Files.FileTransfer.TryHardLink(path, seedLink));

        var options = new TranscodeAction
        {
            Codec = TargetCodec.Hevc, Preference = EncoderPreference.SoftwareOnly, Quality = 28, MinSavingsPercent = 10, KeepOriginal = true,
        };

        using var scope = _services.CreateScope();
        var scanner = scope.ServiceProvider.GetRequiredService<TranscodeScanner>();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();

        // Replacing the hardlinked file is blocked, while keeping both queues cleanly.
        var replaceScan = await scanner.ScanAsync(new TranscodeScope(MovieId: movieId), queue: false, options: options with { KeepOriginal = false }, ct: ct);
        Assert.Equal(0, replaceScan.Matched);
        Assert.Contains("hardlinked", replaceScan.Reason);

        var scan1 = await scanner.ScanAsync(new TranscodeScope(MovieId: movieId), queue: true, options: options, ct: ct);
        Assert.Equal(1, scan1.Queued);
        var job1 = await db.TranscodeJobs.OrderByDescending(j => j.Id).FirstAsync(j => j.MovieFileId == fileId, ct);
        await RunJobAsync(scope.ServiceProvider, job1.Id, outBytes: "400", ct: ct);

        var done1 = await db.TranscodeJobs.AsNoTracking().FirstAsync(j => j.Id == job1.Id, ct);
        Assert.Equal(TranscodeJobStatus.Succeeded, done1.Status);
        Assert.Equal(400, done1.OutputSize);
        Assert.Contains("KeepBoth (2022) [WEBDL-1080p] - HEVC.mkv", done1.Message);

        var copy1 = Path.Combine(_movieFolder, "KeepBoth (2022) [WEBDL-1080p] - HEVC.mkv");
        Assert.True(File.Exists(path));
        Assert.Equal(2000, new FileInfo(path).Length);
        Assert.True(File.Exists(copy1));
        Assert.Equal(400, new FileInfo(copy1).Length);
        Assert.True(File.Exists(originalSubtitle));
        Assert.Contains(_movieFolder, _mediaServers.Paths);

        // Library row still points at the untouched original file.
        var mf = await db.MovieFiles.AsNoTracking().FirstAsync(f => f.Id == fileId, ct);
        Assert.Equal("KeepBoth (2022) [WEBDL-1080p].mkv", mf.RelativePath);
        Assert.Equal(2000, mf.Size);

        // Statistics count the encode but don't claim freed space because both files remain on disk.
        var stat = await db.TranscodeStats.AsNoTracking().SingleAsync(ct);
        Assert.Equal((TranscodeJobStatus.Succeeded, 1, 0L, 0L, 0L), (stat.Status, stat.Count, stat.SourceBytes, stat.OutputBytes, stat.MaxSavedBytes));

        // Running again appends (2) without clobbering the first copy.
        var scan2 = await scanner.ScanAsync(new TranscodeScope(MovieId: movieId), queue: true, options: options, ct: ct);
        Assert.Equal(1, scan2.Queued);
        var job2 = await db.TranscodeJobs.OrderByDescending(j => j.Id).FirstAsync(j => j.MovieFileId == fileId, ct);
        await RunJobAsync(scope.ServiceProvider, job2.Id, outBytes: "350", ct: ct);

        var done2 = await db.TranscodeJobs.AsNoTracking().FirstAsync(j => j.Id == job2.Id, ct);
        Assert.Equal(TranscodeJobStatus.Succeeded, done2.Status);
        var copy2 = Path.Combine(_movieFolder, "KeepBoth (2022) [WEBDL-1080p] - HEVC (2).mkv");
        Assert.True(File.Exists(copy1));
        Assert.Equal(400, new FileInfo(copy1).Length);
        Assert.True(File.Exists(copy2));
        Assert.Equal(350, new FileInfo(copy2).Length);
    }

    [Fact]
    public async Task Runner_marks_skipped_when_savings_below_threshold_and_handles_requeue()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Shell script fake tools require Linux");
        var ct = TestContext.Current.CancellationToken;
        await ConfigureFakeToolsAsync(ct);
        var (movieId, fileId, _) = await SeedMovieAsync("Small.2022.x264.mkv", 500, "AVC", ct);

        using var scope = _services.CreateScope();
        var scanner = scope.ServiceProvider.GetRequiredService<TranscodeScanner>();
        await scanner.ScanAsync(new TranscodeScope(MovieId: movieId), queue: true, ct: ct);

        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var job = await db.TranscodeJobs.FirstAsync(j => j.MovieFileId == fileId, ct);

        // Output is 490 bytes (only 2% saved, rule wants 10%) -> Skipped
        await RunJobAsync(scope.ServiceProvider, job.Id, outBytes: "490", ct: ct);

        var skippedJob = await db.TranscodeJobs.AsNoTracking().FirstAsync(j => j.Id == job.Id, ct);
        Assert.Equal(TranscodeJobStatus.Skipped, skippedJob.Status);
        Assert.Contains("Not worth it", skippedJob.Message);

        // Requeue path via TranscodeJobControl.Stop(requeue: true)
        var job2 = new TranscodeJob
        {
            MovieId = movieId, MovieFileId = fileId, Title = "Test Movie", Status = TranscodeJobStatus.Queued,
            Trigger = TranscodeTrigger.Manual, RuleName = "AVC to HEVC", SourceSize = 500, SourcePath = _movieFolder,
        };
        db.TranscodeJobs.Add(job2);
        await db.SaveChangesAsync(ct);

        await RunJobAsync(scope.ServiceProvider, job2.Id, stopRequeue: true, ct: ct);

        var requeued = await db.TranscodeJobs.AsNoTracking().FirstAsync(j => j.Id == job2.Id, ct);
        Assert.Equal(TranscodeJobStatus.Queued, requeued.Status);
    }

    [Fact]
    public async Task Runner_records_failure_and_cancellation_and_scans_episodes()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Shell script fake tools require Linux");
        var ct = TestContext.Current.CancellationToken;
        await ConfigureFakeToolsAsync(ct);

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var profile = new QualityProfile { Name = "HD-1080p" };
        var series = new Series { TmdbId = 42, Title = "Show", Year = 2020, Path = _movieFolder, QualityProfile = profile };
        db.Series.Add(series);
        await db.SaveChangesAsync(ct);

        var epPath = Path.Combine(_movieFolder, "Show.S01E01.x264.mkv");
        await File.WriteAllBytesAsync(epPath, new byte[1500], ct);
        var ef = new EpisodeFile
        {
            SeriesId = series.Id,
            SeasonNumber = 1,
            RelativePath = "Show.S01E01.x264.mkv",
            Size = 1500,
            DateAdded = DateTimeOffset.UtcNow.AddDays(-5),
            MediaInfo = """{"vc":"AVC","w":1920,"h":1080,"d":60}""",
        };
        db.EpisodeFiles.Add(ef);
        await db.SaveChangesAsync(ct);

        var scanner = scope.ServiceProvider.GetRequiredService<TranscodeScanner>();
        var scan = await scanner.ScanAsync(new TranscodeScope(SeriesId: series.Id), queue: true, ct: ct);
        Assert.Equal(1, scan.Queued);

        var job = await db.TranscodeJobs.FirstAsync(j => j.EpisodeFileId == ef.Id, ct);
        await RunJobAsync(scope.ServiceProvider, job.Id, fail: true, ct: ct);

        var failed = await db.TranscodeJobs.AsNoTracking().FirstAsync(j => j.Id == job.Id, ct);
        Assert.Equal(TranscodeJobStatus.Failed, failed.Status);
        Assert.Contains("simulated failure", failed.Message);

        // Cancel (requeue: false)
        var job2 = new TranscodeJob
        {
            SeriesId = series.Id, EpisodeFileId = ef.Id, Title = "Show S01E01", Status = TranscodeJobStatus.Queued,
            Trigger = TranscodeTrigger.Manual, RuleName = "AVC to HEVC", SourceSize = 1500, SourcePath = epPath,
        };
        db.TranscodeJobs.Add(job2);
        await db.SaveChangesAsync(ct);
        await RunJobAsync(scope.ServiceProvider, job2.Id, stopRequeue: false, ct: ct);

        var cancelled = await db.TranscodeJobs.AsNoTracking().FirstAsync(j => j.Id == job2.Id, ct);
        Assert.Equal(TranscodeJobStatus.Cancelled, cancelled.Status);
    }

    [Fact]
    public async Task Worker_executes_queued_job_and_supports_pause_resume_and_cancel()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Shell script fake tools require Linux");
        var ct = TestContext.Current.CancellationToken;
        await ConfigureFakeToolsAsync(ct);
        var (movieId, fileId, _) = await SeedMovieAsync("Worker.2022.x264.mkv", 2000, "AVC", ct);

        using (var scope = _services.CreateScope())
        {
            var scanner = scope.ServiceProvider.GetRequiredService<TranscodeScanner>();
            await scanner.ScanAsync(new TranscodeScope(MovieId: movieId), queue: true, ct: ct);
        }

        Environment.SetEnvironmentVariable("KRAKARR_OUT_BYTES", "150");
        try
        {
            var worker = _services.GetRequiredService<TranscodeWorker>();
            await worker.StartAsync(ct);
            worker.Wake();

            var deadline = DateTime.UtcNow.AddSeconds(10);
            TranscodeJobStatus status = TranscodeJobStatus.Queued;
            while (DateTime.UtcNow < deadline)
            {
                using var checkScope = _services.CreateScope();
                var db = checkScope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
                status = (await db.TranscodeJobs.AsNoTracking().FirstAsync(j => j.MovieFileId == fileId, ct)).Status;
                if (status == TranscodeJobStatus.Succeeded) break;
                await Task.Delay(50, ct);
            }

            worker.Pause();
            Assert.True(worker.State.Paused);
            worker.Resume();
            Assert.False(worker.State.Paused);
            Assert.False(worker.Cancel(999999));

            await worker.StopAsync(ct);
            Assert.Equal(TranscodeJobStatus.Succeeded, status);
        }
        finally
        {
            Environment.SetEnvironmentVariable("KRAKARR_OUT_BYTES", null);
        }
    }
}
