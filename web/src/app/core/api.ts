import { HttpClient, HttpErrorResponse, HttpParams } from '@angular/common/http';
import { Injectable, Injector, inject } from '@angular/core';
import { Router } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { Auth } from './auth';
import { readNdjson } from './ndjson';
import type { Passkey, PasskeyCreationOptionsJson, PasskeyCredentialJson, PasskeyRequestOptionsJson } from './passkeys';
import type { PushDevice, PushStatus, PushTestResult, PushTopic } from './push';
import {
  AuthStatus, AutomationSettings, BlocklistItem, BackupInfo, BackupList, BackupSettings, CommandInfo, DirectoryListing, DirectDownloadRequest, DownloadClient, DownloadClientSettings, DownloadClientStatus, DownloadClientTestResult, PluginOption, GeneralSettings, HistoryPage, HistoryQuery, Indexer, IndexerType, SearchIndexer,
  IndexerTestResult, ProwlarrImportResult, ProwlarrListResult, SearchStreamEvent, Language, LanguageCatalog, LanguageSettings, TorrentDetails, MovieImportCandidate, SeriesImportCandidate, ScoredSubtitle, BestSubtitleMatches, SubtitleCandidate, SubtitleCandidates, SubtitleFile, SubtitleFileRef, PluginList, SubtitleProvider, SubtitleSettings, SubtitleSyncTools, RedundantSubtitlePage, TranscodeCapabilities, TranscodeExclusion, TranscodeBulkDeleteResult, TranscodeHistoryQuery, TranscodeJobDetail, TranscodeJobPage, TranscodeJobPosition, TranscodeRule, TranscodeScanResult, TranscodeScope, TranscodeSettings, TranscodeStatistics, TranscodeQueueCount, TranscodeStatus, WantedCounts, WantedList, WantedPage, WantedQuery, WantedType, WantedSubtitleLanguages, WantedSubtitlePage, WantedSubtitleQuery, Episode, EpisodeDetails, EpisodeNumbering, SeasonDetails, EpisodeRelease, MediaInfo, MediaType, MonitorMode, Series, SeriesListPage, SeriesListQuery, MediaManagementSettings, MetadataSettings, OrganizePreview, BulkOrganizePreview, Movie, MovieCollectionDetails, MovieCollectionSummary, MovieFilter, MovieListPage, MovieListQuery, MovieLookup, Quality, QualityProfile, CustomFormat, CustomFormatApp, CustomFormatImportResult, CustomFormatSchema, CustomFormatTestResult,
  Library, SaveLibrary, ReleaseDecision, ReleaseInfo, Credits, TitleReview, MovieDetails, SeriesDetails, PersonDetails, PersonLookup, KeywordLookup, CalendarEntry, MinimumAvailability, DiscoverPage, MovieDiscoverList, SeriesDiscoverList, RootFolder, ScheduledTaskInfo, SearchResult, SearchType, SeriesLookup, SystemStatus, TorrentStatus,
  DashboardLayout, DashboardPanelLayout, DashboardStats, OmdbInfo, UserAccount, UserRole, MediaServer, MediaServerConnection, MediaServerLink, MediaServerTestResult, MediaServerUser, MediaServerAccounts, PlayState, RecentlyPlayed, SeriesPlayStatus, TelemetrySettings, TelemetryStatus, MediaRequest, MediaRequestPage, RequestSortKey, RequestStatus, ApproveRequestOptions, AppNotification, BackgroundTask, Subscription, SubscriptionState, Subscriber, BulkResult, UntrackedFile, BulkDownloadAction, ImportIssue, ManualImportOrigin, ManualImportRequest, ManualImportScan, DownloadMediaInfo, HealthReport, IndexerStatus, WatchedMovieSettings, WatchedMoviePage, WatchedMovieAction, WatchedMovieResult,
  AlternateTitle, AlternateTitleInput, DatabaseDetails, DatabaseInfo, DatabaseTargetRequest, DatabaseTestResult, DatabaseSwitchStaged,
  TwoFactorConfirmation, TwoFactorSetup, TwoFactorStatus, NotificationAgent, NotificationService, NotificationTestResult,
} from './models';

const API = 'api/v1';

const libraryPath = (mediaType: MediaType) => mediaType === 'Movie' ? 'movies' : 'series';

/** URL that downloads a backup (a plain link: the browser sends the session cookie). */
export const backupUrl = (name: string) => `${API}/system/backups/${encodeURIComponent(name)}`;

/** Optional library item a manual download is imported into. */
export interface DownloadLink { movieId?: number; seriesId?: number; }

/** Extracts a human readable message from an API error (ProblemDetails / ValidationProblem). */
export function errorMessage(err: unknown): string {
  if (err instanceof HttpErrorResponse) {
    const body = err.error;
    if (body?.errors) {
      return Object.values(body.errors as Record<string, string[]>).flat().join(' ');
    }
    if (body?.detail) return body.detail;
    if (body?.title) return body.title;
    if (err.status === 0) return 'Cannot reach the Krakarr server';
    if (err.status === 429) return 'Too many attempts. Please wait a minute and try again.';
    return `${err.status} ${err.statusText}`;
  }
  return err instanceof Error ? err.message : String(err);
}

/** Whether a failed sign-in only lacks the code of the account's two-factor sign-in. */
export function needsTwoFactorCode(err: unknown): boolean {
  return err instanceof HttpErrorResponse && err.status === 401 && err.error?.twoFactorRequired === true;
}

export type SettingsMap = {
  general: GeneralSettings; media: MediaManagementSettings; metadata: MetadataSettings;
  downloads: DownloadClientSettings; automation: AutomationSettings; subtitles: SubtitleSettings; languages: LanguageSettings;
  telemetry: TelemetrySettings; backup: BackupSettings;
  watched: WatchedMovieSettings;
};

@Injectable({ providedIn: 'root' })
export class Api {
  private readonly http = inject(HttpClient);
  private readonly injector = inject(Injector);

  private static params(params?: Record<string, string | number | boolean | null | undefined>) {
    let p = new HttpParams();
    // Skip null too: `String(null)` would send "null", which the API can't bind to an int? (400).
    for (const [k, v] of Object.entries(params ?? {})) if (v != null && v !== '') p = p.set(k, String(v));
    return p;
  }

  private get<T>(url: string, params?: Record<string, string | number | boolean | null | undefined>) {
    return firstValueFrom(this.http.get<T>(`${API}/${url}`, { params: Api.params(params) }));
  }

