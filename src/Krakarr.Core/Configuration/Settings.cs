using Krakarr.Core.Plugins;

namespace Krakarr.Core.Configuration;

/// <summary>Marker for settings sections persisted as JSON in the settings table.</summary>
public interface ISettingsSection
{
    static abstract string SectionKey { get; }
}

public sealed record GeneralSettings : ISettingsSection
{
    public static string SectionKey => "general";
    public string ApiKey { get; init; } = string.Empty;
    public string InstanceName { get; init; } = "Krakarr";

    /// <summary>Whether the calendar feed accepts the API key as <c>?apikey=</c>. Nothing else ever does.</summary>
    public bool AllowApiKeyInFeedUrl { get; init; } = true;

    /// <summary>
    /// Admins and managers whose password alone signs them in only get a plain user's access, until they set up two-factor
    /// sign-in or turn password sign-in off.
    /// </summary>
    public bool RequireSecondFactorForStaff { get; init; }
}

public sealed record MediaManagementSettings : ISettingsSection
{
    public static string SectionKey => "media";

    public bool RenameFiles { get; init; } = true;
    public string MovieFolderFormat { get; init; } = "{Movie Title} ({Release Year})";
    public string MovieFileFormat { get; init; } = "{Movie Title} ({Release Year}) [{Quality}] [{MediaInfo VideoCodec}]";
    public string SeriesFolderFormat { get; init; } = "{Series Title} ({Series Year})";
    public string SeasonFolderFormat { get; init; } = "Season {Season}";
    public string EpisodeFileFormat { get; init; } = "{Series Title} - S{Season}E{Episode} - {Episode Title} [{Quality}] [{MediaInfo VideoCodec}]";
    /// <summary>Format for series with continuous numbering. Its files must be readable by number again: " - {Absolute Episode}".</summary>
    public string ContinuousEpisodeFileFormat { get; init; } = "{Series Title} - {Absolute Episode} - {Episode Title} [{Quality}] [{MediaInfo VideoCodec}]";
    /// <summary>
    /// Format for series with daily numbering. Its files must be readable by date or number again. The default has both: players
    /// identify episodes by number, and two episodes can air on one day.
    /// </summary>
    public string DailyEpisodeFileFormat { get; init; } = "{Series Title} - {Air Date} - S{Season}E{Episode} - {Episode Title} [{Quality}] [{MediaInfo VideoCodec}]";
    public bool UseHardlinks { get; init; } = true;
    /// <summary>Minimum file size (MB) to consider when picking the main video file of a download.</summary>
    public int MinimumVideoFileSizeMb { get; init; } = 50;
    /// <summary>Folder that deleted and upgraded files are moved to, outside every root folder; empty = delete them right away.</summary>
    public string? RecycleBinPath { get; init; }
    /// <summary>Days a file stays in the recycle bin; 0 = forever.</summary>
    public int RecycleBinCleanupDays { get; init; } = 7;
}

/// <summary>Where series, season and episode metadata comes from. Movies always use TMDB.</summary>
public enum SeriesMetadataSource
{
    Tmdb = 0,
    Tvdb = 1,
}

public sealed record MetadataSettings : ISettingsSection
{
    public static string SectionKey => "metadata";
    /// <summary>TMDB v3 API key or v4 read access token. Used for movies, for series when <see cref="SeriesSource"/> is TMDB, and for Discover recommendations.</summary>
    public string? TmdbApiKey { get; init; }
    public SeriesMetadataSource SeriesSource { get; init; } = SeriesMetadataSource.Tmdb;
    public string? TvdbApiKey { get; init; }
    public string? TvdbPin { get; init; }
    /// <summary>
    /// OMDb API key (omdbapi.com). Optional: adds IMDb, Rotten Tomatoes and Metacritic scores, content ratings, awards, box
    /// office and credits to movies and series, so the library can be sorted and filtered by score.
    /// </summary>
    public string? OmdbApiKey { get; init; }
    /// <summary>
    /// OMDb requests the background refresh may make per day (spread over hourly runs); 0 turns it off. Free keys allow 1,000
    /// a day, and detail pages of titles outside the library use some of them too.
    /// </summary>
    public int OmdbDailyLimit { get; init; } = DefaultOmdbDailyLimit;
    public const int DefaultOmdbDailyLimit = 500;
    public string Language { get; init; } = "en-US";
    /// <summary>Country (ISO 3166-1 alpha-2) whose movie release dates the calendar prefers; empty = earliest worldwide.</summary>
    public string? ReleaseRegion { get; init; }
    /// <summary>
    /// Read scene names and scene season/episode numbering from TheXEM (thexem.info) when series are refreshed. Numbering
    /// applies only with TheTVDB as <see cref="SeriesSource"/>, because XEM maps TheTVDB's order; scene names always help.
    /// </summary>
    public bool SceneMapping { get; init; }

