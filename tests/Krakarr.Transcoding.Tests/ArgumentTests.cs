namespace Krakarr.Transcoding.Tests;

public sealed class ArgumentTests
{
    private static List<string> Build(string encoder, bool hwDecode = false, bool tenBit = true, TranscodeAction? action = null,
        string? transfer = null, HdrMetadata? hdr = null, OutputContainer container = OutputContainer.Matroska, int threads = 0) =>
        FfmpegArguments.Build(new EncodeRequest("/in/a.mkv", "/out/b.mkv", EncoderCatalog.Find(encoder)!, action ?? new TranscodeAction { Codec = EncoderCatalog.Find(encoder)!.Codec },
            hwDecode, tenBit, "/dev/dri/renderD128", threads, transfer, hdr, 1080, container));

    private static string Joined(List<string> args) => string.Join(' ', args);

    /// <summary>The value after <paramref name="option"/>.</summary>
    private static string? Value(List<string> args, string option)
    {
        var i = args.IndexOf(option);
        return i >= 0 && i + 1 < args.Count ? args[i + 1] : null;
    }

    [Fact]
    public void Software_hevc_copies_every_other_stream()
    {
        var args = Build("libx265", threads: 4);
        var line = Joined(args);
        Assert.Contains("-i /in/a.mkv -map 0:v:0 -map 0:a? -map 0:s? -map 0:t? -c copy", line);
        Assert.Equal("libx265", Value(args, "-c:v:0"));
        Assert.Equal("24", Value(args, "-crf"));
        Assert.Equal("medium", Value(args, "-preset"));
        Assert.Equal("yuv420p10le", Value(args, "-pix_fmt:v:0"));
        Assert.Equal("log-level=error:pools=4", Value(args, "-x265-params"));
        Assert.Equal("4", Value(args, "-threads"));
        Assert.Equal("-progress", args[5]);
        Assert.Equal("matroska", Value(args, "-f"));
        Assert.Equal("/out/b.mkv", args[^1]);
    }

    [Fact]
    public void Vaapi_decodes_on_the_gpu_or_uploads()
    {
        var hw = Build("hevc_vaapi", hwDecode: true);
        Assert.Contains("-hwaccel vaapi -hwaccel_device /dev/dri/renderD128 -hwaccel_output_format vaapi -i", Joined(hw));
        Assert.Equal("scale_vaapi=format=p010", Value(hw, "-filter:v:0"));
        Assert.Equal("CQP", Value(hw, "-rc_mode"));
        Assert.Equal("26", Value(hw, "-qp"));

        var sw = Build("hevc_vaapi", hwDecode: false, tenBit: false);
        Assert.Contains("-init_hw_device vaapi=va:/dev/dri/renderD128 -filter_hw_device va", Joined(sw));
        Assert.Equal("format=nv12,hwupload", Value(sw, "-filter:v:0"));
    }

    [Fact]
    public void Qsv_and_nvenc()
    {
        var qsv = Build("hevc_qsv", hwDecode: true);
        Assert.Contains("-init_hw_device qsv=qs@va -hwaccel qsv", Joined(qsv));
        Assert.Equal("vpp_qsv=format=p010", Value(qsv, "-filter:v:0"));
        Assert.Equal("26", Value(qsv, "-global_quality"));

        var nvenc = Build("hevc_nvenc", hwDecode: true, action: new TranscodeAction { Speed = EncodeSpeed.Slow });
        Assert.Contains("-hwaccel cuda -hwaccel_output_format cuda", Joined(nvenc));
        Assert.Equal("scale_cuda=format=p010le", Value(nvenc, "-filter:v:0"));
        Assert.Equal("26", Value(nvenc, "-cq"));
        Assert.Equal("p7", Value(nvenc, "-preset"));

        var nvencSw = Build("hevc_nvenc", hwDecode: false);
        Assert.DoesNotContain("-hwaccel", nvencSw);
        Assert.Equal("p010le", Value(nvencSw, "-pix_fmt:v:0"));
    }

