import { Component, DestroyRef, ElementRef, Injector, OnInit, afterNextRender, computed, effect, inject, input, signal, untracked, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { DatePipe } from '@angular/common';
import { CdkDrag, CdkDragDrop, CdkDragHandle, CdkDragPlaceholder, CdkDropList } from '@angular/cdk/drag-drop';
import { CdkVirtualScrollViewport, ScrollingModule } from '@angular/cdk/scrolling';
import { RouterLink } from '@angular/router';
import { merge } from 'rxjs';
import { Api, errorMessage } from '../../../core/api';
import { Events } from '../../../core/events';
import { BytesPipe, DurationPipe } from '../../../core/format';
import { TranscodeJob, TranscodeJobPage, TranscodeJobStatus, TranscodeProgress } from '../../../core/models';
import { Dialogs } from '../../../core/dialogs';
import { PagedListCache, PagedResponse, VirtualRowDataSource } from '../../../core/paged-list';
import { PagedSelection } from '../../../core/selection';
import { Toasts } from '../../../core/toast';
import { KrRowHeights } from '../../../core/virtual-scroll';

export const TRANSCODE_PAGE_SIZE = 50;

/**
 * Rows are a known height so the list can be virtualized: three lines (title, file, codecs and sizes), plus the
 * progress bar of a running job and a line for a job's message. Lines that don't fit are cut short.
 */
export const JOB_ROW_HEIGHT = 80;
const PROGRESS_HEIGHT = 34;
const MESSAGE_HEIGHT = 18;

type JobQuery = { status: 'active' | 'history'; movieId?: number; seriesId?: number };
type JobPage = TranscodeJobPage & PagedResponse<TranscodeJob>;
const STATUS_CLASS: Record<TranscodeJobStatus, string> = {
  Queued: 'bg-slate-500/15 text-slate-300',
  Running: 'bg-accent-500/15 text-accent-300',
  Succeeded: 'bg-emerald-500/15 text-emerald-300',
  Failed: 'bg-rose-500/15 text-rose-300',
  Skipped: 'bg-amber-500/15 text-amber-300',
  Cancelled: 'bg-slate-500/15 text-slate-400',
};

/**
 * The jobs waiting and running (in the order they run), or the finished ones (newest first), loaded page by page as the
 * list scrolls (virtualized, so long histories stay light). Waiting jobs can be dragged (or moved with the arrow keys on
 * their handle) to change the order they run in. Jobs can be selected (Shift+click for a range, "Select all" for every
 * job in the list, loaded or not) to cancel or remove them together.
 */
@Component({
  selector: 'kr-transcode-jobs',
  imports: [RouterLink, DatePipe, BytesPipe, DurationPipe, ScrollingModule, KrRowHeights, CdkDropList, CdkDrag, CdkDragHandle, CdkDragPlaceholder],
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

  readonly status = input.required<'active' | 'history'>();
  /** Only this title's jobs (detail pages). */
  readonly movieId = input<number | undefined>();
  readonly seriesId = input<number | undefined>();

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
  private readonly viewport = viewChild(CdkVirtualScrollViewport);
  private readonly toolbar = viewChild.required<ElementRef<HTMLElement>>('toolbar');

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
    this.destroyRef.onDestroy(() => this.dataSource.destroy());
    this.trackToolbarHeight();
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
    this.cache.setQuery({
      status: this.status(),
      ...(this.movieId() != null ? { movieId: this.movieId() } : {}), ...(this.seriesId() != null ? { seriesId: this.seriesId() } : {}),
    });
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

  /** Index in the list of the first row the virtual scroll renders: drag-and-drop indices count from it. */
  private renderedStart() { return this.viewport()?.getRenderedRange().start ?? 0; }

  /** Keeps dragged jobs below the running ones. */
  protected readonly canDropAt = (index: number) => this.renderedStart() + index >= this.running().length;

  protected drop(event: CdkDragDrop<unknown>) {
    const offset = this.renderedStart();
    if (event.previousIndex !== event.currentIndex) void this.moveTo(offset + event.previousIndex, offset + event.currentIndex);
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

  /** Reorders the list at once, then asks the server to move the job next to its new neighbour. */
  private async moveTo(from: number, to: number) {
    const job = this.cache.at(from);
    if (!job || !this.cache.moveItem(from, to)) return;
    const previous = this.cache.at(to - 1);
    const next = this.cache.at(to + 1);
    const target = previous?.status === 'Queued' ? { afterId: previous.id } : next ? { beforeId: next.id } : null;
    if (!target) { await this.load(); return; }
    try {
      await this.api.moveTranscodeJob(job.id, target);
    } catch (e) {
      this.toasts.error(errorMessage(e));
      await this.load();
    }
  }

  protected statusClass(status: TranscodeJobStatus) { return STATUS_CLASS[status]; }

  protected statusLabel(job: TranscodeJob) {
    return job.status === 'Succeeded' ? 'Done' : job.status === 'Skipped' ? 'Not worth it' : job.status;
  }

  protected link(job: TranscodeJob) {
    return job.movieId != null ? ['/movies', job.movieId] : job.seriesId != null ? ['/series', job.seriesId] : null;
  }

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
    const n = ids.length;
    const question = !active
      ? (n > 1 ? `Remove ${n} jobs from the history?` : null)
      : running > 0
        ? `Cancel ${n} job(s)? ${running === 1 ? 'The running one stops' : `The ${running} running ones stop`}; original files stay as they are.`
        : (n > 1 ? `Cancel ${n} waiting jobs?` : null);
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