    /// <summary>Replaces masked keys (<see cref="Secrets.Mask"/>) with the stored ones.</summary>
    public MetadataSettings WithSecretsFrom(MetadataSettings stored) => this with
    {
        TmdbApiKey = Secrets.Restore(TmdbApiKey, stored.TmdbApiKey),
        TvdbApiKey = Secrets.Restore(TvdbApiKey, stored.TvdbApiKey),
        TvdbPin = Secrets.Restore(TvdbPin, stored.TvdbPin),
        OmdbApiKey = Secrets.Restore(OmdbApiKey, stored.OmdbApiKey),
    };

    /// <summary>Copy safe to return to the UI.</summary>
    public MetadataSettings Masked() => this with
    {
        TmdbApiKey = Secrets.Hide(TmdbApiKey),
        TvdbApiKey = Secrets.Hide(TvdbApiKey),
        TvdbPin = Secrets.Hide(TvdbPin),
        OmdbApiKey = Secrets.Hide(OmdbApiKey),
    };
}

/// <summary>Audio languages releases must have to be grabbed. Movies and series use these unless they set their own.</summary>
public sealed record LanguageSettings : ISettingsSection
{
    public static string SectionKey => "languages";

    /// <summary>
    /// Wanted audio languages (<see cref="Domain.MediaLanguages"/> codes), most preferred first. Releases in none of them are
    /// rejected, and among acceptable releases an earlier language wins over a better quality. Empty = any language.
    /// </summary>
    public List<string> Preferred { get; init; } = [];

    /// <summary>The languages that apply to an item: its own list when it has one, otherwise <see cref="Preferred"/>.</summary>
    public IReadOnlyList<string> For(IReadOnlyList<string>? itemLanguages) => itemLanguages ?? Preferred;
}

public enum DownloadClientKind
{
    /// <summary>The torrent engine built into Krakarr (MonoTorrent).</summary>
    Embedded = 0,
    /// <summary>An external qBittorrent instance, driven through its WebUI API.</summary>
    QBittorrent = 1,
    /// <summary>Direct HTTP(S) downloads. Always available next to the torrent client, so it can't be selected in settings.</summary>
    Direct = 2,
}

/// <summary>Direct (HTTP) downloads, which work the same whichever torrent client is selected.</summary>
public sealed record DirectDownloadSettings
{
    public const int MaxActiveLimit = 20;

    /// <summary>Direct downloads that run at once; the others wait their turn.</summary>
    public int MaxActive { get; init; } = 3;
    /// <summary>KiB/s for all direct downloads together, 0 = unlimited.</summary>
    public int MaxDownloadRateKiB { get; init; }
}

public sealed record QBittorrentSettings
{
    /// <summary>Placeholder returned instead of the stored password or API key; sending it back keeps the stored value.</summary>
    public const string PasswordMask = Secrets.Mask;

    public string Url { get; init; } = "http://localhost:8080";
    public string? Username { get; init; } = "admin";
    public string? Password { get; init; }
    /// <summary>WebUI API key (qBittorrent 5.2+). When set it is sent as a bearer token and the username/password login is skipped.</summary>
    public string? ApiKey { get; init; }
    /// <summary>Every torrent Krakarr adds gets this tag; only torrents with it are listed or controlled.</summary>
    public string Tag { get; init; } = "krakarr";
    /// <summary>Optional category override; empty keeps Krakarr's per-grab category (movies, manual, ...).</summary>
    public string? Category { get; init; }
    /// <summary>Optional save path passed to qBittorrent; empty uses qBittorrent's default.</summary>
    public string? SavePath { get; init; }
    /// <summary>Remote path mapping: path prefix as qBittorrent sees it ...</summary>
    public string? RemotePathPrefix { get; init; }
    /// <summary>... and the same location as Krakarr sees it.</summary>
    public string? LocalPathPrefix { get; init; }

    /// <summary>True when an API key is configured, so requests use it instead of the cookie login.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsesApiKey => !string.IsNullOrWhiteSpace(ApiKey);

