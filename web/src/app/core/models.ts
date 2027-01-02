export type MediaType = 'Movie' | 'Series';
export type DownloadState = 'Queued' | 'FetchingMetadata' | 'Downloading' | 'Paused' | 'Seeding' | 'Completed' | 'Error';
export type MovieStatus = 'Announced' | 'InCinemas' | 'Released';
export type MinimumAvailability = 'Announced' | 'InCinemas' | 'Released';
export type ReleaseDateType = 'Theatrical' | 'Digital' | 'Physical';
export type HistoryEventType = 'Grabbed' | 'DownloadFailed' | 'Imported' | 'FileDeleted' | 'SubtitleDownloaded' | 'Renamed';
export type CommandStatus = 'Queued' | 'Running' | 'Completed' | 'Failed';
export type SearchType = 'Generic' | 'Movie' | 'Tv';

export type UserRole = 'Admin' | 'Manager' | 'User';
/** `secondFactorRequired`: the user is staff, but only has a plain user's `role` until they set up a second factor. */
export interface AuthStatus { setupRequired: boolean; authenticated: boolean; username?: string; role?: UserRole | null; secondFactorRequired?: boolean; }
export interface UserAccount { id: number; username: string; role: UserRole; createdAt: string; mediaServerAccounts?: Record<string, string>; twoFactorEnabled?: boolean; passwordSignInDisabled?: boolean; }
/** The signed-in user's own two-factor sign-in. */
export interface TwoFactorStatus { enabled: boolean; enabledAt: string | null; recoveryCodesLeft: number; }
/** A key for the authenticator app, not in use until a code is sent back with `token`. `qr.path` is an SVG path in a `size` × `size` view box. */
export interface TwoFactorSetup { key: string; uri: string; qr: { size: number; path: string }; token: string; }
/** Confirms a change with the password or an authenticator/recovery code. */
export type TwoFactorConfirmation = { currentPassword: string } | { code: string };
/** Media server accounts Krakarr users can be linked to; null when that server isn't set up or can't be reached. */
export interface MediaServerAccounts { server: string; displayName: string; accounts: MediaServerUser[]; }

export interface Quality { id: number; name: string; source: string; resolution: number; weight: number; }

export interface QualityProfile {
  id: number; name: string; allowedQualityIds: number[]; cutoffQualityId: number;
  upgradeAllowed: boolean; minSizeMb: number; maxSizeMb: number;
  /** Score each custom format adds to a matching release (unlisted formats score 0). */
  formatScores: ProfileFormatScore[];
  /** Releases scoring below this are rejected. */
  minFormatScore: number;
  /** "Upgrade until": stop upgrading once a file reaches this score (and the quality cutoff). */
  cutoffFormatScore: number;
}

export interface ProfileFormatScore { formatId: number; score: number; }

export type NotificationEvent = 'Grabbed' | 'Imported' | 'Upgraded' | 'Failed' | 'SubtitleDownloaded';

/** Someone to tell about downloads, through the service named `type`. Secrets in `settings` are masked once saved. */
export interface NotificationAgent {
  id: number; name: string; type: string; enabled: boolean; events: NotificationEvent[]; settings: Record<string, unknown>;
}
/** A kind of service an agent can use, from a plugin. */
export interface NotificationService { name: string; displayName: string; hint?: string | null; fields: PluginField[]; }
export interface NotificationTestResult { success: boolean; message: string; }

export type CustomFormatCondition =
  | 'ReleaseTitle' | 'ReleaseGroup' | 'Edition' | 'Language' | 'Source' | 'Resolution' | 'QualityModifier' | 'Size'
  | 'Indexer' | 'Hdr' | 'VideoCodec' | 'Audio' | 'StreamingService' | 'ReleaseType' | 'Flag';

export interface CustomFormatSpecification {
  name: string; condition: CustomFormatCondition; value: string;
  /** Size conditions, in GB (0 = no limit). */
  min: number; max: number;
  /** Language conditions: any language other than `value`. */
  exceptLanguage: boolean;
  negate: boolean; required: boolean;
}

export interface CustomFormat { id: number; name: string; specifications: CustomFormatSpecification[]; }

/** A condition and the values it accepts (empty: regex, or a size range). */
export interface CustomFormatSchema { condition: CustomFormatCondition; values: string[]; }

export type CustomFormatApp = 'Radarr' | 'Sonarr';
export interface CustomFormatImportResult { created: number; updated: number; warnings: string[]; }
export interface CustomFormatTestResult {
  quality: string; releaseGroup?: string | null; hdr: string[]; videoCodec?: string | null; audio: string[]; audioChannels?: string | null;
  editions: string[]; streamingService?: string | null; languages: string[]; flags: string[]; formats: { id: number; name: string }[];
}

export interface RootFolder { id: number; path: string; mediaType: MediaType; libraryId: number; accessible: boolean; freeSpace?: number; }

/** A section of the library with its own navigation entry, icon and root folders. Holds movies or series. */
export interface Library {
  id: number; name: string; mediaType: MediaType; icon: string; sortOrder: number;
  /** Series libraries: how releases number its series' episodes, unless a series sets its own. */
  defaultNumbering: LibraryNumbering;
  /** Indexer categories searched on top of each indexer's movie or TV ones (e.g. 5070 TV/Anime). */
  searchCategories: number[];
  /** Quality profile preselected when adding to this library; null = the first one. */
  defaultQualityProfileId: number | null;
  /** Series libraries: episodes monitored by default when adding a series. */
  defaultMonitor: MonitorMode;
  /** Titles in it; its type can only change while this is 0. */
  itemCount: number;
  rootFolderIds: number[];
}
export type LibraryNumbering = Exclude<EpisodeNumbering, 'Library'>;
export interface SaveLibrary {
  name: string; mediaType: MediaType; icon: string; defaultNumbering: LibraryNumbering; searchCategories: number[];
  defaultQualityProfileId: number | null; defaultMonitor: MonitorMode;
}

export interface Indexer {
  id: number; name: string;
  /** Name of its type. Its plugin isn't loaded when it isn't one of `IndexerType`s. */
  type: string;
  settings: Record<string, unknown>;
  movieCategories: number[]; tvCategories: number[]; enabled: boolean; enableRss: boolean; priority: number; minimumSeeders: number;
  /** Audio language assumed for untagged releases from this indexer; null = English. */
  defaultLanguage?: string | null;
  /** Ratio and minutes its torrents seed for; 0 = no limit, null = the download client's setting. */
  seedRatio?: number | null; seedTimeMinutes?: number | null;
}

/** A type of indexer that can be added, each from a plugin. */
export interface IndexerType { name: string; displayName: string; hint?: string | null; fields: PluginField[]; }

/** An indexer that failed its last query; searches skip it until `disabledUntil`. */
export interface IndexerStatus {
  indexerId: number; indexerName: string; failures: number; disabledUntil: string; lastFailure: string; lastError: string;
}

/** An enabled indexer that manual search can target. */
export interface SearchIndexer { id: number; name: string; }

export interface IndexerCapabilities {
  searchAvailable: boolean; movieSearchAvailable: boolean; movieSearchParams: string[];
  tvSearchAvailable: boolean; tvSearchParams: string[]; categories: IndexerCategory[];
}

export interface IndexerCategory { id: number; name: string; parentId?: number | null; }
export interface IndexerTestResult { success: boolean; message?: string; capabilities?: IndexerCapabilities; }
/** An indexer configured in Prowlarr; `existingId` is the Krakarr indexer it was imported as before. */
export interface ProwlarrIndexer { id: number; name: string; protocol: string; supported: boolean; enabled: boolean; priority: number; existingId?: number | null; }
export interface ProwlarrListResult { success: boolean; message?: string | null; indexers: ProwlarrIndexer[]; }
export interface ProwlarrImportResult { added: number; updated: number; }
export interface IndexerError { indexerId: number; indexerName: string; message: string; }

