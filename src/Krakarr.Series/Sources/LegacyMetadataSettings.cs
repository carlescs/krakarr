using System.Text.Json;
using System.Text.Json.Nodes;
using Krakarr.Core.Configuration;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Series;

/// <summary>
/// TheTVDB, OMDb and TheXEM had settings of their own within <see cref="MetadataSettings"/>, and are now plugins chosen by name. Done at
/// startup rather than by a migration, as a restored backup can bring the old ones back.
/// </summary>
public static class LegacyMetadataSettings
{
    public static async Task ConvertAsync(KrakarrDbContext db, SettingsCache cache, CancellationToken ct = default)
    {
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == MetadataSettings.SectionKey, ct);
        if (row is null || JsonNode.Parse(row.Value) is not JsonObject settings) return;

        // Each part only once; TheTVDB became a plugin in an earlier version than the others.
        bool[] changed = [ConvertSeriesSource(settings), ConvertRatings(settings), ConvertSceneMapping(settings)];
        if (!changed.Contains(true)) return;
        row.Value = settings.ToJsonString(JsonSerializerOptions.Web);
        await db.SaveChangesAsync(ct);
        cache.Clear();
    }

    private static bool ConvertSeriesSource(JsonObject settings)
    {
        if (settings.ContainsKey("seriesSources")) return false;
        var values = Take(settings, ("tvdbApiKey", "apiKey"), ("tvdbPin", "pin"));
        var selected = string.Equals(Text(settings, "seriesSource"), "tvdb", StringComparison.OrdinalIgnoreCase);
        settings["seriesSource"] = selected ? "tvdb" : MetadataSettings.Tmdb;
        settings["seriesSources"] = selected || values.Count > 0 ? new JsonObject { ["tvdb"] = values } : new JsonObject();
        return true;
    }

    /// <summary>OMDb was on when it had a key.</summary>
    private static bool ConvertRatings(JsonObject settings)
    {
        if (settings.ContainsKey("ratingsProviders")) return false;
        var values = Take(settings, ("omdbApiKey", "apiKey"));
        var selected = values.Count > 0;
        settings["ratingsProvider"] = selected ? "omdb" : string.Empty;
        settings["ratingsProviders"] = selected ? new JsonObject { ["omdb"] = values } : new JsonObject();
        if (settings["omdbDailyLimit"] is { } limit) settings["ratingsDailyLimit"] = limit.DeepClone();
        settings.Remove("omdbDailyLimit");
        return true;
    }

    private static bool ConvertSceneMapping(JsonObject settings)
    {
        if (settings.ContainsKey("sceneMappingProviders")) return false;
        var selected = settings["sceneMapping"]?.GetValueKind() == JsonValueKind.True;
        settings["sceneMappingProvider"] = selected ? "thexem" : string.Empty;
        settings["sceneMappingProviders"] = selected ? new JsonObject { ["thexem"] = new JsonObject() } : new JsonObject();
        settings.Remove("sceneMapping");
        return true;
    }

    /// <summary>Takes old settings away, and returns those that had a value under the keys of the plugin's fields.</summary>
    private static JsonObject Take(JsonObject settings, params (string Old, string New)[] renamed)
    {
        var values = new JsonObject();
        foreach (var (old, key) in renamed)
        {
            if (Text(settings, old) is { } text) values[key] = text;
            settings.Remove(old);
        }

        return values;
    }

    private static string? Text(JsonObject values, string key) =>
        values[key] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}