    [Fact]
    public void Socs_take_a_bitrate_or_a_qp()
    {
        var v4l2 = Build("hevc_v4l2m2m", tenBit: false);
        Assert.Equal("4000k", Value(v4l2, "-b:v:0"));
        Assert.Equal("yuv420p", Value(v4l2, "-pix_fmt:v:0"));
        var rkmpp = Build("hevc_rkmpp", tenBit: false);
        Assert.Equal("26", Value(rkmpp, "-qp_init"));
        Assert.Equal("nv12", Value(rkmpp, "-pix_fmt:v:0"));
    }

    [Fact]
    public void Av1_uses_its_own_scales()
    {
        var svt = Build("libsvtav1", action: new TranscodeAction { Codec = TargetCodec.Av1, Quality = 24, Speed = EncodeSpeed.Slow });
        Assert.Equal("30", Value(svt, "-crf"));
        Assert.Equal("5", Value(svt, "-preset"));
        Assert.DoesNotContain("-svtav1-params", svt);
        Assert.Equal(120, FfmpegArguments.Quality(EncoderCatalog.Find("av1_vaapi")!, 24));
        Assert.Equal(30, FfmpegArguments.Quality(EncoderCatalog.Find("av1_nvenc")!, 24));
    }

    [Fact]
    public void A_bitrate_replaces_constant_quality()
    {
        var args = Build("libx265", action: new TranscodeAction { BitrateKbps = 3500 });
        Assert.Equal("3500k", Value(args, "-b:v:0"));
        Assert.DoesNotContain("-crf", args);
    }

    [Fact]
    public void Hdr_is_signalled_and_its_metadata_passed_to_software_encoders()
    {
        var hdr = new HdrMetadata(0.68, 0.32, 0.265, 0.69, 0.15, 0.06, 0.3127, 0.329, 1000, 0.0001, 1000, 400);
        var x265 = Build("libx265", transfer: "smpte2084", hdr: hdr);
        Assert.Contains("-color_primaries:v:0 bt2020 -color_trc:v:0 smpte2084 -colorspace:v:0 bt2020nc", Joined(x265));
        Assert.Equal("log-level=error:hdr10-opt=1:repeat-headers=1:hdr10=1:master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,1):max-cll=1000,400",
            Value(x265, "-x265-params"));

        var svt = Build("libsvtav1", transfer: "smpte2084", hdr: hdr, threads: 2);
        Assert.Equal("lp=2:mastering-display=G(0.265,0.69)B(0.15,0.06)R(0.68,0.32)WP(0.3127,0.329)L(1000,0.0001):content-light=1000,400", Value(svt, "-svtav1-params"));
    }

    [Fact]
    public void Mp4_keeps_its_container_without_attachments()
    {
        var args = Build("libx265", container: OutputContainer.Mp4);
        Assert.DoesNotContain("0:t?", args);
        Assert.Equal("hvc1", Value(args, "-tag:v:0"));
        Assert.Equal("+faststart", Value(args, "-movflags"));
    }

    [Fact]
    public void Test_encodes_use_a_generated_clip_and_no_output()
    {
        var args = FfmpegArguments.Build(new EncodeRequest("", "", EncoderCatalog.Find("hevc_vaapi")!, new TranscodeAction(), true, false, "/dev/dri/renderD129", TestSource: true));
        var line = Joined(args);
        Assert.Contains("-init_hw_device vaapi=va:/dev/dri/renderD129 -filter_hw_device va -f lavfi -i testsrc2", line);
        Assert.EndsWith("-frames:v 10 -f null -", line);
        Assert.DoesNotContain("-progress", args);
    }

    [Theory]
    [InlineData(2160, 24, TargetCodec.Hevc, 12000)]
    [InlineData(1080, 18, TargetCodec.Hevc, 8000)]
    [InlineData(720, 30, TargetCodec.Hevc, 1100)]
    [InlineData(1080, 24, TargetCodec.Av1, 3200)]
    public void Bitrate_estimates(int resolution, int crf, TargetCodec codec, int expected) =>
        Assert.Equal(expected, FfmpegArguments.EstimateBitrateKbps(resolution, crf, codec));
}

public sealed class HelperTests
{
    [Fact]
    public void Reads_progress_lines()
    {
        Assert.Equal(12.5, FfmpegProgress.EncodedSeconds("out_time_us=12500000"));
        Assert.Equal(50, FfmpegProgress.Percent("out_time_ms=30000000", 60));
        Assert.Null(FfmpegProgress.Percent("speed=1.2x", 60));
        Assert.Null(FfmpegProgress.Percent("out_time_us=N/A", 60));
        Assert.Null(FfmpegProgress.Percent("out_time_us=100", null));
    }