    /// <summary>
    /// Replaces masked secrets (<see cref="PasswordMask"/>) with the stored values, unless <see cref="Url"/> changed
    /// (see <see cref="SecretsProblem"/>).
    /// </summary>
    public QBittorrentSettings WithSecretsFrom(QBittorrentSettings stored) => this with
    {
        Password = Secrets.Restore(Password, stored.Password, Url, stored.Url),
        ApiKey = Secrets.Restore(ApiKey, stored.ApiKey, Url, stored.Url),
    };

    /// <summary>Set when <see cref="WithSecretsFrom"/> kept a mask because the URL changed.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SecretsProblem => Secrets.Problem("qBittorrent URL", "password or API key", Password, ApiKey);

    /// <summary>Copy safe to return to the UI: secrets that are set are replaced by <see cref="PasswordMask"/>.</summary>
    public QBittorrentSettings Masked() => this with
    {
        Password = Secrets.Hide(Password),
        ApiKey = Secrets.Hide(ApiKey),
    };
}

public enum SeedLimitAction
{
    /// <summary>Remove the torrent from the client. Imported media downloads also have their data deleted (the library keeps its copy).</summary>
    Remove = 0,
    /// <summary>Stop (pause) the torrent and keep it in the client.</summary>
    Stop = 1,
}

public sealed record DownloadClientSettings : ISettingsSection
{
    public static string SectionKey => "downloads";
    public DownloadClientKind Client { get; init; } = DownloadClientKind.Embedded;
    public QBittorrentSettings QBittorrent { get; init; } = new();
    public DirectDownloadSettings Direct { get; init; } = new();

    // ---- Seeding policy (applies to every client) ----
    /// <summary>Seeding is done once this ratio is reached (0 = never on ratio).</summary>
    public double SeedRatioLimit { get; init; } = 1.0;
    /// <summary>Seeding is done after this many minutes since completion (0 = never on time).</summary>
    public int SeedTimeLimitMinutes { get; init; }
    /// <summary>What to do with a torrent once its seeding limit is reached (and its media, if any, is imported).</summary>
    public SeedLimitAction SeedLimitAction { get; init; } = SeedLimitAction.Remove;

    // ---- Built-in engine options (ignored when using qBittorrent) ----
    public string? DownloadDirectory { get; init; }
    public int ListenPort { get; init; } = 6881;
    /// <summary>KiB/s, 0 = unlimited.</summary>
    public int MaxDownloadRateKiB { get; init; }
    /// <summary>KiB/s, 0 = unlimited.</summary>
    public int MaxUploadRateKiB { get; init; }
    public int MaxConnections { get; init; } = 200;
    public bool EnableDht { get; init; } = true;
    public bool EnablePortForwarding { get; init; }
}

/// <summary>What to do with PROPER and REPACK releases, which replace a faulty release of the same quality.</summary>
public enum ProperHandling
{
    /// <summary>Prefer them in searches and replace a recent file of the same quality with one.</summary>
    PreferAndUpgrade = 0,
    /// <summary>Prefer them in searches, but never replace a file just for one.</summary>
    PreferOnly = 1,
    /// <summary>Treat them like any other release.</summary>
    Ignore = 2,
}

public sealed record AutomationSettings : ISettingsSection
{
    public static string SectionKey => "automation";
    public int RssSyncIntervalMinutes { get; init; } = 30;
    public bool SearchOnAdd { get; init; } = true;

    /// <summary>How PROPER and REPACK releases are treated.</summary>
    public ProperHandling Propers { get; init; } = ProperHandling.PreferAndUpgrade;

    /// <summary>
    /// After a download fails (bad import, stalled torrent), remove the torrent and its data and search for another
    /// release. The failed release is blocklisted either way.
    /// </summary>
    public bool RedownloadFailed { get; init; } = true;

    /// <summary>Minutes a torrent may look for its metadata (magnet links) before it counts as failed; 0 = never.</summary>
    public int StalledMetadataMinutes { get; init; } = 60;

    /// <summary>Hours a downloading torrent may go without any progress (no seeds) before it counts as failed; 0 = never.</summary>
    public int StalledHours { get; init; } = 24;

    /// <summary>Regularly search the indexers again for missing movies and episodes, a few at a time.</summary>
    public bool BacklogSearchEnabled { get; init; }

    /// <summary>Hours between backlog searches.</summary>
    public int BacklogSearchIntervalHours { get; init; } = 24;
    public const int MaxBacklogSearchIntervalHours = 24 * 365;

