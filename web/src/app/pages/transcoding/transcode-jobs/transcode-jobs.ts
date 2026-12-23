import { Component, DestroyRef, ElementRef, Injector, OnInit, afterNextRender, computed, effect, inject, input, signal, untracked, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { DatePipe } from '@angular/common';
import { ScrollingModule } from '@angular/cdk/scrolling';
import { RouterLink } from '@angular/router';
import { merge } from 'rxjs';
import { Api, errorMessage } from '../../../core/api';
import { Events } from '../../../core/events';
import { BytesPipe, DurationPipe } from '../../../core/format';
import { TranscodeHistoryQuery, TranscodeHistorySort, TranscodeJob, TranscodeJobPage, TranscodeJobStatus, TranscodeProgress, TranscodeTrigger } from '../../../core/models';
import { Dialogs } from '../../../core/dialogs';
import { PagedListCache, PagedResponse, SEARCH_DEBOUNCE_MS, VirtualRowDataSource } from '../../../core/paged-list';
import { PagedSelection } from '../../../core/selection';
import { Toasts } from '../../../core/toast';
import { transcodeStatusClass, transcodeStatusLabel } from '../../../core/transcode-status';
import { KrRowHeights } from '../../../core/virtual-scroll';

export const TRANSCODE_PAGE_SIZE = 50;

/**
 * Rows are a known height so the list can be virtualized: three lines (title, file, codecs and sizes), plus the
 * progress bar of a running job and a line for a job's message. Lines that don't fit are cut short.
 */
export const JOB_ROW_HEIGHT = 80;
const PROGRESS_HEIGHT = 34;
const MESSAGE_HEIGHT = 18;
/** How far the pointer moves before a press on a handle becomes a drag. */
const DRAG_THRESHOLD = 4;
/** Pointer this close to the top (below the toolbar) or bottom of the window scrolls it while dragging. */
const AUTO_SCROLL_EDGE = 72;
const AUTO_SCROLL_MAX_STEP = 24;

/** A waiting job being dragged: where it was and the gap it would drop into (0 = above the first row). */
interface DragState { id: number; from: number; gap: number }

/**
 * The raised card following the pointer while a job is dragged: a copy of its row, at the row's width and place across,
 * added to the page so the list's clipping doesn't cut it. Moved up and down with `transform`.
 */
function dragPreview(row: HTMLElement): HTMLElement {
  const rect = row.getBoundingClientRect();
  const el = row.cloneNode(true) as HTMLElement;
  // Inputs keep their attributes but not their live state when copied.
  const from = row.querySelectorAll('input');
  el.querySelectorAll('input').forEach((input, i) => (input.checked = from[i]?.checked ?? false));
  // No duplicate hooks (tests, focus restore) or focusable copies.
  for (const node of [el, ...el.querySelectorAll('*')]) {
    for (const name of node.getAttributeNames()) if (name.startsWith('data-') || name === 'id') node.removeAttribute(name);
  }
  el.classList.remove('invisible');
  el.classList.add('kr-drag-preview');
  el.setAttribute('aria-hidden', 'true');
  el.inert = true;
  Object.assign(el.style, {
    position: 'fixed', top: '0', left: `${rect.left}px`, width: `${rect.width}px`, height: `${rect.height}px`,
    margin: '0', zIndex: '50', pointerEvents: 'none', boxSizing: 'border-box',
    transform: `translateY(${rect.top}px)`,
  });
  document.body.appendChild(el);
  return el;
}

type JobQuery = { status: 'active' | 'history'; movieId?: number; seriesId?: number } & TranscodeHistoryQuery;
type Outcome = NonNullable<TranscodeHistoryQuery['outcome']>;

/** The history's sorts, each with the direction its first pick takes (as the server's defaults). */
export const HISTORY_SORTS: { key: TranscodeHistorySort; label: string; desc: boolean }[] = [
  { key: 'added', label: 'Added', desc: true },
  { key: 'finished', label: 'Finished', desc: true },
  { key: 'title', label: 'Title', desc: false },
  { key: 'size', label: 'Original size', desc: true },
  { key: 'saved', label: 'Space saved', desc: true },
  { key: 'savedPercent', label: 'Share saved', desc: true },
  { key: 'encodeTime', label: 'Encode time', desc: true },
  { key: 'speed', label: 'Speed', desc: true },
];
const HISTORY_SORT_KEY = 'krakarr.transcoding.historySort';
interface HistorySort { key: TranscodeHistorySort; desc: boolean; }
const DEFAULT_SORT: HistorySort = { key: 'added', desc: true };

/** What to ask before cancelling jobs of the queue; null when it needs no confirmation. */
function cancelQuestion(jobs: number, running: number): string | null {
  if (running > 0) {
    const stops = running === 1 ? 'The running one stops' : `The ${running} running ones stop`;
    return `Cancel ${jobs} job(s)? ${stops}; original files stay as they are.`;
  }
  return jobs > 1 ? `Cancel ${jobs} waiting jobs?` : null;
}

/** What to ask before removing jobs from the history; null when it needs no confirmation. */
function removeQuestion(jobs: number): string | null {
  return jobs > 1 ? `Remove ${jobs} jobs from the history?` : null;
}

function readHistorySort(): HistorySort {
  try {
    const stored = JSON.parse(localStorage.getItem(HISTORY_SORT_KEY) ?? 'null') as Partial<HistorySort> | null;
    const match = stored ? HISTORY_SORTS.find(s => s.key === stored.key) : undefined;
    if (match) return { key: match.key, desc: typeof stored?.desc === 'boolean' ? stored.desc : match.desc };
  } catch { /* storage unavailable or malformed */ }
  return DEFAULT_SORT;
}
const OUTCOMES: { id: Outcome | ''; label: string }[] = [
  { id: '', label: 'All outcomes' }, { id: 'Succeeded', label: 'Done' }, { id: 'Skipped', label: 'Not worth it' },
  { id: 'Failed', label: 'Failed' }, { id: 'Cancelled', label: 'Cancelled' },
];
const TRIGGERS: { id: TranscodeTrigger | ''; label: string }[] = [
  { id: '', label: 'Any trigger' }, { id: 'Scan', label: 'Library scan' }, { id: 'Import', label: 'After import' },
  { id: 'Manual', label: 'By hand' }, { id: 'Forced', label: 'Forced by hand' },
  { id: 'Custom', label: 'By hand, own options' },
];
type JobPage = TranscodeJobPage & PagedResponse<TranscodeJob>;
/**
 * The jobs waiting and running (in the order they run), or the finished ones (newest first), loaded page by page as the
 * list scrolls (virtualized, so long histories stay light). Waiting jobs can be dragged by their handle (or moved with the
 * arrow keys on it) to change the order they run in, scrolling the list while dragging. Jobs can be selected (Shift+click for a range, "Select all" for every
 * job in the list, loaded or not) to cancel or remove them together. The history can be sorted, searched and filtered
 * (on the server, over every job); a job's title opens its page.
 */
@Component({
  selector: 'kr-transcode-jobs',
  imports: [RouterLink, DatePipe, BytesPipe, DurationPipe, ScrollingModule, KrRowHeights],
  templateUrl: './transcode-jobs.html',
  styleUrl: './transcode-jobs.scss',
})
export class TranscodeJobs implements OnInit {
  private readonly api = inject(Api);
  private readonly events = inject(Events);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);
  private readonly destroyRef = inject(DestroyRef);
  private readonly injector = inject(Injector);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;

  readonly status = input.required<'active' | 'history'>();
  /** Only this title's jobs (detail pages). */
  readonly movieId = input<number | undefined>();
  readonly seriesId = input<number | undefined>();
  /** A job to scroll to and highlight, with its place in the list (e.g. from a link in the tasks menu). */
  readonly focus = input<{ id: number; index: number } | null>(null);
  protected readonly focusId = computed(() => this.focus()?.id ?? null);

  protected readonly sorts = HISTORY_SORTS;
  protected readonly outcomes = OUTCOMES;
  protected readonly triggers = TRIGGERS;
  private readonly debounceMs = inject(SEARCH_DEBOUNCE_MS);
  private searchTimer?: ReturnType<typeof setTimeout>;
  /** The history's search as typed, and as sent (after the debounce). */
  protected readonly searchText = signal('');
  private readonly search = signal('');
  protected readonly outcome = signal<Outcome | ''>('');
  protected readonly trigger = signal<TranscodeTrigger | ''>('');
  private readonly initialSort = readHistorySort();
  protected readonly sortKey = signal<TranscodeHistorySort>(this.initialSort.key);
  protected readonly sortDesc = signal(this.initialSort.desc);
  /** The whole history (not one title's) can be searched, filtered and sorted. */
  protected readonly showFilters = computed(() => this.status() === 'history' && this.movieId() == null && this.seriesId() == null);
  /** True when a filter hides jobs, so the empty state says so. */
  protected readonly filtered = computed(() => !!this.search() || !!this.outcome() || !!this.trigger());
  /** The list's query: the title (detail pages) and, in the history, its sort and filters (the defaults left out). */
  private readonly query = computed<JobQuery>(() => {
    const status = this.status();
    const query: JobQuery = {
      status,
      ...(this.movieId() != null ? { movieId: this.movieId() } : {}), ...(this.seriesId() != null ? { seriesId: this.seriesId() } : {}),
    };
    if (!this.showFilters()) return query;
    if (this.sortKey() !== 'added' || !this.sortDesc()) { query.sort = this.sortKey(); query.desc = this.sortDesc(); }
    if (this.outcome()) query.outcome = this.outcome() as Outcome;
    if (this.trigger()) query.trigger = this.trigger() as TranscodeTrigger;
    if (this.search()) query.q = this.search();
    return query;
  });

  /** Pages of the list, loaded as it scrolls and dropped again when far away (bounded). The query is set on init. */
  private readonly cache = new PagedListCache<TranscodeJob, JobQuery, JobPage>(
    { status: 'active' },
    async (query, page, pageSize) => {
      const res = await this.api.transcodeJobs({ ...query, page, pageSize });
      return { ...res, libraryTotal: res.total };
    },
    e => this.toasts.error(errorMessage(e)),
    TRANSCODE_PAGE_SIZE,
    300, // a scan queues many jobs at once: refresh once things settle
  );
  protected readonly loading = this.cache.loading;
  protected readonly total = this.cache.total;
  /** One virtual row per job: its index in the list. */
  private readonly rows = computed(() => Array.from({ length: this.total() }, (_, i) => i));
  protected readonly dataSource = new VirtualRowDataSource(this.rows, (rows, start, end) => [rows[start], rows[end]],
    (start, end) => this.cache.ensureRange(start, end), this.injector);
  /** Row heights by index; rows not loaded yet take the plain height. */
  protected readonly heights = computed(() => {
    this.cache.version();
    return this.rows().map(i => this.rowHeight(this.cache.at(i)));
  });
  private readonly toolbar = viewChild.required<ElementRef<HTMLElement>>('toolbar');
  private readonly listArea = viewChild<ElementRef<HTMLElement>>('listArea');

  /** The running jobs: always first in the queue, so on its first page (which every reload fetches). */
  private readonly running = computed(() => {
    if (this.status() !== 'active') return [];
    const jobs: TranscodeJob[] = [];
    for (let i = 0; this.cache.at(i)?.status === 'Running'; i++) jobs.push(this.cache.at(i)!);
    return jobs;
  });

  protected readonly busy = signal<ReadonlySet<number>>(new Set());
  /** Jobs ticked anywhere in the list; ones that leave it (finished, removed) drop out of the selection on the next reload. */
  protected readonly selection = new PagedSelection(
    this.total,
    () => this.cache.loadedIds(),
    () => this.cache.allLoaded(),
    (a, b) => this.cache.idsBetween(a, b),
    () => this.api.transcodeJobIds(this.cache.currentQuery()),
    e => this.toasts.error(errorMessage(e)),
    (selected, total) => this.toasts.show(`Selected the first ${selected} of ${total} jobs (bulk actions are limited to ${selected}).`, 'info', 7000),
  );
  protected readonly bulkBusy = signal(false);
  /** Live progress of running jobs, by job id, from `transcodeProgress` events; cleared on every reload (the list carries it then). */
  private readonly live = signal<ReadonlyMap<number, TranscodeProgress>>(new Map());

  constructor() {
    this.destroyRef.onDestroy(() => { this.dataSource.destroy(); this.endDrag?.(); cancelAnimationFrame(this.focusFrame); clearTimeout(this.searchTimer); });
    // A linked job is found in the list as it shows by default (newest first, unfiltered).
    effect(() => { if (this.focus()) untracked(() => this.resetFilters()); });
    // A new sort, filter or search starts again from the top. The first query is set on init, before the list attaches;
    // setting it again changes nothing.
    effect(() => {
      const query = this.query();
      untracked(() => {
        if (this.cache.setQuery(query) && typeof window !== 'undefined' && window.scrollY > 0) window.scrollTo({ top: 0 });
      });
    });
    this.trackToolbarHeight();
    this.scrollToFocus();
    let lastRevision = this.cache.revision();
    effect(() => {
      const revision = this.cache.revision();
      if (revision === lastRevision) return;
      lastRevision = revision;
      untracked(() => {
        this.live.set(new Map());
        // Jobs that finished or were removed meanwhile must not stay in a bulk action.
        if (this.selection.count() > 0) void this.selection.reconcile();
      });
    });
  }

  ngOnInit() {
    this.cache.setQuery(this.query());
    this.destroyRef.onDestroy(this.cache.attach());
    merge(this.events.transcodeQueueUpdated, this.events.resynced).pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe(() => this.cache.invalidate());
    if (this.status() === 'active') {
      this.events.transcodeProgress.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(p => this.applyProgress(p));
    }
  }

  /**
   * Publishes the sticky toolbar's height (it wraps on phones) as `--kr-toolbar-height`, so a row brought into view
   * (focus after an arrow-key move) stops below the top bar and the toolbar rather than underneath them.
   */
  private trackToolbarHeight() {
    const host = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
    afterNextRender(() => {
      const toolbar = this.toolbar().nativeElement;
      const apply = () => host.style.setProperty('--kr-toolbar-height', `${toolbar.offsetHeight}px`);
      apply();
      if (typeof ResizeObserver === 'undefined') return;
      const observer = new ResizeObserver(apply);
      observer.observe(toolbar);
      this.destroyRef.onDestroy(() => observer.disconnect());
    }, { injector: this.injector });
  }

  /**
   * Brings the focused job into view. Rows are only rendered near the window, so it scrolls to the row's estimated place
   * (from the known row heights) until the row is rendered, then centres the row; again once its page has loaded and the
   * heights above it are real.
   */
  private scrollToFocus() {
    let done: object | null = null;
    effect(() => {
      const focus = this.focus();
      const area = this.listArea();
      if (!focus || !area || focus === done) return;
      const index = Math.min(focus.index, this.total() - 1);
      if (index < 0) return;
      this.cache.version();
      untracked(() => {
        if (this.cache.at(index)) done = focus;
        cancelAnimationFrame(this.focusFrame);
        afterNextRender(() => this.revealRow(index), { injector: this.injector });
      });
    });
  }

  private focusFrame = 0;

  /** Centres a row, or scrolls to where it would be and tries again next frame, until it is rendered (for a while). */
  private revealRow(index: number, attempts = 30) {
    const row = this.host.querySelector(`[data-row="${index}"]`);
    if (row) {
      row.scrollIntoView({ block: 'center' });
      return;
    }
    const area = this.listArea()?.nativeElement;
    if (!area) return;
    const offsets = this.rowOffsets();
    const middle = area.getBoundingClientRect().top + window.scrollY + (offsets[index] + offsets[index + 1]) / 2;
    window.scrollTo({ top: Math.max(0, middle - window.innerHeight / 2) });
    if (attempts > 1) this.focusFrame = requestAnimationFrame(() => this.revealRow(index, attempts - 1));
  }

  protected setSearch(value: string) {
    this.searchText.set(value);
    clearTimeout(this.searchTimer);
    this.searchTimer = setTimeout(() => this.search.set(value.trim()), this.debounceMs);
  }

  protected setOutcome(value: string) { this.outcome.set(value as Outcome | ''); }
  protected setTrigger(value: string) { this.trigger.set(value as TranscodeTrigger | ''); }

  /** Sorts by another key, in its natural direction. */
  protected setSort(value: string) {
    const sort = HISTORY_SORTS.find(s => s.key === value);
    if (!sort) return;
    this.storeSort(sort.key, sort.desc);
  }

  protected toggleDirection() { this.storeSort(this.sortKey(), !this.sortDesc()); }

  private storeSort(key: TranscodeHistorySort, desc: boolean) {
    this.sortKey.set(key);
    this.sortDesc.set(desc);
    try { localStorage.setItem(HISTORY_SORT_KEY, JSON.stringify({ key, desc })); } catch { /* storage unavailable */ }
  }

  /** Back to every job, newest first. */
  protected resetFilters() {
    clearTimeout(this.searchTimer);
    this.searchText.set('');
    this.search.set('');
    this.outcome.set('');
    this.trigger.set('');
    this.sortKey.set('added');
    this.sortDesc.set(true);
  }

  /** Reloads the loaded pages in place (after a change made here). */
  protected load() { return this.cache.reload(); }

  protected jobAt(index: number): TranscodeJob | undefined { return this.cache.at(index); }

  protected trackRow(_: number, index: number) { return index; }

  private rowHeight(job: TranscodeJob | undefined) {
    if (!job) return JOB_ROW_HEIGHT;
    return JOB_ROW_HEIGHT + (job.status === 'Running' ? PROGRESS_HEIGHT : 0) + (job.message ? MESSAGE_HEIGHT : 0);
  }

  /** Waiting jobs can be reordered; running ones stay on top. */
  protected readonly reorderable = computed(() => this.status() === 'active' && this.total() - this.running().length > 1);

  /** The job being dragged, if any. */
  protected readonly drag = signal<DragState | null>(null);
  /**
   * How far each row is moved while a job is dragged: the rows between its old and new place slide out of the way to open
   * a gap where it would land. Null when the row stays put.
   */
  protected shift(index: number) {
    const d = this.drag();
    if (!d) return null;
    const offsets = this.rowOffsets();
    const h = offsets[d.from + 1] - offsets[d.from];
    if (index > d.from && index < d.gap) return `translateY(${-h}px)`;
    if (index >= d.gap && index < d.from) return `translateY(${h}px)`;
    return null;
  }

  /**
   * The gap the rows open for the dragged job (px from the top of the list, and its height), shown as a placeholder. Drawn
   * over the list rather than in the job's row, which the virtual scroll may unmount during a long drag.
   */
  protected readonly placeholder = computed(() => {
    const d = this.drag();
    if (!d) return null;
    const offsets = this.rowOffsets();
    const height = offsets[d.from + 1] - offsets[d.from];
    return { top: offsets[d.gap] - (d.gap > d.from ? height : 0), height };
  });
  /** Top of each row, plus the list's height at the end, from the known row heights. */
  private readonly rowOffsets = computed(() => {
    const heights = this.heights();
    const offsets = new Array<number>(heights.length + 1);
    offsets[0] = 0;
    for (let i = 0; i < heights.length; i++) offsets[i + 1] = offsets[i] + heights[i];
    return offsets;
  });
  private endDrag: (() => void) | null = null;

  /**
   * Drags a waiting job by its handle. The drop place comes from the pointer and the known row heights rather than from
   * the rows on screen, so the list can scroll (the window scrolls by itself near its edges) and rows come and go
   * while the job is dragged. Escape cancels.
   */
  protected startDrag(event: PointerEvent, job: TranscodeJob, index: number) {
    if (event.button !== 0 || !this.reorderable() || job.status !== 'Queued') return;
    event.preventDefault(); // no text selection, no touch scrolling
    this.endDrag?.();
    const pointerId = event.pointerId;
    const startY = event.clientY;
    const row = (event.currentTarget as HTMLElement | null)?.closest('li')?.firstElementChild as HTMLElement | null | undefined;
    let y = event.clientY;
    let frame = 0;
    let preview: { el: HTMLElement; grabY: number } | null = null;

    const update = () => {
      const area = this.listArea()?.nativeElement;
      if (!area) return;
      const listY = y - area.getBoundingClientRect().top;
      if (!preview && row) preview = { el: dragPreview(row), grabY: startY - row.getBoundingClientRect().top };
      if (preview) preview.el.style.transform = `translateY(${y - preview.grabY}px)`;
      this.drag.set({ id: job.id, from: index, gap: this.gapAt(listY) });
    };
    const autoScroll = () => {
      frame = 0;
      const step = this.autoScrollStep(y);
      if (step === 0 || !this.drag()) return;
      window.scrollBy(0, step);
      update();
      frame = requestAnimationFrame(autoScroll);
    };
    const move = (e: PointerEvent) => {
      if (e.pointerId !== pointerId) return;
      y = e.clientY;
      if (!this.drag() && Math.abs(y - startY) < DRAG_THRESHOLD) return;
      e.preventDefault();
      update();
      if (!frame) frame = requestAnimationFrame(autoScroll);
    };
    const up = (e: PointerEvent) => {
      if (e.pointerId !== pointerId) return;
      const state = this.drag();
      cleanup();
      if (!state) return;
      const to = state.gap > state.from ? state.gap - 1 : state.gap;
      if (to !== state.from) void this.moveTo(state.from, to, job);
    };
    const cancel = (e: PointerEvent) => { if (e.pointerId === pointerId) cleanup(); };
    const key = (e: KeyboardEvent) => { if (e.key === 'Escape') { e.preventDefault(); cleanup(); } };
    const cleanup = () => {
      document.removeEventListener('pointermove', move);
      document.removeEventListener('pointerup', up);
      document.removeEventListener('pointercancel', cancel);
      document.removeEventListener('keydown', key, true);
      if (frame) cancelAnimationFrame(frame);
      frame = 0;
      preview?.el.remove();
      preview = null;
      this.drag.set(null);
      this.endDrag = null;
    };
    document.addEventListener('pointermove', move, { passive: false });
    document.addEventListener('pointerup', up);
    document.addEventListener('pointercancel', cancel);
    document.addEventListener('keydown', key, true);
    this.endDrag = cleanup;
  }

  /** The gap between rows nearest to a point of the list, never above the running jobs. */
  private gapAt(listY: number) {
    const offsets = this.rowOffsets();
    // First row whose middle is below the point: the job goes before it.
    let lo = 0;
    let hi = offsets.length - 1;
    while (lo < hi) {
      const mid = (lo + hi) >> 1;
      if ((offsets[mid] + offsets[mid + 1]) / 2 > listY) hi = mid; else lo = mid + 1;
    }
    return Math.min(Math.max(lo, this.running().length), this.total());
  }

  /**
   * How far to scroll the window this frame: towards the edge the pointer is near, faster the closer it is. The edges are
   * those of the list's visible area: below the sticky toolbar and, on phones, above the tab bar.
   */
  private autoScrollStep(clientY: number) {
    const top = this.toolbar().nativeElement.getBoundingClientRect().bottom;
    const bottom = this.visibleBottom();
    const speed = (distance: number) => Math.ceil(AUTO_SCROLL_MAX_STEP * Math.min(1, (AUTO_SCROLL_EDGE - distance) / AUTO_SCROLL_EDGE));
    if (clientY < top + AUTO_SCROLL_EDGE) return -speed(Math.max(0, clientY - top));
    if (clientY > bottom - AUTO_SCROLL_EDGE) return speed(Math.max(0, bottom - clientY));
    return 0;
  }

  /** Where the window's visible content ends: the top of the phone tab bar when it shows, else the window's bottom. */
  private visibleBottom() {
    const bar = document.querySelector('[data-bottom-bar]')?.getBoundingClientRect();
    // Hidden (wide screens), it has no height.
    return bar && bar.height > 0 ? Math.min(window.innerHeight, bar.top) : window.innerHeight;
  }

  /** Arrow keys on a job's handle move it one place up or down. */
  protected nudge(event: Event, job: TranscodeJob, index: number, by: -1 | 1) {
    event.preventDefault();
    const to = index + by;
    if (to < this.running().length || to >= this.total() || !this.cache.at(to)) return;
    void this.moveTo(index, to);
    // The list re-renders in the new order; keep the focus on the handle that moved.
    afterNextRender(() => document.querySelector<HTMLElement>(`[data-move-handle="${job.id}"]`)?.focus(), { injector: this.injector });
  }

  /**
   * Asks the server to put the job next to the one now at its new place (after it when moving down, before it when
   * moving up), reordering the list at once when the rows in between are loaded and reloading it otherwise.
   */
  private async moveTo(from: number, to: number, job = this.cache.at(from)) {
    const anchor = this.cache.at(to);
    if (!job || !anchor || anchor.id === job.id || anchor.status !== 'Queued') return;
    const target = from < to ? { afterId: anchor.id } : { beforeId: anchor.id };
    const reordered = this.cache.at(from)?.id === job.id && this.cache.moveItem(from, to);
    try {
      await this.api.moveTranscodeJob(job.id, target);
      if (!reordered) await this.load();
    } catch (e) {
      this.toasts.error(errorMessage(e));
      await this.load();
    }
  }

  protected statusClass(status: TranscodeJobStatus) { return transcodeStatusClass(status); }

  protected statusLabel(job: TranscodeJob) { return transcodeStatusLabel(job.status); }

  /** Live progress of a running job. */
  protected progress(job: TranscodeJob) {
    return this.live().get(job.id) ?? job.progress ?? null;
  }

  /** Applies an update to a running job listed; others (just started) come with the next reload. */
  private applyProgress(update: TranscodeProgress) {
    if (!this.running().some(j => j.id === update.jobId)) return;
    this.live.update(live => new Map(live).set(update.jobId, update));
  }

  /** Space saved (negative: grew) in percent of the original. */
  protected saved(job: TranscodeJob) {
    return job.outputSize == null || job.sourceSize <= 0 ? null : Math.round((1 - job.outputSize / job.sourceSize) * 100);
  }

  protected async remove(job: TranscodeJob) {
    const active = job.status === 'Queued' || job.status === 'Running';
    if (job.status === 'Running' && !(await this.dialogs.confirm(`Stop re-encoding ${job.title}? The original file stays as it is.`, { okLabel: 'Stop', danger: true }))) return;
    await this.run(job, () => this.api.deleteTranscodeJob(job.id), active ? null : 'Removed from the history');
  }

  protected retry(job: TranscodeJob) {
    return this.run(job, () => this.api.retryTranscodeJob(job.id), `${job.title} queued again`);
  }

  /**
   * Cancels the selected waiting jobs and stops the running ones (queue), or removes the selected jobs from the history.
   * Stopping a running job or removing several asks first.
   */
  protected async removeSelected() {
    const ids = this.selection.selected();
    if (ids.length === 0) return;
    const active = this.status() === 'active';
    const running = this.running().filter(j => this.selection.has(j.id)).length;
    const question = active ? cancelQuestion(ids.length, running) : removeQuestion(ids.length);
    if (question && !(await this.dialogs.confirm(question, { okLabel: active ? 'Cancel jobs' : 'Remove', cancelLabel: 'Keep', danger: true }))) return;
    this.bulkBusy.set(true);
    try {
      const r = await this.api.deleteTranscodeJobs(ids);
      const parts = [r.cancelled && `${r.cancelled} cancelled`, r.stopped && `${r.stopped} stopping`, r.removed && `${r.removed} removed`].filter(Boolean);
      this.toasts.show(parts.length ? parts.join(', ') : 'Nothing to change');
      this.selection.clear();
      await this.load();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.bulkBusy.set(false);
    }
  }

  protected async clearFailed() {
    if (!(await this.dialogs.confirm('Remove every failed and cancelled job from the history?', { okLabel: 'Remove', danger: true }))) return;
    try {
      const { removed } = await this.api.clearFailedTranscodeJobs();
      this.toasts.show(`${removed} job(s) removed`);
      await this.load();
    } catch (e) { this.toasts.error(errorMessage(e)); }
  }

  private async run(job: TranscodeJob, action: () => Promise<unknown>, done: string | null) {
    this.busy.update(b => new Set(b).add(job.id));
    try {
      await action();
      if (done) this.toasts.show(done);
      await this.load();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.update(b => { const next = new Set(b); next.delete(job.id); return next; });
    }
  }
}