    [Fact]
    public void Reads_hdr_metadata_from_ffprobe()
    {
        const string json = """
            {"frames":[{"side_data_list":[
              {"side_data_type":"Mastering display metadata","red_x":"34000/50000","red_y":"16000/50000","green_x":"13250/50000","green_y":"34500/50000",
               "blue_x":"7500/50000","blue_y":"3000/50000","white_point_x":"15635/50000","white_point_y":"16450/50000","min_luminance":"50/10000","max_luminance":"10000000/10000"},
              {"side_data_type":"Content light level metadata","max_content":1000,"max_average":400}]}]}
            """;
        var hdr = HdrMetadata.ParseFfprobe(json)!;
        Assert.Equal("G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,50)", hdr.X265MasterDisplay);
        Assert.Equal("1000,400", hdr.ContentLight);
        Assert.Null(HdrMetadata.ParseFfprobe("""{"frames":[{}]}"""));
        Assert.Null(HdrMetadata.ParseFfprobe("not json"));
    }

    private static ProbedFile Probe(double? duration, params string[] streams) =>
        new(duration, streams.Select(s => s.Split(':')).Select(p => new ProbedStream(p[0], p[1])).ToList());

    [Fact]
    public void Verifies_the_result()
    {
        var source = Probe(3600, "video:h264", "audio:ac3", "audio:aac", "subtitle:subrip", "attachment:ttf");
        Assert.Null(TranscodeVerification.Problem(source, Probe(3600.4, "video:hevc", "audio:ac3", "audio:aac", "subtitle:subrip", "attachment:ttf"), TargetCodec.Hevc, 10, true));
        Assert.Contains("not HEVC", TranscodeVerification.Problem(source, Probe(3600, "video:h264", "audio:ac3", "audio:aac", "subtitle:subrip"), TargetCodec.Hevc, 10, false));
        Assert.Contains("1 audio", TranscodeVerification.Problem(source, Probe(3600, "video:hevc", "audio:ac3", "subtitle:subrip"), TargetCodec.Hevc, 10, false));
        Assert.Contains("long", TranscodeVerification.Problem(source, Probe(1800, "video:hevc", "audio:ac3", "audio:aac", "subtitle:subrip"), TargetCodec.Hevc, 10, false));
        Assert.Contains("no readable", TranscodeVerification.Problem(source, null, TargetCodec.Hevc, 0, false));
        Assert.Equal(25, TranscodeVerification.SavedPercent(400, 300));
    }

    [Theory]
    [InlineData("Dune (2021) [Bluray-1080p] x264-GRP.mkv", TargetCodec.Hevc, false, "Dune (2021) [Bluray-1080p] x265-GRP.mkv")]
    [InlineData("Show.S01E01.1080p.WEB.H.264-GRP.mp4", TargetCodec.Hevc, false, "Show.S01E01.1080p.WEB.H.265-GRP.mp4")]
    [InlineData("Show.S01E01.1080p.WEB.h264-GRP.mp4", TargetCodec.Hevc, true, "Show.S01E01.1080p.WEB.h265-GRP.mkv")]
    [InlineData("Movie [AVC DTS].avi", TargetCodec.Hevc, false, "Movie [HEVC DTS].mkv")]
    [InlineData("Movie.XviD.avi", TargetCodec.Av1, false, "Movie.AV1.mkv")]
    [InlineData("Movie.x265.mkv", TargetCodec.Av1, false, "Movie.av1.mkv")]
    [InlineData("Avocado (2020).mkv", TargetCodec.Hevc, false, "Avocado (2020).mkv")]
    public void Renames_the_codec_tag(string name, TargetCodec target, bool forceMkv, string expected) =>
        Assert.Equal(expected, TranscodeNaming.FileName(name, target, TranscodeNaming.ContainerFor(name, forceMkv)));

