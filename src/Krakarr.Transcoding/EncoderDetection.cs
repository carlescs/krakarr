using System.Diagnostics;
using Krakarr.Core.Processes;
using Krakarr.Core.Telemetry;
using Microsoft.Extensions.Logging;

namespace Krakarr.Transcoding;

/// <summary>The ffmpeg and ffprobe to use, found from the settings and PATH; each null when missing.</summary>
public sealed record TranscodeTools(string? Ffmpeg, string? Ffprobe)
{
    public static TranscodeTools Find(TranscodeSettings s)
    {
        var ffmpeg = ExternalProcess.Locate(s.FfmpegPath, "ffmpeg");
        if (!string.IsNullOrWhiteSpace(s.FfprobePath)) return new(ffmpeg, File.Exists(s.FfprobePath) ? s.FfprobePath : null);

        // The ffprobe of the same build first: a configured jellyfin-ffmpeg comes with its own.
        if (ffmpeg is null) return new(null, ExternalProcess.Locate(null, "ffprobe"));
        var name = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        var sibling = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? ".", name);
        return new(ffmpeg, File.Exists(sibling) ? sibling : ExternalProcess.Locate(null, "ffprobe"));
    }
}

/// <summary>
/// Finds out which encoders work on this host: which ones the ffmpeg build lists, which devices exist, and a one-second
/// test encode per encoder (8-bit, then 10-bit), since a listed encoder can still fail (driver, permissions, no AV1 on
/// an older GPU). The result is cached (one entry, for the current tools and device) until settings change or detection
/// is run again by hand.
/// </summary>
public sealed class EncoderDetection(TimeProvider time, ILogger<EncoderDetection> logger)
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);
    private const int MaxListBytes = 256 * 1024;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private (string Key, TranscodeCapabilities Value)? _cached;

    /// <summary>The last detection, whatever it was for; null before the first one.</summary>
    public TranscodeCapabilities? Current => _cached?.Value;

    /// <summary>The capabilities for these settings: cached when the tools and device haven't changed, detected otherwise.</summary>
    public async Task<TranscodeCapabilities> GetAsync(TranscodeSettings settings, CancellationToken ct = default)
    {
        var key = Key(settings);
        if (_cached is { } c && c.Key == key) return c.Value;
        return await DetectAsync(settings, ct);
    }

    /// <summary>Runs detection now.</summary>
    public async Task<TranscodeCapabilities> DetectAsync(TranscodeSettings settings, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var activity = KrakarrTelemetry.ActivitySource.StartActivity("transcode detect encoders");
            var result = await DetectCoreAsync(settings, ct);
            _cached = (Key(settings), result);
            if (activity is not null)
            {
                activity.SetTag("krakarr.transcode.ffmpeg_version", result.Version);
                activity.SetTag("krakarr.transcode.encoders.working", string.Join(",", result.Encoders.Where(e => e.Works).Select(e => e.Encoder)));
                if (result.Error is { } error) activity.SetStatus(ActivityStatusCode.Error, error);
            }

            logger.LogInformation("Encoder detection: {Working}", result.Error
                ?? (result.AnyWorking ? string.Join(", ", result.Encoders.Where(e => e.Works).Select(e => e.Encoder)) : "no working encoder"));
            return result;
        }
        finally
        {
            _lock.Release();
        }
    }

    private static string Key(TranscodeSettings s)
    {
        var tools = TranscodeTools.Find(s);
        return $"{tools.Ffmpeg}|{tools.Ffprobe}|{s.HardwareDevice}";
    }

    /// <summary>The render node VA-API and QSV use: the configured one, else the first /dev/dri/renderD*.</summary>
    public static string? RenderNode(TranscodeSettings s)
    {
        if (!string.IsNullOrWhiteSpace(s.HardwareDevice)) return s.HardwareDevice;
        return Devices("/dev/dri", "renderD*").FirstOrDefault();
    }

    private static IEnumerable<string> Devices(string directory, string pattern)
    {
        try
        {
            return Directory.Exists(directory) ? Directory.EnumerateFiles(directory, pattern).Order(StringComparer.Ordinal).ToList() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private async Task<TranscodeCapabilities> DetectCoreAsync(TranscodeSettings settings, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var tools = TranscodeTools.Find(settings);
        var devices = DeviceList(settings);
        if (tools.Ffmpeg is not { } ffmpeg)
        {
            return new(now, null, tools.Ffprobe, null, devices, [],
                string.IsNullOrWhiteSpace(settings.FfmpegPath) ? "ffmpeg was not found on PATH; set its path or use an image with a full ffmpeg" : $"{settings.FfmpegPath} doesn't exist");
        }

        string? version = null;
        HashSet<string> listed;
        try
        {
            var v = await ExternalProcess.CaptureAsync(ffmpeg, ["-hide_banner", "-version"], 4096, TestTimeout, ct);
            version = v.Output.Split('\n').FirstOrDefault()?.Trim();
            var list = await ExternalProcess.CaptureAsync(ffmpeg, ["-hide_banner", "-encoders"], MaxListBytes, TestTimeout, ct);
            listed = EncoderCatalog.ParseEncoderList(list.Output);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException)
        {
            return new(now, ffmpeg, tools.Ffprobe, version, devices, [], ex.Message);
        }

        var render = RenderNode(settings);
        List<EncoderCapability> results = [];
        foreach (var definition in EncoderCatalog.All)
            results.Add(await CheckAsync(ffmpeg, definition, listed, render, devices, ct));

        return new(now, ffmpeg, tools.Ffprobe, version, devices, results, null);
    }

    /// <summary>Hardware devices present, with the configured one first if it isn't among them.</summary>
    private static List<string> DeviceList(TranscodeSettings settings)
    {
        List<string> devices = [.. Devices("/dev/dri", "renderD*"), .. Devices("/dev", "nvidia[0-9]*"), .. Devices("/dev", "video*"), .. Devices("/dev", "mpp_service")];
        if (!string.IsNullOrWhiteSpace(settings.HardwareDevice) && !devices.Contains(settings.HardwareDevice)) devices.Insert(0, settings.HardwareDevice);
        return devices;
    }

    /// <summary>Whether one encoder is listed, has its device, and passes 8-bit and 10-bit test encodes.</summary>
    private async Task<EncoderCapability> CheckAsync(
        string ffmpeg, EncoderDefinition definition, HashSet<string> listed, string? render, IReadOnlyList<string> devices, CancellationToken ct)
    {
        if (!listed.Contains(definition.Name))
            return new(definition.Name, definition.Codec, definition.Backend, definition.Hardware, false, false, false, false, "Not in this ffmpeg build");
        if (MissingDevice(definition.Backend, render, devices) is { } missing)
            return new(definition.Name, definition.Codec, definition.Backend, definition.Hardware, true, false, false, false, missing);

        var eight = await TestAsync(ffmpeg, definition, tenBit: false, render, ct);
        var ten = eight is null && definition.TenBitCapable ? await TestAsync(ffmpeg, definition, tenBit: true, render, ct) : "skipped";
        var tenBit = eight is null && ten is null;
        return new(definition.Name, definition.Codec, definition.Backend, definition.Hardware, true, eight is null, tenBit,
            tenBit && definition.HdrCapable, eight);
    }

    private static string? MissingDevice(HardwareBackend backend, string? render, IReadOnlyList<string> devices) => backend switch
    {
        HardwareBackend.Vaapi or HardwareBackend.Qsv when render is null => "No /dev/dri render node (pass /dev/dri to the container)",
        HardwareBackend.Nvenc when !devices.Any(d => d.StartsWith("/dev/nvidia", StringComparison.Ordinal)) => "No NVIDIA device (use the NVIDIA container runtime)",
        HardwareBackend.V4l2m2m when !devices.Any(d => d.StartsWith("/dev/video", StringComparison.Ordinal)) => "No /dev/video* device",
        HardwareBackend.Rkmpp when !devices.Contains("/dev/mpp_service") => "No /dev/mpp_service device",
        _ => null,
    };

    /// <summary>Encodes ten frames of test pattern; null when it worked, else the error.</summary>
    private async Task<string?> TestAsync(string ffmpeg, EncoderDefinition encoder, bool tenBit, string? device, CancellationToken ct)
    {
        var args = FfmpegArguments.Build(new EncodeRequest("", "", encoder, new TranscodeAction { Codec = encoder.Codec }, false, tenBit, device, TestSource: true));
        try
        {
            var run = await ExternalProcess.RunAsync(ffmpeg, args, TestTimeout, ct);
            if (run.Success) return null;
            logger.LogDebug("Test encode with {Encoder} ({Bits}-bit) failed: {Output}", encoder.Name, tenBit ? 10 : 8, run.Output);
            return run.LastLine;
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            return ex.Message;
        }
    }
}
