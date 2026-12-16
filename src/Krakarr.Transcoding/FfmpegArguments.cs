using System.Globalization;
using Krakarr.Media.Files;

namespace Krakarr.Transcoding;

/// <summary>Output containers Krakarr writes.</summary>
public enum OutputContainer
{
    Matroska = 0,
    Mp4 = 1,
}

/// <summary>
/// One attempt at encoding a file (or, with <see cref="TestSource"/>, a generated clip that checks an encoder works).
/// </summary>
/// <param name="HardwareDecode">Decode on the encoder's device so frames stay there; false = decode in software and upload.</param>
/// <param name="TenBit">Encode 10-bit.</param>
/// <param name="Device">Render node for VA-API/QSV (e.g. /dev/dri/renderD128).</param>
/// <param name="Threads">Thread cap for software encoders; 0 = ffmpeg decides.</param>
/// <param name="Transfer">Transfer characteristics of an HDR source ("smpte2084", "arib-std-b67"); null for SDR.</param>
/// <param name="Hdr">Mastering metadata to pass to software encoders.</param>
/// <param name="Resolution">Resolution class of the source, for bitrate-only encoders.</param>
/// <param name="TestSource">Encode one second of test pattern to nowhere instead of <see cref="Input"/>/<see cref="Output"/>.</param>
public sealed record EncodeRequest(
    string Input,
    string Output,
    EncoderDefinition Encoder,
    TranscodeAction Action,
    bool HardwareDecode,
    bool TenBit,
    string? Device = null,
    int Threads = 0,
    string? Transfer = null,
    HdrMetadata? Hdr = null,
    int Resolution = 1080,
    OutputContainer Container = OutputContainer.Matroska,
    bool TestSource = false);

/// <summary>
/// Builds ffmpeg command lines for every backend: hardware decoding where it can, the right upload/format filters,
/// each encoder's own quality scale and presets, HDR colour signalling and metadata, and stream copying of everything
/// but the main video track. Pure: no I/O.
/// </summary>
public static class FfmpegArguments
{
    public const string DefaultDevice = "/dev/dri/renderD128";

    private const string PqTransfer = "smpte2084";
    private const string HlgTransfer = "arib-std-b67";

    /// <summary>The transfer characteristics to signal for a stored dynamic range, null for SDR or unknown.</summary>
    public static string? TransferFor(string? dynamicRange) => dynamicRange switch
    {
        DynamicRange.Hlg => HlgTransfer,
        DynamicRange.Hdr10 or DynamicRange.Hdr10Plus or DynamicRange.DolbyVisionHdr10 or DynamicRange.DolbyVisionHdr10Plus or DynamicRange.DolbyVision => PqTransfer,
        _ => null,
    };

    public static List<string> Build(EncodeRequest r)
    {
        var e = r.Encoder;
        var hwDecode = r.HardwareDecode && e.HardwareDecode && !r.TestSource;
        List<string> args = ["-hide_banner", "-nostdin", "-y", "-loglevel", "error"];
        if (!r.TestSource) args.AddRange(["-progress", "pipe:1", "-nostats"]);

        args.AddRange(DeviceOptions(e.Backend, hwDecode, string.IsNullOrWhiteSpace(r.Device) ? DefaultDevice : r.Device));
        args.AddRange(r.TestSource ? ["-f", "lavfi", "-i", "testsrc2=size=256x144:rate=25:duration=1"] : ["-i", r.Input]);
        args.AddRange(StreamOptions(r));

        // ---- Pixel format / upload ----------------------------------------------------------------------------
        if (Filter(e.Backend, hwDecode, r.TenBit) is { } filter) args.AddRange(["-filter:v:0", filter]);
        if (PixelFormat(e.Backend, hwDecode, r.TenBit) is { } pix) args.AddRange(["-pix_fmt:v:0", pix]);

        // ---- Encoder ------------------------------------------------------------------------------------------
        args.AddRange(["-c:v:0", e.Name]);
        args.AddRange(EncoderOptions(r));
        if (r.Transfer is { } transfer)
            args.AddRange(["-color_primaries:v:0", "bt2020", "-color_trc:v:0", transfer, "-colorspace:v:0", "bt2020nc"]);

        args.AddRange(OutputOptions(r));
        return args;
    }

    /// <summary>The hardware device, and hardware decoding when it is used.</summary>
    private static string[] DeviceOptions(HardwareBackend backend, bool hwDecode, string device) => backend switch
    {
        HardwareBackend.Vaapi when hwDecode => ["-hwaccel", "vaapi", "-hwaccel_device", device, "-hwaccel_output_format", "vaapi"],
        HardwareBackend.Vaapi => ["-init_hw_device", $"vaapi=va:{device}", "-filter_hw_device", "va"],
        HardwareBackend.Qsv when hwDecode =>
            ["-init_hw_device", $"vaapi=va:{device}", "-init_hw_device", "qsv=qs@va", "-hwaccel", "qsv", "-hwaccel_device", "qs", "-hwaccel_output_format", "qsv"],
        HardwareBackend.Qsv => ["-init_hw_device", $"vaapi=va:{device}", "-init_hw_device", "qsv=qs@va", "-filter_hw_device", "qs"],
        HardwareBackend.Nvenc when hwDecode => ["-hwaccel", "cuda", "-hwaccel_output_format", "cuda"],
        _ => [],
    };