  /**
   * GETs a streamed (newline-delimited JSON) response, calling `onEvent` per line as it arrives. Uses `fetch`, as
   * HttpClient only hands out the body at the end; failures throw an `HttpErrorResponse` (see `errorMessage`) and a
   * 401 sends the user to the login page, like the HTTP interceptor.
   */
  private async stream<T>(url: string, params: Record<string, string | number | boolean | null | undefined>,
    onEvent: (e: T) => void, signal: AbortSignal): Promise<void> {
    const query = Api.params(params).toString();
    const target = `${API}/${url}${query ? `?${query}` : ''}`;
    const res = await fetch(target, { headers: { Accept: 'application/x-ndjson' }, credentials: 'same-origin', signal });
    if (!res.ok || !res.body) {
      const error = await res.json().catch(() => null);
      if (res.status === 401) {
        this.injector.get(Auth).markLoggedOut();
        this.injector.get(Router).navigateByUrl('/login');
      }
      throw new HttpErrorResponse({ status: res.status, statusText: res.statusText, error, url: target });
    }
    await readNdjson(res.body, onEvent);
  }
  private post<T>(url: string, body: unknown = {}) { return firstValueFrom(this.http.post<T>(`${API}/${url}`, body)); }
  private put<T>(url: string, body: unknown) { return firstValueFrom(this.http.put<T>(`${API}/${url}`, body)); }
  private delete<T>(url: string, params?: Record<string, string | boolean>) {
    return firstValueFrom(this.http.delete<T>(`${API}/${url}`, { params }));
  }

  // Auth
  authStatus() { return this.get<AuthStatus>('auth/status'); }
  /** Fails with `twoFactorRequired` (see `needsTwoFactorCode`) when the account also needs a `code`. */
  login(username: string, password: string, code?: string) { return this.post<void>('auth/login', { username, password, code }); }
  setup(username: string, password: string, setupToken: string) { return this.post<void>('auth/setup', { username, password, setupToken }); }
  logout() { return this.post<void>('auth/logout'); }
  /** Signs out every other browser and device of the current user; this session stays signed in. */
  revokeOtherSessions() { return this.post<void>('auth/sessions/revoke'); }
  changeCredentials(username: string, currentPassword: string, newPassword?: string) {
    return this.post<void>('auth/password', { username, currentPassword, newPassword: newPassword || null });
  }

  // Passkeys
  passkeyLoginOptions() { return this.post<PasskeyRequestOptionsJson>('auth/passkeys/login/options'); }
  passkeyLogin(credential: PasskeyCredentialJson) { return this.post<void>('auth/passkeys/login', { credential }); }
  passkeys() { return this.get<Passkey[]>('auth/passkeys'); }
  /** Starts adding a passkey; needs the current password. */
  passkeyRegistrationOptions(currentPassword: string) {
    return this.post<PasskeyCreationOptionsJson>('auth/passkeys/register/options', { currentPassword });
  }
  addPasskey(name: string, credential: PasskeyCredentialJson) { return this.post<Passkey>('auth/passkeys', { name, credential }); }
  renamePasskey(id: number, name: string) { return this.put<Passkey>(`auth/passkeys/${id}`, { name }); }
  deletePasskey(id: number) { return this.delete<void>(`auth/passkeys/${id}`); }

  /** Whether the user can sign in with their password, or only with passkeys. */
  passwordSignIn() { return this.get<{ enabled: boolean }>('auth/password-sign-in'); }
  setPasswordSignIn(enabled: boolean, currentPassword: string) { return this.put<void>('auth/password-sign-in', { enabled, currentPassword }); }

  // Two-factor sign-in
  twoFactor() { return this.get<TwoFactorStatus>('auth/two-factor'); }
  /** Starts turning it on; needs the current password. Nothing changes until `enableTwoFactor`. */
  setupTwoFactor(currentPassword: string) { return this.post<TwoFactorSetup>('auth/two-factor/setup', { currentPassword }); }
  /** Turns it on, signs out the user's other sessions and returns the recovery codes. */
  enableTwoFactor(token: string, code: string) { return this.post<{ recoveryCodes: string[] }>('auth/two-factor/enable', { token, code }); }
  newRecoveryCodes(confirmation: TwoFactorConfirmation) { return this.post<{ recoveryCodes: string[] }>('auth/two-factor/recovery-codes', confirmation); }
  disableTwoFactor(confirmation: TwoFactorConfirmation) { return this.post<void>('auth/two-factor/disable', confirmation); }
  /** Turns off another user's two-factor sign-in (admins only). */
  resetTwoFactor(userId: number) { return this.delete<void>(`users/${userId}/two-factor`); }

  // Push notifications (this user's devices)
  pushStatus() { return this.get<PushStatus>('push'); }
  addPushDevice(device: { endpoint: string; p256dh: string; auth: string; name?: string }) { return this.post<PushDevice>('push/devices', device); }
  updatePushDevice(id: number, topics: PushTopic[]) { return this.put<PushDevice>(`push/devices/${id}`, { topics }); }
  deletePushDevice(id: number) { return this.delete<void>(`push/devices/${id}`); }
  /** Forgets this browser by its push endpoint (on sign-out). */
  forgetPushDevice(endpoint: string) { return this.delete<void>('push/devices', { endpoint }); }
  testPushDevice(id: number) { return this.post<PushTestResult>(`push/devices/${id}/test`); }

  // Users (admin)
  users() { return this.get<UserAccount[]>('users'); }
  createUser(user: { username: string; password: string; role: UserRole; mediaServerAccounts?: Record<string, string> }) { return this.post<UserAccount>('users', user); }
  updateUser(id: number, user: { username: string; role: UserRole; password?: string | null; mediaServerAccounts?: Record<string, string> }) { return this.put<UserAccount>(`users/${id}`, user); }
  /** Accounts on the media servers to link users to, so each sees their own watched state. */
  mediaServerAccounts() { return this.get<MediaServerAccounts[]>('users/mediaserver-accounts'); }
  deleteUser(id: number) { return this.delete<void>(`users/${id}`); }

  // System
  systemStatus() { return this.get<SystemStatus>('system/status'); }
  commands() { return this.get<CommandInfo[]>('system/commands'); }
  tasks() { return this.get<ScheduledTaskInfo[]>('system/tasks'); }
  dashboard() { return this.get<DashboardStats>('dashboard'); }
  /** What was played last on the media servers set up to report play status. */
  recentlyPlayed() { return this.get<RecentlyPlayed>('dashboard/recently-played'); }
  /** The signed-in user's arrangement of the dashboard; no panels = the default layout. */
  dashboardLayout() { return this.get<DashboardLayout>('dashboard/layout'); }
  saveDashboardLayout(panels: DashboardPanelLayout[], columns: number) { return this.put<DashboardLayout>('dashboard/layout', { columns, panels }); }
  resetDashboardLayout() { return this.delete<void>('dashboard/layout'); }
  runTask(id: string) { return this.post<void>(`system/tasks/${encodeURIComponent(id)}/run`); }
  health() { return this.get<HealthReport>('system/health'); }
  /** Runs every health check now (API keys are validated again) and returns the new report. */
  checkHealth() { return this.post<HealthReport>('system/health/check'); }