/** `Skipped`: not queried because it keeps failing (it backs off; see the Indexers page). */
export type IndexerQueryState = 'Pending' | 'Done' | 'Failed' | 'Skipped';
/** How one indexer's query in a search stands: `releases` once done, `message` when it failed, `seconds` once finished. */
export interface IndexerQueryStatus {
  indexerId: number; indexerName: string; state: IndexerQueryState; releases?: number | null; message?: string | null; seconds?: number | null;
}
/**
 * One line of a streamed interactive search: first `indexers` (all pending), then `releases` each time an indexer
 * answers (its new rows, replacing the rows whose release guids are in `replaced`), and last `done` with the final
 * statuses and every row's release guid in rank order.
 */
export interface SearchStreamEvent<T> {
  type: 'indexers' | 'releases' | 'done';
  indexers?: IndexerQueryStatus[] | null; indexer?: IndexerQueryStatus | null; releases?: T[] | null; replaced?: string[] | null; order?: string[] | null;
}

export interface ReleaseInfo {
  title: string; guid: string; /** Stands for the links, which may hold secrets; sent back to grab. */ linkToken?: string; infoHash?: string; infoUrl?: string;
  size: number; seeders?: number; peers?: number; publishDate?: string; imdbId?: number; tmdbId?: number; tvdbId?: number;
  categories: number[]; indexerId: number; indexerName: string; indexerPriority: number;
  languages?: string[]; indexerLanguage?: string | null;
}

export interface SearchResult { release: ReleaseInfo; quality: string; parsedTitle?: string; parsedYear?: number; }
export interface ReleaseDecision {
  release: ReleaseInfo; quality: string; qualityWeight: number; approved: boolean; rejections: string[]; languages: string[];
  /** Custom formats the release matches, and the quality profile's score for them. */
  customFormats: string[]; customFormatScore: number;
}

/** What the file's own headers say (GET movie, GET series/{id}/episodefiles/{fileId}/mediainfo). */
export interface MediaInfo {
  durationSeconds?: number | null; videoCodec?: string | null; width: number; height: number; resolution?: string | null;
  bitDepth?: number | null; dynamicRange?: string | null;
  audio: { codec?: string | null; channels?: string | null; language?: string | null; languageName?: string | null }[];
  /** Too short for the runtime, mislabelled resolution, audio in none of the wanted languages. */
  warnings: string[];
}

export interface MovieFile { id: number; relativePath: string; size: number; quality: string; releaseGroup?: string; dateAdded: string; mediaInfo?: MediaInfo | null; }

export interface ReleaseDateRef { date: string; country: string; }
/** A release type's date in the configured region and the earliest worldwide. */
export interface MovieRelease { type: ReleaseDateType; region?: ReleaseDateRef | null; earliest?: ReleaseDateRef | null; }

export interface Movie {
  id: number; tmdbId: number; imdbId?: string; title: string; originalTitle?: string; year: number; overview?: string;
  posterUrl?: string; fanartUrl?: string; runtime: number; status: MovieStatus; monitored: boolean; qualityProfileId: number;
  path: string; libraryId: number; added: string; hasFile: boolean; movieFile?: MovieFile; downloadProgress?: number;
  inCinemas?: string | null; digitalRelease?: string | null; physicalRelease?: string | null;
  releases: MovieRelease[]; releaseRegion?: string | null; minimumAvailability: MinimumAvailability; isAvailable: boolean;
  collectionId?: number | null;
  /** Wanted audio languages for this movie; null = the global default. */
  languages?: string[] | null;
  /** Scores and facts from the ratings provider as last stored; null until it has been asked. */
  omdb?: OmdbInfo | null;
}

/** Row of the movie grid (GET /movies). */
export interface MovieListItem {
  id: number; title: string; year: number; posterUrl?: string | null; monitored: boolean; hasFile: boolean;
  quality?: string | null; downloadProgress?: number | null; collectionId?: number | null;
  imdbRating?: number | null; rottenTomatoes?: number | null;
  /** Reached its minimum availability: without a file it is missing, otherwise not released yet. */
  isAvailable?: boolean;
}
/** Summary of one collection section (or "Other movies") matching the current movie list filter. */
export interface MovieCollectionGroup { key: string; collectionId: number | null; title: string; count: number; downloaded: number; }
export type MovieFilter = 'all' | 'following' | 'missing' | 'unreleased' | 'downloading' | 'downloaded' | 'unmonitored';
export type MovieGrouping = 'none' | 'collection';
export type MovieSortKey = 'title' | 'year' | 'status' | 'imdb' | 'tomatoes';
export interface MovieListQuery {
  /** Only the movies of this library. */
  library?: number;
  page?: number; pageSize?: number; q?: string; filter?: MovieFilter; sort?: MovieSortKey; desc?: boolean; groupBy?: MovieGrouping;
  /** Minimum IMDb rating (from the ratings provider); unrated titles don't match. */
  minRating?: number;
}
/** One page of the movie library list (GET /movies). */
export interface MovieListPage {
  items: MovieListItem[]; page: number; pageSize: number; total: number; libraryTotal: number; groups?: MovieCollectionGroup[] | null;
}
/** Outcome of a bulk action: how many titles it applied to, and why it couldn't for the rest. */
export interface BulkResult { affected: number; errors: string[]; }
/** A TMDB collection ("The Lord of the Rings Collection") with at least one movie in the library. */
export interface MovieCollection { id: number; tmdbId: number; name: string; posterUrl?: string | null; }
/** Collection card (GET /movies/collections): its library movies matching the list filter, and how many are downloaded. */
export interface MovieCollectionSummary extends MovieCollection { count: number; downloaded: number; }
/** A collection with its library movies in release order (GET /movies/collections/{id}). */
export interface MovieCollectionDetails extends MovieCollection { fanartUrl?: string | null; movies: MovieListItem[]; }

export type CalendarEntryKind = 'Movie' | 'Episode';
export interface CalendarEntry {
  kind: CalendarEntryKind; date: string;
  releaseType?: ReleaseDateType | null; country?: string | null; isRegionDate: boolean; earliestDate?: string | null; earliestCountry?: string | null;
  movieId?: number | null; seriesId?: number | null; episodeId?: number | null;
  title: string; year: number; episodeTitle?: string | null; seasonNumber?: number | null; episodeNumber?: number | null;
  network?: string | null; posterUrl?: string | null; overview?: string | null; runtime: number;
  monitored: boolean; hasFile: boolean; downloading: boolean;
}

export interface MovieLookup {
  tmdbId: number; imdbId?: string; title: string; originalTitle?: string; year: number; overview?: string;
  posterUrl?: string; fanartUrl?: string; runtime: number; status?: string; rating?: number; movieId?: number;
}

export interface SeriesLookup {
  tmdbId?: number; tvdbId?: number; title: string; year: number; overview?: string; posterUrl?: string; network?: string; status?: string; rating?: number; seriesId?: number;
}

export type MovieDiscoverList = 'trending' | 'popular' | 'upcoming' | 'top-rated' | 'now-playing';
export type SeriesDiscoverList = 'trending' | 'popular' | 'upcoming' | 'top-rated' | 'airing-today';
export interface DiscoverPage<T> { results: T[]; page: number; totalPages: number; }
/** A movie or show from a discovery list, recommendations or similar titles. */
export type DiscoverItem = { kind: 'movie'; item: MovieLookup } | { kind: 'series'; item: SeriesLookup };