    /// <summary>Streams: the main video track is encoded, the rest copied.</summary>
    private static List<string> StreamOptions(EncodeRequest r)
    {
        if (r.TestSource) return ["-map", "0:v:0"];
        List<string> args = ["-map", "0:v:0", "-map", "0:a?", "-map", "0:s?"];
        if (r.Container == OutputContainer.Matroska) args.AddRange(["-map", "0:t?"]);
        args.AddRange(["-c", "copy", "-map_metadata", "0", "-map_chapters", "0"]);
        return args;
    }

    /// <summary>The muxer and output file, or a null sink for a test encode.</summary>
    private static List<string> OutputOptions(EncodeRequest r)
    {
        if (r.TestSource) return ["-frames:v", "10", "-f", "null", "-"];
        var mp4 = r.Container == OutputContainer.Mp4;
        List<string> args = [];
        if (r.Encoder.Codec == TargetCodec.Hevc && mp4) args.AddRange(["-tag:v:0", "hvc1"]);
        args.AddRange(["-max_muxing_queue_size", "4096"]);
        args.AddRange(mp4 ? ["-movflags", "+faststart", "-f", "mp4"] : ["-f", "matroska"]);
        args.Add(r.Output);
        return args;
    }

    private static string? Filter(HardwareBackend backend, bool hwDecode, bool tenBit) => backend switch
    {
        HardwareBackend.Vaapi when hwDecode => tenBit ? "scale_vaapi=format=p010" : "scale_vaapi=format=nv12",
        HardwareBackend.Vaapi => tenBit ? "format=p010,hwupload" : "format=nv12,hwupload",
        HardwareBackend.Qsv when hwDecode => tenBit ? "vpp_qsv=format=p010" : "vpp_qsv=format=nv12",
        HardwareBackend.Qsv => tenBit ? "format=p010,hwupload=extra_hw_frames=64" : "format=nv12,hwupload=extra_hw_frames=64",
        HardwareBackend.Nvenc when hwDecode => tenBit ? "scale_cuda=format=p010le" : "scale_cuda=format=nv12",
        _ => null,
    };

    private static string? PixelFormat(HardwareBackend backend, bool hwDecode, bool tenBit) => backend switch
    {
        HardwareBackend.Software => tenBit ? "yuv420p10le" : "yuv420p",
        HardwareBackend.Nvenc when !hwDecode => tenBit ? "p010le" : "yuv420p",
        HardwareBackend.Rkmpp => "nv12",
        HardwareBackend.V4l2m2m => "yuv420p",
        _ => null,
    };

    private static IEnumerable<string> EncoderOptions(EncodeRequest r)
    {
        var e = r.Encoder;
        var kbps = r.Action.BitrateKbps ?? (e.BitrateOnly ? EstimateBitrateKbps(r.Resolution, r.Action.Quality, e.Codec) : null);
        var rate = new RateControl(Num(Quality(e, r.Action.Quality)), kbps is { } k ? Num(k) + "k" : null);

        return e.Name switch
        {
            "libx265" => X265Options(r, rate),
            "libsvtav1" => SvtAv1Options(r, rate),
            "libaom-av1" => AomOptions(r, rate),
            _ => HardwareOptions(e.Backend, r.Action.Speed, rate),
        };
    }

    /// <summary>A quality (<see cref="Q"/>) or, when set, a bitrate (<see cref="Bitrate"/>, e.g. "4000k").</summary>
    private sealed record RateControl(string Q, string? Bitrate);

    private static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static List<string> X265Options(EncodeRequest r, RateControl rate)
    {
        List<string> o = rate.Bitrate is { } b ? ["-b:v:0", b] : ["-crf", rate.Q];
        o.AddRange(["-preset", r.Action.Speed switch { EncodeSpeed.Fast => "fast", EncodeSpeed.Slow => "slow", _ => "medium" }]);
        List<string> p = ["log-level=error"];
        if (r.Threads > 0) p.Add($"pools={Num(r.Threads)}");
        if (r.Transfer is not null) p.AddRange(X265HdrParams(r.Transfer, r.Hdr));
        o.AddRange(["-x265-params", string.Join(':', p)]);
        if (r.Threads > 0) o.AddRange(["-threads", Num(r.Threads)]);
        return o;
    }