  // Backups (admin)
  backups() { return this.get<BackupList>('system/backups'); }
  createBackup() { return this.post<BackupInfo>('system/backups'); }
  deleteBackup(name: string) { return this.delete<void>(`system/backups/${encodeURIComponent(name)}`); }
  /** Uploads a backup zip, sent as the raw body so the server streams it to disk; it is restored on the next start. */
  uploadBackup(file: Blob) {
    return firstValueFrom(this.http.post<void>(`${API}/system/backups/restore`, file, { headers: { 'Content-Type': 'application/zip' } }));
  }
  /** Restores one of the stored backups on the next start. */
  restoreBackup(name: string) { return this.post<void>(`system/backups/${encodeURIComponent(name)}/restore`); }
  cancelRestore() { return this.delete<void>('system/backups/restore'); }

  // Database switch (admin)
  database() { return this.get<DatabaseInfo>('system/database'); }
  /** Version, size, connection fields and row counts of the current database. */
  databaseDetails() { return this.get<DatabaseDetails>('system/database/details'); }
  /** Connects to the database and checks it holds no Krakarr data; changes nothing. */
  testDatabase(target: DatabaseTargetRequest) { return this.post<DatabaseTestResult>('system/database/test', target); }
  /** Stages the switch: the tables are copied into the new database on the next start. */
  switchDatabase(target: DatabaseTargetRequest) { return this.post<DatabaseSwitchStaged>('system/database/switch', target); }
  cancelDatabaseSwitch() { return this.delete<void>('system/database/switch'); }
  /** Deletes the SQLite file left behind by a switch. */
  deleteOldDatabase() { return this.delete<void>('system/database/old'); }

  // Settings
  settings<K extends keyof SettingsMap>(section: K) { return this.get<SettingsMap[K]>(`settings/${section}`); }
  saveSettings<K extends keyof SettingsMap>(section: K, value: SettingsMap[K]) { return this.put<SettingsMap[K]>(`settings/${section}`, value); }
  telemetryStatus() { return this.get<TelemetryStatus>('settings/telemetry/status'); }
  /** The media servers there are, with how those in use are set up. */
  mediaServers() { return this.get<MediaServer[]>('settings/media-servers'); }
  saveMediaServer(name: string, connection: MediaServerConnection) { return this.put<MediaServer>(`settings/media-servers/${encodeURIComponent(name)}`, connection); }
  removeMediaServer(name: string) { return this.delete<void>(`settings/media-servers/${encodeURIComponent(name)}`); }
  testMediaServer(name: string, connection: MediaServerConnection) { return this.post<MediaServerTestResult>(`settings/media-servers/${encodeURIComponent(name)}/test`, connection); }
  /** Accounts of the server in `connection` (which may not be saved yet), to pick the default one. */
  mediaServerUsers(name: string, connection: MediaServerConnection) { return this.post<MediaServerUser[]>(`settings/media-servers/${encodeURIComponent(name)}/accounts`, connection); }
  regenerateApiKey() { return this.post<GeneralSettings>('settings/general/regenerate-api-key'); }
  qualities() { return this.get<Quality[]>('qualities'); }
  qualityProfiles() { return this.get<QualityProfile[]>('qualityprofiles'); }
  saveQualityProfile(p: QualityProfile) { return p.id ? this.put<QualityProfile>(`qualityprofiles/${p.id}`, p) : this.post<QualityProfile>('qualityprofiles', p); }
  deleteQualityProfile(id: number) { return this.delete<void>(`qualityprofiles/${id}`); }

  notificationAgents() { return this.get<NotificationAgent[]>('notification-agents'); }
  notificationServices() { return this.get<NotificationService[]>('notification-agents/services'); }
  saveNotificationAgent(a: NotificationAgent) {
    return a.id ? this.put<NotificationAgent>(`notification-agents/${a.id}`, a) : this.post<NotificationAgent>('notification-agents', a);
  }
  deleteNotificationAgent(id: number) { return this.delete<void>(`notification-agents/${id}`); }
  testNotificationAgent(a: NotificationAgent) { return this.post<NotificationTestResult>('notification-agents/test', a); }

  customFormats() { return this.get<CustomFormat[]>('customformats'); }
  customFormatSchema() { return this.get<CustomFormatSchema[]>('customformats/schema'); }
  saveCustomFormat(f: CustomFormat) { return f.id ? this.put<CustomFormat>(`customformats/${f.id}`, f) : this.post<CustomFormat>('customformats', f); }
  deleteCustomFormat(id: number) { return this.delete<void>(`customformats/${id}`); }
  importCustomFormats(json: string, app: CustomFormatApp) { return this.post<CustomFormatImportResult>('customformats/import', { json, app }); }
  /** Radarr/Sonarr-compatible JSON of the given formats (all when `ids` is empty). */
  exportCustomFormats(app: CustomFormatApp, ids: number[] = []) {
    return firstValueFrom(this.http.get(`${API}/customformats/export`, { params: Api.params({ app, ids: ids.join(',') }), responseType: 'text' }));
  }
  testCustomFormats(title: string) { return this.post<CustomFormatTestResult>('customformats/test', { title }); }
  rootFolders() { return this.get<RootFolder[]>('rootfolders'); }
  /** Adds a root folder to a library (its type wins), or to the built-in library of `mediaType` when none is given. */
  addRootFolder(path: string, mediaType: MediaType = 'Movie', libraryId?: number) { return this.post<RootFolder>('rootfolders', { path, mediaType, libraryId }); }

  // Libraries
  libraries() { return this.get<Library[]>('libraries'); }
  addLibrary(library: SaveLibrary) { return this.post<Library>('libraries', library); }
  updateLibrary(id: number, library: SaveLibrary) { return this.put<Library>(`libraries/${id}`, library); }
  /** Navigation order: library ids in the order to show them. */
  reorderLibraries(ids: number[]) { return this.put<Library[]>('libraries/order', { ids }); }
  deleteLibrary(id: number) { return this.delete<void>(`libraries/${id}`); }
  deleteRootFolder(id: number) { return this.delete<void>(`rootfolders/${id}`); }
  browse(path?: string) { return this.get<DirectoryListing>('filesystem', { path }); }

  // Indexers
  indexers() { return this.get<Indexer[]>('indexers'); }
  indexerTypes() { return this.get<IndexerType[]>('indexers/types'); }
  saveIndexer(i: Indexer) { return i.id ? this.put<Indexer>(`indexers/${i.id}`, i) : this.post<Indexer>('indexers', i); }
  deleteIndexer(id: number) { return this.delete<void>(`indexers/${id}`); }
  /** Indexers backing off after failures. */
  indexerStatus() { return this.get<IndexerStatus[]>('indexers/status'); }
  testIndexer(i: Indexer) { return this.post<IndexerTestResult>('indexers/test', i); }
  indexerCapabilities(i: Indexer) { return this.post<IndexerTestResult>('indexers/capabilities', i); }
  prowlarrIndexers(url: string, apiKey: string) { return this.post<ProwlarrListResult>('indexers/prowlarr/list', { url, apiKey }); }
  importProwlarrIndexers(url: string, apiKey: string, indexerIds: number[]) {
    return this.post<ProwlarrImportResult>('indexers/prowlarr/import', { url, apiKey, indexerIds });
  }
  /** Enabled indexers that manual search can target. */
  searchIndexers() { return this.get<SearchIndexer[]>('search/indexers'); }
  /** Streamed: results arrive as each indexer answers (see `ReleaseSearch`). */
  searchStream(query: string, type: SearchType, onEvent: (e: SearchStreamEvent<SearchResult>) => void, signal: AbortSignal,
    indexerIds?: readonly number[]) {
    return this.stream('search', { query, type, indexerIds: indexerIds?.length ? indexerIds.join(',') : null }, onEvent, signal);
  }