export interface CastMember { tmdbId: number; name: string; character?: string; profileUrl?: string; episodes?: number; }
export interface CrewMember { tmdbId: number; name: string; jobs: string; profileUrl?: string; }
export interface Credits { cast: CastMember[]; crew: CrewMember[]; }
/** A TMDB user's review; `content` is plain text. */
export interface TitleReview { author: string; rating?: number | null; content: string; createdAt?: string | null; url: string; }
/** Any TMDB movie, in the library or not. */
export interface MovieDetails extends Credits {
  movie: MovieLookup; tagline?: string; releaseDate?: string;
  releases: MovieRelease[]; releaseRegion?: string | null;
  genres: string[];
}
export interface SeasonSummary { seasonNumber: number; name?: string; episodeCount: number; airDate?: string; posterUrl?: string; }
/** One episode of a TMDB season listing (shows outside the library). */
export interface SeasonEpisode { episodeNumber: number; title?: string; overview?: string; airDate?: string; runtime: number; stillUrl?: string; rating?: number; }
/** A TMDB season with its episodes. */
export interface SeasonDetails { seasonNumber: number; name?: string; overview?: string; airDate?: string; posterUrl?: string; episodes: SeasonEpisode[]; }
/** Any TMDB show, in the library or not. */
export interface SeriesDetails extends Credits {
  show: SeriesLookup; fanartUrl?: string; imdbId?: string; tagline?: string; firstAired?: string; lastAired?: string;
  runtime: number; episodeCount: number; genres: string[]; seasons: SeasonSummary[];
}
export interface PersonCredit {
  kind: 'movie' | 'series'; tmdbId: number; title: string; year: number; date?: string; overview?: string; posterUrl?: string; rating?: number;
  department: string; role?: string; movieId?: number; seriesId?: number;
}
/** A TMDB keyword ("time travel", "heist"…) that movies and shows are tagged with. */
export interface KeywordLookup { id: number; name: string; }
export interface PersonLookup {
  tmdbId: number; name: string; profileUrl?: string; knownForDepartment?: string; knownFor: string[];
}
export interface PersonDetails {
  tmdbId: number; name: string; biography?: string; birthday?: string; deathday?: string; placeOfBirth?: string; profileUrl?: string;
  knownForDepartment?: string; imdbId?: string; credits: PersonCredit[];
}
export type SeriesStatus = 'Continuing' | 'Ended' | 'Upcoming';
/** How releases number a series' episodes: as its library does, by season only, or also absolutely (anime) or by air date (daily shows). */
export type EpisodeNumbering = 'Library' | 'Standard' | 'Absolute' | 'Daily';
export type MonitorMode = 'All' | 'Future' | 'Missing' | 'FirstSeason' | 'LatestSeason' | 'None';
export interface SeasonInfo {
  seasonNumber: number; monitored: boolean; episodeCount: number; episodeFileCount: number; totalEpisodeCount: number; sizeOnDisk: number;
}
export interface Series {
  id: number; tmdbId?: number; tvdbId?: number; imdbId?: string; title: string; year: number; overview?: string; posterUrl?: string; fanartUrl?: string;
  /** Title from the metadata source; differs from `title` when the user edited it. */
  metadataTitle: string;
  network?: string; runtime: number; status: SeriesStatus; monitored: boolean; seasonFolder: boolean; qualityProfileId: number; path: string;
  libraryId: number;
  /** The series' own episode numbering; 'Library' follows its library's default. */
  numbering: EpisodeNumbering;
  /** Whether absolute episode numbers ("Show - 05") map to this series, from `numbering` or its library. */
  absoluteNumbering: boolean;
  /** Episodes are listed and named by absolute number ("Show - 014") rather than season and episode. */
  continuousNumbering: boolean;
  added: string; episodeCount: number; episodeFileCount: number; sizeOnDisk: number; nextAiring?: string; downloadingCount: number;
  seasons: SeasonInfo[];
  /** Wanted audio languages for this series; null = the global default. */
  languages?: string[] | null;
  /** Scores and facts from the ratings provider as last stored; null until it has been asked. */
  omdb?: OmdbInfo | null;
}
/** Row of the series grid (GET /series). */
export interface SeriesListItem {
  id: number; title: string; year: number; posterUrl?: string | null; status: SeriesStatus; monitored: boolean;
  episodeCount: number; episodeFileCount: number; nextAiring?: string | null; downloadingCount: number; network?: string | null;
  imdbRating?: number | null; rottenTomatoes?: number | null;
}
export type SeriesFilter = 'all' | 'following' | 'missing' | 'continuing' | 'ended' | 'unmonitored';
export type SeriesSortKey = 'title' | 'year' | 'network' | 'status' | 'episodes' | 'nextAiring' | 'imdb' | 'tomatoes';
export interface SeriesListQuery {
  /** Only the series of this library. */
  library?: number;
  page?: number; pageSize?: number; q?: string; filter?: SeriesFilter; sort?: SeriesSortKey; desc?: boolean;
  /** Minimum IMDb rating (from the ratings provider); unrated titles don't match. */
  minRating?: number;
}
/** One page of the series library list (GET /series). */
export interface SeriesListPage {
  items: SeriesListItem[]; page: number; pageSize: number; total: number; libraryTotal: number;
}
export interface EpisodeFile { id: number; relativePath: string; size: number; quality: string; releaseGroup?: string; dateAdded: string; }
/** A video file in a series folder that no episode points at (an upgrade leftover, a second copy, an unknown episode). */
export interface UntrackedFile {
  relativePath: string; size: number; modified: string; quality: string;
  /** Episode codes its name maps to ("S01E08"); null when it maps to none (`problem` says why). */
  episodes: string | null; episodeIds: number[]; problem: string | null;
}
export interface Episode {
  id: number; seasonNumber: number; episodeNumber: number; absoluteNumber?: number; title?: string; overview?: string; airDate?: string; runtime: number;
  monitored: boolean; hasAired: boolean; episodeFile?: EpisodeFile; downloadProgress?: number;
  /** Info hash of the torrent downloading this episode (links to the downloads page). */
  downloadHash?: string;
}
/** TMDB's page for one library episode: still, score, guest stars and crew. */
export interface EpisodeDetails {
  showTmdbId: number; tmdbId?: number; tvdbId?: number; imdbId?: string; title?: string; overview?: string; airDate?: string; runtime: number;
  stillUrl?: string; rating?: number; voteCount: number; guestStars: CastMember[]; crew: CrewMember[];
}
export interface EpisodeRelease {
  release: ReleaseInfo; quality: string; qualityWeight: number; approved: boolean; rejections: string[]; episodes?: string; seasonPack: boolean; languages: string[];
  customFormats: string[]; customFormatScore: number;
}

/** What a bulk action on the downloads page multi-selection does. */
export type BulkDownloadAction = 'Pause' | 'Resume' | 'Remove';

export interface TorrentStatus {
  id: number; infoHash: string; name: string; state: DownloadState; progress: number; size: number; downloaded: number; uploaded: number;
  downloadRate: number; uploadRate: number; seeds: number; leechers: number; ratio: number; etaSeconds?: number;
  category: string; savePath: string; added: string; completedAt?: string; movieId?: number; seriesId?: number; imported: boolean;
  importMessage?: string; errorMessage?: string;
  /** Name of the client that owns the torrent: `embedded`, `direct` or an external one. */
  client: string;
  /** Connections in use and allowed (direct downloads only). */
  connections?: number; connectionsLimit?: number;
}
/** The library item a download belongs to (`GET downloads/media`), keyed by the download id. */
export interface DownloadMediaInfo {
  id: number; movieId?: number; seriesId?: number; title: string; year?: number;
  /** Episode codes the download should contain, e.g. "S01E01–E03" (series only). */
  episodes?: string;
}
/** A download whose automatic import failed. */
export interface ImportIssue {
  id: number; infoHash: string; name: string; client: string; movieId?: number; seriesId?: number; message: string; completedAt?: string;
  /** False once the torrent was removed from its download client. */
  inClient: boolean;
}
/** A video of a download or folder that can be imported by hand, with what it seems to be. */
export interface ManualImportItem {
  path: string;
  /** Name inside the archive at `path`; missing for a plain file. */
  archiveEntry?: string;
  name: string; size: number; movieId?: number; seriesId?: number; title?: string; year?: number; episodes: { id: number; code: string }[];
  /** What the file's name says, matched or not; episode numbers without a season are absolute ones. */
  seasonNumber?: number; episodeNumbers: number[];
  qualityId: number; languages: string[]; releaseGroup?: string;
  /** Why the automatic import would leave it out. */
  rejections: string[];
  warnings: string[];
}
export interface ManualImportScan { name: string; files: ManualImportItem[]; truncated: boolean; }
export interface ManualImportFile {
  path: string; archiveEntry?: string; movieId?: number; seriesId?: number; episodeIds?: number[]; qualityId: number; languages?: string[]; releaseGroup?: string;
}
/** Either a completed download or a folder on the server. */
export interface ManualImportOrigin { downloadId?: number; path?: string; }
export interface ManualImportRequest extends ManualImportOrigin { move: boolean; files: ManualImportFile[]; }

