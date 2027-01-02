using System.Text.Json;

namespace Krakarr.Downloads.QBittorrent;

/// <summary>Tolerant JSON readers: qBittorrent field types differ between versions.</summary>
internal static class QbtJson
{
    private static JsonElement? Get(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : null;

    public static string? Str(JsonElement e, string name)
    {
        if (Get(e, name) is not { ValueKind: JsonValueKind.String } v) return null;
        var value = v.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    public static long? Long(JsonElement e, string name)
    {
        if (Get(e, name) is not { ValueKind: JsonValueKind.Number } v) return null;
        return v.TryGetInt64(out var l) ? l : (long)v.GetDouble();
    }

    /// <summary>A count of at least <paramref name="min"/> as an int; null when missing or lower (negative is qBittorrent's "unknown").</summary>
    public static int? Count(JsonElement e, string name, int min = 0) => Long(e, name) is { } n && n >= min ? (int)n : null;

    /// <summary><paramref name="name"/> from <paramref name="first"/>, else <paramref name="fallbackName"/> (default: the same) from <paramref name="fallback"/>.</summary>
    public static long? Long(JsonElement first, string name, JsonElement fallback, string? fallbackName = null) =>
        Long(first, name) ?? Long(fallback, fallbackName ?? name);

    public static string? Str(JsonElement first, JsonElement fallback, string name) => Str(first, name) ?? Str(fallback, name);

    public static double? Double(JsonElement e, string name) => Get(e, name) is { } v && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    /// <summary>A Unix time; null when missing or "never" (0 or negative).</summary>
    public static DateTimeOffset? Time(JsonElement e, string name) => Time(Long(e, name));

    public static DateTimeOffset? Time(long? seconds) => seconds is > 0 ? DateTimeOffset.FromUnixTimeSeconds(seconds.Value) : null;

    public static bool? Bool(JsonElement e, string name) => Get(e, name) is { } v
        ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null }
        : null;
}