    [Theory]
    [InlineData("Dune (2021) [WEBDL-1080p].mkv", "{Original Name} - {Codec}", TargetCodec.Hevc, null, false, 1, "Dune (2021) [WEBDL-1080p] - HEVC.mkv")]
    [InlineData("Dune (2021) [WEBDL-1080p].mkv", "{Original Name} - {Codec}", TargetCodec.Av1, null, false, 1, "Dune (2021) [WEBDL-1080p] - AV1.mkv")]
    [InlineData("Dune (2021) [WEBDL-1080p].mkv", "{Original Name} - {Codec}", TargetCodec.Hevc, null, false, 2, "Dune (2021) [WEBDL-1080p] - HEVC (2).mkv")]
    [InlineData("Dune (2021) [WEBDL-1080p].mkv", "{Original Name} [{Codec} {Encoder} Q{Quality} {BitDepth}bit {Speed}]", TargetCodec.Hevc, null, false, 1, "Dune (2021) [WEBDL-1080p] [HEVC libx265 Q24 10bit Balanced].mkv")]
    [InlineData("Dune (2021) [WEBDL-1080p].mkv", "{Original Name} [{Codec} {Bitrate}] ({Quality})", TargetCodec.Av1, 3500, false, 1, "Dune (2021) [WEBDL-1080p] [AV1 3500k].mkv")]
    [InlineData("Dune (2021) [WEBDL-1080p].mkv", "", TargetCodec.Hevc, null, false, 1, "Dune (2021) [WEBDL-1080p] - HEVC.mkv")]
    [InlineData("Dune (2021) [WEBDL-1080p].mkv", "[{Bitrate}]", TargetCodec.Hevc, null, false, 1, "Dune (2021) [WEBDL-1080p] - HEVC.mkv")]
    [InlineData("Show.S01E01.mp4", "{Original Name} - {Codec}", TargetCodec.Hevc, null, false, 1, "Show.S01E01 - HEVC.mp4")]
    [InlineData("Show.S01E01.mp4", "{Original Name} - {Codec}", TargetCodec.Av1, null, true, 1, "Show.S01E01 - AV1.mkv")]
    public void Formats_kept_copy_file_name(string name, string template, TargetCodec target, int? bitrateKbps, bool forceMkv, int copyNumber, string expected)
    {
        var action = new TranscodeAction { Codec = target, Quality = 24, BitrateKbps = bitrateKbps, Speed = EncodeSpeed.Balanced, ForceMkv = forceMkv };
        Assert.Equal(expected, TranscodeNaming.CopyFileName(name, template, action, "libx265", tenBit: true, TranscodeNaming.ContainerFor(name, forceMkv), copyNumber));
    }

    [Fact]
    public void Time_window()
    {
        var night = new TranscodeSettings { WindowStart = "01:00", WindowEnd = "07:00" };
        Assert.True(night.InWindow(new TimeOnly(3, 0)));
        Assert.False(night.InWindow(new TimeOnly(7, 0)));
        var overnight = new TranscodeSettings { WindowStart = "22:30", WindowEnd = "6:00" };
        Assert.True(overnight.InWindow(new TimeOnly(23, 0)));
        Assert.True(overnight.InWindow(new TimeOnly(2, 0)));
        Assert.False(overnight.InWindow(new TimeOnly(12, 0)));
        Assert.True(new TranscodeSettings().InWindow(new TimeOnly(12, 0)));
        Assert.NotNull(new TranscodeSettings { WindowStart = "1am", WindowEnd = "07:00" }.Validate());
        Assert.NotNull(new TranscodeSettings { WindowStart = "01:00" }.Validate());
        Assert.NotNull(new TranscodeSettings { CacheDirectory = "relative/dir" }.Validate());
        Assert.Null(new TranscodeSettings().Validate());
    }

    [Fact]
    public void Counts_hard_links()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Link counts are read on Linux only");
        var dir = Directory.CreateTempSubdirectory("krakarr-links").FullName;
        try
        {
            var a = Path.Combine(dir, "a");
            File.WriteAllText(a, "x");
            Assert.Equal(1, FileLinks.Count(a));
            Assert.True(Krakarr.Media.Files.FileTransfer.TryHardLink(a, Path.Combine(dir, "b")));
            Assert.Equal(2, FileLinks.Count(a));
            Assert.Null(FileLinks.Count(Path.Combine(dir, "missing")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