/** A release that is never grabbed again automatically (GET /blocklist). */
export interface BlocklistItem {
  id: number; sourceTitle: string; movieId?: number; seriesId?: number; mediaTitle?: string; episodeIds: number[];
  infoHash?: string; indexer?: string; quality?: string; reason?: string; date: string;
}

export type HistorySortKey = 'date' | 'event' | 'release' | 'quality' | 'indexer';
/** Filter, sort and page of `GET /history`; the server sorts and pages over every entry (newest first by default). */
export interface HistoryQuery {
  movieId?: number; seriesId?: number; page?: number; pageSize?: number;
  sort?: HistorySortKey; desc?: boolean; eventType?: HistoryEventType; q?: string;
}
export interface HistoryPage { total: number; page: number; pageSize: number; items: HistoryItem[] }
export interface HistoryItem {
  id: number; eventType: HistoryEventType; date: string; sourceTitle: string; movieId?: number; seriesId?: number;
  indexer?: string; message?: string; quality?: string; language?: string;
}

export type HealthSeverity = 'Warning' | 'Error';
/** A problem a health check found; `since` is when it appeared (with this severity). */
export interface HealthIssue {
  id: string; check: string; checkName: string; severity: HealthSeverity; message: string; link?: string | null; since: string;
  /** How many things the problem sums up (e.g. failing indexers). */
  count?: number;
}
/** The latest health run; `checkedAt` is null until the first one. */
export interface HealthReport { checkedAt: string | null; issues: HealthIssue[]; }

export interface ScheduledTaskInfo {
  id: string; name: string; intervalSeconds: number | null; lastRun: string | null; lastDurationSeconds: number | null;
  lastSucceeded: boolean | null; lastError: string | null; nextRun: string | null; isRunning: boolean;
}
export interface CommandInfo { id: string; name: string; status: CommandStatus; message?: string; queued: string; started?: string; ended?: string; }

export interface GeneralSettings { apiKey: string; instanceName: string; allowApiKeyInFeedUrl: boolean; requireSecondFactorForStaff: boolean; }
/** A file of a movie or series whose path differs from what the naming settings produce. */
export interface OrganizeItem { existing: string; new: string; problem?: string | null; }
export interface OrganizePreview { path: string; newPath?: string | null; files: OrganizeItem[]; }
/** What organizing one title of several would change; `files` holds the first renames, `fileCount` counts them all. */
export interface BulkOrganizeChange { id: number; title: string; year: number; path: string; newPath?: string | null; files: OrganizeItem[]; fileCount: number; }
/** What organizing several titles would change; `items` holds the first changes, the numbers count them all. */
export interface BulkOrganizePreview { checked: number; titles: number; titlesWithFiles: number; folders: number; files: number; items: BulkOrganizeChange[]; }

export interface MediaManagementSettings {
  renameFiles: boolean; movieFolderFormat: string; movieFileFormat: string; useHardlinks: boolean; minimumVideoFileSizeMb: number;
  seriesFolderFormat: string; seasonFolderFormat: string; episodeFileFormat: string; continuousEpisodeFileFormat: string; dailyEpisodeFileFormat: string;
  /** Folder deleted and upgraded files are moved to; empty = delete them right away. */
  recycleBinPath?: string | null;
  /** Days files stay in the recycle bin; 0 = forever. */
  recycleBinCleanupDays?: number;
}
/** A provider to choose in the settings: a plugin's, or what there is without one (`builtIn`; an empty name is "off"). */
export interface PluginOption { name: string; displayName: string; hint?: string | null; available: boolean; builtIn: boolean; fields: PluginField[]; }