    private static List<string> X265HdrParams(string transfer, HdrMetadata? hdr)
    {
        List<string> p = ["hdr10-opt=1", "repeat-headers=1"];
        if (transfer == PqTransfer) p.Add("hdr10=1");
        if (hdr is null) return p;
        p.Add($"master-display={hdr.X265MasterDisplay}");
        if (hdr.ContentLight is { } cll) p.Add($"max-cll={cll}");
        return p;
    }

    private static List<string> SvtAv1Options(EncodeRequest r, RateControl rate)
    {
        List<string> o = rate.Bitrate is { } b ? ["-b:v:0", b] : ["-crf", rate.Q];
        o.AddRange(["-preset", r.Action.Speed switch { EncodeSpeed.Fast => "10", EncodeSpeed.Slow => "5", _ => "8" }]);
        List<string> p = [];
        if (r.Threads > 0) p.Add($"lp={Num(r.Threads)}");
        if (r.Transfer is not null && r.Hdr is { } hdr)
        {
            p.Add($"mastering-display={hdr.SvtMasterDisplay}");
            if (hdr.ContentLight is { } cll) p.Add($"content-light={cll}");
        }

        if (p.Count > 0) o.AddRange(["-svtav1-params", string.Join(':', p)]);
        return o;
    }

    private static List<string> AomOptions(EncodeRequest r, RateControl rate)
    {
        List<string> o = rate.Bitrate is { } b ? ["-b:v:0", b] : ["-crf", rate.Q, "-b:v:0", "0"];
        o.AddRange(["-cpu-used", r.Action.Speed switch { EncodeSpeed.Fast => "6", EncodeSpeed.Slow => "3", _ => "4" }, "-row-mt", "1"]);
        if (r.Threads > 0) o.AddRange(["-threads", Num(r.Threads)]);
        return o;
    }

    private static string[] HardwareOptions(HardwareBackend backend, EncodeSpeed speed, RateControl rate) => backend switch
    {
        HardwareBackend.Vaapi => rate.Bitrate is { } b ? ["-rc_mode", "VBR", "-b:v:0", b] : ["-rc_mode", "CQP", "-qp", rate.Q],
        HardwareBackend.Qsv => [
            .. rate.Bitrate is { } b ? ["-b:v:0", b] : (string[])["-global_quality", rate.Q],
            "-preset", speed switch { EncodeSpeed.Fast => "faster", EncodeSpeed.Slow => "slower", _ => "medium" }],
        HardwareBackend.Nvenc => [
            .. rate.Bitrate is { } b ? ["-rc", "vbr", "-b:v:0", b] : (string[])["-rc", "vbr", "-cq", rate.Q, "-b:v:0", "0"],
            "-preset", speed switch { EncodeSpeed.Fast => "p3", EncodeSpeed.Slow => "p7", _ => "p5" }, "-tune", "hq"],
        HardwareBackend.Rkmpp => rate.Bitrate is { } b ? ["-rc_mode", "VBR", "-b:v:0", b] : ["-rc_mode", "CQP", "-qp_init", rate.Q],
        HardwareBackend.V4l2m2m => ["-b:v:0", rate.Bitrate!],
        _ => [],
    };

    /// <summary>
    /// A quality on the x265 CRF scale (0–51) on <paramref name="encoder"/>'s own scale: AV1 CRFs run to 63 and land
    /// about 6 higher for the same look; VA-API/QSV/NVENC/MPP QPs are a little higher than CRF; AV1 QPs on hardware are
    /// quantizer indexes (0–255).
    /// </summary>
    public static int Quality(EncoderDefinition encoder, int crf)
    {
        crf = Math.Clamp(crf, 0, 51);
        return (encoder.Codec, encoder.Backend) switch
        {
            (TargetCodec.Av1, HardwareBackend.Software) => Math.Clamp(crf + 6, 0, 63),
            (TargetCodec.Av1, HardwareBackend.Nvenc) => Math.Clamp(crf + 6, 1, 63),
            (TargetCodec.Av1, _) => Math.Clamp((crf + 6) * 4, 1, 255),
            (_, HardwareBackend.Software) => crf,
            _ => Math.Clamp(crf + 2, 1, 51),
        };
    }

    /// <summary>
    /// A bitrate (kbit/s) that roughly matches a CRF, for encoders that only take a bitrate: HEVC at CRF 24 for each
    /// resolution class, doubling every 6 steps of quality, and 20 % less for AV1.
    /// </summary>
    public static int EstimateBitrateKbps(int resolution, int crf, TargetCodec codec)
    {
        var baseline = resolution switch
        {
            >= 2160 => 12000,
            >= 1080 => 4000,
            >= 720 => 2200,
            _ => 1000,
        };
        var kbps = baseline * Math.Pow(2, (24 - Math.Clamp(crf, 0, 51)) / 6.0) * (codec == TargetCodec.Av1 ? 0.8 : 1);
        return (int)Math.Clamp(Math.Round(kbps / 100) * 100, 200, 100_000);
    }
}