  // Downloads
  downloads() { return this.get<TorrentStatus[]>('downloads'); }
  downloadClientStatus() { return this.get<DownloadClientStatus>('downloads/client'); }
  /** The providers of one kind of metadata: `series-sources`, `ratings-providers` or `scene-mapping-providers`. */
  metadataProviders(list: string) { return this.get<PluginOption[]>(`settings/${list}`); }
  downloadClients() { return this.get<DownloadClient[]>('settings/download-clients'); }
  testDownloadClient(settings: DownloadClientSettings) { return this.post<DownloadClientTestResult>('downloads/client/test', settings); }
  addMagnet(magnet: string, category?: string, link: DownloadLink = {}) { return this.post<unknown>('downloads/magnet', { magnet, category, ...link }); }
  addDirectDownload(request: DirectDownloadRequest, category?: string, link: DownloadLink = {}) {
    return this.post<unknown>('downloads/direct', { ...request, category, ...link });
  }
  /** Sends the .torrent file as the raw body (application/x-bittorrent), which needs no antiforgery token. */
  addTorrentFile(file: File, category?: string, link: DownloadLink = {}) {
    let params = new HttpParams();
    if (category) params = params.set('category', category);
    if (link.movieId != null) params = params.set('movieId', link.movieId);
    if (link.seriesId != null) params = params.set('seriesId', link.seriesId);
    return firstValueFrom(this.http.post(`${API}/downloads/torrent`, file, { params, headers: { 'Content-Type': 'application/x-bittorrent' } }));
  }
  grabRelease(release: ReleaseInfo, category?: string, link: DownloadLink = {}) { return this.post<unknown>('downloads/release', { release, category, ...link }); }
  pauseDownload(hash: string) { return this.post<void>(`downloads/${hash}/pause`); }
  resumeDownload(hash: string) { return this.post<void>(`downloads/${hash}/resume`); }
  downloadDetails(hash: string) { return this.get<TorrentDetails>(`downloads/${hash}/details`); }
  bulkDownloads(hashes: string[], action: BulkDownloadAction, deleteData = false) {
    return this.post<BulkResult>('downloads/bulk', { hashes, action, deleteData });
  }
  removeDownload(hash: string, deleteData: boolean) { return this.delete<void>(`downloads/${hash}`, { deleteData }); }
  /** Removes the torrent with its data, blocklists its release and (when enabled) searches for another. */
  blocklistDownload(hash: string) { return this.post<void>(`downloads/${hash}/blocklist`); }
  downloadMedia() { return this.get<DownloadMediaInfo[]>('downloads/media'); }
  importIssues() { return this.get<ImportIssue[]>('downloads/import-issues'); }
  retryImport(id: number) { return this.post<void>(`downloads/import-issues/${id}/retry`); }
  dismissImportIssue(id: number) { return this.delete<void>(`downloads/import-issues/${id}`); }
  manualImportFiles(origin: ManualImportOrigin) { return this.get<ManualImportScan>('manual-import', { ...origin }); }
  /** Queues the import; it shows in the tasks menu. */
  manualImport(req: ManualImportRequest) { return this.post<CommandInfo>('manual-import', req); }

  // Movies
  movies(query?: MovieListQuery) { return this.get<MovieListPage>('movies', query as Record<string, string | number | boolean | null | undefined>); }
  movieIds(query?: Omit<MovieListQuery, 'page' | 'pageSize'>) {
    return this.get<number[]>('movies/ids', query as Record<string, string | number | boolean | null | undefined>);
  }
  /** Collections with library movies matching the movie list's search and filter. */
  movieCollections(query?: { q?: string; filter?: MovieFilter; minRating?: number; library?: number }) { return this.get<MovieCollectionSummary[]>('movies/collections', query); }
  movieCollection(id: number) { return this.get<MovieCollectionDetails>(`movies/collections/${id}`); }
  /** Movies of the collection that are not in the library (asks TMDB). */
  movieCollectionMissing(id: number) { return this.get<MovieLookup[]>(`movies/collections/${id}/missing`); }
  movie(id: number) { return this.get<Movie>(`movies/${id}`); }
  /** The movie's page in each media server that can open titles. */
  movieLinks(id: number) { return this.get<MediaServerLink[]>(`movies/${id}/mediaserver-links`); }
  /** The movie's play state on each media server set up to report it. */
  moviePlayStatus(id: number) { return this.get<PlayState[]>(`movies/${id}/playstatus`); }
  lookupMovies(term: string) { return this.get<MovieLookup[]>('movies/lookup', { term }); }
  addMovie(req: { tmdbId: number; qualityProfileId: number; rootFolderPath: string; monitored: boolean; searchForMovie: boolean; minimumAvailability: MinimumAvailability }) {
    return this.post<Movie>('movies', req);
  }
  discoverMovies(list: MovieDiscoverList, page = 1) { return this.get<DiscoverPage<MovieLookup>>(`movies/discover/${list}`, { page }); }
  moviesForYou() { return this.get<MovieLookup[]>('movies/discover/for-you'); }
  movieRecommendations(id: number) { return this.get<MovieLookup[]>(`movies/${id}/recommendations`); }
  movieReviews(id: number) { return this.get<TitleReview[]>(`movies/${id}/reviews`); }
  similarMovies(id: number) { return this.get<MovieLookup[]>(`movies/${id}/similar`); }
  movieCredits(id: number) { return this.get<Credits>(`movies/${id}/credits`); }
  /** Any TMDB movie, whether or not it is in the library. */
  tmdbMovie(tmdbId: number) { return this.get<MovieDetails>(`movies/tmdb/${tmdbId}`); }
  tmdbMovieRecommendations(tmdbId: number) { return this.get<MovieLookup[]>(`movies/tmdb/${tmdbId}/recommendations`); }
  tmdbMovieReviews(tmdbId: number) { return this.get<TitleReview[]>(`movies/tmdb/${tmdbId}/reviews`); }
  tmdbSimilarMovies(tmdbId: number) { return this.get<MovieLookup[]>(`movies/tmdb/${tmdbId}/similar`); }
  /** Replaces the editable fields; `languages` null = use the global default. */
  /** `libraryId` moves the movie to another movie library (its files stay); undefined keeps it. */
  updateMovie(id: number, monitored: boolean, qualityProfileId: number, minimumAvailability: MinimumAvailability | undefined, languages: string[] | null,
    libraryId?: number) {
    return this.put<void>(`movies/${id}`, { monitored, qualityProfileId, minimumAvailability: minimumAvailability ?? null, languages, libraryId });
  }
  /** Alternate titles of a movie or series: metadata and scene titles, then the user's own. */
  alternateTitles(kind: 'movies' | 'series', id: number) { return this.get<AlternateTitle[]>(`${kind}/${id}/titles`); }
  /** Replaces the user's own alternate titles; metadata and scene titles stay. */
  setAlternateTitles(kind: 'movies' | 'series', id: number, titles: AlternateTitleInput[]) {
    return this.put<AlternateTitle[]>(`${kind}/${id}/titles`, { titles });
  }
  deleteMovie(id: number, deleteFiles: boolean) { return this.delete<void>(`movies/${id}`, { deleteFiles }); }
  /** Deletes a movie's file from disk; `unmonitor` also unmonitors the movie. */
  deleteMovieFile(id: number, unmonitor = false) { return this.delete<void>(`moviefiles/${id}`, { unmonitor }); }
  refreshMovie(id: number) { return this.post<CommandInfo>(`movies/${id}/refresh`); }
  movieOrganizePreview(id: number) { return this.get<OrganizePreview>(`movies/${id}/organize`); }
  organizeMovie(id: number, renameFolder: boolean) { return this.post<CommandInfo>(`movies/${id}/organize`, { renameFolder }); }
  searchMovie(id: number) { return this.post<CommandInfo>(`movies/${id}/search`); }
  /** Interactive search, streamed (see `ReleaseSearch`). */
  movieReleasesStream(id: number, onEvent: (e: SearchStreamEvent<ReleaseDecision>) => void, signal: AbortSignal) {
    return this.stream(`movies/${id}/releases`, {}, onEvent, signal);
  }
  grabMovieRelease(id: number, release: ReleaseInfo) { return this.post<unknown>(`movies/${id}/releases/grab`, { release }); }
  /** A page of history, sorted, filtered and paged on the server. */
  history(query: HistoryQuery = {}) {
    return this.get<HistoryPage>('history', { ...query });
  }
  /** Blocklists a grabbed or failed release; a download of it still in progress is removed. */
  blocklistHistory(id: number) { return this.post<void>(`history/${id}/blocklist`); }
  blocklist(page = 1, pageSize = 50) { return this.get<{ total: number; items: BlocklistItem[] }>('blocklist', { page, pageSize }); }
  deleteBlocklistEntry(id: number) { return this.delete<void>(`blocklist/${id}`); }
  clearBlocklist() { return this.delete<void>('blocklist'); }

