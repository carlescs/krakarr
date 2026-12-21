using Krakarr.Media.Files;

namespace Krakarr.Transcoding.Tests;

public sealed class DecisionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    private static TranscodeCandidate File(string codec = "AVC", int width = 1920, int height = 1080, string? range = null, int bitDepth = 8,
        long sizeMb = 4000, int durationSeconds = 6000, int ageDays = 30, int libraryId = 1, int profileId = 1, string folder = "/data/movies/Dune (2021)")
        => new($"{folder}/Dune.mkv", folder, sizeMb * 1024 * 1024,
            new MediaInfoSummary { VideoCodec = codec, Width = width, Height = height, DynamicRange = range, BitDepth = bitDepth, DurationSeconds = durationSeconds },
            libraryId, profileId, Now.AddDays(-ageDays));

    private static TranscodeRule Rule(TranscodeConditions? conditions = null, TranscodeAction? action = null, string name = "rule") =>
        new() { Name = name, Conditions = conditions ?? new(), Action = action ?? new() };

    [Fact]
    public void The_first_enabled_matching_rule_wins()
    {
        TranscodeRule[] rules =
        [
            Rule(new() { Codecs = ["MPEG-2"] }, name: "mpeg2"),
            Rule(new() { Codecs = ["AVC"] }, name: "disabled") with { Enabled = false },
            Rule(new() { Codecs = ["AVC"] }, name: "avc"),
            Rule(name: "catch-all"),
        ];
        Assert.Equal("avc", TranscodeDecisionEngine.Match(File(), rules, Now).Rule?.Name);
    }

    [Fact]
    public void Files_already_in_the_target_codec_are_left_alone()
    {
        var match = TranscodeDecisionEngine.Match(File(codec: "HEVC"), [Rule()], Now);
        Assert.False(match.Matched);
        Assert.Contains("already HEVC", match.Reason);
        Assert.True(TranscodeDecisionEngine.Match(File(codec: "HEVC"), [Rule(action: new() { Codec = TargetCodec.Av1 })], Now).Matched);
    }

    [Fact]
    public void Forcing_ignores_the_conditions_but_not_the_target_codec()
    {
        TranscodeRule[] rules =
        [
            Rule(new() { MinBitrateMbps = 50, MinAgeDays = 14 }, name: "hevc"),
            Rule(new() { Codecs = ["MPEG-2"] }, new() { Codec = TargetCodec.Av1 }, name: "av1"),
        ];
        var file = File(ageDays: 1);

        var manual = TranscodeDecisionEngine.Match(file, rules, Now, manual: true);
        Assert.False(manual.Matched);
        Assert.Equal("hevc", manual.Fallback?.Name); // what forcing it would use
        Assert.Equal("hevc", TranscodeDecisionEngine.Match(file, rules, Now, force: true).Rule?.Name);
        // A rule that matches outright still wins; HEVC files go to the first rule that encodes to something else.
        Assert.Equal("av1", TranscodeDecisionEngine.Match(File(codec: "MPEG-2"), rules, Now, force: true).Rule?.Name);
        Assert.Equal("av1", TranscodeDecisionEngine.Match(File(codec: "HEVC"), rules, Now, force: true).Rule?.Name);
        Assert.Contains("already has", TranscodeDecisionEngine.Match(File(codec: "HEVC"), [rules[0]], Now, force: true).Reason);
        Assert.Null(TranscodeDecisionEngine.Match(File(codec: "HEVC"), [rules[0]], Now, manual: true).Fallback);
        // Never past the title's own "never re-encode", nor past disabled rules.
        Assert.False(TranscodeDecisionEngine.Match(file with { Excluded = true }, rules, Now, force: true).Matched);
        Assert.Null(TranscodeDecisionEngine.Match(file with { Excluded = true }, rules, Now, manual: true).Fallback);
        Assert.False(TranscodeDecisionEngine.Match(file, [rules[0] with { Enabled = false }], Now, force: true).Matched);
    }

    [Fact]
    public void Custom_runs_ignore_the_rules_and_the_target_codec()
    {
        var custom = CustomTranscode.Rule(new() { Codec = TargetCodec.Hevc, Quality = 30 });
        // Dolby Vision, already HEVC, fresh: none of it matters for a run with its own options.
        var file = File(codec: "HEVC", range: DynamicRange.DolbyVision, ageDays: 0);
        Assert.Same(custom, TranscodeDecisionEngine.MatchCustom(file, custom).Rule);
        Assert.False(TranscodeDecisionEngine.MatchCustom(file with { Excluded = true }, custom).Matched);
        Assert.Equal("Already queued", TranscodeDecisionEngine.MatchCustom(file with { Active = true }, custom).Reason);
        Assert.False(TranscodeDecisionEngine.MatchCustom(file with { Info = null }, custom).Matched);
    }

    [Fact]
    public void Custom_options_are_validated_and_round_trip()
    {
        Assert.Null(CustomTranscode.Validate(new()));
        Assert.Null(CustomTranscode.Validate(new() { KeepOriginal = true }));
        Assert.Contains("custom re-encodes", Rule(action: new() { KeepOriginal = true }).Validate());
        Assert.Equal("quality must be between 0 and 51", CustomTranscode.Validate(new() { Quality = 60 }));
        Assert.Equal("libx265 doesn't encode AV1", CustomTranscode.Validate(new() { Codec = TargetCodec.Av1, Encoder = "libx265" }));

        var options = new TranscodeAction { Codec = TargetCodec.Av1, BitrateKbps = 2500, Speed = EncodeSpeed.Slow, ForceMkv = true, KeepOriginal = true };
        var json = CustomTranscode.Serialize(options);
        Assert.Contains("\"codec\":\"Av1\"", json);
        Assert.Contains("\"keepOriginal\":true", json);
        Assert.Equal(options, CustomTranscode.Parse(json));
        Assert.Null(CustomTranscode.Parse("{not json"));
        Assert.Null(CustomTranscode.Parse(null));
    }

    [Theory]
    [InlineData(1280, 720, 1080, null, "below 1080p")]
    [InlineData(3840, 2160, null, 1080, "above 1080p")]
    public void Resolution_limits(int width, int height, int? min, int? max, string reason)
    {
        var match = TranscodeDecisionEngine.Match(File(width: width, height: height), [Rule(new() { MinResolution = min, MaxResolution = max })], Now);
        Assert.Contains(reason, match.Reason);
    }

    [Fact]
    public void Low_bitrate_and_small_files_are_skipped()
    {
        // 4000 MB over 6000 s ≈ 5.6 Mbit/s.
        Assert.True(TranscodeDecisionEngine.Match(File(), [Rule(new() { MinBitrateMbps = 5 })], Now).Matched);
        Assert.Contains("Mbit/s", TranscodeDecisionEngine.Match(File(), [Rule(new() { MinBitrateMbps = 6 })], Now).Reason);
        Assert.Contains("smaller than", TranscodeDecisionEngine.Match(File(sizeMb: 100), [Rule(new() { MinSizeMb = 500 })], Now).Reason);
    }

    [Fact]
    public void Dolby_vision_is_skipped_by_default_and_hdr10_is_not()
    {
        Assert.False(TranscodeDecisionEngine.Match(File(range: DynamicRange.DolbyVisionHdr10), [Rule()], Now).Matched);
        Assert.True(TranscodeDecisionEngine.Match(File(range: DynamicRange.Hdr10, bitDepth: 10), [Rule()], Now).Matched);
        Assert.False(TranscodeDecisionEngine.Match(File(range: DynamicRange.Hdr10), [Rule(new() { DynamicRanges = [RangeClass.Sdr] })], Now).Matched);
    }

    [Fact]
    public void Library_profile_root_folder_and_bit_depth()
    {
        Assert.False(TranscodeDecisionEngine.Match(File(libraryId: 2), [Rule(new() { LibraryIds = [1] })], Now).Matched);
        Assert.False(TranscodeDecisionEngine.Match(File(profileId: 3), [Rule(new() { QualityProfileIds = [1, 2] })], Now).Matched);
        Assert.True(TranscodeDecisionEngine.Match(File(), [Rule(new() { RootFolders = ["/data/movies"] })], Now).Matched);
        Assert.False(TranscodeDecisionEngine.Match(File(), [Rule(new() { RootFolders = ["/data/anime"] })], Now).Matched);
        Assert.False(TranscodeDecisionEngine.Match(File(), [Rule(new() { BitDepth = 10 })], Now).Matched);
    }

    [Fact]
    public void Fresh_files_wait_unless_queued_by_hand()
    {
        var rules = new[] { Rule(new() { MinAgeDays = 14 }) };
        Assert.False(TranscodeDecisionEngine.Match(File(ageDays: 3), rules, Now).Matched);
        Assert.True(TranscodeDecisionEngine.Match(File(ageDays: 3), rules, Now, manual: true).Matched);
    }

    [Fact]
    public void Excluded_queued_and_not_worth_it_files()
    {
        var file = File();
        Assert.Contains("never", TranscodeDecisionEngine.Match(file with { Excluded = true }, [Rule()], Now, manual: true).Reason);
        Assert.False(TranscodeDecisionEngine.Match(file with { Active = true }, [Rule()], Now).Matched);
        Assert.False(TranscodeDecisionEngine.Match(file with { SkippedAtSize = file.Size }, [Rule()], Now).Matched);
        // A different size means a new file (an upgrade): look again.
        Assert.True(TranscodeDecisionEngine.Match(file with { SkippedAtSize = file.Size + 1 }, [Rule()], Now).Matched);
        Assert.True(TranscodeDecisionEngine.Match(file with { SkippedAtSize = file.Size }, [Rule()], Now, manual: true).Matched);
    }

    [Fact]
    public void Unknown_media_info_never_matches()
    {
        Assert.Contains("unknown", TranscodeDecisionEngine.Match(File() with { Info = null }, [Rule()], Now).Reason);
    }

    [Fact]
    public void Rule_validation()
    {
        Assert.Null(new TranscodeRuleSet { Rules = [.. TranscodeRuleSet.Presets] }.Validate());
        Assert.NotNull(Rule(action: new() { Quality = 60 }).Validate());
        Assert.NotNull(Rule(action: new() { Encoder = "libsvtav1", Codec = TargetCodec.Hevc }).Validate());
        Assert.NotNull(Rule(action: new() { Encoder = "made_up" }).Validate());
        Assert.NotNull(Rule(new() { DynamicRanges = ["HDR11"] }).Validate());
        Assert.NotNull(new TranscodeRuleSet { Rules = [Rule(name: "a"), Rule(name: "A ")] }.Validate());
    }
}

