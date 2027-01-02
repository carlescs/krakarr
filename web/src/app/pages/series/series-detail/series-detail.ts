import { Component, DestroyRef, OnInit, computed, effect, inject, input, numberAttribute, signal, untracked, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { DatePipe, NgTemplateOutlet } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../../core/api';
import { Libraries, libraryRoute } from '../../../core/libraries';
import { Auth } from '../../../core/auth';
import { Events } from '../../../core/events';
import { AgoPipe, BytesPipe, airsOn, scoreClass } from '../../../core/format';
import { Episode, EpisodeRelease, HistoryItem, MediaRequest, PlayState, QualityProfile, SeasonInfo, Series, SeriesPlayStatus, SubtitleFile, EpisodeNumbering, TranscodeScanResult, TranscodeScope, UntrackedFile } from '../../../core/models';
import { Toasts } from '../../../core/toast';
import { ReleaseSearch } from '../../../core/indexer-search';
import { Languages } from '../../../core/languages';
import { MediaServerLinks } from '../../../core/media-server-links';
import { MediaServerButtons } from '../../../shared/media-server-buttons/media-server-buttons';
import { LanguageOverride } from '../../../shared/language-override/language-override';
import { AlternateTitles } from '../../../shared/alternate-titles/alternate-titles';
import { IndexerProgress } from '../../../shared/indexer-progress/indexer-progress';
import { Modal } from '../../../shared/modal/modal';
import { TableSort } from '../../../core/table-sort';
import { SortHeader } from '../../../shared/sort-header/sort-header';
import { Poster } from '../../../shared/poster/poster';
import { Overview } from '../../../shared/overview/overview';
import { LibraryCredits } from '../../../shared/library-credits/library-credits';
import { RelatedTitles } from '../../../shared/related-titles/related-titles';
import { TitleHistory } from '../../../shared/title-history/title-history';
import { TitleReviews } from '../../../shared/title-reviews/title-reviews';
import { Progress } from '../../../shared/progress/progress';
import { SubtitleManager } from '../../../shared/subtitle-manager/subtitle-manager';
import { BestMatchItem, SubtitleBestMatch } from '../../../shared/subtitle-best-match/subtitle-best-match';
import { SubtitleLanguages } from '../../../core/subtitles';
import { LoadError } from '../../../shared/load-error/load-error';
import { MoreMenu } from '../../../shared/more-menu/more-menu';
import { SubscribeButton } from '../../../shared/subscribe-button/subscribe-button';
import { ExternalLinks } from '../../../shared/external-links/external-links';
import { OmdbFacts } from '../../../shared/omdb-facts/omdb-facts';
import { OmdbState } from '../../../core/omdb';
import { EpisodeDetailsDialog } from '../episode-details/episode-details';
import { OrganizeFilesDialog } from '../../../shared/organize-files/organize-files';
import { DeleteFilesDialog } from '../../../shared/delete-files/delete-files';
import { MediaDownloads } from '../../../shared/media-downloads/media-downloads';
import { QualityRequestModal } from '../../../shared/quality-request-modal/quality-request-modal';
import { TranscodePanel } from '../../../shared/transcode-panel/transcode-panel';
import { ForceTranscodeDialog, queuedMessage } from '../../../shared/force-transcode/force-transcode';
import { CustomTranscodeDialog } from '../../../shared/custom-transcode/custom-transcode';
import { PageTitle } from '../../../core/page-title';
import { Place } from '../../../core/place';
import { BackLink } from '../../../shared/back-link/back-link';

const ICON_SEARCH = 'm21 21-5.197-5.197m0 0A7.5 7.5 0 1 0 5.196 5.196a7.5 7.5 0 0 0 10.607 10.607Z';
const ICON_LIST = 'M8.25 6.75h12M8.25 12h12m-12 5.25h12M3.75 6.75h.007v.008H3.75V6.75Zm.375 0a.375.375 0 1 1-.75 0 .375.375 0 0 1 .75 0ZM3.75 12h.007v.008H3.75V12Zm.375 0a.375.375 0 1 1-.75 0 .375.375 0 0 1 .75 0Zm-.375 5.25h.007v.008H3.75v-.008Zm.375 0a.375.375 0 1 1-.75 0 .375.375 0 0 1 .75 0Z';
/** Arrows pointing in (Heroicons): re-encoding to a smaller file. */
const ICON_REENCODE = 'M9 9V4.5M9 9H4.5M9 9 3.75 3.75M9 15v4.5M9 15H4.5M9 15l-5.25 5.25M15 9h4.5M15 9V4.5M15 9l5.25-5.25M15 15h4.5M15 15v4.5m0-4.5 5.25 5.25';
const ICON_TRASH = 'm14.74 9-.346 9m-4.788 0L9.26 9m9.968-3.21c.342.052.682.107 1.022.166m-1.022-.165L18.16 19.673a2.25 2.25 0 0 1-2.244 2.077H8.084a2.25 2.25 0 0 1-2.244-2.077L4.772 5.79m14.456 0a48.108 48.108 0 0 0-3.478-.397m-12 .562c.34-.059.68-.114 1.022-.165m0 0a48.11 48.11 0 0 1 3.478-.397m7.5 0v-.916c0-1.18-.91-2.164-2.09-2.201a51.964 51.964 0 0 0-3.32 0c-1.18.037-2.09 1.022-2.09 2.201v.916m7.5 0a48.667 48.667 0 0 0-7.5 0';
const ICON_CC = 'M7.5 8.25h9m-9 3H12m-9.75 1.51c0 1.6 1.123 2.994 2.707 3.227 1.129.166 2.27.293 3.423.379.35.026.67.21.865.501L12 21l2.755-4.133a1.14 1.14 0 0 1 .865-.501 48.172 48.172 0 0 0 3.423-.379c1.584-.233 2.707-1.626 2.707-3.228V6.741c0-1.602-1.123-2.995-2.707-3.228A48.394 48.394 0 0 0 12 3c-2.392 0-4.744.175-7.043.513C3.373 3.746 2.25 5.14 2.25 6.741v6.018Z';
const ICON_BOOKMARK = 'M17.593 3.322c1.1.128 1.907 1.077 1.907 2.185V21L12 17.25 4.5 21V5.507c0-1.108.806-2.057 1.907-2.185a48.507 48.507 0 0 1 11.186 0Z';
const ICON_DOWNLOAD = 'M3 16.5v2.25A2.25 2.25 0 0 0 5.25 21h13.5A2.25 2.25 0 0 0 21 18.75V16.5M16.5 12 12 16.5m0 0L7.5 12m4.5 4.5V3';

interface ReleaseTarget { label: string; season?: number; episodeId?: number; }

/** "S01E01–E03, S02E01": consecutive episodes collapse into a range. */
export function episodeCodes(episodes: readonly Pick<Episode, 'seasonNumber' | 'episodeNumber'>[]): string {
  const seasons = new Map<number, number[]>();
  for (const e of episodes) seasons.set(e.seasonNumber, [...(seasons.get(e.seasonNumber) ?? []), e.episodeNumber]);
  const pad = (n: number) => String(n).padStart(2, '0');
  return [...seasons].sort(([a], [b]) => a - b).map(([season, numbers]) => {
    const sorted = [...new Set(numbers)].sort((a, b) => a - b);
    const runs: string[] = [];
    for (let i = 0; i < sorted.length;) {
      let j = i;
      while (j + 1 < sorted.length && sorted[j + 1] === sorted[j] + 1) j++;
      runs.push(`E${pad(sorted[i])}` + (j > i ? `–E${pad(sorted[j])}` : ''));
      i = j + 1;
    }
    return `S${pad(season)}` + runs.join(' ');
  }).join(', ');
}

@Component({
  selector: 'kr-series-detail',
  imports: [MediaServerButtons, BackLink, LoadError, DeleteFilesDialog, OrganizeFilesDialog, MoreMenu, MediaDownloads, RouterLink, ExternalLinks, OmdbFacts, EpisodeDetailsDialog, SubscribeButton, QualityRequestModal, LibraryCredits, RelatedTitles, TitleHistory, TitleReviews, LanguageOverride, AlternateTitles, FormsModule, DatePipe, NgTemplateOutlet, Poster, Overview, Progress, Modal, IndexerProgress, BytesPipe, AgoPipe, SubtitleManager, SubtitleBestMatch, SortHeader, TranscodePanel, ForceTranscodeDialog, CustomTranscodeDialog],
  templateUrl: './series-detail.html',
  styleUrl: './series-detail.scss',
})
export class SeriesDetailPage implements OnInit {
  readonly id = input.required({ transform: numberAttribute });

  protected readonly auth = inject(Auth);
  private readonly api = inject(Api);
  /** What "Library default" means for the library picked in the edit dialog. */
  protected readonly libraryNumbering = (libraryId: number) =>
    ({ Standard: 'season and episode', Absolute: 'absolute', Daily: 'daily' })[this.libraryList.byId(libraryId)?.defaultNumbering ?? 'Standard'];
  /** Series libraries, for moving the series to another one in the edit dialog. */
  protected readonly libraries = computed(() => this.libraryList.series());
  private readonly libraryList = inject(Libraries);
  private readonly pageTitle = inject(PageTitle);
  private readonly place = inject(Place);
  protected readonly libraryRoute = libraryRoute;
  protected readonly library = computed(() => this.libraryList.byId(this.series()?.libraryId ?? 0));
  protected editLibraryId = 0;
  protected editNumbering: EpisodeNumbering = 'Library';
  protected editContinuous = false;
  private readonly toasts = inject(Toasts);
  private readonly events = inject(Events);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);

  protected readonly icons = { search: ICON_SEARCH, list: ICON_LIST, bookmark: ICON_BOOKMARK, cc: ICON_CC, trash: ICON_TRASH, download: ICON_DOWNLOAD, reencode: ICON_REENCODE };
  /** Episode whose file is being sent to the re-encoding queue. */
  protected readonly reencodingEpisodeId = signal<number | null>(null);
  /** An episode whose re-encode no rule matched, while the force dialog asks about it. */
  protected readonly forceReencode = signal<{ label: string; scope: TranscodeScope; reason: string | null } | null>(null);
  /** The episode the "re-encode with options" dialog is open for. */
  protected readonly customReencode = signal<{ label: string; scope: TranscodeScope } | null>(null);
  protected readonly airsOn = airsOn;
  protected readonly subtitles = signal<SubtitleFile[]>([]);
  protected readonly subtitleEpisode = signal<Episode | null>(null);
  /** Language the subtitle dialog searches first (a missing one that was clicked); null = every missing language. */
  protected readonly subtitleLanguage = signal<string | null>(null);
  /** Episodes of a season to review best-match subtitles for, one dialog step per file. */
  protected readonly bestMatch = signal<BestMatchItem[] | null>(null);
  /** Episode files waiting for the delete confirmation. */
  protected readonly fileDeletion = signal<{ title: string; unmonitorLabel: string; fileIds: number[]; paths: string[] } | null>(null);
  /** Video files in the series folder that no episode points at (staff only); they can only be deleted. */
  protected readonly untrackedFiles = signal<UntrackedFile[]>([]);
  /** Untracked files waiting for the delete confirmation. */
  protected readonly untrackedDeletion = signal<string[] | null>(null);
  /** Untracked files whose name maps to an episode, keyed by episode id (other copies of that episode on disk). */
  protected readonly untrackedByEpisode = computed(() => {
    const map = new Map<number, UntrackedFile[]>();
    for (const f of this.untrackedFiles()) {
      for (const id of f.episodeIds) map.set(id, [...(map.get(id) ?? []), f]);
    }
    return map;
  });
  protected readonly subtitlesByFile = computed(() => {
    const map = new Map<number, SubtitleFile[]>();
    for (const s of this.subtitles()) {
      if (!s.episodeFileId) continue;
      const list = map.get(s.episodeFileId);
      if (list) list.push(s); else map.set(s.episodeFileId, [s]);
    }
    return map;
  });
  protected readonly subtitleLanguages = inject(SubtitleLanguages);
  /** Wanted subtitle languages each downloaded episode is missing, keyed by episode file id. */
  protected readonly missingSubtitles = computed(() => {
    const map = new Map<number, string[]>();
    if (!this.subtitleLanguages.wanted()?.enabled) return map;
    const byFile = this.subtitlesByFile();
    for (const e of this.episodes()) {
      if (!e.episodeFile) continue;
      const missing = this.subtitleLanguages.missing(byFile.get(e.episodeFile.id) ?? []);
      if (missing.length > 0) map.set(e.episodeFile.id, missing);
    }
    return map;
  });
  /** Per season, how many downloaded episodes miss a wanted subtitle language. */
  protected readonly seasonSubtitleGaps = computed(() => {
    const missing = this.missingSubtitles();
    const counts = new Map<number, number>();
    for (const e of this.episodes()) {
      if (e.episodeFile && missing.has(e.episodeFile.id)) counts.set(e.seasonNumber, (counts.get(e.seasonNumber) ?? 0) + 1);
    }
    return counts;
  });
  /** Episode whose details dialog is open; read from `episodes` so download progress stays live. */
  protected readonly detailEpisodeId = signal<number | null>(null);
  protected readonly detailEpisode = computed(() => this.episodes().find(e => e.id === this.detailEpisodeId()) ?? null);
  protected readonly series = signal<Series | null>(null);
  /** Why the page couldn't load; null while loading or loaded. */
  protected readonly loadError = signal<unknown>(null);
  /** Stored OMDb data, or what the external links fetched when the series has none yet. */
  protected readonly omdb = new OmdbState(() => this.series());
  /** The series' page in the media servers, once an episode is downloaded and they have scanned it. */
  private readonly serverLinks = new MediaServerLinks();
  protected readonly links = this.serverLinks.found;
  /** Watched episodes on each media server set up to report them. */
  protected readonly playStatus = signal<SeriesPlayStatus[]>([]);
  /** The downloads the play status was read for, so reloads of the same series don't ask again. */
  private playStatusKey: string | null = null;
  /** Watched and part-way watched episodes by id, with their state on each server. */
  protected readonly episodePlay = computed(() => {
    const byEpisode = new Map<number, PlayState[]>();
    for (const server of this.playStatus()) {
      for (const e of server.episodes) {
        const state: PlayState = { server: server.server, played: e.played, playCount: e.played ? 1 : 0, progress: e.progress, lastPlayed: e.lastPlayed };
        byEpisode.set(e.episodeId, [...(byEpisode.get(e.episodeId) ?? []), state]);
      }
    }
    return byEpisode;
  });
  protected readonly episodes = signal<Episode[]>([]);
  /** Torrents of this series in the download clients (live). */
  protected readonly downloads = computed(() => this.events.downloads().filter(d => d.seriesId === this.id()));
  /** Episode codes each active torrent is downloading, from the episodes that point at it. */
  protected readonly downloadLabels = computed(() => {
    const byHash = new Map<string, Episode[]>();
    for (const e of this.episodes()) {
      if (e.downloadHash) byHash.set(e.downloadHash, [...(byHash.get(e.downloadHash) ?? []), e]);
    }
    return new Map([...byHash].map(([hash, eps]) => [hash, episodeCodes(eps)]));
  });
  protected readonly history = signal<HistoryItem[]>([]);
  protected readonly profiles = signal<QualityProfile[]>([]);
  protected readonly openRequests = signal<MediaRequest[]>([]);
  protected readonly pendingQuality = computed(() => this.openRequests().find(r => r.kind === 'Quality') ?? null);
  protected readonly pendingSeasonDownloads = computed(() => new Set(
    this.openRequests().filter(r => r.kind === 'Download' && r.seasonNumber != null && r.episodeNumber == null).map(r => r.seasonNumber!),
  ));
  protected readonly pendingEpisodeDownloads = computed(() => new Set(
    this.openRequests().filter(r => r.kind === 'Download' && r.seasonNumber != null && r.episodeNumber != null).map(r => `${r.seasonNumber}:${r.episodeNumber}`),
  ));
  protected readonly requestingKey = signal<string | null>(null);
  protected readonly requestingQuality = signal(false);
  protected readonly expanded = signal(new Set<number>());
  protected readonly releaseTarget = signal<ReleaseTarget | null>(null);
  protected readonly releaseSearch = new ReleaseSearch<EpisodeRelease>();
  /** Best first, re-ranked as indexers answer. */
  protected readonly releases = this.releaseSearch.results;
  protected readonly scoreClass = scoreClass;
  protected readonly releaseSort = new TableSort(this.releaseSearch.filtered, {
    release: r => r.release.title,
    // Season packs first, then by episode label.
    episodes: r => (r.seasonPack ? '0 ' : '1 ') + (r.episodes ?? ''),
    indexer: r => r.release.indexerName,
    size: { value: r => r.release.size, desc: true },
    peers: { value: r => r.release.seeders, desc: true },
    quality: { value: r => r.qualityWeight, desc: true },
    language: r => this.languages.describe(r.languages),
    score: r => r.customFormatScore ?? 0,
  });
  protected readonly searching = this.releaseSearch.running;
  protected readonly grabbing = signal<string | null>(null);
  protected readonly editing = signal(false);
  /** Whether the TMDB crew section lists anyone (null while loading); OMDb's director and writer show only when it doesn't. */
  protected readonly hasCrew = signal<boolean | null>(null);
  private readonly alternateTitles = viewChild(AlternateTitles);
  protected readonly confirmDelete = signal(false);
  protected readonly organizing = signal(false);
  protected editTitle = '';
  protected editMonitored = true;
  protected editSeasonFolder = true;
  protected editProfileId = 0;
  protected editLanguages: string[] | null = null;
  protected readonly languages = inject(Languages);
  protected deleteFiles = false;
  private expandedInitialised = false;

  /** Seasons that have files, for queuing one season's re-encode. */
  protected readonly fileSeasons = computed(() => (this.series()?.seasons ?? []).filter(x => x.episodeFileCount > 0).map(x => x.seasonNumber).sort((a, b) => a - b));
  protected readonly seasonsDesc = computed(() => [...(this.series()?.seasons ?? [])].sort((a, b) => b.seasonNumber - a.seasonNumber));
  protected readonly profileName = computed(() => this.profiles().find(p => p.id === this.series()?.qualityProfileId)?.name ?? '');

  constructor() {
    this.destroyRef.onDestroy(() => this.serverLinks.reset());
    // The router reuses this component when navigating between series (/series/1 → /series/2),
    // so (re)load whenever the id changes rather than only once in ngOnInit.
    effect(() => {
      const id = this.id();
      untracked(() => {
        this.reset();
        this.load(id);
      });
    });

    // Live download progress while torrents for this show are active.
    let lastActive = false;
    effect(() => {
      const active = this.events.downloads().some(d => d.seriesId === this.id() && !d.imported);
      if (active || lastActive) untracked(() => this.loadEpisodes());
      lastActive = active;
    });
  }

  ngOnInit() {
    this.libraryList.load().catch(() => { /* Retried by the next load: a failed fetch is not cached. */ });
    this.api.qualityProfiles().then(p => this.profiles.set(p));
    this.languages.load().catch(() => { /* Optional catalogue: until it loads, codes show instead of names; the next load retries. */ });
    this.subtitleLanguages.load().catch(() => { /* Optional catalogue: until it loads, codes show instead of names; the next load retries. */ });
    this.events.seriesUpdated.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(e => { if (e.id === this.id()) this.load(); });
    this.events.historyAdded.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(h => { if (h.seriesId === this.id()) this.loadHistory(); });
    this.events.subtitlesUpdated.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(e => { if (e.seriesId === this.id()) this.loadSubtitles(); });
    this.events.requestsUpdated.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(() => { void this.loadRequests(); });
  }

  async loadSubtitles() {
    const id = this.id();
    const files = await this.api.subtitleFiles({ seriesId: id });
    if (id === this.id()) this.subtitles.set(files);
  }

  /** Clears everything tied to the previous series so nothing leaks across navigations. */
  private reset() {
    this.series.set(null);
    this.loadError.set(null);
    this.serverLinks.reset();
    this.playStatus.set([]);
    this.playStatusKey = null;
    this.episodes.set([]);
    this.history.set([]);
    this.subtitles.set([]);
    this.openRequests.set([]);
    this.requestingKey.set(null);
    this.requestingQuality.set(false);
    this.subtitleEpisode.set(null);
    this.bestMatch.set(null);
    this.fileDeletion.set(null);
    this.untrackedFiles.set([]);
    this.untrackedDeletion.set(null);
    this.detailEpisodeId.set(null);
    this.expanded.set(new Set<number>());
    this.expandedInitialised = false;
    this.releaseTarget.set(null);
    this.releaseSearch.reset();
    this.grabbing.set(null);
    this.editing.set(false);
    this.confirmDelete.set(false);
    this.organizing.set(false);
    this.deleteFiles = false;
  }

  protected retryLoad() {
    this.loadError.set(null);
    void this.load();
  }

  private async load(id = this.id()) {
    try {
      void this.loadRequests(id);
      void this.loadUntracked(id);
      const [s] = await Promise.all([this.api.series(id), this.loadEpisodes(), this.loadHistory(), this.loadSubtitles()]);
      if (id !== this.id()) return; // navigated to another series meanwhile
      this.series.set(s);
      this.pageTitle.set(s.title);
      this.place.setLibrary(`/series/${id}`, s.libraryId);
      this.editTitle = s.title;
      this.editMonitored = s.monitored;
      this.editSeasonFolder = s.seasonFolder;
      this.editProfileId = s.qualityProfileId;
      this.editLibraryId = s.libraryId;
      this.editNumbering = s.numbering ?? 'Library';
      this.editContinuous = s.continuousNumbering ?? false;
      this.editLanguages = s.languages ? [...s.languages] : null;
      this.serverLinks.watch(s.episodeFileCount > 0 ? `${id}:${s.episodeFileCount}` : null, () => this.api.seriesLinks(id));
      void this.loadPlayStatus(id, s.episodeFileCount > 0 ? `${id}:${s.episodeFileCount}` : null);
      if (!this.expandedInitialised) {
        // Open the latest regular season by default.
        const latest = Math.max(0, ...s.seasons.map(x => x.seasonNumber));
        this.expanded.set(new Set([latest]));
        this.expandedInitialised = true;
      }
    } catch (e) {
      if (id !== this.id()) return;
      // With the page on screen a failed refresh is only worth a message.
      if (this.series()) this.toasts.error(errorMessage(e));
      else this.loadError.set(e);
    }
  }

  private async loadRequests(id = this.id()) {
    if (this.auth.isStaff()) return;
    try {
      const list = await this.api.libraryRequests('Series', id);
      if (id === this.id()) this.openRequests.set(list ?? []);
    } catch {
      // Non-critical: the page still works without open-request badges.
    }
  }

  protected seasonHasMissing(season: SeasonInfo): boolean {
    const eps = this.episodes().filter(e => e.seasonNumber === season.seasonNumber);
    // Unaired episodes can't be downloaded yet, so they don't count (as the season's own counts don't).
    if (eps.length > 0) return eps.some(e => !e.episodeFile && e.hasAired);
    return season.episodeFileCount < season.episodeCount;
  }

  protected isEpisodeDownloadRequested(e: Episode): boolean {
    return this.pendingSeasonDownloads().has(e.seasonNumber)
      || this.pendingEpisodeDownloads().has(`${e.seasonNumber}:${e.episodeNumber}`);
  }

  async requestSeasonDownload(seasonNumber: number) {
    const s = this.series();
    const key = `season:${seasonNumber}`;
    if (!s || this.requestingKey() === key) return;
    this.requestingKey.set(key);
    try {
      const req = await this.api.requestDownload('Series', s.id, { seasonNumber });
      this.openRequests.update(list => [req, ...list.filter(r => r.id !== req.id)]);
      this.toasts.success(`Requested download for ${s.title} · ${this.seasonLabel(seasonNumber)}`);
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      if (this.requestingKey() === key) this.requestingKey.set(null);
    }
  }

  async requestEpisodeDownload(e: Episode) {
    const s = this.series();
    const key = `ep:${e.id}`;
    if (!s || e.episodeFile || this.requestingKey() === key) return;
    this.requestingKey.set(key);
    try {
      const req = await this.api.requestDownload('Series', s.id, { seasonNumber: e.seasonNumber, episodeNumber: e.episodeNumber });
      this.openRequests.update(list => [req, ...list.filter(r => r.id !== req.id)]);
      this.toasts.success(`Requested download for ${s.title} · ${this.code(e)}`);
    } catch (err) {
      this.toasts.error(errorMessage(err));
    } finally {
      if (this.requestingKey() === key) this.requestingKey.set(null);
    }
  }

  protected onQualityRequested(req: MediaRequest) {
    this.openRequests.update(list => [req, ...list.filter(r => r.id !== req.id)]);
    this.requestingQuality.set(false);
  }

  private async loadPlayStatus(id: number, key: string | null) {
    if (key === this.playStatusKey) return;
    this.playStatusKey = key;
    this.playStatus.set([]);
    if (key == null) return;
    try {
      const status = await this.api.seriesPlayStatus(id);
      if (key === this.playStatusKey) this.playStatus.set(status ?? []);
    } catch {
      // A convenience: an unreachable media server just shows nothing.
    }
  }

  /** Series id whose episodes are being fetched, so overlapping refreshes for the same series are skipped. */
  private loadingEpisodesFor: number | null = null;
  private async loadEpisodes() {
    const id = this.id();
    if (this.loadingEpisodesFor === id) return;
    this.loadingEpisodesFor = id;
    try {
      const episodes = await this.api.episodes(id);
      if (id === this.id()) this.episodes.set(episodes);
    } finally {
      if (this.loadingEpisodesFor === id) this.loadingEpisodesFor = null;
    }
  }

  private async loadUntracked(id = this.id()) {
    if (!this.auth.isStaff()) return;
    try {
      const files = await this.api.untrackedFiles(id);
      if (id === this.id()) this.untrackedFiles.set(files);
    } catch {
      // Only a convenience: an unreadable folder just shows nothing.
    }
  }

  private async loadHistory() {
    if (!this.auth.isStaff()) return;
    const id = this.id();
    const page = await this.api.history({ seriesId: id, pageSize: 50 });
    if (id === this.id()) this.history.set(page.items);
  }

  protected episodesFor(season: number) {
    return this.episodes().filter(e => e.seasonNumber === season).sort((a, b) => b.episodeNumber - a.episodeNumber);
  }

  protected readonly isPlayed = (s: PlayState) => s.played;
  protected serverNames(states: PlayState[]) { return states.map(s => s.server).join(', '); }
  protected maxProgress(states: PlayState[]) { return Math.round(Math.max(0, ...states.map(s => s.progress ?? 0)) * 100); }

  protected code(e: Episode) { return `S${String(e.seasonNumber).padStart(2, '0')}E${String(e.episodeNumber).padStart(2, '0')}`; }
  protected seasonLabel(n: number) { return n === 0 ? 'Specials' : `Season ${n}`; }
  protected seasonBadge(s: SeasonInfo) {
    if (!s.monitored) return 'bg-slate-500/15 text-slate-400';
    return s.episodeFileCount >= s.episodeCount ? 'bg-emerald-500/15 text-emerald-300' : 'bg-rose-500/15 text-rose-300';
  }

  toggleExpanded(n: number) {
    this.expanded.update(set => {
      const next = new Set(set);
      if (next.has(n)) next.delete(n); else next.add(n);
      return next;
    });
  }

  async toggleSeries() {
    const s = this.series()!;
    await this.api.updateSeries(s.id, !s.monitored, s.qualityProfileId, s.seasonFolder, s.languages ?? null);
    await this.load();
  }

  async toggleMonitorSeason(season: SeasonInfo) {
    await this.api.monitorSeason(this.id(), season.seasonNumber, !season.monitored);
    await this.load();
  }

  async toggleMonitorEpisode(e: Episode) {
    await this.api.monitorEpisode(e.id, !e.monitored);
    this.episodes.update(list => list.map(x => (x.id === e.id ? { ...x, monitored: !e.monitored } : x)));
  }

  async searchMissing() {
    await this.api.searchSeries(this.id());
    this.toasts.show('Searching for missing episodes…');
  }

  async searchSubtitles() {
    await this.api.searchSubtitles({ seriesId: this.id() });
    this.toasts.show('Searching subtitles for every episode file…');
  }

  async searchSeason(n: number) {
    await this.api.searchSeries(this.id(), n);
    this.toasts.show(`Searching ${this.seasonLabel(n)}…`);
  }

  async searchEpisode(e: Episode) {
    await this.api.searchSeries(this.id(), undefined, [e.id]);
    this.toasts.show(`Searching ${this.code(e)}…`);
  }

  /**
   * Queues an episode's file for re-encoding now, even if it is newer than the rule's minimum age. When no rule's
   * conditions match it, asks whether to force it.
   */
  async reencodeEpisode(e: Episode) {
    if (!e.episodeFile) return;
    this.reencodingEpisodeId.set(e.id);
    try {
      const scope = { episodeFileId: e.episodeFile.id };
      const result = await this.api.queueTranscode(scope);
      if (result.queued === 0 && result.canForce) this.forceReencode.set({ label: this.code(e), scope, reason: result.reason });
      else this.toasts.show(queuedMessage(result, this.code(e)));
    } catch (err) {
      this.toasts.error(errorMessage(err));
    } finally {
      this.reencodingEpisodeId.set(null);
    }
  }

  protected forcedReencode(result: TranscodeScanResult, label: string) {
    this.forceReencode.set(null);
    this.toasts.show(queuedMessage(result, label));
  }

  /** Swaps the details dialog for the interactive search or the subtitle manager, so only one dialog is open. */
  protected fromDetails(e: Episode, action: 'interactive' | 'subtitles' | 'delete', language: string | null = null) {
    this.detailEpisodeId.set(null);
    if (action === 'interactive') this.interactive({ label: this.code(e), episodeId: e.id });
    else if (action === 'delete') this.confirmDeleteEpisodeFile(e);
    else this.openSubtitles(e, language);
  }

  /** Walks through a season's downloaded episodes missing a wanted subtitle language, in episode order, confirming the best match for each. */
  protected reviewSeasonSubtitles(seasonNumber: number) {
    const missing = this.missingSubtitles();
    const items = new Map<number, BestMatchItem>(); // a multi-episode file is reviewed once, under its first episode
    for (const e of [...this.episodes()].sort((a, b) => a.episodeNumber - b.episodeNumber)) {
      const fileId = e.episodeFile?.id;
      if (e.seasonNumber !== seasonNumber || fileId == null || !missing.has(fileId) || items.has(fileId)) continue;
      items.set(fileId, { episodeFileId: fileId, label: this.code(e) + (e.title ? ' · ' + e.title : '') });
    }
    if (items.size > 0) this.bestMatch.set([...items.values()]);
  }

  /** Opens an episode's subtitle dialog, searching `language` first (or every missing language). */
  protected openSubtitles(e: Episode, language: string | null) {
    this.subtitleLanguage.set(language);
    this.subtitleEpisode.set(e);
  }

  protected confirmDeleteEpisodeFile(e: Episode) {
    if (!e.episodeFile) return;
    this.fileDeletion.set({
      title: `Delete ${this.code(e)} file`, unmonitorLabel: 'Unmonitor the episode', fileIds: [e.episodeFile.id], paths: [e.episodeFile.relativePath],
    });
  }

  /** Asks to delete every file of a season (a multi-episode file once). */
  protected confirmDeleteSeasonFiles(seasonNumber: number) {
    const files = new Map<number, string>();
    for (const e of this.episodes()) {
      if (e.seasonNumber === seasonNumber && e.episodeFile) files.set(e.episodeFile.id, e.episodeFile.relativePath);
    }
    if (files.size === 0) return;
    this.fileDeletion.set({
      title: `Delete ${this.seasonLabel(seasonNumber)} files`, unmonitorLabel: 'Unmonitor these episodes',
      fileIds: [...files.keys()], paths: [...files.values()].sort(),
    });
  }

  protected readonly deleteEpisodeFiles = async (unmonitor: boolean) => {
    const result = await this.api.deleteEpisodeFiles(this.fileDeletion()!.fileIds, unmonitor);
    if (result.errors.length > 0) this.toasts.error(`${result.errors.length} file(s) could not be deleted: ${result.errors[0]}`);
    else this.toasts.success(result.affected === 1 ? 'File deleted' : `${result.affected} files deleted`);
  };

  protected async filesDeleted() {
    this.fileDeletion.set(null);
    await this.load();
  }

  protected untrackedPaths(files: UntrackedFile[]) { return files.map(f => f.relativePath).join(', '); }
  protected untrackedPathList() { return this.untrackedFiles().map(f => f.relativePath); }

  protected readonly deleteUntrackedFiles = async () => {
    const paths = this.untrackedDeletion()!;
    if (paths.length === 1) {
      await this.api.deleteUntrackedFile(this.id(), paths[0]); // errors surface through the dialog
      this.toasts.success('File deleted');
      return;
    }
    const result = await this.api.deleteUntrackedFiles(this.id(), paths);
    if (result.errors.length > 0) this.toasts.error(`${result.errors.length} file(s) could not be deleted: ${result.errors[0]}`);
    else this.toasts.success(result.affected === 1 ? 'File deleted' : `${result.affected} files deleted`);
  };

  protected async untrackedDeleted() {
    this.untrackedDeletion.set(null);
    await this.loadUntracked();
  }

  async refresh() {
    await this.api.refreshSeries(this.id());
    this.toasts.show('Refreshing metadata and scanning disk…');
  }

  protected readonly organizePreview = () => this.api.seriesOrganizePreview(this.id());
  protected readonly organize = (renameFolder: boolean) => this.api.organizeSeries(this.id(), renameFolder);

  async interactive(target: ReleaseTarget) {
    const id = this.id();
    this.releaseTarget.set(target);
    try {
      await this.releaseSearch.run((onEvent, signal) => this.api.seriesReleasesStream(id, target.season, target.episodeId, onEvent, signal));
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  /** Closing the dialog stops the search. */
  protected closeReleases() {
    this.releaseSearch.cancel();
    this.releaseTarget.set(null);
  }

  async grab(r: EpisodeRelease) {
    this.grabbing.set(r.release.guid);
    try {
      await this.api.grabSeriesRelease(this.id(), r.release);
      this.toasts.success(`Grabbed ${r.episodes}`);
      this.closeReleases();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.grabbing.set(null);
    }
  }

  /** Daily shows name their files by air date, so switching to or from it renames them. */
  private isDaily(numbering: EpisodeNumbering, libraryId: number): boolean {
    return (numbering === 'Library' ? this.libraryList.byId(libraryId)?.defaultNumbering : numbering) === 'Daily';
  }

  async saveEdit() {
    const before = this.series();
    const wasDaily = !!before && this.isDaily(before.numbering ?? 'Library', before.libraryId);
    const renumbered = !!before && (this.editContinuous !== (before.continuousNumbering ?? false)
      || this.isDaily(this.editNumbering, this.editLibraryId) !== wasDaily);
    try {
      await this.api.updateSeries(this.id(), this.editMonitored, this.editProfileId, this.editSeasonFolder, this.editLanguages, this.editTitle.trim(),
        this.editLibraryId || undefined, this.editNumbering, this.editContinuous);
      await this.alternateTitles()?.save();
      this.editing.set(false);
      await this.load();
      // The files still have their old names: offer to rename them.
      if (renumbered && this.episodes().some(e => e.episodeFile)) this.organizing.set(true);
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  async delete() {
    try {
      await this.api.deleteSeries(this.id(), this.deleteFiles);
      this.toasts.success('Series removed');
      const library = this.libraryList.byId(this.series()?.libraryId ?? 0);
      this.router.navigateByUrl(library ? libraryRoute(library) : '/series');
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }
}
