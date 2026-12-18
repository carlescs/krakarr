import { CdkVirtualScrollViewport, ScrollingModule } from '@angular/cdk/scrolling';
import { Component, DestroyRef, ElementRef, computed, effect, inject, input, output, signal, untracked, viewChild } from '@angular/core';
import { DiscoverItem } from '../../core/models';
import { gridMetrics, gridSlots, observeContainerWidth } from '../../core/virtual-scroll';
import { MediaCard } from '../media-card/media-card';

interface DiscoverGridRow {
  key: string;
  start: number;
  count: number;
}

/** Number of remaining rows below the rendered range that triggers loading the next page. */
export const PREFETCH_ROWS = 2;

/**
 * Virtualized poster grid of discovery results that asks for the next page (`loadMore`) as the user scrolls near the
 * end, and again whenever the rendered rows already reach the end (a short first page, a wider window). The parent
 * appends the page to `items` and sets `canLoadMore` to false while a page loads, after a failure or at the end.
 */
@Component({
  selector: 'kr-discover-grid',
  host: { class: 'block' },
  imports: [ScrollingModule, MediaCard],
  templateUrl: './discover-grid.html',
  styleUrl: './discover-grid.scss',
})
export class DiscoverGrid {
  private readonly viewport = viewChild(CdkVirtualScrollViewport);

  readonly items = input.required<DiscoverItem[]>();
  /** Whether another page may be requested now. */
  readonly canLoadMore = input(false);
  readonly loadMore = output<void>();
  readonly add = output<DiscoverItem>();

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

  private lastRenderedEnd = 0;

  constructor() {
    const host = inject(ElementRef<HTMLElement>);
    inject(DestroyRef).onDestroy(
      observeContainerWidth(host.nativeElement, (cw, vw) => {
        this.containerWidth.set(cw);
        this.viewportWidth.set(vw);
      }),
    );

    // Watch CDK's rendered range to prefetch the next page as the user scrolls near the bottom.
    effect(onCleanup => {
      const vp = this.viewport();
      if (!vp) {
        this.lastRenderedEnd = 0;
        return;
      }
      const sub = vp.renderedRangeStream.subscribe(range => {
        this.lastRenderedEnd = range.end;
        this.maybeLoadMore();
      });
      onCleanup(() => sub.unsubscribe());
    });

    // Re-check after a page arrives or the grid's shape changes, in case the rendered range already reaches the end.
    effect(() => {
      this.rows();
      this.canLoadMore();
      untracked(() => this.maybeLoadMore());
    });
  }

  private maybeLoadMore() {
    const rowCount = this.rows().length;
    if (rowCount === 0 || !this.canLoadMore()) return;
    if (this.lastRenderedEnd >= rowCount - PREFETCH_ROWS) this.loadMore.emit();
  }
}