/** What was entered for the providers of a kind, by name. */
export type PluginChoiceValues = Record<string, Record<string, unknown>>;
/** Scores and facts from the ratings provider, such as OMDb (looked up by IMDb id); each is null when it has none. */
export interface OmdbInfo {
  imdb: number | null; imdbVotes: number | null; rottenTomatoes: number | null; metacritic: number | null; rottenTomatoesUrl: string | null;
  /** Content rating ("PG-13", "TV-MA"). */
  rated?: string | null; awards?: string | null; boxOffice?: string | null; director?: string | null; writer?: string | null;
  /** English plot; pages show it only when the metadata source has no overview. */
  plot?: string | null;
}
/** Minimum IMDb ratings offered by the library filters. */
export const MIN_RATINGS = [5, 6, 7, 8] as const;
export interface MetadataSettings {
  tmdbApiKey?: string; seriesSource: string; seriesSources: PluginChoiceValues;
  /** Where scores come from; empty = off. */
  ratingsProvider: string; ratingsProviders: PluginChoiceValues;
  /** Requests the background refresh of scores may make per day; 0 = off. */
  ratingsDailyLimit?: number;
  language: string; releaseRegion?: string | null;
  /** Where the names and numbers of scene releases come from; empty = off. */
  sceneMappingProvider: string; sceneMappingProviders: PluginChoiceValues;
}
/** A library path as Krakarr sees it (from) and as the media server sees it (to). */
export interface PathMapping { from: string; to: string; }
/** How a media server is set up: `settings` are the fields its plugin asks for, the rest is alike for every server. */
export interface MediaServerConnection {
  settings: Record<string, unknown>; refreshLibrary: boolean; pathMappings: PathMapping[]; playStatus: boolean;
  /** Whose play status users without an account of their own see. */
  defaultAccount: string | null;
}
/** A media server a plugin provides, or one in use whose plugin isn't loaded (`available` is false). */
export interface MediaServer {
  name: string; displayName: string; hint?: string | null; available: boolean; fields: PluginField[];
  /** What it can do: report what was watched, per account, and open titles. */
  playStatus: boolean; accounts: boolean; links: boolean;
  /** Null while it isn't in use. */
  connection: MediaServerConnection | null;
}
/** A title's page in a media server; `url` is null while the server doesn't have it. */
export interface MediaServerLink { server: string; displayName: string; url: string | null; }
/** Asks whether to delete movies once they were watched on a media server that reports play status. */
export interface WatchedMovieSettings { enabled: boolean; requireApproval: boolean; remindAfterDays: number; }
export type WatchedMovieStatus = 'Pending' | 'AwaitingApproval' | 'Kept';
/** A watched movie waiting for an answer; `snoozed` while "Remind me later" hides it until `remindAt`. */
export interface WatchedMovie {
  id: number; movieId: number; title: string; year: number; posterUrl?: string | null; status: WatchedMovieStatus;
  requestedById?: number | null; requestedBy?: string | null; watchedAt: string; remindAt?: string | null; snoozed: boolean;
  deletionRequestedBy?: string | null; deletionRequestedAt?: string | null;
}
export interface WatchedMoviePage { enabled: boolean; requireApproval: boolean; remindAfterDays: number; results: WatchedMovie[]; total: number; }
export type WatchedMovieAction = 'delete' | 'keep' | 'remind';
export interface WatchedMovieResult { outcome: 'Deleted' | 'AwaitingApproval' | 'Kept' | 'Snoozed'; remindAt?: string | null; }
export interface MediaServerTestResult { success: boolean; serverName?: string; version?: string; message?: string; }
/** A user account on a media server. */
export interface MediaServerUser { id: string; name?: string | null; }
/** A movie's play state on one media server; `progress` (0–1) is set while it is part-way watched. */
export interface PlayState { server: string; played: boolean; playCount: number; progress?: number | null; lastPlayed?: string | null; }
/** A watched or part-way watched episode on one media server. */
export interface EpisodePlayState { episodeId: number; played: boolean; progress?: number | null; lastPlayed?: string | null; }
/** A series' play state on one media server: `watched` of the `total` downloaded episodes the server has. */
export interface SeriesPlayStatus { server: string; watched: number; total: number; episodes: EpisodePlayState[]; }
export type OtlpProtocol = 'Grpc' | 'HttpProtobuf';
export interface TelemetrySettings {
  enabled: boolean; endpoint?: string | null; protocol: OtlpProtocol; headers?: string | null; serviceName: string; resourceAttributes?: string | null;
  exportTraces: boolean; exportMetrics: boolean; exportLogs: boolean; traceSampleRatio: number; metricExportIntervalSeconds: number; libraryStatsIntervalMinutes: number;
}
export interface TelemetryStatus { active: boolean; signals: string[]; endpoint?: string | null; protocol?: string | null; error?: string | null; }
export interface DirectDownloadSettings { maxActive: number; maxDownloadRateKiB: number; }
/** A file to fetch over HTTP(S); `connections` is 1 unless the user opts into more. */
export interface DirectDownloadRequest { url: string; connections: number; fileName?: string; checksum?: string; }
export type SeedLimitAction = 'Remove' | 'Stop';
/** An external client to choose from, which comes from a plugin. Of one whose plugin isn't loaded only the name is known. */
export interface DownloadClient { name: string; displayName: string; hint?: string | null; available: boolean; fields: PluginField[]; seedLimits: boolean; }
/** How an external client is set up: what its plugin asks for, and what Krakarr does for any client. */
export interface DownloadClientConnection {
  settings: Record<string, unknown>; category?: string | null; savePath?: string | null; remotePathPrefix?: string | null; localPathPrefix?: string | null;
}
export interface DownloadClientTestResult { success: boolean; version?: string; message?: string; }
/** The client new torrents go to, plus `others`: clients still running because they own downloads. */
export interface DownloadClientStatus {
  name: string; displayName: string; connected: boolean; error?: string;
  /** What Krakarr limits itself to in it, e.g. "tag krakarr". */
  scope?: string;
  others?: { name: string; displayName: string; connected: boolean; error?: string }[];
}
export interface DownloadClientSettings {
  /** `embedded` or the name of an external client; `clients` holds those set up, by name. */
  client: string; clients: Record<string, DownloadClientConnection>; direct: DirectDownloadSettings;
  downloadDirectory?: string; listenPort: number; maxDownloadRateKiB: number; maxUploadRateKiB: number; maxConnections: number;
  seedRatioLimit: number; seedTimeLimitMinutes: number; seedLimitAction: SeedLimitAction; enableDht: boolean; enablePortForwarding: boolean;
}
/** What to do with PROPER and REPACK releases, which replace a faulty release of the same quality. */
export type ProperHandling = 'PreferAndUpgrade' | 'PreferOnly' | 'Ignore';
export interface AutomationSettings {
  rssSyncIntervalMinutes: number; searchOnAdd: boolean; propers: ProperHandling;
  /** After a failed download: remove it (with its data) and search for another release. */
  redownloadFailed: boolean;
  /** Minutes a torrent may look for metadata before it fails; 0 = never. */
  stalledMetadataMinutes: number;
  /** Hours a download may go without progress before it fails; 0 = never. */
  stalledHours: number;
  /** Regularly search again for missing movies and episodes, a few at a time. */
  backlogSearchEnabled: boolean;
  backlogSearchIntervalHours: number;
  /** Movies and episodes per run, those searched longest ago first. */
  backlogSearchMaxItems: number;
  /** Also search for upgrades of files below the cutoff. */
  backlogSearchCutoffUnmet: boolean;
}

/** Scheduled backups into /config/Backups. `intervalDays` 0 turns scheduled backups off. */
export interface BackupSettings { intervalDays: number; retentionCount: number; }
export type BackupType = 'Scheduled' | 'Manual';
export interface BackupInfo { name: string; type: BackupType; size: number; created: string; }
export interface RestoreOutcome { succeeded: boolean; message: string; at: string; }
export interface BackupList { backups: BackupInfo[]; restorePending: boolean; lastRestore: RestoreOutcome | null; provider: string; }

/** Switching Krakarr to another database: the tables are copied on the next start. */
export type DatabaseProvider = 'sqlite' | 'postgres';
/** Where to switch to: server fields for PostgreSQL, a file name in the config folder for SQLite. */
export interface DatabaseTargetRequest {
  provider: DatabaseProvider; host?: string; port?: number | null; database?: string; username?: string; password?: string; file?: string;
  /** Delete the current SQLite file once the data has been copied (only when leaving SQLite). */
  deleteSource?: boolean;
}
export interface DatabaseTestResult { ok: boolean; empty: boolean; message: string; }
/** An environment variable to set by hand when environment variables choose the database. */
export interface EnvironmentSetting { name: string; value: string; }
export interface TableCopy { table: string; rows: number; truncated: number; }
export interface DatabaseSwitchOutcome { succeeded: boolean; message: string; at: string; tables: TableCopy[]; }
export interface DatabaseInfo {
  provider: DatabaseProvider; location: string;
  /** Database settings fixed by environment variables: Krakarr can't change them itself. */
  pinned: string[];
  /** `deleteSource`: the SQLite file deleted after the copy, or null to keep it. */
  pending: { provider: DatabaseProvider; location: string; created: string; deleteSource: string | null } | null;
  pendingEnvironment: EnvironmentSetting[] | null;
  lastSwitch: DatabaseSwitchOutcome | null;
  /** The SQLite file Krakarr used before a successful switch, while it still exists. */
  oldDatabase: { file: string; size: number; switchedAt: string } | null;
}
/** A closer look at the database Krakarr runs on; values it couldn't read are null. */
export interface DatabaseDetails {
  provider: DatabaseProvider; version: string | null; size: number | null;
  /** SQLite only. */
  file: string | null; journalMode: string | null;
  /** PostgreSQL only (never the password). */
  host: string | null; port: number | null; database: string | null; username: string | null; sslMode: string | null;
  lastMigration: string | null; appliedMigrations: number; pendingMigrations: number;
  rows: { movies: number; movieFiles: number; series: number; episodes: number; episodeFiles: number; subtitleFiles: number; history: number; users: number } | null;
}
export interface DatabaseSwitchStaged { message: string; environment: EnvironmentSetting[]; }

export interface SystemStatus {
  version: string; runtime: string; os: string; isDocker: boolean; configDirectory: string; downloadDirectory: string;
  databaseProvider: string; environmentName: string; startTime: string;
}

export interface DirectoryListing { path: string; parent?: string; directories: { name: string; path: string }[]; }