public sealed class EncoderSelectorTests
{
    private static EncoderCapability Cap(string name, bool works = true, bool tenBit = true)
    {
        var d = EncoderCatalog.Find(name)!;
        return new(name, d.Codec, d.Backend, d.Hardware, true, works, works && tenBit, works && tenBit && d.HdrCapable, works ? null : "failed");
    }

    private static TranscodeCapabilities Caps(params EncoderCapability[] encoders) =>
        new(DateTimeOffset.UnixEpoch, "/usr/bin/ffmpeg", "/usr/bin/ffprobe", "ffmpeg 7", [], encoders, null);

    private static TranscodeCandidate File(string codec = "AVC", string? range = null, int bitDepth = 8) =>
        new("/m/a.mkv", "/m", 1, new MediaInfoSummary { VideoCodec = codec, Width = 1920, Height = 1080, DynamicRange = range, BitDepth = bitDepth }, 1, 1, DateTimeOffset.UnixEpoch);

    [Fact]
    public void Auto_tries_hardware_decode_then_software_decode_then_a_software_encoder()
    {
        var choice = EncoderSelector.Choose(new TranscodeAction(), Caps(Cap("hevc_vaapi"), Cap("libx265")), File());
        Assert.Equal(["hevc_vaapi:True", "hevc_vaapi:False", "libx265:False"], choice.Attempts.Select(a => $"{a.Encoder.Name}:{a.HardwareDecode}"));
        Assert.All(choice.Attempts, a => Assert.True(a.TenBit));
    }

