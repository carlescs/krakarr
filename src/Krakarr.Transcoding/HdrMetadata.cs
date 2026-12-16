using System.Globalization;
using System.Text.Json;

namespace Krakarr.Transcoding;

/// <summary>
/// HDR10 static metadata of a video: the mastering display (chromaticities as CIE 1931 x/y, luminance in cd/m²) and
/// the content light levels. Read from the first frame with ffprobe and passed to software encoders, which don't pick
/// it up from the frames by themselves.
/// </summary>
public sealed record HdrMetadata(
    double RedX, double RedY, double GreenX, double GreenY, double BlueX, double BlueY, double WhiteX, double WhiteY,
    double MaxLuminance, double MinLuminance, int? MaxCll, int? MaxFall)
{
    /// <summary>x265's <c>master-display</c>: chromaticities in 0.00002 units, luminance in 0.0001 cd/m², green first.</summary>
    public string X265MasterDisplay => string.Create(CultureInfo.InvariantCulture,
        $"G({Chroma(GreenX)},{Chroma(GreenY)})B({Chroma(BlueX)},{Chroma(BlueY)})R({Chroma(RedX)},{Chroma(RedY)})WP({Chroma(WhiteX)},{Chroma(WhiteY)})L({Luma(MaxLuminance)},{Luma(MinLuminance)})");

    /// <summary>SVT-AV1's <c>mastering-display</c>: the same in plain numbers.</summary>
    public string SvtMasterDisplay => string.Create(CultureInfo.InvariantCulture,
        $"G({GreenX:0.####},{GreenY:0.####})B({BlueX:0.####},{BlueY:0.####})R({RedX:0.####},{RedY:0.####})WP({WhiteX:0.####},{WhiteY:0.####})L({MaxLuminance:0.####},{MinLuminance:0.####})");

    /// <summary>"MaxCLL,MaxFALL" (both encoders), or null when the source has none.</summary>
    public string? ContentLight => MaxCll is { } cll ? string.Create(CultureInfo.InvariantCulture, $"{cll},{MaxFall ?? 0}") : null;

    private static long Chroma(double v) => (long)Math.Round(v * 50000);
    private static long Luma(double v) => (long)Math.Round(v * 10000);

    /// <summary>
    /// Reads <c>ffprobe -show_frames -show_entries frame=side_data_list -print_format json</c> output. Null without a
    /// mastering display side data entry.
    /// </summary>
    public static HdrMetadata? ParseFfprobe(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("frames", out var frames) || frames.ValueKind != JsonValueKind.Array) return null;
            var (master, light) = SideData(frames);
            return master is { } m ? FromSideData(m, light) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The first mastering display and content light side data entries of the frames.</summary>
    private static (JsonElement? Master, JsonElement? Light) SideData(JsonElement frames)
    {
        JsonElement? master = null, light = null;
        var lists = frames.EnumerateArray()
            .Select(f => f.TryGetProperty("side_data_list", out var list) ? list : default)
            .Where(list => list.ValueKind == JsonValueKind.Array);
        foreach (var side in lists.SelectMany(list => list.EnumerateArray()))
        {
            var type = side.TryGetProperty("side_data_type", out var t) ? t.GetString() ?? "" : "";
            if (type.Contains("Mastering display", StringComparison.OrdinalIgnoreCase)) master ??= side;
            else if (type.Contains("Content light", StringComparison.OrdinalIgnoreCase)) light ??= side;
        }

        return (master, light);
    }

    private static HdrMetadata? FromSideData(JsonElement master, JsonElement? light)
    {
        double R(string name) => Rational(master, name) ?? double.NaN;
        var values = new[] { R("red_x"), R("red_y"), R("green_x"), R("green_y"), R("blue_x"), R("blue_y"), R("white_point_x"), R("white_point_y"), R("max_luminance"), R("min_luminance") };
        if (values.Any(double.IsNaN)) return null;
        int? cll = null, fall = null;
        if (light is { } l)
        {
            cll = (int?)Rational(l, "max_content");
            fall = (int?)Rational(l, "max_average");
        }

        return new HdrMetadata(values[0], values[1], values[2], values[3], values[4], values[5], values[6], values[7], values[8], values[9], cll, fall);
    }

    /// <summary>"34000/50000", "1000" or a number, as a double.</summary>
    private static double? Rational(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind != JsonValueKind.String || v.GetString() is not { } s) return null;
        var slash = s.IndexOf('/');
        if (slash < 0) return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
        return double.TryParse(s[..slash], NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
               && double.TryParse(s[(slash + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var den) && den != 0
            ? n / den
            : null;
    }
}
