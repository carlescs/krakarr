using System.Text.Json;
using System.Text.Json.Nodes;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Plugins;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.MediaServers;

/// <summary>
/// Jellyfin, Emby and Plex each had a settings row of their own, now one of <see cref="MediaServersSettings"/>. Done at startup
/// rather than by a migration, as a restored backup can bring the old rows back.
/// </summary>
public static class LegacyMediaServerSettings
{
    private static readonly string[] Keys = ["jellyfin", "emby", "plex"];

    private static readonly string[] Connecting = ["url", "apiKey", "publicUrl", "token"];

    public static async Task ConvertAsync(KrakarrDbContext db, SettingsCache cache, CancellationToken ct = default)
    {
        var old = await db.Settings.Where(s => Keys.Contains(s.Key)).ToListAsync(ct);
        if (old.Count == 0) return;

        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == MediaServersSettings.SectionKey, ct);
        var current = row is null ? null : JsonSerializer.Deserialize<MediaServersSettings>(row.Value, JsonSerializerOptions.Web);
        var servers = new Dictionary<string, MediaServerConnection>(current?.Servers ?? []);
        foreach (var entry in old)
        {
            if (Convert(entry) is { } connection) servers[entry.Key] = connection;
        }

        db.Settings.RemoveRange(old);
        var value = JsonSerializer.Serialize(new MediaServersSettings { Servers = servers }, JsonSerializerOptions.Web);
        if (row is null) db.Settings.Add(new SettingEntry { Key = MediaServersSettings.SectionKey, Value = value });
        else row.Value = value;
        await db.SaveChangesAsync(ct);
        cache.Clear();
    }

    /// <summary>Null for a server without an address, which was how one was turned off.</summary>
    private static MediaServerConnection? Convert(SettingEntry entry)
    {
        if (JsonNode.Parse(entry.Value) is not JsonObject old || Text(old, "url") is null) return null;
        var values = new PluginValues();
        foreach (var key in Connecting)
        {
            if (Text(old, key) is { } text) values[key] = JsonSerializer.SerializeToElement(text);
        }

        return new MediaServerConnection
        {
            Settings = values,
            RefreshLibrary = Switch(old, "refreshLibrary") ?? true,
            PathMappings = old["pathMappings"]?.Deserialize<List<PathMapping>>(JsonSerializerOptions.Web) ?? [],
            // Jellyfin and Emby showed it to every user with an account on them.
            PlayStatus = entry.Key != "plex" || Switch(old, "playStatus") == true,
            DefaultAccount = Text(old, "playStatusUserId"),
        };
    }

    private static string? Text(JsonObject values, string key) =>
        values[key] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    private static bool? Switch(JsonObject values, string key) => values[key] is JsonValue value && value.TryGetValue<bool>(out var on) ? on : null;
}
