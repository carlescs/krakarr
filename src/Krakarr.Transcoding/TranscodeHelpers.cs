using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Krakarr.Transcoding;

/// <summary>Reads ffmpeg's <c>-progress pipe:1</c> output ("out_time_us=12345678", "speed=1.5x"…).</summary>
public static class FfmpegProgress
{
    /// <summary>Seconds encoded so far, from an <c>out_time_us</c> (or the older, equally microsecond <c>out_time_ms</c>) line.</summary>
    public static double? EncodedSeconds(string line)
    {
        var eq = line.IndexOf('=');
        if (eq < 0) return null;
        var key = line.AsSpan(0, eq).Trim();
        if (!key.SequenceEqual("out_time_us") && !key.SequenceEqual("out_time_ms")) return null;
        return long.TryParse(line.AsSpan(eq + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us >= 0
            ? us / 1_000_000.0
            : null;
    }

    /// <summary>Percent done of a <paramref name="durationSeconds"/> long video, or null.</summary>
    public static double? Percent(string line, double? durationSeconds) =>
        durationSeconds is > 0 && EncodedSeconds(line) is { } done ? Math.Clamp(done / durationSeconds.Value * 100, 0, 100) : null;
}

/// <summary>Streams and duration of a file as ffprobe reports them.</summary>
public sealed record ProbedStream(string Type, string? Codec);

public sealed record ProbedFile(double? DurationSeconds, IReadOnlyList<ProbedStream> Streams)
{
    public int Count(string type) => Streams.Count(s => s.Type == type);

    /// <summary>Codec of the first video stream that isn't cover art.</summary>
    public string? VideoCodec => Streams.FirstOrDefault(s => s.Type == "video" && s.Codec is not ("mjpeg" or "png" or "bmp"))?.Codec;

    /// <summary>Reads <c>ffprobe -show_entries format=duration:stream=codec_type,codec_name -print_format json</c>.</summary>
    public static ProbedFile? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            double? duration = null;
            if (root.TryGetProperty("format", out var format) && format.TryGetProperty("duration", out var d)
                && double.TryParse(d.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)) duration = seconds;
            List<ProbedStream> streams = [];
            if (root.TryGetProperty("streams", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var s in list.EnumerateArray())
                    streams.Add(new(s.TryGetProperty("codec_type", out var t) ? t.GetString() ?? "" : "",
                        s.TryGetProperty("codec_name", out var c) ? c.GetString() : null));
            return new ProbedFile(duration, streams);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Checks an encode before it replaces the original. Pure.</summary>
public static class TranscodeVerification
{
    /// <summary>
    /// Why <paramref name="output"/> isn't a faithful re-encode of <paramref name="source"/>, or null when it is: one
    /// video track in the target codec, the same audio and subtitle tracks, and the same length (within 1 % or 2 s).
    /// </summary>
    public static string? Problem(ProbedFile source, ProbedFile? output, TargetCodec target, long outputSize, bool attachmentsKept)
    {
        if (output is null || outputSize <= 0) return "The encode produced no readable file";
        if (output.VideoCodec != CodecNames.Ffprobe(target)) return $"The result's video is {output.VideoCodec ?? "missing"}, not {CodecNames.Display(target)}";
        foreach (var type in attachmentsKept ? new[] { "audio", "subtitle", "attachment" } : ["audio", "subtitle"])
        {
            if (source.Count(type) != output.Count(type))
                return $"The result has {output.Count(type)} {type} tracks, the original {source.Count(type)}";
        }

        if (source.DurationSeconds is { } expected && expected > 0)
        {
            if (output.DurationSeconds is not { } actual) return "The result's length is unknown";
            if (Math.Abs(actual - expected) > Math.Max(2, expected * 0.01))
                return string.Create(CultureInfo.InvariantCulture, $"The result is {actual:0} s long, the original {expected:0} s");
        }

        return null;
    }

    /// <summary>Percentage saved (negative when the result is bigger).</summary>
    public static double SavedPercent(long sourceSize, long outputSize) =>
        sourceSize <= 0 ? 0 : (1 - (double)outputSize / sourceSize) * 100;
}

/// <summary>The re-encoded file's name. Pure.</summary>
public static partial class TranscodeNaming
{
    /// <summary>
    /// <paramref name="fileName"/> with its video codec tag swapped for the target's ("x264" → "x265", "H.264" → "H.265",
    /// "AVC" → "HEVC"; any of them → "AV1") and the extension of <paramref name="container"/>. Names without a tag only
    /// change extension.
    /// </summary>
    public static string FileName(string fileName, TargetCodec target, OutputContainer container)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        name = CodecTag().Replace(name, m => Replacement(m.Value, target));
        return name + Extension(container);
    }

    /// <summary>
    /// <paramref name="fileName"/> for a re-encoded copy kept alongside the original, built from
    /// <paramref name="template"/> (defaulting to <see cref="Krakarr.Core.Configuration.MediaManagementSettings.DefaultTranscodeCopyFileFormat"/>
    /// when blank or empty after expansion). Adds <c> (2)</c>, <c> (3)</c>… when <paramref name="copyNumber"/> is above 1.
    /// </summary>
    public static string CopyFileName(
        string fileName, string? template, TranscodeAction action, string encoder, bool tenBit, OutputContainer container, int copyNumber = 1)
    {
        var tokens = new Dictionary<string, string?>
        {
            ["Original Name"] = Path.GetFileNameWithoutExtension(fileName),
            ["Codec"] = CodecNames.Display(action.Codec),
            ["Encoder"] = encoder,
            ["Quality"] = action.BitrateKbps is null ? action.Quality.ToString(CultureInfo.InvariantCulture) : null,
            ["Bitrate"] = action.BitrateKbps is { } kbps ? string.Create(CultureInfo.InvariantCulture, $"{kbps}k") : null,
            ["Speed"] = action.Speed.ToString(),
            ["BitDepth"] = tenBit ? "10" : "8",
        };
        var format = string.IsNullOrWhiteSpace(template) ? Krakarr.Core.Configuration.MediaManagementSettings.DefaultTranscodeCopyFileFormat : template;
        var name = Krakarr.Media.Files.FileNameBuilder.Build(format, tokens);
        if (string.IsNullOrWhiteSpace(name))
            name = Krakarr.Media.Files.FileNameBuilder.Build(Krakarr.Core.Configuration.MediaManagementSettings.DefaultTranscodeCopyFileFormat, tokens);
        if (copyNumber > 1) name += $" ({copyNumber})";
        return name + Extension(container);
    }

    public static string Extension(OutputContainer container) => container == OutputContainer.Mp4 ? ".mp4" : ".mkv";

    /// <summary>MP4 (and M4V) stays MP4 unless the rule wants Matroska; everything else becomes Matroska.</summary>
    public static OutputContainer ContainerFor(string path, bool forceMkv)
    {
        var ext = Path.GetExtension(path);
        return !forceMkv && (ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) || ext.Equals(".m4v", StringComparison.OrdinalIgnoreCase))
            ? OutputContainer.Mp4
            : OutputContainer.Matroska;
    }

    private static string Replacement(string tag, TargetCodec target)
    {
        if (target == TargetCodec.Av1) return char.IsLower(tag[0]) ? "av1" : "AV1";
        var lower = tag.ToLowerInvariant();
        return lower switch
        {
            "x264" or "xvid" or "divx" => tag[0] == 'X' ? "X265" : "x265",
            "avc" => tag == "avc" ? "hevc" : "HEVC",
            "x265" or "hevc" or "h265" or "h.265" or "h 265" => tag,
            _ => tag[..^1] + "5", // h264, H.264, H 264
        };
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9])(x264|h\.?264|h 264|avc|xvid|divx|x265|h\.?265|hevc)(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex CodecTag();
}

/// <summary>Hard link counts, to leave files shared with a seeding torrent alone.</summary>
public static partial class FileLinks
{
    private const int AtFdCwd = -100;
    private const uint StatxNlink = 0x4;

    /// <summary>How many names the file has, or null when it can't be told here (only Linux is supported).</summary>
    public static int? Count(string path)
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            // struct statx is laid out the same on every Linux architecture: stx_nlink is the u32 at offset 16.
            var buffer = new byte[256];
            if (statx(AtFdCwd, path, 0, StatxNlink, buffer) != 0) return null;
            return (int)BitConverter.ToUInt32(buffer, 16);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int statx(int dirfd, string pathname, int flags, uint mask, [Out] byte[] statxbuf);
}