  // Notifications (the bell): everything the signed-in user should look at.
  notifications() { return this.get<AppNotification[]>('notifications'); }
  dismissNotification(id: string) { return this.delete<void>(`notifications/${encodeURIComponent(id)}`); }
  dismissAllNotifications() { return this.delete<void>('notifications'); }
  /** Watched movies waiting for an answer: the caller's requests, or every one for staff. */
  watchedMovies() { return this.get<WatchedMoviePage>('watched'); }
  /** Whether watched movies are asked about at all; the full list isn't needed to know. */
  watchedEnabled() { return this.get<{ enabled: boolean }>('watched/enabled'); }
  answerWatchedMovie(id: number, action: WatchedMovieAction) { return this.post<WatchedMovieResult>(`watched/${id}/${action}`); }

  // Background tasks (the tasks menu in the top bar): long-running work such as subtitle syncs, the caller's own (plus automatic ones for staff).
  backgroundTasks() { return this.get<BackgroundTask[]>('system/background-tasks'); }
  cancelBackgroundTask(id: string) { return this.post<void>(`system/background-tasks/${encodeURIComponent(id)}/cancel`); }
  /** Hides a finished task. */
  dismissBackgroundTask(id: string) { return this.delete<void>(`system/background-tasks/${encodeURIComponent(id)}`); }
  /** Hides every finished task. */
  dismissFinishedBackgroundTasks() { return this.delete<void>('system/background-tasks'); }

  // Requests: users ask for titles, staff approve (adds them) or decline.
  /** A page of requests; `sort` is one of the server's keys (newest first by default). */
  requests(status?: RequestStatus, page = 1, sort: { sort?: RequestSortKey; desc?: boolean } = {}) {
    return this.get<MediaRequestPage>('requests', { status, page, ...sort });
  }
  /** The open add request for a TMDB title, or null. */
  requestFor(mediaType: MediaType, tmdbId: number) { return this.get<MediaRequest | null>(`requests/tmdb/${mediaType}/${tmdbId}`); }
  /** Open download and quality requests for a library movie or series. */
  libraryRequests(mediaType: MediaType, libraryId: number) { return this.get<MediaRequest[]>(`requests/library/${mediaType}/${libraryId}`); }
  createRequest(mediaType: MediaType, tmdbId: number) { return this.post<MediaRequest>('requests', { mediaType, tmdbId, kind: 'Add' }); }
  requestDownload(mediaType: MediaType, libraryId: number, scope?: { seasonNumber?: number; episodeNumber?: number }) {
    return this.post<MediaRequest>('requests', { mediaType, kind: 'Download', libraryId, ...scope });
  }
  requestQuality(mediaType: MediaType, libraryId: number, qualityProfileId: number) {
    return this.post<MediaRequest>('requests', { mediaType, kind: 'Quality', libraryId, qualityProfileId });
  }
  approveRequest(id: number, options: ApproveRequestOptions = {}) { return this.post<MediaRequest>(`requests/${id}/approve`, options); }
  declineRequest(id: number, reason?: string) { return this.post<MediaRequest>(`requests/${id}/decline`, { reason: reason || null }); }
  deleteRequest(id: number) { return this.delete<void>(`requests/${id}`); }
  /** The caller has seen how their requests were handled: clears the approved/declined notifications. */
  markRequestsSeen() { return this.post<void>('requests/seen'); }

  // Subscriptions: library titles a user follows (calendar and list "My titles").
  subscriptions() { return this.get<Subscription[]>('subscriptions'); }
  subscriptionState(mediaType: MediaType, id: number) { return this.get<SubscriptionState>(`subscriptions/${mediaType}/${id}`); }
  subscribe(mediaType: MediaType, id: number) { return this.put<void>(`subscriptions/${mediaType}/${id}`, {}); }
  unsubscribe(mediaType: MediaType, id: number) { return this.delete<void>(`subscriptions/${mediaType}/${id}`); }
  /** Staff: users who follow at least one title. */
  subscribers() { return this.get<Subscriber[]>('subscriptions/users'); }

  /** Follows or unfollows several library titles at once. */
  /** The caller stops following every finished series (ended, everything aired downloaded). */
  unfollowFinishedSeries() { return this.post<BulkResult>('subscriptions/series/unfollow-finished', {}); }
  /** Admins: stop monitoring every finished series. */
  unmonitorFinishedSeries() { return this.post<BulkResult>('series/finished/unmonitor', {}); }
  bulkSubscribe(mediaType: MediaType, ids: number[], subscribed: boolean) {
    return this.post<BulkResult>('subscriptions/bulk', { mediaType, ids, subscribed });
  }

