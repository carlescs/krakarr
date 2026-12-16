using System.Text.Json.Serialization;

namespace Krakarr.Transcoding;

/// <summary>How an encoder reaches the hardware (or not).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<HardwareBackend>))]
public enum HardwareBackend
{
    Software = 0,
    /// <summary>Intel/AMD through VA-API (/dev/dri).</summary>
    Vaapi = 1,
    /// <summary>Intel Quick Sync (oneVPL, on top of VA-API on Linux).</summary>
    Qsv = 2,
    /// <summary>NVIDIA NVENC (CUDA for decoding).</summary>
    Nvenc = 3,
    /// <summary>Rockchip MPP (ffmpeg-rockchip, jellyfin-ffmpeg).</summary>
    Rkmpp = 4,
    /// <summary>V4L2 memory-to-memory (Raspberry Pi and other SoCs).</summary>
    V4l2m2m = 5,
}

/// <summary>
/// An ffmpeg encoder Krakarr knows how to drive.
/// </summary>
/// <param name="HdrCapable">Writes HDR10 mastering display and content light metadata (from the source frames or the
/// options Krakarr passes); encoders without it would strip HDR, so HDR files are never sent to them.</param>
/// <param name="TenBitCapable">Can encode 10-bit (Main10, AV1 10-bit) at all; detection checks it works.</param>
/// <param name="HardwareDecode">Frames can be decoded on the same device and stay there.</param>
public sealed record EncoderDefinition(
    string Name, TargetCodec Codec, HardwareBackend Backend, bool HdrCapable, bool TenBitCapable, bool HardwareDecode)
{
    public bool Hardware => Backend != HardwareBackend.Software;

    /// <summary>Bit rate only (no constant quality mode).</summary>
    public bool BitrateOnly => Backend == HardwareBackend.V4l2m2m;
}

/// <summary>Every encoder Krakarr can use, most preferred first within each codec (hardware before software).</summary>
public static class EncoderCatalog
{
    public static IReadOnlyList<EncoderDefinition> All { get; } =
    [
        new("hevc_qsv", TargetCodec.Hevc, HardwareBackend.Qsv, HdrCapable: true, TenBitCapable: true, HardwareDecode: true),
        new("hevc_vaapi", TargetCodec.Hevc, HardwareBackend.Vaapi, HdrCapable: true, TenBitCapable: true, HardwareDecode: true),
        new("hevc_nvenc", TargetCodec.Hevc, HardwareBackend.Nvenc, HdrCapable: false, TenBitCapable: true, HardwareDecode: true),
        new("hevc_rkmpp", TargetCodec.Hevc, HardwareBackend.Rkmpp, HdrCapable: false, TenBitCapable: false, HardwareDecode: false),
        new("hevc_v4l2m2m", TargetCodec.Hevc, HardwareBackend.V4l2m2m, HdrCapable: false, TenBitCapable: false, HardwareDecode: false),
        new("libx265", TargetCodec.Hevc, HardwareBackend.Software, HdrCapable: true, TenBitCapable: true, HardwareDecode: false),

        new("av1_qsv", TargetCodec.Av1, HardwareBackend.Qsv, HdrCapable: false, TenBitCapable: true, HardwareDecode: true),
        new("av1_vaapi", TargetCodec.Av1, HardwareBackend.Vaapi, HdrCapable: false, TenBitCapable: true, HardwareDecode: true),
        new("av1_nvenc", TargetCodec.Av1, HardwareBackend.Nvenc, HdrCapable: false, TenBitCapable: true, HardwareDecode: true),
        new("libsvtav1", TargetCodec.Av1, HardwareBackend.Software, HdrCapable: true, TenBitCapable: true, HardwareDecode: false),
        new("libaom-av1", TargetCodec.Av1, HardwareBackend.Software, HdrCapable: false, TenBitCapable: true, HardwareDecode: false),
    ];

    public static EncoderDefinition? Find(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : All.FirstOrDefault(e => string.Equals(e.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Encoder names in the output of <c>ffmpeg -encoders</c> (" V....D libx265  libx265 H.265 / HEVC").</summary>
    public static HashSet<string> ParseEncoderList(string output)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            // Flags are six characters, the first one the type (V = video); the legend above uses "V..... = Video".
            if (parts.Length >= 2 && parts[0].Length == 6 && parts[0][0] == 'V' && parts[1] != "=") names.Add(parts[1]);
        }

        return names;
    }
}
