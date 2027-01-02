using System.Text.Json;
using System.Text.Json.Nodes;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Plugins;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Downloads.Clients;

/// <summary>
/// qBittorrent had settings of its own within <see cref="DownloadClientSettings"/>, now one of its <see cref="DownloadClientSettings.Clients"/>.
/// Done at startup rather than by a migration, as a restored backup can bring the old ones back.
/// </summary>
public static class LegacyDownloadClientSettings
{
    private const string OldKey = "qBittorrent";
    private const string Name = "qbittorrent";

    private static readonly string[] Connecting = ["url", "username", "password", "apiKey", "tag"];

    public static async Task ConvertAsync(KrakarrDbContext db, SettingsCache cache, CancellationToken ct = default)
    {
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == DownloadClientSettings.SectionKey, ct);
        if (row is null || JsonNode.Parse(row.Value) is not JsonObject settings || settings[OldKey] is not JsonObject old) return;

        var values = new PluginValues();
        foreach (var key in Connecting)
        {
            if (Text(old, key) is { } text) values[key] = JsonSerializer.SerializeToElement(text);
        }

        var connection = new DownloadClientConnection
        {
            Settings = values,
            Category = Text(old, "category")?.Trim(),
            SavePath = Text(old, "savePath")?.Trim(),
            RemotePathPrefix = Text(old, "remotePathPrefix")?.Trim(),
            LocalPathPrefix = Text(old, "localPathPrefix")?.Trim(),
        };
        settings.Remove(OldKey);
        if (settings["clients"] is not JsonObject clients) settings["clients"] = clients = [];
        clients[Name] = JsonSerializer.SerializeToNode(connection, JsonSerializerOptions.Web);
        settings["client"] = string.Equals(Text(settings, "client"), Name, StringComparison.OrdinalIgnoreCase) ? Name : DownloadClients.Embedded;
        row.Value = settings.ToJsonString(JsonSerializerOptions.Web);
        await db.SaveChangesAsync(ct);
        cache.Clear();
    }

    private static string? Text(JsonObject values, string key) =>
        values[key] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}
