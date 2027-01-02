using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Krakarr.Core.Configuration;

namespace Krakarr.Core.Plugins;

public enum PluginFieldType
{
    Text,
    /// <summary>A password or key: masked in every answer of the API.</summary>
    Secret,
    /// <summary>An http(s) address. Stored secrets are only reused while every address stays the same.</summary>
    Url,
    Number,
    Switch,
    /// <summary>One of <see cref="PluginField.Options"/>.</summary>
    Choice,
    /// <summary>A list of <see cref="PathMapping"/>.</summary>
    PathMappings,
}

public sealed record PluginFieldOption(string Value, string Label);

/// <summary>
/// A setting a plugin asks for; the settings page shows it and its value is stored by <see cref="Key"/>. Plugins compile against
/// this, so add properties rather than changing those there are.
/// </summary>
public sealed record PluginField
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public PluginFieldType Type { get; init; }
    public string? Hint { get; init; }
    public string? Placeholder { get; init; }
    public bool Required { get; init; }
    /// <summary>Stored when a text, address or choice is left empty.</summary>
    public string? Default { get; init; }
    public IReadOnlyList<PluginFieldOption>? Options { get; init; }
}

/// <summary>What was entered for a plugin's <see cref="PluginField"/>s, by key. A key without a value isn't there.</summary>
public sealed class PluginValues : Dictionary<string, JsonElement>
{
    public PluginValues()
    {
    }

    public PluginValues(IEnumerable<KeyValuePair<string, JsonElement>> values) : base(values)
    {
    }