  // Bulk actions on library titles (movies or series), for the tables' multi-selection.
  bulkEdit(mediaType: MediaType, ids: number[], changes: { monitored?: boolean; qualityProfileId?: number; libraryId?: number }) {
    return this.put<BulkResult>(`${libraryPath(mediaType)}/bulk`, { ids, ...changes });
  }
  bulkSearch(mediaType: MediaType, ids: number[]) { return this.post<CommandInfo>(`${libraryPath(mediaType)}/bulk/search`, { ids }); }
  bulkRefresh(mediaType: MediaType, ids: number[]) { return this.post<CommandInfo>(`${libraryPath(mediaType)}/bulk/refresh`, { ids }); }
  /** What organizing several titles (a selection, a library) would change. */
  bulkOrganizePreview(mediaType: MediaType, ids: number[]) { return this.post<BulkOrganizePreview>(`${libraryPath(mediaType)}/bulk/organize/preview`, { ids }); }
  bulkOrganize(mediaType: MediaType, ids: number[], renameFolder: boolean) {
    return this.post<CommandInfo>(`${libraryPath(mediaType)}/bulk/organize`, { ids, renameFolder });
  }
  bulkDelete(mediaType: MediaType, ids: number[], deleteFiles: boolean) {
    return this.post<BulkResult>(`${libraryPath(mediaType)}/bulk/delete`, { ids, deleteFiles });
  }

  // Series
  seriesList(query?: SeriesListQuery) { return this.get<SeriesListPage>('series', query as Record<string, string | number | boolean | null | undefined>); }
  seriesIds(query?: Omit<SeriesListQuery, 'page' | 'pageSize'>) {
    return this.get<number[]>('series/ids', query as Record<string, string | number | boolean | null | undefined>);
  }
  series(id: number) { return this.get<Series>(`series/${id}`); }
  seriesLinks(id: number) { return this.get<MediaServerLink[]>(`series/${id}/mediaserver-links`); }
  /** The series' watched episodes on each media server set up to report it. */
  seriesPlayStatus(id: number) { return this.get<SeriesPlayStatus[]>(`series/${id}/playstatus`); }
  episodes(seriesId: number) { return this.get<Episode[]>(`series/${seriesId}/episodes`); }
  episodeLinks(seriesId: number, episodeId: number) { return this.get<MediaServerLink[]>(`series/${seriesId}/episodes/${episodeId}/mediaserver-links`); }
  lookupSeries(term: string) { return this.get<SeriesLookup[]>('series/lookup', { term }); }
  addSeries(req: { tmdbId?: number; tvdbId?: number; qualityProfileId: number; rootFolderPath: string; monitor: MonitorMode; seasonFolder: boolean; searchForMissing: boolean; title?: string }) {
    return this.post<Series>('series', req);
  }
  discoverSeries(list: SeriesDiscoverList, page = 1) { return this.get<DiscoverPage<SeriesLookup>>(`series/discover/${list}`, { page }); }
  seriesForYou() { return this.get<SeriesLookup[]>('series/discover/for-you'); }
  seriesRecommendations(id: number) { return this.get<SeriesLookup[]>(`series/${id}/recommendations`); }
  seriesReviews(id: number) { return this.get<TitleReview[]>(`series/${id}/reviews`); }
  similarSeries(id: number) { return this.get<SeriesLookup[]>(`series/${id}/similar`); }
  seriesCredits(id: number) { return this.get<Credits>(`series/${id}/credits`); }
  /** TMDB details of a library episode; null when TMDB doesn't know it. */
  episodeDetails(seriesId: number, episodeId: number) { return this.get<EpisodeDetails | null>(`series/${seriesId}/episodes/${episodeId}/details`); }
  /** Media info read from an episode file; null when it hasn't been read (or couldn't be). */
  episodeFileMediaInfo(seriesId: number, fileId: number) { return this.get<MediaInfo | null>(`series/${seriesId}/episodefiles/${fileId}/mediainfo`); }
  /** Any TMDB show, whether or not it is in the library. */
  tmdbSeries(tmdbId: number) { return this.get<SeriesDetails>(`series/tmdb/${tmdbId}`); }
  tmdbSeason(tmdbId: number, season: number) { return this.get<SeasonDetails>(`series/tmdb/${tmdbId}/season/${season}`); }
  tmdbEpisode(tmdbId: number, season: number, episode: number) { return this.get<EpisodeDetails>(`series/tmdb/${tmdbId}/season/${season}/episode/${episode}`); }
  tmdbSeriesRecommendations(tmdbId: number) { return this.get<SeriesLookup[]>(`series/tmdb/${tmdbId}/recommendations`); }
  tmdbSeriesReviews(tmdbId: number) { return this.get<TitleReview[]>(`series/tmdb/${tmdbId}/reviews`); }
  tmdbSimilarSeries(tmdbId: number) { return this.get<SeriesLookup[]>(`series/tmdb/${tmdbId}/similar`); }

  // People
  lookupPeople(term: string) { return this.get<PersonLookup[]>('people/lookup', { term }); }