export type HearingImpairedMode = 'PreferNormal' | 'PreferHearingImpaired' | 'ExcludeHearingImpaired';
export interface SubtitleProviderSettings {
  enabled: boolean; apiKey?: string; username?: string; password?: string;
  /** Any other field the provider declares, by key. */
  values?: Record<string, unknown> | null;
}
export interface SubtitleSettings {
  enabled: boolean; languages: string[]; hearingImpaired: HearingImpairedMode; minimumScoreMovies: number; minimumScoreEpisodes: number;
  searchIntervalHours: number; includeAiTranslated: boolean; useEmbeddedSubtitles: boolean;
  /** Days after download during which subtitles scoring below upgradeBelowScore are replaced by better ones (0 = off). */
  upgradeDays: number; upgradeBelowScore: number;
  sync: SubtitleSyncSettings;
  providers: Record<string, SubtitleProviderSettings>;
  openSubtitles?: { enabled: boolean; apiKey?: string; username?: string; password?: string };
  subdl?: { enabled: boolean; apiKey?: string };
  gestdown?: { enabled: boolean };
}
export type SubtitleProviderName = string;
/** Resyncing subtitles with alass or ffsubsync (and ffmpeg); empty paths are looked up on PATH. */
export interface SubtitleSyncSettings {
  automatic: boolean; belowScore: number; timeoutSeconds: number; alassPath?: string | null; ffsubsyncPath?: string | null; ffmpegPath?: string | null;
}
/** Which sync tools the server found. */
export interface SubtitleSyncTools { alass: boolean; ffsubsync: boolean; ffmpeg: boolean; }
export interface Language { code: string; name: string; }
/** Wanted audio languages, most preferred first; empty = any language. */
export interface LanguageSettings { preferred: string[]; }
export interface LanguageCatalog { all: Language[]; preferred: string[]; }
export interface SubtitleFile {
  id: number; movieFileId?: number; episodeFileId?: number; language: string; languageName: string; hearingImpaired: boolean; forced: boolean;
  /** provider 'embedded' = a track inside the video file (id 0, cannot be deleted). */
  fileName: string; provider: string; score?: number; release?: string; dateAdded: string;
  /** Picked by hand: automatic upgrades leave it alone. */
  manual?: boolean;
  /** When it was last synced or shifted, and how that went (also set when a sync failed). */
  syncedAt?: string | null; syncNote?: string | null;
}
export interface SubtitleCandidate {
  provider: string; payload: string; language: string; releaseNames: string[]; fileName?: string; hearingImpaired: boolean; forced: boolean;
  hashMatch: boolean; aiTranslated: boolean; trustedUploader: boolean; downloads: number;
}
export interface ScoredSubtitle {
  candidate: SubtitleCandidate; score: number; matches: string[]; rejections: string[]; acceptable: boolean;
  /** Interactive search only: the top pick for its language even below the minimum score (what "best match" offers). */
  best?: boolean;
}
/** Interactive search results, best first. */
export interface SubtitleCandidates { label: string; results: ScoredSubtitle[]; errors: string[]; minimumScore?: number; }
/** Best subtitle per missing language, even below `minimumScore`; nothing is downloaded until the user confirms. */
export interface BestSubtitleMatches { label: string; missingLanguages: string[]; minimumScore: number; results: ScoredSubtitle[]; errors: string[]; }
export interface WantedSubtitle {
  mediaType: 'Movie' | 'Series'; movieId?: number; seriesId?: number; movieFileId?: number; episodeFileId?: number; label: string; missingLanguages: string[];
  /** When every provider came up empty (movie files only); the scheduled search skips the file until it is retried. */
  notFound?: string | null;
}
/** What the Wanted page lists: titles without a file, or with one below their quality profile's cutoff. */
export type WantedList = 'missing' | 'cutoff';
export type WantedType = 'movies' | 'episodes';
export type WantedSortKey = 'title' | 'date' | 'quality';
export interface WantedQuery { type: WantedType; q?: string; sort?: WantedSortKey; desc?: boolean; }
/** A wanted movie or episode; `id` is the movie's or the episode's. */
export interface WantedItem {
  id: number; movieId?: number | null; seriesId?: number | null; title: string; year: number;
  seasonNumber?: number | null; episodeNumber?: number | null; episodeTitle?: string | null; airDate?: string | null;
  /** Quality of the current file and the one the profile upgrades until (cutoff list only). */
  quality?: string | null; cutoff?: string | null;
  /** The quality is good enough, but the custom format score isn't. */
  scoreBelow: boolean; downloading: boolean;
}
export interface WantedPage { items: WantedItem[]; page: number; pageSize: number; total: number; libraryTotal: number; }
export type WantedCounts = Record<WantedList, Record<WantedType, number>>;

export type WantedSubtitleSortKey = 'type' | 'title' | 'missing';
/** Filter and sort of the wanted list. notFound: true = only files marked "not found", false = only files still searched automatically. */
export type WantedSubtitleQuery = { notFound?: boolean; sort?: WantedSubtitleSortKey; desc?: boolean; };
/** A page of the wanted list: `total` counts the filter, `searching` and `notFound` every wanted file, `libraryTotal` both. */
export interface WantedSubtitlePage {
  items: WantedSubtitle[]; page: number; pageSize: number; total: number; libraryTotal: number; searching: number; notFound: number;
}
export interface EmbeddedSubtitle { language: string; languageName: string; hearingImpaired: boolean; forced: boolean; }
/** An external subtitle in a language the video already has as an embedded track (same forced flag). */
export interface RedundantSubtitle {
  id: number; mediaType: 'Movie' | 'Series'; movieId?: number | null; seriesId?: number | null; movieFileId?: number | null; episodeFileId?: number | null;
  label: string; language: string; languageName: string; hearingImpaired: boolean; forced: boolean; fileName: string; provider: string; dateAdded: string;
  embedded: EmbeddedSubtitle[];
}
export interface RedundantSubtitlePage { items: RedundantSubtitle[]; offset: number; limit: number; total: number; }
/** The subtitle languages Krakarr looks for (Settings › Subtitles). */
export interface WantedSubtitleLanguages { enabled: boolean; useEmbeddedSubtitles: boolean; languages: string[]; }
export type SubtitleProviderMedia = 'MoviesAndEpisodes' | 'MoviesOnly' | 'EpisodesOnly';
export interface SubtitleProvider {
  name: string; displayName: string; configured: boolean;
  media?: SubtitleProviderMedia; description?: string; defaultEnabled?: boolean;
  fields?: PluginField[]; languagesNote?: string | null; footerHint?: string | null;
  /** Id of the added plugin it comes from; empty when it comes with Krakarr. */
  plugin?: string | null;
}
/** A DLL (or folder), bundled or from the server's plugins folder; `id` is its name. */
export interface Plugin {
  id: string; state: 'Loaded' | 'Unloaded' | 'Failed'; version: string | null; error: string | null; providers: string[];
  bundled: boolean;
}
/** The plugins of one kind (e.g. "subtitles"). */
export interface PluginList { kind: string; directory: string; plugins: Plugin[]; }
/** A setting a plugin declares. */
export interface PluginField {
  key: string; label: string; type: 'Text' | 'Secret' | 'Url' | 'Number' | 'Switch' | 'Choice' | 'PathMappings';
  hint?: string | null; placeholder?: string | null; required?: boolean; options?: { value: string; label: string }[] | null;
}
export interface SubtitleFileRef { movieFileId?: number; episodeFileId?: number; }

export type MatchConfidence = 'None' | 'Low' | 'Medium' | 'High' | 'Exact';
export interface MovieImportCandidate {
  folderName: string; path: string; parsedTitle: string; parsedYear?: number; match?: MovieLookup; confidence: MatchConfidence;
  alreadyInLibrary: boolean; videoFile?: { name: string; size: number; quality: string }; videoFileCount: number; error?: string;
}
export interface SeriesImportCandidate {
  folderName: string; path: string; parsedTitle: string; parsedYear?: number; match?: SeriesLookup; confidence: MatchConfidence;
  alreadyInLibrary: boolean; videoFileCount: number; episodeFileCount: number; error?: string;
}