    /// <summary>There is a value; null, which older versions stored for what wasn't set, isn't one.</summary>
    public bool Has(string key) => TryGetValue(key, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    /// <summary>A text, secret, address or choice; null when it isn't set.</summary>
    public string? Text(string key) => TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public double? Number(string key) => TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    public bool? Switch(string key) => TryGetValue(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    public IReadOnlyList<PathMapping> PathMappings(string key) => TryGetValue(key, out var v) ? PluginFields.ReadMappings(v) ?? [] : [];
}

/// <summary>
/// Checks declared fields and the values entered for them, and keeps secrets out of the API. The fields are null while the plugin
/// isn't loaded: then nothing is known about its values, so none is shown or changed.
/// </summary>
public static partial class PluginFields
{
    public const int MaxPathMappings = 20;
    private const int ShortestSecret = 4;

    [GeneratedRegex("^[a-z][A-Za-z0-9]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex FieldKey();

    private static readonly JsonElement Mask = JsonSerializer.SerializeToElement(Secrets.Mask);

    /// <summary>Why a plugin can't ask for these fields, or null.</summary>
    public static string? DeclarationProblem(IReadOnlyList<PluginField> fields)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fields)
        {
            if (field.Key is null || !FieldKey().IsMatch(field.Key)) return $"the setting '{field.Key}' needs a key of up to 32 letters and digits that starts with a lowercase letter";
            if (!keys.Add(field.Key)) return $"the setting '{field.Key}' is there twice";
            if (!Enum.IsDefined(field.Type)) return $"the setting '{field.Key}' has an unknown type";
            if (field.Type == PluginFieldType.Choice && field.Options is not { Count: > 0 }) return $"the setting '{field.Key}' has no options to choose from";
        }

        return null;
    }

    /// <summary>A plugin's message without the secrets it was given, as they are or escaped for a URL. Very short ones would hide half the text.</summary>
    public static string Redact(IReadOnlyList<PluginField> fields, PluginValues values, string message)
    {
        foreach (var field in fields.Where(f => f.Type == PluginFieldType.Secret))
        {
            if (values.Text(field.Key) is not { Length: >= ShortestSecret } secret) continue;
            message = message.Replace(secret, Secrets.Mask, StringComparison.Ordinal).Replace(Uri.EscapeDataString(secret), Secrets.Mask, StringComparison.Ordinal);
        }

        return message;
    }

    /// <summary>A copy for the API: secrets are masked, and so is any text whose field isn't known.</summary>
    public static PluginValues? Hide(IReadOnlyList<PluginField>? fields, PluginValues? values)
    {
        if (values is null) return null;
        var shown = (fields ?? []).Where(f => f.Type != PluginFieldType.Secret).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        return new PluginValues(values.Where(v => values.Has(v.Key)).Select(v => v.Value.ValueKind == JsonValueKind.String && !shown.Contains(v.Key) ? KeyValuePair.Create(v.Key, Mask) : v));
    }

    /// <summary>
    /// The values to use: <paramref name="incoming"/>, cleaned up and with masked secrets filled in from <paramref name="stored"/>. A
    /// secret stays masked when an address changed; the caller must then refuse the request (<see cref="Problem"/>).
    /// </summary>
    public static PluginValues? Restore(IReadOnlyList<PluginField>? fields, PluginValues? incoming, PluginValues? stored)
    {
        if (fields is null) return stored;
        var sameTargets = SameTargets(fields, incoming, stored);
        var result = new PluginValues();
        foreach (var field in fields)
        {
            var source = field.Type == PluginFieldType.Secret && sameTargets && incoming?.Text(field.Key) == Secrets.Mask ? stored : incoming;
            var value = source?.GetValueOrDefault(field.Key) ?? default;
            if ((Clean(field, value) ?? DefaultOf(field)) is { } clean) result[field.Key] = clean;
        }

        return result.Count == 0 ? null : result;
    }

    /// <summary>Every address is the one that was stored, so the stored secrets may be sent to it.</summary>
    public static bool SameTargets(IReadOnlyList<PluginField>? fields, PluginValues? incoming, PluginValues? stored) =>
        fields is null || fields.Where(f => f.Type == PluginFieldType.Url).All(f => Secrets.SameTarget(Address(f, incoming), Address(f, stored)));

    private static string? Address(PluginField field, PluginValues? values) =>
        values?.Text(field.Key) is { } url && !string.IsNullOrWhiteSpace(url) ? url : field.Default;

    private static JsonElement? DefaultOf(PluginField field) =>
        field.Default is { } value && field.Type is PluginFieldType.Text or PluginFieldType.Url or PluginFieldType.Choice ? JsonSerializer.SerializeToElement(value) : null;

    /// <summary>Why the values of <see cref="Restore"/> can't be used, or null. Missing ones are fine: the provider isn't set up yet.</summary>
    public static string? Problem(IReadOnlyList<PluginField>? fields, PluginValues? values)
    {
        if (fields is null || values is null) return null;
        foreach (var field in fields)
        {
            if (values.Has(field.Key) && Problem(field, values[field.Key]) is { } problem) return problem;
        }

        return null;
    }

    private static string? Problem(PluginField field, JsonElement value)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return field.Type switch
        {
            PluginFieldType.Number => value.ValueKind == JsonValueKind.Number ? null : $"{field.Label} must be a number",
            PluginFieldType.Switch => value.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : $"{field.Label} must be on or off",
            PluginFieldType.PathMappings => MappingsProblem(field, value),
            _ when text is null => $"{field.Label} must be a text",
            PluginFieldType.Secret => Secrets.Problem("address", field.Label, text),
            PluginFieldType.Url => IsHttpUrl(text) ? null : $"{field.Label} must be an absolute http(s) URL",
            PluginFieldType.Choice => field.Options?.Any(o => o.Value == text) == true ? null : $"{field.Label} must be one of the options",
            _ => null,
        };
    }

    private static string? MappingsProblem(PluginField field, JsonElement value)
    {
        if (ReadMappings(value) is not { } mappings) return $"{field.Label} must be a list of path mappings";
        if (mappings.Count > MaxPathMappings) return $"Add at most {MaxPathMappings.ToString(CultureInfo.InvariantCulture)} path mappings";
        return mappings.Any(m => string.IsNullOrWhiteSpace(m?.From) || string.IsNullOrWhiteSpace(m.To)) ? "Each path mapping needs both paths" : null;
    }

    internal static List<PathMapping>? ReadMappings(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array) return null;
        try
        {
            return value.Deserialize<List<PathMapping>>(JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Trimmed, except for secrets; null when there is nothing in it.</summary>
    private static JsonElement? Clean(PluginField field, JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (value.ValueKind != JsonValueKind.String) return value;
        var text = value.GetString()!;
        if (string.IsNullOrWhiteSpace(text)) return null;
        return field.Type == PluginFieldType.Secret ? value : JsonSerializer.SerializeToElement(text.Trim());
    }

    private static bool IsHttpUrl(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
