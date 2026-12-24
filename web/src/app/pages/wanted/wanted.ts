import { ScrollingModule } from '@angular/cdk/scrolling';
import { Component, DestroyRef, ElementRef, Injector, OnInit, computed, effect, inject, signal, untracked } from '@angular/core';
import { DatePipe } from '@angular/common';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../core/api';
import { episodeCode } from '../../core/calendar';
import { Dialogs } from '../../core/dialogs';
import { Events } from '../../core/events';
import { syncListUrl } from '../../core/list-url-state';
import { WantedCounts, WantedItem, WantedList, WantedPage as WantedItems, WantedQuery, WantedSortKey, WantedType } from '../../core/models';
import { PagedListCache, SEARCH_DEBOUNCE_MS, VirtualRowDataSource } from '../../core/paged-list';
import { PagedSelection } from '../../core/selection';
import { TableSort } from '../../core/table-sort';
import { Toasts } from '../../core/toast';
import { KrVirtualTable, observeContainerWidth } from '../../core/virtual-scroll';
import { SortHeader } from '../../shared/sort-header/sort-header';
import { Tabs } from '../../shared/tabs/tabs';

/** Rows are a fixed height so the table can be virtualized; on phones the details go on a second line. */
const ROW_HEIGHT = 44;
const MOBILE_ROW_HEIGHT = 60;
const SM_BREAKPOINT = 640;

/** The query and which list it is for. */
type ListQuery = WantedQuery & { list: WantedList };

/**
 * Everything the library still wants: movies and episodes without a file, and files below their quality profile's cutoff,
 * with a search for some or all of them. The list, type, search and sort live in the URL.
 */
