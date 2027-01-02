using Krakarr.Core.Files;

namespace Krakarr.Core.Configuration;

/// <summary>Well-known filesystem locations, resolved at startup.</summary>
public sealed class KrakarrPaths
{
    private ProtectedPaths? _protected;

    public required string ConfigDirectory { get; init; }
    public required string DefaultDownloadDirectory { get; init; }

    public string TorrentCacheDirectory => Path.Combine(ConfigDirectory, "torrent-cache");
    public string TorrentFilesDirectory => Path.Combine(ConfigDirectory, "torrents");
    public string LogsDirectory => Path.Combine(ConfigDirectory, "logs");
    public string BackupsDirectory => Path.Combine(ConfigDirectory, "Backups");
    /// <summary>Subtitle providers added as DLLs. Code in here runs with Krakarr's rights.</summary>
    public string SubtitlePluginsDirectory => Path.Combine(ConfigDirectory, "plugins", "subtitles");
    /// <summary>The subtitle providers Krakarr comes with, as plugins next to the application.</summary>
    public string BundledSubtitlePluginsDirectory { get; init; } = Path.Combine(AppContext.BaseDirectory, "plugins", "subtitles");
    /// <summary>ASP.NET Core data-protection keys (cookies, protected secrets).</summary>
    public string KeysDirectory => Path.Combine(ConfigDirectory, "keys");
    /// <summary>Optional bootstrap configuration (port, database, URL base); environment variables win over it.</summary>
    public string ConfigFile => Path.Combine(ConfigDirectory, "config.json");
    /// <summary>Locked by the running instance (see <see cref="Hosting.InstanceLease"/>).</summary>
    public string InstanceLockFile => Path.Combine(ConfigDirectory, "instance.lock");
    /// <summary>A validated backup waiting to be restored on the next start.</summary>
    public string PendingRestoreFile => Path.Combine(ConfigDirectory, "restore-pending.zip");
    /// <summary>A switch to another database, carried out on the next start.</summary>
    public string PendingDatabaseSwitchFile => Path.Combine(ConfigDirectory, "database-switch.json");
    /// <summary>The SQLite file Krakarr used before switching database, until it's deleted.</summary>
    public string OldDatabaseFile => Path.Combine(ConfigDirectory, "database-old.json");

    /// <summary>Folders requests may not read or write, the config directory first of all.</summary>
    public ProtectedPaths Protected => _protected ??= new ProtectedPaths(this);

    public void EnsureCreated()
    {
        Directory.CreateDirectory(ConfigDirectory);
        Directory.CreateDirectory(TorrentCacheDirectory);
        Directory.CreateDirectory(TorrentFilesDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(BackupsDirectory);
        try
        {
            Directory.CreateDirectory(DefaultDownloadDirectory);
        }
        catch (UnauthorizedAccessException)
        {
            // Download dir may be a mount we can't create; surfaced later when used.
        }

        try
        {
            Directory.CreateDirectory(SubtitlePluginsDirectory);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Mounted read-only, as it should be when there are plugins; without the folder there are none.
        }
    }
}