  // Keywords
  lookupKeywords(term: string) { return this.get<KeywordLookup[]>('keywords/lookup', { term }); }
  keyword(id: number) { return this.get<KeywordLookup>(`keywords/${id}`); }
  /** Movies tagged with every one of the keywords, most popular first. */
  moviesByKeywords(ids: readonly number[], page = 1) { return this.get<DiscoverPage<MovieLookup>>('movies/discover/keywords', { keywords: ids.join(','), page }); }
  /** Shows tagged with every one of the keywords, most popular first. */
  seriesByKeywords(ids: readonly number[], page = 1) { return this.get<DiscoverPage<SeriesLookup>>('series/discover/keywords', { keywords: ids.join(','), page }); }
  person(tmdbId: number) { return this.get<PersonDetails>(`people/${tmdbId}`); }
  /** Scores and facts from the ratings provider (IMDb, Rotten Tomatoes, Metacritic, rating, awards…); null (HTTP 204) when ratings are off or their provider has nothing. */
  ratings(imdbId: string) { return this.get<OmdbInfo | null>(`ratings/${encodeURIComponent(imdbId)}`); }
  /** Replaces the editable fields; `languages` null = use the global default. */
  /** `title`: undefined keeps the current title, blank restores the metadata title. `libraryId`, `numbering`, `continuousNumbering`: undefined keeps them. */
  updateSeries(id: number, monitored: boolean, qualityProfileId: number, seasonFolder: boolean, languages: string[] | null, title?: string,
    libraryId?: number, numbering?: EpisodeNumbering, continuousNumbering?: boolean) {
    return this.put<void>(`series/${id}`, { monitored, qualityProfileId, seasonFolder, languages, title, libraryId, numbering, continuousNumbering });
  }
  deleteSeries(id: number, deleteFiles: boolean) { return this.delete<void>(`series/${id}`, { deleteFiles }); }
  monitorSeason(seriesId: number, season: number, monitored: boolean) { return this.put<void>(`series/${seriesId}/seasons/${season}`, { monitored }); }
  monitorEpisode(id: number, monitored: boolean) { return this.put<void>(`episodes/${id}`, { monitored }); }
  refreshSeries(id: number) { return this.post<CommandInfo>(`series/${id}/refresh`); }
  seriesOrganizePreview(id: number) { return this.get<OrganizePreview>(`series/${id}/organize`); }
  organizeSeries(id: number, renameFolder: boolean) { return this.post<CommandInfo>(`series/${id}/organize`, { renameFolder }); }
  searchSeries(id: number, seasonNumber?: number, episodeIds?: number[]) {
    return this.post<CommandInfo>(`series/${id}/search`, { seasonNumber: seasonNumber ?? null, episodeIds: episodeIds ?? null });
  }
  /** Interactive search for a season or an episode, streamed (see `ReleaseSearch`). */
  seriesReleasesStream(id: number, season: number | undefined, episodeId: number | undefined,
    onEvent: (e: SearchStreamEvent<EpisodeRelease>) => void, signal: AbortSignal) {
    return this.stream(`series/${id}/releases`, { season, episodeId }, onEvent, signal);
  }
  grabSeriesRelease(id: number, release: ReleaseInfo) { return this.post<unknown>(`series/${id}/releases/grab`, { release }); }
  /** Deletes an episode file from disk; `unmonitor` also unmonitors its episodes. */
  deleteEpisodeFile(id: number, unmonitor = false) { return this.delete<void>(`episodefiles/${id}`, { unmonitor }); }
  /** Deletes several episode files from disk (a season's); `unmonitor` also unmonitors their episodes. */
  deleteEpisodeFiles(ids: number[], unmonitor = false) { return this.post<BulkResult>('episodefiles/bulk/delete', { ids, unmonitor }); }
  /** Video files in the series folder that are not in the library. */
  untrackedFiles(seriesId: number) { return this.get<UntrackedFile[]>(`series/${seriesId}/untrackedfiles`); }
  /** Deletes one file listed by `untrackedFiles` from disk; `path` is relative to the series folder. */
  deleteUntrackedFile(seriesId: number, path: string) {
    return this.delete<void>(`series/${seriesId}/untrackedfiles/${path.split('/').map(encodeURIComponent).join('/')}`);
  }
  /** Deletes several files listed by `untrackedFiles` from disk. */
  deleteUntrackedFiles(seriesId: number, paths: string[]) { return this.post<BulkResult>(`series/${seriesId}/untrackedfiles/bulk/delete`, { paths }); }

  // Calendar
  /** Library releases between two ISO dates (inclusive); `user` = 'me' or a user id limits them to that user's titles. */
  calendar(start: string, end: string, user?: 'me' | number | null) { return this.get<CalendarEntry[]>('calendar', { start, end, user }); }

  // Subtitles
  /** Audio languages releases can be filtered by, plus the global wanted ones. */
  languages() { return this.get<LanguageCatalog>('languages'); }
  subtitleLanguages() { return this.get<Language[]>('subtitles/languages'); }
  subtitleProviders() { return this.get<SubtitleProvider[]>('subtitles/providers'); }
  /** Tests the given provider with these (unsaved) settings, or every provider when none is given. */
  testSubtitleProviders(settings: SubtitleSettings, provider?: string) {
    const query = provider ? `?provider=${encodeURIComponent(provider)}` : '';
    return this.post<{ name: string; success: boolean; message: string }[]>(`subtitles/providers/test${query}`, settings);
  }
  /** The plugins of one kind, e.g. "subtitles". */
  plugins(kind: string) { return this.get<PluginList>(`plugins/${kind}`); }
  /** Loads plugins that are new or changed on the server, and drops deleted ones. */
  scanPlugins(kind: string) { return this.post<PluginList>(`plugins/${kind}/scan`, {}); }
  loadPlugin(kind: string, id: string) { return this.post<PluginList>(`plugins/${kind}/${encodeURIComponent(id)}/load`, {}); }
  unloadPlugin(kind: string, id: string) { return this.post<PluginList>(`plugins/${kind}/${encodeURIComponent(id)}/unload`, {}); }
  /** Subtitles (external files plus tracks inside the video) of a movie, a whole series or one video file. */
  subtitleFiles(filter: { movieId?: number; seriesId?: number; movieFileId?: number; episodeFileId?: number }) { return this.get<SubtitleFile[]>('subtitles/files', filter); }
  /** A slice of the external subtitles that duplicate an embedded track, sorted by title. */
  redundantSubtitles(query: { offset: number; limit: number }) { return this.get<RedundantSubtitlePage>('subtitles/redundant', query); }
  wantedSubtitleLanguages() { return this.get<WantedSubtitleLanguages>('subtitles/wanted-languages'); }
  wanted(list: WantedList, query: WantedQuery & { page: number; pageSize: number }) {
    return this.get<WantedPage>(`wanted/${list}`, query as unknown as Record<string, string | number | boolean | null | undefined>);
  }
  wantedIds(list: WantedList, query: WantedQuery) {
    return this.get<number[]>(`wanted/${list}/ids`, query as unknown as Record<string, string | number | boolean | null | undefined>);
  }
  wantedCounts() { return this.get<WantedCounts>('wanted/counts'); }
  /** Searches the indexers for the given wanted items (or everything matching `q`) and downloads the best releases. */
  searchWanted(list: WantedList, type: WantedType, ids: number[] | null, q?: string) {
    return this.post<CommandInfo>(`wanted/${list}/search?type=${type}${q ? `&q=${encodeURIComponent(q)}` : ''}`, { ids });
  }

