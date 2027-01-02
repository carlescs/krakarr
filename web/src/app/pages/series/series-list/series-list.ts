import { ScrollingModule } from '@angular/cdk/scrolling';
import { DatePipe } from '@angular/common';
import { Component, DestroyRef, ElementRef, Injector, OnInit, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../../core/api';
import { Auth } from '../../../core/auth';
import { Library, SeriesQuery } from '../../../core/library';
import { syncListUrl } from '../../../core/list-url-state';
import { MIN_RATINGS, SeriesFilter, SeriesListItem, SeriesSortKey } from '../../../core/models';
import type { Library as LibraryInfo } from '../../../core/models';
import { SEARCH_DEBOUNCE_MS, VirtualRowDataSource } from '../../../core/paged-list';
import { revealOn } from '../../../core/reveal';
import { PagedSelection, ViewMode, storeView, storedView } from '../../../core/selection';
import { Subscriptions } from '../../../core/subscriptions';
import { TableSort } from '../../../core/table-sort';
import { Dialogs } from '../../../core/dialogs';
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
import { SettingsLink } from '../../../shared/settings-link/settings-link';
import { ListFilters } from '../../../shared/list-filters/list-filters';
import { SetupChecklist } from '../../../shared/setup-checklist/setup-checklist';

const VIEW_KEY = 'krakarr.series.view';
const FILTERS: readonly SeriesFilter[] = ['all', 'following', 'missing', 'continuing', 'ended', 'unmonitored'];
const TABLE_ROW_HEIGHT = 44;

interface SeriesGridRow {
  key: number;
  start: number;
  count: number;
}

@Component({
  selector: 'kr-series-list',
  host: { class: 'block' },
  imports: [
    SetupChecklist,
    ListFilters,
    SettingsLink,
    ScrollingModule,
    KrVirtualTable,
    RouterLink,
    FormsModule,
    DatePipe,
    Poster,
    Progress,
    PosterGridSkeleton,
    MoreMenu,
    OrganizeTitlesDialog,
    BulkActions,
    ViewToggle,
    SortHeader,
  ],
  templateUrl: './series-list.html',
  styleUrl: './series-list.scss',
})
export class SeriesListPage implements OnInit {
  protected readonly auth = inject(Auth);
  private readonly api = inject(Api);
  private readonly destroyRef = inject(DestroyRef);
  private readonly cache = inject(Library).series;
  /** The library whose series are listed (null = every series). */
  readonly library = input<LibraryInfo | null>(null);
  protected readonly heading = computed(() => this.library()?.name ?? 'Series');
  private readonly subscriptions = inject(Subscriptions);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);

  protected readonly loading = this.cache.loading;
  protected readonly total = this.cache.total;
  protected readonly libraryTotal = this.cache.libraryTotal;
  /** "90", or "22 of 90" while a search or filter hides some. */
  protected readonly countLabel = computed(() => {
    const [shown, all] = [this.total(), this.libraryTotal()];
    return shown !== all ? `${shown} of ${all}` : String(all);
  });
  protected readonly query = signal('');
  private readonly committedQuery = signal('');
  protected readonly filter = signal<SeriesFilter>('all');
  /** Minimum IMDb rating (from the ratings provider); null = any. */
  protected readonly minRating = signal<number | null>(null);
  protected readonly minRatings = MIN_RATINGS;
  protected readonly activeFilters = computed(() => Number(this.filter() !== 'all') + Number(this.minRating() !== null));
  protected readonly view = signal<ViewMode>(storedView(VIEW_KEY));
  /** Grid selection mode: cards toggle selection instead of opening the series. The table always has checkboxes. */
  protected readonly selecting = signal(false);
  protected readonly organizing = signal(false);
  /** Every series of the library, whatever the search and filter show. */
  protected readonly allSeriesIds = () => this.api.seriesIds({ library: this.library()?.id });
  /** A menu action on finished series is running. */
  protected readonly busy = signal(false);
  protected readonly following = this.subscriptions.seriesIds;
  protected readonly tableRowHeight = TABLE_ROW_HEIGHT;
  protected readonly slots = gridSlots;
  /** Briefly true when new results arrive, so the cards play their entrance (`kr-reveal`). */
  protected readonly revealing = revealOn(this.cache.queryRevision);
  /** A new search or filter is being typed or loaded: the current results dim until it arrives. */
  protected readonly refreshing = computed(() => this.query().trim() !== this.committedQuery().trim() || this.cache.pending());

  /** Sort state shared with `SortHeader`; actual sorting happens on the server. */
  protected readonly sort = new TableSort<SeriesListItem, SeriesSortKey>(
    signal<SeriesListItem[]>([]),
    {
      title: 'source',
      year: s => s.year || null,
      network: s => s.network ?? null,
      status: s => s.status === 'Ended',
      episodes: s => this.percent(s),
      nextAiring: s => (s.nextAiring ? Date.parse(s.nextAiring) : null),
      imdb: s => s.imdbRating ?? null,
      tomatoes: s => s.rottenTomatoes ?? null,
    },
    { key: 'title' },
  );

  private readonly listQuery = computed<SeriesQuery>(() => {
    const s = this.sort.state();
    const q = this.committedQuery().trim();
    return {
      q: q || undefined,
      filter: this.filter(),
      sort: s.key ?? 'title',
      desc: s.desc || undefined,
      minRating: this.minRating() ?? undefined,
      library: this.library()?.id,
    };
  });

  private readonly containerWidth = signal(0);
  private readonly viewportWidth = signal(typeof window !== 'undefined' ? window.innerWidth : 1024);
  protected readonly metrics = computed(() => gridMetrics(this.containerWidth(), this.viewportWidth(), 'series'));
  protected readonly gridTemplate = computed(() => `repeat(${this.metrics().cols}, minmax(0, 1fr))`);

  private readonly gridRows = computed<SeriesGridRow[]>(() => {
    const total = this.total();
    const cols = this.metrics().cols;
    const count = Math.ceil(total / cols);
    const rows: SeriesGridRow[] = new Array(count);
    for (let r = 0; r < count; r++) {
      const start = r * cols;
      rows[r] = { key: r, start, count: Math.min(cols, total - start) };
    }
    return rows;
  });

  private readonly tableRows = computed<number[]>(() => {
    const total = this.total();
    const rows: number[] = new Array(total);
    for (let i = 0; i < total; i++) rows[i] = i;
    return rows;
  });

  protected readonly gridDataSource: VirtualRowDataSource<SeriesGridRow>;
  protected readonly tableDataSource: VirtualRowDataSource<number>;

  protected readonly selection = new PagedSelection(
    this.total,
    () => this.cache.loadedIds(),
    () => this.cache.allLoaded(),
    (a, b) => this.cache.idsBetween(a, b),
    () => this.api.seriesIds(this.cache.currentQuery()),
    e => this.toasts.error(errorMessage(e)),
    (selected, total) => this.toasts.show(`Selected the first ${selected} of ${total} series (bulk actions are limited to ${selected}).`, 'info', 7000),
  );

  /** The bulk toolbar shows while something is selected in the table, and throughout grid selection mode. */
  protected readonly showBulk = computed(() => (this.view() === 'table' ? this.selection.count() > 0 : this.selecting()));

  constructor() {
    const injector = inject(Injector);
    const destroyRef = this.destroyRef;
    const host = inject(ElementRef<HTMLElement>);
    const debounceMs = inject(SEARCH_DEBOUNCE_MS);

    this.gridDataSource = new VirtualRowDataSource(
      this.gridRows,
      (rows, start, end) => [rows[start].start, rows[end].start + rows[end].count - 1],
      (s, e) => this.cache.ensureRange(s, e),
      injector,
    );
    this.tableDataSource = new VirtualRowDataSource(
      this.tableRows,
      (_rows, start, end) => [start, end],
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
      this.gridDataSource.destroy();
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
  }

  /** Stops following every finished series (ended, everything aired downloaded). Other users keep following them. */
  protected async unfollowFinished() {
    if (!(await this.dialogs.confirm('Unfollow every finished series? A series is finished once it has ended and every monitored episode that has aired is downloaded. Other users keep following them.', { okLabel: 'Unfollow' }))) return;
    return this.runFinished(async () => {
      const n = await this.subscriptions.unfollowFinishedSeries();
      this.toasts.success(n ? `Unfollowed ${n} finished series` : 'You follow no finished series');
    });
  }

  /** Admins: stops monitoring every finished series. */
  protected async unmonitorFinished() {
    if (!(await this.dialogs.confirm('Stop monitoring every finished series? A series is finished once it has ended and every monitored episode that has aired is downloaded.', { okLabel: 'Stop monitoring' }))) return;
    return this.runFinished(async () => {
      const { affected } = await this.api.unmonitorFinishedSeries();
      this.toasts.success(affected ? `Stopped monitoring ${affected} finished series` : 'No monitored series is finished');
      if (affected) await this.cache.reload();
    });
  }

  private async runFinished(action: () => Promise<void>) {
    this.busy.set(true);
    try {
      await action();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }

  ngOnInit() {
    // Not in the constructor: without its library the query would differ from the cached one and drop the pages that
    // going back to the list needs to show at once.
    this.cache.setQuery(untracked(() => this.listQuery()));
    this.destroyRef.onDestroy(this.cache.attach());
  }

  protected seriesAt(index: number): SeriesListItem | undefined {
    return this.cache.at(index);
  }

  protected isRowSelected(index: number): boolean {
    const s = this.cache.at(index);
    return s != null && this.selection.has(s.id);
  }

  protected trackGridRow(_index: number, row: SeriesGridRow): number {
    return row.key;
  }

  protected trackIndex(_index: number, item: number): number {
    return item;
  }

  protected percent(s: SeriesListItem) {
    return s.episodeCount === 0 ? 0 : (s.episodeFileCount / s.episodeCount) * 100;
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

  /** Grid card click (or Enter/Space): toggles the series in selection mode (Shift selects a range), otherwise follows the link. */
  protected cardClick(event: Event, s: SeriesListItem) {
    if (!this.selecting()) return;
    event.preventDefault();
    void this.selection.toggle(s.id, (event as MouseEvent | KeyboardEvent).shiftKey);
  }

  protected progressColor(s: SeriesListItem) {
    if (!s.monitored) return 'bg-slate-500';
    return s.episodeFileCount >= s.episodeCount ? 'bg-emerald-500' : 'bg-rose-500';
  }
}