    /// <summary>Movies and episodes each backlog search covers, those searched longest ago first.</summary>
    public int BacklogSearchMaxItems { get; init; } = 20;
    public const int MaxBacklogSearchMaxItems = 200;

    /// <summary>Also search for upgrades of files below their quality profile's cutoff.</summary>
    public bool BacklogSearchCutoffUnmet { get; init; } = true;

    /// <summary>Time between backlog searches, or <c>null</c> when they are off.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public TimeSpan? BacklogSearchInterval => BacklogSearchEnabled
        ? TimeSpan.FromHours(Math.Clamp(BacklogSearchIntervalHours, 1, MaxBacklogSearchIntervalHours))
        : null;

    /// <summary>A problem with the settings, or null when they are usable.</summary>
    public string? Validate()
    {
        if (!Enum.IsDefined(Propers)) return "Unknown way to treat propers and repacks";
        if (BacklogSearchIntervalHours is < 1 or > MaxBacklogSearchIntervalHours)
            return $"Backlog search interval must be between 1 and {MaxBacklogSearchIntervalHours} hours";
        if (BacklogSearchMaxItems is < 1 or > MaxBacklogSearchMaxItems)
            return $"Backlog search must cover between 1 and {MaxBacklogSearchMaxItems} titles per run";
        return null;
    }

    /// <summary>Time between RSS syncs, or <c>null</c> when automatic RSS sync is off.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public TimeSpan? RssSyncInterval => RssSyncIntervalMinutes > 0 ? TimeSpan.FromMinutes(RssSyncIntervalMinutes) : null;
}

/// <summary>Internal bookkeeping: when the backlog search last ran, so a restart doesn't run it again early.</summary>
public sealed record BacklogSearchState : ISettingsSection
{
    public static string SectionKey => "backlog-state";
    public DateTimeOffset? LastRun { get; init; }
}

/// <summary>
/// Asks whether to delete movies once they were watched on a media server set up to report play status (Jellyfin,
/// Emby or Plex). The requester and staff are notified; movies nobody requested go to staff only.
/// </summary>
public sealed record WatchedMovieSettings : ISettingsSection
{
    public static string SectionKey => "watched";

    public bool Enabled { get; init; }

    /// <summary>A plain user's "Delete" waits for an admin or manager to confirm it.</summary>
    public bool RequireApproval { get; init; } = true;

    /// <summary>Days "Remind me later" hides the question for.</summary>
    public int RemindAfterDays { get; init; } = 7;

    public const int MaxRemindAfterDays = 365;
}

/// <summary>Scheduled backups of the database, data-protection keys and config files into <c>/config/Backups</c>.</summary>
public sealed record BackupSettings : ISettingsSection
{
    public static string SectionKey => "backup";

    /// <summary>Days between scheduled backups; 0 turns scheduled backups off ("Back up now" still works).</summary>
    public int IntervalDays { get; init; } = 7;

    /// <summary>How many backups to keep (scheduled and manual together); older ones are deleted after each backup.</summary>
    public int RetentionCount { get; init; } = 5;

    /// <summary>Time between scheduled backups, or <c>null</c> when they are off.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public TimeSpan? Interval => IntervalDays > 0 ? TimeSpan.FromDays(IntervalDays) : null;
}

public enum HearingImpairedMode
{
    /// <summary>Use normal subtitles when available, hearing-impaired ones otherwise.</summary>
    PreferNormal = 0,
    /// <summary>Use hearing-impaired subtitles when available.</summary>
    PreferHearingImpaired = 1,
    /// <summary>Never download hearing-impaired subtitles.</summary>
    ExcludeHearingImpaired = 2,
}

public sealed record OpenSubtitlesSettings
{
    public bool Enabled { get; init; } = true;
    /// <summary>Consumer API key from opensubtitles.com.</summary>
    public string? ApiKey { get; init; }
    /// <summary>Optional account; logged-in users get a bigger daily download quota.</summary>
    public string? Username { get; init; }
    public string? Password { get; init; }
}

public sealed record SubdlSettings
{
    public bool Enabled { get; init; } = true;
    /// <summary>API key from subdl.com.</summary>
    public string? ApiKey { get; init; }
}

/// <summary>Gestdown (an Addic7ed proxy): episodes only, no account or API key needed. Off until turned on.</summary>
public sealed record GestdownSettings
{
    public bool Enabled { get; init; }
}

