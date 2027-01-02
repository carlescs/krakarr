# Krakarr

Single-container replacement for Radarr, Sonarr, Bazarr, Prowlarr and qBittorrent.
.NET 11 backend (modular monolith) + Angular 22 / Tailwind CSS 4 frontend. See README.md for the full overview.

## Git workflow

- **Never push directly to `main`.** Work on a branch, open a pull request, and merge it (squash) only once every CI check is green. Don't merge with failing or pending checks.
- Commit messages **and the PR title** must follow Conventional Commits (`feat:`, `fix:`, `perf:`, `refactor:`, `docs:`, `test:`, `build:`, `ci:`, `chore:`; `!` or a `BREAKING CHANGE:` footer for breaking changes). CI rejects other messages, and the squash commit on `main` takes the PR title.
- The commit type drives the release: `feat` → minor, `fix`/`perf` → patch. Merging into `main` publishes the `edge` image and releases automatically when warranted. Never create `v*` tags by hand; use the Release workflow ("Run workflow") for manual versions.

## Layout

- `src/Krakarr.Host`: ASP.NET Core host, auth, settings/system endpoints, SignalR, serves the SPA from `wwwroot`.
- `src/Krakarr.Core`: domain entities, quality catalogue, settings records, scheduler/command queue.
- `src/Krakarr.Data`: `KrakarrDbContext`. Migrations live in `Krakarr.Data.Sqlite` and `Krakarr.Data.Postgres`.
- Feature modules: `Krakarr.Indexers`, `Krakarr.Downloads` (built-in MonoTorrent, external clients such as qBittorrent, each a plugin, and direct HTTP downloads in `Direct/`), `Krakarr.Movies`, `Krakarr.Series` (TMDB or TheTVDB, chosen in settings), `Krakarr.Subtitles` (OpenSubtitles.com, SubDL, YIFY Subtitles, Subdivx/SubX, Subtitulamos.tv, Gestdown/Addic7ed; each a plugin in `src/Plugins` that implements `ISubtitleProvider`), `Krakarr.Transcoding` (rule-based ffmpeg re-encoding; external tools run through `Krakarr.Core/Processes/ExternalProcess`), `Krakarr.Notifications` (messages to Discord, Telegram, ntfy, Gotify and webhooks; each a plugin), `Krakarr.MediaServers` (rescans, play status and links on Jellyfin, Emby and Plex; each a plugin), `Krakarr.Media` (parser, naming, file transfer, download contents).
- Movies and Series follow the same shape: a metadata client (TMDB transport shared in `Krakarr.Core/Metadata/TmdbApi`; series go through `ISeriesMetadata`, which picks `TmdbTvClient` or `TvdbClient`), `*DecisionEngine` (pure, unit tested), `*Service` (add/search/grab), `*ImportService` and RSS/refresh tasks (`IScheduledTask`), `LibraryImport/` (folder matching + in-place import of existing libraries), and `*Endpoints`.
- `web/`: Angular app. It builds into `src/Krakarr.Host/wwwroot`, which is gitignored.
- `tests/`: xUnit v3 projects, run on Microsoft.Testing.Platform.

## Commands

```bash
dotnet run --project src/Krakarr.Host                          # also builds the web UI (needs Node 22+)
dotnet test --solution Krakarr.slnx -p:SkipWebBuild=true       # .NET tests
cd web && npx ng build && npx ng test --watch=false            # frontend build + tests
```

- Pass `-p:SkipWebBuild=true` to skip the MSBuild web UI build. Docker and CI do this because they build the UI separately.
- PostgreSQL tests (`tests/Krakarr.Host.Tests/Postgres`) start a `postgres:17-alpine` container with Testcontainers, so they need Docker. Without it they are skipped locally and fail on CI (`CI` set). `KRAKARR_TEST_POSTGRES` (a connection string for a user that may create databases) uses that server instead.
  - To run an API suite on both databases, make the class `abstract` and add `XSqliteTests : X, IClassFixture<KrakarrFactory>` and `XPostgresTests : X, IClassFixture<PostgresKrakarrFactory>` (its constructor calls `factory.SkipIfUnavailable()`); see `ListSortingTests`. Each Postgres factory gets its own database, cloned from a template migrated once.
  - Tests on the `DbContext` alone use `PostgresDatabase`: one migrated database per class, emptied by Respawn before each test.
