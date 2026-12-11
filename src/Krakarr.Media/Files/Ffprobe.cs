using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Krakarr.Media.Files;

/// <summary>
/// Fallback for containers the header reader doesn't know (AVI, MPEG-TS…): runs <c>ffprobe</c> when it is on the PATH.
/// The official image ships a slimmed-down ffprobe (the subtitle sync build, with video parsers but no video decoders),
/// enough for codecs, sizes, bit depth and audio tracks. Output is bounded and the process is killed after a timeout.
/// </summary>
internal static class Ffprobe
{
    private const int MaxOutputBytes = 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly Lazy<string?> Executable = new(Locate);

    public static bool IsAvailable => Executable.Value is not null;

    public static async Task<MediaInfo?> TryReadAsync(string path, CancellationToken ct = default)
    {
        if (Executable.Value is not { } exe) return null;
        try
        {
            var start = new ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = false,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in new[]
                     {
                         "-v", "quiet", "-print_format", "json", "-show_entries",
                         "format=duration:stream=codec_type,codec_name,profile,width,height,channels,pix_fmt,bits_per_raw_sample,color_transfer:stream_tags=language,title:stream_disposition=forced,hearing_impaired:stream_side_data=side_data_type",
                         "--", path,
                     })
            {
                start.ArgumentList.Add(arg);
            }

            using var process = Process.Start(start);
            if (process is null) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            var buffer = new byte[MaxOutputBytes];
            int read;
            try
            {
                // WaitAsync: a pending read on a pipe may not observe the token; killing the process ends it.
                read = await process.StandardOutput.BaseStream.ReadAtLeastAsync(buffer, MaxOutputBytes, throwOnEndOfStream: false, timeout.Token)
                    .AsTask().WaitAsync(timeout.Token);
                // Output that fills the buffer is cut off (and ffprobe would block on the full pipe): give up on it.
                if (read >= MaxOutputBytes)
                {
                    Kill(process);
                    return null;
                }

                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                ct.ThrowIfCancellationRequested();
                return null; // timed out
            }

            if (process.ExitCode != 0 || read == 0) return null;
            return Parse(buffer.AsSpan(0, read));
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or JsonException)
        {
            return null;
        }
    }

    private static void Kill(Process process)
    {
        try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* The process has already exited. */ }
    }

    private static TimeSpan? Duration(JsonElement root) =>
        root.TryGetProperty("format", out var format) && Str(format, "duration") is { } d
        && double.TryParse(d, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and < 1e7
            ? TimeSpan.FromSeconds(seconds)
            : null;

    private static string? Tag(JsonElement stream, string name) =>
        stream.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object ? Str(tags, name) : null;

    private static bool Disposition(JsonElement stream, string name) =>
        stream.TryGetProperty("disposition", out var disposition) && disposition.ValueKind == JsonValueKind.Object && Int(disposition, name) == 1;

    /// <summary>HDR10 or HLG from the transfer characteristics; Dolby Vision from the side data.</summary>
    private static string? Range(JsonElement stream)
    {
        var dv = stream.TryGetProperty("side_data_list", out var side) && side.ValueKind == JsonValueKind.Array
            && side.EnumerateArray().Any(x => Str(x, "side_data_type")?.Contains("DOVI", StringComparison.OrdinalIgnoreCase) == true);
        var range = Str(stream, "color_transfer") switch { "smpte2084" => DynamicRange.Hdr10, "arib-std-b67" => DynamicRange.Hlg, _ => null };
        if (!dv) return range;
        return range == DynamicRange.Hdr10 ? DynamicRange.DolbyVisionHdr10 : DynamicRange.DolbyVision;
    }

    internal static MediaInfo? Parse(ReadOnlySpan<byte> json)
    {
        using var doc = JsonDocument.Parse(json.ToArray());
        var root = doc.RootElement;
        var duration = Duration(root);
        var video = new List<VideoTrackInfo>();
        var audio = new List<AudioTrackInfo>();
        var subtitles = new List<EmbeddedSubtitleTrack>();
        if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var st in streams.EnumerateArray())
            {
                var codec = Str(st, "codec_name");
                var language = Tag(st, "language");
                if (language is "und") language = null;
                var title = Tag(st, "title");
                switch (Str(st, "codec_type"))
                {
                    case "video" when codec is not ("mjpeg" or "png" or "bmp"): // cover art
                        video.Add(new VideoTrackInfo(VideoCodec(codec), Int(st, "width"), Int(st, "height"), BitDepth(st), Range(st)));
                        break;
                    case "audio":
                        audio.Add(new AudioTrackInfo(AudioCodec(codec, Str(st, "profile")), Int(st, "channels"), language, title));
                        break;
                    case "subtitle":
                        subtitles.Add(new EmbeddedSubtitleTrack(language, title, codec, Disposition(st, "forced"), Disposition(st, "hearing_impaired")));
                        break;
                }
            }
        }

        var info = new MediaInfo(duration, video, audio, subtitles);
        return info.IsEmpty ? null : info;
    }

    private static int? BitDepth(JsonElement st)
    {
        if (Str(st, "bits_per_raw_sample") is { } b && int.TryParse(b, CultureInfo.InvariantCulture, out var bits) && bits is > 0 and <= 16) return bits;
        return Str(st, "pix_fmt") switch
        {
            null => null,
            var f when f.Contains("12le") || f.Contains("12be") => 12,
            var f when f.Contains("10le") || f.Contains("10be") || f == "p010le" => 10,
            _ => 8,
        };
    }

    private static string? VideoCodec(string? codec) => codec switch
    {
        null => null,
        "hevc" => "HEVC",
        "h264" => "AVC",
        "av1" => "AV1",
        "vp9" => "VP9",
        "vp8" => "VP8",
        "mpeg2video" or "mpeg1video" => "MPEG-2",
        "mpeg4" or "msmpeg4v3" => "MPEG-4",
        "vc1" or "wmv3" => "VC-1",
        _ => codec.ToUpperInvariant(),
    };

    /// <summary>ffprobe's audio codec names and Krakarr's (dts depends on the profile, see <see cref="AudioCodec"/>).</summary>
    private static readonly FrozenDictionary<string, string> AudioCodecs = new Dictionary<string, string>
    {
        ["eac3"] = "EAC3", ["ac3"] = "AC3", ["truehd"] = "TrueHD", ["aac"] = "AAC", ["flac"] = "FLAC", ["opus"] = "Opus",
        ["vorbis"] = "Vorbis", ["mp3"] = "MP3", ["mp2"] = "MP2", ["alac"] = "ALAC",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static string? AudioCodec(string? codec, string? profile)
    {
        if (codec is null) return null;
        if (codec == "dts") return profile is not null && profile.Contains("MA", StringComparison.Ordinal) ? "DTS-HD MA" : "DTS";
        if (AudioCodecs.TryGetValue(codec, out var name)) return name;
        return codec.StartsWith("pcm_", StringComparison.Ordinal) ? "PCM" : codec.ToUpperInvariant();
    }

    private static string? Str(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        };
    }

    private static int Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;

    private static string? Locate()
    {
        var name = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException)
            {
                // Not a valid path on this system: try the next directory.
            }
        }

        return null;
    }
}
