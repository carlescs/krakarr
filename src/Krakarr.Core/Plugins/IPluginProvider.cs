namespace Krakarr.Core.Plugins;

/// <summary>What plugins have in common of which an admin chooses one, with settings of its own.</summary>
public interface IPluginProvider
{
    /// <summary>Identifies the provider in settings: lowercase letters and digits.</summary>
    string Name { get; }
    string DisplayName { get; }

    /// <summary>The settings it asks for.</summary>
    IReadOnlyList<PluginField> Fields => [];

    /// <summary>A sentence about it for the settings page.</summary>
    string? Hint => null;

    /// <summary>Why these settings can't work, beyond what the fields already say; null when they can.</summary>
    string? Problem(PluginValues settings) => null;
}