export interface TorrentFileDetails { index: number; path: string; size: number; progress: number; priority: string; availability?: number | null; }
export interface TorrentPeerDetails {
  address: string; client?: string; progress: number; downloadRate: number; uploadRate: number; downloaded: number; uploaded: number;
  flags?: string; flagsDescription?: string; connection?: string; country?: string; isSeeder?: boolean;
}
export interface TorrentTrackerDetails {
  url: string; tier: number; status: string; seeds?: number | null; leechers?: number | null; peers?: number | null; downloaded?: number | null;
  message?: string | null; nextAnnounceSeconds?: number | null;
}
export interface TorrentDetails {
  status: TorrentStatus; client: string; clientState?: string; infoHashV1?: string; infoHashV2?: string; magnetUri?: string; sourceUrl?: string; comment?: string;
  createdBy?: string; creationDate?: string; isPrivate?: boolean; pieceSize?: number; pieceCount?: number; piecesHave?: number;
  totalSize?: number; selectedSize?: number; sessionDownloaded?: number; sessionUploaded?: number; wasted?: number; availability?: number;
  timeActiveSeconds?: number; seedingTimeSeconds?: number; connections?: number; connectionsLimit?: number; seedsConnected?: number;
  seedsTotal?: number; peersConnected?: number; peersTotal?: number; downloadLimit?: number; uploadLimit?: number;
  averageDownloadRate?: number; averageUploadRate?: number; lastActivity?: string; lastSeenComplete?: string; nextAnnounceSeconds?: number;
  contentPath?: string; tags: string[]; webSeeds: string[]; files: TorrentFileDetails[]; peers: TorrentPeerDetails[];
  trackers: TorrentTrackerDetails[]; pieces?: string;
}

export type RequestStatus = 'Pending' | 'Approved' | 'Declined';
export type RequestKind = 'Add' | 'Download' | 'Quality';
/** How much of a requested title is in the library: Missing = added but nothing downloaded yet. */
export type RequestAvailability = 'Missing' | 'Partial' | 'Available';
export interface MediaRequest {
  id: number; kind?: RequestKind; mediaType: MediaType; tmdbId: number; tvdbId?: number | null; title: string; year: number; posterUrl?: string | null;
  status: RequestStatus; requestedById: number; requestedBy?: string | null; requestedAt: string; processedBy?: string | null;
  processedAt?: string | null; declineReason?: string | null; libraryId?: number | null; availability?: RequestAvailability | null;
  seasonNumber?: number | null; episodeNumber?: number | null; episodeTitle?: string | null;
  qualityProfileId?: number | null; qualityProfileName?: string | null;
}
export type RequestSortKey = 'requested' | 'title' | 'year';
export interface MediaRequestPage { results: MediaRequest[]; page: number; totalPages: number; total: number; }
/** Options a manager picks when approving a request (fields are used according to the request kind). */
export interface ApproveRequestOptions {
  qualityProfileId?: number; rootFolderPath?: string; searchNow?: boolean;
  monitored?: boolean; minimumAvailability?: MinimumAvailability; monitor?: MonitorMode; seasonFolder?: boolean;
  /** Series only: title to use instead of the metadata one; blank = the metadata title. */
  title?: string;
}

export type NotificationSeverity = 'Info' | 'Warning' | 'Error';
/** An item in the top bar's bell, computed by the server from the current state (see INotificationSource). */
export interface AppNotification {
  id: string; kind: string; title: string; message?: string | null; link: string; count: number; severity: NotificationSeverity; date?: string | null;
}

export type BackgroundTaskState = 'Waiting' | 'Running' | 'Cancelling' | 'Succeeded' | 'Failed' | 'Cancelled';
/** Long-running work (e.g. a subtitle sync) in the tasks menu of the top bar, seen by whoever started it (automatic work: staff). */
export interface BackgroundTask {
  id: string; kind: string; title: string; link?: string | null; state: BackgroundTaskState;
  /** What it's doing now while running; the outcome once finished. */
  message?: string | null;
  /** Progress of the current stage (0 to 100), null when it can't tell. */
  percent?: number | null;
  /** Estimated time left in the current stage, null until there is enough progress to tell. */
  remainingSeconds?: number | null;
  queued: string; started?: string | null; finished?: string | null; canCancel: boolean;
}
/** Live progress of a background task (the `backgroundTaskProgress` event). */
export interface BackgroundTaskProgress { id: string; percent?: number | null; message?: string | null; remainingSeconds?: number | null; }

/** A library title the signed-in user follows (shows in "My titles"). */
export interface Subscription { mediaType: MediaType; libraryId: number; title: string; year: number; posterUrl?: string | null; subscribedAt: string; }
/** Whether the caller follows a title; `subscribers` lists everyone who does, for staff only. */
export interface SubscriptionState { subscribed: boolean; subscribers?: string[] | null; }
/** A user who follows at least one title (staff calendar picker). */
export interface Subscriber { id: number; username: string; count: number; }

/** How many columns of the dashboard grid a panel spans on wide screens: 1, 2 or 3. */
/** Width of a panel in layouts saved before panels had a position and a height. */
export type DashboardPanelSize = 'Small' | 'Medium' | 'Large';
/**
 * One panel of the dashboard grid: its column and row (from 0), width in columns and height in rows (1 to 3 each).
 * Layouts saved by older versions only carry `size`.
 */
export interface DashboardPanelLayout { id: string; x?: number; y?: number; w?: number; h?: number; hidden: boolean; size?: DashboardPanelSize; }
/** `columns`: units across the grid the places are in; missing for layouts of the first, three-column grid. */
export interface DashboardLayout { panels: DashboardPanelLayout[]; columns?: number | null; }

export interface DashboardStats {
  library: {
    movies: { total: number; monitored: number; downloaded: number; missing: number; unreleased: number };
    series: { total: number; monitored: number; continuing: number; ended: number };
    episodes: { total: number; downloaded: number; missing: number; airingThisWeek: number };
    files: number; sizeOnDisk: number; subtitles: number;
    /** Resolution 0 = unknown. */
    resolutions: { resolution: number; files: number; size: number }[];
  };
  users: { total: number; admins: number; managers: number; users: number; topRequesters: { username: string; requests: number }[] };
  requests: {
    total: number; pending: number; approved: number; declined: number; last30Days: number;
    recent: { id: number; mediaType: MediaType; title: string; year: number; posterUrl?: string; status: RequestStatus; requestedBy?: string; requestedAt: string }[];
  };
  /** Last 7 days, plus downloads whose import failed. */
  activity: { grabbed: number; imported: number; failed: number; subtitles: number; importIssues: number };
  recentlyImported: DashboardRecent[];
  recentlyAdded: DashboardRecent[];
}

/**
 * A movie or series on the dashboard, with the date it was imported, added or played. Played entries also name the
 * media server, the last episode played (series) and whether it was finished.
 */
export interface DashboardRecent {
  mediaType: MediaType; id: number; title: string; year: number; posterUrl?: string | null; date: string;
  server?: string; seasonNumber?: number | null; episodeNumber?: number | null; finished?: boolean;
}
/** What was played last on the media servers; `enabled` is false when none is set up to report play status. */
export interface RecentlyPlayed { enabled: boolean; items: DashboardRecent[] }

/** Where an alternate title comes from: the metadata source, the user, or TheXEM scene names. */
export type AlternateTitleSource = 'Metadata' | 'User' | 'Scene';
/** Another name of a movie or series that releases may use. `language`: a language code, or null when unknown. */
export interface AlternateTitle { id: number; title: string; language: string | null; source: AlternateTitleSource; }
/** An alternate title as the user enters it. */
export interface AlternateTitleInput { title: string; language: string | null; }

// Re-encoding (transcoding)
export type TargetCodec = 'Hevc' | 'Av1';
export type EncoderPreference = 'Auto' | 'HardwareOnly' | 'SoftwareOnly';
export type EncodeSpeed = 'Fast' | 'Balanced' | 'Slow';
export type HardwareBackend = 'Software' | 'Vaapi' | 'Qsv' | 'Nvenc' | 'Rkmpp' | 'V4l2m2m';
export type TranscodeJobStatus = 'Queued' | 'Running' | 'Succeeded' | 'Failed' | 'Skipped' | 'Cancelled';
export type TranscodeTrigger = 'Manual' | 'Scan' | 'Import' | 'Forced' | 'Custom';
/** Dynamic range classes a rule can be limited to; DV (Dolby Vision) loses its RPU when re-encoded. */
export const DYNAMIC_RANGES = ['SDR', 'HDR10', 'HDR10+', 'HLG', 'DV'] as const;
/** Video codecs as media info names them. */
export const SOURCE_CODECS = ['AVC', 'HEVC', 'MPEG-2', 'MPEG-4', 'VC-1', 'VP9', 'AV1'] as const;