    [Fact]
    public void Codecs_gpus_dont_decode_are_decoded_in_software()
    {
        var choice = EncoderSelector.Choose(new TranscodeAction(), Caps(Cap("hevc_qsv")), File(codec: "MPEG-4"));
        Assert.Equal(["hevc_qsv:False"], choice.Attempts.Select(a => $"{a.Encoder.Name}:{a.HardwareDecode}"));
    }

    [Fact]
    public void Preferences_and_a_named_encoder()
    {
        var caps = Caps(Cap("hevc_nvenc"), Cap("libx265"));
        Assert.Equal("libx265", EncoderSelector.Choose(new TranscodeAction { Preference = EncoderPreference.SoftwareOnly }, caps, File()).Attempts.Single().Encoder.Name);
        Assert.DoesNotContain(EncoderSelector.Choose(new TranscodeAction { Preference = EncoderPreference.HardwareOnly }, caps, File()).Attempts, a => !a.Encoder.Hardware);
        Assert.Equal(["hevc_nvenc", "hevc_nvenc"], EncoderSelector.Choose(new TranscodeAction { Encoder = "hevc_nvenc" }, caps, File()).Attempts.Select(a => a.Encoder.Name));
        Assert.False(EncoderSelector.Choose(new TranscodeAction { Encoder = "hevc_qsv" }, caps, File()).Possible);
    }

