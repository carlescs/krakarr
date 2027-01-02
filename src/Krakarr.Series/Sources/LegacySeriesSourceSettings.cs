using System.Text.Json;
using System.Text.Json.Nodes;
using Krakarr.Core.Configuration;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Series;

/// <summary>
/// TheTVDB had settings of its own within <see cref="MetadataSettings"/>, now one of its <see cref="MetadataSettings.SeriesSources"/>.
/// Done at startup rather than by a migration, as a restored backup can bring the old ones back.
/// </summary>
public static class LegacySeriesSourceSettings
{
    private const string Source = "seriesSource";
    private const string Sources = "seriesSources";
    private const string Tvdb = "tvdb";

    /// <summary>The old settings and the keys of the plugin's fields.</summary>
    private static readonly (string Old, string New)[] Renamed = [("tvdbApiKey", "apiKey"), ("tvdbPin", "pin")];

    public static async Task ConvertAsync(KrakarrDbContext db, SettingsCache cache, CancellationToken ct = default)
    {
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == MetadataSettings.SectionKey, ct);
        if (row is null || JsonNode.Parse(row.Value) is not JsonObject settings || settings.ContainsKey(Sources)) return;

        var values = new JsonObject();
        foreach (var (old, key) in Renamed)
        {
            if (Text(settings, old) is { } text) values[key] = text;
            settings.Remove(old);
        }

        var selected = string.Equals(Text(settings, Source), Tvdb, StringComparison.OrdinalIgnoreCase);
        settings[Source] = selected ? Tvdb : MetadataSettings.Tmdb;
        settings[Sources] = selected || values.Count > 0 ? new JsonObject { [Tvdb] = values } : new JsonObject();
        row.Value = settings.ToJsonString(JsonSerializerOptions.Web);
        await db.SaveChangesAsync(ct);
        cache.Clear();
    }

    private static string? Text(JsonObject values, string key) =>
        values[key] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}
