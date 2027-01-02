import { Component, DestroyRef, OnInit, computed, effect, inject, input, numberAttribute, signal, untracked, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../../core/api';
import { Libraries, libraryRoute } from '../../../core/libraries';
import { Auth } from '../../../core/auth';
import { Events } from '../../../core/events';
import { BytesPipe, scoreClass } from '../../../core/format';
import { AVAILABILITY_OPTIONS } from '../../../core/calendar';
import { HistoryItem, MediaRequest, MinimumAvailability, Movie, PlayState, QualityProfile, ReleaseDecision, SubtitleFile } from '../../../core/models';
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
import { SubtitleManager } from '../../../shared/subtitle-manager/subtitle-manager';
import { SubtitleList } from '../../../shared/subtitle-list/subtitle-list';
import { MediaInfoView } from '../../../shared/media-info/media-info';
import { LoadError } from '../../../shared/load-error/load-error';
import { MoreMenu } from '../../../shared/more-menu/more-menu';
import { SubscribeButton } from '../../../shared/subscribe-button/subscribe-button';
import { ExternalLinks } from '../../../shared/external-links/external-links';
import { OmdbFacts } from '../../../shared/omdb-facts/omdb-facts';
import { OmdbState } from '../../../core/omdb';
import { MovieReleases } from '../../../shared/movie-releases/movie-releases';
import { MediaDownloads } from '../../../shared/media-downloads/media-downloads';
import { OrganizeFilesDialog } from '../../../shared/organize-files/organize-files';
import { DeleteFilesDialog } from '../../../shared/delete-files/delete-files';
import { PlayStatus } from '../../../shared/play-status/play-status';
import { QualityRequestModal } from '../../../shared/quality-request-modal/quality-request-modal';
import { TranscodePanel } from '../../../shared/transcode-panel/transcode-panel';
import { PageTitle } from '../../../core/page-title';
import { Place } from '../../../core/place';
import { BackLink } from '../../../shared/back-link/back-link';

@Component({
  selector: 'kr-movie-detail',
  imports: [MediaServerButtons, BackLink, LoadError, RouterLink, DeleteFilesDialog, OrganizeFilesDialog, PlayStatus, MoreMenu, MediaDownloads, ExternalLinks, OmdbFacts, SubscribeButton, QualityRequestModal, LibraryCredits, RelatedTitles, TitleHistory, TitleReviews, LanguageOverride, AlternateTitles, MovieReleases, FormsModule, DatePipe, Poster, Overview, Modal, IndexerProgress, SubtitleManager, SubtitleList, MediaInfoView, SortHeader, BytesPipe, TranscodePanel],
  templateUrl: './movie-detail.html',
  styleUrl: './movie-detail.scss',
})
export class MovieDetailPage implements OnInit {
  readonly id = input.required({ transform: numberAttribute });

  protected readonly auth = inject(Auth);
  protected readonly icons = {
    search: 'm21 21-5.197-5.197m0 0A7.5 7.5 0 1 0 5.196 5.196a7.5 7.5 0 0 0 10.607 10.607Z',
    download: 'M3 16.5v2.25A2.25 2.25 0 0 0 5.25 21h13.5A2.25 2.25 0 0 0 21 18.75V16.5M16.5 12 12 16.5m0 0L7.5 12m4.5 4.5V3',
  };
  private readonly api = inject(Api);
  /** Movie libraries, for moving the movie to another one in the edit dialog. */
  protected readonly libraries = computed(() => this.libraryList.movies());
  private readonly libraryList = inject(Libraries);
  private readonly pageTitle = inject(PageTitle);
  private readonly place = inject(Place);
  protected readonly libraryRoute = libraryRoute;
  protected readonly library = computed(() => this.libraryList.byId(this.movie()?.libraryId ?? 0));
  protected editLibraryId = 0;
  private readonly toasts = inject(Toasts);
  private readonly events = inject(Events);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);

  protected readonly movie = signal<Movie | null>(null);
  /** Why the page couldn't load; null while loading or loaded. */
  protected readonly loadError = signal<unknown>(null);
  /** Stored OMDb data, or what the external links fetched when the movie has none yet. */
  protected readonly omdb = new OmdbState(() => this.movie());
  protected readonly history = signal<HistoryItem[]>([]);
  protected readonly profiles = signal<QualityProfile[]>([]);
  protected readonly openRequests = signal<MediaRequest[]>([]);
  protected readonly pendingDownload = computed(() => this.openRequests().find(r => r.kind === 'Download') ?? null);
  protected readonly pendingQuality = computed(() => this.openRequests().find(r => r.kind === 'Quality') ?? null);
  protected readonly requestingDownload = signal(false);
  protected readonly requestingQuality = signal(false);
  protected readonly releaseSearch = new ReleaseSearch<ReleaseDecision>();
  /** Best first, re-ranked as indexers answer. */
  protected readonly releases = this.releaseSearch.results;
  protected readonly scoreClass = scoreClass;
  protected readonly releaseSort = new TableSort(this.releaseSearch.filtered, {
    release: r => r.release.title,
    indexer: r => r.release.indexerName,
    size: { value: r => r.release.size, desc: true },
    peers: { value: r => r.release.seeders, desc: true },
    quality: { value: r => r.qualityWeight, desc: true },
    language: r => this.languages.describe(r.languages),
    score: r => r.customFormatScore ?? 0,
  });
  protected readonly releasesOpen = signal(false);
  /** Whether the TMDB crew section lists anyone (null while loading); OMDb's director and writer show only when it doesn't. */
  protected readonly hasCrew = signal<boolean | null>(null);
  protected readonly searching = this.releaseSearch.running;
  protected readonly grabbing = signal<string | null>(null);
  protected readonly editing = signal(false);
  protected readonly organizing = signal(false);
  private readonly alternateTitles = viewChild(AlternateTitles);
  protected readonly confirmDelete = signal(false);
  protected readonly confirmDeleteFile = signal(false);
  protected readonly subtitles = signal<SubtitleFile[]>([]);
  protected readonly subtitlesOpen = signal(false);
  /** Language the subtitle dialog searches first (a missing one that was clicked); null = every missing language. */
  protected readonly subtitleLanguage = signal<string | null>(null);
  /** The movie's page in the media servers, once it's downloaded and they have scanned it. */
  private readonly serverLinks = new MediaServerLinks();
  protected readonly links = this.serverLinks.found;
  /** Watched state on each media server set up to report it (empty until downloaded, or when none is). */
  protected readonly playStatus = signal<PlayState[]>([]);
  /** The file the play status was read for, so reloads of the same movie don't ask again. */
  private playStatusKey: string | null = null;
  protected editMonitored = true;
  protected editProfileId = 0;
  protected editAvailability: MinimumAvailability = 'Released';
  protected editLanguages: string[] | null = null;
  protected readonly languages = inject(Languages);
  protected readonly availabilityOptions = AVAILABILITY_OPTIONS;
  protected deleteFiles = false;

  protected readonly downloads = computed(() => this.events.downloads().filter(d => d.movieId === this.id()));
  protected readonly profileName = computed(() => this.profiles().find(p => p.id === this.movie()?.qualityProfileId)?.name ?? '');
  /** Why a monitored movie without a file isn't missing yet: it hasn't reached its minimum availability. */
  protected readonly notReleasedHint = computed(() => {
    const m = this.movie();
    const when = AVAILABILITY_OPTIONS.find(o => o.value === m?.minimumAvailability)?.label.toLowerCase() ?? 'released';
    return `Not out yet: searches start once it is ${when}`;
  });

  constructor() {
    this.destroyRef.onDestroy(() => this.serverLinks.reset());
    // The router reuses this component when navigating between movies (/movies/1 → /movies/2),
    // so (re)load whenever the id changes rather than only once in ngOnInit.
    effect(() => {
      const id = this.id();
      untracked(() => {
        this.reset();
        this.load(id);
      });
    });
  }

  ngOnInit() {
    this.libraryList.load().catch(() => { /* Retried by the next load: a failed fetch is not cached. */ });
    this.languages.load().catch(() => { /* Optional catalogue: until it loads, codes show instead of names; the next load retries. */ });
    this.api.qualityProfiles().then(p => this.profiles.set(p));
    this.events.movieUpdated.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(e => { if (e.id === this.id()) this.load(); });
    this.events.historyAdded.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(h => { if (h.movieId === this.id()) this.loadHistory(); });
    this.events.subtitlesUpdated.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(e => { if (e.movieId === this.id()) this.loadSubtitles(); });
    this.events.requestsUpdated.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(() => { void this.loadRequests(); });
  }

  protected availabilityLabel(value: MinimumAvailability) { return AVAILABILITY_OPTIONS.find(o => o.value === value)?.label ?? value; }

  async loadSubtitles() {
    const id = this.id();
    const files = await this.api.subtitleFiles({ movieId: id });
    if (id === this.id()) this.subtitles.set(files);
  }

  /** Clears everything tied to the previous movie so nothing leaks across navigations. */
  private reset() {
    this.movie.set(null);
    this.loadError.set(null);
    this.history.set([]);
    this.subtitles.set([]);
    this.openRequests.set([]);
    this.requestingDownload.set(false);
    this.requestingQuality.set(false);
    this.releaseSearch.reset();
    this.releasesOpen.set(false);
    this.grabbing.set(null);
    this.editing.set(false);
    this.organizing.set(false);
    this.confirmDelete.set(false);
    this.confirmDeleteFile.set(false);
    this.subtitlesOpen.set(false);
    this.serverLinks.reset();
    this.playStatus.set([]);
    this.playStatusKey = null;
    this.deleteFiles = false;
  }

  protected retryLoad() {
    this.loadError.set(null);
    void this.load();
  }

  private async load(id = this.id()) {
    try {
      const m = await this.api.movie(id);
      if (id !== this.id()) return; // navigated to another movie meanwhile
      this.movie.set(m);
      this.pageTitle.set(m.title);
      this.place.setLibrary(`/movies/${id}`, m.libraryId);
      this.editMonitored = m.monitored;
      this.editProfileId = m.qualityProfileId;
      this.editLibraryId = m.libraryId;
      this.editAvailability = m.minimumAvailability;
      this.editLanguages = m.languages ? [...m.languages] : null;
      this.serverLinks.watch(m.movieFile ? `${id}:${m.movieFile.id}` : null, () => this.api.movieLinks(id));
      void this.loadPlayStatus(id, m.movieFile ? `${id}:${m.movieFile.id}` : null);
      await Promise.all([this.loadHistory(), this.loadSubtitles(), this.loadRequests(id)]);
    } catch (e) {
      if (id !== this.id()) return;
      // With the page on screen a failed refresh is only worth a message.
      if (this.movie()) this.toasts.error(errorMessage(e));
      else this.loadError.set(e);
    }
  }

  private async loadRequests(id = this.id()) {
    if (this.auth.isStaff()) return;
    try {
      const list = await this.api.libraryRequests('Movie', id);
      if (id === this.id()) this.openRequests.set(list ?? []);
    } catch {
      // Non-critical: the page still works without open-request badges.
    }
  }

  async requestDownload() {
    const m = this.movie();
    if (!m || m.hasFile || this.requestingDownload()) return;
    this.requestingDownload.set(true);
    try {
      const req = await this.api.requestDownload('Movie', m.id);
      this.openRequests.update(list => [req, ...list.filter(r => r.id !== req.id)]);
      this.toasts.success(`Requested download for ${m.title}`);
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.requestingDownload.set(false);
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
      const states = await this.api.moviePlayStatus(id);
      if (key === this.playStatusKey) this.playStatus.set(states ?? []);
    } catch {
      // A convenience: an unreachable media server just shows nothing.
    }
  }

  private async loadHistory() {
    if (!this.auth.isStaff()) return;
    const id = this.id();
    const page = await this.api.history({ movieId: id, pageSize: 50 });
    if (id === this.id()) this.history.set(page.items);
  }

  async autoSearch() {
    await this.api.searchMovie(this.id());
    this.toasts.show('Search started — results will appear in History');
  }

  protected openSubtitles(language: string | null) {
    this.subtitleLanguage.set(language);
    this.subtitlesOpen.set(true);
  }

  async searchSubtitles() {
    await this.api.searchSubtitles({ movieId: this.id() });
    this.toasts.show('Searching subtitles — new ones will appear under Subtitles');
  }

  async refresh() {
    await this.api.refreshMovie(this.id());
    this.toasts.show('Refreshing metadata and scanning disk…');
  }

  protected readonly organizePreview = () => this.api.movieOrganizePreview(this.id());
  protected readonly organize = (renameFolder: boolean) => this.api.organizeMovie(this.id(), renameFolder);

  async interactiveSearch() {
    const id = this.id();
    this.releasesOpen.set(true);
    try {
      await this.releaseSearch.run((onEvent, signal) => this.api.movieReleasesStream(id, onEvent, signal));
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  /** Closing the dialog stops the search. */
  protected closeReleases() {
    this.releaseSearch.cancel();
    this.releasesOpen.set(false);
  }

  async grab(r: ReleaseDecision) {
    this.grabbing.set(r.release.guid);
    try {
      await this.api.grabMovieRelease(this.id(), r.release);
      this.toasts.success('Release sent to the download client');
      this.closeReleases();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.grabbing.set(null);
    }
  }

  async toggleMonitored() {
    const m = this.movie()!;
    await this.api.updateMovie(m.id, !m.monitored, m.qualityProfileId, m.minimumAvailability, m.languages ?? null);
    this.movie.set({ ...m, monitored: !m.monitored });
    this.editMonitored = !m.monitored;
  }

  async saveEdit() {
    try {
      await this.api.updateMovie(this.id(), this.editMonitored, this.editProfileId, this.editAvailability, this.editLanguages, this.editLibraryId || undefined);
      await this.alternateTitles()?.save();
      this.editing.set(false);
      await this.load();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  protected readonly deleteFile = (unmonitor: boolean) => this.api.deleteMovieFile(this.movie()!.movieFile!.id, unmonitor);

  protected async fileDeleted() {
    this.confirmDeleteFile.set(false);
    this.toasts.success('File deleted');
    await this.load();
  }

  async delete() {
    try {
      await this.api.deleteMovie(this.id(), this.deleteFiles);
      this.toasts.success('Movie removed');
      const library = this.libraryList.byId(this.movie()?.libraryId ?? 0);
      this.router.navigateByUrl(library ? libraryRoute(library) : '/movies');
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }
}