  /** One page of the files missing a wanted language, sorted on the server, with the totals per filter. */
  wantedSubtitles(query: WantedSubtitleQuery & { page: number; pageSize: number }) {
    return this.get<WantedSubtitlePage>('subtitles/wanted', query as Record<string, string | number | boolean | null | undefined>);
  }
  /** Lets the scheduled search try a movie or episode file marked "not found" again (every marked file when omitted). */
  retrySubtitles(ref: SubtitleFileRef = {}) {
    return this.post<{ count: number }>('subtitles/retry', { movieFileId: ref.movieFileId ?? null, episodeFileId: ref.episodeFileId ?? null });
  }
  /** Marks every movie and episode file missing a wanted language "not found": the scheduled search stops retrying them. */
  markAllSubtitlesNotFound() { return this.post<{ count: number }>('subtitles/not-found', {}); }
  /** Marks one movie or episode file "not found": the scheduled search stops retrying it until it is retried. */
  markSubtitlesNotFound(ref: SubtitleFileRef) {
    return this.post<{ count: number }>('subtitles/not-found', { movieFileId: ref.movieFileId ?? null, episodeFileId: ref.episodeFileId ?? null });
  }
  /** Searches one file, a whole movie or series (every wanted language, upgrading existing ones), or all wanted files when empty. */
  searchSubtitles(ref: SubtitleFileRef & { movieId?: number; seriesId?: number; providers?: string[]; notFound?: boolean } = {}) {
    return this.post<CommandInfo>('subtitles/search', {
      movieFileId: ref.movieFileId ?? null, episodeFileId: ref.episodeFileId ?? null, movieId: ref.movieId ?? null, seriesId: ref.seriesId ?? null,
      ...(ref.providers?.length ? { providers: ref.providers } : {}),
      ...(ref.notFound != null ? { notFound: ref.notFound } : {}),
    });
  }
  /** Every provider result for a file, scored; `language` narrows it to one or a few languages (all wanted ones otherwise). */
  subtitleCandidates(ref: SubtitleFileRef, language?: string | readonly string[]) {
    const languages = typeof language === 'string' ? language : language?.length ? language.join(',') : undefined;
    return this.get<SubtitleCandidates>('subtitles/candidates', { ...ref, language: languages });
  }
  /** Best subtitle per missing language, ignoring the minimum score; downloads nothing. */
  bestSubtitleMatches(ref: SubtitleFileRef) { return this.get<BestSubtitleMatches>('subtitles/best-match', { ...ref }); }
  /** manual: picked by hand (automatic upgrades leave it alone); false for best-match picks, which may still be upgraded. */
  downloadSubtitle(ref: SubtitleFileRef, candidate: SubtitleCandidate, score: number, manual = true) {
    return this.post<SubtitleFile>('subtitles/download', { ...ref, candidate, score, manual });
  }
  deleteSubtitle(id: number) { return this.delete<void>(`subtitles/${id}`); }
  deleteSubtitles(ids: number[]) { return this.post<BulkResult>('subtitles/bulk/delete', { ids }); }
  /** Resyncs a subtitle against the video in the background; the result lands on the subtitle (syncNote). */
  syncSubtitle(id: number) { return this.post<CommandInfo>(`subtitles/${id}/sync`, {}); }
  /** Moves every cue by offsetMs (negative = earlier). */
  shiftSubtitle(id: number, offsetMs: number) { return this.post<SubtitleFile>(`subtitles/${id}/shift`, { offsetMs }); }
  subtitleSyncTools() { return this.get<SubtitleSyncTools>('subtitles/sync/tools'); }

  // Re-encoding
  transcodeStatus() { return this.get<TranscodeStatus>('transcoding/status'); }
  transcodeQueueCount() { return this.get<TranscodeQueueCount>('transcoding/queue/count'); }
  /** days: 7, 30, 90, 365 or 0 (all time); days start at the browser's midnight. */
  transcodeStatistics(days: number) {
    return this.get<TranscodeStatistics>('transcoding/stats', { days, offset: -new Date().getTimezoneOffset() });
  }
  /** Forgets the stored re-encoding statistics (admins only); the history stays. */
  resetTranscodeStatistics() { return this.delete<void>('transcoding/stats'); }
  pauseTranscoding() { return this.post<void>('transcoding/pause'); }
  resumeTranscoding() { return this.post<void>('transcoding/resume'); }
  /** Admins only. */
  transcodeSettings() { return this.get<TranscodeSettings>('transcoding/settings'); }
  saveTranscodeSettings(settings: TranscodeSettings) { return this.put<TranscodeSettings>('transcoding/settings', settings); }
  transcodeRules() { return this.get<TranscodeRule[]>('transcoding/rules'); }
  saveTranscodeRules(rules: TranscodeRule[]) { return this.put<TranscodeRule[]>('transcoding/rules', rules); }
  transcodePresets() { return this.get<TranscodeRule[]>('transcoding/presets'); }
  transcodeEncoders() { return this.get<TranscodeCapabilities>('transcoding/encoders'); }
  detectTranscodeEncoders() { return this.post<TranscodeCapabilities>('transcoding/encoders/detect'); }
  /** Files the rules (saved ones, or `rules`) would re-encode in the scope (the whole library when empty); queues nothing. */
  previewTranscode(scope: TranscodeScope = {}, rules?: TranscodeRule[]) { return this.post<TranscodeScanResult>('transcoding/preview', { ...scope, rules: rules ?? null }); }
  /** Queues the matching files of a movie, series, season or file, ignoring the minimum age and "not worth it" marks. */
  queueTranscode(scope: TranscodeScope) { return this.post<TranscodeScanResult>('transcoding/queue', scope); }
  scanTranscode() { return this.post<void>('transcoding/scan'); }
  transcodeJobs(query: { status: 'active' | 'history'; page: number; pageSize: number; movieId?: number; seriesId?: number } & TranscodeHistoryQuery) {
    return this.get<TranscodeJobPage>('transcoding/jobs', query);
  }
  /** Which list holds a job and where, for links that open it. */
  transcodeJob(id: number) { return this.get<TranscodeJobDetail>(`transcoding/jobs/${id}`); }

  transcodeJobPosition(id: number) { return this.get<TranscodeJobPosition>(`transcoding/jobs/${id}/position`); }
  /** Every job id of a list in its order (capped like bulk requests), for "Select all" across pages. */
  transcodeJobIds(query: { status: 'active' | 'history'; movieId?: number; seriesId?: number } & TranscodeHistoryQuery) {
    return this.get<number[]>('transcoding/jobs/ids', query);
  }
  /** Cancels a queued or running job, or removes a finished one from the history. */
  deleteTranscodeJob(id: number) { return this.delete<void>(`transcoding/jobs/${id}`); }
  /** Cancels waiting jobs, stops running ones and removes finished ones from the history. */
  deleteTranscodeJobs(ids: number[]) { return this.post<TranscodeBulkDeleteResult>('transcoding/jobs/bulk/delete', { ids }); }
  retryTranscodeJob(id: number) { return this.post<void>(`transcoding/jobs/${id}/retry`); }
  /** Moves a waiting job right before or right after another waiting one. */
  moveTranscodeJob(id: number, to: { beforeId: number } | { afterId: number }) { return this.post<void>(`transcoding/jobs/${id}/move`, to); }
  clearFailedTranscodeJobs() { return this.delete<{ removed: number }>('transcoding/jobs'); }
  transcodeExclusion(ref: { movieId?: number; seriesId?: number }) { return this.get<TranscodeExclusion>('transcoding/exclusions', ref); }
  setTranscodeExclusion(ref: { movieId?: number; seriesId?: number }, excluded: boolean) {
    return this.put<TranscodeExclusion>('transcoding/exclusions', { movieId: ref.movieId ?? null, seriesId: ref.seriesId ?? null, excluded });
  }

  // Library import
  scanMovieImport(rootFolderId: number) { return this.get<MovieImportCandidate[]>('movies/import/scan', { rootFolderId }); }
  importMovies(items: { path: string; tmdbId: number; qualityProfileId: number; monitored: boolean; searchForMovie: boolean; minimumAvailability: MinimumAvailability; rename: boolean }[]) {
    return this.post<CommandInfo>('movies/import', items);
  }
  scanSeriesImport(rootFolderId: number) { return this.get<SeriesImportCandidate[]>('series/import/scan', { rootFolderId }); }
  importSeries(items: { path: string; tmdbId?: number; tvdbId?: number; qualityProfileId: number; monitor: MonitorMode; searchForMissing: boolean; rename: boolean }[]) {
    return this.post<CommandInfo>('series/import', items);
  }
}
