using Krakarr.Core.Configuration;
using Krakarr.Core.Plugins;

namespace Krakarr.Subtitles.Plugins;

/// <summary>Turns what subtitle providers declare into the fields every kind of plugin has.</summary>
internal static class SubtitleProviderFields
{
    /// <summary>Kept in properties of <see cref="SubtitleProviderSettings"/>; any other is stored in its <see cref="SubtitleProviderSettings.Values"/>.</summary>
    private static readonly string[] Standard = ["apiKey", "username", "password"];

    public static bool IsStandard(string key) => Standard.Contains(key);

    public static IReadOnlyList<PluginField> Of(SubtitleProviderDescriptor descriptor) => (descriptor.Fields ?? []).Select(f => new PluginField
    {
        Key = f.Key,
        Label = f.Label,
        Type = TypeOf(f),
        Hint = f.Hint,
        Placeholder = f.Placeholder,
        Required = f.Required,
        Options = f.Options?.ToList(),
    }).ToList();

    private static PluginFieldType TypeOf(SubtitleProviderField field)
    {
        if (string.Equals(field.Type, "password", StringComparison.OrdinalIgnoreCase)) return PluginFieldType.Secret;
        if (IsStandard(field.Key)) return PluginFieldType.Text; // any other type was always shown as text
        return Enum.TryParse<PluginFieldType>(field.Type, ignoreCase: true, out var type) ? type : (PluginFieldType)(-1);
    }
}
