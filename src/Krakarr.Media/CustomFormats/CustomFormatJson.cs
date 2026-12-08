using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Krakarr.Core.Domain;

namespace Krakarr.Media.CustomFormats;

/// <summary>Which app's numbering a custom format JSON uses (sources and languages are numbered differently).</summary>
public enum CustomFormatApp
{
    Radarr,
    Sonarr,
}

public sealed record CustomFormatImportResult(IReadOnlyList<CustomFormat> Formats, IReadOnlyList<string> Warnings);

/// <summary>
/// Reads and writes custom formats in the JSON shape Radarr and Sonarr use (and TRaSH Guides publish), so formats can be pasted in
/// from either. Conditions only Krakarr has are written with Krakarr implementation names, which Radarr/Sonarr will not read.
/// </summary>
public static class CustomFormatJson
{
    /// <summary>Largest JSON accepted for an import.</summary>
    public const int MaxImportLength = 1024 * 1024;

    private const int MaxFormats = 500;

    private static readonly Dictionary<string, CustomFormatCondition> Implementations = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ReleaseTitleSpecification"] = CustomFormatCondition.ReleaseTitle,
        ["ReleaseGroupSpecification"] = CustomFormatCondition.ReleaseGroup,
        ["EditionSpecification"] = CustomFormatCondition.Edition,
        ["LanguageSpecification"] = CustomFormatCondition.Language,
        ["SourceSpecification"] = CustomFormatCondition.Source,
        ["ResolutionSpecification"] = CustomFormatCondition.Resolution,
        ["QualityModifierSpecification"] = CustomFormatCondition.QualityModifier,
        ["SizeSpecification"] = CustomFormatCondition.Size,
        ["ReleaseTypeSpecification"] = CustomFormatCondition.ReleaseType,
        ["KrakarrIndexerSpecification"] = CustomFormatCondition.Indexer,
        ["KrakarrHdrSpecification"] = CustomFormatCondition.Hdr,
        ["KrakarrVideoCodecSpecification"] = CustomFormatCondition.VideoCodec,
        ["KrakarrAudioSpecification"] = CustomFormatCondition.Audio,
        ["KrakarrStreamingServiceSpecification"] = CustomFormatCondition.StreamingService,
        ["KrakarrFlagSpecification"] = CustomFormatCondition.Flag,
    };

    private static readonly Dictionary<CustomFormatCondition, string> ImplementationNames = new()
    {
        [CustomFormatCondition.ReleaseTitle] = "ReleaseTitleSpecification",
        [CustomFormatCondition.ReleaseGroup] = "ReleaseGroupSpecification",
        [CustomFormatCondition.Edition] = "EditionSpecification",
        [CustomFormatCondition.Language] = "LanguageSpecification",
        [CustomFormatCondition.Source] = "SourceSpecification",
        [CustomFormatCondition.Resolution] = "ResolutionSpecification",
        [CustomFormatCondition.QualityModifier] = "QualityModifierSpecification",
        [CustomFormatCondition.Size] = "SizeSpecification",
        [CustomFormatCondition.ReleaseType] = "ReleaseTypeSpecification",
        [CustomFormatCondition.Indexer] = "KrakarrIndexerSpecification",
        [CustomFormatCondition.Hdr] = "KrakarrHdrSpecification",
        [CustomFormatCondition.VideoCodec] = "KrakarrVideoCodecSpecification",
        [CustomFormatCondition.Audio] = "KrakarrAudioSpecification",
        [CustomFormatCondition.StreamingService] = "KrakarrStreamingServiceSpecification",
        [CustomFormatCondition.Flag] = "KrakarrFlagSpecification",
    };

    // Radarr's source numbering.
    private static readonly Dictionary<int, QualitySource> RadarrSources = new()
    {
        [1] = QualitySource.Cam, [2] = QualitySource.Telesync, [3] = QualitySource.Telecine, [4] = QualitySource.Workprint,
        [5] = QualitySource.Dvd, [6] = QualitySource.Tv, [7] = QualitySource.WebDl, [8] = QualitySource.WebRip, [9] = QualitySource.Bluray,
    };

    // Sonarr's source numbering (2 = raw HD TV, 7 = Bluray raw, i.e. remux, handled separately).
    private static readonly Dictionary<int, QualitySource> SonarrSources = new()
    {
        [1] = QualitySource.Tv, [2] = QualitySource.Tv, [3] = QualitySource.WebDl, [4] = QualitySource.WebRip,
        [5] = QualitySource.Dvd, [6] = QualitySource.Bluray,
    };

    // Language ids Radarr and Sonarr share.
    private static readonly Dictionary<int, string> SharedLanguages = new()
    {
        [1] = "en", [2] = "fr", [3] = "es", [4] = "de", [5] = "it", [6] = "da", [7] = "nl", [8] = "ja", [9] = "is", [10] = "zh",
        [11] = "ru", [12] = "pl", [13] = "vi", [14] = "sv", [15] = "no", [16] = "fi", [17] = "tr", [18] = "pt", [19] = "nl", [20] = "el",
        [21] = "ko", [22] = "hu", [23] = "he", [24] = "lt", [25] = "cs",
    };

    // Radarr's ids beyond the shared ones.
    private static readonly Dictionary<int, string> RadarrLanguages = new(SharedLanguages)
    {
        [26] = "hi", [27] = "ro", [28] = "th", [29] = "bg", [30] = "pt-br", [31] = "ar", [32] = "uk", [33] = "fa", [35] = "sk", [36] = "lv",
        [37] = "es-419", [38] = "ca", [39] = "hr", [40] = "sr", [42] = "et", [43] = "ta", [44] = "id", [45] = "te", [47] = "sl",
    };

    public static CustomFormatImportResult Import(string json, CustomFormatApp app)
    {
        if (json.Length > MaxImportLength) throw new FormatException("The JSON is too large");
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Invalid JSON: {ex.Message}");
        }

        var items = root switch
        {
            JsonArray array => array.OfType<JsonObject>().ToList(),
            JsonObject obj => [obj],
            _ => throw new FormatException("Expected a custom format object or an array of them"),
        };
        if (items.Count > MaxFormats) throw new FormatException($"Import at most {MaxFormats} custom formats at a time");

        var formats = new List<CustomFormat>();
        var warnings = new List<string>();
        foreach (var item in items)
        {
            var name = Str(item["name"])?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                warnings.Add("Skipped a custom format without a name");
                continue;
            }

            var specs = new List<CustomFormatSpecification>();
            string? problem = null;
            foreach (var specNode in (item["specifications"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var (spec, error) = ReadSpecification(specNode, app);
                if (spec is null)
                {
                    problem = error;
                    break;
                }

                specs.Add(spec);
            }

            if (problem is not null)
            {
                // Dropping only the condition would make the format match releases it was meant to exclude.
                warnings.Add($"Skipped \"{name}\": {problem}");
                continue;
            }

            if (specs.Count == 0)
            {
                warnings.Add($"Skipped \"{name}\": it has no conditions");
                continue;
            }

            formats.Add(new CustomFormat { Name = name.Length > 100 ? name[..100] : name, Specifications = specs });
        }

        return new CustomFormatImportResult(formats, warnings);
    }

    public static JsonArray Export(IEnumerable<CustomFormat> formats, CustomFormatApp app) =>
        new(formats.Select(f => (JsonNode)new JsonObject
        {
            ["name"] = f.Name,
            ["includeCustomFormatWhenRenaming"] = false,
            ["specifications"] = new JsonArray(f.Specifications.Select(s => (JsonNode)WriteSpecification(s, app)).ToArray()),
        }).ToArray());

    private static (CustomFormatSpecification Spec, string? Error) ReadLanguage(CustomFormatSpecification spec, JsonNode? value,
        Dictionary<string, JsonNode?> fields, CustomFormatApp app)
    {
        var languageIds = app == CustomFormatApp.Radarr ? RadarrLanguages : SharedLanguages;
        var code = Int(value) is { } lid ? languageIds.GetValueOrDefault(lid) : Str(value);
        if (code is null || !MediaLanguages.All.Any(l => l.Code == code))
        {
            return (spec, $"uses a language Krakarr cannot match ({Str(value)})");
        }

        return (spec with { Value = code, ExceptLanguage = Bool(fields.GetValueOrDefault("exceptLanguage")) }, null);
    }

    /// <summary>Sonarr's "Bluray Raw" source (7) is Krakarr's Remux quality modifier.</summary>
    private static (CustomFormatSpecification Spec, string? Error) ReadSource(CustomFormatSpecification spec, JsonNode? value, CustomFormatApp app)
    {
        if (Int(value) is not { } sourceId) return (spec with { Value = Str(value) ?? string.Empty }, null);
        if (app == CustomFormatApp.Sonarr && sourceId == 7) return (spec with { Condition = CustomFormatCondition.QualityModifier, Value = "Remux" }, null);
        var sources = app == CustomFormatApp.Radarr ? RadarrSources : SonarrSources;
        return sources.TryGetValue(sourceId, out var source)
            ? (spec with { Value = source.ToString() }, null)
            : (spec, $"uses an unknown source ({sourceId})");
    }

    private static (CustomFormatSpecification Spec, string? Error) ReadQualityModifier(CustomFormatSpecification spec, JsonNode? value)
    {
        var modifier = Int(value);
        return modifier is not null && modifier != 5
            ? (spec, $"uses a quality modifier Krakarr does not track ({modifier})")
            : (spec with { Value = "Remux" }, null);
    }

    private static string ReleaseTypeValue(JsonNode? value) => Int(value) switch
    {
        1 => CustomFormatSet.SingleEpisode,
        2 => CustomFormatSet.MultiEpisode,
        3 => CustomFormatSet.SeasonPack,
        _ => Str(value) ?? string.Empty,
    };

    private static (CustomFormatSpecification? Spec, string? Error) ReadSpecification(JsonObject node, CustomFormatApp app)
    {
        var name = Str(node["name"]) ?? string.Empty;
        var implementation = Str(node["implementation"]) ?? string.Empty;
        if (!Implementations.TryGetValue(implementation, out var condition))
        {
            return (null, $"condition \"{name}\" uses {implementation}, which Krakarr does not support");
        }

        var fields = ReadFields(node["fields"]);
        var value = fields.GetValueOrDefault("value");
        var spec = new CustomFormatSpecification
        {
            Name = name,
            Condition = condition,
            Negate = Bool(node["negate"]),
            Required = Bool(node["required"]),
        };

        var (read, error) = condition switch
        {
            CustomFormatCondition.Size => (spec with { Min = Number(fields.GetValueOrDefault("min")) ?? 0, Max = Number(fields.GetValueOrDefault("max")) ?? 0 }, null),
            CustomFormatCondition.Language => ReadLanguage(spec, value, fields, app),
            CustomFormatCondition.Source => ReadSource(spec, value, app),
            CustomFormatCondition.QualityModifier => ReadQualityModifier(spec, value),
            CustomFormatCondition.ReleaseType => (spec with { Value = ReleaseTypeValue(value) }, null),
            _ => (spec with { Value = Str(value) ?? string.Empty }, (string?)null),
        };
        if (error is not null)
        {
            return (null, $"condition \"{name}\" {error}");
        }

        spec = read;
        if (CustomFormatSet.Validate(spec) is { } invalid)
        {
            return (null, $"condition \"{name}\": {invalid}");
        }

        return (spec, null);
    }

    private static JsonObject LanguageFields(CustomFormatSpecification spec, CustomFormatApp app)
    {
        var map = app == CustomFormatApp.Radarr ? RadarrLanguages : SharedLanguages;
        var id = map.Where(kv => kv.Value == spec.Value).Select(kv => (int?)kv.Key).FirstOrDefault();
        return new JsonObject { ["value"] = id is { } i ? JsonValue.Create(i) : JsonValue.Create(spec.Value), ["exceptLanguage"] = spec.ExceptLanguage };
    }

    private static JsonObject SourceFields(CustomFormatSpecification spec, QualitySource source, CustomFormatApp app)
    {
        var sources = app == CustomFormatApp.Radarr ? RadarrSources : SonarrSources;
        var sid = sources.Where(kv => kv.Value == source).Select(kv => (int?)kv.Key).FirstOrDefault();
        return new JsonObject { ["value"] = sid is { } s ? JsonValue.Create(s) : JsonValue.Create(spec.Value) };
    }

    private static int ReleaseTypeNumber(string value) => value switch
    {
        CustomFormatSet.SingleEpisode => 1,
        CustomFormatSet.MultiEpisode => 2,
        CustomFormatSet.SeasonPack => 3,
        _ => 0,
    };

    private static JsonObject WriteSpecification(CustomFormatSpecification spec, CustomFormatApp app)
    {
        var fields = spec.Condition switch
        {
            CustomFormatCondition.Size => new JsonObject { ["min"] = spec.Min, ["max"] = spec.Max },
            CustomFormatCondition.Language => LanguageFields(spec, app),
            CustomFormatCondition.Source when Enum.TryParse<QualitySource>(spec.Value, true, out var source) => SourceFields(spec, source, app),
            CustomFormatCondition.QualityModifier => new JsonObject { ["value"] = 5 },
            CustomFormatCondition.Resolution when int.TryParse(spec.Value, out var resolution) => new JsonObject { ["value"] = resolution },
            CustomFormatCondition.ReleaseType => new JsonObject { ["value"] = ReleaseTypeNumber(spec.Value) },
            _ => new JsonObject { ["value"] = spec.Value },
        };

        var implementation = spec.Condition == CustomFormatCondition.QualityModifier && app == CustomFormatApp.Sonarr
            ? "SourceSpecification"
            : ImplementationNames[spec.Condition];
        if (implementation == "SourceSpecification" && spec.Condition == CustomFormatCondition.QualityModifier)
        {
            fields = new JsonObject { ["value"] = 7 };
        }

        return new JsonObject
        {
            ["name"] = spec.Name,
            ["implementation"] = implementation,
            ["negate"] = spec.Negate,
            ["required"] = spec.Required,
            ["fields"] = fields,
        };
    }

    /// <summary>Fields as TRaSH writes them (<c>{"value": ...}</c>) or as the Radarr API does (<c>[{"name": "value", "value": ...}]</c>).</summary>
    private static Dictionary<string, JsonNode?> ReadFields(JsonNode? node)
    {
        var result = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj) result[key] = value;
                break;
            case JsonArray array:
                foreach (var field in array.OfType<JsonObject>())
                {
                    if (Str(field["name"]) is { } key) result[key] = field["value"];
                }

                break;
        }

        return result;
    }

    private static string? Str(JsonNode? node) => node is JsonValue v
        ? v.GetValueKind() switch
        {
            JsonValueKind.String => v.GetValue<string>(),
            JsonValueKind.Number => v.ToJsonString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        }
        : null;

    private static bool Bool(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.True;

    private static int? Int(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        return v.GetValueKind() switch
        {
            JsonValueKind.Number when v.TryGetValue<int>(out var i) => i,
            JsonValueKind.String when int.TryParse(v.GetValue<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) => p,
            _ => null,
        };
    }

    private static double? Number(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<double>(out var d) ? d : null;
}
