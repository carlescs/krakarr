import { CdkVirtualScrollViewport, ScrollingModule } from '@angular/cdk/scrolling';
import { Component, DestroyRef, ElementRef, computed, effect, inject, input, signal, untracked, viewChild } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../core/api';
import { MOVIE_LISTS, SERIES_LISTS, movieItems, seriesItems } from '../../core/discover';
import { DiscoverItem, MovieDiscoverList, SeriesDiscoverList } from '../../core/models';
import { gridMetrics, gridSlots, observeContainerWidth } from '../../core/virtual-scroll';
import { DiscoverAdd } from '../../shared/discover-add/discover-add';
import { MediaCard, discoverKey } from '../../shared/media-card/media-card';
import { PosterGridSkeleton } from '../../shared/poster-grid/poster-grid';

interface DiscoverGridRow {
  key: string;
  start: number;
  count: number;
}

/** Number of remaining rows below the rendered range that triggers loading the next page. */
const PREFETCH_ROWS = 2;

/** Full, infinitely-paged and virtualized grid of one discovery list ("See all"). */
@Component({
  selector: 'kr-discover-list',
  host: { class: 'block' },
  imports: [RouterLink, ScrollingModule, MediaCard, DiscoverAdd, PosterGridSkeleton],
  templateUrl: './discover-list.html',
  styleUrl: './discover-list.scss',
})
export class DiscoverListPage {
  private readonly api = inject(Api);
  private readonly viewport = viewChild(CdkVirtualScrollViewport);

  readonly media = input.required<'movies' | 'series'>();
  readonly list = input.required<string>();

  protected readonly lists = computed(() => this.media() === 'series' ? SERIES_LISTS : MOVIE_LISTS);
  protected readonly info = computed(() => this.lists().find(l => l.id === this.list()));
  protected readonly items = signal<DiscoverItem[]>([]);
  protected readonly page = signal(0);
  protected readonly totalPages = signal(1);
  protected readonly loading = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly selected = signal<DiscoverItem | null>(null);

  private readonly containerWidth = signal(0);
  private readonly viewportWidth = signal(typeof window !== 'undefined' ? window.innerWidth : 1024);
  protected readonly metrics = computed(() => gridMetrics(this.containerWidth(), this.viewportWidth(), 'movie'));
  protected readonly gridTemplate = computed(() => `repeat(${this.metrics().cols}, minmax(0, 1fr))`);
  protected readonly slots = gridSlots;
  protected readonly trackRow = (_: number, row: DiscoverGridRow) => row.key;

  protected readonly rows = computed<DiscoverGridRow[]>(() => {
    const total = this.items().length;
    const cols = this.metrics().cols;
    const count = Math.ceil(total / cols);
    const out: DiscoverGridRow[] = new Array(count);
    for (let r = 0; r < count; r++) {
      const start = r * cols;
      out[r] = { key: `r-${r}`, start, count: Math.min(cols, total - start) };
    }
    return out;
  });

  private generation = 0;
  private lastRenderedEnd = 0;

  constructor() {
    const destroyRef = inject(DestroyRef);
    const host = inject(ElementRef<HTMLElement>);

    destroyRef.onDestroy(
      observeContainerWidth(host.nativeElement, (cw, vw) => {
        this.containerWidth.set(cw);
        this.viewportWidth.set(vw);
      }),
    );

    // Restart from page 1 whenever the route switches list.
    effect(() => {
      this.media();
      this.list();
      untracked(() => {
        this.generation++;
        this.lastRenderedEnd = 0;
        this.items.set([]);
        this.page.set(0);
        this.totalPages.set(1);
        this.loading.set(false);
        this.error.set(null);
        if (typeof window !== 'undefined' && window.scrollY > 0) window.scrollTo({ top: 0 });
        void this.load(1);
      });
    });

    // Watch CDK's rendered range to prefetch the next page as the user scrolls near the bottom.
    effect(onCleanup => {
      const vp = this.viewport();
      if (!vp) return;
      const sub = vp.renderedRangeStream.subscribe(range => {
        this.lastRenderedEnd = range.end;
        this.maybeLoadMore();
      });
      onCleanup(() => sub.unsubscribe());
    });

    // Re-check after a page finishes or grid dimensions change in case the rendered range already reaches the end.
    effect(() => {
      this.rows();
      this.loading();
      this.error();
      this.page();
      this.totalPages();
      untracked(() => this.maybeLoadMore());
    });
  }

  private maybeLoadMore() {
    const rowCount = this.rows().length;
    if (rowCount === 0 || this.loading() || this.error()) return;
    if (this.page() >= this.totalPages()) return;
    if (this.lastRenderedEnd >= rowCount - PREFETCH_ROWS) {
      void this.load(this.page() + 1);
    }
  }

  async load(page: number) {
    if (this.loading()) return;
    const gen = this.generation;
    const media = this.media(), list = this.list();
    this.loading.set(true);
    this.error.set(null);
    try {
      const result = media === 'series'
        ? await this.api.discoverSeries(list as SeriesDiscoverList, page)
        : await this.api.discoverMovies(list as MovieDiscoverList, page);
      if (gen !== this.generation) return;
      const fresh = media === 'series' ? seriesItems(result.results as never) : movieItems(result.results as never);
      // TMDB pages can overlap while lists shift; keep the first occurrence.
      const seen = new Set(this.items().map(discoverKey));
      this.items.update(items => [...items, ...fresh.filter(d => !seen.has(discoverKey(d)))]);
      this.page.set(result.page);
      this.totalPages.set(result.totalPages);
    } catch (e) {
      if (gen !== this.generation) return;
      this.error.set(errorMessage(e));
    } finally {
      if (gen === this.generation) this.loading.set(false);
    }
  }

  protected markAdded(d: DiscoverItem) {
    this.selected.set(null);
    this.items.update(items => items.map(x => discoverKey(x) === discoverKey(d) ? d : x));
  }
}