- Schema change: add a migration for **both** providers:
  ```bash
  dotnet tool restore
  dotnet ef migrations add <Name> --project src/Krakarr.Data.Sqlite --startup-project src/Krakarr.Data.Sqlite --output-dir Migrations
  dotnet ef migrations add <Name> --project src/Krakarr.Data.Postgres --startup-project src/Krakarr.Data.Postgres --output-dir Migrations
  ```

## Conventions

- Package versions are managed centrally in `Directory.Packages.props`, and `Directory.Build.props` sets the shared build options.
- Each module exposes `AddKrakarr<Module>()` for DI and `Map<Module>Endpoints()` for minimal API routes under `/api/v1`.
- Roles (`Admin`, `Manager`, `User`) are enforced centrally by `RoleAccess` (`Krakarr.Host/Auth`), keyed on method and path. Endpoints not listed there need `Manager`, so add a rule when plain users need a new endpoint. In the UI, gate actions with `Auth.isStaff()`/`isAdmin()` and routes with `roleGuard`.
- Notifications (the bell in the top bar): implement `INotificationSource` (`Krakarr.Core/Notifications`), register it as scoped, and publish `EventNames.NotificationsUpdated` when its state changes. Sources run on every bell refresh, so use cheap aggregate queries and filter by the caller's role. `GET /api/v1/notifications` aggregates them; `RequestNotificationSource` is the example.
- Notification services (`Krakarr.Notifications`, `/api/v1/notification-agents`) are fed by the history: publishing a `HistoryEntry` with `EventNames.HistoryAdded` is enough (`IHistoryObserver`). Set its `Notice` for what the entry doesn't say: an upgrade, the episodes, or `Silent` when it isn't news.
- During a rolling update two instances share the config directory and database. A `BackgroundService` that touches shared state (database, files, torrents) first awaits `InstanceLease.WhenActiveAsync` (`Krakarr.Core/Hosting`), which completes once the old instance has exited. One that only handles this instance's own requests (push, media server refreshes) needn't.
- Long-running work the user should follow (e.g. subtitle syncs) reports to `BackgroundTasks` (`Krakarr.Core/Jobs`): `Queue` returns a token that its Cancel trips, then `Stage`/`Report`/`Complete`. Pass the starting user as `ownerId`: only they see it (automatic work, with no owner, shows to staff). It lists in the tasks menu of the top bar, not in the notification bell. `SubtitleSyncProgress` is the example.
- Libraries (`Library`, the navigation's Movies/Series/Anime… sections) hold one `MediaType` each and are all alike: behaviour comes from their settings (`DefaultNumbering`, `SearchCategories`, defaults), never from ids or names. Root folders belong to a library, and a title's `LibraryId` comes from the root folder it is added to (`LibraryPaths.LibraryOf`). The migrations seed ids 1 (Movies) and 2 (Series); rows saved with `LibraryId` 0 go to the first library of their type. A series' `Numbering` overrides its library's (`Series.EffectiveNumbering`: season, absolute or daily, which needs `Series.Library` loaded).
- A path that comes from a request is checked before it is listed or written to: `KrakarrPaths.Protected` (config directory and system folders are off limits) and `PathGuard.IsInside(allowedRoots, path)` (`Krakarr.Core/Files`), which resolves `..` and symlinks.
- Stored secrets never leave the API: mask them with `Secrets.Hide` and merge them back with `Secrets.Restore` (`Krakarr.Core/Configuration`). When the secret goes to a configurable address, pass both URLs and refuse the request (tests included) while `Secrets.Problem` reports one.
- A `ReleaseInfo` from an indexer may hold its API key or a passkey in `Guid` and the links. Endpoints return it only through `ReleaseLinks.Hide` (`Krakarr.Core/Domain`; `SearchStream.Result` does it for streams) and grab it with `ReleaseLinks.Restore`.
- Tracker addresses and magnet links may hold a passkey. `TorrentDetails` goes out only through `TorrentPrivacy.Hide` (`Krakarr.Downloads`), and `Download.MagnetUri` is never serialized.
- Other code talks to downloads only through `ITorrentEngine`, which `DownloadClientRouter` points at the selected client. Direct HTTP downloads are added through `IDirectDownloads` and run next to it; from then on they are `ITorrentEngine` downloads too (`DownloadClients.Direct`, with a hash of the address as `InfoHash`).
- Plugins of any kind are loaded by `src/Krakarr.Plugins` and listed under `/api/v1/plugins/{kind}`. To add a kind: a contract in its module, a `PluginHost<TContract, TSettings>` registered with `AddPluginHost`, a `PluginProxy` that implements the contract and makes every call into the plugin through `CallAsync`/`Ask`, and an entry for its `Krakarr.<Kind>.*` projects in both `Krakarr.Host.csproj` and `src/Plugins/Directory.Build.props`; the UI shows `<kr-plugins kind="…">`. A contract holds no `KrakarrDbContext`, entities or DI container. Settings a plugin declares are `PluginField`s with `PluginValues` (`Krakarr.Core/Plugins`): return them through `PluginFields.Hide`, take them in through `PluginFields.Restore`, refuse the request while `PluginFields.Problem` reports one, and show them with `<kr-plugin-fields>`.
- Every subtitle provider is a plugin (loaded by `SubtitlePlugins`, the `PluginHost` of its kind). Those Krakarr comes with are the projects `src/Plugins/Krakarr.Subtitles.*`, one each, that `Krakarr.Host` ships in `plugins/subtitles` next to the app without referencing them; a new folder there is picked up by itself (add it to `Krakarr.slnx`). Others are DLLs in `<config>/plugins/subtitles`. Each has its own collectible load context so it can be unloaded, and one instance that serves all calls. Take providers from `SubtitleService.Providers` each time instead of keeping them, and never register or cache a plugin's types (DI, static dictionaries, the default `JsonSerializerOptions`), or it can't be freed. `ISubtitleProvider` and the types it uses are what plugins compile against: changing them breaks existing plugins. `samples/Krakarr.Subtitles.SamplePlugin` is the example, and what the tests load.
- Every notification service is a plugin too (`NotificationPlugins`; the projects `src/Plugins/Krakarr.Notifications.*`) that implements `INotificationService`, mostly through `HttpNotificationService`. Look them up with `NotificationSender.Find` each time. A `NotificationAgent` stores the service's name and its settings by key, and stays when the plugin is gone. Build JSON bodies as a `JsonObject`: serializing a plugin's own (or anonymous) types keeps the plugin in memory.
- Every external download client is a plugin too (`DownloadClientPlugins` in `Krakarr.Downloads`; the projects `src/Plugins/Krakarr.Downloads.*`) that implements `IDownloadClient`: it only translates to and from the client's API, with the paths the client sees and a hash Krakarr read from the magnet link or torrent file. `ExternalDownloadClient` does the rest for any client (rows, adopted torrents, path mapping, seeding policy, import state), and `ExternalDownloadClients` polls those in use every 2 seconds, so list only what Krakarr manages. Look them up with `DownloadClientDirectory.Find` each time, ask their `DownloadClientFeatures` and never name one in code. While a plugin isn't loaded (`IDownloadClientImpl.Unavailable`) its rows must stay as they are. The built-in clients (`DownloadClients.Embedded`, `Direct`) are no plugins.
- Every media server is a plugin too (`MediaServerPlugins` in `Krakarr.MediaServers`; the projects `src/Plugins/Krakarr.MediaServers.*`) that implements `IMediaServer`, mostly through `HttpMediaServer`, and says in its `MediaServerFeatures` what it can do besides rescanning folders. Take those in use from `MediaServerDirectory.ConnectedAsync` each time and never name one in code. A `MediaServerConnection` holds the plugin's own settings next to what Krakarr does with any server (path mappings, rescans, play status, default account), and `User.MediaServerAccounts` links users by the server's name. Jellyfin and Emby share `src/Plugins/Shared/MediaBrowserServer.cs`, compiled into both. Read JSON as a `JsonDocument`: deserializing into a plugin's own types keeps it in memory.
- Frontend: standalone components, signals for async state, Tailwind utility classes (`btn-*`, `input`, `card` and others defined in `web/src/styles.css`).
  - Each component lives in its own folder with separate files: `foo/foo.ts`, `foo/foo.html`, `foo/foo.scss` (usually empty, styling is Tailwind) and `foo/foo.spec.ts`. `ng generate component` follows this. `core/` holds services and helpers, not components.
  - Never use the browser's `alert`/`confirm`/`prompt`: `Dialogs` (`core/dialogs.ts`) shows them as in-app dialogs and returns a promise (`if (!(await this.dialogs.confirm('Delete …?', { okLabel: 'Delete', danger: true }))) return;`). Specs stub it with `vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true)`.
  - Point at a settings section with `<kr-settings-link section="metadata" />` (`shared/settings-link`), never a plain `/settings` link: it names the section, and tells non-admins to ask an admin.
  - A settings form registers with `UnsavedChanges.track()` (`core/unsaved-changes.ts`), comparing itself with a `SavedValues` copy, so its section is marked in the menu and leaving it asks first. A pop-up editor opens and closes through `EditorGuard` (same file), which asks before edits are lost.
  - A list's search, filters and sort live in the URL through `syncListUrl` (`core/list-url-state.ts`), and `ScrollRestoration` puts Back at the old position. Its page sets the title itself, not the route.
  - Switch views with `<kr-tabs>` (`shared/tabs`) and wrap a list's filters in `<kr-list-filters>` (`shared/list-filters`), which moves them into a sheet on phones.
  - A page about one thing (a title, a person) names itself with `PageTitle.set()` (`core/page-title.ts`) for the browser tab and the phone's top bar. `Place` (`core/place.ts`) says which navigation entry it belongs to and where Back leads; link up with `<kr-back-link>`, which keeps the list's filters.
  - Wording: *Find titles* looks up TMDB/TheTVDB, *Search releases* lists what the indexers have, *Search & download* grabs the best release.
  - Specs render the real template against a mocked API: `setupTest()`, `mockApi()` and `settle()` from `web/src/testing/test-setup.ts`. API methods a test doesn't stub never resolve. Scroll a virtual list with `scrollRows()`.

## Memory usage

Krakarr runs 24/7 on small home servers (NAS, Raspberry Pi), often next to other containers. **Always take memory into account** when writing or reviewing code, and assume libraries with thousands of movies and series and tens of thousands of episodes.

- Queries: use `AsNoTracking()` for reads and `Select` only the columns you need. Never `Include` episodes (or other unbounded children) for list endpoints; aggregate in SQL or project slim rows (see the series list in `SeriesEndpoints`). Use `AsSplitQuery()` when including several collections.
- Loops over the library (scheduled tasks, bulk commands): load ids or slim rows, then load one item at a time and call `db.ChangeTracker.Clear()` between items. A scoped `DbContext` otherwise keeps every entity it has seen until the task ends.
- HTTP: never buffer an unbounded response. Use `BoundedContent` (`Krakarr.Core/Http`): `ReadAsByteArrayAsync(maxBytes)` or `ReadAsBoundedStreamAsync(maxBytes)`, plus `HttpCompletionOption.ResponseHeadersRead`, and parse JSON/XML from the stream rather than from a string. Check the status code before reading the body.
- Files: stream them (`FileStream`, `CopyToAsync`) rather than `ReadAllBytes`/`ReadAllText` on media-sized files. Don't copy buffers twice (`MemoryStream` + `ToArray`) when the length is known.
- Caches and in-memory collections (static dictionaries, `ConcurrentDictionary`, queues) must be bounded or pruned. Timers that run every second (torrent engine, SignalR updates) must not allocate in proportion to the library.
- Runtime: the host uses workstation, non-concurrent GC (`Krakarr.Host.csproj`, plus `DOTNET_gcServer=0` in the Dockerfile). Don't switch to Server GC.
