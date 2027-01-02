using Krakarr.Core.Plugins;

namespace Krakarr.Plugins;

/// <summary>A provider to choose in the settings.</summary>
/// <param name="Name">What the setting stores.</param>
/// <param name="Available">False while its plugin isn't loaded.</param>
/// <param name="BuiltIn">Not a plugin: part of Krakarr, or none at all.</param>
public sealed record PluginOption(string Name, string DisplayName, string? Hint, bool Available, bool BuiltIn, IReadOnlyList<PluginField> Fields);

/// <summary>
/// A setting that names one provider of a kind, next to what was entered for each (by name), and the rules for both. Providers come
/// and go with their plugins, so look them up each time.
/// </summary>
public abstract class PluginChoice<TProvider> where TProvider : class
{
    /// <summary>The providers loaded right now.</summary>
    public abstract IReadOnlyList<TProvider> Providers { get; }

    /// <summary>What is chosen when no plugin is.</summary>
    protected abstract PluginOption Default { get; }

    /// <summary>The kind in a sentence: "There is no {Label} 'x' to choose".</summary>
    protected abstract string Label { get; }

    protected abstract PluginOption Describe(TProvider provider);

    /// <summary>What the provider itself has against these settings.</summary>
    protected abstract string? ProblemOf(TProvider provider, PluginValues settings);

    /// <summary>The provider with this name; null while its plugin isn't loaded.</summary>
    public TProvider? Find(string name) => Providers.FirstOrDefault(p => string.Equals(Describe(p).Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The default, the loaded providers, and the selected one when it isn't loaded.</summary>
    public IReadOnlyList<PluginOption> List(string selected)
    {
        List<PluginOption> list = [Default, .. Providers.Select(Describe).OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)];
        if (!list.Exists(p => p.Name == selected)) list.Add(new(selected, selected, null, false, false, []));
        return list;
    }

    /// <summary>Why <paramref name="provider"/> can't be used with these settings, or null.</summary>
    public string? SetupProblem(TProvider provider, PluginValues settings)
    {
        var option = Describe(provider);
        if (PluginFields.Problem(option.Fields, settings) is { } problem) return problem;
        var missing = option.Fields.FirstOrDefault(f => f.Required && !settings.Has(f.Key));
        return missing is null ? ProblemOf(provider, settings) : $"{option.DisplayName} needs: {missing.Label}";
    }

    /// <summary>A copy for the API, without secrets.</summary>
    public Dictionary<string, PluginValues> Hide(Dictionary<string, PluginValues> values) =>
        values.ToDictionary(v => v.Key, v => PluginFields.Hide(Find(v.Key) is { } provider ? Describe(provider).Fields : null, v.Value) ?? []);

    /// <summary>The name to store for what was sent.</summary>
    public string Selected(string? incoming) => string.IsNullOrWhiteSpace(incoming) ? Default.Name : incoming.Trim().ToLowerInvariant();

    /// <summary>
    /// The settings to use: <paramref name="incoming"/>, with masked secrets filled in from <paramref name="stored"/>. What was entered
    /// for a provider whose plugin isn't loaded stays as it is.
    /// </summary>
    /// <param name="selected">What <see cref="Selected"/> returned.</param>
    public Dictionary<string, PluginValues> Restore(string selected, Dictionary<string, PluginValues>? incoming, Dictionary<string, PluginValues> stored)
    {
        var values = stored.Where(s => Find(s.Key) is null).ToDictionary();
        foreach (var (key, entered) in incoming ?? [])
        {
            if (Find(key) is not { } provider) continue;
            var option = Describe(provider);
            values[option.Name] = PluginFields.Restore(option.Fields, entered, stored.GetValueOrDefault(option.Name)) ?? [];
        }

        // Also for a provider that asks for nothing: it can stay selected while its plugin isn't loaded.
        if (Find(selected) is { } chosen) values.TryAdd(Describe(chosen).Name, []);
        return values;
    }

    /// <summary>Why the result of <see cref="Restore"/> can't be saved, or null. Only the selected provider has to be set up completely.</summary>
    public string? Problem(string selected, Dictionary<string, PluginValues> values)
    {
        foreach (var (name, entered) in values)
        {
            if (Find(name) is { } provider && Describe(provider) is var option && PluginFields.Problem(option.Fields, entered) is { } problem)
                return $"{option.DisplayName}: {problem}";
        }

        if (selected == Default.Name) return null;
        if (Find(selected) is { } chosen) return SetupProblem(chosen, values.GetValueOrDefault(selected) ?? []);

        // Other settings can still be saved while the plugin of the selected provider isn't loaded.
        return values.ContainsKey(selected) ? null : $"There is no {Label} '{selected}' to choose";
    }
}

/// <summary>A choice among plugins that can be left off, which the setting stores as an empty name.</summary>
public abstract class OptionalPluginChoice<TProvider> : PluginChoice<TProvider> where TProvider : class, IPluginProvider
{
    protected override PluginOption Default { get; } = new(string.Empty, "Off", null, true, true, []);

    protected override PluginOption Describe(TProvider provider) => new(provider.Name, provider.DisplayName, provider.Hint, true, false, provider.Fields);

    protected override string? ProblemOf(TProvider provider, PluginValues settings) => provider.Problem(settings);
}
