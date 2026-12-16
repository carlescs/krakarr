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
        var device = string.IsNullOrWhiteSpace(r.Device) ? DefaultDevice : r.Device;
        var hwDecode = r.HardwareDecode && e.HardwareDecode && !r.TestSource;
        List<string> args = ["-hide_banner", "-nostdin", "-y", "-loglevel", "error"];
        if (!r.TestSource) args.AddRange(["-progress", "pipe:1", "-nostats"]);

        // ---- Device and decoding -----------------------------------------------------------------------------
        switch (e.Backend)
        {
            case HardwareBackend.Vaapi when hwDecode:
                args.AddRange(["-hwaccel", "vaapi", "-hwaccel_device", device, "-hwaccel_output_format", "vaapi"]);
                break;
            case HardwareBackend.Vaapi:
                args.AddRange(["-init_hw_device", $"vaapi=va:{device}", "-filter_hw_device", "va"]);
                break;
            case HardwareBackend.Qsv when hwDecode:
                args.AddRange(["-init_hw_device", $"vaapi=va:{device}", "-init_hw_device", "qsv=qs@va", "-hwaccel", "qsv", "-hwaccel_device", "qs", "-hwaccel_output_format", "qsv"]);
                break;
            case HardwareBackend.Qsv:
                args.AddRange(["-init_hw_device", $"vaapi=va:{device}", "-init_hw_device", "qsv=qs@va", "-filter_hw_device", "qs"]);
                break;
            case HardwareBackend.Nvenc when hwDecode:
                args.AddRange(["-hwaccel", "cuda", "-hwaccel_output_format", "cuda"]);
                break;
        }

        if (r.TestSource) args.AddRange(["-f", "lavfi", "-i", "testsrc2=size=256x144:rate=25:duration=1"]);
        else args.AddRange(["-i", r.Input]);

        // ---- Streams: the main video track is encoded, the rest copied ----------------------------------------
        if (r.TestSource)
        {
            args.AddRange(["-map", "0:v:0"]);
        }
        else
        {
            args.AddRange(["-map", "0:v:0", "-map", "0:a?", "-map", "0:s?"]);
            if (r.Container == OutputContainer.Matroska) args.AddRange(["-map", "0:t?"]);
            args.AddRange(["-c", "copy", "-map_metadata", "0", "-map_chapters", "0"]);
        }

        // ---- Pixel format / upload ----------------------------------------------------------------------------
        var filter = Filter(e.Backend, hwDecode, r.TenBit);
        if (filter is not null) args.AddRange(["-filter:v:0", filter]);
        if (PixelFormat(e.Backend, hwDecode, r.TenBit) is { } pix) args.AddRange(["-pix_fmt:v:0", pix]);

        // ---- Encoder ------------------------------------------------------------------------------------------
        args.AddRange(["-c:v:0", e.Name]);
        args.AddRange(EncoderOptions(r));

        if (r.Transfer is { } transfer)
        {
            args.AddRange(["-color_primaries:v:0", "bt2020", "-color_trc:v:0", transfer, "-colorspace:v:0", "bt2020nc"]);
        }

        if (r.TestSource)
        {
            args.AddRange(["-frames:v", "10", "-f", "null", "-"]);
            return args;
        }

        if (e.Codec == TargetCodec.Hevc && r.Container == OutputContainer.Mp4) args.AddRange(["-tag:v:0", "hvc1"]);
        args.AddRange(["-max_muxing_queue_size", "4096"]);
        if (r.Container == OutputContainer.Mp4) args.AddRange(["-movflags", "+faststart", "-f", "mp4"]);
        else args.AddRange(["-f", "matroska"]);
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
        var a = r.Action;
        var e = r.Encoder;
        var bitrate = a.BitrateKbps ?? (e.BitrateOnly ? EstimateBitrateKbps(r.Resolution, a.Quality, e.Codec) : (int?)null);
        var q = Quality(e, a.Quality);
        var b = bitrate is { } kbps ? string.Create(CultureInfo.InvariantCulture, $"{kbps}k") : null;
        string S(int v) => v.ToString(CultureInfo.InvariantCulture);

        switch (e.Name)
        {
            case "libx265":
            {
                List<string> o = b is null ? ["-crf", S(q)] : ["-b:v:0", b];
                o.AddRange(["-preset", a.Speed switch { EncodeSpeed.Fast => "fast", EncodeSpeed.Slow => "slow", _ => "medium" }]);
                List<string> p = ["log-level=error"];
                if (r.Threads > 0) p.Add($"pools={S(r.Threads)}");
                if (r.Transfer is not null)
                {
                    p.AddRange(["hdr10-opt=1", "repeat-headers=1"]);
                    if (r.Transfer == PqTransfer) p.Add("hdr10=1");
                    if (r.Hdr is { } hdr)
                    {
                        p.Add($"master-display={hdr.X265MasterDisplay}");
                        if (hdr.ContentLight is { } cll) p.Add($"max-cll={cll}");
                    }
                }

                o.AddRange(["-x265-params", string.Join(':', p)]);
                if (r.Threads > 0) o.AddRange(["-threads", S(r.Threads)]);
                return o;
            }
            case "libsvtav1":
            {
                List<string> o = b is null ? ["-crf", S(q)] : ["-b:v:0", b];
                o.AddRange(["-preset", a.Speed switch { EncodeSpeed.Fast => "10", EncodeSpeed.Slow => "5", _ => "8" }]);
                List<string> p = [];
                if (r.Threads > 0) p.Add($"lp={S(r.Threads)}");
                if (r.Transfer is not null && r.Hdr is { } hdr)
                {
                    p.Add($"mastering-display={hdr.SvtMasterDisplay}");
                    if (hdr.ContentLight is { } cll) p.Add($"content-light={cll}");
                }

                if (p.Count > 0) o.AddRange(["-svtav1-params", string.Join(':', p)]);
                return o;
            }
            case "libaom-av1":
            {
                List<string> o = b is null ? ["-crf", S(q), "-b:v:0", "0"] : ["-b:v:0", b];
                o.AddRange(["-cpu-used", a.Speed switch { EncodeSpeed.Fast => "6", EncodeSpeed.Slow => "3", _ => "4" }, "-row-mt", "1"]);
                if (r.Threads > 0) o.AddRange(["-threads", S(r.Threads)]);
                return o;
            }
        }

        return e.Backend switch
        {
            HardwareBackend.Vaapi => b is null ? ["-rc_mode", "CQP", "-qp", S(q)] : ["-rc_mode", "VBR", "-b:v:0", b],
            HardwareBackend.Qsv => (b is null ? ["-global_quality", S(q)] : (string[])["-b:v:0", b])
                .Concat(["-preset", a.Speed switch { EncodeSpeed.Fast => "faster", EncodeSpeed.Slow => "slower", _ => "medium" }]),
            HardwareBackend.Nvenc => (b is null ? ["-rc", "vbr", "-cq", S(q), "-b:v:0", "0"] : (string[])["-rc", "vbr", "-b:v:0", b])
                .Concat(["-preset", a.Speed switch { EncodeSpeed.Fast => "p3", EncodeSpeed.Slow => "p7", _ => "p5" }, "-tune", "hq"]),
            HardwareBackend.Rkmpp => b is null ? ["-rc_mode", "CQP", "-qp_init", S(q)] : ["-rc_mode", "VBR", "-b:v:0", b],
            HardwareBackend.V4l2m2m => ["-b:v:0", b!],
            _ => [],
        };
    }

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