    [Fact]
    public void Hdr_only_goes_to_encoders_that_keep_it()
    {
        var caps = Caps(Cap("hevc_nvenc"), Cap("libx265"));
        var choice = EncoderSelector.Choose(new TranscodeAction(), caps, File(range: DynamicRange.Hdr10, bitDepth: 10));
        Assert.Equal("libx265", choice.Attempts.Single().Encoder.Name);
        Assert.Contains("HDR", EncoderSelector.Choose(new TranscodeAction(), Caps(Cap("hevc_nvenc")), File(range: DynamicRange.Hdr10, bitDepth: 10)).Reason);
    }

    [Fact]
    public void Ten_bit_sources_need_a_ten_bit_encoder_but_eight_bit_ones_can_stay_eight_bit()
    {
        var caps = Caps(Cap("hevc_v4l2m2m", tenBit: false));
        Assert.False(EncoderSelector.Choose(new TranscodeAction(), caps, File(bitDepth: 10)).Possible);
        var choice = EncoderSelector.Choose(new TranscodeAction { TenBit = true }, caps, File());
        Assert.False(choice.Attempts.Single().TenBit);
    }

    [Fact]
    public void Nothing_working_explains_why()
    {
        Assert.Equal("No working AV1 encoder", EncoderSelector.Choose(new TranscodeAction { Codec = TargetCodec.Av1 }, Caps(Cap("libx265"), Cap("libsvtav1", works: false)), File()).Reason);
    }

    [Fact]
    public void Parses_the_encoder_list()
    {
        const string output = """
            Encoders:
             V..... = Video
             A..... = Audio
             ------
             V....D libx264              libx264 H.264 / AVC / MPEG-4 AVC / MPEG-4 part 10 (codec h264)
             V....D libx265              libx265 H.265 / HEVC (codec hevc)
             V..... hevc_qsv             HEVC (Intel Quick Sync Video acceleration) (codec hevc)
             A....D aac                  AAC (Advanced Audio Coding)
            """;
        Assert.Equal(["hevc_qsv", "libx264", "libx265"], EncoderCatalog.ParseEncoderList(output).Order());
    }
}