/// <summary>Per-provider subtitle configuration keyed by provider name in <see cref="SubtitleSettings.Providers"/>.</summary>
public sealed record SubtitleProviderSettings
{
    public bool Enabled { get; init; }
    public string? ApiKey { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    /// <summary>What the provider's plugin asks for besides the above, by key.</summary>
    public PluginValues? Values { get; init; }

    /// <param name="extraFields">The fields of <see cref="Values"/>; null while the provider's plugin isn't loaded.</param>
    public SubtitleProviderSettings WithUnmaskedSecrets(SubtitleProviderSettings stored, IReadOnlyList<PluginField>? extraFields)
    {
        var sameTargets = PluginFields.SameTargets(extraFields, Values, stored.Values);
        return this with
        {
            ApiKey = sameTargets ? Secrets.Restore(ApiKey, stored.ApiKey) : ApiKey,
            Password = sameTargets ? Secrets.Restore(Password, stored.Password) : Password,
            Values = PluginFields.Restore(extraFields, Values, stored.Values),
        };
    }

    /// <summary>Why the settings of <see cref="WithUnmaskedSecrets"/> can't be used, or null.</summary>
    public string? Problem(IReadOnlyList<PluginField>? extraFields) =>
        PluginFields.Problem(extraFields, Values) ?? Secrets.Problem("address", "API key", ApiKey) ?? Secrets.Problem("address", "password", Password);

    public SubtitleProviderSettings Masked(IReadOnlyList<PluginField>? extraFields) => this with
    {
        ApiKey = Secrets.Hide(ApiKey),
        Password = Secrets.Hide(Password),
        Values = PluginFields.Hide(extraFields, Values),
    };
}

public sealed record SubtitleSettings : ISettingsSection
{
    public static string SectionKey => "subtitles";

    public bool Enabled { get; init; }
    /// <summary>Wanted languages (ISO 639-1, e.g. "en", "es", "pt-br").</summary>
    public List<string> Languages { get; init; } = ["en"];
    public HearingImpairedMode HearingImpaired { get; init; } = HearingImpairedMode.PreferNormal;
    /// <summary>Minimum match score (0-100) for automatic downloads.</summary>
    public int MinimumScoreMovies { get; init; } = 70;
    public int MinimumScoreEpisodes { get; init; } = 80;
    /// <summary>How often files still missing subtitles are searched again.</summary>
    public int SearchIntervalHours { get; init; } = 24;
    public bool IncludeAiTranslated { get; init; }
    /// <summary>Count subtitle tracks inside the video file (MKV, MP4) as present, so they are not searched again.</summary>
    public bool UseEmbeddedSubtitles { get; init; } = true;
    /// <summary>
    /// For this many days after a subtitle is downloaded, keep looking for a better one while its score is below
    /// <see cref="UpgradeBelowScore"/>, and replace it when one scores higher. 0 = never upgrade automatically.
    /// Subtitles picked by hand or found on disk are never replaced automatically.
    /// </summary>
    public int UpgradeDays { get; init; } = 7;
    public int UpgradeBelowScore { get; init; } = 90;
    public SubtitleSyncSettings Sync { get; init; } = new();
    /// <summary>Provider settings keyed by provider name (e.g. "opensubtitles", "subdl", "yifysubtitles", "subdivx", "subtitulamos", "gestdown").</summary>
    public Dictionary<string, SubtitleProviderSettings> Providers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public OpenSubtitlesSettings OpenSubtitles { get; init; } = new();
    public SubdlSettings Subdl { get; init; } = new();
    public GestdownSettings Gestdown { get; init; } = new();

    /// <summary>Reads a provider's settings, falling back to legacy typed properties for existing configs.</summary>
    public SubtitleProviderSettings GetProvider(string name, bool defaultEnabled = false)
    {
        if (Providers.TryGetValue(name, out var configured)) return configured;
        return name.ToLowerInvariant() switch
        {
            "opensubtitles" => new SubtitleProviderSettings
            {
                Enabled = OpenSubtitles.Enabled,
                ApiKey = OpenSubtitles.ApiKey,
                Username = OpenSubtitles.Username,
                Password = OpenSubtitles.Password,
            },
            "subdl" => new SubtitleProviderSettings
            {
                Enabled = Subdl.Enabled,
                ApiKey = Subdl.ApiKey,
            },
            "gestdown" => new SubtitleProviderSettings
            {
                Enabled = Gestdown.Enabled,
            },
            _ => new SubtitleProviderSettings { Enabled = defaultEnabled },
        };
    }