@Component({
  selector: 'kr-wanted',
  imports: [Tabs, DatePipe, FormsModule, RouterLink, ScrollingModule, KrVirtualTable, SortHeader],
  templateUrl: './wanted.html',
  styleUrl: './wanted.scss',
})
export class WantedPage implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);
  private readonly events = inject(Events);
  private readonly destroyRef = inject(DestroyRef);

  protected readonly lists: { id: WantedList; label: string; title: string }[] = [
    { id: 'missing', label: 'Missing', title: 'Monitored, out, and not downloaded yet' },
    { id: 'cutoff', label: 'Below cutoff', title: 'Downloaded, but the quality profile would still upgrade the file' },
  ];
  protected readonly types: { id: WantedType; label: string }[] = [{ id: 'movies', label: 'Movies' }, { id: 'episodes', label: 'Episodes' }];
  protected readonly list = signal<WantedList>('missing');
  protected readonly type = signal<WantedType>('movies');
  /** The filter box, and the text the list shows once typing pauses. */
  protected readonly term = signal('');
  private readonly committedTerm = signal('');
  /** Without a chosen column the server sorts: movies by title, episodes by latest aired. */
  protected readonly sort = TableSort.server<WantedSortKey>({ title: {}, date: { desc: true }, quality: {} });
  protected readonly counts = signal<WantedCounts | null>(null);
  protected readonly code = episodeCode;

  private readonly query = computed<ListQuery>(() => {
    const { key, desc } = this.sort.state();
    return { list: this.list(), type: this.type(), q: this.committedTerm() || undefined, ...(key ? { sort: key, desc } : {}) };
  });
  private readonly cache = new PagedListCache<WantedItem, ListQuery, WantedItems>(
    untracked(() => this.query()),
    ({ list, ...q }, page, pageSize) => this.api.wanted(list, { ...q, page, pageSize }),
    e => this.toasts.error(errorMessage(e)),
  );
  protected readonly loading = this.cache.loading;
  protected readonly total = this.cache.total;
  protected readonly refreshing = computed(() => this.term().trim() !== this.committedTerm() || this.cache.pending());

  protected readonly selection = new PagedSelection(
    this.total,
    () => this.cache.loadedIds(),
    () => this.cache.allLoaded(),
    (a, b) => this.cache.idsBetween(a, b),
    () => {
      const { list, ...q } = this.cache.currentQuery();
      return this.api.wantedIds(list, q);
    },
    e => this.toasts.error(errorMessage(e)),
    (selected, total) => this.toasts.show(`Selected the first ${selected} of ${total}.`, 'info', 7000),
  );
  protected readonly searching = signal(false);

  private readonly viewportWidth = signal(typeof window !== 'undefined' ? window.innerWidth : 1024);
  protected readonly rowHeight = computed(() => (this.viewportWidth() < SM_BREAKPOINT ? MOBILE_ROW_HEIGHT : ROW_HEIGHT));
  /** One virtual row per item: its index in the list. */
  private readonly rows = computed(() => Array.from({ length: this.total() }, (_, i) => i));
  protected readonly dataSource: VirtualRowDataSource<number>;

  constructor() {
    const debounceMs = inject(SEARCH_DEBOUNCE_MS);
    const host = inject(ElementRef<HTMLElement>);
    this.dataSource = new VirtualRowDataSource(this.rows, (rows, start, end) => [rows[start], rows[end]],
      (start, end) => this.cache.ensureRange(start, end), inject(Injector));
    this.destroyRef.onDestroy(observeContainerWidth(host.nativeElement, (_, vw) => this.viewportWidth.set(vw)));
    this.destroyRef.onDestroy(() => this.dataSource.destroy());

    syncListUrl(['list', 'type', 'q', 'sort', 'desc'], params => {
      this.list.set(params.get('list') === 'cutoff' ? 'cutoff' : 'missing');
      this.type.set(params.get('type') === 'episodes' ? 'episodes' : 'movies');
      const q = params.get('q') ?? '';
      this.term.set(q);
      this.committedTerm.set(q.trim());
      this.sort.fromParams(params.get('sort'), params.get('desc'));
    }, () => ({
      list: this.list() === 'missing' ? null : this.list(), type: this.type() === 'movies' ? null : this.type(),
      q: this.committedTerm() || null, ...this.sort.toParams(),
    }));

    effect(onCleanup => {
      const term = this.term().trim();
      if (debounceMs <= 0 || !term) {
        this.committedTerm.set(term);
        return;
      }
      const timer = setTimeout(() => this.committedTerm.set(term), debounceMs);
      onCleanup(() => clearTimeout(timer));
    });

    // Movie and episode ids overlap, so a selection never outlives its list.
    effect(() => {
      this.list();
      this.type();
      untracked(() => this.selection.clear());
    });
    effect(() => {
      if (this.cache.setQuery(this.query()) && typeof window !== 'undefined' && window.scrollY > 0) window.scrollTo({ top: 0 });
    });
    let revision = this.cache.queryRevision();
    effect(() => {
      const next = this.cache.queryRevision();
      if (next === revision) return;
      revision = next;
      void untracked(() => this.selection.reconcile());
    });
  }

  ngOnInit() {
    // The URL may already ask for another list than the one the cache was made with.
    this.cache.setQuery(untracked(() => this.query()));
    this.destroyRef.onDestroy(this.cache.attach());
    void this.loadCounts();
    // A search ended: what it downloads is marked, and imported titles leave the list.
    this.events.commandUpdated.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(c => {
      if (c.status !== 'Completed') return;
      this.cache.invalidate();
      void this.loadCounts();
    });
  }

  private async loadCounts() {
    try { this.counts.set(await this.api.wantedCounts()); } catch { /* the tabs do without */ }
  }

  protected itemAt(index: number): WantedItem | undefined { return this.cache.at(index); }
  protected trackRow(_: number, index: number) { return index; }

  protected label(item: WantedItem): string {
    return item.seriesId ? `${item.title} ${episodeCode(item.seasonNumber, item.episodeNumber)}` : item.title;
  }

  protected noun(count: number): string {
    const one = this.type() === 'movies' ? 'movie' : 'episode';
    return count === 1 ? one : `${one}s`;
  }

  protected searchOne(item: WantedItem) {
    return this.run([item.id], `Searching for ${this.label(item)}…`);
  }

  protected async searchSelected() {
    const ids = this.selection.selected();
    if (await this.run(ids, `Searching for ${ids.length} ${this.noun(ids.length)}…`)) this.selection.clear();
  }

  /** Searches for everything on the list. It asks first: a long list is many indexer queries. */
  protected async searchAll() {
    const total = this.total();
    const what = `${total} ${this.noun(total)}`;
    if (!(await this.dialogs.confirm(
      `Search your indexers for ${what} and download the best releases? This can take a while, and count towards your indexers' limits.`,
      { okLabel: 'Search & download' }))) return;
    await this.run(null, `Searching for ${what}…`);
  }

  private async run(ids: number[] | null, message: string): Promise<boolean> {
    this.searching.set(true);
    try {
      await this.api.searchWanted(this.list(), this.type(), ids, ids ? undefined : this.committedTerm() || undefined);
      this.toasts.show(message);
      return true;
    } catch (e) {
      this.toasts.error(errorMessage(e));
      return false;
    } finally {
      this.searching.set(false);
    }
  }
}