/** Re-encoding settings (admins only): tools, scratch space, workers and the time window. Empty paths are looked up on PATH. */
export interface TranscodeSettings {
  enabled: boolean; ffmpegPath: string | null; ffprobePath: string | null; cacheDirectory: string | null; hardwareDevice: string | null;
  workers: number; softwareThreads: number; lowPriority: boolean; windowStart: string | null; windowEnd: string | null;
  /** Hours between library scans; 0 = only by hand. */
  scanIntervalHours: number; afterImport: boolean;
}
/** What a file must be for a rule to apply; empty lists and nulls mean "any". */
export interface TranscodeConditions {
  codecs: string[]; excludeCodecs: string[]; minResolution: number | null; maxResolution: number | null;
  minBitrateMbps: number | null; minSizeMb: number | null; dynamicRanges: string[]; bitDepth: number | null;
  libraryIds: number[]; rootFolders: string[]; qualityProfileIds: number[]; minAgeDays: number;
}
/** How a matching file is encoded. `quality` is on the x265 CRF scale (lower = better) and mapped per encoder. */
export interface TranscodeAction {
  codec: TargetCodec; preference: EncoderPreference; encoder: string | null; quality: number; bitrateKbps: number | null;
  speed: EncodeSpeed; tenBit: boolean; forceMkv: boolean; minSavingsPercent: number; keepOriginal?: boolean;
}
export interface TranscodeRule { name: string; enabled: boolean; conditions: TranscodeConditions; action: TranscodeAction; }
export interface EncoderCapability {
  encoder: string; codec: TargetCodec; backend: HardwareBackend; hardware: boolean; listed: boolean; works: boolean; tenBit: boolean; hdr: boolean; error: string | null;
}
export interface TranscodeCapabilities {
  checkedAt: string; ffmpeg: string | null; ffprobe: string | null; version: string | null; devices: string[]; encoders: EncoderCapability[]; error: string | null;
}
export interface TranscodeStats { savedBytes: number; encoded: number; failed: number; skipped: number; queued: number; running: number; }
/** Re-encodes waiting and running, for the sidebar badge. */
export interface TranscodeQueueCount { queued: number; running: number; }
export interface TranscodeStatus {
  enabled: boolean; paused: boolean; inWindow: boolean; canPause: boolean; windowStart: string | null; windowEnd: string | null; stats: TranscodeStats;
}
export interface TranscodeJob {
  id: number; title: string; movieId: number | null; seriesId: number | null; fileName: string; status: TranscodeJobStatus; trigger: TranscodeTrigger;
  ruleName: string | null; queued: string; started: string | null; finished: string | null; sourceCodec: string | null; targetCodec: string | null;
  encoder: string | null; hardware: boolean; sourceSize: number; outputSize: number | null; encodeSeconds: number | null; message: string | null;
  /** Where a running job is; null when it isn't running (or hasn't reported yet). */
  progress: TranscodeProgress | null;
}
/** A running job's stage (e.g. "Encoding to HEVC with libx265"), how far that stage got (0–100) and its estimated seconds left. */
export interface TranscodeProgress { jobId: number; stage: string | null; percent: number | null; remainingSeconds: number | null; }
/**
 * Sums over finished re-encodes, from the stored statistics (they outlive the history). Bytes cover successes,
 * encode/media seconds also "not worth it" encodes (their ratio is the speed); wait seconds are the time every counted
 * job waited in the queue, and maxSavedBytes the largest saving of one file.
 */
export interface TranscodeTotals {
  encoded: number; skipped: number; failed: number; cancelled: number; hardwareEncodes: number; sourceBytes: number; outputBytes: number;
  encodeSeconds: number; mediaSeconds: number; waitSeconds: number; maxSavedBytes: number;
}
export interface TranscodeBucket { start: string; encoded: number; skipped: number; failed: number; savedBytes: number; encodeSeconds: number; }
export interface TranscodeStatistics {
  /** `since`: when the oldest re-encode counted finished, or null when there is none. */
  days: number | null; bucket: 'day' | 'month'; since: string | null; totals: TranscodeTotals; timeline: TranscodeBucket[];
  encoders: { encoder: string; hardware: boolean; totals: TranscodeTotals }[];
  codecs: { sourceCodec: string | null; targetCodec: string | null; totals: TranscodeTotals }[];
  rules: { rule: string | null; totals: TranscodeTotals }[];
  /** `name` is null when the library is unknown or was deleted. */
  libraries: { libraryId: number | null; name: string | null; totals: TranscodeTotals }[];
  triggers: { trigger: TranscodeTrigger; totals: TranscodeTotals }[];
}
/** Which list of the re-encoding page holds a job, and its place there (0-based). */
export interface TranscodeJobPosition { id: number; status: 'active' | 'history'; index: number; }
export interface TranscodeJobPage { items: TranscodeJob[]; page: number; pageSize: number; total: number; }
/** How the history can be sorted (the server's keys); `added` (newest first) is the default. */
export type TranscodeHistorySort = 'added' | 'finished' | 'title' | 'size' | 'saved' | 'savedPercent' | 'encodeTime' | 'speed';
/** The history's sort and filters; the queue ignores them. `q` searches titles and file names. */
export type TranscodeHistoryQuery = {
  sort?: TranscodeHistorySort; desc?: boolean; outcome?: Exclude<TranscodeJobStatus, 'Queued' | 'Running'>; trigger?: TranscodeTrigger;
  hardware?: boolean; q?: string;
};
/** All-time totals to set a job against: every re-encode, those with its encoder and those with its codecs (null without one). */
export interface TranscodeComparison { all: TranscodeTotals; encoder: TranscodeTotals | null; codecs: TranscodeTotals | null; }
/** A job for its page: its full path, the video's length, whether its file is still in the library, and comparable totals. */
export interface TranscodeJobDetail {
  job: TranscodeJob; sourcePath: string; durationSeconds: number | null; inLibrary: boolean; comparison: TranscodeComparison;
  /** The encoding options of a run given them by hand (trigger `Custom`). */
  options?: TranscodeAction | null;
}
/** What a bulk delete did: waiting jobs cancelled, running ones told to stop, finished ones removed. */
export interface TranscodeBulkDeleteResult { cancelled: number; stopped: number; removed: number; }
export interface TranscodeMatch {
  movieFileId: number | null; episodeFileId: number | null; movieId: number | null; seriesId: number | null; title: string; fileName: string;
  codec: string | null; resolution: number; dynamicRange: string | null; size: number; rule: string; encoder: string; hardware: boolean;
}
/** Files a scan matched (the first ones), and why a single file didn't. */
/** `canForce`: nothing matched, but forcing would pick at least one file (only for scans by hand). */
export interface TranscodeScanResult { checked: number; matched: number; queued: number; matches: TranscodeMatch[]; reason: string | null; canForce?: boolean; }
/** Which files to check: a movie, a series or one season of it, or a single file. */
/** `force`: by hand, ignoring the rules' conditions (the first enabled rule to another codec is used when none matches). */
/** What to re-encode by hand. `force` ignores the rules' conditions; `options` encodes with these options for this run alone, instead of any rule. */
export interface TranscodeScope {
  movieId?: number; seriesId?: number; seasonNumber?: number; movieFileId?: number; episodeFileId?: number; force?: boolean; options?: TranscodeAction;
}
export interface TranscodeExclusion { movieId: number | null; seriesId: number | null; excluded: boolean; }