    /// <summary>Replaces masked secrets (<see cref="Secrets.Mask"/>) with the stored ones.</summary>
    /// <param name="extraFields">The fields a provider declares for its <see cref="SubtitleProviderSettings.Values"/>; null for one that isn't loaded.</param>
    public SubtitleSettings WithUnmaskedSecrets(SubtitleSettings stored, Func<string, IReadOnlyList<PluginField>?> extraFields) => this with
    {
        OpenSubtitles = OpenSubtitles with
        {
            ApiKey = Secrets.Restore(OpenSubtitles.ApiKey, stored.OpenSubtitles.ApiKey),
            Password = Secrets.Restore(OpenSubtitles.Password, stored.OpenSubtitles.Password),
        },
        Subdl = Subdl with { ApiKey = Secrets.Restore(Subdl.ApiKey, stored.Subdl.ApiKey) },
        Providers = MapProviders((name, p) => p.WithUnmaskedSecrets(stored.GetProvider(name), extraFields(name))),
    };

    /// <summary>Copy safe to return to the UI.</summary>
    public SubtitleSettings Masked(Func<string, IReadOnlyList<PluginField>?> extraFields) => this with
    {
        OpenSubtitles = OpenSubtitles with
        {
            ApiKey = Secrets.Hide(OpenSubtitles.ApiKey),
            Password = Secrets.Hide(OpenSubtitles.Password),
        },
        Subdl = Subdl with { ApiKey = Secrets.Hide(Subdl.ApiKey) },
        Providers = MapProviders((name, p) => p.Masked(extraFields(name))),
    };

