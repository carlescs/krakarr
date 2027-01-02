<p align="center"><img src="assets/branding/icon.svg" alt="Krakarr" width="128" /></p>

# Krakarr

**One app, one container** for your whole media automation stack. Krakarr replaces:

| Replaces | Krakarr module | Status (milestone 1) |
|---|---|---|
| **Radarr** – movie library & automation | `Krakarr.Movies` | ✅ TMDB lookup, library, quality profiles, auto/interactive search, RSS sync, rename + hardlink import |
| **Prowlarr** – indexer management | `Krakarr.Indexers` | ✅ Torznab/Newznab indexers, import from an existing Prowlarr, capability detection, aggregated search across indexers |
| **qBittorrent** – torrent client | `Krakarr.Downloads` | ✅ Embedded [MonoTorrent](https://github.com/alanmcgovern/monotorrent) engine: magnets, .torrent files, DHT, speed limits, seeding ratio/time limits, fast-resume — *or* drive an existing qBittorrent (tag-scoped) |
| **Sonarr** – TV series | `Krakarr.Series` | ✅ TMDB or TheTVDB metadata, seasons/episodes, monitoring, season-pack aware search, RSS sync, rename + hardlink import |
| **Bazarr** – subtitles | `Krakarr.Subtitles` | ✅ OpenSubtitles.com, SubDL, YIFY Subtitles, Subdivx (SubX), Subtitulamos.tv, Addic7ed (via Gestdown), wanted languages, hash + release scoring, automatic and manual search, upgrades, sync |
| **Seerr** – discovery | `Krakarr.Movies` / `Krakarr.Series` | ✅ Trending, popular, upcoming and top-rated lists, personal recommendations, recommended and similar titles, detail pages for any title, cast and person pages, one-click add, requests with approval |

Everything (API, web UI, torrent engine, schedulers) runs in a single .NET process inside a single Docker container.
There is nothing to wire together: no API keys between apps, no download-client configuration, no path mappings.

## Tech stack

- **Backend:** .NET 11, ASP.NET Core minimal APIs, EF Core 11 (SQLite by default, PostgreSQL optional), SignalR for live updates
- **Frontend:** Angular 22 (standalone, zoneless, signals) + Tailwind CSS 4
- **Packaging:** multi-stage `Dockerfile` → one image (`mcr.microsoft.com/dotnet/aspnet:11.0` base)

## Quick start (Docker)

Images are published to the GitHub Container Registry for `linux/amd64` and `linux/arm64`:

```bash
docker run -d --name krakarr --user 1000:1000 -p 8787:8787 -p 6881:6881 -p 6881:6881/udp \
  -v ./config:/config -v /path/to/data:/data ghcr.io/carlescs/krakarr:latest
```

The container never runs as root: it runs as `1000:1000` unless `--user` (`user:` in compose) says otherwise, so pick
the user that owns `./config` and `/path/to/data` on the host (`id -u`, `id -g`).

> **Upgrading from an image that used `PUID`/`PGID`?** Those only apply now when the container is started as root
> (`user: "0:0"`), which still chowns `/config` and drops to `PUID:PGID` as before. Better: set `user: "PUID:PGID"` and
> remove them. With the default `1000`, nothing changes. The container log says when `PUID`/`PGID` are ignored or
> `/config` isn't writable.

Or edit `docker-compose.yml` (volumes) and run `docker compose up -d`. Image tags:

| Tag | Meaning |
|---|---|
| `latest` | Newest stable release |
| `X.Y.Z`, `X.Y`, `X` | A specific release (`X` only from 1.0 on) |
| `X.Y.Z-rc.N` | Prereleases |
| `edge`, `sha-<commit>` | Every push to `main` |

Then open <http://localhost:8787>:

1. Create the admin account (first run only). You need the one-time **setup token** that Krakarr prints in its log at
   startup (`docker logs krakarr`) and saves as `/config/setup-token`; it is deleted once the account exists. This stops
   anyone else who can reach the instance from claiming it first.
2. **Settings → Libraries:** add a root folder to the *Movies* library, e.g. `/data/media/movies`.
3. **Settings → Metadata:** paste a [TMDB API key](https://www.themoviedb.org/settings/api) (v3 key or v4 read token).
4. **Indexers:** add one or more Torznab/Newznab feeds and press *Test*, or use *Import from Prowlarr* to add the
   torrent indexers of an existing Prowlarr (they are searched through Prowlarr's Torznab feeds). **Torrents only:** there
   is no usenet client, so add a *Newznab* feed only if its results are torrents (`.torrent` or magnet links). `.nzb`
   results show up in searches but can't be grabbed.
   Trackers with their own seeding rules can have a **seed ratio** and **seed time** per indexer (imported from Prowlarr
   when set there). Empty uses the download client's limit, 0 means no limit, and whichever is reached first counts.
5. **Movies → Add movie:** search, add, and Krakarr searches, downloads and imports it for you.
6. **Already have a library?** *Movies → Import library* / *Series → Import library* scans a root folder and matches each
   sub-folder by its name (see [Library import](#library-import)).
7. **Series:** add a root folder to the *Series* library (e.g. `/data/media/tv`), then **Series → Add series**. Series use the
   same TMDB key by default; pick TheTVDB as *Series metadata source* in *Settings → Metadata* to use it instead.
8. **Optional, ratings:** OMDb with an [API key](https://www.omdbapi.com/apikey.aspx) in *Settings → Metadata* adds IMDb, Rotten
   Tomatoes and Metacritic scores, content ratings, credits, awards and box office. TMDB/TheTVDB stay the metadata
   sources; OMDb is looked up by the IMDb id they give. A background task stores the scores on library titles (within a
   daily request budget, 500 by default; free keys allow 1,000), so the movie and series lists can sort and filter by them.
   Other services can be added as [plugins](#ratings-and-scene-mapping-plugins).

### Volumes & ports

| Path / port | Purpose |
|---|---|
| `/config` | Database (`krakarr.db`), settings, torrent fast-resume cache, auth keys, backups (`/config/Backups`) |
| `/data` | **Both** downloads (`/data/downloads`) and your library (e.g. `/data/media/movies`) |
| `8787/tcp` | Web UI + REST API |
| `6881/tcp+udp` | BitTorrent peers / DHT (change in *Settings → Download client*) |

> **Why one `/data` mount?** Krakarr keeps seeding the original download and **hardlinks** it into your library,
> so a movie takes disk space only once. Hardlinks only work within a single filesystem *and* a single mount,
> so put downloads and media under one host directory and mount it once.

### Release languages

- **Wanted languages** (*Settings → Quality profiles → Release languages*) is an ordered list of audio languages. Releases
  in none of them are rejected, and among acceptable releases an earlier language wins over a better quality. Empty
  (the default) accepts any language.
- **Per title:** each movie and series uses that list unless you set its own languages in its *Edit* dialog.
- **Detection:** language tags in the release name (`FRENCH`, `TRUEFRENCH`, `VFF`, `SPANISH`, `CASTELLANO`, `LATINO`,
  `GERMAN`, `iTA`, `PT-BR`, …) and the indexer's `language` attribute. Subtitle tags (`ENG SUBS`, `VOSTFR`) are ignored.
  `MULTi`/`DUAL` releases also count as English. Untagged releases are assumed to be in the indexer's **default
  language** (set per indexer), or English when it has none.

### Propers and repacks

A PROPER or REPACK replaces a faulty release of the same quality. *Settings → Download client → Automation* says what to do with them:

- **Prefer and upgrade** (default): they rank before other releases of the same quality and score, and replace a file of the same
  quality even when it already meets the profile's cutoff, as long as the profile allows upgrades and the custom format score
  doesn't drop. A REPACK only replaces a file from the same release group. Automatic grabs (RSS sync, backlog search,
  *Search & download*) only replace files added in the last 7 days; in *Search releases* you can pick one for any file.
- **Prefer only:** they rank first, but never replace a file by themselves.
- **Ignore:** they are treated like any other release.

### Custom formats

- **Custom formats** (*Settings → Custom formats*) are named sets of conditions, like Radarr's and Sonarr's: release title,
  release group or edition regexes, HDR (HDR10, HDR10+, Dolby Vision, DV without an HDR fallback, HLG), video codec, audio
  (Atmos, TrueHD, DTS:X, DTS-HD MA, DD+, AAC, channel layout), streaming service (AMZN, NF, DSNP, ATVP, HMAX…), source,
  resolution, remux, language, indexer, size, release type and flags (3D, hardcoded subs, upscaled). Each condition can be
  negated or required; a format matches when every required condition and at least one condition of each kind match.
- **Scores:** each quality profile scores the formats. Releases below the profile's *minimum score* are rejected, releases
  of the same quality rank by score, and a better score upgrades an existing file until it reaches the *upgrade until* score.
  Matched formats and the score show in interactive search; imported files remember their formats for later upgrades.
- **Import/export:** paste custom formats from the TRaSH Guides, Radarr or Sonarr (choose which app's numbering the JSON
  uses). Formats relying on conditions Krakarr cannot evaluate (indexer flags, "original language") are skipped with a
  warning. *Test a release name* shows what the parser found and which formats match.

### Alternate titles and scene mapping

- **Alternate titles:** on refresh Krakarr stores each movie's and series' original title, translated titles and AKAs
  (TMDB alternative titles and translations, TheTVDB aliases), keeping those in your wanted languages, your indexers'
  default languages, English and the original language. Releases named by any of them are accepted.
- **Your own titles:** add more in the *Edit* dialog, optionally with a language. Refreshes never change them.
- **Searches:** an indexer that cannot search by IMDb/TMDB/TheTVDB id is also searched (at most two extra queries) with
  the alternate titles in its default language and the ones without a language.
- **TheXEM** (*Settings → Metadata*, off by default): reads scene names and scene season/episode numbering from
  thexem.info when series refresh. Releases and downloaded files are matched by scene numbers first, and searches use
  them. Numbering applies only with a series source in TheTVDB's episode order, such as TheTVDB itself, since that is
  what TheXEM maps. Other services can be added as [plugins](#ratings-and-scene-mapping-plugins).

### Media info

- Krakarr reads the **headers** of each video file (Matroska/WebM and MP4/MOV, no ffmpeg needed) for its video codec,
  resolution, bit depth and HDR format (HDR10, HDR10+, HLG, Dolby Vision), its audio tracks (codec, channels, language)
  and its duration. For HEVC and AVC it also reads the parameter sets (bit depth and transfer characteristics the
  container may not repeat) and the start of the first frame (at most 64 KB), where HDR10+ metadata lives. Other
  containers (AVI, TS…) are read with `ffprobe`, which the Docker image ships (outside Docker, when it is on `PATH`).
  Files are read on import, library import and the first rescan after an upgrade, and again when they change on disk.
- **Quality** takes the resolution from the video itself: a release named 2160p that is really 720p is stored (and
  judged for upgrades) as 720p. The source (WEB-DL, Bluray…) still comes from the name.
- **Samples and fakes:** a download whose file is less than half the movie's or episode's runtime is not imported.
  Mislabelled resolutions and audio in none of the wanted languages are flagged on the movie page and episode dialog
  (audio language tags are often missing or wrong, so they only warn).
- **Naming tokens** for file formats: `{MediaInfo VideoCodec}`, `{MediaInfo VideoBitDepth}`,
  `{MediaInfo VideoDynamicRange}`, `{MediaInfo Resolution}`, `{MediaInfo AudioCodec}`, `{MediaInfo AudioChannels}`,
  `{MediaInfo AudioLanguages}` and `{MediaInfo Simple}`.
  The default movie and episode formats include the video codec. Re-encoding a file updates the codec in its name.

### Organize files

*Organize files* in the menu of a movie or series page brings files that are already in the library in line with the
*Settings → Media management* formats, for example after a library import or a change of format. It lists every rename
first, and renaming the title's folder is optional. Subtitles next to a video move with it, and a file is never
overwritten: one whose new name is taken is skipped, and the job's result in *Activity* says so.

Movies and series can also be organized together: *Organize all files* in the menu of a library, or *Organize files* in
the bulk actions of a selection. The renames run in the background, with their progress and a Cancel button in the tasks
menu; cancelling stops before the next title and keeps what was already renamed.

Every move is recorded in the title's history and under *Activity → History* as *Renamed*, with the old name.

### Recycle bin

Set a folder under *Settings → Media management → Recycle bin folder* (e.g. `/data/recycle`) and Krakarr moves files
there instead of deleting them: deleted movie and episode files, titles deleted with their files, and files replaced by
an upgrade, with their subtitles, plus the originals of re-encoded files. They keep their folders below the day (UTC) they were deleted, e.g.
`/data/recycle/2026-01-31/Movie (2000)/Movie (2000).mkv`; to restore one, move it back and rescan the title. A daily task
deletes days older than the configured number (7 by default, 0 = never) and touches nothing else in the folder.

The bin can't overlap a root folder. Keep it on the same filesystem (and mount) as the library: files are then only
renamed, while another filesystem means copying them, which is slow for a whole series. If a file can't be moved to the
bin, it isn't deleted. Re-encoding frees disk space only once the original leaves the bin. Deleting single subtitles
doesn't use the bin.

### Archived downloads (RAR)

Scene releases often hold the video in a RAR set. When a finished download has no plain video, Krakarr unpacks its archives
(RAR, single or multi-volume, and ZIP), imports the result, and deletes the unpacked copy. The archives stay where they are,
so the torrent keeps seeding. This works for the built-in client and external ones alike.

- The video is unpacked into a hidden `.krakarr-unpack-…` folder next to the download, then moved into the library. That
  needs free space for the video there; without it the import fails with a message and the release isn't blocklisted.
- One download is unpacked at a time, straight to disk. Archives that need more than 256 MB of memory to unpack are refused.
- Password-protected, corrupt or incomplete archives fail the import (see [Failed downloads](#failed-downloads)). 7-Zip
  archives aren't supported.

### Manual import

When the automatic import can't place a file, or files came from elsewhere, import them by hand:

- **From a download:** *Manual import* on a failed import, or ⤓ on a finished torrent, on the Downloads page.
- **From a folder:** *Manual import* at the top of the Downloads page, for a folder inside the download folder or a root
  folder. Files the library already has aren't listed.

Each video (also those inside RAR and ZIP archives) is listed with the movie or episodes, quality, languages and release
group it seems to have, why the automatic import would leave it out (too short, a better file exists, no match), and
warnings such as a mislabelled resolution. *Edit* corrects any of it. Files without a rejection are selected; selecting a
flagged one imports it anyway. It then replaces the file its title has.

Files are renamed and hardlinked (or copied) as usual. For a folder, *Move the files* takes them out of it instead, except
files of torrents in the download client. With *Redownload* on, a release that failed because it is bad is removed with
its files, so there is nothing left to import by hand.

### Failed downloads

- **Blocklist:** a release that fails is never grabbed again by RSS sync or automatic search (interactive search still
  lists it, marked as blocklisted). Releases are matched by info hash, else by title and indexer. A release lands there
  when its import fails because of the release itself (no video: a fake with executables, a password-protected or
  corrupt archive, or samples), when its torrent stalls, or by hand: *Remove and blocklist* on the Downloads page, or
  *Blocklist* on a grab or failure in Activity. *Activity → Blocklist* lists the entries and removes them.
- **Redownload** (*Settings → Downloads → Failed downloads*, on by default): a failed download is removed with its
  files, and the movie or episodes are searched again.
- **Stalled torrents** fail when they still have no metadata after 60 minutes, or make no progress for 24 hours
  (both configurable; 0 turns the check off). This works for the built-in client and external ones alike.

### Libraries

The navigation lists **libraries**. A new install has *Movies* and *Series*; *Settings → Libraries* adds more, such as
*Anime*, *Kids* or *Documentaries*. Libraries are all alike: what sets one apart is only its settings, so any library
can be configured as any other.

- **Settings:** name, icon (picked from a list), what it holds (movies or series), root folders, default quality profile,
  extra indexer categories and, for series, default monitoring and episode numbering. The navigation order can be
  changed too. The quick-add buttons (Anime, Kids, …) only fill these in.
- **The root folder decides the library.** The add dialog asks for a library (the one you were browsing is preselected)
  and offers its root folders and defaults; library import puts titles in the library of the scanned folder. Root
  folders can't be nested in one another.
- **Moving titles:** the edit dialog, and *Move to library…* in the tables' bulk actions, move titles to another library
  of the same type. Their files stay where they are.
- A library can change type, or be deleted (with its root folders, never the files), while it holds no titles.
- **Extra indexer categories** are searched on top of each indexer's movie or TV categories, for searches and RSS
  (e.g. 5070, TV/Anime).
- **Episode numbering** (series): *Season and episode*, *Absolute* or *Daily*. Each series can override its library's
  numbering in its edit dialog, and season-numbered releases keep working with all three. With *Absolute*, releases and files numbered by absolute
  episode without a season (`[SubsPlease] Show - 1071 (1080p)`, `Show - 01-12`) map to the episodes with that absolute
  number, and episode searches also query `Title 1071`. 
  With *Daily* (talk shows, news), releases and files named by date (`Show.2024.03.15.Guest.720p`, `Show 15-03-2024`; day
  first, never month first) map to the episode that aired that day. Episodes are searched by date and then by season and
  episode, and seasons also as `Title 2024`. A date on which two episodes aired is not matched, since it can't tell them
  apart. Files are named with the *Daily episode file format* of *Settings → Media management* (default
  `{Series Title} - {Air Date} - S{Season}E{Episode} - {Episode Title} …`).
- **Continuous numbering** (series edit dialog, off by default) converts a series from season-based to running numbers:
  episodes are listed as 14 rather than 1 of season 2, and files are named with the *Continuous episode file format* of
  *Settings → Media management* (default `{Series Title} - {Absolute Episode} - {Episode Title} …`, `Show - 014 - Title`).
  After switching, Krakarr offers the *Organize files* preview to rename the existing files; switching back works the same
  way. Seasons and their folders stay, and specials and episodes without an absolute number keep season and episode names.
  TheTVDB's absolute numbers are used where it has them; otherwise episodes are counted through the seasons. It doesn't
  change which releases match: that is *Episode numbering* above.
- The *Anime* quick-add makes a series library with absolute numbering and category 5070.

### TV series

- **Metadata** comes from the *Series metadata source* in *Settings → Metadata*: **TMDB** (default, same key as movies) or
  **TheTVDB** (v4 API key, optional subscriber PIN). Series, seasons and episodes follow that source's numbering, in your
  metadata language. Each series keeps both its TMDB and TheTVDB id when known; the TheTVDB id drives indexer searches
  and release matching.
- **Switching sources** takes effect on each series' next refresh (or *Refresh* on the series page). The other source's
  id is resolved automatically, and episodes keep their files: they are matched by id, else by season and episode number.
  Shows that the two sources number differently (often anime) may end up with different episode numbers.
  Series are refreshed every 12 hours; new episodes inherit their season's monitoring.
- **Source plugins:** every source but TMDB is a plugin, listed at the end of *Settings → Metadata*. They work like
  [subtitle plugins](#subtitle-plugins), in `/config/plugins/series`, so another source can be added without rebuilding Krakarr.
  While the plugin of the selected source is unloaded, its settings are kept and refreshes fail with a message that says why:
  series and episodes stay as they are, and *Health* reports it. To write one, implement `ISeriesMetadataSource`
  ([`Krakarr.Series.Tvdb`](src/Plugins/Krakarr.Series.Tvdb) is the example): test, search, and a show with all its episodes. It
  has to know shows by their TMDB or TheTVDB id, as those are the ids Krakarr keeps. Posters load from TMDB and TheTVDB only,
  so a source with images elsewhere also needs its host in `Krakarr__ContentSecurityPolicy`.
- **Monitoring** on add: all, future, missing, first season, latest season or none. Specials are never monitored automatically.
  Seasons and episodes can be toggled individually.
- **Searching:** *Search & download missing* searches each season with wanted episodes. It prefers season packs, never grabs
  overlapping releases, and then searches individually for episodes that are still missing. Seasons and episodes also
  have an automatic search (*Search & download*) and one that lists every release to pick from (*Search releases*). Quality/size limits apply per episode, and every covered episode must
  benefit from an upgrade.
- **Import:** each video file is matched to its episode(s) (multi-episode files included). It is renamed with
  *Settings → Media management* formats (default `{Series Title} - S{Season}E{Episode} - {Episode Title} [{Quality}]`
  in `Season {Season}` folders) and hardlinked. Samples and extras are skipped.
- Anime (absolute numbers) and daily shows (air dates) are a library or series setting: see *Episode numbering* in
  [Libraries](#libraries).

### Ratings and scene mapping plugins

Both add to titles and are off until one provider is selected in *Settings → Metadata*. OMDb and TheXEM are the included ones,
and like [subtitle plugins](#subtitle-plugins), more can be added without rebuilding Krakarr: ratings (Trakt, MDBList…) in
`/config/plugins/ratings`, scene mapping in `/config/plugins/scenemapping`. Only one provider of each is used at a time, as a title
has one set of scores. While its plugin is unloaded, its settings and everything it found stay as they are, and *Health* reports it.

- **Ratings:** implement `IRatingsProvider` ([`Krakarr.Ratings.Omdb`](src/Plugins/Krakarr.Ratings.Omdb) is the example): the scores
  of a title by IMDb id, telling "no such title" from "quota used up". The refresh, the daily budget and storing are Krakarr's.
- **Scene mapping:** implement `ISceneMappingProvider`
  ([`Krakarr.SceneMapping.TheXem`](src/Plugins/Krakarr.SceneMapping.TheXem) is the example): the scene names and numbers of a series
  by TheTVDB id.

### Discover

*Discover* browses TMDB like Seerr: trending, popular, upcoming and top-rated movies and series, plus in theaters and
airing today (*See all* opens the full, paged list). It needs the TMDB key from *Settings → Metadata*, even when
TheTVDB is the series metadata source.

- **Recommended for you** blends TMDB's recommendations for your 12 most recently added movies and shows. A title that
  several of them point at ranks higher, and titles you already have are left out.
- **Movie and series pages** show the cast and key crew plus TMDB's *Recommendations* and *Similar* titles.
- **Reviews** written by TMDB users are on those pages too, with their score: first the ones in your metadata language,
  then the English ones (up to 20 of each). Titles without reviews don't show the section.
  *Show more* and *Show all* open a page with every review in full.
- Titles already in the library carry a ✓ and open their page. Any other title opens a TMDB detail page (overview,
  genres, seasons, cast and crew, related titles) and has an *Add* button that asks for a root folder and quality
  profile, as *Add movie* / *Add series* do.
- **Find titles** (the button on Discover, or *+ Add movie* / *+ Add series* on the library lists) is one search box for
  movies, series, people and keywords at once. *All* previews each kind; the *Movies*, *Series*, *People* and
  *Keywords* tabs list one kind in full, with overviews and an *Add* (or *Request*) button for titles. Matches in your
  own library come first, even without a TMDB key. Press `/` or `Ctrl+K` on any page to open it.
- **Keywords**: opening a keyword ("heist", "time travel", "based on novel"…) lists every movie and show TMDB tags
  with it, most popular first. Add more keywords to narrow it down: a title has to carry all of them.
- **People**: clicking a cast or crew member opens their page with a short biography and every movie and show they
  worked on, grouped by department (acting, directing, writing…). Talk-show and news appearances are left out.

### Wanted

- **Missing:** monitored movies that are out and monitored episodes that have aired, without a file. Specials and titles
  you don't monitor are left out.
- **Below cutoff:** files their quality profile would still upgrade, because of the quality or the custom format score.
- **Search & download** one title, the ones you select, or the whole list. Episodes are searched series by series, so
  season packs are considered.
- **Backlog search** (*Settings → Download client → Backlog search*, off by default) does this on a schedule, because RSS sync
  only sees new releases. Each run (every 24 hours by default) searches a limited number of movies and episodes (20 by
  default), those searched longest ago first: missing ones, then files below the cutoff, which get up to a quarter of the
  run even when a lot is missing. Several episodes of a season are searched as a season first. Searches are a few seconds
  apart, and a run stops when every indexer is failing. *Settings → Tasks* can also run it by hand.

### Calendar

*Calendar* shows upcoming and recent releases of everything in the library, in a **month**, **week** or **agenda** view
(phones start on the agenda).

- **Movies** appear on their **cinema**, **digital** and **physical** release dates, from TMDB. Set a *Release region*
  (two-letter country code) in *Settings → Metadata* to see that country's dates; a release type the country has no date
  for falls back to the earliest date worldwide, and both are shown on the movie page. With no region every date is the
  earliest worldwide. Dates are fetched when a movie is added and on the daily metadata refresh.
- **Episodes** appear on their air date; several episodes of a show on the same day are grouped (`S01E01–E08`).
- **Filters:** series, movies, each movie release type, unmonitored items and download status (any / not downloaded /
  downloaded). The view and filters are remembered per browser.
- **Whose titles:** normal users always see only the titles they follow (see [Following titles](#following-titles)). Admins
  and managers can switch between *Everything* (the whole library), *My titles*, or any user who follows titles.
- **iCal feed:** *iCal* gives a URL (`/api/v1/calendar/feed.ics?apikey=…`) for Google Calendar, Apple Calendar or Outlook,
  with its own filters and day range. It carries the API key, so treat it like a password. Only admins see it. If you
  don't use it, turn off *Settings → General → Allow the API key in calendar feed URLs*. With
  another user picked under *Whose titles*, the feed is limited to that user's titles (`userId=`).

**Minimum availability:** each movie has a *minimum availability* (*announced*, *in cinemas* or *released*; new movies
default to *released*). Automatic searches, search on add and RSS grabs wait until the movie reaches it, judged by the
earliest worldwide dates: *in cinemas* from the cinema date, *released* from the digital or physical date (or 90 days
after the cinema date when neither is known). Interactive search always works. Movies added before this feature use
*announced*, so their behaviour does not change; change it with *Edit* on the movie page.

### Library import

*Movies → Import library* and *Series → Import library* adopt folders that already exist in a root folder, **in place**.
Nothing is moved or renamed, unless you tick **Rename folders and files after import**: each title is then
[organized](#organize-files) right after it is imported, its folder included. A folder or file whose new name is taken
keeps its name, and the task result says so.

- **Matching** uses the folder name. `Title (Year)`, `Title [Year]` and release-style names
  (`The.Matrix.1999.1080p.BluRay-GRP`) are understood, and id tags win when present: `{tmdb-603}`, `[tmdbid-603]`,
  `{imdb-tt0133093}`, `{tvdb-81189}`, `[tvdbid-81189]`. For series, `{tmdb-…}` is a TMDB TV id; both tags work with
  either metadata source.
- **Confidence:**

  | Level | Meaning |
  |---|---|
  | Exact | Id tag in the folder name |
  | High | Title + year match |
  | Medium | Title match, year missing or off by one |
  | Low | Top search result only |
  | None | No result |

  Exact, High and Medium are pre-selected. Any row's match can be changed with a search.
- **Movies:** the largest video file in the folder becomes the movie file (samples skipped). Its quality is read from the file name.
- **Series:** every video file is mapped to episodes using `S01E02`/`1x02`, or an episode number inside a `Season N`/`Specials` folder.
  Multi-episode files are supported and duplicates keep the best quality. Files that can't be mapped are listed in the
  task result (*Activity → Tasks*). Season folders are detected automatically.
- Optionally search right away for missing movies/episodes. Imported files are picked up by the subtitle search,
  and existing `video.en.srt` files are recognised.

### Subtitles

- **Settings → Subtitles:** turn on automatic downloads, pick the wanted languages and paste an
  [OpenSubtitles.com](https://www.opensubtitles.com/consumers) API key. An optional account raises the daily download quota.
- Other providers: [SubDL](https://subdl.com) (API key), [Subdivx (SubX)](https://subx-api.duckdns.org) (SubX API key, Spanish only),
  [YIFY Subtitles](https://yifysubtitles.ch) (movies only), [Subtitulamos.tv](https://www.subtitulamos.tv) (episodes only),
  and Addic7ed through the [Gestdown](https://gestdown.info) API (episodes only); the keyless ones are off until
  turned on. Each provider's **Test** button checks only that provider.
- New movie and episode files are searched within a minute of import. Files still missing a language are retried every
  *N* hours (default 24), and changing the wanted languages re-checks everything.
- **Scoring (0-100):** a file-hash match is 100. Otherwise title/series, year or season+episode, source, resolution,
  release group and codec of the subtitle's release are compared with your file's original release name.
  Automatic downloads need the minimum score (70 movies / 80 episodes), respect the hearing-impaired preference and skip
  AI-translated subtitles unless allowed.
- Subtitles are saved next to the video as `{video}.{lang}[.hi][.forced].srt`. Existing files named like that are detected.
  When a video is upgraded, its old subtitles are removed and the new file is searched again.
- Subtitle tracks inside MKV/WebM and MP4/MOV files count as present (forced tracks excepted), so those languages are
  not downloaded again. Only the container's track headers are read, no ffmpeg needed. Turn it off in
  **Settings → Subtitles** to download external subtitles anyway.
- The **Subtitles** page lists files missing languages. Every movie and episode has a subtitle dialog with
  automatic search, manual search (all candidates with score and reasons) and delete.
- **Upgrades:** for 7 days after a download (configurable), subtitles scoring below 90 are searched again with the
  regular retry interval and replaced when a higher-scoring one turns up. Subtitles picked by hand or found on disk are kept.
- **Synchronisation:** a subtitle can be synced against the video from its subtitle list, or automatically after
  download when it scores below a threshold. The reference is a perfect-score subtitle of the same file, a text
  subtitle track inside the video, or the audio. [alass](https://github.com/kaegi/alass) or
  [ffsubsync](https://github.com/smacke/ffsubsync) do the work (plus ffmpeg for the audio and embedded tracks);
  without them, Krakarr fixes a constant shift or a framerate difference against a reference subtitle. The Docker image
  ships alass and a slimmed-down ffmpeg/ffprobe (audio decoding and text subtitle tracks only, ~14 MB in all), so syncing
  works out of the box. ffsubsync isn't included (it needs Python and numpy); outside Docker, install any of the tools on
  `PATH` or set their paths in **Settings → Subtitles**. Syncs run one at a time with a timeout; whoever starts one
  follows it in the tasks menu of the top bar (automatic syncs show there for admins and managers) (progress, time left, cancel, then the outcome). Subtitles (SRT, VTT,
  ASS/SSA) can also be shifted by hand by ± ms.

#### Subtitle plugins

Every provider is a plugin. The ones above come with Krakarr and can be unloaded in **Settings → Subtitles** like any other;
their settings are kept. More can be added as .NET libraries, without rebuilding Krakarr:

1. Put the plugin in `/config/plugins/subtitles`: either `Name.dll`, or a folder `Name` with `Name.dll` and the libraries
   it needs.
2. Press **Settings → Subtitles → Scan for plugins**, or restart. Its providers appear next to the included ones, with
   their own switch, keys and **Test** button.

**Unload** takes a plugin's providers away while Krakarr runs (searches already using it finish first) and keeps it
unloaded after a restart, until **Load**. To update one, replace its files and scan again; to remove it, delete them and
scan. A plugin that can't be loaded shows why there and under *Health*.

To replace an included provider, add a plugin with the same file name (e.g. `Krakarr.Subtitles.Subdl.dll`), which is used
instead for as long as it is there. One with another file name can only use the name of an included provider while that one is unloaded.

> A plugin is code that runs with all of Krakarr's rights: only add ones you trust. There is deliberately no upload in the
> UI or API. To keep anything inside the container from adding one, mount the folder read-only:
> `-v ./plugins:/config/plugins/subtitles:ro`. Backups don't include plugins.

To write one, start from [`samples/Krakarr.Subtitles.SamplePlugin`](samples/Krakarr.Subtitles.SamplePlugin): implement
`ISubtitleProvider` (the included ones in [`src/Plugins`](src/Plugins) are fuller examples), build it against the Krakarr version you run, and copy the DLL (with the DLLs of any packages it uses)
from its output folder. Its memory is freed after unloading unless something outside still refers to it, such as a timer or
thread it started, an event it subscribed to, or its own types serialized with the default `JsonSerializerOptions` (use
`JsonDocument`, or an options instance of its own); stop those in `Dispose`.

A provider can ask for an API key, a user name and a password, and for settings of its own: texts, secrets, addresses, numbers,
switches, choices and path mappings. Krakarr shows them on its card, stores them, and masks the secrets. When an address is
changed, the stored secrets have to be entered again. While the plugin is unloaded its settings are kept, but not shown.

Over the API, plugins are under `/api/v1/plugins/subtitles` (admins only).

### Re-encoding (H.264 → HEVC / AV1)

Off by default. Re-encodes library files that match your rules to a more efficient codec, with the GPU when there is
one, to save disk space (often 40-60 % for H.264).

- **Settings → Re-encoding → Rules:** rules are tried in order and the first that matches a file decides. A rule can require the
  codec (in / not in), resolution range, video bitrate or file size, dynamic range, bit depth, library, root folder,
  quality profile and a minimum age (leave new files alone while they may still be upgraded or seeding). Dolby Vision
  is excluded by default (its RPU is lost), and HDR10 files only go to encoders that keep the mastering metadata.
  The action picks HEVC or AV1, hardware/software preference or one encoder, a quality (CRF scale, mapped per encoder)
  or a bitrate, the speed and 10-bit. Two presets, *H.264 → HEVC (balanced)* and *H.264 → AV1 (max savings)*, get you
  started; **Preview** lists what the rules would pick now without queuing anything.
- **Triggers:** after import, a library scan every *N* hours, **Scan library**, or **Re-encode** on a movie, series,
  season or episode (which ignores the minimum age). When no rule's conditions match, **Re-encode** says why and offers
  to force it: the first enabled rule that encodes to another codec is used, whatever its conditions. Movies and series
  can be marked **Never re-encode**. Files that are
  hardlinked (still seeding from the downloads folder) are skipped, and nothing is queued unless an encoder that
  works here can do it.
- **Jobs:** a persistent queue with 1-4 workers at low CPU priority, an optional time window (running encodes are
  stopped and requeued when it closes) and pause/resume (running ffmpeg processes are suspended). Progress shows in
  the tasks menu. A failed hardware encode is retried with software decoding, then with a software encoder.
- **Safe replacement:** the new file is written to a work folder (with a free-space check), checked with ffprobe (same
  video, audio and subtitle streams, same duration), kept only if it saves the rule's minimum (else the file is marked
  *not worth it*), then moved over the original atomically and renamed (`x264` → `x265` in the name). Media info, size
  and media servers are updated. Audio, subtitles and chapters are copied as they are; MP4 stays MP4 unless its
  subtitles need MKV. Leftover temporary files are removed on start.
- **Settings → Re-encoding → Encoders** shows which encoders this host's ffmpeg has and which passed a short test encode;
  a health check warns when an enabled rule has no working encoder. **History** lists finished jobs and the space saved.
- **Re-encoding → Stats:** space saved, files re-encoded (and how many on the GPU), success rate, encode time and
  speed (× realtime) over 7, 30 or 90 days, a year or all time, with space saved per day (or month) and tables by
  encoder, codec and rule. The same figures are exported as OpenTelemetry metrics (below).

The default image's ffmpeg is too small for this. Use the re-encoding variant, which adds Ubuntu's full ffmpeg (x265,
SVT-AV1, libaom, VA-API, Quick Sync, NVENC) and the VA-API drivers for Intel and AMD: every tag has one with a
`-transcode` suffix (`latest-transcode`, `edge-transcode`, `1.2.3-transcode`…), a few hundred MB larger.
Or build it (`docker build --target transcode .`), or point **Settings → Re-encoding → Options** at your own ffmpeg:

```yaml
image: ghcr.io/carlescs/krakarr:latest-transcode
```

To encode with the GPU, pass it to the container:

- **Intel / AMD (VA-API, Quick Sync):** `devices: ["/dev/dri:/dev/dri"]` and `group_add` with the group that owns the
  device on the host (`stat -c %g /dev/dri/renderD128`), so the container's user can open it. Started as root with
  `PUID`/`PGID`, the entrypoint adds that group itself.
- **NVIDIA (NVENC):** install the NVIDIA Container Toolkit and set `runtime: nvidia`,
  `NVIDIA_VISIBLE_DEVICES=all` (the image already sets `NVIDIA_DRIVER_CAPABILITIES=compute,video,utility`).
- **Raspberry Pi / Rockchip:** pass `/dev/video*` (V4L2, HEVC by bitrate only) or `/dev/mpp_service` with an ffmpeg
  built with rkmpp.

### Media servers (Jellyfin, Emby, Plex)

- **Settings → Media servers:** add a server and enter the URL Krakarr reaches it on and its key: a Jellyfin API key
  (Dashboard → API Keys), an Emby API key (Settings → Advanced → API Keys) or the Plex owner's `X-Plex-Token`. **Test**
  checks the connection; **✕** removes a server and its settings.
- **Library refresh:** after Krakarr imports, upgrades, renames or deletes files, the servers with *Rescan the affected
  folder* on (the default) rescan just that one instead of waiting for their scheduled scan. Jellyfin and Emby get the folder through
  `/Library/Media/Updated` (falling back to a full library refresh); Plex refreshes the library section that contains it.
  Changes are grouped per folder for a few seconds, so a season pack triggers one rescan, not one per episode.
- **Path mappings:** when a server sees the library under another path (e.g. Krakarr's `/data/tv` is `/media/tv` or
  `D:\TV` on the server), add a mapping so it gets paths it knows.
- **Show what was watched:** movies and episodes show their watched state and progress. On Jellyfin and Emby each user sees
  the account linked to them in *Settings → Users*, else the one with the same name, else the default account; Plex shows
  its owner's to everybody.
- **Open in Jellyfin:** downloaded movies and series show a button to their Jellyfin page, for every user. The title is
  found by its TMDB, TheTVDB or IMDb id (falling back to name and year), so the button appears once Jellyfin has scanned
  it. Set a public URL too if browsers open Jellyfin on a different address.

#### Media server plugins

Each server is a plugin, listed below the servers in *Settings → Media servers*. They work like
[subtitle plugins](#subtitle-plugins), in `/config/plugins/mediaservers`, so another server (Kodi…) can be added without
rebuilding Krakarr. While a plugin is unloaded, its server keeps its settings and the accounts linked to users, but Krakarr
doesn't talk to it. To write one, implement `IMediaServer`, mostly through `HttpMediaServer`
([`Krakarr.MediaServers.Plex`](src/Plugins/Krakarr.MediaServers.Plex) is an example): testing the connection and rescanning
folders are required; play status, accounts and links to titles are optional. Path mappings, the grouping of changes and
matching with the library are Krakarr's.

### Telemetry (OpenTelemetry)

Optional, and off by default. **Settings → Telemetry** exports traces, metrics and logs over OTLP (gRPC on 4317 or
HTTP/protobuf on 4318) to an OpenTelemetry Collector or any compatible backend: Grafana Alloy/Tempo/Mimir/Loki, Jaeger,
SigNoz, Aspire Dashboard and so on. Changes apply right away, without a restart, and an empty endpoint falls back to
`OTEL_EXPORTER_OTLP_ENDPOINT`. Headers (for example `Authorization=Bearer …`) are stored like a password.

- **Traces:** API requests (tagged with the user and role), indexer searches with one span per indexer, grabs, imports,
  movie, series and subtitle searches, re-encodes (one trace per job, with spans for the checks, each ffmpeg attempt,
  the verification and the swap), encoder detection, scheduled tasks, queued commands (linked to the request that queued them) and
  outgoing HTTP calls made by any of these. Query strings are redacted, so API keys in indexer URLs are not exported.
- **Metrics:** HTTP server and client rates and latency, .NET runtime and EF Core, plus Krakarr's own:

  | Metric | What it measures |
  | --- | --- |
  | `krakarr.library.movies`, `.series`, `.episodes` | Library totals by state (downloaded, missing, unaired, unmonitored) |
  | `krakarr.library.size`, `krakarr.library.subtitles` | Media bytes per media type, subtitle files |
  | `krakarr.library.items.added` / `.removed` | Movies and series added or removed |
  | `krakarr.history.events` | Grabbed, imported, download failed, file deleted, subtitle downloaded, renamed |
  | `krakarr.downloads.torrents`, `.rate`, `.remaining`, `.pending_import` | Download client state, throughput and backlog |
  | `krakarr.downloads.grabs`, `.grabbed.size` | Releases sent to the client, by indexer and outcome |
  | `krakarr.indexer.queries`, `.query.duration`, `.releases` | Per-indexer query count, latency, errors and results |
  | `krakarr.task.duration`, `krakarr.command.duration` | Scheduled task and command runs, by outcome |
  | `krakarr.media_requests.created`, `.pending`, `krakarr.auth.logins` | Requests and sign-ins |
  | `krakarr.transcode.jobs`, `.duration`, `.running`, `.queue` | Re-encode jobs by outcome, encoder and codec; how long they ran; running and waiting |
  | `krakarr.transcode.attempts`, `.speed` | ffmpeg attempts by encoder and outcome (hardware fallbacks), encode speed × realtime |
  | `krakarr.transcode.source.size`, `.saved.size` | Bytes re-encoded and disk space saved |

- **Logs:** the application log, filtered by `Logging:LogLevel` and linked to the active trace.

Library totals come from a few aggregate queries every few minutes (configurable), and only while metrics are exported.
With telemetry off, nothing listens to the instrumentation, so it costs next to nothing.

### Indexer plugins

Each type of indexer is a plugin, listed at the end of the *Indexers* page; Torznab and Newznab come in one. They work like
[subtitle plugins](#subtitle-plugins), in `/config/plugins/indexers`, so a tracker with an API of its own can be added without
rebuilding Krakarr. While a plugin is unloaded, its indexers keep their settings and are shown as *Unavailable*: searches skip
them, and *Health* reports it. To write one, implement `IIndexerClient`
([`Krakarr.Indexers.Torznab`](src/Plugins/Krakarr.Indexers.Torznab) is the example): what an indexer can be asked, and searching
it. Skipping indexers that fail, merging and scoring the releases, seeding limits and hiding their links are Krakarr's. Krakarr
also downloads the torrent files, without a login, so a release needs a link that works on its own, a magnet link or an info hash.

Over the API, an indexer has a `type` (`GET /api/v1/indexers/types` lists them) and its `settings` by key, which replace the
`protocol`, `baseUrl`, `apiPath` and `apiKey` of older versions.

### Direct downloads

*Downloads → + Add download → Direct link* fetches a file from an `http://` or `https://` address. It works next to either
torrent client. Link it to a movie or series and it is imported like a torrent; otherwise it stays in the download directory.

- **Resumable:** a pause, lost connection or restart goes on where it stopped. When the file on the server changed in the
  meantime it is fetched from the start, never mixed. Servers that can't send parts of a file start over after an interruption.
- **Several connections:** off by default, and chosen for each download (2–16). The file is split between them, and one that
  finishes early takes over part of the largest range left. If the server refuses some of them, Krakarr goes on with fewer.
- **Retries:** network errors and busy servers are retried, at longer and longer intervals. A link that is gone or refused
  (404, 403…) fails the download; *Resume* tries again and keeps what was fetched. Library downloads without progress also
  count as [stalled](#failed-downloads).
- **Checks:** the size is always checked, and a checksum (MD5, SHA-1, SHA-256 or SHA-512) if you enter one. Links that open a
  web page instead of a file are refused.
- **Logins:** `https://user:password@host/…` uses basic authentication. The credentials are only sent to that server, and the
  address is shown without them and without its query string. Pages that need a browser login, captcha or click don't work.
- **Limits:** *Settings → Download client → Direct downloads* sets how many run at once (3) and their total speed.
- An imported direct download is removed with its file (the library keeps its copy), unless seeding is set to *Stop* there.
- Addresses of the machine itself (`localhost`, link-local) are refused; the local network is allowed.

The API is `POST /api/v1/downloads/direct` with `url` and optionally `connections`, `fileName`, `checksum`, `category`,
`savePath`, `paused` and `movieId` or `seriesId`.

### Using an existing qBittorrent instead of the built-in client

*Settings → Download client → qBittorrent* switches Krakarr from its built-in engine to an external qBittorrent
(WebUI API, qBittorrent 4.x and 5.x). Switching takes effect immediately; no restart is needed.

- **Tag-scoped:** every torrent Krakarr adds gets the configured tag (default `krakarr`). Krakarr only lists,
  pauses, resumes, deletes and imports torrents that carry that tag. The rest of your qBittorrent is left alone.
  Tagging a torrent by hand in qBittorrent makes it show up in Krakarr as a manual download.
- **Category / save path:** optional overrides. By default each grab uses Krakarr's category (`movies`, `manual`, …).
- **Remote path mapping:** if qBittorrent runs in another container and sees downloads as e.g. `/downloads`
  while Krakarr sees `/data/downloads`, set *Remote path* = `/downloads` and *Local path* = `/data/downloads`.
  For hardlinks, both containers should mount the same host directory.
- **Seeding** follows Krakarr's seeding settings (ratio/time limit, then remove or stop). With both limits at 0, qBittorrent's own share limits apply.
  An indexer's own seed ratio and time are also set on the torrent in qBittorrent when it is added.
- Use **Test** to check the URL, credentials and tag before saving. The password is never sent back to the browser.

Each download stays with the client that added it. Switching only changes where *new* torrents go: torrents
already in the other client keep downloading, seeding and importing there, and pause, resume and remove are sent to
the client that owns them. The Downloads page lists both, with a client label on each torrent. A client that isn't
selected keeps running only while it still has torrents, so the built-in engine stops once its last torrent is removed.

#### Download client plugins

Each external client is a plugin, listed at the end of *Settings → Download client*. They work like
[subtitle plugins](#subtitle-plugins), in `/config/plugins/downloads`, so another torrent client (Transmission, Deluge…) can
be added without rebuilding Krakarr. While a plugin is unloaded, its client keeps its settings and Krakarr remembers
its downloads: none counts as removed or failed, and the Downloads page shows them again once the plugin is loaded. Until then
new grabs are refused with a message that says why, and *Health* reports it. To write one, implement `IDownloadClient`
([`Krakarr.Downloads.QBittorrent`](src/Plugins/Krakarr.Downloads.QBittorrent) is the example): test, list, add, pause,
resume, remove, files and details. Following the downloads, path mapping, seeding limits and importing are Krakarr's. The
built-in client and direct downloads are part of Krakarr and can't be unloaded.

### Environment variables

| Variable | Default | Description |
|---|---|---|
| `PUID` / `PGID` | `1000` | Only when the container starts as root (`user: "0:0"`): the user/group it drops to. Otherwise use `user:` |
| `UMASK` | `002` | File creation mask |
| `KRAKARR__URLBASE` | *(empty)* | Serve under a sub-path, e.g. `/krakarr`, behind a reverse proxy |
| `KRAKARR__PORT` | `8787` | HTTP port (outside Docker; in Docker use `ASPNETCORE_HTTP_PORTS`) |
| `Database__Provider` | `sqlite` | `sqlite` or `postgres` (to move existing data, use *Settings → Database*) |
| `Database__ConnectionString` | `/config/krakarr.db` | e.g. `Host=postgres;Database=krakarr;Username=krakarr;Password=…` |
| `AllowedHosts` | `*` | Host names Krakarr answers to, separated by `;` (e.g. `krakarr.example.com;192.168.1.10`). Set it to block DNS rebinding attacks |
| `Krakarr__TrustedProxies` | *(loopback only)* | Reverse proxies allowed to set `X-Forwarded-For`/`X-Forwarded-Proto`: IPs or CIDR ranges separated by `,` (e.g. `172.16.0.0/12` for a proxy container on a Docker network). Headers from anyone else are ignored |
| `Krakarr__SecureCookies` | `false` | Always mark the login cookie `Secure` (set it when Krakarr is only reached over HTTPS) |
| `Krakarr__SetupToken` | *(generated)* | Preset the first-run setup token instead of using a random one (useful for automated deployments) |
| `Krakarr__Auth__AttemptsPerMinutePerIp` | `10` | Requests per minute and client IP to the login, setup and password endpoints |
| `Krakarr__Auth__FailuresBeforeLockout` | `5` | Failed logins for one username before it is locked temporarily (30 s, doubling up to 15 min) |
| `Krakarr__Auth__SessionIdleTimeout` | `14.00:00:00` | A sign-in expires after this long without use |
| `Krakarr__Auth__SessionMaxAge` | `30.00:00:00` | A sign-in expires this long after the password was entered, however active it is (`0` disables) |
| `Krakarr__Hsts` | `false` | Send `Strict-Transport-Security` on HTTPS requests. Usually your reverse proxy should do this instead |
| `Krakarr__ContentSecurityPolicy` | *(built in)* | Replace the `Content-Security-Policy` header (e.g. to allow another image host), or `off` to drop it |

Any setting can also be placed in `/config/config.json` (environment variables win).

### Users and roles

The account created during setup is an **admin** (on upgrade, existing accounts become admins too). Admins add people
in *Settings → Users* and give each a role:

| Role | Can |
| --- | --- |
| **Admin** | Everything: settings, indexers, download client, API key and users |
| **Manager** | Add, search, grab and delete movies and series; approve or decline requests; manage downloads, subtitles and library imports |
| **User** | Browse Discover, the library and a calendar of titles they follow; search TMDB/TheTVDB and request movies, series, missing downloads (movies, seasons, episodes) and quality changes; follow library titles |

Everyone changes their own username and password under *Account* (the current password is required). Changing a role
takes effect immediately; resetting or changing a password, or deleting an account, signs that user out everywhere.
There is always at least one admin, and admins can't delete themselves.

### API key

Scripts and other tools use the key from *Settings → General*, sent in the `X-Api-Key` header. It acts as an admin,
except for these, which need a signed-in admin so that a leaked key is harder to turn into lasting access:

- reading or regenerating the key, or changing the other *General* settings;
- changing users, passwords, passkeys, password sign-in or two-factor sign-in;
- downloading, restoring or deleting backups (they hold the accounts and sign-in keys), or switching database.

URLs end up in proxy logs and browser history, so `?apikey=` is only accepted by the [calendar feed](#calendar), because
calendar apps can't send headers. *Settings → General* can turn that off too. If a feed URL leaks, regenerate the key.

Stored passwords and keys for other services are never shown again: settings and indexers return `********`, and sending
that back keeps the stored value. Changing the address a secret is sent to (download client, indexer, media server or OTLP
endpoint) requires entering the secret again. They are stored unencrypted in the database, so keep `/config` and its
backups private.

Search results don't show download or magnet links, because indexers often put your API key or passkey in them. API clients
grab a result by sending its `release` back as it is: its `linkToken` stands for the links and is valid for 24 hours.

Torrent details show only the host of trackers whose address may hold a passkey, and leave those trackers out of the magnet
link. Private torrents have no magnet link there, as it wouldn't work without the tracker.

### Passkeys

Anyone can add **passkeys** under *Settings → Account → Passkeys* (confirming their password) and then use *Sign in
with a passkey* on the login page instead of a username and password: a fingerprint, face, device PIN, phone or
security key. Passkeys always verify the user (PIN or biometrics) and are stored in the device or password manager;
Krakarr keeps only their public keys.

- Browsers only offer passkeys on HTTPS or `localhost`, and never for an IP address: open Krakarr through a domain name
  (behind a TLS reverse proxy that passes the original `Host` header). A passkey belongs to the host name it was
  created on, so add one per name if you reach Krakarr under several.
- Each user can rename or remove their own passkeys. An admin resetting someone's password also removes that user's
  passkeys, so a lost or stolen device can't sign in afterwards.
- With a passkey in place you can **turn off password sign-in** in the same card, so a guessed or leaked password no
  longer gets anyone in. The password still confirms changes to your account, and your last passkey can't be removed
  while it is off. An attempt with the password is answered like a wrong one; only the log says why.
- **Lost your passkeys with password sign-in off?** An admin's password reset turns it back on. If you are the only admin,
  use the [`reset-two-factor` file](#two-factor-sign-in).

### Two-factor sign-in

*Account → Two-factor sign-in* makes the password alone not enough: signing in then also takes a six-digit
code from an authenticator app (TOTP: Aegis, 2FAS, Google Authenticator, most password managers). Confirm your password,
scan the QR code and enter a code to turn it on; every other session is signed out.

- You get ten **recovery codes**, each good for one sign-in without the app. They are shown once, so save them. Make new
  ones, or turn two-factor off, with your password or a code.
- The code is asked for whatever password was typed, and a failed sign-in doesn't say which of the two was wrong. Wrong
  codes lock the username like wrong passwords do, and each code works once. The log does tell you when the password was
  right and the code wasn't: change that password.
- Passkeys don't ask for a code; they already verify you.
- The app's key is encrypted in the database with the keys in `/config/keys`, and recovery codes are stored hashed.
  Backups hold both the database and those keys, so keep them private. Codes depend on the server's clock being right.
- **Lost the app and the recovery codes?** An admin can reset it in *Settings → Users → Edit*. Resetting the password
  doesn't. If you are the only admin, put your username in a file called `reset-two-factor` in the config folder and
  restart Krakarr; it deletes the file, turns two-factor off and password sign-in on for you, and logs it. You still need your password:
  ```bash
  docker exec krakarr sh -c 'echo admin > /config/reset-two-factor'
  docker restart krakarr
  ```

**Requiring it for staff.** With *Settings → General → Require a second factor for admins and managers*, they only get a
plain user's access while their password alone signs them in. Turning on two-factor sign-in or turning off password
sign-in gives their role back right away. A passkey next to a working password doesn't count, as the password would still
be enough. You need your own second factor to turn this on, *Settings → Users* marks staff without one as *Password only*,
and the API key isn't affected.

### Requests

Users can't add titles or trigger searches themselves, so wherever an admin or manager sees *+ Add* (Discover, a title's
page, a person's credits, search results) they see *Request* instead. Users reach the search from *Find titles*, on Discover and
on the library lists. On movies and series already in the library, users can also request:

- **Downloads** for a movie, season or individual episode that isn't downloaded yet.
- **Another quality profile** for a movie or series.

All requests are listed under **Requests**:

- **Users** see their own requests and can withdraw them while pending.
- **Admins and managers** see everyone's. *Approve* opens the usual add dialog for new titles (root folder, quality
  profile, monitoring, search), monitors and optionally searches for download requests, or switches the quality profile
  and searches for upgrades for quality requests; *Decline* takes an optional reason that the requester sees. Adding a
  requested title directly (or importing it) approves its add request too.
- The notification bell in the top bar lists pending requests (those waiting for approval for admins and managers,
  your own open ones for users) and links to the Requests page.
- Each target (a new title, an un-downloaded movie/season/episode, or a title's quality change) has at most one pending
  request at a time. Once approved, add and download requests show whether the title is downloading, partially available
  (series) or available.
- Once a requested title is in the library (or a download/quality request is approved), its requester follows it
  automatically.

### Watched movies

With a media server that reports watched state (Jellyfin, Emby or Plex, see *Settings → Media servers*), Krakarr can ask
whether to delete movies once they were watched to the end. Turn it on under *Settings → Media servers → Watched movies*.

- Every half hour Krakarr reads what was played last. A requested movie counts as watched once its **requester** finished
  it (on the account linked to them); a movie nobody requested, once the default play status account did. Plays from
  before the file was imported don't count.
- The requester and the **admins and managers** get a notification in the bell, linking to **Watched** in the
  navigation, where they pick *Delete* (the movie and its files), *Keep* (never asked again) or *Remind me in N days*
  (the number of days is a setting, 7 by default).
- With *Plain users' deletions need an admin or manager to confirm them* (on by default), a user's *Delete* only asks
  staff: they confirm it with *Approve deletion* or turn it down with *Keep*.

### Following titles

Anyone can **Follow** a movie or series that is already in the library from its page; followed titles show under
*My titles* in the calendar and the *Following* filter of the movie and series lists. Admins and managers see who
follows a title next to the button. Removing a title (or a user) removes its follows.

- Whoever adds a title follows it, and requesters follow their titles once they are in the library.
- The notification bell tells you when monitored titles you follow are released (movies out on digital or physical
  media) or air (episodes), today or yesterday.

### Push notifications

Anyone can get **push notifications** on their phone or computer, even with Krakarr closed: *Settings → Account → Push
notifications → Turn on for this device*. Each device picks what it is told about, among what the user's role covers:

| Topic | Who | Default |
|---|---|---|
| A title you follow is ready to watch (imported) | Everyone | On |
| Your request is approved or declined | Everyone | On |
| Someone requests a title | Admins and managers | On |
| A download fails to import | Admins and managers | On |
| Any download is imported | Admins and managers | Off |
| A health check reports an error (at most every 6 hours per problem) | Admins | On |

- It uses the browsers' standard Web Push: Chrome, Edge, Firefox and Safari, on Android and desktops. On **iPhone and
  iPad** (iOS 16.4+), add Krakarr to the Home Screen first (*Share → Add to Home Screen*) and turn it on from there.
- Like passkeys, it needs HTTPS (or `localhost`). Krakarr posts to the browser vendors' push services
  (`fcm.googleapis.com`, `push.services.mozilla.com`, `push.apple.com`, `notify.windows.com`), so it needs outbound
  access to them; messages are end-to-end encrypted for the device.
- Signing out turns notifications off for that device. *Send test* checks a device, and other devices can be removed
  from the same page.

### Notification services

Admins can have Krakarr report to **Discord**, **Telegram**, **ntfy**, **Gotify** or any **webhook**, in *Settings →
Notifications → Add service*. Each service picks what it is told about: grabbed, imported, upgraded (an import that
replaced a file), download failed and subtitle downloaded. *Send test* tries the values in the form before you save them.

- Messages carry the title, year or episode, quality, release name, indexer and poster, and why a download failed. They
  never name paths on your server.
- Files you remove yourself and files that a rescan finds on disk are not reported.
- A webhook gets a `POST` with JSON, and the `Authorization` header you set, if any:

  ```json
  {
    "event": "Imported", "mediaType": "Movie", "title": "Dune", "year": 2021, "episodes": null, "quality": "Bluray-1080p",
    "release": "Dune.2021.1080p.BluRay.x264-GRP", "indexer": "My tracker", "details": null,
    "posterUrl": "https://image.tmdb.org/t/p/w500/…", "movieId": 12, "seriesId": null, "date": "2027-01-02T10:00:00+00:00"
  }
  ```

  `event` is `Grabbed`, `Imported`, `Upgraded`, `Failed`, `SubtitleDownloaded` or `Test`.
- A service that is unreachable or busy is tried three times; after that the message is dropped and logged. Redirects are
  not followed. Tokens and Discord webhook URLs are never shown again once saved.

#### Notification plugins

Each service is a plugin, listed below the services in *Settings → Notifications*. They work like
[subtitle plugins](#subtitle-plugins), in `/config/plugins/notifications`, so another service (email, Slack…) can be added
without rebuilding Krakarr. While a plugin is unloaded, the services that use it stay in the list as *Unavailable*, keep
their settings and get no messages.

To write one, implement `INotificationService`, or derive from `HttpNotificationService` when a message is one HTTP request:
the included ones, such as [`Krakarr.Notifications.Gotify`](src/Plugins/Krakarr.Notifications.Gotify), are short examples.
What it asks for is declared as fields, which Krakarr shows, checks and stores; a field of the type `Secret` is masked.

### Health checks

*Settings → Health* (admins) lists setup problems that would otherwise go unnoticed, and each one also shows in the
admins' notification bell until it is fixed (a dismissed problem comes back if it gets worse):

- Low disk space on the filesystems holding the root folders and the download folder (a warning below 10 % free,
  at most 50 GB; an error below 2 %, at most 5 GB).
- Root folders that are missing, read-only, or empty while the library has files there (an unmounted share).
- Downloads and root folders on different filesystems while hardlinks are on, so imports copy instead.
- A download client that can't be reached, and a download folder that is missing or read-only.
- No enabled indexer, indexers that keep failing, or whose plugin isn't loaded.
- A missing or rejected TMDB key, a series metadata source that isn't set up, rejects its settings or whose plugin isn't
  loaded, the same for the plugins of ratings and scene mapping, and subtitles on without a working provider. Keys are validated against
  the service when they change, then daily (hourly after a failure); *Check now* validates them again.

The checks run every 5 minutes and right after settings, root folders, indexers or the download client change.
`GET /api/v1/system/health` returns the same report; `/api/v1/health` stays an anonymous liveness probe. The Docker
image's `HEALTHCHECK` calls it through `dotnet /app/Krakarr.Host.dll --healthcheck`, which exits 0 when the instance
answers on loopback (honouring the port and `KRAKARR__URLBASE`), so the image ships no curl.

**Indexer backoff:** an indexer whose query fails is skipped by searches and RSS syncs for 5 minutes, then 10, 20 and
so on, doubling up to 24 hours while it keeps failing. Any successful query, a successful *Test*, or editing the
indexer clears it. The Indexers page shows which indexers are failing and until when; picking a failing indexer
explicitly in a manual search still queries it.

### Backups and restore

*Settings → Backups* (admins) makes a zip of the database, the data-protection keys (`/config/keys`) and
`/config/config.json` into `/config/Backups`. A backup runs weekly by default (set the interval in days, 0 = off) and
the newest 5 are kept (scheduled and manual together); *Back up now* makes one immediately. The SQLite database is
copied with `VACUUM INTO`, so backups are consistent while Krakarr runs. Copy the zips off the machine too: a backup on
the same SD card or disk won't survive it failing.

To restore, pick *Restore* next to a backup or upload a zip with *Restore from file…*. The archive is checked (it must be
a Krakarr backup for the same database provider) and applied the **next time Krakarr starts**, so restart the container
afterwards. On startup the database is checked with `PRAGMA quick_check` before anything is replaced; the replaced
files stay next to the new ones with a `.pre-restore` suffix, and a backup that fails is kept as
`/config/restore-failed.zip`. The Backups page shows the outcome after the restart.

**PostgreSQL:** backups only hold the settings, keys and `config.json`. Back up the database itself with `pg_dump`,
e.g. `docker exec postgres pg_dump -U krakarr -Fc krakarr > krakarr.dump`, and restore it with `pg_restore` before
restoring the Krakarr backup.

The API is `GET /api/v1/system/backups` (list), `POST` (back up now), `GET`/`DELETE /api/v1/system/backups/{name}`,
`POST /api/v1/system/backups/restore` (zip as the request body), `POST /api/v1/system/backups/{name}/restore` and
`DELETE /api/v1/system/backups/restore` (cancel a staged restore). The [API key](#api-key) can only list and make
backups; the rest needs a signed-in admin, so copy the zips from `/config/Backups` when scripting it.

### Switching database (SQLite ⇄ PostgreSQL)

*Settings → Database* (admins) moves Krakarr's data to another database without losing any of it. Pick the new database
(a PostgreSQL server, or a SQLite file in `/config`), *Test connection*, then *Switch on next restart*. On the next start,
before anything else opens the database, Krakarr migrates both databases to the current schema, copies every table
(in one transaction, in batches, keeping ids), checks the row counts and points `config.json` at the new database. The
previous `config.json` is kept as `config.json.pre-switch` and the old database is left untouched, unless you tick
*Delete the SQLite file* when leaving SQLite: then the file goes once the copy has succeeded. Otherwise the page keeps
offering *Delete old database* after the restart, for when you've checked everything made it across. If the copy fails,
nothing changes: Krakarr keeps running on the old database and the page shows why.

- The new database must be empty. Krakarr creates a missing PostgreSQL database if the user may create databases.
- If `Database__Provider` / `Database__ConnectionString` environment variables choose the database, Krakarr can't
  change them: the page lists the values to set. Set them and recreate the container; the copy runs on that start.
- PostgreSQL only stores UTC times and enforces column lengths: times are converted, and the rare value longer than its
  column is shortened (the outcome lists how many).
- Make a backup first. Switching back later works the same way, into a new SQLite file.

### Updating without downtime

A new container can start next to the old one on the same `/config`, behind a reverse proxy such as Traefik. Krakarr locks
`/config/instance.lock`, so only one of them works at a time: the new one starts **on standby**, where it serves the UI and
API and passes its health check, but downloads, scheduled tasks, commands, health checks and re-encoding wait until the old
one has stopped. The lock is freed however the old one ends, and the log says when the new one takes over.

- **Both versions must have this feature.** An older Krakarr takes no lock, so replace it the usual way once.
- **No `container_name` and no published ports**, or the two containers clash. The built-in torrent client needs its port
  published to accept incoming peers, so rolling updates suit an external qBittorrent best.
- While both run, live download progress is missing from pages the new one serves, and changes to the built-in client's
  torrents wait for it to take over.
- The new version migrates the database while the old one still uses it. After a migration that the old version can't work
  with, its requests may fail until it stops.
- A staged restore or database switch is not applied by a rolling update; restart the container for that.
- `/config` must be on a filesystem of the Docker host itself. Network shares may not support the lock.

With [Muelle](https://github.com/carlescs/muelle), label the service `muelle.rolling=true`.

### Security notes

- **Root folders are the boundary.** Movie and series folders must be directly inside a configured root folder, and
  *Delete with files* only ever removes folders inside a root folder.
- **Brute-force protection.** Credential endpoints are rate limited per IP, repeated failures lock the username
  temporarily, and failed logins are logged as warnings (with the client IP) for tools like fail2ban.
- **Use HTTPS.** Krakarr serves plain HTTP, so without a proxy passwords and the login cookie travel unencrypted. Put a
  TLS reverse proxy (Caddy, Traefik, nginx…) in front before using it outside a network you trust, and never forward port
  8787 itself to the internet. With the proxy in place:
  - publish the port only to the proxy: `127.0.0.1:8787:8787` when it runs on the same host, or no `ports:` entry at all
    when it shares a Docker network with Krakarr;
  - set `Krakarr__TrustedProxies` to the proxy's address, `Krakarr__SecureCookies=true` and `AllowedHosts` to your host
    name.

  With Caddy, the whole proxy configuration is:
  ```
  krakarr.example.com {
      reverse_proxy krakarr:8787
  }
  ```
- **Other services over HTTP.** The qBittorrent password (or API key) is sent as it is when its URL starts with `http://`.
  That is fine on the same host or Docker network; use `https://` across any other network. Settings shows a reminder.
- **Reverse proxies must be trusted explicitly.** `X-Forwarded-For`/`X-Forwarded-Proto` are only honoured from loopback
  and `Krakarr__TrustedProxies`, so clients cannot fake their IP (rate limits, logs) or HTTPS. If your proxy runs in
  another container or host, add its address or network; Krakarr logs a warning naming the address it ignored.
- **A second factor.** Turn on [two-factor sign-in](#two-factor-sign-in) or use [passkeys](#passkeys) with password sign-in off, and require it for admins and managers in *Settings → General*.
- **Sessions can be revoked.** Every request re-checks the account, so deleting a user, changing a role or changing a
  password applies at once, and a password change signs out every other session. *Settings → Account → Sign out other
  sessions* does the same without changing the password. Sign-ins also expire 30 days after the password (or passkey)
  was entered.
- **Paths from requests are limited.** A download's save path must lie in the download directory, a root folder or, with
  an external client, its save path or path mapping (after resolving `..` and symlinks), and its category can't lead out of the
  download directory. Downloads, root folders and the folder browser never reach the config directory or `/proc`,
  `/sys`, `/dev`, `/etc` and `/boot`, nor can a root folder contain them (so not `/`).
- **Hardened container.** The image never runs as root (`1000:1000`, or `user:`), and `/app` (binaries and web UI) is
  owned by root and read-only to it; Krakarr writes only to `/config`, `/data` and `/tmp`. So it needs no capabilities
  and you can lock the container down further (commented out in `docker-compose.yml`):
  ```yaml
  read_only: true
  tmpfs:
    - /tmp
  cap_drop: [ALL]
  security_opt:
    - no-new-privileges:true
  ```
  If you start it as root (`user: "0:0"`) to use `PUID`/`PGID`, add `cap_add: [CHOWN, SETUID, SETGID]` so the
  entrypoint can chown `/config` and drop to `PUID:PGID`.
- **Browser hardening headers.** Every response carries a strict `Content-Security-Policy` (scripts only from Krakarr
  itself, images also from TMDB and TheTVDB), `X-Frame-Options: DENY`, `X-Content-Type-Options: nosniff`,
  `Referrer-Policy: no-referrer` and a restrictive `Permissions-Policy`.

## Architecture

A **modular monolith**. Each replaced app is a project with its own services, endpoints and background tasks.
They communicate in-process through interfaces, never over HTTP.

```
src/
  Krakarr.Host/          ASP.NET Core host: auth (cookie + X-Api-Key), SignalR hub, settings/system APIs, serves the SPA
  Krakarr.Core/          Domain entities, quality catalogue, event hub abstraction, command queue + scheduler
  Krakarr.Data/          KrakarrDbContext, settings store, seeding
  Krakarr.Data.Sqlite/   SQLite migrations
  Krakarr.Data.Postgres/ PostgreSQL migrations
  Krakarr.Media/         Release-name parser, naming templates, hardlink/copy file transfer
  Krakarr.Indexers/      Indexers (each type a plugin: Torznab, Newznab) + aggregated search (Prowlarr)
  Krakarr.Downloads/     MonoTorrent engine wrapper, external clients (each a plugin), grab-from-indexer (qBittorrent)
  Krakarr.Movies/        TMDB, decision engine, search/grab, import, RSS sync (Radarr)
  Krakarr.Ratings/       Scores and facts by IMDb id (each provider a plugin: OMDb), refresh task
  Krakarr.Series/        TMDB or another metadata source (each a plugin: TheTVDB), episode decisions, search/grab, import, RSS (Sonarr)
  Krakarr.Subtitles/     Subtitle providers, scoring, search task, files  (Bazarr)
  Krakarr.Notifications/ Discord, Telegram, ntfy, Gotify and webhook messages about grabs, imports and failures (each a plugin)
  Krakarr.MediaServers/  Jellyfin, Emby and Plex: folder rescans, play status, links to titles (each a plugin)
  Krakarr.Transcoding/   Rule-based re-encoding: encoder detection, ffmpeg jobs, safe replacement (Tdarr-like)
web/                     Angular 22 + Tailwind 4 frontend
tests/                   xUnit v3 unit + HTTP integration tests
```

**Movie pipeline:** *add (TMDB)* → *search all indexers (Torznab, by IMDb id when supported)* → *decision engine*
(title/year/id match, wanted languages, quality profile, custom format score, size limits, seeders, upgrade/cutoff) → *grab* (.torrent or magnet into the
embedded engine) → *download completes* → *import* (unpack archives, pick main video, rename by template, hardlink into the library)
→ *seed until the ratio/time limit*, then remove the torrent from the client (or stop it).

## Development

Prerequisites: .NET 11 SDK, Node.js 22+.

```bash
# Run everything at http://localhost:8787 (data in src/Krakarr.Host/data).
# The first build runs `npm ci` and builds the Angular UI into src/Krakarr.Host/wwwroot;
# later builds only rebuild the UI when files under web/ change.
dotnet run --project src/Krakarr.Host
```

```bash
# Frontend hot reload: run the backend without the UI build, plus the Angular dev server
# (http://localhost:4200, proxies /api and /hubs to :8787)
dotnet run --project src/Krakarr.Host -p:SkipWebBuild=true
cd web && npm ci && npm start
```

```bash
# Tests
dotnet test --solution Krakarr.slnx -p:SkipWebBuild=true
cd web && npx ng test --watch=false
```

```bash
# New EF Core migration (run once per provider)
dotnet tool restore
dotnet ef migrations add <Name> --project src/Krakarr.Data.Sqlite --startup-project src/Krakarr.Data.Sqlite --output-dir Migrations
dotnet ef migrations add <Name> --project src/Krakarr.Data.Postgres --startup-project src/Krakarr.Data.Postgres --output-dir Migrations
```

API documentation (OpenAPI) is served at `/api/openapi/v1.json`.

### Commits, versions and releases

- Commit messages follow [Conventional Commits](https://www.conventionalcommits.org): `feat(series): add calendar`,
  `fix: crash on empty folder`, `feat!: …` or a `BREAKING CHANGE:` footer for breaking changes.
  CI checks every pushed commit. Enable the same check locally with `git config core.hooksPath .githooks`.
- Versions are [SemVer](https://semver.org) git tags (`vX.Y.Z`). They are computed by `scripts/release/next-version.mjs`:

  | Commit | Bump |
  |---|---|
  | `feat` | minor |
  | `fix` / `perf` | patch |
  | breaking | major (minor while the version is below 1.0) |
  | `docs`, `chore`, `ci`, `test`, `refactor`, … | none |
- **CI** (`.github/workflows/ci.yml`) runs commit linting, backend and frontend tests on pull requests and on every push to `main`.
- **Release** (`.github/workflows/release.yml`), on every push to `main`:
  1. Runs CI.
  2. Publishes `ghcr.io/carlescs/krakarr:edge`.
  3. If the new commits warrant a version, it also creates the `vX.Y.Z` tag, a GitHub release with grouped notes, and the
     `X.Y.Z`/`X.Y`/`latest` image tags.
- **Manual release:** *Actions → Release → Run workflow*:
  - `bump`: `auto` (from commits, at least a patch), `patch`, `minor` or `major`.
  - `version`: an explicit version, e.g. `1.0.0`.
  - `prerelease`: an identifier such as `rc`, which produces `X.Y.Z-rc.N`.
- Local builds report version `0.0.0-dev`. CI passes the real one with `-p:Version=` and `--build-arg VERSION=`.

### Notes

- `Npgsql.EntityFrameworkCore.PostgreSQL` 11 is still a release candidate and pins EF Core RC; Krakarr lifts it to
  EF Core 11 GA (warning `NU1608` is suppressed). Bump it once Npgsql 11 is released.

## Roadmap

- **Movies and series:** import lists such as Trakt and IMDb ([#104](https://github.com/carlescs/krakarr/issues/104)), delay profiles ([#106](https://github.com/carlescs/krakarr/issues/106)), import from Radarr and Sonarr ([#116](https://github.com/carlescs/krakarr/issues/116))
- **Subtitles (Bazarr):** languages per library or title ([#311](https://github.com/carlescs/krakarr/issues/311)), encoding fixes ([#5](https://github.com/carlescs/krakarr/issues/5))
- **Indexers (Prowlarr):** native tracker definitions, Cardigann-style ([#113](https://github.com/carlescs/krakarr/issues/113)), statistics ([#315](https://github.com/carlescs/krakarr/issues/315)), Torznab proxy for other apps
- **Downloads:** per-torrent limits, queueing, file selection and speed schedules ([#112](https://github.com/carlescs/krakarr/issues/112)), VPN binding ([#111](https://github.com/carlescs/krakarr/issues/111)), seeding rules per indexer ([#102](https://github.com/carlescs/krakarr/issues/102)), Usenet ([#308](https://github.com/carlescs/krakarr/issues/308))
- **Requests:** quotas, auto-approval, 4K and choosing seasons ([#115](https://github.com/carlescs/krakarr/issues/115)), problem reports ([#310](https://github.com/carlescs/krakarr/issues/310))
