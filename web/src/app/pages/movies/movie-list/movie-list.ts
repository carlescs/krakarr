import { ScrollingModule } from '@angular/cdk/scrolling';
import { Component, DestroyRef, ElementRef, Injector, OnInit, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../../core/api';
import { Auth } from '../../../core/auth';
import { Events } from '../../../core/events';
import { Library, MovieQuery } from '../../../core/library';
import { MOVIE_STATES, movieState } from '../../../core/movie-state';
import { syncListUrl } from '../../../core/list-url-state';
import { MIN_RATINGS, MovieFilter, MovieGrouping, MovieListItem, MovieSortKey } from '../../../core/models';
import type { Library as LibraryInfo } from '../../../core/models';
import { SEARCH_DEBOUNCE_MS, VirtualRowDataSource } from '../../../core/paged-list';
import { revealOn } from '../../../core/reveal';
import { PagedSelection, ViewMode, storeView, storedView } from '../../../core/selection';
import { Subscriptions } from '../../../core/subscriptions';
import { TableSort } from '../../../core/table-sort';
import { Toasts } from '../../../core/toast';
import { gridMetrics, gridSlots, observeContainerWidth, KrVirtualTable } from '../../../core/virtual-scroll';
import { BulkActions } from '../../../shared/bulk-actions/bulk-actions';
import { MoreMenu } from '../../../shared/more-menu/more-menu';
import { OrganizeTitlesDialog } from '../../../shared/organize-titles/organize-titles';
import { PosterGridSkeleton } from '../../../shared/poster-grid/poster-grid';
import { Poster } from '../../../shared/poster/poster';
import { Progress } from '../../../shared/progress/progress';
import { SortHeader } from '../../../shared/sort-header/sort-header';
import { ViewToggle } from '../../../shared/view-toggle/view-toggle';
import { CollectionGrid } from '../collection-grid/collection-grid';
import { SettingsLink } from '../../../shared/settings-link/settings-link';
import { ListFilters } from '../../../shared/list-filters/list-filters';
import { SetupChecklist } from '../../../shared/setup-checklist/setup-checklist';

const STATUS_RANK = { missing: 0, unreleased: 1, unmonitored: 2, downloading: 3, downloaded: 4 } as const;

const GROUPING_KEY = 'krakarr.movies.groupBy';
const VIEW_KEY = 'krakarr.movies.view';
const FILTERS: readonly MovieFilter[] = ['all', 'following', 'missing', 'unreleased', 'downloading', 'downloaded', 'unmonitored'];
const TABLE_ROW_HEIGHT = 44;

function storedGrouping(): MovieGrouping {
  try { return localStorage.getItem(GROUPING_KEY) === 'collection' ? 'collection' : 'none'; } catch { return 'none'; }
}

interface MovieGridCardsRow {
  key: string;
  start: number;
  count: number;
}

interface MovieTableRow {
  key: string;
  index: number;
}

@Component({
  selector: 'kr-movie-list',
  host: { class: 'block' },
  imports: [
    SetupChecklist,
    ListFilters,
    SettingsLink,
    ScrollingModule,
    KrVirtualTable,
    RouterLink,
    FormsModule,
    Poster,
    Progress,
    PosterGridSkeleton,
    MoreMenu,
    OrganizeTitlesDialog,
    BulkActions,
    ViewToggle,
    SortHeader,
    CollectionGrid,
  ],
  templateUrl: './movie-list.html',
  styleUrl: './movie-list.scss',
})
export class MovieListPage implements OnInit {
  protected readonly auth = inject(Auth);
  protected readonly states = MOVIE_STATES;
  protected readonly movieState = movieState;
  private readonly api = inject(Api);
  private readonly destroyRef = inject(DestroyRef);
  private readonly events = inject(Events);
  private readonly cache = inject(Library).movies;
  /** The library whose movies are listed (null = every movie). */
  readonly library = input<LibraryInfo | null>(null);
  protected readonly heading = computed(() => this.library()?.name ?? 'Movies');
  private readonly subscriptions = inject(Subscriptions);
  private readonly toasts = inject(Toasts);

  protected readonly loading = this.cache.loading;
  protected readonly total = this.cache.total;
  protected readonly libraryTotal = this.cache.libraryTotal;
  /** "90", or "22 of 90" while a search or filter hides some. */
  protected readonly countLabel = computed(() => {
    const [shown, all] = [this.total(), this.libraryTotal()];
    return this.grouping() === 'none' && shown !== all ? `${shown} of ${all}` : String(all);
  });
  protected readonly query = signal('');
  private readonly committedQuery = signal('');
  protected readonly filter = signal<MovieFilter>('all');
  /** Minimum IMDb rating (from the ratings provider); null = any. */
  protected readonly minRating = signal<number | null>(null);
  protected readonly minRatings = MIN_RATINGS;
  protected readonly activeFilters = computed(() => Number(this.filter() !== 'all') + Number(this.minRating() !== null));
  protected readonly grouping = signal<MovieGrouping>(storedGrouping());
  protected readonly view = signal<ViewMode>(storedView(VIEW_KEY));
  /** Grid selection mode: cards toggle selection instead of opening the movie. The table always has checkboxes. */
  protected readonly selecting = signal(false);
  protected readonly organizing = signal(false);
  /** Every movie of the library, whatever the search and filter show. */
  protected readonly allMovieIds = () => this.api.movieIds({ library: this.library()?.id });
  protected readonly following = this.subscriptions.movieIds;
  protected readonly tableRowHeight = TABLE_ROW_HEIGHT;
  protected readonly slots = gridSlots;
  /** Briefly true when new results arrive, so the cards play their entrance (`kr-reveal`). */
  protected readonly revealing = revealOn(this.cache.queryRevision);
  /** A new search or filter is being typed or loaded: the current results dim until it arrives. */
  protected readonly refreshing = computed(() => this.query().trim() !== this.committedQuery().trim() || this.cache.pending());

  /** Sort state shared with `SortHeader`; actual sorting happens on the server. */
  protected readonly sort = new TableSort<MovieListItem, MovieSortKey>(
    signal<MovieListItem[]>([]),
    {
      title: 'source',
      year: m => m.year || null,
      status: m => this.statusRank(m),
      imdb: m => m.imdbRating ?? null,
      tomatoes: m => m.rottenTomatoes ?? null,
    },
    { key: 'title' },
  );

  private readonly listQuery = computed<MovieQuery>(() => {
    const s = this.sort.state();
    const q = this.committedQuery().trim();
    return {
      q: q || undefined, filter: this.filter(), sort: s.key ?? 'title', desc: s.desc ? true : undefined, groupBy: 'none',
      minRating: this.minRating() ?? undefined, library: this.library()?.id,
    };
  });

  /** Search as sent to the server (debounced), shared with the collection cards. */
  protected readonly searchTerm = computed(() => this.committedQuery().trim());

  private readonly containerWidth = signal(0);
  private readonly viewportWidth = signal(typeof window !== 'undefined' ? window.innerWidth : 1024);
  protected readonly metrics = computed(() => gridMetrics(this.containerWidth(), this.viewportWidth(), 'movie'));
  protected readonly gridTemplate = computed(() => `repeat(${this.metrics().cols}, minmax(0, 1fr))`);

  private readonly flatGridRows = computed<MovieGridCardsRow[]>(() => {
    const total = this.total();
    const cols = this.metrics().cols;
    const count = Math.ceil(total / cols);
    const rows: MovieGridCardsRow[] = new Array(count);
    for (let r = 0; r < count; r++) {
      const start = r * cols;
      rows[r] = { key: `r-${r}`, start, count: Math.min(cols, total - start) };
    }
    return rows;
  });

  private readonly tableRows = computed<MovieTableRow[]>(() => {
    const total = this.total();
    const rows: MovieTableRow[] = new Array(total);
    for (let i = 0; i < total; i++) rows[i] = { key: `m-${i}`, index: i };
    return rows;
  });

  protected readonly flatGridDataSource: VirtualRowDataSource<MovieGridCardsRow>;
  protected readonly tableDataSource: VirtualRowDataSource<MovieTableRow>;

  protected readonly selection = new PagedSelection(
    this.total,
    () => this.cache.loadedIds(),
    () => this.cache.allLoaded(),
    (a, b) => this.cache.idsBetween(a, b),
    () => this.api.movieIds(this.cache.currentQuery()),
    e => this.toasts.error(errorMessage(e)),
    (selected, total) => this.toasts.show(`Selected the first ${selected} of ${total} movies (bulk actions are limited to ${selected}).`, 'info', 7000),
  );

  /** The bulk toolbar shows while something is selected in the table, and throughout grid selection mode. */
  protected readonly showBulk = computed(() =>
    this.grouping() === 'none' && (this.view() === 'table' ? this.selection.count() > 0 : this.selecting()));

  /** Live download progress per movie, while connected; otherwise the list's own snapshot is used. */
  private readonly liveProgress = computed(() => {
    if (!this.events.connected()) return null;
    const byMovie = new Map<number, number>();
    for (const d of this.events.downloads()) {
      if (d.movieId && !d.imported) byMovie.set(d.movieId, Math.max(byMovie.get(d.movieId) ?? 0, d.progress));
    }
    return byMovie;
  });

  private readonly liveDownloadingKey = computed(() => {
    const live = this.liveProgress();
    if (!live) return null;
    return [...live.keys()].sort((a, b) => a - b).join(',');
  });

  constructor() {
    const injector = inject(Injector);
    const destroyRef = this.destroyRef;
    const host = inject(ElementRef<HTMLElement>);
    const debounceMs = inject(SEARCH_DEBOUNCE_MS);

    this.flatGridDataSource = new VirtualRowDataSource(
      this.flatGridRows,
      (rows, start, end) => [rows[start].start, rows[end].start + rows[end].count - 1],
      (s, e) => this.cache.ensureRange(s, e),
      injector,
    );
    this.tableDataSource = new VirtualRowDataSource(
      this.tableRows,
      (rows, start, end) => [rows[start].index, rows[end].index],
      (s, e) => this.cache.ensureRange(s, e),
      injector,
    );

    void this.subscriptions.refresh();
    destroyRef.onDestroy(
      observeContainerWidth(host.nativeElement, (cw, vw) => {
        this.containerWidth.set(cw);
        this.viewportWidth.set(vw);
      }),
    );
    destroyRef.onDestroy(() => {
      this.flatGridDataSource.destroy();
      this.tableDataSource.destroy();
    });

    syncListUrl(['q', 'status', 'rating', 'sort', 'desc'], params => {
      const q = params.get('q') ?? '';
      this.query.set(q);
      this.committedQuery.set(q);
      this.filter.set(FILTERS.find(f => f === params.get('status')) ?? 'all');
      this.minRating.set(MIN_RATINGS.find(r => String(r) === params.get('rating')) ?? null);
      this.sort.fromParams(params.get('sort'), params.get('desc'));
    }, () => {
      const [filter, rating] = [this.filter(), this.minRating()];
      return {
        q: this.committedQuery().trim() || null, status: filter === 'all' ? null : filter,
        rating: rating === null ? null : String(rating), ...this.sort.toParams(),
      };
    });

    effect(onCleanup => {
      const q = this.query();
      if (debounceMs <= 0 || q.trim() === '') {
        this.committedQuery.set(q);
        return;
      }
      const timer = setTimeout(() => this.committedQuery.set(q), debounceMs);
      onCleanup(() => clearTimeout(timer));
    });

    effect(() => {
      const next = this.listQuery();
      const changed = this.cache.setQuery(next);
      if (changed && typeof window !== 'undefined' && window.scrollY > 0) {
        window.scrollTo({ top: 0 });
      }
    });

    // Narrow the selection when the query changes. Plain reloads of the same query keep it (and the Shift+click anchor).
    let lastRevision = this.cache.queryRevision();
    effect(() => {
      const rev = this.cache.queryRevision();
      if (rev !== lastRevision) {
        lastRevision = rev;
        void untracked(() => this.selection.reconcile());
      }
    });

    let lastDownloadingKey = this.liveDownloadingKey();
    effect(() => {
      const key = this.liveDownloadingKey();
      if (key !== lastDownloadingKey) {
        lastDownloadingKey = key;
        // What is downloading decides membership of the Downloading filter and the order of the status sort.
        untracked(() => {
          if (this.filter() === 'downloading') {
            void this.cache.reload().then(() => this.selection.reconcile());
          } else if (this.sort.state().key === 'status') {
            void this.cache.reload();
          }
        });
      }
    });
  }

  ngOnInit() {
    // Not in the constructor: without its library the query would differ from the cached one and drop the pages that
    // going back to the list needs to show at once.
    this.cache.setQuery(untracked(() => this.listQuery()));
    this.destroyRef.onDestroy(this.cache.attach());
  }

  protected movieAt(index: number): MovieListItem | undefined {
    return this.cache.at(index);
  }

  protected isRowSelected(row: MovieTableRow): boolean {
    const m = this.cache.at(row.index);
    return m != null && this.selection.has(m.id);
  }

  protected trackRow(_index: number, row: { key: string }): string {
    return row.key;
  }

  protected progressOf(m: MovieListItem): number | null {
    const live = this.liveProgress();
    return live ? (live.get(m.id) ?? null) : (m.downloadProgress ?? null);
  }

  /** Status order for sorting: missing, not released, unmonitored, downloading, downloaded (as the server sorts). */
  protected statusRank(m: MovieListItem): number {
    return STATUS_RANK[movieState(m, this.progressOf(m))];
  }

  protected statusLabel(m: MovieListItem): string {
    const progress = this.progressOf(m);
    const state = movieState(m, progress);
    return state === 'downloading' ? `Downloading ${Math.round(progress ?? 0)}%` : MOVIE_STATES[state].label;
  }

  protected setView(mode: ViewMode) {
    this.view.set(mode);
    storeView(VIEW_KEY, mode);
    // Keep a selection made in the table visible (and actionable) in the grid.
    this.selecting.set(mode === 'grid' && this.selection.count() > 0);
  }

  protected stopSelecting() {
    this.selecting.set(false);
    this.selection.clear();
  }

  /** Grid card click (or Enter/Space): toggles the movie in selection mode (Shift selects a range), otherwise follows the link. */
  protected cardClick(event: Event, m: MovieListItem) {
    if (!this.selecting()) return;
    event.preventDefault();
    void this.selection.toggle(m.id, (event as MouseEvent | KeyboardEvent).shiftKey);
  }

  /** Switches between movie cards and collection cards. Collections have no selection mode. */
  protected setGrouping(value: MovieGrouping) {
    this.grouping.set(value);
    if (value === 'collection') this.stopSelecting();
    try { localStorage.setItem(GROUPING_KEY, value); } catch { /* storage unavailable */ }
  }
}