    private Dictionary<string, SubtitleProviderSettings> MapProviders(Func<string, SubtitleProviderSettings, SubtitleProviderSettings> map) =>
        Providers.ToDictionary(p => p.Key, p => map(p.Key, p.Value), StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Resynchronising subtitles against the video with external tools (alass or ffsubsync, plus ffmpeg to read the
/// audio or a subtitle track inside the video). Every tool is optional; empty paths are looked up on PATH.
/// </summary>
public sealed record SubtitleSyncSettings
{
    /// <summary>Sync newly downloaded subtitles scoring below <see cref="BelowScore"/> automatically.</summary>
    public bool Automatic { get; init; }
    public int BelowScore { get; init; } = 90;
    /// <summary>A sync taking longer than this is stopped.</summary>
    public int TimeoutSeconds { get; init; } = 300;
    public string? AlassPath { get; init; }
    public string? FfsubsyncPath { get; init; }
    public string? FfmpegPath { get; init; }
}

/// <summary>Internal bookkeeping: the language set and providers the subtitle search last ran with.</summary>
public sealed record SubtitleSearchState : ISettingsSection
{
    public static string SectionKey => "subtitles-state";
    public string? LanguagesSignature { get; init; }
    /// <summary>The configured providers; when it changes, files marked "not found" are searched again.</summary>
    public string? ProvidersSignature { get; init; }
}

/// <summary>Optional Jellyfin server; when set, downloaded movies and series link to their Jellyfin page and Jellyfin rescans changed folders.</summary>
public sealed record JellyfinSettings : ISettingsSection
{
    /// <summary>Placeholder returned instead of the stored API key; sending it back keeps the stored value.</summary>
    public const string ApiKeyMask = Secrets.Mask;
    public static string SectionKey => "jellyfin";

    /// <summary>Address Krakarr uses to reach Jellyfin (e.g. http://jellyfin:8096). Empty = integration off.</summary>
    public string? Url { get; init; }
    /// <summary>API key from Jellyfin → Dashboard → API Keys.</summary>
    public string? ApiKey { get; init; }
    /// <summary>Address the browser opens, when it differs from <see cref="Url"/> (e.g. https://jellyfin.example.com).</summary>
    public string? PublicUrl { get; init; }
    /// <summary>Ask Jellyfin to rescan a folder right after Krakarr imports, renames or deletes files in it.</summary>
    public bool RefreshLibrary { get; init; } = true;
    /// <summary>Translate Krakarr's library paths to the paths Jellyfin sees, when they differ.</summary>
    public List<PathMapping> PathMappings { get; init; } = [];
    /// <summary>
    /// Default Jellyfin user whose watched state and progress Krakarr shows, for Krakarr users with no linked Jellyfin
    /// account and none of the same name (see <c>User.JellyfinUserId</c>). Empty = not shown to them.
    /// </summary>
    public string? PlayStatusUserId { get; init; }

    /// <summary>Replaces a masked API key with the stored one, unless <see cref="Url"/> changed (see <see cref="SecretsProblem"/>).</summary>
    public JellyfinSettings WithSecretsFrom(JellyfinSettings stored) => this with { ApiKey = Secrets.Restore(ApiKey, stored.ApiKey, Url, stored.Url) };

    /// <summary>Set when <see cref="WithSecretsFrom"/> kept the mask because the URL changed.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SecretsProblem => Secrets.Problem("Jellyfin URL", "API key", ApiKey);

    /// <summary>Copy safe to return to the UI.</summary>
    public JellyfinSettings Masked() => this with { ApiKey = Secrets.Hide(ApiKey) };

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(ApiKey);
}

/// <summary>
/// A library path as Krakarr sees it (<see cref="From"/>) and the same folder as a media server sees it (<see cref="To"/>),
/// e.g. <c>/data/movies</c> → <c>/media/movies</c> or <c>D:\Movies</c>.
/// </summary>
public sealed record PathMapping
{
    public string? From { get; init; }
    public string? To { get; init; }
}

/// <summary>Optional Emby server, asked to rescan library folders after imports, renames and deletes.</summary>
public sealed record EmbySettings : ISettingsSection
{
    /// <summary>Placeholder returned instead of the stored API key; sending it back keeps the stored value.</summary>
    public const string ApiKeyMask = Secrets.Mask;
    public static string SectionKey => "emby";

    /// <summary>Address Krakarr uses to reach Emby (e.g. http://emby:8096). Empty = integration off.</summary>
    public string? Url { get; init; }
    /// <summary>API key from Emby → Settings → Advanced → API Keys.</summary>
    public string? ApiKey { get; init; }
    public List<PathMapping> PathMappings { get; init; } = [];
    /// <summary>Default Emby user for Krakarr users with no linked Emby account and none of the same name. Empty = not shown to them.</summary>
    public string? PlayStatusUserId { get; init; }

    /// <summary>Replaces a masked API key with the stored one, unless <see cref="Url"/> changed (see <see cref="SecretsProblem"/>).</summary>
    public EmbySettings WithSecretsFrom(EmbySettings stored) => this with { ApiKey = Secrets.Restore(ApiKey, stored.ApiKey, Url, stored.Url) };

    /// <summary>Set when <see cref="WithSecretsFrom"/> kept the mask because the URL changed.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SecretsProblem => Secrets.Problem("Emby URL", "API key", ApiKey);

    /// <summary>Copy safe to return to the UI.</summary>
    public EmbySettings Masked() => this with { ApiKey = Secrets.Hide(ApiKey) };

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(ApiKey);
}

/// <summary>Optional Plex Media Server, asked to rescan the affected library section after imports, renames and deletes.</summary>
public sealed record PlexSettings : ISettingsSection
{
    /// <summary>Placeholder returned instead of the stored token; sending it back keeps the stored value.</summary>
    public const string TokenMask = Secrets.Mask;
    public static string SectionKey => "plex";

    /// <summary>Address Krakarr uses to reach Plex (e.g. http://plex:32400). Empty = integration off.</summary>
    public string? Url { get; init; }
    /// <summary>An <c>X-Plex-Token</c> of the server owner.</summary>
    public string? Token { get; init; }
    public List<PathMapping> PathMappings { get; init; } = [];
    /// <summary>Show the token owner's watched state and progress on titles and episodes.</summary>
    public bool PlayStatus { get; init; }

    /// <summary>Replaces a masked token with the stored one, unless <see cref="Url"/> changed (see <see cref="SecretsProblem"/>).</summary>
    public PlexSettings WithSecretsFrom(PlexSettings stored) => this with { Token = Secrets.Restore(Token, stored.Token, Url, stored.Url) };

    /// <summary>Set when <see cref="WithSecretsFrom"/> kept the mask because the URL changed.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SecretsProblem => Secrets.Problem("Plex URL", "token", Token);

    /// <summary>Copy safe to return to the UI.</summary>
    public PlexSettings Masked() => this with { Token = Secrets.Hide(Token) };

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(Token);
}

/// <summary>Transport of the OTLP exporter.</summary>
public enum OtlpProtocol
{
    /// <summary>OTLP over gRPC, usually port 4317.</summary>
    Grpc = 0,
    /// <summary>OTLP over HTTP with protobuf payloads, usually port 4318.</summary>
    HttpProtobuf = 1,
}

/// <summary>
/// Optional OpenTelemetry export (traces, metrics, logs) to an OTLP endpoint such as the OpenTelemetry Collector,
/// Grafana Alloy, Jaeger, Tempo, SigNoz or Aspire Dashboard. Changes apply without a restart.
/// </summary>
public sealed record TelemetrySettings : ISettingsSection
{
    /// <summary>Placeholder returned instead of the stored headers; sending it back keeps the stored value.</summary>
    public const string HeadersMask = Secrets.Mask;
    public static string SectionKey => "telemetry";

    public bool Enabled { get; init; }
    /// <summary>
    /// OTLP endpoint, e.g. http://otel-collector:4317 (gRPC) or http://otel-collector:4318 (HTTP). For HTTP the
    /// per-signal paths (/v1/traces, /v1/metrics, /v1/logs) are added. Empty = OTEL_EXPORTER_OTLP_ENDPOINT or the default.
    /// </summary>
    public string? Endpoint { get; init; } = "http://localhost:4317";
    public OtlpProtocol Protocol { get; init; } = OtlpProtocol.Grpc;
    /// <summary>Extra request headers, e.g. for authentication: <c>Authorization=Bearer abc,X-Scope-OrgID=home</c>.</summary>
    public string? Headers { get; init; }
    /// <summary>The <c>service.name</c> resource attribute.</summary>
    public string ServiceName { get; init; } = "krakarr";
    /// <summary>Extra resource attributes, e.g. <c>deployment.environment=home,host.name=nas</c>.</summary>
    public string? ResourceAttributes { get; init; }

    public bool ExportTraces { get; init; } = true;
    public bool ExportMetrics { get; init; } = true;
    public bool ExportLogs { get; init; }

    /// <summary>Fraction of traces kept (0-1). Child spans follow their parent's decision.</summary>
    public double TraceSampleRatio { get; init; } = 1.0;
    /// <summary>How often metrics are exported.</summary>
    public int MetricExportIntervalSeconds { get; init; } = 60;
    /// <summary>How often library totals (movies, series, episodes, sizes) are recounted for the library gauges.</summary>
    public int LibraryStatsIntervalMinutes { get; init; } = 5;

    /// <summary>Parses <c>key=value,key2=value2</c> (the OTEL_EXPORTER_OTLP_HEADERS / OTEL_RESOURCE_ATTRIBUTES format).</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> ParsePairs(string? value)
    {
        var result = new List<KeyValuePair<string, string>>();
        if (string.IsNullOrWhiteSpace(value)) return result;
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) throw new FormatException($"'{part}' is not a key=value pair");
            result.Add(new(Uri.UnescapeDataString(part[..eq].Trim()), Uri.UnescapeDataString(part[(eq + 1)..].Trim())));
        }

        return result;
    }

    /// <summary>A problem with the settings, or null when they are usable.</summary>
    public string? Validate()
    {
        if (!IsEmptyOrHttpUrl(Endpoint)) return "Endpoint must be an absolute http(s) URL, e.g. http://otel-collector:4317";
        if (string.IsNullOrWhiteSpace(ServiceName)) return "Service name is required";
        if (TraceSampleRatio is < 0 or > 1 || double.IsNaN(TraceSampleRatio)) return "Trace sample ratio must be between 0 and 1";
        if (MetricExportIntervalSeconds is < 5 or > 3600) return "Metric export interval must be between 5 and 3600 seconds";
        if (LibraryStatsIntervalMinutes is < 1 or > 1440) return "Library stats interval must be between 1 and 1440 minutes";
        return (Headers == HeadersMask ? null : PairsError(Headers, "Headers")) ?? PairsError(ResourceAttributes, "Resource attributes");
    }

    private static bool IsEmptyOrHttpUrl(string? value) =>
        string.IsNullOrWhiteSpace(value)
        || (Uri.TryCreate(value.Trim(), UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps));

    /// <summary>Null when <paramref name="value"/> parses as key=value pairs, else the parse error prefixed with <paramref name="label"/>.</summary>
    private static string? PairsError(string? value, string label)
    {
        try
        {
            ParsePairs(value);
            return null;
        }
        catch (FormatException ex)
        {
            return $"{label}: {ex.Message}";
        }
    }
}
