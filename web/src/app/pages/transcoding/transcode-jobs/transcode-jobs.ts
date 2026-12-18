import { Component, DestroyRef, OnInit, computed, inject, input, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { DatePipe } from '@angular/common';
import { CdkDrag, CdkDragDrop, CdkDragHandle, CdkDragPlaceholder, CdkDropList, moveItemInArray } from '@angular/cdk/drag-drop';
import { RouterLink } from '@angular/router';
import { debounceTime, merge } from 'rxjs';
import { Api, errorMessage } from '../../../core/api';
import { Events } from '../../../core/events';
import { BytesPipe, DurationPipe } from '../../../core/format';
import { TranscodeJob, TranscodeJobPage, TranscodeJobStatus, TranscodeProgress } from '../../../core/models';
import { Dialogs } from '../../../core/dialogs';
import { Selection } from '../../../core/selection';
import { Toasts } from '../../../core/toast';

export const TRANSCODE_PAGE_SIZE = 50;

const STATUS_CLASS: Record<TranscodeJobStatus, string> = {
  Queued: 'bg-slate-500/15 text-slate-300',
  Running: 'bg-accent-500/15 text-accent-300',
  Succeeded: 'bg-emerald-500/15 text-emerald-300',
  Failed: 'bg-rose-500/15 text-rose-300',
  Skipped: 'bg-amber-500/15 text-amber-300',
  Cancelled: 'bg-slate-500/15 text-slate-400',
};

/**
 * The jobs waiting and running (in the order they run), or the finished ones (newest first), one page at a time.
 * Waiting jobs can be dragged (or moved with the arrow keys on their handle) to change the order they run in.
 * Jobs on the page can be selected (Shift+click for a range) to cancel or remove them together.
 */
@Component({
  selector: 'kr-transcode-jobs',
  imports: [RouterLink, DatePipe, BytesPipe, DurationPipe, CdkDropList, CdkDrag, CdkDragHandle, CdkDragPlaceholder],
  templateUrl: './transcode-jobs.html',
  styleUrl: './transcode-jobs.scss',
})
export class TranscodeJobs implements OnInit {
  private readonly api = inject(Api);
  private readonly events = inject(Events);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);
  private readonly destroyRef = inject(DestroyRef);

  readonly status = input.required<'active' | 'history'>();
  /** Only this title's jobs (detail pages). */
  readonly movieId = input<number | undefined>();
  readonly seriesId = input<number | undefined>();

  protected readonly result = signal<TranscodeJobPage | null>(null);
  protected readonly page = signal(1);
  protected readonly pages = computed(() => Math.max(1, Math.ceil((this.result()?.total ?? 0) / TRANSCODE_PAGE_SIZE)));
  protected readonly busy = signal<ReadonlySet<number>>(new Set());
  private readonly items = computed(() => this.result()?.items ?? []);
  /** Jobs ticked on this page; ones that leave it (finished, other page) drop out of the selection. */
  protected readonly selection = new Selection<TranscodeJob>(this.items);
  protected readonly bulkBusy = signal(false);
  /** Live progress of the running jobs listed, by job id: from the list, then from `transcodeProgress` events. */
  private readonly live = signal<ReadonlyMap<number, TranscodeProgress>>(new Map());

  ngOnInit() {
    merge(this.events.transcodeQueueUpdated, this.events.resynced).pipe(debounceTime(300), takeUntilDestroyed(this.destroyRef))
      .subscribe(() => void this.load());
    if (this.status() === 'active') {
      this.events.transcodeProgress.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(p => this.applyProgress(p));
    }
    void this.load();
  }

  protected async load() {
    try {
      const result = await this.api.transcodeJobs({
        status: this.status(), page: this.page(), pageSize: TRANSCODE_PAGE_SIZE,
        ...(this.movieId() != null ? { movieId: this.movieId() } : {}), ...(this.seriesId() != null ? { seriesId: this.seriesId() } : {}),
      });
      this.result.set(result);
      this.live.set(new Map(result.items.flatMap(j => j.status === 'Running' && j.progress ? [[j.id, j.progress] as const] : [])));
    } catch (e) { this.toasts.error(errorMessage(e)); }
  }

  protected goTo(page: number) {
    this.selection.clear();
    this.page.set(Math.min(Math.max(1, page), this.pages()));
    void this.load();
  }

  /** Waiting jobs on this page can be reordered; running ones stay on top. */
  protected readonly reorderable = computed(() => this.status() === 'active' && (this.result()?.items.filter(j => j.status === 'Queued').length ?? 0) > 1);

  /** Keeps dragged jobs below the running ones. */
  protected readonly canDropAt = (index: number) => {
    const items = this.result()?.items ?? [];
    return index >= items.filter(j => j.status !== 'Queued').length;
  };

  protected drop(event: CdkDragDrop<TranscodeJob[]>) {
    if (event.previousIndex !== event.currentIndex) void this.moveTo(event.previousIndex, event.currentIndex);
  }

  /** Arrow keys on a job's handle move it one place up or down. */
  protected nudge(event: Event, job: TranscodeJob, by: -1 | 1) {
    event.preventDefault();
    const items = this.result()?.items ?? [];
    const from = items.indexOf(job);
    const to = from + by;
    if (from < 0 || to >= items.length || !this.canDropAt(to)) return;
    void this.moveTo(from, to);
    // The list re-renders in the new order; keep the focus on the handle that moved.
    queueMicrotask(() => document.querySelector<HTMLElement>(`[data-move-handle="${job.id}"]`)?.focus());
  }

  /** Reorders the page at once, then asks the server to move the job next to its new neighbour. */
  private async moveTo(from: number, to: number) {
    const result = this.result();
    if (!result) return;
    const items = [...result.items];
    const job = items[from];
    moveItemInArray(items, from, to);
    this.result.set({ ...result, items });
    const previous = items[to - 1];
    const target = previous?.status === 'Queued' ? { afterId: previous.id } : { beforeId: items[to + 1].id };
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
    return this.live().get(job.id) ?? null;
  }

  /** Applies an update to a running job on this page; others (other pages, just started) come with the next refetch. */
  private applyProgress(update: TranscodeProgress) {
    if (!this.result()?.items.some(j => j.id === update.jobId && j.status === 'Running')) return;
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
    const running = this.items().filter(j => j.status === 'Running' && this.selection.has(j.id)).length;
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
