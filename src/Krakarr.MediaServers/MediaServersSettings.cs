using Krakarr.Core.Configuration;
using Krakarr.Core.Plugins;

namespace Krakarr.MediaServers;

/// <summary>The media servers in use, by the name of their <see cref="IMediaServer"/>. One stays here while its plugin isn't loaded.</summary>
public sealed record MediaServersSettings : ISettingsSection
{
    public static string SectionKey => "mediaservers";

    public Dictionary<string, MediaServerConnection> Servers { get; init; } = [];
}

/// <summary>A media server Krakarr works with. All but <see cref="Settings"/> is what Krakarr does with it, alike for every server.</summary>
public sealed record MediaServerConnection
{
    /// <summary>How to reach it: the fields its plugin asks for.</summary>
    public PluginValues Settings { get; init; } = [];

    /// <summary>Have it rescan the folders Krakarr changed.</summary>
    public bool RefreshLibrary { get; init; } = true;

    /// <summary>Library paths as Krakarr and as the server see them.</summary>
    public List<PathMapping> PathMappings { get; init; } = [];

    /// <summary>Show what was watched on it.</summary>
    public bool PlayStatus { get; init; }

    /// <summary>The account whose play status is shown to users who have none of their own on it; null shows them none.</summary>
    public string? DefaultAccount { get; init; }
}
